using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Snapshot of game, vitals, and dynamical state attached to a <see cref="BanterFlightRecorder"/> JSONL record.
/// Pure-C# with zero Godot/STS2 dependencies so unit tests and Workshop builds share one contract.
/// </summary>
public readonly struct BanterFlightContext
{
    public string RunSeed { get; init; }
    public int Act { get; init; }
    public int Floor { get; init; }
    public string Room { get; init; }
    public int Round { get; init; }
    public string Screen { get; init; }

    public int Seat { get; init; }
    public string Speaker { get; init; }
    public string Character { get; init; }
    public string Personality { get; init; }
    public int InsanityLevel { get; init; }

    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int IncomingDmg { get; init; }
    public int Gold { get; init; }
    public double HawkesIntensity { get; init; }
    public string ParetoTier { get; init; }
}

/// <summary>
/// Immutable ring-buffer entry for one of the last 5 bot utterances displayed to the player.
/// Referenced by <c>F10</c> (<c>flag_cringe</c>) human-preference tagging.
/// </summary>
public readonly struct RecordedUtterance
{
    public string UtteranceId { get; init; }
    public DateTime TimestampUtc { get; init; }
    public string RunSeed { get; init; }
    public int Act { get; init; }
    public int Floor { get; init; }
    public string Room { get; init; }
    public int Round { get; init; }
    public string Screen { get; init; }
    public int Seat { get; init; }
    public string Speaker { get; init; }
    public string Character { get; init; }
    public string Personality { get; init; }
    public string Trigger { get; init; }
    public string Source { get; init; }
    public string FinalText { get; init; }
}

/// <summary>
/// Return value from <see cref="BanterFlightRecorder.RecordFlagCringe"/> for UI toast confirmation.
/// </summary>
public readonly struct FlagCringeResult
{
    public bool HasTarget { get; init; }
    public RecordedUtterance Target { get; init; }
    public double SecondsAgo { get; init; }
}

/// <summary>
/// Optional speech provenance metadata forwarded from callers (SpireGPT, HttpLlmVoice, BanterEngine,
/// MapDoodleCoordinator, ActionEpisodeBuffer, NegotiationGate) into bubble/toast emitters so every
/// displayed line is recorded once with full diagnostic context.
/// </summary>
public readonly struct BanterSpeechMeta
{
    public string Trigger { get; init; }
    public string Source { get; init; }
    public string Prompt { get; init; }
    public string RawOutput { get; init; }
    public double LatencyMs { get; init; }
    public string Reason { get; init; }
}

/// <summary>
/// Workshop-safe, zero-P/Invoke, zero-network verbose banter &amp; event flight recorder.
/// Writes line-delimited JSON to <c>BotTheSpire.banter.jsonl</c> (rotating prior session to
/// <c>BotTheSpire.banter.prev.jsonl</c> on startup, identical to <see cref="BotSreTelemetry"/>).
/// Maintains an in-memory 5-slot ring buffer of the most recently displayed bot utterances so
/// pressing <c>F10</c> stamps an exact <c>flag_cringe</c> DPO-negative record referencing the last
/// utterance, its speaker, personality, source, trigger, text, and elapsed seconds.
/// Thread-safe, low-overhead, and swallows disk IO errors so telemetry can NEVER crash gameplay.
/// </summary>
public static class BanterFlightRecorder
{
    public const string ActiveFileName = "BotTheSpire.banter.jsonl";
    public const string PreviousFileName = "BotTheSpire.banter.prev.jsonl";
    public const int RecentRingCapacity = 5;
    public const int MaxPromptChars = 600;
    public const int MaxRawOutputChars = 600;
    public const int MaxFinalTextChars = 400;

    private static readonly object Gate = new object();
    private static readonly ArrayBufferWriter<byte> Buffer = new ArrayBufferWriter<byte>(1024);
    private static readonly JsonWriterOptions WriterOpts = new JsonWriterOptions
    {
        Indented = false,
        SkipValidation = false,
    };

#if !WORKSHOP_BUILD
    internal static event Action<RecordedUtterance>? UtteranceRecordedForDevApi;
#endif

