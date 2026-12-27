using System;
using System.Collections.Generic;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Pure-C# unit tests for Law 2 (<c>LAW2_SINGLE_TRUTH</c>) regression #58:
///   1. Active <c>NRewardsScreen</c> never exposes stale prior <c>Combat</c> / <c>CardReward</c> cache.
///   2. Multi-target Combat <c>UsePotion</c> (<c>Block Potion</c> split across self/ally vs <c>EndTurn 44.62%</c>)
///      agrees 100% between visual <c>★</c> pill and controller #1 pick &amp; probability.
///   3. Multi-copy hand cards (<c>2× Strike</c>) across enemy targets agree 100% between visual <c>★</c>
///      pill and controller #1 while preserving <c>MoveBadges.lean</c> honest joint enemy-target pills.
///   4. Campfire <c>Mend</c> keeps <c>Max</c> (never sums across allies), and Reward keys stay unique per index.
/// </summary>
public sealed class TutorSingleTruthLaw2Tests
{
    [Theory]
    // On NRewardsScreen: valid Rewards wins; while Rewards is still inferring, return None (NEVER stale Combat/CardReward!)
    [InlineData(true, true, true, TutorActiveEvalSource.Rewards)]
    [InlineData(true, true, false, TutorActiveEvalSource.Rewards)]
    [InlineData(true, false, true, TutorActiveEvalSource.None)]
    [InlineData(true, false, false, TutorActiveEvalSource.None)]
    // Off NRewardsScreen: StandardCached wins when valid, else None.
    [InlineData(false, true, true, TutorActiveEvalSource.StandardCached)]
    [InlineData(false, false, true, TutorActiveEvalSource.StandardCached)]
    [InlineData(false, true, false, TutorActiveEvalSource.None)]
    [InlineData(false, false, false, TutorActiveEvalSource.None)]
    public void SelectActiveEvalSource_RewardsScreenNeverBleedsStaleCombatOrCardReward(
        bool rewardsScreenActive,
        bool hasValidRewardsCache,
        bool hasValidStandardCache,
        TutorActiveEvalSource expected)
    {
        Assert.Equal(
            expected,
            TutorSingleTruthHelper.SelectActiveEvalSource(
                rewardsScreenActive,
                hasValidRewardsCache,
                hasValidStandardCache));
    }

    [Fact]
    public void BuildRewardGroupKey_MatchesDerivedStemAndKeepsDuplicateTypesDistinct()
    {
        Assert.Equal("LOOT:PROCEED", TutorSingleTruthHelper.BuildRewardGroupKey(true, null, 0, "Proceed"));
        Assert.Equal("LOOT:PROCEED", TutorSingleTruthHelper.BuildRewardGroupKey(true, "Proceed", 3, "Proceed"));

        string card1 = TutorSingleTruthHelper.BuildRewardGroupKey(false, "CardReward", 1, "ChooseOption");
        string card2 = TutorSingleTruthHelper.BuildRewardGroupKey(false, "CardReward", 2, "ChooseOption");
        Assert.Equal("LOOT:CARDREWARD:1", card1);
        Assert.Equal("LOOT:CARDREWARD:2", card2);
        Assert.NotEqual(card1, card2);

        Assert.Equal("LOOT:POTIONREWARD:0", TutorSingleTruthHelper.BuildRewardGroupKey(false, "PotionReward", 0, "ChooseOption"));
        Assert.Equal("LOOT:GOLDREWARD:0", TutorSingleTruthHelper.BuildRewardGroupKey(false, "GoldReward", 0, "ChooseOption"));
        Assert.Equal("LOOT:ChooseOption:4", TutorSingleTruthHelper.BuildRewardGroupKey(false, null, 4, "ChooseOption"));
    }

