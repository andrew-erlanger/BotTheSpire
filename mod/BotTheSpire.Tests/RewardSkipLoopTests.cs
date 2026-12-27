using System;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Exhaustive pure-C# unit tests for bug #54 (<c>bug-tutor-reward-skip-infinite-loop</c>):
///   - Layer 1: Semantic distinction (mandatory free loot vs optional <c>CardReward</c>) + SpireNet CardReward lookahead
///   - Layer 2: Hard anti-loop skipped-reward memory (zero loops even when manually overriding a model pick)
///   - Multi-reward (Prayer Wheel 2× CardReward) independence and cross-screen top-1 consistency
/// </summary>
public sealed class RewardSkipLoopTests
{
    private static int ArgMax(float[] probs)
    {
        int best = 0;
        for (int i = 1; i < probs.Length; i++)
        {
            if (probs[i] > probs[best]) best = i;
        }
        return best;
    }

    [Fact]
    public void GoldPlusCardReward_ClaimsGoldFirst_AndZeroesProceed()
    {
        var kinds = new[] { RewardItemKind.Gold, RewardItemKind.CardReward, RewardItemKind.Proceed };
        var hints = new[]
        {
            RewardItemHints.None,
            RewardTutorHelper.SummarizeCardRewardLookahead(
                new[] { 0.45f, 0.25f, 0.15f, 0.15f },
                topActionRow: 0,
                new[] { false, false, false, true }),
            RewardItemHints.None,
        };
        var outProbs = new float[3];

        // Even when the Reward-head model is underfit and puts 100% mass on Proceed, Gold beats CardReward and Proceed is 0%.
        int positive = RewardTutorHelper.NormalizeRewardProbs(kinds, new[] { 0f, 0f, 1f }, hints, outProbs);
        Assert.Equal(2, positive);
        Assert.Equal(0f, outProbs[2]);
        Assert.Equal(0, ArgMax(outProbs)); // Gold > CardReward
        Assert.True(outProbs[0] > outProbs[1]);
        Assert.InRange(outProbs[0] + outProbs[1], 0.999f, 1.001f);
    }

    [Fact]
    public void CardRewardAlone_ModelPrefersSkip62Pct_RecommendsProceedNotCardReward()
    {
        var kinds = new[] { RewardItemKind.CardReward, RewardItemKind.Proceed };
        var cardLookahead = RewardTutorHelper.SummarizeCardRewardLookahead(
            new[] { 0.20f, 0.12f, 0.06f, 0.62f },
            topActionRow: 3,
            new[] { false, false, false, true });
        Assert.Equal(CardRewardLookaheadState.SkipPreferred, cardLookahead.Lookahead);
        Assert.InRange(cardLookahead.SkipProb, 0.619f, 0.621f);
        Assert.InRange(cardLookahead.TakeProb, 0.379f, 0.381f);

        var hints = new[] { cardLookahead, RewardItemHints.None };
        Assert.False(RewardTutorHelper.NeedsRewardModelProbs(kinds, hints));

        var outProbs = new float[2];
        int positive = TacticalSanityOverrides.NormalizeRewardProbs(kinds, new[] { 1f, 0f }, hints, outProbs);
        Assert.Equal(1, positive);
        Assert.Equal(0f, outProbs[0]);
        Assert.Equal(1f, outProbs[1]); // Proceed ★ 100%
        Assert.Equal(1, ArgMax(outProbs));
    }

    [Fact]
    public void CardRewardAlone_SkipPlurality40Pct_StillRecommendsProceed_NoCrossScreenContradiction()
    {
        // Crucial edge case: Skip (40%) is #1 on NCardRewardSelectionScreen, even though sum of cards is 60%.
        // NRewardsScreen MUST recommend Proceed (NOT Take a Card 60%), otherwise both screens contradict and loop!
        var kinds = new[] { RewardItemKind.CardReward, RewardItemKind.Proceed };
        var lookahead = RewardTutorHelper.SummarizeCardRewardLookahead(
            new[] { 0.30f, 0.20f, 0.10f, 0.40f },
            topActionRow: 3,
            new[] { false, false, false, true });
        Assert.Equal(CardRewardLookaheadState.SkipPreferred, lookahead.Lookahead);

        var hints = new[] { lookahead, RewardItemHints.None };
        var outProbs = new float[2];
        int positive = RewardTutorHelper.NormalizeRewardProbs(kinds, null, hints, outProbs);
        Assert.Equal(1, positive);
        Assert.Equal(0f, outProbs[0]);
        Assert.Equal(1f, outProbs[1]);
    }

