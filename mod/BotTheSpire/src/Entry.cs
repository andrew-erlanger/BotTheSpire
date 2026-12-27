using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using BotTheSpire.Driver;
using BotTheSpire.FilmRoom;
using BotTheSpire.Net;
using BotTheSpire.PureCs;
using BotTheSpire.Telemetry;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using BotTheSpire.Voice;
#if !WORKSHOP_BUILD
using BotTheSpire.DevApi;
#endif

namespace BotTheSpire;

[ModInitializer("Init")]
public static class Entry
{
    public static readonly ModVersionInfo VersionInfo = LoadVersionInfo();
    public static string ModVersion => VersionInfo.SemVer;
    public static string ModVersionDisplay => VersionInfo.Display;
    public static string ModShortSha => VersionInfo.ShortSha;
    public static string ModVersionFullBadge => VersionInfo.FullBadge;
    public static string Version => VersionInfo.SemVer;

    private static ModVersionInfo LoadVersionInfo()
    {
        string? manifestVer = null;
        try
        {
            string modDir = Path.GetDirectoryName(typeof(Entry).Assembly.Location) ?? "";
            string manifestPath = Path.Combine(modDir, "BotTheSpire.json");
            if (!string.IsNullOrEmpty(modDir) && File.Exists(manifestPath))
            {
                manifestVer = ModVersionFormatter.TryParseManifestVersion(File.ReadAllText(manifestPath));
            }
        }
        catch { }

        string? infoVer = null;
        try
        {
            var attr = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<
                System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Entry).Assembly);
            infoVer = attr?.InformationalVersion;
        }
        catch { }

        string fallback = !string.IsNullOrWhiteSpace(manifestVer) ? manifestVer : ModVersionFormatter.DefaultFallbackVersion;
        return ModVersionFormatter.Parse(infoVer, fallback);
    }

    public static string ModDir = "";
    public static string DataDir = "";
    public static string ConfigPath = "";
    public static Config Config = null!;
    public static AiSeatCoordinator? Coordinator;
    public static AiLobbyOverlay? Overlay;
    public static BotHubOverlay? BotHub;
    public static ModOptionsOverlay? OptionsOverlay;
    public static AiSpeechBubbleOverlay? SpeechBubbles;
    public static AiCommsOverlay? Comms;
    public static SquadSuperlativesOverlay? SuperlativesOverlay;
    public static MapColorLegendOverlay? MapColorLegend;
    public static AutopilotProbOverlay? AutopilotProbOverlay;
    public static ShinigamiOverlay? Shinigami;
    public static TutorWhatIfOverlay? TutorOverlay;
    public static TutorWhatIfController? TutorController;
    public static TutorWhisperOverlay? TutorWhisper;
    public static TutorGolfOverlay? TutorGolfOverlay;
    public static TutorMapPathOverlay? TutorMapPathOverlay;
    public static TutorSurfacesModal? TutorSurfacesModal;
    public static AiSquadAbandonConfirmModal? AiAbandonConfirmModal;
    public static BugReportModal? BugReportModal;
#if !WORKSHOP_BUILD
    public static DebugScreenshotOverlay? DebugShot;
#endif
    public static ISpireVoice? Voice;

    public static bool IsSmokeTest => _smokeTestMode;
    public static bool IsSafeMode { get; private set; }
    public static string BootErrorSummary { get; private set; } = "";

    private static Harmony? _harmony;
    private static bool _processExitHooked;
    private static bool _smokeTestMode;
    private static bool _autoContinueMode;
    private static bool _autoNativeHostMode;
    private static bool _autoNativeResumeMode;
    private static bool _autoLaunchedOnce;
    private static ulong _attachedMs;

    // Zero-allocation perf telemetry ring buffers (logged every 5s during active runs for J0 smoke tests)
    private const int PerfCap = 512;
    private static readonly double[] _frameMsBuf = new double[PerfCap];
    private static readonly double[] _tickMsBuf = new double[PerfCap];
    private static readonly double[] _sortScratch = new double[PerfCap];
    private static int _perfCount;
    private static long _lastFrameTicks;
    private static ulong _lastPerfLogMs;
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
#if !WORKSHOP_BUILD
    internal readonly record struct DevPerfSnapshot(
        double Fps,
        double P95FrameMs,
        double MaxFrameMs,
        double BotTickP95Ms,
        double BotTickMaxMs);

    private static double _lastFps;
    private static double _lastFrameMs;
    private static double _lastP95FrameMs;
    private static double _lastMaxFrameMs;
    private static double _lastBotTickP95Ms;
    private static double _lastBotTickMaxMs;

    internal static DevPerfSnapshot GetDevPerfSnapshot() =>
        new DevPerfSnapshot(_lastFps, _lastP95FrameMs, _lastMaxFrameMs, _lastBotTickP95Ms, _lastBotTickMaxMs);

    internal static double GetLastFrameMsForDevApi() => _lastFrameMs;
