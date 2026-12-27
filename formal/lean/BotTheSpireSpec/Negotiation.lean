/-!
# Negotiation — Formal Specification of `NegotiationGate.cs` (Beat 3 Negotiated Agency)

Models the per-seat bargaining FSM (`_pending[seat]`, 18 000 ms Step-2 escalation window) and the
discrete outcome logic of `NegotiationGate.Evaluate`.

## Abstraction of the stochastic / floating-point core
`Evaluate` computes a logistic compliance probability `pComply` (float32 `Sigmoid`, decaying Brehm
reactance `exp(-dt/30s)`) and draws `roll = rng.NextDouble()`. Those two continuous quantities only
ever reach the outcome logic through two Booleans, which this spec takes as an **adversarial
oracle**:

* `rawComply   := roll < pComply`
* `lowCompliance := pComply < 0.65`

Every safety theorem below is universally quantified over the oracle, i.e. it holds for EVERY
PRNG roll, personality, OCEAN trait, quirk, tilt, relationship and reactance value.

## Safe-Mode Non-Griefing Invariant (spec ↔ code discrepancy fixed in Phase 2)
`NegotiationGate.cs` documented (`BuildNegotiationReply`: *"Doubled down on Step 2+ (only occurs in
Spicy/FullGremlin … & non-safe!)"*) that a Safe-Mode bot never refuses an insisted (Step ≥ 2)
directive, but the original clamp only covered `(SafeMode ∧ Urgent) ∨ ChaosOff`. A Safe-Mode,
non-urgent Step-2 ask could still roll `Refuse`. Phase 2 closed the gap in the C# clamp
(`isSafeMode && (isUrgent || escalationStep >= 2)`); this spec models the fixed code.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.Negotiation

