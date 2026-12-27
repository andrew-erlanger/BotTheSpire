# Troubleshooting & Crash Recovery

BotTheSpire includes automatic crash recovery, Safe Mode boot rollback, and redacted log bundling so players never lose diagnostics after a crash.

## 1. Crash Recovery Banner (Main Menu)

If Slay the Spire 2 exited unexpectedly during your previous session, BotTheSpire preserves a frozen snapshot of that session under `<DataDir>/last_crash/` (including `session.active.json`, `BotTheSpire.prev.log`, `BotTheSpire.sre.prev.jsonl`, `last_crash.txt`, `boot_error.txt`, and `godot.prev.log`).

- On the next launch to the Main Menu, a top-center recovery banner appears.
- Click **Export Crash Report** to generate a redacted `bug_report_*.zip` (automatically copied to Desktop when writable, with its path placed on your clipboard).
- The frozen `last_crash/` snapshot is **not** overwritten by subsequent clean restarts, so restarting twice still preserves the crashed session's logs.

## 2. Safe Mode Boot (Mod Init Failure)

If a game patch or bad asset causes BotTheSpire initialization to throw during startup:

1. BotTheSpire writes `<DataDir>/boot_error.txt` with the full exception chain.
2. All Harmony patches are cleanly rolled back (`UnpatchAll`) so vanilla Slay the Spire 2 stays playable.
3. A minimal pure-Godot **Safe Mode** banner appears at the top of the screen with:
   - **Export Crash Zip** (safe minimal export path — touches zero STS2 internals)
   - **Open Logs Folder**
   - **Dismiss**

## 3. Game Won't Start? / Collecting Startup Crash Logs

When STS2 fails before reaching the Main Menu, collect both the Godot logs folder and the BotTheSpire data folder.

### Windows
- Press `Win+R` and open:
  - `%APPDATA%\SlayTheSpire2\logs`
  - `%LOCALAPPDATA%\BotTheSpire`
- Or run this 1-line command in **PowerShell** to zip both folders onto your Desktop:
  ```powershell
  Compress-Archive -Force -Path "$env:APPDATA\SlayTheSpire2\logs","$env:LOCALAPPDATA\BotTheSpire" -DestinationPath "$env:USERPROFILE\Desktop\bts_startup_crash.zip"
  ```

### macOS
- In Finder press `Cmd+Shift+G` and open:
  - `~/Library/Application Support/SlayTheSpire2/logs`
  - `~/Library/Application Support/BotTheSpire`
- Or run this 1-line command in **Terminal**:
  ```bash
  zip -r "$HOME/Desktop/bts_startup_crash.zip" "$HOME/Library/Application Support/SlayTheSpire2/logs" "$HOME/Library/Application Support/BotTheSpire"
  ```

### Linux / Steam Deck
- Godot logs: `~/.local/share/SlayTheSpire2/logs`
- Mod logs: `~/.local/share/BotTheSpire`

