using System;
using System.Collections.Generic;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Pure-C# unit tests for Surface 9: Neow / Event Card Bundle / Pack Selection
/// (<c>NChooseABundleSelectionScreen</c> / SpireNet <c>DecisionKind.Bundle</c>):
///   1. Pack label &amp; Attack/Skill/Power/AvgCost profile formatting
///   2. Grounded Hover Whisper &amp; Deep Explain (<c>[H]</c>) naming actual pack cards &amp; Skip tradeoffs
///   3. Bundle action ranking &amp; canonical probability normalization for <c>%</c> pills
///   4. Golf Mode retroactive grading &amp; Blunder Mulligan on bundle choices
/// </summary>
public sealed class TutorBundleTests
{
    [Fact]
    public void FormatBundlePackLabel_NamesCardsAndTruncatesOverflow()
    {
        Assert.Equal(
            "Pack #1 (Pommel Strike, Shrug It Off, Inflame)",
            LocalTacticalExplainer.FormatBundlePackLabel(1, new[] { "Pommel Strike", "Shrug It Off", "Inflame" }));

        Assert.Equal(
            "Pack #2 (Bash, Cleave, Iron Wave, Defend +1)",
            LocalTacticalExplainer.FormatBundlePackLabel(2, new[] { "Bash", "Cleave", "Iron Wave", "Defend", "Anger" }, maxCardsShown: 4));

        Assert.Equal("Pack #3", LocalTacticalExplainer.FormatBundlePackLabel(3, Array.Empty<string>()));
    }

    [Fact]
    public void FormatBundleCompositionProfile_FormatsTypesAndAverageCost()
    {
        string balanced = LocalTacticalExplainer.FormatBundleCompositionProfile(3, attacks: 1, skills: 1, powers: 1, avgCost: 1.0f);
        Assert.Contains("1 Attack", balanced);
        Assert.Contains("1 Skill", balanced);
        Assert.Contains("1 Power", balanced);
        Assert.Contains("1.0 avg cost", balanced);

        string heavyAtk = LocalTacticalExplainer.FormatBundleCompositionProfile(3, attacks: 3, skills: 0, powers: 0, avgCost: 1.7f);
        Assert.Contains("3 Attacks", heavyAtk);
        Assert.DoesNotContain("Skill", heavyAtk);
        Assert.Contains("1.7 avg cost", heavyAtk);
    }

    [Fact]
    public void ExplainBundle_NamesActualCardsAndContrastsCurveAndComposition()
    {
        var ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Bundle,
            Act = 1,
            Floor = 1,
            PlayerHp = 80,
            PlayerMaxHp = 80,
            PlayerGold = 99,
            DeckSize = 10,
            HumanActionLabel = "Pack #2 (Bludgeon, Carnage, Heavy Blade)",
            GmActionLabel = "Pack #1 (Pommel Strike, Shrug It Off, Battle Trance)",
            ThirdActionLabel = "Pack #3 (Twin Strike, Headbutt, Flex)",
            HumanBundleCardsSummary = "Bludgeon, Carnage, Heavy Blade",
            GmBundleCardsSummary = "Pommel Strike, Shrug It Off, Battle Trance",
            ThirdBundleCardsSummary = "Twin Strike, Headbutt, Flex",
            HumanBundleCardCount = 3,
            GmBundleCardCount = 3,
            HumanBundleAttacks = 3,
            HumanBundleSkills = 0,
            HumanBundlePowers = 0,
            HumanBundleAvgCost = 2.3f,
            GmBundleAttacks = 1,
            GmBundleSkills = 2,
            GmBundlePowers = 0,
            GmBundleAvgCost = 0.7f,
            HumanActionRow = 1,
            GmActionRow = 0,
            HumanProb = 0.07f,
            GmProb = 0.76f,
            ThirdProb = 0.17f,
            EstimatedPwinDropPct = 6.4f,
            CalibratedPwin = 0.77f,
        };

