/-!
# DecisionCoverage — Formal Specification of `SpireNetDecisionProtocol.cs` & `TutorDecisionCoverage.cs`

Models all 14 canonical SpireNet `DecisionKind` constructors, all 10 `EvalSurface` constructors,
and all 13 `CardSelectKind` constructors, proving exhaustiveness and mutual exclusion:
- `decision_kind_total_and_disjoint`: every `DecisionKind` is EITHER Handled OR Exempt
  (never both, never missing!).
- `card_select_kind_total_and_disjoint`: every `CardSelectKind` is EITHER Handled OR Exempt.
- `all_non_none_surfaces_covered`: every non-`None` `EvalSurface` is mapped from some `DecisionKind`.

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.DecisionCoverage

/-- Exact 14-constructor mirror of `BotTheSpire.Protocol.DecisionKind` (protocol IDs 0..13). -/
inductive DecisionKind where
  | None
  | Map
  | Combat
  | CardSelect
  | Reward
  | CardReward
  | Event
  | Shop
  | Rest
  | Treasure
  | Confirm
  | Bundle
  | Crystal
  | Terminal
  deriving Repr, DecidableEq, BEq

/-- Canonical protocol integer ID matching `SpireNetDecisionProtocol.cs`. -/
def DecisionKind.toId : DecisionKind → Nat
  | .None       => 0
  | .Map        => 1
  | .Combat     => 2
  | .CardSelect => 3
  | .Reward     => 4
  | .CardReward => 5
  | .Event      => 6
  | .Shop       => 7
  | .Rest       => 8
  | .Treasure   => 9
  | .Confirm    => 10
  | .Bundle     => 11
  | .Crystal    => 12
  | .Terminal   => 13

/-- Canonical C# enum name matching `DecisionKind`. -/
def DecisionKind.toName : DecisionKind → String
  | .None       => "None"
  | .Map        => "Map"
  | .Combat     => "Combat"
  | .CardSelect => "CardSelect"
  | .Reward     => "Reward"
  | .CardReward => "CardReward"
  | .Event      => "Event"
  | .Shop       => "Shop"
  | .Rest       => "Rest"
  | .Treasure   => "Treasure"
  | .Confirm    => "Confirm"
  | .Bundle     => "Bundle"
  | .Crystal    => "Crystal"
  | .Terminal   => "Terminal"

/-- Exhaustive ordered list of all 14 `DecisionKind` constructors. -/
def DecisionKind.all : List DecisionKind :=
  [ .None, .Map, .Combat, .CardSelect, .Reward, .CardReward, .Event
  , .Shop, .Rest, .Treasure, .Confirm, .Bundle, .Crystal, .Terminal ]

/-- Exact 10-constructor mirror of `BotTheSpire.Tutor.EvalSurface`. -/
inductive EvalSurface where
  | None
  | Combat
  | CardReward
  | RestSite
  | Event
  | Map
  | Shop
  | Relic
  | CardSelect
  | Bundle
  deriving Repr, DecidableEq, BEq

def EvalSurface.toName : EvalSurface → String
  | .None       => "None"
  | .Combat     => "Combat"
  | .CardReward => "CardReward"
  | .RestSite   => "RestSite"
  | .Event      => "Event"
  | .Map        => "Map"
  | .Shop       => "Shop"
  | .Relic      => "Relic"
  | .CardSelect => "CardSelect"
  | .Bundle     => "Bundle"

/-- Exact 13-constructor mirror of `BotTheSpire.Protocol.CardSelectKind` (protocol IDs 0..12). -/
inductive CardSelectKind where
  | Unknown
  | SimpleGrid
  | SimpleGridRewards
  | CombatPile
  | Hand
  | HandDiscard
  | HandUpgrade
  | DeckUpgrade
  | DeckTransform
  | DeckEnchant
  | DeckRemoval
  | DeckGeneric
  | ChooseACard
  deriving Repr, DecidableEq, BEq

def CardSelectKind.toId : CardSelectKind → Nat
  | .Unknown           => 0
  | .SimpleGrid        => 1
  | .SimpleGridRewards => 2
  | .CombatPile        => 3
  | .Hand              => 4
  | .HandDiscard       => 5
  | .HandUpgrade       => 6
  | .DeckUpgrade       => 7
  | .DeckTransform     => 8
  | .DeckEnchant       => 9
  | .DeckRemoval       => 10
  | .DeckGeneric       => 11
  | .ChooseACard       => 12

def CardSelectKind.toName : CardSelectKind → String
  | .Unknown           => "Unknown"
  | .SimpleGrid        => "SimpleGrid"
  | .SimpleGridRewards => "SimpleGridRewards"
  | .CombatPile        => "CombatPile"
  | .Hand              => "Hand"
  | .HandDiscard       => "HandDiscard"
  | .HandUpgrade       => "HandUpgrade"
  | .DeckUpgrade       => "DeckUpgrade"
  | .DeckTransform     => "DeckTransform"
  | .DeckEnchant       => "DeckEnchant"
  | .DeckRemoval       => "DeckRemoval"
  | .DeckGeneric       => "DeckGeneric"
  | .ChooseACard       => "ChooseACard"

