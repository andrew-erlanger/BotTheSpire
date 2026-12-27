using System;
using System.Threading;
using System.Threading.Tasks;

namespace BotTheSpire.Tutor;

public enum TutorDecisionKind
{
    CombatPlayCard,
    CombatEndTurn,
    CardReward,
    RestSite,
    Event,
    Map,
    Shop,
    Relic,
    CardSelect,
    Bundle,
}

public enum HoverWhisperTier
{
    None,
    GmPick,
    CloseAlternative,
    Blunder,
}

/// <summary>
/// Instant (&lt; 0.1 ms) over-the-shoulder hover evaluation displayed by <c>TutorWhisperOverlay</c>
/// across all 8 STS2 decision surfaces.
/// </summary>
public readonly struct HoverWhisperVerdict
{
    public HoverWhisperTier Tier { get; init; }
    public string SurfaceName { get; init; }
    public string Header { get; init; }
    public string Body { get; init; }
    public string CacheKey { get; init; }
    public TutorCritiqueContext? Context { get; init; }
}

/// <summary>
/// Immutable, main-thread-captured tactical snapshot passed to any <see cref="ITutorExplainer"/>
/// (instant built-in <see cref="LocalTacticalExplainer"/>, optional War Room SpireScribe HTTP upgrade,
/// or future offline SmolLM2-135M SpireGPT engine).
/// </summary>
public sealed class TutorCritiqueContext
{
    public bool IsActiveHint { get; init; }
    public bool IsHoverComparison { get; init; }
    public TutorDecisionKind Kind { get; init; }
    public int Act { get; init; }
    public int Floor { get; init; }
    public int RoundNumber { get; init; }
    public int Seat { get; init; }
    public string CharacterEntry { get; init; } = "IRONCLAD";

    public string HumanActionLabel { get; init; } = "";
    public string GmActionLabel { get; init; } = "";
    public string ThirdActionLabel { get; init; } = "";
    public int HumanActionRow { get; init; } = -1;
    public int GmActionRow { get; init; } = -1;

    public float HumanProb { get; init; }
    public float GmProb { get; init; }
    public float ThirdProb { get; init; }
    public float LogitGap { get; init; }
    public bool HasLogitGap { get; init; }
    public float EstimatedPwinDropPct { get; init; }
    public float CalibratedPwin { get; init; } = -1f; // 0..1 calibrated pwin, or < 0 if unavailable

    // Combat grounded facts
    public int PlayerHp { get; init; }
    public int PlayerMaxHp { get; init; }
    public int PlayerBlock { get; init; }
    public int PlayerEnergy { get; init; }
    public int IncomingDamage { get; init; }
    public int UnblockedIncomingDamage { get; init; }
    public int AliveEnemies { get; init; }

    public string HumanCardId { get; init; } = "";
    public string HumanCardTitle { get; init; } = "";
    public bool HumanCardIsAttack { get; init; }
    public bool HumanCardGainsBlock { get; init; }
    public int HumanCardCost { get; init; }
    public string HumanTargetName { get; init; } = "";
    public int HumanTargetHp { get; init; }

    public string GmCardId { get; init; } = "";
    public string GmCardTitle { get; init; } = "";
    public bool GmCardIsAttack { get; init; }
    public bool GmCardIsSkill { get; init; }
    public bool GmCardIsPower { get; init; }
    public bool GmCardGainsBlock { get; init; }
    public bool GmCardAppliesVulnerable { get; init; }
    public bool GmCardAppliesWeak { get; init; }
    public int GmCardCost { get; init; }
    public bool GmIsEndTurn { get; init; }
    public bool GmIsPotion { get; init; }
    public string GmTargetName { get; init; } = "";
    public int GmTargetHp { get; init; }
    public bool GmTargetHasVulnerable { get; init; }

    // Card reward grounded facts
    public bool HumanIsSkip { get; init; }
    public bool GmIsSkip { get; init; }
    public string HumanCardRarity { get; init; } = "";
    public string GmCardRarity { get; init; } = "";
    public string HumanCardType { get; init; } = "";
    public string GmCardType { get; init; } = "";
    public int DeckSize { get; init; }

    // Rest site grounded facts
    public string HumanOptionId { get; init; } = "";
    public string GmOptionId { get; init; } = "";
    public int UpgradableCardCount { get; init; }
    public string LowestAllyName { get; init; } = "";
    public float LowestAllyHpPct { get; init; } = 100f;

    // Shared economy / squad context (Event, Map, Shop)
    public int PlayerGold { get; init; }
    public float SquadAvgHpPct { get; init; } = 100f;

    // Event / Neow grounded facts
    public string EventTitle { get; init; } = "";
    public bool IsNeowEvent { get; init; }
    public string HumanOptionDesc { get; init; } = "";
    public string GmOptionDesc { get; init; } = "";
    public bool HumanWillKillPlayer { get; init; }

