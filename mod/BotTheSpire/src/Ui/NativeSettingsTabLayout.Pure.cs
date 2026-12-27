using System;
using System.Collections.Generic;

namespace BotTheSpire.Ui;

/// <summary>
/// Axis-aligned rectangle used for pure-C# tab overlap and clearance verification.
/// </summary>
public readonly struct NativeSettingsTabRect
{
    public float X { get; init; }
    public float Y { get; init; }
    public float Width { get; init; }
    public float Height { get; init; }
    public float Right => X + Width;
    public float Bottom => Y + Height;

    public static NativeSettingsTabRect FromCenterScaled(NativeSettingsTabRect unscaled, float scale)
    {
        float s = Math.Max(0.1f, scale);
        float w = unscaled.Width * s;
        float h = unscaled.Height * s;
        float cx = unscaled.X + unscaled.Width * 0.5f;
        float cy = unscaled.Y + unscaled.Height * 0.5f;
        return new NativeSettingsTabRect
        {
            X = cx - w * 0.5f,
            Y = cy - h * 0.5f,
            Width = w,
            Height = h,
        };
    }
}

/// <summary>
/// Computed horizontal layout parameters for fitting BotTheSpire's native tab alongside
/// STS2's existing <c>NSettingsTab</c> buttons inside <c>NSettingsTabManager</c> with zero
/// clipping or overlap across 1280×720, 1280×800, 1600×900, 1920×1080, 1920×1200, and 2560×1440.
/// </summary>
public readonly struct NativeSettingsTabBarPlan
{
    public int TotalTabCount { get; init; }
    public float TabWidth { get; init; }
    public float VisualTabWidth { get; init; }
    public float Separation { get; init; }
    public float VisualGap { get; init; }
    public float ScaledClearGap { get; init; }
    public float ScaleX { get; init; }
    public float TotalUsedWidth { get; init; }
    public bool Tightened { get; init; }
    public bool FitsWithoutOverflow { get; init; }
}

/// <summary>
/// Viewport-centered 5-tab bar plan accounting for outer screen margins, optional
/// controller icons residing inside a Godot <c>BoxContainer</c>, integer separation
/// rounding, and hover/selection scale headroom so every tab stays strictly inside
/// <c>[OuterMargin, ViewportWidth - OuterMargin]</c> centered at <c>ViewportWidth / 2</c>.
/// </summary>
public readonly struct NativeSettingsCenteredBarPlan
{
    public NativeSettingsTabBarPlan Plan { get; init; }
    public float ViewportWidth { get; init; }
    public float OuterMargin { get; init; }
    public float SlotWidth { get; init; }
    public int SeparationPx { get; init; }
    public float TotalBarWidth { get; init; }
    public float BarLeftX { get; init; }
    public float BarRightX { get; init; }
    public float TabsLeftX { get; init; }
    public float TabsRightX { get; init; }
    public float ScaledTabsLeftX { get; init; }
    public float ScaledTabsRightX { get; init; }
    public bool FitsInsideViewport { get; init; }
}

