# Bot the Spire — Architecture Overview

## 30-Second Walkthrough

- **In-Process Engine (Zero External Processes):**
  - **`SpireHost`** ([`YuuLuo/spire-advisor`](https://github.com/YuuLuo/spire-advisor), MIT): reads STS2's live game state into a clean structured snapshot and executes legal game actions without duplicating engine logic.
  - **`Harmony`** ([`Lib.Harmony`](https://github.com/pardeike/Harmony)): patches STS2 C# methods at runtime inside the game process to mount UI overlays, route virtual-bot co-op packets over native Steam/ENet, and intercept choices for Golf Mode / Mulligan.
  - **Pure C# `SIMD` (`BotTheSpire.PureCs`):** runs neural matrix math directly on CPU vector registers (`System.Numerics.Vector<float>`) inside STS2's `.NET 9` runtime — `0.32 ms` p50 / `1.40 ms` p95 main-thread tick; policy runs off-thread (`35.0 ms` p50 / `55.4 ms` p95).
  - **Steam Workshop Hygiene:** `0` Python, `0` EXEs, `0` P/Invokes, `0` `Process.Start`, `0` `Reflection.Emit`, `0` `unsafe` (`3/3` IL Audit CLEAN across `v0.115.0`, `v0.114.0`, `v0.111.1`).
- **4 Local Models (Pure Numeric Weights — Zero Executable Code):**
  - **`SpireNet` — Entity-Graph Transformer** (architecture & 6 solo checkpoints from [`YuuLuo/spirenet`](https://github.com/YuuLuo/spirenet), MIT): embeds every card, enemy, relic, potion, orb, teammate seat, map node & option as a typed entity token with relational graph edges (`edges` / `rel` attention biases) and outputs dual **Policy** (masked legal-action logits) + **Value** (calibrated `P(win)`) heads.
    - **4P Co-op (`~39 MB`, trained by Bot the Spire on 1× RTX 4090):** `IRONCLAD-COOP-exp3-v869.btsm` — warm-started from YuuLuo's solo Ironclad checkpoint and trained for 4P A10 (**`92.2%–100%`**); sees teammate HP/intents, Campfire `Mend`, `Smart Yield`, loot & map votes.
    - **6 Solo Class Specialists (`~38 MB` ea., upstream `YuuLuo/spirenet` `v2.1` MIT checkpoints converted to `.btsm` & lazy-loaded):** 1P A10 (**`88.5%`** overall / **`92.5%`** ex-Fool); powers 1P Live Tutor, BTS Dojo & Golf Mode.
    - *Caveat:* Not trained on Dread or Custom Deck modifiers (e.g. Sealed Deck) yet.
  - **Map Doodles (`SketchCNN`, `~1.6 MB` embedded, 83 classes):** Lightweight CNN trained on Google `Quick, Draw!` + STS2 map doodles (**`3.39 ms` p95**); classifies player strokes → semantic tags (bots also draw back on the map & banter via `SpireGPT`).
  - **Local Banter LLM (`SpireGPT`, `~118 MB` `Q8_0` 135M):** In-process C# decode (**`109.6 tok/s`**, async background thread, no API keys). *(Optional BYO local Ollama endpoint exists in source/Standard build only; stripped from Workshop.)*
  - **Personality & Verified Logic:**
    - `SafeRegretProjector` (`T`, `ε` regret cap), `1/f` mood drift, Hawkes banter pacing, squad chemistry.
    - **Lean 4 specs (`0` `sorry`, 12 specs, 214 theorems, 420 conformance vectors):** proves Tutor display/masking/regret rules; `--audit-il` separately verifies Workshop binary safety.
- **Privacy & Net:** Public game state only (no seed/draw peeking), `0` background telemetry, native Steam/ENet co-op, 1 opt-in `Bug` button (`<= 10 MB` redacted zip, 30-day auto-delete) → **[SECURITY.md](SECURITY.md)**.

---

## Prior Art & Attribution ("Before vs. After")

Bot the Spire stands directly on prior open-source work — especially **[`YuuLuo/spire-advisor`](https://github.com/YuuLuo/spire-advisor)** and **[`YuuLuo/spirenet`](https://github.com/YuuLuo/spirenet)** (both MIT). To keep credit 100% unambiguous and never claim upstream work as our own:

| Layer | Before — Upstream Prior Art (NOT Ours) | After — Original Work Built in Bot the Spire |
| :--- | :--- | :--- |
| **Game Bridge & Hooks** | **[`YuuLuo/spire-advisor`](https://github.com/YuuLuo/spire-advisor) (`SpireHost`, MIT):** STS2 observation/action bridge (vendored under `mod/SpireAdvisor/` with MIT `LICENSE`) + original 1P live-advisor concept; **[`pardeike/Harmony`](https://github.com/pardeike/Harmony) (MIT)** for IL patching | **Co-op & Full In-Game UX:** Virtual AI seats over native Steam/ENet, `Smart Yield`, Golf Mode + Mulligan, Per-Surface Toggles, BTS Dojo, Film Room / Fumble Cards, native Settings tab, crash/bug reporter |
| **1P Solo Models (`88.5%` A10)** | **[`YuuLuo/spirenet`](https://github.com/YuuLuo/spirenet) `v2.1` (MIT):** All **6 shipped Solo Class Specialist checkpoints** (`SOLO-*-S*.btsm`) + Entity-Graph Transformer architecture & tokenizer (`SpireTokenizer` / `Schema`) | **Pure-C# `.btsm` Conversion & Lazy Loader:** Converted YuuLuo's 6 MIT checkpoints into `.btsm` format, lazy-loaded per class inside STS2 (`0 MB` RAM until used) |
| **4P Co-op Model (`92.2%–100%` A10)** | Upstream `v2.1` checkpoints were 1P-only with zero-initialized co-op hooks | **Trained by Bot the Spire (1× RTX 4090):** `IRONCLAD-COOP-exp3-v869.btsm` — warm-started from `IRONCLAD-S49` and trained for 2P–4P co-op via multi-class distillation + co-op PPO (`Mend`, teammate intents, simultaneous turns, shared loot/map votes) |
| **Inference Runtime** | Python / PyTorch / ONNX Runtime sidecar server | **`BotTheSpire.PureCs` (100% Pure C# SIMD):** Written from scratch in managed `.NET 9` (`0` Python, `0` EXEs, `0` P/Invokes, `0.32 ms` p50 main-thread tick, `3/3` Workshop IL CLEAN) |
| **Banter, Doodles & Personalities** | Base weights/datasets: HuggingFaceTB `SmolLM2-135M-Instruct` (Apache 2.0), `Qwen2.5-32B-AWQ`, Google `Quick, Draw!` (CC-BY 4.0) | **`SpireGPT` (135M Q8_0)** fine-tuned for STS2 co-op banter + **`SketchCNN v2`** trained on `Quick, Draw!` & STS2 map doodles + `SafeRegretProjector` / Hawkes banter / squad chemistry |
| **Verification & Safety** | Mega Crit *Slay the Spire 2* (unofficial community mod — not affiliated with Mega Crit), Godot 4, .NET 9, Lean 4 | **12 Lean 4 Formal Specs (`0` `sorry`, 214 theorems, 420 conformance vectors)** + Workshop IL/ABI Audit + Live-STS2 SRE Harness |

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

## SpireNet Model Architecture

![SpireNet Entity-Graph Transformer Architecture](docs/assets/arch_spirenet.png)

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
