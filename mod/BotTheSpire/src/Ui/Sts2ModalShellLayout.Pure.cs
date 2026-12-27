using System;

namespace BotTheSpire.Ui;

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) layout geometry for a modal's native STS2
/// left-side red/black Back button (<c>scenes/ui/back_button.tscn</c>).
/// All texture-layer rects (<see cref="ShadowRect"/>, <see cref="OutlineRect"/>, <see cref="ImageRect"/>)
/// are expressed relative to <see cref="HitRect"/>'s top-left corner; <see cref="IconRect"/> is
/// relative to <see cref="ImageRect"/>'s top-left corner (matching Godot's scene hierarchy).
/// </summary>
public readonly struct Sts2BackButtonLayout
{
    public Sts2BackButtonLayout(
        UiRectBounds hitRect,
        UiRectBounds shadowRect,
        UiRectBounds outlineRect,
        UiRectBounds imageRect,
        UiRectBounds iconRect,
        float viewportScale)
    {
        HitRect = hitRect;
        ShadowRect = shadowRect;
        OutlineRect = outlineRect;
        ImageRect = imageRect;
        IconRect = iconRect;
        ViewportScale = viewportScale;
    }

    public UiRectBounds HitRect { get; }
    public UiRectBounds ShadowRect { get; }
    public UiRectBounds OutlineRect { get; }
    public UiRectBounds ImageRect { get; }
    public UiRectBounds IconRect { get; }
    public float ViewportScale { get; }
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) canonical layout, scrim, layer, animation, and
/// Escape-priority specification shared by <see cref="Sts2ModalShell"/> and offline xUnit tests.
///
/// Anchored directly to vanilla Slay the Spire 2's <c>scenes/ui/back_button.tscn</c> and
/// <c>OverlayBackstop</c> / <c>CharacterUnlockAnimationBackstop</c> conventions at 1920×1080.
/// </summary>
public static class Sts2ModalShellLayout
{
    // ---- Canonical CanvasLayer Stack (strictly ordered; child modals render above parents) ----
    public const int LayerBotHubModal = 114;
    public const int LayerModOptionsModal = 115;
    public const int LayerSuperlativesModal = 115;
    public const int LayerAiAbandonConfirmModal = 116;
    public const int LayerTutorSurfacesModal = 117;
    public const int LayerTutorWhatIfModal = 122;
    public const int LayerBugReportModal = 124;

    // ---- Canonical Vanilla-STS2 Dark Modal Scrim (rgba(4, 6, 12, 0.78)) ----
    public const float ScrimR = 4f / 255f;
    public const float ScrimG = 6f / 255f;
    public const float ScrimB = 12f / 255f;
    public const float ScrimAlpha = 0.78f;

    // ---- Smooth Open Animation Curve ----
    public const ulong FadeInDurationMs = 180UL;
    public const float OpenStartScale = 0.96f;
    public const float OpenStartCardAlpha = 0.08f;

    // ---- Exact Reference Geometry from scenes/ui/back_button.tscn @ 1920×1080 ----
    public const float RefViewportWidth = 1920f;
    public const float RefViewportHeight = 1080f;

    // Visible flush-left hit rect (x = 0..160, y = H - 348 .. H - 244 at 1080p)
    public const float RefBackWidth = 160f;
    public const float RefBackHeight = 104f;
    public const float RefBackBottomOffset = 244f;

    // Native child TextureRect offsets matching back_button.tscn:
    //   BackButton: (-40, -354) to (160, -244)
    //   Image:      (-21, -13)  to (+46, +27) relative to BackButton => (-61, -367) size (267, 150)
    //   Shadow:     (-9, -1)    to (+58, +39) relative to BackButton => (+12, +12) from Image
    //   Outline:    (-24, -16)  to (+49, +30) relative to BackButton => (-3, -3) size (+6, +6) from Image
    //   Icon:       (88, 28)    to (168, 108) relative to Image      => size (80, 80)
    public const float RefImageOffsetXFromHit = -61f;
    public const float RefImageOffsetYFromHit = -19f;
    public const float RefImageWidth = 267f;
    public const float RefImageHeight = 150f;

