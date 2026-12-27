using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using BotTheSpire.PureCs;
using BotTheSpire.PureCs.Telemetry;

namespace BotTheSpire.Telemetry;

/// <summary>
/// 👁 Shinigami Eyes glass-box mirror for brains that expose no Transformer internals (Local ONNX sidecar / TCP).
/// While <see cref="ShinigamiTelemetryHub.CaptureEnabled"/> is ON, the TCP brain hands each decision frame to
/// <see cref="Submit"/>; a single below-normal-priority background thread lazily loads a shadow
/// <see cref="PureCsEngine"/> from the same <c>models/*.btsm</c> files and re-runs the frame with the telemetry tap
/// (HL-Gauss bins, layer × head pulse, residual norms, expert slot, final-layer entity attention), publishing the
/// result to <see cref="ShinigamiTelemetryHub"/>. The shadow never feeds back into gameplay.
/// <para>Frames coalesce to the latest one per seat (<see cref="ShinigamiFrameMailbox"/>), so it can never pile up.
/// While capture is OFF, <see cref="Submit"/> returns immediately, nothing is loaded, and an already-loaded shadow
/// is released (<see cref="ReleaseIfIdle"/>).</para>
/// </summary>
public static class ShinigamiShadowTap
{
    private const int ShadowThreads = 2;
    private const int MaxDutySleepMs = 60;
    /// <summary>A failed shadow load is retried after this long (models may still have been installing / downloading).</summary>
    public const long UnavailableRetryMs = 60_000;

    private enum ShadowState { Unloaded, Loading, Ready, Unavailable }

    private static readonly object Sync = new object();
    private static readonly ShinigamiFrameMailbox Box = new ShinigamiFrameMailbox();
    private static PureCsEngine? _engine;
    private static ShadowState _state = ShadowState.Unloaded;
    private static bool _workerRunning;
    private static string _modDir = "";
    private static string _unavailableReason = "";
    private static long _unavailableAtMs;
    private static long _runs;
    private static volatile int _preferredSeat;

    /// <summary>Seat whose frames are served first (the local human's seat; set by the overlay every tick).</summary>
    public static int PreferredSeat
    {
        get => _preferredSeat;
        set => _preferredSeat = value;
    }

    public static long Runs => Interlocked.Read(ref _runs);

    public static void Configure(string modDir)
    {
        lock (Sync)
        {
            if (string.Equals(_modDir, modDir ?? "", StringComparison.Ordinal)) return;
            _modDir = modDir ?? "";
            if (_state == ShadowState.Unavailable) _state = ShadowState.Unloaded; // retry against the new dir
        }
    }

    /// <summary>Short HUD status: <c>idle</c>, <c>loading</c>, <c>live</c> or <c>unavailable (reason)</c>.</summary>
    public static string StatusLabel
    {
        get
        {
            lock (Sync)
            {
                return _state switch
                {
                    ShadowState.Loading => "glass-box shadow loading…",
                    ShadowState.Ready => "glass-box shadow live",
                    ShadowState.Unavailable => "glass-box shadow unavailable" + (string.IsNullOrEmpty(_unavailableReason) ? "" : $" ({_unavailableReason})"),
                    _ => "glass-box shadow idle",
                };
            }
        }
    }

    public static bool IsUnavailable
    {
        get { lock (Sync) { return _state == ShadowState.Unavailable; } }
    }

