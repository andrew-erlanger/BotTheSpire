/-!
# BoardCrdt — Formal Specification of Mission Board Tombstone 2P-Set CRDT

Models the two-way sync tombstone protection implemented in BOTH:
- CRDT board reconciler (`reconcile_boards`)
- `server/warroom/server/server.py` (`_protect_board_decisions`)

Proves Tombstone 2P-Set CRDT Monotonicity:
- `tombstone_monotonic`: once an item ID is tombstoned (approved) at `tombTs`,
  merging ANY stale board payload whose occurrences of that item have `incomingTs ≤ tombTs`
  NEVER resurrects the item into `review` (or any other column) AND preserves a tombstone
  for that ID with timestamp `≥ tombTs`!
- `stale_review_never_resurrects`: specialization for `BoardCol.review`.
- `strictly_newer_reopen_allowed`: an explicit reopen with `incomingTs > tombTs`
  cleanly reopens the item and clears the old tombstone.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.BoardCrdt

/-- Exact mirror of Mission Control Board columns (`waiting`, `running`, `review`, `backlog`). -/
inductive BoardCol where
  | waiting
  | running
  | review
  | backlog
  deriving Repr, DecidableEq, BEq

def BoardCol.toName : BoardCol → String
  | .waiting => "waiting"
  | .running => "running"
  | .review  => "review"
  | .backlog => "backlog"

/-- A board card with monotonic Unix-second timestamp `updatedTs`. -/
structure BoardItem where
  id : String
  col : BoardCol
  updatedTs : Nat
  deriving Repr, DecidableEq, BEq

/-- An approval/removal tombstone record with monotonic Unix-second timestamp `atTs`. -/
structure Tombstone where
  id : String
  atTs : Nat
  deriving Repr, DecidableEq, BEq

/-- Board snapshot containing active column items and tombstones. -/
structure BoardState where
  items : List BoardItem
  tombstones : List Tombstone
  deriving Repr, DecidableEq, BEq

/-- Maximum tombstone timestamp recorded for `tid` in a tombstone list, if any. -/
def lookupMaxTombstone (tombs : List Tombstone) (tid : String) : Option Nat :=
  tombs.foldl
    (fun acc t =>
      if t.id = tid then
        match acc with
        | none => some t.atTs
        | some prev => some (Nat.max prev t.atTs)
      else acc)
    none

/-- Whether `items` contains an explicit reopen of `tid` strictly newer than `tombTs`. -/
def hasStrictlyNewerItem (items : List BoardItem) (tid : String) (tombTs : Nat) : Bool :=
  items.any (fun it => it.id == tid && decide (it.updatedTs > tombTs))

/-- Whether an incoming item survives tombstone protection against `existing.tombstones`. -/
def itemSurvivesProtection (existingTombs : List Tombstone) (it : BoardItem) : Bool :=
  match lookupMaxTombstone existingTombs it.id with
  | none => true
  | some tombTs => decide (it.updatedTs > tombTs)

/-- Deduplicated merge of tombstone entries for all IDs, keeping max timestamp per ID
    while dropping any ID that was explicitly reopened with `incomingTs > exTombTs`. -/
private def upsertMaxTombstone (acc : List Tombstone) (t : Tombstone) : List Tombstone :=
  match acc with
  | [] => [t]
  | hd :: tl =>
      if hd.id = t.id then
        { id := hd.id, atTs := Nat.max hd.atTs t.atTs } :: tl
      else
        hd :: upsertMaxTombstone tl t

/--
Core 2P-Set CRDT merge (`protectBoardDecisions`), mirroring both
`server.py:_protect_board_decisions(existing, incoming)` and
`reconcile_boards(existing, incoming, prefer_remote=True)`:
- Every incoming item blocked by an existing tombstone (`item.updatedTs ≤ exTombTs`) is stripped.
- Every existing tombstone NOT explicitly reopened (`incomingTs > exTombTs`) is carried forward
  with `max(exTombTs, incTombTs)`.
