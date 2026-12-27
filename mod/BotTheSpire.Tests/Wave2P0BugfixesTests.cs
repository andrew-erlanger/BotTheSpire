using System;
using System.Collections.Generic;
using BotTheSpire.Net;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class Wave2P0BugfixesTests
{
    // =========================================================================
    //  Bug 1: Hybrid Multiplayer BRB End-Turn Freeze (LocalAfkChoiceSyncHelper)
    // =========================================================================

    [Fact]
    public void LocalAfkChoiceSync_RelaysReservedUnsyncedMultiplayerChoice()
    {
        Assert.True(LocalAfkChoiceSyncHelper.ShouldSyncLocalAfkChoice(
            hasReservedChoiceId: true,
            alreadySynced: false,
            isMultiplayerNetService: true));
    }

    [Fact]
    public void LocalAfkChoiceSync_SkipsWhenAlreadySyncedUnreservedOrSingleplayer()
    {
        Assert.False(LocalAfkChoiceSyncHelper.ShouldSyncLocalAfkChoice(
            hasReservedChoiceId: true,
            alreadySynced: true,
            isMultiplayerNetService: true));
        Assert.False(LocalAfkChoiceSyncHelper.ShouldSyncLocalAfkChoice(
            hasReservedChoiceId: false,
            alreadySynced: false,
            isMultiplayerNetService: true));
        Assert.False(LocalAfkChoiceSyncHelper.ShouldSyncLocalAfkChoice(
            hasReservedChoiceId: true,
            alreadySynced: false,
            isMultiplayerNetService: false));
    }

    [Fact]
    public void LocalAfkChoiceSync_TracksOnlyLocalSeatWhileAfkActive()
    {
        Assert.True(LocalAfkChoiceSyncHelper.ShouldTrackReservedChoiceForAfk(true, true));
        Assert.False(LocalAfkChoiceSyncHelper.ShouldTrackReservedChoiceForAfk(false, true));
        Assert.False(LocalAfkChoiceSyncHelper.ShouldTrackReservedChoiceForAfk(true, false));
        Assert.False(LocalAfkChoiceSyncHelper.ShouldTrackReservedChoiceForAfk(false, false));
    }

    [Theory]
    [InlineData(0, 1, 1, 0, 0)]
    [InlineData(3, -1, 5, 0, 3)]
    [InlineData(3, 5, 2, 3, 3)]
    [InlineData(5, 1, 2, 1, 2)]
    public void LocalAfkChoiceSync_ClampsSelectionRangeSafely(
        int optionCount, int minIn, int maxIn, int expectedMin, int expectedMax)
    {
        var (effMin, effMax) = LocalAfkChoiceSyncHelper.ComputeSafeSelectionRange(optionCount, minIn, maxIn);
        Assert.Equal(expectedMin, effMin);
        Assert.Equal(expectedMax, effMax);
    }

    [Fact]
    public void LocalAfkChoiceSync_TryClaimCompletionIsStrictlyOnce()
    {
        int flag = 0;
        Assert.True(LocalAfkChoiceSyncHelper.TryClaimCompletion(ref flag));
        Assert.False(LocalAfkChoiceSyncHelper.TryClaimCompletion(ref flag));
        Assert.False(LocalAfkChoiceSyncHelper.TryClaimCompletion(ref flag));
    }

    // =========================================================================
    //  Bug 2: Rest Site Mend vs Smith Visual/Advice Contradiction
    // =========================================================================

    [Fact]
    public void RestSiteAggregation_ThreeWayMendSplitNeverBeatsSmith()
    {
        // Classic co-op contradiction: Smith = 38%, Mend split across 3 allies = 22% + 18% + 15% = 55% summed.
        var candidates = new List<RestSiteOptionCandidate>
        {
            new() { RowIndex = 0, OptionIndex = 0, AuxSeat = -1, Probability = 0.07f, RowScore = 0.2f }, // Rest
            new() { RowIndex = 1, OptionIndex = 1, AuxSeat = -1, Probability = 0.38f, RowScore = 2.1f }, // Smith
            new() { RowIndex = 2, OptionIndex = 2, AuxSeat = 1, Probability = 0.22f, RowScore = 1.5f, IsMend = true, HasTargetHp = true, TargetHp = 40, TargetMaxHp = 70 },
            new() { RowIndex = 3, OptionIndex = 2, AuxSeat = 2, Probability = 0.18f, RowScore = 1.3f, IsMend = true, HasTargetHp = true, TargetHp = 45, TargetMaxHp = 66 },
            new() { RowIndex = 4, OptionIndex = 2, AuxSeat = 3, Probability = 0.15f, RowScore = 1.1f, IsMend = true, HasTargetHp = true, TargetHp = 55, TargetMaxHp = 80 },
        };

        List<RankedRestSiteOption> ranked = RestSiteTutorAggregationHelper.RankOptions(candidates);

        // Both visual overlay (MergeDisplayProbability = Max) and text ranking pick Smith @ 38%!
        Assert.Equal(3, ranked.Count);
        Assert.Equal(1, ranked[0].OptionIndex);
        Assert.Equal(1, ranked[0].RepresentativeRow);
        Assert.Equal(0.38f, ranked[0].DisplayProbability, 4);

        // Mend is #2 with Max = 22% (best ally seat 1), even though Summed = 55% > 38%!
        Assert.Equal(2, ranked[1].OptionIndex);
        Assert.Equal(2, ranked[1].RepresentativeRow);
        Assert.Equal(1, ranked[1].RepresentativeAuxSeat);
        Assert.Equal(0.22f, ranked[1].DisplayProbability, 4);
        Assert.Equal(0.55f, ranked[1].SummedProbability, 4);
        Assert.Equal(3, ranked[1].TargetCount);

        // Overlay iterative merge matches RankOptions DisplayProbability identically!
        float badgeMend = 0f;
        badgeMend = RestSiteTutorAggregationHelper.MergeDisplayProbability(badgeMend, 0.22f);
        badgeMend = RestSiteTutorAggregationHelper.MergeDisplayProbability(badgeMend, 0.18f);
        badgeMend = RestSiteTutorAggregationHelper.MergeDisplayProbability(badgeMend, 0.15f);
        Assert.Equal(ranked[1].DisplayProbability, badgeMend, 4);
        Assert.True(ranked[0].DisplayProbability > badgeMend);
    }

    [Fact]
    public void RestSiteAggregation_LowHpAllyMendWinsAndMatchesBothSurfaces()
    {
        var candidates = new List<RestSiteOptionCandidate>
        {
            new() { RowIndex = 0, OptionIndex = 1, AuxSeat = -1, Probability = 0.28f, RowScore = 1.4f }, // Smith
            new() { RowIndex = 1, OptionIndex = 2, AuxSeat = 1, Probability = 0.56f, RowScore = 2.6f, IsMend = true, HasTargetHp = true, TargetHp = 12, TargetMaxHp = 70 },
            new() { RowIndex = 2, OptionIndex = 2, AuxSeat = 2, Probability = 0.10f, RowScore = 0.4f, IsMend = true, HasTargetHp = true, TargetHp = 60, TargetMaxHp = 66 },
            new() { RowIndex = 3, OptionIndex = 2, AuxSeat = 3, Probability = 0.06f, RowScore = 0.1f, IsMend = true, HasTargetHp = true, TargetHp = 80, TargetMaxHp = 80 },
        };

        List<RankedRestSiteOption> ranked = RestSiteTutorAggregationHelper.RankOptions(candidates);

        Assert.Equal(2, ranked[0].OptionIndex);
        Assert.Equal(1, ranked[0].RepresentativeRow);
        Assert.Equal(1, ranked[0].RepresentativeAuxSeat);
        Assert.Equal(0.56f, ranked[0].DisplayProbability, 4);
        Assert.False(ranked[0].IsBestTargetFullHp);
        Assert.Equal(0.56f, RestSiteTutorAggregationHelper.LookupDisplayProbability(ranked, RestSiteTutorAggregationHelper.BuildOptionGroupKey(2)), 4);
        Assert.Equal(0.28f, RestSiteTutorAggregationHelper.LookupDisplayProbability(ranked, RestSiteTutorAggregationHelper.BuildOptionGroupKey(1)), 4);
    }

    [Fact]
    public void RestSiteAggregation_FlagsFullHpMendAndSharesCanonicalGroupKey()
    {
        var candidates = new List<RestSiteOptionCandidate>
        {
            new() { RowIndex = 0, OptionIndex = 0, AuxSeat = -1, Probability = 0.45f, RowScore = 1.8f }, // Smith
            new() { RowIndex = 1, OptionIndex = 2, AuxSeat = 1, Probability = 0.20f, RowScore = 0.9f, IsMend = true, HasTargetHp = true, TargetHp = 70, TargetMaxHp = 70 },
            new() { RowIndex = 2, OptionIndex = 2, AuxSeat = 2, Probability = 0.19f, RowScore = 0.8f, IsMend = true, HasTargetHp = true, TargetHp = 66, TargetMaxHp = 66 },
            new() { RowIndex = 3, OptionIndex = 3, AuxSeat = -1, IsProceed = true, Probability = 0.01f, RowScore = -3.0f },
        };

        List<RankedRestSiteOption> ranked = RestSiteTutorAggregationHelper.RankOptions(candidates);

        Assert.Equal(3, ranked.Count);
        Assert.Equal(RestSiteTutorAggregationHelper.BuildOptionGroupKey(0), ranked[0].GroupKey);
        Assert.Equal(RestSiteTutorAggregationHelper.BuildOptionGroupKey(2), ranked[1].GroupKey);
        Assert.True(ranked[1].IsBestTargetFullHp);
        Assert.Equal(RestSiteTutorAggregationHelper.ProceedGroupKey, ranked[2].GroupKey);
        Assert.True(ranked[2].IsProceed);
    }

    // =========================================================================
    //  Bug 3: Golf Mulligan Flow, Race Guards, Patch Arg Extraction & Scoring
    // =========================================================================

    [Fact]
    public void GolfMulligan_PlayAnywayAbortsWithZeroPenaltyWhenContextOrMoveStale()
    {
        Assert.Equal(
            GolfMulliganPlayAnywayOutcome.CommitAndRecord,
            GolfMulliganFlowHelper.ResolvePlayAnywayOutcome(contextStillValid: true, canCommitMove: true));
        Assert.Equal(
            GolfMulliganPlayAnywayOutcome.AbortStaleNoPenalty,
            GolfMulliganFlowHelper.ResolvePlayAnywayOutcome(contextStillValid: false, canCommitMove: true));
        Assert.Equal(
            GolfMulliganPlayAnywayOutcome.AbortStaleNoPenalty,
            GolfMulliganFlowHelper.ResolvePlayAnywayOutcome(contextStillValid: true, canCommitMove: false));
        Assert.Equal(
            GolfMulliganPlayAnywayOutcome.AbortStaleNoPenalty,
            GolfMulliganFlowHelper.ResolvePlayAnywayOutcome(contextStillValid: false, canCommitMove: false));
    }

    [Fact]
    public void GolfMulligan_DismissesOnModeToggleOrInvalidContext()
    {
        Assert.False(GolfMulliganFlowHelper.ShouldDismissOpenMulligan(true, true, true, true));
        Assert.True(GolfMulliganFlowHelper.ShouldDismissOpenMulligan(false, true, true, true));
        Assert.True(GolfMulliganFlowHelper.ShouldDismissOpenMulligan(true, false, true, true));
        Assert.True(GolfMulliganFlowHelper.ShouldDismissOpenMulligan(true, true, false, true));
        Assert.True(GolfMulliganFlowHelper.ShouldDismissOpenMulligan(true, true, true, false));
    }

    [Fact]
    public void GolfMulligan_RestoresEventOptionsAndClearsBypassFlagsSafely()
    {
        Assert.True(GolfMulliganFlowHelper.ShouldRestoreEventOptionsOnTakeBack(viaUiClick: false, isSharedEvent: false, isEventFinished: false));
        Assert.False(GolfMulliganFlowHelper.ShouldRestoreEventOptionsOnTakeBack(viaUiClick: true, isSharedEvent: false, isEventFinished: false));
        Assert.False(GolfMulliganFlowHelper.ShouldRestoreEventOptionsOnTakeBack(viaUiClick: false, isSharedEvent: true, isEventFinished: false));
        Assert.False(GolfMulliganFlowHelper.ShouldRestoreEventOptionsOnTakeBack(viaUiClick: false, isSharedEvent: false, isEventFinished: true));

        Assert.True(GolfMulliganFlowHelper.ShouldClearRestBypassAfterDispatch(dispatchedViaAsyncButton: false));
        Assert.False(GolfMulliganFlowHelper.ShouldClearRestBypassAfterDispatch(dispatchedViaAsyncButton: true));
        Assert.True(GolfMulliganFlowHelper.ShouldClearShopBypassAfterDispatch(hasActiveSynchronizerTask: false));
        Assert.False(GolfMulliganFlowHelper.ShouldClearShopBypassAfterDispatch(hasActiveSynchronizerTask: true));
    }

    [Fact]
    public void GolfMulligan_ExtractFirstArgWorksAcrossAnyParameterName()
    {
        object sentinel = new object();
        Assert.Same(sentinel, GolfMulliganFlowHelper.ExtractFirstArg<object>(new[] { sentinel }));
        Assert.Null(GolfMulliganFlowHelper.ExtractFirstArg<string>(new[] { sentinel }));
        Assert.Null(GolfMulliganFlowHelper.ExtractFirstArg<object>(Array.Empty<object>()));
        Assert.Null(GolfMulliganFlowHelper.ExtractFirstArg<object>(null));
    }

    [Fact]
    public void GolfMulligan_OnlyBlunderInGolfWithMulliganOnPausesAndTakeBackLeavesStatsUntouched()
    {
        var stats = new TutorGolfSessionStats();
        TutorGolfVerdict best = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = true,
            ChosenProb = 0.70f,
            BestProb = 0.70f,
            DeltaPwinPp = 0f,
            HasCalibratedPwin = true,
            ChosenLabel = "Glitterstream",
            GmLabel = "Glitterstream",
            SurfaceName = "CombatPlayCard",
            Floor = 10,
        });
        stats.Record(best);

        TutorGolfVerdict blunder = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = false,
            ChosenProb = 0.02f,
            BestProb = 0.78f,
            DeltaPwinPp = 13.4f,
            HasCalibratedPwin = true,
            ChosenLabel = "Strike",
            GmLabel = "Secret Weapon",
            SurfaceName = "DeckUpgrade",
            Floor = 10,
        });

        Assert.True(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, blunder));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: false, blunder));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Live, mulliganOnBlunder: true, blunder));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, best));

        // Simulate Take Back: verdict is NOT recorded, so Accuracy stays 100%, BlunderCount stays 0.
        Assert.Equal(1, stats.TotalGraded);
        Assert.Equal(0, stats.BlunderCount);
        Assert.Equal(100f, stats.AccuracyPct, 3);
    }
}