/// <summary>
/// Pure-C# constants and layout math for the native <c>"BotTheSpire"</c> tab embedded inside
/// STS2's <c>NSettingsScreen</c> / <c>NSettingsTabManager</c>.
/// Zero Godot or MegaCrit dependencies — linked directly into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class NativeSettingsTabLayout
{
    /// <summary>Native tab caption matching first-party STS2 tab typography (plain ASCII, zero emoji).</summary>
    public const string TabLabel = "BotTheSpire";

    /// <summary>Concise header subtitle leaving generous breathing room beside the Bug Report button.</summary>
    public const string DefaultStatusText = "Auto-saved · Synced live with F5";

    /// <summary>Minimum horizontal margin kept between the viewport edges and the outer tab plates.</summary>
    public const float DefaultViewportOuterMargin = 24f;

    /// <summary>Godot node name of the injected <c>NSettingsTab</c>.</summary>
    public const string TabNodeName = "BotTheSpireSettingsTab";

    /// <summary>Godot node name of the injected <c>NSettingsPanel</c>.</summary>
    public const string PanelNodeName = "BotTheSpireSettingsPanel";

    /// <summary>Semantic DevApi widget id registered while <c>NSettingsScreen</c> has our tab mounted.</summary>
    public const string DevWidgetId = "settings.tab.botthespire";

    /// <summary>Debug trigger-screen id that opens <c>NSettingsScreen</c> directly to the BotTheSpire tab.</summary>
    public const string DevTriggerScreenName = "settings_bts_tab";

    /// <summary>Conservative hover/selected scale headroom (covers STS2's 1.05× focus tween with margin).</summary>
    public const float DefaultHoverScaleHeadroom = 1.08f;

    /// <summary>Preferred clear horizontal gap between adjacent scaled tab plates when viewport allows.</summary>
    public const float DefaultPreferredClearGap = 12f;

    /// <summary>Minimum clear horizontal gap preserved even when both adjacent tabs scale to <see cref="DefaultHoverScaleHeadroom"/>.</summary>
    public const float DefaultMinClearGap = 8f;

    /// <summary>
    /// Computes separation, tab width, and optional horizontal scale so <c>existingTabCount + 1</c>
    /// tabs fit comfortably inside <paramref name="availableWidth"/> without clipping or overlapping.
    /// Strategy:
    /// <list type="number">
    /// <item>Keep native width and separation untouched when all tabs already fit.</item>
    /// <item>Tighten inter-tab separation down toward <paramref name="minSeparation"/> first.</item>
    /// <item>If still tight, reduce each tab's width proportionally down to <paramref name="minTabWidth"/> (or exact fit if narrower).</item>
    /// </list>
    /// </summary>
    public static NativeSettingsTabBarPlan ComputeTabBarLayout(
        int existingTabCount,
        float availableWidth,
        float tabWidth,
        float currentSeparation,
        float minSeparation = 2f,
        float minTabWidth = 110f)
    {
        int totalTabs = Math.Max(1, existingTabCount + 1);
        int gapCount = Math.Max(0, totalTabs - 1);
        float safeTabW = Math.Max(1f, tabWidth);
        float safeSep = Math.Max(0f, currentSeparation);
        float safeMinSep = Math.Clamp(minSeparation, 0f, safeSep);
        float safeAvail = Math.Max(safeTabW, availableWidth);

        float neededNative = totalTabs * safeTabW + gapCount * safeSep;
        if (neededNative <= safeAvail + 0.5f)
        {
            return new NativeSettingsTabBarPlan
            {
                TotalTabCount = totalTabs,
                TabWidth = safeTabW,
                Separation = safeSep,
                ScaleX = 1.0f,
                TotalUsedWidth = neededNative,
                Tightened = false,
                FitsWithoutOverflow = true,
            };
        }

        // Step 1: tighten inter-tab separation before touching tab width.
        if (gapCount > 0)
        {
            float maxSepAtFullWidth = (safeAvail - totalTabs * safeTabW) / gapCount;
            if (maxSepAtFullWidth >= safeMinSep)
            {
                float sep = Math.Clamp(maxSepAtFullWidth, safeMinSep, safeSep);
                float used = totalTabs * safeTabW + gapCount * sep;
                return new NativeSettingsTabBarPlan
                {
                    TotalTabCount = totalTabs,
                    TabWidth = safeTabW,
                    Separation = sep,
                    ScaleX = 1.0f,
                    TotalUsedWidth = used,
                    Tightened = true,
                    FitsWithoutOverflow = used <= safeAvail + 0.5f,
                };
            }
        }

        // Step 2: use minSeparation and shrink tab width proportionally so zero tabs clip or overlap.
        float targetSep = gapCount > 0 ? safeMinSep : 0f;
        float widthBudget = Math.Max(1f, safeAvail - gapCount * targetSep);
        float exactFitTabW = widthBudget / totalTabs;
        float chosenTabW = Math.Clamp(exactFitTabW, 1f, safeTabW);
        float totalUsed = totalTabs * chosenTabW + gapCount * targetSep;
        float scaleX = Math.Clamp(chosenTabW / safeTabW, 0.45f, 1.0f);

        return new NativeSettingsTabBarPlan
        {
            TotalTabCount = totalTabs,
            TabWidth = chosenTabW,
            Separation = targetSep,
            ScaleX = scaleX,
            TotalUsedWidth = totalUsed,
            Tightened = true,
            FitsWithoutOverflow = totalUsed <= safeAvail + 0.5f,
        };
    }

    /// <summary>
    /// Computes separation and tab widths in <em>visual plate space</em> (accounting for any <c>_image</c>/<c>_outline</c>
    /// overhang beyond the <c>NSettingsTab</c> control slot) so adjacent tabs keep a strictly positive gap even when
    /// both neighbors are simultaneously scaled up to <paramref name="hoverScale"/> (e.g. selected + hovered).
    /// </summary>
    public static NativeSettingsTabBarPlan ComputeSafeTabBarLayout(
        int totalTabCount,
        float availableWidth,
        float slotWidth,
        float visualTabWidth,
        float preferredClearGap = DefaultPreferredClearGap,
        float minClearGap = DefaultMinClearGap,
        float hoverScale = DefaultHoverScaleHeadroom)
    {
        int safeTotal = Math.Max(1, totalTabCount);
        int gapCount = Math.Max(0, safeTotal - 1);
        float safeSlotW = Math.Max(1f, slotWidth);
        float safeVisualW = Math.Max(safeSlotW, visualTabWidth);
        float overhang = Math.Max(0f, safeVisualW - safeSlotW);
        float safeHover = Math.Max(1f, hoverScale);
        float safeMinClear = Math.Max(0f, minClearGap);
        float safePrefClear = Math.Max(safeMinClear, preferredClearGap);
        float safeAvail = Math.Max(1f, availableWidth);

        float scaleExtraRatio = safeHover - 1f;
        float prefVisualGap = safeVisualW * scaleExtraRatio + safePrefClear;
        float neededPref = safeTotal * safeVisualW + gapCount * prefVisualGap;
        if (neededPref <= safeAvail + 0.5f)
        {
            return new NativeSettingsTabBarPlan
            {
                TotalTabCount = safeTotal,
                TabWidth = safeSlotW,
                VisualTabWidth = safeVisualW,
                Separation = overhang + prefVisualGap,
                VisualGap = prefVisualGap,
                ScaledClearGap = safePrefClear,
                ScaleX = 1.0f,
                TotalUsedWidth = neededPref,
                Tightened = false,
                FitsWithoutOverflow = true,
            };
        }

        // Step 1: tighten clear gap toward minClearGap before scaling down tab plates.
        if (gapCount > 0)
        {
            float minVisualGap = safeVisualW * scaleExtraRatio + safeMinClear;
            float maxVisualGap = (safeAvail - safeTotal * safeVisualW) / gapCount;
            if (maxVisualGap >= minVisualGap)
            {
                float chosenVisualGap = Math.Clamp(maxVisualGap, minVisualGap, prefVisualGap);
                float used = safeTotal * safeVisualW + gapCount * chosenVisualGap;
                return new NativeSettingsTabBarPlan
                {
                    TotalTabCount = safeTotal,
                    TabWidth = safeSlotW,
                    VisualTabWidth = safeVisualW,
                    Separation = overhang + chosenVisualGap,
                    VisualGap = chosenVisualGap,
                    ScaledClearGap = chosenVisualGap - safeVisualW * scaleExtraRatio,
                    ScaleX = 1.0f,
                    TotalUsedWidth = used,
                    Tightened = true,
                    FitsWithoutOverflow = used <= safeAvail + 0.5f,
                };
            }
        }

        // Step 2: scale visual tab width proportionally while preserving minClearGap at hoverScale.
        float denom = safeTotal + gapCount * scaleExtraRatio;
        float fitVisualW = (safeAvail - gapCount * safeMinClear) / denom;
        float chosenVisualW = Math.Clamp(fitVisualW, 1f, safeVisualW);
        float scaleX = Math.Clamp(chosenVisualW / safeVisualW, 0.40f, 1.0f);
        float scaledOverhang = overhang * scaleX;
        float visualGap = gapCount > 0 ? chosenVisualW * scaleExtraRatio + safeMinClear : 0f;
        float chosenSlotW = Math.Max(1f, chosenVisualW - scaledOverhang);
        float totalUsed = safeTotal * chosenVisualW + gapCount * visualGap;

        return new NativeSettingsTabBarPlan
        {
            TotalTabCount = safeTotal,
            TabWidth = chosenSlotW,
            VisualTabWidth = chosenVisualW,
            Separation = scaledOverhang + visualGap,
            VisualGap = visualGap,
            ScaledClearGap = gapCount > 0 ? Math.Max(0f, visualGap - chosenVisualW * scaleExtraRatio) : safeMinClear,
            ScaleX = scaleX,
            TotalUsedWidth = totalUsed,
            Tightened = true,
            FitsWithoutOverflow = totalUsed <= safeAvail + 0.5f,
        };
    }

    /// <summary>
    /// Computes a viewport-centered 5-tab layout that strictly fits all tabs (including
    /// <paramref name="hoverScale"/> expansion and optional non-tab children sharing a
    /// <c>BoxContainer</c>) inside <c>[outerMargin, viewportWidth - outerMargin]</c> centered
    /// symmetrically at <c>viewportWidth * 0.5f</c>.
    /// </summary>
    public static NativeSettingsCenteredBarPlan ComputeViewportCenteredTabBarPlan(
        float viewportWidth,
        int totalTabCount,
        float slotWidth,
        float visualTabWidth,
        float outerMargin = DefaultViewportOuterMargin,
        float leftReserve = 0f,
        float rightReserve = 0f,
        int extraBoxItemCount = 0,
        float extraBoxItemWidth = 0f,
        float preferredClearGap = DefaultPreferredClearGap,
        float minClearGap = DefaultMinClearGap,
        float hoverScale = DefaultHoverScaleHeadroom)
    {
        int safeTabs = Math.Max(1, totalTabCount);
        int safeExtraItems = Math.Max(0, extraBoxItemCount);
        float safeVpW = Math.Max(200f, viewportWidth);
        float safeMargin = Math.Clamp(outerMargin, 0f, safeVpW * 0.1f);
        float safeHover = Math.Max(1f, hoverScale);
        float safeMinClear = Math.Max(0f, minClearGap);
        float safePrefClear = Math.Max(safeMinClear, preferredClearGap);
        float maxBarWidth = Math.Max(100f, safeVpW - 2f * safeMargin);
        float safeSlotW = Math.Max(1f, slotWidth);
        float safeVisualW = Math.Max(safeSlotW, visualTabWidth);
        float overhang = Math.Max(0f, safeVisualW - safeSlotW);
        float symSideReserve = safeExtraItems > 0 ? 0f : Math.Max(Math.Max(0f, leftReserve), Math.Max(0f, rightReserve));
        float safeExtraW = safeExtraItems > 0 ? Math.Max(0f, extraBoxItemWidth) : 0f;

        float availW = Math.Max(100f, maxBarWidth - 2f * symSideReserve - safeExtraW);
        int tabGapCount = Math.Max(0, safeTabs - 1);
        int totalBoxGapCount = Math.Max(0, safeTabs + safeExtraItems - 1);
        int extraBoxGapCount = Math.Max(0, totalBoxGapCount - tabGapCount);

        NativeSettingsTabBarPlan plan = default;
        float chosenSlotW = safeSlotW;
        int sepPx = 0;
        float totalBarWidth = 0f;
        float tabsVisualSpanW = 0f;
        float scaledTabsVisualSpanW = 0f;

        for (int iter = 0; iter < 8; iter++)
        {
            plan = ComputeSafeTabBarLayout(
                totalTabCount: safeTabs,
                availableWidth: availW,
                slotWidth: safeSlotW,
                visualTabWidth: safeVisualW,
                preferredClearGap: safePrefClear,
                minClearGap: safeMinClear,
                hoverScale: safeHover);

            chosenSlotW = Math.Max(1f, MathF.Floor(plan.TabWidth));
            float scaledOverhang = overhang * plan.ScaleX;
            float scaledVisualW = chosenSlotW + scaledOverhang;
            float hoverGrowPerTab = scaledVisualW * (safeHover - 1f);
            float minSepForClear = scaledOverhang + hoverGrowPerTab + safeMinClear;

            sepPx = Math.Max(0, (int)MathF.Floor(plan.Separation));
            if (tabGapCount > 0 && sepPx + 0.001f < minSepForClear)
            {
                int ceilSep = Math.Max(0, (int)MathF.Ceiling(minSepForClear));
                float testBarW = safeExtraItems > 0
                    ? safeTabs * chosenSlotW + safeExtraW + totalBoxGapCount * ceilSep
                    : safeTabs * chosenSlotW + tabGapCount * ceilSep + scaledOverhang + hoverGrowPerTab + 2f * symSideReserve;
                if (testBarW <= maxBarWidth)
                {
                    sepPx = ceilSep;
                }
            }

            float slotSpanW = safeTabs * chosenSlotW + tabGapCount * sepPx;
            tabsVisualSpanW = slotSpanW + scaledOverhang;
            scaledTabsVisualSpanW = tabsVisualSpanW + hoverGrowPerTab;

            float boxChildrenW = safeTabs * chosenSlotW + safeExtraW + totalBoxGapCount * sepPx;
            totalBarWidth = safeExtraItems > 0
                ? Math.Max(boxChildrenW, scaledTabsVisualSpanW)
                : scaledTabsVisualSpanW + 2f * symSideReserve;

            float excess = totalBarWidth - maxBarWidth;
            if (excess <= 0.01f)
            {
                break;
            }
            availW = Math.Max(100f, availW - Math.Max(1f, excess));
        }

        // Final integer safety clamp so BoxContainer minimum width never overflows maxBarWidth.
        float finalBoxW = safeTabs * chosenSlotW + safeExtraW + totalBoxGapCount * sepPx;
        if (safeExtraItems > 0 && finalBoxW > maxBarWidth)
        {
            float availAfterFixed = Math.Max(safeTabs, maxBarWidth - safeExtraW - totalBoxGapCount * sepPx);
            chosenSlotW = Math.Max(1f, MathF.Floor(availAfterFixed / safeTabs));
            float ratio = Math.Clamp(chosenSlotW / safeSlotW, 0.40f, 1.0f);
            float scaledOverhang = overhang * ratio;
            float hoverGrow = (chosenSlotW + scaledOverhang) * (safeHover - 1f);
            tabsVisualSpanW = safeTabs * chosenSlotW + tabGapCount * sepPx + scaledOverhang;
            scaledTabsVisualSpanW = tabsVisualSpanW + hoverGrow;
            totalBarWidth = Math.Max(safeTabs * chosenSlotW + safeExtraW + totalBoxGapCount * sepPx, scaledTabsVisualSpanW);
            plan = new NativeSettingsTabBarPlan
            {
                TotalTabCount = safeTabs,
                TabWidth = chosenSlotW,
                VisualTabWidth = chosenSlotW + scaledOverhang,
                Separation = sepPx,
                VisualGap = Math.Max(0f, sepPx - scaledOverhang),
                ScaledClearGap = tabGapCount > 0 ? Math.Max(0f, sepPx - scaledOverhang - hoverGrow) : safeMinClear,
                ScaleX = ratio,
                TotalUsedWidth = tabsVisualSpanW,
                Tightened = true,
                FitsWithoutOverflow = totalBarWidth <= maxBarWidth + 0.01f,
            };
        }

        // Ensure extra box items never inflate effective gap calculation silently.
        _ = extraBoxGapCount;

        float center = safeVpW * 0.5f;
        float barLeft = center - totalBarWidth * 0.5f;
        float barRight = center + totalBarWidth * 0.5f;
        float tabsLeft = center - tabsVisualSpanW * 0.5f;
        float tabsRight = center + tabsVisualSpanW * 0.5f;
        float scaledLeft = center - scaledTabsVisualSpanW * 0.5f;
        float scaledRight = center + scaledTabsVisualSpanW * 0.5f;
        bool fits = scaledLeft >= safeMargin - 0.5f
            && scaledRight <= safeVpW - safeMargin + 0.5f
            && barLeft >= safeMargin - 0.5f
            && barRight <= safeVpW - safeMargin + 0.5f;

        return new NativeSettingsCenteredBarPlan
        {
            Plan = plan,
            ViewportWidth = safeVpW,
            OuterMargin = safeMargin,
            SlotWidth = chosenSlotW,
            SeparationPx = sepPx,
            TotalBarWidth = totalBarWidth,
            BarLeftX = barLeft,
            BarRightX = barRight,
            TabsLeftX = tabsLeft,
            TabsRightX = tabsRight,
            ScaledTabsLeftX = scaledLeft,
            ScaledTabsRightX = scaledRight,
            FitsInsideViewport = fits,
        };
    }

    /// <summary>
    /// Computes centered visual tab rectangles (optionally applying center-anchored <paramref name="hoverScale"/>
    /// to up to two tabs) for overlap/gap verification.
    /// </summary>
    public static NativeSettingsTabRect[] ComputeCenteredTabRects(
        float startX,
        float availableWidth,
        int totalTabCount,
        float tabWidth,
        float separation,
        float tabHeight = 76f,
        float y = 0f,
        int scaledIndexA = -1,
        int scaledIndexB = -1,
        float hoverScale = 1.0f)
    {
        float[] xs = ComputeCenteredTabPositionsX(startX, availableWidth, totalTabCount, tabWidth, separation);
        NativeSettingsTabRect[] rects = new NativeSettingsTabRect[xs.Length];
        for (int i = 0; i < xs.Length; i++)
        {
            NativeSettingsTabRect r = new NativeSettingsTabRect
            {
                X = xs[i],
                Y = y,
                Width = tabWidth,
                Height = tabHeight,
            };
            if (hoverScale > 1.0001f && (i == scaledIndexA || i == scaledIndexB))
            {
                r = NativeSettingsTabRect.FromCenterScaled(r, hoverScale);
            }
            rects[i] = r;
        }
        return rects;
    }

    /// <summary>
    /// Returns the maximum pairwise intersection area (in px²) across all tab rectangles, or <c>0.0</c>
    /// when every pair is disjoint.
    /// </summary>
    public static double ComputeMaxPairwiseOverlapArea(IReadOnlyList<NativeSettingsTabRect>? rects)
    {
        if (rects == null || rects.Count < 2) return 0.0;
        double maxArea = 0.0;
        for (int i = 0; i < rects.Count; i++)
        {
            NativeSettingsTabRect a = rects[i];
            for (int j = i + 1; j < rects.Count; j++)
            {
                NativeSettingsTabRect b = rects[j];
                double ow = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
                double oh = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
                if (ow > 0.0 && oh > 0.0)
                {
                    double area = ow * oh;
                    if (area > maxArea) maxArea = area;
                }
            }
        }
        return maxArea;
    }

    /// <summary>
    /// Returns the smallest horizontal gap between adjacent rectangles sorted left-to-right.
    /// Negative values indicate overlap.
    /// </summary>
    public static float ComputeMinAdjacentHorizontalGap(IReadOnlyList<NativeSettingsTabRect>? rects)
    {
        if (rects == null || rects.Count < 2) return float.PositiveInfinity;
        NativeSettingsTabRect[] sorted = new NativeSettingsTabRect[rects.Count];
        for (int i = 0; i < rects.Count; i++) sorted[i] = rects[i];
        Array.Sort(sorted, static (a, b) => a.X.CompareTo(b.X));

        float minGap = float.PositiveInfinity;
        for (int i = 0; i < sorted.Length - 1; i++)
        {
            float gap = sorted[i + 1].X - sorted[i].Right;
            if (gap < minGap) minGap = gap;
        }
        return minGap;
    }

    /// <summary>
    /// Computes the horizontal position (<c>X</c>) for each tab slot when a tab bar is a manually
    /// positioned <c>Control</c> (non-BoxContainer), centering all <c>totalTabs</c> neatly inside
    /// <c>[startX, startX + availableWidth]</c>.
    /// </summary>
    public static float[] ComputeCenteredTabPositionsX(
        float startX,
        float availableWidth,
        int totalTabCount,
        float tabWidth,
        float separation)
    {
        int count = Math.Max(0, totalTabCount);
        float[] xs = new float[count];
        if (count == 0) return xs;

        float totalW = count * tabWidth + Math.Max(0, count - 1) * separation;
        float left = startX + Math.Max(0f, (availableWidth - totalW) * 0.5f);
        for (int i = 0; i < count; i++)
        {
            xs[i] = left + i * (tabWidth + separation);
        }
        return xs;
    }

    /// <summary>
    /// Computes a clean width for the shared <c>ModOptionsContentPanel</c> hosted inside STS2's
    /// native <c>NSettingsPanel</c> so cards align crisply without horizontal scrolling.
    /// </summary>
    public static float ComputeContentWidth(
        float containerWidth,
        float horizontalPadding = 32f,
        float minWidth = 520f,
        float maxWidth = 960f)
    {
        float safeMax = Math.Max(minWidth, maxWidth);
        float inner = containerWidth - Math.Max(0f, horizontalPadding) * 2f;
        if (inner <= 1f) return Math.Min(760f, safeMax);
        return Math.Clamp(inner, Math.Min(minWidth, Math.Max(320f, inner)), safeMax);
    }

    /// <summary>
    /// Resolves the index of <paramref name="targetName"/> in an ordered tab-name list
    /// (case-insensitive ordinal), returning -1 when absent.
    /// </summary>
    public static int ResolveSettingsTabIndex(IReadOnlyList<string>? tabNames, string? targetName)
    {
        if (tabNames == null || string.IsNullOrEmpty(targetName)) return -1;
        for (int i = 0; i < tabNames.Count; i++)
        {
            if (string.Equals(tabNames[i], targetName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Returns true when the live config signature changed since the last UI sync, enabling
    /// lightweight dirty detection between <c>F5 ModOptionsOverlay</c> and <c>Settings → BotTheSpire</c>.
    /// </summary>
    public static bool HasConfigSyncChanged(string? previousSnapshot, string? currentSnapshot)
    {
        return !string.Equals(previousSnapshot ?? "", currentSnapshot ?? "", StringComparison.Ordinal);
    }
}
