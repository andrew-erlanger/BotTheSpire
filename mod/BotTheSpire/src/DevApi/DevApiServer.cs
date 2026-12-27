#if !WORKSHOP_BUILD
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Telemetry;
using BotTheSpire.Tutor;

namespace BotTheSpire.DevApi;

/// <summary>
/// Loopback-only HTTP + SSE control plane (<c>#if !WORKSHOP_BUILD</c>).
/// Accepts HTTP connections asynchronously on thread-pool workers, enforces loopback + Host-header +
/// per-session Bearer auth before dispatch, and marshals all Godot/STS2 scene/state operations
/// across a lock-free queue onto Godot's main render thread inside <see cref="Entry"/>'s frame tick.
/// </summary>
public static class DevApiServer
{
    private const double FrameBudgetMs = 4.0;
    private const int MaxWorkItemsPerFrame = 64;
    private const int MaxRequestBodyBytes = 1024 * 1024;
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

    private sealed class PendingWaiter
    {
        public DevWaitCondition Cond { get; init; } = null!;
        public long DeadlineTickMs { get; init; }
        public long StartedTickMs { get; init; }
        public TaskCompletionSource<DevApiCallResult> Tcs { get; init; } = null!;
    }

    private sealed class DevWaitCondition
    {
        public HashSet<string>? Scenes { get; init; }
        public string? Room { get; init; }
        public bool? InRun { get; init; }
        public bool? InCombat { get; init; }
        public bool? IsLocalTurn { get; init; }
        public int? RoundAtLeast { get; init; }
        public int? FloorAtLeast { get; init; }
        public ulong? MinFrameSeq { get; init; }
        public bool? ActionIdle { get; init; }
        public bool? HasLegalAction { get; init; }
        public string? WidgetVisible { get; init; }
        public List<string>? SnapshotInclude { get; init; }
        public int TimeoutMs { get; init; } = 15_000;
    }

    private sealed class DevWaitRequestDto
    {
        [JsonPropertyName("scene")] public string? Scene { get; init; }
        [JsonPropertyName("room")] public string? Room { get; init; }
        [JsonPropertyName("in_run")] public bool? InRun { get; init; }
        [JsonPropertyName("in_combat")] public bool? InCombat { get; init; }
        [JsonPropertyName("is_local_turn")] public bool? IsLocalTurn { get; init; }
        [JsonPropertyName("round_at_least")] public int? RoundAtLeast { get; init; }
        [JsonPropertyName("floor_at_least")] public int? FloorAtLeast { get; init; }
        [JsonPropertyName("min_frame_seq")] public ulong? MinFrameSeq { get; init; }
        [JsonPropertyName("action_idle")] public bool? ActionIdle { get; init; }
        [JsonPropertyName("has_legal_action")] public bool? HasLegalAction { get; init; }
        [JsonPropertyName("widget_visible")] public string? WidgetVisible { get; init; }
        [JsonPropertyName("include")] public string? Include { get; init; }
        [JsonPropertyName("timeout_ms")] public int? TimeoutMs { get; init; }
    }

    private sealed class DevUiInvokeRequestDto
    {
        [JsonPropertyName("id")] public string? Id { get; init; }
        [JsonPropertyName("action")] public string? Action { get; init; }
        [JsonPropertyName("arg")] public string? Arg { get; init; }
    }

    private sealed class DevUiHotkeyRequestDto
    {
        [JsonPropertyName("key")] public string? Key { get; init; }
    }

    private sealed class CapturedScreenshotFrame
    {
        public ulong FrameSeq { get; init; }
        public byte[] Rgba { get; init; } = Array.Empty<byte>();
        public int Width { get; init; }
        public int Height { get; init; }
        public float ViewportWidth { get; init; }
        public float ViewportHeight { get; init; }
        public List<DevWidgetSnapshot>? OverlayWidgets { get; init; }
    }

    private static readonly ConcurrentQueue<Action> MainQueue = new ConcurrentQueue<Action>();
    private static readonly DevSseRingBuffer SseRing = new DevSseRingBuffer(capacity: 512);
    private static readonly List<PendingWaiter> Waiters = new List<PendingWaiter>();
    private static readonly object LifecycleGate = new object();
    private static readonly object WaiterGate = new object();

    private static HttpListener? _listener;
    private static CancellationTokenSource? _cts;
    private static DevApiSessionInfo? _session;
    private static string _sessionPath = "";
    private static volatile bool _running;
    private static volatile bool _hooksSubscribed;
    private static long _frameSeq;
    private static int _waiterCount;

    // Lightweight frame transition tracker for SSE pushes
    private static string _lastScene = "";
    private static string _lastRoom = "";
    private static int _lastAct = -1;
    private static int _lastFloor = -1;
    private static MapCoord? _lastCoord;
    private static bool _lastInRun;
    private static int _lastCombatRound = -1;
    private static bool _lastLocalTurn;
    private static long _lastSreErrors = -1;
    private static bool _watcherInitialized;

    public static bool IsListening => _running;
    public static ulong CurrentFrameSeq => unchecked((ulong)Volatile.Read(ref _frameSeq));
    public static DevApiSessionInfo? CurrentSession => _session;

    public static void StartIfEnabled()
    {
        lock (LifecycleGate)
        {
            if (_running) return;

            DevApiActivation act = DevApiActivation.Resolve(
                configEnabled: Entry.Config?.DevApiEnabled ?? false,
                configPort: Entry.Config?.DevApiPort ?? DevApiActivation.DefaultPort,
                envEnabled: System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_DEV_API"),
                envPort: System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_DEV_API_PORT"),
                cmdArgs: System.Environment.GetCommandLineArgs());

            if (!act.Enabled)
            {
                return;
            }

            if (!HttpListener.IsSupported)
            {
                Log.Warn("[DevApi] HttpListener is not supported on this runtime; Dev API disabled.");
                return;
            }

            bool explicitPort = !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_DEV_API_PORT"))
                || act.Port != DevApiActivation.DefaultPort;
            int maxAttempts = explicitPort ? 1 : 6;

            HttpListener? bound = null;
            int boundPort = act.Port;
            Exception? lastErr = null;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                int candidate = act.Port == 0 ? 0 : act.Port + attempt;
                if (candidate == 0)
                {
                    Log.Warn("[DevApi] Ephemeral port 0 requires explicit listener; falling back to default port.");
                    candidate = DevApiActivation.DefaultPort;
                }
                var hl = new HttpListener();
                try
                {
                    hl.Prefixes.Add($"http://127.0.0.1:{candidate}/");
                    hl.Start();
                    bound = hl;
                    boundPort = candidate;
                    break;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                    try { hl.Close(); } catch { }
                }
            }

            if (bound == null)
            {
                Log.Error($"[DevApi] Failed to bind loopback listener on 127.0.0.1:{act.Port}: {lastErr?.Message}");
                BotSreTelemetry.RecordError("dev_api_bind", lastErr?.GetType().Name ?? "HttpListenerException", lastErr?.Message ?? "bind_failed");
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var session = new DevApiSessionInfo
            {
                Port = boundPort,
                Pid = System.Environment.ProcessId,
                BaseUrl = $"http://127.0.0.1:{boundPort}",
                Token = DevApiSessionInfo.GenerateToken(),
                BuildSha = DevGameStateReader.GetBuildSha(),
                ModVersion = Entry.Version,
                Sts2Version = DevGameStateReader.GetSts2Version(),
                StartedAt = now.ToString("O", CultureInfo.InvariantCulture),
                StartedUtc = now.ToString("O", CultureInfo.InvariantCulture),
            };

            string dataDir = DevApiSessionInfo.ResolveDataDir(
                Entry.DataDir,
                System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_DATA_DIR"),
                Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "BotTheSpire"));
            string sessionPath = DevApiSessionInfo.SessionPathFor(dataDir);
            DevApiSessionInfo.WriteAtomic(sessionPath, session);

            _listener = bound;
            _session = session;
            _sessionPath = sessionPath;
            _cts = new CancellationTokenSource();
            _running = true;
            _watcherInitialized = false;

            SubscribeEvents();
            CancellationToken ct = _cts.Token;
            _ = Task.Factory.StartNew(
                () => AcceptLoopAsync(bound, ct),
                ct,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            Log.Info($"[DevApi] Listening on {session.BaseUrl}/v1/ (source={act.Source}, session={sessionPath})");
        }
    }

