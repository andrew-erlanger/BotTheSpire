using System.Text.Json;
using BotTheSpire.FilmRoom;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class FilmRoomTrackerTests
{
    private static FilmRoomMoment MakeMoment(
        FilmRoomMomentKind kind,
        int floor,
        int seat,
        float deltaPp,
        float priority,
        bool isBot = false,
        string id = "",
        byte[]? png = null) => new FilmRoomMoment
    {
        Id = id,
        Kind = kind,
        Act = 1,
        Floor = floor,
        RoomName = "Combat",
        Character = isBot ? "SILENT" : "IRONCLAD",
        SeatIndex = seat,
        ActorName = isBot ? $"Bot{seat}" : "You",
        IsBot = isBot,
        PwinBeforePct = 60f,
        PwinAfterPct = Math.Clamp(60f + deltaPp, 0f, 100f),
        DeltaPp = deltaPp,
        ScorePriority = priority,
        PlayedLabel = $"Move_F{floor}",
        ScreenshotPngBytes = png,
    };

    [Fact]
    public void RingBuffer_EnforcesTop5CapacityAndEvictsLowestPriority()
    {
        var buf = new FilmRoomRingBuffer();
        Assert.Equal(5, buf.Capacity);

        float[] priorities = { 20f, 55f, 12f, 80f, 35f, 65f, 45f, 10f };
        for (int i = 0; i < priorities.Length; i++)
        {
            buf.TryAdd(MakeMoment(FilmRoomMomentKind.ClutchPlay, floor: i + 1, seat: 0, deltaPp: 16f + i, priority: priorities[i]));
        }

        Assert.Equal(5, buf.Count);
        List<FilmRoomMoment> ordered = buf.GetOrderedMoments();
        Assert.Equal(new[] { 80f, 65f, 55f, 45f, 35f }, ordered.Select(m => m.ScorePriority).ToArray());
    }

    [Fact]
    public void RingBuffer_DeduplicatesSameFloorSeatKind_KeepingHigherPriorityAndScreenshot()
    {
        var buf = new FilmRoomRingBuffer();
        byte[] fakePng = { 0x89, 0x50, 0x4E, 0x47 };

        bool first = buf.TryAdd(MakeMoment(FilmRoomMomentKind.SoloFumble, floor: 7, seat: 0, deltaPp: -18f, priority: 25f, id: "first", png: fakePng));
        bool weaker = buf.TryAdd(MakeMoment(FilmRoomMomentKind.SoloFumble, floor: 7, seat: 0, deltaPp: -16f, priority: 20f, id: "weaker"));
        bool stronger = buf.TryAdd(MakeMoment(FilmRoomMomentKind.SoloFumble, floor: 7, seat: 0, deltaPp: -28f, priority: 40f, id: "stronger", png: null));

        Assert.True(first);
        Assert.False(weaker);
        Assert.True(stronger);
        Assert.Equal(1, buf.Count);

        FilmRoomMoment kept = buf.GetOrderedMoments().Single();
        Assert.Equal("stronger", kept.Id);
        Assert.Equal(-28f, kept.DeltaPp);
        // Existing screenshot preserved when stronger replacement didn't capture a fresh one
        Assert.Equal(fakePng, kept.ScreenshotPngBytes);
    }

    [Fact]
    public void RingBuffer_AlwaysPreservesMostRecentManualClip_EvenWithLowerPriority()
    {
        var buf = new FilmRoomRingBuffer();

        buf.TryAdd(MakeMoment(FilmRoomMomentKind.ManualClip, floor: 2, seat: 0, deltaPp: 0f, priority: 5f, id: "manual_old"));
        buf.TryAdd(MakeMoment(FilmRoomMomentKind.ManualClip, floor: 4, seat: 0, deltaPp: 0f, priority: 6f, id: "manual_latest"));

        // Flood with 6 much higher-priority clutch plays
        for (int i = 0; i < 6; i++)
        {
            buf.TryAdd(MakeMoment(FilmRoomMomentKind.ClutchPlay, floor: 10 + i, seat: 0, deltaPp: 25f + i, priority: 50f + i * 10f, id: $"clutch_{i}"));
        }

        Assert.Equal(5, buf.Count);
        List<FilmRoomMoment> items = buf.GetOrderedMoments();
        Assert.Contains(items, m => m.Id == "manual_latest");
        Assert.DoesNotContain(items, m => m.Id == "manual_old");
        // Remaining 4 slots hold top 4 clutches (100, 90, 80, 70)
        Assert.Equal(new[] { "clutch_5", "clutch_4", "clutch_3", "clutch_2", "manual_latest" }, items.Select(m => m.Id).ToArray());
    }

    [Fact]
    public void RingBuffer_AlwaysPreservesBiggestSoloFumbleAndBiggestBotCrimeAndLatestManualClip()
    {
        var buf = new FilmRoomRingBuffer();

        buf.TryAdd(MakeMoment(FilmRoomMomentKind.SoloFumble, floor: 3, seat: 0, deltaPp: -16f, priority: 10f, id: "solo_small"));
        buf.TryAdd(MakeMoment(FilmRoomMomentKind.SoloFumble, floor: 5, seat: 0, deltaPp: -22f, priority: 15f, id: "solo_big"));
        buf.TryAdd(MakeMoment(FilmRoomMomentKind.BotCrime, floor: 6, seat: 1, deltaPp: -14f, priority: 12f, isBot: true, id: "bot_small"));
        buf.TryAdd(MakeMoment(FilmRoomMomentKind.BotCrime, floor: 8, seat: 2, deltaPp: -26f, priority: 18f, isBot: true, id: "bot_big"));
        buf.TryAdd(MakeMoment(FilmRoomMomentKind.ManualClip, floor: 9, seat: 0, deltaPp: 0f, priority: 8f, id: "manual_1"));

        // Add 5 very high priority clutches -> should NEVER evict manual_1, solo_big, or bot_big
        for (int i = 0; i < 5; i++)
        {
            buf.TryAdd(MakeMoment(FilmRoomMomentKind.ClutchPlay, floor: 20 + i, seat: 0, deltaPp: 30f + i, priority: 80f + i * 5f, id: $"clutch_{i}"));
        }

        Assert.Equal(5, buf.Count);
        List<FilmRoomMoment> items = buf.GetOrderedMoments();
        Assert.Contains(items, m => m.Id == "manual_1");
        Assert.Contains(items, m => m.Id == "solo_big");
        Assert.Contains(items, m => m.Id == "bot_big");
        Assert.Contains(items, m => m.Id == "clutch_4");
        Assert.Contains(items, m => m.Id == "clutch_3");
        Assert.DoesNotContain(items, m => m.Id == "solo_small");
        Assert.DoesNotContain(items, m => m.Id == "bot_small");
    }

    [Fact]
    public void Accumulator_PerSeatWpaAndCumulativeBotThrow_ComputedAccuratelyInCoop()
    {
        var acc = new FilmRoomAccumulator();
        acc.ResetForNewRun(isSolo: false, ascension: 5, seedString: "SPIRE42", localCharacter: "IRONCLAD", localPlayerName: "Host");
        acc.RegisterSeat(1, "Stargazer", "SILENT", isHuman: false, soulSummary: "Stargazer · Gremlin · Poison");
        acc.RegisterSeat(2, "IroncladBot", "DEFECT", isHuman: false, soulSummary: "IroncladBot · Tryhard · Frost");

        // Seat 0 (Human): +18.0pp clutch, -6.0pp minor mistake, -16.0pp fumble -> net -4.0pp, throw 22.0pp
        acc.RecordDecisionOutcome(0, isBot: false, countTowardGmAgreement: true, agreedWithGm: true,
            pwinBeforePct: 50f, pwinAfterPct: 68f, deltaPp: 18f, act: 1, floor: 3, roomName: "Combat", character: "IRONCLAD", actorName: "Host", playedLabel: "Bash");
        acc.RecordDecisionOutcome(0, isBot: false, countTowardGmAgreement: true, agreedWithGm: false,
            pwinBeforePct: 68f, pwinAfterPct: 62f, deltaPp: -6f, act: 1, floor: 4, roomName: "Combat", character: "IRONCLAD", actorName: "Host", playedLabel: "Strike");
        acc.RecordDecisionOutcome(0, isBot: false, countTowardGmAgreement: true, agreedWithGm: false,
            pwinBeforePct: 62f, pwinAfterPct: 46f, deltaPp: -16f, act: 1, floor: 5, roomName: "Combat", character: "IRONCLAD", actorName: "Host", playedLabel: "End Turn", gmPickLabel: "Defend", gmProbPct: 88f);

        // Seat 1 (Bot): +5.0pp, -14.5pp BotCrime, -19.0pp BotCrime -> net -28.5pp, throw 33.5pp, 2 major fumbles
        acc.RecordChatLine("Stargazer", isHuman: false, "trust the math");
        acc.RecordDecisionOutcome(1, isBot: true, countTowardGmAgreement: false, agreedWithGm: false,
            pwinBeforePct: 46f, pwinAfterPct: 51f, deltaPp: 5f, act: 1, floor: 5, roomName: "Combat", character: "SILENT", actorName: "Stargazer", playedLabel: "Defend", botSoulTag: "Stargazer · Gremlin · Poison");
        acc.RecordDecisionOutcome(1, isBot: true, countTowardGmAgreement: false, agreedWithGm: false,
            pwinBeforePct: 51f, pwinAfterPct: 36.5f, deltaPp: -14.5f, act: 1, floor: 6, roomName: "Combat", character: "SILENT", actorName: "Stargazer", playedLabel: "Acrobatics", botSoulTag: "Stargazer · Gremlin · Poison");
        acc.RecordDecisionOutcome(1, isBot: true, countTowardGmAgreement: false, agreedWithGm: false,
            pwinBeforePct: 36.5f, pwinAfterPct: 17.5f, deltaPp: -19.0f, act: 2, floor: 18, roomName: "Elite", character: "SILENT", actorName: "Stargazer", playedLabel: "End Turn", botSoulTag: "Stargazer · Gremlin · Poison");

        // Seat 2 (Bot): -10.0pp (not a BotCrime since > -12pp), +20.0pp ClutchPlay -> net +10.0pp, throw 10.0pp
        acc.RecordDecisionOutcome(2, isBot: true, countTowardGmAgreement: false, agreedWithGm: false,
            pwinBeforePct: 40f, pwinAfterPct: 30f, deltaPp: -10f, act: 2, floor: 19, roomName: "Combat", character: "DEFECT", actorName: "IroncladBot", playedLabel: "Zap");
        acc.RecordDecisionOutcome(2, isBot: true, countTowardGmAgreement: false, agreedWithGm: false,
            pwinBeforePct: 30f, pwinAfterPct: 50f, deltaPp: 20f, act: 2, floor: 20, roomName: "Boss", character: "DEFECT", actorName: "IroncladBot", playedLabel: "Glacier");

        FilmRoomRunSummary summary = acc.BuildSummary(isVictory: true);

        Assert.False(summary.IsSolo);
        Assert.True(summary.IsVictory);
        Assert.Equal(5, summary.Ascension);
        Assert.Equal(2, summary.FinalAct);
        Assert.Equal(20, summary.FinalFloor);
        Assert.Equal("SPIRE42", summary.SeedString);
        Assert.Equal(3, summary.SeatWpa.Count);

        SeatWpaEntry s0 = summary.SeatWpa[0];
        Assert.True(s0.IsHuman);
        Assert.Equal(-4.0f, s0.CumulativeWpaPp, precision: 2);
        Assert.Equal(22.0f, s0.CumulativeThrowPp, precision: 2);
        Assert.Equal(1, s0.MajorFumbles);
        Assert.Equal(1, s0.ClutchPlays);

        SeatWpaEntry s1 = summary.SeatWpa[1];
        Assert.False(s1.IsHuman);
        Assert.Equal(-28.5f, s1.CumulativeWpaPp, precision: 2);
        Assert.Equal(33.5f, s1.CumulativeThrowPp, precision: 2);
        Assert.Equal(2, s1.MajorFumbles);
        Assert.Equal(0, s1.ClutchPlays);

        SeatWpaEntry s2 = summary.SeatWpa[2];
        Assert.False(s2.IsHuman);
        Assert.Equal(10.0f, s2.CumulativeWpaPp, precision: 2);
        Assert.Equal(10.0f, s2.CumulativeThrowPp, precision: 2);
        Assert.Equal(0, s2.MajorFumbles);
        Assert.Equal(1, s2.ClutchPlays);

        // CumulativeBotThrowPp sums bot seats ONLY (33.5 + 10.0 = 43.5, excludes human 22.0)
        Assert.Equal(43.5f, summary.CumulativeBotThrowPp, precision: 2);

        // Biggest receipts populated accurately
        Assert.NotNull(summary.BiggestHumanFumble);
        Assert.Equal(FilmRoomMomentKind.CoopHumanFumble, summary.BiggestHumanFumble!.Kind);
        Assert.Equal(-16f, summary.BiggestHumanFumble.DeltaPp, precision: 2);

        Assert.NotNull(summary.BiggestBotCrime);
        Assert.Equal(FilmRoomMomentKind.BotCrime, summary.BiggestBotCrime!.Kind);
        Assert.Equal(-19.0f, summary.BiggestBotCrime.DeltaPp, precision: 2);
        Assert.Equal("Stargazer · Gremlin · Poison", summary.BiggestBotCrime.BotSoulTag);
        Assert.Single(summary.BiggestBotCrime.RecentChat);
        Assert.Equal("trust the math", summary.BiggestBotCrime.RecentChat[0].Text);

        Assert.NotNull(summary.BiggestClutch);
        Assert.Equal(20f, summary.BiggestClutch!.DeltaPp, precision: 2);
        Assert.Equal(2, summary.BiggestClutch.SeatIndex);
    }

    [Fact]
    public void Accumulator_SoloInvariants_GuaranteeZeroBotEntriesAndZeroBotThrow()
    {
        var acc = new FilmRoomAccumulator();
        acc.ResetForNewRun(isSolo: true, ascension: 10, seedString: "SOLO99", localCharacter: "WATCHER", localPlayerName: "SoloHero");

        // Attempt to inject bot seat, bot decision, and bot moment on a 1P Solo run — all must be ignored!
        acc.RegisterSeat(1, "PhantomBot", "SILENT", isHuman: false, soulSummary: "Should Not Appear");
        FilmRoomMoment? botDecision = acc.RecordDecisionOutcome(
            seatIndex: 1, isBot: true, countTowardGmAgreement: false, agreedWithGm: false,
            pwinBeforePct: 70f, pwinAfterPct: 40f, deltaPp: -30f, act: 1, floor: 4, roomName: "Combat",
            character: "SILENT", actorName: "PhantomBot", playedLabel: "Throw");
        bool botManual = acc.TryCaptureMoment(MakeMoment(FilmRoomMomentKind.BotCrime, floor: 5, seat: 1, deltaPp: -25f, priority: 99f, isBot: true));

        // Record real Solo fumble (-18pp)
        FilmRoomMoment? soloFumble = acc.RecordDecisionOutcome(
            seatIndex: 0, isBot: false, countTowardGmAgreement: true, agreedWithGm: false,
            pwinBeforePct: 65f, pwinAfterPct: 47f, deltaPp: -18f, act: 1, floor: 6, roomName: "Elite",
            character: "WATCHER", actorName: "SoloHero", playedLabel: "End Turn", gmPickLabel: "Eruption", gmProbPct: 91f);

        Assert.Null(botDecision);
        Assert.False(botManual);
        Assert.NotNull(soloFumble);
        Assert.Equal(FilmRoomMomentKind.SoloFumble, soloFumble!.Kind);

        FilmRoomRunSummary summary = acc.BuildSummary(isVictory: false);

        Assert.True(summary.IsSolo);
        Assert.False(summary.IsVictory);
        Assert.Single(summary.SeatWpa);
        Assert.All(summary.SeatWpa, s => Assert.True(s.IsHuman));
        Assert.Equal(0f, summary.CumulativeBotThrowPp);
        Assert.Null(summary.BiggestBotCrime);
        Assert.All(summary.TopMoments, m =>
        {
            Assert.False(m.IsBot);
            Assert.NotEqual(FilmRoomMomentKind.BotCrime, m.Kind);
        });
        Assert.NotNull(summary.BiggestHumanFumble);
        Assert.Equal(FilmRoomMomentKind.SoloFumble, summary.BiggestHumanFumble!.Kind);
        Assert.Equal(1, summary.MajorFumbleCount);
    }

    [Fact]
    public void Accumulator_GmAgreementMath_ExactAcrossZeroPartialAndFullAgreement()
    {
        var acc = new FilmRoomAccumulator();
        acc.ResetForNewRun(isSolo: true, ascension: 0, seedString: "GM1", localCharacter: "IRONCLAD", localPlayerName: "You");

        // Zero decisions -> 0% (never NaN)
        FilmRoomRunSummary empty = acc.BuildSummary(isVictory: false);
        Assert.Equal(0, empty.TotalEvaluatedDecisions);
        Assert.Equal(0f, empty.GmAgreementPct);

        // 7 agreed + 3 disagreed = 70%
        for (int i = 0; i < 10; i++)
        {
            bool agreed = i < 7;
            acc.RecordDecisionOutcome(
                seatIndex: 0, isBot: false, countTowardGmAgreement: true, agreedWithGm: agreed,
                pwinBeforePct: 55f, pwinAfterPct: agreed ? 56f : 50f, deltaPp: agreed ? 1f : -5f,
                act: 1, floor: i + 1, roomName: "Combat", character: "IRONCLAD", actorName: "You");
        }

        FilmRoomRunSummary s70 = acc.BuildSummary(isVictory: true);
        Assert.Equal(10, s70.TotalEvaluatedDecisions);
        Assert.Equal(70f, s70.GmAgreementPct, precision: 2);

        // Reset and verify 100% agreement + bot decisions do not affect human GM agreement
        acc.ResetForNewRun(isSolo: false, ascension: 1, seedString: "GM2", localCharacter: "SILENT", localPlayerName: "You");
        for (int i = 0; i < 4; i++)
        {
            acc.RecordDecisionOutcome(
                seatIndex: 0, isBot: false, countTowardGmAgreement: true, agreedWithGm: true,
                pwinBeforePct: 60f, pwinAfterPct: 62f, deltaPp: 2f,
                act: 1, floor: i + 1, roomName: "CardReward", character: "SILENT", actorName: "You");
        }
        // Bot decision with countTowardGmAgreement=true should STILL be ignored for human GM agreement
        acc.RecordDecisionOutcome(
            seatIndex: 1, isBot: true, countTowardGmAgreement: true, agreedWithGm: false,
            pwinBeforePct: 62f, pwinAfterPct: 48f, deltaPp: -14f,
            act: 1, floor: 5, roomName: "Combat", character: "DEFECT", actorName: "Bot1");

        FilmRoomRunSummary s100 = acc.BuildSummary(isVictory: true);
        Assert.Equal(4, s100.TotalEvaluatedDecisions);
        Assert.Equal(100f, s100.GmAgreementPct, precision: 2);
    }

    [Fact]
    public void Accumulator_AutoCaptureThresholdsAndChatSnapshotAndJsonRoundTrip()
    {
        var acc = new FilmRoomAccumulator();
        acc.ResetForNewRun(isSolo: false, ascension: 2, seedString: "THRESH", localCharacter: "IRONCLAD", localPlayerName: "You");

        // Record 6 chat lines -> snapshot keeps most recent 4
        for (int i = 1; i <= 6; i++)
        {
            acc.RecordChatLine($"Speaker{i}", isHuman: i % 2 == 0, $"Line {i}");
        }

        // Just below thresholds -> NO auto-capture
        Assert.Null(acc.RecordDecisionOutcome(0, isBot: false, false, false, 60f, 45.1f, -14.9f, 1, 2, "Combat", "IRONCLAD", "You"));
        Assert.Null(acc.RecordDecisionOutcome(1, isBot: true, false, false, 60f, 48.1f, -11.9f, 1, 2, "Combat", "SILENT", "Bot1"));
        Assert.Null(acc.RecordDecisionOutcome(0, isBot: false, false, false, 50f, 64.9f, 14.9f, 1, 2, "Combat", "IRONCLAD", "You"));

        // Exact thresholds -> auto-capture fires!
        FilmRoomMoment? mFumble = acc.RecordDecisionOutcome(0, isBot: false, false, false, 60f, 45f, -15f, 1, 3, "Combat", "IRONCLAD", "You");
        FilmRoomMoment? mBot = acc.RecordDecisionOutcome(1, isBot: true, false, false, 60f, 48f, -12f, 1, 4, "Combat", "SILENT", "Bot1", screenshotPngBytes: new byte[] { 1, 2, 3 });
        FilmRoomMoment? mClutch = acc.RecordDecisionOutcome(0, isBot: false, false, false, 40f, 55f, 15f, 1, 5, "Combat", "IRONCLAD", "You");

        Assert.NotNull(mFumble);
        Assert.Equal(FilmRoomMomentKind.CoopHumanFumble, mFumble!.Kind);
        Assert.NotNull(mBot);
        Assert.Equal(FilmRoomMomentKind.BotCrime, mBot!.Kind);
        Assert.Equal(4, mBot.RecentChat.Count);
        Assert.Equal(new[] { "Line 3", "Line 4", "Line 5", "Line 6" }, mBot.RecentChat.Select(c => c.Text).ToArray());
        Assert.NotNull(mClutch);
        Assert.Equal(FilmRoomMomentKind.ClutchPlay, mClutch!.Kind);

        // Sparkline ignores NaN/Infinity and clamps to [0, 100]
        acc.RecordPwinSample(1, 6, float.NaN, "Event", 0f, 0);
        acc.RecordPwinSample(1, 6, 135f, "Event", 5f, 0);
        FilmRoomRunSummary summary = acc.BuildSummary(isVictory: true);
        Assert.Equal(100f, summary.Sparkline.Last().PwinPct);

        // JSON serialization omits ScreenshotPngBytes cleanly and round-trips core fields
        string json = JsonSerializer.Serialize(summary);
        Assert.DoesNotContain("ScreenshotPngBytes", json);
        FilmRoomRunSummary? decoded = JsonSerializer.Deserialize<FilmRoomRunSummary>(json);
        Assert.NotNull(decoded);
        Assert.Equal("THRESH", decoded!.SeedString);
        Assert.Equal(3, decoded.TopMoments.Count);
    }

    [Fact]
    public void ManualClip_ThreePressesOnFloor1_AllSurviveAndMapIntoFumbleCardSwitcherOnSoloAndCoop()
    {
        // 1. Solo run: press F9 (ManualClip) 3 times on Floor 1 Seat 0
        var soloAcc = new FilmRoomAccumulator();
        soloAcc.ResetForNewRun(isSolo: true, ascension: 0, seedString: "F9SOLO", localCharacter: "IRONCLAD", localPlayerName: "Andrew");

        for (int i = 1; i <= 3; i++)
        {
            bool kept = soloAcc.TryCaptureMoment(new FilmRoomMoment
            {
                Kind = FilmRoomMomentKind.ManualClip,
                Act = 1,
                Floor = 1,
                RoomName = "Combat",
                Character = "IRONCLAD",
                SeatIndex = 0,
                ActorName = "Andrew",
                IsBot = false,
                PwinBeforePct = 50f + i,
                PwinAfterPct = 50f + i,
                DeltaPp = 0f,
                PlayedLabel = $"F9 Clip #{i} · Combat",
                ScreenshotPngBytes = new byte[] { 0x89, 0x50, 0x4E, (byte)i },
            });
            Assert.True(kept);
        }

        FilmRoomRunSummary soloSummary = soloAcc.BuildSummary(isVictory: false);
        Assert.Equal(3, soloSummary.TopMoments.Count);
        Assert.Equal(3, soloSummary.TopMoments.Select(m => m.Id).Distinct().Count());
        Assert.All(soloSummary.TopMoments, m =>
        {
            Assert.Equal(FilmRoomMomentKind.ManualClip, m.Kind);
            Assert.Equal(1, m.Floor);
        });

        FumbleCardPayload soloPayload = FilmRoomBridge.ToCardPayloadPure(soloSummary);
        Assert.Equal(3, soloPayload.Moments.Count);
        Assert.All(soloPayload.Moments, m => Assert.True(m.IsManualClip));

        // Verify Solo templates (A, B, D) all see all 3 clips & format "Clip 1 / 3" .. "Clip 3 / 3"
        foreach (FumbleCardTemplate tpl in new[]
        {
            FumbleCardTemplate.ConceptA_FomoReceipt,
            FumbleCardTemplate.ConceptB_CurseCard,
            FumbleCardTemplate.ConceptD_WideAutopsy,
        })
        {
            List<FumbleMomentCard> tplMoments = soloPayload.SelectMomentsForTemplate(tpl);
            Assert.Equal(3, tplMoments.Count);
            for (int idx = 0; idx < 3; idx++)
            {
                FumbleMomentCard resolved = soloPayload.ResolveMoment(tpl, idx);
                Assert.Same(tplMoments[idx], resolved);
                string switcherLabel = FumbleCardFileHelper.FormatMomentSwitcherLabel(resolved, idx, tplMoments.Count);
                Assert.StartsWith($"Clip {idx + 1} / 3", switcherLabel, StringComparison.Ordinal);
            }
        }

        // 2. Co-op run with a BotCrime + 3 ManualClips on Floor 1: Concept C and A/B/D ALL include all 3 ManualClips!
        var coopAcc = new FilmRoomAccumulator();
        coopAcc.ResetForNewRun(isSolo: false, ascension: 5, seedString: "F9COOP", localCharacter: "IRONCLAD", localPlayerName: "Andrew");
        coopAcc.RegisterSeat(1, "Stargazer", "REGENT", isHuman: false, soulSummary: "Stargazer · Chaos Engine · Stars");
        coopAcc.RecordDecisionOutcome(
            seatIndex: 1, isBot: true, countTowardGmAgreement: false, agreedWithGm: false,
            pwinBeforePct: 70f, pwinAfterPct: 45f, deltaPp: -25f, act: 1, floor: 2,
            roomName: "Combat", character: "REGENT", actorName: "Stargazer",
            playedLabel: "End Turn", botSoulTag: "Stargazer · Chaos Engine · Stars");

        for (int i = 1; i <= 3; i++)
        {
            Assert.True(coopAcc.TryCaptureMoment(new FilmRoomMoment
            {
                Kind = FilmRoomMomentKind.ManualClip,
                Act = 1,
                Floor = 1,
                RoomName = "Combat",
                Character = "IRONCLAD",
                SeatIndex = 0,
                ActorName = "Andrew",
                IsBot = false,
                PwinBeforePct = 52f,
                PwinAfterPct = 52f,
                DeltaPp = 0f,
                PlayedLabel = $"F9 Clip #{i} · Combat",
            }));
        }

        FilmRoomRunSummary coopSummary = coopAcc.BuildSummary(isVictory: false);
        Assert.Equal(4, coopSummary.TopMoments.Count);
        Assert.Equal(3, coopSummary.TopMoments.Count(m => m.Kind == FilmRoomMomentKind.ManualClip));

        FumbleCardPayload coopPayload = FilmRoomBridge.ToCardPayloadPure(coopSummary);
        Assert.Equal(4, coopPayload.Moments.Count);
        List<FumbleMomentCard> conceptCMoments = coopPayload.SelectMomentsForTemplate(FumbleCardTemplate.ConceptC_BotReceipt);
        Assert.Equal(4, conceptCMoments.Count);
        Assert.Equal(3, conceptCMoments.Count(m => m.IsManualClip));
        Assert.Equal(1, conceptCMoments.Count(m => m.IsBotReceiptMoment));
        // Clicking Next across Concept C resolves every distinct moment without getting stuck on BotCrime
        Assert.Equal(4, Enumerable.Range(0, 4).Select(i => coopPayload.ResolveMoment(FumbleCardTemplate.ConceptC_BotReceipt, i)).Distinct().Count());
    }

    [Fact]
    public void RingBuffer_ManualClips_KeepUpTo5AndEvictOldestOnlyWhenFull_WhileProtectingFumbleAndBotCrime()
    {
        // Pure ManualClip overflow: 6 F9 presses on Floor 1 -> keeps 5 newest, evicts clip #1
        var pureBuf = new FilmRoomRingBuffer();
        for (int i = 1; i <= 6; i++)
        {
            Assert.True(pureBuf.TryAdd(MakeMoment(
                FilmRoomMomentKind.ManualClip, floor: 1, seat: 0, deltaPp: 0f, priority: 22f, id: $"clip_{i}")));
        }

        Assert.Equal(5, pureBuf.Count);
        List<FilmRoomMoment> pureItems = pureBuf.GetOrderedMoments();
        Assert.DoesNotContain(pureItems, m => m.Id == "clip_1");
        Assert.Equal(new[] { "clip_6", "clip_5", "clip_4", "clip_3", "clip_2" }, pureItems.Select(m => m.Id).ToArray());

        // Mixed buffer: SoloFumble + BotCrime + 4 ManualClips on Floor 1 -> Fumble & BotCrime protected, oldest clip evicted
        var mixedBuf = new FilmRoomRingBuffer();
        mixedBuf.TryAdd(MakeMoment(FilmRoomMomentKind.SoloFumble, floor: 2, seat: 0, deltaPp: -18f, priority: 18f, id: "solo_fumble"));
        mixedBuf.TryAdd(MakeMoment(FilmRoomMomentKind.BotCrime, floor: 3, seat: 1, deltaPp: -15f, priority: 16f, isBot: true, id: "bot_crime"));
        for (int i = 1; i <= 4; i++)
        {
            Assert.True(mixedBuf.TryAdd(MakeMoment(
                FilmRoomMomentKind.ManualClip, floor: 1, seat: 0, deltaPp: 0f, priority: 22f, id: $"f9_{i}")));
        }

        Assert.Equal(5, mixedBuf.Count);
        List<FilmRoomMoment> mixedItems = mixedBuf.GetOrderedMoments();
        Assert.Contains(mixedItems, m => m.Id == "solo_fumble");
        Assert.Contains(mixedItems, m => m.Id == "bot_crime");
        Assert.Contains(mixedItems, m => m.Id == "f9_4");
        Assert.Contains(mixedItems, m => m.Id == "f9_3");
        Assert.Contains(mixedItems, m => m.Id == "f9_2");
        Assert.DoesNotContain(mixedItems, m => m.Id == "f9_1");
    }
}
