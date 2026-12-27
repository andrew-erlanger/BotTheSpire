# Bot the Spire — Architecture Overview

## 30-Second Walkthrough

- **How it hooks into *Slay the Spire 2* (zero external processes):**
  - Builds on [`YuuLuo/spire-advisor`](https://github.com/YuuLuo/spire-advisor)'s `SpireHost` observation/action bridge (MIT) plus [Harmony](https://github.com/pardeike/Harmony) patches inside STS2's own .NET 9 Godot process.
  - Zero Python, zero external `.exe`s, zero P/Invokes, zero `Process.Start`, zero `System.Reflection.Emit`, and zero `unsafe` blocks in Steam Workshop builds (`3/3` Workshop IL Audit CLEAN across `v0.115.0`, `v0.114.0`, and `v0.111.1`).
  - Runs 100% pure managed C# SIMD (`BotTheSpire.PureCs`, `System.Numerics.Vector<float>`): **`0.32 ms` p50 / `1.40 ms` p95** main-thread `bot_tick`, with policy inference offloaded to background threads (**`35.0 ms` p50 / `55.4 ms` p95**).
- **The 4-part local stack (pure numeric tensor files, zero executable code):**
  1. **RL Policy + Value Network (`SpireNet`, `.btsm`, built on [`YuuLuo/spirenet`](https://github.com/YuuLuo/spirenet) entity-attention transformer):**
     - **Co-op Model** (`IRONCLAD-COOP-exp3-v869.btsm`, ~39 MB, 4P Ascension 10, trained on 1× RTX 4090) — drives AI teammates in 2P–4P co-op (sees teammate HP/intent/actions, Campfire `Mend` targeting, `Smart Yield` waiting on Vulnerable/debuffs and human actions, shared loot and map voting).
     - **6 Solo Class Specialists** (`SOLO-*-S*.btsm`, ~37–39 MB each, lazy-loaded per class in 1P Solo & BTS Dojo) — drives the 1P Grandmaster Live Tutor and Golf Mode.
     - *Honest caveat:* **not trained on Dread Mode modifiers/bosses or Custom Deck modifiers (such as Sealed Deck) yet** — Dread currently trips up the bots sharply and is next on the retraining roadmap.
  2. **Map / Doodle Recognizer (`SketchCNN`, `sketch_cnn_v2.btsk`, ~1.6 MB embedded, 83 classes):**
     - Lightweight CNN trained on Google `Quick, Draw!` (CC-BY 4.0) + STS2 map doodles (`1.91 ms` p50 / `3.39 ms` p95) so bots recognize what you draw on the map and react in banter and pathing.
  3. **Local Banter LLM (`SpireGPT`, `spiregpt-135m-q8_0-v11.sgpt`, ~118 MB `Q8_0`, pruned 16k vocab):**
     - Runs 100% locally in-process in pure C# (distilled for STS2 co-op banter, `109.6 tok/s` decode, `1.80 s` p95 async background reply, `84.9 ms` cold load, zero API keys, zero internet).
     - *Build distinction:* an optional BYO local Ollama/OpenAI HTTP voice endpoint (`HttpLlmVoice.cs`) exists **only** in the open-source Standard build and is stripped from Steam Workshop builds (`0` `System.Net.Http` references).
  4. **Human-Like Personality & Formally Verified Tutor Semantics Layer:**
     - `SafeRegretProjector` (`Bot Temperature T` + `Max Regret Cap ε`: bounds per-move combat drop `ΔP(win) ≤ ε` so bots sample distinct styles without throwing guaranteed wins), `1/f` pink-noise mood drift (`PinkNoiseBank`), `4×4` Multivariate Hawkes banter pacing (`SocialHawkesProcess`), and `BotChemistryEngine` relationships/clapbacks.
     - **Formally verified in Lean 4** (`formal/lean/BotTheSpireSpec/`, 12 specs, 214 theorems, `0` `sorry`, `0` custom axioms, `0` `native_decide`, **420 golden conformance vectors** cross-checked in C# & Python — including `71` `TutorSemantics`, `12` `TutorVisibility`, and `12` `SafeRegret` vectors). Lean 4 proves display/masking/aggregation, safe-regret, and negotiation semantics; `--audit-il` separately verifies Workshop binary safety.
- **Security & Privacy:** Zero background telemetry, zero hidden seed/draw peeking (public game state only), single opt-in `Bug` button (`<= 10 MB` redacted zip, 30-day auto-delete), and native STS2 Steam/ENet co-op transport — see **[SECURITY.md](SECURITY.md)**.

---

## System Data Flow

Everything executes **inside the STS2 `.NET 9` Godot process** — there are no sidecar servers, Python interpreters, or native helper libraries in Steam Workshop builds.

```mermaid
flowchart LR
    STS2["STS2 Godot Process (.NET 9)"] -->|"Harmony + SpireHost (public state only)"| OBS["ObsEncoder & SeatFrameEncoder"]
    OBS -->|"Tokenized board frame"| PURE["BotTheSpire.PureCs (SIMD)"]

    subgraph MODELS["Local Pure-Numeric Models (zero code)"]
        COOP["SpireNet Co-op (.btsm, ~39 MB)"]
        SOLO["6 Solo Specialists (.btsm, lazy-loaded)"]
        SKETCH["SketchCNN (.btsk, ~1.6 MB)"]
        GPT["SpireGPT (.sgpt, ~118 MB Q8_0)"]
    end

    PURE --- COOP
    PURE --- SOLO
    PURE --- SKETCH
    PURE --- GPT

    COOP --> DYN["Personality & SafeRegretProjector (T, epsilon)"]
    DYN --> YIELD["Smart Yield & Co-op Coordination"]
    YIELD -->|"Native actions + Steam/ENet sync"| STS2

    SOLO --> TUTOR["Live Tutor, Golf Mode & Film Room"]
    TUTOR --> LEAN["Verified Display/Masking Rules (Lean 4 specs)"]
    LEAN -->|"Overlays & badges"| STS2

    SKETCH --> BANTER["Map Doodle Reactions & Speech Bubbles"]
    GPT -->|"Async background thread"| BANTER
    BANTER --> STS2
```

---

## Benchmarks (Ascension 10, Greedy EMA)

All gameplay win rates below are measured in deterministic headless simulation on frozen seed panels using public-only game state (no hidden RNG seed or draw-pile peeking). Every bar carries exact **95% Wilson score confidence intervals**.

### 1P Solo Class Specialists (Standard A10)

In 1P Solo and BTS Dojo, `BotTheSpire.PureCs` lazily loads the matching per-class specialist (`SOLO-*-S*.btsm`, ~37–39 MB each) rather than reusing the co-op policy — yielding **`88.5%` (`85/96`)** overall and **`92.5%` (`74/80`)** ex-Fool vs. **`21.9%` (`21/96`)** for the co-op policy zero-shot (`+66.6 pp`).

![1P Solo Class Specialists — Ascension 10 Win Rate](docs/assets/bench_solo_specialists.png)

### Co-op Policy Across Party Sizes & Honest Dread Mode Stress Test

`IRONCLAD-COOP-exp3-v869.btsm` is trained for 4-player Standard A10 co-op (`100.0%` on the 32-seed reference panel, `95.8%` on the 24-seed paired core, `92.2%` on the 64-seed dev panel). Zero-shot win rates taper on smaller parties and drop sharply on **Dread Mode** — which is why Dread and Custom Deck modifiers (e.g., Sealed Deck) are next on the retraining roadmap.

![Co-op Policy Performance & Dread Mode Stress Test (Ascension 10)](docs/assets/bench_coop_4p_a10.png)

*Notes on the Dread stress test: `4P Dread (n=32)` had 1 host abort (`18/31 = 58.1%` excluding the abort), and its paired Standard A10 baseline also had 1 abort. `2P` and `1P` had 0 aborts. The `1P Univ. 29M` Dread bar reflects a unified 1P reference checkpoint in headless sim, distinct from the 6 shipped Solo Class Specialists.*

---

## Runtime Latency & Footprint (Pure C# on Mac)

Measured on live 3D macOS gameplay and headless SIMD benchmarks (zero external processes):

| Subsystem | Median (`p50`) | `p95` | SLO Target | Notes |
| :--- | :---: | :---: | :---: | :--- |
| **Main-thread `bot_tick` (3D Mac)** | `0.32 ms` | `1.40 ms` | `<= 3.0 ms` p95 | `17.81 ms` max; non-blocking |
| **`PureCsEngine` (`SpireNet v869`) CPU SIMD** | `35.0 ms` | `55.4 ms` | `<= 75.0 ms` p95 | Background thread (`n = 900`) |
| **`SketchCNN v2` map doodle classifier** | `1.91 ms` | `3.39 ms` | `<= 15.0 ms` p95 | ~1.6 MB embedded, 83 classes |
| **`SpireGPT v1.1` banter (`Q8_0`, 16k vocab)** | — | `1,804.8 ms` | `<= 2,500 ms` p95 | `109.6 tok/s` decode · `84.9 ms` cold load |
| **Live Tutor instant explain** | — | `0.0 ms` | `<= 5.0 ms` p95 | Sync grounded lookup |

Memory hygiene across full `Run → Abandon → Run` cycles: `7.15 MB` post-GC delta, `0` leaked nodes.

---

## Where to Look in This Repository

| Component | Path |
| :--- | :--- |
| Pure C# SIMD runners (`.btsm`, `.sgpt`, `.btsk`) & model routing | [`mod/BotTheSpire.PureCs/`](mod/BotTheSpire.PureCs/) |
| Vendored `SpireHost` observation/action bridge (MIT) | [`mod/SpireAdvisor/mod/HostSrc/`](mod/SpireAdvisor/mod/HostSrc/) |
| `SafeRegretProjector`, `PinkNoiseBank`, `SocialHawkesProcess` | [`mod/BotTheSpire/src/Brain/Dynamics/`](mod/BotTheSpire/src/Brain/Dynamics/) |
| Local `SpireGPT` banter runner & Workshop build split | [`mod/BotTheSpire/src/Voice/`](mod/BotTheSpire/src/Voice/) |
| Live Tutor, Golf Mode, Film Room & UI overlays | [`mod/BotTheSpire/src/Tutor/`](mod/BotTheSpire/src/Tutor/), [`mod/BotTheSpire/src/Ui/`](mod/BotTheSpire/src/Ui/) |
| Lean 4 formal specifications & golden conformance vectors | [`formal/lean/BotTheSpireSpec/`](formal/lean/BotTheSpireSpec/), [`formal/vectors/`](formal/vectors/) |
| Workshop IL metadata auditor (`--audit-il`) & unit tests | [`mod/BotTheSpire.PureCs.Tests/`](mod/BotTheSpire.PureCs.Tests/), [`mod/BotTheSpire.Tests/`](mod/BotTheSpire.Tests/) |
| Security, network & filesystem disclosure | [`SECURITY.md`](SECURITY.md) |