    public static void Shutdown()
    {
        HttpListener? toClose = null;
        CancellationTokenSource? ctsToCancel = null;
        string sessionPath = "";
        lock (LifecycleGate)
        {
            if (!_running && _listener == null) return;
            _running = false;
            toClose = _listener;
            ctsToCancel = _cts;
            sessionPath = _sessionPath;
            _listener = null;
            _cts = null;
            _session = null;
        }

        UnsubscribeEvents();
        DevUiSnapshotBuilder.ResetTimeScaleSafe();
        try { ctsToCancel?.Cancel(); } catch { }
        try { toClose?.Stop(); } catch { }
        try { toClose?.Close(); } catch { }
        try { ctsToCancel?.Dispose(); } catch { }

        // Drain any orphaned callbacks without crashing
        while (MainQueue.TryDequeue(out Action? orphaned))
        {
            try { orphaned(); } catch { }
        }

        List<PendingWaiter>? waitersToCancel = null;
        lock (WaiterGate)
        {
            if (Waiters.Count > 0)
            {
                waitersToCancel = new List<PendingWaiter>(Waiters);
                Waiters.Clear();
                Volatile.Write(ref _waiterCount, 0);
            }
        }
        if (waitersToCancel != null)
        {
            for (int i = 0; i < waitersToCancel.Count; i++)
            {
                waitersToCancel[i].Tcs.TrySetResult(new DevApiCallResult
                {
                    Ok = false,
                    HttpStatus = 409,
                    ErrorCode = DevApiErrorCodes.NotReady,
                    ErrorMessage = "DevApiServer shutting down.",
                });
            }
        }

        if (!string.IsNullOrEmpty(sessionPath))
        {
            DevApiSessionInfo.DeleteIfOwned(sessionPath, System.Environment.ProcessId);
        }
    }

