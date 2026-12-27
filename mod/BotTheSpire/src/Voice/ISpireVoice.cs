using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace BotTheSpire.Voice;

/// <summary>
/// Canonical structured <see cref="SpireVoiceRequest.CanvasEvent"/> formatters aligned 1:1
/// with <c>companion SpireGPT schema</c> (<c>CANVAS_CHAT</c> mode).
/// </summary>
public static class MapCanvasEvent
{
    public static string NormalizeToken(string? raw, string fallback = "abstract")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string clean = raw.Trim().ToLowerInvariant().Replace(' ', '_');
        return clean.Length > 0 ? clean : fallback;
    }

    public static string DefacedBotDoodle(int targetSeat, string botArtLabel, string style, int overlapPct)
    {
        string art = NormalizeToken(botArtLabel, "doodle");
        string normStyle = string.Equals(style, "X_SCRIBBLE", StringComparison.OrdinalIgnoreCase)
            ? "X_SCRIBBLE"
            : "OVERDRAW";
        int pct = Math.Clamp(overlapPct, 0, 100);
        return string.Format(
            CultureInfo.InvariantCulture,
            "HUMAN_DEFACED_BOT_DOODLE(target=S{0}, bot_art={1}, style={2}, overlap={3}%)",
            targetSeat, art, normStyle, pct);
    }

    public static string AddedToBotDoodle(int targetSeat, string botArtLabel, string position)
    {
        string art = NormalizeToken(botArtLabel, "doodle");
        string pos = (position ?? "beside").Trim().ToLowerInvariant() switch
        {
            "above" => "above",
            "below" => "below",
            _ => "beside",
        };
        return string.Format(
            CultureInfo.InvariantCulture,
            "HUMAN_ADDED_TO_BOT_DOODLE(target=S{0}, bot_art={1}, position={2})",
            targetSeat, art, pos);
    }

    public static string DrewMargin(string artLabel, float prob, int strokeCount)
    {
        string art = NormalizeToken(artLabel, "abstract");
        float p = float.IsFinite(prob) ? Math.Clamp(prob, 0f, 1f) : 0f;
        int n = Math.Max(1, strokeCount);
        return string.Format(
            CultureInfo.InvariantCulture,
            "HUMAN_DREW_MARGIN(art={0}({1:F2}), strokes={2})",
            art, p, n);
    }

    public static string DrewNearNode(string artLabel, float prob, int floorRow, string nodeType)
    {
        string art = NormalizeToken(artLabel, "abstract");
        float p = float.IsFinite(prob) ? Math.Clamp(prob, 0f, 1f) : 0f;
        int row = Math.Max(1, floorRow);
        string type = string.IsNullOrWhiteSpace(nodeType)
            ? "NODE"
            : nodeType.Trim().ToUpperInvariant().Replace(' ', '_');
        return string.Format(
            CultureInfo.InvariantCulture,
            "HUMAN_DREW_NEAR_NODE(art={0}({1:F2}), node=F{2}_{3})",
            art, p, row, type);
    }
}

/// <summary>
/// Canonical request payload for the unified SpireVoice bus (TUTOR, BANTER, DIRECTIVE, FREE_CHAT, CANVAS_CHAT).
/// Self-contained and decoupled from Godot UI / STS2 live state so both offline SpireGPT
/// (<see cref="SpireGptVoice"/>) and deterministic heuristic fallbacks share one clean contract.
/// </summary>
public sealed class SpireVoiceRequest
{
    /// <summary>Canonical mode: "TUTOR" | "BANTER" | "DIRECTIVE" | "FREE_CHAT" | "CANVAS_CHAT".</summary>
    public string Mode { get; init; } = "BANTER";

    /// <summary>Seat index of the speaking bot (0-3).</summary>
    public int SpeakerSeat { get; init; }

    /// <summary>Personality archetype (Grandmaster, Balanced, HypeMan, Tryhard, Gremlin, Stoic, Clown).</summary>
    public string Personality { get; init; } = "Balanced";

    /// <summary>Compact OCEAN trait tag (e.g. "O:med C:med E:med A:med N:low", optional).</summary>
    public string OceanTag { get; init; } = "";

    /// <summary>Signature bot quirk / flavor note (optional, <=8 words).</summary>
    public string Quirk { get; init; } = "";

    /// <summary>Inter-seat relationship dynamic (Bromance, Neutral, Rivalry, or "Rivalry->Ironclad").</summary>
    public string RelationDynamic { get; init; } = "Neutral";

    /// <summary>Compact grounded game state summary matching schema.py CTX/NET/FACT budget.</summary>
    public string StateSummary { get; init; } = "";

    /// <summary>Grounded event fact detail for FACT: line (optional).</summary>
    public string EventDetail { get; init; } = "";

    /// <summary>Preformatted NET: line for TUTOR mode (pwin + top actions, optional).</summary>
    public string NetLine { get; init; } = "";

    /// <summary>Map/doodle canvas event description (e.g. sketch prediction or co-doodle ping, optional).</summary>
    public string CanvasEvent { get; init; } = "";