/-- Exact mirror of `DirectiveKind` (numeric values match the C# `byte` enum). -/
inductive Directive where
  | UsePotions
  | SavePotions
  | FocusTarget
  | GoAggressive
  | PlaySafe
  | BalancedStance
  | MendMe
  | MapRouteVeto
  | ManualHold
  deriving Repr, DecidableEq

def Directive.toName : Directive → String
  | .UsePotions => "UsePotions"
  | .SavePotions => "SavePotions"
  | .FocusTarget => "FocusTarget"
  | .GoAggressive => "GoAggressive"
  | .PlaySafe => "PlaySafe"
  | .BalancedStance => "BalancedStance"
  | .MendMe => "MendMe"
  | .MapRouteVeto => "MapRouteVeto"
  | .ManualHold => "ManualHold"

/-- Exact mirror of `NegotiationOutcome`. -/
inductive Outcome where
  | Comply
  | GrumbledComply
  | Refuse
  | CounterMend
  deriving Repr, DecidableEq

def Outcome.toName : Outcome → String
  | .Comply => "Comply"
  | .GrumbledComply => "GrumbledComply"
  | .Refuse => "Refuse"
  | .CounterMend => "CounterMend"

def maxSeats : Nat := 4
def escalationWindowMs : Nat := 18000
/-- `UrgentThreshold = 0.70f`, in permille. -/
def urgentThresholdPermille : Int := 700
def chaosOff : Int := 0
def chaosSubtle : Int := 1

/-- Mirror of `PendingNegotiation` (C# `default` = all-zero / `UsePotions`). -/
structure Pending where
  active : Bool
  directive : Directive
  askCount : Nat
  firstAskMs : Nat
  lastAskMs : Nat
  deriving Repr, DecidableEq

def Pending.empty : Pending := ⟨false, .UsePotions, 0, 0, 0⟩

/-- The gate's per-seat pending table (reactance is folded into the oracle; see module doc). -/
structure GateState where
  pending : Nat → Pending

def GateState.initial : GateState := ⟨fun _ => Pending.empty⟩

def GateState.set (st : GateState) (seat : Nat) (p : Pending) : GateState :=
  ⟨fun i => if i = seat then p else st.pending i⟩

/-- Discrete projection of `NegotiationRequest` consumed by the outcome logic. -/
structure Request where
  seat : Int
  directive : Directive
  forceComply : Bool
  safeMode : Bool
  /-- Raw `ChaosLevel` (normalised by `BotSoul.NormalizePersonalityChaos`). -/
  chaosLevel : Int
  /-- Raw `Urgency` in permille (clamped to `[0, 1000]`). -/
  urgencyPermille : Int
  /-- `agreeableness < 0f` after clamping. -/
  agreeablenessNegative : Bool
  /-- Integer-valued `RelationshipScore` in `[-5, 5]`. -/
  relationship : Int
  /-- `HasQuirkConflict(req)`. -/
  quirkConflict : Bool
  nowMs : Nat
  deriving Repr, DecidableEq

/-- Adversarial abstraction of the PRNG roll and float32 logistic (see module doc). -/
structure Oracle where
  rawComply : Bool
  lowCompliance : Bool
  deriving Repr, DecidableEq

/-- Mirror of `NegotiationDecision` (minus the cosmetic reply / prompt strings). -/
structure Decision where
  outcome : Outcome
  applyMechanical : Bool
  createsMendDebt : Bool
  escalationStep : Nat
  wasSafeModeClamped : Bool
  deriving Repr, DecidableEq

/-- `BotSoul.NormalizePersonalityChaos` = `Math.Clamp(level, 0, 3)`. -/
def normChaos (c : Int) : Int := max 0 (min c 3)

def clampUrgency (u : Int) : Int := max 0 (min u 1000)

def isSafeMode (r : Request) : Bool := r.safeMode || decide (normChaos r.chaosLevel ≤ chaosSubtle)
def isUrgent (r : Request) : Bool := decide (clampUrgency r.urgencyPermille ≥ urgentThresholdPermille)
def validSeat (r : Request) : Bool := decide (0 ≤ r.seat) && decide (r.seat < maxSeats)

def isMandatory (r : Request) : Bool :=
  r.forceComply || r.directive == .ManualHold || r.directive == .BalancedStance

/-- The escalation window check of `Evaluate` (`withinWindow`). -/
def withinWindow (prev : Pending) (r : Request) : Bool :=
  prev.active && prev.directive == r.directive &&
    decide (r.nowMs ≥ prev.lastAskMs) && decide (r.nowMs - prev.lastAskMs ≤ escalationWindowMs)

/-- Escalation step + pending record written BEFORE the outcome is decided. -/
def escalate (st : GateState) (r : Request) : Nat × GateState :=
  if validSeat r then
    let seat := r.seat.toNat
    let prev := st.pending seat
    let w := withinWindow prev r
    let step := if w then prev.askCount + 1 else 1
    let first := if w then prev.firstAskMs else r.nowMs
    (step, st.set seat ⟨true, r.directive, step, first, r.nowMs⟩)
  else
    (1, st)

/-- Exact mirror of the outcome branch of `NegotiationGate.Evaluate` (Phase 2 fixed clamp). -/
def decideOutcome (r : Request) (step : Nat) (o : Oracle) : Outcome × Bool × Bool × Bool :=
  if isMandatory r then
    (.Comply, true, false, false)
  else if o.rawComply then
    if step ≥ 2 then
      if (r.directive == .UsePotions || r.directive == .MendMe) &&
          (r.agreeablenessNegative || decide (r.relationship ≤ -1) || r.quirkConflict) then
        (.CounterMend, true, true, false)
      else
        (.GrumbledComply, true, false, false)
    else if o.lowCompliance || r.quirkConflict || decide (r.relationship ≤ -2) then
      (.GrumbledComply, true, false, false)
    else
      (.Comply, true, false, false)
  else if (isSafeMode r && (isUrgent r || decide (step ≥ 2))) ||
      decide (normChaos r.chaosLevel = chaosOff) then
    (.GrumbledComply, true, false, true)
  else
    (.Refuse, false, false, false)

/-- Exact mirror of `NegotiationGate.Evaluate` (state transition + decision). -/
def evaluate (st : GateState) (r : Request) (o : Oracle) : GateState × Decision :=
  let (step, st1) := escalate st r
  let (outcome, apply, debt, clamped) := decideOutcome r step o
  let st2 := if validSeat r && outcome != .Refuse then st1.set r.seat.toNat Pending.empty else st1
  (st2, ⟨outcome, apply, debt, step, clamped⟩)

/-- Exact mirror of `NegotiationGate.ResetCombat` / `ResetRun` on the pending table. -/
def resetCombat (_st : GateState) : GateState := GateState.initial

/-! ### Helper lemmas -/

private theorem evaluate_step (st : GateState) (r : Request) (o : Oracle) :
    (evaluate st r o).2.escalationStep = (escalate st r).1 := rfl

private theorem evaluate_decision (st : GateState) (r : Request) (o : Oracle) :
    (evaluate st r o).2 =
      ⟨(decideOutcome r (escalate st r).1 o).1, (decideOutcome r (escalate st r).1 o).2.1,
       (decideOutcome r (escalate st r).1 o).2.2.1, (escalate st r).1,
       (decideOutcome r (escalate st r).1 o).2.2.2⟩ := rfl

/-! ### Pure outcome-logic theorems (hold for every step and every oracle) -/

/-- **Theorem (`safe_mode_zero_lethal_refusal`)**: Safe Mode (`SafeMode ∨ Chaos ≤ Subtle`) with an
urgent / lethal directive (`Urgency ≥ 0.70`), OR `ChaosOff`, NEVER refuses and ALWAYS applies the
mechanical directive — for every PRNG roll and every personality input. -/
theorem safe_mode_zero_lethal_refusal_core (r : Request) (step : Nat) (o : Oracle)
    (h : (isSafeMode r = true ∧ isUrgent r = true) ∨ normChaos r.chaosLevel = chaosOff) :
    (decideOutcome r step o).1 ≠ .Refuse ∧ (decideOutcome r step o).2.1 = true := by
  unfold decideOutcome
  rcases h with ⟨hs, hu⟩ | hc
  · repeat' split
    all_goals simp_all
  · repeat' split
    all_goals simp_all

/-- **Theorem (`safe_mode_second_insist_never_refuses`)**: in Safe Mode, once the human insists
(escalation Step ≥ 2 within the 18 s window) the bot NEVER refuses — it complies (possibly grumbling
or demanding a Mend) and applies the directive. -/
theorem safe_mode_second_insist_never_refuses_core (r : Request) (step : Nat) (o : Oracle)
    (hs : isSafeMode r = true) (hstep : step ≥ 2) :
    (decideOutcome r step o).1 ≠ .Refuse ∧ (decideOutcome r step o).2.1 = true := by
  unfold decideOutcome
  repeat' split
  all_goals simp_all

/-- **Theorem**: `ManualHold`, `BalancedStance`, and `ForceComply` ALWAYS comply immediately. -/
theorem mandatory_directives_always_comply_core (r : Request) (step : Nat) (o : Oracle)
    (h : r.directive = .ManualHold ∨ r.directive = .BalancedStance ∨ r.forceComply = true) :
    decideOutcome r step o = (.Comply, true, false, false) := by
  have hm : isMandatory r = true := by
    unfold isMandatory
    rcases h with h | h | h <;> simp [h]
  simp [decideOutcome, hm]

/-- **Theorem**: the mechanical directive is applied iff the outcome is not `Refuse`. -/
theorem apply_iff_not_refuse_core (r : Request) (step : Nat) (o : Oracle) :
    (decideOutcome r step o).2.1 = true ↔ (decideOutcome r step o).1 ≠ .Refuse := by
  unfold decideOutcome
  repeat' split
  all_goals simp

/-- **Theorem**: a Mend debt is created iff the outcome is `CounterMend`. -/
theorem mend_debt_iff_counter_mend_core (r : Request) (step : Nat) (o : Oracle) :
    (decideOutcome r step o).2.2.1 = true ↔ (decideOutcome r step o).1 = .CounterMend := by
  unfold decideOutcome
  repeat' split
  all_goals simp

/-- **Theorem**: `CounterMend` (Mend debt) only ever arises on an insisted (Step ≥ 2)
`UsePotions` / `MendMe` directive. -/
theorem counter_mend_only_on_insisted_potion_or_mend (r : Request) (step : Nat) (o : Oracle)
    (h : (decideOutcome r step o).1 = .CounterMend) :
    step ≥ 2 ∧ (r.directive = .UsePotions ∨ r.directive = .MendMe) := by
  unfold decideOutcome at h
  repeat' split at h
  all_goals simp_all

/-- **Theorem**: a Safe-Mode clamp is reported iff the raw roll wanted to refuse and the
non-griefing invariant overrode it. -/
theorem clamp_implies_raw_refusal (r : Request) (step : Nat) (o : Oracle)
    (h : (decideOutcome r step o).2.2.2 = true) :
    isMandatory r = false ∧ o.rawComply = false ∧ (decideOutcome r step o).1 = .GrumbledComply := by
  unfold decideOutcome at h ⊢
  repeat' split at h
  all_goals simp_all

/-- **Theorem (`personality_friction_stays_alive`)**: outside Safe Mode a non-urgent ask CAN still be
refused (the invariant does not collapse the gate into "always comply"). -/
theorem personality_friction_stays_alive :
    ∃ (r : Request) (o : Oracle), (decideOutcome r 1 o).1 = .Refuse ∧ isSafeMode r = false := by
  refine ⟨⟨1, .PlaySafe, false, false, 3, 0, false, 0, false, 0⟩, ⟨false, false⟩, ?_, ?_⟩ <;> decide

/-- **Theorem**: Safe Mode still permits a first-ask (Step 1) non-urgent refusal — friction is kept,
only lethal or insisted asks are clamped. -/
theorem safe_mode_step1_non_urgent_may_refuse :
    ∃ (r : Request) (o : Oracle), (decideOutcome r 1 o).1 = .Refuse ∧ isSafeMode r = true := by
  refine ⟨⟨1, .PlaySafe, false, true, 1, 0, false, 0, false, 0⟩, ⟨false, false⟩, ?_, ?_⟩ <;> decide

/-! ### Stateful `Evaluate` theorems -/

/-- **Theorem (`safe_mode_zero_lethal_refusal`)**: stateful form over `Evaluate`. -/
theorem safe_mode_zero_lethal_refusal (st : GateState) (r : Request) (o : Oracle)
    (h : (isSafeMode r = true ∧ isUrgent r = true) ∨ normChaos r.chaosLevel = chaosOff) :
    (evaluate st r o).2.outcome ≠ .Refuse ∧ (evaluate st r o).2.applyMechanical = true := by
  rw [evaluate_decision]
  exact safe_mode_zero_lethal_refusal_core r _ o h

/-- **Theorem (`safe_mode_second_insist_never_refuses`)**: stateful form — whenever `Evaluate`
reports `EscalationStep ≥ 2` for a Safe-Mode request, the outcome is never `Refuse`. -/
theorem safe_mode_second_insist_never_refuses (st : GateState) (r : Request) (o : Oracle)
    (hs : isSafeMode r = true) (hstep : (evaluate st r o).2.escalationStep ≥ 2) :
    (evaluate st r o).2.outcome ≠ .Refuse ∧ (evaluate st r o).2.applyMechanical = true := by
  rw [evaluate_decision]
  rw [evaluate_step] at hstep
  exact safe_mode_second_insist_never_refuses_core r _ o hs hstep

/-- **Theorem (`mandatory_directives_always_comply`)**: `ManualHold` / `BalancedStance` / `ForceComply`
ALWAYS comply immediately in `Evaluate`, regardless of state, chaos, mood, or roll. -/
theorem mandatory_directives_always_comply (st : GateState) (r : Request) (o : Oracle)
    (h : r.directive = .ManualHold ∨ r.directive = .BalancedStance ∨ r.forceComply = true) :
    (evaluate st r o).2.outcome = .Comply ∧ (evaluate st r o).2.applyMechanical = true ∧
    (evaluate st r o).2.createsMendDebt = false ∧ (evaluate st r o).2.wasSafeModeClamped = false := by
  rw [evaluate_decision]
  simp [mandatory_directives_always_comply_core r _ o h]

/-- **Theorem (`pending_clears_iff_not_refused`)**: for a valid seat, the seat's pending negotiation
stays active after `Evaluate` iff the outcome was `Refuse` (so Step-2 escalation only ever follows a
refusal, and resolved orders never leak stale pushback). -/
theorem pending_clears_iff_not_refused (st : GateState) (r : Request) (o : Oracle)
    (hv : validSeat r = true) :
    ((evaluate st r o).1.pending r.seat.toNat).active = true ↔ (evaluate st r o).2.outcome = .Refuse := by
  simp only [evaluate, escalate, hv, ite_true]
  cases hout : (decideOutcome r
      (if withinWindow (st.pending r.seat.toNat) r = true then (st.pending r.seat.toNat).askCount + 1 else 1) o).1 <;>
    simp [GateState.set, Pending.empty]

/-- **Theorem**: Step ≥ 2 escalation requires a still-active pending negotiation for the SAME
directive within the 18 000 ms window. -/
theorem escalation_requires_active_same_directive (st : GateState) (r : Request) (o : Oracle)
    (hstep : (evaluate st r o).2.escalationStep ≥ 2) :
    validSeat r = true ∧
    (st.pending r.seat.toNat).active = true ∧
    (st.pending r.seat.toNat).directive = r.directive ∧
    r.nowMs - (st.pending r.seat.toNat).lastAskMs ≤ escalationWindowMs := by
  rw [evaluate_step] at hstep
  unfold escalate at hstep
  by_cases hv : validSeat r = true
  · simp only [hv, ite_true] at hstep
    by_cases hw : withinWindow (st.pending r.seat.toNat) r = true
    · unfold withinWindow at hw
      simp only [Bool.and_eq_true, beq_iff_eq, decide_eq_true_eq] at hw
      exact ⟨hv, hw.1.1.1, hw.1.1.2, hw.2⟩
    · simp [hw] at hstep
  · simp [hv] at hstep

/-- **Theorem**: escalation step is exactly `prev.askCount + 1` inside the window and resets to `1`
outside it (e.g. after 18 s, a different directive, or a resolved negotiation). -/
theorem escalation_step_exact (st : GateState) (r : Request) (o : Oracle) (hv : validSeat r = true) :
    (evaluate st r o).2.escalationStep =
      if withinWindow (st.pending r.seat.toNat) r then (st.pending r.seat.toNat).askCount + 1 else 1 := by
  rw [evaluate_step]
  simp [escalate, hv]

/-- **Theorem**: an invalid seat never mutates gate state and is always evaluated as Step 1. -/
theorem invalid_seat_is_stateless (st : GateState) (r : Request) (o : Oracle) (hv : validSeat r = false) :
    (evaluate st r o).2.escalationStep = 1 ∧
    ∀ i, (evaluate st r o).1.pending i = st.pending i := by
  refine ⟨by rw [evaluate_step]; simp [escalate, hv], ?_⟩
  intro i
  simp [evaluate, escalate, hv]

/-- **Theorem**: a resolved (non-`Refuse`) negotiation means the very next ask on that seat is a
fresh Step 1 — insisting again never inherits stale pushback. -/
theorem resolved_negotiation_resets_escalation (st : GateState) (r r' : Request) (o o' : Oracle)
    (hv : validSeat r = true) (hseat : r'.seat = r.seat)
    (hres : (evaluate st r o).2.outcome ≠ .Refuse) :
    (evaluate (evaluate st r o).1 r' o').2.escalationStep = 1 := by
  have hInactive : ((evaluate st r o).1.pending r.seat.toNat).active = false := by
    cases h : ((evaluate st r o).1.pending r.seat.toNat).active
    · rfl
    · exact absurd ((pending_clears_iff_not_refused st r o hv).1 h) hres
  rw [evaluate_step]
  unfold escalate
  split
  · simp [withinWindow, hseat, hInactive]
  · rfl

/-- **Theorem**: `ResetCombat` clears every pending negotiation (next ask is always Step 1). -/
theorem reset_combat_clears_escalation (st : GateState) (r : Request) (o : Oracle) :
    (evaluate (resetCombat st) r o).2.escalationStep = 1 := by
  rw [evaluate_step]
  unfold escalate
  split
  · simp [resetCombat, GateState.initial, withinWindow, Pending.empty]
  · rfl

end BotTheSpireSpec.Negotiation
