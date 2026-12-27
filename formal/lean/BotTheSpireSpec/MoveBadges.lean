/-!
# MoveBadges — Formal Specification of `MoveBadgeVisibility.cs`

Models the Live Tutor / BRB Autopilot move-badge visibility rules:

* `MaskAndRenormalizeLegalProbs` — masks raw policy probabilities to legal actions and renormalises,
  assigning 100% to a lone surviving legal action whose raw mass is ~0 (forced End Turn).
* `ShouldSuppressForcedSingleChoice` — Tutor suppresses all badges for ≤ 1 distinct legal choice.
* `DecideCombatEndTurnBadge` — the secondary End Turn pill (and its `⚠` low-% warning).
* `ShouldShow` / `ShouldFeedFromTutor` / `MeetsDisplayThreshold`.
* `RankActionGroups` / `IsGroupGmPick` — unified badge `★` / Hover Whisper / `[?]` Hint ranking:
  a strict total order on quantized integers (transitive, input-order independent), whose rank #1 is
  exactly the GM pick and carries the maximal summed probability.
* `ClassifyAimedTargetBadge` / `IsStrictlyBetterAimedTarget` / `RankAimedTargets` — aimed enemy target
  pills on the HONEST unconditional joint probability `P(card, target)` (never renormalised per card):
  Gold `★` is earned ONLY by the global #1 move; a sub-optimal low-% target is always a Crimson `⚠`.

## Modelling notes
* Raw probabilities are integers in parts-per-million (`1 ppm = 1e-6`), so the C# `sum > 1e-6f`
  guard is exactly `sum > 1`. Renormalised outputs are basis points with exact round-half-up
  (`(p·10000 + ⌊sum/2⌋) / sum`); the C# float32 path agrees within ±1 bp (checked by the vectors).
* `IReadOnlyList` / `float[]` inputs are modelled as equal-length lists (`n = min(count, len)`);
  non-finite floats are modelled as negative raw values (both map to `0`).
* `MathF.Round` (`MidpointRounding.ToEven`) of `p · 100` is modelled exactly on basis points.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.MoveBadges

/-! ### `MaskAndRenormalizeLegalProbs` -/

/-- One masked policy row: raw probability (ppm) and its legality flag. -/
structure Entry where
  raw : Int
  legal : Bool
  deriving Repr, DecidableEq

/-- `(float.IsFinite(p) && p > 0f) ? p : 0f`. -/
def safeP (p : Int) : Nat := if p > 0 then p.toNat else 0

def legalCount : List Entry → Nat
  | [] => 0
  | e :: es => (if e.legal then 1 else 0) + legalCount es

def legalSum : List Entry → Nat
  | [] => 0
  | e :: es => (if e.legal then safeP e.raw else 0) + legalSum es

/-- Renormalised probability (basis points) written to `destProbs[i]`. -/
def entryBp (lc sum : Nat) (e : Entry) : Nat :=
  if !e.legal then 0
  else if sum > 1 then (safeP e.raw * 10000 + sum / 2) / sum
  else if lc = 1 then 10000
  else 0

/-- Return value of `MaskAndRenormalizeLegalProbs`. -/
def renormCount (lc sum : Nat) : Nat :=
  if lc = 0 then 0 else if sum > 1 then lc else if lc = 1 then 1 else 0

/-- Core of `MaskAndRenormalizeLegalProbs` over the first `n` rows: `(return value, destProbs[0..n))`. -/
def renorm (es : List Entry) : Nat × List Nat :=
  let lc := legalCount es
  let sum := legalSum es
  (renormCount lc sum, es.map (entryBp lc sum))

/-- Exact mirror of `MoveBadgeVisibility.MaskAndRenormalizeLegalProbs` (equal-length inputs). -/
def maskAndRenormalizeLegalProbs (raw : List Int) (mask : List Bool) (count : Int) : Nat × List Nat :=
  if count ≤ 0 then (0, [])
  else
    let es := ((raw.zip mask).take count.toNat).map (fun (r, l) => Entry.mk r l)
    if es.isEmpty then (0, []) else renorm es

/-! ### Badge policies -/

/-- Exact mirror of `ShouldSuppressForcedSingleChoice`. -/
def shouldSuppressForcedSingleChoice (fromTutor : Bool) (distinctLegalChoices : Int) : Bool :=
  fromTutor && decide (distinctLegalChoices ≤ 1)

/-- Exact mirror of `ShouldShow`. -/
def shouldShow (isAfkAutopilot isTutorEffective showTutorMoveBadges : Bool) : Bool :=
  isAfkAutopilot || (isTutorEffective && showTutorMoveBadges)

/-- Exact mirror of `ShouldFeedFromTutor`. -/
def shouldFeedFromTutor (isAfkAutopilot isTutorEffective showTutorMoveBadges : Bool) : Bool :=
  !isAfkAutopilot && isTutorEffective && showTutorMoveBadges

def topMinDisplayBp : Int := 500
def runnerUpMinDisplayBp : Int := 1200

/-- Exact mirror of `MeetsDisplayThreshold` (probability in basis points). -/
def meetsDisplayThreshold (rankIndex : Int) (probBp : Int) : Bool :=
  if probBp ≤ 0 then false
  else if rankIndex = 0 then decide (probBp ≥ topMinDisplayBp)
  else if rankIndex = 1 ∨ rankIndex = 2 then decide (probBp ≥ runnerUpMinDisplayBp)
  else false

def clampBp (x : Int) : Nat := (max 0 (min x 10000)).toNat

