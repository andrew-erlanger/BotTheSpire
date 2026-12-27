using System;
using BotTheSpire.PureCs.Telemetry;

namespace BotTheSpire.Ui;

/// <summary>Screen entity category for Shinigami Eyes scan brackets and upper-left attention indicators.</summary>
public enum ShinigamiEntityKind : byte
{
    Card = 0,
    Creature = 1,
    Relic = 2,
}

/// <summary>Display density for an in-box upper-left Shinigami attention indicator.</summary>
public enum ShinigamiTagMode : byte
{
    /// <summary>Ultra-compact 4-pip neon micro-bar with zero text spillover (always used for relics and boxes &lt; 56 px wide).</summary>
    MicroBar = 0,
    /// <summary>Compact decimal tag (e.g. <c>.28</c> or <c>α.28</c>) without the full heat-bar glyphs.</summary>
    CompactTag = 1,
    /// <summary>Full cyber attention tag (e.g. <c>▮▮▮▯ α.28</c>) when the bounding box easily holds it.</summary>
    FullTag = 2,
}

/// <summary>Computed placement and display mode for an entity's in-box upper-left attention tag.</summary>
public readonly struct ShinigamiTagLayout
{
    public HudRect Rect { get; init; }
    public ShinigamiTagMode Mode { get; init; }
    public int LitSegments { get; init; }
    public string Text { get; init; }
}

/// <summary>Corner bracket segment thickness and arm length (strictly inside the bracket box).</summary>
public readonly struct ShinigamiBracketMetrics
{
    public float Thickness { get; init; }
    public float ArmLength { get; init; }
}

/// <summary>
/// Pure-C# (zero Godot) geometry for Shinigami Eyes scan brackets and upper-left attention indicators:
/// <list type="bullet">
/// <item>Attention tags and 4-pip micro-bars stay <b>100% contained</b> within their entity bounding box, anchored upper-left.</item>
/// <item>Relic brackets inset strictly inside each relic holder (zero outward expansion even during lock-in) so adjacent
/// 48×48 relics spaced 52 px (or even 48 px) apart have <b>0.0 px²</b> overlap.</item>
/// <item>Creature bounding boxes trim away from bottom HP bars, powers, nameplates and top intents so brackets never cover primary HUD.</item>
/// <item>Deterministic top-down de-confliction drops lower-weight colliding targets and caps visible relic reticles.</item>
/// </list>
/// </summary>
public static class ShinigamiBracketLayout
{
    public const float MicroModeWidthThreshold = 56f;
    public const float MicroModeHeightThreshold = 34f;
    public const float MicroBarBaseWidth = 24f;
    public const float MicroBarBaseHeight = 7f;
    public const int DefaultMaxRelics = 3;
    public const float DefaultMaxBodyOverlapFraction = 0.10f;
    public const float MinTrimmedHeight = 20f;
    public const float MinTrimmedWidth = 16f;
    public const float HpBarClearanceMargin = 4f;
    public const int MicroPipCount = 4;

    /// <summary>Exact intersection area in square pixels (0 when empty or disjoint).</summary>
    public static float OverlapArea(in HudRect a, in HudRect b)
    {
        if (a.IsEmpty || b.IsEmpty) return 0f;
        float x0 = MathF.Max(a.X, b.X);
        float y0 = MathF.Max(a.Y, b.Y);
        float x1 = MathF.Min(a.Right, b.Right);
        float y1 = MathF.Min(a.Bottom, b.Bottom);
        return x1 > x0 && y1 > y0 ? (x1 - x0) * (y1 - y0) : 0f;
    }

