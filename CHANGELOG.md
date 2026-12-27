# Changelog

All notable changes to this project will be documented in this file.

## [Unreleased]

### Added
- **Dread Mode Multiplayer + AI Bots (`v0.115.0` / `v0.114.0`)**: BotHub → `👥 Host Friends + AI Bots` → native `Host` → `Dread` now binds the AI Squad panel to STS2's dedicated `NDreadScreen` lobby (A10 locked, act Dominions). Add / remove / configure 1–3 bots next to Steam friends; bots auto-ready and embark through the vanilla Dread `BeginRunForAllPlayers` path (seed, A10, and the empty modifier list stay untouched). The panel slides clear of Dread's Info / win-streak / score controls and steps aside while the Dread disclaimer is open.
- **Solo Dread + AI Squad**: A `☠ Dread` / `⚔ Standard` switch on the Solo + AI Squad panel opens the singleplayer `NDreadScreen` with your staged squad carried over; Embark launches a `GameMode.Dread` A10 AI party run (`DreadRunModel` Dominions + Ascender's Bane per act). Saved Dread AI runs are tagged `☠ Dread` in BotHub.
- `v0.111.1` has no Dread Mode: every Dread entry point compiles to a no-op there.

## [0.2.2] - 2026-12-18

### Added
- **Unified Tabbed Control Deck + `📸 Clip` button (`Squad · Tutor · 🎬 · 👁`)**: Single compact draggable ribbon that opens expanded on run start, with 1-click clip capture (`F9`) and recent clips right inside `🎬`.
- **70.8% 1P Solo Grandmaster (`SOLO-UNIVERSAL-exp5.btsm`)**: Party-size-aware model routing automatically serves all 6 classes in 1P Solo / Spire Dojo via `SOLO-UNIVERSAL-exp5`, while keeping 2P–4P Co-op on `IRONCLAD-COOP-exp3-v869` (`92.2%`).
- **Distinct Per-Seat Player Colors**: 4 distinct player colors (Orchid, Gold, Sky, Emerald) mapped 1-to-1 across map doodles, Map Color Legend, Deck rows, speech bubbles, superlatives, and lobby — even with duplicate classes.
- **Cyber Neon-Red `👁 Shinigami Eyes` (`F7`)**: Center-top translucent neural flow strip (animated L0→L7 activation wave, 8×8 head grid, 51-bin HL-Gauss waveform) plus persistent neon-red `#FF003C` scan reticles and α-tags over cards & enemies, live on Pure-C# and Local ONNX.
- **F8 Dev-Only Debug Screenshot & Freehand Annotator**: Dev builds support `F8` screen freeze, freehand drawing, and `latest.png` + `latest.json` export (strictly stripped from Steam Workshop / playtest builds).

### Changed
- **Deck UI & Tutor Tab Polish**: Crisp 45° octagonal buttons on Wait/Go!/Deck/F5, dropped deck footer, progressive-disclosure Tutor tab, and Free Chat feature-flagged `OFF` by default for crisp tactical banter.
- **Playtest Packager (`package_playtest.sh`)**: Bundles both `IRONCLAD-COOP-exp3-v869.btsm` and `SOLO-UNIVERSAL-exp5.btsm` (+ `.meta.json`) alongside `spiregpt-135m-q8_0-v11.sgpt` in Standalone Full zips.

### Fixed
- **Honest Joint Enemy-Target Pills**: Targeting pills display true joint `P(card, target)` scores (`⚠ X%` on suboptimal targets instead of fake Gold `★`).
- **Golf Mode No-Op Defend Grace**: Skipping zero-effect pure-Block cards when incoming damage ≤ Block scores `★ Best` (`0.0pp`) with zero accuracy penalty.
- **Shop Tutor Sync**: Live Tutor highlight boxes re-anchor onto shop items in 1 frame when opening/closing the merchant inventory.
- **Exit → Resume Floor Skip & Reroll**: Resuming a saved run no longer advances a floor or re-rolls the combat encounter.
- **Grounded Tutor Explanations**: Local SpireGPT-135M output never overwrites grounded tactical explanations (`[H]`).
