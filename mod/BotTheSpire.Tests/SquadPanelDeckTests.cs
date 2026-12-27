using System.Text.Json;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Unified in-run Tabbed Control Deck (pure math + state): 6px click-vs-drag deadzone, strict viewport
/// clamping for the collapsed ribbon and the expanded body, normalized anchor round-trips across resizes,
/// collapsed-tab auto-expand, default tab per run type, mode resolution, clip lines, and the
/// <c>squad_panel_*</c> config JSON contract.
/// </summary>
public sealed class SquadPanelDeckTests
{
    private const float M = SquadPanelDeckMath.EdgeMarginPx;
    private const float W = SquadPanelDeckMath.DeckWidthPx;
    private const float Ribbon = SquadPanelDeckMath.TitlebarHeightPx;

    // =====================================================================
    //  6px click vs drag deadzone
    // =====================================================================

    [Fact]
    public void DragThreshold_Is6Px()
    {
        Assert.Equal(6f, SquadPanelDeckMath.DragThresholdPx);
    }

    [Theory]
    [InlineData(0f, 0f, false)]
    [InlineData(5.9f, 0f, false)]
    [InlineData(0f, -5.9f, false)]
    [InlineData(4f, 4f, false)]        // 5.66px diagonal: still a click
    [InlineData(6f, 0f, true)]         // exactly 6px: drag
    [InlineData(0f, 6f, true)]
    [InlineData(-6f, 0f, true)]
    [InlineData(4.3f, 4.3f, true)]     // 6.08px diagonal: drag
    [InlineData(120f, -40f, true)]
    public void IsDrag_ClickBelow6px_DragAtOrAbove(float dx, float dy, bool expectedDrag)
    {
        Assert.Equal(expectedDrag, SquadPanelDeckMath.IsDrag(100f, 200f, 100f + dx, 200f + dy));
    }

    [Fact]
    public void IsDrag_NonFiniteInput_NeverDrags()
    {
        Assert.False(SquadPanelDeckMath.IsDrag(0f, 0f, float.NaN, 50f));
        Assert.False(SquadPanelDeckMath.IsDrag(0f, 0f, float.PositiveInfinity, 0f));
    }

    [Fact]
    public void IsDrag_InvalidThreshold_FallsBackTo6px()
    {
        Assert.False(SquadPanelDeckMath.IsDrag(0f, 0f, 5f, 0f, thresholdPx: float.NaN));
        Assert.True(SquadPanelDeckMath.IsDrag(0f, 0f, 6f, 0f, thresholdPx: -1f));
    }

    // =====================================================================
    //  Viewport clamping (collapsed ribbon + expanded body)
    // =====================================================================

    [Fact]
    public void Clamp_InsideViewport_IsUnchanged()
    {
        DeckPoint p = SquadPanelDeckMath.Clamp(500f, 300f, W, Ribbon, 1920f, 1080f);
        Assert.Equal(500f, p.X);
        Assert.Equal(300f, p.Y);
    }

    [Theory]
    [InlineData(-500f, -500f, M, M)]
    [InlineData(5000f, 5000f, 1920f - W - M, 1080f - Ribbon - M)]
    [InlineData(1700f, 1070f, 1920f - W - M, 1080f - Ribbon - M)]
    public void Clamp_CollapsedRibbon_StaysFullyOnScreen(float x, float y, float ex, float ey)
    {
        DeckPoint p = SquadPanelDeckMath.Clamp(x, y, W, Ribbon, 1920f, 1080f);
        Assert.Equal(ex, p.X, 3);
        Assert.Equal(ey, p.Y, 3);
    }

    [Fact]
    public void Clamp_ExpandedBody_NearBottomRight_IsPulledInside()
    {
        // Ribbon parked flush in the bottom-right corner, then the 520px-tall body expands.
        const float fullH = 520f;
        DeckPoint ribbon = SquadPanelDeckMath.Clamp(9999f, 9999f, W, Ribbon, 1280f, 800f);
        DeckPoint expanded = SquadPanelDeckMath.Clamp(ribbon.X, ribbon.Y, W, fullH, 1280f, 800f);
        Assert.Equal(1280f - W - M, expanded.X, 3);
        Assert.Equal(800f - fullH - M, expanded.Y, 3);
        Assert.True(expanded.X + W <= 1280f - M + 0.01f);
        Assert.True(expanded.Y + fullH <= 800f - M + 0.01f);
    }

