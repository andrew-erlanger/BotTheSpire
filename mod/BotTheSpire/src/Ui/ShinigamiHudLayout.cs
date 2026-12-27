using System;

namespace BotTheSpire.Ui;

/// <summary>Axis-aligned screen rectangle in viewport pixels (pure; no Godot types so it is unit-testable).</summary>
public readonly struct HudRect
{
    public HudRect(float x, float y, float w, float h)
    {
        X = x;
        Y = y;
        W = MathF.Max(0f, w);
        H = MathF.Max(0f, h);
    }

    public float X { get; }
    public float Y { get; }
    public float W { get; }
    public float H { get; }
    public float Right => X + W;
    public float Bottom => Y + H;
    public bool IsEmpty => W <= 0f || H <= 0f || !float.IsFinite(X) || !float.IsFinite(Y);

    public bool Intersects(in HudRect o) =>
        !IsEmpty && !o.IsEmpty && X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;
}

/// <summary>Where the 👁 Shinigami Eyes HUD panel goes this frame.</summary>
public readonly struct ShinigamiHudPlacement
{
    public float X { get; init; }
    public float Y { get; init; }
    /// <summary>Vertical room between <see cref="Y"/> and the bottom-left keep-out line.</summary>
    public float AvailableHeight { get; init; }
    /// <summary>True when the full panel would not fit above the bottom-left Comms Dock: drop optional rows.</summary>
    public bool NeedsCompact { get; init; }
    /// <summary>True when the left column was occupied by the co-op portrait stack and the panel moved beside it.</summary>
    public bool BesidePortraits { get; init; }
    public HudRect Rect(float w, float h) => new HudRect(X, Y, w, h);
}

/// <summary>
/// Left-margin placement for the 👁 Shinigami Eyes HUD (pure math): <c>x = 16·s</c>, <c>y ≥ 118·s</c> below the
/// top bar and relic strip, above the bottom-left Comms Dock / draw-pile band, never under the upper-right
/// Squad Crest control panel, and clear of STS2's left co-op portrait stack (below it when the panel fits there,
/// else directly to its right).
/// </summary>
public static class ShinigamiHudLayout
{
    public const float MarginX = 16f;
    public const float TopY = 118f;
    /// <summary>Inner content width (scaled); the panel adds ~2 × 10 px padding for ≈ 292 px total at 1×.</summary>
    public const float ContentWidth = 272f;
    public const float Gap = 10f;

    /// <summary>
    /// Bottom keep-out line without a visible Comms Dock: the same band the dock anchors to
    /// (<c>vpH − max(190, 0.205·vpH)</c>, see <c>AiCommsInputGate.ComputeCommsDockPosition</c>), above STS2's
    /// bottom-left draw pile and energy orb.
    /// </summary>
    public static float DefaultBottomLimit(float vpH) => vpH - MathF.Max(190f, vpH * 0.205f);

    /// <param name="vpW">Viewport width.</param>
    /// <param name="vpH">Viewport height.</param>
    /// <param name="scale">UI scale (1 = 1080p reference).</param>
    /// <param name="panelW">Measured panel width.</param>
    /// <param name="panelH">Measured panel height.</param>
    /// <param name="safeTopY">Bottom of STS2's top bar + potions (NaN / ≤ 0 = unknown).</param>
    /// <param name="relicsBottomY">Bottom of the top-left relic strip (NaN / ≤ 0 = none).</param>
    /// <param name="portraits">Co-op portrait stack rect (empty = none).</param>
    /// <param name="commsDockTopY">Top of the visible bottom-left Comms Dock (NaN / ≤ 0 = hidden).</param>
    /// <param name="crest">Squad Crest control panel rect (empty = none).</param>
    public static ShinigamiHudPlacement Compute(
        float vpW,
        float vpH,
        float scale,
        float panelW,
        float panelH,
        float safeTopY,
        float relicsBottomY,
        HudRect portraits,
        float commsDockTopY,
        HudRect crest)
    {
        float w0 = float.IsFinite(vpW) && vpW > 320f ? vpW : 1920f;
        float h0 = float.IsFinite(vpH) && vpH > 240f ? vpH : 1080f;
        float s = float.IsFinite(scale) && scale > 0f ? Math.Clamp(scale, 0.5f, 3f) : 1f;
        float pw = float.IsFinite(panelW) && panelW > 0f ? panelW : (ContentWidth + 20f) * s;
        float ph = float.IsFinite(panelH) && panelH > 0f ? panelH : 420f * s;
        float margin = MarginX * s;
        float gap = Gap * s;

        float minTop = TopY * s;
        if (float.IsFinite(safeTopY) && safeTopY > 0f) minTop = MathF.Max(minTop, safeTopY + 6f * s);
        if (float.IsFinite(relicsBottomY) && relicsBottomY > 0f) minTop = MathF.Max(minTop, relicsBottomY + 8f * s);

        float bottom = DefaultBottomLimit(h0);
        if (float.IsFinite(commsDockTopY) && commsDockTopY > 0f) bottom = MathF.Min(bottom, commsDockTopY - gap);
        bottom = MathF.Max(bottom, minTop + 80f * s); // degenerate tiny viewports: still give the panel a band

        float x = margin;
        float y = minTop;
        bool beside = false;
        if (!portraits.IsEmpty && new HudRect(x, y, pw, ph).Intersects(portraits))
        {
            float below = MathF.Max(minTop, portraits.Bottom + gap);
            if (below + ph <= bottom)
            {
                y = below;
            }
            else
            {
                x = portraits.Right + gap;
                beside = true;
            }
        }

        // Upper-right Squad Crest: never slide underneath it (only reachable on very narrow viewports).
        if (!crest.IsEmpty && new HudRect(x, y, pw, ph).Intersects(crest))
            x = MathF.Max(0f, MathF.Min(x, crest.X - gap - pw));

        x = Math.Clamp(x, 0f, MathF.Max(0f, w0 - pw - margin));
        float maxY = MathF.Max(minTop, bottom - ph);
        y = Math.Clamp(y, minTop, maxY);
        float avail = bottom - y;
        return new ShinigamiHudPlacement
        {
            X = MathF.Round(x),
            Y = MathF.Round(y),
            AvailableHeight = avail,
            NeedsCompact = ph > avail + 0.5f,
            BesidePortraits = beside,
        };
    }
}
