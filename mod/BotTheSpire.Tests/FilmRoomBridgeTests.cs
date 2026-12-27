using System;
using System.Collections.Generic;
using BotTheSpire.FilmRoom;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class FilmRoomBridgeTests
{
    [Fact]
    public void ToCardPayloadPure_CoopSummary_MapsSparklineWpaMomentsChatAndDecodedScreenshot()
    {
        var acc = new FilmRoomAccumulator();
        acc.ResetForNewRun(isSolo: false, ascension: 10, seedString: "COOP777", localCharacter: "IRONCLAD", localPlayerName: "Andrew");
        acc.RegisterSeat(1, "Stargazer", "REGENT", isHuman: false, soulSummary: "Stargazer · Chaos Engine · Stars");

        acc.RecordChatLine("Andrew", isHuman: true, "use pot on me");
        acc.RecordChatLine("Stargazer", isHuman: false, "saving for act 3");

        byte[] fakePng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        acc.RecordDecisionOutcome(
            seatIndex: 0, isBot: false, countTowardGmAgreement: true, agreedWithGm: true,
            pwinBeforePct: 55f, pwinAfterPct: 75f, deltaPp: +20f, act: 1, floor: 12,
            roomName: "Elite", character: "IRONCLAD", actorName: "Andrew",
            playedLabel: "Impervious", gmPickLabel: "Impervious", gmProbPct: 91f);
        acc.RecordDecisionOutcome(
            seatIndex: 1, isBot: true, countTowardGmAgreement: false, agreedWithGm: false,
            pwinBeforePct: 75f, pwinAfterPct: 47f, deltaPp: -28f, act: 2, floor: 24,
            roomName: "Sludge Spinner", character: "REGENT", actorName: "Stargazer",
            playedLabel: "End Turn", gmPickLabel: "Fairy Potion", gmProbPct: 88f,
            whyText: "Held Fairy Potion while host faced lethal.",
            botSoulTag: "Stargazer · Chaos Engine · Stars",
            screenshotPngBytes: fakePng);

        FilmRoomRunSummary summary = acc.BuildSummary(isVictory: true);
        object sentinelTex = new object();
        int decodeCalls = 0;

        FumbleCardPayload payload = FilmRoomBridge.ToCardPayloadPure(summary, bytes =>
        {
            decodeCalls++;
            Assert.Equal(fakePng, bytes);
            return sentinelTex;
        });

        Assert.False(payload.IsSolo);
        Assert.True(payload.IsVictory);
        Assert.Equal("COOP777", payload.Seed);
        Assert.Equal(10, payload.Ascension);
        Assert.Equal(2, payload.Act);
        Assert.Equal(24, payload.FinalFloor);
        Assert.Equal("Andrew", payload.HostDisplayName);
        Assert.Equal("IRONCLAD", payload.HostCharacterId);
        Assert.Equal(1.0f, payload.HostGmAgreement, precision: 3);
        Assert.True(payload.HasBotReceipts);
        Assert.Equal(2, payload.SeatWpas.Count);
        Assert.Equal(-0.28f, payload.CumulativeBotThrowOvercome, precision: 3);
        Assert.True(payload.Trajectory.Count >= 3);
        Assert.Equal(1.0f, payload.Trajectory[^1].WinProb, precision: 3);

        Assert.Equal(1, decodeCalls);
        FumbleMomentCard botMoment = Assert.Single(payload.Moments, m => m.IsBotReceiptMoment);
        Assert.Equal("Stargazer", botMoment.OffendingBotName);
        Assert.Equal("REGENT", botMoment.OffendingBotCharacterId);
        Assert.Equal("CHAOS ENGINE", botMoment.OffendingBotSoul);
        Assert.Equal(2, botMoment.RecentChat.Count);
        Assert.Same(sentinelTex, botMoment.CapturedImageHandle);

        IReadOnlyList<FumbleCardTemplate> templates = FumbleCardFileHelper.SelectAvailableTemplates(
            payload.IsSolo, payload.IsVictory, payload.HasBotReceipts);
        Assert.Contains(FumbleCardTemplate.ConceptC_BotReceipt, templates);
        Assert.Contains(FumbleCardTemplate.ConceptE_CarryTrophy, templates);
    }

    [Fact]
    public void ToCardPayloadPure_SoloSummary_EnforcesZeroBotClutterAndSoloTemplatesABDE()
    {
        var acc = new FilmRoomAccumulator();
        acc.ResetForNewRun(isSolo: true, ascension: 5, seedString: "SOLO42", localCharacter: "SILENT", localPlayerName: "You");
        acc.RecordDecisionOutcome(
            seatIndex: 0, isBot: false, countTowardGmAgreement: true, agreedWithGm: false,
            pwinBeforePct: 72f, pwinAfterPct: 48f, deltaPp: -24f, act: 2, floor: 21,
            roomName: "Nibbit", character: "SILENT", actorName: "You",
            playedLabel: "Strike", gmPickLabel: "Defend", gmProbPct: 86f);

        FilmRoomRunSummary summary = acc.BuildSummary(isVictory: false);
        Assert.True(FilmRoomBridge.HasMeaningfulSoloContent(summary));

        FumbleCardPayload payload = FilmRoomBridge.ToCardPayloadPure(summary);

        Assert.True(payload.IsSolo);
        Assert.False(payload.IsVictory);
        Assert.False(payload.HasBotReceipts);
        Assert.Equal(1, payload.SquadSize);
        Assert.Empty(payload.SeatWpas);
        Assert.Equal(0f, payload.CumulativeBotThrowOvercome);
        Assert.Single(payload.Moments);
        Assert.Null(payload.Moments[0].OffendingBotName);
        Assert.Empty(payload.Moments[0].RecentChat);

        IReadOnlyList<FumbleCardTemplate> templates = FumbleCardFileHelper.SelectAvailableTemplates(
            payload.IsSolo, payload.IsVictory, payload.HasBotReceipts);
        Assert.DoesNotContain(FumbleCardTemplate.ConceptC_BotReceipt, templates);
        Assert.Equal(
            new[]
            {
                FumbleCardTemplate.ConceptA_FomoReceipt,
                FumbleCardTemplate.ConceptB_CurseCard,
                FumbleCardTemplate.ConceptD_WideAutopsy,
            },
            templates);
    }

    [Fact]
    public void HasMeaningfulSoloContent_FalseForEmptyRun_TrueWhenDecisionsMomentsOrSparklinePresent()
    {
        Assert.False(FilmRoomBridge.HasMeaningfulSoloContent(null));

        var acc = new FilmRoomAccumulator();
        acc.ResetForNewRun(isSolo: true, ascension: 0, seedString: "EMPTY", localCharacter: "IRONCLAD", localPlayerName: "You");
        Assert.False(FilmRoomBridge.HasMeaningfulSoloContent(acc.BuildSummary(isVictory: false)));

        acc.RecordPwinSample(1, 1, 52f, "Combat", 0f, 0);
        acc.RecordPwinSample(1, 2, 58f, "Combat", +6f, 0);
        Assert.True(FilmRoomBridge.HasMeaningfulSoloContent(acc.BuildSummary(isVictory: false)));
    }

    [Fact]
    public void MapSingleMoment_PositiveBotPlay_HasNoTiltAndClutchStamp()
    {
        var clutch = new FilmRoomMoment
        {
            Kind = FilmRoomMomentKind.ClutchPlay,
            IsBot = true,
            SeatIndex = 1,
            ActorName = "Stargazer",
            Character = "REGENT",
            Act = 2,
            Floor = 18,
            PwinBeforePct = 50f,
            PwinAfterPct = 65f,
            DeltaPp = +15f,
            PlayedLabel = "Cosmos Burst",
        };
        FumbleMomentCard mappedClutch = FilmRoomBridge.MapSingleMoment(clutch, isSolo: false);
        Assert.Null(mappedClutch.BotTiltPercent);
        Assert.Equal("CLUTCH PLAY", mappedClutch.BotStampLabel);

        var throwMoment = new FilmRoomMoment
        {
            Kind = FilmRoomMomentKind.BotCrime,
            IsBot = true,
            SeatIndex = 1,
            ActorName = "Stargazer",
            Character = "REGENT",
            Act = 2,
            Floor = 24,
            PwinBeforePct = 68f,
            PwinAfterPct = 40f,
            DeltaPp = -28f,
            PlayedLabel = "End Turn",
        };
        FumbleMomentCard mappedThrow = FilmRoomBridge.MapSingleMoment(throwMoment, isSolo: false);
        Assert.NotNull(mappedThrow.BotTiltPercent);
        Assert.InRange(mappedThrow.BotTiltPercent!.Value, 25, 99);
        Assert.Equal("CERTIFIED THROW", mappedThrow.BotStampLabel);
    }
}