    [Fact]
    public void Clamp_WindowTallerThanViewport_PinsTitlebarToTop()
    {
        DeckPoint p = SquadPanelDeckMath.Clamp(100f, 400f, W, 2000f, 1280f, 720f);
        Assert.Equal(M, p.Y);
    }

    [Fact]
    public void Clamp_NaNPosition_FallsBackOnScreen()
    {
        DeckPoint p = SquadPanelDeckMath.Clamp(float.NaN, float.NaN, W, Ribbon, 1920f, 1080f);
        Assert.InRange(p.X, M, 1920f - W - M);
        Assert.InRange(p.Y, M, 1080f - Ribbon - M);
    }

    [Theory]
    [InlineData(1920f, 1080f)]
    [InlineData(1280f, 800f)]
    [InlineData(3840f, 2160f)]
    public void ResolvePosition_ExpandingAtRightBottomEdge_StaysInsideViewport(float vpW, float vpH)
    {
        const float fullH = 600f;
        DeckPoint p = SquadPanelDeckMath.ResolvePosition(1f, 1f, 0f, 0f, W, Ribbon, fullH, vpW, vpH);
        Assert.True(p.X >= M && p.X + W <= vpW - M + 0.01f);
        Assert.True(p.Y >= M && p.Y + fullH <= vpH - M + 0.01f);
    }

    [Fact]
    public void ResolvePosition_CollapseAfterExpand_ReturnsToRibbonAnchor()
    {
        // Normalized anchor is the ribbon; expanded clamping must not move the stored anchor.
        const float vpW = 1280f, vpH = 800f;
        DeckPoint collapsed = SquadPanelDeckMath.ResolvePosition(0.5f, 1f, 0f, 0f, W, Ribbon, Ribbon, vpW, vpH);
        DeckPoint expanded = SquadPanelDeckMath.ResolvePosition(0.5f, 1f, 0f, 0f, W, Ribbon, 500f, vpW, vpH);
        DeckPoint collapsedAgain = SquadPanelDeckMath.ResolvePosition(0.5f, 1f, 0f, 0f, W, Ribbon, Ribbon, vpW, vpH);
        Assert.Equal(vpH - Ribbon - M, collapsed.Y, 3);
        Assert.Equal(vpH - 500f - M, expanded.Y, 3);
        Assert.Equal(collapsed.Y, collapsedAgain.Y, 3);
        Assert.Equal(collapsed.X, expanded.X, 3);
    }

    // =====================================================================
    //  Normalized [0..1] <-> pixels, resizes, Reset to null
    // =====================================================================

    [Theory]
    [InlineData(M, M)]
    [InlineData(400f, 200f)]
    [InlineData(1920f - W - M, 1080f - Ribbon - M)]
    [InlineData(777.5f, 512.25f)]
    public void Normalized_RoundTrip_IsExact(float x, float y)
    {
        (float nx, float ny) = SquadPanelDeckMath.ToNormalized(x, y, W, Ribbon, 1920f, 1080f);
        Assert.InRange(nx, 0f, 1f);
        Assert.InRange(ny, 0f, 1f);
        DeckPoint back = SquadPanelDeckMath.FromNormalized(nx, ny, W, Ribbon, 1920f, 1080f);
        Assert.Equal(x, back.X, 2);
        Assert.Equal(y, back.Y, 2);
    }

    [Fact]
    public void Normalized_Extremes_MapToEdges()
    {
        (float nx0, float ny0) = SquadPanelDeckMath.ToNormalized(M, M, W, Ribbon, 1920f, 1080f);
        (float nx1, float ny1) = SquadPanelDeckMath.ToNormalized(1920f - W - M, 1080f - Ribbon - M, W, Ribbon, 1920f, 1080f);
        Assert.Equal(0f, nx0, 4);
        Assert.Equal(0f, ny0, 4);
        Assert.Equal(1f, nx1, 4);
        Assert.Equal(1f, ny1, 4);
    }

    [Fact]
    public void Normalized_OffscreenPixels_ClampTo01()
    {
        (float nx, float ny) = SquadPanelDeckMath.ToNormalized(-900f, 99999f, W, Ribbon, 1920f, 1080f);
        Assert.Equal(0f, nx);
        Assert.Equal(1f, ny);
    }