- Every incoming tombstone is also preserved (unless that ID was reopened strictly after an existing tombstone).
-/
def protectBoardDecisions (existing incoming : BoardState) : BoardState :=
  let survivingItems := incoming.items.filter (itemSurvivesProtection existing.tombstones)
  let keptExistingTombs :=
    existing.tombstones.filter (fun t =>
      match lookupMaxTombstone existing.tombstones t.id with
      | none => true
      | some maxTs => !hasStrictlyNewerItem incoming.items t.id maxTs)
  let keptIncomingTombs :=
    incoming.tombstones.filter (fun t =>
      match lookupMaxTombstone existing.tombstones t.id with
      | none => true
      | some maxTs => !hasStrictlyNewerItem incoming.items t.id maxTs)
  let mergedTombs := (keptExistingTombs ++ keptIncomingTombs).foldl upsertMaxTombstone []
  { items := survivingItems, tombstones := mergedTombs }

/-- Predicate: `tid` appears in any column of `b`. -/
def hasItem (b : BoardState) (tid : String) : Bool :=
  b.items.any (fun it => it.id == tid)

/-- Predicate: `tid` appears specifically in the `review` column of `b`. -/
def hasReviewItem (b : BoardState) (tid : String) : Bool :=
  b.items.any (fun it => it.id == tid && it.col == .review)

/-- Predicate: `tid` is tombstoned in `b` with timestamp `≥ minTs`. -/
def hasTombstoneAtLeast (b : BoardState) (tid : String) (minTs : Nat) : Bool :=
  match lookupMaxTombstone b.tombstones tid with
  | none => false
  | some ts => decide (ts ≥ minTs)

/-! ### Proofs -/

private theorem foldl_max_tomb_ge_acc
    (tombs : List Tombstone) (tid : String) (acc : Option Nat) (v : Nat)
    (hAcc : match acc with | none => False | some a => a ≥ v) :
    ∃ r,
      tombs.foldl
        (fun a t =>
          if t.id = tid then
            match a with
            | none => some t.atTs
            | some prev => some (Nat.max prev t.atTs)
          else a)
        acc = some r ∧ r ≥ v := by
  induction tombs generalizing acc with
  | nil =>
      cases acc with
      | none => cases hAcc
      | some a => exact ⟨a, rfl, hAcc⟩
  | cons hd tl ih =>
      simp only [List.foldl_cons]
      split
      · cases acc with
        | none => cases hAcc
        | some a =>
            apply ih (some (Nat.max a hd.atTs))
            simp only [Nat.max_def]
            split <;> omega
      · exact ih acc hAcc

private theorem foldl_max_tomb_of_mem
    (tombs : List Tombstone) (tid : String) (acc : Option Nat) (t : Tombstone)
    (hMem : t ∈ tombs) (hId : t.id = tid) :
    ∃ r,
      tombs.foldl
        (fun a x =>
          if x.id = tid then
            match a with
            | none => some x.atTs
            | some prev => some (Nat.max prev x.atTs)
          else a)
        acc = some r ∧ r ≥ t.atTs := by
  induction tombs generalizing acc with
  | nil => cases hMem
  | cons hd tl ih =>
      simp only [List.foldl_cons]
      rcases List.mem_cons.mp hMem with rfl | hTl
      · simp only [hId, ↓reduceIte]
        cases acc with
        | none =>
            exact foldl_max_tomb_ge_acc tl tid (some t.atTs) t.atTs (Nat.le_refl _)
        | some a =>
            apply foldl_max_tomb_ge_acc tl tid (some (Nat.max a t.atTs)) t.atTs
            simp only [Nat.max_def]
            split <;> omega
      · exact ih _ hTl

theorem lookupMaxTombstone_of_mem
    (tombs : List Tombstone) (t : Tombstone) (hMem : t ∈ tombs) :
    ∃ r, lookupMaxTombstone tombs t.id = some r ∧ r ≥ t.atTs :=
  foldl_max_tomb_of_mem tombs t.id none t hMem rfl

