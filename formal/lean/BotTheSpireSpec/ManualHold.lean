/-!
# ManualHold — Formal Specification of `ManualHoldPolicy.cs`

Models the strict User Wait contract vs. Beat 1 Telegraph counter-ping windows:
- Once the human issues `Wait`, bots stay held indefinitely with zero wall-clock auto-expiry
  and zero premature release when the human plays cards or drinks potions.
- A user manual hold transitions `held: true -> false` ONLY on explicit `Go`, `EndTurn`,
  or `CombatEnd`.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.ManualHold

/-- Exact mirror of `ManualHoldPolicy.ShouldReleaseHoldOnTick`. -/
def shouldReleaseHoldOnTick
    (manualHoldRequested : Bool)
    (isTelegraph : Bool)
    (inCombat : Bool)
    (anyHumanStillActing : Bool)
    (humanActedSinceHold : Bool)
    (nowMs : Nat)
    (holdUntilMs : Nat) : Bool :=
  if !manualHoldRequested then
    false
  else if !inCombat || !anyHumanStillActing then
    true
  else if !isTelegraph then
    false
  else
    let expired := decide (holdUntilMs > 0) && decide (nowMs >= holdUntilMs)
    humanActedSinceHold || expired

/-- Exact mirror of `ManualHoldPolicy.ShouldBlockAllBotCombatActions`. -/
def shouldBlockAllBotCombatActions
    (manualHoldRequested : Bool)
    (isTelegraph : Bool)
    (inCombat : Bool)
    (anyHumanStillActing : Bool)
    (humanActedSinceHold : Bool)
    (nowMs : Nat)
    (holdUntilMs : Nat) : Bool :=
  if !manualHoldRequested then
    false
  else
    !shouldReleaseHoldOnTick
      manualHoldRequested isTelegraph inCombat anyHumanStillActing
      humanActedSinceHold nowMs holdUntilMs

/-- Stateful combat hold state for trace-level safety proofs. -/
structure HoldState where
  held : Bool
  isTelegraph : Bool
  inCombat : Bool
  anyHumanStillActing : Bool
  humanActedSinceHold : Bool
  nowMs : Nat
  holdUntilMs : Nat
  deriving Repr, DecidableEq, BEq

/-- Events affecting hold state during combat. -/
inductive HoldEvent where
  | Wait
  | StartTelegraph (durationMs : Nat)
  | Tick (dt : Nat)
  | HumanCardPlay
  | Go
  | EndTurn
  | CombatEnd
  deriving Repr, DecidableEq, BEq

/-- Whether AI bots are currently permitted to execute combat actions. -/
def botsAllowed (s : HoldState) : Bool :=
  !shouldBlockAllBotCombatActions
    s.held s.isTelegraph s.inCombat s.anyHumanStillActing
    s.humanActedSinceHold s.nowMs s.holdUntilMs

/-- Evaluate tick-release policy and clear hold if released. -/
private def applyPolicy (s : HoldState) : HoldState :=
  if shouldReleaseHoldOnTick
      s.held s.isTelegraph s.inCombat s.anyHumanStillActing
      s.humanActedSinceHold s.nowMs s.holdUntilMs then
    { s with held := false, isTelegraph := false, holdUntilMs := 0 }
  else
    s

/-- Single-step transition function for the Manual Hold state machine. -/
def step (s : HoldState) (e : HoldEvent) : HoldState :=
  match e with
  | .Wait =>
      if s.inCombat && s.anyHumanStillActing then
        { s with
          held := true
          isTelegraph := false
          humanActedSinceHold := false
          holdUntilMs := 0 }
      else
        { s with
          held := false
          isTelegraph := false
          humanActedSinceHold := false
          holdUntilMs := 0 }
  | .StartTelegraph durationMs =>
      if s.inCombat && s.anyHumanStillActing then
        { s with
          held := true
          isTelegraph := true
          humanActedSinceHold := false
          holdUntilMs := s.nowMs + durationMs }
      else
        { s with
          held := false
          isTelegraph := false
          humanActedSinceHold := false
          holdUntilMs := 0 }
  | .Tick dt =>
      applyPolicy { s with nowMs := s.nowMs + dt }
  | .HumanCardPlay =>
      applyPolicy { s with humanActedSinceHold := true }
  | .Go =>
      { s with held := false, isTelegraph := false, holdUntilMs := 0 }
  | .EndTurn =>
      applyPolicy { s with anyHumanStillActing := false }
  | .CombatEnd =>
      applyPolicy { s with inCombat := false }

