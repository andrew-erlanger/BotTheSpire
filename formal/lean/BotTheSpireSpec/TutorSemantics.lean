/-!
# TutorSemantics — Formal Specification of `TutorSemanticsPolicy.cs` & `TutorSurfaceRegistry.cs`

Encodes the 5 core Live Tutor semantic invariants as pure, standalone Lean 4 core specifications
(no external libraries, complete constructive proofs, standard kernel axioms only):

1. **Conditional Enemy-Target Normalization (`#106` — `TargetProbSpec`)**
   Hamilton (largest-remainder) apportionment onto `100%` with deterministic lower-index
   tie-breaking (and uniform Hamilton split when all weights are `0`), plus unique gold
   target selection (`argmax` by raw weight, tie-breaking by lowest index).
   Proves exact length, exact sum `= 100`, bound `≤ 100`, unique non-empty gold target,
   and that the gold target achieves both the maximum weight and maximum rounded percent.

2. **Exhaustive Decision Surface Registry & Multi-Pick Non-Blank Tutor (`#107`, `#108`, `#109`)**
   Exhaustive 12-constructor `DecisionSurface` inductive, fail-loud `SurfaceLookupResult`
   (`Handled` vs `UnhandledGap`), and multi-pick transition model proving that:
   - multi-pick surfaces remain active with `≥ 1` suggestion after each pick while picks remain, and
   - enabled handled surfaces with remaining picks and legal actions are never blank.

3. **Unified Mulligan Surface Coverage (`#105` — `MulliganSurfaceSpec`)**
   10-constructor `MulliganActionKind` (explicitly including `RestSiteMendAlly`) proving exact
   interception across every kind whenever enabled, not bypassed, and `regretBps ≥ thresholdBps`,
   and exact allowance otherwise.

4. **1-Based Display Act Number (`#110` — `DisplayActSpec`)**
   `displayActNumber i = i + 1`, proving `≥ 1`, concrete Act 1–4 mappings (incl. Tez Act 2),
   and injectivity.

5. **HUD Top-Bar Safe-Zone Clamping (`#104` — `HudSafeZoneSpec`)**
   Integer pixel clamping `clampControlDeckPos` proving zero overlap with the STS2 top HUD bar
   `[0, topBarBottomY]` and full containment inside the safe viewport region whenever the deck fits.
-/

namespace BotTheSpireSpec.TutorSemantics

/-! ## 1. Conditional Enemy-Target Normalization (`#106` — `TargetProbSpec`) -/

/-- Strict comparison for Hamilton largest-remainder bumping:
    higher remainder wins; ties break by lower target index. -/
def beatsRemainder (rems : List Nat) (a b : Nat) : Bool :=
  let ra := rems.getD a 0
  let rb := rems.getD b 0
  decide (ra > rb) || (decide (ra = rb) && decide (a < b))

/-- Number of indices in `0 .. rems.length - 1` that strictly beat `i` under `(rem DESC, idx ASC)`.
    Equals `i`'s 0-based rank in the sorted remainder order. -/
def remainderRank (rems : List Nat) (i : Nat) : Nat :=
  ((List.range rems.length).filter (fun j => beatsRemainder rems j i)).length

/-- Whether index `i` receives a `+1` Hamilton remainder bump when distributing `deficit` points. -/
def isHamiltonBumped (rems : List Nat) (deficit i : Nat) : Bool :=
  decide (remainderRank rems i < deficit)

/-- Effective positive-sum weights for Hamilton apportionment: if all weights are `0`,
    fall back to uniform `1`s so degenerate zero-weight inputs still sum cleanly to `100`. -/
def effectiveTargetWeights (ws : List Nat) : List Nat :=
  if ws.sum = 0 then List.replicate ws.length 1 else ws

/-- Pure deterministic Hamilton (largest-remainder) apportionment of non-negative integer weights
    onto `100%`, tie-breaking equal remainders by lower index. Returns `[]` iff `ws = []`. -/
def normalizeTargetPercents (ws : List Nat) : List Nat :=
  if ws.isEmpty then []
  else
    let eff := effectiveTargetWeights ws
    let total := eff.sum
    let rems := eff.map (fun w => (w * 100) % total)
    let baseSum := (eff.map (fun w => (w * 100) / total)).sum
    let deficit := 100 - baseSum
    (List.range eff.length).map (fun i =>
      (eff.getD i 0 * 100) / total + if isHamiltonBumped rems deficit i then 1 else 0)

private def argmaxIdxAux (rest : List Nat) (curIdx bestIdx bestVal : Nat) : Nat :=
  match rest with
  | [] => bestIdx
  | w :: ws =>
      if w > bestVal then argmaxIdxAux ws (curIdx + 1) curIdx w
      else argmaxIdxAux ws (curIdx + 1) bestIdx bestVal

/-- Lowest-index `argmax` over a list of `Nat` weights (`none` iff empty). -/
def argmaxWeightIndex : List Nat → Option Nat
  | [] => none
  | w :: ws => some (argmaxIdxAux ws 1 0 w)

/-- Unique winning gold target index: `argmax` by raw weight, tie-breaking by lowest index,
    or `none` iff `weights = []`. -/
def selectGoldTargetIndex (_percents : List Nat) (weights : List Nat) : Option Nat :=
  argmaxWeightIndex weights

/-! ### Helper lemmas for Hamilton apportionment -/

private theorem beatsRemainder_irrefl (rems : List Nat) (i : Nat) :
    beatsRemainder rems i i = false := by
  simp [beatsRemainder]

private theorem beatsRemainder_trans (rems : List Nat) {a b c : Nat}
    (hab : beatsRemainder rems a b = true)
    (hbc : beatsRemainder rems b c = true) :
    beatsRemainder rems a c = true := by
  simp only [beatsRemainder, Bool.or_eq_true, Bool.and_eq_true, decide_eq_true_eq] at hab hbc ⊢
  omega

private theorem beatsRemainder_total (rems : List Nat) {a b : Nat} (hne : a ≠ b) :
    beatsRemainder rems a b = true ∨ beatsRemainder rems b a = true := by
  simp only [beatsRemainder, Bool.or_eq_true, Bool.and_eq_true, decide_eq_true_eq]
  omega

private theorem filter_length_le_of_imp {α : Type} (xs : List α) (p q : α → Bool)
    (himp : ∀ x ∈ xs, p x = true → q x = true) :
    (xs.filter p).length ≤ (xs.filter q).length := by
  induction xs with
  | nil => simp
  | cons x xs ih =>
      have ih' := ih (fun y hy => himp y (List.mem_cons_of_mem x hy))
      simp only [List.filter_cons]
      cases hp : p x with
      | false =>
          cases hq : q x <;> simp <;> omega
      | true =>
          have hq : q x = true := himp x (List.mem_cons_self ..) hp
          simp [hq]
          omega

private theorem filter_length_lt_of_imp_witness {α : Type} (xs : List α) (p q : α → Bool)
    (w : α) (hw : w ∈ xs) (hpw : p w = false) (hqw : q w = true)
    (himp : ∀ x ∈ xs, p x = true → q x = true) :
    (xs.filter p).length < (xs.filter q).length := by
  induction xs with
  | nil => cases hw
  | cons x xs ih =>
      simp only [List.filter_cons]
      cases List.mem_cons.mp hw with
      | inl heq =>
          subst heq
          have hle := filter_length_le_of_imp xs p q (fun y hy => himp y (List.mem_cons_of_mem w hy))
          simp [hpw, hqw]
          omega
      | inr hmem =>
          have hlt := ih hmem (fun y hy => himp y (List.mem_cons_of_mem x hy))
          cases hp : p x with
          | false =>
              cases hq : q x <;> simp <;> omega
          | true =>
              have hq : q x = true := himp x (List.mem_cons_self ..) hp
              simp [hq]
              omega