    [Fact]
    public void RewardsScreen_EndToEnd_TopPickAndKeyMatchBetweenOverlayAndController()
    {
        // Reproduces live steps 5, 8, 9, 24: only TakePreferred CardReward + Proceed left (100% / 0%),
        // then only Proceed left (100%).
        var kinds = new[] { RewardItemKind.Gold, RewardItemKind.Potion, RewardItemKind.CardReward, RewardItemKind.Proceed };
        var hints = new[]
        {
            new RewardItemHints { IsSkipped = true },
            new RewardItemHints { IsSkipped = true },
            new RewardItemHints { Lookahead = CardRewardLookaheadState.TakePreferred, TakeProb = 1.0f, SkipProb = 0.0f },
            RewardItemHints.None,
        };
        float[] probs = new float[kinds.Length];
        int positive = RewardTutorHelper.NormalizeRewardProbs(kinds, null, hints, probs);
        Assert.Equal(1, positive);

        string[] keys =
        {
            TutorSingleTruthHelper.BuildRewardGroupKey(false, "GoldReward", 0, "ChooseOption"),
            TutorSingleTruthHelper.BuildRewardGroupKey(false, "PotionReward", 1, "ChooseOption"),
            TutorSingleTruthHelper.BuildRewardGroupKey(false, "CardReward", 2, "ChooseOption"),
            TutorSingleTruthHelper.BuildRewardGroupKey(true, null, 3, "Proceed"),
        };
        var inputs = new List<ActionGroupInput>();
        for (int i = 0; i < kinds.Length; i++)
        {
            if (probs[i] <= 0f) continue;
            inputs.Add(new ActionGroupInput { RowIndex = i, GroupKey = keys[i], Probability = probs[i], RowScore = probs[i] });
        }

        // Both overlay and controller invoke RankCanonicalActionGroups + TrySelectCanonicalTopGroup
        List<RankedActionGroup> overlayRanked = TutorSingleTruthHelper.RankCanonicalActionGroups(isCampfire: false, inputs);
        List<RankedActionGroup> ctrlRanked = TutorSingleTruthHelper.RankCanonicalActionGroups(isCampfire: false, inputs);
        Assert.True(TutorSingleTruthHelper.TrySelectCanonicalTopGroup(ctrlRanked, fallbackRow: 0, fallbackProb: 0f, out int topRow, out float topProb));

        Assert.Equal(2, topRow);
        Assert.Equal("LOOT:CARDREWARD:2", overlayRanked[0].GroupKey);
        Assert.Equal("LOOT:CARDREWARD:2", ctrlRanked[0].GroupKey);
        Assert.Equal(1.0f, topProb, precision: 4);
        Assert.Equal(overlayRanked[0].TotalProbability, topProb, precision: 6);
        Assert.Equal(100, (int)MathF.Round(overlayRanked[0].TotalProbability * 100f));

        // Now all loot claimed/skipped -> Proceed must be ★ 100%
        var proceedOnlyKinds = new[] { RewardItemKind.Proceed };
        float[] proceedProbs = new float[1];
        Assert.Equal(1, RewardTutorHelper.NormalizeRewardProbs(proceedOnlyKinds, null, null, proceedProbs));
        var proceedInputs = new[]
        {
            new ActionGroupInput
            {
                RowIndex = 0,
                GroupKey = TutorSingleTruthHelper.BuildRewardGroupKey(true, null, 0, "Proceed"),
                Probability = proceedProbs[0],
                RowScore = proceedProbs[0],
            },
        };
        List<RankedActionGroup> pRanked = TutorSingleTruthHelper.RankCanonicalActionGroups(isCampfire: false, proceedInputs);
        Assert.True(TutorSingleTruthHelper.TrySelectCanonicalTopGroup(pRanked, -1, 0f, out int pRow, out float pProb));
        Assert.Equal(0, pRow);
        Assert.Equal("LOOT:PROCEED", pRanked[0].GroupKey);
        Assert.Equal(1.0f, pProb, precision: 4);
    }

    [Fact]
    public void Combat_MultiTargetBlockPotionVsEndTurn_OverlayAndControllerAgree100Pct()
    {
        // Reproduces live step 18 (Queen, 2P co-op):
        // Block Potion has TargetType.AnyPlayer -> 2 legal rows (self 28.00%, ally 27.38% = 55.38%)
        // while EndTurn is a single row at 44.62% (the raw ungrouped TopActionRow!).
        var inputs = new[]
        {
            new ActionGroupInput { RowIndex = 0, GroupKey = "UsePotion:POT:BLOCK_POTION", Probability = 0.2800f, RowScore = 0.52f },
            new ActionGroupInput { RowIndex = 1, GroupKey = "UsePotion:POT:BLOCK_POTION", Probability = 0.2738f, RowScore = 0.50f },
            new ActionGroupInput { RowIndex = 2, GroupKey = "END_TURN", Probability = 0.4462f, RowScore = 0.99f },
        };

        List<RankedActionGroup> overlayRanked = TutorSingleTruthHelper.RankCanonicalActionGroups(isCampfire: false, inputs);
        List<RankedActionGroup> controllerRanked = TutorSingleTruthHelper.RankCanonicalActionGroups(isCampfire: false, inputs);

        // Even though raw ungrouped TopActionRow was EndTurn (row 2, 0.4462f), canonical truth picks Block Potion (55.38%).
        Assert.True(TutorSingleTruthHelper.TrySelectCanonicalTopGroup(
            controllerRanked,
            fallbackRow: 2,
            fallbackProb: 0.4462f,
            out int ctrlTopRow,
            out float ctrlTopProb));

        float overlayTopProb = TutorSingleTruthHelper.ResolveOverlayDisplayProbability(
            isCampfire: false,
            overlayRanked[0].TotalProbability,
            anchoredMass: 1.0f);

        Assert.Equal("UsePotion:POT:BLOCK_POTION", overlayRanked[0].GroupKey);
        Assert.Equal("UsePotion:POT:BLOCK_POTION", controllerRanked[0].GroupKey);
        Assert.Equal(0, ctrlTopRow); // highest-scoring target (self, 0.52 logit)
        Assert.Equal(overlayRanked[0].RepresentativeRow, ctrlTopRow);
        Assert.Equal(overlayTopProb, ctrlTopProb, precision: 6);
        Assert.Equal(55, (int)MathF.Round(overlayTopProb * 100f));
        Assert.Equal(55, (int)MathF.Round(ctrlTopProb * 100f));

        Assert.Equal("END_TURN", controllerRanked[1].GroupKey);
        Assert.Equal(45, (int)MathF.Round(controllerRanked[1].TotalProbability * 100f));
        Assert.True(MoveBadgeVisibility.IsGroupGmPick(controllerRanked, "UsePotion:POT:BLOCK_POTION", out _));
        Assert.False(MoveBadgeVisibility.IsGroupGmPick(controllerRanked, "END_TURN", out _));
    }

