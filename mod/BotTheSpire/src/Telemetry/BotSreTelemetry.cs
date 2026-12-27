using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Read-only snapshot of in-memory SRE telemetry counters, readable by in-process QA drivers
/// and diagnostics without re-parsing <c>BotTheSpire.sre.jsonl</c>.
/// </summary>
public readonly struct SreTelemetrySnapshot
{
    public string SessionId { get; init; }
    public long ErrorCount { get; init; }
    public long RawTagLeaksSanitized { get; init; }
    public long PwinJargonScrubbed { get; init; }
    public long MapOobStrokesClamped { get; init; }
    public long TutorSurfacesEvaluated { get; init; }
    public long TutorWhisperShownCount { get; init; }
    public long AutopilotBadgesShownCount { get; init; }
    public long AutopilotBadgesClearedCount { get; init; }
    public long VoiceFallbackCount { get; init; }
    public long SketchCnnInferCount { get; init; }
    public double SketchCnnMaxMs { get; init; }
    public int LastCanvasNodeCount { get; init; }
    public long Solo1pPerfSamples { get; init; }
    public long DynamicsProjectionCount { get; init; }
    public long DynamicsProjectionClampedCount { get; init; }
    public double MaxProjectedRegretPp { get; init; }
}

/// <summary>
/// Workshop-safe, zero-P/Invoke, zero-network structured SRE telemetry sink.
/// Writes line-delimited JSON (<c>BotTheSpire.sre.jsonl</c>, rotating prior session to
/// <c>BotTheSpire.sre.prev.jsonl</c>) alongside <c>BotTheSpire.log</c>.
/// Thread-safe, low-overhead, and swallows disk IO errors so telemetry can NEVER crash gameplay.
/// </summary>
public static class BotSreTelemetry
{
    private static readonly object Gate = new object();
    private static readonly ArrayBufferWriter<byte> Buffer = new ArrayBufferWriter<byte>(512);
    private static readonly JsonWriterOptions WriterOpts = new JsonWriterOptions
    {
        Indented = false,
        SkipValidation = false,
    };

    private static StreamWriter? _writer;
    private static string _sessionId = GenerateSessionId();

    private static long _errorCount;
    private static long _rawTagLeaksSanitized;
    private static long _pwinJargonScrubbed;
    private static long _mapOobStrokesClamped;
    private static long _tutorSurfacesEvaluated;
    private static long _tutorWhisperShownCount;
    private static long _autopilotBadgesShownCount;
    private static long _autopilotBadgesClearedCount;
    private static long _voiceFallbackCount;
    private static long _sketchCnnInferCount;
    private static double _sketchCnnMaxMs;
    private static int _lastCanvasNodeCount;
    private static long _solo1pPerfSamples;
    private static long _dynamicsProjectionCount;
    private static long _dynamicsProjectionClampedCount;
    private static double _maxProjectedRegretPp;

    public static string SessionId => _sessionId;

    private static string GenerateSessionId() =>
        Guid.NewGuid().ToString("N").Substring(0, 12);

    public static void Open(string dataDir)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            string path = Path.Combine(dataDir, "BotTheSpire.sre.jsonl");
            string prevPath = Path.Combine(dataDir, "BotTheSpire.sre.prev.jsonl");

