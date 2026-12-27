using System;
using System.Globalization;

namespace BotTheSpire.Driver.Agency;

/// <summary>
/// Beat 1 pre-commit decision for high-impulse / divergent AI plays.
/// </summary>
public enum TelegraphDecisionKind : byte
{
    NormalPlay = 0,
    Telegraph = 1,
    SilentCrime = 2,
}

/// <summary>
/// Context evaluated before committing a notable/high-impulse bot move.
/// </summary>
public readonly struct TelegraphEvaluationInput
{
    public string Personality { get; init; }
    public string OceanTag { get; init; }

    /// <summary>Optional explicit Extraversion in [-1, +1] (low=-1, med=0, high=+1).</summary>
    public float? Extraversion { get; init; }

    /// <summary>Optional explicit Agreeableness in [-1, +1] (low=-1, med=0, high=+1).</summary>
    public float? Agreeableness { get; init; }

    /// <summary>Live tilt axis in [-1, +1]; higher tilt suppresses telegraphing in favor of silent crimes.</summary>
    public float MoodTilt { get; init; }

    /// <summary>True when the move diverges meaningfully from baseline or represents a high-impulse spike.</summary>
    public bool IsImpulsePlay { get; init; }

    /// <summary>Normalized impulse magnitude (&gt;= 0.0, e.g., |delta pwin pp| / 10f or spike intensity).</summary>
    public float ImpulseMagnitude { get; init; }

    /// <summary>Short description of the move being committed (e.g., "Fire Potion", "3x Defend", "Smith Bash").</summary>
    public string ActionSummary { get; init; }

    public int Hp { get; init; }
    public int MaxHp { get; init; }
}

/// <summary>
/// Result of Beat 1 evaluation: either normal commit, a High-E Telegraph with a 1.5s counter-ping window,
/// or a Low/Med-E Silent Crime logged into ActionEpisodeBuffer without saying a word.
/// </summary>
public readonly struct TelegraphDecision
{
    public TelegraphDecisionKind Kind { get; init; }
    public float TelegraphProbability { get; init; }
    public ulong CounterPingWindowMs { get; init; }
    public bool MarkSilentCrime { get; init; }
    public string TelegraphLine { get; init; }
}

/// <summary>
/// Pure-C# Beat 1 Telegraph vs. Silent Crime classifier (docs/HUMAN_LIKE_MODELS.md §3 Beat 1).
/// High-Extraversion bots warn the squad ("nah I'm going all in") and open a brief 1.5s counter-ping
/// window integrated with ManualHold; Low/Med-Extraversion or tilted bots commit silently and wait
/// to see if the human interrogates them in Beat 2.
/// </summary>
public static class TelegraphPolicy
{
    /// <summary>Default 1.5s counter-ping hold window for Beat 1 telegraphs.</summary>
    public const ulong DefaultCounterPingWindowMs = 1500UL;

    /// <summary>Minimum impulse magnitude required before classifying a move as Telegraph vs SilentCrime.</summary>
    public const float DefaultImpulseThreshold = 0.25f;

    /// <summary>
    /// Computes Beat 1 telegraph probability:
    /// <c>p_telegraph = sigmoid(1.4 * E + 0.8 * A - 0.9 * Tilt - 0.3)</c>.
    /// </summary>
    public static float ComputeTelegraphProbability(
        string? oceanTag,
        string? personality,
        float moodTilt,
        float? extraversionOverride = null,
        float? agreeablenessOverride = null)
    {
        float e = extraversionOverride.HasValue
            ? Math.Clamp(extraversionOverride.Value, -1f, 1f)
            : NegotiationGate.ParseOceanTrait(oceanTag, personality, 'E');
        float a = agreeablenessOverride.HasValue
            ? Math.Clamp(agreeablenessOverride.Value, -1f, 1f)
            : NegotiationGate.ParseOceanTrait(oceanTag, personality, 'A');
        float tilt = Math.Clamp(moodTilt, -1f, 1f);

        float logit = (1.4f * e) + (0.8f * a) - (0.9f * tilt) - 0.3f;
        return 1f / (1f + MathF.Exp(-Math.Clamp(logit, -16f, 16f)));
    }

