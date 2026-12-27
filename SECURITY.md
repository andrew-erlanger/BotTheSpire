# Security & Privacy Disclosure

This document accurately describes every security boundary, network call, file path, and binary format used by **Bot the Spire** (`v0.9.5`, Steam Workshop build).

---

## 1. What Steam Workshop Builds Never Do

Enforced at compile time by `mod/BotTheSpire/BotTheSpire.csproj` (`-p:WorkshopBuild=true`) and verified automatically by our static metadata IL auditor (`mod/BotTheSpire.PureCs.Tests/Program.cs --audit-il`):

- **Zero background network calls & zero auto-telemetry.** Nothing is sent unless you explicitly click **`Send`** inside the in-game Bug Report modal.
- **Zero external processes or OS shell launches.** No `System.Diagnostics.Process`, no `ProcessStartInfo`, no `Godot.OS.ShellOpen` / `ShellShowInFileManager` / `CreateProcess` / `Execute` / `ExecuteWithPipe` / `Kill`, no Python, no PowerShell, no shell scripts, and no bundled executables.
- **Zero native code or P/Invokes.** No `[DllImport]`, no `NativeLibrary`, no `.exe`/`.so`/`.dylib`, and no GDExtension.
- **Zero dynamic code generation or runtime assembly loading.** No `System.Reflection.Emit` (`VocabExport.cs` and `SlotNameScan.cs` are excluded under `WORKSHOP_BUILD` and replaced by `mod/BotTheSpire/src/Compat/VocabExportWorkshopShim.cs`), no `System.Runtime.Loader` (`GameAssemblies.cs` is replaced by `mod/BotTheSpire/src/Compat/GameAssembliesWorkshopShim.cs`), no `Assembly.LoadFrom`, no `Expression.Compile`, no `ProjectSettings.LoadResourcePack`, and no Roslyn/CodeDom compilation.
- **Zero `unsafe` code blocks.** `AllowUnsafeBlocks=false` in all Workshop builds and always in `BotTheSpire.PureCs`.
- **Zero `System.Net.*` sockets or HTTP clients.** No `System.Net.Http`, `System.Net.Sockets`, `System.Net.WebSockets`, `HttpListener`, or `WebClient`.
- **Zero obfuscation and zero runtime code downloads.** All gameplay code is compiled directly from this public repository into a single readable .NET 9 assembly (`BotTheSpire.dll`).
- **Fair-play state boundary.** The AI observes only public game state visible to players via `ObsEncoder` — no RNG seed peeking or hidden draw-pile inspection.

### Dev-Only Code Stripped From Workshop Builds

The following files exist in the repository for local development/testing only and are **completely excluded** when building with `-p:WorkshopBuild=true`:

- `src/DevApi/**/*.cs` (local HTTP dev/QA test harness)
- `src/Voice/HttpLlmVoice.cs` (optional user-configured local Ollama/OpenAI URL)
- `src/Ui/DebugScreenshotOverlay.cs` & `src/Ui/DebugScreenshotAnnotator.Pure.cs` (F8 screenshot annotator)
- `SpireHost.Core/Boot/GameAssemblies.cs` (replaced by `src/Compat/GameAssembliesWorkshopShim.cs`)
- `SpireHost.Core/Engine/HostProfile.cs`
- `SpireHost.Obs/Vocab/VocabExport.cs` & `SpireHost.Obs/Vocab/SlotNameScan.cs`

---

## 2. The Sole Outbound HTTP Call (100% Opt-In)

When you explicitly click **`Send`** inside the in-game **BotTheSpire Bug Report** modal (accessible from the mod menu, Crash Recovery banner, or Safe Mode banner), the mod issues **one** HTTPS `multipart/form-data` `POST` via Godot's built-in `Godot.HttpRequest` node:

- **Endpoint:** `https://bts-bug-report-ingest-tvjzumdvka-uc.a.run.app/v1/bug-report`
- **Preview before sending:** Click **`Save Locally`** first to write and inspect the exact redacted `.zip` archive yourself.
- **Automatic redaction (`BugReportRedactor`):** Strips URL credentials, query-string secrets (`token`, `api_key`, `secret`, `auth`, `password`, etc.), `Bearer` tokens, `sk-*` keys, `custom_voice_url`, sensitive JSON keys, and OS home-directory usernames (`/Users/<name>`, `/home/<name>`, `<drive>:\Users\<name>`).
- **Hard limits & retention:**
  - Client & server cap: **`<= 10 MB`** zip (`BugReportUploadHelper.MaxUploadZipBytes`)
  - Server decompression cap: `<= 25 MB` uncompressed / `<= 64` zip entries
  - Rate limits: `5` reports/hour per IP, `200` reports/day globally
  - Automatic deletion: stored bug-report zips auto-delete after **30 days** via GCS lifecycle policy.