/-- Execute a finite sequence of events. -/
def runTrace (s : HoldState) (evts : List HoldEvent) : HoldState :=
  evts.foldl step s

/-- Predicate characterizing non-releasing events (`Tick` and `HumanCardPlay`). -/
def isPassiveOrHumanPlay : HoldEvent → Prop
  | .Tick _ => True
  | .HumanCardPlay => True
  | _ => False

/-- Core stateless guarantee: user manual hold NEVER auto-releases while in combat with an acting human. -/
theorem user_manual_hold_never_releases_on_tick
    (humanActedSinceHold : Bool) (nowMs holdUntilMs : Nat) :
    shouldReleaseHoldOnTick true false true true humanActedSinceHold nowMs holdUntilMs = false ∧
    shouldBlockAllBotCombatActions true false true true humanActedSinceHold nowMs holdUntilMs = true := by
  simp [shouldReleaseHoldOnTick, shouldBlockAllBotCombatActions]

/-- Invariant preservation under a single `Tick` or `HumanCardPlay`. -/
private theorem passive_or_play_preserves_wait_invariant
    (s : HoldState) (e : HoldEvent)
    (hHeld : s.held = true)
    (hNotTel : s.isTelegraph = false)
    (hCombat : s.inCombat = true)
    (hActing : s.anyHumanStillActing = true)
    (hEv : isPassiveOrHumanPlay e) :
    (step s e).held = true ∧
    (step s e).isTelegraph = false ∧
    (step s e).inCombat = true ∧
    (step s e).anyHumanStillActing = true := by
  cases e with
  | Tick dt =>
      simp [step, applyPolicy, shouldReleaseHoldOnTick, hHeld, hNotTel, hCombat, hActing]
  | HumanCardPlay =>
      simp [step, applyPolicy, shouldReleaseHoldOnTick, hHeld, hNotTel, hCombat, hActing]
  | Wait => cases hEv
  | StartTelegraph _ => cases hEv
  | Go => cases hEv
  | EndTurn => cases hEv
  | CombatEnd => cases hEv

/-- Inductive helper over arbitrary lists of `Tick` and `HumanCardPlay` events. -/
private theorem trace_preserves_wait_invariant
    (evts : List HoldEvent)
    (hAll : ∀ e ∈ evts, isPassiveOrHumanPlay e) :
    ∀ s : HoldState,
      s.held = true →
      s.isTelegraph = false →
      s.inCombat = true →
      s.anyHumanStillActing = true →
      (runTrace s evts).held = true ∧
      (runTrace s evts).isTelegraph = false ∧
      (runTrace s evts).inCombat = true ∧
      (runTrace s evts).anyHumanStillActing = true := by
  induction evts with
  | nil =>
      intro s hHeld hNotTel hCombat hActing
      simp [runTrace, hHeld, hNotTel, hCombat, hActing]
  | cons e rest ih =>
      intro s hHeld hNotTel hCombat hActing
      have hEv : isPassiveOrHumanPlay e := hAll e (by simp)
      have hRest : ∀ x ∈ rest, isPassiveOrHumanPlay x := fun x hx => hAll x (by simp [hx])
      have hStep := passive_or_play_preserves_wait_invariant s e hHeld hNotTel hCombat hActing hEv
      simpa [runTrace, List.foldl] using
        ih hRest (step s e) hStep.1 hStep.2.1 hStep.2.2.1 hStep.2.2.2