    public const float RefShadowDeltaX = 12f;
    public const float RefShadowDeltaY = 12f;

    public const float RefOutlinePad = 3f;

    public const float RefIconOffsetXInImage = 88f;
    public const float RefIconOffsetYInImage = 28f;
    public const float RefIconSize = 80f;

    // ---- Layout Clearances ----
    public const float MinBackButtonGapPx = 12f;
    public const float MinViewportEdgeMarginPx = 16f;
    public const float MinGameOverClearanceReservePx = 112f;

    /// <summary>
    /// Computes the viewport-relative scale matching STS2's <c>canvas_items</c> 1920×1080 base.
    /// Deliberately independent of the mod's <c>DefaultBaselineMultiplier</c> (1.40×) so the
    /// native Back button matches vanilla STS2's exact screen proportion at every resolution.
    /// </summary>
    public static float ComputeViewportScale(float viewportH)
    {
        float vh = float.IsFinite(viewportH) && viewportH > 100f ? viewportH : RefViewportHeight;
        return Math.Clamp(vh / RefViewportHeight, 0.62f, 2.25f);
    }

    /// <summary>
    /// Computes the exact flush-left bottom-left native STS2 Back button rect and child texture rects
    /// across any resolution (1280×720, 1280×800, 1920×1080, 2560×1440, 3840×2160).
    /// </summary>
    public static Sts2BackButtonLayout ComputeBackButtonLayout(float viewportW, float viewportH)
    {
        float vw = float.IsFinite(viewportW) && viewportW > 100f ? viewportW : RefViewportWidth;
        float vh = float.IsFinite(viewportH) && viewportH > 100f ? viewportH : RefViewportHeight;
        float vs = ComputeViewportScale(vh);

        float w = MathF.Round(RefBackWidth * vs);
        float h = MathF.Round(RefBackHeight * vs);
        float bottomOff = MathF.Round(RefBackBottomOffset * vs);

        // Clamp strictly inside viewport height and safely above Game Over buttons
        float maxBottom = Math.Max(MinViewportEdgeMarginPx + h, vh - MinViewportEdgeMarginPx);
        float rawY = vh - bottomOff - h;
        float y = Math.Clamp(MathF.Round(rawY), MinViewportEdgeMarginPx, maxBottom - h);

        float maxHitW = Math.Max(64f, vw * 0.25f);
        w = Math.Min(w, maxHitW);

        var hit = new UiRectBounds(0f, y, w, h);

        float imgX = MathF.Round(RefImageOffsetXFromHit * vs);
        float imgY = MathF.Round(RefImageOffsetYFromHit * vs);
        float imgW = MathF.Round(RefImageWidth * vs);
        float imgH = MathF.Round(RefImageHeight * vs);
        var image = new UiRectBounds(imgX, imgY, imgW, imgH);

        var shadow = new UiRectBounds(
            imgX + MathF.Round(RefShadowDeltaX * vs),
            imgY + MathF.Round(RefShadowDeltaY * vs),
            imgW,
            imgH);

        float oPad = MathF.Round(RefOutlinePad * vs);
        var outline = new UiRectBounds(
            imgX - oPad,
            imgY - oPad,
            imgW + oPad * 2f,
            imgH + oPad * 2f);

        float iconSz = MathF.Round(RefIconSize * vs);
        var icon = new UiRectBounds(
            MathF.Round(RefIconOffsetXInImage * vs),
            MathF.Round(RefIconOffsetYInImage * vs),
            iconSz,
            iconSz);

        return new Sts2BackButtonLayout(hit, shadow, outline, image, icon, vs);
    }