    [Fact]
    public void CardRewardAlone_ModelPrefersCard85Pct_Honest85v15_ThenSkipMemoryForcesProceed100Pct()
    {
        var kinds = new[] { RewardItemKind.CardReward, RewardItemKind.Proceed };
        var preSkipLookahead = RewardTutorHelper.SummarizeCardRewardLookahead(
            new[] { 0.70f, 0.10f, 0.05f, 0.15f },
            topActionRow: 0,
            new[] { false, false, false, true });
        Assert.Equal(CardRewardLookaheadState.TakePreferred, preSkipLookahead.Lookahead);
        Assert.InRange(preSkipLookahead.TakeProb, 0.849f, 0.851f);
        Assert.InRange(preSkipLookahead.SkipProb, 0.149f, 0.151f);

        // Before skipping: honest 85% CardReward / 15% Proceed (NOT fake 100%!).
        var preHints = new[] { preSkipLookahead, RewardItemHints.None };
        Assert.False(RewardTutorHelper.NeedsRewardModelProbs(kinds, preHints));
        var outProbs = new float[2];
        int prePos = RewardTutorHelper.NormalizeRewardProbs(kinds, null, preHints, outProbs);
        Assert.Equal(2, prePos);
        Assert.InRange(outProbs[0], 0.849f, 0.851f);
        Assert.InRange(outProbs[1], 0.149f, 0.151f);
        Assert.Equal(0, ArgMax(outProbs));

        // Player manually overrides the 85% card recommendation and clicks Skip -> returns to NRewardsScreen.
        var postSkipHints = new[]
        {
            new RewardItemHints
            {
                IsSkipped = true,
                Lookahead = CardRewardLookaheadState.TakePreferred,
                TakeProb = 0.85f,
                SkipProb = 0.15f,
            },
            RewardItemHints.None,
        };
        Assert.False(RewardTutorHelper.NeedsRewardModelProbs(kinds, postSkipHints));
        int postPos = RewardTutorHelper.NormalizeRewardProbs(kinds, new[] { 1f, 0f }, postSkipHints, outProbs);
        Assert.Equal(1, postPos);
        Assert.Equal(0f, outProbs[0]);
        Assert.Equal(1f, outProbs[1]); // Proceed ★ 100% — zero loop!
    }

    [Fact]
    public void CardRewardAlone_OfflineUnknownLookahead_ManualSkipStillForcesProceed100Pct()
    {
        var kinds = new[] { RewardItemKind.CardReward, RewardItemKind.Proceed };
        var skippedHints = new[]
        {
            new RewardItemHints { IsSkipped = true, Lookahead = CardRewardLookaheadState.Unknown },
            RewardItemHints.None,
        };
        var outProbs = new float[2];

        int positive = RewardTutorHelper.NormalizeRewardProbs(kinds, new[] { 0.99f, 0.01f }, skippedHints, outProbs);
        Assert.Equal(1, positive);
        Assert.Equal(0f, outProbs[0]);
        Assert.Equal(1f, outProbs[1]);
    }