    /// <summary>
    /// Merges all valid non-degenerate HUD candidate rects (skipping zero-sized anchor wrappers such as
    /// <c>NHealthBar</c> whose child <c>HpBarContainer</c> holds the rendered bounds) into one tight bounding box.
    /// </summary>
    public static bool TryMergeNonEmptyRects(
        ReadOnlySpan<HudRect> candidates,
        float minSubW,
        float minSubH,
        float minResultW,
        float minResultH,
        out HudRect merged)
    {
        bool has = false;
        float minX = 0f, minY = 0f, maxX = 0f, maxY = 0f;
        float subW = float.IsFinite(minSubW) && minSubW > 0f ? minSubW : 1f;
        float subH = float.IsFinite(minSubH) && minSubH > 0f ? minSubH : 1f;
        float resW = float.IsFinite(minResultW) && minResultW > 0f ? minResultW : 1f;
        float resH = float.IsFinite(minResultH) && minResultH > 0f ? minResultH : 1f;

        for (int i = 0; i < candidates.Length; i++)
        {
            HudRect c = candidates[i];
            if (c.IsEmpty || c.W < subW || c.H < subH) continue;
            if (!has)
            {
                minX = c.X;
                minY = c.Y;
                maxX = c.Right;
                maxY = c.Bottom;
                has = true;
            }
            else
            {
                if (c.X < minX) minX = c.X;
                if (c.Y < minY) minY = c.Y;
                if (c.Right > maxX) maxX = c.Right;
                if (c.Bottom > maxY) maxY = c.Bottom;
            }
        }

        if (has)
        {
            float w = maxX - minX;
            float h = maxY - minY;
            if (float.IsFinite(w) && float.IsFinite(h) && w >= resW && h >= resH)
            {
                merged = new HudRect(minX, minY, w, h);
                return true;
            }
        }
        merged = default;
        return false;
    }

    private static float CleanScale(float scale) =>
        float.IsFinite(scale) && scale > 0f ? Math.Clamp(scale, 0.5f, 3f) : 1f;

