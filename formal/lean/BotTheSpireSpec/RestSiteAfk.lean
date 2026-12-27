/-!
# RestSiteAfk — Formal Specification of `RestSiteAfkDecisionGate.cs`

Models the Campfire (`RestSiteRoom`) BRB Autopilot decision gate and proves
Progress / No-Deadlock invariants:
- `already_acted_never_deadlocks`: when `totalOptionCount = 0` and
  `(proceedButtonEnabled || hasChosenOptionInSync || isMapOpen)`, the gate NEVER
  waits forever — it immediately marks local acted and/or advances to Proceed!
- `dead_ai_never_blocks_proceed`: dead or disconnected AI seats never block
  `areAllAliveAiBotsActed`.
- `zero_enabled_options_escapes_to_proceed`: when all options are disabled
  (`totalOptionCount > 0 ∧ enabledOptionCount = 0`), the gate escapes cleanly to
  `ForceEnableAndClickProceed` (or `ClickProceed` if already enabled) instead of hanging.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.RestSiteAfk

/-- Exact mirror of `RestSiteAfkDecisionGate.MaxConsecutiveDispatchFailures`. -/
def maxConsecutiveDispatchFailures : Nat := 5

/-- Exact mirror of `RestSiteAfkAction`. -/
inductive RestSiteAfkAction where
  | Wait
  | MarkActedAndWait
  | ChooseOption
  | ClickProceed
  | ForceEnableAndClickProceed
  deriving Repr, DecidableEq, BEq

/-- Exact mirror of `RestSiteAfkSnapshot`. -/
structure RestSiteAfkSnapshot where
  localAlive : Bool
  localAlreadyMarkedActed : Bool
  localRestInFlight : Bool
  roomUiReady : Bool
  choicesVisible : Bool
  totalOptionCount : Nat
  enabledOptionCount : Nat
  hasChosenOptionInSync : Bool
  proceedButtonEnabled : Bool
  allAliveAiBotsActed : Bool
  hasPendingMendTarget : Bool
  isTargetSelectionOpen : Bool
  hasBlockingOverlay : Bool
  hasOpenModal : Bool
  isMapOpen : Bool
  hasPendingRemoteChoices : Bool
  hasCardSelectInFlight : Bool
  canAttemptProceed : Bool
  isRetryBackoffActive : Bool
  consecutiveDispatchFailures : Nat
  proceedEnableGraceElapsed : Bool
  deriving Repr, DecidableEq, BEq

/-- Exact mirror of `RestSiteAfkDecision`. -/
structure RestSiteAfkDecision where
  action : RestSiteAfkAction
  shouldMarkLocalActed : Bool
  reason : String
  deriving Repr, DecidableEq, BEq

/-- Helper matching Phase 2 (after local seat has acted or was determined completed). -/
private def evaluatePhase2 (s : RestSiteAfkSnapshot) (shouldMarkActed : Bool) : RestSiteAfkDecision :=
  if !s.allAliveAiBotsActed then
    { action := if shouldMarkActed then .MarkActedAndWait else .Wait
      shouldMarkLocalActed := shouldMarkActed
      reason := "waiting_for_alive_ai_bots" }
  else if !s.roomUiReady then
    { action := if shouldMarkActed then .MarkActedAndWait else .Wait
      shouldMarkLocalActed := shouldMarkActed
      reason := "room_ui_not_ready_for_proceed" }
  else if !s.canAttemptProceed then
    { action := if shouldMarkActed then .MarkActedAndWait else .Wait
      shouldMarkLocalActed := shouldMarkActed
      reason := "proceed_cooldown" }
  else if s.proceedButtonEnabled then
    { action := .ClickProceed
      shouldMarkLocalActed := shouldMarkActed
      reason := if shouldMarkActed then "already_acted_click_proceed" else "click_proceed" }
  else
    let mustForceEnableProceed :=
      !s.localAlive
      || (decide (s.totalOptionCount > 0) && decide (s.enabledOptionCount = 0))
      || decide (s.consecutiveDispatchFailures >= maxConsecutiveDispatchFailures)
      || s.proceedEnableGraceElapsed
    if mustForceEnableProceed then
      { action := .ForceEnableAndClickProceed
        shouldMarkLocalActed := shouldMarkActed
        reason := "force_enable_proceed" }
    else
      { action := if shouldMarkActed then .MarkActedAndWait else .Wait
        shouldMarkLocalActed := shouldMarkActed
        reason := "waiting_for_proceed_enable" }