def CardSelectKind.all : List CardSelectKind :=
  [ .Unknown, .SimpleGrid, .SimpleGridRewards, .CombatPile, .Hand, .HandDiscard
  , .HandUpgrade, .DeckUpgrade, .DeckTransform, .DeckEnchant, .DeckRemoval
  , .DeckGeneric, .ChooseACard ]

/-- Mirror of `TutorDecisionCoverage.HandledDecisions.ContainsKey`. -/
def isHandled : DecisionKind → Bool
  | .Combat     => true
  | .CardReward => true
  | .Rest       => true
  | .Event      => true
  | .Map        => true
  | .Shop       => true
  | .Treasure   => true
  | .CardSelect => true
  | .Bundle     => true
  | _           => false

/-- Mirror of `TutorDecisionCoverage.ExemptDecisions.ContainsKey`. -/
def isExempt : DecisionKind → Bool
  | .None     => true
  | .Reward   => true
  | .Confirm  => true
  | .Crystal  => true
  | .Terminal => true
  | _         => false

/-- Mirror of `TutorDecisionCoverage.ResolveEvalSurface`. -/
def resolveEvalSurface : DecisionKind → EvalSurface
  | .Combat     => .Combat
  | .CardReward => .CardReward
  | .Rest       => .RestSite
  | .Event      => .Event
  | .Map        => .Map
  | .Shop       => .Shop
  | .Treasure   => .Relic
  | .CardSelect => .CardSelect
  | .Bundle     => .Bundle
  | _           => .None

/-- Mirror of `TutorDecisionCoverage.HandledCardSelectKinds.ContainsKey`. -/
def isCardSelectHandled : CardSelectKind → Bool
  | .Unknown => false
  | _        => true

/-- Mirror of `TutorDecisionCoverage.ExemptCardSelectKinds.ContainsKey`. -/
def isCardSelectExempt : CardSelectKind → Bool
  | .Unknown => true
  | _        => false

/-- Mirror of `TutorDecisionCoverage.FormatCardSelectKindName`. -/
def formatCardSelectKindName : CardSelectKind → String
  | .Unknown           => "Card Select"
  | .SimpleGrid        => "Card Select"
  | .SimpleGridRewards => "Card Select"
  | .CombatPile        => "Pile Select"
  | .Hand              => "Hand Select"
  | .HandDiscard       => "Hand Discard"
  | .HandUpgrade       => "Hand Upgrade"
  | .DeckUpgrade       => "Smith Upgrade"
  | .DeckTransform     => "Transform"
  | .DeckEnchant       => "Enchant"
  | .DeckRemoval       => "Card Removal"
  | .DeckGeneric       => "Deck Select"
  | .ChooseACard       => "Choose a Card"

/--
**Theorem (`decision_kind_total_and_disjoint`)**:
Every `DecisionKind` constructor is EITHER in `Handled` OR in `Exempt`
(never both, never missing!).
-/
theorem decision_kind_total_and_disjoint (k : DecisionKind) :
    (isHandled k = true ∧ isExempt k = false) ∨
    (isHandled k = false ∧ isExempt k = true) := by
  cases k <;> decide

/-- A `DecisionKind` is handled iff `resolveEvalSurface k ≠ EvalSurface.None`. -/
theorem handled_iff_non_none_surface (k : DecisionKind) :
    isHandled k = true ↔ resolveEvalSurface k ≠ .None := by
  cases k <;> decide

/-- Every non-`None` `EvalSurface` is covered by at least one `DecisionKind`. -/
theorem all_non_none_surfaces_covered (s : EvalSurface) (h : s ≠ .None) :
    ∃ k : DecisionKind, resolveEvalSurface k = s := by
  cases s with
  | None       => exact absurd rfl h
  | Combat     => exact ⟨.Combat, rfl⟩
  | CardReward => exact ⟨.CardReward, rfl⟩
  | RestSite   => exact ⟨.Rest, rfl⟩
  | Event      => exact ⟨.Event, rfl⟩
  | Map        => exact ⟨.Map, rfl⟩
  | Shop       => exact ⟨.Shop, rfl⟩
  | Relic      => exact ⟨.Treasure, rfl⟩
  | CardSelect => exact ⟨.CardSelect, rfl⟩
  | Bundle     => exact ⟨.Bundle, rfl⟩

/-- Every `CardSelectKind` is EITHER Handled OR Exempt (never both, never missing!). -/
theorem card_select_kind_total_and_disjoint (c : CardSelectKind) :
    (isCardSelectHandled c = true ∧ isCardSelectExempt c = false) ∨
    (isCardSelectHandled c = false ∧ isCardSelectExempt c = true) := by
  cases c <;> decide

/-- Exact cardinality invariant: 14 total `DecisionKind`s = 9 handled + 5 exempt. -/
theorem decision_kind_counts :
    DecisionKind.all.length = 14 ∧
    (DecisionKind.all.filter isHandled).length = 9 ∧
    (DecisionKind.all.filter isExempt).length = 5 := by
  decide

/-- Every `DecisionKind` appears in `DecisionKind.all`. -/
theorem decision_kind_all_complete (k : DecisionKind) : k ∈ DecisionKind.all := by
  cases k <;> simp [DecisionKind.all]

end BotTheSpireSpec.DecisionCoverage