        string gmHover = LocalTacticalExplainer.ExplainHover(ctx, HoverWhisperTier.GmPick);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(gmHover));
        Assert.Contains("Pommel Strike", gmHover);
        Assert.Contains("Shrug It Off", gmHover);

        string blunderHover = LocalTacticalExplainer.ExplainHover(ctx, HoverWhisperTier.Blunder);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(blunderHover));
        Assert.Contains("Bludgeon", blunderHover);
        Assert.Contains("Pommel Strike", blunderHover);
        Assert.Contains("0.7-energy curve", blunderHover);

        string deep = LocalTacticalExplainer.ExplainDeepParagraph(ctx);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(deep));
        Assert.True(LocalTacticalExplainer.CountSentences(deep) >= 3);
        Assert.Contains("Pommel Strike", deep);
        Assert.Contains("Bludgeon", deep);
        Assert.Contains("Twin Strike", deep);
        Assert.Contains("Macro takeaway:", deep);
    }

    [Fact]
    public void ExplainBundle_SkipScenarios_ExplainDeckBloatAndMissedPower()
    {
        // Case 1: GM recommends Skip to avoid deck bloat
        var gmSkipCtx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Bundle,
            Act = 2,
            Floor = 24,
            PlayerHp = 61,
            PlayerMaxHp = 80,
            PlayerGold = 145,
            DeckSize = 24,
            HumanActionLabel = "Pack #1 (Wild Strike, Clash, Flex)",
            GmActionLabel = "Skip",
            HumanBundleCardsSummary = "Wild Strike, Clash, Flex",
            HumanBundleCardCount = 3,
            HumanBundleAttacks = 2,
            HumanBundleSkills = 1,
            HumanBundleAvgCost = 0.7f,
            GmIsSkip = true,
            BundleCanSkip = true,
            HumanProb = 0.11f,
            GmProb = 0.79f,
            EstimatedPwinDropPct = 4.8f,
        };

        string skipGmHover = LocalTacticalExplainer.ExplainHover(gmSkipCtx, HoverWhisperTier.GmPick);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(skipGmHover));
        Assert.Contains("bloat", skipGmHover, StringComparison.OrdinalIgnoreCase);

        string takeBlunderHover = LocalTacticalExplainer.ExplainHover(gmSkipCtx, HoverWhisperTier.Blunder);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(takeBlunderHover));
        Assert.Contains("Wild Strike", takeBlunderHover);
        Assert.Contains("skips", takeBlunderHover, StringComparison.OrdinalIgnoreCase);

        string deepSkip = LocalTacticalExplainer.ExplainDeepParagraph(gmSkipCtx);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(deepSkip));
        Assert.Contains("Skip", deepSkip);
        Assert.Contains("Wild Strike", deepSkip);

        // Case 2: Human considers Skip when GM strongly wants Pack #1
        var humanSkipCtx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Bundle,
            Act = 1,
            Floor = 1,
            PlayerHp = 80,
            PlayerMaxHp = 80,
            PlayerGold = 99,
            DeckSize = 10,
            HumanActionLabel = "Skip",
            GmActionLabel = "Pack #1 (Pommel Strike, Inflame, Shrug It Off)",
            GmBundleCardsSummary = "Pommel Strike, Inflame, Shrug It Off",
            GmBundleCardCount = 3,
            GmBundleAttacks = 1,
            GmBundleSkills = 1,
            GmBundlePowers = 1,
            GmBundleAvgCost = 1.0f,
            HumanIsSkip = true,
            BundleCanSkip = true,
            HumanProb = 0.03f,
            GmProb = 0.85f,
            EstimatedPwinDropPct = 9.2f,
        };

        string skipBlunder = LocalTacticalExplainer.ExplainHover(humanSkipCtx, HoverWhisperTier.Blunder);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(skipBlunder));
        Assert.Contains("Pommel Strike", skipBlunder);
        Assert.Contains("Skipping", skipBlunder);
    }

    [Fact]
    public void RankBundleActions_RanksTopPackAndSkipCanonically()
    {
        float[] rawProbs = { 0.14f, 0.68f, 0.12f, 0.06f };
        bool[] legalMask = { true, true, true, true };
        float[] masked = new float[4];

        int legal = MoveBadgeVisibility.MaskAndRenormalizeLegalProbs(rawProbs, legalMask, 4, masked);
        Assert.Equal(4, legal);

        var inputs = new List<ActionGroupInput>
        {
            new() { RowIndex = 0, GroupKey = "BUNDLE:0", Probability = masked[0], RowScore = 0.4f },
            new() { RowIndex = 1, GroupKey = "BUNDLE:1", Probability = masked[1], RowScore = 2.1f },
            new() { RowIndex = 2, GroupKey = "BUNDLE:2", Probability = masked[2], RowScore = 0.2f },
            new() { RowIndex = 3, GroupKey = "BUNDLE:SKIP", Probability = masked[3], RowScore = -0.5f },
        };

        List<RankedActionGroup> ranked = MoveBadgeVisibility.RankActionGroups(inputs);
        Assert.Equal(4, ranked.Count);
        Assert.Equal("BUNDLE:1", ranked[0].GroupKey);
        Assert.Equal(1, ranked[0].RepresentativeRow);
        Assert.Equal("BUNDLE:0", ranked[1].GroupKey);
        Assert.Equal("BUNDLE:2", ranked[2].GroupKey);
        Assert.Equal("BUNDLE:SKIP", ranked[3].GroupKey);

        Assert.True(MoveBadgeVisibility.IsGroupGmPick(ranked, "BUNDLE:1", out RankedActionGroup topGrp));
        Assert.Equal(0, topGrp.RankIndex);
        Assert.False(MoveBadgeVisibility.IsGroupGmPick(ranked, "BUNDLE:SKIP", out RankedActionGroup skipGrp));
        Assert.Equal(3, skipGrp.RankIndex);
    }

    [Fact]
    public void GolfGrading_BundleChoice_GradesBestGoodBlunderAndTriggersMulligan()
    {
        var blunderCtx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Bundle,
            Act = 1,
            Floor = 1,
            PlayerHp = 80,
            PlayerMaxHp = 80,
            PlayerGold = 99,
            DeckSize = 10,
            HumanActionLabel = "Pack #2 (Clash, Wild Strike, Heavy Blade)",
            GmActionLabel = "Pack #1 (Pommel Strike, Shrug It Off, Inflame)",
            HumanBundleCardsSummary = "Clash, Wild Strike, Heavy Blade",
            GmBundleCardsSummary = "Pommel Strike, Shrug It Off, Inflame",
            HumanBundleCardCount = 3,
            GmBundleCardCount = 3,
            HumanBundleAttacks = 3,
            HumanBundleAvgCost = 1.0f,
            GmBundleAttacks = 1,
            GmBundleSkills = 1,
            GmBundlePowers = 1,
            GmBundleAvgCost = 1.0f,
            HumanProb = 0.05f,
            GmProb = 0.81f,
            EstimatedPwinDropPct = 11.4f,
        };

        var stats = new TutorGolfSessionStats();

        // 1. Choosing GM Pack #1 -> Best (★), 100% accuracy, no Mulligan
        TutorGolfVerdict best = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = true,
            ChosenProb = 0.81f,
            BestProb = 0.81f,
            DeltaPwinPp = 0f,
            HasCalibratedPwin = true,
            ChosenLabel = "Pack #1 (Pommel Strike, Shrug It Off, Inflame)",
            GmLabel = "Pack #1 (Pommel Strike, Shrug It Off, Inflame)",
            SurfaceName = "Bundle",
            Floor = 1,
            CritiqueContext = blunderCtx,
        });
        Assert.True(best.IsRated);
        Assert.Equal(TutorMoveGrade.Best, best.Grade);
        Assert.Equal(100f, best.MoveAccuracyPct);
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, best));
        stats.Record(best);

        // 2. Choosing weak Pack #2 -> Blunder (??), grounded "Oops!" naming actual cards, Mulligan fires when enabled
        TutorGolfVerdict blunder = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = false,
            ChosenProb = 0.05f,
            BestProb = 0.81f,
            DeltaPwinPp = 11.4f,
            HasCalibratedPwin = true,
            ChosenLabel = "Pack #2 (Clash, Wild Strike, Heavy Blade)",
            GmLabel = "Pack #1 (Pommel Strike, Shrug It Off, Inflame)",
            SurfaceName = "Bundle",
            Floor = 1,
            CritiqueContext = blunderCtx,
        });
        Assert.True(blunder.IsRated);
        Assert.Equal(TutorMoveGrade.Blunder, blunder.Grade);
        Assert.True(blunder.IsBlunder);
        Assert.StartsWith("Oops!", blunder.WhyExplanation);
        Assert.Contains("Pommel Strike", blunder.WhyExplanation);
        Assert.Contains("Clash", blunder.WhyExplanation);
        Assert.True(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, blunder));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: false, blunder));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Live, mulliganOnBlunder: true, blunder));
        stats.Record(blunder);

        // 3. Forced single-pack bundle (no skip) -> Unrated
        TutorGolfVerdict unrated = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 1,
            ChoseGmTop = true,
            ChosenProb = 1f,
            BestProb = 1f,
            ChosenLabel = "Pack #1 (Bash, Defend)",
            GmLabel = "Pack #1 (Bash, Defend)",
            SurfaceName = "Bundle",
            Floor = 1,
        });
        Assert.False(unrated.IsRated);
        Assert.Equal(TutorMoveGrade.Unrated, unrated.Grade);
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, unrated));

        Assert.Equal(2, stats.TotalGraded);
        Assert.Equal(1, stats.BestCount);
        Assert.Equal(1, stats.BlunderCount);
    }
}