/-- Exact 1-for-1 mirror of `RestSiteAfkDecisionGate.Evaluate`. -/
def evaluate (s : RestSiteAfkSnapshot) : RestSiteAfkDecision :=
  if s.localRestInFlight then
    { action := .Wait
      shouldMarkLocalActed := false
      reason := "rest_in_flight" }
  else
    let alreadyCompletedBeforeBrr :=
      !s.localAlive
      || (decide (s.totalOptionCount = 0) && (s.proceedButtonEnabled || s.hasChosenOptionInSync || s.isMapOpen))
      || (decide (s.totalOptionCount > 0) && decide (s.enabledOptionCount = 0))
    if s.isMapOpen then
      if !s.localAlreadyMarkedActed && alreadyCompletedBeforeBrr then
        { action := .MarkActedAndWait
          shouldMarkLocalActed := true
          reason := "human_already_opened_map" }
      else
        { action := .Wait
          shouldMarkLocalActed := false
          reason := "map_already_open" }
    else if s.hasOpenModal
      || s.hasBlockingOverlay
      || s.isTargetSelectionOpen
      || s.hasPendingMendTarget
      || s.hasPendingRemoteChoices
      || s.hasCardSelectInFlight then
      { action := .Wait
        shouldMarkLocalActed := false
        reason := "blocked_by_ui_or_choice" }
    else if !s.localAlreadyMarkedActed then
      if alreadyCompletedBeforeBrr then
        evaluatePhase2 s true
      else if !s.roomUiReady || decide (s.totalOptionCount = 0) then
        { action := .Wait
          shouldMarkLocalActed := false
          reason := "waiting_for_room_or_options" }
      else if !s.choicesVisible && !s.proceedButtonEnabled then
        { action := .Wait
          shouldMarkLocalActed := false
          reason := "waiting_for_choices_visible" }
      else if decide (s.consecutiveDispatchFailures >= maxConsecutiveDispatchFailures) then
        evaluatePhase2 s true
      else if s.isRetryBackoffActive then
        { action := .Wait
          shouldMarkLocalActed := false
          reason := "retry_backoff" }
      else
        { action := .ChooseOption
          shouldMarkLocalActed := false
          reason := "choose_campfire_option" }
    else
      evaluatePhase2 s false

/-- Predicate asserting no modal / overlay / target / remote / card-select UI blocker is open. -/
def noUiBlockers (s : RestSiteAfkSnapshot) : Prop :=
  s.hasOpenModal = false ∧
  s.hasBlockingOverlay = false ∧
  s.isTargetSelectionOpen = false ∧
  s.hasPendingMendTarget = false ∧
  s.hasPendingRemoteChoices = false ∧
  s.hasCardSelectInFlight = false

/-- AI seat state for `areAllAliveAiBotsActed`. -/
structure AiSeatStatus where
  seatId : Nat
  aliveAndConnected : Bool
  acted : Bool
  deriving Repr, DecidableEq, BEq

/-- Exact mirror of `RestSiteAfkDecisionGate.AreAllAliveAiBotsActed`. -/
def areAllAliveAiBotsActed (seats : List AiSeatStatus) : Bool :=
  seats.all (fun st => !st.aliveAndConnected || st.acted)

/-- Helper scanning for the first enabled option index. -/
private def firstEnabledIdxAux (flags : List Bool) (idx : Nat) : Int :=
  match flags with
  | [] => -1
  | f :: rest => if f then Int.ofNat idx else firstEnabledIdxAux rest (idx + 1)

/-- Helper checking if an option index is in bounds and enabled. -/
private def isEnabledAt (optionEnabledFlags : List Bool) (idx : Int) : Bool :=
  if idx < 0 then false
  else
    match optionEnabledFlags[idx.toNat]? with
    | some true => true
    | _ => false

/-- Exact mirror of `RestSiteAfkDecisionGate.ResolveOptionIndex`. -/
def resolveOptionIndex (proposedIndex : Int) (optionEnabledFlags : List Bool) (fallbackIndex : Int := -1) : Int :=
  if optionEnabledFlags.isEmpty then
    -1
  else if isEnabledAt optionEnabledFlags proposedIndex then
    proposedIndex
  else if isEnabledAt optionEnabledFlags fallbackIndex then
    fallbackIndex
  else
    firstEnabledIdxAux optionEnabledFlags 0