    [Fact]
    public void Normalized_SurvivesScreenResize_KeepsRelativeAnchor()
    {
        // Dragged flush to the right edge, halfway down on 1920x1080...
        (float nx, float ny) = SquadPanelDeckMath.ToNormalized(1920f - W - M, M + (1080f - Ribbon - 2 * M) * 0.5f, W, Ribbon, 1920f, 1080f);
        // ...then the window is resized to 1280x720 and 2560x1440.
        foreach ((float vw, float vh) in new[] { (1280f, 720f), (2560f, 1440f), (1366f, 768f) })
        {
            DeckPoint p = SquadPanelDeckMath.FromNormalized(nx, ny, W, Ribbon, vw, vh);
            Assert.Equal(vw - W - M, p.X, 2);                       // still flush right
            Assert.Equal(M + (vh - Ribbon - 2 * M) * 0.5f, p.Y, 2); // still halfway
            (float nx2, float ny2) = SquadPanelDeckMath.ToNormalized(p.X, p.Y, W, Ribbon, vw, vh);
            Assert.Equal(nx, nx2, 4);
            Assert.Equal(ny, ny2, 4);
        }
    }

    [Fact]
    public void ResolvePosition_NullAnchor_UsesTopRightHome()
    {
        const float homeX = 1920f - W - 18f, homeY = 96f;
        DeckPoint p = SquadPanelDeckMath.ResolvePosition(null, null, homeX, homeY, W, Ribbon, 420f, 1920f, 1080f);
        Assert.Equal(homeX, p.X);
        Assert.Equal(homeY, p.Y);
    }

    [Fact]
    public void ResolvePosition_HalfSetAnchor_TreatedAsHome()
    {
        DeckPoint p = SquadPanelDeckMath.ResolvePosition(0.1f, null, 1500f, 90f, W, Ribbon, Ribbon, 1920f, 1080f);
        Assert.Equal(1500f, p.X);
        Assert.Equal(90f, p.Y);
    }

    [Fact]
    public void ResolvePosition_HomeOffscreen_IsStillClamped()
    {
        DeckPoint p = SquadPanelDeckMath.ResolvePosition(null, null, 5000f, -40f, W, Ribbon, Ribbon, 1280f, 800f);
        Assert.Equal(1280f - W - M, p.X, 3);
        Assert.Equal(M, p.Y, 3);
    }

