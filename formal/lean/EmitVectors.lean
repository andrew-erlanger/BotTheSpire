import BotTheSpireSpec

/-!
# EmitVectors — AWS Cedar–Style Lean-Verified Conformance Test Vector Generator

Executes the formally verified Lean 4 specifications directly and writes deterministic,
machine-checked JSON conformance test vectors into `formal/vectors/*.json` (or a custom
output directory passed as `argv[0]`).

Every expected output in the emitted JSON is computed directly by the proved Lean 4 spec
functions — zero hand-written expected values!
-/

open BotTheSpireSpec.ManualHold
open BotTheSpireSpec.TutorVisibility
open BotTheSpireSpec.RestSiteAfk
open BotTheSpireSpec.DecisionCoverage
open BotTheSpireSpec.SafeRegret
open BotTheSpireSpec.BoardCrdt

/-! ### Minimal Deterministic JSON Emitter (zero external deps) -/

private def jsonEscape (s : String) : String :=
  s.foldl (fun acc c =>
    match c with
    | '"'  => acc ++ "\\\""
    | '\\' => acc ++ "\\\\"
    | '\n' => acc ++ "\\n"
    | '\r' => acc ++ "\\r"
    | '\t' => acc ++ "\\t"
    | _    => acc.push c) ""

private def jStr (s : String) : String := "\"" ++ jsonEscape s ++ "\""
private def jBool (b : Bool) : String := if b then "true" else "false"
private def jNat (n : Nat) : String := toString n
private def jInt (i : Int) : String := toString i
private def jOptBool : Option Bool → String
  | none   => "null"
  | some b => jBool b
private def jOptStr : Option String → String
  | none   => "null"
  | some s => jStr s

private def indentStr (n : Nat) : String := String.ofList (List.replicate n ' ')

private def jObj (ind : Nat) (fields : List (String × String)) : String :=
  if fields.isEmpty then "{}"
  else
    let inner := fields.map (fun (k, v) => indentStr (ind + 2) ++ jStr k ++ ": " ++ v)
    "{\n" ++ String.intercalate ",\n" inner ++ "\n" ++ indentStr ind ++ "}"

private def jArr (ind : Nat) (items : List String) : String :=
  if items.isEmpty then "[]"
  else
    let inner := items.map (fun v => indentStr (ind + 2) ++ v)
    "[\n" ++ String.intercalate ",\n" inner ++ "\n" ++ indentStr ind ++ "]"

private def jArrInline (items : List String) : String :=
  "[" ++ String.intercalate ", " items ++ "]"

/-! ### 1. Manual Hold Vectors (`manual_hold_vectors.json`) -/

private structure TickCase where
  id : String
  description : String
  manualHoldRequested : Bool
  isTelegraph : Bool
  inCombat : Bool
  anyHumanStillActing : Bool
  humanActedSinceHold : Bool
  nowMs : Nat
  holdUntilMs : Nat

private structure TraceCase where
  id : String
  description : String
  initial : HoldState
  events : List HoldEvent

private def holdEventToJson (ind : Nat) : HoldEvent → String
  | .Wait              => jObj ind [("type", jStr "Wait")]
  | .StartTelegraph d  => jObj ind [("type", jStr "StartTelegraph"), ("durationMs", jNat d)]
  | .Tick dt           => jObj ind [("type", jStr "Tick"), ("dt", jNat dt)]
  | .HumanCardPlay     => jObj ind [("type", jStr "HumanCardPlay")]
  | .Go                => jObj ind [("type", jStr "Go")]
  | .EndTurn           => jObj ind [("type", jStr "EndTurn")]
  | .CombatEnd         => jObj ind [("type", jStr "CombatEnd")]

private def manualHoldTickCases : List TickCase :=
  [ { id := "wait_active_no_action_zero_timeout"
      description := "User manual Wait holds indefinitely when human has not acted"
      manualHoldRequested := true, isTelegraph := false, inCombat := true
      anyHumanStillActing := true, humanActedSinceHold := false, nowMs := 5000, holdUntilMs := 0 }
  , { id := "wait_active_past_stale_timeout"
      description := "User manual Wait NEVER auto-expires even if nowMs >> holdUntilMs"
      manualHoldRequested := true, isTelegraph := false, inCombat := true
      anyHumanStillActing := true, humanActedSinceHold := false, nowMs := 99999999, holdUntilMs := 1500 }
  , { id := "wait_active_human_played_cards"
      description := "User manual Wait NEVER releases when human plays cards or drinks potions"
      manualHoldRequested := true, isTelegraph := false, inCombat := true
      anyHumanStillActing := true, humanActedSinceHold := true, nowMs := 120000, holdUntilMs := 1000 }
  , { id := "wait_releases_on_human_end_turn"
      description := "User manual Wait releases when human ends their turn (prevents deadlock)"
      manualHoldRequested := true, isTelegraph := false, inCombat := true
      anyHumanStillActing := false, humanActedSinceHold := false, nowMs := 5000, holdUntilMs := 0 }
  , { id := "wait_releases_on_combat_end"
      description := "User manual Wait releases when combat ends"
      manualHoldRequested := true, isTelegraph := false, inCombat := false
      anyHumanStillActing := true, humanActedSinceHold := false, nowMs := 5000, holdUntilMs := 0 }
  , { id := "no_hold_requested_allows_bots"
      description := "When no hold is requested, bots are never blocked"
      manualHoldRequested := false, isTelegraph := false, inCombat := true
      anyHumanStillActing := true, humanActedSinceHold := false, nowMs := 5000, holdUntilMs := 0 }
  , { id := "telegraph_active_before_expiry"
      description := "Beat 1 Telegraph holds bots before timeout and before human action"
      manualHoldRequested := true, isTelegraph := true, inCombat := true
      anyHumanStillActing := true, humanActedSinceHold := false, nowMs := 1499, holdUntilMs := 1500 }
  , { id := "telegraph_expires_at_exact_deadline"
      description := "Beat 1 Telegraph releases at exact nowMs == holdUntilMs"
      manualHoldRequested := true, isTelegraph := true, inCombat := true
      anyHumanStillActing := true, humanActedSinceHold := false, nowMs := 1500, holdUntilMs := 1500 }
  , { id := "telegraph_expires_after_deadline"
      description := "Beat 1 Telegraph releases after holdUntilMs"
      manualHoldRequested := true, isTelegraph := true, inCombat := true
      anyHumanStillActing := true, humanActedSinceHold := false, nowMs := 3200, holdUntilMs := 1500 }
  , { id := "telegraph_releases_on_human_card_play"
      description := "Beat 1 Telegraph releases immediately when human plays a card"
      manualHoldRequested := true, isTelegraph := true, inCombat := true
      anyHumanStillActing := true, humanActedSinceHold := true, nowMs := 200, holdUntilMs := 1500 }
  , { id := "telegraph_zero_deadline_no_human_action"
      description := "Beat 1 Telegraph with holdUntilMs == 0 does not time out until human acts"
      manualHoldRequested := true, isTelegraph := true, inCombat := true
      anyHumanStillActing := true, humanActedSinceHold := false, nowMs := 9999, holdUntilMs := 0 }
  , { id := "telegraph_releases_on_combat_end"
      description := "Beat 1 Telegraph releases immediately when combat ends"
      manualHoldRequested := true, isTelegraph := true, inCombat := false
      anyHumanStillActing := true, humanActedSinceHold := false, nowMs := 100, holdUntilMs := 1500 }
  ]

private def baseCombatState : HoldState :=
  { held := false, isTelegraph := false, inCombat := true
    anyHumanStillActing := true, humanActedSinceHold := false
    nowMs := 1000, holdUntilMs := 0 }

private def manualHoldTraceCases : List TraceCase :=
  [ { id := "trace_wait_long_ticks_and_card_plays_stays_held"
      description := "Wait followed by 1-hour tick and 3 card plays stays held and blocks bots"
      initial := baseCombatState
      events := [.Wait, .Tick 5000, .HumanCardPlay, .Tick 60000, .HumanCardPlay, .Tick 3600000, .HumanCardPlay] }
  , { id := "trace_wait_then_go_releases"
      description := "Wait followed by ticks, card play, then explicit Go releases cleanly"
      initial := baseCombatState
      events := [.Wait, .Tick 20000, .HumanCardPlay, .Go] }
  , { id := "trace_wait_then_end_turn_releases"
      description := "Wait followed by EndTurn releases cleanly to prevent combat deadlock"
      initial := baseCombatState
      events := [.Wait, .Tick 10000, .EndTurn] }
  , { id := "trace_wait_then_combat_end_releases"
      description := "Wait followed by CombatEnd releases cleanly"
      initial := baseCombatState
      events := [.Wait, .HumanCardPlay, .CombatEnd] }
  , { id := "trace_telegraph_times_out"
      description := "Telegraph (1500ms) holds at +1000ms and releases at +500ms more"
      initial := baseCombatState
      events := [.StartTelegraph 1500, .Tick 1000, .Tick 500] }
  , { id := "trace_telegraph_human_card_play_releases"
      description := "Telegraph (1500ms) releases immediately on HumanCardPlay"
      initial := baseCombatState
      events := [.StartTelegraph 1500, .Tick 250, .HumanCardPlay] }
  ]

private def emitManualHoldJson : String :=
  let tickJson := manualHoldTickCases.map (fun tc =>
    let rel := shouldReleaseHoldOnTick tc.manualHoldRequested tc.isTelegraph tc.inCombat
                 tc.anyHumanStillActing tc.humanActedSinceHold tc.nowMs tc.holdUntilMs
    let blk := shouldBlockAllBotCombatActions tc.manualHoldRequested tc.isTelegraph tc.inCombat
                 tc.anyHumanStillActing tc.humanActedSinceHold tc.nowMs tc.holdUntilMs
    jObj 4
      [ ("id", jStr tc.id)
      , ("description", jStr tc.description)
      , ("input", jObj 6
          [ ("manualHoldRequested", jBool tc.manualHoldRequested)
          , ("isTelegraph", jBool tc.isTelegraph)
          , ("inCombat", jBool tc.inCombat)
          , ("anyHumanStillActing", jBool tc.anyHumanStillActing)
          , ("humanActedSinceHold", jBool tc.humanActedSinceHold)
          , ("nowMs", jNat tc.nowMs)
          , ("holdUntilMs", jNat tc.holdUntilMs)
          ])
      , ("expected", jObj 6
          [ ("shouldReleaseHoldOnTick", jBool rel)
          , ("shouldBlockAllBotCombatActions", jBool blk)
          ])
      ])
  let traceJson := manualHoldTraceCases.map (fun tc =>
    let finalState := runTrace tc.initial tc.events
    jObj 4
      [ ("id", jStr tc.id)
      , ("description", jStr tc.description)
      , ("initial", jObj 6
          [ ("held", jBool tc.initial.held)
          , ("isTelegraph", jBool tc.initial.isTelegraph)
          , ("inCombat", jBool tc.initial.inCombat)
          , ("anyHumanStillActing", jBool tc.initial.anyHumanStillActing)
          , ("humanActedSinceHold", jBool tc.initial.humanActedSinceHold)
          , ("nowMs", jNat tc.initial.nowMs)
          , ("holdUntilMs", jNat tc.initial.holdUntilMs)
          ])
      , ("events", jArr 6 (tc.events.map (holdEventToJson 8)))
      , ("expected", jObj 6
          [ ("held", jBool finalState.held)
          , ("botsAllowed", jBool (botsAllowed finalState))
          , ("nowMs", jNat finalState.nowMs)
          ])
      ])
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.ManualHold")
    , ("theorems", jArrInline [jStr "wait_never_auto_expires", jStr "only_explicit_exit_releases", jStr "user_manual_hold_never_releases_on_tick"])
    , ("tickVectors", jArr 2 tickJson)
    , ("traceVectors", jArr 2 traceJson)
    ]

/-! ### 2. Tutor Visibility Vectors (`tutor_visibility_vectors.json`) -/

private inductive TutorAction where
  | StagePendingDojo
  | ClearPendingDojo
  | OnRunStarted (runSeed persistedDojoSeed : Option String) (isSoloRun : Bool)
  | SetRunOverride (val : Option Bool)
  | MarkActiveInRun
  | OnRunEnded
  | OnReturnedToMainMenu
  | OnGlobalSettingChanged

private def applyTutorAction (s : ScopeState) : TutorAction → ScopeState
  | .StagePendingDojo                => stagePendingDojoTutor s
  | .ClearPendingDojo                => clearPendingDojoTutor s
  | .OnRunStarted rs ps solo         => (onRunStarted s rs ps solo).1
  | .SetRunOverride v                => setRunTutorOverride s v
  | .MarkActiveInRun                 => markTutorActiveInCurrentRun s
  | .OnRunEnded                      => onRunEnded s
  | .OnReturnedToMainMenu            => onReturnedToMainMenu s
  | .OnGlobalSettingChanged          => onGlobalSettingChanged s

private def tutorActionToJson (ind : Nat) : TutorAction → String
  | .StagePendingDojo => jObj ind [("op", jStr "StagePendingDojo")]
  | .ClearPendingDojo => jObj ind [("op", jStr "ClearPendingDojo")]
  | .OnRunStarted rs ps solo =>
      jObj ind [("op", jStr "OnRunStarted"), ("runSeed", jOptStr rs), ("persistedDojoSeed", jOptStr ps), ("isSoloRun", jBool solo)]
  | .SetRunOverride v => jObj ind [("op", jStr "SetRunOverride"), ("value", jOptBool v)]
  | .MarkActiveInRun => jObj ind [("op", jStr "MarkActiveInRun")]
  | .OnRunEnded => jObj ind [("op", jStr "OnRunEnded")]
  | .OnReturnedToMainMenu => jObj ind [("op", jStr "OnReturnedToMainMenu")]
  | .OnGlobalSettingChanged => jObj ind [("op", jStr "OnGlobalSettingChanged")]

