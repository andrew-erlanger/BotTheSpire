using System;
using System.IO;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class NativeSettingsTabTests
{
    [Fact]
    public void Constants_MatchFirstPartyNativeContract()
    {
        Assert.Equal("BotTheSpire", NativeSettingsTabLayout.TabLabel);
        Assert.All(NativeSettingsTabLayout.TabLabel, ch => Assert.True(char.IsAsciiLetter(ch)));
        Assert.Equal("BotTheSpireSettingsTab", NativeSettingsTabLayout.TabNodeName);
        Assert.Equal("BotTheSpireSettingsPanel", NativeSettingsTabLayout.PanelNodeName);
        Assert.Equal("settings.tab.botthespire", NativeSettingsTabLayout.DevWidgetId);
        Assert.Equal("settings_bts_tab", NativeSettingsTabLayout.DevTriggerScreenName);
    }

    [Fact]
    public void ComputeTabBarLayout_WideViewport_PreservesNativeTabWidthAndSeparation()
    {
        // 4 native + 1 BotTheSpire = 5 tabs @ 180px + 4 * 12px = 948px < 1600px available
        NativeSettingsTabBarPlan plan = NativeSettingsTabLayout.ComputeTabBarLayout(
            existingTabCount: 4,
            availableWidth: 1600f,
            tabWidth: 180f,
            currentSeparation: 12f);

        Assert.Equal(5, plan.TotalTabCount);
        Assert.Equal(180f, plan.TabWidth, 2);
        Assert.Equal(12f, plan.Separation, 2);
        Assert.Equal(1.0f, plan.ScaleX, 3);
        Assert.False(plan.Tightened);
        Assert.True(plan.FitsWithoutOverflow);
        Assert.True(plan.TotalUsedWidth <= 1600.5f);
    }

    [Fact]
    public void ComputeTabBarLayout_SlightlyTightViewport_TightensSeparationBeforeShrinkingWidth()
    {
        // 5 * 220 = 1100; available = 1120 -> native with sep=16 needs 1164 (overflow),
        // tightening sep to (1120 - 1100) / 4 = 5px fits without shrinking tabs.
        NativeSettingsTabBarPlan plan = NativeSettingsTabLayout.ComputeTabBarLayout(
            existingTabCount: 4,
            availableWidth: 1120f,
            tabWidth: 220f,
            currentSeparation: 16f,
            minSeparation: 2f);

        Assert.Equal(5, plan.TotalTabCount);
        Assert.Equal(220f, plan.TabWidth, 2);
        Assert.Equal(5f, plan.Separation, 2);
        Assert.Equal(1.0f, plan.ScaleX, 3);
        Assert.True(plan.Tightened);
        Assert.True(plan.FitsWithoutOverflow);
        Assert.True(plan.TotalUsedWidth <= 1120.5f);
    }

    [Theory]
    [InlineData(900f, 220f, 12f)]
    [InlineData(780f, 220f, 16f)]
    [InlineData(1020f, 240f, 14f)]
    public void ComputeTabBarLayout_VeryTightViewport_ShrinksTabWidthSoZeroTabsOverflow(
        float availableWidth,
        float tabWidth,
        float currentSeparation)
    {
        NativeSettingsTabBarPlan plan = NativeSettingsTabLayout.ComputeTabBarLayout(
            existingTabCount: 4,
            availableWidth: availableWidth,
            tabWidth: tabWidth,
            currentSeparation: currentSeparation,
            minSeparation: 2f);

        Assert.Equal(5, plan.TotalTabCount);
        Assert.True(plan.Tightened);
        Assert.True(plan.FitsWithoutOverflow);
        Assert.Equal(2f, plan.Separation, 2);
        Assert.True(plan.TabWidth < tabWidth);
        Assert.True(plan.TotalUsedWidth <= availableWidth + 0.5f);
    }

    [Fact]
    public void ComputeCenteredTabPositionsX_NonOverlappingAndInsideBounds()
    {
        float startX = 64f;
        float availW = 1100f;
        float tabW = 180f;
        float sep = 10f;
        float[] xs = NativeSettingsTabLayout.ComputeCenteredTabPositionsX(startX, availW, 5, tabW, sep);

        Assert.Equal(5, xs.Length);
        Assert.True(xs[0] >= startX - 0.1f);
        Assert.True(xs[4] + tabW <= startX + availW + 0.1f);
        for (int i = 0; i < xs.Length - 1; i++)
        {
            Assert.Equal(tabW + sep, xs[i + 1] - xs[i], 2);
            Assert.True(xs[i] + tabW <= xs[i + 1] + 0.01f);
        }
        // Symmetric centering
        float leftMargin = xs[0] - startX;
        float rightMargin = (startX + availW) - (xs[4] + tabW);
        Assert.Equal(leftMargin, rightMargin, 2);
    }

    [Theory]
    [InlineData(1280f, 36f, 520f, 920f, 920f)]
    [InlineData(1920f, 36f, 520f, 920f, 920f)]
    [InlineData(800f, 36f, 520f, 920f, 728f)]
    [InlineData(600f, 36f, 520f, 920f, 528f)]
    [InlineData(0f, 36f, 520f, 920f, 760f)]
    public void ComputeContentWidth_ClampsCleanlyAcrossResolutions(
        float panelW,
        float padH,
        float minW,
        float maxW,
        float expected)
    {
        Assert.Equal(expected, NativeSettingsTabLayout.ComputeContentWidth(panelW, padH, minW, maxW), 1);
    }

    [Fact]
    public void ResolveSettingsTabIndex_MatchesCaseInsensitiveAndHandlesMissing()
    {
        string[] tabs = { "General", "Graphics", "Sound", "Input", "BotTheSpire" };
        Assert.Equal(0, NativeSettingsTabLayout.ResolveSettingsTabIndex(tabs, "general"));
        Assert.Equal(4, NativeSettingsTabLayout.ResolveSettingsTabIndex(tabs, "BotTheSpire"));
        Assert.Equal(4, NativeSettingsTabLayout.ResolveSettingsTabIndex(tabs, "botthespire"));
        Assert.Equal(-1, NativeSettingsTabLayout.ResolveSettingsTabIndex(tabs, "Audio"));
        Assert.Equal(-1, NativeSettingsTabLayout.ResolveSettingsTabIndex(null, "BotTheSpire"));
        Assert.Equal(-1, NativeSettingsTabLayout.ResolveSettingsTabIndex(tabs, ""));
    }

    [Fact]
    public void HasConfigSyncChanged_DetectsSingleSourceDrift()
    {
        Assert.False(NativeSettingsTabLayout.HasConfigSyncChanged("T=0.20|e=1|tutor=1", "T=0.20|e=1|tutor=1"));
        Assert.True(NativeSettingsTabLayout.HasConfigSyncChanged("T=0.20|e=1|tutor=1", "T=0.70|e=1|tutor=1"));
        Assert.False(NativeSettingsTabLayout.HasConfigSyncChanged(null, ""));
        Assert.True(NativeSettingsTabLayout.HasConfigSyncChanged("", "T=0.00"));
    }

    [Theory]
    [InlineData(1280f, 720f, 211f, 241f)]
    [InlineData(1600f, 900f, 211f, 241f)]
    [InlineData(1920f, 1080f, 211f, 241f)]
    [InlineData(1920f, 1200f, 211f, 241f)]
    [InlineData(1280f, 720f, 241f, 241f)]
    [InlineData(1920f, 1200f, 241f, 241f)]
    public void ComputeSafeTabBarLayout_GuaranteesPositiveGapAndZeroOverlap_EvenWhenScaled(
        float viewportW,
        float viewportH,
        float slotWidth,
        float visualTabWidth)
    {
        _ = viewportH;
        // Reserve left/right controller icons (2 * 64px) + outer margin (32px) = 160px.
        float availableW = viewportW - 160f;
        const float hoverScale = 1.08f;

        NativeSettingsTabBarPlan plan = NativeSettingsTabLayout.ComputeSafeTabBarLayout(
            totalTabCount: 5,
            availableWidth: availableW,
            slotWidth: slotWidth,
            visualTabWidth: visualTabWidth,
            preferredClearGap: NativeSettingsTabLayout.DefaultPreferredClearGap,
            minClearGap: NativeSettingsTabLayout.DefaultMinClearGap,
            hoverScale: hoverScale);

        Assert.Equal(5, plan.TotalTabCount);
        Assert.True(plan.FitsWithoutOverflow);
        Assert.True(plan.TotalUsedWidth <= availableW + 0.5f);
        Assert.True(plan.VisualGap >= 8f, $"Expected visual gap >= 8px on {viewportW}px, got {plan.VisualGap}");
        Assert.True(plan.ScaledClearGap >= 7.99f, $"Expected scaled clear gap >= 8px on {viewportW}px, got {plan.ScaledClearGap}");

        // Wide viewports preserve exact native tab width with zero shrinking.
        if (viewportW >= 1600f)
        {
            Assert.Equal(1.0f, plan.ScaleX, 3);
            Assert.Equal(visualTabWidth, plan.VisualTabWidth, 2);
            Assert.Equal(slotWidth, plan.TabWidth, 2);
        }

        // Unscaled rects: >= 8px gap, 0.0 px² overlap.
        NativeSettingsTabRect[] idleRects = NativeSettingsTabLayout.ComputeCenteredTabRects(
            startX: 80f,
            availableWidth: availableW,
            totalTabCount: 5,
            tabWidth: plan.VisualTabWidth,
            separation: plan.VisualGap,
            tabHeight: 77f);
        Assert.Equal(0.0, NativeSettingsTabLayout.ComputeMaxPairwiseOverlapArea(idleRects));
        Assert.True(NativeSettingsTabLayout.ComputeMinAdjacentHorizontalGap(idleRects) >= 8f);

        // Selected BotTheSpire tab scaled to 1.08x + adjacent Input tab simultaneously hovered at 1.08x!
        NativeSettingsTabRect[] dualScaledRects = NativeSettingsTabLayout.ComputeCenteredTabRects(
            startX: 80f,
            availableWidth: availableW,
            totalTabCount: 5,
            tabWidth: plan.VisualTabWidth,
            separation: plan.VisualGap,
            tabHeight: 77f,
            scaledIndexA: 3,
            scaledIndexB: 4,
            hoverScale: hoverScale);
        Assert.Equal(0.0, NativeSettingsTabLayout.ComputeMaxPairwiseOverlapArea(dualScaledRects));
        Assert.True(
            NativeSettingsTabLayout.ComputeMinAdjacentHorizontalGap(dualScaledRects) >= 7.99f,
            $"Expected >= 8px gap even when tabs 3 & 4 are both scaled {hoverScale}x on {viewportW}px");
    }

    [Theory]
    [InlineData(1280f, 211f, 241f, 0, 0f)]
    [InlineData(1600f, 211f, 241f, 0, 0f)]
    [InlineData(1920f, 211f, 241f, 0, 0f)]
    [InlineData(1920f, 241f, 241f, 0, 0f)]
    [InlineData(1920f, 256f, 256f, 0, 0f)]
    [InlineData(1280f, 211f, 241f, 2, 128f)]
    [InlineData(1600f, 211f, 241f, 2, 128f)]
    [InlineData(1920f, 211f, 241f, 2, 128f)]
    [InlineData(1920f, 256f, 256f, 2, 128f)]
    [InlineData(2560f, 211f, 241f, 2, 128f)]
    public void ComputeViewportCenteredTabBarPlan_KeepsAllFiveTabsCenteredInsideViewport_ZeroOverlap(
        float viewportW,
        float slotWidth,
        float visualTabWidth,
        int extraBoxItemCount,
        float extraBoxItemWidth)
    {
        const float margin = NativeSettingsTabLayout.DefaultViewportOuterMargin;
        const float hoverScale = NativeSettingsTabLayout.DefaultHoverScaleHeadroom;
        float sideReserve = extraBoxItemCount > 0 ? 0f : 64f;

        NativeSettingsCenteredBarPlan centered = NativeSettingsTabLayout.ComputeViewportCenteredTabBarPlan(
            viewportWidth: viewportW,
            totalTabCount: 5,
            slotWidth: slotWidth,
            visualTabWidth: visualTabWidth,
            outerMargin: margin,
            leftReserve: sideReserve,
            rightReserve: sideReserve,
            extraBoxItemCount: extraBoxItemCount,
            extraBoxItemWidth: extraBoxItemWidth,
            preferredClearGap: NativeSettingsTabLayout.DefaultPreferredClearGap,
            minClearGap: NativeSettingsTabLayout.DefaultMinClearGap,
            hoverScale: hoverScale);

        Assert.True(centered.FitsInsideViewport, $"Expected fit on {viewportW}px (extraItems={extraBoxItemCount})");
        Assert.True(centered.BarLeftX >= margin - 0.5f, $"barLeft={centered.BarLeftX} < {margin}");
        Assert.True(centered.BarRightX <= viewportW - margin + 0.5f, $"barRight={centered.BarRightX} > {viewportW - margin}");
        Assert.True(centered.ScaledTabsLeftX >= margin - 0.5f, $"scaledLeft={centered.ScaledTabsLeftX} < {margin}");
        Assert.True(centered.ScaledTabsRightX <= viewportW - margin + 0.5f, $"scaledRight={centered.ScaledTabsRightX} > {viewportW - margin}");

        // Exact viewport symmetry around vpW / 2
        float barCenter = (centered.BarLeftX + centered.BarRightX) * 0.5f;
        Assert.Equal(viewportW * 0.5f, barCenter, 1);

        // Actual BoxContainer children total width (including extra icon gaps!) never overflows [margin, vpW - margin].
        int totalBoxGaps = 5 + extraBoxItemCount - 1;
        float actualBoxW = 5 * centered.SlotWidth + extraBoxItemWidth + totalBoxGaps * centered.SeparationPx;
        Assert.True(actualBoxW <= viewportW - 2f * margin + 0.5f, $"actualBoxW={actualBoxW} > {viewportW - 2f * margin}");

        // Global rects for all 5 tabs (both idle and dual-scaled Input + BotTheSpire at 1.08x)
        float scaledOverhang = Math.Max(0f, visualTabWidth - slotWidth) * centered.Plan.ScaleX;
        float visW = centered.SlotWidth + scaledOverhang;
        float visGap = centered.SeparationPx - scaledOverhang;
        float spanW = 5 * visW + 4 * visGap;
        NativeSettingsTabRect[] idleRects = NativeSettingsTabLayout.ComputeCenteredTabRects(
            startX: 0f,
            availableWidth: viewportW,
            totalTabCount: 5,
            tabWidth: visW,
            separation: visGap,
            tabHeight: 77f,
            y: 72f);
        Assert.Equal(0.0, NativeSettingsTabLayout.ComputeMaxPairwiseOverlapArea(idleRects));
        Assert.All(idleRects, r =>
        {
            Assert.True(r.X >= margin - 0.5f, $"tab X={r.X} < {margin}");
            Assert.True(r.Right <= viewportW - margin + 0.5f, $"tab Right={r.Right} > {viewportW - margin}");
        });
        Assert.Equal(viewportW * 0.5f, (idleRects[0].X + idleRects[4].Right) * 0.5f, 1);
        Assert.Equal(spanW, idleRects[4].Right - idleRects[0].X, 1);

        NativeSettingsTabRect[] dualScaledRects = NativeSettingsTabLayout.ComputeCenteredTabRects(
            startX: 0f,
            availableWidth: viewportW,
            totalTabCount: 5,
            tabWidth: visW,
            separation: visGap,
            tabHeight: 77f,
            y: 72f,
            scaledIndexA: 3,
            scaledIndexB: 4,
            hoverScale: hoverScale);
        Assert.Equal(0.0, NativeSettingsTabLayout.ComputeMaxPairwiseOverlapArea(dualScaledRects));
        Assert.All(dualScaledRects, r =>
        {
            Assert.True(r.X >= margin - 0.5f, $"scaled tab X={r.X} < {margin}");
            Assert.True(r.Right <= viewportW - margin + 0.5f, $"scaled tab Right={r.Right} > {viewportW - margin}");
        });
    }

    [Fact]
    public void ComputeMaxPairwiseOverlapArea_DetectsOverlapAndDisjoint()
    {
        NativeSettingsTabRect[] overlapping =
        {
            new NativeSettingsTabRect { X = 100f, Y = 40f, Width = 240f, Height = 76f },
            new NativeSettingsTabRect { X = 310f, Y = 40f, Width = 240f, Height = 76f },
        };
        Assert.Equal(30.0 * 76.0, NativeSettingsTabLayout.ComputeMaxPairwiseOverlapArea(overlapping), 1);
        Assert.Equal(-30f, NativeSettingsTabLayout.ComputeMinAdjacentHorizontalGap(overlapping), 2);

        NativeSettingsTabRect[] disjoint =
        {
            new NativeSettingsTabRect { X = 100f, Y = 40f, Width = 240f, Height = 76f },
            new NativeSettingsTabRect { X = 356f, Y = 40f, Width = 240f, Height = 76f },
        };
        Assert.Equal(0.0, NativeSettingsTabLayout.ComputeMaxPairwiseOverlapArea(disjoint));
        Assert.Equal(16f, NativeSettingsTabLayout.ComputeMinAdjacentHorizontalGap(disjoint), 2);
    }

    [Fact]
    public void SourceWiring_SingleSourceSettings_NativeTabHooks_AndBtsDojoOrder()
    {
        string root = FindRepoRoot();
        string overlay = File.ReadAllText(Path.Combine(root, "mod/BotTheSpire/src/Ui/ModOptionsOverlay.cs"));
        string mount = File.ReadAllText(Path.Combine(root, "mod/BotTheSpire/src/Ui/NativeSettingsTabMount.cs"));
        string bridge = File.ReadAllText(Path.Combine(root, "mod/BotTheSpire/src/Net/HybridHostBridge.cs"));
        string menuBtn = File.ReadAllText(Path.Combine(root, "mod/BotTheSpire/src/Ui/NativeMainMenuButton.cs"));
        string devReg = File.ReadAllText(Path.Combine(root, "mod/BotTheSpire/src/DevApi/DevWidgetRegistry.cs"));
        string devSess = File.ReadAllText(Path.Combine(root, "mod/BotTheSpire/src/DevApi/DevSessionController.cs"));
        string devSnap = File.ReadAllText(Path.Combine(root, "mod/BotTheSpire/src/DevApi/DevUiSnapshotBuilder.cs"));

        // Single source of truth between F5 modal and native NSettingsScreen tab
        Assert.Contains("new ModOptionsContentPanel(", overlay);
        Assert.Contains("new ModOptionsContentPanel(", mount);
        Assert.Contains("NativeSettingsTabMount.RefreshIfVisible()", overlay);
        Assert.Contains("Entry.OptionsOverlay?.RefreshIfVisible()", mount);
        Assert.Contains("mat.Duplicate()", mount);

        // PT-60 polish: clean native tab plate (no Defect crest colliding behind label), concise header subtitle, safe spacing
        Assert.DoesNotContain("GetCharacterIcon(\"DEFECT\")", mount);
        Assert.DoesNotContain("btsTab._image.Texture =", mount);
        Assert.Equal("Auto-saved · Synced live with F5", NativeSettingsTabLayout.DefaultStatusText);
        Assert.Contains("NativeSettingsTabLayout.DefaultStatusText", mount);
        Assert.DoesNotContain("Auto-saved to BotTheSpire.config.json · Synced live with F5", mount);
        Assert.Contains("ComputeViewportCenteredTabBarPlan(", mount);
        Assert.Contains("EnforceGlobalViewportBounds(", mount);

        // v0.7.4 F5 footer clip fix: concise status label with ellipsis overrun
        Assert.Contains("DefaultFooterStatusText = \"Auto-saved · Esc\"", overlay);
        Assert.Contains("TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis", overlay);
        Assert.DoesNotContain("Auto-saved to BotTheSpire.config.json · Esc / F5 to close", overlay);

        // Harmony patches on NSettingsScreen
        Assert.Contains("typeof(NSettingsScreen), nameof(NSettingsScreen._Ready)", bridge);
        Assert.Contains("typeof(NSettingsScreen), nameof(NSettingsScreen.OnSubmenuOpened)", bridge);
        Assert.Contains("typeof(NSettingsScreen), nameof(NSettingsScreen.OnSettingsTabChanged)", bridge);
        Assert.Contains("typeof(NSettingsScreen), nameof(NSettingsScreen.OnSubmenuClosed)", bridge);
        Assert.Contains("typeof(NSettingsScreen), nameof(NSettingsScreen.OnSubmenuHidden)", bridge);

        // Main Menu "BTS Dojo" placement & badge preservation
        Assert.Contains("ComputeDojoButtonTargetIndex(", menuBtn);
        Assert.DoesNotContain("EnsurePositionedAtTop(", menuBtn);
        Assert.Contains("EnsureBadgeMounted(", menuBtn);

        // DevApi widget, trigger screen, and all-tabs overlap telemetry hooks
        Assert.Contains("settings.tab.botthespire", devReg);
        Assert.Contains("case \"settings_bts_tab\":", devSess);
        Assert.Contains("settings_bts_tab_visible", devSnap);
        Assert.Contains("settings_tabs_rects", devSnap);
        Assert.Contains("settings_tabs_overlap_px2", devSnap);
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "mod", "BotTheSpire"))) return dir;
            DirectoryInfo? parent = Directory.GetParent(dir);
            if (parent == null) break;
            dir = parent.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate repo root from " + AppContext.BaseDirectory);
    }
}
