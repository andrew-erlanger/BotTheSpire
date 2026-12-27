using System;
using System.Collections.Generic;
using System.Globalization;
using BotTheSpire.Tutor;

namespace BotTheSpire.Ui;

/// <summary>The four browser-style tabs of the in-run Tabbed Control Deck.</summary>
public enum DeckTab
{
    Squad = 0,
    Tutor = 1,
    Film = 2,
    Eyes = 3,
}

/// <summary>Which flavour of the Tabbed Control Deck is on screen this refresh.</summary>
public enum DeckMode
{
    /// <summary>Not in an active run (Main Menu, or Game Over with no AI bots).</summary>
    Hidden = 0,
    /// <summary>At least one AI teammate (host party or client display mode): <c>Squad</c> shows bot rows + directives.</summary>
    Coop = 1,
    /// <summary>1P Solo / Spire Dojo / all-human MP: <c>Squad</c> shows the Solo Dojo summary.</summary>
    Solo = 2,
}

/// <summary>Top-left pixel position of the deck.</summary>
public readonly struct DeckPoint
{
    public DeckPoint(float x, float y)
    {
        X = x;
        Y = y;
    }

    public float X { get; }
    public float Y { get; }
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit) math for the unified in-run Tabbed Control Deck owned by
/// <c>AiLobbyOverlay</c>: click-vs-drag deadzone, strict viewport clamping, normalized
/// <c>[0..1]</c> ↔ pixel anchors persisted in <c>Config.SquadPanelPosX/Y</c>, visibility / mode
/// resolution, and Film Room clip-line formatting. Kept Godot-free so Tier 1 xUnit covers it.
/// </summary>
public static class SquadPanelDeckMath
{
    /// <summary>Pointer travel below this (px) is a click on empty titlebar; at or above it, a window drag.</summary>
    public const float DragThresholdPx = 6f;

    /// <summary>
    /// Higher drag deadzone (px) on interactive tab / action buttons inside the titlebar so
    /// ordinary clicks with slight pointer drift never accidentally drag the deck into <c>NTopBar</c> (<c>#104</c>).
    /// </summary>
    public const float ButtonDragThresholdPx = 16f;

    /// <summary>Default minimum bottom-Y clearance (px) for STS2's top HUD bar (<c>NTopBar</c>).</summary>
    public const float DefaultTopBarBottomY = TutorSemanticsPolicy.DefaultTopBarBottomY;

    /// <summary>Reference (1×) height of the single browser-style titlebar ribbon.</summary>
    public const float TitlebarHeightPx = 32f;

    /// <summary>Reference (1×) fixed deck width; collapsed ribbon and expanded window share it.</summary>
    public const float DeckWidthPx = 388f;

    /// <summary>Minimum gap kept between the deck and every viewport edge.</summary>
    public const float EdgeMarginPx = 4f;

    // =====================================================================
    //  Click vs drag
    // =====================================================================

    /// <summary>
    /// <c>true</c> once the pointer has travelled at least <paramref name="thresholdPx"/> from where the
    /// press began (Euclidean). Non-finite input never counts as a drag.
    /// </summary>
    public static bool IsDrag(float startX, float startY, float curX, float curY, float thresholdPx = DragThresholdPx)
    {
        float dx = curX - startX;
        float dy = curY - startY;
        if (!float.IsFinite(dx) || !float.IsFinite(dy)) return false;
        float t = float.IsFinite(thresholdPx) && thresholdPx > 0f ? thresholdPx : DragThresholdPx;
        return dx * dx + dy * dy >= t * t;
    }

    // =====================================================================
    //  Viewport clamping
    // =====================================================================