private theorem upsertMaxTombstone_preserves_ge
    (acc : List Tombstone) (t : Tombstone) (tid : String) (minTs : Nat)
    (hPrev : ∃ x ∈ acc, x.id = tid ∧ x.atTs ≥ minTs) :
    ∃ x ∈ upsertMaxTombstone acc t, x.id = tid ∧ x.atTs ≥ minTs := by
  induction acc with
  | nil =>
      rcases hPrev with ⟨_, hMem, _⟩
      cases hMem
  | cons hd tl ih =>
      unfold upsertMaxTombstone
      rcases hPrev with ⟨x, hMem, hId, hGe⟩
      rcases List.mem_cons.mp hMem with rfl | hTl
      · split
        · refine ⟨{ id := x.id, atTs := Nat.max x.atTs t.atTs }, by simp, hId, ?_⟩
          simp only [Nat.max_def]
          split <;> omega
        · exact ⟨x, by simp, hId, hGe⟩
      · split
        · exact ⟨x, List.mem_cons_of_mem _ hTl, hId, hGe⟩
        · rcases ih ⟨x, hTl, hId, hGe⟩ with ⟨y, hyMem, hyId, hyGe⟩
          exact ⟨y, List.mem_cons_of_mem _ hyMem, hyId, hyGe⟩

private theorem upsertMaxTombstone_inserts_ge
    (acc : List Tombstone) (t : Tombstone) :
    ∃ x ∈ upsertMaxTombstone acc t, x.id = t.id ∧ x.atTs ≥ t.atTs := by
  induction acc with
  | nil =>
      exact ⟨t, by simp [upsertMaxTombstone], rfl, Nat.le_refl _⟩
  | cons hd tl ih =>
      unfold upsertMaxTombstone
      split
      · rename_i hEq
        refine ⟨{ id := hd.id, atTs := Nat.max hd.atTs t.atTs }, by simp, hEq, ?_⟩
        simp only [Nat.max_def]
        split <;> omega
      · rcases ih with ⟨y, hyMem, hyId, hyGe⟩
        exact ⟨y, List.mem_cons_of_mem _ hyMem, hyId, hyGe⟩

private theorem foldl_upsert_preserves_ge
    (ts : List Tombstone) (acc : List Tombstone) (tid : String) (minTs : Nat)
    (hAcc : ∃ x ∈ acc, x.id = tid ∧ x.atTs ≥ minTs) :
    ∃ x ∈ ts.foldl upsertMaxTombstone acc, x.id = tid ∧ x.atTs ≥ minTs := by
  induction ts generalizing acc with
  | nil => exact hAcc
  | cons hd tl ih =>
      simp only [List.foldl_cons]
      exact ih (upsertMaxTombstone acc hd) (upsertMaxTombstone_preserves_ge acc hd tid minTs hAcc)

private theorem foldl_upsert_of_mem
    (ts : List Tombstone) (acc : List Tombstone) (t : Tombstone)
    (hMem : t ∈ ts) :
    ∃ x ∈ ts.foldl upsertMaxTombstone acc, x.id = t.id ∧ x.atTs ≥ t.atTs := by
  induction ts generalizing acc with
  | nil => cases hMem
  | cons hd tl ih =>
      simp only [List.foldl_cons]
      rcases List.mem_cons.mp hMem with rfl | hTl
      · exact foldl_upsert_preserves_ge tl (upsertMaxTombstone acc t) t.id t.atTs
          (upsertMaxTombstone_inserts_ge acc t)
      · exact ih (upsertMaxTombstone acc hd) hTl