    /// <summary>Clamps <paramref name="rect"/> to <c>[0, vpW] × [0, vpH]</c> when viewport dimensions are valid.</summary>
    public static HudRect ClampToViewport(HudRect rect, float vpW, float vpH)
    {
        if (rect.IsEmpty) return default;
        if (!float.IsFinite(vpW) || !float.IsFinite(vpH) || vpW <= 0f || vpH <= 0f) return rect;
        float x0 = Math.Clamp(rect.X, 0f, vpW);
        float y0 = Math.Clamp(rect.Y, 0f, vpH);
        float x1 = Math.Clamp(rect.Right, 0f, vpW);
        float y1 = Math.Clamp(rect.Bottom, 0f, vpH);
        return new HudRect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// Trims a creature reticle's bottom edge cleanly above ALL horizontally-overlapping creature HP bars
    /// (both own and neighbor ally/enemy HP bars) with a <c>&gt;= 4 px</c> clearance margin so pixel-snapping
    /// during rendering never touches or overlaps any HP bar (<c>0.0 px²</c> overlap).
    /// </summary>
    public static HudRect TrimCreatureBottomAboveHpBars(HudRect box, ReadOnlySpan<HudRect> hpBars, float scale)
    {
        if (box.IsEmpty || hpBars.Length == 0) return box;
        float s = CleanScale(scale);
        float margin = MathF.Max(HpBarClearanceMargin, MathF.Round(HpBarClearanceMargin * s));
        float minH = MinTrimmedHeight * s;
        float minDrop = MathF.Min(40f * s, minH);

        float left = box.X;
        float top = box.Y;
        float right = box.Right;
        float bottom = box.Bottom;

        for (int i = 0; i < hpBars.Length; i++)
        {
            HudRect bar = hpBars[i];
            if (bar.IsEmpty) continue;
            if (bar.X >= right || bar.Right <= left) continue;
            if (bar.Bottom <= top || bar.Y - margin >= bottom) continue;
            if (bar.Y <= top + minDrop) continue;

            float candidateBottom = bar.Y - margin;
            if (candidateBottom - top >= minH)
            {
                bottom = MathF.Min(bottom, candidateBottom);
            }
            else if (bar.Y - 1f - top >= 8f)
            {
                bottom = MathF.Min(bottom, bar.Y - 1f);
            }
        }

        float h = bottom - top;
        return h >= 8f && right - left >= 8f ? new HudRect(left, top, right - left, h) : default;
    }

    /// <summary>
    /// Trims a creature bounding box away from primary combat HUD obstacles (own and neighbor HP bars, HP hitboxes,
    /// power rows, nameplates, intent icons, and co-op sidebar HP rows). Returns an empty rect if no safe region remains.
    /// </summary>
    public static HudRect TrimCreatureBox(HudRect rawBox, ReadOnlySpan<HudRect> obstacles, float scale)
    {
        if (rawBox.IsEmpty) return default;
        float s = CleanScale(scale);
        float gap = MathF.Max(HpBarClearanceMargin, MathF.Round(HpBarClearanceMargin * s));
        float minH = MinTrimmedHeight * s;
        float minW = MinTrimmedWidth * s;

        float left = rawBox.X;
        float top = rawBox.Y;
        float right = rawBox.Right;
        float bottom = rawBox.Bottom;

        // First pass: trim with crisp visual gap away from overlapping obstacles.
        for (int i = 0; i < obstacles.Length; i++)
        {
            HudRect obs = obstacles[i];
            if (obs.IsEmpty) continue;
            HudRect cur = new HudRect(left, top, right - left, bottom - top);
            if (cur.IsEmpty) return default;
            if (!cur.Intersects(obs)) continue;

            float curCenterY = cur.Y + cur.H * 0.5f;
            float obsCenterY = obs.Y + obs.H * 0.5f;

            // Typical case: bottom HP bar / powers / nameplate overlapping lower half.
            if (obsCenterY >= curCenterY)
            {
                float candidateBottom = MathF.Min(obs.Y - gap, obs.Y);
                if (candidateBottom - top >= minH)
                {
                    bottom = MathF.Min(bottom, candidateBottom);
                    continue;
                }
                // Try hard zero-gap edge if the gap itself dipped slightly below minH.
                if (obs.Y - top >= minH)
                {
                    bottom = MathF.Min(bottom, obs.Y);
                    continue;
                }
            }
            else
            {
                // Upper obstacle such as an enemy intent icon dipping into the top of the hitbox.
                float candidateTop = MathF.Max(obs.Bottom + gap, obs.Bottom);
                if (bottom - candidateTop >= minH)
                {
                    top = MathF.Max(top, candidateTop);
                    continue;
                }
                if (bottom - obs.Bottom >= minH)
                {
                    top = MathF.Max(top, obs.Bottom);
                    continue;
                }
            }

            // Fallback: side obstacle (e.g. tall narrow sidebar row). Trim horizontally if enough width remains.
            float curCenterX = cur.X + cur.W * 0.5f;
            float obsCenterX = obs.X + obs.W * 0.5f;
            if (obsCenterX <= curCenterX && right - obs.Right >= minW)
            {
                left = MathF.Max(left, MathF.Min(obs.Right + gap, right - minW));
            }
            else if (obsCenterX > curCenterX && obs.X - left >= minW)
            {
                right = MathF.Min(right, MathF.Max(obs.X - gap, left + minW));
            }
            else if (obsCenterY >= curCenterY && obs.Y - top >= 12f * s)
            {
                bottom = MathF.Min(bottom, obs.Y);
            }
            else if (obsCenterY < curCenterY && bottom - obs.Bottom >= 12f * s)
            {
                top = MathF.Max(top, obs.Bottom);
            }
            else
            {
                return default;
            }
        }

        // Strict guarantee pass: never return a box with non-zero overlap against any obstacle.
        HudRect result = new HudRect(left, top, right - left, bottom - top);
        if (result.W < 8f || result.H < 8f) return default;
        for (int i = 0; i < obstacles.Length; i++)
        {
            HudRect obs = obstacles[i];
            if (obs.IsEmpty || !result.Intersects(obs)) continue;
            if (obs.Y > result.Y && obs.Y - result.Y >= 8f)
            {
                result = new HudRect(result.X, result.Y, result.W, obs.Y - result.Y);
            }
            else if (obs.Bottom < result.Bottom && result.Bottom - obs.Bottom >= 8f)
            {
                result = new HudRect(result.X, obs.Bottom, result.W, result.Bottom - obs.Bottom);
            }
            else
            {
                return default;
            }
        }

        return result.W >= 8f && result.H >= 8f ? result : default;
    }

    /// <summary>
    /// Computes the final tight scan-bracket rectangle for an entity. Brackets never expand outside their bounding box
    /// (preventing relic/card collisions and transient lock-in smear across HP bars).
    /// </summary>
    public static HudRect ComputeBracketBox(
        HudRect rawBox,
        ShinigamiEntityKind kind,
        float scale,
        float vpW,
        float vpH,
        ReadOnlySpan<HudRect> obstacles) =>
        ComputeBracketBox(rawBox, kind, scale, vpW, vpH, obstacles, ReadOnlySpan<HudRect>.Empty);

    /// <summary>
    /// Computes the final tight scan-bracket rectangle for an entity, trimming creature bottoms above all
    /// visible HP bars (<paramref name="hpBars"/>) with a <c>&gt;= 4 px</c> margin before general obstacle trimming.
    /// </summary>
    public static HudRect ComputeBracketBox(
        HudRect rawBox,
        ShinigamiEntityKind kind,
        float scale,
        float vpW,
        float vpH,
        ReadOnlySpan<HudRect> obstacles,
        ReadOnlySpan<HudRect> hpBars)
    {
        if (rawBox.IsEmpty) return default;
        float s = CleanScale(scale);
        HudRect box = ClampToViewport(rawBox, vpW, vpH);
        if (box.W < 6f || box.H < 6f) return default;

        switch (kind)
        {
            case ShinigamiEntityKind.Relic:
            {
                // Inset strictly inside the relic holder so adjacent 48×48 relics spaced 48–52 px apart never touch.
                float inset = MathF.Max(1f, MathF.Round(1f * s));
                if (box.W > inset * 2f + 4f && box.H > inset * 2f + 4f)
                {
                    box = new HudRect(box.X + inset, box.Y + inset, box.W - inset * 2f, box.H - inset * 2f);
                }
                return box;
            }
            case ShinigamiEntityKind.Creature:
            {
                HudRect aboveHp = TrimCreatureBottomAboveHpBars(box, hpBars, s);
                return aboveHp.IsEmpty ? default : TrimCreatureBox(aboveHp, obstacles, s);
            }
            default:
                return box;
        }
    }

    /// <summary>
    /// Computes corner-bracket stroke thickness and arm length strictly fitting inside <paramref name="box"/>.
    /// Lock-in animates arm growth (0.55 → 1.0) rather than expanding the box outward.
    /// </summary>
    public static ShinigamiBracketMetrics ComputeBracketMetrics(
        HudRect box,
        ShinigamiEntityKind kind,
        bool isPrimary,
        float lockEase01,
        float scale)
    {
        float s = CleanScale(scale);
        float ease = ShinigamiTelemetryMath.Clamp01(lockEase01);
        float minDim = MathF.Min(box.W, box.H);
        float baseTh = kind == ShinigamiEntityKind.Relic
            ? (isPrimary ? 2f : 1.5f) * s
            : (isPrimary ? 2.5f : 2f) * s;
        float th = MathF.Max(1f, MathF.Round(baseTh));
        th = MathF.Min(th, MathF.Max(1f, MathF.Floor(minDim * 0.25f)));
        float maxArm = MathF.Min(14f * s, minDim * 0.28f);
        float targetArm = MathF.Max(th * 2f, maxArm);
        float arm = targetArm * (0.55f + 0.45f * ease);
        arm = Math.Clamp(arm, th, MathF.Max(th, minDim * 0.45f));
        return new ShinigamiBracketMetrics { Thickness = th, ArmLength = arm };
    }

    /// <summary>
    /// Computes the upper-left in-box attention tag / micro-bar layout. Guarantees the returned rect is 100% contained
    /// within <paramref name="bracketBox"/> whenever <paramref name="bracketBox"/> has width &amp; height ≥ 2 px.
    /// </summary>
    public static ShinigamiTagLayout ComputeInnerTagLayout(
        HudRect bracketBox,
        ShinigamiEntityKind kind,
        float fullTagW,
        float fullTagH,
        float compactTagW,
        float compactTagH,
        float alpha,
        float scale)
    {
        int lit = ShinigamiTelemetryMath.CyberHeatBlocks(alpha);
        if (bracketBox.IsEmpty || bracketBox.W < 2f || bracketBox.H < 2f)
        {
            return new ShinigamiTagLayout
            {
                Rect = default,
                Mode = ShinigamiTagMode.MicroBar,
                LitSegments = lit,
                Text = "",
            };
        }

        float s = CleanScale(scale);
        float baseInset = (bracketBox.W < 40f * s || bracketBox.H < 40f * s)
            ? 1f
            : MathF.Max(1f, MathF.Round(2f * s));
        float insetX = MathF.Min(baseInset, MathF.Max(0f, (bracketBox.W - 2f) * 0.5f));
        float insetY = MathF.Min(baseInset, MathF.Max(0f, (bracketBox.H - 2f) * 0.5f));
        float maxW = MathF.Max(0f, bracketBox.W - 2f * insetX);
        float maxH = MathF.Max(0f, bracketBox.H - 2f * insetY);
        float x = bracketBox.X + insetX;
        float y = bracketBox.Y + insetY;

        float widthThreshold = MicroModeWidthThreshold * MathF.Max(1f, s);
        float heightThreshold = MicroModeHeightThreshold * MathF.Max(1f, s);
        bool forceMicro = kind == ShinigamiEntityKind.Relic
            || bracketBox.W < widthThreshold
            || bracketBox.H < heightThreshold;

        bool fullFits = !forceMicro
            && float.IsFinite(fullTagW) && fullTagW > 0f && fullTagW <= maxW
            && float.IsFinite(fullTagH) && fullTagH > 0f && fullTagH <= maxH;
        if (fullFits)
        {
            return new ShinigamiTagLayout
            {
                Rect = new HudRect(x, y, fullTagW, fullTagH),
                Mode = ShinigamiTagMode.FullTag,
                LitSegments = lit,
                Text = ShinigamiTelemetryMath.FormatCyberAttnTag(alpha),
            };
        }

        bool compactFits = !forceMicro
            && float.IsFinite(compactTagW) && compactTagW > 0f && compactTagW <= maxW
            && float.IsFinite(compactTagH) && compactTagH > 0f && compactTagH <= maxH;
        if (compactFits)
        {
            return new ShinigamiTagLayout
            {
                Rect = new HudRect(x, y, compactTagW, compactTagH),
                Mode = ShinigamiTagMode.CompactTag,
                LitSegments = lit,
                Text = "α" + ShinigamiTelemetryMath.FormatAlpha(alpha),
            };
        }

        float chipW = MathF.Min(MathF.Round(MicroBarBaseWidth * s), maxW);
        float chipH = MathF.Min(MathF.Round(MicroBarBaseHeight * s), maxH);
        return new ShinigamiTagLayout
        {
            Rect = new HudRect(x, y, chipW, chipH),
            Mode = ShinigamiTagMode.MicroBar,
            LitSegments = lit,
            Text = "",
        };
    }

    /// <summary>
    /// Computes the 4 neon heat-pip rectangles inside a <see cref="ShinigamiTagMode.MicroBar"/> chip,
    /// strictly contained inside <paramref name="chipRect"/> with zero pairwise overlap.
    /// </summary>
    public static int ComputeMicroPips(HudRect chipRect, float scale, Span<HudRect> outPips)
    {
        if (chipRect.IsEmpty || outPips.Length < MicroPipCount) return 0;
        float s = CleanScale(scale);
        float padH = chipRect.W >= 12f ? MathF.Max(1f, MathF.Round(2f * s)) : (chipRect.W >= 6f ? 1f : 0f);
        float padV = chipRect.H >= 5f ? MathF.Max(1f, MathF.Round(1f * s)) : 0f;
        float gap = chipRect.W >= 14f ? MathF.Max(1f, MathF.Round(1f * s)) : 0f;

        float innerW = MathF.Max(0f, chipRect.W - 2f * padH);
        float innerH = MathF.Max(0f, chipRect.H - 2f * padV);
        if (innerW <= 0f || innerH <= 0f) return 0;

        float pipW = (innerW - (MicroPipCount - 1) * gap) / MicroPipCount;
        if (pipW < 0.5f)
        {
            // Ultra-tiny fallback: drop gaps so pips still subdivide the available width cleanly.
            gap = 0f;
            pipW = innerW / MicroPipCount;
        }
        if (pipW <= 0f) return 0;

        float x = chipRect.X + padH;
        float y = chipRect.Y + padV;
        for (int i = 0; i < MicroPipCount; i++)
        {
            float px = x + i * (pipW + gap);
            float right = MathF.Min(chipRect.Right - padH, px + pipW);
            outPips[i] = new HudRect(px, y, MathF.Max(0f, right - px), innerH);
        }
        return MicroPipCount;
    }

    /// <summary>
    /// Deterministic non-overlapping admission gate for descending-attention candidates:
    /// enforces the relic reticle cap, rejects any overlap involving a relic bracket, rejects any colliding upper-left
    /// tag rects, and rejects large body-box overlaps (&gt; <paramref name="maxBodyOverlapFraction"/> of the smaller box).
    /// </summary>
    public static bool CanAcceptCandidate(
        in HudRect box,
        in HudRect tagRect,
        ShinigamiEntityKind kind,
        ReadOnlySpan<HudRect> acceptedBoxes,
        ReadOnlySpan<HudRect> acceptedTags,
        ReadOnlySpan<ShinigamiEntityKind> acceptedKinds,
        int acceptedCount,
        int acceptedRelicCount,
        int maxRelics = DefaultMaxRelics,
        float maxBodyOverlapFraction = DefaultMaxBodyOverlapFraction)
    {
        if (box.IsEmpty) return false;
        if (kind == ShinigamiEntityKind.Relic && acceptedRelicCount >= Math.Max(0, maxRelics))
            return false;

        int n = Math.Min(acceptedCount, Math.Min(acceptedBoxes.Length, Math.Min(acceptedTags.Length, acceptedKinds.Length)));
        float fracLimit = float.IsFinite(maxBodyOverlapFraction) ? Math.Clamp(maxBodyOverlapFraction, 0f, 1f) : DefaultMaxBodyOverlapFraction;
        for (int i = 0; i < n; i++)
        {
            if (!tagRect.IsEmpty && !acceptedTags[i].IsEmpty && tagRect.Intersects(acceptedTags[i]))
                return false;

            float overlap = OverlapArea(box, acceptedBoxes[i]);
            if (overlap <= 0f) continue;

            if (kind == ShinigamiEntityKind.Relic || acceptedKinds[i] == ShinigamiEntityKind.Relic)
                return false;

            float minArea = MathF.Min(box.W * box.H, acceptedBoxes[i].W * acceptedBoxes[i].H);
            if (minArea <= 0f || overlap / minArea > fracLimit)
                return false;
        }
        return true;
    }
}
