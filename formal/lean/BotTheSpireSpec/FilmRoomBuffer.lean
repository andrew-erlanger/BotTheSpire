/-!
# FilmRoomBuffer — Formal Specification of `FilmRoomRingBuffer` (`FilmRoomModels.cs`)

RAM-only Top-N (default 5) priority ring buffer of Film Room highlight moments:

* `TryAdd` assigns a fresh monotonic `SequenceId`, deduplicates NON-manual moments on
  `(Floor, SeatIndex, Kind)` (keeping the stronger one and inheriting a screenshot), NEVER
  deduplicates `ManualClip` (`F9`), appends, and when over capacity runs `EvictOne`.
* `EvictOne` evicts the weakest (`ScorePriority`, then `|DeltaPp|`, then `SequenceId`) moment that is
  NOT protected, where the protected set (bounded by capacity) holds:
  1. the most recent `ManualClip`,
  2. the strongest `SoloFumble` (or strongest `CoopHumanFumble` if no `SoloFumble` exists),
  3. the strongest `BotCrime`.

## Modelling notes
* `ScorePriority` / `DeltaPp` (float32) are modelled as integers; the conformance vectors only use
  integer-valued floats, for which float32 comparison is exact.
* C# `HashSet<FilmRoomMoment>` / `List.Contains` use reference identity; under the proved
  well-formedness invariant (`WF`: unique sequence ids) this coincides with identity-by-`seq`.
