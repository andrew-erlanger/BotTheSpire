namespace BotTheSpire.Protocol;

/// <summary>
/// Pure-C# canonical mirror of SpireNet / obs-schema-v1 Appendix A.1 <c>DecisionKind</c>
/// (zero Godot/MegaCrit runtime dependencies so Tier 1 xUnit tests can reflect over every
/// decision surface directly). Numeric values are protocol constants — do NOT renumber.
/// Kept strictly in lockstep with <c>SpireHost.Driver.DecisionKind</c> (via exhaustive compile-time
/// mapping in <c>TutorWhatIfController</c>) and <c>server/spire_lite/schema.py</c> (<c>Kind</c>).
/// </summary>
public enum DecisionKind
{
    None = 0,
    Map = 1,
    Combat = 2,
    CardSelect = 3,
    Reward = 4,
    CardReward = 5,
    Event = 6,
    Shop = 7,
    Rest = 8,
    Treasure = 9,
    Confirm = 10,
    Bundle = 11,
    Crystal = 12,
    Terminal = 13,
}

/// <summary>
/// Pure-C# canonical mirror of SpireNet / obs-schema-v1 Appendix A.2 <c>CardSelectKind</c>
/// (sub-kind of <see cref="DecisionKind.CardSelect"/>). Numeric values are protocol constants —
/// do NOT renumber. Kept strictly in lockstep with <c>SpireHost.Driver.CardSelectKind</c>
/// and <c>server/spire_lite/schema.py</c> (<c>CardSelectSub</c>).
/// </summary>
public enum CardSelectKind
{
    Unknown = 0,
    SimpleGrid = 1,
    SimpleGridRewards = 2,
    CombatPile = 3,
    Hand = 4,
    HandDiscard = 5,
    HandUpgrade = 6,
    DeckUpgrade = 7,
    DeckTransform = 8,
    DeckEnchant = 9,
    DeckRemoval = 10,
    DeckGeneric = 11,
    ChooseACard = 12,
}