private structure TutorScenario where
  id : String
  description : String
  actions : List TutorAction
  globalTutor : Bool
  inRun : Bool
  statusPillVisible : Bool

private def tutorScenarios : List TutorScenario :=
  [ { id := "pure_vanilla_shows_bar_tutor_off"
      description := "Pure vanilla 1P run with global OFF keeps slim Solo Command Center bar visible with Tutor OFF"
      actions := [.OnRunStarted (some "VANILLA1") none true]
      globalTutor := false, inRun := true, statusPillVisible := false }
  , { id := "dojo_launch_shows_pill_on"
      description := "Spire Dojo launch activates Tutor and shows ON pill even with global OFF"
      actions := [.StagePendingDojo, .OnRunStarted (some "DOJO42") none true]
      globalTutor := false, inRun := true, statusPillVisible := false }
  , { id := "dojo_toggle_off_never_strands_solo_user"
      description := "Toggling Tutor OFF mid-Dojo run keeps Solo Tutor pill visible in OFF state"
      actions := [.StagePendingDojo, .OnRunStarted (some "DOJO42") none true, .SetRunOverride (some false)]
      globalTutor := false, inRun := true, statusPillVisible := false }
  , { id := "dojo_toggle_off_then_back_on"
      description := "Toggling Tutor OFF then back ON restores active Tutor and ON pill"
      actions := [.StagePendingDojo, .OnRunStarted (some "DOJO42") none true, .SetRunOverride (some false), .SetRunOverride (some true)]
      globalTutor := false, inRun := true, statusPillVisible := false }
  , { id := "vanilla_global_on_latched_then_toggled_off"
      description := "Vanilla 1P with global ON + latched active keeps pill visible after mid-run toggle OFF"
      actions := [.OnRunStarted (some "RUN99") none true, .MarkActiveInRun, .SetRunOverride (some false)]
      globalTutor := true, inRun := true, statusPillVisible := false }
  , { id := "dojo_continue_seed_match_case_insensitive"
      description := "Continue of saved Dojo run restores RunTutorOverride=true via trimmed case-insensitive seed match"
      actions := [.OnRunStarted (some "  dojo-seed-7 ") (some "DOJO-SEED-7") true]
      globalTutor := false, inRun := true, statusPillVisible := false }
  , { id := "coop_same_seed_does_not_auto_restore_dojo"
      description := "Co-op run does not auto-restore Dojo override and hides Solo pill when statusPillVisible=true"
      actions := [.OnRunStarted (some "DOJO-SEED-7") (some "DOJO-SEED-7") false]
      globalTutor := false, inRun := true, statusPillVisible := true }
  , { id := "main_menu_reset_clears_dojo_latch_and_override"
      description := "Returning to Main Menu clears sticky latch, override, and active seed"
      actions := [.StagePendingDojo, .OnRunStarted (some "DOJO42") none true, .OnReturnedToMainMenu]
      globalTutor := false, inRun := false, statusPillVisible := false }
  , { id := "main_menu_reset_then_normal_run_inherits_global_false"
      description := "After Dojo -> Main Menu -> Normal run, global=false is restored and solo bar stays visible with Tutor OFF"
      actions := [.StagePendingDojo, .OnRunStarted (some "DOJO42") none true, .OnReturnedToMainMenu, .OnRunStarted (some "NORMAL1") (some "DOJO42") true]
      globalTutor := false, inRun := true, statusPillVisible := false }
  , { id := "main_menu_backout_clears_pending_dojo"
      description := "Backing out of Character Select to Main Menu clears pending Dojo flag"
      actions := [.StagePendingDojo, .OnReturnedToMainMenu, .OnRunStarted (some "NORMAL2") none true]
      globalTutor := false, inRun := true, statusPillVisible := false }
  , { id := "global_setting_changed_clears_shadow_keeps_latch"
      description := "Editing global setting mid-run clears shadow override so new global takes effect immediately"
      actions := [.StagePendingDojo, .OnRunStarted (some "DOJO42") none true, .OnGlobalSettingChanged]
      globalTutor := false, inRun := true, statusPillVisible := false }
  , { id := "coop_status_pill_hides_solo_pill_even_when_active"
      description := "When Co-op statusPillVisible is true, Solo Tutor pill is always hidden"
      actions := [.StagePendingDojo, .OnRunStarted (some "DOJO42") none true]
      globalTutor := true, inRun := true, statusPillVisible := true }
  ]

private def emitTutorVisibilityJson : String :=
  let vecs := tutorScenarios.map (fun sc =>
    let st := sc.actions.foldl applyTutorAction ScopeState.initial
    let eff := isEffectivelyEnabled st sc.globalTutor
    let pill := pillVisibleFor st sc.inRun sc.statusPillVisible sc.globalTutor
    let label := formatSoloTutorToggleLabel eff
    jObj 4
      [ ("id", jStr sc.id)
      , ("description", jStr sc.description)
      , ("actions", jArr 6 (sc.actions.map (tutorActionToJson 8)))
      , ("query", jObj 6
          [ ("globalTutor", jBool sc.globalTutor)
          , ("inRun", jBool sc.inRun)
          , ("statusPillVisible", jBool sc.statusPillVisible)
          ])
      , ("expected", jObj 6
          [ ("runTutorOverride", jOptBool st.runTutorOverride)
          , ("pendingDojoTutor", jBool st.pendingDojoTutor)
          , ("activeDojoSeed", jOptStr st.activeDojoSeed)
          , ("wasTutorActiveInCurrentRun", jBool st.wasTutorActiveInCurrentRun)
          , ("isEffectivelyEnabled", jBool eff)
          , ("shouldShowSoloTutorPill", jBool pill)
          , ("toggleLabel", jStr label)
          ])
      ])
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.TutorVisibility")
    , ("theorems", jArrInline [jStr "toggle_off_never_strands_solo_user", jStr "solo_bar_always_visible_in_run", jStr "pure_vanilla_tutor_stays_disabled", jStr "out_of_run_or_coop_hides_solo_bar", jStr "main_menu_reset_restores_global_truth"])
    , ("vectors", jArr 2 vecs)
    ]

/-! ### 3. Rest Site AFK Decision Gate Vectors (`rest_site_afk_vectors.json`) -/

private def actionToName : RestSiteAfkAction → String
  | .Wait                       => "Wait"
  | .MarkActedAndWait           => "MarkActedAndWait"
  | .ChooseOption               => "ChooseOption"
  | .ClickProceed               => "ClickProceed"
  | .ForceEnableAndClickProceed => "ForceEnableAndClickProceed"

private def baseSnap : RestSiteAfkSnapshot :=
  { localAlive := true
    localAlreadyMarkedActed := false
    localRestInFlight := false
    roomUiReady := true
    choicesVisible := true
    totalOptionCount := 2
    enabledOptionCount := 2
    hasChosenOptionInSync := false
    proceedButtonEnabled := false
    allAliveAiBotsActed := true
    hasPendingMendTarget := false
    isTargetSelectionOpen := false
    hasBlockingOverlay := false
    hasOpenModal := false
    isMapOpen := false
    hasPendingRemoteChoices := false
    hasCardSelectInFlight := false
    canAttemptProceed := true
    isRetryBackoffActive := false
    consecutiveDispatchFailures := 0
    proceedEnableGraceElapsed := false }

private structure RestEvalCase where
  id : String
  description : String
  snapshot : RestSiteAfkSnapshot

private def restEvalCases : List RestEvalCase :=
  [ { id := "fresh_campfire_chooses_option"
      description := "Untouched campfire with 2 enabled options dispatches ChooseOption without pre-marking acted"
      snapshot := baseSnap }
  , { id := "already_acted_proceed_enabled_clicks_immediately"
      description := "Human already acted (0 opts) + ProceedButtonEnabled -> ClickProceed + mark acted on same tick"
      snapshot := { baseSnap with totalOptionCount := 0, enabledOptionCount := 0, proceedButtonEnabled := true } }
  , { id := "already_acted_in_sync_waits_for_bots_marks_acted"
      description := "Human already acted in sync (0 opts) while AI bots still acting -> MarkActedAndWait (never Wait)"
      snapshot := { baseSnap with totalOptionCount := 0, enabledOptionCount := 0, hasChosenOptionInSync := true, allAliveAiBotsActed := false } }
  , { id := "already_acted_map_open_marks_acted"
      description := "Human already acted and opened map before toggling BRB -> MarkActedAndWait immediately"
      snapshot := { baseSnap with totalOptionCount := 0, enabledOptionCount := 0, isMapOpen := true } }
  , { id := "zero_enabled_options_escapes_to_force_proceed"
      description := "Coffee Dripper + maxed deck (2 total, 0 enabled, proceed disabled) -> ForceEnableAndClickProceed"
      snapshot := { baseSnap with totalOptionCount := 2, enabledOptionCount := 0, proceedButtonEnabled := false } }
  , { id := "zero_enabled_options_proceed_enabled_clicks_proceed"
      description := "All options disabled + ProceedButton already enabled -> ClickProceed"
      snapshot := { baseSnap with totalOptionCount := 2, enabledOptionCount := 0, proceedButtonEnabled := true } }
  , { id := "dead_local_player_escapes_to_force_proceed"
      description := "Dead local player escapes cleanly to ForceEnableAndClickProceed"
      snapshot := { baseSnap with localAlive := false, proceedButtonEnabled := false } }
  , { id := "rest_in_flight_waits"
      description := "In-flight rest option selection waits cleanly"
      snapshot := { baseSnap with localRestInFlight := true } }
  , { id := "open_modal_blocks_dispatch"
      description := "Open FTUE/modal blocks campfire option dispatch"
      snapshot := { baseSnap with hasOpenModal := true } }
  , { id := "blocking_overlay_blocks_proceed"
      description := "Blocking Smith upgrade overlay prevents premature Proceed"
      snapshot := { baseSnap with localAlreadyMarkedActed := true, proceedButtonEnabled := true, hasBlockingOverlay := true } }
  , { id := "frame0_zero_options_waits_for_init"
      description := "Frame-0 with 0 options and no completion signals waits for room init"
      snapshot := { baseSnap with totalOptionCount := 0, enabledOptionCount := 0, proceedButtonEnabled := false, hasChosenOptionInSync := false } }
  , { id := "choices_hidden_ftue_waits"
      description := "Choices briefly hidden before FTUE pops waits cleanly"
      snapshot := { baseSnap with choicesVisible := false, proceedButtonEnabled := false } }
  , { id := "dispatch_failure_escape_valve_forces_proceed"
      description := "5 consecutive dispatch failures trigger escape valve to ForceEnableAndClickProceed"
      snapshot := { baseSnap with consecutiveDispatchFailures := 5, proceedButtonEnabled := false } }
  , { id := "retry_backoff_waits"
      description := "Active retry backoff below escape threshold waits"
      snapshot := { baseSnap with consecutiveDispatchFailures := 2, isRetryBackoffActive := true } }
  , { id := "marked_acted_grace_elapsed_forces_proceed"
      description := "Already marked acted + ProceedEnableGraceElapsed -> ForceEnableAndClickProceed"
      snapshot := { baseSnap with localAlreadyMarkedActed := true, proceedButtonEnabled := false, proceedEnableGraceElapsed := true } }
  , { id := "marked_acted_proceed_cooldown_waits"
      description := "Already marked acted + CanAttemptProceed=false waits on cooldown"
      snapshot := { baseSnap with localAlreadyMarkedActed := true, proceedButtonEnabled := true, canAttemptProceed := false } }
  ]

private def snapToJson (ind : Nat) (s : RestSiteAfkSnapshot) : String :=
  jObj ind
    [ ("localAlive", jBool s.localAlive)
    , ("localAlreadyMarkedActed", jBool s.localAlreadyMarkedActed)
    , ("localRestInFlight", jBool s.localRestInFlight)
    , ("roomUiReady", jBool s.roomUiReady)
    , ("choicesVisible", jBool s.choicesVisible)
    , ("totalOptionCount", jNat s.totalOptionCount)
    , ("enabledOptionCount", jNat s.enabledOptionCount)
    , ("hasChosenOptionInSync", jBool s.hasChosenOptionInSync)
    , ("proceedButtonEnabled", jBool s.proceedButtonEnabled)
    , ("allAliveAiBotsActed", jBool s.allAliveAiBotsActed)
    , ("hasPendingMendTarget", jBool s.hasPendingMendTarget)
    , ("isTargetSelectionOpen", jBool s.isTargetSelectionOpen)
    , ("hasBlockingOverlay", jBool s.hasBlockingOverlay)
    , ("hasOpenModal", jBool s.hasOpenModal)
    , ("isMapOpen", jBool s.isMapOpen)
    , ("hasPendingRemoteChoices", jBool s.hasPendingRemoteChoices)
    , ("hasCardSelectInFlight", jBool s.hasCardSelectInFlight)
    , ("canAttemptProceed", jBool s.canAttemptProceed)
    , ("isRetryBackoffActive", jBool s.isRetryBackoffActive)
    , ("consecutiveDispatchFailures", jNat s.consecutiveDispatchFailures)
    , ("proceedEnableGraceElapsed", jBool s.proceedEnableGraceElapsed)
    ]

