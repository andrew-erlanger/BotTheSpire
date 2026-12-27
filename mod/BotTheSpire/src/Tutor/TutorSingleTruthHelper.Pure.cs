using System;
using System.Collections.Generic;
using BotTheSpire.Ui;

namespace BotTheSpire.Tutor;

/// <summary>
/// Authoritative source of the currently active Live Tutor evaluation snapshot.
/// Guarantees that while <c>NRewardsScreen</c> is active, stale prior <c>Combat</c> /
/// <c>CardReward</c> evaluations in <c>_cached</c> can NEVER bleed through to Dev API,
/// QA probes, or any consumer querying active Tutor state.
/// </summary>
public enum TutorActiveEvalSource : byte
{
    None = 0,
    StandardCached = 1,
    Rewards = 2,
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) single-source-of-truth helpers enforcing
/// Law 2 (<c>LAW2_SINGLE_TRUTH</c>): visual <c>★</c> pills rendered by
/// <see cref="AutopilotProbOverlay"/> and controller #1 ranking exposed by
/// <see cref="TutorWhatIfController"/> MUST always agree on active surface, canonical
/// group key, #1 action, and probability.
/// </summary>
public static class TutorSingleTruthHelper
{
    /// <summary>
    /// Selects which evaluation cache is authoritative right now.
    /// When <paramref name="rewardsScreenActive"/> is <c>true</c>, standard <c>_cached</c>
    /// (from prior Combat / CardReward / Map / etc.) is strictly suppressed so stale
    /// evaluations can NEVER bleed onto <c>NRewardsScreen</c>.
    /// </summary>
    public static TutorActiveEvalSource SelectActiveEvalSource(
        bool rewardsScreenActive,
        bool hasValidRewardsCache,
        bool hasValidStandardCache)
    {
        if (rewardsScreenActive)
        {
            return hasValidRewardsCache ? TutorActiveEvalSource.Rewards : TutorActiveEvalSource.None;
        }
        return hasValidStandardCache ? TutorActiveEvalSource.StandardCached : TutorActiveEvalSource.None;
    }

    /// <summary>
    /// Builds the canonical group key for an <c>NRewardsScreen</c> action:
    ///   - <c>Proceed</c> → <c>"LOOT:PROCEED"</c>
    ///   - Reward button with concrete STS2 type name → <c>"LOOT:{TYPE}:{index}"</c>
    ///     (distinct per button index so two <c>CardReward</c> or <c>GoldReward</c> buttons
    ///     never collapse together in <c>AutopilotProbOverlay</c>, while keeping the semantic
    ///     stem aligned with <c>DevUiSnapshotBuilder.DerivePillActionKey</c>!)
    ///   - Fallback → <c>"LOOT:{verb}:{index}"</c>
    /// </summary>
    public static string BuildRewardGroupKey(
        bool isProceed,
        string? rewardTypeName,
        int sourceIndex,
        string fallbackVerb)
    {
        if (isProceed) return "LOOT:PROCEED";
        if (!string.IsNullOrWhiteSpace(rewardTypeName))
        {
            return $"LOOT:{rewardTypeName.Trim().ToUpperInvariant()}:{sourceIndex}";
        }
        return $"LOOT:{fallbackVerb}:{sourceIndex}";
    }

    /// <summary>
    /// Canonical ranking shared identically by <see cref="AutopilotProbOverlay"/> and
    /// <see cref="TutorWhatIfController"/>:
    ///   - Campfire (<c>RestSite</c>) uses <see cref="RestSiteTutorAggregationHelper.RankOptions"/>
    ///     (<c>Max</c> single-target probability per button — never sums co-op <c>Mend</c> across allies).
    ///   - All other surfaces (Combat <c>UsePotion</c>/<c>PlayCard</c>/<c>EndTurn</c>, CardReward,
    ///     Reward, Map, Shop, Event, Relic, CardSelect, Bundle) use the Lean-verified
    ///     <see cref="MoveBadgeVisibility.RankActionGroups"/> strict total order on exact quantized
    ///     integers (summing multi-target / duplicate-copy rows sharing one canonical group key).
    /// </summary>
    public static List<RankedActionGroup> RankCanonicalActionGroups(
        bool isCampfire,
        IReadOnlyList<ActionGroupInput>? inputs,
        IReadOnlyList<RestSiteOptionCandidate>? campfireCandidates = null)
    {
        if (isCampfire && campfireCandidates != null && campfireCandidates.Count > 0)
        {
            List<RankedRestSiteOption> restRanked = RestSiteTutorAggregationHelper.RankOptions(campfireCandidates);
            var mapped = new List<RankedActionGroup>(restRanked.Count);
            for (int i = 0; i < restRanked.Count; i++)
            {
                RankedRestSiteOption rr = restRanked[i];
                mapped.Add(new RankedActionGroup
                {
                    GroupKey = rr.GroupKey,
                    RepresentativeRow = rr.RepresentativeRow,
                    TotalProbability = rr.DisplayProbability,
                    BestRowScore = rr.BestRowScore,
                    RankIndex = rr.RankIndex,
                });
            }
            return mapped;
        }
        return MoveBadgeVisibility.RankActionGroups(inputs);
    }

    /// <summary>
    /// Resolves the canonical #1 action row and grouped probability from <paramref name="ranked"/>,
    /// falling back to the raw eval row/prob only when <paramref name="ranked"/> is empty.
    /// </summary>
    public static bool TrySelectCanonicalTopGroup(
        IReadOnlyList<RankedActionGroup>? ranked,
        int fallbackRow,
        float fallbackProb,
        out int topRow,
        out float topProb)
    {
        if (ranked != null && ranked.Count > 0)
        {
            topRow = ranked[0].RepresentativeRow;
            topProb = ranked[0].TotalProbability;
            return true;
        }
        topRow = fallbackRow;
        topProb = fallbackProb;
        return false;
    }

    /// <summary>
    /// Returns the display probability for a canonically ranked overlay group.
    /// On Campfire (<c>Max</c> rule) or when all legal mass is anchored on screen, returns
    /// <paramref name="rankedTotalProb"/> directly; if an unanchored action is transiently missing
    /// (e.g., mid-draw animation), scales by <paramref name="anchoredMass"/> so remaining badges
    /// never inflate above their true renormalized probability.
    /// </summary>
    public static float ResolveOverlayDisplayProbability(
        bool isCampfire,
        float rankedTotalProb,
        float anchoredMass)
    {
        float p = float.IsFinite(rankedTotalProb) && rankedTotalProb > 0f ? rankedTotalProb : 0f;
        if (isCampfire || !float.IsFinite(anchoredMass) || anchoredMass >= 0.9999f)
        {
            return Math.Clamp(p, 0f, 1f);
        }
        float safeMass = anchoredMass > 0f ? Math.Clamp(anchoredMass, 0f, 1f) : 0f;
        return Math.Clamp(p * safeMass, 0f, 1f);
    }
}
