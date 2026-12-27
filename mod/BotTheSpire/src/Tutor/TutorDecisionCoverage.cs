using System;
using System.Collections.Generic;
using BotTheSpire.Protocol;

namespace BotTheSpire.Tutor;

/// <summary>
/// Canonical evaluation surfaces wired into <see cref="TutorWhatIfController"/>.
/// Shared pure-C# enum (zero Godot/MegaCrit runtime dependencies) so both production
/// <c>TutorWhatIfController</c> and offline Tier 1 contract tests compile against the exact
/// same enum without drift.
/// </summary>
public enum EvalSurface
{
    None = 0,
    Combat = 1,
    CardReward = 2,
    RestSite = 3,
    Event = 4,
    Map = 5,
    Shop = 6,
    Relic = 7,
    CardSelect = 8,
    Bundle = 9,
}

/// <summary>
/// Canonical mapping record linking a SpireNet <see cref="DecisionKind"/> to its live
/// <see cref="TutorWhatIfController"/> <see cref="EvalSurface"/> and <see cref="TutorDecisionKind"/>(s).
/// </summary>
public sealed class DecisionCoverageEntry
{
    public DecisionKind Decision { get; init; }
    public EvalSurface Surface { get; init; }
    public IReadOnlyList<TutorDecisionKind> TutorKinds { get; init; } = Array.Empty<TutorDecisionKind>();
    public string HandlerNote { get; init; } = "";
}

/// <summary>
/// Explicit documented exemption for a SpireNet decision or card-select kind that does NOT
/// map to a Live Tutor / Golf strategic surface. Every exemption requires a non-empty reason
/// so new protocol surfaces can never be silently dropped.
/// </summary>
public sealed class ExemptWithReason
{
    public string Reason { get; init; } = "";
}

/// <summary>
/// Canonical SpireNet ↔ Tutor coverage table (zero Godot/MegaCrit dependencies).
/// Single source of truth for:
///   1. Which <see cref="DecisionKind"/> values are wired into <see cref="TutorWhatIfController"/>
///      vs. explicitly exempted with a documented reason (<see cref="ExemptWithReason"/>).
///   2. Which <see cref="CardSelectKind"/> sub-kinds are wired into <see cref="EvalSurface.CardSelect"/>
///      and their canonical user-facing display labels (used directly by <c>TutorWhatIfController</c>).
///   3. Bidirectional verification across <see cref="DecisionKind"/>, <see cref="CardSelectKind"/>,
///      <see cref="EvalSurface"/>, and <see cref="TutorDecisionKind"/> enforced by CI.
/// </summary>
public static class TutorDecisionCoverage
{
    /// <summary>
    /// All 9 SpireNet decision surfaces actively evaluated, intercepted, and explained by
    /// <see cref="TutorWhatIfController"/> (Live Tutor + Golf Mode + Hover Whisper).
    /// </summary>
    public static readonly IReadOnlyDictionary<DecisionKind, DecisionCoverageEntry> HandledDecisions =
        new Dictionary<DecisionKind, DecisionCoverageEntry>
        {
            [DecisionKind.Combat] = new DecisionCoverageEntry
            {
                Decision = DecisionKind.Combat,
                Surface = EvalSurface.Combat,
                TutorKinds = new[] { TutorDecisionKind.CombatPlayCard, TutorDecisionKind.CombatEndTurn },
                HandlerNote = "CardModel.TryManualPlay + NEndTurnButton.CallReleaseLogic + Hover Whisper + Move Badges",
            },
            [DecisionKind.CardReward] = new DecisionCoverageEntry
            {
                Decision = DecisionKind.CardReward,
                Surface = EvalSurface.CardReward,
                TutorKinds = new[] { TutorDecisionKind.CardReward },
                HandlerNote = "NCardRewardSelectionScreen.SelectCard + OnAlternateRewardSelected",
            },
            [DecisionKind.Rest] = new DecisionCoverageEntry
            {
                Decision = DecisionKind.Rest,
                Surface = EvalSurface.RestSite,
                TutorKinds = new[] { TutorDecisionKind.RestSite },
                HandlerNote = "RestSiteSynchronizer.ChooseLocalOption (Rest / Smith / Mend / etc.)",
            },
            [DecisionKind.Event] = new DecisionCoverageEntry
            {
                Decision = DecisionKind.Event,
                Surface = EvalSurface.Event,
                TutorKinds = new[] { TutorDecisionKind.Event },
                HandlerNote = "NEventRoom.OptionButtonClicked + EventSynchronizer.ChooseLocalOption (incl. Neow)",
            },
            [DecisionKind.Map] = new DecisionCoverageEntry
            {
                Decision = DecisionKind.Map,
                Surface = EvalSurface.Map,
                TutorKinds = new[] { TutorDecisionKind.Map },
                HandlerNote = "MapSelectionSynchronizer.OnLocalPlayerVotedFor + VoteForMapCoordAction + Drawn-Route Coach",
            },
            [DecisionKind.Shop] = new DecisionCoverageEntry
            {
                Decision = DecisionKind.Shop,
                Surface = EvalSurface.Shop,
                TutorKinds = new[] { TutorDecisionKind.Shop },
                HandlerNote = "MerchantSynchronizer.PurchaseLocalEntry + MerchantEntry.OnTryPurchaseWrapper",
            },
            [DecisionKind.Treasure] = new DecisionCoverageEntry
            {
                Decision = DecisionKind.Treasure,
                Surface = EvalSurface.Relic,
                TutorKinds = new[] { TutorDecisionKind.Relic },
                HandlerNote = "TreasureRoomRelicSynchronizer + NChooseARelicSelection relic draft",
            },
            [DecisionKind.CardSelect] = new DecisionCoverageEntry
            {
                Decision = DecisionKind.CardSelect,
                Surface = EvalSurface.CardSelect,
                TutorKinds = new[] { TutorDecisionKind.CardSelect },
                HandlerNote = "NDeckUpgrade/Removal/Transform/Enchant/SimpleGrid/Hand/ChooseACard selection screens",
            },
            [DecisionKind.Bundle] = new DecisionCoverageEntry
            {
                Decision = DecisionKind.Bundle,
                Surface = EvalSurface.Bundle,
                TutorKinds = new[] { TutorDecisionKind.Bundle },
                HandlerNote = "NChooseABundleSelectionScreen (Surface 9: Neow / Event card-pack bundles)",
            },
        };