    /// <summary>
    /// Classifies an upcoming move as <see cref="TelegraphDecisionKind.NormalPlay"/>,
    /// <see cref="TelegraphDecisionKind.Telegraph"/> (with terse warning + 1.5s counter-ping window),
    /// or <see cref="TelegraphDecisionKind.SilentCrime"/> (silent execution, logged for Beat 2).
    /// </summary>
    public static TelegraphDecision Evaluate(in TelegraphEvaluationInput input, Random? rng = null)
    {
        if (!input.IsImpulsePlay && input.ImpulseMagnitude < DefaultImpulseThreshold)
        {
            return new TelegraphDecision
            {
                Kind = TelegraphDecisionKind.NormalPlay,
                TelegraphProbability = 0f,
                CounterPingWindowMs = 0UL,
                MarkSilentCrime = false,
                TelegraphLine = "",
            };
        }

        rng ??= Random.Shared;
        float pTelegraph = ComputeTelegraphProbability(
            input.OceanTag,
            input.Personality,
            input.MoodTilt,
            input.Extraversion,
            input.Agreeableness);

        if (rng.NextDouble() < pTelegraph)
        {
            return new TelegraphDecision
            {
                Kind = TelegraphDecisionKind.Telegraph,
                TelegraphProbability = pTelegraph,
                CounterPingWindowMs = DefaultCounterPingWindowMs,
                MarkSilentCrime = false,
                TelegraphLine = BuildTelegraphLine(input),
            };
        }

        return new TelegraphDecision
        {
            Kind = TelegraphDecisionKind.SilentCrime,
            TelegraphProbability = pTelegraph,
            CounterPingWindowMs = 0UL,
            MarkSilentCrime = true,
            TelegraphLine = "",
        };
    }

    /// <summary>
    /// Detects terse human counter-ping replies ("no", "stop", "don't", "abort", "wait") that cancel
    /// an active 1.5s Beat 1 telegraphed impulse before it executes.
    /// </summary>
    public static bool IsAbortCounterPingText(string? rawChat)
    {
        if (string.IsNullOrWhiteSpace(rawChat)) return false;
        string lower = rawChat.Trim().ToLowerInvariant();
        return lower is "no" or "nope" or "nah" or "stop" or "abort" or "cancel" or "don't" or "dont" or "wait" or "hold" or "x"
            || lower.StartsWith("no ", StringComparison.Ordinal)
            || lower.StartsWith("don't ", StringComparison.Ordinal)
            || lower.StartsWith("dont ", StringComparison.Ordinal)
            || lower.StartsWith("stop ", StringComparison.Ordinal);
    }

    /// <summary>Builds a terse 2-6 word pre-commit telegraph line for High-E bots.</summary>
    public static string BuildTelegraphLine(in TelegraphEvaluationInput input)
    {
        string action = (input.ActionSummary ?? "").Trim();
        string lower = action.ToLowerInvariant();
        bool stoic = string.Equals(input.Personality?.Trim(), "Stoic", StringComparison.OrdinalIgnoreCase);

        if (lower.Contains("potion", StringComparison.Ordinal) || lower.Contains("pot", StringComparison.Ordinal))
        {
            return stoic ? $"Using {action}." : $"sending {action}";
        }
        if (lower.Contains("smith", StringComparison.Ordinal) || lower.Contains("upgrade", StringComparison.Ordinal))
        {
            return input.Hp > 0 && input.MaxHp > 0 && input.Hp * 2 <= input.MaxHp
                ? string.Format(CultureInfo.InvariantCulture, "greeding Smith at {0} HP", input.Hp)
                : "greeding Smith here";
        }
        if (lower.Contains("elite", StringComparison.Ordinal))
        {
            return "clicking the elite";
        }
        if (lower.Contains("defend", StringComparison.Ordinal) || lower.Contains("block", StringComparison.Ordinal))
        {
            return stoic ? "Stacking block." : "turtling up here";
        }
        if (!string.IsNullOrEmpty(action))
        {
            return stoic ? $"Playing {action}." : $"nah I'm sending {action}";
        }
        return stoic ? "Committing." : "nah I'm going all in";
    }
}