    /// <summary>
    /// Clamps a <paramref name="w"/>×<paramref name="h"/> window so it lies fully inside the viewport with
    /// <paramref name="margin"/> px on every side and strictly below <paramref name="topBarBottomY"/>.
    /// Delegates to Lean-verified <see cref="TutorSemanticsPolicy.ClampControlDeckPos"/> (<c>#104</c>).
    /// </summary>
    public static DeckPoint Clamp(
        float x,
        float y,
        float w,
        float h,
        float vpW,
        float vpH,
        float margin = EdgeMarginPx,
        float topBarBottomY = 0f)
    {
        float m = SafeMargin(margin);
        float ww = SafePos(w);
        float hh = SafePos(h);
        float vw = SafeViewport(vpW, 1920f);
        float vh = SafeViewport(vpH, 1080f);
        float tb = SafePos(topBarBottomY);
        float maxX = MathF.Max(m, vw - ww - m);
        float cx = float.IsFinite(x) ? x : maxX;
        float cy = float.IsFinite(y) ? y : tb + m;

        (int clampedX, int clampedY) = TutorSemanticsPolicy.ClampControlDeckPos(
            viewportW: (int)MathF.Floor(vw),
            viewportH: (int)MathF.Floor(vh),
            topBarBottomY: (int)MathF.Ceiling(tb),
            margin: (int)MathF.Ceiling(m),
            deckW: (int)MathF.Ceiling(ww),
            deckH: (int)MathF.Ceiling(hh),
            reqX: (int)MathF.Round(cx),
            reqY: (int)MathF.Round(cy));

        // Preserve fractional interior coordinates when they already sit strictly inside the safe box.
        float minY = tb + m;
        float maxY = MathF.Max(minY, vh - hh - m);
        float finalX = (cx >= m && cx <= maxX) ? cx : clampedX;
        float finalY = (cy >= minY && cy <= maxY) ? cy : clampedY;
        return new DeckPoint(finalX, finalY);
    }

    // =====================================================================
    //  Normalized anchor  <->  pixels
    // =====================================================================

    /// <summary>
    /// Converts a top-left pixel position into a normalized anchor over the window's free travel range:
    /// <c>0</c> = flush with the left / top safe margin (<paramref name="topBarBottomY"/> + <paramref name="margin"/>),
    /// <c>1</c> = flush with the right / bottom margin.
    /// Normalize against the collapsed ribbon size (<paramref name="h"/> = titlebar height) so expanding /
    /// collapsing never moves the stored anchor.
    /// </summary>
    public static (float NX, float NY) ToNormalized(
        float x,
        float y,
        float w,
        float h,
        float vpW,
        float vpH,
        float margin = EdgeMarginPx,
        float topBarBottomY = 0f)
    {
        float m = SafeMargin(margin);
        float minY = SafePos(topBarBottomY) + m;
        float rangeX = SafeViewport(vpW, 1920f) - SafePos(w) - 2f * m;
        float rangeY = SafeViewport(vpH, 1080f) - SafePos(h) - minY - m;
        float nx = rangeX > 0.5f && float.IsFinite(x) ? (x - m) / rangeX : 0f;
        float ny = rangeY > 0.5f && float.IsFinite(y) ? (y - minY) / rangeY : 0f;
        return (Math.Clamp(nx, 0f, 1f), Math.Clamp(ny, 0f, 1f));
    }

    /// <summary>Inverse of <see cref="ToNormalized"/> for the current viewport / window size.</summary>
    public static DeckPoint FromNormalized(
        float nx,
        float ny,
        float w,
        float h,
        float vpW,
        float vpH,
        float margin = EdgeMarginPx,
        float topBarBottomY = 0f)
    {
        float m = SafeMargin(margin);
        float minY = SafePos(topBarBottomY) + m;
        float rangeX = MathF.Max(0f, SafeViewport(vpW, 1920f) - SafePos(w) - 2f * m);
        float rangeY = MathF.Max(0f, SafeViewport(vpH, 1080f) - SafePos(h) - minY - m);
        float cx = Math.Clamp(float.IsFinite(nx) ? nx : 1f, 0f, 1f);
        float cy = Math.Clamp(float.IsFinite(ny) ? ny : 0f, 0f, 1f);
        return new DeckPoint(m + cx * rangeX, minY + cy * rangeY);
    }