> **Local folder path button:** In Steam Workshop builds (`WORKSHOP_BUILD`), clicking "Copy Folder" / "Copy Cards Path" (in Film Room card export, Crash Recovery, Safe Mode, or Bug Report status actions) copies the local directory path to your clipboard via `DisplayServer.ClipboardSet(dir)` with zero OS shell calls. Source/Standard dev builds use `OS.ShellShowInFileManager(dir, true)` / `OS.ShellOpen(dir)` strictly on that local directory.

---

## 3. Multiplayer Transport

All multiplayer traffic uses **native *Slay the Spire 2* Steam/ENet networking only**. BotTheSpire opens zero custom sockets, zero relay connections, and zero external lobby servers.

---

## 4. Exact Files & Directories Touched on Disk

| Path | Purpose |
| :--- | :--- |
| **`<LocalApplicationData>/BotTheSpire/`**<br>*(Win: `%LOCALAPPDATA%\BotTheSpire` · macOS: `~/Library/Application Support/BotTheSpire` · Linux: `~/.local/share/BotTheSpire`; overridable via `BOT_THE_SPIRE_DATA_DIR`)* | Mod config (`BotTheSpire.config.json`), rotating logs (`BotTheSpire.log` / `.prev.log`, `.sre.jsonl`, `.banter.jsonl`), saved run state (`saved_ai_run.json`, `saved_dojo_run.json`, `dojo_seed.txt`), crash snapshots (`boot_error.txt`, `last_crash.txt`, `last_crash/`), local bug-report zips (`bug_reports/`), and bug-report submission history. |
| **`<GodotUserDataDir>/BotTheSpire/FumbleCards/`**<br>*(`user://BotTheSpire/FumbleCards`; fallback `<Personal>/BotTheSpire-Cards`)* | Exported Film Room summary card images, only when you save/export a card. |
| **`<Desktop>/`** | **Only** when you click **`Save Locally`** in the Bug Report modal, or as a fallback copy if an opt-in upload fails. |
| **`<GodotUserDataDir>/logs/`** *(read-only)* | Read **only** when assembling a user-triggered bug-report zip so Godot boot/crash logs are included alongside mod logs. |

*Compatibility note:* Once STS2 `v0.111.1` / `v0.114.0` support is retired, we plan to migrate mod data storage onto STS2's `ModStorage.For(...)` API (introduced in `v0.115.0`).

---

## 5. Model Files (Pure Numeric Tensors, Zero Code)

- **`.btsm`** — Flat neural network graph + `float32`/`int8` numeric tensors parsed by `BotTheSpire.PureCs.Runtime.BtsmModel` (magic-byte, version, and bounds-checked).
- **`.sgpt`** — Quantized `Q8_0` language-model weights + pruned vocabulary parsed by `BotTheSpire.PureCs.SpireGptRunner`.
- **`.btsk`** — Tiny embedded CNN weights (`sketch_cnn_v2.btsk`, 83 classes) parsed by `BotTheSpire.PureCs.SketchClassifier`.

None of these formats use Python `pickle`, native runtimes, dynamic deserializers (`BinaryFormatter`), or executable bytecode.

---

## 6. Verifying Locally & Reporting Vulnerabilities

```bash
# Run unit tests (including Workshop csproj hygiene checks)
dotnet test mod/BotTheSpire.Tests/BotTheSpire.Tests.csproj --configuration Release

# Audit any compiled BotTheSpire.dll (checks 0 P/Invokes, 0 Process, 0 OS shell launches,
#   0 System.Net.*, 0 Reflection.Emit, 0 System.Runtime.Loader)
dotnet run --project mod/BotTheSpire.PureCs.Tests/BotTheSpire.PureCs.Tests.csproj --configuration Release -- \
  --audit-il path/to/BotTheSpire.dll
```

If you discover a security or privacy issue, please open a minimal report on [GitHub Issues](https://github.com/andrew-erlanger/BotTheSpire/issues) without attaching private credentials or unredacted logs.