    /// <summary>Recent player chat, tutor question, or directive utterance (optional).</summary>
    public string RecentChat { get; init; } = "";

    /// <summary>Rolling squad chat history lines for RECENT: header (optional).</summary>
    public string[]? RecentSquadChat { get; init; }

    /// <summary>Maximum generated tokens (default 48 per SpireGPT schema).</summary>
    public int MaxTokens { get; init; } = 48;

    // Optional structured metadata for exact schema.py formatting when available
    public int Act { get; init; } = 1;
    public int Floor { get; init; } = 1;
    public string Screen { get; init; } = "COMBAT";
    public int RoundNumber { get; init; } = 1;
    public string Character { get; init; } = "Ironclad";
    public string EventType { get; init; } = "";
    public float? PwinPct { get; init; }
    public float? DeltaPwinPp { get; init; }
    public string[]? ValidEnemies { get; init; }
    public string[]? ValidArchetypes { get; init; }
    public string GlossaryLine { get; init; } = "";
    public string[]? EmergentTags { get; init; }
    /// <summary>Optional live dynamical mood tag (e.g. "MOOD=HUBRIS_SPIKE", "MOOD=TILTED", "MOOD=LOCKED_IN", "MOOD=CHILL").</summary>
    public string MoodTag { get; init; } = "";
    /// <summary>Optional explicit step-0 [SILENT] logit offset computed by SocialHawkesProcess.</summary>
    public float? HawkesSilentLogitOffset { get; init; }
    /// <summary>Optional explicit sampling temperature override for social modes (e.g. Insanity/2AM map banter).</summary>
    public float? TemperatureOverride { get; init; }
    public float Temperature { get; init; } = 0.0f;
    public int TimeoutMs { get; init; } = 1800;
}

/// <summary>
/// Parsed response from <see cref="ISpireVoice"/>.
/// Carries clean spoken text plus structured control tokens ([SILENT], [DOODLE:...], [CMD:...]).
/// </summary>
public sealed class SpireVoiceReply
{
    public static readonly SpireVoiceReply SilentFallback = new SpireVoiceReply
    {
        Text = "",
        IsSilent = true,
        DoodleCommand = null,
        DirectiveCommands = Array.Empty<string>(),
        Source = "fallback",
    };

    /// <summary>Clean spoken text with control tokens stripped (empty if <see cref="IsSilent"/>).</summary>
    public string Text { get; init; } = "";

    /// <summary>True if the voice chose to stay silent ([SILENT]) or returned no speech.</summary>
    public bool IsSilent { get; init; }

    /// <summary>Optional parsed doodle command payload from [DOODLE:...] (e.g. "crown", "skull").</summary>
    public string? DoodleCommand { get; init; }

    /// <summary>Parsed directive commands from [CMD:...] tokens (e.g. "FOCUS=Jaw Worm", "STANCE=Safe", "WAIT").</summary>
    public string[] DirectiveCommands { get; init; } = Array.Empty<string>();

    /// <summary>Origin backend: "spiregpt" | "custom_llm" | "fallback".</summary>
    public string Source { get; init; } = "fallback";

    /// <summary>End-to-end generation latency in milliseconds.</summary>
    public double LatencyMs { get; init; }

    /// <summary>Exact prompt sent to the neural/LLM backend (truncated safely to &lt;= 600 chars for diagnostics).</summary>
    public string Prompt { get; init; } = "";

    /// <summary>Raw pre-sanitized neural/LLM output text (truncated safely to &lt;= 600 chars for diagnostics).</summary>
    public string RawOutput { get; init; } = "";

    public bool HasDirectives => DirectiveCommands != null && DirectiveCommands.Length > 0;
    public bool HasDoodle => !string.IsNullOrWhiteSpace(DoodleCommand);
    public bool IsFromSpireGpt => string.Equals(Source, "spiregpt", StringComparison.OrdinalIgnoreCase);
    public bool IsFromNeural => IsFromSpireGpt || string.Equals(Source, "custom_llm", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Unified voice generation bus for BotTheSpire (Tutor explanations, Co-op Banter,
/// Talk-Back Directives, and Map Canvas reactions).
/// </summary>
public interface ISpireVoice : IDisposable
{
    /// <summary>True once the local Pure-C# SpireGPT neural model is loaded and ready.</summary>
    bool IsNeuralLoaded { get; }

    /// <summary>Compact human-readable status string for UI badges/tooltips.</summary>
    string StatusLabel { get; }

    /// <summary>
    /// Generates a grounded reply for <paramref name="req"/>, falling back cleanly if
    /// neural weights are absent, still loading, in Low-Spec mode, or timed out.
    /// </summary>
    SpireVoiceReply Generate(SpireVoiceRequest req, CancellationToken ct = default);

    /// <summary>Asynchronous non-blocking wrapper around <see cref="Generate"/>.</summary>
    Task<SpireVoiceReply> GenerateAsync(SpireVoiceRequest req, CancellationToken ct = default) =>
        Task.Run(() => Generate(req, ct), ct);
}