    /// <summary>
    /// Final on-screen position for this frame. <c>null</c> anchors (the default, or after
    /// <c>Reset Panel Position</c>) use the caller's top-right home anchor; otherwise the stored
    /// normalized ribbon anchor is mapped back to pixels. Either way the full current window
    /// (<paramref name="fullH"/>, i.e. expanded body included) is strictly clamped below
    /// <paramref name="topBarBottomY"/> and inside the viewport (<c>#104</c>).
    /// </summary>
    public static DeckPoint ResolvePosition(
        float? nx,
        float? ny,
        float homeX,
        float homeY,
        float w,
        float ribbonH,
        float fullH,
        float vpW,
        float vpH,
        float margin = EdgeMarginPx,
        float topBarBottomY = 0f)
    {
        float? sx = SanitizeNormalized(nx);
        float? sy = SanitizeNormalized(ny);
        float x;
        float y;
        if (sx.HasValue && sy.HasValue)
        {
            DeckPoint p = FromNormalized(sx.Value, sy.Value, w, ribbonH, vpW, vpH, margin, topBarBottomY);
            x = p.X;
            y = p.Y;
        }
        else
        {
            x = homeX;
            y = homeY;
        }
        return Clamp(x, y, w, MathF.Max(SafePos(ribbonH), SafePos(fullH)), vpW, vpH, margin, topBarBottomY);
    }

    /// <summary><c>null</c> for missing / NaN / ±∞, else clamped to <c>[0, 1]</c> (keeps config JSON serializable).</summary>
    public static float? SanitizeNormalized(float? v)
    {
        if (!v.HasValue || !float.IsFinite(v.Value)) return null;
        return Math.Clamp(v.Value, 0f, 1f);
    }

    // =====================================================================
    //  Visibility / mode / default tab
    // =====================================================================