    [Fact]
    public void PrayerWheel_TwoCardRewards_SkippingFirstMovesFocusToSecond_OrProceedIfSecondSkips()
    {
        var kinds = new[] { RewardItemKind.CardReward, RewardItemKind.CardReward, RewardItemKind.Proceed };

        // Case A: #1 skipped, #2 prefers a card (80% take / 20% skip) -> focus moves cleanly to #2.
        var hintsA = new[]
        {
            new RewardItemHints { IsSkipped = true, Lookahead = CardRewardLookaheadState.TakePreferred, TakeProb = 0.90f, SkipProb = 0.10f },
            RewardTutorHelper.SummarizeCardRewardLookahead(
                new[] { 0.60f, 0.15f, 0.05f, 0.20f }, topActionRow: 0, new[] { false, false, false, true }),
            RewardItemHints.None,
        };
        var outProbs = new float[3];
        int posA = RewardTutorHelper.NormalizeRewardProbs(kinds, null, hintsA, outProbs);
        Assert.Equal(2, posA);
        Assert.Equal(0f, outProbs[0]);
        Assert.InRange(outProbs[1], 0.799f, 0.801f);
        Assert.InRange(outProbs[2], 0.199f, 0.201f);
        Assert.Equal(1, ArgMax(outProbs));

        // Case B: #1 skipped, #2 prefers Skip (65%) -> Proceed ★ 100%.
        var hintsB = new[]
        {
            new RewardItemHints { IsSkipped = true },
            RewardTutorHelper.SummarizeCardRewardLookahead(
                new[] { 0.20f, 0.10f, 0.05f, 0.65f }, topActionRow: 3, new[] { false, false, false, true }),
            RewardItemHints.None,
        };
        int posB = RewardTutorHelper.NormalizeRewardProbs(kinds, null, hintsB, outProbs);
        Assert.Equal(1, posB);
        Assert.Equal(0f, outProbs[0]);
        Assert.Equal(0f, outProbs[1]);
        Assert.Equal(1f, outProbs[2]);

        // Case C: Both #1 (85%/15%) and #2 (70%/30%) prefer cards -> both positive, Proceed gets 0.15 * 0.30 = 4.5%.
        var hintsC = new[]
        {
            RewardTutorHelper.SummarizeCardRewardLookahead(
                new[] { 0.75f, 0.05f, 0.05f, 0.15f }, topActionRow: 0, new[] { false, false, false, true }),
            RewardTutorHelper.SummarizeCardRewardLookahead(
                new[] { 0.50f, 0.10f, 0.10f, 0.30f }, topActionRow: 0, new[] { false, false, false, true }),
            RewardItemHints.None,
        };
        int posC = RewardTutorHelper.NormalizeRewardProbs(kinds, null, hintsC, outProbs);
        Assert.Equal(3, posC);
        Assert.InRange(outProbs[2], 0.044f, 0.046f);
        Assert.True(outProbs[0] > outProbs[1]);
        Assert.True(outProbs[1] > outProbs[2]);
        Assert.InRange(outProbs[0] + outProbs[1] + outProbs[2], 0.999f, 1.001f);
    }

    [Fact]
    public void CardRewardSkipPreferred_PlusRelic_StillClaimsRelic100PctBeforeProceed()
    {
        var kinds = new[] { RewardItemKind.CardReward, RewardItemKind.Relic, RewardItemKind.Proceed };
        var hints = new[]
        {
            RewardTutorHelper.SummarizeCardRewardLookahead(
                new[] { 0.15f, 0.15f, 0.08f, 0.62f }, topActionRow: 3, new[] { false, false, false, true }),
            RewardItemHints.None,
            RewardItemHints.None,
        };
        Assert.True(RewardTutorHelper.NeedsRewardModelProbs(kinds, hints));

        var outProbs = new float[3];
        // Even if Reward-head model put mass on the skip-preferred CardReward and Proceed, Relic gets 100%!
        int positive = RewardTutorHelper.NormalizeRewardProbs(kinds, new[] { 0.60f, 0.00f, 0.40f }, hints, outProbs);
        Assert.Equal(1, positive);
        Assert.Equal(0f, outProbs[0]);
        Assert.Equal(1f, outProbs[1]); // Relic ★ 100%
        Assert.Equal(0f, outProbs[2]);
    }

    [Fact]
    public void MandatoryCardReward_NoSkipAlternative_ForcesCardReward100Pct()
    {
        var kinds = new[] { RewardItemKind.CardReward, RewardItemKind.Proceed };
        var mandatory = RewardTutorHelper.SummarizeCardRewardLookahead(
            new[] { 0.60f, 0.30f, 0.10f },
            topActionRow: 0,
            new[] { false, false, false });
        Assert.Equal(CardRewardLookaheadState.TakePreferred, mandatory.Lookahead);
        Assert.Equal(0f, mandatory.SkipProb);
        Assert.Equal(1f, mandatory.TakeProb);

        var outProbs = new float[2];
        int positive = RewardTutorHelper.NormalizeRewardProbs(kinds, null, new[] { mandatory, RewardItemHints.None }, outProbs);
        Assert.Equal(1, positive);
        Assert.Equal(1f, outProbs[0]);
        Assert.Equal(0f, outProbs[1]);
    }