private def aiBotCases : List (String × List AiSeatStatus) :=
  [ ("empty_ai_seats", [])
  , ("all_alive_acted", [⟨1, true, true⟩, ⟨2, true, true⟩, ⟨3, true, true⟩])
  , ("dead_unacted_bot_never_blocks", [⟨1, true, true⟩, ⟨2, false, false⟩, ⟨3, true, true⟩])
  , ("all_dead_unacted_bots_never_block", [⟨1, false, false⟩, ⟨2, false, false⟩])
  , ("one_alive_unacted_bot_still_blocks", [⟨1, true, true⟩, ⟨2, false, false⟩, ⟨3, true, false⟩])
  ]

private def resolveOptionCases : List (String × Int × List Bool × Int) :=
  [ ("proposed_enabled_selected", 1, [true, true], 0)
  , ("proposed_disabled_uses_fallback", 0, [false, true, true], 2)
  , ("proposed_skip_falls_back_to_first_enabled", -1, [false, true, false], -1)
  , ("all_disabled_returns_minus_one", 0, [false, false], 1)
  , ("empty_options_returns_minus_one", 0, [], -1)
  ]

private def emitRestSiteAfkJson : String :=
  let evalJson := restEvalCases.map (fun rc =>
    let dec := evaluate rc.snapshot
    jObj 4
      [ ("id", jStr rc.id)
      , ("description", jStr rc.description)
      , ("snapshot", snapToJson 6 rc.snapshot)
      , ("expected", jObj 6
          [ ("action", jStr (actionToName dec.action))
          , ("shouldMarkLocalActed", jBool dec.shouldMarkLocalActed)
          , ("reason", jStr dec.reason)
          ])
      ])
  let botsJson := aiBotCases.map (fun (cid, seats) =>
    let res := areAllAliveAiBotsActed seats
    let seatsJson := seats.map (fun st =>
      jObj 8 [("seatId", jNat st.seatId), ("aliveAndConnected", jBool st.aliveAndConnected), ("acted", jBool st.acted)])
    jObj 4
      [ ("id", jStr cid)
      , ("seats", jArr 6 seatsJson)
      , ("expectedAllAliveActed", jBool res)
      ])
  let optJson := resolveOptionCases.map (fun (cid, prop, flags, fall) =>
    let res := resolveOptionIndex prop flags fall
    jObj 4
      [ ("id", jStr cid)
      , ("proposedIndex", jInt prop)
      , ("optionEnabledFlags", jArrInline (flags.map jBool))
      , ("fallbackIndex", jInt fall)
      , ("expectedIndex", jInt res)
      ])
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.RestSiteAfk")
    , ("theorems", jArrInline [jStr "already_acted_never_deadlocks", jStr "dead_ai_never_blocks_proceed", jStr "zero_enabled_options_escapes_to_proceed", jStr "resolve_option_never_skips_when_enabled_exists"])
    , ("evaluateVectors", jArr 2 evalJson)
    , ("aiBotsActedVectors", jArr 2 botsJson)
    , ("resolveOptionVectors", jArr 2 optJson)
    ]

/-! ### 4. Decision Coverage Vectors (`decision_coverage_vectors.json`) -/

private def emitDecisionCoverageJson : String :=
  let dkJson := DecisionKind.all.map (fun k =>
    jObj 4
      [ ("id", jNat k.toId)
      , ("name", jStr k.toName)
      , ("isHandled", jBool (isHandled k))
      , ("isExempt", jBool (isExempt k))
      , ("evalSurface", jStr (resolveEvalSurface k).toName)
      ])
  let cskJson := CardSelectKind.all.map (fun c =>
    jObj 4
      [ ("id", jNat c.toId)
      , ("name", jStr c.toName)
      , ("isHandled", jBool (isCardSelectHandled c))
      , ("isExempt", jBool (isCardSelectExempt c))
      , ("displayLabel", jStr (formatCardSelectKindName c))
      ])
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.DecisionCoverage")
    , ("theorems", jArrInline [jStr "decision_kind_total_and_disjoint", jStr "handled_iff_non_none_surface", jStr "all_non_none_surfaces_covered", jStr "card_select_kind_total_and_disjoint"])
    , ("decisionKinds", jArr 2 dkJson)
    , ("cardSelectKinds", jArr 2 cskJson)
    ]

/-! ### 5. Safe Regret Projector Vectors (`safe_regret_vectors.json`) -/

private structure SafeRegretCase where
  id : String
  description : String
  personalityChaos : Int
  impulseTier : ImpulseTier
  head : Candidate
  tail : List Candidate

private def safeRegretCases : List SafeRegretCase :=
  [ { id := "chaos_off_clamps_huge_tilt"
      description := "ChaosOff (0) ignores +50.0 personality tilt and picks strict optimal (0 bp regret)"
      personalityChaos := 0, impulseTier := .TailSpike
      head := ⟨7200, 1000, 0, false⟩
      tail := [⟨7150, 900, 50000, false⟩, ⟨6800, 500, 90000, false⟩] }
  , { id := "safe_mode_allows_within_150bp"
      description := "Safe Mode (ChaosSubtle=1) allows tilted action with 120 bp <= 150 bp regret"
      personalityChaos := 1, impulseTier := .Calm
      head := ⟨7000, 1000, 0, false⟩
      tail := [⟨6880, 900, 1500, false⟩, ⟨6500, 500, 50000, false⟩] }
  , { id := "safe_mode_exact_150bp_boundary_allowed"
      description := "Safe Mode (ChaosSubtle=1) allows exact 150 bp (1.50pp) boundary"
      personalityChaos := 1, impulseTier := .Calm
      head := ⟨7000, 1000, 0, false⟩
      tail := [⟨6850, 800, 2000, false⟩] }
  , { id := "safe_mode_clamps_151bp_throw_even_on_tail_spike"
      description := "Safe Mode (ChaosSubtle=1) strictly clamps 151 bp (1.51pp) throw even under TailSpike + +80.0 tilt"
      personalityChaos := 1, impulseTier := .TailSpike
      head := ⟨7000, 1000, 0, false⟩
      tail := [⟨6849, 950, 80000, false⟩, ⟨5000, 200, 99000, false⟩] }
  , { id := "spicy_mode_allows_480bp_clamps_550bp"
      description := "Spicy Mode (ChaosSpicy=2, 500 bp) allows 480 bp play while clamping 550 bp throw"
      personalityChaos := 2, impulseTier := .Flavor
      head := ⟨6500, 1200, 0, false⟩
      tail := [⟨6020, 900, 2500, false⟩, ⟨5950, 800, 90000, false⟩] }
  , { id := "full_gremlin_calm_1500bp_vs_tail_spike_3000bp"
      description := "Full Gremlin Calm clamps 2000 bp play (> 1500 bp)"
      personalityChaos := 3, impulseTier := .Calm
      head := ⟨7500, 1000, 0, false⟩
      tail := [⟨6200, 800, 1000, false⟩, ⟨5500, 700, 50000, false⟩] }
  , { id := "full_gremlin_tail_spike_allows_2500bp"
      description := "Full Gremlin TailSpike (3000 bp) allows 2500 bp reckless play when sensible"
      personalityChaos := 3, impulseTier := .TailSpike
      head := ⟨7500, 1000, 0, false⟩
      tail := [⟨6200, 800, 1000, false⟩, ⟨5000, 700, 50000, false⟩] }
  , { id := "nonsensical_rejected_even_in_full_gremlin_tail_spike"
      description := "Flagged nonsensical zero-effect action is rejected even with 10 bp regret in Full Gremlin TailSpike"
      personalityChaos := 3, impulseTier := .TailSpike
      head := ⟨7000, 1000, 0, false⟩
      tail := [⟨6990, 950, 99000, true⟩, ⟨6800, 800, 1200, false⟩] }
  , { id := "tie_pwin_broken_by_higher_raw_logit"
      description := "Equal pwinBp breaks optimal tie by higher rawLogit"
      personalityChaos := 0, impulseTier := .Calm
      head := ⟨6000, 500, 10000, false⟩
      tail := [⟨6000, 1200, 0, false⟩] }
  , { id := "single_action_always_chosen"
      description := "Single legal action is always chosen with 0 regret"
      personalityChaos := 1, impulseTier := .Calm
      head := ⟨4200, 300, -500, false⟩
      tail := [] }
  , { id := "out_of_range_negative_chaos_clamps_to_zero"
      description := "Negative personalityChaos normalizes to ChaosOff (0 bp)"
      personalityChaos := -5, impulseTier := .TailSpike
      head := ⟨8000, 1000, 0, false⟩
      tail := [⟨7950, 900, 20000, false⟩] }
  , { id := "out_of_range_high_chaos_clamps_to_full_gremlin"
      description := "personalityChaos > 3 normalizes to ChaosFullGremlin (3)"
      personalityChaos := 99, impulseTier := .Calm
      head := ⟨7000, 1000, 0, false⟩
      tail := [⟨5600, 800, 5000, false⟩] }
  ]

private def candToJson (ind : Nat) (c : Candidate) : String :=
  jObj ind
    [ ("pwinBp", jNat c.pwinBp)
    , ("rawLogitMilli", jInt c.rawLogitMilli)
    , ("tiltMilli", jInt c.tiltMilli)
    , ("nonsensical", jBool c.nonsensical)
    ]

private def emitSafeRegretJson : String :=
  let vecs := safeRegretCases.map (fun sc =>
    let res := projectExactBp sc.head sc.tail sc.personalityChaos sc.impulseTier
    let allCands := sc.head :: sc.tail
    jObj 4
      [ ("id", jStr sc.id)
      , ("description", jStr sc.description)
      , ("personalityChaos", jInt sc.personalityChaos)
      , ("impulseTier", jNat sc.impulseTier.toId)
      , ("candidates", jArr 6 (allCands.map (candToJson 8)))
      , ("expected", jObj 6
          [ ("chosenIndex", jNat res.chosenIndex)
          , ("optimalIndex", jNat res.optimalIndex)
          , ("bestBp", jNat res.bestBp)
          , ("chosenBp", jNat res.chosenBp)
          , ("regretBp", jNat res.regretBp)
          , ("budgetBp", jNat res.budgetBp)
          , ("admissibleCount", jNat res.admissibleCount)
          , ("wasClamped", jBool res.wasClamped)
          ])
      ])
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.SafeRegret")
    , ("theorems", jArrInline [jStr "safe_mode_never_exceeds_ceiling", jStr "safe_subtle_hard_150bp_ceiling", jStr "chaos_off_zero_regret", jStr "nonsensical_never_chosen_over_optimal"])
    , ("vectors", jArr 2 vecs)
    ]

/-! ### 6. Board CRDT Tombstone Monotonicity Vectors (`board_crdt_vectors.json`) -/

private structure BoardCrdtCase where
  id : String
  description : String
  existing : BoardState
  incoming : BoardState

-- Base epoch: 1797200000 (2026-12-13T...) for clean readable UTC ISO timestamps in Python tests
private def t0 : Nat := 1797200000

private def boardCrdtCases : List BoardCrdtCase :=
  [ { id := "stale_review_item_blocked_by_tombstone"
      description := "Approved (tombstoned) review item NEVER resurrects from stale payload (incoming_ts < tombstone_ts)"
      existing :=
        { items := [⟨"active-1", .running, t0 + 100⟩]
          tombstones := [⟨"approved-card", t0 + 200⟩] }
      incoming :=
        { items := [⟨"approved-card", .review, t0 + 150⟩, ⟨"active-1", .running, t0 + 100⟩]
          tombstones := [] } }
  , { id := "equal_timestamp_review_item_still_blocked"
      description := "Boundary: incoming_ts == tombstone_ts is NOT strictly newer and MUST stay blocked"
      existing :=
        { items := []
          tombstones := [⟨"boundary-card", t0 + 300⟩] }
      incoming :=
        { items := [⟨"boundary-card", .review, t0 + 300⟩]
          tombstones := [] } }
  , { id := "strictly_newer_reopen_allowed"
      description := "Explicit reopen with incoming_ts > tombstone_ts succeeds and clears old tombstone"
      existing :=
        { items := []
          tombstones := [⟨"reopened-card", t0 + 300⟩] }
      incoming :=
        { items := [⟨"reopened-card", .review, t0 + 301⟩]
          tombstones := [] } }
  , { id := "absent_item_carries_forward_tombstone"
      description := "When tombstoned item is absent from incoming, tombstone is carried forward monotonically"
      existing :=
        { items := []
          tombstones := [⟨"old-win", t0 + 500⟩] }
      incoming :=
        { items := [⟨"new-card", .backlog, t0 + 600⟩]
          tombstones := [] } }
  , { id := "tombstone_merge_keeps_max_timestamp"
      description := "Merging tombstones for same ID keeps max(existing_ts, incoming_ts)"
      existing :=
        { items := []
          tombstones := [⟨"dup-tomb", t0 + 400⟩] }
      incoming :=
        { items := [⟨"other-card", .waiting, t0 + 450⟩]
          tombstones := [⟨"dup-tomb", t0 + 420⟩] } }
  , { id := "stale_waiting_and_backlog_items_blocked_by_tombstone"
      description := "Tombstone monotonicity protects all columns (waiting/backlog/review), not just review"
      existing :=
        { items := []
          tombstones := [⟨"killed-wait", t0 + 500⟩, ⟨"killed-back", t0 + 500⟩] }
      incoming :=
        { items := [⟨"killed-wait", .waiting, t0 + 400⟩, ⟨"killed-back", .backlog, t0 + 500⟩, ⟨"fresh-card", .review, t0 + 600⟩]
          tombstones := [] } }
  , { id := "mixed_stale_and_reopened_cards"
      description := "One stale card blocked + tombstone preserved while another strictly newer card reopens"
      existing :=
        { items := []
          tombstones := [⟨"stay-dead", t0 + 700⟩, ⟨"come-back", t0 + 700⟩] }
      incoming :=
        { items := [⟨"stay-dead", .review, t0 + 650⟩, ⟨"come-back", .review, t0 + 750⟩]
          tombstones := [] } }
  ]

