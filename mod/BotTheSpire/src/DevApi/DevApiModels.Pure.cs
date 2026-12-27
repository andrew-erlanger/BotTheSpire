#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace BotTheSpire.DevApi;

/// <summary>
/// Resolves opt-in activation and port settings for the Dev Remote-Control HTTP API.
/// Default is strictly OFF unless explicitly enabled via CLI flag, environment variable,
/// or <c>dev_api_enabled</c> in config.
/// </summary>
public readonly record struct DevApiActivation(bool Enabled, int Port, string Source)
{
    public const int DefaultPort = 47805;

    public static DevApiActivation Resolve(
        bool configEnabled,
        int configPort,
        string? envEnabled,
        string? envPort,
        IReadOnlyList<string>? cmdArgs)
    {
        int port = NormalizePort(configPort, DefaultPort);
        bool enabled = configEnabled;
        string source = configEnabled ? "config" : "disabled";

        if (cmdArgs != null)
        {
            for (int i = 0; i < cmdArgs.Count; i++)
            {
                string arg = (cmdArgs[i] ?? "").Trim();
                if (string.Equals(arg, "--bts-dev-api", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "--dev-api", StringComparison.OrdinalIgnoreCase))
                {
                    enabled = true;
                    source = "cli";
                }
                else if (arg.StartsWith("--bts-dev-api-port=", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(arg.Substring("--bts-dev-api-port=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p))
                    {
                        port = NormalizePort(p, port);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(envEnabled))
        {
            string ev = envEnabled.Trim();
            if (string.Equals(ev, "1", StringComparison.Ordinal)
                || string.Equals(ev, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ev, "yes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ev, "on", StringComparison.OrdinalIgnoreCase))
            {
                enabled = true;
                source = "env";
            }
            else if (string.Equals(ev, "0", StringComparison.Ordinal)
                || string.Equals(ev, "false", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ev, "no", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ev, "off", StringComparison.OrdinalIgnoreCase))
            {
                enabled = false;
                source = "env_disabled";
            }
        }

        if (!string.IsNullOrWhiteSpace(envPort)
            && int.TryParse(envPort.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ep))
        {
            port = NormalizePort(ep, port);
        }

        return new DevApiActivation(enabled, port, source);
    }

    public static int NormalizePort(int port, int fallback = DefaultPort)
    {
        if (port == 0) return 0; // ephemeral fallback
        if (port >= 1024 && port <= 65535) return port;
        return fallback;
    }
}

/// <summary>
/// Per-session connection metadata written atomically to <c>&lt;DataDir&gt;/.dev_api_session.json</c>.
/// </summary>
public sealed class DevApiSessionInfo
{
    public const string FileName = ".dev_api_session.json";

    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("base_url")] public string BaseUrl { get; set; } = "";
    [JsonPropertyName("token")] public string Token { get; set; } = "";
    [JsonPropertyName("build_sha")] public string BuildSha { get; set; } = "";
    [JsonPropertyName("mod_version")] public string ModVersion { get; set; } = "";
    [JsonPropertyName("sts2_version")] public string Sts2Version { get; set; } = "";
    [JsonPropertyName("started_at")] public string StartedAt { get; set; } = "";
    [JsonPropertyName("started_utc")] public string StartedUtc { get; set; } = "";

    public static string GenerateToken()
    {
        Span<byte> bytes = stackalloc byte[24];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string SessionPathFor(string dataDir) =>
        Path.Combine(dataDir, FileName);

    /// <summary>
    /// Resolves the effective BotTheSpire data directory, honoring <c>BOT_THE_SPIRE_DATA_DIR</c>
    /// when <paramref name="entryDataDir"/> is unset so multiple local STS2 instances stay isolated.
    /// </summary>
    public static string ResolveDataDir(string? entryDataDir, string? envDataDir, string defaultDir)
    {
        if (!string.IsNullOrWhiteSpace(entryDataDir)) return entryDataDir;
        if (!string.IsNullOrWhiteSpace(envDataDir)) return Path.GetFullPath(envDataDir.Trim());
        return defaultDir;
    }

    public static void WriteAtomic(string path, DevApiSessionInfo info)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.{info.Pid}.{Guid.NewGuid():N}.tmp";
        string json = JsonSerializer.Serialize(info, DevApiJson.IndentedOptions);
        File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch { }
        File.Move(tmp, path, overwrite: true);
    }

    public static DevApiSessionInfo? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<DevApiSessionInfo>(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Deletes the session file only when owned by <paramref name="ownerPid"/>.</summary>
    public static bool DeleteIfOwned(string path, int ownerPid)
    {
        try
        {
            if (!File.Exists(path)) return false;
            DevApiSessionInfo? cur = TryRead(path);
            if (cur != null && cur.Pid != 0 && cur.Pid != ownerPid) return false;
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

public static class DevApiJson
{
    public static readonly JsonSerializerOptions CompactOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static readonly JsonSerializerOptions IndentedOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static string Serialize(object? value) =>
        JsonSerializer.Serialize(value, CompactOptions);
}

public static class DevApiErrorCodes
{
    public const string WrongRoom = "WRONG_ROOM";
    public const string NotInRun = "NOT_IN_RUN";
    public const string RunInProgress = "RUN_IN_PROGRESS";
    public const string NotInCombat = "NOT_IN_COMBAT";
    public const string ActionNotLegal = "ACTION_NOT_LEGAL";
    public const string AnimationBusy = "ANIMATION_BUSY";
    public const string StaleFrame = "STALE_FRAME";
    public const string WidgetNotFound = "WIDGET_NOT_FOUND";
    public const string WidgetNotVisible = "WIDGET_NOT_VISIBLE";
    public const string WidgetDisabled = "WIDGET_DISABLED";
    public const string WaitTimeout = "WAIT_TIMEOUT";
    public const string InvalidArgument = "INVALID_ARGUMENT";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string NotReady = "NOT_READY";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string ForbiddenHost = "FORBIDDEN_HOST";
    public const string NotFound = "NOT_FOUND";
    public const string MethodNotAllowed = "METHOD_NOT_ALLOWED";
    public const string PreconditionFailed = "PRECONDITION_FAILED";
    public const string InternalError = "INTERNAL_ERROR";
}

public sealed class DevApiErrorBody
{
    [JsonPropertyName("code")] public string Code { get; init; } = "";
    [JsonPropertyName("http_status")] public int HttpStatus { get; init; }
    [JsonPropertyName("message")] public string Message { get; init; } = "";
    [JsonPropertyName("frame_seq")] public ulong FrameSeq { get; init; }
    [JsonPropertyName("retryable")] public bool Retryable { get; init; }
    [JsonPropertyName("hint")] public string? Hint { get; init; }
    [JsonPropertyName("context")] public Dictionary<string, object?>? Context { get; init; }
}

public sealed class DevApiErrorEnvelope
{
    [JsonPropertyName("error")] public DevApiErrorBody Error { get; init; } = new DevApiErrorBody();

    public static DevApiErrorEnvelope Create(
        int httpStatus,
        string code,
        string message,
        ulong frameSeq,
        bool retryable = false,
        string? hint = null,
        Dictionary<string, object?>? context = null) =>
        new DevApiErrorEnvelope
        {
            Error = new DevApiErrorBody
            {
                Code = code,
                HttpStatus = httpStatus,
                Message = message,
                FrameSeq = frameSeq,
                Retryable = retryable,
                Hint = hint,
                Context = context,
            },
        };
}

/// <summary>Pure-C# axis-aligned rectangle (screen coordinates).</summary>
public readonly record struct DevRect(
    [property: JsonPropertyName("x")] float X,
    [property: JsonPropertyName("y")] float Y,
    [property: JsonPropertyName("w")] float W,
    [property: JsonPropertyName("h")] float H)
{
    [JsonIgnore] public float Right => X + W;
    [JsonIgnore] public float Bottom => Y + H;
    [JsonIgnore] public float Area => MathF.Max(0f, W) * MathF.Max(0f, H);
    [JsonIgnore] public bool IsValidNonEmpty => float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(W) && float.IsFinite(H) && W > 0.5f && H > 0.5f;

    public float OverlapArea(DevRect other)
    {
        float ix0 = MathF.Max(X, other.X);
        float iy0 = MathF.Max(Y, other.Y);
        float ix1 = MathF.Min(Right, other.Right);
        float iy1 = MathF.Min(Bottom, other.Bottom);
        float iw = ix1 - ix0;
        float ih = iy1 - iy0;
        return (iw > 0f && ih > 0f) ? iw * ih : 0f;
    }

    public bool IsInsideViewport(float vpW, float vpH, float tolerancePx = 1.5f)
    {
        if (!IsValidNonEmpty || vpW <= 0f || vpH <= 0f) return false;
        return X >= -tolerancePx
            && Y >= -tolerancePx
            && Right <= vpW + tolerancePx
            && Bottom <= vpH + tolerancePx;
    }
}

public sealed class DevWidgetSnapshot
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("visible")] public bool Visible { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("rect")] public DevRect Rect { get; init; }
    [JsonPropertyName("text")] public string? Text { get; init; }
    [JsonPropertyName("min_font_px")] public int? MinFontPx { get; init; }
    [JsonPropertyName("text_clip_violations")] public int TextClipViolations { get; init; }
    [JsonPropertyName("min_wcag_contrast")] public float? MinWcagContrast { get; init; }
    [JsonPropertyName("inside_viewport")] public bool InsideViewport { get; init; }
    [JsonPropertyName("is_keepout")] public bool IsKeepout { get; init; }
    [JsonPropertyName("group")] public string? Group { get; init; }
    [JsonPropertyName("actions")] public IReadOnlyList<string> Actions { get; init; } = Array.Empty<string>();
}

public sealed class DevLayoutAssertionItem
{
    [JsonPropertyName("rule")] public string Rule { get; init; } = "";
    [JsonPropertyName("a")] public string A { get; init; } = "";
    [JsonPropertyName("b")] public string? B { get; init; }
    [JsonPropertyName("overlap_px2")] public float? OverlapPx2 { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
    [JsonPropertyName("passed")] public bool Passed { get; init; }
}

public sealed class DevLayoutAssertionsReport
{
    [JsonPropertyName("overall_pass")] public bool OverallPass { get; init; }
    [JsonPropertyName("checked")] public int Checked { get; init; }
    [JsonPropertyName("failed")] public int Failed { get; init; }
    [JsonPropertyName("results")] public IReadOnlyList<DevLayoutAssertionItem> Results { get; init; } = Array.Empty<DevLayoutAssertionItem>();
}

/// <summary>
/// Pure-C# UI layout geometry &amp; accessibility assertion evaluator (zero Godot).
/// Evaluates <c>no_overlap</c>, <c>in_viewport</c>, <c>min_font</c>, <c>text_fit</c>, and <c>wcag_aa</c>.
/// </summary>
public static class DevLayoutAuditMath
{
    public const int DefaultMinFontPx = 11;
    public const float DefaultMinWcagRatio = 4.5f;
    public const float OverlapTolerancePx2 = 4.0f;

    public static HashSet<string> ParseAssertionNames(string? assertQuery)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(assertQuery)) return set;
        foreach (string raw in assertQuery.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0) continue;
            if (string.Equals(raw, "all", StringComparison.OrdinalIgnoreCase))
            {
                set.Add("no_overlap");
                set.Add("in_viewport");
                set.Add("min_font");
                set.Add("text_fit");
                set.Add("wcag_aa");
            }
            else if (string.Equals(raw, "zero_overlap", StringComparison.OrdinalIgnoreCase))
            {
                set.Add("no_overlap");
            }
            else
            {
                set.Add(raw);
            }
        }
        return set;
    }

    public static bool ShouldCheckPairOverlap(DevWidgetSnapshot a, DevWidgetSnapshot b)
    {
        if (!a.Visible || !b.Visible) return false;
        if (!a.Rect.IsValidNonEmpty || !b.Rect.IsValidNonEmpty) return false;
        if (string.Equals(a.Id, b.Id, StringComparison.Ordinal)) return false;

        // Keepout-vs-keepout never fails (STS2 native topbar/potions contain each other).
        if (a.IsKeepout && b.IsKeepout) return false;

        // Same container/family widgets (e.g. deck.root and deck.tab.squad) naturally nest inside one another.
        if (!string.IsNullOrEmpty(a.Group) && string.Equals(a.Group, b.Group, StringComparison.Ordinal))
            return false;

        string rootA = PrefixRoot(a.Id);
        string rootB = PrefixRoot(b.Id);
        if (!a.IsKeepout && !b.IsKeepout && string.Equals(rootA, rootB, StringComparison.Ordinal))
            return false;

        // Fullscreen blocking modals intentionally sit over HUD keepouts.
        if ((a.Group == "modal" && b.IsKeepout) || (b.Group == "modal" && a.IsKeepout))
            return false;

        return true;
    }

    private static string PrefixRoot(string id)
    {
        int dot = id.IndexOf('.');
        return dot > 0 ? id.Substring(0, dot) : id;
    }

    public static DevLayoutAssertionsReport EvaluateAssertions(
        IReadOnlyList<DevWidgetSnapshot> widgets,
        float viewportW,
        float viewportH,
        IReadOnlySet<string> rules,
        int minFontPx = DefaultMinFontPx,
        float minWcagRatio = DefaultMinWcagRatio)
    {
        var results = new List<DevLayoutAssertionItem>();
        bool checkViewport = rules.Contains("in_viewport");
        bool checkOverlap = rules.Contains("no_overlap");
        bool checkMinFont = rules.Contains("min_font");
        bool checkTextFit = rules.Contains("text_fit");
        bool checkWcag = rules.Contains("wcag_aa");

        for (int i = 0; i < widgets.Count; i++)
        {
            DevWidgetSnapshot w = widgets[i];
            if (!w.Visible || !w.Rect.IsValidNonEmpty) continue;

            if (checkViewport && !w.IsKeepout)
            {
                bool inside = w.Rect.IsInsideViewport(viewportW, viewportH);
                results.Add(new DevLayoutAssertionItem
                {
                    Rule = "in_viewport",
                    A = w.Id,
                    Detail = inside ? null : $"rect ({w.Rect.X:0.#},{w.Rect.Y:0.#},{w.Rect.W:0.#}x{w.Rect.H:0.#}) outside {viewportW:0}x{viewportH:0}",
                    Passed = inside,
                });
            }

            if (checkMinFont && w.MinFontPx.HasValue)
            {
                bool ok = w.MinFontPx.Value >= minFontPx;
                results.Add(new DevLayoutAssertionItem
                {
                    Rule = "min_font",
                    A = w.Id,
                    Detail = ok ? null : $"min_font_px={w.MinFontPx.Value} < {minFontPx}",
                    Passed = ok,
                });
            }

            if (checkTextFit)
            {
                bool ok = w.TextClipViolations <= 0;
                results.Add(new DevLayoutAssertionItem
                {
                    Rule = "text_fit",
                    A = w.Id,
                    Detail = ok ? null : $"text_clip_violations={w.TextClipViolations}",
                    Passed = ok,
                });
            }

            if (checkWcag && w.MinWcagContrast.HasValue)
            {
                bool ok = w.MinWcagContrast.Value >= minWcagRatio;
                results.Add(new DevLayoutAssertionItem
                {
                    Rule = "wcag_aa",
                    A = w.Id,
                    Detail = ok ? null : $"contrast={w.MinWcagContrast.Value:0.00} < {minWcagRatio:0.00}",
                    Passed = ok,
                });
            }
        }

        if (checkOverlap)
        {
            for (int i = 0; i < widgets.Count; i++)
            {
                for (int j = i + 1; j < widgets.Count; j++)
                {
                    DevWidgetSnapshot a = widgets[i];
                    DevWidgetSnapshot b = widgets[j];
                    if (!ShouldCheckPairOverlap(a, b)) continue;
                    float ov = a.Rect.OverlapArea(b.Rect);
                    bool ok = ov <= OverlapTolerancePx2;
                    if (!ok || (!a.IsKeepout && !b.IsKeepout))
                    {
                        results.Add(new DevLayoutAssertionItem
                        {
                            Rule = "zero_overlap",
                            A = a.Id,
                            B = b.Id,
                            OverlapPx2 = MathF.Round(ov, 1),
                            Detail = ok ? null : $"overlap={ov:0.0}px^2",
                            Passed = ok,
                        });
                    }
                }
            }
        }

        int failed = 0;
        for (int i = 0; i < results.Count; i++)
        {
            if (!results[i].Passed) failed++;
        }

        return new DevLayoutAssertionsReport
        {
            OverallPass = failed == 0,
            Checked = results.Count,
            Failed = failed,
            Results = results,
        };
    }
}

public sealed class DevSseEvent
{
    public long Seq { get; init; }
    public string Event { get; init; } = "";
    public ulong FrameSeq { get; init; }
    public string TimestampUtc { get; init; } = "";
    public string DataJson { get; init; } = "{}";
}

/// <summary>
/// Thread-safe bounded SSE ring buffer supporting <c>Last-Event-ID</c> / <c>since_seq</c> replay
/// and non-blocking async wakeups across concurrent SSE listeners.
/// </summary>
public sealed class DevSseRingBuffer
{
    private readonly object _gate = new object();
    private readonly DevSseEvent[] _ring;
    private readonly List<TaskCompletionSource<long>> _waiters = new List<TaskCompletionSource<long>>();
    private long _nextSeq;
    private int _count;
    private int _head;

    public DevSseRingBuffer(int capacity = 512)
    {
        if (capacity < 8) capacity = 8;
        _ring = new DevSseEvent[capacity];
    }

    public long LatestSeq
    {
        get { lock (_gate) { return _nextSeq; } }
    }

    public DevSseEvent Publish(string eventName, ulong frameSeq, string dataJson)
    {
        DevSseEvent ev;
        List<TaskCompletionSource<long>>? wake = null;
        lock (_gate)
        {
            long seq = ++_nextSeq;
            ev = new DevSseEvent
            {
                Seq = seq,
                Event = string.IsNullOrWhiteSpace(eventName) ? "message" : eventName.Trim(),
                FrameSeq = frameSeq,
                TimestampUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                DataJson = string.IsNullOrWhiteSpace(dataJson) ? "{}" : dataJson,
            };

            int idx = (_head + _count) % _ring.Length;
            if (_count == _ring.Length)
            {
                _head = (_head + 1) % _ring.Length;
            }
            else
            {
                _count++;
            }
            _ring[idx] = ev;

            if (_waiters.Count > 0)
            {
                wake = new List<TaskCompletionSource<long>>(_waiters);
                _waiters.Clear();
            }
        }

        if (wake != null)
        {
            for (int i = 0; i < wake.Count; i++)
            {
                wake[i].TrySetResult(ev.Seq);
            }
        }
        return ev;
    }

    public List<DevSseEvent> ReadSince(long sinceSeq, IReadOnlySet<string>? topicFilter = null)
    {
        var list = new List<DevSseEvent>();
        lock (_gate)
        {
            for (int i = 0; i < _count; i++)
            {
                DevSseEvent ev = _ring[(_head + i) % _ring.Length];
                if (ev.Seq <= sinceSeq) continue;
                if (topicFilter != null && topicFilter.Count > 0 && !topicFilter.Contains(ev.Event)) continue;
                list.Add(ev);
            }
        }
        return list;
    }

    public Task<long> WaitForNextAsync(long knownSeq, CancellationToken ct)
    {
        TaskCompletionSource<long> tcs;
        lock (_gate)
        {
            if (_nextSeq > knownSeq)
            {
                return Task.FromResult(_nextSeq);
            }
            tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add(tcs);
        }

        if (ct.CanBeCanceled)
        {
            ct.Register(() =>
            {
                lock (_gate) { _waiters.Remove(tcs); }
                tcs.TrySetCanceled(ct);
            });
        }
        return tcs.Task;
    }

    public static string FormatSseFrame(DevSseEvent ev) =>
        $"id: {ev.Seq.ToString(CultureInfo.InvariantCulture)}\nevent: {ev.Event}\ndata: {ev.DataJson}\n\n";
}

/// <summary>
/// Pure-C# RGBA8 to PNG encoder and diagnostic rect overlay rasterizer (zero Godot, safe off-thread).
/// Uses standard <see cref="ZLibStream"/> so worker threads never call Godot native <c>Image</c>.
/// </summary>
public static class DevPngEncoder
{
    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static void DrawRectOutline(
        byte[] rgba,
        int width,
        int height,
        DevRect rect,
        byte r,
        byte g,
        byte b,
        byte a = 230,
        int thickness = 2)
    {
        if (rgba == null || width <= 0 || height <= 0 || !rect.IsValidNonEmpty) return;
        if ((long)width * height * 4 != rgba.LongLength) return;
        int x0 = Math.Clamp((int)MathF.Floor(rect.X), 0, width - 1);
        int y0 = Math.Clamp((int)MathF.Floor(rect.Y), 0, height - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(rect.Right), 0, width - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(rect.Bottom), 0, height - 1);
        int t = Math.Max(1, thickness);

        for (int y = y0; y <= y1; y++)
        {
            bool borderY = (y - y0) < t || (y1 - y) < t;
            for (int x = x0; x <= x1; x++)
            {
                bool borderX = (x - x0) < t || (x1 - x) < t;
                if (!borderX && !borderY) continue;
                int off = (y * width + x) * 4;
                float alpha = a / 255f;
                float inv = 1f - alpha;
                rgba[off + 0] = (byte)Math.Clamp((int)MathF.Round(r * alpha + rgba[off + 0] * inv), 0, 255);
                rgba[off + 1] = (byte)Math.Clamp((int)MathF.Round(g * alpha + rgba[off + 1] * inv), 0, 255);
                rgba[off + 2] = (byte)Math.Clamp((int)MathF.Round(b * alpha + rgba[off + 2] * inv), 0, 255);
                rgba[off + 3] = 255;
            }
        }
    }

    public static byte[] EncodeRgba(byte[] rgba, int width, int height)
    {
        if (rgba == null) throw new ArgumentNullException(nameof(rgba));
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if ((long)width * height * 4 != rgba.LongLength)
            throw new ArgumentException($"RGBA buffer length {rgba.LongLength} != {width}*{height}*4");

        int stride = width * 4;
        byte[] idatPayload;
        using (var compressed = new MemoryStream(Math.Max(1024, (width * height) / 2)))
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                byte[] scanline = new byte[1 + stride];
                for (int y = 0; y < height; y++)
                {
                    scanline[0] = 0; // filter None
                    Buffer.BlockCopy(rgba, y * stride, scanline, 1, stride);
                    zlib.Write(scanline, 0, scanline.Length);
                }
            }
            idatPayload = compressed.ToArray();
        }

        using var ms = new MemoryStream(PngSignature.Length + 64 + idatPayload.Length);
        ms.Write(PngSignature, 0, PngSignature.Length);

        Span<byte> ihdr = stackalloc byte[13];
        WriteBigEndianInt32(ihdr.Slice(0, 4), width);
        WriteBigEndianInt32(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 6;  // RGBA
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace
        WriteChunk(ms, "IHDR"u8, ihdr);
        WriteChunk(ms, "IDAT"u8, idatPayload);
        WriteChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type4, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        WriteBigEndianInt32(lenBuf, data.Length);
        s.Write(lenBuf);
        s.Write(type4);
        if (!data.IsEmpty) s.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type4);
        crc = UpdateCrc(crc, data);
        crc ^= 0xFFFFFFFFu;
        Span<byte> crcBuf = stackalloc byte[4];
        WriteBigEndianUInt32(crcBuf, crc);
        s.Write(crcBuf);
    }

    private static void WriteBigEndianInt32(Span<byte> dst, int val) =>
        WriteBigEndianUInt32(dst, unchecked((uint)val));

    private static void WriteBigEndianUInt32(Span<byte> dst, uint val)
    {
        dst[0] = (byte)(val >> 24);
        dst[1] = (byte)(val >> 16);
        dst[2] = (byte)(val >> 8);
        dst[3] = (byte)val;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            crc = CrcTable[(crc ^ bytes[i]) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }
            table[n] = c;
        }
        return table;
    }
}
#endif