/-- `MathF.Round(p * 100f)` (banker's rounding) for `p` given in basis points. -/
def roundPctHalfEven (bp : Nat) : Nat :=
  let q := bp / 100
  let r := bp % 100
  if r > 50 then q + 1 else if r < 50 then q else if q % 2 = 0 then q else q + 1

/-- Mirror of `CombatEndTurnBadgeDecision`. -/
structure EndTurnBadge where
  showBadge : Bool
  isLowWarn : Bool
  displayPct : Nat
  deriving Repr, DecidableEq

def EndTurnBadge.none : EndTurnBadge := ⟨false, false, 0⟩

/-- Exact mirror of `DecideCombatEndTurnBadge` (renormalised End Turn probability in basis points). -/
def decideCombatEndTurnBadge (_fromTutor hasEndTurnAction endTurnAlreadyInMainSlots : Bool)
    (renormalizedEndTurnBp : Int) (otherPlayableActions otherHighlightedActions : Int) : EndTurnBadge :=
  if !hasEndTurnAction || endTurnAlreadyInMainSlots then .none
  else if otherPlayableActions ≤ 0 || otherHighlightedActions ≤ 0 then .none
  else
    let p := clampBp renormalizedEndTurnBp
    ⟨true, decide (p < 1200), min (roundPctHalfEven p) 100⟩

/-! ### Renormalisation lemmas -/

private theorem legalSum_zero_of_count_zero : ∀ (es : List Entry), legalCount es = 0 → legalSum es = 0 := by
  intro es
  induction es with
  | nil => intro _; rfl
  | cons e es ih =>
      intro h
      simp only [legalCount] at h
      simp only [legalSum]
      by_cases hl : e.legal = true
      · simp [hl] at h
      · simp only [hl, Bool.false_eq_true, ite_false, Nat.zero_add] at h ⊢
        exact ih h

private theorem legal_mem_count_pos : ∀ (es : List Entry) (x : Entry), x ∈ es → x.legal = true →
    1 ≤ legalCount es := by
  intro es
  induction es with
  | nil => intro x hx; simp at hx
  | cons e es ih =>
      intro x hx hl
      simp only [legalCount]
      rcases List.mem_cons.mp hx with rfl | h
      · simp [hl]
      · have := ih x h hl; omega

/-- With exactly one legal row, the legal mass equals that row's mass. -/
theorem legalSum_single (es : List Entry) (x : Entry) (hx : x ∈ es) (hl : x.legal = true)
    (hc : legalCount es = 1) : legalSum es = safeP x.raw := by
  induction es with
  | nil => simp at hx
  | cons e es ih =>
      simp only [legalCount] at hc
      simp only [legalSum]
      by_cases he : e.legal = true
      · simp only [he, ite_true] at hc ⊢
        have h0 : legalCount es = 0 := by omega
        rw [legalSum_zero_of_count_zero es h0]
        rcases List.mem_cons.mp hx with rfl | h
        · rfl
        · have := legal_mem_count_pos es x h hl; omega
      · simp only [he, Bool.false_eq_true, ite_false, Nat.zero_add] at hc ⊢
        rcases List.mem_cons.mp hx with rfl | h
        · exact absurd hl he
        · exact ih h hc

/-- Every legal row's mass is bounded by the total legal mass. -/
theorem safeP_le_legalSum (es : List Entry) (x : Entry) (hx : x ∈ es) (hl : x.legal = true) :
    safeP x.raw ≤ legalSum es := by
  induction es with
  | nil => simp at hx
  | cons e es ih =>
      simp only [legalSum]
      rcases List.mem_cons.mp hx with rfl | h
      · simp [hl]
      · have := ih h; omega

private theorem self_round_div (s : Nat) (hs : 0 < s) : (s * 10000 + s / 2) / s = 10000 := by
  rw [Nat.add_comm, Nat.add_mul_div_left _ _ hs, Nat.div_eq_of_lt (Nat.div_lt_self hs (by decide))]

/-! ### Renormalisation theorems -/

/-- **Theorem (`single_legal_gets_full_mass`)**: when exactly ONE legal action survives the mask, it
receives exactly 100% (10000 bp) — whatever its raw pre-mask probability (even `0`) — every illegal
row receives 0%, and the function reports exactly 1 surviving action. A forced End Turn can therefore
NEVER be misclassified as a `4%` / low-% warning. -/
theorem single_legal_gets_full_mass (es : List Entry) (hc : legalCount es = 1) :
    renorm es = (1, es.map (fun e => if e.legal then 10000 else 0)) := by
  unfold renorm
  simp only [hc]
  congr 1
  · unfold renormCount; split <;> simp_all <;> split <;> simp
  · apply List.map_congr_left
    intro e he
    unfold entryBp
    by_cases hl : e.legal = true
    · have hsum := legalSum_single es e he hl hc
      simp only [hl, Bool.not_true, Bool.false_eq_true, ite_false, ite_true]
      split
      · rw [hsum]; exact self_round_div _ (by omega)
      · rfl
    · simp [hl]

/-- **Theorem (`illegal_never_steals_mass`)**: unplayable / stale rows ALWAYS receive 0%. -/
theorem illegal_never_steals_mass (lc sum : Nat) (e : Entry) (h : e.legal = false) :
    entryBp lc sum e = 0 := by
  simp [entryBp, h]

/-- **Theorem (`renormalized_never_exceeds_100pct`)**: every renormalised row is ≤ 100% (10000 bp). -/
theorem renormalized_never_exceeds_100pct (es : List Entry) :
    ∀ b ∈ (renorm es).2, b ≤ 10000 := by
  intro b hb
  simp only [renorm, List.mem_map] at hb
  obtain ⟨e, he, rfl⟩ := hb
  unfold entryBp
  by_cases hl : e.legal = true
  · simp only [hl, Bool.not_true, Bool.false_eq_true, ite_false]
    split
    · rename_i hs
      have hle := safeP_le_legalSum es e he hl
      calc (safeP e.raw * 10000 + legalSum es / 2) / legalSum es
          ≤ (legalSum es * 10000 + legalSum es / 2) / legalSum es := by
            exact Nat.div_le_div_right (Nat.add_le_add_right (Nat.mul_le_mul_right _ hle) _)
        _ = 10000 := self_round_div _ (by omega)
    · split <;> simp
  · simp [hl]

/-- **Theorem**: with no legal action the function returns 0 and writes 0% everywhere. -/
theorem no_legal_returns_zero (es : List Entry) (hc : legalCount es = 0) :
    (renorm es).1 = 0 ∧ ∀ b ∈ (renorm es).2, b = 0 := by
  refine ⟨by simp [renorm, renormCount, hc], ?_⟩
  intro b hb
  simp only [renorm, List.mem_map] at hb
  obtain ⟨e, he, rfl⟩ := hb
  have : e.legal = false := by
    cases hl : e.legal
    · rfl
    · have := legal_mem_count_pos es e he hl; omega
  exact illegal_never_steals_mass _ _ e this

/-- **Theorem**: with real probability mass, the return value is exactly the number of legal rows. -/
theorem renorm_count_with_mass (es : List Entry) (hs : legalSum es > 1) :
    (renorm es).1 = legalCount es := by
  simp only [renorm, renormCount]
  split <;> simp_all

theorem clampBp_full : clampBp 10000 = 10000 := by decide

/-! ### Badge-policy theorems -/

/-- **Theorem (`forced_single_choice_suppressed`)**: Tutor suppresses badges iff at most one distinct
legal choice exists; BRB Autopilot (non-Tutor) is never suppressed by this rule. -/
theorem forced_single_choice_suppressed (fromTutor : Bool) (n : Int) :
    shouldSuppressForcedSingleChoice fromTutor n = true ↔ fromTutor = true ∧ n ≤ 1 := by
  simp [shouldSuppressForcedSingleChoice]

theorem real_choice_never_suppressed (fromTutor : Bool) (n : Int) (h : 2 ≤ n) :
    shouldSuppressForcedSingleChoice fromTutor n = false := by
  simp [shouldSuppressForcedSingleChoice]; omega

/-- **Theorem (`end_turn_badge_requires_other_highlighted`)**: the secondary End Turn pill is shown
ONLY when End Turn exists, is not already a main badge, and at least one OTHER playable action is
both legal and highlighted. -/
theorem end_turn_badge_requires_other_highlighted (ft he inMain : Bool) (p op oh : Int)
    (h : (decideCombatEndTurnBadge ft he inMain p op oh).showBadge = true) :
    he = true ∧ inMain = false ∧ 1 ≤ op ∧ 1 ≤ oh := by
  unfold decideCombatEndTurnBadge at h
  cases he <;> cases inMain <;> simp [EndTurnBadge.none] at h
  split at h
  · simp at h
  · rename_i hcond
    exact ⟨rfl, rfl, by omega, by omega⟩

/-- **Theorem (`forced_end_turn_never_warns`)**: with 0 playable cards and 0 usable potions (End Turn
is the only legal move), NO pill and NO `⚠` warning is ever shown. -/
theorem forced_end_turn_never_warns (ft he inMain : Bool) (p oh : Int) (op : Int) (hop : op ≤ 0) :
    decideCombatEndTurnBadge ft he inMain p op oh = .none := by
  unfold decideCombatEndTurnBadge
  cases he <;> cases inMain <;> simp [hop]

/-- **Theorem**: the `⚠` low-% warning is raised iff the pill is shown AND End Turn is `< 12%`. -/
theorem low_warn_iff (ft he inMain : Bool) (p op oh : Int) :
    (decideCombatEndTurnBadge ft he inMain p op oh).isLowWarn = true ↔
      (decideCombatEndTurnBadge ft he inMain p op oh).showBadge = true ∧ clampBp p < 1200 := by
  unfold decideCombatEndTurnBadge
  cases he <;> cases inMain <;> simp [EndTurnBadge.none]
  by_cases h1 : op ≤ 0
  · simp [h1]
  · by_cases h2 : oh ≤ 0
    · simp [h1, h2]
    · simp [h1, h2]

/-- **Theorem (`forced_end_turn_end_to_end`)**: if End Turn is the ONLY legal action (whatever its raw
probability), renormalisation gives it 10000 bp, and the End Turn pill decision on that probability
NEVER raises a low-% warning — even if a stale non-zero `otherPlayableActions` count is passed. -/
theorem forced_end_turn_end_to_end (es : List Entry) (hc : legalCount es = 1)
    (endTurn : Entry) (hmem : endTurn ∈ es) (hl : endTurn.legal = true)
    (ft he inMain : Bool) (op oh : Int) :
    (entryBp (legalCount es) (legalSum es) endTurn = 10000) ∧
    (decideCombatEndTurnBadge ft he inMain 10000 op oh).isLowWarn = false := by
  refine ⟨?_, ?_⟩
  · have h := single_legal_gets_full_mass es hc
    simp only [renorm, Prod.mk.injEq] at h
    rw [(List.map_eq_map_iff.mp h.2) endTurn hmem, hl]
    rfl
  · unfold decideCombatEndTurnBadge
    cases he <;> cases inMain <;> simp [EndTurnBadge.none, clampBp_full]
    split <;> rfl

/-- **Theorem**: feeding badges from Live Tutor implies the badges are shown; BRB Autopilot always
shows; and Tutor never feeds while BRB Autopilot is active. -/
theorem feed_implies_show (afk tutor badges : Bool) :
    (shouldFeedFromTutor afk tutor badges = true → shouldShow afk tutor badges = true) ∧
    (afk = true → shouldShow afk tutor badges = true) ∧
    (afk = true → shouldFeedFromTutor afk tutor badges = false) := by
  cases afk <;> cases tutor <;> cases badges <;> decide

/-- **Theorem (`badges_default_off`)**: outside BRB Autopilot, badges show only when BOTH Live Tutor is
effective AND `ShowTutorMoveBadges` is enabled (defaults to `false`). -/
theorem badges_default_off (tutor : Bool) : shouldShow false tutor false = false := by
  cases tutor <;> rfl

/-- **Theorem**: ranks ≥ 3 (and non-positive probabilities) never meet the display threshold, and the
threshold is monotone in probability. -/
theorem display_threshold_properties (rank p q : Int) :
    (3 ≤ rank → meetsDisplayThreshold rank p = false) ∧
    (p ≤ 0 → meetsDisplayThreshold rank p = false) ∧
    (p ≤ q → meetsDisplayThreshold rank p = true → meetsDisplayThreshold rank q = true) := by
  refine ⟨?_, ?_, ?_⟩
  · intro h
    unfold meetsDisplayThreshold
    repeat' split
    all_goals first | rfl | omega
  · intro h; simp [meetsDisplayThreshold, h]
  · intro hpq hp
    unfold meetsDisplayThreshold topMinDisplayBp runnerUpMinDisplayBp at *
    repeat' split at hp
    all_goals (repeat' split) <;> simp_all <;> omega

/-! ### `RankActionGroups` / `IsGroupGmPick`

C# quantizes every probability and row score ONCE to integer micro-units (`QuantizeForRanking`,
`1 unit = 1e-6`); this model takes those quantized integers as input, so every sum and comparison
below is exact integer arithmetic — exactly what the C# `long` code computes. -/

/-- One `ActionGroupInput` row (quantized). `key = ""` models a null/empty `GroupKey` (row skipped);
`scoreQ = none` models a non-finite `RowScore` (falls back to the row probability). -/
structure GroupRow where
  rowIndex : Int
  key : String
  probQ : Int
  scoreQ : Option Int
  deriving Repr, DecidableEq

/-- An aggregated group (C# `GroupAccum`). `first` = order of first appearance (`FirstOrder`). -/
structure ActionGroup where
  key : String
  first : Nat
  bestRow : Int
  sumQ : Nat
  bestScore : Int
  bestRowProb : Nat
  deriving Repr, DecidableEq

/-- `float.IsFinite(p) && p > 0f ? Quantize(p) : 0`. -/
def rowProb (r : GroupRow) : Nat := safeP r.probQ

/-- `float.IsFinite(RowScore) ? Quantize(RowScore) : pQ`. -/
def rowScore (r : GroupRow) : Int := r.scoreQ.getD (rowProb r)

/-- C# `betterRep`: max by `(score, probability, -RowIndex)`. -/
def betterRep (r : GroupRow) (g : ActionGroup) : Bool :=
  decide (rowScore r > g.bestScore) ||
    (decide (rowScore r = g.bestScore) &&
      (decide (rowProb r > g.bestRowProb) || (decide (rowProb r = g.bestRowProb) && decide (r.rowIndex < g.bestRow))))

/-- Fold one row into an existing group of the same key. -/
def absorb (g : ActionGroup) (r : GroupRow) : ActionGroup :=
  if betterRep r g then
    { g with sumQ := g.sumQ + rowProb r, bestRow := r.rowIndex, bestScore := rowScore r, bestRowProb := rowProb r }
  else { g with sumQ := g.sumQ + rowProb r }

/-- The linear key scan of `RankActionGroups` (`n = accum.Count` becomes a new group's `FirstOrder`). -/
def addRow (n : Nat) (r : GroupRow) : List ActionGroup → List ActionGroup
  | [] => [⟨r.key, n, r.rowIndex, rowProb r, rowScore r, rowProb r⟩]
  | g :: gs => if g.key = r.key then absorb g r :: gs else g :: addRow n r gs

/-- Aggregation phase of `RankActionGroups` (skipping empty keys). -/
def aggregate (rows : List GroupRow) : List ActionGroup :=
  rows.foldl (fun acc r => if r.key = "" then acc else addRow acc.length r acc) []

/-- `totalMass` (quantized; empty-key rows excluded). -/
def totalMass (rows : List GroupRow) : Nat :=
  rows.foldl (fun s r => if r.key = "" then s else s + rowProb r) 0

/-- Exact mirror of the new `IsStrictlyBetterGroup` (lexicographic on exact integers). -/
def isStrictlyBetterGroup (a b : ActionGroup) : Bool :=
  if a.sumQ ≠ b.sumQ then decide (a.sumQ > b.sumQ)
  else if a.bestScore ≠ b.bestScore then decide (a.bestScore > b.bestScore)
  else if a.bestRow ≠ b.bestRow then decide (a.bestRow < b.bestRow)
  else decide (a.first < b.first)

/-- Insert into a list sorted best-first. -/
def insGroup (x : ActionGroup) : List ActionGroup → List ActionGroup
  | [] => [x]
  | y :: ys => if isStrictlyBetterGroup x y then x :: y :: ys else y :: insGroup x ys

/-- Insertion sort. (C# scans its sorted prefix right-to-left; under a strict total order every
correct sort yields the same list — `sorted_perm_unique` — and the vectors check the C# output.) -/
def sortGroups : List ActionGroup → List ActionGroup
  | [] => []
  | x :: xs => insGroup x (sortGroups xs)

/-- C# `RankedActionGroup` (`totalBp` = `TotalProbability` in basis points, round-half-up). -/
structure RankedGroup where
  key : String
  representativeRow : Int
  totalBp : Nat
  bestRowScore : Int
  rankIndex : Nat
  deriving Repr, DecidableEq

def withRanks (total : Nat) : Nat → List ActionGroup → List RankedGroup
  | _, [] => []
  | n, g :: gs => ⟨g.key, g.bestRow, (g.sumQ * 10000 + total / 2) / total, g.bestScore, n⟩ :: withRanks total (n + 1) gs

/-- Exact mirror of `MoveBadgeVisibility.RankActionGroups`. -/
def rankActionGroups (rows : List GroupRow) : List RankedGroup :=
  if (aggregate rows).isEmpty || decide (totalMass rows ≤ 1) then []
  else withRanks (totalMass rows) 0 (sortGroups (aggregate rows))

/-- Exact mirror of `MoveBadgeVisibility.IsGroupGmPick` (first match by key, then `RankIndex == 0`). -/
def isGroupGmPick (ranked : List RankedGroup) (k : String) : Bool :=
  if k = "" then false
  else match ranked.find? (fun g => g.key == k) with
    | some g => g.rankIndex == 0
    | none => false

/-- The former tolerance comparator `|Δ| > tol ? … : …` (with `tol = 10` units = `1e-5`). -/
def legacyBetterGroup (tol : Nat) (a b : ActionGroup) : Bool :=
  if tol < ((a.sumQ : Int) - b.sumQ).natAbs then decide (a.sumQ > b.sumQ)
  else if tol < (a.bestScore - b.bestScore).natAbs then decide (a.bestScore > b.bestScore)
  else decide (a.bestRow < b.bestRow)

/-! ### Strict-total-order theorems for `IsStrictlyBetterGroup` -/

/-- **Theorem (`better_irrefl`)**: no group is strictly better than itself. -/
theorem better_irrefl (a : ActionGroup) : isStrictlyBetterGroup a a = false := by
  simp [isStrictlyBetterGroup]

/-- **Theorem (`better_asymm`)**. -/
theorem better_asymm (a b : ActionGroup) (h : isStrictlyBetterGroup a b = true) :
    isStrictlyBetterGroup b a = false := by
  unfold isStrictlyBetterGroup at *
  repeat' split at h
  all_goals (repeat' split) <;> simp_all <;> omega

/-- **Theorem (`better_trans`)**: the comparator is transitive (the legacy one was not). -/
theorem better_trans (a b c : ActionGroup) (h1 : isStrictlyBetterGroup a b = true)
    (h2 : isStrictlyBetterGroup b c = true) : isStrictlyBetterGroup a c = true := by
  unfold isStrictlyBetterGroup at *
  repeat' split at h1
  all_goals (repeat' split at h2)
  all_goals (repeat' split) <;> simp_all <;> omega

/-- **Theorem (`better_total`)**: any two groups with different first-appearance order are comparable,
so `IsStrictlyBetterGroup` is a strict TOTAL order on the groups produced by one aggregation. -/
theorem better_total (a b : ActionGroup) (h : a.first ≠ b.first) :
    isStrictlyBetterGroup a b = true ∨ isStrictlyBetterGroup b a = true := by
  unfold isStrictlyBetterGroup
  repeat' split
  all_goals simp_all <;> omega

/-- **Theorem (`better_sum_ge`)**: a strictly better group never has less summed probability. -/
theorem better_sum_ge (a b : ActionGroup) (h : isStrictlyBetterGroup a b = true) : b.sumQ ≤ a.sumQ := by
  unfold isStrictlyBetterGroup at h
  repeat' split at h
  all_goals simp_all <;> omega

/-- **Theorem (`better_ignores_first_on_distinct_rows`)**: the first-appearance tie-break is only ever
consulted for two groups sharing a representative `RowIndex` (malformed input). For well-formed input
(distinct row indices) the order depends only on `(mass, score, row)`, never on input order. -/
theorem better_ignores_first_on_distinct_rows (a b : ActionGroup) (i j : Nat) (h : a.bestRow ≠ b.bestRow) :
    isStrictlyBetterGroup { a with first := i } { b with first := j } = isStrictlyBetterGroup a b := by
  simp [isStrictlyBetterGroup, h]

/-- **Theorem (`legacy_comparator_has_cycle`)**: the former `|Δ| > 1e-5` comparator admits a 3-cycle
`A ≻ B ≻ C ≻ A` on near-tied masses (`0`, `8`, `16` units), so it is not a strict weak ordering and
its insertion-sort output depended on input order. -/
theorem legacy_comparator_has_cycle :
    ∃ a b c : ActionGroup, legacyBetterGroup 10 a b = true ∧ legacyBetterGroup 10 b c = true ∧
      legacyBetterGroup 10 c a = true :=
  ⟨⟨"A", 0, 0, 300000, 0, 0⟩, ⟨"B", 1, 1, 300008, 0, 0⟩, ⟨"C", 2, 2, 300016, 0, 0⟩, by decide, by decide, by decide⟩

/-! ### Sorting theorems -/

theorem mem_insGroup (x z : ActionGroup) : ∀ (l : List ActionGroup), z ∈ insGroup x l ↔ z = x ∨ z ∈ l := by
  intro l
  induction l with
  | nil => simp [insGroup]
  | cons y ys ih =>
      unfold insGroup
      split
      · simp
      · simp only [List.mem_cons, ih]
        constructor
        · rintro (h | h | h) <;> simp [h]
        · rintro (h | h | h) <;> simp [h]

theorem insGroup_perm (x : ActionGroup) : ∀ (l : List ActionGroup), List.Perm (insGroup x l) (x :: l) := by
  intro l
  induction l with
  | nil => exact List.Perm.refl _
  | cons y ys ih =>
      unfold insGroup
      split
      · exact List.Perm.refl _
      · exact (List.Perm.cons y ih).trans (List.Perm.swap x y ys)

/-- **Theorem (`sortGroups_perm`)**: ranking never drops or duplicates a group. -/
theorem sortGroups_perm : ∀ (l : List ActionGroup), List.Perm (sortGroups l) l := by
  intro l
  induction l with
  | nil => exact List.Perm.refl _
  | cons x xs ih => exact (insGroup_perm x _).trans (List.Perm.cons x ih)

theorem insGroup_sorted (x : ActionGroup) : ∀ (l : List ActionGroup),
    l.Pairwise (fun a b => isStrictlyBetterGroup a b = true) →
    (∀ y ∈ l, x.first ≠ y.first) →
    (insGroup x l).Pairwise (fun a b => isStrictlyBetterGroup a b = true) := by
  intro l
  induction l with
  | nil => intro _ _; simp [insGroup]
  | cons y ys ih =>
      intro hs hf
      rw [List.pairwise_cons] at hs
      unfold insGroup
      split
      · rename_i hxy
        refine List.pairwise_cons.mpr ⟨?_, List.pairwise_cons.mpr hs⟩
        intro z hz
        rcases List.mem_cons.mp hz with rfl | hz
        · exact hxy
        · exact better_trans _ _ _ hxy (hs.1 z hz)
      · rename_i hxy
        have hyx : isStrictlyBetterGroup y x = true := by
          rcases better_total x y (hf y (List.mem_cons_self ..)) with h | h
          · exact absurd h hxy
          · exact h
        refine List.pairwise_cons.mpr ⟨?_, ih hs.2 (fun z hz => hf z (List.mem_cons_of_mem _ hz))⟩
        intro z hz
        rcases (mem_insGroup x z ys).mp hz with rfl | hz
        · exact hyx
        · exact hs.1 z hz

/-- **Theorem (`sortGroups_sorted`)**: with distinct first-appearance orders (always true for
`aggregate`, see `aggregate_first_range`), the ranking is strictly sorted best-first. -/
theorem sortGroups_sorted : ∀ (l : List ActionGroup), l.Pairwise (fun a b => a.first ≠ b.first) →
    (sortGroups l).Pairwise (fun a b => isStrictlyBetterGroup a b = true) := by
  intro l
  induction l with
  | nil => intro _; simp [sortGroups]
  | cons x xs ih =>
      intro hp
      rw [List.pairwise_cons] at hp
      exact insGroup_sorted x _ (ih hp.2)
        (fun y hy => hp.1 y ((sortGroups_perm xs).mem_iff.mp hy))

/-- **Theorem (`sorted_perm_unique`)**: two strictly sorted permutations of the same groups are EQUAL.
Hence the ranking is a function of the SET of groups alone: any correct sort — and any input order of
the group list — yields the identical ranking. -/
theorem sorted_perm_unique : ∀ (l₁ l₂ : List ActionGroup),
    l₁.Pairwise (fun a b => isStrictlyBetterGroup a b = true) →
    l₂.Pairwise (fun a b => isStrictlyBetterGroup a b = true) →
    List.Perm l₁ l₂ → l₁ = l₂ := by
  intro l₁
  induction l₁ with
  | nil => intro l₂ _ _ hp; exact List.Perm.nil_eq hp
  | cons a as ih =>
      intro l₂ h₁ h₂ hp
      cases l₂ with
      | nil => exact absurd hp.length_eq (by simp)
      | cons b bs =>
          rw [List.pairwise_cons] at h₁ h₂
          by_cases hab : a = b
          · subst hab
            rw [ih bs h₁.2 h₂.2 (List.Perm.cons_inv hp)]
          · have ha : a ∈ bs := by
              have := hp.mem_iff.mp (List.mem_cons_self ..)
              rcases List.mem_cons.mp this with h | h
              · exact absurd h hab
              · exact h
            have hb : b ∈ as := by
              have := hp.mem_iff.mpr (List.mem_cons_self ..)
              rcases List.mem_cons.mp this with h | h
              · exact absurd h.symm hab
              · exact h
            have h1 := h₁.1 b hb
            have h2 := better_asymm _ _ (h₂.1 a ha)
            rw [h1] at h2
            exact absurd h2 (by decide)

/-- **Theorem (`rank_input_order_independent`)**: permuting the aggregated groups never changes the
ranking (the legacy comparator violated this — see `legacy_comparator_has_cycle`). -/
theorem rank_input_order_independent (l₁ l₂ : List ActionGroup) (hp : List.Perm l₁ l₂)
    (hd : l₁.Pairwise (fun a b => a.first ≠ b.first)) : sortGroups l₁ = sortGroups l₂ := by
  have hd₂ : l₂.Pairwise (fun a b => a.first ≠ b.first) :=
    (List.Perm.pairwise_iff (fun h => Ne.symm h) hp).mp hd
  exact sorted_perm_unique _ _ (sortGroups_sorted _ hd) (sortGroups_sorted _ hd₂)
    (((sortGroups_perm l₁).trans hp).trans (sortGroups_perm l₂).symm)

/-! ### Aggregation theorems -/

theorem addRow_map_first (n : Nat) (r : GroupRow) : ∀ (acc : List ActionGroup),
    (addRow n r acc).map ActionGroup.first = acc.map ActionGroup.first ∨
    (addRow n r acc).map ActionGroup.first = acc.map ActionGroup.first ++ [n] := by
  intro acc
  induction acc with
  | nil => right; rfl
  | cons g gs ih =>
      unfold addRow
      split
      · left
        simp only [List.map_cons, absorb]
        split <;> rfl
      · rcases ih with h | h
        · left; simp [h]
        · right; simp [h]

theorem addRow_length (n : Nat) (r : GroupRow) : ∀ (acc : List ActionGroup),
    (addRow n r acc).length = acc.length ∨ (addRow n r acc).length = acc.length + 1 := by
  intro acc
  have h := addRow_map_first n r acc
  rcases h with h | h
  · left; simpa using congrArg List.length h
  · right; simpa using congrArg List.length h

theorem aggregate_first_range_aux : ∀ (rows : List GroupRow) (acc : List ActionGroup),
    acc.map ActionGroup.first = List.range acc.length →
    let res := rows.foldl (fun acc r => if r.key = "" then acc else addRow acc.length r acc) acc
    res.map ActionGroup.first = List.range res.length := by
  intro rows
  induction rows with
  | nil => intro acc h; exact h
  | cons r rs ih =>
      intro acc h
      simp only [List.foldl_cons]
      apply ih
      split
      · exact h
      · rcases addRow_map_first acc.length r acc with h1 | h1
        · rw [h1, h]
          congr 1
          simpa using (congrArg List.length h1).symm
        · rw [h1, h]
          have hl : (addRow acc.length r acc).length = acc.length + 1 := by
            simpa using congrArg List.length h1
          rw [hl, List.range_succ]

/-- **Theorem (`aggregate_first_range`)**: `FirstOrder` values are exactly `0, 1, …, n-1` — in
particular pairwise distinct, so `IsStrictlyBetterGroup` is total on every aggregation. -/
theorem aggregate_first_range (rows : List GroupRow) :
    (aggregate rows).map ActionGroup.first = List.range (aggregate rows).length :=
  aggregate_first_range_aux rows [] rfl

theorem aggregate_first_distinct (rows : List GroupRow) :
    (aggregate rows).Pairwise (fun a b => a.first ≠ b.first) := by
  have h := List.nodup_range (n := (aggregate rows).length)
  rw [← aggregate_first_range rows] at h
  exact List.pairwise_map.mp h

/-! ### GM-pick agreement theorems -/

theorem withRanks_rank_ge (total : Nat) : ∀ (l : List ActionGroup) (n : Nat), ∀ g ∈ withRanks total n l,
    n ≤ g.rankIndex := by
  intro l
  induction l with
  | nil => intro n g hg; simp [withRanks] at hg
  | cons x xs ih =>
      intro n g hg
      simp only [withRanks, List.mem_cons] at hg
      rcases hg with rfl | hg
      · exact Nat.le_refl _
      · have := ih (n + 1) g hg; omega

theorem withRanks_head_key (total n : Nat) (l : List ActionGroup) :
    (withRanks total n l).head?.map RankedGroup.key = l.head?.map ActionGroup.key := by
  cases l <;> rfl

theorem isGroupGmPick_withRanks (total : Nat) (l : List ActionGroup) (k : String) :
    isGroupGmPick (withRanks total 0 l) k = true ↔ k ≠ "" ∧ l.head?.map ActionGroup.key = some k := by
  unfold isGroupGmPick
  by_cases hk : k = ""
  · simp [hk]
  · simp only [hk, ite_false, ne_eq, not_false_eq_true, true_and]
    cases l with
    | nil => simp [withRanks]
    | cons x xs =>
        simp only [withRanks, List.find?_cons, List.head?_cons, Option.map_some, Option.some.injEq]
        by_cases hx : x.key = k
        · simp [hx]
        · have hb : (x.key == k) = false := by simpa using hx
          simp only [hb, hx, iff_false]
          cases hf : (withRanks total (0 + 1) xs).find? (fun g => g.key == k) with
          | none => simp
          | some g =>
              have hmem := List.mem_of_find?_eq_some hf
              have := withRanks_rank_ge total xs (0 + 1) g hmem
              simp only [beq_iff_eq]
              omega

/-- **Theorem (`gm_pick_iff_rank_one`)**: Hover Whisper's `★ GM Pick` test (`IsGroupGmPick`) holds for
key `k` iff `k` is exactly the key of badge #1 (the head of `RankActionGroups`). -/
theorem gm_pick_iff_rank_one (rows : List GroupRow) (k : String) :
    isGroupGmPick (rankActionGroups rows) k = true ↔
      k ≠ "" ∧ (rankActionGroups rows).head?.map RankedGroup.key = some k := by
  unfold rankActionGroups
  split
  · simp [isGroupGmPick]
  · rw [isGroupGmPick_withRanks, withRanks_head_key]

/-- **Theorem (`gm_pick_unique`)**: at most ONE group is ever the `★ GM Pick` (never both Strike and
Venerate). -/
theorem gm_pick_unique (rows : List GroupRow) (k₁ k₂ : String)
    (h₁ : isGroupGmPick (rankActionGroups rows) k₁ = true)
    (h₂ : isGroupGmPick (rankActionGroups rows) k₂ = true) : k₁ = k₂ := by
  have a := ((gm_pick_iff_rank_one rows k₁).mp h₁).2
  have b := ((gm_pick_iff_rank_one rows k₂).mp h₂).2
  rw [a] at b
  exact Option.some.inj b

/-- **Theorem (`gm_pick_has_max_mass`)**: the `★ GM Pick` group carries the largest summed
probability of all aggregated groups, and is strictly better than every other group. -/
theorem gm_pick_has_max_mass (rows : List GroupRow) (k : String)
    (h : isGroupGmPick (rankActionGroups rows) k = true) :
    ∃ top ∈ aggregate rows, top.key = k ∧ ∀ g ∈ aggregate rows,
      g.sumQ ≤ top.sumQ ∧ (g ≠ top → isStrictlyBetterGroup top g = true) := by
  have hk := ((gm_pick_iff_rank_one rows k).mp h).2
  unfold rankActionGroups at hk
  split at hk
  · simp at hk
  · rw [withRanks_head_key] at hk
    have hs := sortGroups_sorted _ (aggregate_first_distinct rows)
    have hp := sortGroups_perm (aggregate rows)
    cases hsg : sortGroups (aggregate rows) with
    | nil => rw [hsg] at hk; simp at hk
    | cons top rest =>
        rw [hsg] at hk hs hp
        simp only [List.head?_cons, Option.map_some, Option.some.injEq] at hk
        rw [List.pairwise_cons] at hs
        refine ⟨top, hp.mem_iff.mp (List.mem_cons_self ..), hk, ?_⟩
        intro g hg
        rcases List.mem_cons.mp (hp.mem_iff.mpr hg) with rfl | hg'
        · exact ⟨Nat.le_refl _, fun hne => absurd rfl hne⟩
        · have hb := hs.1 g hg'
          exact ⟨better_sum_ge _ _ hb, fun _ => hb⟩

/-! ### Aimed enemy target pills (`ClassifyAimedTargetBadge` / `RankAimedTargets`)

Probabilities are the honest UNCONDITIONAL joint `P(card, target)` in integer parts-per-million
(`ToProbMillionths`, clamped to `[0, 1e6]`). The former code divided by the aimed card's total target
mass, so a 2% blunder Strike against a lone enemy rendered as Gold `★ 100%`. -/

def aimedRunnerUpMinPpm : Nat := 120000
def aimedCrimsonMinPpm : Nat := 10000

/-- `Math.Clamp(ppm, 0, 1_000_000)`. -/
def clampPpm (x : Int) : Nat := (max 0 (min x 1000000)).toNat

/-- Exact mirror of `RoundPctHalfEvenFromMillionths` (`MathF.Round(p * 100f)`, banker's rounding). -/
def roundPctHalfEvenPpm (ppm : Nat) : Nat :=
  let q := ppm / 10000
  let r := ppm % 10000
  min (if r > 5000 then q + 1 else if r < 5000 then q else if q % 2 = 0 then q else q + 1) 100

/-- Mirror of `AimedTargetBadgeDecision`. -/
structure AimedBadge where
  showBadge : Bool
  isTop : Bool
  isLowWarn : Bool
  displayPct : Nat
  deriving Repr, DecidableEq

/-- Exact mirror of `MoveBadgeVisibility.ClassifyAimedTargetBadge`. -/
def classifyAimedTargetBadge (ppm : Int) (isGlobalBest isBestTargetForCard : Bool) : AimedBadge :=
  let p := clampPpm ppm
  let pct := roundPctHalfEvenPpm p
  if isGlobalBest then ⟨true, true, false, max pct 1⟩
  else if p ≥ aimedRunnerUpMinPpm then ⟨true, false, false, max pct 1⟩
  else ⟨isBestTargetForCard || decide (p ≥ aimedCrimsonMinPpm), false, true, pct⟩

/-- One living aimed target: `TargetOrder`, joint probability (ppm), global-best flag. -/
structure AimedTarget where
  order : Nat
  ppm : Int
  isGlobalBest : Bool
  deriving Repr, DecidableEq

/-- Exact mirror of `IsStrictlyBetterAimedTarget`: probability desc, global best first, then order asc. -/
def isStrictlyBetterAimedTarget (a b : AimedTarget) : Bool :=
  if clampPpm a.ppm ≠ clampPpm b.ppm then decide (clampPpm a.ppm > clampPpm b.ppm)
  else if a.isGlobalBest ≠ b.isGlobalBest then a.isGlobalBest
  else decide (a.order < b.order)

def insAimed (x : AimedTarget) : List AimedTarget → List AimedTarget
  | [] => [x]
  | y :: ys => if isStrictlyBetterAimedTarget x y then x :: y :: ys else y :: insAimed x ys

def sortAimed : List AimedTarget → List AimedTarget
  | [] => []
  | x :: xs => insAimed x (sortAimed xs)

/-- Mirror of `RankedAimedTarget`. -/
structure RankedAimed where
  order : Nat
  ppm : Nat
  isGlobalBest : Bool
  badge : AimedBadge
  deriving Repr, DecidableEq

def classifyRanked (bestForCard : Nat) (t : AimedTarget) : RankedAimed :=
  ⟨t.order, clampPpm t.ppm, t.isGlobalBest,
    classifyAimedTargetBadge t.ppm t.isGlobalBest (decide (clampPpm t.ppm = bestForCard))⟩

/-- Exact mirror of `MoveBadgeVisibility.RankAimedTargets` (best target(s) = those tying the head). -/
def rankAimedTargets (ts : List AimedTarget) : List RankedAimed :=
  match sortAimed ts with
  | [] => []
  | h :: rest => (h :: rest).map (classifyRanked (clampPpm h.ppm))

/-! ### Aimed-target classification theorems -/

theorem roundPct_le_100 (p : Nat) : roundPctHalfEvenPpm p ≤ 100 := by
  unfold roundPctHalfEvenPpm
  exact Nat.min_le_right _ _

/-- Below 12% (`p < 120000`) the rounded percentage is at most `12`. -/
theorem roundPct_lt_runnerUp (p : Nat) (h : p < 120000) : roundPctHalfEvenPpm p ≤ 12 := by
  unfold roundPctHalfEvenPpm
  refine Nat.le_trans (Nat.min_le_left _ _) ?_
  repeat' split
  all_goals omega

theorem roundPct_zero : roundPctHalfEvenPpm 0 = 0 := by decide

theorem classify_global_best (ppm : Int) (b : Bool) :
    classifyAimedTargetBadge ppm true b = ⟨true, true, false, max (roundPctHalfEvenPpm (clampPpm ppm)) 1⟩ := rfl

theorem classify_runner_up (ppm : Int) (b : Bool) (h : aimedRunnerUpMinPpm ≤ clampPpm ppm) :
    classifyAimedTargetBadge ppm false b = ⟨true, false, false, max (roundPctHalfEvenPpm (clampPpm ppm)) 1⟩ := by
  simp [classifyAimedTargetBadge, h]

theorem classify_low (ppm : Int) (b : Bool) (h : ¬ aimedRunnerUpMinPpm ≤ clampPpm ppm) :
    classifyAimedTargetBadge ppm false b =
      ⟨b || decide (aimedCrimsonMinPpm ≤ clampPpm ppm), false, true, roundPctHalfEvenPpm (clampPpm ppm)⟩ := by
  simp only [classifyAimedTargetBadge, Bool.false_eq_true, ite_false, ge_iff_le, h]

/-- **Theorem (`suboptimal_aimed_never_gold`)**: an aimed `(card, target)` that is NOT the global #1
move NEVER receives the Gold `★` pill / gold hitbox frame — whatever its probability (even when the old
per-card renormalisation would have made it `100%`). -/
theorem suboptimal_aimed_never_gold (ppm : Int) (isBestForCard : Bool) :
    (classifyAimedTargetBadge ppm false isBestForCard).isTop = false := by
  by_cases hr : aimedRunnerUpMinPpm ≤ clampPpm ppm
  · rw [classify_runner_up _ _ hr]
  · rw [classify_low _ _ hr]

/-- **Theorem (`low_nonoptimal_always_warns`)**: a non-optimal aimed target below the 12% runner-up
threshold ALWAYS receives the Crimson `⚠` low-% warning (and never Gold). -/
theorem low_nonoptimal_always_warns (ppm : Int) (isBestForCard : Bool) (h : ppm < 120000) :
    (classifyAimedTargetBadge ppm false isBestForCard).isLowWarn = true ∧
      (classifyAimedTargetBadge ppm false isBestForCard).isTop = false := by
  have hr : ¬ aimedRunnerUpMinPpm ≤ clampPpm ppm := by unfold aimedRunnerUpMinPpm clampPpm; omega
  rw [classify_low _ _ hr]
  exact ⟨rfl, rfl⟩

/-- **Theorem (`global_best_always_gold`)**: the global #1 move ALWAYS receives the shown Gold `★`
pill (never the Crimson `⚠`), with a non-zero percentage. -/
theorem global_best_always_gold (ppm : Int) (isBestForCard : Bool) :
    (classifyAimedTargetBadge ppm true isBestForCard).showBadge = true ∧
      (classifyAimedTargetBadge ppm true isBestForCard).isTop = true ∧
      (classifyAimedTargetBadge ppm true isBestForCard).isLowWarn = false ∧
      1 ≤ (classifyAimedTargetBadge ppm true isBestForCard).displayPct := by
  rw [classify_global_best]
  exact ⟨rfl, rfl, rfl, Nat.le_max_right _ _⟩

/-- **Theorem (`gold_iff_global_best`)**: Gold `★` is EARNED — it is given iff the move is global #1. -/
theorem gold_iff_global_best (ppm : Int) (g b : Bool) :
    (classifyAimedTargetBadge ppm g b).isTop = true ↔ g = true := by
  cases g
  · simp [suboptimal_aimed_never_gold]
  · simp [classify_global_best]

/-- **Theorem (`gold_and_warn_exclusive`)**: no pill is ever both Gold `★` and Crimson `⚠`. -/
theorem gold_and_warn_exclusive (ppm : Int) (g b : Bool) :
    ¬ ((classifyAimedTargetBadge ppm g b).isTop = true ∧ (classifyAimedTargetBadge ppm g b).isLowWarn = true) := by
  cases g
  · simp [suboptimal_aimed_never_gold]
  · simp [classify_global_best]

/-- **Theorem (`teal_runner_up`)**: a non-optimal target at `≥ 12%` is a shown Teal runner-up
(neither Gold nor Crimson). -/
theorem teal_runner_up (ppm : Int) (b : Bool) (h : 120000 ≤ ppm) :
    (classifyAimedTargetBadge ppm false b) = ⟨true, false, false, max (roundPctHalfEvenPpm (clampPpm ppm)) 1⟩ := by
  have hr : aimedRunnerUpMinPpm ≤ clampPpm ppm := by unfold aimedRunnerUpMinPpm clampPpm; omega
  exact classify_runner_up _ _ hr

/-- **Theorem (`best_target_for_card_always_shown`)**: the aimed card's best target is ALWAYS shown, so
aiming a blunder card always tells the player (`⚠ 2%`) and which enemy is least bad. -/
theorem best_target_for_card_always_shown (ppm : Int) (g : Bool) :
    (classifyAimedTargetBadge ppm g true).showBadge = true := by
  cases g
  · by_cases hr : aimedRunnerUpMinPpm ≤ clampPpm ppm
    · rw [classify_runner_up _ _ hr]
    · rw [classify_low _ _ hr]; simp
  · rfl

/-- **Theorem (`blunder_never_shows_high_pct`)**: a non-optimal target below 12% never displays more
than `12%` — in particular never the old fake `100%`. -/
theorem blunder_never_shows_high_pct (ppm : Int) (b : Bool) (h : ppm < 120000) :
    (classifyAimedTargetBadge ppm false b).displayPct ≤ 12 := by
  have hp : clampPpm ppm < 120000 := by unfold clampPpm; omega
  have hr : ¬ aimedRunnerUpMinPpm ≤ clampPpm ppm := by unfold aimedRunnerUpMinPpm; omega
  rw [classify_low _ _ hr]
  exact roundPct_lt_runnerUp _ hp

/-- **Theorem (`zero_blunder_shows_zero`)**: a `0%` non-optimal target displays exactly `⚠ 0%`
(Crimson, never rounded up to a fake `1%`). -/
theorem zero_blunder_shows_zero (ppm : Int) (b : Bool) (h : ppm ≤ 0) :
    (classifyAimedTargetBadge ppm false b).isLowWarn = true ∧
      (classifyAimedTargetBadge ppm false b).displayPct = 0 := by
  have hp : clampPpm ppm = 0 := by unfold clampPpm; omega
  have hr : ¬ aimedRunnerUpMinPpm ≤ clampPpm ppm := by rw [hp]; decide
  rw [classify_low _ _ hr, hp]
  exact ⟨rfl, roundPct_zero⟩

/-- **Theorem (`display_pct_le_100`)**: every aimed target pill shows at most `100%`. -/
theorem display_pct_le_100 (ppm : Int) (g b : Bool) : (classifyAimedTargetBadge ppm g b).displayPct ≤ 100 := by
  have h := roundPct_le_100 (clampPpm ppm)
  cases g
  · by_cases hr : aimedRunnerUpMinPpm ≤ clampPpm ppm
    · rw [classify_runner_up _ _ hr]; show max _ 1 ≤ 100; omega
    · rw [classify_low _ _ hr]; exact h
  · rw [classify_global_best]; show max _ 1 ≤ 100; omega

/-! ### Aimed-target ordering theorems -/

/-- Lexicographic characterisation of `isStrictlyBetterAimedTarget`. -/
theorem aimed_better_spec (a b : AimedTarget) :
    isStrictlyBetterAimedTarget a b = true ↔
      clampPpm b.ppm < clampPpm a.ppm ∨
      (clampPpm a.ppm = clampPpm b.ppm ∧
        ((a.isGlobalBest = true ∧ b.isGlobalBest = false) ∨
         (a.isGlobalBest = b.isGlobalBest ∧ a.order < b.order))) := by
  unfold isStrictlyBetterAimedTarget
  by_cases h1 : clampPpm a.ppm = clampPpm b.ppm
  · cases ha : a.isGlobalBest <;> cases hb : b.isGlobalBest <;> simp [h1]
  · simp only [ne_eq, h1, not_false_eq_true, ite_true, decide_eq_true_eq, false_and, or_false]
    try omega

theorem aimed_better_irrefl (a : AimedTarget) : isStrictlyBetterAimedTarget a a = false := by
  cases h : isStrictlyBetterAimedTarget a a
  · rfl
  · rw [aimed_better_spec] at h
    cases hg : a.isGlobalBest <;> simp [hg] at h

theorem aimed_better_asymm (a b : AimedTarget) (h : isStrictlyBetterAimedTarget a b = true) :
    isStrictlyBetterAimedTarget b a = false := by
  cases h' : isStrictlyBetterAimedTarget b a
  · rfl
  · rw [aimed_better_spec] at h h'
    cases ha : a.isGlobalBest <;> cases hb : b.isGlobalBest <;> simp only [ha, hb] at h h' <;> simp at h h' <;> omega

/-- **Theorem (`aimed_better_trans`)**: the aimed-target order is transitive. -/
theorem aimed_better_trans (a b c : AimedTarget) (h1 : isStrictlyBetterAimedTarget a b = true)
    (h2 : isStrictlyBetterAimedTarget b c = true) : isStrictlyBetterAimedTarget a c = true := by
  rw [aimed_better_spec] at h1 h2 ⊢
  cases ha : a.isGlobalBest <;> cases hb : b.isGlobalBest <;> cases hc : c.isGlobalBest <;>
    simp only [ha, hb, hc] at h1 h2 ⊢ <;> simp at h1 h2 ⊢ <;> omega

/-- **Theorem (`aimed_better_total`)**: targets with distinct `TargetOrder` are always comparable, so the
aimed-target order is a strict TOTAL order (deterministic, input-order independent ranking). -/
theorem aimed_better_total (a b : AimedTarget) (h : a.order ≠ b.order) :
    isStrictlyBetterAimedTarget a b = true ∨ isStrictlyBetterAimedTarget b a = true := by
  rw [aimed_better_spec, aimed_better_spec]
  cases ha : a.isGlobalBest <;> cases hb : b.isGlobalBest <;> simp <;> omega

theorem mem_insAimed (x z : AimedTarget) : ∀ (l : List AimedTarget), z ∈ insAimed x l ↔ z = x ∨ z ∈ l := by
  intro l
  induction l with
  | nil => simp [insAimed]
  | cons y ys ih =>
      unfold insAimed
      split
      · simp
      · simp only [List.mem_cons, ih]
        constructor
        · rintro (h | h | h) <;> simp [h]
        · rintro (h | h | h) <;> simp [h]

theorem mem_sortAimed (z : AimedTarget) : ∀ (l : List AimedTarget), z ∈ sortAimed l ↔ z ∈ l := by
  intro l
  induction l with
  | nil => simp [sortAimed]
  | cons x xs ih => simp [sortAimed, mem_insAimed, ih]

theorem insAimed_sorted (x : AimedTarget) : ∀ (l : List AimedTarget),
    l.Pairwise (fun a b => isStrictlyBetterAimedTarget a b = true) →
    (∀ y ∈ l, x.order ≠ y.order) →
    (insAimed x l).Pairwise (fun a b => isStrictlyBetterAimedTarget a b = true) := by
  intro l
  induction l with
  | nil => intro _ _; simp [insAimed]
  | cons y ys ih =>
      intro hs hf
      rw [List.pairwise_cons] at hs
      unfold insAimed
      split
      · rename_i hxy
        refine List.pairwise_cons.mpr ⟨?_, List.pairwise_cons.mpr hs⟩
        intro z hz
        rcases List.mem_cons.mp hz with rfl | hz
        · exact hxy
        · exact aimed_better_trans _ _ _ hxy (hs.1 z hz)
      · rename_i hxy
        have hyx : isStrictlyBetterAimedTarget y x = true := by
          rcases aimed_better_total x y (hf y (List.mem_cons_self ..)) with h | h
          · exact absurd h hxy
          · exact h
        refine List.pairwise_cons.mpr ⟨?_, ih hs.2 (fun z hz => hf z (List.mem_cons_of_mem _ hz))⟩
        intro z hz
        rcases (mem_insAimed x z ys).mp hz with rfl | hz
        · exact hyx
        · exact hs.1 z hz

/-- **Theorem (`sortAimed_sorted`)**: with distinct `TargetOrder` values the aimed targets are strictly
sorted best-first. -/
theorem sortAimed_sorted : ∀ (l : List AimedTarget), l.Pairwise (fun a b => a.order ≠ b.order) →
    (sortAimed l).Pairwise (fun a b => isStrictlyBetterAimedTarget a b = true) := by
  intro l
  induction l with
  | nil => intro _; simp [sortAimed]
  | cons x xs ih =>
      intro hp
      rw [List.pairwise_cons] at hp
      exact insAimed_sorted x _ (ih hp.2) (fun y hy => hp.1 y ((mem_sortAimed y xs).mp hy))

theorem aimed_better_ppm_ge (a b : AimedTarget) (h : isStrictlyBetterAimedTarget a b = true) :
    clampPpm b.ppm ≤ clampPpm a.ppm := by
  rw [aimed_better_spec] at h
  omega

/-! ### Aimed-target ranking theorems -/

theorem mem_rankAimedTargets (ts : List AimedTarget) (r : RankedAimed) (hr : r ∈ rankAimedTargets ts) :
    ∃ h ∈ sortAimed ts, ∃ t ∈ ts, r = classifyRanked (clampPpm h.ppm) t := by
  unfold rankAimedTargets at hr
  split at hr
  · simp at hr
  · rename_i h rest hs
    simp only [List.mem_map] at hr
    obtain ⟨t, ht, rfl⟩ := hr
    refine ⟨h, by rw [hs]; exact List.mem_cons_self .., t, ?_, rfl⟩
    rw [← hs] at ht
    exact (mem_sortAimed t ts).mp ht

/-- **Theorem (`rank_gold_only_for_global_best`)**: in the full ranked aimed-target list, a Gold `★`
pill is shown ONLY on a target whose move is the global #1 (so a 2% blunder can never be Gold). -/
theorem rank_gold_only_for_global_best (ts : List AimedTarget) (r : RankedAimed)
    (hr : r ∈ rankAimedTargets ts) (hg : r.badge.isTop = true) :
    ∃ t ∈ ts, t.order = r.order ∧ t.isGlobalBest = true := by
  obtain ⟨_, _, t, ht, rfl⟩ := mem_rankAimedTargets ts r hr
  refine ⟨t, ht, rfl, ?_⟩
  exact (gold_iff_global_best _ _ _).mp hg

/-- **Theorem (`rank_head_shown_with_max_prob`)**: whenever at least one living target exists, the head of
the ranking is SHOWN (never silently hidden, even at `⚠ 0%`) and carries the maximal joint probability
of all targets. -/
theorem rank_head_shown_with_max_prob (ts : List AimedTarget) (hd : ts.Pairwise (fun a b => a.order ≠ b.order))
    (r : RankedAimed) (rest : List RankedAimed) (h : rankAimedTargets ts = r :: rest) :
    r.badge.showBadge = true ∧ ∀ t ∈ ts, clampPpm t.ppm ≤ r.ppm := by
  have hs := sortAimed_sorted ts hd
  unfold rankAimedTargets at h
  split at h
  · simp at h
  · rename_i top tl hst
    simp only [List.map_cons, List.cons.injEq] at h
    obtain ⟨rfl, -⟩ := h
    refine ⟨?_, ?_⟩
    · simp only [classifyRanked, decide_true]
      exact best_target_for_card_always_shown _ _
    · intro t ht
      have hmem := (mem_sortAimed t ts).mpr ht
      rw [hst] at hmem hs
      rw [List.pairwise_cons] at hs
      rcases List.mem_cons.mp hmem with rfl | hmem
      · exact Nat.le_refl _
      · exact aimed_better_ppm_ge _ _ (hs.1 t hmem)

end BotTheSpireSpec.MoveBadges
