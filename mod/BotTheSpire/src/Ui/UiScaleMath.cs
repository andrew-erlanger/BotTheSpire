using System;

namespace BotTheSpire.Ui;

/// <summary>
/// Pure-C# (zero-Godot) UI scaling math shared by <see cref="Sts2Theme"/> and offline Tier 1 xUnit tests.
/// Single source of truth for user-facing global UI scale presets (85%–150%), the promoted comfortable
/// <see cref="DefaultBaselineMultiplier"/> (1.40× so 100% default feels crisp and generous out of the box),
/// vector font scaling (with a readable &gt;= 13px floor for primary text), and proportional pixel sizing.
/// </summary>
public static class UiScaleMath
{
    public const float MinScale = 0.85f;
    public const float MaxScale = 1.50f;
    public const float AutoMinScale = 0.85f;
    public const float AutoMaxScale = 1.15f;

    /// <summary>
    /// Promoted comfortable default baseline multiplier (Playtest #1):
    /// promotes the previous ~140–150% sizing to the new 100% default out of the box
    /// while keeping the user-facing [85%, 100%, 115%, 130%, 150%] presets clean &amp; monotonic.
    /// </summary>
    public const float DefaultBaselineMultiplier = 1.40f;
    public const float MinEffectiveScale = MinScale * DefaultBaselineMultiplier; // 1.19f
    public const float MaxEffectiveScale = MaxScale * DefaultBaselineMultiplier; // 2.10f

    public static readonly float[] Presets = { 0.85f, 1.00f, 1.15f, 1.30f, 1.50f };

    /// <summary>
    /// Normalizes a saved or user-provided UI scale override:
    /// <c>0.0f</c> means Auto; any positive value is clamped into <c>[0.85, 1.50]</c>.
    /// </summary>
    public static float NormalizeOverride(float val) =>
        (!float.IsFinite(val) || val <= 0.01f) ? 0.0f : Math.Clamp(val, MinScale, MaxScale);

    /// <summary>
    /// Computes the user-facing UI scale preset factor in <c>[0.85, 1.50]</c> (1.00 = 100% at 1080p)
    /// used by Mod Options preset highlighting and Auto (%) readout.
    /// </summary>
    public static float ComputeUserScale(float viewportHeight, float overrideScale)
    {
        if (float.IsFinite(overrideScale) && overrideScale > 0.01f)
        {
            return Math.Clamp(overrideScale, MinScale, MaxScale);
        }
        float h = (float.IsFinite(viewportHeight) && viewportHeight > 100f) ? viewportHeight : 1080f;
        return Math.Clamp(h / 1080f, AutoMinScale, AutoMaxScale);
    }

    /// <summary>
    /// Computes the live effective UI scale from viewport height and optional user override,
    /// incorporating <see cref="DefaultBaselineMultiplier"/> so 100% renders comfortably large out of the box.
    /// </summary>
    public static float ComputeEffectiveScale(float viewportHeight, float overrideScale) =>
        ComputeUserScale(viewportHeight, overrideScale) * DefaultBaselineMultiplier;

    /// <summary>
    /// Scales a vector font size cleanly with <paramref name="scale"/>.
    /// Clamps primary readable body/header text to &gt;= 13px at 100% scale (or &gt;= 11px at 85%),
    /// while allowing explicitly tagged subtle hint/footer captions down to 11px at 100% (10px at 85%).
    /// </summary>
    public static int ScaledFont(int basePx, float scale = 1.0f, bool allowSubtleSmall = false)
    {
        float s = float.IsFinite(scale) ? Math.Clamp(scale, MinScale, MaxEffectiveScale) : 1.0f;
        int raw = (int)MathF.Round(Math.Max(8, basePx) * s);
        if (allowSubtleSmall)
        {
            int minSubtle = s >= 0.99f ? 11 : 10;
            return Math.Max(minSubtle, raw);
        }
        int minPrimary = s >= 0.99f ? 13 : 11;
        return Math.Max(minPrimary, raw);
    }

    /// <summary>Scales a layout dimension (panel width, button height, spacing) proportionally.</summary>
    public static float ScaledPx(float basePx, float scale = 1.0f)
    {
        float s = float.IsFinite(scale) ? Math.Clamp(scale, MinScale, MaxEffectiveScale) : 1.0f;
        return MathF.Round(basePx * s);
    }

    /// <summary>Scales an integer padding/spacing value proportionally with an optional minimum.</summary>
    public static int ScaledInt(int basePx, float scale = 1.0f, int minPx = 1)
    {
        float s = float.IsFinite(scale) ? Math.Clamp(scale, MinScale, MaxEffectiveScale) : 1.0f;
        return Math.Max(minPx, (int)MathF.Round(basePx * s));
    }

    /// <summary>Returns the nearest preset index (0..4) for highlighting in the segmented UI scale bar.</summary>
    public static int NearestPresetIndex(float userScale)
    {
        float s = float.IsFinite(userScale) ? Math.Clamp(userScale, MinScale, MaxScale) : 1.0f;
        int bestIdx = 1; // 100%
        float bestDist = float.MaxValue;
        for (int i = 0; i < Presets.Length; i++)
        {
            float d = MathF.Abs(Presets[i] - s);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }
}