    private static StreamWriter? _writer;
    private static string _sessionId = GenerateSessionId();
    private static string _activeFilePath = "";
    private static string _previousFilePath = "";
    private static long _utteranceSeq;

    // 5-slot circular ring buffer of displayed bot utterances
    private static readonly RecordedUtterance[] _recentUtterances = new RecordedUtterance[RecentRingCapacity];
    private static int _ringHead;  // index of next write slot
    private static int _ringCount; // 0..RecentRingCapacity

    public static string SessionId => _sessionId;
    public static string ActiveFilePath => _activeFilePath;
    public static string PreviousFilePath => _previousFilePath;

    private static string GenerateSessionId() =>
        Guid.NewGuid().ToString("N").Substring(0, 12);

    public static void Open(string dataDir)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            string path = Path.Combine(dataDir, ActiveFileName);
            string prevPath = Path.Combine(dataDir, PreviousFileName);

            lock (Gate)
            {
                try { _writer?.Dispose(); } catch { }
                _writer = null;

                _sessionId = GenerateSessionId();
                _activeFilePath = path;
                _previousFilePath = prevPath;
                ResetInMemoryStateLocked();

                try
                {
                    if (File.Exists(path))
                    {
                        File.Copy(path, prevPath, overwrite: true);
                    }
                }
                catch { }

                _writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = true,
                };
            }
        }
        catch { }
    }

    public static void Close()
    {
        lock (Gate)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
    }

    public static void ResetForTest()
    {
        lock (Gate)
        {
            ResetInMemoryStateLocked();
        }
    }

    private static void ResetInMemoryStateLocked()
    {
        _utteranceSeq = 0;
        Array.Clear(_recentUtterances, 0, _recentUtterances.Length);
        _ringHead = 0;
        _ringCount = 0;
    }

    /// <summary>
    /// Returns a chronological snapshot (oldest -&gt; newest) of up to the last 5 displayed utterances.
    /// </summary>
    public static RecordedUtterance[] GetRecentUtterances()
    {
        lock (Gate)
        {
            if (_ringCount == 0) return Array.Empty<RecordedUtterance>();
            var result = new RecordedUtterance[_ringCount];
            int start = (_ringHead - _ringCount + RecentRingCapacity) % RecentRingCapacity;
            for (int i = 0; i < _ringCount; i++)
            {
                result[i] = _recentUtterances[(start + i) % RecentRingCapacity];
            }
            return result;
        }
    }

    /// <summary>
    /// Returns the most recently displayed bot utterance, if any.
    /// </summary>
    public static bool TryGetMostRecentUtterance(out RecordedUtterance latest)
    {
        lock (Gate)
        {
            if (_ringCount == 0)
            {
                latest = default;
                return false;
            }
            int idx = (_ringHead - 1 + RecentRingCapacity) % RecentRingCapacity;
            latest = _recentUtterances[idx];
            return true;
        }
    }

    /// <summary>
    /// Records a displayed bot utterance into both the 5-slot ring buffer and <c>BotTheSpire.banter.jsonl</c>.
    /// Returns the assigned unique <c>utterance_id</c>.
    /// </summary>
    public static string RecordUtterance(
        in BanterFlightContext ctx,
        string trigger,
        string source,
        string finalText,
        string? prompt = null,
        string? rawOutput = null,
        double latencyMs = 0.0,
        DateTime? nowUtcOverride = null)
    {
        string cleanFinal = Truncate(finalText, MaxFinalTextChars);
        if (string.IsNullOrWhiteSpace(cleanFinal)) return "";

        DateTime nowUtc = nowUtcOverride?.ToUniversalTime() ?? DateTime.UtcNow;
        string normTrigger = NormalizeToken(trigger, "banter");
        string normSource = NormalizeSource(source);
        string cleanPrompt = Truncate(prompt, MaxPromptChars);
        string cleanRaw = Truncate(rawOutput, MaxRawOutputChars);

        string utteranceId;
        RecordedUtterance recorded;
        lock (Gate)
        {
            _utteranceSeq++;
            utteranceId = $"u_{_utteranceSeq:D4}";

            recorded = new RecordedUtterance
            {
                UtteranceId = utteranceId,
                TimestampUtc = nowUtc,
                RunSeed = ctx.RunSeed ?? "",
                Act = ctx.Act,
                Floor = ctx.Floor,
                Room = ctx.Room ?? "",
                Round = ctx.Round,
                Screen = ctx.Screen ?? "",
                Seat = ctx.Seat,
                Speaker = ctx.Speaker ?? "",
                Character = ctx.Character ?? "",
                Personality = ctx.Personality ?? "",
                Trigger = normTrigger,
                Source = normSource,
                FinalText = cleanFinal,
            };
            _recentUtterances[_ringHead] = recorded;
            _ringHead = (_ringHead + 1) % RecentRingCapacity;
            if (_ringCount < RecentRingCapacity) _ringCount++;

            WriteRecordLocked(
                nowUtc: nowUtc,
                eventKind: "utterance",
                ctx: in ctx,
                utteranceId: utteranceId,
                trigger: normTrigger,
                source: normSource,
                prompt: cleanPrompt,
                rawOutput: cleanRaw,
                finalText: cleanFinal,
                latencyMs: latencyMs,
                reason: null,
                flagged: null,
                secondsAgo: null);
        }
#if !WORKSHOP_BUILD
        try { UtteranceRecordedForDevApi?.Invoke(recorded); } catch { }
#endif
        return utteranceId;
    }

    /// <summary>
    /// Records a significant silence / skip decision (e.g., neural <c>[SILENT]</c>, Hawkes suppression,
    /// cooldown block, banter chain cap, map SilentLockIn, or TrashTalk OFF).
    /// </summary>
    public static void RecordSilence(
        in BanterFlightContext ctx,
        string trigger,
        string source,
        string reason,
        string? prompt = null,
        string? rawOutput = null,
        double latencyMs = 0.0,
        DateTime? nowUtcOverride = null)
    {
        DateTime nowUtc = nowUtcOverride?.ToUniversalTime() ?? DateTime.UtcNow;
        string normTrigger = NormalizeToken(trigger, "banter");
        string normSource = NormalizeSource(source);
        string cleanPrompt = Truncate(prompt, MaxPromptChars);
        string cleanRaw = Truncate(rawOutput, MaxRawOutputChars);
        string cleanReason = Truncate(reason, 160);

        lock (Gate)
        {
            WriteRecordLocked(
                nowUtc: nowUtc,
                eventKind: "silence",
                ctx: in ctx,
                utteranceId: null,
                trigger: normTrigger,
                source: normSource,
                prompt: cleanPrompt,
                rawOutput: cleanRaw,
                finalText: "",
                latencyMs: latencyMs,
                reason: cleanReason,
                flagged: null,
                secondsAgo: null);
        }
    }

    /// <summary>
    /// Records a map-floor choreography selection (<c>SilentLockIn</c>, <c>IdleMarginalia</c>,
    /// <c>UnanimousPileIn</c>, <c>PreBossTension</c>, <c>RouteWar</c>).
    /// </summary>
    public static void RecordMapChoreography(
        in BanterFlightContext ctx,
        string choreographyMode,
        string reasonTag,
        string detail = "",
        DateTime? nowUtcOverride = null)
    {
        DateTime nowUtc = nowUtcOverride?.ToUniversalTime() ?? DateTime.UtcNow;
        lock (Gate)
        {
            WriteRecordLocked(
                nowUtc: nowUtc,
                eventKind: "map_choreography",
                ctx: in ctx,
                utteranceId: null,
                trigger: NormalizeToken(choreographyMode, "map_choreography"),
                source: "map_route_planner",
                prompt: "",
                rawOutput: "",
                finalText: Truncate(detail, MaxFinalTextChars),
                latencyMs: 0.0,
                reason: Truncate(reasonTag, 160),
                flagged: null,
                secondsAgo: null);
        }
    }

    /// <summary>
    /// Records a significant game event (e.g., boss start, low HP crisis, big hit, run start/end)
    /// to anchor surrounding banter &amp; silence decisions on the timeline.
    /// </summary>
    public static void RecordGameEvent(
        in BanterFlightContext ctx,
        string trigger,
        string detail,
        string source = "template",
        DateTime? nowUtcOverride = null)
    {
        DateTime nowUtc = nowUtcOverride?.ToUniversalTime() ?? DateTime.UtcNow;
        lock (Gate)
        {
            WriteRecordLocked(
                nowUtc: nowUtc,
                eventKind: "game_event",
                ctx: in ctx,
                utteranceId: null,
                trigger: NormalizeToken(trigger, "game_event"),
                source: NormalizeSource(source),
                prompt: "",
                rawOutput: "",
                finalText: Truncate(detail, MaxFinalTextChars),
                latencyMs: 0.0,
                reason: null,
                flagged: null,
                secondsAgo: null);
        }
    }

    /// <summary>
    /// Stamps a <c>flag_cringe</c> human-preference negative marker (triggered by <c>F10</c>)
    /// referencing the most recently displayed bot utterance in the 5-slot ring buffer.
    /// </summary>
    public static FlagCringeResult RecordFlagCringe(
        in BanterFlightContext ctx,
        DateTime? nowUtcOverride = null)
    {
        DateTime nowUtc = nowUtcOverride?.ToUniversalTime() ?? DateTime.UtcNow;
        lock (Gate)
        {
            bool hasTarget = _ringCount > 0;
            RecordedUtterance target = hasTarget
                ? _recentUtterances[(_ringHead - 1 + RecentRingCapacity) % RecentRingCapacity]
                : default;
            double secondsAgo = hasTarget
                ? Math.Max(0.0, (nowUtc - target.TimestampUtc).TotalSeconds)
                : 0.0;

            WriteRecordLocked(
                nowUtc: nowUtc,
                eventKind: "flag_cringe",
                ctx: in ctx,
                utteranceId: null,
                trigger: "hotkey_f10",
                source: hasTarget ? target.Source : "fallback",
                prompt: "",
                rawOutput: "",
                finalText: hasTarget ? target.FinalText : "",
                latencyMs: 0.0,
                reason: hasTarget ? "user_flagged_cringe_or_repetitive" : "no_recent_utterance",
                flagged: hasTarget ? target : (RecordedUtterance?)null,
                secondsAgo: secondsAgo);

            return new FlagCringeResult
            {
                HasTarget = hasTarget,
                Target = target,
                SecondsAgo = Round2(secondsAgo),
            };
        }
    }

    /// <summary>
    /// Formats the subtle, non-blocking <c>F10</c> confirmation toast message.
    /// </summary>
    public static string FormatFlagToastMessage(in FlagCringeResult result)
    {
        if (!result.HasTarget || string.IsNullOrWhiteSpace(result.Target.FinalText))
        {
            return "🚩 No recent bot line to flag yet";
        }
        string snippet = Truncate(result.Target.FinalText.Replace('\r', ' ').Replace('\n', ' ').Trim(), 44);
        return $"🚩 Flagged last bot line for review (\"{snippet}\")";
    }

    /// <summary>
    /// Maps internal voice source strings onto the canonical flight-recorder taxonomy:
    /// <c>spiregpt</c>, <c>http_llm</c>, <c>template</c>, <c>map_route_planner</c>,
    /// <c>agency_interrogate</c>, <c>agency_negotiate</c>, <c>sus_doodle</c>, <c>fallback</c>.
    /// </summary>
    public static string NormalizeSource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "template";
        string s = raw.Trim().ToLowerInvariant();
        return s switch
        {
            "spiregpt" or "neural" => "spiregpt",
            "http_llm" or "custom_llm" => "http_llm",
            "template" or "banter_engine" or "chemistry" or "emergent" => "template",
            "map_route_planner" or "map_route" => "map_route_planner",
            "agency_interrogate" or "interrogate" => "agency_interrogate",
            "agency_negotiate" or "negotiate" => "agency_negotiate",
            "sus_doodle" => "sus_doodle",
            "fallback" or "banter_fallback" => "fallback",
            _ => s,
        };
    }

    public static string Truncate(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s) || maxLen <= 0) return "";
        if (s.Length <= maxLen) return s;
        if (maxLen == 1) return "…";
        return s.Substring(0, maxLen - 1) + "…";
    }

    private static string NormalizeToken(string? s, string fallback)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        return s.Trim().ToLowerInvariant().Replace(' ', '_');
    }

    private static double Round2(double v) => double.IsFinite(v) ? Math.Round(v, 2) : 0.0;
    private static double Round4(double v) => double.IsFinite(v) ? Math.Round(v, 4) : 0.0;

    private static void WriteRecordLocked(
        DateTime nowUtc,
        string eventKind,
        in BanterFlightContext ctx,
        string? utteranceId,
        string trigger,
        string source,
        string prompt,
        string rawOutput,
        string finalText,
        double latencyMs,
        string? reason,
        RecordedUtterance? flagged,
        double? secondsAgo)
    {
        if (_writer == null) return;
        try
        {
            Buffer.Clear();
            using (var w = new Utf8JsonWriter(Buffer, WriterOpts))
            {
                w.WriteStartObject();
                w.WriteString("ts_utc", nowUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
                w.WriteString("session_id", _sessionId);
                w.WriteString("run_seed", ctx.RunSeed ?? "");
                w.WriteNumber("act", ctx.Act);
                w.WriteNumber("floor", ctx.Floor);
                w.WriteString("room", ctx.Room ?? "");
                w.WriteNumber("round", ctx.Round);
                w.WriteString("screen", ctx.Screen ?? "");
                w.WriteString("event_kind", eventKind);

                if (!string.IsNullOrEmpty(utteranceId))
                {
                    w.WriteString("utterance_id", utteranceId);
                }

                w.WriteNumber("seat", ctx.Seat);
                w.WriteString("speaker", ctx.Speaker ?? "");
                w.WriteString("character", ctx.Character ?? "");
                w.WriteString("personality", ctx.Personality ?? "");
                w.WriteNumber("insanity_level", ctx.InsanityLevel);

                w.WriteString("trigger", trigger);
                w.WriteString("source", source);
                w.WriteString("prompt", prompt);
                w.WriteString("raw_output", rawOutput);
                w.WriteString("final_text", finalText);
                w.WriteNumber("latency_ms", Round2(latencyMs));

                w.WriteNumber("hp", ctx.Hp);
                w.WriteNumber("max_hp", ctx.MaxHp);
                w.WriteNumber("incoming_dmg", ctx.IncomingDmg);
                w.WriteNumber("gold", ctx.Gold);
                w.WriteNumber("hawkes_intensity", Round4(ctx.HawkesIntensity));
                w.WriteString("pareto_tier", string.IsNullOrWhiteSpace(ctx.ParetoTier) ? "Calm" : ctx.ParetoTier);

                if (!string.IsNullOrEmpty(reason))
                {
                    w.WriteString("reason", reason);
                }

                if (eventKind == "flag_cringe")
                {
                    if (flagged.HasValue)
                    {
                        RecordedUtterance f = flagged.Value;
                        w.WriteString("flagged_utterance_id", f.UtteranceId ?? "");
                        w.WriteString("flagged_speaker", f.Speaker ?? "");
                        w.WriteString("flagged_personality", f.Personality ?? "");
                        w.WriteString("flagged_source", f.Source ?? "");
                        w.WriteString("flagged_text", f.FinalText ?? "");
                        w.WriteString("flagged_trigger", f.Trigger ?? "");
                        w.WriteNumber("seconds_ago", Round2(secondsAgo ?? 0.0));
                    }
                    else
                    {
                        w.WriteString("flagged_utterance_id", "");
                        w.WriteString("flagged_speaker", "");
                        w.WriteString("flagged_personality", "");
                        w.WriteString("flagged_source", "");
                        w.WriteString("flagged_text", "");
                        w.WriteString("flagged_trigger", "");
                        w.WriteNumber("seconds_ago", 0.0);
                    }
                }

                w.WriteEndObject();
            }

            string line = Encoding.UTF8.GetString(Buffer.WrittenSpan);
            _writer.WriteLine(line);
        }
        catch { }
    }
}