private theorem remainderRank_lt_of_beats (rems : List Nat) {a b : Nat}
    (ha : a < rems.length) (hab : beatsRemainder rems a b = true) :
    remainderRank rems a < remainderRank rems b := by
  unfold remainderRank
  refine filter_length_lt_of_imp_witness (List.range rems.length)
    (fun j => beatsRemainder rems j a) (fun j => beatsRemainder rems j b)
    a (List.mem_range.mpr ha) (beatsRemainder_irrefl rems a) hab ?_
  intro j _ hj
  exact beatsRemainder_trans rems hj hab

private theorem remainderRank_le_of_not_beats (rems : List Nat) {a b : Nat}
    (hab : a = b ∨ beatsRemainder rems a b = true) :
    remainderRank rems a ≤ remainderRank rems b := by
  cases hab with
  | inl heq => subst heq; exact Nat.le_refl _
  | inr hbt =>
      unfold remainderRank
      refine filter_length_le_of_imp (List.range rems.length)
        (fun j => beatsRemainder rems j a) (fun j => beatsRemainder rems j b) ?_
      intro j _ hj
      exact beatsRemainder_trans rems hj hbt

private theorem remainderRank_lt_len (rems : List Nat) {i : Nat} (hi : i < rems.length) :
    remainderRank rems i < rems.length := by
  unfold remainderRank
  have hlt := filter_length_lt_of_imp_witness (List.range rems.length)
    (fun j => beatsRemainder rems j i) (fun _ => true)
    i (List.mem_range.mpr hi) (beatsRemainder_irrefl rems i) rfl (fun _ _ _ => rfl)
  have hself : (List.range rems.length).filter (fun _ => true) = List.range rems.length :=
    List.filter_eq_self.mpr (fun _ _ => rfl)
  rw [hself, List.length_range] at hlt
  exact hlt

private theorem remainderRank_inj (rems : List Nat) {a b : Nat}
    (ha : a < rems.length) (hb : b < rems.length)
    (heq : remainderRank rems a = remainderRank rems b) : a = b := by
  by_cases h : a = b
  · exact h
  · exfalso
    cases beatsRemainder_total rems h with
    | inl hab =>
        have := remainderRank_lt_of_beats rems ha hab
        omega
    | inr hba =>
        have := remainderRank_lt_of_beats rems hb hba
        omega

private theorem nodup_map_of_injOn {α β : Type} (xs : List α) (f : α → β)
    (hnd : xs.Nodup) (hinj : ∀ a ∈ xs, ∀ b ∈ xs, f a = f b → a = b) :
    (xs.map f).Nodup := by
  induction xs with
  | nil => simp
  | cons x xs ih =>
      simp only [List.nodup_cons] at hnd
      simp only [List.map_cons, List.nodup_cons]
      refine ⟨?_, ?_⟩
      · intro hmem
        rcases List.mem_map.mp hmem with ⟨y, hy, hfy⟩
        have heq := hinj y (List.mem_cons_of_mem x hy) x (List.mem_cons_self ..) hfy
        exact hnd.1 (heq ▸ hy)
      · exact ih hnd.2 (fun a ha b hb =>
          hinj a (List.mem_cons_of_mem x ha) b (List.mem_cons_of_mem x hb))

private theorem ne_of_mem_erase_nodup {α : Type} [DecidableEq α] {xs : List α} {x y : α}
    (hnd : xs.Nodup) (hx : x ∈ xs.erase y) : x ≠ y := by
  induction xs with
  | nil => simp at hx
  | cons a as ih =>
      simp only [List.nodup_cons] at hnd
      simp only [List.erase_cons] at hx
      by_cases hay : a = y
      · subst hay
        simp at hx
        exact fun h => hnd.1 (h ▸ hx)
      · have hbe : (a == y) = false := by simp [hay]
        rw [hbe] at hx
        cases List.mem_cons.mp hx with
        | inl h => exact h ▸ hay
        | inr hm => exact ih hnd.2 hm