    /// <summary>
    /// Computes a centered modal card rect guaranteed to stay inside viewport margins, strictly clear
    /// of any active <c>NGameOverScreen</c> buttons, and shifted gently right if needed to avoid
    /// colliding with the bottom-left native STS2 Back button.
    /// </summary>
    public static UiRectBounds ComputeCenteredModalRect(
        float viewportW,
        float viewportH,
        float cardW,
        float cardH,
        float verticalBias = 0.48f,
        float marginX = MinViewportEdgeMarginPx,
        float marginTop = MinViewportEdgeMarginPx,
        float marginBottom = MinViewportEdgeMarginPx,
        bool avoidBackButton = true,
        float? gameOverButtonsTopY = null,
        float minGameOverGapPx = EndGameRecapReopenHelper.MinGameOverButtonGapPx)
    {
        float vw = float.IsFinite(viewportW) && viewportW > 100f ? viewportW : RefViewportWidth;
        float vh = float.IsFinite(viewportH) && viewportH > 100f ? viewportH : RefViewportHeight;
        float mx = Math.Max(0f, marginX);
        float mt = Math.Max(0f, marginTop);
        float mb = Math.Max(0f, marginBottom);

        float cw = Math.Clamp(float.IsFinite(cardW) ? cardW : 600f, 100f, Math.Max(100f, vw - mx * 2f));
        float effectiveMaxBottom = vh - mb;
        if (gameOverButtonsTopY.HasValue
            && float.IsFinite(gameOverButtonsTopY.Value)
            && gameOverButtonsTopY.Value > mt + 120f
            && gameOverButtonsTopY.Value < vh)
        {
            float gap = Math.Max(0f, minGameOverGapPx);
            effectiveMaxBottom = Math.Min(effectiveMaxBottom, gameOverButtonsTopY.Value - gap);
        }

        float availH = Math.Max(120f, effectiveMaxBottom - mt);
        float ch = Math.Clamp(float.IsFinite(cardH) ? cardH : 400f, 100f, availH);

        float bias = float.IsFinite(verticalBias) ? Math.Clamp(verticalBias, 0f, 1f) : 0.48f;
        float maxY = Math.Max(mt, effectiveMaxBottom - ch);
        float y = Math.Clamp(MathF.Round((vh - ch) * bias), mt, maxY);

        float maxX = Math.Max(mx, vw - cw - mx);
        float x = Math.Clamp(MathF.Round((vw - cw) * 0.5f), mx, maxX);

        if (avoidBackButton)
        {
            Sts2BackButtonLayout back = ComputeBackButtonLayout(vw, vh);
            var candidate = new UiRectBounds(x, y, cw, ch);
            if (candidate.OverlapArea(back.HitRect) > 0.1f)
            {
                float clearX = back.HitRect.Right + MinBackButtonGapPx;
                if (clearX <= maxX)
                {
                    x = MathF.Round(clearX);
                }
            }
        }

        return new UiRectBounds(x, y, cw, ch);
    }

    /// <summary>Quadratic ease-out progress in <c>[0, 1]</c> for open transitions.</summary>
    public static float ComputeEaseOut(ulong ageMs, ulong durationMs = FadeInDurationMs)
    {
        if (durationMs == 0UL || ageMs >= durationMs) return 1f;
        float t = Math.Clamp(ageMs / (float)durationMs, 0f, 1f);
        float inv = 1f - t;
        return 1f - inv * inv;
    }

    public static float ComputeScrimAlphaAtAge(
        ulong ageMs,
        float targetAlpha = ScrimAlpha,
        ulong durationMs = FadeInDurationMs)
    {
        float clampedTarget = Math.Clamp(float.IsFinite(targetAlpha) ? targetAlpha : ScrimAlpha, 0f, 1f);
        return clampedTarget * ComputeEaseOut(ageMs, durationMs);
    }

    public static float ComputeCardAlphaAtAge(ulong ageMs, ulong durationMs = FadeInDurationMs)
    {
        float ease = ComputeEaseOut(ageMs, durationMs);
        return Math.Clamp(OpenStartCardAlpha + (1f - OpenStartCardAlpha) * ease, OpenStartCardAlpha, 1f);
    }

