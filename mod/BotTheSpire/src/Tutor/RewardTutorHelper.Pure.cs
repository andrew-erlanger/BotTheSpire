using System;
using System.Collections.Generic;

namespace BotTheSpire.Tutor;

/// <summary>Coarse classification of one entry shown on STS2's post-combat Loot Screen (<c>NRewardsScreen</c>).</summary>
public enum RewardItemKind : byte
{
    Proceed = 0,
    Relic = 1,
    Gold = 2,
    Potion = 3,
    CardReward = 4,
    SpecialCard = 5,
    Upgrade = 6,
    Removal = 7,
    Other = 8,
}

/// <summary>Evaluation state of an optional <c>CardReward</c>'s lookahead against SpireNet's CardReward head.</summary>
public enum CardRewardLookaheadState : byte
{
    /// <summary>Lookahead unavailable (offline, unpopulated, or non-CardReward item).</summary>
    Unknown = 0,
    /// <summary>Model's #1 choice inside the CardReward is taking a card or non-skip alternative.</summary>
    TakePreferred = 1,
    /// <summary>Model's #1 choice inside the CardReward is Skip.</summary>
    SkipPreferred = 2,
}

/// <summary>Per-item metadata accompanying <see cref="RewardItemKind"/> on <c>NRewardsScreen</c>.</summary>
public readonly struct RewardItemHints
{
    /// <summary>True when the player already opened and skipped (or dismissed) this exact reward on the current screen.</summary>
    public bool IsSkipped { get; init; }

    /// <summary>Result of evaluating the reward's offered cards with SpireNet's CardReward head, if available.</summary>
    public CardRewardLookaheadState Lookahead { get; init; }

    /// <summary>Normalized probability assigned to Skip inside the CardReward (clamped to [0, 1]) when lookahead is known.</summary>
    public float SkipProb { get; init; }

    /// <summary>Normalized probability mass assigned to non-Skip actions (cards + positive alts) inside the CardReward when lookahead is known.</summary>
    public float TakeProb { get; init; }

    public static RewardItemHints None => default;
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) loot-screen probability normalizer for Live Tutor badges on
/// <c>NRewardsScreen</c> (Gold, Potions, Relics, Card Rewards, and Proceed).
///
/// <para>Guarantees three invariants:</para>
/// <list type="number">
///   <item>Never recommends <c>Proceed</c> while any strictly free positive-EV loot (Relic, Gold, claimable Potion,
///   Upgrade, Removal) or unskipped non-skip-preferred reward remains on screen.</item>
///   <item>Treats <c>CardReward</c> as optional: when lookahead shows SpireNet's #1 choice inside a CardReward is
///   <c>Skip</c>, it never zeroes <c>Proceed</c> or recommends opening that CardReward. When #1 is a card / positive
///   alternative and no free loot remains, splits mass honestly as <c>1 - p(Skip)</c> vs <c>p(Skip)</c> on
///   <c>Proceed</c> (generalized to <c>k</c> take-preferred CardRewards via <c>∏ p(Skip_i)</c>).</item>
///   <item>Treats any reward marked <see cref="RewardItemHints.IsSkipped"/> as already handled (zero mass), guaranteeing
///   zero infinite loops even if the player manually overrides a model pick and clicks Skip.</item>
/// </list>
/// </summary>
public static class RewardTutorHelper
{
    public static bool IsClaimableRewardKind(RewardItemKind kind) => kind != RewardItemKind.Proceed;

    public static bool IsMandatoryLootKind(RewardItemKind kind) =>
        kind is RewardItemKind.Relic
            or RewardItemKind.Gold
            or RewardItemKind.Potion
            or RewardItemKind.Upgrade
            or RewardItemKind.Removal;

    public static bool IsOptionalCardKind(RewardItemKind kind) =>
        kind is RewardItemKind.CardReward;

    public static bool IsActiveRewardItem(RewardItemKind kind, in RewardItemHints hint)
    {
        if (kind == RewardItemKind.Proceed) return false;
        if (hint.IsSkipped) return false;
        if (kind == RewardItemKind.CardReward && hint.Lookahead == CardRewardLookaheadState.SkipPreferred)
            return false;
        return true;
    }

    public static float DefaultClaimWeight(RewardItemKind kind) => kind switch
    {
        RewardItemKind.Relic => 0.36f,
        RewardItemKind.Gold => 0.28f,
        RewardItemKind.Potion => 0.18f,
        RewardItemKind.SpecialCard => 0.16f,
        RewardItemKind.CardReward => 0.14f,
        RewardItemKind.Upgrade => 0.20f,
        RewardItemKind.Removal => 0.20f,
        RewardItemKind.Other => 0.10f,
        _ => 0f,
    };