    [Fact]
    public void Reset_ReturnsToNullHomeAnchor()
    {
        var cfg = new Config { SquadPanelPosX = 0.25f, SquadPanelPosY = 0.75f };
        Assert.True(cfg.HasCustomSquadPanelPosition);
        cfg.ResetSquadPanelPosition();
        Assert.Null(cfg.SquadPanelPosX);
        Assert.Null(cfg.SquadPanelPosY);
        Assert.False(cfg.HasCustomSquadPanelPosition);
        DeckPoint p = SquadPanelDeckMath.ResolvePosition(cfg.SquadPanelPosX, cfg.SquadPanelPosY, 1400f, 88f, W, Ribbon, Ribbon, 1920f, 1080f);
        Assert.Equal(1400f, p.X);
        Assert.Equal(88f, p.Y);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void SanitizeNormalized_NonFinite_BecomesNull(float v)
    {
        Assert.Null(SquadPanelDeckMath.SanitizeNormalized(v));
        var cfg = new Config { SquadPanelPosX = v };
        Assert.Null(cfg.SquadPanelPosX);
    }

    [Theory]
    [InlineData(-0.5f, 0f)]
    [InlineData(0.42f, 0.42f)]
    [InlineData(1.7f, 1f)]
    public void SanitizeNormalized_ClampsTo01(float v, float expected)
    {
        Assert.Equal(expected, SquadPanelDeckMath.SanitizeNormalized(v));
    }

    // =====================================================================
    //  Tab state: collapsed tab click -> auto-expand, [–] only collapse
    // =====================================================================

    [Theory]
    [InlineData(DeckTab.Squad)]
    [InlineData(DeckTab.Tutor)]
    [InlineData(DeckTab.Film)]
    [InlineData(DeckTab.Eyes)]
    public void CollapsedTabClick_ExpandsStraightToClickedTab(DeckTab clicked)
    {
        var st = new DeckTabState(expanded: false, active: DeckTab.Squad);
        Assert.True(st.ClickTab(clicked));
        Assert.True(st.Expanded);
        Assert.Equal(clicked, st.Active);
    }

    [Fact]
    public void ClickingActiveTabWhileExpanded_KeepsItOpen()
    {
        var st = new DeckTabState(expanded: true, active: DeckTab.Tutor);
        Assert.False(st.ClickTab(DeckTab.Tutor));
        Assert.True(st.Expanded);
        Assert.Equal(DeckTab.Tutor, st.Active);
    }

    [Fact]
    public void FoldButton_IsTheOnlyCollapse_AndKeepsActiveTab()
    {
        var st = new DeckTabState(expanded: true, active: DeckTab.Film);
        st.ToggleCollapsed();
        Assert.False(st.Expanded);
        Assert.Equal(DeckTab.Film, st.Active);
        st.ToggleCollapsed();
        Assert.True(st.Expanded);
        Assert.Equal(DeckTab.Film, st.Active);
    }

    [Fact]
    public void SwitchingTabsWhileExpanded_ChangesActiveOnly()
    {
        var st = new DeckTabState(expanded: true, active: DeckTab.Squad);
        Assert.True(st.ClickTab(DeckTab.Eyes));
        Assert.True(st.Expanded);
        Assert.Equal(DeckTab.Eyes, st.Active);
    }

    // =====================================================================
    //  Default tab + run-start + Eyes hotkey
    // =====================================================================

    [Fact]
    public void DefaultTab_SquadInCoop_TutorInSolo()
    {
        Assert.Equal(DeckTab.Squad, SquadPanelDeckMath.DefaultTab(isSolo: false));
        Assert.Equal(DeckTab.Tutor, SquadPanelDeckMath.DefaultTab(isSolo: true));
    }

    [Theory]
    [InlineData(true, false, DeckTab.Squad)]
    [InlineData(true, true, DeckTab.Tutor)]
    [InlineData(false, false, DeckTab.Squad)]
    [InlineData(false, true, DeckTab.Tutor)]
    public void ApplyRunStart_SetsDefaultTabAndOpenOnStart(bool openOnStart, bool isSolo, DeckTab expectedTab)
    {
        var st = new DeckTabState(expanded: !openOnStart, active: DeckTab.Eyes);
        st.ApplyRunStart(openOnStart, isSolo);
        Assert.Equal(openOnStart, st.Expanded);
        Assert.Equal(expectedTab, st.Active);
    }

    [Fact]
    public void RunStartTracker_DrivesDeck_OncePerRun()
    {
        var tracker = new SquadCrestAutoOpen();
        var st = new DeckTabState();
        object run = new object();
        bool? want = tracker.Observe(run, crestVisible: true, openOnStart: false);
        Assert.False(want);
        st.ApplyRunStart(want!.Value, isSolo: true);
        Assert.False(st.Expanded);
        Assert.Equal(DeckTab.Tutor, st.Active);

        st.ClickTab(DeckTab.Film); // player opens 🎬 mid-run: never overridden later in the run
        Assert.Null(tracker.Observe(run, crestVisible: true, openOnStart: false));
        Assert.True(st.Expanded);
        Assert.Equal(DeckTab.Film, st.Active);
    }

    [Fact]
    public void EyesOn_WhileExpanded_SwitchesToEyesTab()
    {
        var st = new DeckTabState(expanded: true, active: DeckTab.Squad);
        Assert.True(st.OnEyesModeChanged(eyesOn: true));
        Assert.Equal(DeckTab.Eyes, st.Active);
    }

    [Fact]
    public void EyesOn_WhileCollapsed_DoesNotPopOpen()
    {
        var st = new DeckTabState(expanded: false, active: DeckTab.Squad);
        Assert.False(st.OnEyesModeChanged(eyesOn: true));
        Assert.False(st.Expanded);
        Assert.Equal(DeckTab.Squad, st.Active);
    }

    [Fact]
    public void EyesOff_NeverChangesTab()
    {
        var st = new DeckTabState(expanded: true, active: DeckTab.Eyes);
        Assert.False(st.OnEyesModeChanged(eyesOn: false));
        Assert.Equal(DeckTab.Eyes, st.Active);
    }

    // =====================================================================
    //  Mode resolution (one deck for Co-op AND 1P Solo / Dojo)
    // =====================================================================

    [Theory]
    // inRun, bots, tutorOn, tutorWasActive, eyesOn -> mode
    [InlineData(false, 3, true, true, true, DeckMode.Hidden)]
    [InlineData(false, 0, false, false, false, DeckMode.Hidden)]
    [InlineData(true, 3, false, false, false, DeckMode.Coop)]
    [InlineData(true, 1, true, true, true, DeckMode.Coop)]
    [InlineData(true, 0, true, false, false, DeckMode.Solo)]   // Spire Dojo / Live Tutor ON
    [InlineData(true, 0, false, true, false, DeckMode.Solo)]   // Tutor paused mid-run: never vanishes
    [InlineData(true, 0, false, false, true, DeckMode.Solo)]   // vanilla 1P with 👁 Eyes ON
    [InlineData(true, 0, false, false, false, DeckMode.Solo)]  // pure vanilla 1P: always shows slim collapsed bar (#135)
    public void ResolveMode_CoversCoopSoloAndVanilla(bool inRun, int bots, bool tutorOn, bool tutorWas, bool eyesOn, DeckMode expected)
    {
        Assert.Equal(expected, SquadPanelDeckMath.ResolveMode(inRun, bots, tutorOn, tutorWas, eyesOn));
    }

    [Fact]
    public void ResolveMode_SoloMatchesLegacySoloTutorBarRule()
    {
        foreach (bool on in new[] { false, true })
        foreach (bool was in new[] { false, true })
        {
            bool legacy = TutorBarVisibility.ShouldShowSoloTutorPill(inRun: true, statusPillVisible: false, on, was);
            DeckMode mode = SquadPanelDeckMath.ResolveMode(true, 0, on, was, shinigamiOn: false);
            Assert.True(legacy);
            Assert.Equal(legacy, mode == DeckMode.Solo);
        }
    }

    [Theory]
    // openOnStart, mode, tutorOn, tutorWas, eyesOn -> autoExpand
    [InlineData(true, DeckMode.Hidden, true, true, true, false)]
    [InlineData(false, DeckMode.Coop, true, true, true, false)]
    [InlineData(true, DeckMode.Coop, false, false, false, true)]
    [InlineData(true, DeckMode.Solo, false, false, false, false)] // pure vanilla 1P starts collapsed (#135)
    [InlineData(true, DeckMode.Solo, true, false, false, true)]
    [InlineData(true, DeckMode.Solo, false, true, false, true)]
    [InlineData(true, DeckMode.Solo, false, false, true, true)]
    [InlineData(false, DeckMode.Solo, true, true, true, false)]
    public void ShouldAutoExpandOnRunStart_PureVanillaSoloStartsCollapsed(
        bool openOnStart,
        DeckMode mode,
        bool tutorOn,
        bool tutorWas,
        bool eyesOn,
        bool expected)
    {
        Assert.Equal(expected, SquadPanelDeckMath.ShouldAutoExpandOnRunStart(openOnStart, mode, tutorOn, tutorWas, eyesOn));
    }

    // =====================================================================
    //  🎬 Film tab
    // =====================================================================

    [Fact]
    public void FormatClipLine_MatchesSpec()
    {
        Assert.Equal("F12 · Combat · F9 Clip #1 (64%)", SquadPanelDeckMath.FormatClipLine(12, "Combat", 1, 64.4f));
    }

    [Fact]
    public void FormatClipLine_UnknownWinChance_OmitsPercent()
    {
        Assert.Equal("F3 · Shop · F9 Clip #2", SquadPanelDeckMath.FormatClipLine(3, "Shop", 2, float.NaN));
        Assert.Equal("F1 · Run · F9 Clip #1", SquadPanelDeckMath.FormatClipLine(0, "  ", 0, -1f));
    }

    [Theory]
    [InlineData(0, "🎬")]
    [InlineData(1, "🎬 1")]
    [InlineData(7, "🎬 7")]
    [InlineData(250, "🎬 99")]
    public void FilmTabLabel_ShowsBadgeOnlyWhenClipsExist(int clips, string expected)
    {
        Assert.Equal(expected, SquadPanelDeckMath.FormatFilmTabLabel(clips));
    }

    [Fact]
    public void RecentClips_KeepsNewest4_NewestFirst()
    {
        var ring = new DeckRecentClips(4);
        for (int i = 1; i <= 6; i++) ring.Add($"clip {i}");
        ring.Add("   ");
        Assert.Equal(4, ring.Count);
        Assert.Equal(new[] { "clip 6", "clip 5", "clip 4", "clip 3" }, ring.Items);
        ring.Clear();
        Assert.Equal(0, ring.Count);
    }

    // =====================================================================
    //  Config JSON round-trip
    // =====================================================================

    [Fact]
    public void Config_JsonKeys_AreSnakeCase()
    {
        Assert.Equal("squad_panel_pos_x", Config.SquadPanelPosXJsonKey);
        Assert.Equal("squad_panel_pos_y", Config.SquadPanelPosYJsonKey);
        Assert.Equal("squad_panel_open_on_start", Config.SquadPanelOpenOnStartJsonKey);
    }

    [Fact]
    public void Config_Defaults_NullPosition_OpenOnStartTrue()
    {
        var cfg = new Config();
        Assert.Null(cfg.SquadPanelPosX);
        Assert.Null(cfg.SquadPanelPosY);
        Assert.True(cfg.SquadPanelOpenOnStart);
    }

    [Theory]
    [InlineData(0.0f, 0.0f, true)]
    [InlineData(0.3125f, 0.875f, false)]
    [InlineData(1.0f, 1.0f, true)]
    public void Config_JsonRoundTrip_PositionAndOpenOnStart(float x, float y, bool openOnStart)
    {
        var cfg = new Config { SquadPanelPosX = x, SquadPanelPosY = y, SquadPanelOpenOnStart = openOnStart };
        string json = JsonSerializer.Serialize(cfg);
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            Assert.Equal(x, doc.RootElement.GetProperty("squad_panel_pos_x").GetSingle(), 5);
            Assert.Equal(y, doc.RootElement.GetProperty("squad_panel_pos_y").GetSingle(), 5);
            Assert.Equal(openOnStart, doc.RootElement.GetProperty("squad_panel_open_on_start").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("HasCustomSquadPanelPosition", out _));
        }
        Config? back = JsonSerializer.Deserialize<Config>(json);
        Assert.NotNull(back);
        Assert.Equal(x, back!.SquadPanelPosX!.Value, 5);
        Assert.Equal(y, back.SquadPanelPosY!.Value, 5);
        Assert.Equal(openOnStart, back.SquadPanelOpenOnStart);
    }