    public static float ComputeCardScaleAtAge(
        ulong ageMs,
        float startScale = OpenStartScale,
        ulong durationMs = FadeInDurationMs)
    {
        float s0 = Math.Clamp(float.IsFinite(startScale) ? startScale : OpenStartScale, 0.8f, 1f);
        return s0 + (1f - s0) * ComputeEaseOut(ageMs, durationMs);
    }

    /// <summary>
    /// Child-over-parent Escape routing rule (e.g. <c>TutorSurfacesModal</c> at Layer 117 above
    /// <c>ModOptionsOverlay</c> at Layer 115): parent must ignore Escape whenever a child modal is
    /// visible or already consumed the Escape edge during the same frame.
    /// </summary>
    public static bool ShouldHandleEscape(
        bool childVisible,
        bool childEscConsumedThisFrame,
        bool selfVisible,
        bool escEdge) =>
        escEdge && selfVisible && !childVisible && !childEscConsumedThisFrame;

    // ---- BugReportModal Bounded Geometry Constants ----
    public const float BugReportMinWidth = 500f;
    public const float BugReportMaxWidth = 700f;
    public const float BugReportMaxHeight = 760f;
    public const float BugReportPanelPadH = 26f;
    public const float BugReportPanelPadV = 22f;
    public const float BugReportInnerBoxPadH = 14f;
    public const float BugReportScrollbarReserve = 14f;
    public const float BugReportNoteHeightDefault = 148f;
    public const float BugReportNoteHeightCompact = 112f;

    // ---- Top Banner (Crash Recovery & Safe Mode) Keepout Geometry ----
    public const float TopBannerMinWidth = 520f;
    public const float TopBannerMaxWidth = 740f;
    public const float TopBannerMinTopY = 88f;

    /// <summary>
    /// Computes bounded dimensions and centered placement for <see cref="BugReportModal"/>,
    /// capping height at <see cref="BugReportMaxHeight"/> (and viewport margin on compact displays)
    /// so wrapped labels never trigger unbounded Godot container height growth.
    /// </summary>
    public static BugReportModalLayoutPlan ComputeBugReportModalLayout(
        float viewportW,
        float viewportH,
        float nonScrollHeight,
        float naturalBodyHeight)
    {
        float vw = float.IsFinite(viewportW) && viewportW > 100f ? viewportW : RefViewportWidth;
        float vh = float.IsFinite(viewportH) && viewportH > 100f ? viewportH : RefViewportHeight;

        float cardW = Math.Clamp(vw - 64f, Math.Min(BugReportMinWidth, vw - 32f), BugReportMaxWidth);
        float maxModalH = Math.Min(BugReportMaxHeight, Math.Max(360f, vh - 48f));
        float innerW = Math.Max(280f, cardW - BugReportPanelPadH * 2f);
        float bodyContentW = Math.Max(240f, innerW - BugReportScrollbarReserve);
        float noteH = vh < 820f ? BugReportNoteHeightCompact : BugReportNoteHeightDefault;

        float safeNonScrollH = float.IsFinite(nonScrollHeight) && nonScrollHeight > 0f ? nonScrollHeight : 230f;
        float safeBodyH = float.IsFinite(naturalBodyHeight) && naturalBodyHeight > 0f ? naturalBodyHeight : 280f;
        float maxBodyH = Math.Max(140f, maxModalH - safeNonScrollH);
        bool needsScroll = safeBodyH > maxBodyH + 1f;
        float scrollH = Math.Min(safeBodyH, maxBodyH);
        float cardH = Math.Clamp(safeNonScrollH + scrollH, 320f, maxModalH);

        UiRectBounds rect = ComputeCenteredModalRect(vw, vh, cardW, cardH, verticalBias: 0.46f);
        return new BugReportModalLayoutPlan(
            cardW,
            cardH,
            maxModalH,
            innerW,
            bodyContentW,
            noteH,
            scrollH,
            needsScroll,
            rect);
    }