#endif

    // Lifecycle tracking for SRE telemetry (1P Solo + Co-op + Hybrid)
    private static RunState? _trackedLifecycleRun;
    private static bool _trackedRunEndedNormally;
    private static bool _nextRunIsResume;
    private static bool _wasOnMainMenu;
    private static int _lastTrackedPartySize;
    private static string[] _lastTrackedClasses = Array.Empty<string>();
    private static bool _clipKeyWasDown;
    private static bool _flagCringeKeyWasDown;
    private static ChecksumTracker? _subscribedChecksumTracker;
    private static long _desyncCount;

    /// <summary>Total multiplayer <see cref="ChecksumTracker.StateDiverged"/> events observed this process.</summary>
    public static long DesyncCount => System.Threading.Interlocked.Read(ref _desyncCount);

    public static void NotifyRunResumed() => _nextRunIsResume = true;

    public static void NotifyRunEnded(RunState? run, bool? isVictory = null)
    {
        if (run != null && ReferenceEquals(_trackedLifecycleRun, run) && !_trackedRunEndedNormally)
        {
            _trackedRunEndedNormally = true;
            SpireDojoRun.OnRunEndedOrAbandoned();
            TutorWhatIfController.OnRunEndedOrAbandoned();
            bool won = isVictory ?? run.Players.Any(p => p.Creature.IsAlive);
            FilmRoomRunSummary filmSummary = FilmRoomTracker.Instance.OnRunEnded(won);
            FumbleCardPayload payload = FilmRoomBridge.ToCardPayload(filmSummary);
            SuperlativesOverlay?.SetFilmRoomPayload(payload);

            bool isSoloRun = AiPartyRun.Current == null && run.Players.Count <= 1;
            if (isSoloRun && !_smokeTestMode && FilmRoomBridge.HasMeaningfulSoloContent(filmSummary))
            {
                SuperlativesOverlay?.ShowSoloFilmRoomButton(payload);
            }

            EmitLifecycle("run_end", run);
        }
    }

    public static int CountBotCanvasNodes()
    {
        try
        {
            if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null) return 0;
            int total = 0;
            int rootChildren = tree.Root.GetChildCount();
            for (int i = 0; i < rootChildren; i++)
            {
                Node child = tree.Root.GetChild(i);
                if (child is CanvasLayer cl && GodotObject.IsInstanceValid(cl))
                {
                    string name = cl.Name.ToString();
                    if (name.StartsWith("BotTheSpire", StringComparison.Ordinal))
                    {
                        total += CountSubtreeNodes(cl);
                    }
                }
            }
            total += OverlayHostStack.CountOverlayNodes();
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static void PreJitType(Type t)
    {
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.DeclaredOnly;
        foreach (System.Reflection.MethodInfo m in t.GetMethods(flags))
        {
            if (m.IsAbstract || m.ContainsGenericParameters || m.IsGenericMethodDefinition) continue;
            try { System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle); } catch { }
        }
    }

    private static int CountSubtreeNodes(Node node)
    {
        int count = 1;
        int n = node.GetChildCount();
        for (int i = 0; i < n; i++)
        {
            Node c = node.GetChild(i);
            if (c != null && GodotObject.IsInstanceValid(c))
            {
                count += CountSubtreeNodes(c);
            }
        }
        return count;
    }

    private static string[] ExtractRunClasses(RunState? run)
    {
        if (run == null || run.Players.Count == 0) return Array.Empty<string>();
        string[] arr = new string[run.Players.Count];
        for (int i = 0; i < run.Players.Count; i++)
        {
            arr[i] = run.Players[i]?.Character?.Id.Entry ?? "UNKNOWN";
        }
        return arr;
    }

    private static void EmitLifecycle(string phase, RunState? run, int fallbackPartySize = 0, string[]? fallbackClasses = null)
    {
        double gcMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        int canvasNodes = CountBotCanvasNodes();
        int partySize = run != null ? run.Players.Count : fallbackPartySize;
        string[] classes = run != null ? ExtractRunClasses(run) : (fallbackClasses ?? Array.Empty<string>());
        BotSreTelemetry.RecordLifecycle(phase, partySize, classes, gcMb, canvasNodes);
    }

    private static string GetBuildFlavorString() =>
#if WORKSHOP_BUILD
        "workshop";
#else
        "standard";
#endif

    private static string GetFullSts2VersionString() =>
#if STS2_V0115
        "v0.115.0";
#elif STS2_V0111
        "v0.111.1";
#else
        "v0.114.0";