private def boardItemToJson (ind : Nat) (it : BoardItem) : String :=
  jObj ind [("id", jStr it.id), ("col", jStr it.col.toName), ("updatedTs", jNat it.updatedTs)]

private def tombToJson (ind : Nat) (t : Tombstone) : String :=
  jObj ind [("id", jStr t.id), ("atTs", jNat t.atTs)]

private def boardStateToJson (ind : Nat) (b : BoardState) : String :=
  jObj ind
    [ ("items", jArr (ind + 2) (b.items.map (boardItemToJson (ind + 4))))
    , ("tombstones", jArr (ind + 2) (b.tombstones.map (tombToJson (ind + 4))))
    ]

private def emitBoardCrdtJson : String :=
  let vecs := boardCrdtCases.map (fun bc =>
    let res := protectBoardDecisions bc.existing bc.incoming
    jObj 4
      [ ("id", jStr bc.id)
      , ("description", jStr bc.description)
      , ("existing", boardStateToJson 6 bc.existing)
      , ("incoming", boardStateToJson 6 bc.incoming)
      , ("expected", boardStateToJson 6 res)
      ])
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.BoardCrdt")
    , ("theorems", jArrInline [jStr "tombstone_monotonic", jStr "strictly_newer_reopen_allowed"])
    , ("vectors", jArr 2 vecs)
    ]

/-! ### 7. Dojo Save Isolation Vectors (`dojo_save_vectors.json`) -/

section DojoSaveVectors
open BotTheSpireSpec.DojoSave

private def jOptPath : Option FsPath → String
  | none => "null"
  | some p => jStr p.render

private def pathOrEmpty : Option FsPath → String
  | none => ""
  | some p => p.render

private def dojoVanillaPlaceholder : FsPath := ⟨"/saves/steam/76561198000000000", "current_run.save"⟩
private def dojoDataDir : String := "/data/bts"

private def emitDojoSlotJson : List String :=
  let combos : List (Bool × Bool × Bool) :=
    [ (false, false, false), (false, false, true), (false, true, false), (false, true, true)
    , (true, false, false), (true, false, true), (true, true, false), (true, true, true) ]
  combos.map (fun (dojo, coop, mp) =>
    let slot := resolveActiveSaveSlot dojo coop mp
    let w := nativeSaveRunWriteTarget dojo dojoDataDir dojoVanillaPlaceholder
    let d := nativeDeleteTarget dojo dojoDataDir dojoVanillaPlaceholder
    jObj 4
      [ ("isSpireDojoActive", jBool dojo)
      , ("isLocalCoopAiActive", jBool coop)
      , ("isMultiplayer", jBool mp)
      , ("expected", jObj 6
          [ ("slot", jStr slot.toName)
          , ("slotId", jNat slot.toId)
          , ("shouldRedirectNativeSingleplayerSaveToDojo", jBool (shouldRedirectNativeSingleplayerSaveToDojo dojo))
          , ("shouldAllowNativeSingleplayerSaveDeletion", jBool (shouldAllowNativeSingleplayerSaveDeletion dojo))
          , ("nativeSaveRunWritesVanilla1p", jBool (w == dojoVanillaPlaceholder))
          , ("nativeDeleteTouchesVanilla1p", jBool (d == dojoVanillaPlaceholder))
          ])
      ])

private def dojoPathDirs : List (String × Option String) :=
  [ ("unix_data_dir", some "/data/bts")
  , ("data_dir_with_spaces", some "/Users/player/Library/Application Support/BotTheSpire")
  , ("null_data_dir", none)
  , ("empty_data_dir", some "")
  , ("whitespace_data_dir", some "   ") ]

private def emitDojoPathJson : List String :=
  dojoPathDirs.map (fun (id, dir) =>
    jObj 4
      [ ("id", jStr id)
      , ("dataDir", jOptStr dir)
      , ("expected", jObj 6
          [ ("savedDojoRunPath", jStr (pathOrEmpty (getSavedDojoRunPath dir)))
          , ("savedAiRunPath", jStr (pathOrEmpty (getSavedAiRunPath dir)))
          , ("dojoSeedPath", jStr (pathOrEmpty (getDojoSeedPath dir)))
          , ("legacyFightClubSeedPath", jStr (pathOrEmpty (getLegacyFightClubSeedPath dir)))
          ])
      ])

private def dojoIsolationCases : List (String × Option FsPath × Option FsPath × Option FsPath) :=
  [ ("canonical_paths_isolated", some ⟨"/data/bts", "saved_dojo_run.json"⟩, some dojoVanillaPlaceholder, some ⟨"/data/bts", "saved_ai_run.json"⟩)
  , ("dojo_equals_vanilla_rejected", some ⟨"/data/bts", "saved_dojo_run.json"⟩, some ⟨"/data/bts", "saved_dojo_run.json"⟩, some ⟨"/data/bts", "saved_ai_run.json"⟩)
  , ("case_insensitive_vanilla_collision_rejected", some ⟨"/data/bts", "saved_dojo_run.json"⟩, some ⟨"/DATA/BTS", "SAVED_DOJO_RUN.JSON"⟩, none)
  , ("dojo_equals_ai_squad_rejected", some ⟨"/data/bts", "saved_dojo_run.json"⟩, some dojoVanillaPlaceholder, some ⟨"/data/bts", "saved_dojo_run.json"⟩)
  , ("wrong_dojo_file_name_rejected", some ⟨"/data/bts", "current_run.save"⟩, some dojoVanillaPlaceholder, none)
  , ("ai_file_name_as_dojo_rejected", some ⟨"/data/bts", "saved_ai_run.json"⟩, some dojoVanillaPlaceholder, none)
  , ("null_dojo_path_fails_closed", none, some dojoVanillaPlaceholder, none)
  , ("null_vanilla_and_ai_isolated", some ⟨"/data/bts", "saved_dojo_run.json"⟩, none, none)
  , ("uppercase_dojo_file_name_accepted", some ⟨"/data/bts", "SAVED_DOJO_RUN.JSON"⟩, some dojoVanillaPlaceholder, some ⟨"/data/bts", "saved_ai_run.json"⟩)
  , ("vanilla_same_dir_different_file_isolated", some ⟨"/data/bts", "saved_dojo_run.json"⟩, some ⟨"/data/bts", "current_run.save"⟩, some ⟨"/data/bts", "saved_ai_run.json"⟩)
  ]

private def emitDojoIsolationJson : List String :=
  dojoIsolationCases.map (fun (id, d, v, a) =>
    jObj 4
      [ ("id", jStr id)
      , ("dojoSavePath", jOptPath d)
      , ("vanillaSavePath", jOptPath v)
      , ("aiSquadSavePath", jOptPath a)
      , ("expectedIsolated", jBool (isDojoSaveIsolated d v a))
      ])

/-- `(id, dataDirIsBlank, dojo_seed.txt contents, fight_club_seed.txt contents)`. -/
private def dojoSeedCases : List (String × Bool × Option String × Option String) :=
  [ ("primary_seed_trimmed", false, some "DOJO-42\n", none)
  , ("legacy_fallback_trimmed", false, none, some "  FC-7  ")
  , ("blank_primary_falls_back_to_legacy", false, some "   \n", some "FC-9")
  , ("primary_takes_precedence_over_legacy", false, some "DOJO-1", some "FC-2")
  , ("both_missing_returns_null", false, none, none)
  , ("both_blank_returns_null", false, some " ", some "\t\n")
  , ("blank_data_dir_returns_null", true, some "DOJO-X", some "FC-X")
  ]

private def emitDojoSeedJson : List String :=
  let dir := "/tmp/bts-dojo-seed-vector"
  dojoSeedCases.map (fun (id, blank, primary, legacy) =>
    let fs : FsPath → Option String := fun p =>
      if p == ⟨dir, dojoSeedFileName⟩ then primary
      else if p == ⟨dir, legacyFightClubSeedFileName⟩ then legacy
      else none
    let res := readPersistedDojoSeedWithLegacyFallback (if blank then none else some dir) fs
    jObj 4
      [ ("id", jStr id)
      , ("dataDirIsBlank", jBool blank)
      , ("dojoSeedContents", jOptStr primary)
      , ("legacyFightClubSeedContents", jOptStr legacy)
      , ("expectedSeed", jOptStr res)
      , ("touchedFiles", jArrInline ((seedMigrationTouchedPaths dir).map (fun p => jStr p.file)))
      ])

private def emitDojoSaveJson : String :=
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.DojoSave")
    , ("theorems", jArrInline [jStr "dojo_or_coop_never_resolves_to_vanilla_1p", jStr "vanilla_1p_iff_pure_vanilla",
        jStr "slot_files_one_to_one", jStr "dojo_save_never_overwrites_vanilla_1p", jStr "dojo_delete_never_touches_vanilla_1p",
        jStr "isolated_implies_distinct", jStr "canonical_dojo_save_isolated", jStr "legacy_migration_never_touches_vanilla_1p",
        jStr "vanilla_save_edit_never_changes_dojo_seed", jStr "primary_seed_takes_precedence"])
    , ("slotVectors", jArr 2 emitDojoSlotJson)
    , ("pathVectors", jArr 2 emitDojoPathJson)
    , ("isolationVectors", jArr 2 emitDojoIsolationJson)
    , ("seedMigrationVectors", jArr 2 emitDojoSeedJson)
    ]

end DojoSaveVectors

/-! ### 8. Negotiation Gate Vectors (`negotiation_vectors.json`) -/

section NegotiationVectors
open BotTheSpireSpec.Negotiation

/-- Concrete C#-realisable request knobs (the spec `Request` is derived from these). -/
private structure NegReq where
  seat : Int := 1
  dir : Directive
  force : Bool := false
  safe : Bool := false
  chaos : Int := 3
  urgency : Int := 0
  agree : Int := 0
  rel : Int := 0
  quirk : Bool := false
  now : Nat := 10000

private def NegReq.toRequest (q : NegReq) : Request :=
  ⟨q.seat, q.dir, q.force, q.safe, q.chaos, q.urgency, decide (q.agree < 0), q.rel, q.quirk, q.now⟩

private inductive NegStep where
  | eval (q : NegReq) (rawComply lowCompliance : Bool)
  | resetCombat

private def negQuirkFor : Directive → String
  | .UsePotions => "hoards potions until act 3"
  | .PlaySafe => "block is optional"
  | .MendMe => "hates resting"
  | .MapRouteVeto => "greed-clicks elites"
  | _ => ""

