using System;
using System.Collections.Generic;

namespace BotTheSpire.Tutor;

/// <summary>
/// Exhaustive interactive STS2 decision surface taxonomy (12 constructors),
/// matching <c>formal/lean/BotTheSpireSpec/TutorSemantics.lean</c> bit-for-bit.
/// </summary>
public enum DecisionSurface
{
    CombatCard = 0,
    CombatTarget = 1,
    CardReward = 2,
    Rewards = 3,
    MapNode = 4,
    RestSite = 5,
    Shop = 6,
    DeckUpgrade = 7,
    DeckEnchant = 8,
    CombatPileSelect = 9,
    SimpleCardSelect = 10,
    EventAncient = 11,
}

/// <summary>Status returned by <see cref="TutorSemanticsPolicy.LookupDecisionSurface"/>.</summary>
public enum SurfaceLookupStatus
{
    Handled = 0,
    UnhandledGap = 1,
}

/// <summary>Fail-loud result of classifying an STS2 screen / overlay class name.</summary>
public readonly struct SurfaceLookupResult : IEquatable<SurfaceLookupResult>
{
    public SurfaceLookupStatus Status { get; init; }
    public DecisionSurface Surface { get; init; }
    public string OverlayName { get; init; }

    public bool IsHandled => Status == SurfaceLookupStatus.Handled;
    public bool IsGap => Status == SurfaceLookupStatus.UnhandledGap;

    public static SurfaceLookupResult Handled(DecisionSurface surface) => new SurfaceLookupResult
    {
        Status = SurfaceLookupStatus.Handled,
        Surface = surface,
        OverlayName = "",
    };

    public static SurfaceLookupResult UnhandledGap(string overlayName) => new SurfaceLookupResult
    {
        Status = SurfaceLookupStatus.UnhandledGap,
        Surface = default,
        OverlayName = overlayName ?? "",
    };

    public bool Equals(SurfaceLookupResult other) =>
        Status == other.Status
        && (Status == SurfaceLookupStatus.Handled
            ? Surface == other.Surface
            : string.Equals(OverlayName, other.OverlayName, StringComparison.Ordinal));

    public override bool Equals(object? obj) => obj is SurfaceLookupResult other && Equals(other);

    public override int GetHashCode() =>
        Status == SurfaceLookupStatus.Handled
            ? HashCode.Combine(Status, Surface)
            : HashCode.Combine(Status, OverlayName);
}

/// <summary>Multi-pick tutor state tracking remaining picks and legal remaining candidates.</summary>
public readonly struct MultiPickState : IEquatable<MultiPickState>
{
    public DecisionSurface Surface { get; init; }
    public int RemainingPicks { get; init; }
    public int LegalRemaining { get; init; }
    public bool TutorEnabled { get; init; }
    public bool SurfaceEnabled { get; init; }

    public bool Equals(MultiPickState other) =>
        Surface == other.Surface
        && RemainingPicks == other.RemainingPicks
        && LegalRemaining == other.LegalRemaining
        && TutorEnabled == other.TutorEnabled
        && SurfaceEnabled == other.SurfaceEnabled;

    public override bool Equals(object? obj) => obj is MultiPickState other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(Surface, RemainingPicks, LegalRemaining, TutorEnabled, SurfaceEnabled);
}

/// <summary>
/// Exhaustive player action kinds covered by the unified Mulligan intercept gate (10 constructors),
/// explicitly including co-op <see cref="RestSiteMendAlly"/>.
/// </summary>
public enum MulliganActionKind
{
    CombatCardPlay = 0,
    CombatPotion = 1,
    CombatEndTurn = 2,
    RestSiteSelf = 3,
    RestSiteMendAlly = 4,
    CardRewardPick = 5,
    RewardSkip = 6,
    MapNodePick = 7,
    EventChoice = 8,
    ShopPurchase = 9,
}

/// <summary>Outcome of evaluating <see cref="TutorSemanticsPolicy.EvalMulliganIntercept"/>.</summary>
public enum MulliganDecision
{
    Intercept = 0,
    Allow = 1,
}

