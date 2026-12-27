/-!
# TutorVisibility — Formal Specification of `TutorScopeState.cs` & `TutorBarVisibility.cs`

Models the run-scoped Live Tutor override state machine, sticky per-run visibility latch,
Spire Dojo seed Continue memory, and Solo Command Center bar visibility contract:
- During any active 1P solo run (`inRun = true`, `statusPillVisible = false`), the slim
  collapsed Command Center bar stays visible unconditionally (`shouldShowSoloTutorPill = true`)
  so players can never lose access to the Tutor toggle, Options, or Bug Report button —
  even when Live Tutor is OFF and never enabled in the run.
- Pure vanilla singleplayer runs with global Tutor OFF still keep Live Tutor itself disabled
  (`isEffectivelyEnabled = false`, `wasTutorActiveInCurrentRun = false`).
- Returning to Main Menu clears the sticky latch, run override, and pending Dojo flag so
  Main Menu and the next run never disagree with global config.
- Out-of-run (`inRun = false`) and Co-op (`statusPillVisible = true`) always hide the solo bar.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.TutorVisibility

/-- Exact mirror of `TutorScopeState` fields. -/
structure ScopeState where
  runTutorOverride : Option Bool
  pendingDojoTutor : Bool
  activeDojoSeed : Option String
  wasTutorActiveInCurrentRun : Bool
  deriving Repr, DecidableEq, BEq

/-- Initial state matching `new TutorScopeState()`. -/
def ScopeState.initial : ScopeState :=
  { runTutorOverride := none
    pendingDojoTutor := false
    activeDojoSeed := none
    wasTutorActiveInCurrentRun := false }

/-- Exact mirror of `TutorScopeState.IsEffectivelyEnabled`. -/
def isEffectivelyEnabled (s : ScopeState) (globalTutorWhatIfMode : Bool) : Bool :=
  s.runTutorOverride.getD globalTutorWhatIfMode

/-- Exact mirror of `TutorScopeState.MarkTutorActiveInCurrentRun`. -/
def markTutorActiveInCurrentRun (s : ScopeState) : ScopeState :=
  { s with wasTutorActiveInCurrentRun := true }

/-- Exact mirror of `TutorScopeState.NormalizeSeed`. -/
def normalizeSeed (seed : Option String) : Option String :=
  match seed with
  | none => none
  | some raw =>
      let trimmed := raw.trimAscii.toString
      if trimmed.isEmpty then none else some trimmed

/-- ASCII case-insensitive equality matching `StringComparison.OrdinalIgnoreCase` for seeds. -/
def seedsMatch (runSeed persistedSeed : Option String) : Bool :=
  match normalizeSeed runSeed, normalizeSeed persistedSeed with
  | some a, some b => a.toLower == b.toLower
  | _, _ => false

/-- Exact mirror of `TutorScopeState.SetRunTutorOverride`. -/
def setRunTutorOverride (s : ScopeState) (val : Option Bool) : ScopeState :=
  { s with
    runTutorOverride := val
    wasTutorActiveInCurrentRun :=
      if val == some true then true else s.wasTutorActiveInCurrentRun }

/-- Exact mirror of `TutorScopeState.StagePendingDojoTutor`. -/
def stagePendingDojoTutor (_s : ScopeState) : ScopeState :=
  { runTutorOverride := none
    pendingDojoTutor := true
    activeDojoSeed := none
    wasTutorActiveInCurrentRun := false }

/-- Exact mirror of `TutorScopeState.ClearPendingDojoTutor`. -/
def clearPendingDojoTutor (s : ScopeState) : ScopeState :=
  { s with pendingDojoTutor := false }

/-- Exact mirror of `TutorScopeState.OnRunStarted(runSeed, persistedDojoSeed, isSoloRun)`. -/
def onRunStarted
    (s : ScopeState)
    (runSeed : Option String)
    (persistedDojoSeed : Option String)
    (isSoloRun : Bool) : ScopeState × Bool :=
  let normRun := normalizeSeed runSeed
  if s.pendingDojoTutor then
    ( { runTutorOverride := some true
        pendingDojoTutor := false
        activeDojoSeed := normRun
        wasTutorActiveInCurrentRun := true },
      true )
  else if isSoloRun && seedsMatch normRun persistedDojoSeed then
    ( { runTutorOverride := some true
        pendingDojoTutor := false
        activeDojoSeed := normRun
        wasTutorActiveInCurrentRun := true },
      true )
  else
    ( { runTutorOverride := none
        pendingDojoTutor := false
        activeDojoSeed := none
        wasTutorActiveInCurrentRun := false },
      false )