            lock (Gate)
            {
                try { _writer?.Dispose(); } catch { }
                _writer = null;

                _sessionId = GenerateSessionId();
                ResetCountersLocked();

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

    public static void ResetCountersForTest()
    {
        lock (Gate)
        {
            ResetCountersLocked();
        }
    }

    private static void ResetCountersLocked()
    {
        Interlocked.Exchange(ref _errorCount, 0);
        Interlocked.Exchange(ref _rawTagLeaksSanitized, 0);
        Interlocked.Exchange(ref _pwinJargonScrubbed, 0);
        Interlocked.Exchange(ref _mapOobStrokesClamped, 0);
        Interlocked.Exchange(ref _tutorSurfacesEvaluated, 0);
        Interlocked.Exchange(ref _tutorWhisperShownCount, 0);
        Interlocked.Exchange(ref _autopilotBadgesShownCount, 0);
        Interlocked.Exchange(ref _autopilotBadgesClearedCount, 0);
        Interlocked.Exchange(ref _voiceFallbackCount, 0);
        Interlocked.Exchange(ref _sketchCnnInferCount, 0);
        _sketchCnnMaxMs = 0.0;
        _lastCanvasNodeCount = 0;
        Interlocked.Exchange(ref _solo1pPerfSamples, 0);
        Interlocked.Exchange(ref _dynamicsProjectionCount, 0);
        Interlocked.Exchange(ref _dynamicsProjectionClampedCount, 0);
        _maxProjectedRegretPp = 0.0;
    }

    public static SreTelemetrySnapshot GetSnapshot()
    {
        lock (Gate)
        {
            return new SreTelemetrySnapshot
            {
                SessionId = _sessionId,
                ErrorCount = Interlocked.Read(ref _errorCount),
                RawTagLeaksSanitized = Interlocked.Read(ref _rawTagLeaksSanitized),
                PwinJargonScrubbed = Interlocked.Read(ref _pwinJargonScrubbed),
                MapOobStrokesClamped = Interlocked.Read(ref _mapOobStrokesClamped),
                TutorSurfacesEvaluated = Interlocked.Read(ref _tutorSurfacesEvaluated),
                TutorWhisperShownCount = Interlocked.Read(ref _tutorWhisperShownCount),
                AutopilotBadgesShownCount = Interlocked.Read(ref _autopilotBadgesShownCount),
                AutopilotBadgesClearedCount = Interlocked.Read(ref _autopilotBadgesClearedCount),
                VoiceFallbackCount = Interlocked.Read(ref _voiceFallbackCount),
                SketchCnnInferCount = Interlocked.Read(ref _sketchCnnInferCount),
                SketchCnnMaxMs = _sketchCnnMaxMs,
                LastCanvasNodeCount = _lastCanvasNodeCount,
                Solo1pPerfSamples = Interlocked.Read(ref _solo1pPerfSamples),
                DynamicsProjectionCount = Interlocked.Read(ref _dynamicsProjectionCount),
                DynamicsProjectionClampedCount = Interlocked.Read(ref _dynamicsProjectionClampedCount),
                MaxProjectedRegretPp = _maxProjectedRegretPp,
            };
        }
    }

    public static void RecordSessionStart(
        string buildFlavor,
        string sts2Version,
        string modVersion,
        bool lowSpec,
        bool tutorEnabled,
        int insanityLevel)
    {
        Emit("session_start", w =>
        {
            w.WriteString("build_flavor", buildFlavor ?? "standard");
            w.WriteString("sts2_version", sts2Version ?? "unknown");
            w.WriteString("mod_version", modVersion ?? "0.0.0");
            w.WriteBoolean("low_spec", lowSpec);
            w.WriteBoolean("tutor_enabled", tutorEnabled);
            w.WriteNumber("insanity_level", insanityLevel);
        });
    }

    public static void RecordModelLoad(
        string model,
        string status,
        double loadMs,
        string detail)
    {
        Emit("model_load", w =>
        {
            w.WriteString("model", model ?? "unknown");
            w.WriteString("status", status ?? "unknown");
            w.WriteNumber("load_ms", Round2(loadMs));
            w.WriteString("detail", Truncate(detail, 200));
        });
    }

    public static void RecordPerfSample(
        string mode,
        int partySize,
        int act,
        int floor,
        string room,
        double fps,
        double p95FrameMs,
        double botTickP95Ms,
        double botTickMaxMs,
        double gcMb,
        int canvasNodes)
    {
        lock (Gate)
        {
            _lastCanvasNodeCount = canvasNodes;
        }
        if (string.Equals(mode, "solo_1p", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref _solo1pPerfSamples);
        }
        Emit("perf_sample", w =>
        {
            w.WriteString("mode", mode ?? "solo_1p");
            w.WriteNumber("party_size", partySize);
            w.WriteNumber("act", act);
            w.WriteNumber("floor", floor);
            w.WriteString("room", room ?? "None");
            w.WriteNumber("fps", Round2(fps));
            w.WriteNumber("p95_frame_ms", Round2(p95FrameMs));
            w.WriteNumber("bot_tick_p95_ms", Round3(botTickP95Ms));
            w.WriteNumber("bot_tick_max_ms", Round3(botTickMaxMs));
            w.WriteNumber("gc_mb", Round2(gcMb));
            w.WriteNumber("canvas_nodes", canvasNodes);
        });
    }

    public static void RecordTutorEval(
        string surface,
        bool cacheHit,
        double evalMs,
        string verdict,
        string action)
    {
        Interlocked.Increment(ref _tutorSurfacesEvaluated);
        Emit("tutor_eval", w =>
        {
            w.WriteString("surface", surface ?? "Unknown");
            w.WriteBoolean("cache_hit", cacheHit);
            w.WriteNumber("eval_ms", Round3(evalMs));
            w.WriteString("verdict", verdict ?? "ok");
            w.WriteString("action", action ?? "shown");
        });
    }

    public static void RecordTutorWhisper(
        string surface,
        string tier,
        bool visible)
    {
        if (visible)
        {
            Interlocked.Increment(ref _tutorWhisperShownCount);
        }
        Emit("tutor_whisper", w =>
        {
            w.WriteString("surface", surface ?? "Unknown");
            w.WriteString("tier", tier ?? "hidden");
            w.WriteBoolean("visible", visible);
        });
    }

    public static void RecordAutopilotBadges(
        string surface,
        bool visible,
        int badgeCount,
        bool afkActive)
    {
        if (visible && badgeCount > 0)
        {
            Interlocked.Increment(ref _autopilotBadgesShownCount);
        }
        else if (!visible)
        {
            Interlocked.Increment(ref _autopilotBadgesClearedCount);
        }
        Emit("autopilot_badges", w =>
        {
            w.WriteString("surface", surface ?? "None");
            w.WriteBoolean("visible", visible);
            w.WriteNumber("badge_count", Math.Max(0, badgeCount));
            w.WriteBoolean("afk_active", afkActive);
        });
    }

    public static void RecordPureCsInfer(
        double inferMs,
        string character,
        int seat)
    {
        double cleanMs = SanitizeDouble(inferMs);
        Emit("purecs_infer", w =>
        {
            w.WriteNumber("infer_ms", Round3(cleanMs));
            w.WriteString("character", character ?? "UNKNOWN");
            w.WriteNumber("seat", seat);
        });
    }

    public static void RecordSketchCnn(
        double inferMs,
        string label,
        float confidence,
        string eventKind)
    {
        double cleanMs = SanitizeDouble(inferMs);
        Interlocked.Increment(ref _sketchCnnInferCount);
        lock (Gate)
        {
            if (cleanMs > _sketchCnnMaxMs) _sketchCnnMaxMs = cleanMs;
        }
        Emit("sketch_cnn", w =>
        {
            w.WriteNumber("infer_ms", Round3(cleanMs));
            w.WriteString("label", label ?? "unknown");
            w.WriteNumber("confidence", Round4(confidence));
            w.WriteString("event_kind", eventKind ?? "human_sketch");
        });
    }

    public static void RecordMapStrokeBounds(
        string source,
        int totalPts,
        int oobClampedPts)
    {
        if (oobClampedPts > 0)
        {
            Interlocked.Add(ref _mapOobStrokesClamped, oobClampedPts);
        }
        Emit("map_stroke_bounds", w =>
        {
            w.WriteString("source", source ?? "bot_route");
            w.WriteNumber("total_pts", Math.Max(0, totalPts));
            w.WriteNumber("oob_clamped_pts", Math.Max(0, oobClampedPts));
        });
    }

    public static void RecordVoiceGen(
        string backend,
        string mode,
        double latencyMs,
        bool isSilent,
        bool isFallback,
        int sanitizedTags,
        bool jargonScrubbed)
    {
        if (isFallback)
        {
            Interlocked.Increment(ref _voiceFallbackCount);
        }
        if (sanitizedTags > 0)
        {
            Interlocked.Add(ref _rawTagLeaksSanitized, sanitizedTags);
        }
        if (jargonScrubbed)
        {
            Interlocked.Increment(ref _pwinJargonScrubbed);
        }
        Emit("voice_gen", w =>
        {
            w.WriteString("backend", backend ?? "banter_fallback");
            w.WriteString("mode", mode ?? "BANTER");
            w.WriteNumber("latency_ms", Round2(latencyMs));
            w.WriteBoolean("is_silent", isSilent);
            w.WriteBoolean("is_fallback", isFallback);
            w.WriteNumber("sanitized_tags", Math.Max(0, sanitizedTags));
            w.WriteBoolean("jargon_scrubbed", jargonScrubbed);
        });
    }

    public static void RecordBubbleRender(
        string kind,
        int sanitizedTags,
        bool pwinScrubbed)
    {
        if (sanitizedTags > 0)
        {
            Interlocked.Add(ref _rawTagLeaksSanitized, sanitizedTags);
        }
        if (pwinScrubbed)
        {
            Interlocked.Increment(ref _pwinJargonScrubbed);
        }
        Emit("bubble_render", w =>
        {
            w.WriteString("kind", kind ?? "callout");
            w.WriteNumber("sanitized_tags", Math.Max(0, sanitizedTags));
            w.WriteBoolean("pwin_scrubbed", pwinScrubbed);
        });
    }

    public static void RecordLifecycle(
        string phase,
        int partySize,
        string[]? classes,
        double gcMb,
        int canvasNodes,
        double? gcHeapDeltaMb = null)
    {
        lock (Gate)
        {
            _lastCanvasNodeCount = canvasNodes;
        }
        Emit("lifecycle", w =>
        {
            w.WriteString("phase", phase ?? "unknown");
            w.WriteNumber("party_size", Math.Max(0, partySize));
            w.WriteStartArray("classes");
            if (classes != null)
            {
                for (int i = 0; i < classes.Length; i++)
                {
                    w.WriteStringValue(classes[i] ?? "");
                }
            }
            w.WriteEndArray();
            w.WriteNumber("gc_mb", Round2(gcMb));
            w.WriteNumber("canvas_nodes", Math.Max(0, canvasNodes));
            if (gcHeapDeltaMb.HasValue)
            {
                w.WriteNumber("gc_heap_delta_mb", Round2(gcHeapDeltaMb.Value));
            }
        });
    }

    public static void RecordError(
        string subsystem,
        string exceptionType,
        string message)
    {
        Interlocked.Increment(ref _errorCount);
        Emit("error", w =>
        {
            w.WriteString("subsystem", subsystem ?? "unknown");
            w.WriteString("exception_type", exceptionType ?? "Exception");
            w.WriteString("message", Truncate(message, 280));
        });
    }

    public static void RecordDynamicsProjection(
        int seat,
        int chaosLevel,
        float estimatedRegret,
        float budgetEpsilon,
        bool wasClamped,
        bool deviatedFromOptimal,
        string moodTag,
        string impulseTier)
    {
        double regretPp = float.IsFinite(estimatedRegret) ? Math.Max(0.0, estimatedRegret * 100.0) : 0.0;
        double budgetPp = float.IsFinite(budgetEpsilon) ? Math.Max(0.0, budgetEpsilon * 100.0) : 0.0;
        Interlocked.Increment(ref _dynamicsProjectionCount);
        if (wasClamped)
        {
            Interlocked.Increment(ref _dynamicsProjectionClampedCount);
        }
        lock (Gate)
        {
            if (regretPp > _maxProjectedRegretPp) _maxProjectedRegretPp = regretPp;
        }
        Emit("dynamics_projection", w =>
        {
            w.WriteNumber("seat", seat);
            w.WriteNumber("chaos_level", chaosLevel);
            w.WriteNumber("regret_pp", Round3(regretPp));
            w.WriteNumber("budget_pp", Round3(budgetPp));
            w.WriteBoolean("was_clamped", wasClamped);
            w.WriteBoolean("deviated", deviatedFromOptimal);
            w.WriteString("mood", Truncate(moodTag, 32));
            w.WriteString("impulse_tier", Truncate(impulseTier, 20));
        });
    }

    private static void Emit(string evName, Action<Utf8JsonWriter> writePayload)
    {
        try
        {
            lock (Gate)
            {
                if (_writer == null) return;
                Buffer.Clear();
                using (var w = new Utf8JsonWriter(Buffer, WriterOpts))
                {
                    w.WriteStartObject();
                    w.WriteString("ts_utc", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
                    w.WriteString("session_id", _sessionId);
                    w.WriteString("ev", evName);
                    writePayload(w);
                    w.WriteEndObject();
                }
                string line = Encoding.UTF8.GetString(Buffer.WrittenSpan);
                _writer.WriteLine(line);
            }
        }
        catch
        {
            // Never allow telemetry IO errors to disrupt gameplay.
        }
    }

    private static double SanitizeDouble(double v) =>
        double.IsFinite(v) ? v : 0.0;

    private static double Round2(double v) =>
        Math.Round(SanitizeDouble(v), 2);

    private static double Round3(double v) =>
        Math.Round(SanitizeDouble(v), 3);

    private static double Round4(float v) =>
        float.IsFinite(v) ? Math.Round(v, 4) : 0.0;

    private static string Truncate(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Length <= maxLen) return s;
        return s.Substring(0, maxLen);
    }
}