    [Fact]
    public void CardRewardWithRerollAlternative_RerollCountsAsTakeNotSkip()
    {
        var kinds = new[] { RewardItemKind.CardReward, RewardItemKind.Proceed };
        // Rows: CardA 20%, CardB 10%, CardC 5%, Skip 20%, Reroll 45% -> top is Reroll (positive action, not Skip!)
        var rerollTop = RewardTutorHelper.SummarizeCardRewardLookahead(
            new[] { 0.20f, 0.10f, 0.05f, 0.20f, 0.45f },
            topActionRow: 4,
            new[] { false, false, false, true, false });
        Assert.Equal(CardRewardLookaheadState.TakePreferred, rerollTop.Lookahead);
        Assert.InRange(rerollTop.TakeProb, 0.799f, 0.801f);
        Assert.InRange(rerollTop.SkipProb, 0.199f, 0.201f);

        var outProbs = new float[2];
        RewardTutorHelper.NormalizeRewardProbs(kinds, null, new[] { rerollTop, RewardItemHints.None }, outProbs);
        Assert.Equal(0, ArgMax(outProbs));
        Assert.InRange(outProbs[0], 0.799f, 0.801f);
        Assert.InRange(outProbs[1], 0.199f, 0.201f);
    }

    [Theory]
    [InlineData(0.70f, 0.10f, 0.05f, 0.15f, 0)]
    [InlineData(0.45f, 0.20f, 0.05f, 0.30f, 0)]
    [InlineData(0.36f, 0.24f, 0.05f, 0.35f, 0)]
    [InlineData(0.34f, 0.26f, 0.05f, 0.35f, 3)]
    [InlineData(0.30f, 0.20f, 0.10f, 0.40f, 3)]
    [InlineData(0.20f, 0.12f, 0.06f, 0.62f, 3)]
    [InlineData(0.05f, 0.03f, 0.02f, 0.90f, 3)]
    public void CrossScreenConsistency_RewardsScreenNeverContradictsCardRewardTop1(
        float c0, float c1, float c2, float skip, int expectedCardScreenTop)
    {
        var isSkip = new[] { false, false, false, true };
        var probs = new[] { c0, c1, c2, skip };
        var lookahead = RewardTutorHelper.SummarizeCardRewardLookahead(probs, expectedCardScreenTop, isSkip);

        var kinds = new[] { RewardItemKind.CardReward, RewardItemKind.Proceed };
        var outProbs = new float[2];
        RewardTutorHelper.NormalizeRewardProbs(kinds, null, new[] { lookahead, RewardItemHints.None }, outProbs);

        int rewardsTop = ArgMax(outProbs);
        bool cardScreenSaysSkip = isSkip[expectedCardScreenTop];
        bool rewardsScreenSaysProceed = rewardsTop == 1;
        Assert.Equal(cardScreenSaysSkip, rewardsScreenSaysProceed);
    }

    [Fact]
    public void SemanticHelpers_DistinguishMandatoryLootFromOptionalCardReward()
    {
        Assert.True(RewardTutorHelper.IsMandatoryLootKind(RewardItemKind.Relic));
        Assert.True(RewardTutorHelper.IsMandatoryLootKind(RewardItemKind.Gold));
        Assert.True(RewardTutorHelper.IsMandatoryLootKind(RewardItemKind.Potion));
        Assert.True(RewardTutorHelper.IsMandatoryLootKind(RewardItemKind.Upgrade));
        Assert.True(RewardTutorHelper.IsMandatoryLootKind(RewardItemKind.Removal));
        Assert.False(RewardTutorHelper.IsMandatoryLootKind(RewardItemKind.CardReward));
        Assert.False(RewardTutorHelper.IsMandatoryLootKind(RewardItemKind.Proceed));
        Assert.True(RewardTutorHelper.IsOptionalCardKind(RewardItemKind.CardReward));
    }

    [Fact]
    public void SummarizeCardRewardLookahead_HandlesNullEmptyAndInvalidValuesGracefully()
    {
        Assert.Equal(CardRewardLookaheadState.Unknown,
            RewardTutorHelper.SummarizeCardRewardLookahead(null, 0, new[] { false, true }).Lookahead);
        Assert.Equal(CardRewardLookaheadState.Unknown,
            RewardTutorHelper.SummarizeCardRewardLookahead(Array.Empty<float>(), -1, new[] { false, true }).Lookahead);
        Assert.Equal(CardRewardLookaheadState.Unknown,
            RewardTutorHelper.SummarizeCardRewardLookahead(new[] { float.NaN, 0f }, -1, new[] { false, true }).Lookahead);
    }
}