/-- Exact mirror of `RestSiteAfkDecisionGate.IsLocalSeatRestCompletedForMapVote`. -/
def isLocalSeatRestCompletedForMapVote
    (localAlreadyMarkedActed : Bool)
    (localAlive : Bool)
    (totalOptionCount : Nat)
    (enabledOptionCount : Nat)
    (hasChosenOptionInSync : Bool)
    (proceedButtonEnabled : Bool)
    (mapOpen : Bool) : Bool :=
  if localAlreadyMarkedActed || !localAlive then true
  else if decide (totalOptionCount = 0) && (proceedButtonEnabled || hasChosenOptionInSync || mapOpen) then true
  else if decide (totalOptionCount > 0) && decide (enabledOptionCount = 0) then true
  else false

private theorem phase2_shouldMark_never_wait (s : RestSiteAfkSnapshot) :
    (evaluatePhase2 s true).shouldMarkLocalActed = true ∧
    (evaluatePhase2 s true).action ≠ .Wait := by
  unfold evaluatePhase2
  split
  · simp
  · split
    · simp
    · split
      · simp
      · split
        · simp
        · dsimp only
          split <;> simp

/--
**Theorem (`already_acted_never_deadlocks`)**:
When `totalOptionCount = 0` and `(proceedButtonEnabled || hasChosenOptionInSync || isMapOpen)`
while not in-flight and not yet marked acted (and no modal/overlay blocker if map is closed),
the gate NEVER waits passively — it immediately marks acted and/or advances (`action ≠ .Wait`)!
-/
theorem already_acted_never_deadlocks
    (s : RestSiteAfkSnapshot)
    (hNotInFlight : s.localRestInFlight = false)
    (hNotMarked : s.localAlreadyMarkedActed = false)
    (hZeroOpts : s.totalOptionCount = 0)
    (hDoneSignal : s.proceedButtonEnabled = true ∨ s.hasChosenOptionInSync = true ∨ s.isMapOpen = true)
    (hNoBlock : s.isMapOpen = false → noUiBlockers s) :
    (evaluate s).shouldMarkLocalActed = true ∧ (evaluate s).action ≠ .Wait := by
  cases hMap : s.isMapOpen
  · have ⟨h1, h2, h3, h4, h5, h6⟩ := hNoBlock hMap
    rcases hDoneSignal with hProc | hSync | hOpen
    · simp [evaluate, hNotInFlight, hNotMarked, hZeroOpts, hMap, h1, h2, h3, h4, h5, h6, hProc]
      exact phase2_shouldMark_never_wait s
    · simp [evaluate, hNotInFlight, hNotMarked, hZeroOpts, hMap, h1, h2, h3, h4, h5, h6, hSync]
      exact phase2_shouldMark_never_wait s
    · simp [hMap] at hOpen
  · simp [evaluate, hNotInFlight, hNotMarked, hZeroOpts, hMap]

/-- Corollary: When already-acted human + ProceedButton enabled + room ready + AI bots ready, clicks Proceed on same tick! -/
theorem already_acted_with_proceed_clicks_immediately
    (s : RestSiteAfkSnapshot)
    (hNotInFlight : s.localRestInFlight = false)
    (hNotMarked : s.localAlreadyMarkedActed = false)
    (hZeroOpts : s.totalOptionCount = 0)
    (hMapClosed : s.isMapOpen = false)
    (hNoBlock : noUiBlockers s)
    (hBots : s.allAliveAiBotsActed = true)
    (hUi : s.roomUiReady = true)
    (hCanProceed : s.canAttemptProceed = true)
    (hProc : s.proceedButtonEnabled = true) :
    (evaluate s).action = .ClickProceed ∧ (evaluate s).shouldMarkLocalActed = true := by
  rcases hNoBlock with ⟨h1, h2, h3, h4, h5, h6⟩
  simp [evaluate, evaluatePhase2, hNotInFlight, hNotMarked, hZeroOpts, hMapClosed,
    h1, h2, h3, h4, h5, h6, hBots, hUi, hCanProceed, hProc]

