# Bot the Spire

> **Play 2P–4P Co-op *Slay the Spire 2* solo with 1–3 RL-trained AI teammates, team up with Steam friends + AI bots, or train solo with an offline Grandmaster Live Tutor — 100% pure managed C# inside the real 3D game client.**

- **🎬 5-Minute Walkthrough Video:** https://www.youtube.com/watch?v=yngqc9YJM1Q
- **🧩 1-Click Steam Workshop (Mega Crit Scanner Approved):** https://steamcommunity.com/sharedfiles/filedetails/?id=3864044787

**Bot the Spire** (`v0.9.5`) runs entirely in-process on .NET 9 (`System.Numerics.Vector<float>` SIMD) with **zero Python, zero external binaries, zero `Process.Start`, zero OS shell launch calls, zero P/Invokes, zero `System.Reflection.Emit`, zero `System.Runtime.Loader`, and zero `unsafe` blocks** in Steam Workshop builds. Supports *Slay the Spire 2* `v0.115.0`, `v0.114.0`, and `v0.111.1`.

---

## 🔍 Audit This Mod in 60 Seconds (With Your AI or ILSpy)

This public repository contains **100% of the source code** compiled into the Steam Workshop and GitHub Release `BotTheSpire.dll`. There is no obfuscation, no hidden submodule, no native library, and no auto-downloaded code.

### Repository Map

```text
.
├── README.md                         # Overview, audit guide & install instructions
├── ARCHITECTURE.md                   # 30-second walkthrough, diagram, benchmarks & latencies
├── SECURITY.md                       # Complete security, network & filesystem disclosure
├── LICENSE                           # MIT license (BotTheSpire)
├── CHANGELOG.md                      # Player-facing release history
├── VERSION                           # Single-source SemVer string
├── mod/
│   ├── BotTheSpire/
│   │   ├── BotTheSpire.csproj        # WorkshopBuild=true strips DevApi, HttpLlmVoice, Emit & unsafe
│   │   ├── BotTheSpire.json          # STS2 mod manifest (has_dll=true, has_pck=false, zero extra DLLs)
│   │   ├── scripts/build_docker.sh   # Deterministic multi-version .NET 9 Docker build
│   │   └── src/                      # Mod UI, multiplayer sync, Tutor, telemetry & Harmony patches
│   ├── BotTheSpire.PureCs/           # Pure managed C# SIMD runners (.btsm, .sgpt, .btsk) & tokenizer
│   ├── BotTheSpire.Tests/            # xUnit test suite (incl. WorkshopHygieneUnitTests)
│   ├── BotTheSpire.PureCs.Tests/     # Static IL scanner (--audit-il) & Harmony ABI verifier
│   └── SpireAdvisor/                 # Vendored YuuLuo/spire-advisor HostSrc + MIT LICENSE
├── formal/                           # Lean 4 formal proofs (0 sorry, 0 axioms) & JSON conformance vectors
└── docs/
    ├── assets/                       # Benchmark charts referenced by README & ARCHITECTURE
    └── handbook/troubleshooting.md   # Crash recovery, Safe Mode & log collection guide
```

### Quick Automated Audit (One-Liner)

```bash
# 1. Run pure-C# unit tests (includes WorkshopHygieneUnitTests verifying csproj exclusions)
dotnet test mod/BotTheSpire.Tests/BotTheSpire.Tests.csproj --configuration Release

# 2. Run the static IL metadata audit + Harmony ABI audit on any compiled BotTheSpire.dll
#    Verifies: 0 P/Invokes, 0 Process.Start, 0 OS shell launches, 0 System.Net.*,
#              0 System.Reflection.Emit, 0 System.Runtime.Loader
dotnet run --project mod/BotTheSpire.PureCs.Tests/BotTheSpire.PureCs.Tests.csproj --configuration Release -- \
  --audit-il path/to/BotTheSpire.dll
```

You can also open `BotTheSpire.dll` directly in **ILSpy** or **dnSpy**, or point any coding assistant at `mod/BotTheSpire/src/`, `mod/BotTheSpire.PureCs/`, and [SECURITY.md](SECURITY.md).