    /// <summary>
    /// Computes centered top-banner bounds for <c>CrashRecoveryBanner</c> and <c>SafeModeBanner</c>
    /// with width capped at <see cref="TopBannerMaxWidth"/> (<c>740px</c>) and top Y at or below
    /// <see cref="TopBannerMinTopY"/> (<c>88px</c>) so the banner never overlaps the top-right
    /// <c>BotTheSpire</c> badge or top-left profile bar at any supported aspect ratio.
    /// </summary>
    public static UiRectBounds ComputeTopBannerRect(
        float viewportW,
        float viewportH,
        float naturalW,
        float naturalH,
        float? themeSafeTopY = null)
    {
        float vw = float.IsFinite(viewportW) && viewportW > 100f ? viewportW : RefViewportWidth;
        float vh = float.IsFinite(viewportH) && viewportH > 100f ? viewportH : RefViewportHeight;

        float maxW = Math.Clamp(vw - 48f, Math.Min(TopBannerMinWidth, vw - 32f), TopBannerMaxWidth);
        float minW = Math.Min(maxW, 560f);
        float natW = float.IsFinite(naturalW) && naturalW > 0f ? naturalW : minW;
        float width = Math.Clamp(natW, minW, maxW);

        float natH = float.IsFinite(naturalH) && naturalH > 0f ? naturalH : 96f;
        float maxH = Math.Max(140f, vh * 0.35f);
        float height = Math.Clamp(natH, 64f, maxH);

        float x = Math.Clamp(MathF.Round((vw - width) * 0.5f), 16f, Math.Max(16f, vw - width - 16f));
        float minTop = Math.Max(TopBannerMinTopY, MathF.Round(vh * 0.082f));
        float y = (themeSafeTopY.HasValue && float.IsFinite(themeSafeTopY.Value))
            ? Math.Max(minTop, themeSafeTopY.Value)
            : minTop;
        y = Math.Min(y, Math.Max(16f, vh - height - 16f));

        return new UiRectBounds(x, y, width, height);
    }
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) decision helper for suppressing vanilla STS2
/// Pause/Back actions (<c>mega_pause_and_back</c>, <c>mega_back</c>, <c>mega_cancel</c>) while any
/// blocking <see cref="Sts2ModalShell"/> modal is visible or during the short grace window after
/// <c>Esc</c> dismisses a BotTheSpire modal or popover.
/// </summary>
public static class Sts2ModalShellEscapeGuard
{
    public const ulong EscapeDismissGraceMs = 250UL;

    public static bool ShouldSuppressVanillaPause(
        bool anyBlockingModalOpen,
        bool hasEscapeDismissTimestamp,
        ulong lastEscapeDismissMs,
        ulong nowMs,
        ulong graceMs = EscapeDismissGraceMs)
    {
        if (anyBlockingModalOpen) return true;
        if (!hasEscapeDismissTimestamp) return false;
        if (nowMs < lastEscapeDismissMs) return false;
        return (nowMs - lastEscapeDismissMs) <= graceMs;
    }
}

/// <summary>Bounded layout plan for <see cref="BugReportModal"/>.</summary>
public readonly struct BugReportModalLayoutPlan
{
    public BugReportModalLayoutPlan(
        float cardWidth,
        float cardHeight,
        float maxModalHeight,
        float innerWidth,
        float bodyContentWidth,
        float noteHeight,
        float scrollHeight,
        bool needsScroll,
        UiRectBounds modalRect)
    {
        CardWidth = cardWidth;
        CardHeight = cardHeight;
        MaxModalHeight = maxModalHeight;
        InnerWidth = innerWidth;
        BodyContentWidth = bodyContentWidth;
        NoteHeight = noteHeight;
        ScrollHeight = scrollHeight;
        NeedsScroll = needsScroll;
        ModalRect = modalRect;
    }

    public float CardWidth { get; }
    public float CardHeight { get; }
    public float MaxModalHeight { get; }
    public float InnerWidth { get; }
    public float BodyContentWidth { get; }
    public float NoteHeight { get; }
    public float ScrollHeight { get; }
    public bool NeedsScroll { get; }
    public UiRectBounds ModalRect { get; }
}