/// <summary>
/// Pure-C# (zero Godot / STS2 / network dependencies) policy core matching
/// <c>formal/lean/BotTheSpireSpec/TutorSemantics.lean</c> bit-for-bit across all 5 proved invariants:
/// <list type="number">
///   <item>Hamilton largest-remainder conditional enemy-target normalization (<c>#106</c>)</item>
///   <item>Exhaustive 12-surface decision registry &amp; multi-pick non-blank guarantee (<c>#107/#108/#109</c>)</item>
///   <item>Unified 10-kind Mulligan intercept gate incl. <c>RestSiteMendAlly</c> (<c>#105</c>)</item>
///   <item>1-based display act number (<c>#110</c>)</item>
///   <item>HUD top-bar safe-zone Control Deck clamping (<c>#104</c>)</item>
/// </list>
/// </summary>
public static class TutorSemanticsPolicy
{
    /// <summary>Conservative upper bound (pp) for policy-only map-fork impact estimates (<c>#111</c>).</summary>
    public const float MaxPolicyOnlyMapDropPct = 8.5f;

    /// <summary>Default minimum top HUD bar clearance height (px) when live metrics are unavailable.</summary>
    public const int DefaultTopBarBottomY = 78;

    private static readonly (string Name, DecisionSurface Surface)[] KnownOverlayMappings =
    {
        ("NCombatRoom.Card",            DecisionSurface.CombatCard),
        ("CombatCard",                  DecisionSurface.CombatCard),
        ("NCombatRoom.Target",          DecisionSurface.CombatTarget),
        ("CombatTarget",                DecisionSurface.CombatTarget),
        ("NCardRewardSelectionScreen",  DecisionSurface.CardReward),
        ("NChooseACardSelectionScreen", DecisionSurface.CardReward),
        ("NRewardsScreen",              DecisionSurface.Rewards),
        ("NMapScreen",                  DecisionSurface.MapNode),
        ("NRestSiteRoom",               DecisionSurface.RestSite),
        ("NMerchantRoom",               DecisionSurface.Shop),
        ("NDeckUpgradeSelectScreen",    DecisionSurface.DeckUpgrade),
        ("NDeckEnchantSelectScreen",    DecisionSurface.DeckEnchant),
        ("NCombatPileCardSelectScreen", DecisionSurface.CombatPileSelect),
        ("NSimpleCardSelectScreen",     DecisionSurface.SimpleCardSelect),
        ("NDeckTransformSelectScreen",  DecisionSurface.SimpleCardSelect),
        ("NDeckCardSelectScreen",       DecisionSurface.SimpleCardSelect),
        ("NCardGridSelectionScreen",    DecisionSurface.SimpleCardSelect),
        ("NEventRoom",                  DecisionSurface.EventAncient),
        ("NEventLayout",                DecisionSurface.EventAncient),
        ("NAncientEventLayout",         DecisionSurface.EventAncient),
    };

    // =========================================================================
    //  1. Conditional Enemy-Target Normalization (#106 — TargetProbSpec)
    // =========================================================================

    private static bool BeatsRemainder(long[] rems, int a, int b)
    {
        long ra = (uint)a < (uint)rems.Length ? rems[a] : 0L;
        long rb = (uint)b < (uint)rems.Length ? rems[b] : 0L;
        return ra > rb || (ra == rb && a < b);
    }

    private static int RemainderRank(long[] rems, int i)
    {
        int rank = 0;
        for (int j = 0; j < rems.Length; j++)
        {
            if (BeatsRemainder(rems, j, i))
            {
                rank++;
            }
        }
        return rank;
    }

    /// <summary>
    /// Deterministic Hamilton (largest-remainder) apportionment of non-negative integer weights
    /// onto exact integer percentages summing to <c>100</c> (empty list returns empty array).
    /// Tie-breaks equal remainders by lower index; all-zero inputs fall back to uniform <c>1</c>s.
    /// Negative weights are clamped to <c>0</c> to match Lean's <c>Nat</c> domain.
    /// </summary>
    public static int[] NormalizeTargetPercents(IReadOnlyList<int>? weights)
    {
        if (weights == null || weights.Count == 0)
        {
            return Array.Empty<int>();
        }

        int n = weights.Count;
        long[] eff = new long[n];
        long sum = 0;
        for (int i = 0; i < n; i++)
        {
            long w = weights[i] > 0 ? weights[i] : 0L;
            eff[i] = w;
            sum += w;
        }

        if (sum == 0)
        {
            for (int i = 0; i < n; i++)
            {
                eff[i] = 1L;
            }
            sum = n;
        }

        long[] rems = new long[n];
        int[] bases = new int[n];
        int baseSum = 0;
        for (int i = 0; i < n; i++)
        {
            long scaled = eff[i] * 100L;
            int q = (int)(scaled / sum);
            bases[i] = q;
            rems[i] = scaled % sum;
            baseSum += q;
        }

        int deficit = 100 - baseSum;
        int[] result = new int[n];
        for (int i = 0; i < n; i++)
        {
            bool bumped = RemainderRank(rems, i) < deficit;
            result[i] = bases[i] + (bumped ? 1 : 0);
        }
        return result;
    }