### About Model Files (`.btsm`, `.sgpt`, `.btsk`)

The bundled neural network weights are **pure numeric tensor data** parsed by our managed C# readers in `mod/BotTheSpire.PureCs/`:

- **`.btsm`** — Flat graph + `float32`/`int8` weights for SpireNet gameplay policies (`IRONCLAD-COOP-exp3-v869.btsm` ~39 MB + 6 lazy-loaded 1P Solo Specialists `SOLO-*-S*.btsm` ~37–39 MB each).
- **`.sgpt`** — Quantized `Q8_0` weights + pruned 16k vocab for optional local teammate banter (`spiregpt-135m-q8_0-v11.sgpt` ~118 MB).
- **`.btsk`** — Tiny embedded CNN weights (~1.6 MB, 83 classes) for map-doodle recognition (`sketch_cnn_v2.btsk`).

Zero pickled Python, zero ONNX Runtime native libraries, and zero executable code exist inside any model file. See **[ARCHITECTURE.md](ARCHITECTURE.md)** for a 30-second walkthrough of the full 4-part local stack and runtime latencies.

---

## Install

### Option 1: Steam Workshop (Recommended — 1 Click)

Subscribe to [**Bot the Spire** on the *Slay the Spire 2* Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3864044787) (Early Access — **Approved** by Mega Crit's automated Steam Workshop security scanner). Steam handles installation and updates automatically.

### Option 2: Manual GitHub Release Install

1. Download the release archive and `SHA256SUMS.txt` from the [GitHub Releases page](https://github.com/andrew-erlanger/BotTheSpire/releases).
2. Verify the archive hash (and optionally check the URL/hash on VirusTotal):
   - **macOS / Linux:** `shasum -a 256 -c SHA256SUMS.txt` (or `sha256sum -c SHA256SUMS.txt`)
   - **Windows (PowerShell):** `Get-FileHash .\BotTheSpire-*.zip -Algorithm SHA256`
3. Extract the `BotTheSpire/` folder into your STS2 `mods/` directory:
   - **Windows:** `<Steam>/steamapps/common/Slay the Spire 2/mods/BotTheSpire/`
   - **macOS:** `~/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/MacOS/mods/BotTheSpire/`
   - **Linux / Steam Deck:** `<Steam>/steamapps/common/Slay the Spire 2/mods/BotTheSpire/`

### Option 3: Build From Source (Deterministic Docker Build)

We **never** redistribute Mega Crit's game assemblies. To compile `BotTheSpire.dll` yourself against your own licensed Steam install of *Slay the Spire 2* (using `mcr.microsoft.com/dotnet/sdk:9.0`):

```bash
# Place your own publicized sts2.publicized.dll, GodotSharp.dll, and 0Harmony.dll in:
#   .local/sts2-refs/refs-{v0115,v0114,v0111}/   (+ vocab/)
WORKSHOP_BUILD=1 ALLOW_UNPINNED_HOSTSRC=1 bash mod/BotTheSpire/scripts/build_docker.sh
```

Output DLLs are written deterministically to `mod/BotTheSpire/dist/BotTheSpire-Workshop-v0115/`, `v0114/`, and `v0111/`.

---

## Benchmarks (Ascension 10, Greedy EMA)

Measured in headless deterministic simulation on frozen seed panels (`PureCsEngine` CPU SIMD median `35.0 ms` / p95 `55.4 ms`):

| Mode | Model | Ascension | Seed Panel | Win Rate |
| :--- | :--- | :---: | :---: | :---: |
| **4P Co-op** | `IRONCLAD-COOP-exp3-v869.btsm` *(trained by BotTheSpire)* | A10 | `n = 64` paired frozen seeds | **92.2%** (`59/64`) |
| **1P Solo (6 Specialists)** | `SOLO-*-S*.btsm` *(upstream [`YuuLuo/spirenet`](https://github.com/YuuLuo/spirenet) `v2.1` MIT checkpoints, converted to `.btsm` & lazy-loaded)* | A10 | `n = 96` Panel-B (`16/class`) | **88.5%** (`85/96`) · **92.5%** ex-Fool (`74/80`) |

*Per-class 1P Solo A10 (`n = 16` each): Silent `16/16` (`100.0%`), Ironclad `15/16` (`93.8%`), Defect `15/16` (`93.8%`), Regent `14/16` (`87.5%`), Necrobinder `14/16` (`87.5%`), Fool `11/16` (`68.8%`). Co-op zero-shot slices: 3P A10 `81.2%` (`26/32`), 2P A10 `46.9%` (`15/32`). Full charts & honest Dread Mode stress tests: **[ARCHITECTURE.md](ARCHITECTURE.md#benchmarks-ascension-10-greedy-ema)**.*

![1P Solo Class Specialists — Ascension 10 Win Rate](docs/assets/bench_solo_specialists.png)

---

## Security & Privacy

See **[SECURITY.md](SECURITY.md)** for the complete, verified list of what this mod does and does not do — including the sole opt-in outbound HTTP call (Bug Report `Send`) and every directory touched on disk.

---

## Credits & Prior Art

BotTheSpire is an **unofficial, open-source community mod** and is **not affiliated with, endorsed by, or supported by Mega Crit**. We gratefully build upon the following open-source projects, datasets, and toolchains:

| Project / Asset | Role in BotTheSpire | License |
| :--- | :--- | :--- |
| **[`YuuLuo/spire-advisor`](https://github.com/YuuLuo/spire-advisor)** | `SpireHost` (`HostSrc`) observation encoder, vocabulary & action bridge (vendored under `mod/SpireAdvisor/`) | MIT ([LICENSE](mod/SpireAdvisor/LICENSE)) |
| **[`YuuLuo/spirenet`](https://github.com/YuuLuo/spirenet)** | Entity-Graph Transformer architecture, observation schema, **and all 6 shipped 1P Solo Class Specialist (`v2.1`) checkpoints** (converted to `.btsm`) | MIT |
| **[`pardeike/Harmony` (`Lib.Harmony`)](https://github.com/pardeike/Harmony)** | Runtime C# IL patching library (`0Harmony.dll`, provided by your STS2 install — never redistributed) | MIT |
| **Mega Crit — *Slay the Spire 2*** | Base game, assets & APIs (`sts2.dll`, provided by your licensed Steam install — never redistributed) | Proprietary (Mega Crit) |
| **[Godot Engine 4](https://godotengine.org/) (`GodotSharp`)** | Underlying game engine & C# bindings (`GodotSharp.dll`, provided by your STS2 install) | MIT |
| **[.NET 9 Runtime & SDK](https://dotnet.microsoft.com/)** | Managed C# runtime & `System.Numerics.Vector<float>` SIMD execution | MIT |
| **[Lean 4](https://lean-lang.org/)** | Formal verification toolchain for the `formal/` policy & gate specs | Apache-2.0 |
| **[`HuggingFaceTB/SmolLM2-135M-Instruct`](https://huggingface.co/HuggingFaceTB/SmolLM2-135M-Instruct)** & **[`Qwen/Qwen2.5-32B-Instruct-AWQ`](https://huggingface.co/Qwen/Qwen2.5-32B-Instruct-AWQ)** | Base backbone & distillation teacher for optional offline `SpireGPT` teammate banter (`.sgpt`) | Apache-2.0 |
| **[Google `Quick, Draw!`](https://github.com/googlecreativelab/quickdraw-dataset)** | Stroke dataset used to train the embedded map-doodle recognizer (`sketch_cnn_v2.btsk`) | CC-BY 4.0 |
| **[xUnit](https://xunit.net/) & [Microsoft.NET.Test.Sdk](https://github.com/microsoft/vstest)** | Unit testing packages used strictly in `mod/BotTheSpire.Tests/` (never shipped in mod DLLs) | Apache-2.0 / MIT |

BotTheSpire itself is released under the **MIT License** — see [LICENSE](LICENSE).
