/-!
# GolfGrader — Formal Specification of `TutorGolfGrader.Pure.cs`

Models Golf / Retroactive Tutor grading (`GradeMove`), the Mulligan-on-Blunder trigger
(`ShouldTriggerMulligan`), and the per-run Golf scorecard (`TutorGolfSessionStats.Record`).

## Modelling notes
* Probabilities are basis points (`1 bp = 1e-4`); `Δpwin` is centi-percentage-points
  (`1 cpp = 0.01 pp`). The C# thresholds `1.5 / 4.5 / 8.5 pp`, `0.80 / 0.45 / 0.20` ratio,
  `0.45` best-prob, `1e-5` best-prob floor and `1e-4` GM-top tolerance are therefore exact integers
  (`150 / 450 / 850 cpp`, cross-multiplied ratios, `4500 bp`, `> 0 bp`, `1 bp`).
* `EstimateDeltaPwinPp` (natural-log based) is an opaque input `estimateCpp`; it is only consulted
  when the move is not the GM pick and no non-negative calibrated `Δpwin` is available. Every theorem
  below is universally quantified over it.
* `MoveAccuracyPct` (exp-based) and display strings are cosmetic and not modelled.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.GolfGrader

/-- Exact mirror of `TutorPlayMode`. -/
inductive PlayMode where
  | Live
  | Golf
  deriving Repr, DecidableEq

