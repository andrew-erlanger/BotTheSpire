using System;

namespace BotTheSpire.Ui;

/// <summary>
/// Pure-C# (zero-Godot) WCAG 2.1 relative luminance and contrast ratio math plus canonical
/// high-contrast palette values for HUD pill interactive buttons (<c>%</c>, <c>⚙</c>, <c>[?]</c>,
/// and <c>🎓 Live Tutor</c>). Shared by <see cref="AiLobbyOverlay"/>
/// and offline Tier 1 xUnit tests.
/// </summary>
public static class UiContrastMath
{
    // Inactive HUD pill buttons (%, ⚙, inactive Live Tutor):
    // Warm ivory / bright parchment on elevated weathered slate-teal (#23464E) -> ~8.56:1 WCAG AAA
    public const float PillInactiveTextR = 0.950f;
    public const float PillInactiveTextG = 0.920f;
    public const float PillInactiveTextB = 0.840f;

    public const float PillInactiveBgR = 0.1373f; // #23
    public const float PillInactiveBgG = 0.2745f; // #46
    public const float PillInactiveBgB = 0.3059f; // #4E

    public const float PillInactiveBorderR = 0.580f;
    public const float PillInactiveBorderG = 0.720f;
    public const float PillInactiveBorderB = 0.690f;

    // Active HUD pill buttons (active %, [?], active Live Tutor):
    // Bright antique-gold (#F5D66B) on lifted warm gold tint (#3E361E) -> ~8.39:1 WCAG AAA
    public const float PillActiveTextR = 0.9608f; // #F5
    public const float PillActiveTextG = 0.8392f; // #D6
    public const float PillActiveTextB = 0.4196f; // #6B

    public const float PillActiveBgR = 0.2431f; // #3E
    public const float PillActiveBgG = 0.2118f; // #36
    public const float PillActiveBgB = 0.1176f; // #1E

    public const float PillActiveBorderR = 0.910f; // #E8
    public const float PillActiveBorderG = 0.776f; // #C6
    public const float PillActiveBorderB = 0.376f; // #60

    // Probability % badge pills (AutopilotProbOverlay — all wrapped in crisp 3px solid black outer borders):
    // 1. Gold #1 GM Pick (★ XX%): bright antique gold (#FFDF61) on rich warm ochre (#4D3C16) -> > 7.5:1 WCAG AAA
    public const float ProbTopBgR = 0.302f;
    public const float ProbTopBgG = 0.235f;
    public const float ProbTopBgB = 0.086f;
    public const float ProbTopTextR = 1.000f;
    public const float ProbTopTextG = 0.875f;
    public const float ProbTopTextB = 0.380f;

    // 2. Blue/Teal Runner-Up (XX%): crisp ivory (#FCFAF1) on rich deep arcane teal (#1E5A6E) -> > 7.2:1 WCAG AAA
    public const float ProbRunnerBgR = 0.118f;
    public const float ProbRunnerBgG = 0.353f;
    public const float ProbRunnerBgB = 0.431f;
    public const float ProbRunnerTextR = 0.988f;
    public const float ProbRunnerTextG = 0.980f;
    public const float ProbRunnerTextB = 0.945f;

    // 3. Crimson Low-Warn (⚠ 0%): crisp warm ivory-rose (#FFEEE8) on rich dried crimson (#692223) -> > 9.5:1 WCAG AAA
    public const float ProbWarnBgR = 0.412f;
    public const float ProbWarnBgG = 0.133f;
    public const float ProbWarnBgB = 0.137f;
    public const float ProbWarnTextR = 1.000f;
    public const float ProbWarnTextG = 0.933f;
    public const float ProbWarnTextB = 0.910f;

    /// <summary>Converts a single sRGB channel in <c>[0, 1]</c> to linear light per WCAG 2.1.</summary>
    public static float LinearizeChannel(float srgb)
    {
        float c = float.IsFinite(srgb) ? Math.Clamp(srgb, 0f, 1f) : 0f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    /// <summary>Computes WCAG 2.1 relative luminance in <c>[0, 1]</c> for an sRGB triple.</summary>
    public static float RelativeLuminance(float r, float g, float b)
    {
        return 0.2126f * LinearizeChannel(r)
            + 0.7152f * LinearizeChannel(g)
            + 0.0722f * LinearizeChannel(b);
    }

    /// <summary>
    /// Computes WCAG 2.1 contrast ratio in <c>[1, 21]</c> between two opaque sRGB colors.
    /// </summary>
    public static float ContrastRatio(float r1, float g1, float b1, float r2, float g2, float b2)
    {
        float l1 = RelativeLuminance(r1, g1, b1);
        float l2 = RelativeLuminance(r2, g2, b2);
        float hi = MathF.Max(l1, l2);
        float lo = MathF.Min(l1, l2);
        return (hi + 0.05f) / (lo + 0.05f);
    }

    /// <summary>
    /// Composites a foreground color with alpha <paramref name="fgA"/> over an opaque background
    /// color before computing WCAG 2.1 contrast ratio, so semi-transparent/dim text is penalized accurately.
    /// </summary>
    public static float ContrastRatioOverOpaque(
        float fgR, float fgG, float fgB, float fgA,
        float bgR, float bgG, float bgB)
    {
        float a = float.IsFinite(fgA) ? Math.Clamp(fgA, 0f, 1f) : 1f;
        float r = fgR * a + bgR * (1f - a);
        float g = fgG * a + bgG * (1f - a);
        float b = fgB * a + bgB * (1f - a);
        return ContrastRatio(r, g, b, bgR, bgG, bgB);
    }
}