    /// <summary>
    /// Documented exemptions for SpireNet <see cref="DecisionKind"/> values that are NOT
    /// strategic Live Tutor / Golf surfaces. Any new <see cref="DecisionKind"/> not listed in
    /// <see cref="HandledDecisions"/> or here FAILS CI immediately!
    /// </summary>
    public static readonly IReadOnlyDictionary<DecisionKind, ExemptWithReason> ExemptDecisions =
        new Dictionary<DecisionKind, ExemptWithReason>
        {
            [DecisionKind.None] = new ExemptWithReason
            {
                Reason = "Protocol sentinel when no decision surface is active (main menu, animations, transitions).",
            },
            [DecisionKind.Reward] = new ExemptWithReason
            {
                Reason = "Post-combat take-all reward checklist (gold/potions/relics); strategic choices open CardReward or Relic surfaces.",
            },
            [DecisionKind.Confirm] = new ExemptWithReason
            {
                Reason = "Trivial single-button Proceed/Confirm interstitial with zero strategic branching.",
            },
            [DecisionKind.Crystal] = new ExemptWithReason
            {
                Reason = "Crystal Sphere 2D spatial divination minigame (outside standard card/node strategic Tutor surfaces).",
            },
            [DecisionKind.Terminal] = new ExemptWithReason
            {
                Reason = "Run-over terminal frame (victory/defeat); no active player decision remains.",
            },
        };

    /// <summary>
    /// All 12 active SpireNet <see cref="CardSelectKind"/> sub-kinds handled by
    /// <see cref="EvalSurface.CardSelect"/>, mapped to their canonical display labels.
    /// </summary>
    public static readonly IReadOnlyDictionary<CardSelectKind, string> HandledCardSelectKinds =
        new Dictionary<CardSelectKind, string>
        {
            [CardSelectKind.SimpleGrid] = "Card Select",
            [CardSelectKind.SimpleGridRewards] = "Card Select",
            [CardSelectKind.CombatPile] = "Pile Select",
            [CardSelectKind.Hand] = "Hand Select",
            [CardSelectKind.HandDiscard] = "Hand Discard",
            [CardSelectKind.HandUpgrade] = "Hand Upgrade",
            [CardSelectKind.DeckUpgrade] = "Smith Upgrade",
            [CardSelectKind.DeckTransform] = "Transform",
            [CardSelectKind.DeckEnchant] = "Enchant",
            [CardSelectKind.DeckRemoval] = "Card Removal",
            [CardSelectKind.DeckGeneric] = "Deck Select",
            [CardSelectKind.ChooseACard] = "Choose a Card",
        };

    /// <summary>
    /// Documented exemptions for <see cref="CardSelectKind"/> sentinel values.
    /// </summary>
    public static readonly IReadOnlyDictionary<CardSelectKind, ExemptWithReason> ExemptCardSelectKinds =
        new Dictionary<CardSelectKind, ExemptWithReason>
        {
            [CardSelectKind.Unknown] = new ExemptWithReason
            {
                Reason = "Protocol zero-value sentinel when no CardSelect sub-kind is active.",
            },
        };

    /// <summary>
    /// Canonical user-facing display label for a <see cref="CardSelectKind"/> (called directly by
    /// <c>TutorWhatIfController.FormatCardSelectKindName</c>).
    /// </summary>
    public static string FormatCardSelectKindName(CardSelectKind kind) =>
        HandledCardSelectKinds.TryGetValue(kind, out string? label) ? label : "Card Select";

    /// <summary>
    /// Resolves the canonical <see cref="EvalSurface"/> for a handled <see cref="DecisionKind"/>,
    /// or <see cref="EvalSurface.None"/> if exempt.
    /// </summary>
    public static EvalSurface ResolveEvalSurface(DecisionKind kind) =>
        HandledDecisions.TryGetValue(kind, out DecisionCoverageEntry? entry)
            ? entry.Surface
            : EvalSurface.None;
}
