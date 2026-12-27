using BotTheSpire.Net;
using BotTheSpire.Telemetry;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class GiveUpAndBugReportUxTests
{
    // ─────────────────────────────────────────────────────────────────────────
    //  Issue 1: Solo+Bots Give Up / Abandon Rules
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true, false, 1, 0)]
    [InlineData(true, false, 2, 0)]
    [InlineData(false, true, 1, 0)]
    [InlineData(false, true, 2, 1)]
    [InlineData(false, true, 4, 3)]
    [InlineData(false, false, 1, 0)]
    public void CountRemoteHumans_ComputesExpectedPeerCount(
        bool isLocalAiHost,
        bool isHybridMultiplayer,
        int humanSeatCount,
        int expectedRemote)
    {
        Assert.Equal(expectedRemote, SoloBotsAbandonHelper.CountRemoteHumans(isLocalAiHost, isHybridMultiplayer, humanSeatCount));
    }

    [Fact]
    public void ShouldEnableGiveUpInPauseMenu_TrueForActiveSoloBots()
    {
        Assert.True(SoloBotsAbandonHelper.ShouldEnableGiveUpInPauseMenu(
            isLocalAiHost: true,
            isHybridMultiplayer: false,
            remoteHumanCount: 0,
            isRunInProgress: true,
            isGameOver: false));
    }

    [Fact]
    public void ShouldEnableGiveUpInPauseMenu_TrueForSingleHumanHybridWithOnlyBots()
    {
        Assert.True(SoloBotsAbandonHelper.ShouldEnableGiveUpInPauseMenu(
            isLocalAiHost: false,
            isHybridMultiplayer: true,
            remoteHumanCount: 0,
            isRunInProgress: true,
            isGameOver: false));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ShouldEnableGiveUpInPauseMenu_FalseForMultiHumanMultiplayer_PreservesVanilla(int totalHumans)
    {
        int remoteHumans = SoloBotsAbandonHelper.CountRemoteHumans(
            isLocalAiHost: false,
            isHybridMultiplayer: true,
            humanSeatCount: totalHumans);

        Assert.False(SoloBotsAbandonHelper.ShouldEnableGiveUpInPauseMenu(
            isLocalAiHost: false,
            isHybridMultiplayer: true,
            remoteHumanCount: remoteHumans,
            isRunInProgress: true,
            isGameOver: false));
    }

    [Fact]
    public void ShouldEnableGiveUpInPauseMenu_FalseWhenNotInProgressOrGameOver()
    {
        Assert.False(SoloBotsAbandonHelper.ShouldEnableGiveUpInPauseMenu(
            isLocalAiHost: true,
            isHybridMultiplayer: false,
            remoteHumanCount: 0,
            isRunInProgress: false,
            isGameOver: false));

        Assert.False(SoloBotsAbandonHelper.ShouldEnableGiveUpInPauseMenu(
            isLocalAiHost: true,
            isHybridMultiplayer: false,
            remoteHumanCount: 0,
            isRunInProgress: true,
            isGameOver: true));
    }

    [Fact]
    public void ShouldBypassNetHostCastOnAbandon_OnlyForLocalAiHostWithZeroRemoteHumans()
    {
        Assert.True(SoloBotsAbandonHelper.ShouldBypassNetHostCastOnAbandon(isLocalAiHost: true, remoteHumanCount: 0));
        Assert.False(SoloBotsAbandonHelper.ShouldBypassNetHostCastOnAbandon(isLocalAiHost: false, remoteHumanCount: 0));
        Assert.False(SoloBotsAbandonHelper.ShouldBypassNetHostCastOnAbandon(isLocalAiHost: true, remoteHumanCount: 1));
    }

    [Fact]
    public void ShouldDeleteIsolatedAiSaveOnAbandon_OnlyForLocalNonHybridRun()
    {
        Assert.True(SoloBotsAbandonHelper.ShouldDeleteIsolatedAiSaveOnAbandon(isLocalAiHost: true, isHybridMultiplayer: false));
        Assert.False(SoloBotsAbandonHelper.ShouldDeleteIsolatedAiSaveOnAbandon(isLocalAiHost: false, isHybridMultiplayer: true));
        Assert.False(SoloBotsAbandonHelper.ShouldDeleteIsolatedAiSaveOnAbandon(isLocalAiHost: false, isHybridMultiplayer: false));
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Issue 2: Bug Report Zip Location UX Formatting
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FormatReadablePath_ShortensMacOsHomeDirectory()
    {
        string result = BugReportUxFormatter.FormatReadablePath(
            "/Users/andrew/Library/Application Support/BotTheSpire/bug_reports/bug_report_20261219_095639.zip",
            homeDir: "/Users/andrew");

        Assert.Equal("~/Library/Application Support/BotTheSpire/bug_reports/bug_report_20261219_095639.zip", result);
    }

    [Fact]
    public void FormatReadablePath_ShortensLinuxHomeDirectory()
    {
        string result = BugReportUxFormatter.FormatReadablePath(
            "/home/player/.local/share/BotTheSpire/bug_reports/bug_report_20261219_095639.zip",
            homeDir: "/home/player");

        Assert.Equal("~/.local/share/BotTheSpire/bug_reports/bug_report_20261219_095639.zip", result);
    }

    [Fact]
    public void FormatReadablePath_RespectsDirectoryBoundaries()
    {
        string result = BugReportUxFormatter.FormatReadablePath(
            "/Users/alice/Library/Application Support/BotTheSpire/bug_reports/bug.zip",
            homeDir: "/Users/al");

        Assert.Equal("/Users/alice/Library/Application Support/BotTheSpire/bug_reports/bug.zip", result);
    }

    [Fact]
    public void FormatReadablePath_ShortensWindowsAppDataAndHome()
    {
        string appDataResult = BugReportUxFormatter.FormatReadablePath(
            @"C:\Users\Alice\AppData\Roaming\BotTheSpire\bug_reports\bug_report_20261219_095639.zip",
            homeDir: @"C:\Users\Alice",
            appDataDir: @"C:\Users\Alice\AppData\Roaming");

        Assert.Equal(@"%APPDATA%\BotTheSpire\bug_reports\bug_report_20261219_095639.zip", appDataResult);

        string desktopResult = BugReportUxFormatter.FormatReadablePath(
            @"C:\Users\Alice\Desktop\bug_report_20261219_095639.zip",
            homeDir: @"C:\Users\Alice",
            appDataDir: @"C:\Users\Alice\AppData\Roaming");

        Assert.Equal(@"~\Desktop\bug_report_20261219_095639.zip", desktopResult);
    }

    [Fact]
    public void FormatToastHeader_AndBody_AreCrispAndAccurate()
    {
        Assert.Equal(124, BugReportUxFormatter.ConfirmationBannerCanvasLayer);
        Assert.Equal(8_000UL, BugReportUxFormatter.ConfirmationBannerDurationMs);

        Assert.Equal(
            "✅ Bug Report Saved (path copied to clipboard!)",
            BugReportUxFormatter.FormatToastHeader(success: true, copiedToClipboard: true));
        Assert.Equal(
            "✅ Bug Report Saved",
            BugReportUxFormatter.FormatToastHeader(success: true, copiedToClipboard: false));
        Assert.Equal(
            "⚠ Bug Report Export Failed",
            BugReportUxFormatter.FormatToastHeader(success: false, copiedToClipboard: false));

        string withDesktop = BugReportUxFormatter.FormatToastBody(
            primaryZipPath: "/Users/andrew/Library/Application Support/BotTheSpire/bug_reports/bug_report_20261219_095639.zip",
            desktopCopyPath: "/Users/andrew/Desktop/bug_report_20261219_095639.zip",
            clipboardPath: "/Users/andrew/Desktop/bug_report_20261219_095639.zip",
            homeDir: "/Users/andrew");
        Assert.Equal(
            "~/Desktop/bug_report_20261219_095639.zip\nAlso saved: ~/Library/Application Support/BotTheSpire/bug_reports/bug_report_20261219_095639.zip",
            withDesktop);

        string primaryOnly = BugReportUxFormatter.FormatToastBody(
            primaryZipPath: "/Users/andrew/Library/Application Support/BotTheSpire/bug_reports/bug_report_20261219_095639.zip",
            desktopCopyPath: "",
            clipboardPath: "/Users/andrew/Library/Application Support/BotTheSpire/bug_reports/bug_report_20261219_095639.zip",
            homeDir: "/Users/andrew");
        Assert.Equal(
            "~/Library/Application Support/BotTheSpire/bug_reports/bug_report_20261219_095639.zip",
            primaryOnly);

        Assert.Contains("Cmd+V", BugReportUxFormatter.FormatPasteHint(isMacOs: true));
        Assert.Contains("Ctrl+V", BugReportUxFormatter.FormatPasteHint(isMacOs: false));
    }

    [Fact]
    public void FormatErrorBody_HandlesNullAndLongMessages()
    {
        Assert.Equal("Unknown error while writing bug report bundle.", BugReportUxFormatter.FormatErrorBody("  "));
        string longMsg = new string('x', 260);
        string formatted = BugReportUxFormatter.FormatErrorBody(longMsg);
        Assert.True(formatted.Length <= 180);
        Assert.EndsWith("…", formatted);
    }
}
