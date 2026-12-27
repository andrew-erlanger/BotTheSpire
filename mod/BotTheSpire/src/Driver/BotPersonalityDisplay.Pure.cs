using System;
using BotTheSpire.Brain;

namespace BotTheSpire.Driver;

/// <summary>
/// Zero-Godot, zero-MegaCrit pure-C# personality IDs, display formatting, UI cycle order,
/// accessible accent RGB tuples, and Pure-GM argmax chaos/temperature clamping shared by
/// <see cref="BotPersonality"/>, UI surfaces, and offline <c>BotTheSpire.Tests</c>.
/// </summary>
public static class BotPersonalityDisplay
{
    public const string Balanced = "Balanced";
    public const string HypeMan = "HypeMan";
    public const string Tryhard = "Tryhard";
    public const string Gremlin = "Gremlin";
    public const string Stoic = "Stoic";
    public const string Clown = "Clown";

    /// <summary>
    /// Threshold at or below which sampling temperature is treated as <c>0.00</c> (pure deterministic argmax,
    /// zero softmax sampling noise). Independent of Max Regret Cap (<c>ε</c>): when <c>ε &gt; 0%</c> and
    /// <c>T &lt;= 0.001</c>, bots take deterministic <c>argmax(z_a + role_bias)</c> inside <c>A_ε</c>.
    /// </summary>
    public const float PureGmTempEpsilon = 0.001f;

    /// <summary>Canonical ID order — preserved untouched to guard the training schema.</summary>
    public static readonly string[] All =
    {
        Balanced,
        HypeMan,
        Tryhard,
        Gremlin,
        Stoic,
        Clown,
    };