    /// <summary>
    /// Summarizes a <c>CardReward</c> model evaluation (card rows + alternative rows such as Skip / Reroll)
    /// into a <see cref="RewardItemHints"/> value so <c>NRewardsScreen</c> stays strictly consistent with
    /// <c>NCardRewardSelectionScreen</c>'s #1 recommendation.
    /// </summary>
    public static RewardItemHints SummarizeCardRewardLookahead(
        float[]? actionProbs,
        int topActionRow,
        IReadOnlyList<bool>? isSkipAlternativeRow)
    {
        if (actionProbs == null || actionProbs.Length == 0 || isSkipAlternativeRow == null || isSkipAlternativeRow.Count == 0)
            return RewardItemHints.None;

        int n = Math.Min(actionProbs.Length, isSkipAlternativeRow.Count);
        if (n == 0) return RewardItemHints.None;

        bool anySkipOption = false;
        float skipMass = 0f;
        float takeMass = 0f;
        int argmaxRow = -1;
        float argmaxProb = -1f;

        for (int i = 0; i < n; i++)
        {
            bool isSkip = isSkipAlternativeRow[i];
            if (isSkip) anySkipOption = true;

            float p = actionProbs[i];
            if (!float.IsFinite(p) || p <= 0f) continue;

            if (isSkip) skipMass += p;
            else takeMass += p;

            if (p > argmaxProb)
            {
                argmaxProb = p;
                argmaxRow = i;
            }
        }

        if (!anySkipOption)
        {
            return new RewardItemHints
            {
                IsSkipped = false,
                Lookahead = CardRewardLookaheadState.TakePreferred,
                SkipProb = 0f,
                TakeProb = 1f,
            };
        }

        float total = skipMass + takeMass;
        if (total <= 1e-6f) return RewardItemHints.None;

        int resolvedTop = (topActionRow >= 0 && topActionRow < n) ? topActionRow : argmaxRow;
        bool topIsSkip = resolvedTop >= 0 && resolvedTop < n && isSkipAlternativeRow[resolvedTop];

        float skipProb = Math.Clamp(skipMass / total, 0f, 1f);
        float takeProb = Math.Clamp(takeMass / total, 0f, 1f);
        return new RewardItemHints
        {
            IsSkipped = false,
            Lookahead = topIsSkip ? CardRewardLookaheadState.SkipPreferred : CardRewardLookaheadState.TakePreferred,
            SkipProb = skipProb,
            TakeProb = takeProb,
        };
    }

