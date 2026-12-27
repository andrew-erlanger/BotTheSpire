using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class FumbleCardDataTests
{
    [Fact]
    public void SelectAvailableTemplates_SoloLoss_ReturnsABD_ZeroBotClutter()
    {
        IReadOnlyList<FumbleCardTemplate> deck = FumbleCardFileHelper.SelectAvailableTemplates(
            isSolo: true,
            isVictory: false,
            hasBotReceipts: false);

        Assert.Equal(
            new[]
            {
                FumbleCardTemplate.ConceptA_FomoReceipt,
                FumbleCardTemplate.ConceptB_CurseCard,
                FumbleCardTemplate.ConceptD_WideAutopsy,
            },
            deck);
        Assert.DoesNotContain(FumbleCardTemplate.ConceptC_BotReceipt, deck);
        Assert.DoesNotContain(FumbleCardTemplate.ConceptE_CarryTrophy, deck);
    }

    [Fact]
    public void SelectAvailableTemplates_SoloWin_ReturnsABDE_NeverIncludesConceptC_EvenIfFlagged()
    {
        IReadOnlyList<FumbleCardTemplate> deck = FumbleCardFileHelper.SelectAvailableTemplates(
            isSolo: true,
            isVictory: true,
            hasBotReceipts: true); // Must STILL exclude ConceptC in 1P Solo!

        Assert.Equal(
            new[]
            {
                FumbleCardTemplate.ConceptA_FomoReceipt,
                FumbleCardTemplate.ConceptB_CurseCard,
                FumbleCardTemplate.ConceptD_WideAutopsy,
                FumbleCardTemplate.ConceptE_CarryTrophy,
            },
            deck);
        Assert.DoesNotContain(FumbleCardTemplate.ConceptC_BotReceipt, deck);
    }

    [Fact]
    public void SelectAvailableTemplates_CoopLoss_WithBotReceipts_ReturnsCABD()
    {
        IReadOnlyList<FumbleCardTemplate> deck = FumbleCardFileHelper.SelectAvailableTemplates(
            isSolo: false,
            isVictory: false,
            hasBotReceipts: true);

        Assert.Equal(
            new[]
            {
                FumbleCardTemplate.ConceptC_BotReceipt,
                FumbleCardTemplate.ConceptA_FomoReceipt,
                FumbleCardTemplate.ConceptB_CurseCard,
                FumbleCardTemplate.ConceptD_WideAutopsy,
            },
            deck);
        Assert.DoesNotContain(FumbleCardTemplate.ConceptE_CarryTrophy, deck);
    }

    [Fact]
    public void SelectAvailableTemplates_CoopLoss_WithoutBotReceipts_OmitsConceptC()
    {
        IReadOnlyList<FumbleCardTemplate> deck = FumbleCardFileHelper.SelectAvailableTemplates(
            isSolo: false,
            isVictory: false,
            hasBotReceipts: false);

        Assert.Equal(
            new[]
            {
                FumbleCardTemplate.ConceptA_FomoReceipt,
                FumbleCardTemplate.ConceptB_CurseCard,
                FumbleCardTemplate.ConceptD_WideAutopsy,
            },
            deck);
    }

    [Fact]
    public void SelectAvailableTemplates_CoopWin_WithBotReceipts_ReturnsAllFiveTemplates()
    {
        IReadOnlyList<FumbleCardTemplate> deck = FumbleCardFileHelper.SelectAvailableTemplates(
            isSolo: false,
            isVictory: true,
            hasBotReceipts: true);

        Assert.Equal(
            new[]
            {
                FumbleCardTemplate.ConceptC_BotReceipt,
                FumbleCardTemplate.ConceptA_FomoReceipt,
                FumbleCardTemplate.ConceptB_CurseCard,
                FumbleCardTemplate.ConceptD_WideAutopsy,
                FumbleCardTemplate.ConceptE_CarryTrophy,
            },
            deck);
    }

    [Theory]
    [InlineData(FumbleCardTemplate.ConceptA_FomoReceipt, "IRONCLAD", 24, "botthespire_fumble_receipt_ironclad_f24_20261213_194500.png")]
    [InlineData(FumbleCardTemplate.ConceptB_CurseCard, "The Silent", 7, "botthespire_curse_card_the_silent_f07_20261213_194500.png")]
    [InlineData(FumbleCardTemplate.ConceptC_BotReceipt, "../Evil\\Path:Regent*", 44, "botthespire_bot_receipt_evilpathregent_f44_20261213_194500.png")]
    [InlineData(FumbleCardTemplate.ConceptD_WideAutopsy, "   ", -5, "botthespire_run_autopsy_spire_f00_20261213_194500.png")]
    [InlineData(FumbleCardTemplate.ConceptE_CarryTrophy, "NECROBINDER", 51, "botthespire_carry_trophy_necrobinder_f51_20261213_194500.png")]
    public void BuildExportFileName_SanitizesCharacterAndFormatsDeterministically(
        FumbleCardTemplate template,
        string character,
        int floor,
        string expected)
    {
        DateTime utc = new DateTime(2026, 12, 13, 19, 45, 0, DateTimeKind.Utc);
        string actual = FumbleCardFileHelper.BuildExportFileName(template, character, floor, utc);

        Assert.Equal(expected, actual);
        Assert.EndsWith(".png", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("/", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("..", actual, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizeSlug_RespectsMaxLenAndFallback()
    {
        Assert.Equal("spire", FumbleCardFileHelper.SanitizeSlug(null));
        Assert.Equal("spire", FumbleCardFileHelper.SanitizeSlug("!!!///..."));
        string truncated = FumbleCardFileHelper.SanitizeSlug("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", maxLen: 12);
        Assert.Equal(12, truncated.Length);
        Assert.Equal("abcdefghijkl", truncated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateDemoPayload_Solo_MaintainsZeroBotClutterInvariants(bool isVictory)
    {
        FumbleCardPayload p = FumbleCardPayload.CreateDemoPayload(isSolo: true, isVictory: isVictory);

        Assert.True(p.IsSolo);
        Assert.Equal(isVictory, p.IsVictory);
        Assert.Equal(1, p.SquadSize);
        Assert.False(p.HasBotReceipts);
        Assert.Empty(p.SeatWpas);
        Assert.NotEmpty(p.Trajectory);
        Assert.NotEmpty(p.Moments);

        foreach (FumbleMomentCard m in p.Moments)
        {
            Assert.Null(m.OffendingBotName);
            Assert.Null(m.OffendingBotSoul);
            Assert.Null(m.BotTiltPercent);
            Assert.False(m.IsBotReceiptMoment);
            Assert.Empty(m.RecentChat);
        }

        foreach (FumbleSparkPoint pt in p.Trajectory)
        {
            Assert.InRange(pt.WinProb, 0f, 1f);
            Assert.True(pt.Floor >= 1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateDemoPayload_Coop_HasBotReceiptsWpaAndVerbatimChat(bool isVictory)
    {
        FumbleCardPayload p = FumbleCardPayload.CreateDemoPayload(isSolo: false, isVictory: isVictory);

        Assert.False(p.IsSolo);
        Assert.Equal(isVictory, p.IsVictory);
        Assert.True(p.SquadSize >= 2);
        Assert.True(p.HasBotReceipts);
        Assert.NotEmpty(p.SeatWpas);
        Assert.Contains(p.SeatWpas, w => w.IsAi);
        Assert.Contains(p.Moments, m => m.IsBotReceiptMoment && m.RecentChat.Count >= 2);

        FumbleMomentCard resolvedForC = p.ResolveMoment(FumbleCardTemplate.ConceptC_BotReceipt, momentIndex: 1);
        Assert.True(resolvedForC.IsBotReceiptMoment);
        Assert.False(string.IsNullOrWhiteSpace(resolvedForC.OffendingBotName));
    }

    [Fact]
    public void CanvasSizesAndTabLabels_MatchApprovedSpec()
    {
        Assert.Equal((900, 1200), FumbleCardFileHelper.GetCanvasSize(FumbleCardTemplate.ConceptA_FomoReceipt));
        Assert.Equal((900, 1200), FumbleCardFileHelper.GetCanvasSize(FumbleCardTemplate.ConceptB_CurseCard));
        Assert.Equal((900, 1200), FumbleCardFileHelper.GetCanvasSize(FumbleCardTemplate.ConceptC_BotReceipt));
        Assert.Equal((1280, 720), FumbleCardFileHelper.GetCanvasSize(FumbleCardTemplate.ConceptD_WideAutopsy));
        Assert.Equal((900, 1200), FumbleCardFileHelper.GetCanvasSize(FumbleCardTemplate.ConceptE_CarryTrophy));

        Assert.Equal("Fumble Receipt (A)", FumbleCardFileHelper.GetTemplateTabLabel(FumbleCardTemplate.ConceptA_FomoReceipt, isSolo: true));
        Assert.Equal("Your Fumble (A)", FumbleCardFileHelper.GetTemplateTabLabel(FumbleCardTemplate.ConceptA_FomoReceipt, isSolo: false));
        Assert.Equal("Run Autopsy (D)", FumbleCardFileHelper.GetTemplateTabLabel(FumbleCardTemplate.ConceptD_WideAutopsy, isSolo: true));
        Assert.Equal("Autopsy & WPA (D)", FumbleCardFileHelper.GetTemplateTabLabel(FumbleCardTemplate.ConceptD_WideAutopsy, isSolo: false));
        Assert.Equal("Victory Flex (E)", FumbleCardFileHelper.GetTemplateTabLabel(FumbleCardTemplate.ConceptE_CarryTrophy, isSolo: true));
        Assert.Equal("Carry Trophy (E)", FumbleCardFileHelper.GetTemplateTabLabel(FumbleCardTemplate.ConceptE_CarryTrophy, isSolo: false));
    }

    [Fact]
    public void FormattingHelpers_AreInvariantAndNullSafe()
    {
        Assert.Equal("-41.8%", FumbleCardFileHelper.FormatSignedPercent(-0.418f, 1));
        Assert.Equal("+38.4%", FumbleCardFileHelper.FormatSignedPercent(+0.384f, 1));
        Assert.Equal("0.0%", FumbleCardFileHelper.FormatSignedPercent(0f, 1));
        Assert.Equal("74.2%", FumbleCardFileHelper.FormatPercent(0.742f, 1));
        Assert.Equal("ST", FumbleCardFileHelper.FormatInitials("Stargazer"));
        Assert.Equal("GF", FumbleCardFileHelper.FormatInitials("GrandFinaleGus"));
        Assert.Equal("RG", FumbleCardFileHelper.FormatInitials("RelicGoblin"));
        Assert.Equal("BT", FumbleCardFileHelper.FormatInitials(""));
    }

    [Theory]
    [InlineData(+0.15f, FumbleDeltaTone.Positive)]
    [InlineData(+0.001f, FumbleDeltaTone.Positive)]
    [InlineData(0.0f, FumbleDeltaTone.Neutral)]
    [InlineData(0.0002f, FumbleDeltaTone.Neutral)]
    [InlineData(-0.0002f, FumbleDeltaTone.Neutral)]
    [InlineData(float.NaN, FumbleDeltaTone.Neutral)]
    [InlineData(float.PositiveInfinity, FumbleDeltaTone.Neutral)]
    [InlineData(-0.001f, FumbleDeltaTone.Negative)]
    [InlineData(-0.284f, FumbleDeltaTone.Negative)]
    public void ClassifyDeltaTone_MapsPositiveGreenNeutralSlateNegativeRed(float delta, FumbleDeltaTone expected)
    {
        Assert.Equal(expected, FumbleCardFileHelper.ClassifyDeltaTone(delta));
    }

    [Fact]
    public void BotReceiptCopy_ReflectsDeltaPolarityAndIncludesClearLegend()
    {
        string legend = FumbleCardFileHelper.GetReceiptLegendText();
        Assert.Contains("ΔP(win)", legend, StringComparison.Ordinal);
        Assert.Contains("green", legend, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("red", legend, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("NET WIN PROB IMPACT (WPA)", FumbleCardFileHelper.GetBotReceiptWpaSectionLabel());

        var positive = new FumbleMomentCard
        {
            MomentKind = "BotCrime",
            Floor = 18,
            WinProbBefore = 0.50f,
            WinProbAfter = 0.65f,
            BotTiltPercent = 48,
            BotStampLabel = "CERTIFIED THROW",
        };
        Assert.Contains("CLUTCH", FumbleCardFileHelper.GetBotReceiptStampText(positive), StringComparison.Ordinal);
        Assert.Contains("+15.0%", FumbleCardFileHelper.GetBotReceiptStampText(positive), StringComparison.Ordinal);
        Assert.DoesNotContain("CRIME", FumbleCardFileHelper.GetBotReceiptStampText(positive), StringComparison.Ordinal);
        Assert.Equal("CLUTCH PLAY", FumbleCardFileHelper.GetBotCertificateLabel(positive));
        Assert.Equal(("PLAY GRADE", "CLUTCH"), FumbleCardFileHelper.GetBotCornerBadge(positive, fallbackTilt: 50));

        var negative = new FumbleMomentCard
        {
            MomentKind = "BotCrime",
            Floor = 24,
            WinProbBefore = 0.68f,
            WinProbAfter = 0.40f,
            BotTiltPercent = 88,
            BotStampLabel = "CERTIFIED THROW",
        };
        Assert.Contains("CRIME RECEIPT", FumbleCardFileHelper.GetBotReceiptStampText(negative), StringComparison.Ordinal);
        Assert.Equal("CERTIFIED THROW", FumbleCardFileHelper.GetBotCertificateLabel(negative));
        Assert.Equal(("BOT TILT", "88%"), FumbleCardFileHelper.GetBotCornerBadge(negative, fallbackTilt: 50));

        var clip = new FumbleMomentCard
        {
            MomentKind = "ManualClip",
            Floor = 12,
            WinProbBefore = 0.55f,
            WinProbAfter = 0.55f,
        };
        Assert.Contains("MANUAL CLIP", FumbleCardFileHelper.GetBotReceiptStampText(clip), StringComparison.Ordinal);
        Assert.Equal("SAVED CLIP", FumbleCardFileHelper.GetBotCertificateLabel(clip));
        Assert.Equal(("SNAPSHOT", "55%"), FumbleCardFileHelper.GetBotCornerBadge(clip, fallbackTilt: 50));
    }
}
