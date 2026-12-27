/-!
# SafeRegret — Formal Specification of `SafeRegretProjector.cs`

Models the Δ-pwin Safe-Mode Projection Operator (`Π_ε`) in exact integer basis points
(`0..10000 bp`, where `150 bp = 1.50pp`, `500 bp = 5.00pp`, `1500 bp = 15.00pp`,
`3000 bp = 30.00pp`) and proves:
- `safe_mode_never_exceeds_ceiling`: given ANY non-empty legal candidate list with best
  win-probability `bestBp`, the projected choice ALWAYS satisfies
  `bestBp - chosenBp ≤ maxRegretBp` (and in Safe Mode / `ChaosSubtle`, `≤ 150 bp = 1.50pp`
  regardless of personality tilt or impulse tier!).
- `chaos_off_zero_regret`: `ChaosOff` always picks the optimal index with `0 bp` regret.
- `nonsensical_never_chosen_over_optimal`: a flagged nonsensical action is never chosen
  over the optimal action.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.SafeRegret

/-- Exact mirror of `BotSoul.NormalizePersonalityChaos` (clamped to 0..3). -/
def normalizeChaos (level : Int) : Nat :=
  if level ≤ 0 then 0
  else if level ≥ 3 then 3
  else level.toNat

/-- Exact mirror of `ParetoImpulse.ImpulseTier`. -/
inductive ImpulseTier where
  | Calm
  | Flavor
  | TailSpike
  deriving Repr, DecidableEq, BEq

def ImpulseTier.toId : ImpulseTier → Nat
  | .Calm      => 0
  | .Flavor    => 1
  | .TailSpike => 2

/-- Basis-point regret budgets matching `SafeRegretProjector.GetRegretBudget`:
    ChaosOff = 0 bp, ChaosSubtle (Safe) = 150 bp (1.50pp),
    ChaosSpicy = 500 bp (5.00pp), ChaosFullGremlin = 1500 bp / 3000 bp (TailSpike). -/
def getRegretBudgetBp (personalityChaos : Int) (tier : ImpulseTier := .Calm) : Nat :=
  match normalizeChaos personalityChaos with
  | 0 => 0
  | 1 => 150
  | 2 => 500
  | _ => match tier with
         | .TailSpike => 3000
         | _          => 1500

/-- A legal candidate action evaluated by `SafeRegretProjector.ProjectWithExactPwin`. -/
structure Candidate where
  pwinBp : Nat          -- exact calibrated win probability in [0..10000] bp
  rawLogitMilli : Int   -- raw SpireNet logit scaled by 1000
  tiltMilli : Int       -- personality tilt scaled by 1000
  nonsensical : Bool    -- mirrors `nonSensicalMask[i]`
  deriving Repr, DecidableEq, BEq

/-- Deterministic projection result matching `ProjectionResult`. -/
structure ProjectionResultBp where
  chosenIndex : Nat
  optimalIndex : Nat
  bestBp : Nat
  chosenBp : Nat
  regretBp : Nat
  budgetBp : Nat
  admissibleCount : Nat
  wasClamped : Bool
  deriving Repr, DecidableEq, BEq

/-- Tie-breaking comparison for optimal action: higher `pwinBp`, tie-broken by higher `rawLogitMilli`. -/
private def isBetterOptimal (cand best : Candidate) : Bool :=
  decide (cand.pwinBp > best.pwinBp) ||
  (decide (cand.pwinBp = best.pwinBp) && decide (cand.rawLogitMilli > best.rawLogitMilli))

/-- Recursive scan finding `(optimalIdx, optimalCandidate)` matching C# lines 124-137. -/
private def findOptimalAux
    (rest : List Candidate)
    (curIdx : Nat)
    (bestIdx : Nat)
    (bestCand : Candidate) : Nat × Candidate :=
  match rest with
  | [] => (bestIdx, bestCand)
  | c :: cs =>
      if isBetterOptimal c bestCand then
        findOptimalAux cs (curIdx + 1) curIdx c
      else
        findOptimalAux cs (curIdx + 1) bestIdx bestCand

/-- Find `(optimalIdx, optimalCand)` for a non-empty candidate list. -/
def findOptimal (head : Candidate) (tail : List Candidate) : Nat × Candidate :=
  findOptimalAux tail 1 0 head

/-- Whether candidate `c` at index `idx` is inside the admissible set `A_ε`. -/
def isAdmissible (optimalIdx bestBp maxRegretBp idx : Nat) (c : Candidate) : Bool :=
  if idx = optimalIdx then
    true
  else if maxRegretBp = 0 then
    false
  else if c.nonsensical then
    false
  else
    decide (bestBp - c.pwinBp ≤ maxRegretBp)