/--
**Theorem (`wait_never_auto_expires`)**:
After the human issues `Wait` during active combat while acting, ANY finite sequence of
`Tick dt` and `HumanCardPlay` events preserves `held = true` AND `botsAllowed = false`.
-/
theorem wait_never_auto_expires
    (s : HoldState) (evts : List HoldEvent)
    (hCombat : s.inCombat = true)
    (hActing : s.anyHumanStillActing = true)
    (hAll : ∀ e ∈ evts, isPassiveOrHumanPlay e) :
    let s' := runTrace (step s .Wait) evts
    s'.held = true ∧ botsAllowed s' = false := by
  have hAfterWait :
      (step s .Wait).held = true ∧
      (step s .Wait).isTelegraph = false ∧
      (step s .Wait).inCombat = true ∧
      (step s .Wait).anyHumanStillActing = true := by
    simp [step, hCombat, hActing]
  have hInv :=
    trace_preserves_wait_invariant evts hAll (step s .Wait)
      hAfterWait.1 hAfterWait.2.1 hAfterWait.2.2.1 hAfterWait.2.2.2
  refine ⟨hInv.1, ?_⟩
  simp [botsAllowed, shouldBlockAllBotCombatActions, shouldReleaseHoldOnTick,
    hInv.1, hInv.2.1, hInv.2.2.1, hInv.2.2.2]

/--
**Theorem (`only_explicit_exit_releases`)**:
From a user-held state (`held = true`, `isTelegraph = false`, `inCombat = true`,
`anyHumanStillActing = true`), `held` transitions `true -> false` ONLY on `Go`, `EndTurn`,
or `CombatEnd`.
-/
theorem only_explicit_exit_releases
    (s : HoldState) (e : HoldEvent)
    (hHeld : s.held = true)
    (hNotTel : s.isTelegraph = false)
    (hCombat : s.inCombat = true)
    (hActing : s.anyHumanStillActing = true)
    (hReleased : (step s e).held = false) :
    e = .Go ∨ e = .EndTurn ∨ e = .CombatEnd := by
  cases e with
  | Go => exact Or.inl rfl
  | EndTurn => exact Or.inr (Or.inl rfl)
  | CombatEnd => exact Or.inr (Or.inr rfl)
  | Wait =>
      simp [step, hCombat, hActing] at hReleased
  | StartTelegraph d =>
      simp [step, hCombat, hActing] at hReleased
  | Tick dt =>
      simp [step, applyPolicy, shouldReleaseHoldOnTick, hHeld, hNotTel, hCombat, hActing] at hReleased
  | HumanCardPlay =>
      simp [step, applyPolicy, shouldReleaseHoldOnTick, hHeld, hNotTel, hCombat, hActing] at hReleased

/-- Explicit exit events ALWAYS release a user hold and unblock bots. -/
theorem explicit_exits_always_release
    (s : HoldState) :
    (step s .Go).held = false ∧
    (step s .EndTurn).held = false ∧
    (step s .CombatEnd).held = false := by
  cases h : s.held <;>
    simp [step, applyPolicy, shouldReleaseHoldOnTick, h]

/-- Telegraph counter-ping window releases on timeout (`holdUntilMs > 0` and `nowMs >= holdUntilMs`). -/
theorem telegraph_releases_on_timeout
    (humanActed : Bool) (nowMs holdUntilMs : Nat)
    (hPos : holdUntilMs > 0) (hGe : nowMs >= holdUntilMs) :
    shouldReleaseHoldOnTick true true true true humanActed nowMs holdUntilMs = true := by
  simp [shouldReleaseHoldOnTick, hPos, hGe]

/-- Telegraph counter-ping window releases immediately when the human plays a card. -/
theorem telegraph_releases_on_human_play
    (nowMs holdUntilMs : Nat) :
    shouldReleaseHoldOnTick true true true true true nowMs holdUntilMs = true := by
  simp [shouldReleaseHoldOnTick]

end BotTheSpireSpec.ManualHold