    [Fact]
    public void Combat_MultiCopyStrikeAcrossEnemies_OverlayAndControllerAgreeAndKeepHonestJointTargetPills()
    {
        // Reproduces live step 5 combat pattern: 2 copies of Strike across 3 enemies (6 rows summing to 86.92%)
        // where each individual row is ~14-15.53%, vs EndTurn at 13.08%.
        var inputs = new[]
        {
            new ActionGroupInput { RowIndex = 0, GroupKey = "CARD:STRIKE_NECROBINDER:0:1", Probability = 0.1450f, RowScore = 0.10f },
            new ActionGroupInput { RowIndex = 1, GroupKey = "CARD:STRIKE_NECROBINDER:0:1", Probability = 0.1553f, RowScore = 0.17f },
            new ActionGroupInput { RowIndex = 2, GroupKey = "CARD:STRIKE_NECROBINDER:0:1", Probability = 0.1400f, RowScore = 0.06f },
            new ActionGroupInput { RowIndex = 3, GroupKey = "CARD:STRIKE_NECROBINDER:0:1", Probability = 0.1450f, RowScore = 0.10f },
            new ActionGroupInput { RowIndex = 4, GroupKey = "CARD:STRIKE_NECROBINDER:0:1", Probability = 0.1439f, RowScore = 0.09f },
            new ActionGroupInput { RowIndex = 5, GroupKey = "CARD:STRIKE_NECROBINDER:0:1", Probability = 0.1400f, RowScore = 0.06f },
            new ActionGroupInput { RowIndex = 6, GroupKey = "END_TURN", Probability = 0.1308f, RowScore = 0.00f },
        };

        List<RankedActionGroup> ranked = TutorSingleTruthHelper.RankCanonicalActionGroups(isCampfire: false, inputs);
        Assert.True(TutorSingleTruthHelper.TrySelectCanonicalTopGroup(ranked, 1, 0.1553f, out int topRow, out float topProb));

        Assert.Equal("CARD:STRIKE_NECROBINDER:0:1", ranked[0].GroupKey);
        Assert.Equal(1, topRow); // highest RowScore (0.17f)
        Assert.Equal(0.8692f, topProb, precision: 4);
        Assert.Equal(87, (int)MathF.Round(topProb * 100f));

        // Verify MoveBadges.lean honest unconditional joint target pills remain intact:
        // dragging Strike onto 3 enemies sums duplicate copies PER TARGET (0.29, 0.2992, 0.28),
        // never renormalized conditionally to 100%, and a 2% blunder target shows ⚠ 2% (never Gold ★!).
        var targets = new[]
        {
            new AimedTargetInput { TargetOrder = 0, JointProbability = 0.2900f, IsGlobalBestAction = false },
            new AimedTargetInput { TargetOrder = 1, JointProbability = 0.2992f, IsGlobalBestAction = true },
            new AimedTargetInput { TargetOrder = 2, JointProbability = 0.2800f, IsGlobalBestAction = false },
        };
        var rankedTargets = new List<RankedAimedTarget>();
        MoveBadgeVisibility.RankAimedTargets(targets, rankedTargets);
        Assert.Equal(3, rankedTargets.Count);
        Assert.True(rankedTargets[0].Badge.IsTop);
        Assert.Equal(30, rankedTargets[0].Badge.DisplayPct); // honest ~30% joint, NOT 100%!
        Assert.False(rankedTargets[1].Badge.IsTop);
        Assert.False(rankedTargets[1].Badge.IsLowWarn);
        Assert.Equal(29, rankedTargets[1].Badge.DisplayPct);

        // Blunder card with lone enemy at 2% joint must still render Crimson ⚠ 2% (not Gold ★ 100%)
        AimedTargetBadgeDecision blunder = MoveBadgeVisibility.ClassifyAimedTargetBadge(
            targetProbMillionths: MoveBadgeVisibility.ToProbMillionths(0.02f),
            isGlobalBestAction: false,
            isBestTargetForCard: true);
        Assert.True(blunder.ShowBadge);
        Assert.False(blunder.IsTop);
        Assert.True(blunder.IsLowWarn);
        Assert.Equal(2, blunder.DisplayPct);
    }

