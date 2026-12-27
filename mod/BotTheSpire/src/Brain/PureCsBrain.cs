using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using BotTheSpire.PureCs;
using BotTheSpire.PureCs.Runtime;
using BotTheSpire.Telemetry;

namespace BotTheSpire.Brain;

/// <summary>
/// Thin in-process adapter around the separated <see cref="PureCsEngine"/> library.
/// Loads compiled .btsm weights asynchronously on a background thread so Godot startup
/// never stalls, logs inference latency stats periodically, and requires zero native DLLs,
/// zero Python, zero subprocesses, and zero sockets.
/// </summary>
public sealed class PureCsNeuralBackend : IDisposable
{
    private readonly string _modDir;
    private readonly int _threads;
    private readonly Func<string, bool>? _includeStem;
    private readonly string _laneTag;
    private readonly string _telemetryKey;
    private readonly object _stateLock = new object();

    private PureCsEngine? _engine;
    private bool _loading;
    private bool _disposed;
    private string? _lastError;
    private long _lastLoggedCalls;
    private long _routeRefusals;

    /// <param name="includeStem">Optional .btsm stem filter (e.g. SOLO-UNIVERSAL only for the Local ONNX 1P solo lane).</param>
    public PureCsNeuralBackend(string modDir, int threads, Func<string, bool>? includeStem = null, string laneTag = "")
    {
        _modDir = modDir;
        _threads = Math.Clamp(threads, 1, 8);
        _includeStem = includeStem;
        _laneTag = laneTag ?? "";
        _telemetryKey = string.IsNullOrEmpty(_laneTag) ? "spirenet" : "spirenet-solo";
        StartLoadAsync();
    }

    /// <summary>In-process lane that loads ONLY <c>models/SOLO-UNIVERSAL*.btsm</c> (legacy helper).</summary>
    public static PureCsNeuralBackend CreateSoloUniversalLane(string modDir, int threads) =>
        new PureCsNeuralBackend(modDir, threads, ModelRoutingSelector.IsSoloUniversalStem, " solo-lane");

    /// <summary>
    /// In-process 1P Solo lane: catalogs <c>SOLO-&lt;CHAR&gt;-*.btsm</c> lazily (0 MB RAM until first use per class,
    /// capped at 1 resident specialist) plus <c>SOLO-UNIVERSAL*.btsm</c> as fallback. Co-op stays on the sidecar.
    /// </summary>
    public static PureCsNeuralBackend CreateSoloLane(string modDir, int threads) =>
        new PureCsNeuralBackend(modDir, threads, ModelRoutingSelector.IsSoloStem, " solo-lane");

    public static bool HasAssets(string modDir) => PureCsEngine.HasAssets(modDir);
    public static bool HasSoloUniversalAssets(string modDir) => PureCsEngine.HasSoloUniversalAssets(modDir);
    public static bool HasSoloAssets(string modDir) => PureCsEngine.HasSoloAssets(modDir);
    public static (int SpecialistCount, string SoloUniversalModelName, string[] SpecialistStems) ScanSoloCatalog(string modDir) =>
        PureCsEngine.ScanSoloCatalog(modDir);

    public bool IsReady
    {
        get { lock (_stateLock) { return !_disposed && _engine != null; } }
    }

    public bool IsLoading
    {
        get { lock (_stateLock) { return !_disposed && _loading; } }
    }

    public string PrimaryModelName
    {
        get { lock (_stateLock) { return _engine?.PrimaryModelName ?? ""; } }
    }

    public int LoadedCharacterCount
    {
        get { lock (_stateLock) { return _engine?.LoadedCharacters.Count ?? 0; } }
    }

    public PwinPlattConfig PrimaryPlatt
    {
        get { lock (_stateLock) { return _engine?.PrimaryPlatt ?? default; } }
    }

    public string SoloUniversalModelName
    {
        get { lock (_stateLock) { return _engine?.SoloUniversalModelName ?? ""; } }
    }

    public bool HasSoloUniversal
    {
        get { lock (_stateLock) { return _engine?.HasSoloUniversal ?? false; } }
    }

    public int CatalogedSoloSpecialistCount
    {
        get { lock (_stateLock) { return _engine?.CatalogedSoloSpecialists.Count ?? 0; } }
    }

    public string ActiveLazySoloModelName
    {
        get { lock (_stateLock) { return _engine?.ActiveLazySoloModelName ?? ""; } }
    }

    public string CoopModelName
    {
        get { lock (_stateLock) { return _engine?.CoopModelName ?? ""; } }
    }

    public ModelInventory? Inventory
    {
        get { lock (_stateLock) { return _engine?.Inventory; } }
    }

    /// <summary>Model + Platt that a (character, partySize) request will use; <c>Ok=false</c> while loading.</summary>
    public ModelRouteInfo ResolveRoute(string character, int partySize)
    {
        PureCsEngine? eng;
        lock (_stateLock) { eng = _engine; }
        return eng?.ResolveRoute(character, partySize) ?? default;
    }

    public string Label
    {
        get
        {
            lock (_stateLock)
            {
                if (_engine != null)
                {
                    var stats = _engine.GetStats();
                    return stats.Calls > 0
                        ? $"Pure C# SIMD ({stats.AvgMs:0} ms)"
                        : "Pure C# SIMD (In-Process)";
                }
                if (_loading) return "Pure C# SIMD (loading...)";
                return string.IsNullOrEmpty(_lastError) ? "Pure C# SIMD (offline)" : $"Pure C# SIMD (err)";
            }
        }
    }