    /// <summary>
    /// One deck for every active run: Co-op whenever AI teammates are seated; otherwise 1P Solo / Dojo
    /// unconditionally during any active run (even when Live Tutor and 👁 Shinigami Eyes are OFF),
    /// delegating to <see cref="TutorBarVisibility.ShouldShowSoloTutorPill"/> so players can never lose
    /// access to the Tutor toggle, Options, or Bug Report button. Main Menu / Game Over stays hidden.
    /// </summary>
    public static DeckMode ResolveMode(
        bool inRun,
        int squadBotCount,
        bool tutorEffectivelyEnabled,
        bool tutorWasActiveThisRun,
        bool shinigamiOn)
    {
        if (!inRun) return DeckMode.Hidden;
        if (squadBotCount > 0) return DeckMode.Coop;
        _ = shinigamiOn;
        return TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true,
            statusPillVisible: false,
            tutorEffectivelyEnabled: tutorEffectivelyEnabled,
            tutorWasActiveThisRun: tutorWasActiveThisRun)
            ? DeckMode.Solo
            : DeckMode.Hidden;
    }

    /// <summary>
    /// Whether the deck should auto-expand when a new run first starts. Pure vanilla 1P Solo runs
    /// (Tutor OFF, never active this run, Eyes OFF) start collapsed to the slim single-row ribbon so
    /// Tutor, Options, and Bug Report stay reachable without covering the screen.
    /// </summary>
    public static bool ShouldAutoExpandOnRunStart(
        bool openOnStart,
        DeckMode mode,
        bool tutorEffectivelyEnabled,
        bool tutorWasActiveThisRun,
        bool shinigamiOn)
    {
        if (!openOnStart || mode == DeckMode.Hidden) return false;
        if (mode == DeckMode.Coop) return true;
        return tutorEffectivelyEnabled || tutorWasActiveThisRun || shinigamiOn;
    }

    /// <summary><c>Squad</c> in Co-op, <c>Tutor</c> in 1P Solo / Spire Dojo.</summary>
    public static DeckTab DefaultTab(bool isSolo) => isSolo ? DeckTab.Tutor : DeckTab.Squad;

    // =====================================================================
    //  Film Room clip lines
    // =====================================================================

    /// <summary>Compact recent-clip line, e.g. <c>F12 · Combat · F9 Clip #1 (64%)</c> (win % omitted when unknown).</summary>
    public static string FormatClipLine(int floor, string? room, int clipNumber, float pwinPct)
    {
        var inv = CultureInfo.InvariantCulture;
        string r = string.IsNullOrWhiteSpace(room) ? "Run" : room!.Trim();
        string line = $"F{Math.Max(1, floor).ToString(inv)} · {r} · F9 Clip #{Math.Max(1, clipNumber).ToString(inv)}";
        if (float.IsFinite(pwinPct) && pwinPct >= 0f)
        {
            line += $" ({Math.Clamp(pwinPct, 0f, 100f).ToString("0", inv)}%)";
        }
        return line;
    }

    /// <summary>Titlebar label for the 🎬 tab: tiny clip-count badge once at least one clip exists.</summary>
    public static string FormatFilmTabLabel(int clipCount) =>
        clipCount > 0 ? $"🎬 {Math.Min(clipCount, 99).ToString(CultureInfo.InvariantCulture)}" : "🎬";

    // =====================================================================
    //  Tutor tab (progressive disclosure)
    // =====================================================================

    /// <summary>Muted helper line shown under <c>🎓 Tutor: OFF</c> (the only other thing on the tab while OFF).</summary>
    public const string TutorOffHelperText = "Enable Tutor for Live move hints or Golf move grading.";

    /// <summary>
    /// Which Tutor-tab controls are on screen and on which row (<c>0</c> = hidden).
    /// <code>
    /// OFF:  Row 1 [🎓 Tutor: OFF]
    ///             muted helper line
    /// ON:   Row 1 [🎓 Tutor: ON]  [↩ Mulligan: ON/OFF]
    ///       Row 2 ┃[⚡ Live][⛳ Golf]┃  Acc: 87.5%
    ///       Row 3 [% Boxes: ON/OFF]  [💡 Explain (H)]
    /// </code>
    /// </summary>
    public static TutorTabLayout ResolveTutorTabLayout(bool tutorOn, bool isGolf)
    {
        if (!tutorOn)
        {
            return new TutorTabLayout(
                toggleRow: 1, mulliganRow: 0, modeRow: 0, accRow: 0, boxesRow: 0, hintRow: 0,
                showOffHelper: true, liveSegmentActive: !isGolf, golfSegmentActive: isGolf,
                mulliganDimmed: true, boxesDimmed: true);
        }
        return new TutorTabLayout(
            toggleRow: 1, mulliganRow: 1, modeRow: 2, accRow: 2, boxesRow: 3, hintRow: 3,
            showOffHelper: false, liveSegmentActive: !isGolf, golfSegmentActive: isGolf,
            // Mulligan only bites in ⛳ Golf; % Boxes only render pre-move in ⚡ Live (Golf is blind).
            mulliganDimmed: !isGolf, boxesDimmed: isGolf);
    }

    /// <summary>Compact Run Accuracy label beside <c>⛳ Golf</c>: <c>Acc: 87.5%</c>, or <c>Acc: —</c> before the first graded move.</summary>
    public static string FormatTutorAccLabel(int totalGraded, float accuracyPct)
    {
        if (totalGraded <= 0 || !float.IsFinite(accuracyPct)) return "Acc: —";
        float pct = Math.Clamp(accuracyPct, 0f, 100f);
        return "Acc: " + pct.ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>Accent for the Run Accuracy label: muted before any graded move, else gold ≥ 90 · teal ≥ 75 · amber below.</summary>
    public static TutorAccTone ResolveTutorAccTone(int totalGraded, float accuracyPct)
    {
        if (totalGraded <= 0 || !float.IsFinite(accuracyPct)) return TutorAccTone.Muted;
        if (accuracyPct >= 90f) return TutorAccTone.Gold;
        if (accuracyPct >= 75f) return TutorAccTone.Teal;
        return TutorAccTone.Amber;
    }

    private static float SafeMargin(float m) => float.IsFinite(m) && m >= 0f ? m : EdgeMarginPx;
    private static float SafePos(float v) => float.IsFinite(v) && v > 0f ? v : 0f;
    private static float SafeViewport(float v, float fallback) => float.IsFinite(v) && v >= 64f ? v : fallback;
}

/// <summary>Accent colour bucket for the Tutor tab's <c>Acc: 87.5%</c> label.</summary>
public enum TutorAccTone
{
    Muted = 0,
    Gold = 1,
    Teal = 2,
    Amber = 3,
}