/-- Exact mirror of `TutorMoveGrade` (numeric values match the C# enum). -/
inductive Grade where
  | Unrated
  | Best
  | Good
  | Inaccuracy
  | Blunder
  deriving Repr, DecidableEq

def Grade.rank : Grade → Nat
  | .Unrated => 0
  | .Best => 1
  | .Good => 2
  | .Inaccuracy => 3
  | .Blunder => 4

def Grade.toName : Grade → String
  | .Unrated => "Unrated"
  | .Best => "Best"
  | .Good => "Good"
  | .Inaccuracy => "Inaccuracy"
  | .Blunder => "Blunder"

def PlayMode.toName : PlayMode → String
  | .Live => "Live"
  | .Golf => "Golf"

def bestMaxDeltaCpp : Nat := 150
def goodMaxDeltaCpp : Nat := 450
def inaccuracyMaxDeltaCpp : Nat := 850
def maxCalibratedDeltaCpp : Nat := 5000
def blunderRatioMinBestBp : Nat := 4500

/-- Discrete projection of `TutorGolfGradeInput`. -/
structure GradeInput where
  legalChoices : Int
  choseGmTop : Bool
  /-- `ChosenProb` in basis points (clamped to `[0, 10000]`). -/
  chosenBp : Int
  /-- `BestProb` in basis points (clamped to `[0, 10000]`). -/
  bestBp : Int
  hasCalibrated : Bool
  /-- `DeltaPwinPp` in centi-pp (negative ⇒ estimator fallback). -/
  deltaCpp : Int
  /-- Opaque `EstimateDeltaPwinPp` output in centi-pp. -/
  estimateCpp : Nat
  deriving Repr, DecidableEq

/-- Mirror of the semantic fields of `TutorGolfVerdict`. -/
structure Verdict where
  isRated : Bool
  grade : Grade
  deltaCpp : Nat
  deriving Repr, DecidableEq

def clampBp (x : Int) : Nat := (max 0 (min x 10000)).toNat

/-- `isGmTop = ChoseGmTop || (bestProb > 1e-5f && chosenProb >= bestProb - 1e-4f)`. -/
def isGmTop (i : GradeInput) : Bool :=
  i.choseGmTop || (decide (clampBp i.bestBp > 0) && decide (clampBp i.chosenBp + 1 ≥ clampBp i.bestBp))

/-- Calibrated-`Δpwin` tiering (`BestMaxDeltaPp` / `GoodMaxDeltaPp` / `InaccuracyMaxDeltaPp`). -/
def calibratedTier (d : Nat) : Grade :=
  if d ≤ bestMaxDeltaCpp then .Best
  else if d ≤ goodMaxDeltaCpp then .Good
  else if d ≤ inaccuracyMaxDeltaCpp then .Inaccuracy
  else .Blunder

/-- Policy-probability-ratio tiering (`ratio = clamp(chosen / best, 0, 1)`; `ratio = 1` when `best ≈ 0`). -/
def ratioTier (chosen best : Nat) : Grade :=
  if best = 0 then .Best
  else if 100 * chosen ≥ 80 * best then .Best
  else if 100 * chosen ≥ 45 * best then .Good
  else if 100 * chosen ≥ 20 * best then .Inaccuracy
  else if best ≥ blunderRatioMinBestBp then .Blunder
  else .Inaccuracy

/-- The effective `deltaPp` used by `GradeMove`. -/
def effectiveDelta (i : GradeInput) : Nat :=
  if isGmTop i then 0
  else if i.hasCalibrated && decide (i.deltaCpp ≥ 0) then min i.deltaCpp.toNat maxCalibratedDeltaCpp
  else i.estimateCpp

/-- Exact mirror of `TutorGolfGrader.GradeMove` (semantic fields). -/
def gradeMove (i : GradeInput) : Verdict :=
  if i.legalChoices ≤ 1 then ⟨false, .Unrated, 0⟩
  else
    let d := effectiveDelta i
    let g :=
      if isGmTop i then .Best
      else if i.hasCalibrated then calibratedTier d
      else ratioTier (clampBp i.chosenBp) (clampBp i.bestBp)
    ⟨true, g, d⟩

/-- `TutorGolfVerdict.IsMistake`. -/
def Verdict.isMistake (v : Verdict) : Bool :=
  v.isRated && (v.grade == .Inaccuracy || v.grade == .Blunder)

/-- Exact mirror of `TutorGolfGrader.ShouldTriggerMulligan`. -/
def shouldTriggerMulligan (mode : PlayMode) (mulliganOnBlunder : Bool) (v : Option Verdict) : Bool :=
  match v with
  | none => false
  | some v => mode == .Golf && mulliganOnBlunder && v.isRated && v.grade == .Blunder

/-- Exact mirror of the counters of `TutorGolfSessionStats`. -/
structure Scorecard where
  totalGraded : Nat
  bestCount : Nat
  goodCount : Nat
  inaccuracyCount : Nat
  blunderCount : Nat
  lostCpp : Nat
  deriving Repr, DecidableEq

def Scorecard.empty : Scorecard := ⟨0, 0, 0, 0, 0, 0⟩

/-- Exact mirror of `TutorGolfSessionStats.Record` (counters and `CumulativeDeltaPwinLostPp`). -/
def record (s : Scorecard) (v : Verdict) : Scorecard :=
  if !v.isRated || v.grade == .Unrated then s
  else
    let s1 := { s with totalGraded := s.totalGraded + 1, lostCpp := s.lostCpp + v.deltaCpp }
    match v.grade with
    | .Best => { s1 with bestCount := s1.bestCount + 1 }
    | .Good => { s1 with goodCount := s1.goodCount + 1 }
    | .Inaccuracy => { s1 with inaccuracyCount := s1.inaccuracyCount + 1 }
    | .Blunder => { s1 with blunderCount := s1.blunderCount + 1 }
    | .Unrated => s1

/-! ### Forced single-choice theorems -/

/-- **Theorem (`forced_single_choice_always_unrated`)**: `legalChoices ≤ 1` (e.g. forced End Turn)
ALWAYS returns an unrated verdict with zero `Δpwin` — for every probability / calibration input. -/
theorem forced_single_choice_always_unrated (i : GradeInput) (h : i.legalChoices ≤ 1) :
    gradeMove i = ⟨false, .Unrated, 0⟩ := by
  simp [gradeMove, h]

/-- **Theorem**: forced moves are NEVER mistakes, so they are never penalised. -/
theorem forced_never_mistake (i : GradeInput) (h : i.legalChoices ≤ 1) :
    (gradeMove i).isMistake = false := by
  rw [forced_single_choice_always_unrated i h]; rfl

/-- **Theorem**: recording a forced move leaves the Golf scorecard completely unchanged. -/
theorem forced_never_penalizes_scorecard (s : Scorecard) (i : GradeInput) (h : i.legalChoices ≤ 1) :
    record s (gradeMove i) = s := by
  rw [forced_single_choice_always_unrated i h]; rfl

/-- **Theorem**: forced moves NEVER trigger a Mulligan, in any mode. -/
theorem forced_never_triggers_mulligan (mode : PlayMode) (mull : Bool) (i : GradeInput)
    (h : i.legalChoices ≤ 1) :
    shouldTriggerMulligan mode mull (some (gradeMove i)) = false := by
  rw [forced_single_choice_always_unrated i h]
  cases mode <;> cases mull <;> rfl

theorem calibratedTier_ne_unrated (d : Nat) : calibratedTier d ≠ .Unrated := by
  unfold calibratedTier
  repeat' split
  all_goals simp

theorem ratioTier_ne_unrated (c b : Nat) : ratioTier c b ≠ .Unrated := by
  unfold ratioTier
  repeat' split
  all_goals simp

/-- **Theorem**: every non-forced move is rated with a real grade. -/
theorem non_forced_always_rated (i : GradeInput) (h : 1 < i.legalChoices) :
    (gradeMove i).isRated = true ∧ (gradeMove i).grade ≠ .Unrated := by
  have hn : ¬ i.legalChoices ≤ 1 := by omega
  refine ⟨by simp only [gradeMove, hn, ↓reduceIte], ?_⟩
  simp only [gradeMove, hn, ↓reduceIte]
  split
  · simp
  · split
    · exact calibratedTier_ne_unrated _
    · exact ratioTier_ne_unrated _ _

/-- **Theorem**: picking the Grandmaster's top move is ALWAYS `★ Best` with zero `Δpwin`. -/
theorem gm_top_always_best (i : GradeInput) (h : 1 < i.legalChoices) (htop : isGmTop i = true) :
    gradeMove i = ⟨true, .Best, 0⟩ := by
  have hn : ¬ i.legalChoices ≤ 1 := by omega
  simp [gradeMove, hn, htop, effectiveDelta]

/-- **Theorem (`calibrated_negative_delta_uses_estimator`)**: a calibrated `pwin` head that reports a
NEGATIVE `Δpwin` (the chosen move looked *better* than the GM pick — a sign of calibration noise) is
never trusted as-is: a rated non-GM move falls back to the log-based estimator and is tiered on the
calibrated thresholds with that estimate. -/
theorem calibrated_negative_delta_uses_estimator (i : GradeInput) (h : 1 < i.legalChoices)
    (htop : isGmTop i = false) (hcal : i.hasCalibrated = true) (hneg : i.deltaCpp < 0) :
    gradeMove i = ⟨true, calibratedTier i.estimateCpp, i.estimateCpp⟩ := by
  have hn : ¬ i.legalChoices ≤ 1 := by omega
  have hd : ¬ i.deltaCpp ≥ 0 := by omega
  simp [gradeMove, hn, htop, hcal, effectiveDelta, hd]

/-! ### Grade-tier monotonicity -/

/-- **Theorem (`calibrated_tier_monotone`)**: the calibrated tier is monotone in `Δpwin`:
`Best ≤ Good ≤ Inaccuracy ≤ Blunder`. -/
theorem calibrated_tier_monotone (d1 d2 : Nat) (h : d1 ≤ d2) :
    (calibratedTier d1).rank ≤ (calibratedTier d2).rank := by
  unfold calibratedTier bestMaxDeltaCpp goodMaxDeltaCpp inaccuracyMaxDeltaCpp
  repeat' split
  all_goals simp [Grade.rank] <;> omega

/-- **Theorem**: exact tier boundaries (inclusive upper bounds `1.5 / 4.5 / 8.5 pp`). -/
theorem calibrated_tier_boundaries (d : Nat) :
    (calibratedTier d = .Best ↔ d ≤ 150) ∧
    (calibratedTier d = .Good ↔ 150 < d ∧ d ≤ 450) ∧
    (calibratedTier d = .Inaccuracy ↔ 450 < d ∧ d ≤ 850) ∧
    (calibratedTier d = .Blunder ↔ 850 < d) := by
  unfold calibratedTier bestMaxDeltaCpp goodMaxDeltaCpp inaccuracyMaxDeltaCpp
  repeat' split
  all_goals simp <;> omega

/-- Characterisation of `GradeMove` on the calibrated, non-GM-top path. -/
theorem gradeMove_calibrated (i : GradeInput) (hn : ¬ i.legalChoices ≤ 1) (htop : isGmTop i = false)
    (hcal : i.hasCalibrated = true) (h0 : 0 ≤ i.deltaCpp) :
    gradeMove i =
      ⟨true, calibratedTier (min i.deltaCpp.toNat maxCalibratedDeltaCpp),
        min i.deltaCpp.toNat maxCalibratedDeltaCpp⟩ := by
  simp [gradeMove, hn, htop, hcal, effectiveDelta, h0]

/-- **Theorem (`grade_monotone_in_delta`)**: for a calibrated non-GM-top move, a larger `Δpwin` loss
NEVER yields a better grade (`Best ≤ Good ≤ Inaccuracy ≤ Blunder`). -/
theorem grade_monotone_in_delta (i : GradeInput) (d1 d2 : Int)
    (hrated : 1 < i.legalChoices) (hcal : i.hasCalibrated = true) (htop : isGmTop i = false)
    (h0 : 0 ≤ d1) (h12 : d1 ≤ d2) :
    (gradeMove { i with deltaCpp := d1 }).grade.rank ≤ (gradeMove { i with deltaCpp := d2 }).grade.rank := by
  have hn : ¬ i.legalChoices ≤ 1 := by omega
  rw [gradeMove_calibrated { i with deltaCpp := d1 } hn htop hcal h0,
    gradeMove_calibrated { i with deltaCpp := d2 } hn htop hcal (show 0 ≤ d2 by omega)]
  apply calibrated_tier_monotone
  have := Int.toNat_le_toNat h12
  simp only
  omega

/-- **Theorem (`ratio_tier_monotone`)**: without calibrated `Δpwin`, choosing a move with LOWER policy
probability (fixed GM probability) NEVER yields a better grade. -/
theorem ratio_tier_monotone (c1 c2 b : Nat) (h : c1 ≤ c2) :
    (ratioTier c2 b).rank ≤ (ratioTier c1 b).rank := by
  unfold ratioTier blunderRatioMinBestBp
  repeat' split
  all_goals simp [Grade.rank] <;> omega

/-- **Theorem**: a `?? Blunder` without calibration requires a confident GM (`bestProb ≥ 0.45`) and a
ratio below `0.20`; low-confidence positions are capped at `?! Inaccuracy`. -/
theorem ratio_blunder_requires_confident_gm (c b : Nat) (h : ratioTier c b = .Blunder) :
    b ≥ 4500 ∧ 100 * c < 20 * b := by
  unfold ratioTier blunderRatioMinBestBp at h
  repeat' split at h
  all_goals simp_all <;> omega

/-! ### Mulligan-on-Blunder theorems -/

/-- **Theorem (`mulligan_iff_golf_blunder`)**: `ShouldTriggerMulligan` fires on a graded move
**iff** `mode = Golf ∧ mulliganOnBlunder ∧ grade = Blunder`. -/
theorem mulligan_iff_golf_blunder (mode : PlayMode) (mull : Bool) (i : GradeInput) :
    shouldTriggerMulligan mode mull (some (gradeMove i)) = true ↔
      mode = .Golf ∧ mull = true ∧ (gradeMove i).grade = .Blunder := by
  by_cases hf : i.legalChoices ≤ 1
  · rw [forced_single_choice_always_unrated i hf]
    cases mode <;> cases mull <;> simp [shouldTriggerMulligan]
  · have hr : (gradeMove i).isRated = true := by simp [gradeMove, hf]
    cases mode <;> cases mull <;> simp [shouldTriggerMulligan, hr]

/-- **Theorem**: Live mode NEVER triggers a Mulligan (for any verdict, even a hand-built one). -/
theorem live_mode_never_mulligans (mull : Bool) (v : Option Verdict) :
    shouldTriggerMulligan .Live mull v = false := by
  cases v <;> simp [shouldTriggerMulligan]

/-- **Theorem**: a Mulligan NEVER fires on `★ Best`, `✓ Good`, or `?! Inaccuracy`. -/
theorem mulligan_never_on_non_blunder (mode : PlayMode) (mull : Bool) (v : Verdict)
    (h : v.grade ≠ .Blunder) : shouldTriggerMulligan mode mull (some v) = false := by
  cases hg : v.grade <;> simp_all [shouldTriggerMulligan]

/-- **Theorem**: a null verdict never triggers a Mulligan. -/
theorem mulligan_never_on_null (mode : PlayMode) (mull : Bool) :
    shouldTriggerMulligan mode mull none = false := rfl

/-! ### Scorecard theorems -/

/-- **Theorem**: every recorded rated move increments exactly one grade counter and the total. -/
theorem record_counts_consistent (s : Scorecard) (v : Verdict)
    (hinv : s.totalGraded = s.bestCount + s.goodCount + s.inaccuracyCount + s.blunderCount) :
    (record s v).totalGraded =
      (record s v).bestCount + (record s v).goodCount + (record s v).inaccuracyCount +
        (record s v).blunderCount := by
  unfold record
  by_cases hr : (!v.isRated || v.grade == .Unrated) = true
  · simp only [hr, ite_true]; exact hinv
  · simp only [hr, Bool.false_eq_true, ite_false]
    cases hg : v.grade
    · simp [hg] at hr
    all_goals simp only; omega

end BotTheSpireSpec.GolfGrader