    [Fact]
    public void Config_JsonRoundTrip_NullPosition_StaysNull()
    {
        string json = JsonSerializer.Serialize(new Config());
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("squad_panel_pos_x").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("squad_panel_pos_y").ValueKind);
        }
        Config? back = JsonSerializer.Deserialize<Config>(json);
        Assert.Null(back!.SquadPanelPosX);
        Assert.Null(back.SquadPanelPosY);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"squad_panel_open_on_start\":false}")]
    [InlineData("{\"config_version\":4,\"party_size\":4}")]
    public void Config_LegacyFileMissingPositionKeys_DefaultsToHome(string legacyJson)
    {
        Config? cfg = JsonSerializer.Deserialize<Config>(legacyJson);
        Assert.NotNull(cfg);
        Assert.Null(cfg!.SquadPanelPosX);
        Assert.Null(cfg.SquadPanelPosY);
    }

    [Fact]
    public void Config_OutOfRangeJson_IsClampedOnLoad()
    {
        Config? cfg = JsonSerializer.Deserialize<Config>("{\"squad_panel_pos_x\":3.5,\"squad_panel_pos_y\":-2}");
        Assert.Equal(1f, cfg!.SquadPanelPosX);
        Assert.Equal(0f, cfg.SquadPanelPosY);
    }

    [Fact]
    public void Config_NaNNeverReachesJson()
    {
        var cfg = new Config { SquadPanelPosX = float.NaN, SquadPanelPosY = 0.5f };
        string json = JsonSerializer.Serialize(cfg); // would throw on NaN without sanitization
        Config? back = JsonSerializer.Deserialize<Config>(json);
        Assert.Null(back!.SquadPanelPosX);
        Assert.Equal(0.5f, back.SquadPanelPosY);
        Assert.False(back.HasCustomSquadPanelPosition);
    }
}