    /// <summary>
    /// Returns true when the Reward-head model output can influence the final normalized distribution
    /// (i.e., at least one non-CardReward item or unknown-lookahead CardReward remains active).
    /// </summary>
    public static bool NeedsRewardModelProbs(
        IReadOnlyList<RewardItemKind> kinds,
        IReadOnlyList<RewardItemHints>? hints)
    {
        if (kinds == null || kinds.Count == 0) return false;
        int n = kinds.Count;
        for (int i = 0; i < n; i++)
        {
            RewardItemKind kind = kinds[i];
            RewardItemHints hint = (hints != null && i < hints.Count) ? hints[i] : RewardItemHints.None;
            if (!IsActiveRewardItem(kind, in hint)) continue;
            if (!IsOptionalCardKind(kind) || hint.Lookahead == CardRewardLookaheadState.Unknown)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Normalizes <paramref name="modelProbs"/> (or builds deterministic fallback claim probabilities if null /
    /// invalid / zero mass on claimable rewards) into <paramref name="outProbs"/>.
    /// Returns the number of items receiving positive probability mass.
    /// </summary>
    public static int NormalizeRewardProbs(
        IReadOnlyList<RewardItemKind> kinds,
        float[]? modelProbs,
        float[] outProbs) =>
        NormalizeRewardProbs(kinds, modelProbs, hints: null, outProbs);

    /// <summary>
    /// Normalizes <paramref name="modelProbs"/> incorporating per-item skipped state and optional
    /// <c>CardReward</c> lookahead hints into <paramref name="outProbs"/>.
    /// Returns the number of items receiving positive probability mass.
    /// </summary>
    public static int NormalizeRewardProbs(
        IReadOnlyList<RewardItemKind> kinds,
        float[]? modelProbs,
        IReadOnlyList<RewardItemHints>? hints,
        float[] outProbs)
    {
        if (kinds == null || outProbs == null) return 0;
        int n = Math.Min(kinds.Count, outProbs.Length);
        if (n == 0) return 0;

        int proceedIdx = -1;
        int activeCount = 0;
        int nonCardActiveCount = 0;
        int takePreferredCardCount = 0;

        for (int i = 0; i < n; i++)
        {
            outProbs[i] = 0f;
            RewardItemKind kind = kinds[i];
            if (kind == RewardItemKind.Proceed)
            {
                if (proceedIdx < 0) proceedIdx = i;
                continue;
            }

            RewardItemHints hint = (hints != null && i < hints.Count) ? hints[i] : RewardItemHints.None;
            if (!IsActiveRewardItem(kind, in hint)) continue;

            activeCount++;
            if (IsOptionalCardKind(kind) && hint.Lookahead == CardRewardLookaheadState.TakePreferred)
            {
                takePreferredCardCount++;
            }
            else
            {
                nonCardActiveCount++;
            }
        }

        // Case 1: No active reward left (all loot claimed, and any remaining CardRewards are skipped or skip-preferred).
        if (activeCount == 0)
        {
            if (proceedIdx >= 0)
            {
                outProbs[proceedIdx] = 1f;
                return 1;
            }
            return 0;
        }

        // Case 2: Only unskipped TakePreferred CardRewards remain (no free loot / unknown CardRewards).
        // Express honest conviction: Proceed gets P(skip all) = prod(SkipProb_i), and the remaining mass
        // is distributed across the active CardRewards proportionally to TakeProb_i.
        if (nonCardActiveCount == 0 && takePreferredCardCount == activeCount)
        {
            float skipAll = proceedIdx >= 0 ? 1f : 0f;
            float takeSum = 0f;
            for (int i = 0; i < n; i++)
            {
                RewardItemHints hint = (hints != null && i < hints.Count) ? hints[i] : RewardItemHints.None;
                if (!IsActiveRewardItem(kinds[i], in hint)) continue;
                float tp = float.IsFinite(hint.TakeProb) && hint.TakeProb > 0f ? Math.Clamp(hint.TakeProb, 0f, 1f) : 0.5f;
                float sp = float.IsFinite(hint.SkipProb) ? Math.Clamp(hint.SkipProb, 0f, 1f) : 0f;
                takeSum += tp;
                if (proceedIdx >= 0) skipAll *= sp;
            }

            if (takeSum > 0f)
            {
                float takePool = Math.Clamp(1f - skipAll, 0f, 1f);
                int positive = 0;
                for (int i = 0; i < n; i++)
                {
                    RewardItemHints hint = (hints != null && i < hints.Count) ? hints[i] : RewardItemHints.None;
                    if (!IsActiveRewardItem(kinds[i], in hint)) continue;
                    float tp = float.IsFinite(hint.TakeProb) && hint.TakeProb > 0f ? Math.Clamp(hint.TakeProb, 0f, 1f) : 0.5f;
                    float mass = (tp / takeSum) * takePool;
                    if (mass > 0f)
                    {
                        outProbs[i] = mass;
                        positive++;
                    }
                }
                if (proceedIdx >= 0 && skipAll > 0f)
                {
                    outProbs[proceedIdx] = skipAll;
                    positive++;
                }
                return positive;
            }
        }

        // Case 3: Mandatory free loot (Relic/Gold/Potion/Upgrade/Removal), SpecialCard/Other, or unknown-lookahead
        // CardReward remains. Never recommend Proceed; ignore skipped and skip-preferred CardRewards.
        float modelSum = 0f;
        if (modelProbs != null && modelProbs.Length >= n)
        {
            for (int i = 0; i < n; i++)
            {
                RewardItemHints hint = (hints != null && i < hints.Count) ? hints[i] : RewardItemHints.None;
                if (!IsActiveRewardItem(kinds[i], in hint)) continue;
                float p = modelProbs[i];
                if (float.IsFinite(p) && p > 0f)
                {
                    modelSum += p;
                }
            }
        }

        if (modelSum > 1e-4f && modelProbs != null)
        {
            int positive = 0;
            for (int i = 0; i < n; i++)
            {
                RewardItemHints hint = (hints != null && i < hints.Count) ? hints[i] : RewardItemHints.None;
                if (!IsActiveRewardItem(kinds[i], in hint)) continue;
                float p = modelProbs[i];
                if (float.IsFinite(p) && p > 0f)
                {
                    outProbs[i] = p / modelSum;
                    positive++;
                }
            }
            return positive;
        }

        // Deterministic free-loot fallback when model is unavailable or put 100% mass on Proceed / inactive items
        float weightSum = 0f;
        for (int i = 0; i < n; i++)
        {
            RewardItemHints hint = (hints != null && i < hints.Count) ? hints[i] : RewardItemHints.None;
            if (!IsActiveRewardItem(kinds[i], in hint)) continue;
            weightSum += DefaultClaimWeight(kinds[i]);
        }
        if (weightSum <= 0f) return 0;

        int count = 0;
        for (int i = 0; i < n; i++)
        {
            RewardItemHints hint = (hints != null && i < hints.Count) ? hints[i] : RewardItemHints.None;
            if (!IsActiveRewardItem(kinds[i], in hint)) continue;
            float w = DefaultClaimWeight(kinds[i]);
            if (w > 0f)
            {
                outProbs[i] = w / weightSum;
                count++;
            }
        }
        return count;
    }
}