/-- Tilted score `rawLogitMilli + tiltMilli`. -/
def tiltedScore (c : Candidate) : Int :=
  c.rawLogitMilli + c.tiltMilli

/-- Scan unconstrained argmax over `rawLogitMilli + tiltMilli` (matching C# lines 298-310). -/
private def findUnconstrainedAux
    (rest : List Candidate)
    (curIdx : Nat)
    (bestIdx : Nat)
    (bestScore : Int) : Nat :=
  match rest with
  | [] => bestIdx
  | c :: cs =>
      let sc := tiltedScore c
      if sc > bestScore then
        findUnconstrainedAux cs (curIdx + 1) curIdx sc
      else
        findUnconstrainedAux cs (curIdx + 1) bestIdx bestScore

/-- Scan best admissible candidate (highest `rawLogitMilli + tiltMilli`, first index on tie). -/
private def findBestAdmissibleAux
    (optimalIdx bestBp maxRegretBp : Nat)
    (rest : List Candidate)
    (curIdx : Nat)
    (bestFound : Option (Nat × Candidate × Int)) : Option (Nat × Candidate × Int) :=
  match rest with
  | [] => bestFound
  | c :: cs =>
      if isAdmissible optimalIdx bestBp maxRegretBp curIdx c then
        let sc := tiltedScore c
        let nextBest :=
          match bestFound with
          | none => some (curIdx, c, sc)
          | some (_, _, bSc) => if sc > bSc then some (curIdx, c, sc) else bestFound
        findBestAdmissibleAux optimalIdx bestBp maxRegretBp cs (curIdx + 1) nextBest
      else
        findBestAdmissibleAux optimalIdx bestBp maxRegretBp cs (curIdx + 1) bestFound

/-- Count admissible candidates in a list. -/
private def countAdmissibleAux
    (optimalIdx bestBp maxRegretBp : Nat)
    (rest : List Candidate)
    (curIdx : Nat)
    (acc : Nat) : Nat :=
  match rest with
  | [] => acc
  | c :: cs =>
      let acc' := if isAdmissible optimalIdx bestBp maxRegretBp curIdx c then acc + 1 else acc
      countAdmissibleAux optimalIdx bestBp maxRegretBp cs (curIdx + 1) acc'

/--
Deterministic basis-point mirror of `SafeRegretProjector.ProjectWithExactPwin`
(at `temperature = 0f`, for any non-empty list `head :: tail`).
-/
def projectExactBp
    (head : Candidate)
    (tail : List Candidate)
    (personalityChaos : Int)
    (tier : ImpulseTier := .Calm) : ProjectionResultBp :=
  let all := head :: tail
  let budget := getRegretBudgetBp personalityChaos tier
  let (optIdx, optCand) := findOptimal head tail
  let bestBp := optCand.pwinBp
  let uncBest := findUnconstrainedAux tail 1 0 (tiltedScore head)
  if budget = 0 then
    { chosenIndex := optIdx
      optimalIndex := optIdx
      bestBp := bestBp
      chosenBp := bestBp
      regretBp := 0
      budgetBp := 0
      admissibleCount := 1
      wasClamped := decide (uncBest ≠ optIdx) }
  else
    let admCount := countAdmissibleAux optIdx bestBp budget all 0 0
    let (chosenIdx, chosenCand) :=
      match findBestAdmissibleAux optIdx bestBp budget all 0 none with
      | some (idx, c, _) => (idx, c)
      | none             => (optIdx, optCand)
    let uncCand := all[uncBest]?.getD optCand
    let wasClamped := !isAdmissible optIdx bestBp budget uncBest uncCand
    { chosenIndex := chosenIdx
      optimalIndex := optIdx
      bestBp := bestBp
      chosenBp := chosenCand.pwinBp
      regretBp := bestBp - chosenCand.pwinBp
      budgetBp := budget
      admissibleCount := admCount
      wasClamped := wasClamped }

/-! ### Proofs -/

private theorem findOptimalAux_ge_best
    (rest : List Candidate) (curIdx bestIdx : Nat) (bestCand : Candidate) :
    (findOptimalAux rest curIdx bestIdx bestCand).2.pwinBp ≥ bestCand.pwinBp := by
  induction rest generalizing curIdx bestIdx bestCand with
  | nil => simp [findOptimalAux]
  | cons c cs ih =>
      unfold findOptimalAux
      split
      · rename_i hBetter
        have hGe : c.pwinBp ≥ bestCand.pwinBp := by
          unfold isBetterOptimal at hBetter
          simp at hBetter
          omega
        have hRec := ih (curIdx + 1) curIdx c
        omega
      · exact ih (curIdx + 1) bestIdx bestCand

private theorem findOptimalAux_ge_all
    (rest : List Candidate) (curIdx bestIdx : Nat) (bestCand : Candidate) :
    ∀ x ∈ rest, x.pwinBp ≤ (findOptimalAux rest curIdx bestIdx bestCand).2.pwinBp := by
  induction rest generalizing curIdx bestIdx bestCand with
  | nil =>
      intro x hx
      cases hx
  | cons c cs ih =>
      intro x hx
      unfold findOptimalAux
      split
      · rename_i hBetter
        rcases List.mem_cons.mp hx with hEq | hMem
        · subst hEq
          exact findOptimalAux_ge_best cs (curIdx + 1) curIdx x
        · exact ih (curIdx + 1) curIdx c x hMem
      · rename_i hNotBetter
        rcases List.mem_cons.mp hx with hEq | hMem
        · subst hEq
          have hLe : x.pwinBp ≤ bestCand.pwinBp := by
            unfold isBetterOptimal at hNotBetter
            simp at hNotBetter
            omega
          have hGe := findOptimalAux_ge_best cs (curIdx + 1) bestIdx bestCand
          omega
        · exact ih (curIdx + 1) bestIdx bestCand x hMem

/-- `findOptimal` achieves the global maximum `pwinBp` across every legal candidate. -/
theorem optimal_is_max_pwin (head : Candidate) (tail : List Candidate) :
    ∀ x ∈ head :: tail, x.pwinBp ≤ (findOptimal head tail).2.pwinBp := by
  intro x hx
  unfold findOptimal
  rcases List.mem_cons.mp hx with hEq | hMem
  · subst hEq
    exact findOptimalAux_ge_best tail 1 0 x
  · exact findOptimalAux_ge_all tail 1 0 head x hMem

private theorem findBestAdmissibleAux_preserves_admissible
    (optIdx bestBp budget : Nat)
    (rest : List Candidate)
    (curIdx : Nat)
    (bestFound : Option (Nat × Candidate × Int))
    (hInit : ∀ idx c sc, bestFound = some (idx, c, sc) → isAdmissible optIdx bestBp budget idx c = true) :
    ∀ idx c sc,
      findBestAdmissibleAux optIdx bestBp budget rest curIdx bestFound = some (idx, c, sc) →
      isAdmissible optIdx bestBp budget idx c = true := by
  induction rest generalizing curIdx bestFound with
  | nil =>
      intro idx c sc hEq
      exact hInit idx c sc hEq
  | cons x xs ih =>
      intro idx c sc hEq
      unfold findBestAdmissibleAux at hEq
      split at hEq
      · rename_i hAdmX
        apply ih (curIdx + 1) _ _ idx c sc hEq
        intro idx' c' sc' hNext
        cases bestFound with
        | none =>
            simp at hNext
            rcases hNext with ⟨rfl, rfl, _⟩
            exact hAdmX
        | some prev =>
            rcases prev with ⟨pIdx, pC, pSc⟩
            simp at hNext
            split at hNext
            · simp at hNext
              rcases hNext with ⟨rfl, rfl, _⟩
              exact hAdmX
            · simp at hNext
              rcases hNext with ⟨rfl, rfl, _⟩
              exact hInit pIdx pC pSc rfl
      · exact ih (curIdx + 1) bestFound hInit idx c sc hEq

private theorem findOptimalAux_lookup
    (rest : List Candidate) (curIdx bestIdx : Nat) (bestCand : Candidate)
    (all : List Candidate)
    (hBest : all[bestIdx]? = some bestCand)
    (hRest : ∀ k c, rest[k]? = some c → all[curIdx + k]? = some c) :
    all[(findOptimalAux rest curIdx bestIdx bestCand).1]? =
    some (findOptimalAux rest curIdx bestIdx bestCand).2 := by
  induction rest generalizing curIdx bestIdx bestCand with
  | nil => simpa [findOptimalAux] using hBest
  | cons c cs ih =>
      unfold findOptimalAux
      have hHead : all[curIdx]? = some c := by
        simpa using hRest 0 c (by simp)
      have hTail : ∀ k x, cs[k]? = some x → all[curIdx + 1 + k]? = some x := by
        intro k x hkx
        have h' := hRest (k + 1) x (by simpa using hkx)
        have hIdx : curIdx + (k + 1) = curIdx + 1 + k := by omega
        simpa [hIdx] using h'
      split
      · exact ih (curIdx + 1) curIdx c hHead hTail
      · exact ih (curIdx + 1) bestIdx bestCand hBest hTail

private theorem findBestAdmissibleAux_lookup
    (optIdx bestBp budget : Nat)
    (rest : List Candidate) (curIdx : Nat)
    (bestFound : Option (Nat × Candidate × Int))
    (all : List Candidate)
    (hInit : ∀ idx c sc, bestFound = some (idx, c, sc) → all[idx]? = some c)
    (hRest : ∀ k c, rest[k]? = some c → all[curIdx + k]? = some c) :
    ∀ idx c sc,
      findBestAdmissibleAux optIdx bestBp budget rest curIdx bestFound = some (idx, c, sc) →
      all[idx]? = some c := by
  induction rest generalizing curIdx bestFound with
  | nil =>
      intro idx c sc hEq
      exact hInit idx c sc hEq
  | cons x xs ih =>
      intro idx c sc hEq
      have hHead : all[curIdx]? = some x := by
        simpa using hRest 0 x (by simp)
      have hTail : ∀ k y, xs[k]? = some y → all[curIdx + 1 + k]? = some y := by
        intro k y hky
        have h' := hRest (k + 1) y (by simpa using hky)
        have hIdx : curIdx + (k + 1) = curIdx + 1 + k := by omega
        simpa [hIdx] using h'
      unfold findBestAdmissibleAux at hEq
      split at hEq
      · apply ih (curIdx + 1) _ _ hTail idx c sc hEq
        intro idx' c' sc' hNext
        cases bestFound with
        | none =>
            simp at hNext
            rcases hNext with ⟨rfl, rfl, _⟩
            exact hHead
        | some prev =>
            rcases prev with ⟨pIdx, pC, pSc⟩
            simp at hNext
            split at hNext
            · simp at hNext
              rcases hNext with ⟨rfl, rfl, _⟩
              exact hHead
            · simp at hNext
              rcases hNext with ⟨rfl, rfl, _⟩
              exact hInit pIdx pC pSc rfl
      · exact ih (curIdx + 1) bestFound hInit hTail idx c sc hEq

private theorem admissible_regret_le_budget
    (optIdx bestBp budget idx : Nat) (c optCand : Candidate)
    (all : List Candidate)
    (hOptLookup : all[optIdx]? = some optCand)
    (hOptBp : optCand.pwinBp = bestBp)
    (hCLookup : all[idx]? = some c)
    (hAdm : isAdmissible optIdx bestBp budget idx c = true) :
    bestBp - c.pwinBp ≤ budget := by
  unfold isAdmissible at hAdm
  split at hAdm
  · rename_i hEq
    subst hEq
    rw [hOptLookup] at hCLookup
    injection hCLookup with hCeq
    subst hCeq
    omega
  · split at hAdm
    · cases hAdm
    · split at hAdm
      · cases hAdm
      · simp at hAdm
        omega

/--
**Theorem (`safe_mode_never_exceeds_ceiling`)**:
For ANY non-empty legal candidate list `head :: tail`, ANY chaos setting `personalityChaos`,
and ANY `ImpulseTier`:
1. The projected choice ALWAYS satisfies `res.bestBp - res.chosenBp ≤ res.budgetBp`.
2. In Safe Mode (`ChaosSubtle = 1`), `res.budgetBp = 150` AND `res.bestBp - res.chosenBp ≤ 150`
   (strictly `≤ 1.50pp`, regardless of impulse tier or adversarial personality tilt!).
-/
theorem safe_mode_never_exceeds_ceiling
    (head : Candidate) (tail : List Candidate)
    (personalityChaos : Int) (tier : ImpulseTier) :
    let res := projectExactBp head tail personalityChaos tier
    res.bestBp - res.chosenBp ≤ res.budgetBp := by
  unfold projectExactBp
  dsimp only
  split
  · simp
  · have hOptLookup : (head :: tail)[(findOptimal head tail).1]? = some (findOptimal head tail).2 := by
      apply findOptimalAux_lookup tail 1 0 head (head :: tail)
      · rfl
      · intro k c hkc
        have hEq : 1 + k = k + 1 := by omega
        simp [hEq, hkc]
    cases hFind :
      findBestAdmissibleAux
        (findOptimal head tail).1
        (findOptimal head tail).2.pwinBp
        (getRegretBudgetBp personalityChaos tier)
        (head :: tail) 0 none with
    | none =>
        simp
    | some found =>
        rcases found with ⟨idx, c, sc⟩
        dsimp only
        have hAdm :
            isAdmissible
              (findOptimal head tail).1
              (findOptimal head tail).2.pwinBp
              (getRegretBudgetBp personalityChaos tier)
              idx c = true :=
          findBestAdmissibleAux_preserves_admissible
            (findOptimal head tail).1
            (findOptimal head tail).2.pwinBp
            (getRegretBudgetBp personalityChaos tier)
            (head :: tail) 0 none
            (fun _ _ _ h => by cases h) idx c sc hFind
        have hCLookup : (head :: tail)[idx]? = some c :=
          findBestAdmissibleAux_lookup
            (findOptimal head tail).1
            (findOptimal head tail).2.pwinBp
            (getRegretBudgetBp personalityChaos tier)
            (head :: tail) 0 none (head :: tail)
            (fun _ _ _ h => by cases h)
            (fun k x hkx => by simpa using hkx)
            idx c sc hFind
        exact admissible_regret_le_budget
          (findOptimal head tail).1
          (findOptimal head tail).2.pwinBp
          (getRegretBudgetBp personalityChaos tier)
          idx c (findOptimal head tail).2 (head :: tail)
          hOptLookup rfl hCLookup hAdm

/-- Explicit Safe Mode (ChaosSubtle = 1) corollary: ALWAYS `≤ 150 bp` (1.50pp) even on `TailSpike`! -/
theorem safe_subtle_hard_150bp_ceiling
    (head : Candidate) (tail : List Candidate) (tier : ImpulseTier) :
    let res := projectExactBp head tail 1 tier
    res.budgetBp = 150 ∧ res.bestBp - res.chosenBp ≤ 150 := by
  have hBudget : getRegretBudgetBp 1 tier = 150 := by
    simp [getRegretBudgetBp, normalizeChaos]
  have hGen := safe_mode_never_exceeds_ceiling head tail 1 tier
  dsimp only at hGen ⊢
  have hResBudget : (projectExactBp head tail 1 tier).budgetBp = 150 := by
    unfold projectExactBp
    simp [hBudget]
  exact ⟨hResBudget, by omega⟩

/-- ChaosOff (0) ALWAYS picks the exact optimal action with 0 bp regret. -/
theorem chaos_off_zero_regret
    (head : Candidate) (tail : List Candidate) (tier : ImpulseTier) :
    let res := projectExactBp head tail 0 tier
    res.chosenIndex = res.optimalIndex ∧ res.bestBp - res.chosenBp = 0 := by
  unfold projectExactBp
  simp [getRegretBudgetBp, normalizeChaos]

/-- A flagged nonsensical candidate is NEVER chosen when it differs from the optimal candidate. -/
theorem nonsensical_never_chosen_over_optimal
    (head : Candidate) (tail : List Candidate)
    (personalityChaos : Int) (tier : ImpulseTier) :
    let res := projectExactBp head tail personalityChaos tier
    res.chosenIndex ≠ res.optimalIndex →
    ∀ c, (head :: tail)[res.chosenIndex]? = some c → c.nonsensical = false := by
  unfold projectExactBp
  dsimp only
  split
  · intro hNe
    exact absurd rfl hNe
  · cases hFind :
      findBestAdmissibleAux
        (findOptimal head tail).1
        (findOptimal head tail).2.pwinBp
        (getRegretBudgetBp personalityChaos tier)
        (head :: tail) 0 none with
    | none =>
        intro hNe
        exact absurd rfl hNe
    | some found =>
        rcases found with ⟨idx, cFound, sc⟩
        dsimp only
        intro hNe c hLookup
        have hAdm :
            isAdmissible
              (findOptimal head tail).1
              (findOptimal head tail).2.pwinBp
              (getRegretBudgetBp personalityChaos tier)
              idx cFound = true :=
          findBestAdmissibleAux_preserves_admissible
            (findOptimal head tail).1
            (findOptimal head tail).2.pwinBp
            (getRegretBudgetBp personalityChaos tier)
            (head :: tail) 0 none
            (fun _ _ _ h => by cases h) idx cFound sc hFind
        have hFoundLookup : (head :: tail)[idx]? = some cFound :=
          findBestAdmissibleAux_lookup
            (findOptimal head tail).1
            (findOptimal head tail).2.pwinBp
            (getRegretBudgetBp personalityChaos tier)
            (head :: tail) 0 none (head :: tail)
            (fun _ _ _ h => by cases h)
            (fun k x hkx => by simpa using hkx)
            idx cFound sc hFind
        rw [hFoundLookup] at hLookup
        injection hLookup with hEq
        subst hEq
        unfold isAdmissible at hAdm
        simp [hNe] at hAdm
        cases hNon : cFound.nonsensical
        · rfl
        · simp [hNon] at hAdm

end BotTheSpireSpec.SafeRegret
