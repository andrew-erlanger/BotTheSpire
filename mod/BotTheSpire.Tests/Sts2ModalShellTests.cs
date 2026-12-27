using System;
using System.IO;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Tier 1 offline verification for <see cref="Sts2ModalShellLayout"/> and the unified
/// <c>Sts2ModalShell</c> migration across every BotTheSpire modal (#84).
/// </summary>
public sealed class Sts2ModalShellTests
{
    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (File.Exists(Path.Combine(dir, "mod", "BotTheSpire", "src", "Ui", "Sts2ModalShell.cs")))
            {
                return dir;
            }
            string? parent = Directory.GetParent(dir)?.FullName;
            if (parent == null) break;
            dir = parent;
        }
        throw new DirectoryNotFoundException($"Could not locate repo root from {AppContext.BaseDirectory}");
    }

    private static string ReadUiSource(string fileName) =>
        File.ReadAllText(Path.Combine(FindRepoRoot(), "mod", "BotTheSpire", "src", "Ui", fileName));

    [Theory]
    [InlineData(1280f, 720f)]
    [InlineData(1280f, 800f)]
    [InlineData(1920f, 1080f)]
    [InlineData(2560f, 1440f)]
    [InlineData(3840f, 2160f)]
    public void BackButton_StaysFlushLeft_InViewport_AndAboveGameOverBar(float vw, float vh)
    {
        Sts2BackButtonLayout lay = Sts2ModalShellLayout.ComputeBackButtonLayout(vw, vh);

        // Flush-left anchor matching vanilla STS2 scenes/ui/back_button.tscn
        Assert.Equal(0f, lay.HitRect.X);
        Assert.True(lay.HitRect.Width >= 90f && lay.HitRect.Width <= vw * 0.25f,
            $"Back button width {lay.HitRect.Width} out of bounds at {vw}x{vh}");
        Assert.True(lay.HitRect.Height >= 56f && lay.HitRect.Height <= vh * 0.22f,
            $"Back button height {lay.HitRect.Height} out of bounds at {vw}x{vh}");
        Assert.True(lay.HitRect.Y >= Sts2ModalShellLayout.MinViewportEdgeMarginPx);
        Assert.True(lay.HitRect.Bottom <= vh - Sts2ModalShellLayout.MinViewportEdgeMarginPx);

        // Strictly in lower half of screen, cleanly above Game Over Continue/Main Menu reserve
        Assert.True(lay.HitRect.Y >= vh * 0.50f,
            $"Back button Y={lay.HitRect.Y} should sit in lower half at {vw}x{vh}");
        float gameOverReserve = EndGameRecapReopenHelper.ComputeBottomReserve(vh, UiScaleMath.ComputeEffectiveScale(vh, 0f));
        Assert.True(lay.HitRect.Bottom <= vh - gameOverReserve,
            $"Back button bottom {lay.HitRect.Bottom} encroaches Game Over bar {vh - gameOverReserve} at {vw}x{vh}");

        // Native child texture layers scale proportionally with non-zero dimensions
        Assert.True(lay.ImageRect.Width > lay.HitRect.Width);
        Assert.True(lay.ImageRect.Height > lay.HitRect.Height);
        Assert.True(lay.OutlineRect.Width > lay.ImageRect.Width);
        Assert.True(lay.IconRect.Width > 24f && lay.IconRect.Width == lay.IconRect.Height);
    }

    [Fact]
    public void BackButton_At1080p_MatchesVanillaSceneGeometry()
    {
        Sts2BackButtonLayout lay = Sts2ModalShellLayout.ComputeBackButtonLayout(1920f, 1080f);

        Assert.Equal(1.0f, lay.ViewportScale, precision: 4);
        Assert.Equal(0f, lay.HitRect.X);
        Assert.Equal(160f, lay.HitRect.Width);
        Assert.Equal(104f, lay.HitRect.Height);
        Assert.Equal(1080f - 244f, lay.HitRect.Bottom);
        Assert.Equal(267f, lay.ImageRect.Width);
        Assert.Equal(150f, lay.ImageRect.Height);
        Assert.Equal(80f, lay.IconRect.Width);
    }

    [Theory]
    [InlineData(1280f, 720f, 740f, 520f)]
    [InlineData(1280f, 720f, 1040f, 520f)]
    [InlineData(1280f, 800f, 740f, 580f)]
    [InlineData(1920f, 1080f, 1036f, 680f)]
    [InlineData(1920f, 1080f, 1320f, 720f)]
    [InlineData(2560f, 1440f, 1180f, 780f)]
    [InlineData(3840f, 2160f, 1440f, 920f)]
    public void CenteredModal_HasZeroOverlap_WithBackButton_AndFitsViewport(
        float vw, float vh, float modalW, float modalH)
    {
        Sts2BackButtonLayout back = Sts2ModalShellLayout.ComputeBackButtonLayout(vw, vh);
        UiRectBounds modal = Sts2ModalShellLayout.ComputeCenteredModalRect(vw, vh, modalW, modalH);

        Assert.True(modal.X >= Sts2ModalShellLayout.MinViewportEdgeMarginPx);
        Assert.True(modal.Y >= Sts2ModalShellLayout.MinViewportEdgeMarginPx);
        Assert.True(modal.Right <= vw - Sts2ModalShellLayout.MinViewportEdgeMarginPx);
        Assert.True(modal.Bottom <= vh - Sts2ModalShellLayout.MinViewportEdgeMarginPx);
        Assert.Equal(0f, modal.OverlapArea(back.HitRect), precision: 3);
    }

    [Fact]
    public void CenteredModal_NudgesRight_WhenWideCardEncroachesBackButton()
    {
        Sts2BackButtonLayout back = Sts2ModalShellLayout.ComputeBackButtonLayout(1280f, 720f);
        // 1100px centered at 1280px starts at x=90, which would overlap back.HitRect.Right (~107)
        UiRectBounds modal = Sts2ModalShellLayout.ComputeCenteredModalRect(1280f, 720f, 1100f, 540f);

        Assert.Equal(0f, modal.OverlapArea(back.HitRect), precision: 3);
        Assert.True(modal.X >= back.HitRect.Right + Sts2ModalShellLayout.MinBackButtonGapPx - 0.5f);
        Assert.True(modal.Right <= 1280f - Sts2ModalShellLayout.MinViewportEdgeMarginPx);
    }

    [Fact]
    public void CenteredModal_RespectsGameOverButtonsClearance()
    {
        float goTopY = 920f;
        UiRectBounds modal = Sts2ModalShellLayout.ComputeCenteredModalRect(
            1920f, 1080f, 1040f, 760f, gameOverButtonsTopY: goTopY);

        Assert.True(modal.Bottom <= goTopY - EndGameRecapReopenHelper.MinGameOverButtonGapPx + 0.5f,
            $"Modal bottom {modal.Bottom} must clear Game Over buttons top {goTopY} by >= 20px");
    }

    [Fact]
    public void ScrimAndAnimationCurves_AreCanonicalAndMonotonic()
    {
        Assert.InRange(Sts2ModalShellLayout.ScrimAlpha, 0.72f, 0.86f);
        Assert.True(Sts2ModalShellLayout.ScrimR < 0.05f);
        Assert.True(Sts2ModalShellLayout.ScrimG < 0.05f);
        Assert.True(Sts2ModalShellLayout.ScrimB < 0.08f);

        float a0 = Sts2ModalShellLayout.ComputeScrimAlphaAtAge(0UL);
        float aMid = Sts2ModalShellLayout.ComputeScrimAlphaAtAge(Sts2ModalShellLayout.FadeInDurationMs / 2UL);
        float aEnd = Sts2ModalShellLayout.ComputeScrimAlphaAtAge(Sts2ModalShellLayout.FadeInDurationMs);

        Assert.Equal(0f, a0, precision: 4);
        Assert.True(aMid > a0 && aMid < aEnd);
        Assert.Equal(Sts2ModalShellLayout.ScrimAlpha, aEnd, precision: 4);

        float s0 = Sts2ModalShellLayout.ComputeCardScaleAtAge(0UL);
        float sEnd = Sts2ModalShellLayout.ComputeCardScaleAtAge(Sts2ModalShellLayout.FadeInDurationMs);
        Assert.True(s0 >= 0.94f && s0 < 1.0f);
        Assert.Equal(1.0f, sEnd, precision: 4);
    }

    [Fact]
    public void LayerStack_AndEscapePriority_RespectChildOverParent()
    {
        Assert.True(Sts2ModalShellLayout.LayerBotHubModal < Sts2ModalShellLayout.LayerModOptionsModal);
        Assert.True(Sts2ModalShellLayout.LayerModOptionsModal < Sts2ModalShellLayout.LayerTutorSurfacesModal);
        Assert.True(Sts2ModalShellLayout.LayerTutorSurfacesModal < Sts2ModalShellLayout.LayerTutorWhatIfModal);
        Assert.True(Sts2ModalShellLayout.LayerTutorWhatIfModal < Sts2ModalShellLayout.LayerBugReportModal);

        // Child visible -> parent MUST ignore Escape
        Assert.False(Sts2ModalShellLayout.ShouldHandleEscape(
            childVisible: true, childEscConsumedThisFrame: false, selfVisible: true, escEdge: true));
        // Child consumed Escape this exact frame -> parent MUST ignore Escape
        Assert.False(Sts2ModalShellLayout.ShouldHandleEscape(
            childVisible: false, childEscConsumedThisFrame: true, selfVisible: true, escEdge: true));
        // Child hidden and did not consume -> parent handles Escape
        Assert.True(Sts2ModalShellLayout.ShouldHandleEscape(
            childVisible: false, childEscConsumedThisFrame: false, selfVisible: true, escEdge: true));
        // No Escape edge -> parent ignores
        Assert.False(Sts2ModalShellLayout.ShouldHandleEscape(
            childVisible: false, childEscConsumedThisFrame: false, selfVisible: true, escEdge: false));
    }

    [Theory]
    [InlineData("SquadSuperlativesOverlay.cs")]
    [InlineData("ModOptionsOverlay.cs")]
    [InlineData("TutorSurfacesModal.cs")]
    [InlineData("AiSquadAbandonConfirmModal.cs")]
    [InlineData("BotHubOverlay.cs")]
    [InlineData("TutorWhatIfOverlay.cs")]
    [InlineData("BugReportModal.cs")]
    public void AllBotModals_InstantiateCentralSts2ModalShell_WithoutAdHocScrims(string fileName)
    {
        string src = ReadUiSource(fileName);

        Assert.Contains("new Sts2ModalShell(", src);
        Assert.DoesNotContain("_backdropBtn", src);
        Assert.DoesNotContain("_backdropScrim", src);
        Assert.DoesNotContain("ModalScrimColor", src);
        Assert.DoesNotContain("ScrimBg", src);
        Assert.DoesNotContain("private static readonly Color ScrimColor", src);
    }

    [Fact]
    public void Sts2ModalShell_UsesNativeBackButtonTextures_WithSafeFallback()
    {
        string shell = ReadUiSource("Sts2ModalShell.cs");
        string theme = ReadUiSource("Sts2Theme.cs");

        Assert.Contains("res://images/atlases/ui_atlas.sprites/back_button.tres", theme);
        Assert.Contains("res://images/atlases/compressed_atlas.sprites/back_button_arrow.tres", theme);
        Assert.Contains("res://images/atlases/compressed_atlas.sprites/back_button_outline.tres", theme);

        Assert.Contains("Sts2Theme.LoadUiTexture(Sts2Theme.TexBackButton)", shell);
        Assert.Contains("Sts2Theme.TexBackButtonArrow", shell);
        Assert.Contains("Sts2Theme.TexBackButtonOutline", shell);
        Assert.Contains("ApplyFallbackBackButtonStyle", shell);
        Assert.Contains("FocusMode = Control.FocusModeEnum.None", shell);
    }

    [Theory]
    [InlineData(1280f, 720f)]
    [InlineData(1280f, 800f)]
    [InlineData(1920f, 1080f)]
    [InlineData(1920f, 1200f)]
    [InlineData(2560f, 1440f)]
    public void BugReportModalLayout_IsStrictlyBoundedInsideViewport_AndScrollsOnOverflow(float vw, float vh)
    {
        BugReportModalLayoutPlan normal = Sts2ModalShellLayout.ComputeBugReportModalLayout(
            vw,
            vh,
            nonScrollHeight: 240f,
            naturalBodyHeight: 300f);

        Assert.InRange(normal.CardWidth, Sts2ModalShellLayout.BugReportMinWidth, Sts2ModalShellLayout.BugReportMaxWidth);
        Assert.True(normal.CardHeight <= Sts2ModalShellLayout.BugReportMaxHeight,
            $"Normal height {normal.CardHeight} exceeded max {Sts2ModalShellLayout.BugReportMaxHeight}");
        Assert.False(normal.NeedsScroll);
        Assert.InRange(normal.CardHeight, 500f, 660f);
        Assert.True(normal.ModalRect.X >= Sts2ModalShellLayout.MinViewportEdgeMarginPx);
        Assert.True(normal.ModalRect.Y >= Sts2ModalShellLayout.MinViewportEdgeMarginPx);
        Assert.True(normal.ModalRect.Right <= vw - Sts2ModalShellLayout.MinViewportEdgeMarginPx + 0.5f);
        Assert.True(normal.ModalRect.Bottom <= vh - Sts2ModalShellLayout.MinViewportEdgeMarginPx + 0.5f);

        // Even if a huge error/path status block inflates natural body height to 4,200px, modal remains capped.
        BugReportModalLayoutPlan overflow = Sts2ModalShellLayout.ComputeBugReportModalLayout(
            vw,
            vh,
            nonScrollHeight: 240f,
            naturalBodyHeight: 4203f);

        Assert.True(overflow.NeedsScroll);
        Assert.True(overflow.CardHeight <= Sts2ModalShellLayout.BugReportMaxHeight);
        Assert.True(overflow.CardHeight <= vh - 48f + 0.5f);
        Assert.True(overflow.ModalRect.Bottom <= vh - Sts2ModalShellLayout.MinViewportEdgeMarginPx + 0.5f);
    }

    [Fact]
    public void BugReportModal_LocksWrappedLabelWidthsBeforeMeasure_AndUsesScrollContainer()
    {
        string src = ReadUiSource("BugReportModal.cs");

        Assert.Contains("BugReportBodyScroll", src);
        Assert.Contains("ComputeBugReportModalLayout(", src);
        Assert.Contains("_privacyLbl.CustomMinimumSize = new Vector2(innerBoxTextW, 0f);", src);
        Assert.Contains("_subtitleLbl.CustomMinimumSize = new Vector2(innerW, 0f);", src);
        Assert.DoesNotContain("Math.Max(minSz.Y, _modal.Size.Y)", src);
    }

    [Theory]
    [InlineData(1280f, 720f)]
    [InlineData(1280f, 800f)]
    [InlineData(1920f, 1080f)]
    [InlineData(1920f, 1200f)]
    [InlineData(2560f, 1440f)]
    public void TopBanners_NeverOverlapTopRightBadge_AndStayWithinWidthCap(float vw, float vh)
    {
        // Simulate worst-case wide natural width (e.g. 900px) and tall text (116px)
        UiRectBounds banner = Sts2ModalShellLayout.ComputeTopBannerRect(vw, vh, naturalW: 900f, naturalH: 116f);

        Assert.True(banner.Width <= Sts2ModalShellLayout.TopBannerMaxWidth + 0.1f,
            $"Banner width {banner.Width} exceeded cap {Sts2ModalShellLayout.TopBannerMaxWidth}");
        Assert.True(banner.Y >= Sts2ModalShellLayout.TopBannerMinTopY,
            $"Banner top {banner.Y} must clear top-bar/badge keepout >= {Sts2ModalShellLayout.TopBannerMinTopY}");
        Assert.True(banner.X >= 16f && banner.Right <= vw - 16f + 0.5f);
        Assert.True(banner.Bottom <= vh - 16f + 0.5f);

        // Top-right BotTheSpire badge rect on 1920x1080 ([1329, 20, 273, 52]) and scaled equivalents
        float badgeW = 273f;
        float badgeX = vw - 318f - badgeW;
        var topRightBadge = new UiRectBounds(Math.Max(vw * 0.55f, badgeX), 20f, badgeW, 52f);
        Assert.Equal(0f, banner.OverlapArea(topRightBadge));

        // Top-left Profile widget ([24, 20, 240, 56])
        var topLeftProfile = new UiRectBounds(24f, 20f, 240f, 56f);
        Assert.Equal(0f, banner.OverlapArea(topLeftProfile));
    }

    [Fact]
    public void CrashSessionTracker_UsesBoundedTopBannerLayoutForBothBanners()
    {
        string repoRoot = FindRepoRoot();
        string trackerSrc = File.ReadAllText(Path.Combine(repoRoot, "mod", "BotTheSpire", "src", "Telemetry", "CrashSessionTracker.cs"));

        Assert.Equal(2, trackerSrc.Split("Sts2ModalShellLayout.ComputeTopBannerRect(").Length - 1);
        Assert.DoesNotContain("new Vector2(x, 22f)", trackerSrc);
        Assert.DoesNotContain("Math.Max(sz.Y, _recoveryPanel.Size.Y)", trackerSrc);
        Assert.DoesNotContain("Math.Max(sz.Y, _safePanel.Size.Y)", trackerSrc);
    }

    [Theory]
    // Open blocking modal always suppresses vanilla Pause/Back
    [InlineData(true, false, 0UL, 0UL, true)]
    [InlineData(true, true, 100UL, 5000UL, true)]
    // No modal open & never dismissed -> never suppresses (even at timestamp 0 or <= 250ms boot uptime)
    [InlineData(false, false, 0UL, 0UL, false)]
    [InlineData(false, false, 0UL, 120UL, false)]
    // Within 250ms grace window after Esc dismissal -> suppresses
    [InlineData(false, true, 1000UL, 1000UL, true)]
    [InlineData(false, true, 1000UL, 1125UL, true)]
    [InlineData(false, true, 1000UL, 1250UL, true)]
    // After 250ms grace expires -> allows vanilla Pause/Back again
    [InlineData(false, true, 1000UL, 1251UL, false)]
    [InlineData(false, true, 1000UL, 9000UL, false)]
    // Zero timestamp recorded explicitly (first tick at 0ms) works cleanly
    [InlineData(false, true, 0UL, 0UL, true)]
    [InlineData(false, true, 0UL, 250UL, true)]
    [InlineData(false, true, 0UL, 251UL, false)]
    // Clock rewind / wrap guard (nowMs < lastEscapeDismissMs) never wedges Pause/Back
    [InlineData(false, true, 5000UL, 100UL, false)]
    [InlineData(false, true, ulong.MaxValue, 10UL, false)]
    public void ShouldSuppressVanillaPause_CoversModalOpenGraceExpiryAndTimestampSafety(
        bool anyBlockingModalOpen,
        bool hasTimestamp,
        ulong lastDismissMs,
        ulong nowMs,
        bool expected)
    {
        Assert.Equal(
            expected,
            Sts2ModalShellEscapeGuard.ShouldSuppressVanillaPause(
                anyBlockingModalOpen,
                hasTimestamp,
                lastDismissMs,
                nowMs));
    }

    [Fact]
    public void EscapePauseGuard_IsWiredCentrallyAcrossShellModalsAndHarmonyHooks()
    {
        string shell = ReadUiSource("Sts2ModalShell.cs");
        string whatIf = ReadUiSource("TutorWhatIfOverlay.cs");
        string bugReport = ReadUiSource("BugReportModal.cs");
        string lobbyPanel = ReadUiSource("NativeLobbyBotPanel.cs");
        string bridge = File.ReadAllText(Path.Combine(FindRepoRoot(), "mod", "BotTheSpire", "src", "Net", "HybridHostBridge.cs"));

        Assert.Contains("SetRegisteredAsBlocking(useScrim || useBack);", shell);
        Assert.Contains("if (escEdge && IsVisible)", shell);
        Assert.Contains("NotifyEscapeDismissed();", shell);
        Assert.Contains("Sts2ModalShell.ShouldSuppressVanillaPause(", bridge);
        Assert.Contains("NTopBarPauseButton", bridge);
        Assert.Contains("NHotkeyManager", bridge);
        Assert.Contains("MegaInput.pauseAndBack", bridge);
        Assert.Contains("MegaInput.back", bridge);
        Assert.Contains("MegaInput.cancel", bridge);
        Assert.Contains("Sts2ModalShell.NotifyEscapeDismissed();", whatIf);
        Assert.Contains("Sts2ModalShell.NotifyEscapeDismissed();", bugReport);
        Assert.Contains("Sts2ModalShell.NotifyEscapeDismissed();", lobbyPanel);
    }
}