private def negStepsToJson (steps : List NegStep) : List String :=
  let rec go (st : GateState) : List NegStep → List String
    | [] => []
    | .resetCombat :: rest => jObj 8 [("op", jStr "ResetCombat")] :: go (resetCombat st) rest
    | .eval q raw low :: rest =>
        let r := q.toRequest
        let (st', d) := BotTheSpireSpec.Negotiation.evaluate st r ⟨raw, low⟩
        let pend := st'.pending r.seat.toNat
        let relevant := !isMandatory r && raw && decide (d.escalationStep < 2) && !q.quirk && decide (q.rel > -2)
        let js := jObj 8
          [ ("op", jStr "Evaluate")
          , ("request", jObj 10
              [ ("seatIndex", jInt q.seat)
              , ("directive", jStr q.dir.toName)
              , ("forceComply", jBool q.force)
              , ("safeMode", jBool q.safe)
              , ("chaosLevel", jInt q.chaos)
              , ("urgencyPermille", jInt q.urgency)
              , ("agreeableness", jInt q.agree)
              , ("relationshipScore", jInt q.rel)
              , ("quirk", jStr (if q.quirk then negQuirkFor q.dir else ""))
              , ("nowMs", jNat q.now)
              ])
          , ("oracle", jObj 10 [("rawComply", jBool raw), ("lowCompliance", jBool low), ("lowComplianceRelevant", jBool relevant)])
          , ("expected", jObj 10
              [ ("outcome", jStr d.outcome.toName)
              , ("applyMechanicalDirective", jBool d.applyMechanical)
              , ("createsMendDebt", jBool d.createsMendDebt)
              , ("escalationStep", jNat d.escalationStep)
              , ("wasSafeModeClamped", jBool d.wasSafeModeClamped)
              , ("pendingActive", jBool pend.active)
              , ("pendingAskCount", jNat pend.askCount)
              ])
          ]
        js :: go st' rest
  go GateState.initial steps

private def negCases : List (String × String × List NegStep) :=
  [ ("safe_subtle_urgent_refusal_clamped", "Safe Mode (ChaosSubtle) + urgent (0.85) raw refusal from a max-rivalry potion hoarder is clamped to GrumbledComply",
      [.eval { dir := .UsePotions, safe := true, chaos := 1, urgency := 850, agree := -1, rel := -5, quirk := true } false false])
  , ("safe_flag_full_gremlin_urgency_700_boundary_clamped", "SafeMode flag ON with FullGremlin at exactly Urgency 0.70 is clamped (never refuses)",
      [.eval { dir := .PlaySafe, safe := true, chaos := 3, urgency := 700, agree := -1, rel := -3 } false false])
  , ("safe_flag_urgency_699_step1_may_refuse", "SafeMode ON but Urgency 0.699 (< 0.70) on a first ask keeps personality friction: Refuse allowed",
      [.eval { dir := .PlaySafe, safe := true, chaos := 3, urgency := 699, agree := -1 } false false])
  , ("chaos_off_never_refuses", "ChaosOff (Pure Grandmaster) never mechanically refuses even non-urgent asks",
      [.eval { dir := .GoAggressive, chaos := 0, urgency := 0, agree := -1, rel := -4 } false false])
  , ("spicy_non_safe_urgent_may_refuse", "Spicy + SafeMode OFF keeps friction alive: urgent raw refusal stays Refuse",
      [.eval { dir := .UsePotions, chaos := 2, urgency := 900, agree := -1 } false false])
  , ("manual_hold_always_complies", "ManualHold complies immediately even in FullGremlin with a refusing roll",
      [.eval { dir := .ManualHold, chaos := 3, agree := -1, rel := -5 } false false])
  , ("balanced_stance_always_complies", "BalancedStance complies immediately even in FullGremlin with a refusing roll",
      [.eval { dir := .BalancedStance, chaos := 3, agree := -1, rel := -5 } false false])
  , ("force_comply_always_complies", "ForceComply (QA / pause controls) always complies",
      [.eval { dir := .FocusTarget, force := true, chaos := 3, agree := -1, rel := -5 } false false])
  , ("step2_potion_counter_mend", "FullGremlin refuses UsePotions at Step 1, then complies at Step 2 with a CounterMend debt (low agreeableness)",
      [ .eval { dir := .UsePotions, chaos := 3, agree := -1 } false false
      , .eval { dir := .UsePotions, chaos := 3, agree := -1, now := 15000 } true false ])
  , ("step2_grumbled_comply", "FullGremlin refuses SavePotions at Step 1, then GrumbledComply at Step 2",
      [ .eval { dir := .SavePotions, chaos := 3, agree := 1, rel := 4 } false false
      , .eval { dir := .SavePotions, chaos := 3, agree := 1, rel := 4, now := 15000 } true false ])
  , ("escalation_window_18000ms_inclusive", "Re-asking exactly 18000 ms later is still inside the window (Step 2)",
      [ .eval { dir := .PlaySafe, chaos := 3 } false false
      , .eval { dir := .PlaySafe, chaos := 3, now := 28000 } false false ])
  , ("escalation_window_expired_resets", "Re-asking 18001 ms later resets to Step 1",
      [ .eval { dir := .PlaySafe, chaos := 3 } false false
      , .eval { dir := .PlaySafe, chaos := 3, now := 28001 } false false ])
  , ("different_directive_resets_escalation", "Switching directive after a refusal resets to Step 1",
      [ .eval { dir := .PlaySafe, chaos := 3 } false false
      , .eval { dir := .GoAggressive, chaos := 3, now := 12000 } false false ])
  , ("triple_insist_reaches_step3", "Two refusals then a third insist reaches Step 3 and grumbles",
      [ .eval { dir := .PlaySafe, chaos := 3 } false false
      , .eval { dir := .PlaySafe, chaos := 3, now := 12000 } false false
      , .eval { dir := .PlaySafe, chaos := 3, now := 14000 } true false ])
  , ("safe_mode_second_insist_never_refuses", "Safe Mode (ChaosSubtle) non-urgent: Step 1 may refuse, but the Step 2 insist is clamped to GrumbledComply (Phase 2 fix)",
      [ .eval { dir := .PlaySafe, chaos := 1, agree := -1 } false false
      , .eval { dir := .PlaySafe, chaos := 1, agree := -1, now := 16000 } false false ])
  , ("safe_flag_step2_potion_refusal_grumbled", "SafeMode flag ON (FullGremlin) potion hoarder: a non-urgent Step 1 UsePotions refusal is allowed, but the Step 2 raw refusal is clamped to GrumbledComply",
      [ .eval { dir := .UsePotions, safe := true, chaos := 3, agree := -1, quirk := true } false false
      , .eval { dir := .UsePotions, safe := true, chaos := 3, agree := -1, quirk := true, now := 15000 } false false ])
  , ("step1_comply_high_probability", "Agreeable, friendly bot complies cleanly at Step 1 (pComply >= 0.65)",
      [.eval { dir := .GoAggressive, chaos := 2, agree := 1, rel := 4 } true false])
  , ("step1_comply_low_probability_grumbles", "Disagreeable bot whose roll still complies grumbles at Step 1 (pComply < 0.65)",
      [.eval { dir := .FocusTarget, chaos := 3, agree := -1 } true true])
  , ("rivalry_le_minus2_grumbles", "RelationshipScore <= -2 always grumbles on compliance",
      [.eval { dir := .GoAggressive, chaos := 2, agree := 1, rel := -2 } true false])
  , ("quirk_conflict_grumbles", "Quirk conflict ('hates resting' vs MendMe) grumbles on compliance",
      [.eval { dir := .MendMe, chaos := 2, agree := 1, rel := 4, quirk := true } true false])
  , ("invalid_seat_never_escalates", "Out-of-range seat 7 never tracks pending state (always Step 1)",
      [ .eval { seat := 7, dir := .PlaySafe, chaos := 3 } false false
      , .eval { seat := 7, dir := .PlaySafe, chaos := 3, now := 12000 } false false ])
  , ("reset_combat_clears_pending", "ResetCombat between asks clears pending pushback (Step 1 again)",
      [ .eval { dir := .PlaySafe, chaos := 3 } false false
      , .resetCombat
      , .eval { dir := .PlaySafe, chaos := 3, now := 12000 } false false ])
  , ("resolved_order_next_ask_is_fresh", "After a compliance, re-issuing the same order inside 18 s is a fresh Step 1",
      [ .eval { dir := .GoAggressive, chaos := 2, agree := 1, rel := 4 } true false
      , .eval { dir := .GoAggressive, chaos := 2, agree := 1, rel := 4, now := 12000 } true false ])
  ]

private def emitNegotiationJson : String :=
  let vecs := negCases.map (fun (id, desc, steps) =>
    jObj 4
      [ ("id", jStr id)
      , ("description", jStr desc)
      , ("steps", jArr 6 (negStepsToJson steps))
      ])
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.Negotiation")
    , ("theorems", jArrInline [jStr "safe_mode_zero_lethal_refusal", jStr "safe_mode_second_insist_never_refuses",
        jStr "mandatory_directives_always_comply", jStr "pending_clears_iff_not_refused",
        jStr "escalation_requires_active_same_directive", jStr "resolved_negotiation_resets_escalation",
        jStr "personality_friction_stays_alive"])
    , ("traceVectors", jArr 2 vecs)
    ]

end NegotiationVectors

/-! ### 9. Film Room Ring Buffer Vectors (`film_room_buffer_vectors.json`) -/

section FilmRoomVectors
open BotTheSpireSpec.FilmRoomBuffer

private def mk (tag : Nat) (k : Kind) (floor prio : Int) (delta : Int := 0) (seat : Int := 0) (shot : Bool := false) : Moment :=
  ⟨tag, k, floor, seat, prio, delta, 0, shot⟩

private def displayOrder (l : List Moment) : List Moment :=
  l.mergeSort (fun a b => decide (compareStrength a b ≥ 0))

private def momentInputJson (m : Moment) : String :=
  jObj 10
    [ ("id", jStr s!"m{m.tag}"), ("kind", jStr m.kind.toName), ("floor", jInt m.floor), ("seatIndex", jInt m.seat)
    , ("scorePriority", jInt m.priority), ("deltaPp", jInt m.delta), ("hasScreenshot", jBool m.shot) ]

private def momentOutJson (m : Moment) : String :=
  "{\"id\": " ++ jStr s!"m{m.tag}" ++ ", \"sequenceId\": " ++ jNat m.seq ++ ", \"hasScreenshot\": " ++ jBool m.shot ++ "}"

private def filmCases : List (String × String × Nat × List Moment) :=
  [ ("f9_spam_same_floor_keeps_all_five", "5 F9 ManualClips on the same floor/seat are all kept (never deduplicated)", 5,
      [mk 1 .ManualClip 3 10, mk 2 .ManualClip 3 10, mk 3 .ManualClip 3 10, mk 4 .ManualClip 3 10, mk 5 .ManualClip 3 10])
  , ("f9_spam_overflow_keeps_most_recent", "7 same-floor F9 clips: oldest equal-strength clips are evicted, the newest always survives", 5,
      [mk 1 .ManualClip 3 10, mk 2 .ManualClip 3 10, mk 3 .ManualClip 3 10, mk 4 .ManualClip 3 10, mk 5 .ManualClip 3 10,
       mk 6 .ManualClip 3 10, mk 7 .ManualClip 3 10])
  , ("dedupe_non_manual_keeps_stronger", "Same (Floor, Seat, Kind) SoloFumble: stronger replaces, weaker is rejected", 5,
      [mk 1 .SoloFumble 2 20 (-18), mk 2 .SoloFumble 2 30 (-25), mk 3 .SoloFumble 2 25 (-40)])
  , ("dedupe_inherits_screenshot", "Stronger duplicate without a screenshot inherits the existing screenshot", 5,
      [mk 1 .ClutchPlay 4 15 16 0 true, mk 2 .ClutchPlay 4 18 20 0 false])
  , ("dedupe_equal_strength_newer_wins", "Equal priority and |delta| duplicate: newer SequenceId wins the tie", 5,
      [mk 1 .BotCrime 6 12 (-14) 2, mk 2 .BotCrime 6 12 14 2])
  , ("protected_slots_survive_eviction", "Weak SoloFumble, BotCrime and ManualClip survive while strong unprotected clutches are evicted", 5,
      [mk 1 .SoloFumble 1 5 (-16), mk 2 .BotCrime 2 4 (-13) 1, mk 3 .ManualClip 3 1, mk 4 .ClutchPlay 4 50 20,
       mk 5 .ClutchPlay 5 60 22, mk 6 .ClutchPlay 6 70 25, mk 7 .MapDefacement 7 80])
  , ("coop_human_fumble_protected_without_solo", "With no SoloFumble, the strongest CoopHumanFumble is protected", 5,
      [mk 1 .CoopHumanFumble 1 2 (-15) 1, mk 2 .ClutchPlay 2 50 20, mk 3 .ClutchPlay 3 55 20, mk 4 .ClutchPlay 4 60 20,
       mk 5 .ClutchPlay 5 65 20, mk 6 .ClutchPlay 6 70 20])
  , ("solo_fumble_preferred_over_coop", "When a SoloFumble exists, a weaker CoopHumanFumble is NOT protected", 5,
      [mk 1 .SoloFumble 1 3 (-15), mk 2 .CoopHumanFumble 2 1 (-16) 1, mk 3 .ClutchPlay 3 50 20, mk 4 .ClutchPlay 4 55 20,
       mk 5 .ClutchPlay 5 60 20, mk 6 .ClutchPlay 6 65 20])
  , ("capacity_one_protects_only_latest_manual", "Capacity 1: protection is bounded by capacity (latest ManualClip wins)", 1,
      [mk 1 .ClutchPlay 1 50 20, mk 2 .ManualClip 1 1, mk 3 .SoloFumble 2 99 (-30), mk 4 .ManualClip 3 1])
  , ("capacity_three_full_protection_rejects_strong_clutch", "Capacity 3 filled by the 3 protected kinds rejects even a very strong ClutchPlay", 3,
      [mk 1 .ManualClip 1 1, mk 2 .SoloFumble 2 5 (-15), mk 3 .BotCrime 3 4 (-12) 1, mk 4 .ClutchPlay 4 99 30])
  , ("same_floor_different_seat_not_deduped", "Same floor + kind but different seats are distinct moments", 5,
      [mk 1 .CoopHumanFumble 2 20 (-15) 0, mk 2 .CoopHumanFumble 2 20 (-15) 1, mk 3 .CoopHumanFumble 2 25 (-20) 1])
  , ("manual_and_non_manual_same_floor_coexist", "ManualClip never deduplicates against non-manual moments on the same floor", 5,
      [mk 1 .ManualClip 5 1, mk 2 .BotCrime 5 12 (-12), mk 3 .ManualClip 5 1, mk 4 .BotCrime 5 30 (-20)])
  , ("abs_delta_breaks_priority_tie_on_eviction", "Equal priority: the smallest |delta| unprotected moment is evicted", 2,
      [mk 1 .ClutchPlay 1 40 10, mk 2 .MapDefacement 2 40 (-30), mk 3 .ClutchPlay 3 40 5])
  ]