/-- Exact mirror of `TutorScopeState.OnRunEnded`. -/
def onRunEnded (s : ScopeState) : ScopeState :=
  { s with
    runTutorOverride := none
    activeDojoSeed := none
    wasTutorActiveInCurrentRun := false }

/-- Exact mirror of `TutorScopeState.OnReturnedToMainMenu`. -/
def onReturnedToMainMenu (_s : ScopeState) : ScopeState :=
  { runTutorOverride := none
    pendingDojoTutor := false
    activeDojoSeed := none
    wasTutorActiveInCurrentRun := false }

/-- Exact mirror of `TutorScopeState.OnGlobalSettingChanged`. -/
def onGlobalSettingChanged (s : ScopeState) : ScopeState :=
  { s with
    runTutorOverride := none
    pendingDojoTutor := false
    activeDojoSeed := none }

/-- Exact mirror of `TutorBarVisibility.ShouldShowSoloTutorPill`.
During any active 1P solo run (`inRun = true`, `statusPillVisible = false`), the slim
Solo Command Center bar stays visible unconditionally (even when Tutor is OFF) so players
can never lose access to the Tutor toggle, Options, or Bug Report button. -/
def shouldShowSoloTutorPill
    (inRun : Bool)
    (statusPillVisible : Bool)
    (_tutorEffectivelyEnabled : Bool)
    (_tutorWasActiveThisRun : Bool) : Bool :=
  inRun && !statusPillVisible

/-- Exact mirror of `TutorBarVisibility.FormatSoloTutorToggleLabel`. -/
def formatSoloTutorToggleLabel (tutorEffectivelyEnabled : Bool) : String :=
  if tutorEffectivelyEnabled then "🎓 Tutor: ON" else "🎓 Tutor: OFF"

/-- Combined helper evaluating Solo Tutor pill visibility for a given `ScopeState`. -/
def pillVisibleFor
    (s : ScopeState)
    (inRun : Bool)
    (statusPillVisible : Bool)
    (globalTutorWhatIfMode : Bool) : Bool :=
  shouldShowSoloTutorPill
    inRun
    statusPillVisible
    (isEffectivelyEnabled s globalTutorWhatIfMode)
    s.wasTutorActiveInCurrentRun

/--
**Theorem (`toggle_off_never_strands_solo_user`)**:
Whenever Tutor was active in a Solo run (`inRun = true`, `statusPillVisible = false`),
toggling Tutor OFF (`setRunTutorOverride s (some false)`) keeps `shouldShowSoloTutorPill = true`
so a 1-click toggle back ON is ALWAYS reachable!
-/
theorem toggle_off_never_strands_solo_user
    (s : ScopeState) (globalTutor : Bool)
    (hActive : s.wasTutorActiveInCurrentRun = true) :
    let sOff := setRunTutorOverride s (some false)
    let sBackOn := setRunTutorOverride sOff (some true)
    isEffectivelyEnabled sOff globalTutor = false ∧
    pillVisibleFor sOff true false globalTutor = true ∧
    isEffectivelyEnabled sBackOn globalTutor = true ∧
    pillVisibleFor sBackOn true false globalTutor = true := by
  simp [setRunTutorOverride, isEffectivelyEnabled, pillVisibleFor,
    shouldShowSoloTutorPill, hActive]

/-- Corollary: Launching Spire Dojo and immediately toggling OFF never strands the player. -/
theorem dojo_launch_toggle_off_keeps_pill
    (s : ScopeState) (runSeed persistedSeed : Option String) (globalTutor : Bool) :
    let sStaged := stagePendingDojoTutor s
    let sStarted := (onRunStarted sStaged runSeed persistedSeed true).1
    let sOff := setRunTutorOverride sStarted (some false)
    pillVisibleFor sOff true false globalTutor = true ∧
    isEffectivelyEnabled sOff globalTutor = false := by
  simp [stagePendingDojoTutor, onRunStarted, setRunTutorOverride,
    pillVisibleFor, shouldShowSoloTutorPill, isEffectivelyEnabled]