/// <summary>Row placement (1-based, <c>0</c> = hidden) and emphasis for every Tutor-tab control.</summary>
public readonly struct TutorTabLayout
{
    public TutorTabLayout(
        int toggleRow,
        int mulliganRow,
        int modeRow,
        int accRow,
        int boxesRow,
        int hintRow,
        bool showOffHelper,
        bool liveSegmentActive,
        bool golfSegmentActive,
        bool mulliganDimmed,
        bool boxesDimmed)
    {
        ToggleRow = toggleRow;
        MulliganRow = mulliganRow;
        ModeRow = modeRow;
        AccRow = accRow;
        BoxesRow = boxesRow;
        HintRow = hintRow;
        ShowOffHelper = showOffHelper;
        LiveSegmentActive = liveSegmentActive;
        GolfSegmentActive = golfSegmentActive;
        MulliganDimmed = mulliganDimmed;
        BoxesDimmed = boxesDimmed;
    }

    public int ToggleRow { get; }
    public int MulliganRow { get; }
    /// <summary>The 2-segment <c>[⚡ Live][⛳ Golf]</c> control (both segments always visible together).</summary>
    public int ModeRow { get; }
    public int AccRow { get; }
    public int BoxesRow { get; }
    public int HintRow { get; }
    public bool ShowOffHelper { get; }
    public bool LiveSegmentActive { get; }
    public bool GolfSegmentActive { get; }
    public bool MulliganDimmed { get; }
    public bool BoxesDimmed { get; }

    public bool ShowToggle => ToggleRow > 0;
    public bool ShowMulligan => MulliganRow > 0;
    public bool ShowModeSegment => ModeRow > 0;
    public bool ShowAcc => AccRow > 0;
    public bool ShowBoxes => BoxesRow > 0;
    public bool ShowHint => HintRow > 0;
}

/// <summary>
/// Pure tab / collapse state machine for the Tabbed Control Deck. The <c>[–]</c> / <c>[+]</c> button is the
/// only way to collapse (re-clicking the active tab never collapses, so a misclick can't hide the panel);
/// clicking any tab while collapsed expands straight to that tab.
/// </summary>
public sealed class DeckTabState
{
    public DeckTabState(bool expanded = true, DeckTab active = DeckTab.Squad)
    {
        Expanded = expanded;
        Active = active;
    }

    public DeckTab Active { get; private set; }
    public bool Expanded { get; private set; }

    /// <summary>A tab click (already filtered through the drag deadzone). Returns <c>true</c> if state changed.</summary>
    public bool ClickTab(DeckTab tab)
    {
        bool changed = !Expanded || Active != tab;
        Active = tab;
        Expanded = true;
        return changed;
    }

    /// <summary>The <c>[–]</c> / <c>[+]</c> button.</summary>
    public void ToggleCollapsed() => Expanded = !Expanded;

    public void SetExpanded(bool expanded) => Expanded = expanded;

    public void Select(DeckTab tab) => Active = tab;

    /// <summary>Once-per-run startup state (from <c>SquadCrestAutoOpen</c> + <c>Config.SquadPanelOpenOnStart</c>).</summary>
    public void ApplyRunStart(bool expanded, bool isSolo)
    {
        Active = SquadPanelDeckMath.DefaultTab(isSolo);
        Expanded = expanded;
    }

    /// <summary>
    /// Shinigami Eyes toggled (F7 / F5 / BotHub / tab button): turning it ON while the deck is expanded
    /// jumps to the 👁 tab; while collapsed it only lights the tab dot (no surprise pop-open).
    /// Returns <c>true</c> if the active tab changed.
    /// </summary>
    public bool OnEyesModeChanged(bool eyesOn)
    {
        if (!eyesOn || !Expanded || Active == DeckTab.Eyes) return false;
        Active = DeckTab.Eyes;
        return true;
    }
}

/// <summary>Fixed-capacity newest-first list of recent Film Room clip lines (zero Godot).</summary>
public sealed class DeckRecentClips
{
    private readonly List<string> _items;
    private readonly int _capacity;

    public DeckRecentClips(int capacity = 4)
    {
        _capacity = Math.Max(1, capacity);
        _items = new List<string>(_capacity);
    }

    public int Capacity => _capacity;
    public int Count => _items.Count;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<string> Items => _items;

    public void Add(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        _items.Insert(0, line);
        if (_items.Count > _capacity) _items.RemoveAt(_items.Count - 1);
    }

    public void Clear() => _items.Clear();
}