    [Fact]
    public void Campfire_MendSplitAcrossTwoAllies_StillUsesMaxRuleBelowSmith()
    {
        var campfireRows = new[]
        {
            new RestSiteOptionCandidate { RowIndex = 0, OptionIndex = 0, IsMend = true, AuxSeat = 1, Probability = 0.28f, RowScore = 0.50f },
            new RestSiteOptionCandidate { RowIndex = 1, OptionIndex = 0, IsMend = true, AuxSeat = 2, Probability = 0.27f, RowScore = 0.48f },
            new RestSiteOptionCandidate { RowIndex = 2, OptionIndex = 1, IsMend = false, AuxSeat = -1, Probability = 0.45f, RowScore = 0.95f },
        };

        List<RankedActionGroup> ranked = TutorSingleTruthHelper.RankCanonicalActionGroups(
            isCampfire: true,
            inputs: null,
            campfireCandidates: campfireRows);

        Assert.Equal(2, ranked.Count);
        Assert.Equal("Campfire:OPT:1", ranked[0].GroupKey); // Smith wins (0.45 > max(0.28, 0.27))
        Assert.Equal(0.45f, ranked[0].TotalProbability, precision: 4);
        Assert.Equal("Campfire:OPT:0", ranked[1].GroupKey); // Mend keeps MAX 0.28, never summed 0.55
        Assert.Equal(0.28f, ranked[1].TotalProbability, precision: 4);
        // Campfire probabilities are never scaled down by anchoredMass
        Assert.Equal(0.45f, TutorSingleTruthHelper.ResolveOverlayDisplayProbability(isCampfire: true, 0.45f, 0.72f), precision: 4);
    }

    [Fact]
    public void RankCanonicalActionGroups_IsOrderIndependentOnNearTies()
    {
        var rowA = new ActionGroupInput { RowIndex = 0, GroupKey = "UsePotion:POT:BLOCK_POTION", Probability = 0.300000f, RowScore = 1.0f };
        var rowB = new ActionGroupInput { RowIndex = 1, GroupKey = "CARD:DEFEND_IRONCLAD:0:1", Probability = 0.300008f, RowScore = 1.0f };
        var rowC = new ActionGroupInput { RowIndex = 2, GroupKey = "END_TURN", Probability = 0.300016f, RowScore = 1.0f };

        List<RankedActionGroup> r1 = TutorSingleTruthHelper.RankCanonicalActionGroups(false, new[] { rowA, rowB, rowC });
        List<RankedActionGroup> r2 = TutorSingleTruthHelper.RankCanonicalActionGroups(false, new[] { rowC, rowA, rowB });
        List<RankedActionGroup> r3 = TutorSingleTruthHelper.RankCanonicalActionGroups(false, new[] { rowB, rowC, rowA });

        Assert.Equal("END_TURN", r1[0].GroupKey);
        Assert.Equal(r1[0].GroupKey, r2[0].GroupKey);
        Assert.Equal(r1[0].GroupKey, r3[0].GroupKey);
        Assert.Equal(r1[1].GroupKey, r2[1].GroupKey);
        Assert.Equal(r1[1].GroupKey, r3[1].GroupKey);
        Assert.Equal(r1[2].GroupKey, r2[2].GroupKey);
        Assert.Equal(r1[2].GroupKey, r3[2].GroupKey);
    }

    [Fact]
    public void ResolveOverlayDisplayProbability_ScalesOnlyWhenUnanchoredMassExists()
    {
        Assert.Equal(0.5538f, TutorSingleTruthHelper.ResolveOverlayDisplayProbability(false, 0.5538f, 1.0f), precision: 4);
        Assert.Equal(0.5538f, TutorSingleTruthHelper.ResolveOverlayDisplayProbability(false, 0.5538f, 0.99995f), precision: 4);
        // If 20% of legal mass is momentarily unanchored (e.g., card animating into hand), don't inflate 0.50 to 0.625.
        Assert.Equal(0.40f, TutorSingleTruthHelper.ResolveOverlayDisplayProbability(false, 0.50f, 0.80f), precision: 4);
        Assert.Equal(0.0f, TutorSingleTruthHelper.ResolveOverlayDisplayProbability(false, float.NaN, 1.0f), precision: 4);
    }
}