    /// <summary>Serious-to-chaotic order used in the in-run Control Deck 2x3 personality picker and quick-cycle.</summary>
    public static readonly string[] UiCycleOrder =
    {
        Balanced,
        Tryhard,
        Stoic,
        HypeMan,
        Clown,
        Gremlin,
    };

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Balanced;
        string trimmed = value.Trim();
        if (trimmed.Equals(Balanced, StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Steady", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Norm", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Default", StringComparison.OrdinalIgnoreCase))
        {
            return Balanced;
        }
        if (trimmed.Equals(HypeMan, StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Hype Man", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Hype", StringComparison.OrdinalIgnoreCase))
        {
            return HypeMan;
        }
        if (trimmed.Equals(Tryhard, StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Try", StringComparison.OrdinalIgnoreCase))
        {
            return Tryhard;
        }
        if (trimmed.Equals(Gremlin, StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Chaos Gremlin", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Grem", StringComparison.OrdinalIgnoreCase))
        {
            return Gremlin;
        }
        if (trimmed.Equals(Stoic, StringComparison.OrdinalIgnoreCase))
        {
            return Stoic;
        }
        if (trimmed.Equals(Clown, StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Jester", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Circus", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("🤡 Clown", StringComparison.OrdinalIgnoreCase))
        {
            return Clown;
        }
        return Balanced;
    }

    public static string Next(string? current)
    {
        string norm = Normalize(current);
        int idx = Array.IndexOf(All, norm);
        return All[(idx + 1) % All.Length];
    }

    public static string NextForUi(string? current)
    {
        string norm = Normalize(current);
        int idx = Array.IndexOf(UiCycleOrder, norm);
        if (idx < 0) idx = 0;
        return UiCycleOrder[(idx + 1) % UiCycleOrder.Length];
    }

    public static bool IsCustom(string? personality) =>
        !string.Equals(Normalize(personality), Balanced, StringComparison.Ordinal);

    public static string FormatDisplayName(string? personality) => Normalize(personality) switch
    {
        HypeMan => "📣 Hype Man",
        Tryhard => "🤓 Tryhard",
        Gremlin => "😈 Gremlin",
        Stoic => "🗿 Stoic",
        Clown => "🤡 Clown",
        _ => "🧭 Steady",
    };

    public static string FormatShortBadge(string? personality) => Normalize(personality) switch
    {
        HypeMan => "📣 Hype Man",
        Tryhard => "🤓 Tryhard",
        Gremlin => "😈 Gremlin",
        Stoic => "🗿 Stoic",
        Clown => "🤡 Clown",
        _ => "🧭 Steady",
    };

    public static string FormatIconOnly(string? personality) => Normalize(personality) switch
    {
        HypeMan => "📣",
        Tryhard => "🤓",
        Gremlin => "😈",
        Stoic => "🗿",
        Clown => "🤡",
        _ => "🧭",
    };

    public static string FormatTooltip(string? personality) => Normalize(personality) switch
    {
        HypeMan => "Hype Man (+0.15 T offset when T>0 & ε>0%): Celebrates clutch plays, kills & big blocks, and encourages you on big mistakes!",
        Tryhard => "Tryhard (+0.00 T offset): Tight blunder detection (3–4.5% drop) & sweaty analytical EV callouts.",
        Gremlin => "Gremlin (+0.42 T offset when T>0 & ε>0%): Loves attacks, elites & offensive potions; roasts playing safe. ε=0% keeps play pure argmax.",
        Stoic => "Stoic (+0.00 T offset): Terse 1–4 word deadpan callouts. Zero fluff.",
        Clown => "Clown (+0.38 T offset when T>0 & ε>0%): Max-theatrics deadpan jester — eager map doodler, capped by ΔP(win) ≤ ε.",
        _ => "Steady (+0.00 T offset): Balanced teammate callouts and standard optimal SpireNet pacing.",
    };

    /// <summary>WCAG-friendly (&gt;= 4.5:1 on dark slate #1E2B30) foreground RGB triples in [0, 1].</summary>
    public static (float R, float G, float B) AccentRgb(string? personality) => Normalize(personality) switch
    {
        HypeMan => (0.937f, 0.784f, 0.318f),  // #EFC851 StsColors.gold
        Tryhard => (0.498f, 0.753f, 0.812f),  // #7FC0CF bright sea-teal (>= 6.5:1 on #1E2B30)
        Gremlin => (0.878f, 0.510f, 0.447f),  // #E08272 bright terracotta (>= 5.1:1 on #1E2B30)
        Stoic => (0.722f, 0.761f, 0.780f),    // #B8C2C7 weathered pewter
        Clown => (0.949f, 0.455f, 0.545f),    // #F2748B circus coral-rose
        _ => (0.847f, 0.824f, 0.757f),        // #D8D2C1 warm cream
    };

    public static float TemperatureOffset(string? personality) => Normalize(personality) switch
    {
        HypeMan => 0.15f,
        Gremlin => 0.42f,
        Clown => 0.38f,
        Tryhard => 0.0f,
        Stoic => 0.0f,
        _ => 0.0f,
    };

    /// <summary>
    /// Returns the active Max Regret Cap level (<c>ε</c>), normalized to <c>0..3</c>, independently of
    /// <paramref name="baseTemperature"/> so all four quadrants of <c>(T, ε)</c> work cleanly:
    /// <list type="bullet">
    ///   <item><c>ε = 0%</c> (any <c>T</c>): pure optimal argmax (<c>A_0 = {argmax z_a}</c>; <c>T</c> has no effect).</item>
    ///   <item><c>ε &gt; 0%, T = 0.00</c>: deterministic <c>argmax(z_a + role_bias)</c> s.t. <c>ΔP(win) ≤ ε</c>.</item>
    ///   <item><c>ε &gt; 0%, T &gt; 0.00</c>: softmax sampling at <c>T</c> over tilted logits s.t. <c>ΔP(win) ≤ ε</c>.</item>
    /// </list>
    /// </summary>
    public static int EffectivePlayChaos(float baseTemperature, int personalityChaos) =>
        BotSoul.NormalizePersonalityChaos(personalityChaos);

    /// <summary>
    /// Computes effective sampling temperature for a seat:
    /// <list type="bullet">
    ///   <item>If <c>ε == 0%</c> (<see cref="BotSoul.ChaosOff"/>): returns <c>0.0f</c> regardless of <paramref name="baseTemperature"/> (argmax locked).</item>
    ///   <item>If <paramref name="baseTemperature"/> is <c>NaN</c> or <c>&lt;= 0.001</c>: returns <c>0.0f</c> (deterministic role-tilted argmax inside <c>A_ε</c>, no role temp offset).</item>
    ///   <item>Otherwise: returns <c>clamp(baseTemperature + offset(role) * scale(ε), 0.0, 1.5)</c>.</item>
    /// </list>
    /// </summary>
    public static float EffectiveTemperature(float baseTemperature, string? personality, int personalityChaos = BotSoul.ChaosSubtle)
    {
        int effectiveChaos = BotSoul.NormalizePersonalityChaos(personalityChaos);
        if (effectiveChaos <= BotSoul.ChaosOff)
        {
            return 0.0f;
        }
        if (!float.IsFinite(baseTemperature) || baseTemperature <= PureGmTempEpsilon)
        {
            return 0.0f;
        }
        float tempScale = BotSoul.GetChaosTemperatureScale(effectiveChaos);
        return Math.Clamp(baseTemperature + (TemperatureOffset(personality) * tempScale), 0.0f, 1.5f);
    }

    /// <summary>
    /// Returns true when combat action selection must run through <c>SafeRegretProjector</c>.
    /// Whenever <c>ε == 0%</c>, skips projection for zero-overhead raw argmax; whenever <c>ε &gt; 0%</c>,
    /// routes any seat with role bias (even at <c>T = 0.00</c>) or positive temperature through <c>SafeRegretProjector</c>.
    /// </summary>
    public static bool ShouldUseSafeRegretProjection(int effectiveChaos, float seatTemp, bool hasSeatBias)
    {
        if (effectiveChaos <= BotSoul.ChaosOff) return false;
        return hasSeatBias || seatTemp > PureGmTempEpsilon;
    }

    /// <summary>
    /// Returns true when an entire multi-seat combat query should request raw logits so per-seat
    /// <c>SafeRegretProjector</c> can bound any seat with role tilt (even at <c>T = 0.00</c>) or non-zero effective temperature.
    /// </summary>
    public static bool ShouldRequestRawLogitsForSafeProjection(
        float baseTemperature,
        int personalityChaos,
        bool hasAnyPersonalityBias,
        bool hasAnyNonZeroSeatTemp)
    {
        int effectiveChaos = EffectivePlayChaos(baseTemperature, personalityChaos);
        if (effectiveChaos <= BotSoul.ChaosOff) return false;
        return hasAnyPersonalityBias || hasAnyNonZeroSeatTemp;
    }
}