/--
**Theorem (`solo_bar_always_visible_in_run`)**:
During any active 1P solo run (`inRun = true`, `statusPillVisible = false`),
`shouldShowSoloTutorPill = true` regardless of global Tutor config or prior activation —
so players can never lose access to the Tutor toggle, Options, or Bug Report button.
-/
theorem solo_bar_always_visible_in_run
    (s : ScopeState) (globalTutor : Bool) :
    pillVisibleFor s true false globalTutor = true := by
  simp [pillVisibleFor, shouldShowSoloTutorPill]

/--
**Theorem (`pure_vanilla_tutor_stays_disabled`)**:
When Tutor was never enabled globally (`globalTutor = false`) or in-run
(`runTutorOverride = none`, `wasTutorActiveInCurrentRun = false`),
Live Tutor stays disabled while the solo bar visibility tracks `inRun && !statusPillVisible`.
-/
theorem pure_vanilla_tutor_stays_disabled
    (inRun statusPillVisible : Bool) :
    isEffectivelyEnabled ScopeState.initial false = false ∧
    ScopeState.initial.wasTutorActiveInCurrentRun = false ∧
    pillVisibleFor ScopeState.initial inRun statusPillVisible false = (inRun && !statusPillVisible) := by
  simp [ScopeState.initial, pillVisibleFor, shouldShowSoloTutorPill, isEffectivelyEnabled]

/-- Corollary: Starting a normal (non-Dojo, non-matching-seed) run with global OFF keeps Tutor disabled while keeping the solo bar visible. -/
theorem pure_vanilla_run_start_keeps_tutor_disabled_and_bar_visible
    (s : ScopeState) (runSeed persistedSeed : Option String)
    (isSoloRun : Bool)
    (hNoPending : s.pendingDojoTutor = false)
    (hNoMatch : seedsMatch (normalizeSeed runSeed) persistedSeed = false) :
    let sStarted := (onRunStarted s runSeed persistedSeed isSoloRun).1
    isEffectivelyEnabled sStarted false = false ∧
    sStarted.wasTutorActiveInCurrentRun = false ∧
    pillVisibleFor sStarted true false false = true := by
  simp [onRunStarted, hNoPending, hNoMatch, pillVisibleFor,
    shouldShowSoloTutorPill, isEffectivelyEnabled]

/-- Out-of-run (`inRun = false`) and Co-op (`statusPillVisible = true`) always hide the solo bar. -/
theorem out_of_run_or_coop_hides_solo_bar
    (s : ScopeState) (globalTutor : Bool) :
    pillVisibleFor s false false globalTutor = false ∧
    pillVisibleFor s false true globalTutor = false ∧
    pillVisibleFor s true true globalTutor = false := by
  simp [pillVisibleFor, shouldShowSoloTutorPill]

/--
**Theorem (`main_menu_reset_restores_global_truth`)**:
Returning to Main Menu clears the sticky latch, run override, pending Dojo flag, and
active Dojo seed so Main Menu and any subsequent normal run agree 100% with global config.
-/
theorem main_menu_reset_restores_global_truth
    (s : ScopeState) (globalTutor : Bool) :
    let sMenu := onReturnedToMainMenu s
    sMenu.runTutorOverride = none ∧
    sMenu.pendingDojoTutor = false ∧
    sMenu.activeDojoSeed = none ∧
    sMenu.wasTutorActiveInCurrentRun = false ∧
    isEffectivelyEnabled sMenu globalTutor = globalTutor := by
  simp [onReturnedToMainMenu, isEffectivelyEnabled]

/-- Corollary: After returning to Main Menu, starting a normal run inherits `globalTutor` faithfully. -/
theorem main_menu_then_normal_run_inherits_global
    (s : ScopeState) (runSeed persistedSeed : Option String)
    (isSoloRun globalTutor : Bool)
    (hNoMatch : seedsMatch (normalizeSeed runSeed) persistedSeed = false) :
    let sMenu := onReturnedToMainMenu s
    let sNext := (onRunStarted sMenu runSeed persistedSeed isSoloRun).1
    isEffectivelyEnabled sNext globalTutor = globalTutor ∧
    sNext.wasTutorActiveInCurrentRun = false := by
  simp [onReturnedToMainMenu, onRunStarted, hNoMatch, isEffectivelyEnabled]

end BotTheSpireSpec.TutorVisibility
