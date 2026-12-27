using System;

namespace BotTheSpire.Ui;

/// <summary>Tabs hosted inside <see cref="SquadSuperlativesOverlay"/>.</summary>
public enum RecapOverlayTab
{
    Superlatives = 0,
    FilmRoom = 1,
}

/// <summary>Pure-C# rectangle used for overlap-free HUD placement math (zero Godot dependency).</summary>
public readonly struct UiRectBounds : IEquatable<UiRectBounds>
{
    public UiRectBounds(float x, float y, float width, float height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public float X { get; }
    public float Y { get; }
    public float Width { get; }
    public float Height { get; }
    public float Right => X + Width;
    public float Bottom => Y + Height;

    public float OverlapArea(UiRectBounds other)
    {
        float ox = Math.Max(0f, Math.Min(Right, other.Right) - Math.Max(X, other.X));
        float oy = Math.Max(0f, Math.Min(Bottom, other.Bottom) - Math.Max(Y, other.Y));
        return ox * oy;
    }

    public bool Equals(UiRectBounds other) =>
        MathF.Abs(X - other.X) < 0.5f
        && MathF.Abs(Y - other.Y) < 0.5f
        && MathF.Abs(Width - other.Width) < 0.5f
        && MathF.Abs(Height - other.Height) < 0.5f;

    public override bool Equals(object? obj) => obj is UiRectBounds o && Equals(o);
    public override int GetHashCode() => HashCode.Combine(
        (int)MathF.Round(X),
        (int)MathF.Round(Y),
        (int)MathF.Round(Width),
        (int)MathF.Round(Height));
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) state &amp; layout helper for the post-run
/// End-Game Recap / Film Room persistent reopen button and tab switcher (<see cref="SquadSuperlativesOverlay"/>).
///
/// <para>Root causes it fixes:
/// <list type="number">
///   <item>Previously, <c>SquadSuperlativesOverlay.Show(summary)</c> (used in Hybrid Multiplayer and
///   Solo+Bots) never enabled the reopen button, so dismissing hid the Recap permanently.</item>
///   <item>Switching/opening into Film Room while a Superlatives summary existed on Game Over
///   could hide the shared top tab switcher, leaving no way back to <c>🏆 Superlatives</c>.</item>
///   <item>On Defeat <c>NGameOverScreen</c>, modal bottom reserve could collapse to 24px or sit
///   lower than live <c>Continue</c>/<c>Main Menu</c> buttons, causing negative bottom clearance.</item>
///   <item>The top-right reopen button could collide with the open Control Deck tab ribbon.</item>
/// </list></para>
/// </summary>
public sealed class EndGameRecapReopenHelper
{
    public const float MinBottomClearanceFloorPx = 112f;
    public const float MinGameOverButtonGapPx = 20f;
    public const float ModalTopSafePx = 18f;

    public bool ReopenEnabled { get; private set; }
    public bool HasRecapPayload { get; private set; }
    public bool HasCoopSummary { get; private set; }
    public bool HasSuperlativesAwards { get; private set; }
    public bool IsModalShowing { get; private set; }
    public bool IsManualPreview { get; private set; }
    public RecapOverlayTab ActiveTab { get; private set; } = RecapOverlayTab.Superlatives;

    public bool ShouldShowReopenButton =>
        ReopenEnabled && HasRecapPayload && !IsModalShowing;

    public string ReopenButtonLabel =>
        GetReopenButtonLabel(HasCoopSummary);

    public static string GetReopenButtonLabel(bool hasCoopSummary) =>
        hasCoopSummary ? "🏆 Reopen Recap / Film Room" : "🎬 Film Room & Fumble Cards";

    /// <summary>
    /// Shared tab-bar visibility rule: keep <c>🏆 Superlatives │ 🎬 Film Room &amp; Fumble Cards</c>
    /// persistently visible on BOTH tabs whenever a Co-op Superlatives summary is available
    /// (including when Film Room is triggered on <c>NGameOverScreen</c>). Hide only when there is
    /// no Co-op Superlatives summary (pure 1P Solo) or during an out-of-GameOver manual demo preview.
    /// </summary>
    public static bool ShouldShowSuperlativesTab(
        bool hasCoopSuperlativesSummary,
        bool isManualPreview,
        bool inGameOver) =>
        hasCoopSuperlativesSummary && (!isManualPreview || inGameOver);

    public bool ShouldShowTabBar(bool inGameOver) =>
        ShouldShowSuperlativesTab(HasSuperlativesAwards, IsManualPreview, inGameOver);

    public void SetHasSuperlativesAwards(bool hasAwards)
    {
        HasSuperlativesAwards = hasAwards;
        if (!hasAwards)
        {
            ActiveTab = RecapOverlayTab.FilmRoom;
        }
    }

    /// <summary>
    /// Switches between <see cref="RecapOverlayTab.Superlatives"/> and <see cref="RecapOverlayTab.FilmRoom"/>.
    /// Blocks switching onto Superlatives only when no Superlatives summary tab should be visible.
    /// </summary>
    public bool SwitchTab(RecapOverlayTab tab, bool inGameOver)
    {
        if (tab == RecapOverlayTab.Superlatives && !ShouldShowTabBar(inGameOver))
        {
            ActiveTab = RecapOverlayTab.FilmRoom;
            return false;
        }
        ActiveTab = tab;
        return true;
    }

    public void OnResetForNewRun()
    {
        ReopenEnabled = false;
        HasRecapPayload = false;
        HasCoopSummary = false;
        HasSuperlativesAwards = false;
        IsModalShowing = false;
        IsManualPreview = false;
        ActiveTab = RecapOverlayTab.Superlatives;
    }

    public void OnShowSuperlatives()
    {
        ReopenEnabled = true;
        HasRecapPayload = true;
        HasCoopSummary = true;
        HasSuperlativesAwards = true;
        IsModalShowing = true;
        IsManualPreview = false;
        ActiveTab = RecapOverlayTab.Superlatives;
    }

    public void OnShowSoloFilmRoomButton()
    {
        ReopenEnabled = true;
        HasRecapPayload = true;
        HasCoopSummary = false;
        HasSuperlativesAwards = false;
        IsModalShowing = false;
        IsManualPreview = false;
        ActiveTab = RecapOverlayTab.FilmRoom;
    }

    public void OnShowFilmRoom(bool isManualPreview)
    {
        IsModalShowing = true;
        IsManualPreview = isManualPreview;
        ActiveTab = RecapOverlayTab.FilmRoom;
        if (!isManualPreview)
        {
            ReopenEnabled = true;
            HasRecapPayload = true;
        }
    }

    /// <summary>
    /// Closing the modal via <c>✕ Dismiss</c> or <c>Escape</c> hides the card while preserving
    /// <see cref="ReopenEnabled"/> so players can reopen the Recap / Film Room while on Game Over.
    /// </summary>
    public bool OnDismiss(bool inGameOver)
    {
        bool wasManual = IsManualPreview;
        IsModalShowing = false;
        IsManualPreview = false;
        if (wasManual && !inGameOver && !HasRecapPayload)
        {
            ReopenEnabled = false;
        }
        return ShouldShowReopenButton;
    }

    /// <summary>
    /// Advances lifecycle visibility on each tick. Clears and hides both modal and reopen button
    /// only after leaving Game Over (Main Menu or no active run + no Game Over screen).
    /// </summary>
    /// <returns><c>true</c> if the overlay should force-close and hide the reopen button.</returns>
    public bool ShouldAutoClearOnTick(bool inGameOver, bool runInProgress, bool onMainMenu)
    {
        if (IsManualPreview) return false;
        if (onMainMenu || (!runInProgress && !inGameOver))
        {
            OnResetForNewRun();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Computes the reserved vertical height at the bottom of the viewport so the modal never
    /// touches or overlaps <c>NGameOverScreen</c>'s <c>Continue</c> / <c>Main Menu</c> controls.
    /// Uses the stricter of the hard floor (<c>max(112px, 112px * uiScale)</c>) and the live
    /// measured button top edge plus at least <c>minButtonGapPx</c> (&gt;= 16px).
    /// </summary>
    public static float ComputeBottomReserve(
        float viewportH,
        float uiScale,
        float? gameOverButtonsTopY = null,
        float minButtonGapPx = MinGameOverButtonGapPx)
    {
        float vh = float.IsFinite(viewportH) && viewportH > 240f ? viewportH : 1080f;
        float s = float.IsFinite(uiScale) && uiScale > 0f ? uiScale : 1.0f;
        float gap = float.IsFinite(minButtonGapPx) && minButtonGapPx >= 16f ? minButtonGapPx : MinGameOverButtonGapPx;
        float floorReserve = MathF.Ceiling(Math.Max(MinBottomClearanceFloorPx, MinBottomClearanceFloorPx * s));

        float liveReserve = 0f;
        if (gameOverButtonsTopY.HasValue
            && float.IsFinite(gameOverButtonsTopY.Value)
            && gameOverButtonsTopY.Value > 0f
            && gameOverButtonsTopY.Value < vh)
        {
            liveReserve = MathF.Ceiling((vh - gameOverButtonsTopY.Value) + gap);
        }

        // Ignore bogus frame-1 layout rects where a button reports near y=0 before positioning finishes.
        float maxSaneReserve = vh * 0.45f;
        float reserve = Math.Max(floorReserve, liveReserve);
        if (liveReserve > maxSaneReserve && floorReserve <= maxSaneReserve)
        {
            reserve = floorReserve;
        }
        return Math.Min(reserve, maxSaneReserve);
    }

    /// <summary>
    /// Computes the modal's top-left viewport position leaving guaranteed bottom clearance so STS2's
    /// <c>NGameOverScreen</c> <c>Main Menu</c> / <c>Continue</c> button stays unobstructed &amp; clickable.
    /// </summary>
    public static (float X, float Y) ComputeModalPosition(
        float viewportW,
        float viewportH,
        float cardW,
        float cardH,
        float uiScale,
        float? gameOverButtonsTopY = null)
    {
        float vw = float.IsFinite(viewportW) && viewportW > 320f ? viewportW : 1920f;
        float vh = float.IsFinite(viewportH) && viewportH > 240f ? viewportH : 1080f;
        float s = float.IsFinite(uiScale) && uiScale > 0f ? uiScale : 1.0f;
        float safeCardW = float.IsFinite(cardW) && cardW > 0f ? cardW : 808f;
        float safeCardH = float.IsFinite(cardH) && cardH > 0f ? cardH : 470f;
        float bottomReserve = ComputeBottomReserve(vh, s, gameOverButtonsTopY);

        float topSafe = 14f;
        float maxBottomY = vh - bottomReserve;
        float x = (vw - safeCardW) * 0.5f;
        float y = (maxBottomY - safeCardH) * 0.48f;
        x = Math.Clamp(x, 16f, Math.Max(16f, vw - safeCardW - 16f));
        float maxY = Math.Max(topSafe, maxBottomY - safeCardH);
        y = Math.Clamp(y, topSafe, maxY);
        return (x, y);
    }

    /// <summary>
    /// Computes the top-right safe-zone position for the persistent reopen button so it never
    /// overlaps the open Control Deck tab ribbon or <c>NGameOverScreen</c>'s bottom bar buttons.
    /// </summary>
    public static (float X, float Y) ComputeReopenButtonPosition(
        float viewportW,
        float viewportH,
        float btnW,
        float btnH,
        float safeTopY,
        float uiScale,
        UiRectBounds? deckRect = null,
        float? gameOverButtonsTopY = null)
    {
        float vw = float.IsFinite(viewportW) && viewportW > 320f ? viewportW : 1920f;
        float vh = float.IsFinite(viewportH) && viewportH > 240f ? viewportH : 1080f;
        float s = float.IsFinite(uiScale) && uiScale > 0f ? uiScale : 1.0f;
        float safeBtnW = float.IsFinite(btnW) && btnW > 0f ? btnW : 248f;
        float safeBtnH = float.IsFinite(btnH) && btnH > 0f ? btnH : 38f;
        float gap = MathF.Ceiling(10f * Math.Min(s, 1.35f));

        float maxY = Math.Max(16f, vh - safeBtnH - ComputeBottomReserve(vh, s, gameOverButtonsTopY));
        float x = Math.Clamp(vw - safeBtnW - 24f * s, 16f, Math.Max(16f, vw - safeBtnW - 16f));
        float y = Math.Clamp(safeTopY + gap, 16f, maxY);

        if (deckRect.HasValue && deckRect.Value.Width > 1f && deckRect.Value.Height > 1f)
        {
            UiRectBounds deck = deckRect.Value;
            UiRectBounds paddedDeck = new UiRectBounds(deck.X - gap, deck.Y - gap, deck.Width + gap * 2f, deck.Height + gap * 2f);
            UiRectBounds candidate = new UiRectBounds(x, y, safeBtnW, safeBtnH);
            if (candidate.OverlapArea(paddedDeck) > 0f)
            {
                float belowY = deck.Bottom + gap;
                if (belowY <= maxY)
                {
                    // Place cleanly beneath the Control Deck, flush-right aligned with the Deck edge.
                    x = Math.Clamp(deck.Right - safeBtnW, 16f, Math.Max(16f, vw - safeBtnW - 16f));
                    y = belowY;
                }
                else
                {
                    // Expanded Deck reaches near the bottom bar: park cleanly to the left of the Deck.
                    float leftX = deck.X - safeBtnW - gap;
                    if (leftX >= 16f)
                    {
                        x = leftX;
                        y = Math.Clamp(safeTopY + gap, 16f, maxY);
                    }
                    else
                    {
                        y = Math.Clamp(belowY, 16f, maxY);
                    }
                }
            }
        }

        return (x, y);
    }
}