#endif

    private static void HookProcessExitOnce()
    {
        if (_processExitHooked) return;
        _processExitHooked = true;
        try { AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown(); } catch { }
    }

    private static void EnterSafeMode(Exception e, string fullSts2Version, string buildFlavor, string phase)
    {
        try
        {
            string shortSummary = CrashRecoveryHelper.FormatSafeModeSummary(e);
            IsSafeMode = true;
            BootErrorSummary = shortSummary;

            CrashSessionTracker.RecordBootError(DataDir, Version, fullSts2Version, buildFlavor, phase, e);
            Log.Error($"[SafeMode] Boot failed in {phase} — rolling back Harmony patches so vanilla STS2 stays playable: {e}");
            try { BotSreTelemetry.RecordError($"boot_{phase.ToLowerInvariant()}", e.GetType().Name, e.Message); } catch { }
            try { BugReportFlightRecorder.RecordException($"boot_{phase.ToLowerInvariant()}", e); } catch { }

            try
            {
                _harmony?.UnpatchAll("com.botthespire.ai_teammates");
            }
            catch (Exception unpatchEx)
            {
                Log.Warn($"[SafeMode] UnpatchAll cleanup warning: {unpatchEx.Message}");
            }
            _harmony = null;

            HookProcessExitOnce();
            CrashSessionTracker.ScheduleSafeModeBanner(Version, fullSts2Version, shortSummary);
        }
        catch { }
    }

    public static void Init()
    {
        string buildFlavor = GetBuildFlavorString();
        string fullSts2Version = GetFullSts2VersionString();
        try
        {
            ModDir = Path.GetDirectoryName(typeof(Entry).Assembly.Location) ?? "";
            string? envDataDir = System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_DATA_DIR");
            DataDir = !string.IsNullOrWhiteSpace(envDataDir)
                ? Path.GetFullPath(envDataDir.Trim())
                : Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                    "BotTheSpire");

            // CRITICAL ORDERING: check/freeze any prior dirty-shutdown snapshot BEFORE Log.Open overwrites .prev.log!
            CrashSessionTracker.OnBootBeforeLogs(DataDir, Version, fullSts2Version, buildFlavor);
            HookProcessExitOnce();

            Log.Open(DataDir);
            BotSreTelemetry.Open(DataDir);
            BanterFlightRecorder.Open(DataDir);
            CrashSessionTracker.LogBootRecoveryStatusIfNeeded();
            CrashSessionTracker.InstallExceptionHooks(DataDir, Version, fullSts2Version, buildFlavor);
            Log.Info($"[BanterRecorder] Flight recorder JSONL active: {BanterFlightRecorder.ActiveFilePath} (Press F10 mid-run to flag cringe/repetitive bot lines)");

            ConfigPath = Path.Combine(DataDir, "BotTheSpire.config.json");
            Config = Config.Load(ConfigPath);

            string sts2Version =
#if STS2_V0115
                "v0.115";
#elif STS2_V0111
                "v0.111";
#else
                "v0.114";
#endif
            BotSreTelemetry.RecordSessionStart(
                buildFlavor,
                sts2Version,
                Version,
                Config.LowSpecMode,
                Config.TutorWhatIfMode,
                Config.EffectiveBotInsanityLevel);

            ReloadVoice();
            _ = Task.Run(() =>
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    SketchClassifier? clf = SketchClassifier.TryGetShared();
                    sw.Stop();
                    if (clf != null)
                    {
                        BotSreTelemetry.RecordModelLoad("sketch_cnn", "ok", sw.Elapsed.TotalMilliseconds, $"embedded classes={clf.Classes.Count}");
                        // Background JIT warmup pass so first live map doodle runs at Tier-1 speed (~5-7 ms, < 15 ms SLO)
                        try
                        {
                            var warmupStroke = new System.Collections.Generic.IReadOnlyList<(float X, float Y)>[]
                            {
                                new (float X, float Y)[] { (0f, 0f), (20f, 20f), (40f, 0f) }
                            };
                            _ = clf.Classify(warmupStroke);
                        }
                        catch { }
                    }
                    else
                    {
                        BotSreTelemetry.RecordModelLoad("sketch_cnn", "missing", sw.Elapsed.TotalMilliseconds, "no_embedded_btsk_resource");
                    }
                }
                catch (Exception ex)
                {
                    BotSreTelemetry.RecordModelLoad("sketch_cnn", "corrupt", 0.0, $"{ex.GetType().Name}: {ex.Message}");
                }

                // Background JIT warmup for ObsEncoder / SeatFrameEncoder / TutorWhatIfController hot paths
                // so first Floor 1/2 room tick stays well under the 25 ms main-thread max budget!
                try
                {
                    PreJitType(typeof(SpireHost.Obs.Encoding.ObsEncoder));
                    PreJitType(typeof(BotTheSpire.Brain.SeatFrameEncoder));
                    PreJitType(typeof(BotTheSpire.Tutor.TutorWhatIfController));
                }
                catch { }
            });
            string? envSmoke = System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_SMOKETEST");
            _autoContinueMode = Config.AutoContinueOnMenu;
            _autoNativeHostMode = Config.AutoTestNativeHost;
            _autoNativeResumeMode = Config.AutoTestNativeResume;
            _smokeTestMode = Config.AutoLaunchOnMenu || _autoContinueMode || _autoNativeHostMode || _autoNativeResumeMode || string.Equals(envSmoke, "1", StringComparison.OrdinalIgnoreCase);
            Log.Info($"BotTheSpire {VersionInfo.LogToken} init: modDir={ModDir}, dataDir={DataDir}, party={Config.PartySize}P, smoketest={_smokeTestMode}, continue={_autoContinueMode}");

            _harmony = new Harmony("com.botthespire.ai_teammates");
            RemoteSeatPatches.Install(_harmony);
            HybridHostBridge.Install(_harmony);
            BubbleSyncProtocol.Install(_harmony);
            MapDoodleCoordinator.Install(_harmony);
            TutorWhatIfController.Install(_harmony);
            SpireDojoRun.Install(_harmony);

            _ = AttachWhenReadyAsync();
        }
        catch (Exception e)
        {
            EnterSafeMode(e, fullSts2Version, buildFlavor, phase: "Init");
        }
    }

    private static async Task AttachWhenReadyAsync()
    {
        try
        {
            while (NGame.Instance == null)
            {
                await Task.Delay(100);
            }
            if (NGame.Instance.GameStartupComplete != null)
            {
                await NGame.Instance.GameStartupComplete;
            }
            Callable.From(AttachUiOnMainThread).CallDeferred();
        }
        catch (Exception e)
        {
            EnterSafeMode(e, GetFullSts2VersionString(), GetBuildFlavorString(), phase: "AttachWhenReadyAsync");
        }
    }

    private static void AttachUiOnMainThread()
    {
        if (IsSafeMode)
        {
            CrashSessionTracker.ScheduleSafeModeBanner(Version, GetFullSts2VersionString(), BootErrorSummary);
            return;
        }
        try
        {
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            if (tree == null || tree.Root == null)
            {
                Log.Warn("SceneTree not available when attaching BotTheSpire UI.");
                return;
            }
            CrashSessionTracker.HookRootTreeExiting(tree.Root);
            Coordinator = new AiSeatCoordinator(Config);
            SpeechBubbles = new AiSpeechBubbleOverlay(tree.Root, Config, () => Coordinator?.SkipHumanYield());
            Coordinator.Bubbles = SpeechBubbles;
            SuperlativesOverlay = new SquadSuperlativesOverlay(tree.Root, Config);
            Coordinator.SuperlativesOverlay = SuperlativesOverlay;
            MapColorLegend = new MapColorLegendOverlay(tree.Root, Config);
            AutopilotProbOverlay = new AutopilotProbOverlay(tree.Root);
            BotTheSpire.Telemetry.ShinigamiTelemetryHub.DiagnosticLog = Log.Info;
            BotTheSpire.Telemetry.ShinigamiShadowTap.Configure(ModDir);
            Shinigami = new ShinigamiOverlay(tree.Root, Config);
            Coordinator.AutopilotProbOverlay = AutopilotProbOverlay;
            Overlay = new AiLobbyOverlay(tree.Root, Config, ConfigPath, Coordinator);
            BotHub = new BotHubOverlay(tree.Root, Config, ConfigPath, Coordinator);
            OptionsOverlay = new ModOptionsOverlay(tree.Root, Config, ConfigPath, Coordinator);
            Comms = new AiCommsOverlay(tree.Root, Config, ConfigPath, Coordinator);
            TutorOverlay = new TutorWhatIfOverlay(tree.Root, Config);
            TutorController = new TutorWhatIfController(Config, Coordinator, TutorOverlay);
            TutorWhisper = new TutorWhisperOverlay(tree.Root, Config, TutorController);
            TutorGolfOverlay = new TutorGolfOverlay(tree.Root, Config);
            TutorMapPathOverlay = new TutorMapPathOverlay(tree.Root, Config);
            TutorSurfacesModal = new TutorSurfacesModal(tree.Root, Config, ConfigPath);
            AiAbandonConfirmModal = new AiSquadAbandonConfirmModal(tree.Root);
            BugReportModal = new BugReportModal(tree.Root);
            FilmRoomTracker.Instance.AttachToastUi(tree.Root);
            NativeLobbyBotPanel.Attach(tree.Root, Config, ConfigPath);
            Coordinator.OnActivity = (seat, ch, text) =>
            {
                Overlay?.PushActivityToast(seat, ch, text);
#if !WORKSHOP_BUILD
                DevApiServer.NotifyBotActed(seat, ch, text);
#endif
            };

            BubbleSyncProtocol.OnRemoteBubble = (seat, ch, text, isHold, durSec, isRoast) =>
                SpeechBubbles?.ShowRemoteBubble(seat, ch, text, isHold, durSec, isRoast);
            BubbleSyncProtocol.OnRemoteClearHold = () =>
                SpeechBubbles?.ClearHoldRequests();
            BubbleSyncProtocol.OnRemoteToast = (seat, ch, text) =>
                Overlay?.PushActivityToast(seat, ch, text);
            BubbleSyncProtocol.OnRemoteSkipYieldRequested = () =>
                Coordinator?.SkipHumanYield();
            BubbleSyncProtocol.OnRemoteDirective = (cmd, fromSeat) =>
                Coordinator?.ApplyRemoteDirective(cmd, fromSeat);
            BubbleSyncProtocol.OnRemoteDirectiveState = (stance, potions, focusName, hold, mendSeat) =>
                Overlay?.ApplyRemoteDirectiveState(stance, potions, focusName, hold, mendSeat);
            BubbleSyncProtocol.OnModPeerConnected = peerId =>
                Coordinator?.SendDirectiveSnapshotToPeer(peerId);
            BubbleSyncProtocol.OnRemoteBanterReply += (senderPeerId, kind) =>
                Coordinator?.HandleHumanBanterReply(senderPeerId, kind);
            BubbleSyncProtocol.OnRemoteSuperlatives = summary =>
                SuperlativesOverlay?.Show(summary);
            _attachedMs = Time.GetTicksMsec();
            _lastPerfLogMs = _attachedMs;
            _lastFrameTicks = Stopwatch.GetTimestamp();
#if !WORKSHOP_BUILD
            DebugShot = new DebugScreenshotOverlay(tree.Root, Config);
            DevApiServer.StartIfEnabled();
#endif
            tree.ProcessFrame += OnProcessFrame;
            Log.Info("BotTheSpire UI & AI Seat Coordinator attached cleanly. Press F5 to open BotTheSpire Options!");
        }
        catch (Exception e)
        {
            EnterSafeMode(e, GetFullSts2VersionString(), GetBuildFlavorString(), phase: "AttachUiOnMainThread");
        }
    }

    private static void OnProcessFrame()
    {
        if (IsSafeMode)
        {
            return;
        }
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            // Zero-click auto-launch for J0 autonomous smoke-test harness
            if (_smokeTestMode && !_autoLaunchedOnce)
            {
                ulong nowMs = Time.GetTicksMsec();
                if (nowMs - _attachedMs >= 2000)
                {
                    RunManager? rm = RunManager.Instance;
                    var mm = NGame.Instance?.MainMenu;
                    if (rm != null && !rm.IsInProgress && mm != null && GodotObject.IsInstanceValid(mm) && mm.IsVisibleInTree())
                    {
                        _autoLaunchedOnce = true;
                        if (_autoNativeResumeMode)
                        {
                            Log.Info("[SmokeTest] Main Menu ready — auto-resuming NATIVE NetHostGameService LoadRunLobby!");
                            _ = LaunchNativeResumeSmokeTestAsync();
                        }
                        else if (_autoNativeHostMode)
                        {
                            Log.Info("[SmokeTest] Main Menu ready — auto-launching NATIVE NetHostGameService StartRunLobby + 3 AI Bots!");
                            _ = LaunchNativeHostSmokeTestAsync();
                        }
                        else if (_autoContinueMode)
                        {
                            Log.Info("[SmokeTest] Main Menu ready — auto-continuing saved 4P AI Co-op run!");
                            _ = AiPartyRun.ContinueSavedRunAsync();
                        }
                        else
                        {
                            Log.Info("[SmokeTest] Main Menu ready — auto-launching 4P AI Co-op run!");
                            _ = AiPartyRun.LaunchNewRunAsync(Config);
                        }
                    }
                }
            }

            long tLife0 = Stopwatch.GetTimestamp();
            TrackLifecycleTransitions();
            BugReportExporter.TickWatchdog();
            PollFilmRoomClipHotkey();
            PollFlagCringeHotkey();
            TutorSurfaceRegistry.PollTutorToggleHotkey();
#if !WORKSHOP_BUILD
            DebugShot?.Tick(); // F8 dev-only debug screenshot + annotator
#endif
            FilmRoomTracker.Instance.TickToast();
            long tUi0 = Stopwatch.GetTimestamp();
            OverlayHostStack.EnsureBeforeTransition();
            Overlay?.Tick();
            BotHub?.Tick();
            BugReportModal?.Tick();
            AiAbandonConfirmModal?.Tick();
            TutorSurfacesModal?.Tick();
            OptionsOverlay?.Tick();
            NativeSettingsTabMount.Tick();
            Comms?.Tick();
            NativeLobbyBotPanel.Instance?.Tick();
            SpeechBubbles?.Tick();
            SuperlativesOverlay?.Tick();
            MapColorLegend?.Tick();
            AutopilotProbOverlay?.Tick();
            Shinigami?.Tick();
            TutorOverlay?.Tick();
            long tTutor0 = Stopwatch.GetTimestamp();
            TutorController?.Tick();
            TutorMapPathOverlay?.Tick();
            TutorWhisper?.Tick();
            TutorGolfOverlay?.Tick();
#if !WORKSHOP_BUILD
            AutopilotProbOverlay?.RecordFlickerFrameForDevApi();
#endif
            long tCoord0 = Stopwatch.GetTimestamp();
            Coordinator?.Tick();
            long tMap0 = Stopwatch.GetTimestamp();
            MapDoodleCoordinator.Tick();
            long t1 = Stopwatch.GetTimestamp();

            double frameMs = _lastFrameTicks > 0 ? (t0 - _lastFrameTicks) * TicksToMs : 16.6;
            double tickMs = (t1 - t0) * TicksToMs;
            _lastFrameTicks = t0;
#if !WORKSHOP_BUILD
            _lastFrameMs = frameMs;
#endif
            if (tickMs > 15.0)
            {
                string spikeDetail = string.Format(
                    CultureInfo.InvariantCulture,
                    "tick={0:F2}ms ui={1:F2}ms tutor={2:F2}ms coord={3:F2}ms map={4:F2}ms life={5:F2}ms",
                    tickMs,
                    (tTutor0 - tUi0) * TicksToMs,
                    (tCoord0 - tTutor0) * TicksToMs,
                    (tMap0 - tCoord0) * TicksToMs,
                    (t1 - tMap0) * TicksToMs,
                    (tUi0 - tLife0) * TicksToMs);
                Log.Info($"[PerfSpike] {spikeDetail}");
                BugReportFlightRecorder.RecordPerfSpike(
                    tickMs,
                    act: _trackedLifecycleRun != null ? _trackedLifecycleRun.CurrentActIndex + 1 : 0,
                    floor: _trackedLifecycleRun?.TotalFloor ?? 0,
                    room: _trackedLifecycleRun?.CurrentRoom?.GetType().Name,
                    detail: spikeDetail,
                    uptimeMs: (long)Time.GetTicksMsec());
            }
            RecordPerfSample(frameMs, tickMs);
        }
        catch (Exception e)
        {
            string site = e.TargetSite != null ? $"{e.TargetSite.DeclaringType?.Name}.{e.TargetSite.Name}" : "unknown";
            string[] frames = (e.StackTrace ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            string modFrame = frames.FirstOrDefault(f => f.Contains("BotTheSpire.", StringComparison.Ordinal))?.Trim()
                ?? frames.FirstOrDefault()?.Trim() ?? "";
            Log.Error($"Frame tick error ({site}): {e.Message} | {modFrame}");
            BotSreTelemetry.RecordError("frame_tick", e.GetType().Name, $"{site}: {e.Message}");
            BugReportFlightRecorder.RecordException(
                "frame_tick",
                e,
                act: _trackedLifecycleRun != null ? _trackedLifecycleRun.CurrentActIndex + 1 : 0,
                floor: _trackedLifecycleRun?.TotalFloor ?? 0,
                room: _trackedLifecycleRun?.CurrentRoom?.GetType().Name,
                uptimeMs: (long)Time.GetTicksMsec());
        }
#if !WORKSHOP_BUILD
        try
        {
            // Dev Remote API runs AFTER production bot_tick timing so HTTP dispatch never pollutes perf telemetry.
            DevApiServer.DrainMainThreadQueue();
        }
        catch (Exception e)
        {
            string site = e.TargetSite != null ? $"{e.TargetSite.DeclaringType?.Name}.{e.TargetSite.Name}" : "unknown";
            Log.Error($"DevApi tick error ({site}): {e.Message}");
            BotSreTelemetry.RecordError("dev_api_tick", e.GetType().Name, $"{site}: {e.Message}");
            BugReportFlightRecorder.RecordException("dev_api_tick", e, uptimeMs: (long)Time.GetTicksMsec());
        }
#endif
    }

    private static void TrackLifecycleTransitions()
    {
        RunManager? rm = RunManager.Instance;
        RunState? activeRun = (rm != null && rm.IsInProgress) ? rm.State : null;
        NGameOverScreen? gameOverScreen = NOverlayStack.Instance?.Peek() as NGameOverScreen;
        bool hasGameOverOverlay = gameOverScreen != null && GodotObject.IsInstanceValid(gameOverScreen);
#if STS2_V0111
        bool runHasEnded = activeRun != null && (activeRun.IsGameOver || hasGameOverOverlay || (rm != null && rm.IsGameOver));
#else
        bool runHasEnded = activeRun != null && (activeRun.IsGameOver || hasGameOverOverlay || (rm != null && (rm.HasRunEnded || rm.IsGameOver)));
#endif
        bool inRun = activeRun != null && !runHasEnded;

        if (inRun && activeRun != null)
        {
            _wasOnMainMenu = false;
            CrashSessionTracker.SyncRecoveryBannerOnMainMenu(null, onMainMenuNoSubmenu: false);
            SyncChecksumTrackerSubscription(rm, inRun: true);
            if (!ReferenceEquals(activeRun, _trackedLifecycleRun))
            {
                if (_trackedLifecycleRun != null && !_trackedRunEndedNormally)
                {
                    EmitLifecycle("abandon", null, _lastTrackedPartySize, _lastTrackedClasses);
                }
                _trackedLifecycleRun = activeRun;
                _trackedRunEndedNormally = false;
                _lastTrackedPartySize = activeRun.Players.Count;
                _lastTrackedClasses = ExtractRunClasses(activeRun);
                bool isResume = _nextRunIsResume || activeRun.TotalFloor > 1;
                _nextRunIsResume = false;
                SuperlativesOverlay?.ResetForNewRun();
                FilmRoomTracker.Instance.ResetForNewRun(activeRun, AiPartyRun.Current);
                bool isSoloRun = AiPartyRun.Current == null && activeRun.Players.Count <= 1;
                TutorWhatIfController.OnRunStarted(activeRun, isSoloRun);
                EmitLifecycle(isResume ? "resume" : "run_start", activeRun);
            }
            string roomName = activeRun.CurrentRoom?.GetType().Name ?? "Run";
            CrashSessionTracker.UpdateBreadcrumb(activeRun.CurrentActIndex + 1, activeRun.TotalFloor, roomName);
            SpireDojoRun.TickAutoSave(activeRun);
            return;
        }

        SyncChecksumTrackerSubscription(rm, inRun: false);

        if (activeRun != null && runHasEnded && ReferenceEquals(activeRun, _trackedLifecycleRun) && !_trackedRunEndedNormally)
        {
            bool won = gameOverScreen?._history != null
                ? gameOverScreen._history.Win
                : activeRun.Players.Any(p => p.Creature.IsAlive);
            NotifyRunEnded(activeRun, won);
        }

        var mm = NGame.Instance?.MainMenu;
        bool onMainMenu = (rm == null || !rm.IsInProgress)
            && mm != null && GodotObject.IsInstanceValid(mm) && mm.IsVisibleInTree();
        bool submenuOpen = onMainMenu && mm!.SubmenuStack?.Peek() != null;
        if (onMainMenu && !submenuOpen)
        {
            NativeLobbyBotPanel.ClearEntryMode();
            TutorWhatIfController.OnReturnedToMainMenu();
            Node? treeRoot = (Engine.GetMainLoop() as SceneTree)?.Root;
            CrashSessionTracker.SyncRecoveryBannerOnMainMenu(treeRoot, onMainMenuNoSubmenu: true);
            CrashSessionTracker.UpdateBreadcrumb(0, 0, "MainMenu");
            try
            {
                if (!SpireDojoRun.HasSavedDojoRun() && (SaveManager.Instance == null || !SaveManager.Instance.HasRunSave))
                {
                    TutorWhatIfController.DeletePersistedDojoSeed();
                }
            }
            catch { }
        }
        else
        {
            CrashSessionTracker.SyncRecoveryBannerOnMainMenu(null, onMainMenuNoSubmenu: false);
            if (onMainMenu && submenuOpen)
            {
                string subName = mm!.SubmenuStack?.Peek()?.GetType().Name ?? "Submenu";
                CrashSessionTracker.UpdateBreadcrumb(0, 0, subName);
            }
        }
        if (onMainMenu && !_wasOnMainMenu)
        {
            if (_trackedLifecycleRun != null && !_trackedRunEndedNormally)
            {
                EmitLifecycle("abandon", null, _lastTrackedPartySize, _lastTrackedClasses);
            }
            _trackedLifecycleRun = null;
            _trackedRunEndedNormally = false;
            _wasOnMainMenu = true;
            EmitLifecycle("main_menu", null);
        }
    }

    /// <summary>
    /// Opens the 🎬 Film Room &amp; Fumble Cards gallery immediately from anywhere (Main Menu,
    /// BotHub button, or mid-run via <c>Shift+F9</c>). Uses live run telemetry if a run has
    /// captured moments/decisions, else the last completed run summary, else a rich Co-op Victory
    /// demo payload so all 5 Fumble Cards (A–E) can be previewed and exported in 2 seconds flat.
    /// </summary>
    public static void OpenFilmRoomQuickPreview(bool toggleIfShowing = false)
    {
        if (SuperlativesOverlay == null) return;
        if (toggleIfShowing && SuperlativesOverlay.IsShowing)
        {
            SuperlativesOverlay.Hide();
            return;
        }

        BotHub?.Close();
        OptionsOverlay?.Close();

        FumbleCardPayload payload;
        RunManager? rm = RunManager.Instance;
        RunState? activeRun = (rm != null && rm.IsInProgress) ? rm.State : null;
        if (activeRun != null && !activeRun.IsGameOver)
        {
            FilmRoomRunSummary live = FilmRoomTracker.Instance.BuildSummary(isVictory: false);
            payload = (live.TopMoments.Count > 0 || live.TotalEvaluatedDecisions > 0)
                ? FilmRoomBridge.ToCardPayload(live)
                : FumbleCardPayload.CreateDemoPayload(isSolo: false, isVictory: true);
        }
        else if (FilmRoomTracker.Instance.LastCompletedSummary is { } lastSummary)
        {
            payload = FilmRoomBridge.ToCardPayload(lastSummary);
        }
        else
        {
            payload = FumbleCardPayload.CreateDemoPayload(isSolo: false, isVictory: true);
        }

        SuperlativesOverlay.ShowFilmRoom(payload, isManualPreview: true);
    }

    private static void PollFilmRoomClipHotkey()
    {
        bool f9Down = Input.IsPhysicalKeyPressed(Key.F9);
        bool f9Edge = f9Down && !_clipKeyWasDown;
        _clipKeyWasDown = f9Down;
        if (!f9Edge || _smokeTestMode) return;

        if (Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Meta) || Input.IsKeyPressed(Key.Alt))
            return;
        if (Comms?.IsChatActive == true) return;
        try
        {
            if (Engine.GetMainLoop() is SceneTree tree)
            {
                Control? focused = tree.Root?.GetViewport()?.GuiGetFocusOwner();
                if (focused is LineEdit or TextEdit) return;
            }
        }
        catch { }

        if (Input.IsKeyPressed(Key.Shift))
        {
            OpenFilmRoomQuickPreview(toggleIfShowing: true);
            return;
        }

        RunManager? rm = RunManager.Instance;
        RunState? activeRun = (rm != null && rm.IsInProgress) ? rm.State : null;
        if (activeRun == null || activeRun.IsGameOver) return;

        FilmRoomTracker.Instance.TriggerManualClip();
    }

    private static void PollFlagCringeHotkey()
    {
        bool f10Down = Input.IsPhysicalKeyPressed(Key.F10);
        bool f10Edge = f10Down && !_flagCringeKeyWasDown;
        _flagCringeKeyWasDown = f10Down;
        if (!f10Edge) return;

        bool modifierHeld = Input.IsKeyPressed(Key.Ctrl)
            || Input.IsKeyPressed(Key.Meta)
            || Input.IsKeyPressed(Key.Alt)
            || Input.IsKeyPressed(Key.Shift);
        bool anyTextFocus = false;
        try
        {
            if (Engine.GetMainLoop() is SceneTree tree)
            {
                Control? focused = tree.Root?.GetViewport()?.GuiGetFocusOwner();
                anyTextFocus = AiCommsInputGate.IsTextInputControlTypeName(focused?.GetType().Name);
            }
        }
        catch { }

        RunManager? rm = RunManager.Instance;
        RunState? activeRun = (rm != null && rm.IsInProgress) ? rm.State : null;
        bool inActiveRun = activeRun != null && !activeRun.IsGameOver;

        if (!AiCommsInputGate.CanTriggerFlagCringeHotkey(
            inActiveRun: inActiveRun,
            isSmokeTest: _smokeTestMode,
            chatVisible: Comms?.IsChatActive == true,
            anyTextInputFocused: anyTextFocus,
            modifierHeld: modifierHeld))
        {
            return;
        }

        BanterFlightContext ctx = BanterFlightContextBuilder.CaptureLive(
            seat: -1,
            party: AiPartyRun.Current,
            run: activeRun);
        FlagCringeResult res = BanterFlightRecorder.RecordFlagCringe(in ctx);
        string toast = BanterFlightRecorder.FormatFlagToastMessage(in res);
        FilmRoomTracker.Instance.ShowSubtleToast(toast, durationMs: 2_200UL);

        if (res.HasTarget)
        {
            Log.Info($"[BanterRecorder] F10 flagged {res.Target.UtteranceId} ({res.Target.Speaker}/{res.Target.Personality}, src={res.Target.Source}, trig={res.Target.Trigger}, {res.SecondsAgo:0.0}s ago): \"{res.Target.FinalText}\"");
        }
        else
        {
            Log.Info("[BanterRecorder] F10 pressed with no recent bot utterance yet.");
        }
    }

    private static void SyncChecksumTrackerSubscription(RunManager? rm, bool inRun)
    {
        ChecksumTracker? current = inRun ? rm?.ChecksumTracker : null;
        if (ReferenceEquals(current, _subscribedChecksumTracker)) return;
        if (_subscribedChecksumTracker != null)
        {
            try { _subscribedChecksumTracker.StateDiverged -= OnChecksumStateDiverged; } catch { }
            _subscribedChecksumTracker = null;
        }
        if (current != null)
        {
            current.StateDiverged += OnChecksumStateDiverged;
            _subscribedChecksumTracker = current;
        }
    }

    private static void OnChecksumStateDiverged(ulong divergedFrom, NetFullCombatState state)
    {
        long count = System.Threading.Interlocked.Increment(ref _desyncCount);
        RunState? run = _trackedLifecycleRun;
        int act = run != null ? run.CurrentActIndex + 1 : 0;
        int floor = run?.TotalFloor ?? 0;
        string room = run?.CurrentRoom?.GetType().Name ?? "None";
        int players = state?.Players?.Count ?? -1;
        int creatures = state?.Creatures?.Count ?? -1;
        string lastAction = state?.lastExecutedActionId?.ToString() ?? "null";
        string lastHook = state?.lastExecutedHookId?.ToString() ?? "null";
        Log.Error($"[MP-DESYNC] StateDiverged (#{count}) divergedFrom={divergedFrom} act={act} floor={floor} room={room} players={players} creatures={creatures} lastActionId={lastAction} lastHookId={lastHook}");
    }

    private static void RecordPerfSample(double frameMs, double tickMs)
    {
        AiPartyRun? party = AiPartyRun.Current;
        RunManager? rm = RunManager.Instance;
        RunState? run = party?.Run ?? (rm != null && rm.IsInProgress ? rm.State : null);
        if (run == null || run.IsGameOver)
        {
            _perfCount = 0;
            return;
        }
        if (_perfCount < PerfCap)
        {
            _frameMsBuf[_perfCount] = frameMs;
            _tickMsBuf[_perfCount] = tickMs;
            _perfCount++;
        }
        ulong nowMs = Time.GetTicksMsec();
        if (nowMs - _lastPerfLogMs < 5000 || _perfCount < 5)
        {
            return;
        }
        double elapsedSec = Math.Max(0.1, (nowMs - _lastPerfLogMs) / 1000.0);
        _lastPerfLogMs = nowMs;

        int n = _perfCount;
        _perfCount = 0;
        double sumFrame = 0;
        for (int i = 0; i < n; i++) sumFrame += _frameMsBuf[i];
        double fps = sumFrame > 0.1 ? (n * 1000.0 / sumFrame) : (n / elapsedSec);

        Array.Copy(_frameMsBuf, _sortScratch, n);
        Array.Sort(_sortScratch, 0, n);
        double p95Frame = _sortScratch[Math.Min(n - 1, (int)(n * 0.95))];
        double maxFrame = _sortScratch[n - 1];

        Array.Copy(_tickMsBuf, _sortScratch, n);
        Array.Sort(_sortScratch, 0, n);
        double p95Tick = _sortScratch[Math.Min(n - 1, (int)(n * 0.95))];
        double maxTick = _sortScratch[n - 1];
#if !WORKSHOP_BUILD
        _lastFps = fps;
        _lastP95FrameMs = p95Frame;
        _lastMaxFrameMs = maxFrame;
        _lastBotTickP95Ms = p95Tick;
        _lastBotTickMaxMs = maxTick;
#endif

        string mode = party == null
            ? "solo_1p"
            : (party.IsHybridMultiplayer ? "hybrid" : "coop_4p");
        string room = run.CurrentRoom?.GetType().Name ?? "None";
        double gcMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        int canvasNodes = CountBotCanvasNodes();
        StringBuilder hp = new StringBuilder(48);
        for (int s = 0; s < run.Players.Count; s++)
        {
            if (s > 0) hp.Append(',');
            var cr = run.Players[s].Creature;
            hp.Append(cr.CurrentHp).Append('/').Append(cr.MaxHp);
        }
        Log.Info(string.Format(
            CultureInfo.InvariantCulture,
            "[Perf] mode={0} floor={1} act={2} room={3} fps={4:F1} p95_frame_ms={5:F1} max_frame_ms={6:F1} bot_tick_p95_ms={7:F2} bot_tick_max_ms={8:F2} gc_mb={9:F1} canvas_nodes={10} party_hp={11}",
            mode, run.TotalFloor, run.CurrentActIndex + 1, room, fps, p95Frame, maxFrame, p95Tick, maxTick, gcMb, canvasNodes, hp));
        BotSreTelemetry.RecordPerfSample(
            mode,
            run.Players.Count,
            run.CurrentActIndex + 1,
            run.TotalFloor,
            room,
            fps,
            p95Frame,
            p95Tick,
            maxTick,
            gcMb,
            canvasNodes);
    }

    private static async Task LaunchNativeHostSmokeTestAsync()
    {
        try
        {
            var mm = NGame.Instance?.MainMenu;
            if (mm == null) return;
            var stack = mm.SubmenuStack;
            NetHostGameService host = new NetHostGameService(PeerVersionInfo.LocalDefault());
            NetErrorInfo? err = host.StartENetHost(33771, 4);
            if (err.HasValue)
            {
                Log.Error($"[NativeHostTest] StartENetHost failed: {err.Value.GetReason()}");
                return;
            }
            NativeLobbyBotPanel.SetEntryMode(LobbyEntryMode.HostFriendsWithBots);
            NCharacterSelectScreen screen = stack.GetSubmenuType<NCharacterSelectScreen>();
            screen.InitializeMultiplayerAsHost(host, 4);
            stack.Push(screen);

            await Task.Delay(600);
            Callable.From(() =>
            {
                try
                {
                    var lobby = screen._lobby;
                    if (lobby == null)
                    {
                        Log.Error("[NativeHostTest] NCharacterSelectScreen._lobby was null!");
                        return;
                    }
                    string[] desired = { "SILENT", "DEFECT", "NECROBINDER" };
                    foreach (string chName in desired)
                    {
                        ulong? bid = HybridHostBridge.AllocateNextBotPeerId(lobby);
                        CharacterModel? ch = ModelDb.AllCharacters.FirstOrDefault(c => c.Id.Entry.Equals(chName, StringComparison.OrdinalIgnoreCase))
                            ?? ModelDb.AllCharacters.First();
                        if (bid.HasValue)
                        {
                            bool ok = HybridHostBridge.AddBotToStartLobby(lobby, host, bid.Value, ch);
                            Log.Info($"[NativeHostTest] AddBot({bid.Value}, {ch.Id.Entry}) -> {ok}");
                        }
                    }
                    // Verify character cycling in native StartRunLobby
                    CharacterModel? alt = ModelDb.AllCharacters.FirstOrDefault(c => c.Id.Entry.Equals("IRONCLAD", StringComparison.OrdinalIgnoreCase));
                    CharacterModel? back = ModelDb.AllCharacters.FirstOrDefault(c => c.Id.Entry.Equals("SILENT", StringComparison.OrdinalIgnoreCase));
                    if (alt != null && back != null)
                    {
                        HybridHostBridge.ChangeBotCharacterInStartLobby(lobby, host, 9001UL, alt);
                        HybridHostBridge.ChangeBotCharacterInStartLobby(lobby, host, 9001UL, back);
                    }
                    NativeLobbyBotPanel.Instance?.RefreshNow();
                    Log.Info($"[NativeHostTest] Lobby ready with {lobby.Players.Count} players — marking Host ready to start run!");
                    lobby.SetReady(true);
                }
                catch (Exception ex)
                {
                    Log.Error($"[NativeHostTest] Lobby setup failed: {ex}");
                }
            }).CallDeferred();
        }
        catch (Exception e)
        {
            Log.Error($"[NativeHostTest] LaunchNativeHostSmokeTestAsync failed: {e}");
        }
    }

    private static async Task LaunchNativeResumeSmokeTestAsync()
    {
        try
        {
            var mm = NGame.Instance?.MainMenu;
            if (mm == null) return;
            var saveRes = SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(1UL);
            if (!saveRes.Success || saveRes.SaveData == null)
            {
                Log.Error($"[NativeResumeTest] Could not load native multiplayer save: {saveRes.ErrorMessage}");
                return;
            }
            NetHostGameService host = new NetHostGameService(PeerVersionInfo.LocalDefault());
            NetErrorInfo? err = host.StartENetHost(33771, 4);
            if (err.HasValue)
            {
                Log.Error($"[NativeResumeTest] StartENetHost failed: {err.Value.GetReason()}");
                return;
            }
            var stack = mm.SubmenuStack;
            NMultiplayerLoadGameScreen screen = stack.GetSubmenuType<NMultiplayerLoadGameScreen>();
            screen.InitializeAsHost(host, saveRes.SaveData);
            stack.Push(screen);

            await Task.Delay(700);
            Callable.From(() =>
            {
                try
                {
                    var lobby = screen._runLobby;
                    if (lobby == null)
                    {
                        Log.Error("[NativeResumeTest] _runLobby was null!");
                        return;
                    }
                    Log.Info($"[NativeResumeTest] LoadRunLobby has {lobby.Players.Count}/{lobby.Run.Players.Count} players connected — marking Host ready!");
                    lobby.SetReady(true);
                }
                catch (Exception ex)
                {
                    Log.Error($"[NativeResumeTest] Ready failed: {ex}");
                }
            }).CallDeferred();
        }
        catch (Exception e)
        {
            Log.Error($"[NativeResumeTest] LaunchNativeResumeSmokeTestAsync failed: {e}");
        }
    }

    public static void ReloadVoice()
    {
        try
        {
            ISpireVoice? old = Voice;
            Voice = null;
            try { old?.Dispose(); } catch { }

            if (Config == null) return;
            var localGpt = new SpireGptVoice(
                modDir: ModDir,
                lowSpecMode: Config.LowSpecMode,
                threads: Math.Min(4, Config.EffectiveLocalThreads),
                logger: Log.Info);

#if !WORKSHOP_BUILD
            string customUrl = (Config.CustomVoiceUrl ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(customUrl))
            {
                Voice = new HttpLlmVoice(customUrl, Config.CustomVoiceModel, localFallback: localGpt, logger: Log.Info);
                Log.Info($"[SpireVoice] Initialized custom HTTP LLM voice: {Voice.StatusLabel}");
                return;
            }
#endif
            Voice = localGpt;
            Log.Info($"[SpireVoice] Initialized local voice: {Voice.StatusLabel}");
        }
        catch (Exception e)
        {
            Log.Warn($"[SpireVoice] ReloadVoice failed: {e.Message}");
        }
    }

    private static void Shutdown()
    {
#if !WORKSHOP_BUILD
        try { DevApiServer.Shutdown(); } catch { }
#endif
        try { Voice?.Dispose(); Voice = null; } catch { }
        try { MapColorLegend?.Dispose(); MapColorLegend = null; } catch { }
        try { TutorMapPathOverlay?.Dispose(); TutorMapPathOverlay = null; } catch { }
        try { SyncChecksumTrackerSubscription(null, inRun: false); } catch { }
        try { AiPartyRun.Current?.Detach(); } catch { }
        try { HybridHostBridge.ClearBotPeersOnShutdown(); } catch { }
        try { NativeSettingsTabMount.Shutdown(); } catch { }
        try { TutorWhisper?.Shutdown(); TutorWhisper = null; } catch { }
        try { TutorGolfOverlay?.Shutdown(); TutorGolfOverlay = null; } catch { }
        try { TutorController?.Shutdown(); } catch { }
        try { FilmRoomTracker.Instance.Shutdown(); } catch { }
        try { Coordinator?.Shutdown(); } catch { }
        try { _harmony?.UnpatchAll("com.botthespire.ai_teammates"); } catch { }
        CrashSessionTracker.OnCleanShutdown();
        BanterFlightRecorder.Close();
        BotSreTelemetry.Close();
        Log.Close();
    }
}