/--
**Theorem (`dead_ai_never_blocks_proceed`)**:
Dead or disconnected AI seats (`aliveAndConnected = false`) NEVER block `areAllAliveAiBotsActed`,
even when `acted = false`.
-/
theorem dead_ai_never_blocks_proceed
    (seats : List AiSeatStatus)
    (hAliveActed : ∀ st ∈ seats, st.aliveAndConnected = true → st.acted = true) :
    areAllAliveAiBotsActed seats = true := by
  unfold areAllAliveAiBotsActed
  rw [List.all_eq_true]
  intro st hMem
  cases hAlive : st.aliveAndConnected
  · simp
  · simp [hAliveActed st hMem hAlive]

/-- Corollary: Prepending a dead/disconnected unacted AI bot does not change `areAllAliveAiBotsActed`. -/
theorem dead_ai_seat_is_ignored (seatId : Nat) (acted : Bool) (rest : List AiSeatStatus) :
    areAllAliveAiBotsActed ({ seatId := seatId, aliveAndConnected := false, acted := acted } :: rest) =
    areAllAliveAiBotsActed rest := by
  simp [areAllAliveAiBotsActed]

/--
**Theorem (`zero_enabled_options_escapes_to_proceed`)**:
When all campfire options are disabled (`totalOptionCount > 0 ∧ enabledOptionCount = 0`),
with map closed, no UI blockers, room UI ready, alive AI bots done, and proceed button disabled,
the gate escapes cleanly to `ForceEnableAndClickProceed` instead of hanging!
-/
theorem zero_enabled_options_escapes_to_proceed
    (s : RestSiteAfkSnapshot)
    (hNotInFlight : s.localRestInFlight = false)
    (hTotalPos : s.totalOptionCount > 0)
    (hZeroEnabled : s.enabledOptionCount = 0)
    (hMapClosed : s.isMapOpen = false)
    (hNoBlock : noUiBlockers s)
    (hBots : s.allAliveAiBotsActed = true)
    (hUi : s.roomUiReady = true)
    (hCanProceed : s.canAttemptProceed = true)
    (hProcDisabled : s.proceedButtonEnabled = false) :
    (evaluate s).action = .ForceEnableAndClickProceed := by
  rcases hNoBlock with ⟨h1, h2, h3, h4, h5, h6⟩
  cases hMarked : s.localAlreadyMarkedActed <;>
    simp [evaluate, evaluatePhase2, hNotInFlight, hTotalPos, hZeroEnabled, hMapClosed,
      h1, h2, h3, h4, h5, h6, hBots, hUi, hCanProceed, hProcDisabled, hMarked]

private theorem firstEnabledIdxAux_nonneg_of_mem_true (flags : List Bool) (idx : Nat)
    (h : true ∈ flags) :
    firstEnabledIdxAux flags idx ≥ 0 := by
  induction flags generalizing idx with
  | nil => cases h
  | cons f rest ih =>
      unfold firstEnabledIdxAux
      cases f
      · simp at h
        exact ih (idx + 1) h
      · exact Int.natCast_nonneg idx

private theorem isEnabledAt_true_nonneg (flags : List Bool) (idx : Int)
    (h : isEnabledAt flags idx = true) : idx ≥ 0 := by
  unfold isEnabledAt at h
  by_cases hNeg : idx < 0
  · simp [hNeg] at h
  · omega

/-- `resolveOptionIndex` never returns `-1` (skip) while at least one enabled campfire option exists. -/
theorem resolve_option_never_skips_when_enabled_exists
    (proposed fallback : Int) (flags : List Bool)
    (hExists : true ∈ flags) :
    resolveOptionIndex proposed flags fallback ≥ 0 := by
  have hNonEmpty : flags.isEmpty = false := by
    cases flags with
    | nil => cases hExists
    | cons _ _ => rfl
  unfold resolveOptionIndex
  simp only [hNonEmpty, Bool.false_eq_true, ↓reduceIte]
  cases hProp : isEnabledAt flags proposed
  · cases hFall : isEnabledAt flags fallback
    · simp [firstEnabledIdxAux_nonneg_of_mem_true flags 0 hExists]
    · simp [isEnabledAt_true_nonneg flags fallback hFall]
  · simp [isEnabledAt_true_nonneg flags proposed hProp]

end BotTheSpireSpec.RestSiteAfk