    // Map Pathing & Drawn-Route Coach grounded facts
    public string HumanMapRoomType { get; init; } = "";
    public string GmMapRoomType { get; init; } = "";
    public bool IsDrawnRouteCoach { get; init; }
    public int TracedElites { get; init; }
    public int TracedBurningElites { get; init; }
    public int TracedCampfires { get; init; }
    public int TracedShops { get; init; }
    public string TracedRouteSummary { get; init; } = "";
    public string HumanRouteSummary { get; init; } = "";
    public string GmRouteSummary { get; init; } = "";
    public bool GmRouteHasShop { get; init; }

    // Merchant Shop grounded facts
    public int HumanItemCost { get; init; }
    public int GmItemCost { get; init; }
    public string HumanItemCategory { get; init; } = "";
    public string GmItemCategory { get; init; } = "";
    public bool GmIsSaveGold { get; init; }

    // Surface 7: Boss & Treasure Chest Relic grounded facts
    public string HumanRelicTitle { get; init; } = "";
    public string GmRelicTitle { get; init; } = "";
    public string HumanRelicRarity { get; init; } = "";
    public string GmRelicRarity { get; init; } = "";
    public string HumanRelicDesc { get; init; } = "";
    public string GmRelicDesc { get; init; } = "";
    public bool IsBossOrChooseRelic { get; init; }
    public int RelicCount { get; init; }

    // Surface 8: Card Selection grounded facts (Smith Upgrade, Removal, Discard, CombatPile, ChooseACard, Enchant)
    public string CardSelectKindName { get; init; } = "";
    public bool CardSelectIsRemoval { get; init; }
    public bool CardSelectIsUpgrade { get; init; }
    public bool CardSelectIsDiscard { get; init; }
    public bool CardSelectIsEnchant { get; init; }
    public bool CardSelectIsChooseACard { get; init; }
    public int SelectedSoFarCount { get; init; }
    public int RequiredSelectCount { get; init; }

    // Surface 9: Card Bundle / Pack Selection grounded facts (Neow & Event NChooseABundleSelectionScreen)
    public string HumanBundleCardsSummary { get; init; } = "";
    public string GmBundleCardsSummary { get; init; } = "";
    public string ThirdBundleCardsSummary { get; init; } = "";
    public int HumanBundleCardCount { get; init; }
    public int GmBundleCardCount { get; init; }
    public int HumanBundleAttacks { get; init; }
    public int HumanBundleSkills { get; init; }
    public int HumanBundlePowers { get; init; }
    public float HumanBundleAvgCost { get; init; }
    public int GmBundleAttacks { get; init; }
    public int GmBundleSkills { get; init; }
    public int GmBundlePowers { get; init; }
    public float GmBundleAvgCost { get; init; }
    public bool BundleCanSkip { get; init; }

    // Co-op squad synergy context (0 in 1P solo)
    public int CoopAllyCount { get; init; }
    public int CoopAlliesWithAttacks { get; init; }
    public bool CoopAlliesHaveDebuffs { get; init; }
}

/// <summary>
/// Read-only Grandmaster hint snapshot returned by <see cref="TutorWhatIfController.EvaluateCurrentScreenForHint"/>
/// across all 8 SpireNet decision surfaces (Combat, CardReward, RestSite, Event/Neow, Map, Shop, Relic, CardSelect).
/// </summary>
public sealed class TutorHintSnapshot
{
    public TutorDecisionKind Kind { get; init; }
    public string ScreenLabel { get; init; } = "";
    public string BestActionLabel { get; init; } = "";
    public string? RunnerUpActionLabel { get; init; }
    public float BestActionProb { get; init; }
    public float RunnerUpProb { get; init; }
    public float CalibratedPwin { get; init; } = -1f;
    public string InstantSummary { get; init; } = "";
    public TutorCritiqueContext CritiqueContext { get; init; } = null!;
    public Action? ExecuteBestAction { get; init; }
    public Func<bool>? IsContextStillValid { get; init; }
}

public readonly struct TutorExplanation
{
    public string Text { get; init; }
    public string Source { get; init; }
    public bool IsAsyncUpgrade { get; init; }
}

/// <summary>
/// Swappable Grandmaster explanation backend.
/// Ships with <see cref="LocalTacticalExplainer"/> (instant grounded heuristics + optional non-blocking
/// localhost War Room SpireScribe upgrade) so offline <c>SpireGPT</c> (<c>SmolLM2-135M</c>) drops straight in later
/// with zero UI refactor.
/// </summary>
public interface ITutorExplainer
{
    string Name { get; }

    /// <summary>Instant (&lt; 0.1 ms) synchronous grounded explanation shown immediately on critique open.</summary>
    TutorExplanation ExplainInstant(TutorCritiqueContext ctx);

    /// <summary>Optional non-blocking upgrade (e.g. local War Room SpireScribe or offline SpireGPT LLM).</summary>
    Task<TutorExplanation?> TryUpgradeAsync(TutorCritiqueContext ctx, CancellationToken ct);
}