    /// <summary>
    /// Queues <paramref name="frame"/> for a shadow glass-box pass. No-op (zero allocations) while capture is OFF or the
    /// shadow is unavailable. Never blocks: the caller's buffers are copied and the worker runs off-thread.
    /// </summary>
    public static void Submit(
        byte[]? frame,
        string? character,
        int seat,
        IReadOnlyCollection<int>? aiSeats,
        IReadOnlyList<int>? bannedRows,
        float[]? actionBiases,
        int partySize = 0)
    {
        if (!ShinigamiTelemetryHub.CaptureEnabled || frame == null || frame.Length == 0) return;
        try
        {
            lock (Sync)
            {
                if (string.IsNullOrEmpty(_modDir)) return;
                if (_state == ShadowState.Unavailable)
                {
                    if (!ShouldRetryUnavailable(_unavailableAtMs, Environment.TickCount64)) return;
                    _state = ShadowState.Unloaded; // retry the load once per cooldown instead of staying dark all session
                }
            }
            ShinigamiShadowRequest req = ShinigamiShadowRequest.Copy(frame, character, seat, aiSeats, bannedRows, actionBiases, partySize);
            lock (Sync)
            {
                Box.Offer(req);
                if (_workerRunning) return;
                _workerRunning = true;
            }
            var t = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "BotTheSpire-ShinigamiShadow",
                Priority = ThreadPriority.BelowNormal,
            };
            t.Start();
        }
        catch (Exception ex)
        {
            lock (Sync) { _workerRunning = false; }
            Log.Warn($"[Shinigami] shadow submit failed: {ex.Message}");
        }
    }

    /// <summary>Drops a loaded shadow engine once capture is OFF and the worker has exited (cheap when nothing is loaded).</summary>
    public static void ReleaseIfIdle()
    {
        PureCsEngine? eng;
        lock (Sync)
        {
            if (_workerRunning || _engine == null) return;
            eng = _engine;
            _engine = null;
            _state = ShadowState.Unloaded;
            Box.Clear();
        }
        try { eng.Dispose(); } catch { }
        Log.Info("[Shinigami] shadow .btsm engine released (Shinigami Eyes OFF)");
    }

    private static void WorkerLoop()
    {
        try
        {
            while (true)
            {
                if (!ShinigamiTelemetryHub.CaptureEnabled)
                {
                    lock (Sync)
                    {
                        Box.Clear();
                        _workerRunning = false;
                    }
                    ReleaseIfIdle();
                    return;
                }

                PureCsEngine? eng = EnsureLoaded();
                if (eng == null)
                {
                    lock (Sync)
                    {
                        Box.Clear();
                        _workerRunning = false;
                    }
                    return;
                }

                ShinigamiShadowRequest? req;
                lock (Sync)
                {
                    if (!Box.TryTake(_preferredSeat, out req) || req == null)
                    {
                        _workerRunning = false;
                        return;
                    }
                }

                var sw = Stopwatch.StartNew();
                RunOne(eng, req);
                sw.Stop();
                // Cap the shadow's duty cycle (~2/3) so it never competes with gameplay / the ONNX sidecar.
                int rest = (int)Math.Clamp(sw.Elapsed.TotalMilliseconds * 0.5, 2.0, MaxDutySleepMs);
                Thread.Sleep(rest);
            }
        }
        catch (Exception ex)
        {
            lock (Sync) { _workerRunning = false; }
            Log.Warn($"[Shinigami] shadow worker error: {ex.Message}");
        }
    }

    private static PureCsEngine? EnsureLoaded()
    {
        string dir;
        lock (Sync)
        {
            if (_engine != null) return _engine;
            if (_state == ShadowState.Unavailable) return null;
            _state = ShadowState.Loading;
            dir = _modDir;
        }

        PureCsEngine? eng = null;
        string reason = "";
        try
        {
            if (!PureCsEngine.HasAssets(dir))
            {
                reason = "no models/*.btsm + vocab/vocab.json";
            }
            else
            {
                eng = PureCsEngine.LoadFromModDir(dir, ShadowThreads, Log.Info);
                eng.CaptureTelemetry = true;
                eng.TelemetrySource = NeuralTelemetrySnapshot.SourceShadow;
            }
        }
        catch (Exception ex)
        {
            reason = ex.GetType().Name;
            Log.Warn($"[Shinigami] shadow .btsm load failed: {ex.Message}");
        }

        lock (Sync)
        {
            if (eng == null)
            {
                _state = ShadowState.Unavailable;
                _unavailableReason = reason;
                _unavailableAtMs = Environment.TickCount64;
            }
            else
            {
                _engine = eng;
                _state = ShadowState.Ready;
            }
        }
        if (eng == null)
            Log.Warn($"[Shinigami] glass-box shadow unavailable ({reason}) — HUD shows the Local ONNX policy read only (P(Win), H(π), top actions)");
        else
            Log.Info($"[Shinigami] glass-box shadow loaded {eng.PrimaryModelName} in {eng.LoadMs:0} ms (threads={eng.Threads}, chars={eng.LoadedCharacters.Count}, lazySolo={eng.CatalogedSoloSpecialists.Count}) — mirroring Local ONNX decisions");
        return eng;
    }

    /// <summary>True once an unavailable shadow has been dark for at least <see cref="UnavailableRetryMs"/>. Pure.</summary>
    public static bool ShouldRetryUnavailable(long unavailableAtMs, long nowMs) =>
        unavailableAtMs > 0 && nowMs - unavailableAtMs >= UnavailableRetryMs;

    private static void RunOne(PureCsEngine eng, ShinigamiShadowRequest req)
    {
        try
        {
            if (!eng.CaptureTelemetry) eng.CaptureTelemetry = true;
            PureCsReply reply = eng.Infer(
                req.Frame,
                string.IsNullOrEmpty(req.Character) ? "IRONCLAD" : req.Character,
                req.Seat,
                temperature: 0f,
                bannedRows: req.BannedRows,
                aiSeats: req.AiSeats,
                actionBiases: req.ActionBiases,
                partySize: req.PartySize); // same party-size routing as the live decision (1P → SoloSpecialist / SOLO-UNIVERSAL, 2P–4P → COOP)
            long n = Interlocked.Increment(ref _runs);
            if (!reply.Ok)
            {
                if (n <= 3) Log.Warn($"[Shinigami] shadow infer error ({req.Character} S{req.Seat}): {reply.Error}");
                return;
            }
            if (reply.Telemetry != null) ShinigamiTelemetryHub.Publish(reply.Telemetry);
            if (n == 1 || n % 200 == 0)
                Log.Info($"[Shinigami] shadow runs={n} last={reply.InferMs:0.0} ms model={reply.Model} coalesced={CoalescedSnapshot()}");
        }
        catch (Exception ex)
        {
            Log.Warn($"[Shinigami] shadow infer exception ({req.Character} S{req.Seat}): {ex.Message}");
        }
    }

    private static long CoalescedSnapshot()
    {
        lock (Sync) { return Box.CoalescedCount; }
    }
}