private def emitFilmRoomJson : String :=
  let vecs := filmCases.map (fun (id, desc, cap, adds) =>
    let rec go (b : Buffer) : List Moment → List String
      | [] => []
      | m :: rest =>
          let (b', ok) := tryAdd b m
          let manualCount := (b'.items.filter (fun x => decide (x.kind = .ManualClip))).length
          jObj 8
            [ ("add", momentInputJson m)
            , ("expected", jObj 10
                [ ("returned", jBool ok)
                , ("count", jNat b'.items.length)
                , ("manualClipCount", jNat manualCount)
                , ("orderedMoments", jArrInline ((displayOrder b'.items).map momentOutJson))
                ])
            ] :: go b' rest
    jObj 4
      [ ("id", jStr id)
      , ("description", jStr desc)
      , ("capacity", jNat cap)
      , ("steps", jArr 6 (go (Buffer.empty cap) adds))
      ])
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.FilmRoomBuffer")
    , ("theorems", jArrInline [jStr "capacity_invariant", jStr "manual_clip_never_deduped", jStr "f9_spam_keeps_every_clip",
        jStr "manual_clip_never_overwritten_by_dedupe", jStr "eviction_never_drops_protected",
        jStr "three_protected_slots_preserved", jStr "manual_clip_always_survives_add", jStr "wf_invariant"])
    , ("traceVectors", jArr 2 vecs)
    ]

end FilmRoomVectors

/-! ### 10. Golf Grader Vectors (`golf_grader_vectors.json`) -/

section GolfGraderVectors
open BotTheSpireSpec.GolfGrader

/-- `(id, legal, choseGmTop, chosenBp, bestBp, hasCalibrated, deltaCpp)`; estimator output is opaque (0). -/
private def golfCases : List (String × Int × Bool × Int × Int × Bool × Int) :=
  [ ("forced_end_turn_unrated", 1, false, 0, 9000, true, 2000)
  , ("forced_zero_choices_unrated", 0, false, 1000, 8000, true, 900)
  , ("forced_ratio_path_unrated", 1, false, 0, 9500, false, 0)
  , ("gm_top_flag_is_best", 4, true, 1000, 7000, true, 5000)
  , ("gm_top_by_probability_is_best", 3, false, 5000, 5000, true, 3000)
  , ("calibrated_zero_delta_best", 3, false, 1000, 6000, true, 0)
  , ("calibrated_150cpp_best_boundary", 3, false, 1000, 6000, true, 150)
  , ("calibrated_151cpp_good", 3, false, 1000, 6000, true, 151)
  , ("calibrated_450cpp_good_boundary", 3, false, 1000, 6000, true, 450)
  , ("calibrated_451cpp_inaccuracy", 3, false, 1000, 6000, true, 451)
  , ("calibrated_850cpp_inaccuracy_boundary", 3, false, 1000, 6000, true, 850)
  , ("calibrated_851cpp_blunder", 3, false, 1000, 6000, true, 851)
  , ("calibrated_clamped_to_50pp_blunder", 5, false, 200, 7000, true, 6000)
  , ("ratio_082_best", 3, false, 4900, 6000, false, 0)
  , ("ratio_050_good", 3, false, 3000, 6000, false, 0)
  , ("ratio_025_inaccuracy", 3, false, 1500, 6000, false, 0)
  , ("ratio_010_confident_gm_blunder", 3, false, 600, 6000, false, 0)
  , ("ratio_0075_unconfident_gm_capped_inaccuracy", 3, false, 300, 4000, false, 0)
  , ("ratio_best_prob_zero_is_best", 2, false, 0, 0, false, 0)
  , ("calibrated_negative_delta_falls_back_to_estimator", 3, false, 1000, 6000, true, -200)
  ]

/-- Oracle for the opaque log-based estimator `EstimateDeltaPwinPp` (`-ln(chosen/best) · 4.2` pp), supplied only
for vectors where it decides the grade: `-ln(1000/6000) · 4.2 = 7.525 pp ≈ 753 cpp`. Every other case uses `0`. -/
private def golfEstimateCpp : String → Option Nat
  | "calibrated_negative_delta_falls_back_to_estimator" => some 753
  | _ => none

private def golfInput (c : String × Int × Bool × Int × Int × Bool × Int) : GradeInput :=
  let (id, legal, top, chosen, best, cal, d) := c
  ⟨legal, top, chosen, best, cal, d, (golfEstimateCpp id).getD 0⟩

/-- The verdict `Δpwin` is fully determined by the spec unless the log-based estimator is used. -/
private def deltaKnown (i : GradeInput) : Bool :=
  decide (i.legalChoices ≤ 1) || isGmTop i || (i.hasCalibrated && decide (i.deltaCpp ≥ 0))

private def emitGolfGraderJson : String :=
  let gradeJson := golfCases.map (fun c =>
    let i := golfInput c
    let v := gradeMove i
    jObj 4
      [ ("id", jStr c.1)
      , ("input", jObj 6
          [ ("legalChoiceCount", jInt i.legalChoices), ("choseGmTop", jBool i.choseGmTop)
          , ("chosenBp", jInt i.chosenBp), ("bestBp", jInt i.bestBp)
          , ("hasCalibratedPwin", jBool i.hasCalibrated), ("deltaPwinCpp", jInt i.deltaCpp) ])
      , ("expected", jObj 6
          [ ("isRated", jBool v.isRated)
          , ("grade", jStr v.grade.toName)
          , ("deltaPwinCpp", if deltaKnown i then jNat v.deltaCpp else "null")
          , ("isMistake", jBool v.isMistake)
          , ("mulliganGolfOn", jBool (shouldTriggerMulligan .Golf true (some v)))
          , ("mulliganGolfOff", jBool (shouldTriggerMulligan .Golf false (some v)))
          , ("mulliganLiveOn", jBool (shouldTriggerMulligan .Live true (some v)))
          , ("estimatorOracleCpp", match golfEstimateCpp c.1 with | some e => jNat e | none => "null")
          ])
      ])
  let scoreIds := ["forced_end_turn_unrated", "calibrated_zero_delta_best", "calibrated_151cpp_good",
    "calibrated_451cpp_inaccuracy", "calibrated_851cpp_blunder", "forced_zero_choices_unrated",
    "gm_top_flag_is_best", "calibrated_clamped_to_50pp_blunder"]
  let scoreCases := scoreIds.filterMap (fun sid => golfCases.find? (fun c => c.1 == sid))
  let card := scoreCases.foldl (fun s c => record s (gradeMove (golfInput c))) Scorecard.empty
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.GolfGrader")
    , ("theorems", jArrInline [jStr "forced_single_choice_always_unrated", jStr "forced_never_penalizes_scorecard",
        jStr "calibrated_tier_monotone", jStr "grade_monotone_in_delta", jStr "ratio_tier_monotone",
        jStr "mulligan_iff_golf_blunder", jStr "live_mode_never_mulligans", jStr "gm_top_always_best",
        jStr "calibrated_negative_delta_uses_estimator"])
    , ("gradeVectors", jArr 2 gradeJson)
    , ("scorecardVector", jObj 2
        [ ("recordSequence", jArrInline (scoreIds.map jStr))
        , ("expected", jObj 4
            [ ("totalGraded", jNat card.totalGraded), ("bestCount", jNat card.bestCount)
            , ("goodCount", jNat card.goodCount), ("inaccuracyCount", jNat card.inaccuracyCount)
            , ("blunderCount", jNat card.blunderCount), ("cumulativeLostCpp", jNat card.lostCpp) ])
        ])
    ]

end GolfGraderVectors

/-! ### 11. Move Badge Visibility Vectors (`move_badges_vectors.json`) -/

section MoveBadgeVectors
open BotTheSpireSpec.MoveBadges

private def maskCases : List (String × List Int × List Bool × Int) :=
  [ ("forced_end_turn_zero_raw_gets_100pct", [400000, 300000, 0], [false, false, true], 3)
  , ("forced_end_turn_4pct_raw_gets_100pct", [500000, 300000, 40000], [false, false, true], 3)
  , ("two_legal_renormalized", [600000, 200000, 200000], [true, false, true], 3)
  , ("all_illegal_returns_zero", [500000, 500000], [false, false], 2)
  , ("multiple_legal_zero_mass_returns_zero", [0, 0], [true, true], 2)
  , ("negative_raw_treated_as_zero", [-5, 300000], [true, true], 2)
  , ("count_truncates_rows", [100000, 100000, 800000], [true, true, true], 2)
  , ("non_positive_count_returns_zero", [100000, 900000], [true, true], 0)
  , ("three_way_rounding", [333333, 333333, 333333], [true, true, true], 3)
  , ("single_legal_one_ppm_gets_100pct", [1, 999999], [true, false], 2)
  ]

private def emitMaskJson : List String :=
  maskCases.map (fun (id, raw, mask, count) =>
    let (ret, bps) := maskAndRenormalizeLegalProbs raw mask count
    jObj 4
      [ ("id", jStr id)
      , ("rawPpm", jArrInline (raw.map jInt))
      , ("legalMask", jArrInline (mask.map jBool))
      , ("count", jInt count)
      , ("expected", jObj 6
          [ ("returnValue", jNat ret)
          , ("destBp", jArrInline (bps.map jNat))
          ])
      ])

/-- `(id, hasEndTurn, inMainSlots, probBp, otherPlayable, otherHighlighted)`. -/
private def endTurnCases : List (String × Bool × Bool × Int × Int × Int) :=
  [ ("forced_end_turn_only_legal_no_pill", true, false, 400, 0, 0)
  , ("forced_end_turn_stale_highlight_no_pill", true, false, 400, 0, 2)
  , ("other_playable_not_highlighted_no_pill", true, false, 400, 2, 0)
  , ("low_prob_with_alternative_warns", true, false, 400, 2, 1)
  , ("healthy_prob_no_warn", true, false, 3000, 1, 1)
  , ("boundary_1200bp_not_low", true, false, 1200, 1, 1)
  , ("boundary_1199bp_low", true, false, 1199, 1, 1)
  , ("already_in_main_slots_no_pill", true, true, 400, 2, 2)
  , ("no_end_turn_action_no_pill", false, false, 400, 2, 2)
  , ("bankers_rounding_12_5_to_12", true, false, 1250, 1, 1)
  , ("bankers_rounding_37_5_to_38", true, false, 3750, 1, 1)
  , ("over_100pct_clamped", true, false, 15000, 1, 1)
  , ("negative_prob_clamped_and_warns", true, false, -300, 1, 1)
  ]

private def emitEndTurnJson : List String :=
  endTurnCases.map (fun (id, he, inMain, p, op, oh) =>
    let d := decideCombatEndTurnBadge true he inMain p op oh
    jObj 4
      [ ("id", jStr id)
      , ("hasEndTurnAction", jBool he), ("endTurnAlreadyInMainSlots", jBool inMain)
      , ("renormalizedEndTurnBp", jInt p), ("otherPlayableActions", jInt op), ("otherHighlightedActions", jInt oh)
      , ("expected", jObj 6
          [ ("showBadge", jBool d.showBadge), ("isLowWarn", jBool d.isLowWarn), ("displayPct", jNat d.displayPct) ])
      ])

private def emitSuppressJson : List String :=
  let ns : List Int := [-1, 0, 1, 2, 5]
  ([true, false].map (fun ft => ns.map (fun n =>
    jObj 4 [("fromTutor", jBool ft), ("distinctLegalChoices", jInt n),
      ("expectedSuppress", jBool (shouldSuppressForcedSingleChoice ft n))]))).flatten

private def emitShowFeedJson : List String :=
  let bs := [false, true]
  (bs.map (fun afk => (bs.map (fun tut => bs.map (fun badges =>
    jObj 4 [("isAfkAutopilot", jBool afk), ("isTutorEffective", jBool tut), ("showTutorMoveBadges", jBool badges),
      ("expectedShouldShow", jBool (shouldShow afk tut badges)),
      ("expectedShouldFeedFromTutor", jBool (shouldFeedFromTutor afk tut badges))]))).flatten)).flatten

private def thresholdCases : List (Int × Int) :=
  [(0, 499), (0, 500), (0, 0), (1, 1199), (1, 1200), (2, 1200), (2, 5000), (3, 9000), (-1, 5000), (0, -100)]

private def emitThresholdJson : List String :=
  thresholdCases.map (fun (r, p) =>
    jObj 4 [("rankIndex", jInt r), ("probabilityBp", jInt p), ("expectedMeets", jBool (meetsDisplayThreshold r p))])

/-- Row builder: `(rowIndex, key, probPpm, scoreMicro?)`. -/
private def gr (i : Int) (k : String) (p : Int) (sc : Option Int) : GroupRow := ⟨i, k, p, sc⟩

private def rankCases : List (String × String × List GroupRow) :=
  [ ("strike51_vs_venerate47_playtest", "Live playtest: Strike split 26% + 25% = 51% beats Venerate 47%; End Turn 2%",
      [gr 0 "CARD:STRIKE_REGENT:0:1" 260000 (some 1100000), gr 1 "CARD:STRIKE_REGENT:0:1" 250000 (some 1050000),
       gr 2 "CARD:VENERATE:0:1" 470000 (some 1680000), gr 3 "END_TURN" 20000 (some (-1500000))])
  , ("three_identical_strikes_aggregate_above_defend", "Three Strike copies (58%) outrank a single Defend (42%); rep = highest-scoring copy",
      [gr 0 "CARD:STRIKE_IRONCLAD:0:1" 200000 (some 800000), gr 1 "CARD:STRIKE_IRONCLAD:0:1" 200000 (some 850000),
       gr 2 "CARD:STRIKE_IRONCLAD:0:1" 180000 (some 720000), gr 3 "CARD:DEFEND_IRONCLAD:0:1" 420000 (some 1550000)])
  , ("bundle_four_way", "Bundle choice: four singleton groups sorted by mass",
      [gr 0 "BUNDLE:0" 140000 (some 400000), gr 1 "BUNDLE:1" 680000 (some 2100000),
       gr 2 "BUNDLE:2" 120000 (some 200000), gr 3 "BUNDLE:SKIP" 60000 (some (-500000))])
  , ("legacy_cycle_near_tie_chain", "Masses 8 ppm apart (inside the old 1e-5 tolerance) formed a legacy 3-cycle; exact order is C > B > A",
      [gr 0 "A" 300000 (some 500000), gr 1 "B" 300008 (some 500000), gr 2 "C" 300016 (some 500000), gr 3 "D" 99976 (some 0)])
  , ("legacy_cycle_near_tie_chain_rotated", "Same groups as legacy_cycle_near_tie_chain in rotated input order: identical ranking",
      [gr 2 "C" 300016 (some 500000), gr 3 "D" 99976 (some 0), gr 0 "A" 300000 (some 500000), gr 1 "B" 300008 (some 500000)])
  , ("one_ppm_mass_gap_decides", "A 1 ppm mass gap outranks a much higher score (old code fell through to score)",
      [gr 0 "LOW_SCORE" 500001 (some (-2000000)), gr 1 "HIGH_SCORE" 499999 (some 3000000)])
  , ("exact_mass_tie_breaks_on_score", "Equal summed mass: higher representative score wins",
      [gr 0 "X" 250000 (some 900000), gr 1 "Y" 250000 (some 1200000), gr 2 "Z" 500000 (some 100000)])
  , ("exact_mass_and_score_tie_breaks_on_row", "Equal mass and score: lower representative RowIndex wins, regardless of input order",
      [gr 5 "LATE_ROW" 400000 (some 700000), gr 2 "EARLY_ROW" 400000 (some 700000), gr 9 "REST" 200000 (some 0)])
  , ("duplicate_row_index_breaks_on_first_order", "Malformed duplicate RowIndex with equal mass/score: first appearance wins (deterministic)",
      [gr 1 "FIRST" 500000 (some 0), gr 1 "SECOND" 500000 (some 0)])
  , ("empty_keys_skipped_and_excluded_from_mass", "Rows with an empty GroupKey are skipped and excluded from the renormalisation mass",
      [gr 0 "" 900000 (some 5000000), gr 1 "P" 60000 (some 100000), gr 2 "Q" 40000 (some 200000)])
  , ("non_finite_score_falls_back_to_probability", "A non-finite RowScore falls back to the row probability for representative choice",
      [gr 0 "G" 300000 none, gr 1 "G" 200000 (some 250000), gr 2 "H" 500000 (some 0)])
  , ("rep_score_tie_breaks_on_probability_then_row", "Within a group: equal scores pick the higher-probability row, then the lower row",
      [gr 4 "G" 100000 (some 600000), gr 3 "G" 300000 (some 600000), gr 1 "G" 300000 (some 600000), gr 0 "H" 300000 (some 0)])
  , ("negative_probability_treated_as_zero", "Negative / non-finite probabilities contribute zero mass",
      [gr 0 "NEG" (-5) (some 900000), gr 1 "POS" 400000 (some 100000), gr 2 "POS2" 100000 (some 0)])
  , ("unnormalised_mass_renormalises", "Raw masses summing to 2.0 are renormalised to 100%",
      [gr 0 "A" 1500000 (some 0), gr 1 "B" 500000 (some 0)])
  , ("zero_total_mass_returns_empty", "Total mass <= 1e-6 returns an empty ranking",
      [gr 0 "A" 1 (some 0), gr 1 "B" 0 (some 0)])
  , ("all_empty_keys_returns_empty", "No non-empty GroupKey returns an empty ranking",
      [gr 0 "" 600000 (some 0), gr 1 "" 400000 (some 0)])
  , ("empty_input_returns_empty", "Empty input returns an empty ranking", [])
  , ("single_group_is_gm_pick", "A single group is rank #1 with 100%",
      [gr 7 "ONLY" 30000 (some (-100000))])
  ]

private def rankedToJson (g : RankedGroup) : String :=
  "{\"groupKey\": " ++ jStr g.key ++ ", \"representativeRow\": " ++ jInt g.representativeRow ++
  ", \"totalBp\": " ++ jNat g.totalBp ++ ", \"bestRowScoreMicro\": " ++ jInt g.bestRowScore ++
  ", \"rankIndex\": " ++ jNat g.rankIndex ++ "}"

private def rowToJson (r : GroupRow) : String :=
  "{\"rowIndex\": " ++ jInt r.rowIndex ++ ", \"groupKey\": " ++ jStr r.key ++ ", \"probPpm\": " ++ jInt r.probQ ++
  ", \"scoreMicro\": " ++ (match r.scoreQ with | some v => jInt v | none => "null") ++ "}"

private def dedupKeys : List String → List String
  | [] => []
  | k :: ks => if ks.contains k then dedupKeys ks else k :: dedupKeys ks

private def emitRankJson : List String :=
  rankCases.map (fun (id, desc, rows) =>
    let ranked := rankActionGroups rows
    let keys := (dedupKeys (rows.map GroupRow.key)).filter (· ≠ "") ++ ["NOT_PRESENT", ""]
    let checks := keys.map (fun k =>
      let rk := match ranked.find? (fun g => g.key == k) with | some g => jNat g.rankIndex | none => "null"
      "{\"groupKey\": " ++ jStr k ++ ", \"expectedIsGmPick\": " ++ jBool (isGroupGmPick ranked k) ++
      ", \"expectedMatchedRank\": " ++ rk ++ "}")
    let distinctRows := (rows.map GroupRow.rowIndex).eraseDups.length == rows.length
    jObj 4
      [ ("id", jStr id)
      , ("description", jStr desc)
      , ("rows", jArr 6 (rows.map rowToJson))
      , ("distinctRowIndices", jBool distinctRows)
      , ("expected", jObj 6
          [ ("ranked", jArr 8 (ranked.map rankedToJson))
          , ("gmPickChecks", jArr 8 checks) ])
      ])

/-- Aimed-target classification grid: `ppm × isGlobalBest × isBestTargetForCard`. -/
private def aimedClassifyPpms : List Int :=
  [-5, 0, 1, 4999, 5000, 9999, 10000, 15000, 20000, 25000, 35000, 119999, 120000, 125000, 250000, 600000,
   999999, 1000000, 1500000]

private def badgeToFields (b : AimedBadge) : List (String × String) :=
  [ ("showBadge", jBool b.showBadge), ("isTop", jBool b.isTop)
  , ("isLowWarn", jBool b.isLowWarn), ("displayPct", jNat b.displayPct) ]

private def badgeFieldsJson (b : AimedBadge) : String :=
  "{" ++ ", ".intercalate ((badgeToFields b).map (fun (k, v) => "\"" ++ k ++ "\": " ++ v)) ++ "}"

private def emitAimedClassifyJson : List String :=
  (aimedClassifyPpms.map (fun ppm => ([false, true].map (fun g => [false, true].map (fun b =>
    "{\"probMillionths\": " ++ jInt ppm ++ ", \"isGlobalBestAction\": " ++ jBool g ++
    ", \"isBestTargetForCard\": " ++ jBool b ++ ", \"expected\": " ++
    badgeFieldsJson (classifyAimedTargetBadge ppm g b) ++ "}"))).flatten)).flatten

private def at_ (o : Nat) (p : Int) (g : Bool) : AimedTarget := ⟨o, p, g⟩

/-- `(id, description, targets)` — `ppm` is the honest unconditional joint `P(card, target)`. -/
private def aimedRankCases : List (String × String × List AimedTarget) :=
  [ ("single_enemy_blunder_strike_2pct", "Live playtest: 2% blunder Strike vs a lone enemy is Crimson ⚠ 2%, never Gold ★ 100%",
      [at_ 0 20000 false])
  , ("two_enemies_blunder_3_and_1_defend_96", "Strike 3% on A / 1% on B while Defend is 96%: A ⚠ 3% first, B ⚠ 1%, no Gold",
      [at_ 0 30000 false, at_ 1 10000 false])
  , ("two_enemies_blunder_least_bad_listed_first", "Same blunder with B the least-bad enemy: B ⚠ 3% ranked first",
      [at_ 0 10000 false, at_ 1 30000 false])
  , ("global_best_strike_60_and_10", "Global #1 Strike 60% on A / 10% on B: A Gold ★ 60%, B Crimson ⚠ 10%",
      [at_ 0 600000 true, at_ 1 100000 false])
  , ("global_best_strike_60_and_20", "Global #1 Strike 60% on A / 20% on B: A Gold ★ 60%, B Teal 20%",
      [at_ 0 600000 true, at_ 1 200000 false])
  , ("zero_mass_card_single_enemy", "0% blunder card vs one enemy: Crimson ⚠ 0% shown (not hidden, not ★ 100%)",
      [at_ 0 0 false])
  , ("zero_mass_card_three_enemies", "0% blunder card vs three enemies: every living target shows ⚠ 0%",
      [at_ 0 0 false, at_ 1 0 false, at_ 2 0 false])
  , ("runner_up_card_25_vs_other_70", "Runner-up card 25% on A while another card is 70%: Teal 25% (no ★, no ⚠)",
      [at_ 0 250000 false])
  , ("runner_up_card_25_and_5", "Runner-up 25% on A and 5% on B: A Teal 25%, B Crimson ⚠ 5%",
      [at_ 0 250000 false, at_ 1 50000 false])
  , ("blunder_tiny_second_target_hidden", "Blunder 2% on A and 0.4% on B: A ⚠ 2% shown, B (< 1%, not best) hidden",
      [at_ 0 20000 false, at_ 1 4000 false])
  , ("global_best_tiny_second_target_hidden", "Global #1 95% on A and 0.3% on B: A ★ 95%, B hidden",
      [at_ 0 950000 true, at_ 1 3000 false])
  , ("probability_tie_global_best_first", "Equal 30% joint mass: the global-best target ranks first and is the only Gold",
      [at_ 0 300000 false, at_ 1 300000 true])
  , ("equal_low_ties_break_on_order", "Three equal 2% blunder targets: all ⚠ 2%, ordered by TargetOrder",
      [at_ 2 20000 false, at_ 0 20000 false, at_ 1 20000 false])
  , ("blunder_rounds_half_even", "0.5% best target rounds to ⚠ 0% (banker's), 1.5% to ⚠ 2%",
      [at_ 0 5000 false, at_ 1 15000 false])
  , ("negative_and_over_one_clamped", "Negative mass clamps to 0; > 100% clamps to 100%",
      [at_ 0 (-7) false, at_ 1 1500000 true])
  , ("empty_targets", "No living targets: empty ranking", [])
  ]

private def rankedAimedToJson (r : RankedAimed) : String :=
  "{\"targetOrder\": " ++ jNat r.order ++ ", \"probMillionths\": " ++ jNat r.ppm ++
  ", \"isGlobalBestAction\": " ++ jBool r.isGlobalBest ++ ", " ++
  ", ".intercalate ((badgeToFields r.badge).map (fun (k, v) => "\"" ++ k ++ "\": " ++ v)) ++ "}"

private def aimedInputToJson (t : AimedTarget) : String :=
  "{\"targetOrder\": " ++ jNat t.order ++ ", \"probMillionths\": " ++ jInt t.ppm ++
  ", \"isGlobalBestAction\": " ++ jBool t.isGlobalBest ++ "}"

private def emitAimedRankJson : List String :=
  aimedRankCases.map (fun (id, desc, ts) =>
    jObj 4
      [ ("id", jStr id)
      , ("description", jStr desc)
      , ("targets", jArr 6 (ts.map aimedInputToJson))
      , ("expectedRanked", jArr 6 ((rankAimedTargets ts).map rankedAimedToJson))
      ])

private def emitMoveBadgesJson : String :=
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.MoveBadges")
    , ("theorems", jArrInline [jStr "single_legal_gets_full_mass", jStr "illegal_never_steals_mass",
        jStr "renormalized_never_exceeds_100pct", jStr "forced_single_choice_suppressed",
        jStr "end_turn_badge_requires_other_highlighted", jStr "forced_end_turn_never_warns",
        jStr "forced_end_turn_end_to_end", jStr "feed_implies_show", jStr "better_trans", jStr "better_total",
        jStr "sorted_perm_unique", jStr "rank_input_order_independent", jStr "gm_pick_iff_rank_one",
        jStr "gm_pick_unique", jStr "gm_pick_has_max_mass", jStr "legacy_comparator_has_cycle",
        jStr "suboptimal_aimed_never_gold", jStr "low_nonoptimal_always_warns", jStr "global_best_always_gold",
        jStr "gold_iff_global_best", jStr "best_target_for_card_always_shown", jStr "blunder_never_shows_high_pct",
        jStr "zero_blunder_shows_zero", jStr "aimed_better_trans", jStr "aimed_better_total",
        jStr "rank_gold_only_for_global_best", jStr "rank_head_shown_with_max_prob"])
    , ("maskVectors", jArr 2 emitMaskJson)
    , ("endTurnBadgeVectors", jArr 2 emitEndTurnJson)
    , ("suppressVectors", jArr 2 emitSuppressJson)
    , ("showFeedVectors", jArr 2 emitShowFeedJson)
    , ("thresholdVectors", jArr 2 emitThresholdJson)
    , ("rankVectors", jArr 2 emitRankJson)
    , ("aimedTargetClassifyVectors", jArr 2 emitAimedClassifyJson)
    , ("aimedTargetRankVectors", jArr 2 emitAimedRankJson)
    ]

end MoveBadgeVectors

/-! ### 12. Tutor Semantics Vectors (`tutor_semantics_vectors.json`) -/

section TutorSemanticsVectors

open BotTheSpireSpec.TutorSemantics

private def jOptNat : Option Nat → String
  | none   => "null"
  | some n => jNat n

private def targetNormCases : List (String × String × List Nat) :=
  [ ("joint_25pct_conditional", "Raw joint probs summing to 25% scale conditionally to [48, 32, 20] with gold=0", [1200, 800, 500])
  , ("split_70_30", "Standard 70/30 legal enemy target split", [7000, 3000])
  , ("hamilton_3333_3333_3334", "Hamilton largest remainder gives +1 to idx 2", [3333, 3333, 3334])
  , ("all_zero_3", "All-zero 3-target fallback uses uniform Hamilton split [34, 33, 33]", [0, 0, 0])
  , ("all_zero_1", "All-zero single target becomes [100]", [0])
  , ("all_zero_4", "All-zero 4-target fallback splits evenly [25, 25, 25, 25]", [0, 0, 0, 0])
  , ("all_zero_6", "All-zero 6-target fallback gives +1 to lowest 4 indices", [0, 0, 0, 0, 0, 0])
  , ("equal_ones_3", "Equal positive weights [1, 1, 1] tie-break Hamilton bump to idx 0", [1, 1, 1])
  , ("single_5000", "Lone legal target with 50% raw joint mass becomes 100% conditional", [5000])
  , ("empty", "Empty legal target list returns [] and gold=null", [])
  , ("single_nonzero_among_zeros", "Lone positive target among zeros gets 100% and gold=2", [0, 0, 1500, 0])
  , ("tie_max_weights_lowest_index", "Max weight tie breaks gold selection to lowest index", [400, 400, 200])
  , ("tiny_weights_large_skew", "Dominant target absorbs 100% after rounding", [1, 1, 9998])
  , ("five_enemies_remainder_tie", "5 equal targets split evenly to 20% each", [1, 1, 1, 1, 1])
  , ("seven_enemies_hamilton", "7 equal targets give +1 to lowest 2 indices", [1, 1, 1, 1, 1, 1, 1])
  , ("joint_tiny_2pct_1pct", "Small joint probs [200, 100] scale conditionally to [67, 33]", [200, 100])
  ]

private def emitTargetNormJson : List String :=
  targetNormCases.map (fun (id, desc, ws) =>
    let pcts := normalizeTargetPercents ws
    let gold := selectGoldTargetIndex pcts ws
    jObj 4
      [ ("id", jStr id)
      , ("description", jStr desc)
      , ("weights", jArrInline (ws.map jNat))
      , ("expectedPercents", jArrInline (pcts.map jNat))
      , ("expectedSum", jNat pcts.sum)
      , ("expectedGoldIndex", jOptNat gold)
      ])

private def surfaceLookupCases : List String :=
  DecisionSurface.all.map DecisionSurface.canonicalOverlayName ++
  [ "NChooseACardSelectionScreen"
  , "NDeckTransformSelectScreen"
  , "NAncientEventLayout"
  , "NFutureBetaScreen"
  , "NUnknownMysteryOverlay"
  , ""
  ]

private def lookupResultJson (r : SurfaceLookupResult) : String :=
  match r with
  | .Handled s =>
      jObj 6 [("status", jStr "Handled"), ("surface", jStr s.toName)]
  | .UnhandledGap name =>
      jObj 6 [("status", jStr "UnhandledGap"), ("overlayName", jStr name)]

private def emitSurfaceLookupJson : List String :=
  surfaceLookupCases.map (fun overlayName =>
    jObj 4
      [ ("overlayName", jStr overlayName)
      , ("expected", lookupResultJson (lookupDecisionSurface overlayName))
      ])

private def multiPickCases : List (String × String × MultiPickState) :=
  let kufida1 : MultiPickState := { surface := .DeckEnchant, remainingPicks := 3, legalRemaining := 5, tutorEnabled := true, surfaceEnabled := true }
  let kufida2 := stepMultiPick kufida1
  let kufida3 := stepMultiPick kufida2
  let kufidaDone := stepMultiPick kufida3
  [ ("kufida_enchant_step1", "Kufida 3-card enchant step 1 of 3 active", kufida1)
  , ("kufida_enchant_step2", "Kufida 3-card enchant step 2 of 3 stays active", kufida2)
  , ("kufida_enchant_step3", "Kufida 3-card enchant step 3 of 3 stays active", kufida3)
  , ("kufida_enchant_done", "Kufida 3-card enchant finished clears suggestions", kufidaDone)
  , ("map_node_active", "Map node 1-pick surface with 3 choices is non-blank",
      { surface := .MapNode, remainingPicks := 1, legalRemaining := 3, tutorEnabled := true, surfaceEnabled := true })
  , ("rewards_active", "Rewards 1-pick surface with 2 choices is non-blank",
      { surface := .Rewards, remainingPicks := 1, legalRemaining := 2, tutorEnabled := true, surfaceEnabled := true })
  , ("tutor_disabled", "Disabled Tutor suppresses suggestions",
      { surface := .CombatCard, remainingPicks := 1, legalRemaining := 4, tutorEnabled := false, surfaceEnabled := true })
  , ("surface_disabled", "Disabled surface suppresses suggestions",
      { surface := .Shop, remainingPicks := 1, legalRemaining := 4, tutorEnabled := true, surfaceEnabled := false })
  , ("no_legal_remaining", "Zero legal options remaining yields 0 suggestions",
      { surface := .CombatPileSelect, remainingPicks := 2, legalRemaining := 0, tutorEnabled := true, surfaceEnabled := true })
  ]

private def emitMultiPickJson : List String :=
  multiPickCases.map (fun (id, desc, st) =>
    jObj 4
      [ ("id", jStr id)
      , ("description", jStr desc)
      , ("surface", jStr st.surface.toName)
      , ("remainingPicks", jNat st.remainingPicks)
      , ("legalRemaining", jNat st.legalRemaining)
      , ("tutorEnabled", jBool st.tutorEnabled)
      , ("surfaceEnabled", jBool st.surfaceEnabled)
      , ("expectedSuggestionCount", jNat (expectedSuggestionCount st))
      ])

private structure MulliganCase where
  id : String
  mulliganEnabled : Bool
  alreadyBypassed : Bool
  kind : MulliganActionKind
  regretBps : Nat
  thresholdBps : Nat

private def mulliganCases : List MulliganCase :=
  MulliganActionKind.all.map (fun k =>
    { id := s!"intercept_{k.toName}"
      mulliganEnabled := true, alreadyBypassed := false, kind := k
      regretBps := 250, thresholdBps := 150 }) ++
  [ { id := "mend_ally_exact_threshold", mulliganEnabled := true, alreadyBypassed := false
      kind := .RestSiteMendAlly, regretBps := 150, thresholdBps := 150 }
  , { id := "mend_ally_below_threshold", mulliganEnabled := true, alreadyBypassed := false
      kind := .RestSiteMendAlly, regretBps := 149, thresholdBps := 150 }
  , { id := "mend_ally_already_bypassed", mulliganEnabled := true, alreadyBypassed := true
      kind := .RestSiteMendAlly, regretBps := 300, thresholdBps := 150 }
  , { id := "mend_ally_disabled", mulliganEnabled := false, alreadyBypassed := false
      kind := .RestSiteMendAlly, regretBps := 300, thresholdBps := 150 }
  , { id := "combat_card_zero_regret", mulliganEnabled := true, alreadyBypassed := false
      kind := .CombatCardPlay, regretBps := 0, thresholdBps := 150 }
  ]

private def emitMulliganJson : List String :=
  mulliganCases.map (fun c =>
    jObj 4
      [ ("id", jStr c.id)
      , ("mulliganEnabled", jBool c.mulliganEnabled)
      , ("alreadyBypassed", jBool c.alreadyBypassed)
      , ("kind", jStr c.kind.toName)
      , ("regretBps", jNat c.regretBps)
      , ("thresholdBps", jNat c.thresholdBps)
      , ("expectedDecision", jStr (evalMulliganIntercept c.mulliganEnabled c.alreadyBypassed c.kind c.regretBps c.thresholdBps).toName)
      ])

private def emitDisplayActJson : List String :=
  [0, 1, 2, 3, 4].map (fun i =>
    jObj 4
      [ ("zeroBasedActIndex", jNat i)
      , ("expectedDisplayAct", jNat (displayActNumber i))
      ])

private structure HudClampCase where
  id : String
  description : String
  viewportW : Nat
  viewportH : Nat
  topBarBottomY : Nat
  margin : Nat
  deckW : Nat
  deckH : Nat
  reqX : Int
  reqY : Int

private def hudClampCases : List HudClampCase :=
  [ { id := "reward_shove_1080p", description := "Reward screen shove attempt reqY=12 clears top bar y=84 to y=92"
      viewportW := 1920, viewportH := 1080, topBarBottomY := 84, margin := 8, deckW := 420, deckH := 44, reqX := 750, reqY := 12 }
  , { id := "negative_coords_1080p", description := "Negative requested coords clamp cleanly inside safe zone"
      viewportW := 1920, viewportH := 1080, topBarBottomY := 84, margin := 8, deckW := 420, deckH := 44, reqX := -50, reqY := -20 }
  , { id := "bottom_right_overflow_1080p", description := "Bottom-right overflow clamps inside 1920x1080 margins"
      viewportW := 1920, viewportH := 1080, topBarBottomY := 84, margin := 8, deckW := 420, deckH := 44, reqX := 1900, reqY := 1070 }
  , { id := "topbar_shove_720p", description := "1280x720 top-bar shove clamps to y=92"
      viewportW := 1280, viewportH := 720, topBarBottomY := 84, margin := 8, deckW := 420, deckH := 44, reqX := 100, reqY := 0 }
  , { id := "interior_noop_720p", description := "1280x720 interior position passes through unchanged"
      viewportW := 1280, viewportH := 720, topBarBottomY := 84, margin := 8, deckW := 420, deckH := 44, reqX := 200, reqY := 200 }
  , { id := "bottom_right_overflow_1200p", description := "1920x1200 overflow clamps inside margins"
      viewportW := 1920, viewportH := 1200, topBarBottomY := 84, margin := 8, deckW := 420, deckH := 44, reqX := 1800, reqY := 1190 }
  , { id := "exact_top_boundary_1200p", description := "Exact top safe boundary y=92 stays unchanged"
      viewportW := 1920, viewportH := 1200, topBarBottomY := 84, margin := 8, deckW := 420, deckH := 44, reqX := 400, reqY := 92 }
  , { id := "degenerate_small_viewport", description := "Degenerate small viewport still clears top bar y=84"
      viewportW := 300, viewportH := 100, topBarBottomY := 84, margin := 8, deckW := 420, deckH := 44, reqX := 10, reqY := 10 }
  ]

private def emitHudClampJson : List String :=
  hudClampCases.map (fun c =>
    let (cx, cy) := clampControlDeckPos c.viewportW c.viewportH c.topBarBottomY c.margin c.deckW c.deckH c.reqX c.reqY
    jObj 4
      [ ("id", jStr c.id)
      , ("description", jStr c.description)
      , ("viewportW", jNat c.viewportW)
      , ("viewportH", jNat c.viewportH)
      , ("topBarBottomY", jNat c.topBarBottomY)
      , ("margin", jNat c.margin)
      , ("deckW", jNat c.deckW)
      , ("deckH", jNat c.deckH)
      , ("reqX", jInt c.reqX)
      , ("reqY", jInt c.reqY)
      , ("expectedX", jInt cx)
      , ("expectedY", jInt cy)
      ])

private def emitTutorSemanticsJson : String :=
  jObj 0
    [ ("spec", jStr "BotTheSpireSpec.TutorSemantics")
    , ("theorems", jArrInline
        [ jStr "normalizeTargetPercents_length"
        , jStr "normalizeTargetPercents_sum_100"
        , jStr "normalizeTargetPercents_bounded"
        , jStr "selectGoldTarget_unique_when_nonempty"
        , jStr "selectGoldTarget_achieves_max"
        , jStr "decision_surface_all_complete"
        , jStr "decision_surface_count"
        , jStr "canonical_overlay_names_handled"
        , jStr "unknown_overlay_emits_gap"
        , jStr "handled_surface_never_blank_when_legal"
        , jStr "multipick_remains_active_while_picks_remain"
        , jStr "multipick_done_clears_suggestions"
        , jStr "disabled_tutor_or_surface_no_suggestions"
        , jStr "mulligan_action_kind_all_complete"
        , jStr "mulligan_action_kind_count"
        , jStr "mulligan_intercepts_all_kinds_above_threshold"
        , jStr "mulligan_intercepts_rest_site_mend_ally"
        , jStr "mulligan_allows_when_disabled_or_bypassed_or_below_threshold"
        , jStr "mulligan_intercept_iff"
        , jStr "displayActNumber_ge_one"
        , jStr "displayActNumber_act2_tez"
        , jStr "displayActNumber_acts_0_to_3"
        , jStr "displayActNumber_injective"
        , jStr "clamped_deck_clears_top_hud"
        , jStr "clamped_deck_zero_topbar_overlap"
        , jStr "clamped_deck_inside_viewport"
        ])
    , ("targetNormVectors", jArr 2 emitTargetNormJson)
    , ("surfaceLookupVectors", jArr 2 emitSurfaceLookupJson)
    , ("multiPickVectors", jArr 2 emitMultiPickJson)
    , ("mulliganVectors", jArr 2 emitMulliganJson)
    , ("displayActVectors", jArr 2 emitDisplayActJson)
    , ("hudSafeZoneVectors", jArr 2 emitHudClampJson)
    ]

end TutorSemanticsVectors

/-! ### Main Entry Point -/

def main (args : List String) : IO Unit := do
  let outDir : System.FilePath :=
    match args with
    | dir :: _ => System.FilePath.mk dir
    | []       => System.FilePath.mk "../vectors"
  IO.FS.createDirAll outDir
  let files : List (String × String) :=
    [ ("manual_hold_vectors.json", emitManualHoldJson)
    , ("tutor_visibility_vectors.json", emitTutorVisibilityJson)
    , ("rest_site_afk_vectors.json", emitRestSiteAfkJson)
    , ("decision_coverage_vectors.json", emitDecisionCoverageJson)
    , ("safe_regret_vectors.json", emitSafeRegretJson)
    , ("board_crdt_vectors.json", emitBoardCrdtJson)
    , ("dojo_save_vectors.json", emitDojoSaveJson)
    , ("negotiation_vectors.json", emitNegotiationJson)
    , ("film_room_buffer_vectors.json", emitFilmRoomJson)
    , ("golf_grader_vectors.json", emitGolfGraderJson)
    , ("move_badges_vectors.json", emitMoveBadgesJson)
    , ("tutor_semantics_vectors.json", emitTutorSemanticsJson)
    ]
  for (name, body) in files do
    let path := outDir / name
    IO.FS.writeFile path (body ++ "\n")
    IO.println s!"wrote {path}"