    /// <summary>
    /// Called once per Godot rendered frame on the main thread AFTER production perf telemetry.
    /// Drains queued HTTP work within a strict <= 4 ms frame budget, evaluates pending waiters,
    /// and publishes room/scene/turn transitions to SSE listeners.
    /// </summary>
    public static void DrainMainThreadQueue()
    {
        ulong seq = unchecked((ulong)Interlocked.Increment(ref _frameSeq));
        if (!_running) return;

        long startTick = Stopwatch.GetTimestamp();
        int executed = 0;
        while (executed < MaxWorkItemsPerFrame && MainQueue.TryDequeue(out Action? work))
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                Log.Warn($"[DevApi] Main-thread work item exception: {ex.GetType().Name}: {ex.Message}");
            }
            executed++;
            double elapsedMs = (Stopwatch.GetTimestamp() - startTick) * TicksToMs;
            if (elapsedMs >= FrameBudgetMs)
            {
                break;
            }
        }

        if (Volatile.Read(ref _waiterCount) > 0)
        {
            EvaluateWaitersOnMainThread(seq);
        }

        if (SseRing.LatestSeq >= 0)
        {
            WatchFrameTransitionsOnMainThread(seq);
        }
    }

    public static void NotifyBotActed(int seat, string character, string text)
    {
        if (!_running) return;
        string payload = DevApiJson.Serialize(new Dictionary<string, object?>
        {
            ["frame_seq"] = CurrentFrameSeq,
            ["seat"] = seat,
            ["character"] = character ?? "",
            ["text"] = text ?? "",
        });
        SseRing.Publish("bot_acted", CurrentFrameSeq, payload);
    }

    private static void SubscribeEvents()
    {
        if (_hooksSubscribed) return;
        _hooksSubscribed = true;
        BanterFlightRecorder.UtteranceRecordedForDevApi += OnBanterRecorded;
        TutorWhatIfController.TutorGradedForDevApi += OnTutorGraded;
    }

    private static void UnsubscribeEvents()
    {
        if (!_hooksSubscribed) return;
        _hooksSubscribed = false;
        BanterFlightRecorder.UtteranceRecordedForDevApi -= OnBanterRecorded;
        TutorWhatIfController.TutorGradedForDevApi -= OnTutorGraded;
    }

    private static void OnBanterRecorded(RecordedUtterance u)
    {
        if (!_running) return;
        ulong fseq = CurrentFrameSeq;
        string json = DevApiJson.Serialize(new Dictionary<string, object?>
        {
            ["frame_seq"] = fseq,
            ["utterance_id"] = u.UtteranceId,
            ["seat"] = u.Seat,
            ["speaker"] = u.Speaker,
            ["character"] = u.Character,
            ["personality"] = u.Personality,
            ["trigger"] = u.Trigger,
            ["source"] = u.Source,
            ["text"] = u.FinalText,
            ["floor"] = u.Floor,
            ["round"] = u.Round,
        });
        SseRing.Publish("banter", fseq, json);
    }

    private static void OnTutorGraded(
        string mode,
        string surface,
        string grade,
        float chosenProb,
        float gmProb,
        float deltaPwinPp,
        string chosenLabel,
        string gmLabel)
    {
        if (!_running) return;
        ulong fseq = CurrentFrameSeq;
        string json = DevApiJson.Serialize(new Dictionary<string, object?>
        {
            ["frame_seq"] = fseq,
            ["mode"] = mode,
            ["surface"] = surface,
            ["grade"] = grade,
            ["chosen_prob"] = MathF.Round(chosenProb, 4),
            ["gm_prob"] = MathF.Round(gmProb, 4),
            ["delta_pwin_pp"] = MathF.Round(deltaPwinPp, 2),
            ["chosen_label"] = chosenLabel,
            ["gm_label"] = gmLabel,
        });
        SseRing.Publish("tutor_graded", fseq, json);
    }

    private static void WatchFrameTransitionsOnMainThread(ulong seq)
    {
        RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
        string scene = DevGameStateReader.ResolveSceneName(run, rm, isGameOver);
        string room = run?.CurrentRoom?.GetType().Name ?? "None";
        int act = run != null ? run.CurrentActIndex + 1 : 0;
        int floor = run?.TotalFloor ?? 0;
        MapCoord? coord = run?.CurrentMapCoord;

        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
        int round = cs?.RoundNumber ?? 0;
        bool isLocalTurn = false;
        int energy = 0;
        if (cs != null && run != null)
        {
            Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
            if (lp != null)
            {
                bool playPhase = rm?.ActionQueueSynchronizer?.CombatState == ActionSynchronizerCombatState.PlayPhase;
                isLocalTurn = cs.CurrentSide == CombatSide.Player && lp.Creature.IsAlive && playPhase && !cm!.IsPlayerReadyToEndTurn(lp);
                energy = lp.PlayerCombatState?.Energy ?? 0;
            }
        }

        long errCount = BotSreTelemetry.GetSnapshot().ErrorCount;

        if (!_watcherInitialized)
        {
            _watcherInitialized = true;
            _lastScene = scene;
            _lastRoom = room;
            _lastAct = act;
            _lastFloor = floor;
            _lastCoord = coord;
            _lastInRun = inRun;
            _lastCombatRound = round;
            _lastLocalTurn = isLocalTurn;
            _lastSreErrors = errCount;
            return;
        }

        if (!string.Equals(scene, _lastScene, StringComparison.Ordinal))
        {
            string json = DevApiJson.Serialize(new Dictionary<string, object?>
            {
                ["frame_seq"] = seq,
                ["prev_scene"] = _lastScene,
                ["scene"] = scene,
                ["room"] = room,
                ["in_run"] = inRun,
            });
            SseRing.Publish("screen_changed", seq, json);
        }

        bool roomChanged = inRun && (!_lastInRun
            || !string.Equals(room, _lastRoom, StringComparison.Ordinal)
            || act != _lastAct
            || floor != _lastFloor
            || !Equals(coord, _lastCoord));
        if (roomChanged)
        {
            string json = DevApiJson.Serialize(new Dictionary<string, object?>
            {
                ["frame_seq"] = seq,
                ["scene"] = scene,
                ["room"] = room,
                ["act"] = act,
                ["floor"] = floor,
                ["coord"] = coord.HasValue ? new Dictionary<string, int> { ["row"] = coord.Value.row, ["col"] = coord.Value.col } : null,
            });
            SseRing.Publish("room_entered", seq, json);
        }

        if (cs != null && (round != _lastCombatRound || (isLocalTurn && !_lastLocalTurn)))
        {
            string json = DevApiJson.Serialize(new Dictionary<string, object?>
            {
                ["frame_seq"] = seq,
                ["round"] = round,
                ["side"] = cs.CurrentSide.ToString(),
                ["is_local_turn"] = isLocalTurn,
                ["energy"] = energy,
            });
            SseRing.Publish("turn_started", seq, json);
        }

        if (errCount > _lastSreErrors)
        {
            string json = DevApiJson.Serialize(new Dictionary<string, object?>
            {
                ["frame_seq"] = seq,
                ["error_count"] = errCount,
                ["delta"] = errCount - _lastSreErrors,
            });
            SseRing.Publish("error", seq, json);
        }

        _lastScene = scene;
        _lastRoom = room;
        _lastAct = act;
        _lastFloor = floor;
        _lastCoord = coord;
        _lastInRun = inRun;
        _lastCombatRound = round;
        _lastLocalTurn = isLocalTurn;
        _lastSreErrors = errCount;
    }

    private static async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _running)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    Log.Warn($"[DevApi] Accept loop error: {ex.Message}");
                }
                await Task.Delay(50, ct).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
        }
    }

    private static async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        HttpListenerRequest req = ctx.Request;
        HttpListenerResponse resp = ctx.Response;
        ulong fseq = CurrentFrameSeq;

        try
        {
            DevApiSessionInfo? sess = _session;
            if (sess == null || !_running)
            {
                await WriteErrorAsync(resp, 503, DevApiErrorCodes.NotReady, "Dev API server is shutting down.", fseq, ct).ConfigureAwait(false);
                return;
            }

            // 1. Strict loopback check
            if (!DevApiRouter.IsLoopbackRemote(req.RemoteEndPoint?.Address))
            {
                await WriteErrorAsync(resp, 403, DevApiErrorCodes.ForbiddenHost, "Non-loopback client address rejected.", fseq, ct).ConfigureAwait(false);
                return;
            }

            // 2. Host header check against DNS rebinding
            if (!DevApiRouter.ValidateHostHeader(req.Headers["Host"], sess.Port))
            {
                await WriteErrorAsync(resp, 403, DevApiErrorCodes.ForbiddenHost, "Host header rejected (loopback required).", fseq, ct).ConfigureAwait(false);
                return;
            }

            // 3. Route match & query parsing
            string rawUrl = req.RawUrl ?? "/";
            DevApiRouteMatch match = DevApiRouter.Match(req.HttpMethod, rawUrl);
            Dictionary<string, string> query = DevApiRouter.ParseQuery(rawUrl);

            // 4. Bearer token check BEFORE 404/405 (prevent unauthenticated route probing)
            bool allowQueryToken = match.Route is DevApiRouteId.EventsSse or DevApiRouteId.ViewportScreenshot;
            query.TryGetValue("token", out string? queryToken);
            if (!DevApiRouter.ValidateBearerToken(req.Headers["Authorization"], queryToken, sess.Token, allowQueryToken))
            {
                resp.Headers["WWW-Authenticate"] = "Bearer realm=\"BotTheSpire\"";
                await WriteErrorAsync(resp, 401, DevApiErrorCodes.Unauthorized, "Missing or invalid Bearer token.", fseq, ct).ConfigureAwait(false);
                return;
            }

            if (match.Route == DevApiRouteId.NotFound)
            {
                await WriteErrorAsync(resp, 404, DevApiErrorCodes.NotFound, $"Unknown endpoint '{match.NormalizedPath}'. See GET /v1/ or GET /v1/openapi.json.", fseq, ct).ConfigureAwait(false);
                return;
            }

            if (match.Route == DevApiRouteId.MethodNotAllowed)
            {
                if (match.AllowedMethods != null && match.AllowedMethods.Length > 0)
                {
                    resp.Headers["Allow"] = string.Join(", ", match.AllowedMethods);
                }
                await WriteErrorAsync(resp, 405, DevApiErrorCodes.MethodNotAllowed, $"Method {match.Method} is not allowed on '{match.NormalizedPath}'.", fseq, ct).ConfigureAwait(false);
                return;
            }

            // 5. Dispatch matched route
            switch (match.Route)
            {
                case DevApiRouteId.OpenApi:
                {
                    string specJson = DevApiOpenApi.BuildSpecJson(sess.BaseUrl, Entry.Version, sess.Sts2Version);
                    string etag = DevApiRouter.ComputeJsonEtag(specJson, maskVolatileFrameFields: false);
                    await WriteJsonOrNotModifiedAsync(req, resp, specJson, etag, CurrentFrameSeq, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.EventsSse:
                {
                    await HandleSseStreamAsync(req, resp, query, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.ViewportScreenshot:
                {
                    await HandleScreenshotAsync(req, resp, query, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.Wait:
                {
                    string body = await ReadRequestBodyAsync(req, ct).ConfigureAwait(false);
                    DevApiCallResult waitRes = await HandleWaitAsync(body, ct).ConfigureAwait(false);
                    await WriteCallResultAsync(resp, waitRes, CurrentFrameSeq, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.SessionLaunch:
                {
                    string body = await ReadRequestBodyAsync(req, ct).ConfigureAwait(false);
                    DevApiCallResult launchRes = await DevSessionController.LaunchSessionAsync(
                        body,
                        work => EnqueueMainThreadTaskAsync(work, ct),
                        () => CurrentFrameSeq).ConfigureAwait(false);
                    await WriteCallResultAsync(resp, launchRes, CurrentFrameSeq, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.SessionSaveAndResume:
                {
                    string body = await ReadRequestBodyAsync(req, ct).ConfigureAwait(false);
                    DevApiCallResult srRes = await DevSessionController.SaveAndResumeAsync(
                        body,
                        work => EnqueueMainThreadTaskAsync(work, ct),
                        () => CurrentFrameSeq).ConfigureAwait(false);
                    await WriteCallResultAsync(resp, srRes, CurrentFrameSeq, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.SessionAbandon:
                {
                    string body = await ReadRequestBodyAsync(req, ct).ConfigureAwait(false);
                    DevApiCallResult abRes = await DevSessionController.AbandonSessionAsync(
                        body,
                        work => EnqueueMainThreadTaskAsync(work, ct),
                        () => CurrentFrameSeq).ConfigureAwait(false);
                    await WriteCallResultAsync(resp, abRes, CurrentFrameSeq, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.DebugLoadScenario:
                {
                    string body = await ReadRequestBodyAsync(req, ct).ConfigureAwait(false);
                    DevApiCallResult scRes = await DevScenarioLoader.LoadScenarioAsync(
                        body,
                        work => EnqueueMainThreadTaskAsync(work, ct),
                        () => CurrentFrameSeq).ConfigureAwait(false);
                    await WriteCallResultAsync(resp, scRes, CurrentFrameSeq, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.DebugMutate:
                {
                    string body = await ReadRequestBodyAsync(req, ct).ConfigureAwait(false);
                    DevApiCallResult mutRes = await DevScenarioLoader.MutateAsync(
                        body,
                        work => EnqueueMainThreadTaskAsync(work, ct),
                        () => CurrentFrameSeq).ConfigureAwait(false);
                    await WriteCallResultAsync(resp, mutRes, CurrentFrameSeq, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.DevStage:
                {
                    string body = await ReadRequestBodyAsync(req, ct).ConfigureAwait(false);
                    DevApiCallResult stRes = await DevStageController.StageAsync(
                        body,
                        work => EnqueueMainThreadTaskAsync(work, ct),
                        () => CurrentFrameSeq).ConfigureAwait(false);
                    await WriteCallResultAsync(resp, stRes, CurrentFrameSeq, ct).ConfigureAwait(false);
                    return;
                }

                case DevApiRouteId.DebugScreenshot:
                {
                    string body = await ReadRequestBodyAsync(req, ct).ConfigureAwait(false);
                    DevApiCallResult shotRes = await DevUiSnapshotBuilder.CaptureAndSaveScreenshotAsync(
                        body,
                        work => EnqueueMainThreadAsync(work, ct),
                        ct).ConfigureAwait(false);
                    await WriteCallResultAsync(resp, shotRes, CurrentFrameSeq, ct).ConfigureAwait(false);
                    return;
                }

                default:
                {
                    string body = string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                        ? ""
                        : await ReadRequestBodyAsync(req, ct).ConfigureAwait(false);
                    await HandleMainThreadJsonRouteAsync(req, resp, match, query, body, sess, ct).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            TryCloseQuietly(resp);
        }
        catch (Exception ex)
        {
            Log.Warn($"[DevApi] Request handler error on {req.RawUrl}: {ex.GetType().Name}: {ex.Message}");
            try
            {
                await WriteErrorAsync(resp, 500, DevApiErrorCodes.InternalError, ex.Message, CurrentFrameSeq, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                TryCloseQuietly(resp);
            }
        }
    }

    private static async Task HandleMainThreadJsonRouteAsync(
        HttpListenerRequest req,
        HttpListenerResponse resp,
        DevApiRouteMatch match,
        Dictionary<string, string> query,
        string body,
        DevApiSessionInfo sess,
        CancellationToken ct)
    {
        string? ifMatch = req.Headers["If-Match"];

        var result = await EnqueueMainThreadAsync<(bool IsGet, int Status, string Json, string? Etag, ulong Seq)>(() =>
        {
            ulong seq = CurrentFrameSeq;
            switch (match.Route)
            {
                case DevApiRouteId.RootIndex:
                    return JsonGet(DevGameStateReader.BuildIndexPayload(sess, seq), seq, maskFrameSeq: true);

                case DevApiRouteId.Meta:
                    return JsonGet(DevGameStateReader.BuildMetaPayload(seq), seq, maskFrameSeq: false);

                case DevApiRouteId.Session:
                    return JsonGet(DevGameStateReader.BuildSessionPayload(seq), seq, maskFrameSeq: true);

                case DevApiRouteId.ConfigGet:
                    return JsonGet(DevGameStateReader.BuildConfigPayload(), seq, maskFrameSeq: true);

                case DevApiRouteId.Run:
                {
                    var p = DevGameStateReader.BuildRunPayload(seq);
                    if (p == null) return ErrorResult(409, DevApiErrorCodes.NotInRun, "No active run.", seq);
                    return JsonGet(p, seq, maskFrameSeq: true);
                }

                case DevApiRouteId.Party:
                {
                    var p = DevGameStateReader.BuildPartyPayload(seq);
                    if (p == null) return ErrorResult(409, DevApiErrorCodes.NotInRun, "No active run.", seq);
                    return JsonGet(p, seq, maskFrameSeq: true);
                }

                case DevApiRouteId.PartySeat:
                {
                    int seat = match.SeatParam ?? -1;
                    bool includeCards = DevApiRouter.ParseBoolQuery(query, "include_cards", defaultValue: true);
                    var p = DevGameStateReader.BuildSeatPayload(seat, seq, includeCards);
                    if (p == null) return ErrorResult(409, DevApiErrorCodes.NotInRun, $"Seat {seat} is unavailable (no active run or seat out of range).", seq);
                    return JsonGet(p, seq, maskFrameSeq: true);
                }

                case DevApiRouteId.Combat:
                {
                    var p = DevGameStateReader.BuildCombatPayload(seq);
                    if (p == null) return ErrorResult(409, DevApiErrorCodes.NotInCombat, "Not currently in combat.", seq);
                    return JsonGet(p, seq, maskFrameSeq: true);
                }

                case DevApiRouteId.Map:
                {
                    var p = DevGameStateReader.BuildMapPayload(seq);
                    if (p == null) return ErrorResult(409, DevApiErrorCodes.NotInRun, "Map is unavailable (no active run).", seq);
                    return JsonGet(p, seq, maskFrameSeq: true);
                }

                case DevApiRouteId.Screen:
                    return JsonGet(DevGameStateReader.BuildScreenPayload(seq), seq, maskFrameSeq: true);

                case DevApiRouteId.ActionsGet:
                {
                    DevActionsSnapshot snap = DevActionBridge.BuildActionsSnapshot(seq);
                    var payload = new Dictionary<string, object?>
                    {
                        ["frame_seq"] = snap.FrameSeq,
                        ["scene"] = snap.Scene,
                        ["room"] = snap.Room,
                        ["shape_hash"] = snap.ShapeHash,
                        ["count"] = snap.Candidates.Count,
                        ["gm_top_action_index"] = snap.GmTopActionIndex,
                        ["calibrated_pwin"] = snap.CalibratedPwin.HasValue && float.IsFinite(snap.CalibratedPwin.Value)
                            ? MathF.Round(snap.CalibratedPwin.Value, 4)
                            : (float?)null,
                        ["actions"] = snap.Candidates.Select(c => c.Dto).ToList(),
                    };
                    string json = DevApiJson.Serialize(payload);
                    return (true, 200, json, $"\"{snap.ShapeHash}\"", seq);
                }

                case DevApiRouteId.Tutor:
                    return JsonGet(DevGameStateReader.BuildTutorPayload(seq), seq, maskFrameSeq: true);

                case DevApiRouteId.Shinigami:
                    return JsonGet(DevGameStateReader.BuildShinigamiPayload(seq), seq, maskFrameSeq: true);

                case DevApiRouteId.Telemetry:
                    return JsonGet(DevGameStateReader.BuildTelemetryPayload(seq), seq, maskFrameSeq: false);

                case DevApiRouteId.Net:
                    return JsonGet(DevGameStateReader.BuildNetPayload(seq), seq, maskFrameSeq: true);

                case DevApiRouteId.UiWidgets:
                {
                    query.TryGetValue("prefix", out string? prefix);
                    bool includeHidden = DevApiRouter.ParseBoolQuery(query, "include_hidden", defaultValue: false);
                    return JsonGet(DevWidgetRegistry.BuildWidgetsResponse(prefix, includeHidden, seq), seq, maskFrameSeq: true);
                }

                case DevApiRouteId.UiLayout:
                {
                    query.TryGetValue("prefix", out string? prefix);
                    query.TryGetValue("assert", out string? assertQ);
                    bool includeHidden = DevApiRouter.ParseBoolQuery(query, "include_hidden", defaultValue: false);
                    return JsonGet(DevWidgetRegistry.BuildLayoutResponse(prefix, assertQ, includeHidden, seq), seq, maskFrameSeq: true);
                }

                case DevApiRouteId.Snapshot:
                {
                    HashSet<string> includeSet = DevApiRouter.ParseCsvQuery(query, "include");
                    List<string> include = includeSet.Count > 0 ? includeSet.ToList() : new List<string>();
                    query.TryGetValue("assert", out string? assertQ);
                    var snapObj = DevGameStateReader.BuildSnapshotPayload(
                        include,
                        seq,
                        () => DevActionBridge.BuildActionsPayload(seq),
                        assertQ);
                    return JsonGet(snapObj, seq, maskFrameSeq: true);
                }

                case DevApiRouteId.ActionsExecute:
                {
                    DevExecuteActionRequest? execReq;
                    try
                    {
                        execReq = JsonSerializer.Deserialize<DevExecuteActionRequest>(
                            string.IsNullOrWhiteSpace(body) ? "{}" : body);
                    }
                    catch (JsonException ex)
                    {
                        return ErrorResult(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}", seq);
                    }
                    if (execReq == null)
                    {
                        return ErrorResult(400, DevApiErrorCodes.InvalidArgument, "Request body must be a JSON object.", seq);
                    }

                    DevExecuteActionResponse res = DevActionBridge.Execute(execReq, seq, ifMatch);
                    if (!res.Ok)
                    {
                        return ErrorResult(res.HttpStatus, res.ErrorCode ?? DevApiErrorCodes.ActionNotLegal, res.ErrorMessage ?? "Action failed.", seq);
                    }
                    string okJson = DevApiJson.Serialize(new Dictionary<string, object?>
                    {
                        ["ok"] = true,
                        ["accepted"] = true,
                        ["frame_seq"] = res.FrameSeq,
                        ["action"] = res.ExecutedAction,
                    });
                    return (false, 200, okJson, null, seq);
                }

                case DevApiRouteId.UiInvoke:
                {
                    DevUiInvokeRequestDto? uiReq;
                    try
                    {
                        uiReq = JsonSerializer.Deserialize<DevUiInvokeRequestDto>(
                            string.IsNullOrWhiteSpace(body) ? "{}" : body);
                    }
                    catch (JsonException ex)
                    {
                        return ErrorResult(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}", seq);
                    }
                    DevWidgetInvokeResult res = DevWidgetRegistry.Invoke(uiReq?.Id, uiReq?.Action, uiReq?.Arg);
                    if (!res.Ok)
                    {
                        return ErrorResult(res.HttpStatus, res.ErrorCode ?? DevApiErrorCodes.WidgetNotFound, res.ErrorMessage ?? "Widget invoke failed.", seq);
                    }
                    string okJson = DevApiJson.Serialize(new Dictionary<string, object?>
                    {
                        ["ok"] = true,
                        ["frame_seq"] = seq,
                        ["id"] = res.WidgetId,
                        ["action"] = res.Action,
                    });
                    return (false, 200, okJson, null, seq);
                }

                case DevApiRouteId.UiHotkey:
                {
                    DevUiHotkeyRequestDto? hkReq;
                    try
                    {
                        hkReq = JsonSerializer.Deserialize<DevUiHotkeyRequestDto>(
                            string.IsNullOrWhiteSpace(body) ? "{}" : body);
                    }
                    catch (JsonException ex)
                    {
                        return ErrorResult(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}", seq);
                    }
                    DevWidgetInvokeResult res = DevWidgetRegistry.TriggerHotkey(hkReq?.Key);
                    if (!res.Ok)
                    {
                        return ErrorResult(res.HttpStatus, res.ErrorCode ?? DevApiErrorCodes.InvalidArgument, res.ErrorMessage ?? "Hotkey failed.", seq);
                    }
                    string okJson = DevApiJson.Serialize(new Dictionary<string, object?>
                    {
                        ["ok"] = true,
                        ["frame_seq"] = seq,
                        ["id"] = res.WidgetId,
                        ["action"] = res.Action,
                    });
                    return (false, 200, okJson, null, seq);
                }

                case DevApiRouteId.ConfigPatch:
                    return FromCallResult(DevSessionController.ApplyConfigPatch(body, seq), seq);

                case DevApiRouteId.PartySeatPatch:
                    return FromCallResult(DevSessionController.PatchSeat(match.SeatParam ?? -1, body, seq), seq);

                case DevApiRouteId.PartyAfkPatch:
                    return FromCallResult(DevSessionController.SetAfk(body, seq), seq);

                case DevApiRouteId.DebugTriggerScreen:
                    return FromCallResult(DevSessionController.DebugTriggerScreen(body, seq), seq);

                case DevApiRouteId.DebugMapDoodle:
                    return FromCallResult(DevSessionController.DebugMapDoodle(body, seq), seq);

                case DevApiRouteId.DebugScenarios:
                    return JsonGet(DevScenarioLoader.BuildCatalogPayload(seq), seq, maskFrameSeq: true);

                case DevApiRouteId.DebugUiSnapshot:
                {
                    bool resetFlicker = DevApiRouter.ParseBoolQuery(query, "reset_flicker", defaultValue: false);
                    return JsonGet(DevUiSnapshotBuilder.BuildUiSnapshotPayload(resetFlicker, seq), seq, maskFrameSeq: true);
                }

                case DevApiRouteId.DebugTimeScale:
                    return FromCallResult(DevUiSnapshotBuilder.HandleSetTimeScale(body), seq);

                case DevApiRouteId.DebugBugReport:
                {
                    var br = BotTheSpire.Telemetry.BugReportExporter.ExportBugReportBundle();
                    if (!br.Success)
                    {
                        return ErrorResult(500, DevApiErrorCodes.InternalError, string.IsNullOrWhiteSpace(br.ErrorMessage) ? "Bug report export failed." : br.ErrorMessage, seq);
                    }
                    string okJson = DevApiJson.Serialize(new Dictionary<string, object?>
                    {
                        ["ok"] = true,
                        ["frame_seq"] = seq,
                        ["zip_path"] = br.PrimaryZipPath,
                        ["desktop_copy_path"] = br.DesktopCopyPath,
                        ["size_bytes"] = br.SizeBytes,
                        ["entry_count"] = br.EntryCount,
                    });
                    return (false, 200, okJson, null, seq);
                }

                default:
                    return ErrorResult(404, DevApiErrorCodes.NotFound, $"Unhandled route '{match.NormalizedPath}'.", seq);
            }
        }, ct).ConfigureAwait(false);

        if (result.IsGet && !string.IsNullOrEmpty(result.Etag))
        {
            await WriteJsonOrNotModifiedAsync(req, resp, result.Json, result.Etag, result.Seq, ct).ConfigureAwait(false);
        }
        else
        {
            await WriteJsonAsync(resp, result.Status, result.Json, result.Seq, result.Etag, ct).ConfigureAwait(false);
        }
    }

    private static (bool IsGet, int Status, string Json, string? Etag, ulong Seq) JsonGet(
        object payload,
        ulong seq,
        bool maskFrameSeq)
    {
        string json = DevApiJson.Serialize(payload);
        string etag = DevApiRouter.ComputeJsonEtag(json, maskVolatileFrameFields: maskFrameSeq);
        return (true, 200, json, etag, seq);
    }

    private static (bool IsGet, int Status, string Json, string? Etag, ulong Seq) ErrorResult(
        int status,
        string code,
        string message,
        ulong seq)
    {
        DevApiErrorEnvelope env = DevApiErrorEnvelope.Create(
            status,
            code,
            message,
            seq,
            retryable: code is DevApiErrorCodes.AnimationBusy or DevApiErrorCodes.StaleFrame or DevApiErrorCodes.WaitTimeout);
        return (false, status, DevApiJson.Serialize(env), null, seq);
    }

    private static (bool IsGet, int Status, string Json, string? Etag, ulong Seq) FromCallResult(
        DevApiCallResult res,
        ulong seq)
    {
        if (!res.Ok)
        {
            return ErrorResult(res.HttpStatus, res.ErrorCode ?? DevApiErrorCodes.ValidationFailed, res.ErrorMessage ?? "Request failed.", seq);
        }
        return (false, res.HttpStatus, DevApiJson.Serialize(res.Payload), null, seq);
    }

    private static async Task HandleScreenshotAsync(
        HttpListenerRequest req,
        HttpListenerResponse resp,
        Dictionary<string, string> query,
        CancellationToken ct)
    {
        query.TryGetValue("overlay", out string? overlayMode);
        bool drawOverlay = !string.IsNullOrWhiteSpace(overlayMode)
            && !string.Equals(overlayMode.Trim(), "none", StringComparison.OrdinalIgnoreCase);
        bool includeKeepouts = string.Equals(overlayMode?.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(overlayMode?.Trim(), "keepouts", StringComparison.OrdinalIgnoreCase);

        float requestedScale = 1.0f;
        if (query.TryGetValue("scale", out string? scaleStr)
            && float.TryParse(scaleStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedScale))
        {
            requestedScale = Math.Clamp(parsedScale, 0.25f, 1.0f);
        }

        CapturedScreenshotFrame? frame = await EnqueueMainThreadAsync<CapturedScreenshotFrame?>(() =>
        {
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            Viewport? vp = tree?.Root?.GetViewport();
            if (vp == null) return null;

            Vector2 vpSize = vp.GetVisibleRect().Size;
            using Image? raw = vp.GetTexture()?.GetImage();
            if (raw == null || raw.GetWidth() <= 0 || raw.GetHeight() <= 0)
            {
                return null;
            }

            if (raw.GetFormat() != Image.Format.Rgba8)
            {
                raw.Convert(Image.Format.Rgba8);
            }

            int w = raw.GetWidth();
            int h = raw.GetHeight();
            if (requestedScale < 0.99f)
            {
                int nw = Math.Max(64, (int)MathF.Round(w * requestedScale));
                int nh = Math.Max(64, (int)MathF.Round(h * requestedScale));
                raw.Resize(nw, nh, Image.Interpolation.Bilinear);
                w = raw.GetWidth();
                h = raw.GetHeight();
            }

            byte[] rgba = raw.GetData();
            List<DevWidgetSnapshot>? widgets = drawOverlay
                ? DevWidgetRegistry.CaptureAll(prefixFilter: null, includeHidden: false, includeKeepouts: includeKeepouts, includeMetrics: false)
                : null;

            return new CapturedScreenshotFrame
            {
                FrameSeq = CurrentFrameSeq,
                Rgba = rgba,
                Width = w,
                Height = h,
                ViewportWidth = vpSize.X > 1f ? vpSize.X : w,
                ViewportHeight = vpSize.Y > 1f ? vpSize.Y : h,
                OverlayWidgets = widgets,
            };
        }, ct).ConfigureAwait(false);

        if (frame == null || frame.Rgba.Length == 0)
        {
            await WriteErrorAsync(resp, 409, DevApiErrorCodes.NotReady, "Viewport image is not available on this frame.", CurrentFrameSeq, ct).ConfigureAwait(false);
            return;
        }

        // Rasterize requested debug bounding boxes and compress PNG off Godot's main thread.
        byte[] pngBytes = await Task.Run(() =>
        {
            if (frame.OverlayWidgets != null && frame.OverlayWidgets.Count > 0)
            {
                float sx = frame.ViewportWidth > 0f ? frame.Width / frame.ViewportWidth : 1f;
                float sy = frame.ViewportHeight > 0f ? frame.Height / frame.ViewportHeight : 1f;
                for (int i = 0; i < frame.OverlayWidgets.Count; i++)
                {
                    DevWidgetSnapshot w = frame.OverlayWidgets[i];
                    if (!w.Visible || !w.Rect.IsValidNonEmpty) continue;
                    DevRect scaled = new DevRect(w.Rect.X * sx, w.Rect.Y * sy, w.Rect.W * sx, w.Rect.H * sy);
                    (byte r, byte g, byte b) = w.IsKeepout
                        ? ((byte)70, (byte)205, (byte)255)
                        : (w.Group == "modal"
                            ? ((byte)255, (byte)215, (byte)64)
                            : ((byte)80, (byte)245, (byte)140));
                    DevPngEncoder.DrawRectOutline(frame.Rgba, frame.Width, frame.Height, scaled, r, g, b, a: 235, thickness: 2);
                }
            }
            return DevPngEncoder.EncodeRgba(frame.Rgba, frame.Width, frame.Height);
        }, ct).ConfigureAwait(false);

        resp.StatusCode = 200;
        resp.ContentType = "image/png";
        resp.Headers["Cache-Control"] = "no-store";
        resp.Headers["X-Frame-Seq"] = frame.FrameSeq.ToString(CultureInfo.InvariantCulture);
        resp.Headers["X-Image-Size"] = $"{frame.Width}x{frame.Height}";
        resp.ContentLength64 = pngBytes.Length;
        await resp.OutputStream.WriteAsync(pngBytes, 0, pngBytes.Length, ct).ConfigureAwait(false);
        resp.OutputStream.Close();
    }

    private static async Task HandleSseStreamAsync(
        HttpListenerRequest req,
        HttpListenerResponse resp,
        Dictionary<string, string> query,
        CancellationToken ct)
    {
        HashSet<string> topicFilter = DevApiRouter.ParseCsvQuery(query, "types");
        long sinceSeq = SseRing.LatestSeq;

        string? lastEventHdr = req.Headers["Last-Event-ID"];
        if (!string.IsNullOrWhiteSpace(lastEventHdr)
            && long.TryParse(lastEventHdr.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLast))
        {
            sinceSeq = Math.Max(0, parsedLast);
        }
        else if (query.TryGetValue("since_seq", out string? sinceStr)
            && long.TryParse(sinceStr.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSince))
        {
            sinceSeq = Math.Max(0, parsedSince);
        }
        else if (query.TryGetValue("replay", out string? replayStr)
            && int.TryParse(replayStr.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int replayCount)
            && replayCount > 0)
        {
            sinceSeq = Math.Max(0, SseRing.LatestSeq - replayCount);
        }

        resp.StatusCode = 200;
        resp.ContentType = "text/event-stream; charset=utf-8";
        resp.SendChunked = true;
        resp.Headers["Cache-Control"] = "no-cache";
        resp.Headers["Connection"] = "keep-alive";
        resp.Headers["X-Accel-Buffering"] = "no";

        Stream outStream = resp.OutputStream;
        long cursor = sinceSeq;

        try
        {
            string helloPayload = DevApiJson.Serialize(new Dictionary<string, object?>
            {
                ["frame_seq"] = CurrentFrameSeq,
                ["latest_seq"] = SseRing.LatestSeq,
                ["since_seq"] = cursor,
            });
            byte[] helloBytes = Encoding.UTF8.GetBytes($"event: connected\ndata: {helloPayload}\n\n");
            await outStream.WriteAsync(helloBytes, 0, helloBytes.Length, ct).ConfigureAwait(false);
            await outStream.FlushAsync(ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested && _running)
            {
                List<DevSseEvent> batch = SseRing.ReadSince(cursor, topicFilter.Count > 0 ? topicFilter : null);
                if (batch.Count > 0)
                {
                    var sb = new StringBuilder(batch.Count * 192);
                    for (int i = 0; i < batch.Count; i++)
                    {
                        sb.Append(DevSseRingBuffer.FormatSseFrame(batch[i]));
                        if (batch[i].Seq > cursor) cursor = batch[i].Seq;
                    }
                    byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
                    await outStream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                    await outStream.FlushAsync(ct).ConfigureAwait(false);
                    continue;
                }

                // Wait for next event or 15s keepalive heartbeat
                long known = SseRing.LatestSeq;
                if (known > cursor) cursor = known;

                using var hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hbCts.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    await SseRing.WaitForNextAsync(known, hbCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    byte[] ping = Encoding.UTF8.GetBytes($": keepalive frame_seq={CurrentFrameSeq}\n\n");
                    await outStream.WriteAsync(ping, 0, ping.Length, ct).ConfigureAwait(false);
                    await outStream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (IOException) { }
        catch (HttpListenerException) { }
        catch (OperationCanceledException) { }
        finally
        {
            TryCloseQuietly(resp);
        }
    }

    private static async Task<DevApiCallResult> HandleWaitAsync(string body, CancellationToken ct)
    {
        DevWaitRequestDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<DevWaitRequestDto>(
                string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
        catch (JsonException ex)
        {
            return new DevApiCallResult
            {
                Ok = false,
                HttpStatus = 400,
                ErrorCode = DevApiErrorCodes.InvalidArgument,
                ErrorMessage = $"Invalid JSON: {ex.Message}",
            };
        }

        dto ??= new DevWaitRequestDto();
        int timeoutMs = Math.Clamp(dto.TimeoutMs ?? 15_000, 50, 120_000);
        HashSet<string>? scenes = null;
        if (!string.IsNullOrWhiteSpace(dto.Scene))
        {
            scenes = new HashSet<string>(
                dto.Scene.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
        }

        List<string>? snapInclude = null;
        if (!string.IsNullOrWhiteSpace(dto.Include))
        {
            snapInclude = dto.Include
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => s.Length > 0)
                .ToList();
        }

        bool noConditionGiven = scenes == null
            && string.IsNullOrWhiteSpace(dto.Room)
            && !dto.InRun.HasValue
            && !dto.InCombat.HasValue
            && !dto.IsLocalTurn.HasValue
            && !dto.RoundAtLeast.HasValue
            && !dto.FloorAtLeast.HasValue
            && !dto.MinFrameSeq.HasValue
            && !dto.ActionIdle.HasValue
            && !dto.HasLegalAction.HasValue
            && string.IsNullOrWhiteSpace(dto.WidgetVisible);

        var cond = new DevWaitCondition
        {
            Scenes = scenes,
            Room = string.IsNullOrWhiteSpace(dto.Room) ? null : dto.Room.Trim(),
            InRun = dto.InRun,
            InCombat = dto.InCombat,
            IsLocalTurn = dto.IsLocalTurn,
            RoundAtLeast = dto.RoundAtLeast,
            FloorAtLeast = dto.FloorAtLeast,
            MinFrameSeq = noConditionGiven ? CurrentFrameSeq + 1 : dto.MinFrameSeq,
            ActionIdle = dto.ActionIdle,
            HasLegalAction = dto.HasLegalAction,
            WidgetVisible = string.IsNullOrWhiteSpace(dto.WidgetVisible) ? null : dto.WidgetVisible.Trim(),
            SnapshotInclude = snapInclude,
            TimeoutMs = timeoutMs,
        };

        long nowMs = System.Environment.TickCount64;
        var waiter = new PendingWaiter
        {
            Cond = cond,
            StartedTickMs = nowMs,
            DeadlineTickMs = nowMs + timeoutMs,
            Tcs = new TaskCompletionSource<DevApiCallResult>(TaskCreationOptions.RunContinuationsAsynchronously),
        };

        lock (WaiterGate)
        {
            Waiters.Add(waiter);
            Volatile.Write(ref _waiterCount, Waiters.Count);
        }

        using CancellationTokenRegistration reg = ct.Register(() =>
        {
            lock (WaiterGate)
            {
                Waiters.Remove(waiter);
                Volatile.Write(ref _waiterCount, Waiters.Count);
            }
            waiter.Tcs.TrySetCanceled(ct);
        });

        return await waiter.Tcs.Task.ConfigureAwait(false);
    }

    private static void EvaluateWaitersOnMainThread(ulong seq)
    {
        List<PendingWaiter> snapshot;
        lock (WaiterGate)
        {
            if (Waiters.Count == 0)
            {
                Volatile.Write(ref _waiterCount, 0);
                return;
            }
            snapshot = new List<PendingWaiter>(Waiters);
        }

        long nowMs = System.Environment.TickCount64;
        RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
        string scene = DevGameStateReader.ResolveSceneName(run, rm, isGameOver);
        string room = run?.CurrentRoom?.GetType().Name ?? "None";
        bool inCombat = inRun && CombatManager.Instance?.IsInProgress == true;
        bool busy = rm != null && ((rm.ActionExecutor?.IsRunning ?? false) || (rm.ActionQueueSet != null && !rm.ActionQueueSet.IsEmpty) || DevGameStateReader.IsRunChangingRooms(rm));

        bool? cachedLocalTurn = null;
        int? cachedRound = null;
        if (inCombat)
        {
            CombatState? cs = CombatManager.Instance?.DebugOnlyGetState();
            if (cs != null)
            {
                cachedRound = cs.RoundNumber;
                Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
                bool playPhase = rm?.ActionQueueSynchronizer?.CombatState == ActionSynchronizerCombatState.PlayPhase;
                cachedLocalTurn = lp != null && cs.CurrentSide == CombatSide.Player && lp.Creature.IsAlive && playPhase && !CombatManager.Instance!.IsPlayerReadyToEndTurn(lp);
            }
        }

        var completed = new List<PendingWaiter>();
        for (int i = 0; i < snapshot.Count; i++)
        {
            PendingWaiter w = snapshot[i];
            DevWaitCondition c = w.Cond;
            bool match = true;

            if (c.MinFrameSeq.HasValue && seq < c.MinFrameSeq.Value) match = false;
            if (match && c.InRun.HasValue && inRun != c.InRun.Value) match = false;
            if (match && c.InCombat.HasValue && inCombat != c.InCombat.Value) match = false;
            if (match && c.Scenes != null && !c.Scenes.Contains(scene)) match = false;
            if (match && c.Room != null
                && !room.Equals(c.Room, StringComparison.OrdinalIgnoreCase)
                && !room.Contains(c.Room, StringComparison.OrdinalIgnoreCase))
            {
                match = false;
            }
            if (match && c.ActionIdle.HasValue && busy == c.ActionIdle.Value) match = false;
            if (match && c.FloorAtLeast.HasValue && (!inRun || (run?.TotalFloor ?? 0) < c.FloorAtLeast.Value)) match = false;
            if (match && c.RoundAtLeast.HasValue && (!cachedRound.HasValue || cachedRound.Value < c.RoundAtLeast.Value)) match = false;
            if (match && c.IsLocalTurn.HasValue && (!cachedLocalTurn.HasValue || cachedLocalTurn.Value != c.IsLocalTurn.Value)) match = false;

            if (match && c.WidgetVisible != null)
            {
                List<DevWidgetSnapshot> widgets = DevWidgetRegistry.CaptureAll(c.WidgetVisible, includeHidden: false, includeKeepouts: false, includeMetrics: false);
                bool vis = widgets.Any(x => string.Equals(x.Id, c.WidgetVisible, StringComparison.OrdinalIgnoreCase) && x.Visible);
                if (!vis) match = false;
            }

            if (match && c.HasLegalAction.HasValue)
            {
                DevActionsSnapshot actSnap = DevActionBridge.BuildActionsSnapshot(seq);
                bool hasAct = actSnap.Candidates.Count > 0;
                if (hasAct != c.HasLegalAction.Value) match = false;
            }

            if (match)
            {
                Dictionary<string, object?>? snapPayload = null;
                if (c.SnapshotInclude != null && c.SnapshotInclude.Count > 0)
                {
                    snapPayload = DevGameStateReader.BuildSnapshotPayload(
                        c.SnapshotInclude,
                        seq,
                        () => DevActionBridge.BuildActionsPayload(seq),
                        null);
                }
                w.Tcs.TrySetResult(new DevApiCallResult
                {
                    Ok = true,
                    HttpStatus = 200,
                    Payload = new Dictionary<string, object?>
                    {
                        ["ok"] = true,
                        ["matched"] = true,
                        ["frame_seq"] = seq,
                        ["elapsed_ms"] = nowMs - w.StartedTickMs,
                        ["scene"] = scene,
                        ["room"] = room,
                        ["in_run"] = inRun,
                        ["snapshot"] = snapPayload,
                    },
                });
                completed.Add(w);
            }
            else if (nowMs >= w.DeadlineTickMs)
            {
                w.Tcs.TrySetResult(new DevApiCallResult
                {
                    Ok = false,
                    HttpStatus = 409,
                    ErrorCode = DevApiErrorCodes.WaitTimeout,
                    ErrorMessage = $"Wait timed out after {c.TimeoutMs} ms (current scene='{scene}', room='{room}', in_run={inRun}).",
                });
                completed.Add(w);
            }
        }

        if (completed.Count > 0)
        {
            lock (WaiterGate)
            {
                for (int i = 0; i < completed.Count; i++) Waiters.Remove(completed[i]);
                Volatile.Write(ref _waiterCount, Waiters.Count);
            }
        }
    }

    private static async Task<T> EnqueueMainThreadAsync<T>(Func<T> work, CancellationToken ct)
    {
        if (!_running || ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        MainQueue.Enqueue(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }
            try
            {
                tcs.TrySetResult(work());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return await tcs.Task.ConfigureAwait(false);
    }

    private static async Task<DevApiCallResult> EnqueueMainThreadTaskAsync(
        Func<Task<DevApiCallResult>> work,
        CancellationToken ct)
    {
        Task<DevApiCallResult> inner = await EnqueueMainThreadAsync(work, ct).ConfigureAwait(false);
        return await inner.ConfigureAwait(false);
    }

    private static async Task<string> ReadRequestBodyAsync(HttpListenerRequest req, CancellationToken ct)
    {
        if (!req.HasEntityBody) return "";
        if (req.ContentLength64 > MaxRequestBodyBytes)
        {
            throw new InvalidOperationException($"Request body too large ({req.ContentLength64} bytes > {MaxRequestBodyBytes}).");
        }

        Encoding enc = req.ContentEncoding ?? Encoding.UTF8;
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int total = 0;
        while (true)
        {
            int n = await req.InputStream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
            if (total > MaxRequestBodyBytes)
            {
                throw new InvalidOperationException($"Request body exceeded {MaxRequestBodyBytes} bytes.");
            }
            ms.Write(buf, 0, n);
        }
        return enc.GetString(ms.ToArray());
    }

    private static async Task WriteJsonOrNotModifiedAsync(
        HttpListenerRequest req,
        HttpListenerResponse resp,
        string json,
        string etag,
        ulong frameSeq,
        CancellationToken ct)
    {
        string? ifNoneMatch = req.Headers["If-None-Match"];
        if (DevApiRouter.ETagMatches(ifNoneMatch, etag))
        {
            resp.StatusCode = 304;
            resp.Headers["ETag"] = etag;
            resp.Headers["Cache-Control"] = "no-cache";
            resp.Headers["X-Frame-Seq"] = frameSeq.ToString(CultureInfo.InvariantCulture);
            resp.OutputStream.Close();
            return;
        }
        await WriteJsonAsync(resp, 200, json, frameSeq, etag, ct).ConfigureAwait(false);
    }

    private static async Task WriteCallResultAsync(
        HttpListenerResponse resp,
        DevApiCallResult res,
        ulong frameSeq,
        CancellationToken ct)
    {
        if (!res.Ok)
        {
            await WriteErrorAsync(
                resp,
                res.HttpStatus,
                res.ErrorCode ?? DevApiErrorCodes.ValidationFailed,
                res.ErrorMessage ?? "Request failed.",
                frameSeq,
                ct).ConfigureAwait(false);
            return;
        }
        string json = DevApiJson.Serialize(res.Payload);
        await WriteJsonAsync(resp, res.HttpStatus, json, frameSeq, etag: null, ct).ConfigureAwait(false);
    }

    private static Task WriteErrorAsync(
        HttpListenerResponse resp,
        int status,
        string code,
        string message,
        ulong frameSeq,
        CancellationToken ct)
    {
        DevApiErrorEnvelope env = DevApiErrorEnvelope.Create(
            status,
            code,
            message,
            frameSeq,
            retryable: code is DevApiErrorCodes.AnimationBusy or DevApiErrorCodes.StaleFrame or DevApiErrorCodes.WaitTimeout);
        return WriteJsonAsync(resp, status, DevApiJson.Serialize(env), frameSeq, etag: null, ct);
    }

    private static async Task WriteJsonAsync(
        HttpListenerResponse resp,
        int status,
        string json,
        ulong frameSeq,
        string? etag,
        CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        resp.StatusCode = status;
        resp.ContentType = "application/json; charset=utf-8";
        resp.Headers["Cache-Control"] = "no-cache";
        resp.Headers["X-Frame-Seq"] = frameSeq.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(etag))
        {
            resp.Headers["ETag"] = etag;
        }
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
        resp.OutputStream.Close();
    }

    private static void TryCloseQuietly(HttpListenerResponse resp)
    {
        try { resp.Abort(); } catch { }
    }
}
#endif
