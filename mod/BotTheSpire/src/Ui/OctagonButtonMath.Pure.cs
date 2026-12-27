using System;

namespace BotTheSpire.Ui;

/// <summary>Content margins (px) inside a crisp octagonal button.</summary>
public readonly struct OctagonMargins
{
    public OctagonMargins(int left, int right, int top, int bottom)
    {
        Left = left;
        Right = right;
        Top = top;
        Bottom = bottom;
    }

    public int Left { get; }
    public int Right { get; }
    public int Top { get; }
    public int Bottom { get; }
}

/// <summary>
/// Pure-C# (zero Godot) geometry for the crisp octagonal button surface shared by every BotTheSpire button
/// (<c>Sts2Theme.MakeOctagonBox</c>): uniform 45° bevel size, border width, and corner-safe content margins.
/// <para>
/// Invariant (Andrew: "leave margin/padding to fit the contents"): every content margin strictly exceeds the
/// corner bevel, and the horizontal margins also clear the border plus breathing room. Because the left /
/// right margins are wider than the bevel + border, the content rect lies entirely within the straight-sided
/// middle band of the octagon, so no glyph, emoji or badge can ever touch an angled corner at any UI scale.
/// </para>
/// </summary>
public static class OctagonButtonMath
{
    /// <summary>Reference (1×) bevel for regular body / directive / modal buttons.</summary>
    public const int BaseBevelPx = 5;

    /// <summary>Reference (1×) bevel for compact titlebar / icon buttons (⚙, –, 💬, 🤖 BRB).</summary>
    public const int BaseCompactBevelPx = 4;

    public const int MinBevelPx = 3;
    public const int MaxBevelPx = 9;

    /// <summary>Extra horizontal breathing room (1×) beyond bevel + border before any content starts.</summary>
    public const int BaseBreathingHPx = 4;

    /// <summary>Extra vertical clearance beyond the bevel (always ≥ 1px so margins strictly exceed it).</summary>
    public const int BreathingVPx = 1;

    /// <summary>Finite, positive scale clamped to a sane <c>[0.5, 2.0]</c>; anything else is treated as 1×.</summary>
    public static float SanitizeScale(float scale) =>
        float.IsFinite(scale) && scale > 0f ? Math.Clamp(scale, 0.5f, 2.0f) : 1.0f;

    /// <summary>Uniform 45° corner bevel (px) for this UI scale.</summary>
    public static int BevelPx(float scale, bool compact = false)
    {
        float s = SanitizeScale(scale);
        int basePx = compact ? BaseCompactBevelPx : BaseBevelPx;
        return Math.Clamp((int)MathF.Round(basePx * s), MinBevelPx, MaxBevelPx);
    }

    /// <summary>Crisp border width: 2px from 0.9× up, 1px on the smallest scales (keeps small buttons light).</summary>
    public static int BorderPx(float scale) => SanitizeScale(scale) >= 0.9f ? 2 : 1;

    /// <summary>Horizontal breathing room beyond bevel + border (3px minimum).</summary>
    public static int BreathingHPx(float scale, bool compact = false)
    {
        float s = SanitizeScale(scale);
        int basePx = compact ? BaseBreathingHPx - 1 : BaseBreathingHPx;
        return Math.Max(3, (int)MathF.Round(basePx * s));
    }

    /// <summary>Smallest legal left / right content margin for this bevel + border.</summary>
    public static int MinHorizontalMargin(int bevel, int border, int breathing) =>
        Math.Max(0, bevel) + Math.Max(0, border) + Math.Max(1, breathing);

    /// <summary>Smallest legal top / bottom content margin: strictly greater than the bevel (and the border).</summary>
    public static int MinVerticalMargin(int bevel, int border) =>
        Math.Max(Math.Max(0, bevel), Math.Max(0, border)) + BreathingVPx;

    /// <summary>
    /// Corner-safe content margins: the caller's requested padding is honored when it is already generous
    /// enough, and raised to the bevel-clearing minimum otherwise (never lowered).
    /// </summary>
    public static OctagonMargins ContentMargins(int requestedPadH, int requestedPadV, float scale, bool compact = false)
    {
        int bevel = BevelPx(scale, compact);
        int border = BorderPx(scale);
        int h = Math.Max(requestedPadH, MinHorizontalMargin(bevel, border, BreathingHPx(scale, compact)));
        int v = Math.Max(requestedPadV, MinVerticalMargin(bevel, border));
        return new OctagonMargins(h, h, v, v);
    }

    /// <summary>
    /// <c>true</c> when content laid out inside <paramref name="m"/> can never touch an angled corner:
    /// every margin strictly exceeds the bevel, left / right also clear the border, and the content rect's
    /// corner lies strictly inside the inner chamfer line (<c>x + y &gt; bevel + border</c>).
    /// </summary>
    public static bool ContentClearsBevel(OctagonMargins m, int bevel, int border)
    {
        if (m.Left <= bevel + border || m.Right <= bevel + border) return false;
        if (m.Top <= bevel || m.Bottom <= bevel) return false;
        if (m.Top <= border || m.Bottom <= border) return false;
        int chamfer = bevel + border;
        return m.Left + m.Top > chamfer && m.Right + m.Top > chamfer
            && m.Left + m.Bottom > chamfer && m.Right + m.Bottom > chamfer;
    }

    /// <summary>Inner padding (px) of the recessed segmented-toggle track around its octagonal segments.</summary>
    public static int TrackPaddingPx(float scale) => Math.Max(2, (int)MathF.Round(2f * SanitizeScale(scale)));

    /// <summary>Track bevel concentric with its compact-bevel segments: segment bevel + track padding.</summary>
    public static int TrackBevelPx(float scale) => BevelPx(scale, compact: true) + TrackPaddingPx(scale);

    /// <summary>
    /// <c>true</c> when an octagonal segment inset by <paramref name="trackPad"/> never pokes through the track's
    /// chamfer: the segment's inner chamfer line (<c>x + y = 2·pad + segBevel</c>) lies strictly outside the
    /// track's (<c>x + y = trackBevel</c>), and the track bevel is at least the segment bevel (concentric look).
    /// </summary>
    public static bool SegmentFitsTrack(int trackBevel, int trackPad, int segmentBevel) =>
        trackPad >= 1 && trackBevel >= segmentBevel && trackBevel < 2 * trackPad + segmentBevel;
}