* `tag` is a vector-only label (rendered as the C# `Id`); it never influences behaviour.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.FilmRoomBuffer

/-- Exact mirror of `FilmRoomMomentKind`. -/
inductive Kind where
  | SoloFumble
  | CoopHumanFumble
  | BotCrime
  | ClutchPlay
  | MapDefacement
  | ManualClip
  deriving Repr, DecidableEq

def Kind.toName : Kind → String
  | .SoloFumble => "SoloFumble"
  | .CoopHumanFumble => "CoopHumanFumble"
  | .BotCrime => "BotCrime"
  | .ClutchPlay => "ClutchPlay"
  | .MapDefacement => "MapDefacement"
  | .ManualClip => "ManualClip"

structure Moment where
  tag : Nat
  kind : Kind
  floor : Int
  seat : Int
  priority : Int
  delta : Int
  seq : Nat
  shot : Bool
  deriving Repr, DecidableEq

structure Buffer where
  cap : Nat
  items : List Moment
  nextSeq : Nat
  deriving Repr

def defaultCapacity : Nat := 5

def Buffer.empty (cap : Nat) : Buffer := ⟨cap, [], 0⟩

/-- `x.CompareTo(y)` on totally ordered values. -/
def cmpInt (a b : Int) : Int := if a < b then -1 else if b < a then 1 else 0

/-- Exact mirror of `CompareStrength` (= `CompareEvictionPreference`): positive iff `a` is stronger. -/
def compareStrength (a b : Moment) : Int :=
  let p := cmpInt a.priority b.priority
  if p ≠ 0 then p
  else
    let d := cmpInt a.delta.natAbs b.delta.natAbs
    if d ≠ 0 then d else cmpInt a.seq b.seq

/-- Generic single-pass "keep the best so far" scan used by every C# selection loop. -/
def pickStep (p : Moment → Bool) (better : Moment → Moment → Bool)
    (acc : Option Moment) (c : Moment) : Option Moment :=
  if p c then
    match acc with
    | none => some c
    | some b => if better c b then some c else some b
  else acc

def pick (p : Moment → Bool) (better : Moment → Moment → Bool) (l : List Moment) : Option Moment :=
  l.foldl (pickStep p better) none

/-- `CollectProtectedMoments` step 1: the MOST RECENT `ManualClip` (strictly larger `SequenceId`). -/
def latestManual (l : List Moment) : Option Moment :=
  pick (fun m => decide (m.kind = .ManualClip)) (fun c b => decide (c.seq > b.seq)) l

/-- Exact mirror of `FindStrongestOfKind`. -/
def strongestOfKind (k : Kind) (l : List Moment) : Option Moment :=
  pick (fun m => decide (m.kind = k)) (fun c b => decide (compareStrength c b > 0)) l

/-- `CollectProtectedMoments` step 2: strongest `SoloFumble`, else strongest `CoopHumanFumble`. -/
def humanFumble (l : List Moment) : Option Moment :=
  match strongestOfKind .SoloFumble l with
  | some x => some x
  | none => strongestOfKind .CoopHumanFumble l

/-- `if (x != null && protectedSet.Count < _capacity) protectedSet.Add(x)` (set semantics by `seq`). -/
def addProt (cap : Nat) (acc : List Nat) : Option Moment → List Nat
  | none => acc
  | some x => if acc.length < cap then (if x.seq ∈ acc then acc else acc ++ [x.seq]) else acc

/-- Exact mirror of `CollectProtectedMoments` (as the set of protected sequence ids). -/
def protectedSeqs (cap : Nat) (l : List Moment) : List Nat :=
  addProt cap (addProt cap (addProt cap [] (latestManual l)) (humanFumble l)) (strongestOfKind .BotCrime l)

/-- Victim scan: first moment with strictly smallest eviction preference among those satisfying `p`. -/
def minBy (p : Moment → Bool) (l : List Moment) : Option Moment :=
  pick p (fun c b => decide (compareStrength c b < 0)) l

/-- `_items.RemoveAt(victimIdx)` (identity-by-`seq`). -/
def eraseFirstSeq (s : Nat) : List Moment → List Moment
  | [] => []
  | x :: xs => if x.seq = s then xs else x :: eraseFirstSeq s xs

/-- Exact mirror of `EvictOne` (protected-first victim scan with the defensive all-items fallback). -/
def evictOne (cap : Nat) (l : List Moment) : List Moment :=
  let ps := protectedSeqs cap l
  let victim :=
    match minBy (fun c => !decide (c.seq ∈ ps)) l with
    | some v => some v
    | none => minBy (fun _ => true) l
  match victim with
  | none => l
  | some v => eraseFirstSeq v.seq l

/-- The non-manual `(Floor, SeatIndex, Kind)` deduplication scan of `TryAdd`.
`none` = no same-key entry; `some (present, items')` otherwise. -/
def dedupe (m : Moment) : List Moment → Option (Bool × List Moment)
  | [] => none
  | e :: es =>
      if e.floor = m.floor ∧ e.seat = m.seat ∧ e.kind = m.kind then
        if decide (compareStrength m e > 0) then
          let m' := if !m.shot && e.shot then { m with shot := true } else m
          some (true, m' :: es)
        else
          some (false, e :: es)
      else
        match dedupe m es with
        | none => none
        | some (b, l) => some (b, e :: l)

/-- Exact mirror of `FilmRoomRingBuffer.TryAdd` (returns the new buffer and the C# return value). -/
def tryAdd (b : Buffer) (m0 : Moment) : Buffer × Bool :=
  let seq := b.nextSeq + 1
  let m := { m0 with seq := seq }
  let dd := if m.kind = .ManualClip then none else dedupe m b.items
  match dd with
  | some (present, items') => (⟨b.cap, items', seq⟩, present)
  | none =>
      let l := b.items ++ [m]
      if l.length ≤ b.cap then (⟨b.cap, l, seq⟩, true)
      else
        let l' := evictOne b.cap l
        (⟨b.cap, l', seq⟩, l'.any (fun x => x.seq == seq))

/-- Apply a sequence of `TryAdd` calls. -/
def runAdds (b : Buffer) (ms : List Moment) : Buffer :=
  ms.foldl (fun acc m => (tryAdd acc m).1) b

/-- Buffer well-formedness: ids are unique and below the counter, and capacity holds. -/
def WF (b : Buffer) : Prop :=
  (∀ x ∈ b.items, x.seq ≤ b.nextSeq) ∧ (b.items.map Moment.seq).Nodup ∧ b.items.length ≤ b.cap

/-! ### Generic `pick` lemmas -/

private theorem pickStep_cases (p : Moment → Bool) (better : Moment → Moment → Bool)
    (acc : Option Moment) (c : Moment) :
    pickStep p better acc c = acc ∨ (pickStep p better acc c = some c ∧ p c = true) := by
  unfold pickStep
  by_cases hp : p c = true
  · cases acc with
    | none => right; simp [hp]
    | some b =>
        by_cases hb : better c b = true
        · right; simp [hp, hb]
        · left; simp [hp, hb]
  · left; simp [hp]

private theorem foldl_pick_cases (p : Moment → Bool) (better : Moment → Moment → Bool) :
    ∀ (l : List Moment) (acc : Option Moment),
      l.foldl (pickStep p better) acc = acc ∨
      ∃ v, l.foldl (pickStep p better) acc = some v ∧ v ∈ l ∧ p v = true := by
  intro l
  induction l with
  | nil => intro acc; left; rfl
  | cons c cs ih =>
      intro acc
      simp only [List.foldl_cons]
      rcases ih (pickStep p better acc c) with h | ⟨v, hv, hmem, hpv⟩
      · rw [h]
        rcases pickStep_cases p better acc c with h2 | ⟨h2, hpc⟩
        · left; exact h2
        · right; exact ⟨c, h2, by simp, hpc⟩
      · right; exact ⟨v, hv, by simp [hmem], hpv⟩

theorem pick_mem {p : Moment → Bool} {better : Moment → Moment → Bool} {l : List Moment} {v : Moment}
    (h : pick p better l = some v) : v ∈ l ∧ p v = true := by
  unfold pick at h
  rcases foldl_pick_cases p better l none with h0 | ⟨w, hw, hmem, hpw⟩
  · rw [h0] at h; cases h
  · rw [hw] at h; cases h; exact ⟨hmem, hpw⟩

private theorem foldl_pick_some (p : Moment → Bool) (better : Moment → Moment → Bool) :
    ∀ (l : List Moment) (b : Moment), (l.foldl (pickStep p better) (some b)).isSome = true := by
  intro l
  induction l with
  | nil => intro b; rfl
  | cons c cs ih =>
      intro b
      simp only [List.foldl_cons]
      unfold pickStep
      by_cases hp : p c = true
      · by_cases hb : better c b = true
        · simp only [hp, hb, ite_true]; exact ih c
        · simp only [hp, hb, ite_true, Bool.false_eq_true, ite_false]; exact ih b
      · simp only [hp, Bool.false_eq_true, ite_false]; exact ih b

theorem pick_isSome_of_exists {p : Moment → Bool} {better : Moment → Moment → Bool} :
    ∀ {l : List Moment}, (∃ x ∈ l, p x = true) → (pick p better l).isSome = true := by
  intro l
  induction l with
  | nil => intro h; simp at h
  | cons c cs ih =>
      intro ⟨x, hx, hpx⟩
      unfold pick
      simp only [List.foldl_cons]
      by_cases hp : p c = true
      · simp only [pickStep, hp, ite_true]; exact foldl_pick_some p better cs c
      · have hpc : pickStep p better none c = none := by simp [pickStep, hp]
        rw [hpc]
        have hx' : x ∈ cs := by
          rcases List.mem_cons.mp hx with rfl | h
          · exact absurd hpx hp
          · exact h
        exact ih ⟨x, hx', hpx⟩

/-- Appending a candidate that beats every earlier eligible element makes it the pick. -/
theorem pick_append_dominant {p : Moment → Bool} {better : Moment → Moment → Bool}
    (l : List Moment) (m : Moment) (hpm : p m = true)
    (hdom : ∀ b ∈ l, p b = true → better m b = true) :
    pick p better (l ++ [m]) = some m := by
  unfold pick
  rw [List.foldl_append]
  simp only [List.foldl_cons, List.foldl_nil]
  rcases foldl_pick_cases p better l none with h0 | ⟨w, hw, hmem, hpw⟩
  · rw [h0]; simp [pickStep, hpm]
  · rw [hw]; simp [pickStep, hpm, hdom w hmem hpw]

/-! ### `eraseFirstSeq` lemmas -/

theorem eraseFirstSeq_mem_of_ne {s : Nat} {x : Moment} :
    ∀ {l : List Moment}, x ∈ l → x.seq ≠ s → x ∈ eraseFirstSeq s l := by
  intro l
  induction l with
  | nil => intro h; simp at h
  | cons y ys ih =>
      intro hx hne
      unfold eraseFirstSeq
      by_cases hy : y.seq = s
      · simp only [hy, ite_true]
        rcases List.mem_cons.mp hx with rfl | h
        · exact absurd hy hne
        · exact h
      · simp only [hy, ite_false]
        rcases List.mem_cons.mp hx with rfl | h
        · simp
        · exact List.mem_cons_of_mem _ (ih h hne)

theorem eraseFirstSeq_length {s : Nat} :
    ∀ {l : List Moment}, (∃ x ∈ l, x.seq = s) → (eraseFirstSeq s l).length + 1 = l.length := by
  intro l
  induction l with
  | nil => intro h; simp at h
  | cons y ys ih =>
      intro ⟨x, hx, hxs⟩
      unfold eraseFirstSeq
      by_cases hy : y.seq = s
      · simp [hy]
      · simp only [hy, ite_false, List.length_cons]
        have hx' : x ∈ ys := by
          rcases List.mem_cons.mp hx with rfl | h
          · exact absurd hxs hy
          · exact h
        rw [ih ⟨x, hx', hxs⟩]

theorem eraseFirstSeq_sublist (s : Nat) : ∀ (l : List Moment), (eraseFirstSeq s l).Sublist l := by
  intro l
  induction l with
  | nil => exact List.Sublist.slnil
  | cons y ys ih =>
      unfold eraseFirstSeq
      by_cases hy : y.seq = s
      · simp only [hy, ite_true]; exact List.Sublist.cons y (List.Sublist.refl ys)
      · simp only [hy, ite_false]; exact List.Sublist.cons_cons y ih

/-! ### `evictOne` lemmas -/

theorem evictOne_length (cap : Nat) (l : List Moment) (hne : l ≠ []) :
    (evictOne cap l).length + 1 = l.length := by
  unfold evictOne
  simp only
  have hfallback : (minBy (fun _ => true) l).isSome = true := by
    apply pick_isSome_of_exists
    cases l with
    | nil => exact absurd rfl hne
    | cons y ys => exact ⟨y, by simp, rfl⟩
  cases h1 : minBy (fun c => !decide (c.seq ∈ protectedSeqs cap l)) l with
  | some v =>
      simp only
      exact eraseFirstSeq_length ⟨v, (pick_mem h1).1, rfl⟩
  | none =>
      simp only
      cases h2 : minBy (fun _ => true) l with
      | none => rw [h2] at hfallback; cases hfallback
      | some v =>
          simp only
          exact eraseFirstSeq_length ⟨v, (pick_mem h2).1, rfl⟩

theorem evictOne_sublist (cap : Nat) (l : List Moment) : (evictOne cap l).Sublist l := by
  unfold evictOne
  simp only
  split
  · exact List.Sublist.refl l
  · exact eraseFirstSeq_sublist _ l

/-- **Theorem (`eviction_never_drops_protected_when_unprotected_exist`)**: whenever at least one
unprotected moment exists, `EvictOne` never evicts ANY protected moment. -/
theorem eviction_never_drops_protected_when_unprotected_exist (cap : Nat) (l : List Moment)
    (hUnprot : ∃ u ∈ l, u.seq ∉ protectedSeqs cap l) :
    ∀ x ∈ l, x.seq ∈ protectedSeqs cap l → x ∈ evictOne cap l := by
  intro x hx hprot
  have hsome : (minBy (fun c => !decide (c.seq ∈ protectedSeqs cap l)) l).isSome = true := by
    apply pick_isSome_of_exists
    obtain ⟨u, hu, hup⟩ := hUnprot
    exact ⟨u, hu, by simp [hup]⟩
  unfold evictOne
  simp only
  cases h1 : minBy (fun c => !decide (c.seq ∈ protectedSeqs cap l)) l with
  | none => rw [h1] at hsome; cases hsome
  | some v =>
      simp only
      have hv := (pick_mem h1).2
      simp only [Bool.not_eq_true', decide_eq_false_iff_not] at hv
      apply eraseFirstSeq_mem_of_ne hx
      intro heq
      exact hv (heq ▸ hprot)

/-! ### Protected-set lemmas -/

private theorem addProt_length_le (cap : Nat) (acc : List Nat) (o : Option Moment)
    (h : acc.length ≤ cap) : (addProt cap acc o).length ≤ cap := by
  cases o with
  | none => simpa [addProt] using h
  | some x =>
      unfold addProt
      by_cases hl : acc.length < cap
      · by_cases hm : x.seq ∈ acc
        · simp [hl, hm, h]
        · simp [hl, hm]; omega
      · simp [hl, h]

private theorem addProt_length_succ (cap : Nat) (acc : List Nat) (o : Option Moment) :
    (addProt cap acc o).length ≤ acc.length + 1 := by
  cases o with
  | none => simp [addProt]
  | some x =>
      simp only [addProt]
      by_cases hl : acc.length < cap
      · by_cases hm : x.seq ∈ acc <;> simp [hl, hm]
      · simp [hl]

private theorem addProt_mono (cap : Nat) (acc : List Nat) (o : Option Moment) (s : Nat)
    (h : s ∈ acc) : s ∈ addProt cap acc o := by
  cases o with
  | none => simpa [addProt] using h
  | some x =>
      simp only [addProt]
      by_cases hl : acc.length < cap
      · by_cases hm : x.seq ∈ acc <;> simp [hl, hm, h]
      · simp [hl, h]

private theorem addProt_adds (cap : Nat) (acc : List Nat) (x : Moment) (h : acc.length < cap) :
    x.seq ∈ addProt cap acc (some x) := by
  simp only [addProt, h, ite_true]
  by_cases hm : x.seq ∈ acc <;> simp [hm]

theorem protectedSeqs_length_le (cap : Nat) (l : List Moment) : (protectedSeqs cap l).length ≤ cap := by
  unfold protectedSeqs
  apply addProt_length_le
  apply addProt_length_le
  apply addProt_length_le
  simp

/-- **Pigeonhole**: with unique sequence ids and more moments than capacity, some moment is
unprotected (so the defensive fallback branch of `EvictOne` is dead code). -/
theorem unprotected_exists (cap : Nat) (l : List Moment)
    (hnd : (l.map Moment.seq).Nodup) (hlen : cap < l.length) :
    ∃ u ∈ l, u.seq ∉ protectedSeqs cap l := by
  apply Classical.byContradiction
  intro hno
  have hall : ∀ x ∈ l, x.seq ∈ protectedSeqs cap l := by
    intro x hx
    apply Classical.byContradiction
    intro hnx
    exact hno ⟨x, hx, hnx⟩
  have hsub : l.map Moment.seq ⊆ protectedSeqs cap l := by
    intro s hs
    obtain ⟨x, hx, rfl⟩ := List.mem_map.mp hs
    exact hall x hx
  have h1 := hnd.length_le_of_subset hsub
  have h2 := protectedSeqs_length_le cap l
  simp only [List.length_map] at h1
  omega

/-- **Theorem (`eviction_never_drops_protected`)**: for any well-formed over-capacity list (the only
situation in which `TryAdd` calls `EvictOne`), no protected moment is ever evicted. -/
theorem eviction_never_drops_protected (cap : Nat) (l : List Moment)
    (hnd : (l.map Moment.seq).Nodup) (hlen : cap < l.length) :
    ∀ x ∈ l, x.seq ∈ protectedSeqs cap l → x ∈ evictOne cap l :=
  eviction_never_drops_protected_when_unprotected_exist cap l (unprotected_exists cap l hnd hlen)

/-- **Theorem (`three_protected_slots_preserved`)**: with capacity ≥ 3, eviction NEVER drops (i) the
most recent `ManualClip`, (ii) the strongest `SoloFumble` (or `CoopHumanFumble`), (iii) the strongest
`BotCrime`. -/
theorem three_protected_slots_preserved (cap : Nat) (hcap : 3 ≤ cap) (l : List Moment)
    (hnd : (l.map Moment.seq).Nodup) (hlen : cap < l.length) :
    (∀ x, latestManual l = some x → x ∈ evictOne cap l) ∧
    (∀ x, humanFumble l = some x → x ∈ evictOne cap l) ∧
    (∀ x, strongestOfKind .BotCrime l = some x → x ∈ evictOne cap l) := by
  have hkeep := eviction_never_drops_protected cap l hnd hlen
  have hfm : ∀ x, humanFumble l = some x → x ∈ l := by
    intro x hx
    unfold humanFumble at hx
    split at hx
    · rename_i y hy; cases hx; exact (pick_mem hy).1
    · exact (pick_mem hx).1
  have ha1 : (addProt cap [] (latestManual l)).length ≤ 1 := by
    have := addProt_length_succ cap [] (latestManual l); simpa using this
  have ha2 : (addProt cap (addProt cap [] (latestManual l)) (humanFumble l)).length ≤ 2 := by
    have := addProt_length_succ cap (addProt cap [] (latestManual l)) (humanFumble l); omega
  refine ⟨?_, ?_, ?_⟩
  · intro x hx
    apply hkeep x (pick_mem hx).1
    unfold protectedSeqs
    apply addProt_mono; apply addProt_mono
    rw [hx]; exact addProt_adds cap [] x (by simp; omega)
  · intro x hx
    apply hkeep x (hfm x hx)
    unfold protectedSeqs
    apply addProt_mono
    rw [hx]; exact addProt_adds cap _ x (by omega)
  · intro x hx
    apply hkeep x (pick_mem hx).1
    unfold protectedSeqs
    rw [hx]; exact addProt_adds cap _ x (by omega)

/-! ### `dedupe` lemmas -/

/-- **Theorem (`fresh_moment_never_ties`)**: a freshly stamped moment (strictly newer `seq`) is never
`compareStrength`-tied with a stored one — it strictly beats every stored moment it matches on
`(ScorePriority, |DeltaPp|)`. This is why `dedupe` needs no separate "equal strength, better
screenshot" branch: on a full tie the newer moment already wins and inherits the screenshot. -/
theorem fresh_moment_never_ties (m e : Moment) (h : e.seq < m.seq) : compareStrength m e ≠ 0 := by
  unfold compareStrength cmpInt
  have h1 : ¬ ((m.seq : Int) < (e.seq : Int)) := by omega
  have h2 : (e.seq : Int) < (m.seq : Int) := by omega
  repeat' split
  all_goals simp_all

theorem dedupe_length (m : Moment) :
    ∀ (l : List Moment) (b : Bool) (l' : List Moment), dedupe m l = some (b, l') → l'.length = l.length := by
  intro l
  induction l with
  | nil => intro b l' h; simp [dedupe] at h
  | cons e es ih =>
      intro b l' h
      unfold dedupe at h
      split at h
      · simp only at h
        split at h
        · cases h; simp
        · cases h; simp
      · cases hd : dedupe m es with
        | none => rw [hd] at h; cases h
        | some r =>
            obtain ⟨b2, l2⟩ := r
            rw [hd] at h
            simp only [Option.some.injEq, Prod.mk.injEq] at h
            obtain ⟨_, rfl⟩ := h
            simp [ih b2 l2 hd]

/-- Every moment kept by `dedupe` was already present or is the incoming moment (same `seq`). -/
theorem dedupe_mem (m : Moment) :
    ∀ (l : List Moment) (b : Bool) (l' : List Moment), dedupe m l = some (b, l') →
      ∀ y ∈ l', y ∈ l ∨ (y.seq = m.seq ∧ y.kind = m.kind) := by
  intro l
  induction l with
  | nil => intro b l' h; simp [dedupe] at h
  | cons e es ih =>
      intro b l' h y hy
      unfold dedupe at h
      split at h
      · simp only at h
        split at h
        · cases h
          rcases List.mem_cons.mp hy with rfl | hy'
          · right; split <;> simp
          · left; exact List.mem_cons_of_mem _ hy'
        · cases h; left; exact hy
      · cases hd : dedupe m es with
        | none => rw [hd] at h; cases h
        | some r =>
            obtain ⟨b2, l2⟩ := r
            rw [hd] at h
            simp only [Option.some.injEq, Prod.mk.injEq] at h
            obtain ⟨_, rfl⟩ := h
            rcases List.mem_cons.mp hy with rfl | hy'
            · left; simp
            · rcases ih b2 l2 hd y hy' with h1 | h1
              · left; exact List.mem_cons_of_mem _ h1
              · right; exact h1

/-- `dedupe` only ever replaces an entry of the SAME kind: entries of other kinds all survive. -/
theorem dedupe_keeps_other_kinds (m : Moment) :
    ∀ (l : List Moment) (b : Bool) (l' : List Moment), dedupe m l = some (b, l') →
      ∀ x ∈ l, x.kind ≠ m.kind → x ∈ l' := by
  intro l
  induction l with
  | nil => intro b l' h; simp [dedupe] at h
  | cons e es ih =>
      intro b l' h x hx hk
      unfold dedupe at h
      split at h
      · rename_i hkey
        simp only at h
        split at h
        · cases h
          rcases List.mem_cons.mp hx with rfl | hx'
          · exact absurd hkey.2.2 hk
          · exact List.mem_cons_of_mem _ hx'
        · cases h; exact hx
      · cases hd : dedupe m es with
        | none => rw [hd] at h; cases h
        | some r =>
            obtain ⟨b2, l2⟩ := r
            rw [hd] at h
            simp only [Option.some.injEq, Prod.mk.injEq] at h
            obtain ⟨_, rfl⟩ := h
            rcases List.mem_cons.mp hx with rfl | hx'
            · simp
            · exact List.mem_cons_of_mem _ (ih b2 l2 hd x hx' hk)

/-- `dedupe` with a fresh id preserves id uniqueness. -/
theorem dedupe_nodup (m : Moment) :
    ∀ (l : List Moment) (b : Bool) (l' : List Moment),
      (∀ x ∈ l, x.seq < m.seq) → (l.map Moment.seq).Nodup →
      dedupe m l = some (b, l') → (l'.map Moment.seq).Nodup := by
  intro l
  induction l with
  | nil => intro b l' _ _ h; simp [dedupe] at h
  | cons e es ih =>
      intro b l' hfresh hnd h
      have hnd' := List.nodup_cons.mp (show (e.seq :: es.map Moment.seq).Nodup from hnd)
      unfold dedupe at h
      split at h
      · simp only at h
        split at h
        · cases h
          simp only [List.map_cons]
          apply List.nodup_cons.mpr
          refine ⟨?_, hnd'.2⟩
          have hseq : (if (!m.shot && e.shot) = true then { m with shot := true } else m).seq = m.seq := by
            split <;> rfl
          rw [hseq]
          intro hmem
          obtain ⟨x, hx, hxs⟩ := List.mem_map.mp hmem
          have := hfresh x (List.mem_cons_of_mem _ hx)
          omega
        · cases h; exact hnd
      · cases hd : dedupe m es with
        | none => rw [hd] at h; cases h
        | some r =>
            obtain ⟨b2, l2⟩ := r
            rw [hd] at h
            simp only [Option.some.injEq, Prod.mk.injEq] at h
            obtain ⟨_, rfl⟩ := h
            have hfr' : ∀ x ∈ es, x.seq < m.seq := fun x hx => hfresh x (List.mem_cons_of_mem _ hx)
            have hl2 := ih b2 l2 hfr' hnd'.2 hd
            simp only [List.map_cons]
            apply List.nodup_cons.mpr
            refine ⟨?_, hl2⟩
            intro hmem
            obtain ⟨y, hy, hys⟩ := List.mem_map.mp hmem
            rcases dedupe_mem m es b2 l2 hd y hy with h1 | ⟨h1, _⟩
            · exact hnd'.1 (List.mem_map.mpr ⟨y, h1, hys⟩)
            · have := hfresh e (by simp); omega

/-! ### `TryAdd` safety theorems -/

/-- Case characterisation of `TryAdd` (dedupe hit / append-fits / append-and-evict). -/
theorem tryAdd_cases (b : Buffer) (m : Moment) :
    (∃ present items', m.kind ≠ .ManualClip ∧
        dedupe { m with seq := b.nextSeq + 1 } b.items = some (present, items') ∧
        tryAdd b m = (⟨b.cap, items', b.nextSeq + 1⟩, present)) ∨
    ((m.kind = .ManualClip ∨ dedupe { m with seq := b.nextSeq + 1 } b.items = none) ∧
        (b.items ++ [{ m with seq := b.nextSeq + 1 }]).length ≤ b.cap ∧
        tryAdd b m = (⟨b.cap, b.items ++ [{ m with seq := b.nextSeq + 1 }], b.nextSeq + 1⟩, true)) ∨
    ((m.kind = .ManualClip ∨ dedupe { m with seq := b.nextSeq + 1 } b.items = none) ∧
        ¬ (b.items ++ [{ m with seq := b.nextSeq + 1 }]).length ≤ b.cap ∧
        tryAdd b m =
          (⟨b.cap, evictOne b.cap (b.items ++ [{ m with seq := b.nextSeq + 1 }]), b.nextSeq + 1⟩,
            (evictOne b.cap (b.items ++ [{ m with seq := b.nextSeq + 1 }])).any
              (fun x => x.seq == b.nextSeq + 1))) := by
  by_cases hk : m.kind = .ManualClip
  · by_cases hfit : (b.items ++ [{ m with seq := b.nextSeq + 1 }]).length ≤ b.cap
    · right; left
      refine ⟨Or.inl hk, hfit, ?_⟩
      have hfit' := hfit
      simp only [hk] at hfit'
      simp only [tryAdd, hk, ite_true]; simp only [hfit', ↓reduceIte]
    · right; right
      refine ⟨Or.inl hk, hfit, ?_⟩
      have hfit' := hfit
      simp only [hk] at hfit'
      simp only [tryAdd, hk, ite_true]; simp only [hfit', ↓reduceIte]
  · cases hdd : dedupe { m with seq := b.nextSeq + 1 } b.items with
    | some r =>
        obtain ⟨present, items'⟩ := r
        left; exact ⟨present, items', hk, rfl, by simp only [tryAdd, hk, ite_false, hdd]⟩
    | none =>
        by_cases hfit : (b.items ++ [{ m with seq := b.nextSeq + 1 }]).length ≤ b.cap
        · right; left
          exact ⟨Or.inr rfl, hfit, by simp only [tryAdd, hk, ite_false, hdd]; simp only [hfit, ↓reduceIte]⟩
        · right; right
          exact ⟨Or.inr rfl, hfit, by simp only [tryAdd, hk, ite_false, hdd]; simp only [hfit, ↓reduceIte]⟩

/-- **Theorem (`capacity_invariant`)**: a single `TryAdd` never grows the buffer past capacity. -/
theorem tryAdd_capacity (b : Buffer) (m : Moment) (hlen : b.items.length ≤ b.cap) :
    (tryAdd b m).1.items.length ≤ b.cap ∧ (tryAdd b m).1.cap = b.cap := by
  rcases tryAdd_cases b m with ⟨present, items', _, hdd, h⟩ | ⟨_, hfit, h⟩ | ⟨_, hover, h⟩
  · rw [h]; exact ⟨by simp only; rw [dedupe_length _ _ _ _ hdd]; exact hlen, rfl⟩
  · rw [h]; exact ⟨hfit, rfl⟩
  · rw [h]
    have hne : b.items ++ [{ m with seq := b.nextSeq + 1 }] ≠ [] := by simp
    have := evictOne_length b.cap _ hne
    simp only [List.length_append, List.length_cons, List.length_nil] at this hover
    exact ⟨by simp only; omega, rfl⟩

/-- **Theorem (`capacity_invariant`)**: after ANY finite sequence of `TryAdd` calls starting from a
buffer within capacity, `length ≤ capacity` (default capacity 5). -/
theorem capacity_invariant (b : Buffer) (ms : List Moment) (hlen : b.items.length ≤ b.cap) :
    (runAdds b ms).items.length ≤ b.cap ∧ (runAdds b ms).cap = b.cap := by
  induction ms generalizing b with
  | nil => exact ⟨hlen, rfl⟩
  | cons m rest ih =>
      have h1 := tryAdd_capacity b m hlen
      have h2 := ih (tryAdd b m).1 (h1.2 ▸ h1.1)
      simp only [runAdds, List.foldl_cons] at h2 ⊢
      exact ⟨h1.2 ▸ h2.1, h2.2.trans h1.2⟩

/-- **Theorem (`default_buffer_holds_at_most_five`)**. -/
theorem default_buffer_holds_at_most_five (ms : List Moment) :
    (runAdds (Buffer.empty defaultCapacity) ms).items.length ≤ 5 :=
  (capacity_invariant (Buffer.empty defaultCapacity) ms (by simp [Buffer.empty, defaultCapacity])).1

/-- **Theorem (`manual_clip_never_deduped`)**: while the buffer has space, an `F9` `ManualClip` is
ALWAYS appended (never deduplicated against, and never overwriting, an earlier same-floor clip). -/
theorem manual_clip_never_deduped (b : Buffer) (m : Moment) (hk : m.kind = .ManualClip)
    (hspace : b.items.length < b.cap) :
    (tryAdd b m).1.items = b.items ++ [{ m with seq := b.nextSeq + 1 }] ∧ (tryAdd b m).2 = true := by
  have hfit : (b.items ++ [{ m with seq := b.nextSeq + 1 }]).length ≤ b.cap := by
    simp; omega
  rcases tryAdd_cases b m with ⟨_, _, hk', _, _⟩ | ⟨_, _, h⟩ | ⟨_, hover, _⟩
  · exact absurd hk hk'
  · rw [h]; exact ⟨rfl, rfl⟩
  · exact absurd hfit hover

/-- **Theorem (`f9_spam_keeps_every_clip`)**: pressing `F9` `k` times on the SAME floor (any floor /
seat / priority) with `k` free slots keeps ALL `k` clips plus every pre-existing moment. -/
theorem f9_spam_keeps_every_clip (b : Buffer) (ms : List Moment)
    (hk : ∀ m ∈ ms, m.kind = .ManualClip) (hspace : b.items.length + ms.length ≤ b.cap) :
    (runAdds b ms).items.length = b.items.length + ms.length ∧
    (∀ x ∈ b.items, x ∈ (runAdds b ms).items) := by
  induction ms generalizing b with
  | nil => simp [runAdds]
  | cons m rest ih =>
      have hm : m.kind = .ManualClip := hk m (by simp)
      have hsp : b.items.length < b.cap := by simp at hspace; omega
      have hstep := manual_clip_never_deduped b m hm hsp
      have hcapeq := (tryAdd_capacity b m (by omega)).2
      have hrest := ih (tryAdd b m).1 (fun x hx => hk x (by simp [hx]))
        (by rw [hstep.1, hcapeq]; simp at hspace ⊢; omega)
      simp only [runAdds, List.foldl_cons] at hrest ⊢
      refine ⟨?_, ?_⟩
      · rw [hrest.1, hstep.1]; simp; omega
      · intro x hx
        apply hrest.2
        rw [hstep.1]; exact List.mem_append_left _ hx

/-- **Theorem (`manual_clip_never_overwrites_by_dedupe`)**: a NON-manual moment's deduplication can
never replace an existing `ManualClip`. -/
theorem manual_clip_never_overwritten_by_dedupe (b : Buffer) (m : Moment) (hk : m.kind ≠ .ManualClip)
    (present : Bool) (items' : List Moment)
    (hdd : dedupe { m with seq := b.nextSeq + 1 } b.items = some (present, items')) :
    ∀ x ∈ b.items, x.kind = .ManualClip → x ∈ items' := by
  intro x hx hxk
  apply dedupe_keeps_other_kinds _ _ _ _ hdd x hx
  rw [hxk]; exact fun h => hk h.symm

/-- **Theorem (`tryAdd_preserves_wf`)**: `TryAdd` preserves well-formedness (unique ids below the
counter and capacity), for every positive capacity. -/
theorem tryAdd_preserves_wf (b : Buffer) (m : Moment) (hwf : WF b) : WF (tryAdd b m).1 := by
  obtain ⟨hle, hnd, hlen⟩ := hwf
  have hcap := tryAdd_capacity b m hlen
  have hfresh : ∀ x ∈ b.items, x.seq < b.nextSeq + 1 := fun x hx => Nat.lt_succ_of_le (hle x hx)
  have happ : ((b.items ++ [{ m with seq := b.nextSeq + 1 }]).map Moment.seq).Nodup := by
    simp only [List.map_append, List.map_cons, List.map_nil]
    apply List.nodup_append.mpr
    refine ⟨hnd, by simp, ?_⟩
    intro a ha c hc
    simp at hc
    obtain ⟨x, hx, rfl⟩ := List.mem_map.mp ha
    have := hfresh x hx
    omega
  have hleApp : ∀ y ∈ b.items ++ [{ m with seq := b.nextSeq + 1 }], y.seq ≤ b.nextSeq + 1 := by
    intro y hy
    rcases List.mem_append.mp hy with h1 | h1
    · have := hle y h1; omega
    · simp at h1; simp [h1]
  rcases tryAdd_cases b m with ⟨present, items', _, hdd, h⟩ | ⟨_, _, h⟩ | ⟨_, _, h⟩
  · have hl := hcap.1; rw [h] at hl ⊢
    refine ⟨?_, dedupe_nodup _ _ _ _ hfresh hnd hdd, hl⟩
    intro y hy
    show y.seq ≤ b.nextSeq + 1
    rcases dedupe_mem _ _ _ _ hdd y hy with h1 | ⟨h1, _⟩
    · have := hle y h1; omega
    · simp [h1]
  · have hl := hcap.1; rw [h] at hl ⊢
    exact ⟨hleApp, happ, hl⟩
  · have hl := hcap.1; rw [h] at hl ⊢
    exact ⟨fun y hy => hleApp y ((evictOne_sublist _ _).subset hy),
      happ.sublist ((evictOne_sublist _ _).map Moment.seq), hl⟩

/-- **Theorem (`wf_invariant`)**: well-formedness holds after ANY sequence of `TryAdd` calls from an
empty buffer. -/
theorem wf_invariant (cap : Nat) (ms : List Moment) : WF (runAdds (Buffer.empty cap) ms) := by
  have h0 : WF (Buffer.empty cap) := by simp [WF, Buffer.empty]
  suffices ∀ b, WF b → WF (runAdds b ms) from this _ h0
  induction ms with
  | nil => intro b hb; exact hb
  | cons m rest ih =>
      intro b hb
      simp only [runAdds, List.foldl_cons]
      exact ih _ (tryAdd_preserves_wf b m hb)

/-- **Theorem (`manual_clip_always_survives_add`)**: on any well-formed buffer with positive capacity,
`TryAdd(ManualClip)` ALWAYS returns `true` — the newest `F9` clip is the most recent `ManualClip` and is
therefore protected even when the buffer is full. -/
theorem manual_clip_always_survives_add (b : Buffer) (m : Moment) (hk : m.kind = .ManualClip)
    (hwf : WF b) (hcap : 0 < b.cap) :
    (tryAdd b m).2 = true ∧ (tryAdd b m).1.items.any (fun x => x.seq == b.nextSeq + 1) = true := by
  obtain ⟨hle, hnd, _⟩ := hwf
  rcases tryAdd_cases b m with ⟨_, _, hk', _, _⟩ | ⟨_, _, h⟩ | ⟨_, hfit, h⟩
  · exact absurd hk hk'
  · rw [h]; simp
  · rw [h]
    have hover : b.cap < (b.items ++ [{ m with seq := b.nextSeq + 1 }]).length := by omega
    have hlatest : latestManual (b.items ++ [{ m with seq := b.nextSeq + 1 }]) =
        some { m with seq := b.nextSeq + 1 } := by
      unfold latestManual
      apply pick_append_dominant
      · simp [hk]
      · intro y hy _
        have := hle y hy
        simp; omega
    have hprot : b.nextSeq + 1 ∈ protectedSeqs b.cap (b.items ++ [{ m with seq := b.nextSeq + 1 }]) := by
      unfold protectedSeqs
      apply addProt_mono; apply addProt_mono
      rw [hlatest]; exact addProt_adds _ _ { m with seq := b.nextSeq + 1 } (by simpa using hcap)
    have hnd' : ((b.items ++ [{ m with seq := b.nextSeq + 1 }]).map Moment.seq).Nodup := by
      simp only [List.map_append, List.map_cons, List.map_nil]
      apply List.nodup_append.mpr
      refine ⟨hnd, by simp, ?_⟩
      intro a ha c hc
      simp at hc
      obtain ⟨x, hx, rfl⟩ := List.mem_map.mp ha
      have := hle x hx
      omega
    have hkept := eviction_never_drops_protected b.cap _ hnd' hover
      { m with seq := b.nextSeq + 1 } (by simp) hprot
    have hany : (evictOne b.cap (b.items ++ [{ m with seq := b.nextSeq + 1 }])).any
        (fun x => x.seq == b.nextSeq + 1) = true :=
      List.any_eq_true.mpr ⟨_, hkept, by simp⟩
    exact ⟨hany, hany⟩

end BotTheSpireSpec.FilmRoomBuffer