    /// <summary>
    /// Unique winning gold target index: lowest-index <c>argmax</c> over raw weights
    /// (<c>null</c> iff <paramref name="weights"/> is null or empty).
    /// Matches Lean's <c>selectGoldTargetIndex</c> bit-for-bit.
    /// </summary>
    public static int? SelectGoldTargetIndex(IReadOnlyList<int>? percents, IReadOnlyList<int>? weights)
    {
        _ = percents;
        if (weights == null || weights.Count == 0)
        {
            return null;
        }

        int bestIdx = 0;
        int bestVal = weights[0] > 0 ? weights[0] : 0;
        for (int i = 1; i < weights.Count; i++)
        {
            int w = weights[i] > 0 ? weights[i] : 0;
            if (w > bestVal)
            {
                bestVal = w;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    /// <summary>
    /// Scales floating-point joint target probabilities (<c>0..1</c>) into basis points (<c>0..10000</c>),
    /// normalizes them via <see cref="NormalizeTargetPercents"/> to sum to exact <c>100</c>, and selects
    /// the unique gold winner via <see cref="SelectGoldTargetIndex"/>.
    /// </summary>
    public static void NormalizeAimedTargetProbs(
        IReadOnlyList<float>? rawJointProbs,
        out int[] weightsBps,
        out int[] conditionalPercents,
        out int? goldIndex)
    {
        if (rawJointProbs == null || rawJointProbs.Count == 0)
        {
            weightsBps = Array.Empty<int>();
            conditionalPercents = Array.Empty<int>();
            goldIndex = null;
            return;
        }

        int n = rawJointProbs.Count;
        weightsBps = new int[n];
        for (int i = 0; i < n; i++)
        {
            float p = rawJointProbs[i];
            float clamped = float.IsFinite(p) ? Math.Clamp(p, 0f, 1f) : 0f;
            weightsBps[i] = (int)MathF.Round(clamped * 10000f);
        }

        conditionalPercents = NormalizeTargetPercents(weightsBps);
        goldIndex = SelectGoldTargetIndex(conditionalPercents, weightsBps);
    }

    // =========================================================================
    //  2. Exhaustive Decision Surface Registry & Multi-Pick (#107/#108/#109)
    // =========================================================================

    /// <summary>
    /// Fail-loud overlay classifier: maps every known STS2 overlay/screen class name to
    /// <see cref="SurfaceLookupStatus.Handled"/> and every unknown name to
    /// <see cref="SurfaceLookupStatus.UnhandledGap"/>.
    /// </summary>
    public static SurfaceLookupResult LookupDecisionSurface(string? overlayName)
    {
        string key = overlayName ?? "";
        for (int i = 0; i < KnownOverlayMappings.Length; i++)
        {
            if (string.Equals(KnownOverlayMappings[i].Name, key, StringComparison.Ordinal))
            {
                return SurfaceLookupResult.Handled(KnownOverlayMappings[i].Surface);
            }
        }
        return SurfaceLookupResult.UnhandledGap(key);
    }

    /// <summary>Advance a multi-pick session by committing one pick (saturating at <c>0</c>).</summary>
    public static MultiPickState StepMultiPick(MultiPickState st) => new MultiPickState
    {
        Surface = st.Surface,
        RemainingPicks = st.RemainingPicks > 0 ? st.RemainingPicks - 1 : 0,
        LegalRemaining = st.LegalRemaining > 0 ? st.LegalRemaining - 1 : 0,
        TutorEnabled = st.TutorEnabled,
        SurfaceEnabled = st.SurfaceEnabled,
    };

    /// <summary>
    /// Number of active Tutor suggestions expected for <paramref name="st"/>:
    /// equals <c>LegalRemaining</c> whenever Tutor &amp; surface are enabled and both picks
    /// and legal options remain; <c>0</c> otherwise.
    /// </summary>
    public static int ExpectedSuggestionCount(MultiPickState st) =>
        st.TutorEnabled && st.SurfaceEnabled && st.RemainingPicks > 0 && st.LegalRemaining > 0
            ? st.LegalRemaining
            : 0;

    // =========================================================================
    //  3. Unified Mulligan Surface Coverage (#105 — MulliganSurfaceSpec)
    // =========================================================================

    /// <summary>
    /// Pure unified Mulligan gate: intercepts every <see cref="MulliganActionKind"/>
    /// (explicitly including <see cref="MulliganActionKind.RestSiteMendAlly"/>) when enabled,
    /// not already bypassed, and <c>regretBps &gt;= thresholdBps</c>.
    /// </summary>
    public static MulliganDecision EvalMulliganIntercept(
        bool mulliganEnabled,
        bool alreadyBypassed,
        MulliganActionKind kind,
        int regretBps,
        int thresholdBps)
    {
        _ = kind;
        int safeRegret = regretBps > 0 ? regretBps : 0;
        int safeThreshold = thresholdBps > 0 ? thresholdBps : 0;
        return mulliganEnabled && !alreadyBypassed && safeRegret >= safeThreshold
            ? MulliganDecision.Intercept
            : MulliganDecision.Allow;
    }

    // =========================================================================
    //  4. 1-Based Display Act Number (#110 — DisplayActSpec)
    // =========================================================================

    /// <summary>Converts STS2's 0-based internal <c>ActIndex</c> (<c>0,1,2,3</c>) to 1-based display act number.</summary>
    public static int DisplayActNumber(int zeroBasedActIndex)
    {
        int clamped = zeroBasedActIndex > 0 ? zeroBasedActIndex : 0;
        return clamped + 1;
    }

    // =========================================================================
    //  5. HUD Top-Bar Safe-Zone Clamping (#104 — HudSafeZoneSpec)
    // =========================================================================

    private static int ClampInt(int val, int lo, int hi)
    {
        if (val < lo) return lo;
        if (val > hi) return hi;
        return val;
    }

    /// <summary>
    /// Clamps a requested <c>(reqX, reqY)</c> Control Deck position strictly below STS2's top HUD bar
    /// (<c>[0, topBarBottomY]</c>) and inside the viewport margins.
    /// Negative dimension inputs are clamped to <c>0</c> to match Lean's <c>Nat</c> domain.
    /// </summary>
    public static (int X, int Y) ClampControlDeckPos(
        int viewportW,
        int viewportH,
        int topBarBottomY,
        int margin,
        int deckW,
        int deckH,
        int reqX,
        int reqY)
    {
        int vw = viewportW > 0 ? viewportW : 0;
        int vh = viewportH > 0 ? viewportH : 0;
        int tb = topBarBottomY > 0 ? topBarBottomY : 0;
        int m = margin > 0 ? margin : 0;
        int dw = deckW > 0 ? deckW : 0;
        int dh = deckH > 0 ? deckH : 0;

        int minX = m;
        int maxX = Math.Max(minX, vw - dw - m);
        int minY = tb + m;
        int maxY = Math.Max(minY, vh - dh - m);
        return (ClampInt(reqX, minX, maxX), ClampInt(reqY, minY, maxY));
    }

    // =========================================================================
    //  Policy-only estimate safety bound (#111 — BTS-4UHPE5)
    // =========================================================================

    /// <summary>
    /// Conservative impact estimate (percentage points) when only policy probabilities/logits exist
    /// and no calibrated <c>V(s)</c> win-rate delta is available. For <see cref="DecisionSurface.MapNode"/>,
    /// avoids multiplying raw <c>logitGap * 2.8</c> (which fabricated <c>-30.5pp</c> crashes on Act 1 forks)
    /// and bounds estimates cleanly to <c>[0, MaxPolicyOnlyMapDropPct]</c>.
    /// </summary>
    public static float EstimatePolicyOnlyMapDropPct(float chosenProb, float bestProb)
    {
        float safeBest = float.IsFinite(bestProb) ? Math.Clamp(bestProb, 0f, 1f) : 0f;
        float safeChosen = float.IsFinite(chosenProb) ? Math.Clamp(chosenProb, 0f, 1f) : 0f;
        if (safeBest <= 1e-5f || safeChosen >= safeBest - 1e-4f)
        {
            return 0f;
        }
        float ratio = Math.Clamp(safeChosen / safeBest, 0.01f, 1f);
        float est = -MathF.Log(ratio) * 1.6f;
        return Math.Clamp(est, 0f, MaxPolicyOnlyMapDropPct);
    }
}