    /// <summary>See <see cref="PureCsEngine.HasDistinctSeatModel"/>: never true for a co-op seat routed to a 1P model.</summary>
    public bool HasDistinctSeatModel(string character, int partySize)
    {
        PureCsEngine? eng;
        lock (_stateLock) { eng = _engine; }
        return eng != null && eng.HasDistinctSeatModel(character, partySize);
    }

    private void StartLoadAsync()
    {
        lock (_stateLock)
        {
            if (_loading || _engine != null || _disposed) return;
            _loading = true;
            _lastError = null;
        }

        Task.Run(() =>
        {
            try
            {
                PureCsEngine eng = PureCsEngine.LoadFromModDir(_modDir, _threads, Log.Info, _includeStem);
                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        eng.Dispose();
                        return;
                    }
                    _engine = eng;
                    _loading = false;
                }
                string soloSummary = eng.CatalogedSoloSpecialists.Count > 0
                    ? $"{eng.CatalogedSoloSpecialists.Count} lazy specialist(s)" + (eng.HasSoloUniversal ? $" + {eng.SoloUniversalModelName}" : "")
                    : (eng.HasSoloUniversal ? eng.SoloUniversalModelName : "-");
                Log.Info($"[PureCs{_laneTag}] Loaded {eng.PrimaryModelName} (1P solo: {soloSummary}, co-op: {(string.IsNullOrEmpty(eng.CoopModelName) ? "-" : eng.CoopModelName)}) in {eng.LoadMs:0.0} ms (threads={eng.Threads}, chars={eng.LoadedCharacters.Count}, skippedCorrupt={eng.SkippedCorruptCount}, fw={RuntimeInformation.FrameworkDescription}, arch={RuntimeInformation.ProcessArchitecture}, simd={Vector.IsHardwareAccelerated}, vecW={Vector<float>.Count}, cpus={Environment.ProcessorCount}) — 100% in-process pure C# SIMD.");
                BotSreTelemetry.RecordModelLoad(
                    _telemetryKey,
                    "ok",
                    eng.LoadMs,
                    $"{eng.PrimaryModelName} chars={eng.LoadedCharacters.Count} lazy_solo={eng.CatalogedSoloSpecialists.Count} threads={eng.Threads} skipped_corrupt={eng.SkippedCorruptCount}");
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _lastError = ex.Message;
                    _loading = false;
                }
                Log.Warn($"[PureCs{_laneTag}] Failed to load .btsm engine: {ex.Message}");
                string status = ex is System.IO.FileNotFoundException || ex is System.IO.DirectoryNotFoundException
                    ? "missing"
                    : "corrupt";
                BotSreTelemetry.RecordModelLoad(_telemetryKey, status, 0.0, $"{ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    public PureCsReply? Infer(
        byte[] frameBytes,
        string character,
        int seat,
        float temperature,
        List<int>? bannedRows,
        IReadOnlyCollection<int>? aiSeats,
        float[]? actionBiases,
        int partySize = ModelRoutingSelector.UnknownPartySize)
    {
        PureCsEngine? eng;
        lock (_stateLock) { eng = _engine; }
        if (eng == null) return null;

        try
        {
            // 👁 Shinigami Eyes: opt-in neural telemetry tap (OFF = untouched inference path)
            bool capture = ShinigamiTelemetryHub.CaptureEnabled;
            if (eng.CaptureTelemetry != capture) eng.CaptureTelemetry = capture;
            PureCsReply reply = eng.Infer(frameBytes, character, seat, temperature, bannedRows, aiSeats, actionBiases, partySize: partySize);
            if (!reply.Ok)
            {
                // A co-op seat with only 1P models installed is refused on every decision (heuristic fallback): log sparsely.
                bool routeRefusal = reply.Error != null && reply.Error.StartsWith("no co-op-capable", StringComparison.Ordinal);
                long n = routeRefusal ? System.Threading.Interlocked.Increment(ref _routeRefusals) : 1;
                if (n == 1 || n % 200 == 0)
                    Log.Warn($"[PureCs{_laneTag}] Infer returned error ({character} S{seat} P{partySize}){(routeRefusal ? $" x{n}" : "")}: {reply.Error}");
                return null;
            }
            if (reply.Telemetry != null) ShinigamiTelemetryHub.Publish(reply.Telemetry);
            BotSreTelemetry.RecordPureCsInfer(reply.InferMs, character, seat);
            var stats = eng.GetStats();
            if (stats.Calls == 1 || stats.Calls == 5 || stats.Calls - _lastLoggedCalls >= 20)
            {
                _lastLoggedCalls = stats.Calls;
                Log.Info($"[PureCs] stats calls={stats.Calls} last={stats.LastMs:F1}ms avg={stats.AvgMs:F1}ms max={stats.MaxMs:F1}ms model={reply.Model}");
            }
            return reply;
        }
        catch (Exception ex)
        {
            Log.Warn($"[PureCs] Infer exception ({character} S{seat}): {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        PureCsEngine? eng;
        lock (_stateLock)
        {
            _disposed = true;
            eng = _engine;
            _engine = null;
        }
        if (eng != null)
        {
            var stats = eng.GetStats();
            if (stats.Calls > 0)
            {
                Log.Info($"[PureCs] Shutdown stats: calls={stats.Calls} avg={stats.AvgMs:F1}ms max={stats.MaxMs:F1}ms");
            }
            eng.Dispose();
        }
    }
}