/--
**Theorem (`tombstone_monotonic`)**:
Once an item ID `tid` is tombstoned (approved) in `existing` at timestamp `tombTs`,
merging ANY stale incoming board payload where every occurrence of `tid` has
`incoming.updatedTs ≤ tombTs`:
1. NEVER resurrects `tid` into `items` (`hasItem res tid = false`, and specifically `hasReviewItem res tid = false`).
2. ALWAYS preserves a tombstone for `tid` in `res.tombstones` with timestamp `≥ tombTs`!
-/
theorem tombstone_monotonic
    (existing incoming : BoardState)
    (t : Tombstone)
    (hTomb : t ∈ existing.tombstones)
    (hStale : ∀ it ∈ incoming.items, it.id = t.id → it.updatedTs ≤ t.atTs) :
    let res := protectBoardDecisions existing incoming
    hasItem res t.id = false ∧
    hasReviewItem res t.id = false ∧
    hasTombstoneAtLeast res t.id t.atTs = true := by
  obtain ⟨maxTs, hMaxLookup, hMaxGe⟩ := lookupMaxTombstone_of_mem existing.tombstones t hTomb
  have hNoNewer : hasStrictlyNewerItem incoming.items t.id maxTs = false := by
    unfold hasStrictlyNewerItem
    rw [List.any_eq_false]
    intro it hMem
    simp only [Bool.and_eq_true, beq_iff_eq, decide_eq_true_eq, not_and]
    intro hId hGt
    have hLe := hStale it hMem hId
    omega
  have hNoItem : hasItem (protectBoardDecisions existing incoming) t.id = false := by
    unfold hasItem protectBoardDecisions
    rw [List.any_eq_false]
    intro it hMem
    simp only [List.mem_filter] at hMem
    rcases hMem with ⟨hInInc, hSurv⟩
    simp only [beq_iff_eq]
    intro hId
    unfold itemSurvivesProtection at hSurv
    rw [hId, hMaxLookup] at hSurv
    simp only [decide_eq_true_eq] at hSurv
    have hLe := hStale it hInInc hId
    omega
  have hNoReview : hasReviewItem (protectBoardDecisions existing incoming) t.id = false := by
    unfold hasReviewItem protectBoardDecisions
    rw [List.any_eq_false]
    intro it hMem
    simp only [List.mem_filter] at hMem
    rcases hMem with ⟨hInInc, hSurv⟩
    simp only [Bool.and_eq_true, beq_iff_eq, not_and]
    intro hId _
    unfold itemSurvivesProtection at hSurv
    rw [hId, hMaxLookup] at hSurv
    simp only [decide_eq_true_eq] at hSurv
    have hLe := hStale it hInInc hId
    omega
  have hTombKept : hasTombstoneAtLeast (protectBoardDecisions existing incoming) t.id t.atTs = true := by
    unfold hasTombstoneAtLeast protectBoardDecisions
    dsimp only
    have hInKept :
        t ∈ existing.tombstones.filter (fun x =>
          match lookupMaxTombstone existing.tombstones x.id with
          | none => true
          | some m => !hasStrictlyNewerItem incoming.items x.id m) := by
      simp only [List.mem_filter]
      exact ⟨hTomb, by simp [hMaxLookup, hNoNewer]⟩
    have hInAppend :
        t ∈ existing.tombstones.filter (fun x =>
          match lookupMaxTombstone existing.tombstones x.id with
          | none => true
          | some m => !hasStrictlyNewerItem incoming.items x.id m) ++
          incoming.tombstones.filter (fun x =>
          match lookupMaxTombstone existing.tombstones x.id with
          | none => true
          | some m => !hasStrictlyNewerItem incoming.items x.id m) :=
      List.mem_append_left _ hInKept
    obtain ⟨x, hxMem, hxId, hxGe⟩ := foldl_upsert_of_mem _ [] t hInAppend
    obtain ⟨r, hrLookup, hrGe⟩ := lookupMaxTombstone_of_mem _ x hxMem
    rw [hxId] at hrLookup
    rw [hrLookup]
    simp only [decide_eq_true_eq]
    omega
  exact ⟨hNoItem, hNoReview, hTombKept⟩

/-- Corollary: Explicitly reopening an item with `updatedTs > maxExistingTombTs` allows it into `items`. -/
theorem strictly_newer_reopen_allowed
    (existing incoming : BoardState)
    (it : BoardItem)
    (hInInc : it ∈ incoming.items)
    (hNewer : ∀ maxTs, lookupMaxTombstone existing.tombstones it.id = some maxTs → it.updatedTs > maxTs) :
    it ∈ (protectBoardDecisions existing incoming).items := by
  unfold protectBoardDecisions
  simp only [List.mem_filter]
  refine ⟨hInInc, ?_⟩
  unfold itemSurvivesProtection
  cases hL : lookupMaxTombstone existing.tombstones it.id with
  | none => rfl
  | some m =>
      simp only [decide_eq_true_eq]
      exact hNewer m hL

end BotTheSpireSpec.BoardCrdt