private theorem subset_eq_of_nodup_length_ge {α : Type} [DecidableEq α]
    (xs ys : List α) (hnd : xs.Nodup)
    (hsub : ∀ x ∈ xs, x ∈ ys) (hlen : ys.length ≤ xs.length) :
    ∀ y ∈ ys, y ∈ xs := by
  induction ys generalizing xs with
  | nil => intro y hy; cases hy
  | cons y ys ih =>
      intro z hz
      by_cases hyx : y ∈ xs
      · cases List.mem_cons.mp hz with
        | inl heq => exact heq ▸ hyx
        | inr hmem =>
            have hnd' : (xs.erase y).Nodup := hnd.erase y
            have hsub' : ∀ x ∈ xs.erase y, x ∈ ys := by
              intro x hx
              have hne : x ≠ y := ne_of_mem_erase_nodup hnd hx
              have hxm : x ∈ xs := List.mem_of_mem_erase hx
              cases List.mem_cons.mp (hsub x hxm) with
              | inl heq => exact absurd heq hne
              | inr hm => exact hm
            have hlen' : ys.length ≤ (xs.erase y).length := by
              rw [List.length_erase_of_mem hyx]
              simp only [List.length_cons] at hlen
              omega
            exact List.mem_of_mem_erase (ih (xs.erase y) hnd' hsub' hlen' z hmem)
      · have hsub' : ∀ x ∈ xs, x ∈ ys := by
          intro x hx
          cases List.mem_cons.mp (hsub x hx) with
          | inl heq => exact absurd (heq ▸ hx) hyx
          | inr hm => exact hm
        exfalso
        exact False.elim (by
          have : ∀ (as bs : List α), as.Nodup → (∀ a ∈ as, a ∈ bs) → as.length ≤ bs.length := by
            intro as
            induction as with
            | nil => intros; simp
            | cons a as iha =>
                intro bs hnda hsuba
                simp only [List.nodup_cons] at hnda
                have hmem : a ∈ bs := hsuba a (List.mem_cons_self ..)
                have hsubas : ∀ x ∈ as, x ∈ bs.erase a := by
                  intro x hx
                  have hne : x ≠ a := fun h => hnda.1 (h ▸ hx)
                  exact (List.mem_erase_of_ne hne).mpr (hsuba x (List.mem_cons_of_mem a hx))
                have hleas := iha (bs.erase a) hnda.2 hsubas
                rw [List.length_erase_of_mem hmem] at hleas
                have hpos : 0 < bs.length := List.length_pos_of_mem hmem
                simp only [List.length_cons]
                omega
          have hle := this xs ys hnd hsub'
          simp only [List.length_cons] at hlen
          omega)

private theorem filter_length_eq_of_nodup_iff {α : Type} [DecidableEq α]
    (xs ys : List α) (p : α → Bool) (hndx : xs.Nodup) (hndy : ys.Nodup)
    (hiff : ∀ a, a ∈ xs ↔ a ∈ ys) :
    (xs.filter p).length = (ys.filter p).length := by
  have hle : ∀ (as bs : List α), as.Nodup → (∀ a ∈ as, a ∈ bs) → as.length ≤ bs.length := by
    intro as
    induction as with
    | nil => intros; simp
    | cons a as iha =>
        intro bs hnda hsuba
        simp only [List.nodup_cons] at hnda
        have hmem : a ∈ bs := hsuba a (List.mem_cons_self ..)
        have hsubas : ∀ x ∈ as, x ∈ bs.erase a := by
          intro x hx
          have hne : x ≠ a := fun h => hnda.1 (h ▸ hx)
          exact (List.mem_erase_of_ne hne).mpr (hsuba x (List.mem_cons_of_mem a hx))
        have hleas := iha (bs.erase a) hnda.2 hsubas
        rw [List.length_erase_of_mem hmem] at hleas
        have hpos : 0 < bs.length := List.length_pos_of_mem hmem
        simp only [List.length_cons]
        omega
  have h1 := hle (xs.filter p) (ys.filter p) (hndx.filter p) (by
    intro a ha
    rw [List.mem_filter] at ha ⊢
    exact ⟨(hiff a).mp ha.1, ha.2⟩)
  have h2 := hle (ys.filter p) (xs.filter p) (hndy.filter p) (by
    intro a ha
    rw [List.mem_filter] at ha ⊢
    exact ⟨(hiff a).mpr ha.1, ha.2⟩)
  omega

private theorem range_filter_lt_length (n k : Nat) (hk : k ≤ n) :
    ((List.range n).filter (fun x => decide (x < k))).length = k := by
  induction n generalizing k with
  | zero =>
      have : k = 0 := by omega
      subst this; simp
  | succ n ih =>
      rw [List.range_succ, List.filter_append, List.length_append]
      by_cases hkn : k ≤ n
      · have hnot : ¬ (n < k) := by omega
        simp [ih k hkn, hnot]
      · have hkeq : k = n + 1 := by omega
        subst hkeq
        have hall : (List.range n).filter (fun x => decide (x < n + 1)) = List.range n := by
          rw [List.filter_eq_self]
          intro x hx
          have := List.mem_range.mp hx
          simp; omega
        simp [hall]

private theorem count_hamilton_bumped_eq (rems : List Nat) (deficit : Nat)
    (hdef : deficit ≤ rems.length) :
    ((List.range rems.length).map (fun i => if isHamiltonBumped rems deficit i then 1 else 0)).sum
      = deficit := by
  have hsum_eq_filter :
      ∀ (xs : List Nat) (p : Nat → Bool),
        (xs.map (fun i => if p i then 1 else 0)).sum = (xs.filter p).length := by
    intro xs p
    induction xs with
    | nil => simp
    | cons x xs ih =>
        simp only [List.map_cons, List.sum_cons, List.filter_cons]
        cases hp : p x <;> simp [ih] <;> omega
  rw [hsum_eq_filter]
  let n := rems.length
  let mapped := (List.range n).map (remainderRank rems)
  have hfilt_map :
      ((List.range n).filter (isHamiltonBumped rems deficit)).length =
      (mapped.filter (fun x => decide (x < deficit))).length := by
    change ((List.range n).filter (isHamiltonBumped rems deficit)).length =
      (((List.range n).map (remainderRank rems)).filter (fun x => decide (x < deficit))).length
    rw [List.filter_map, List.length_map]
    rfl
  rw [hfilt_map]
  have hnd_mapped : mapped.Nodup :=
    nodup_map_of_injOn (List.range n) (remainderRank rems) List.nodup_range (fun a ha b hb heq =>
      remainderRank_inj rems (List.mem_range.mp ha) (List.mem_range.mp hb) heq)
  have hsub : ∀ x ∈ mapped, x ∈ List.range n := by
    intro x hx
    rcases List.mem_map.mp hx with ⟨i, hi, rfl⟩
    exact List.mem_range.mpr (remainderRank_lt_len rems (List.mem_range.mp hi))
  have hlen_eq : (List.range n).length ≤ mapped.length := by
    simp [mapped]
  have hrev : ∀ y ∈ List.range n, y ∈ mapped :=
    subset_eq_of_nodup_length_ge mapped (List.range n) hnd_mapped hsub hlen_eq
  have heq := filter_length_eq_of_nodup_iff mapped (List.range n)
    (fun x => decide (x < deficit)) hnd_mapped List.nodup_range
    (fun a => ⟨hsub a, hrev a⟩)
  rw [heq]
  exact range_filter_lt_length n deficit hdef

private theorem sum_map_add (xs : List Nat) (f g : Nat → Nat) :
    (xs.map (fun x => f x + g x)).sum = (xs.map f).sum + (xs.map g).sum := by
  induction xs with
  | nil => simp
  | cons x xs ih =>
      simp only [List.map_cons, List.sum_cons, ih]
      omega

private theorem map_range_getD_eq (xs : List Nat) (f : Nat → Nat) :
    (List.range xs.length).map (fun i => f (xs.getD i 0)) = xs.map f := by
  induction xs with
  | nil => simp
  | cons x xs ih =>
      simp only [List.length_cons, List.map_cons, List.range_succ_eq_map, List.map_map]
      simp only [List.getD_cons_zero]
      rw [← ih]
      congr 1

private theorem sum_map_div_add_mod (xs : List Nat) (t : Nat) :
    (xs.map (fun w => (w * 100) / t)).sum * t + (xs.map (fun w => (w * 100) % t)).sum
      = xs.sum * 100 := by
  induction xs with
  | nil => simp
  | cons x xs ih =>
      simp only [List.map_cons, List.sum_cons]
      have hdm : t * ((x * 100) / t) + (x * 100) % t = x * 100 := Nat.div_add_mod (x * 100) t
      have hmul : ((x * 100) / t) * t = t * ((x * 100) / t) := Nat.mul_comm _ _
      have hdist1 : ((x * 100) / t + (xs.map (fun w => (w * 100) / t)).sum) * t
          = ((x * 100) / t) * t + (xs.map (fun w => (w * 100) / t)).sum * t :=
        Nat.add_mul _ _ _
      have hdist2 : (x + xs.sum) * 100 = x * 100 + xs.sum * 100 := Nat.add_mul _ _ _
      omega

private theorem sum_map_mod_lt (xs : List Nat) (t : Nat) (hxs : xs ≠ []) (ht : 0 < t) :
    (xs.map (fun w => (w * 100) % t)).sum < xs.length * t := by
  induction xs with
  | nil => exact absurd rfl hxs
  | cons x xs ih =>
      simp only [List.map_cons, List.sum_cons, List.length_cons]
      have hxm : (x * 100) % t < t := Nat.mod_lt (x * 100) ht
      cases xs with
      | nil => simp; exact hxm
      | cons y ys =>
          have ih' := ih (by simp)
          have hdist : ((y :: ys).length + 1) * t = (y :: ys).length * t + t := by
            rw [Nat.add_mul, Nat.one_mul]
          omega

private theorem sum_replicate_one (n : Nat) : (List.replicate n 1).sum = n := by
  induction n with
  | zero => simp
  | succ n ih =>
      rw [List.replicate_succ, List.sum_cons, ih]
      omega

private theorem effectiveTargetWeights_length (ws : List Nat) :
    (effectiveTargetWeights ws).length = ws.length := by
  unfold effectiveTargetWeights
  split <;> simp

private theorem effectiveTargetWeights_sum_pos (ws : List Nat) (hws : ws ≠ []) :
    0 < (effectiveTargetWeights ws).sum := by
  unfold effectiveTargetWeights
  split
  · rw [sum_replicate_one]
    exact List.length_pos_iff.mpr hws
  · rename_i hne
    omega

private theorem mem_le_sum (xs : List Nat) {x : Nat} (hx : x ∈ xs) : x ≤ xs.sum := by
  induction xs with
  | nil => cases hx
  | cons a as ih =>
      simp only [List.sum_cons]
      cases List.mem_cons.mp hx with
      | inl heq => subst heq; omega
      | inr hmem => have := ih hmem; omega

/-! ### Spec 1 Theorems -/

/-- **Theorem (`normalizeTargetPercents_length`)**: Output length always matches input length. -/
theorem normalizeTargetPercents_length (ws : List Nat) :
    (normalizeTargetPercents ws).length = ws.length := by
  unfold normalizeTargetPercents
  split
  · rename_i hemp
    have : ws = [] := List.isEmpty_iff.mp hemp
    subst this; simp
  · simp [effectiveTargetWeights_length]

/-- **Theorem (`normalizeTargetPercents_sum_100`)**: For any non-empty target list (including
    all-zero weights), Hamilton-normalized target percentages sum to **exactly `100`**. -/
theorem normalizeTargetPercents_sum_100 (ws : List Nat) (hws : ws ≠ []) :
    (normalizeTargetPercents ws).sum = 100 := by
  have hne : ws.isEmpty = false := by
    cases ws with
    | nil => exact absurd rfl hws
    | cons _ _ => rfl
  unfold normalizeTargetPercents
  rw [hne]
  simp only [Bool.false_eq_true, ↓reduceIte]
  let eff := effectiveTargetWeights ws
  let total := eff.sum
  let rems := eff.map (fun w => (w * 100) % total)
  let baseSum := (eff.map (fun w => (w * 100) / total)).sum
  let deficit := 100 - baseSum
  have heff_ne : eff ≠ [] := by
    intro hemp
    have := congrArg List.length hemp
    rw [effectiveTargetWeights_length] at this
    simp at this
    exact hws this
  have htotal_pos : 0 < total := effectiveTargetWeights_sum_pos ws hws
  have hident : baseSum * total + rems.sum = total * 100 :=
    sum_map_div_add_mod eff total
  have hbase_le_100 : baseSum ≤ 100 := by
    by_cases hle : baseSum ≤ 100
    · exact hle
    · have : 101 ≤ baseSum := by omega
      have hmul : 101 * total ≤ baseSum * total := Nat.mul_le_mul_right total this
      omega
  have hrem_lt : rems.sum < eff.length * total :=
    sum_map_mod_lt eff total heff_ne htotal_pos
  have hdef_mul : deficit * total = rems.sum := by
    have : deficit * total + baseSum * total = 100 * total := by
      rw [← Nat.add_mul]
      have : deficit + baseSum = 100 := by omega
      rw [this]
    have hcomm : 100 * total = total * 100 := Nat.mul_comm _ _
    omega
  have hdef_le_len : deficit ≤ rems.length := by
    have hrems_len : rems.length = eff.length := by simp [rems]
    rw [hrems_len]
    by_cases hle : deficit ≤ eff.length
    · exact hle
    · have hle' : eff.length * total ≤ deficit * total :=
        Nat.mul_le_mul_right total (by omega)
      omega
  rw [sum_map_add]
  have hbase_eq :
      ((List.range eff.length).map (fun i => (eff.getD i 0 * 100) / total)).sum = baseSum := by
    rw [map_range_getD_eq eff (fun w => (w * 100) / total)]
  have hbump_eq :
      ((List.range eff.length).map (fun i => if isHamiltonBumped rems deficit i then 1 else 0)).sum
        = deficit := by
    have hrems_len : rems.length = eff.length := by simp [rems]
    rw [← hrems_len]
    exact count_hamilton_bumped_eq rems deficit hdef_le_len
  rw [hbase_eq, hbump_eq]
  omega

/-- **Theorem (`normalizeTargetPercents_bounded`)**: Every normalized target percentage is `≤ 100`. -/
theorem normalizeTargetPercents_bounded (ws : List Nat) (p : Nat)
    (hp : p ∈ normalizeTargetPercents ws) : p ≤ 100 := by
  cases ws with
  | nil => simp [normalizeTargetPercents] at hp
  | cons w rest =>
      have hle := mem_le_sum (normalizeTargetPercents (w :: rest)) hp
      have hsum := normalizeTargetPercents_sum_100 (w :: rest) (by simp)
      omega

/-! ### Argmax & Gold Target Theorems -/

private theorem argmaxIdxAux_spec (orig : List Nat) (rest : List Nat)
    (curIdx bestIdx bestVal : Nat)
    (hcur : curIdx + rest.length = orig.length)
    (hbest_lt : bestIdx < curIdx)
    (hbest_eq : orig.getD bestIdx 0 = bestVal)
    (hsuf : ∀ k, k < rest.length → orig.getD (curIdx + k) 0 = rest.getD k 0)
    (hprev_ge : ∀ j, j < curIdx → orig.getD j 0 ≤ bestVal)
    (hprev_lt : ∀ j, j < bestIdx → orig.getD j 0 < bestVal) :
    let idx := argmaxIdxAux rest curIdx bestIdx bestVal
    idx < orig.length ∧
    (∀ j, j < orig.length → orig.getD j 0 ≤ orig.getD idx 0) ∧
    (∀ j, j < idx → orig.getD j 0 < orig.getD idx 0) := by
  induction rest generalizing curIdx bestIdx bestVal with
  | nil =>
      simp only [argmaxIdxAux, List.length_nil, Nat.add_zero] at hcur ⊢
      refine ⟨by omega, ?_, ?_⟩
      · intro j hj
        rw [hbest_eq]
        exact hprev_ge j (by omega)
      · intro j hj
        rw [hbest_eq]
        exact hprev_lt j hj
  | cons w ws ih =>
      simp only [argmaxIdxAux]
      have hcur' : (curIdx + 1) + ws.length = orig.length := by
        simp only [List.length_cons] at hcur; omega
      have hcur_eq : orig.getD curIdx 0 = w := by
        have := hsuf 0 (by simp)
        simpa using this
      have hsuf' : ∀ k, k < ws.length → orig.getD ((curIdx + 1) + k) 0 = ws.getD k 0 := by
        intro k hk
        have := hsuf (k + 1) (by simp; omega)
        have hidx : curIdx + (k + 1) = (curIdx + 1) + k := by omega
        rw [hidx] at this
        simpa using this
      split
      · rename_i hgt
        exact ih (curIdx + 1) curIdx w hcur' (by omega) hcur_eq hsuf'
          (fun j hj => by
            by_cases hjc : j < curIdx
            · have := hprev_ge j hjc; omega
            · have : j = curIdx := by omega
              subst this; omega)
          (fun j hj => by
            have := hprev_ge j hj; omega)
      · rename_i hnot
        exact ih (curIdx + 1) bestIdx bestVal hcur' (by omega) hbest_eq hsuf'
          (fun j hj => by
            by_cases hjc : j < curIdx
            · exact hprev_ge j hjc
            · have : j = curIdx := by omega
              subst this; omega)
          hprev_lt

private theorem argmaxWeightIndex_spec (ws : List Nat) (hws : ws ≠ []) :
    ∃ idx,
      selectGoldTargetIndex (normalizeTargetPercents ws) ws = some idx ∧
      idx < ws.length ∧
      (∀ j, j < ws.length → ws.getD j 0 ≤ ws.getD idx 0) ∧
      (∀ j, j < idx → ws.getD j 0 < ws.getD idx 0) := by
  cases ws with
  | nil => exact absurd rfl hws
  | cons w rest =>
      refine ⟨argmaxIdxAux rest 1 0 w, rfl, ?_⟩
      exact argmaxIdxAux_spec (w :: rest) rest 1 0 w
        (by simp; omega)
        (by omega)
        (by simp)
        (fun k _ => by
          have : 1 + k = k + 1 := by omega
          rw [this]; simp)
        (fun j hj => by
          have : j = 0 := by omega
          subst this; simp)
        (fun j hj => by omega)

/-- **Theorem (`selectGoldTarget_unique_when_nonempty`)**: Whenever `ws ≠ []`, there is a unique
    in-bounds gold target index. -/
theorem selectGoldTarget_unique_when_nonempty (ws : List Nat) (hws : ws ≠ []) :
    ∃ idx,
      idx < ws.length ∧
      selectGoldTargetIndex (normalizeTargetPercents ws) ws = some idx ∧
      ∀ idx', selectGoldTargetIndex (normalizeTargetPercents ws) ws = some idx' → idx' = idx := by
  rcases argmaxWeightIndex_spec ws hws with ⟨idx, heq, hlt, _, _⟩
  exact ⟨idx, hlt, heq, fun idx' h' => by rw [heq] at h'; exact Option.some.inj h'.symm⟩

private theorem getD_replicate_one (n j : Nat) (hj : j < n) :
    (List.replicate n 1).getD j 0 = 1 := by
  induction n generalizing j with
  | zero => omega
  | succ n ih =>
      rw [List.replicate_succ]
      cases j with
      | zero => simp
      | succ j =>
          simp only [List.getD_cons_succ]
          exact ih j (by omega)

/-- **Theorem (`selectGoldTarget_achieves_max`)**: The chosen gold target index achieves BOTH
    the maximum raw weight AND the maximum Hamilton-normalized rounded percentage! -/
theorem selectGoldTarget_achieves_max (ws : List Nat) (hws : ws ≠ []) :
    ∃ idx,
      selectGoldTargetIndex (normalizeTargetPercents ws) ws = some idx ∧
      idx < ws.length ∧
      (∀ j, j < ws.length → ws.getD j 0 ≤ ws.getD idx 0) ∧
      (∀ j, j < ws.length →
        (normalizeTargetPercents ws).getD j 0 ≤ (normalizeTargetPercents ws).getD idx 0) := by
  rcases argmaxWeightIndex_spec ws hws with ⟨idx, hsel, hidx_lt, hmax_w, hstrict_w⟩
  refine ⟨idx, hsel, hidx_lt, hmax_w, ?_⟩
  intro j hj_lt
  have hne : ws.isEmpty = false := by
    cases ws with
    | nil => exact absurd rfl hws
    | cons _ _ => rfl
  unfold normalizeTargetPercents
  rw [hne]
  simp only [Bool.false_eq_true, ↓reduceIte]
  let eff := effectiveTargetWeights ws
  let total := eff.sum
  let rems := eff.map (fun w => (w * 100) % total)
  let baseSum := (eff.map (fun w => (w * 100) / total)).sum
  let deficit := 100 - baseSum
  have heff_len : eff.length = ws.length := effectiveTargetWeights_length ws
  have hrems_len : rems.length = eff.length := by simp [rems]
  have hidx_eff : idx < eff.length := by omega
  have hj_eff : j < eff.length := by omega
  have hget_map_range : ∀ k, k < eff.length →
      ((List.range eff.length).map (fun i =>
        (eff.getD i 0 * 100) / total + if isHamiltonBumped rems deficit i then 1 else 0)).getD k 0
      = (eff.getD k 0 * 100) / total + if isHamiltonBumped rems deficit k then 1 else 0 := by
    intro k hk
    rw [List.getD_eq_getElem?_getD, List.getElem?_map, List.getElem?_range hk]
    simp
  rw [hget_map_range j hj_eff, hget_map_range idx hidx_eff]
  have heff_ge : eff.getD j 0 ≤ eff.getD idx 0 := by
    dsimp only [eff]
    unfold effectiveTargetWeights
    split
    · rw [getD_replicate_one ws.length j hj_lt, getD_replicate_one ws.length idx hidx_lt]
      exact Nat.le_refl 1
    · exact hmax_w j hj_lt
  have heff_eq_le : eff.getD j 0 = eff.getD idx 0 → idx ≤ j := by
    intro heq
    dsimp only [eff] at heq
    unfold effectiveTargetWeights at heq
    split at heq
    · rename_i hsum0
      -- When all weights are 0, strict tie-breaking forces idx = 0.
      cases Nat.eq_zero_or_pos idx with
      | inl h0 => omega
      | inr hpos =>
          have h0_lt := hstrict_w 0 hpos
          have h0_eq : ws.getD 0 0 = 0 := by
            cases ws with
            | nil => exact absurd rfl hws
            | cons w rest =>
                simp only [List.sum_cons] at hsum0
                simp; omega
          have hidx_eq : ws.getD idx 0 = 0 := by
            have hmem : ws.getD idx 0 ∈ ws := by
              rw [List.getD_eq_getElem?_getD, List.getElem?_eq_getElem hidx_lt]
              exact List.getElem_mem hidx_lt
            have := mem_le_sum ws hmem
            omega
          omega
    · by_cases hle : idx ≤ j
      · exact hle
      · have := hstrict_w j (by omega)
        omega
  have hmul_le : eff.getD j 0 * 100 ≤ eff.getD idx 0 * 100 :=
    Nat.mul_le_mul_right 100 heff_ge
  have hbase_le : (eff.getD j 0 * 100) / total ≤ (eff.getD idx 0 * 100) / total :=
    Nat.div_le_div_right hmul_le
  by_cases hbase_eq : (eff.getD j 0 * 100) / total = (eff.getD idx 0 * 100) / total
  · have htotal_pos : 0 < total := effectiveTargetWeights_sum_pos ws hws
    have hrem_get : ∀ k, k < eff.length → rems.getD k 0 = (eff.getD k 0 * 100) % total := by
      intro k hk
      rw [List.getD_eq_getElem?_getD, List.getElem?_map, List.getElem?_eq_getElem hk]
      simp [List.getD_eq_getElem?_getD, List.getElem?_eq_getElem hk]
    have hdj := Nat.div_add_mod (eff.getD j 0 * 100) total
    have hdi := Nat.div_add_mod (eff.getD idx 0 * 100) total
    have hrem_le : rems.getD j 0 ≤ rems.getD idx 0 := by
      rw [hrem_get j hj_eff, hrem_get idx hidx_eff]
      rw [hbase_eq] at hdj
      omega
    have hrank_le : remainderRank rems idx ≤ remainderRank rems j := by
      apply remainderRank_le_of_not_beats
      by_cases heq_idx : idx = j
      · exact Or.inl heq_idx
      · right
        simp only [beatsRemainder, Bool.or_eq_true, Bool.and_eq_true, decide_eq_true_eq]
        by_cases hrem_eq : rems.getD idx 0 = rems.getD j 0
        · right
          have hrem_eq' : (eff.getD j 0 * 100) % total = (eff.getD idx 0 * 100) % total := by
            rw [← hrem_get j hj_eff, ← hrem_get idx hidx_eff]; exact hrem_eq.symm
          have heff_eq : eff.getD j 0 = eff.getD idx 0 := by
            rw [hbase_eq, hrem_eq'] at hdj
            omega
          have hle_idx := heff_eq_le heff_eq
          exact ⟨hrem_eq, by omega⟩
        · left; omega
    simp only [isHamiltonBumped]
    by_cases hbj : remainderRank rems j < deficit
    · have hbi : remainderRank rems idx < deficit := by omega
      simp [hbj, hbi]
      exact hbase_le
    · simp only [hbj, decide_false, Bool.false_eq_true, ↓reduceIte, Nat.add_zero]
      by_cases hbi : remainderRank rems idx < deficit
      · simp [hbi]; exact Nat.le_trans hbase_le (Nat.le_succ _)
      · simp [hbi]; exact hbase_le
  · have hbj_le_1 : (if isHamiltonBumped rems deficit j then 1 else 0) ≤ 1 := by split <;> omega
    omega

/-! ## 2. Exhaustive Decision Surface Registry & Multi-Pick Non-Blank Tutor (`#107`, `#108`, `#109`) -/

/-- Exhaustive interactive STS2 decision surface taxonomy (12 constructors). -/
inductive DecisionSurface where
  | CombatCard
  | CombatTarget
  | CardReward
  | Rewards
  | MapNode
  | RestSite
  | Shop
  | DeckUpgrade
  | DeckEnchant
  | CombatPileSelect
  | SimpleCardSelect
  | EventAncient
  deriving Repr, DecidableEq, BEq

/-- Exhaustive ordered list of all 12 `DecisionSurface` constructors. -/
def DecisionSurface.all : List DecisionSurface :=
  [ .CombatCard, .CombatTarget, .CardReward, .Rewards, .MapNode, .RestSite
  , .Shop, .DeckUpgrade, .DeckEnchant, .CombatPileSelect, .SimpleCardSelect
  , .EventAncient ]

/-- Canonical string identifier for each `DecisionSurface`. -/
def DecisionSurface.toName : DecisionSurface → String
  | .CombatCard       => "CombatCard"
  | .CombatTarget     => "CombatTarget"
  | .CardReward       => "CardReward"
  | .Rewards          => "Rewards"
  | .MapNode          => "MapNode"
  | .RestSite         => "RestSite"
  | .Shop             => "Shop"
  | .DeckUpgrade      => "DeckUpgrade"
  | .DeckEnchant      => "DeckEnchant"
  | .CombatPileSelect => "CombatPileSelect"
  | .SimpleCardSelect => "SimpleCardSelect"
  | .EventAncient     => "EventAncient"

/-- Canonical STS2 screen / room class name mapped to each `DecisionSurface`. -/
def DecisionSurface.canonicalOverlayName : DecisionSurface → String
  | .CombatCard       => "NCombatRoom.Card"
  | .CombatTarget     => "NCombatRoom.Target"
  | .CardReward       => "NCardRewardSelectionScreen"
  | .Rewards          => "NRewardsScreen"
  | .MapNode          => "NMapScreen"
  | .RestSite         => "NRestSiteRoom"
  | .Shop             => "NMerchantRoom"
  | .DeckUpgrade      => "NDeckUpgradeSelectScreen"
  | .DeckEnchant      => "NDeckEnchantSelectScreen"
  | .CombatPileSelect => "NCombatPileCardSelectScreen"
  | .SimpleCardSelect => "NSimpleCardSelectScreen"
  | .EventAncient     => "NEventRoom"

/-- Fail-loud result of classifying an STS2 screen / overlay name. -/
inductive SurfaceLookupResult where
  | Handled (surface : DecisionSurface)
  | UnhandledGap (overlayName : String)
  deriving Repr, DecidableEq, BEq

/-- Complete registry table of known STS2 overlay/screen class names. -/
def knownOverlayMappings : List (String × DecisionSurface) :=
  [ ("NCombatRoom.Card",            .CombatCard)
  , ("CombatCard",                  .CombatCard)
  , ("NCombatRoom.Target",          .CombatTarget)
  , ("CombatTarget",                .CombatTarget)
  , ("NCardRewardSelectionScreen",  .CardReward)
  , ("NChooseACardSelectionScreen", .CardReward)
  , ("NRewardsScreen",              .Rewards)
  , ("NMapScreen",                  .MapNode)
  , ("NRestSiteRoom",               .RestSite)
  , ("NMerchantRoom",               .Shop)
  , ("NDeckUpgradeSelectScreen",    .DeckUpgrade)
  , ("NDeckEnchantSelectScreen",    .DeckEnchant)
  , ("NCombatPileCardSelectScreen", .CombatPileSelect)
  , ("NSimpleCardSelectScreen",     .SimpleCardSelect)
  , ("NDeckTransformSelectScreen",  .SimpleCardSelect)
  , ("NDeckCardSelectScreen",       .SimpleCardSelect)
  , ("NCardGridSelectionScreen",    .SimpleCardSelect)
  , ("NEventRoom",                  .EventAncient)
  , ("NEventLayout",                .EventAncient)
  , ("NAncientEventLayout",         .EventAncient)
  ]

private def lookupInMappings (name : String) : List (String × DecisionSurface) → SurfaceLookupResult
  | [] => .UnhandledGap name
  | (k, s) :: rest =>
      if k = name then .Handled s else lookupInMappings name rest

/-- Fail-loud overlay classifier: maps every known STS2 overlay name to `Handled`
    and every unknown overlay name to `UnhandledGap overlayName` (never silently ignored). -/
def lookupDecisionSurface (overlayName : String) : SurfaceLookupResult :=
  lookupInMappings overlayName knownOverlayMappings

/-- Multi-pick tutor state tracking remaining picks and legal remaining candidates. -/
structure MultiPickState where
  surface : DecisionSurface
  remainingPicks : Nat
  legalRemaining : Nat
  tutorEnabled : Bool
  surfaceEnabled : Bool
  deriving Repr, DecidableEq, BEq

/-- Advance a multi-pick session by committing one pick. -/
def stepMultiPick (st : MultiPickState) : MultiPickState :=
  { st with
    remainingPicks := st.remainingPicks - 1
    legalRemaining := st.legalRemaining - 1 }

/-- Number of active Tutor suggestions expected for `st`:
    non-zero (`= legalRemaining`) whenever Tutor & surface are enabled and both picks and
    legal options remain; `0` otherwise. -/
def expectedSuggestionCount (st : MultiPickState) : Nat :=
  if st.tutorEnabled && st.surfaceEnabled &&
      decide (st.remainingPicks > 0) && decide (st.legalRemaining > 0) then
    st.legalRemaining
  else
    0

/-! ### Spec 2 Theorems -/

/-- Every `DecisionSurface` appears in `DecisionSurface.all`. -/
theorem decision_surface_all_complete (s : DecisionSurface) : s ∈ DecisionSurface.all := by
  cases s <;> simp [DecisionSurface.all]

/-- Exact cardinality of the exhaustive surface taxonomy (`12`). -/
theorem decision_surface_count : DecisionSurface.all.length = 12 := by
  decide

/-- Every `DecisionSurface`'s canonical STS2 overlay name maps to `.Handled s`. -/
theorem canonical_overlay_names_handled (s : DecisionSurface) :
    lookupDecisionSurface s.canonicalOverlayName = .Handled s := by
  cases s <;> decide

/-- Fail-loud completeness: any overlay name absent from `knownOverlayMappings`
    MUST yield `.UnhandledGap overlayName`. -/
theorem unknown_overlay_emits_gap (overlayName : String)
    (hunknown : ∀ p ∈ knownOverlayMappings, p.1 ≠ overlayName) :
    lookupDecisionSurface overlayName = .UnhandledGap overlayName := by
  unfold lookupDecisionSurface
  have haux : ∀ ms : List (String × DecisionSurface),
      (∀ p ∈ ms, p.1 ≠ overlayName) → lookupInMappings overlayName ms = .UnhandledGap overlayName := by
    intro ms hms
    induction ms with
    | nil => rfl
    | cons p rest ih =>
        have hne : p.1 ≠ overlayName := hms p (List.mem_cons_self ..)
        simp only [lookupInMappings, hne, ↓reduceIte]
        exact ih (fun q hq => hms q (List.mem_cons_of_mem p hq))
  exact haux knownOverlayMappings hunknown

/-- **Theorem (`handled_surface_never_blank_when_legal`)**:
    When Tutor and the surface are enabled with remaining picks and legal choices,
    the Tutor MUST emit at least one suggestion (kills silent blank Map / Gambler's Brew / Enchant). -/
theorem handled_surface_never_blank_when_legal (st : MultiPickState)
    (ht : st.tutorEnabled = true)
    (hs : st.surfaceEnabled = true)
    (hp : st.remainingPicks > 0)
    (hl : st.legalRemaining > 0) :
    expectedSuggestionCount st ≥ 1 := by
  simp [expectedSuggestionCount, ht, hs, hp, hl]
  omega

/-- **Theorem (`multipick_remains_active_while_picks_remain`)**:
    In a multi-pick surface with `≥ 2` picks and `≥ 2` legal options remaining, taking one pick
    leaves Tutor active with `≥ 1` suggestion (kills the Kufida "only suggests 1st card of 3" bug). -/
theorem multipick_remains_active_while_picks_remain (st : MultiPickState)
    (ht : st.tutorEnabled = true)
    (hs : st.surfaceEnabled = true)
    (hp : st.remainingPicks ≥ 2)
    (hl : st.legalRemaining ≥ 2) :
    expectedSuggestionCount (stepMultiPick st) ≥ 1 := by
  apply handled_surface_never_blank_when_legal (stepMultiPick st) ht hs
  · simp [stepMultiPick]; omega
  · simp [stepMultiPick]; omega

/-- When `remainingPicks = 0`, no suggestions are expected. -/
theorem multipick_done_clears_suggestions (st : MultiPickState) (hd : st.remainingPicks = 0) :
    expectedSuggestionCount st = 0 := by
  simp [expectedSuggestionCount, hd]

/-- Disabling Tutor or the surface suppresses all suggestions. -/
theorem disabled_tutor_or_surface_no_suggestions (st : MultiPickState)
    (hdis : st.tutorEnabled = false ∨ st.surfaceEnabled = false) :
    expectedSuggestionCount st = 0 := by
  cases hdis with
  | inl ht => simp [expectedSuggestionCount, ht]
  | inr hs => simp [expectedSuggestionCount, hs]

/-! ## 3. Unified Mulligan Surface Coverage (`#105` — `MulliganSurfaceSpec`) -/

/-- Exhaustive player action kinds covered by the unified Mulligan intercept gate. -/
inductive MulliganActionKind where
  | CombatCardPlay
  | CombatPotion
  | CombatEndTurn
  | RestSiteSelf
  | RestSiteMendAlly
  | CardRewardPick
  | RewardSkip
  | MapNodePick
  | EventChoice
  | ShopPurchase
  deriving Repr, DecidableEq, BEq

def MulliganActionKind.all : List MulliganActionKind :=
  [ .CombatCardPlay, .CombatPotion, .CombatEndTurn, .RestSiteSelf, .RestSiteMendAlly
  , .CardRewardPick, .RewardSkip, .MapNodePick, .EventChoice, .ShopPurchase ]

def MulliganActionKind.toName : MulliganActionKind → String
  | .CombatCardPlay   => "CombatCardPlay"
  | .CombatPotion     => "CombatPotion"
  | .CombatEndTurn    => "CombatEndTurn"
  | .RestSiteSelf     => "RestSiteSelf"
  | .RestSiteMendAlly => "RestSiteMendAlly"
  | .CardRewardPick   => "CardRewardPick"
  | .RewardSkip       => "RewardSkip"
  | .MapNodePick      => "MapNodePick"
  | .EventChoice      => "EventChoice"
  | .ShopPurchase     => "ShopPurchase"

/-- Outcome of evaluating the unified Mulligan intercept gate. -/
inductive MulliganDecision where
  | Intercept
  | Allow
  deriving Repr, DecidableEq, BEq

def MulliganDecision.toName : MulliganDecision → String
  | .Intercept => "Intercept"
  | .Allow     => "Allow"

/-- Pure unified Mulligan gate: intercepts EVERY `MulliganActionKind` uniformly
    when enabled, not already bypassed, and `regretBps ≥ thresholdBps`. -/
def evalMulliganIntercept
    (mulliganEnabled : Bool)
    (alreadyBypassed : Bool)
    (_kind : MulliganActionKind)
    (regretBps : Nat)
    (thresholdBps : Nat) : MulliganDecision :=
  if mulliganEnabled && !alreadyBypassed && decide (regretBps ≥ thresholdBps) then
    .Intercept
  else
    .Allow

/-! ### Spec 3 Theorems -/

theorem mulligan_action_kind_all_complete (k : MulliganActionKind) : k ∈ MulliganActionKind.all := by
  cases k <;> simp [MulliganActionKind.all]

theorem mulligan_action_kind_count : MulliganActionKind.all.length = 10 := by
  decide

/-- **Theorem (`mulligan_intercepts_all_kinds_above_threshold`)**:
    Every `MulliganActionKind` (explicitly including `RestSiteMendAlly`) is intercepted
    when Mulligan is enabled, not bypassed, and `regretBps ≥ thresholdBps`. -/
theorem mulligan_intercepts_all_kinds_above_threshold
    (kind : MulliganActionKind) (regretBps thresholdBps : Nat)
    (hreg : regretBps ≥ thresholdBps) :
    evalMulliganIntercept true false kind regretBps thresholdBps = .Intercept := by
  simp [evalMulliganIntercept, hreg]

/-- Explicit regression corollary for co-op `RestSiteMendAlly`. -/
theorem mulligan_intercepts_rest_site_mend_ally
    (regretBps thresholdBps : Nat) (hreg : regretBps ≥ thresholdBps) :
    evalMulliganIntercept true false .RestSiteMendAlly regretBps thresholdBps = .Intercept :=
  mulligan_intercepts_all_kinds_above_threshold .RestSiteMendAlly regretBps thresholdBps hreg

/-- **Theorem (`mulligan_allows_when_disabled_or_bypassed_or_below_threshold`)**:
    Negative-branch exactness: disabling Mulligan, already bypassing, or scoring below threshold
    always returns `.Allow`. -/
theorem mulligan_allows_when_disabled_or_bypassed_or_below_threshold
    (mulliganEnabled alreadyBypassed : Bool) (kind : MulliganActionKind)
    (regretBps thresholdBps : Nat)
    (hallow : mulliganEnabled = false ∨ alreadyBypassed = true ∨ regretBps < thresholdBps) :
    evalMulliganIntercept mulliganEnabled alreadyBypassed kind regretBps thresholdBps = .Allow := by
  unfold evalMulliganIntercept
  rcases hallow with hdis | hbyp | hlow
  · simp [hdis]
  · simp [hbyp]
  · have hnot : ¬ (regretBps ≥ thresholdBps) := by omega
    simp [hnot]

/-- Exact biconditional characterization of `evalMulliganIntercept`. -/
theorem mulligan_intercept_iff
    (mulliganEnabled alreadyBypassed : Bool) (kind : MulliganActionKind)
    (regretBps thresholdBps : Nat) :
    evalMulliganIntercept mulliganEnabled alreadyBypassed kind regretBps thresholdBps = .Intercept ↔
      mulliganEnabled = true ∧ alreadyBypassed = false ∧ regretBps ≥ thresholdBps := by
  unfold evalMulliganIntercept
  cases mulliganEnabled <;> cases alreadyBypassed <;> simp

/-! ## 4. 1-Based Display Act Number (`#110` — `DisplayActSpec`) -/

/-- Convert STS2's 0-based internal `ActIndex` (`0, 1, 2, 3`) to human-facing 1-based act number. -/
def displayActNumber (zeroBasedActIndex : Nat) : Nat :=
  zeroBasedActIndex + 1

/-! ### Spec 4 Theorems -/

/-- Every displayed act number is at least `1` (never `"Act 0"`). -/
theorem displayActNumber_ge_one (i : Nat) : displayActNumber i ≥ 1 := by
  unfold displayActNumber; omega

/-- Tez Act 2 regression theorem: internal index `1` displays as Act `2`. -/
theorem displayActNumber_act2_tez : displayActNumber 1 = 2 := by
  rfl

/-- Exact 1-based mapping for Acts 1 through 4. -/
theorem displayActNumber_acts_0_to_3 :
    displayActNumber 0 = 1 ∧
    displayActNumber 1 = 2 ∧
    displayActNumber 2 = 3 ∧
    displayActNumber 3 = 4 := by
  decide

/-- Distinct internal act indices always map to distinct displayed act numbers. -/
theorem displayActNumber_injective {a b : Nat}
    (h : displayActNumber a = displayActNumber b) : a = b := by
  unfold displayActNumber at h; omega

/-! ## 5. HUD Top-Bar Safe-Zone Clamping (`#104` — `HudSafeZoneSpec`) -/

/-- Clamp an integer coordinate into `[lo, hi]` (when `lo ≤ hi`). -/
def clampInt (val lo hi : Int) : Int :=
  if val < lo then lo
  else if val > hi then hi
  else val

/-- Clamp a requested `(reqX, reqY)` Control Deck position strictly below STS2's top HUD bar
    (`[0, topBarBottomY]`) and inside the viewport margins. -/
def clampControlDeckPos
    (viewportW viewportH topBarBottomY margin deckW deckH : Nat)
    (reqX reqY : Int) : Int × Int :=
  let minX : Int := margin
  let maxX : Int := max minX ((viewportW : Int) - (deckW : Int) - (margin : Int))
  let minY : Int := (topBarBottomY : Int) + (margin : Int)
  let maxY : Int := max minY ((viewportH : Int) - (deckH : Int) - (margin : Int))
  (clampInt reqX minX maxX, clampInt reqY minY maxY)

/-! ### Spec 5 Theorems -/

private theorem clampInt_ge_lo (val lo hi : Int) (h : lo ≤ hi) :
    clampInt val lo hi ≥ lo := by
  unfold clampInt
  split
  · omega
  · split <;> omega

private theorem clampInt_le_hi (val lo hi : Int) (h : lo ≤ hi) :
    clampInt val lo hi ≤ hi := by
  unfold clampInt
  split
  · omega
  · split <;> omega

/-- **Theorem (`clamped_deck_clears_top_hud`)**:
    Whenever the deck fits vertically below the top bar, the clamped `y` satisfies
    `y ≥ topBarBottomY + margin`, guaranteeing zero overlap with `[0, topBarBottomY]`. -/
theorem clamped_deck_clears_top_hud
    (viewportW viewportH topBarBottomY margin deckW deckH : Nat)
    (reqX reqY : Int)
    (_hfitsY : topBarBottomY + margin + deckH + margin ≤ viewportH) :
    (clampControlDeckPos viewportW viewportH topBarBottomY margin deckW deckH reqX reqY).2 ≥
      ((topBarBottomY + margin : Nat) : Int) := by
  unfold clampControlDeckPos
  dsimp only
  have hle : (topBarBottomY : Int) + (margin : Int) ≤
      max ((topBarBottomY : Int) + (margin : Int))
          ((viewportH : Int) - (deckH : Int) - (margin : Int)) := by omega
  have hge := clampInt_ge_lo reqY _ _ hle
  omega

/-- Zero vertical overlap with STS2's `[0, topBarBottomY]` HUD bar even for degenerate sizes. -/
theorem clamped_deck_zero_topbar_overlap
    (viewportW viewportH topBarBottomY margin deckW deckH : Nat)
    (reqX reqY : Int) :
    (clampControlDeckPos viewportW viewportH topBarBottomY margin deckW deckH reqX reqY).2 ≥
      (topBarBottomY : Int) := by
  unfold clampControlDeckPos
  dsimp only
  have hle : (topBarBottomY : Int) + (margin : Int) ≤
      max ((topBarBottomY : Int) + (margin : Int))
          ((viewportH : Int) - (deckH : Int) - (margin : Int)) := by omega
  have hge := clampInt_ge_lo reqY _ _ hle
  omega

/-- **Theorem (`clamped_deck_inside_viewport`)**:
    Whenever the deck fits inside the safe region (`deckW + 2 * margin ≤ viewportW` and
    `topBarBottomY + deckH + 2 * margin ≤ viewportH`), the entire clamped rectangle lies inside
    `[margin, viewportW - margin] × [topBarBottomY + margin, viewportH - margin]`
    (hence strictly inside `[0, viewportW] × [topBarBottomY, viewportH]`). -/
theorem clamped_deck_inside_viewport
    (viewportW viewportH topBarBottomY margin deckW deckH : Nat)
    (reqX reqY : Int)
    (hfitsX : deckW + 2 * margin ≤ viewportW)
    (hfitsY : topBarBottomY + deckH + 2 * margin ≤ viewportH) :
    let (x, y) := clampControlDeckPos viewportW viewportH topBarBottomY margin deckW deckH reqX reqY
    (margin : Int) ≤ x ∧
    x + (deckW : Int) ≤ (viewportW : Int) - (margin : Int) ∧
    ((topBarBottomY + margin : Nat) : Int) ≤ y ∧
    y + (deckH : Int) ≤ (viewportH : Int) - (margin : Int) := by
  unfold clampControlDeckPos
  dsimp only
  have hleX : (margin : Int) ≤
      max (margin : Int) ((viewportW : Int) - (deckW : Int) - (margin : Int)) := by omega
  have hleY : (topBarBottomY : Int) + (margin : Int) ≤
      max ((topBarBottomY : Int) + (margin : Int))
          ((viewportH : Int) - (deckH : Int) - (margin : Int)) := by omega
  have hxlo := clampInt_ge_lo reqX _ _ hleX
  have hxhi := clampInt_le_hi reqX _ _ hleX
  have hylo := clampInt_ge_lo reqY _ _ hleY
  have hyhi := clampInt_le_hi reqY _ _ hleY
  exact ⟨hxlo, by omega, by omega, by omega⟩

end BotTheSpireSpec.TutorSemantics
