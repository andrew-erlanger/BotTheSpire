using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Net;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;

namespace BotTheSpire.Telemetry;

/// <summary>Result returned from 1-click Workshop-safe bug report bundle export.</summary>
public readonly struct BugReportExportResult
{
    public bool Success { get; init; }
    public string PrimaryZipPath { get; init; }
    public string DesktopCopyPath { get; init; }
    public string ClipboardPath { get; init; }
    public long SizeBytes { get; init; }
    public int EntryCount { get; init; }
    public string ErrorMessage { get; init; }
}

/// <summary>
/// Godot/STS2 integration layer for the 100% Steam Workshop-safe SRE Flight Recorder,
/// Deadlock/End-Turn Freeze Watchdog, and 1-click <c>🐞 Export Bug Report</c> zip generator.
/// Zero <c>Process.Start</c>, zero sockets, zero P/Invoke, zero <c>unsafe</c>.
/// </summary>
public static partial class BugReportExporter
{
    private const ulong WatchdogPollIntervalMs = 1_000UL;

    private static ulong _lastPollMs;
    private static bool _initialized;

    // Dedicated high-visibility confirmation banner (layer order 124 — above ModOptionsOverlay at 115
    // and TutorWhatIfOverlay at 122 inside BotTheSpireOverlayRoot) so exported bug-report zip locations are unmissable.
    private static Control? _bannerLayer;
    private static PanelContainer? _bannerPanel;
    private static Label? _bannerHeaderLbl;
    private static Label? _bannerPathLbl;
    private static Label? _bannerHintLbl;
    private static Button? _bannerCopyBtn;
    private static Button? _bannerOpenFolderBtn;
    private static string _bannerClipboardPath = "";
    private static string _bannerFolderTargetPath = "";
    private static int _bannerGeneration;

    // Last observed transition metadata for automatic flight-recorder events (zero extra file edits needed!)
    private static int _lastAct = -1;
    private static int _lastFloor = -1;
    private static string _lastRoom = "";
    private static bool _lastInRun;
    private static string _lastOverlaySig = "";
    private static int _lastPendingChoiceCount = -1;
    private static bool _lastAfkActive;
    private static bool _lastExecRunning;
    private static string _lastLocalActionText = "";

    public static string Sts2VersionString =>
#if STS2_V0115
        "v0.115.0";
#elif STS2_V0111
        "v0.111.1";
#else
        "v0.114.0";
#endif

    public static string BuildFlavorString =>
#if WORKSHOP_BUILD
        "workshop";
#else
        "standard";
#endif

    public static bool IsWorkshopBuild =>
#if WORKSHOP_BUILD
        true;
#else
        false;
#endif

    public static string GetGitBuildTag()
    {
        try
        {
            var attr = typeof(BugReportExporter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (!string.IsNullOrWhiteSpace(attr?.InformationalVersion))
            {
                return attr.InformationalVersion;
            }
        }
        catch { }
        return Entry.Version;
    }

    /// <summary>
    /// Called once per frame from <see cref="Entry.OnProcessFrame"/>. Throttled to ~1 Hz for deep
    /// state probing so steady-state frame overhead is negligible.
    /// </summary>
    public static void TickWatchdog()
    {
        try
        {
            ulong nowMs = Time.GetTicksMsec();
            if (_initialized && nowMs >= _lastPollMs && (nowMs - _lastPollMs) < WatchdogPollIntervalMs)
            {
                return;
            }
            _initialized = true;
            _lastPollMs = nowMs;

            LiveSnapshot s = CaptureLiveSnapshot(nowMs);
            RecordObservedTransitions(in s);

            var probe = new DeadlockProbeState
            {
                NowMs = (long)nowMs,
                InActiveRun = s.InActiveRun,
                InCombat = s.InCombat,
                AllPlayersReadyOrEndTurnPressed = s.AllAlivePlayersReady,
                HasPendingPlayerChoice = s.HasPendingPlayerChoice,
                ActionExecutorRunning = s.ActionExecutorRunning,
                ActionQueueNonEmpty = s.ActionQueueNonEmpty,
                Act = s.Act,
                Floor = s.Floor,
                Room = s.Room,
                Round = s.Round,
                Phase = s.CombatSyncState,
                Screen = s.TopScreen,
                ProgressSignature = s.ProgressSignature,
                DiagnosticSnapshot = s.WatchdogDiagnosticText,
            };

            BugReportDeadlockAlert? alert = BugReportFlightRecorder.Watchdog.Observe(in probe, DateTime.UtcNow);
            if (alert.HasValue)
            {
                BugReportDeadlockAlert stored = BugReportFlightRecorder.Buffer.RecordDeadlockAlert(alert.Value, (long)nowMs);
                Log.Warn($"[SRE/DeadlockWatchdog] {stored.Reason} stalled={stored.StalledMs}ms A{stored.Act}F{stored.Floor} room={stored.Room} screen={stored.Screen} | {stored.DiagnosticSnapshot}");
            }
        }
        catch
        {
            // Watchdog must NEVER disrupt gameplay.
        }
    }

    /// <summary>
    /// Captures a live viewport PNG, redacts config, collects ring-buffer flight-recorder state,
    /// log/JSONL tails, and saved runs into <c>&lt;DataDir&gt;/bug_reports/bug_report_YYYYMMDD_HHMMSS.zip</c>.
    /// Copies to Desktop if writable, copies the resulting path to the Godot clipboard, and shows a toast.
    /// </summary>
    public static BugReportExportResult ExportBugReportBundle() =>
        ExportBugReportBundle(userMessage: null, reportKind: null, showToast: true, preCapturedScreenshot: null, copyToDesktop: true);

    /// <summary>
    /// Exports a redacted Workshop-safe bug-report zip bundle with an optional user note, origin tag
    /// (<c>manual</c>, <c>crash_recovery</c>, <c>safe_mode</c>), toast suppression (when displayed inside
    /// <see cref="BugReportModal"/>), optional pre-captured viewport PNG, and optional Desktop copy.
    /// </summary>
    public static BugReportExportResult ExportBugReportBundle(
        string? userMessage,
        string? reportKind = null,
        bool showToast = true,
        byte[]? preCapturedScreenshot = null,
        bool copyToDesktop = true)
    {
        string normalizedKind = BugReportUploadHelper.NormalizeReportKind(reportKind);
        if (Entry.IsSafeMode)
        {
            return ExportSafeModeBugReportBundle(userMessage, BugReportUploadHelper.ReportKindSafeMode, copyToDesktop: copyToDesktop);
        }
        try
        {
            DateTime nowLocal = DateTime.Now;
            string fileName = BugReportBundleBuilder.PlanZipFileName(nowLocal);
            string primaryPath = Path.Combine(Entry.DataDir, BugReportBundleBuilder.BugReportsDirName, fileName);

            ulong nowMs = 0;
            try { nowMs = Time.GetTicksMsec(); } catch { }

            byte[]? screenshotPng = (preCapturedScreenshot != null && preCapturedScreenshot.Length > 0)
                ? preCapturedScreenshot
                : CaptureViewportPng();
            string envJson = BuildEnvJson(nowMs, normalizedKind);
            string flightJson = BugReportFlightRecorder.Buffer.BuildJson(BugReportRedactor.ScrubText);

            string configRaw = "{}";
            try
            {
                if (!string.IsNullOrEmpty(Entry.ConfigPath) && File.Exists(Entry.ConfigPath))
                {
                    configRaw = File.ReadAllText(Entry.ConfigPath);
                }
            }
            catch { }

            string godotLogsDir = CrashSessionTracker.ResolveGodotLogsDirSafe();
            var inputs = new BugReportBundleInputs
            {
                EnvJson = envJson,
                FlightRecorderJson = flightJson,
                ConfigRawJson = configRaw,
                ScreenshotPng = screenshotPng,
                DataDir = Entry.DataDir,
                GodotLogsDir = godotLogsDir,
                SavedAiRunPath = AiPartyRun.SavedRunPath,
                SavedDojoRunPath = SpireDojoRun.SavedRunPath,
                UserMessage = userMessage,
                ReportKind = normalizedKind,
            };

            (int entryCount, long sizeBytes, List<string> entries) = BugReportBundleBuilder.WriteZipFile(primaryPath, inputs);

            string desktopDir = "";
            try { desktopDir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Desktop); } catch { }
            (string desktopCopyPath, string clipboardPath) = ResolveDesktopCopyPaths(
                primaryPath, copyToDesktop, desktopDir);
            bool copiedToClipboard = false;
            if (showToast)
            {
                try
                {
                    DisplayServer.ClipboardSet(clipboardPath);
                    copiedToClipboard = true;
                }
                catch (Exception cbEx)
                {
                    Log.Info($"[BugReport] Clipboard copy skipped: {cbEx.Message}");
                }
            }

            Log.Info($"[BugReport] Exported {entries.Count} entries ({sizeBytes} bytes, kind={normalizedKind}) -> {primaryPath}"
                + (string.IsNullOrEmpty(desktopCopyPath) ? "" : $" | desktop={desktopCopyPath}")
                + $" | entries=[{string.Join(", ", entries)}]");

            if (showToast)
            {
                ShowConfirmationBanner(
                    success: true,
                    copiedToClipboard: copiedToClipboard,
                    primaryZipPath: primaryPath,
                    desktopCopyPath: desktopCopyPath,
                    clipboardPath: clipboardPath,
                    errorMessage: "");
            }

            return new BugReportExportResult
            {
                Success = true,
                PrimaryZipPath = primaryPath,
                DesktopCopyPath = desktopCopyPath,
                ClipboardPath = clipboardPath,
                SizeBytes = sizeBytes,
                EntryCount = entryCount,
                ErrorMessage = "",
            };
        }
        catch (Exception ex)
        {
            Log.Error($"[BugReport] Export failed: {ex}");
            BugReportFlightRecorder.RecordException("bug_report_export", ex);
            if (showToast)
            {
                ShowConfirmationBanner(
                    success: false,
                    copiedToClipboard: false,
                    primaryZipPath: "",
                    desktopCopyPath: "",
                    clipboardPath: "",
                    errorMessage: ex.Message);
            }
            return new BugReportExportResult
            {
                Success = false,
                ErrorMessage = ex.Message,
            };
        }
    }

    /// <summary>
    /// Ultra-defensive bug-report export used when <see cref="Entry.IsSafeMode"/> is true.
    /// Deliberately avoids touching ANY <c>MegaCrit.*</c> type, <c>RunManager</c>, or <c>Sts2Theme</c>
    /// so players can still collect logs even if a game update broke mod initialization completely.
    /// </summary>
    public static BugReportExportResult ExportSafeModeBugReportBundle() =>
        ExportSafeModeBugReportBundle(userMessage: null, reportKind: BugReportUploadHelper.ReportKindSafeMode, copyToDesktop: true);

    public static BugReportExportResult ExportSafeModeBugReportBundle(
        string? userMessage,
        string? reportKind = null,
        bool copyToDesktop = true)
    {
        string normalizedKind = BugReportUploadHelper.NormalizeReportKind(reportKind ?? BugReportUploadHelper.ReportKindSafeMode);
        try
        {
            DateTime nowLocal = DateTime.Now;
            string fileName = BugReportBundleBuilder.PlanZipFileName(nowLocal);
            string primaryPath = Path.Combine(Entry.DataDir, BugReportBundleBuilder.BugReportsDirName, fileName);

            string envJson = BuildSafeModeEnvJson(normalizedKind);
            string flightJson = BugReportFlightRecorder.Buffer.BuildJson(BugReportRedactor.ScrubText);
            string configRaw = "{}";
            try
            {
                if (!string.IsNullOrEmpty(Entry.ConfigPath) && File.Exists(Entry.ConfigPath))
                {
                    configRaw = File.ReadAllText(Entry.ConfigPath);
                }
            }
            catch { }

            string godotLogsDir = CrashSessionTracker.ResolveGodotLogsDirSafe();
            var inputs = new BugReportBundleInputs
            {
                EnvJson = envJson,
                FlightRecorderJson = flightJson,
                ConfigRawJson = configRaw,
                ScreenshotPng = null,
                DataDir = Entry.DataDir,
                GodotLogsDir = godotLogsDir,
                UserMessage = userMessage,
                ReportKind = normalizedKind,
            };

            (int entryCount, long sizeBytes, List<string> entries) = BugReportBundleBuilder.WriteZipFile(primaryPath, inputs);

            string desktopDir = "";
            try { desktopDir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Desktop); } catch { }
            (string desktopCopyPath, string clipboardPath) = ResolveDesktopCopyPaths(
                primaryPath, copyToDesktop, desktopDir);
            try { DisplayServer.ClipboardSet(clipboardPath); } catch { }

            Log.Info($"[BugReport/SafeMode] Exported {entries.Count} entries ({sizeBytes} bytes, kind={normalizedKind}) -> {primaryPath} | entries=[{string.Join(", ", entries)}]");
            return new BugReportExportResult
            {
                Success = true,
                PrimaryZipPath = primaryPath,
                DesktopCopyPath = desktopCopyPath,
                ClipboardPath = clipboardPath,
                SizeBytes = sizeBytes,
                EntryCount = entryCount,
                ErrorMessage = "",
            };
        }
        catch (Exception ex)
        {
            Log.Error($"[BugReport/SafeMode] Export failed: {ex}");
            return new BugReportExportResult
            {
                Success = false,
                ErrorMessage = ex.Message,
            };
        }
    }

    private static string BuildSafeModeEnvJson(string reportKind = BugReportUploadHelper.ReportKindSafeMode)
    {
        CrashRecoveryEnvMetadata cr = CrashSessionTracker.GetEnvMetadata();
        using var ms = new MemoryStream(1024);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("schema_version", 1);
            w.WriteString("report_kind", BugReportUploadHelper.NormalizeReportKind(reportKind));
            w.WriteString("mod_version", Entry.Version);
            w.WriteString("git_build_tag", GetGitBuildTag());
            w.WriteString("sts2_version", Sts2VersionString);
            w.WriteString("build_flavor", BuildFlavorString);
            w.WriteBoolean("workshop_build", IsWorkshopBuild);
            w.WriteString("os", BugReportRedactor.ScrubText(RuntimeInformation.OSDescription));
            w.WriteString("arch", RuntimeInformation.OSArchitecture.ToString());
            w.WriteString("dotnet_version", System.Environment.Version.ToString());
            w.WriteString("timestamp_utc", FlightRecorderBuffer.FormatUtc(DateTime.UtcNow));
            w.WriteString("active_mode", "SafeMode");
            w.WriteBoolean("in_run", false);
            WriteCrashRecoveryEnvObject(w, cr);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteCrashRecoveryEnvObject(Utf8JsonWriter w, CrashRecoveryEnvMetadata cr)
    {
        w.WriteStartObject("crash_recovery");
        w.WriteBoolean("dirty_shutdown_detected", cr.DirtyShutdownDetected);
        w.WriteBoolean("has_pending_recovery", cr.HasPendingRecovery);
        w.WriteBoolean("safe_mode", cr.SafeMode);
        w.WriteString("boot_error_summary", BugReportRedactor.ScrubText(cr.BootErrorSummary));
        w.WriteBoolean("frozen_crash_exists", cr.FrozenCrashExists);
        w.WriteString("frozen_crash_timestamp_utc", cr.FrozenCrashTimestampUtc ?? "");
        w.WriteString("frozen_crash_mod_version", cr.FrozenCrashModVersion ?? "");
        w.WriteString("frozen_crash_sts2_version", cr.FrozenCrashSts2Version ?? "");
        w.WriteNumber("frozen_crash_act", cr.FrozenCrashAct);
        w.WriteNumber("frozen_crash_floor", cr.FrozenCrashFloor);
        w.WriteString("frozen_crash_screen", cr.FrozenCrashScreen ?? "");
        w.WriteEndObject();
    }

#if WORKSHOP_BUILD
    public const bool IsWorkshopCopyOnly = true;
    public const string RevealButtonLabel = "📋 Copy Folder Path";
#else
    public const bool IsWorkshopCopyOnly = false;
    public const string RevealButtonLabel = "📂 Open Mod Logs";
#endif

    /// <summary>
    /// Reveals the <c>bug_reports</c> folder (or copies its path to the clipboard in Steam Workshop builds).
    /// </summary>
    public static bool RevealBugReportFolder(string? zipOrDirPath)
    {
        try
        {
            string? target = string.IsNullOrWhiteSpace(zipOrDirPath)
                ? Path.Combine(Entry.DataDir, BugReportBundleBuilder.BugReportsDirName)
                : zipOrDirPath;
            string? dir = Directory.Exists(target) ? target : Path.GetDirectoryName(target);
            if (string.IsNullOrWhiteSpace(dir))
            {
                return false;
            }
            Directory.CreateDirectory(dir);
#if WORKSHOP_BUILD
            DisplayServer.ClipboardSet(dir);
            return true;
#else
            Error err = OS.ShellShowInFileManager(dir, true);
            if (err == Error.Ok)
            {
                return true;
            }
            return OS.ShellOpen(dir) == Error.Ok;
#endif
        }
        catch (Exception ex)
        {
            Log.Warn($"[BugReport] RevealBugReportFolder failed: {ex.Message}");
            return false;
        }
    }

    private static void ShowConfirmationBanner(
        bool success,
        bool copiedToClipboard,
        string primaryZipPath,
        string desktopCopyPath,
        string clipboardPath,
        string errorMessage)
    {
        try
        {
            if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
            {
                return;
            }

            if (!EnsureBannerUi(tree.Root))
            {
                return;
            }

            string homeDir = "";
            string appDataDir = "";
            try { homeDir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile); } catch { }
            try { appDataDir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData); } catch { }

            _bannerClipboardPath = clipboardPath;
            _bannerFolderTargetPath = !string.IsNullOrWhiteSpace(primaryZipPath)
                ? primaryZipPath
                : Path.Combine(Entry.DataDir, BugReportBundleBuilder.BugReportsDirName);

            _bannerHeaderLbl!.Text = BugReportUxFormatter.FormatToastHeader(success, copiedToClipboard);
            _bannerHeaderLbl.AddThemeColorOverride("font_color", success ? Sts2Theme.GoldText : Sts2Theme.RoastBorder);

            _bannerPathLbl!.Text = success
                ? BugReportUxFormatter.FormatToastBody(primaryZipPath, desktopCopyPath, clipboardPath, homeDir, appDataDir)
                : BugReportUxFormatter.FormatErrorBody(errorMessage);

            bool isMac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            _bannerHintLbl!.Text = success ? BugReportUxFormatter.FormatPasteHint(isMac) : "";
            _bannerHintLbl.Visible = success;

            _bannerCopyBtn!.Visible = success && !string.IsNullOrEmpty(_bannerClipboardPath);
            _bannerCopyBtn.Text = "📋 Copy Path";
            _bannerOpenFolderBtn!.Visible = success;

            if (_bannerPanel!.GetThemeStylebox("panel") is StyleBoxFlat box)
            {
                box.BorderColor = success ? Sts2Theme.BrassGold : Sts2Theme.RoastBorder;
                box.BgColor = success ? Sts2Theme.ObsidianBg : Sts2Theme.RoastBg;
            }

            _bannerPanel.Visible = true;
            _bannerPanel.Modulate = new Color(1f, 1f, 1f, 1f);
            PositionBanner();
            Callable.From(PositionBanner).CallDeferred();

            int gen = ++_bannerGeneration;
            SceneTreeTimer timer = tree.CreateTimer(BugReportUxFormatter.ConfirmationBannerDurationSec);
            timer.Timeout += () =>
            {
                if (gen != _bannerGeneration)
                {
                    return;
                }
                HideConfirmationBanner();
            };
        }
        catch (Exception ex)
        {
            Log.Warn($"[BugReport] Confirmation banner failed: {ex.Message}");
        }
    }

    private static bool EnsureBannerUi(Node root)
    {
        if (_bannerLayer != null && GodotObject.IsInstanceValid(_bannerLayer)
            && _bannerPanel != null && GodotObject.IsInstanceValid(_bannerPanel))
        {
            return true;
        }

        try
        {
            Sts2Theme.EnsureFontsLoaded();

            _bannerLayer = OverlayHostStack.GetLayerHost(
                root,
                BugReportUxFormatter.ConfirmationBannerCanvasLayer,
                "BotTheSpireBugReportToast",
                OverlayScope.Global);

            StyleBoxFlat bg = new StyleBoxFlat
            {
                BgColor = Sts2Theme.ObsidianBg,
                BorderColor = Sts2Theme.BrassGold,
                BorderWidthLeft = 2,
                BorderWidthTop = 2,
                BorderWidthRight = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 10,
                CornerRadiusTopRight = 10,
                CornerRadiusBottomLeft = 10,
                CornerRadiusBottomRight = 10,
                ContentMarginLeft = 18,
                ContentMarginRight = 16,
                ContentMarginTop = 12,
                ContentMarginBottom = 12,
                ShadowColor = new Color(0f, 0f, 0f, 0.58f),
                ShadowSize = 12,
            };

            _bannerPanel = new PanelContainer
            {
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _bannerPanel.AddThemeStyleboxOverride("panel", bg);

            HBoxContainer outerRow = new HBoxContainer
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            outerRow.AddThemeConstantOverride("separation", 14);
            _bannerPanel.AddChild(outerRow);

            VBoxContainer textCol = new VBoxContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            textCol.AddThemeConstantOverride("separation", 4);
            outerRow.AddChild(textCol);

            _bannerHeaderLbl = new Label
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(_bannerHeaderLbl, 15, Sts2Theme.GoldText, bold: true, outlineSize: 2);
            textCol.AddChild(_bannerHeaderLbl);

            _bannerPathLbl = new Label
            {
                AutowrapMode = TextServer.AutowrapMode.Arbitrary,
                CustomMinimumSize = new Vector2(360f, 0f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(_bannerPathLbl, 13, Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
            textCol.AddChild(_bannerPathLbl);

            _bannerHintLbl = new Label
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(_bannerHintLbl, 12, Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
            textCol.AddChild(_bannerHintLbl);

            VBoxContainer actionsCol = new VBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            actionsCol.AddThemeConstantOverride("separation", 6);
            outerRow.AddChild(actionsCol);

            HBoxContainer btnRow = new HBoxContainer
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            btnRow.AddThemeConstantOverride("separation", 6);
            actionsCol.AddChild(btnRow);

            _bannerCopyBtn = new Button
            {
                Text = "📋 Copy Path",
                MouseFilter = Control.MouseFilterEnum.Stop,
            };
            Sts2Theme.StyleButton(_bannerCopyBtn, fontSize: 12, padH: 10, padV: 5);
            _bannerCopyBtn.Pressed += () =>
            {
                if (string.IsNullOrEmpty(_bannerClipboardPath)) return;
                try
                {
                    DisplayServer.ClipboardSet(_bannerClipboardPath);
                    if (_bannerCopyBtn != null && GodotObject.IsInstanceValid(_bannerCopyBtn))
                    {
                        _bannerCopyBtn.Text = "✅ Copied!";
                    }
                }
                catch { }
            };
            btnRow.AddChild(_bannerCopyBtn);

            _bannerOpenFolderBtn = new Button
            {
#if WORKSHOP_BUILD
                Text = "📋 Copy Folder",
#else
                Text = "📂 Open Folder",
#endif
                MouseFilter = Control.MouseFilterEnum.Stop,
            };
            Sts2Theme.StyleButton(_bannerOpenFolderBtn, fontSize: 12, primary: true, padH: 10, padV: 5);
            _bannerOpenFolderBtn.Pressed += () =>
            {
                bool ok = RevealBugReportFolder(_bannerFolderTargetPath);
#if WORKSHOP_BUILD
                if (ok && GodotObject.IsInstanceValid(_bannerOpenFolderBtn))
                {
                    _bannerOpenFolderBtn.Text = "✅ Copied!";
                }
#endif
            };
            btnRow.AddChild(_bannerOpenFolderBtn);

            Button closeBtn = new Button
            {
                Text = "✕",
                CustomMinimumSize = new Vector2(28f, 28f),
                MouseFilter = Control.MouseFilterEnum.Stop,
            };
            Sts2Theme.StyleButton(closeBtn, fontSize: 12, padH: 6, padV: 4, iconCompact: true);
            closeBtn.Pressed += HideConfirmationBanner;
            btnRow.AddChild(closeBtn);

            _bannerLayer.AddChild(_bannerPanel);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[BugReport] EnsureBannerUi failed: {ex.Message}");
            _bannerLayer = null;
            _bannerPanel = null;
            return false;
        }
    }

    private static void PositionBanner()
    {
        if (_bannerPanel == null || !GodotObject.IsInstanceValid(_bannerPanel) || !_bannerPanel.Visible)
        {
            return;
        }

        Vector2 vpSize = _bannerLayer?.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        float maxW = Math.Clamp(vpSize.X - 32f, 420f, 820f);
        float minW = Math.Min(maxW, 520f);
        _bannerPanel.CustomMinimumSize = new Vector2(minW, 0f);
        _bannerPanel.Size = new Vector2(maxW, 0f);
        _bannerPanel.ResetSize();

        Vector2 sz = _bannerPanel.GetCombinedMinimumSize();
        float width = Math.Clamp(sz.X, minW, maxW);
        float height = Math.Max(sz.Y, _bannerPanel.Size.Y);
        _bannerPanel.Size = new Vector2(width, height);

        float safeTopY = Sts2Theme.GetSafeTopY(vpSize, pad: 10f);
        float x = Math.Clamp((vpSize.X - width) * 0.5f, 16f, Math.Max(16f, vpSize.X - width - 16f));
        _bannerPanel.Position = new Vector2(x, safeTopY + 10f);
    }

    private static void HideConfirmationBanner()
    {
        try
        {
            if (_bannerPanel != null && GodotObject.IsInstanceValid(_bannerPanel))
            {
                _bannerPanel.Visible = false;
            }
        }
        catch { }
    }

    /// <summary>
    /// Fast viewport texture readback returning a detached CPU-side <see cref="Image"/> without
    /// resizing or PNG encoding so callers can show UI immediately before running
    /// <see cref="EncodeImageToPng"/>. Caller owns disposal unless passed to <see cref="EncodeImageToPng"/>.
    /// </summary>
    public static Image? CaptureViewportRawImage()
    {
        try
        {
            if (Engine.GetMainLoop() is not SceneTree tree) return null;
            Viewport? vp = tree.Root?.GetViewport();
            if (vp == null) return null;
            Image? raw = vp.GetTexture()?.GetImage();
            if (raw == null || raw.GetWidth() <= 0 || raw.GetHeight() <= 0)
            {
                raw?.Dispose();
                return null;
            }
            return raw;
        }
        catch (Exception ex)
        {
            Log.Warn($"[BugReport] Viewport screenshot readback skipped: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Converts, proportionally downscales (Retina -> max 1920px wide), PNG-encodes, and disposes
    /// a detached <see cref="Image"/> returned by <see cref="CaptureViewportRawImage"/>.
    /// Safe to execute off the main thread on an exclusively owned detached image.
    /// </summary>
    public static byte[]? EncodeImageToPng(Image? raw)
    {
        if (raw == null) return null;
        try
        {
            if (raw.GetWidth() <= 0 || raw.GetHeight() <= 0)
            {
                return null;
            }
            if (raw.GetFormat() != Image.Format.Rgba8)
            {
                raw.Convert(Image.Format.Rgba8);
            }
            int w = raw.GetWidth();
            int h = raw.GetHeight();
            if (w > MaxScreenshotWidth)
            {
                (int newW, int newH) = ComputeDownscaledDimensions(w, h, MaxScreenshotWidth);
                raw.Resize(newW, newH, Image.Interpolation.Bilinear);
            }
            return raw.SavePngToBuffer();
        }
        catch (Exception ex)
        {
            Log.Warn($"[BugReport] Viewport screenshot encode skipped: {ex.Message}");
            return null;
        }
        finally
        {
            raw.Dispose();
        }
    }

    public static byte[]? CaptureViewportPng() => EncodeImageToPng(CaptureViewportRawImage());

    private static void RecordObservedTransitions(in LiveSnapshot s)
    {
        if (!_lastInRun && s.InActiveRun)
        {
            _lastAct = s.Act;
            _lastFloor = s.Floor;
            _lastRoom = s.Room;
            BugReportFlightRecorder.Record(
                BugReportEventKinds.RoomEntered,
                $"run_enter mode={s.ActiveMode} seed={s.Seed} party={s.PartySize}",
                act: s.Act,
                floor: s.Floor,
                room: s.Room,
                uptimeMs: (long)s.NowMs);
        }
        else if (s.InActiveRun && (s.Act != _lastAct || s.Floor != _lastFloor || !string.Equals(s.Room, _lastRoom, StringComparison.Ordinal)))
        {
            _lastAct = s.Act;
            _lastFloor = s.Floor;
            _lastRoom = s.Room;
            BugReportFlightRecorder.Record(
                BugReportEventKinds.RoomEntered,
                $"entered A{s.Act}F{s.Floor} {s.Room} screen={s.TopScreen}",
                act: s.Act,
                floor: s.Floor,
                room: s.Room,
                uptimeMs: (long)s.NowMs);
        }
        _lastInRun = s.InActiveRun;

        if (s.PendingChoiceCount != _lastPendingChoiceCount || !string.Equals(s.OverlaySignature, _lastOverlaySig, StringComparison.Ordinal))
        {
            if (_lastPendingChoiceCount >= 0 && (s.PendingChoiceCount > 0 || s.TopOverlayType.Length > 0))
            {
                BugReportFlightRecorder.Record(
                    BugReportEventKinds.ChoicePrompt,
                    $"overlay={s.TopScreen} pending_ai_choices={s.PendingChoiceCount} local_prompt={s.LocalPromptKind}",
                    act: s.Act,
                    floor: s.Floor,
                    room: s.Room,
                    uptimeMs: (long)s.NowMs);
            }
            _lastPendingChoiceCount = s.PendingChoiceCount;
            _lastOverlaySig = s.OverlaySignature;
        }

        if (s.AfkActive != _lastAfkActive)
        {
            _lastAfkActive = s.AfkActive;
            BugReportFlightRecorder.Record(
                BugReportEventKinds.AfkToggle,
                $"afk_autopilot={(s.AfkActive ? "ON" : "OFF")}",
                act: s.Act,
                floor: s.Floor,
                room: s.Room,
                seat: s.LocalSeat,
                uptimeMs: (long)s.NowMs);
        }

        if (!string.IsNullOrEmpty(s.LocalLastAction) && !string.Equals(s.LocalLastAction, _lastLocalActionText, StringComparison.Ordinal))
        {
            _lastLocalActionText = s.LocalLastAction;
            BugReportFlightRecorder.Record(
                BugReportEventKinds.ActionExecuted,
                $"local_seat={s.LocalSeat} action={s.LocalLastAction}",
                act: s.Act,
                floor: s.Floor,
                room: s.Room,
                seat: s.LocalSeat,
                uptimeMs: (long)s.NowMs);
        }
        else if (_lastExecRunning && !s.ActionExecutorRunning && s.InActiveRun)
        {
            BugReportFlightRecorder.Record(
                BugReportEventKinds.ActionExecuted,
                $"action_executor_idle round={s.Round} screen={s.TopScreen}",
                act: s.Act,
                floor: s.Floor,
                room: s.Room,
                seat: -1,
                uptimeMs: (long)s.NowMs);
        }
        _lastExecRunning = s.ActionExecutorRunning;
    }

    private sealed class LiveSnapshot
    {
        public ulong NowMs;
        public bool InActiveRun;
        public bool IsGameOver;
        public bool HasRunLobby;
        public string ActiveMode = "MainMenu";
        public string GameMode = "None";
        public bool IsHybrid;
        public bool IsDojo;
        public bool IsDread;
        public int Act;
        public int Floor;
        public string Room = "None";
        public int Round;
        public string Seed = "";
        public int Ascension;
        public int PartySize;
        public int LocalSeat;
        public bool AfkActive;
        public string LocalLastAction = "";

        public bool InCombat;
        public string CombatSideName = "None";
        public string CombatSyncState = "None";
        public bool ActionExecutorRunning;
        public bool ActionQueueNonEmpty;
        public bool AllAlivePlayersReady;
        public int EnemyCount;
        public int AliveEnemyCount;
        public List<string> ReadyPlayers = new List<string>(4);

        public int PendingChoiceCount;
        public List<string> PendingChoiceDetails = new List<string>(4);
        public string LocalPromptKind = "";
        public bool HasPendingPlayerChoice;

        public int RestSiteLocalOptionCount;
        public List<string> RestSiteChosenSeats = new List<string>(4);

        public string TopOverlayType = "";
        public string TopScreen = "Startup";
        public string OverlaySignature = "";
        public List<string> ActiveScreens = new List<string>(8);
        public List<PartyMemberInfo> Party = new List<PartyMemberInfo>(4);

        public string ProgressSignature = "";
        public string WatchdogDiagnosticText = "";
    }

    private sealed class PartyMemberInfo
    {
        public int Seat;
        public string Character = "UNKNOWN";
        public bool IsAi;
        public bool IsHuman;
        public bool IsAfkControlled;
        public int Hp;
        public int MaxHp;
        public bool Alive;
        public bool ReadyToEndTurn;
        public int HandCount;
    }

    private static LiveSnapshot CaptureLiveSnapshot(ulong nowMs)
    {
        var s = new LiveSnapshot { NowMs = nowMs };
        AiPartyRun? party = AiPartyRun.Current;
        RunManager? rm = null;
        RunState? run = null;
        try { rm = RunManager.Instance; } catch { }
        try { run = (rm != null && rm.IsInProgress) ? rm.State : null; } catch { }

        if (rm != null)
        {
            try
            {
#if STS2_V0111
                s.IsGameOver = rm.IsGameOver || (run?.IsGameOver == true);
#else
                s.IsGameOver = rm.IsGameOver || rm.HasRunEnded || (run?.IsGameOver == true);
#endif
            }
            catch { }
            try { s.HasRunLobby = rm.RunLobby != null; } catch { }
            try { s.ActionExecutorRunning = rm.ActionExecutor?.IsRunning == true; } catch { }
            try { s.ActionQueueNonEmpty = rm.ActionQueueSet != null && !rm.ActionQueueSet.IsEmpty; } catch { }
            try { s.CombatSyncState = rm.ActionQueueSynchronizer?.CombatState.ToString() ?? "None"; } catch { }
        }

        s.InActiveRun = run != null && !s.IsGameOver;
        s.IsDojo = SpireDojoRun.IsActive;
        s.IsHybrid = party?.IsHybridMultiplayer == true;
        s.AfkActive = party?.IsLocalSeatAfkAutopilot == true;
        s.LocalSeat = party?.LocalSeat ?? 0;
        s.LocalLastAction = party?.LocalSeatLastActionText ?? "";

        if (run != null)
        {
            try { s.Act = run.CurrentActIndex + 1; } catch { }
            try { s.Floor = run.TotalFloor; } catch { }
            try { s.Room = run.CurrentRoom?.GetType().Name ?? "None"; } catch { }
            try { s.Seed = run.Rng?.StringSeed ?? ""; } catch { }
            try { s.Ascension = run.AscensionLevel; } catch { }
            try { s.PartySize = run.Players.Count; } catch { }
            try
            {
                s.GameMode = run.GameMode.ToString();
                s.IsDread = string.Equals(s.GameMode, "Dread", StringComparison.OrdinalIgnoreCase);
            }
            catch { }
        }

        if (!s.InActiveRun)
        {
            s.ActiveMode = s.IsGameOver ? "GameOver" : "MainMenu";
        }
        else if (s.IsDojo)
        {
            s.ActiveMode = "Dojo";
        }
        else if (s.IsDread && party != null)
        {
            s.ActiveMode = s.IsHybrid ? "Dread Hybrid" : "Dread Co-op";
        }
        else if (s.IsDread)
        {
            s.ActiveMode = "Dread";
        }
        else if (s.IsHybrid)
        {
            s.ActiveMode = "Hybrid";
        }
        else if (party != null || s.PartySize > 1)
        {
            s.ActiveMode = "Co-op";
        }
        else
        {
            s.ActiveMode = "Solo";
        }

        CombatManager? cm = null;
        CombatState? cs = null;
        try { cm = CombatManager.Instance; } catch { }
        try
        {
            if (cm != null && cm.IsInProgress)
            {
                s.InCombat = true;
                cs = cm.DebugOnlyGetState();
            }
        }
        catch { }

        if (cs != null)
        {
            try { s.Round = cs.RoundNumber; } catch { }
            try { s.CombatSideName = cs.CurrentSide.ToString(); } catch { }
            try
            {
                s.EnemyCount = cs.Enemies.Count;
                int alive = 0;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    if (cs.Enemies[i].IsAlive) alive++;
                }
                s.AliveEnemyCount = alive;
            }
            catch { }
        }

        int alivePlayers = 0;
        int readyAlivePlayers = 0;
        int totalHp = 0;
        int totalHand = 0;
        if (run != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player p = run.Players[i];
                bool isAlive = false;
                bool isReady = false;
                int hp = 0;
                int maxHp = 0;
                int handCount = 0;
                string ch = "UNKNOWN";
                try { ch = p.Character?.Id.Entry ?? "UNKNOWN"; } catch { }
                try { hp = p.Creature.CurrentHp; maxHp = p.Creature.MaxHp; isAlive = p.Creature.IsAlive; } catch { }
                try { handCount = p.PlayerCombatState?.Hand.Cards.Count ?? 0; } catch { }
                if (s.InCombat && cm != null)
                {
                    try { isReady = cm.IsPlayerReadyToEndTurn(p); } catch { }
                    if (isAlive)
                    {
                        alivePlayers++;
                        if (isReady)
                        {
                            readyAlivePlayers++;
                            s.ReadyPlayers.Add($"S{i}:{ch}");
                        }
                    }
                }
                totalHp += hp;
                totalHand += handCount;
                s.Party.Add(new PartyMemberInfo
                {
                    Seat = i,
                    Character = ch,
                    IsAi = party?.IsAiSeat(i) == true,
                    IsHuman = party == null || party.IsHumanSeat(i),
                    IsAfkControlled = party != null && i == party.LocalSeat && party.IsLocalSeatAfkAutopilot,
                    Hp = hp,
                    MaxHp = maxHp,
                    Alive = isAlive,
                    ReadyToEndTurn = isReady,
                    HandCount = handCount,
                });
            }
        }
        s.AllAlivePlayersReady = s.InCombat && alivePlayers > 0 && readyAlivePlayers >= alivePlayers;

        if (party != null)
        {
            try
            {
                s.PendingChoiceCount = party.PendingChoices.Count;
                for (int i = 0; i < party.PendingChoices.Count && i < 8; i++)
                {
                    PendingRemoteChoice pc = party.PendingChoices[i];
                    s.PendingChoiceDetails.Add($"S{pc.Seat}:id={pc.ChoiceId}:prompt={pc.Prompt}");
                }
            }
            catch { }
        }

        if (run != null && s.LocalSeat >= 0 && s.LocalSeat < run.Players.Count)
        {
            try
            {
                bool selectionUiOpen = IsAnyLocalCardSelectionUiOpen();
                if (!selectionUiOpen)
                {
                    BotSelectionCapture.ClearLocalPrompts();
                }
                else
                {
                    object? localPrompt = BotSelectionCapture.PeekActiveLocalPrompt(run.Players[s.LocalSeat]);
                    if (localPrompt != null)
                    {
                        s.LocalPromptKind = localPrompt.GetType().Name;
                    }
                }
            }
            catch { }
        }
        s.HasPendingPlayerChoice = s.PendingChoiceCount > 0 || s.LocalPromptKind.Length > 0;

        if (rm != null && run?.CurrentRoom is RestSiteRoom)
        {
            try
            {
                RestSiteSynchronizer? rsync = rm.RestSiteSynchronizer;
                if (rsync != null)
                {
                    IReadOnlyList<RestSiteOption> opts = rsync.GetLocalOptions();
                    s.RestSiteLocalOptionCount = opts.Count;
                    for (int i = 0; i < run.Players.Count; i++)
                    {
                        int? chosen = rsync.GetChosenOptionIndex(run.Players[i].NetId);
                        if (chosen.HasValue) s.RestSiteChosenSeats.Add($"S{i}={chosen.Value}");
                    }
                }
            }
            catch { }
        }

        CollectActiveScreens(s);

        s.ProgressSignature = $"{s.ActiveMode}|A{s.Act}F{s.Floor}|{s.Room}|R{s.Round}|{s.CombatSideName}|{s.CombatSyncState}|exec={(s.ActionExecutorRunning ? 1 : 0)}|q={(s.ActionQueueNonEmpty ? 1 : 0)}|hp={totalHp}|hand={totalHand}|en={s.AliveEnemyCount}|pc={string.Join(",", s.PendingChoiceDetails)}|lp={s.LocalPromptKind}|rest={string.Join(",", s.RestSiteChosenSeats)}|scr={s.TopScreen}";
        s.WatchdogDiagnosticText = $"mode={s.ActiveMode} A{s.Act}F{s.Floor} room={s.Room} R{s.Round} side={s.CombatSideName} sync={s.CombatSyncState} exec={s.ActionExecutorRunning} qNonEmpty={s.ActionQueueNonEmpty} ready=[{string.Join(",", s.ReadyPlayers)}] pendingChoices=[{string.Join(",", s.PendingChoiceDetails)}] localPrompt={s.LocalPromptKind} restChosen=[{string.Join(",", s.RestSiteChosenSeats)}] afk={s.AfkActive} hybrid={s.IsHybrid} screens=[{string.Join(",", s.ActiveScreens)}]";
        return s;
    }

    private static bool IsAnyLocalCardSelectionUiOpen()
    {
        try
        {
            NPlayerHand? hand = NPlayerHand.Instance;
            if (hand != null && GodotObject.IsInstanceValid(hand) && hand.IsInCardSelection)
            {
                return true;
            }
            NOverlayStack? stack = NOverlayStack.Instance;
            if (stack != null && GodotObject.IsInstanceValid(stack) && stack.ScreenCount > 0)
            {
                IOverlayScreen? top = stack.Peek();
                if (top is NCardGridSelectionScreen
                    or NChooseACardSelectionScreen
                    or NSimpleCardSelectScreen
                    or NCombatPileCardSelectScreen
                    or NDeckUpgradeSelectScreen
                    or NDeckTransformSelectScreen
                    or NDeckEnchantSelectScreen
                    or NDeckCardSelectScreen)
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static void CollectActiveScreens(LiveSnapshot s)
    {
        if (Entry.BotHub?.IsVisible == true) s.ActiveScreens.Add("BotHub");
        if (Entry.OptionsOverlay?.IsVisible == true) s.ActiveScreens.Add("ModOptions");
        if (Entry.TutorOverlay?.IsVisible == true) s.ActiveScreens.Add(Entry.TutorOverlay.IsHintMode ? "TutorHint" : "TutorCritique");
        if (Entry.TutorWhisper?.IsVisible == true) s.ActiveScreens.Add("TutorWhisper");
        if (Entry.TutorGolfOverlay?.IsVisible == true) s.ActiveScreens.Add("TutorGolf");
        if (Entry.Shinigami?.IsVisible == true) s.ActiveScreens.Add("Shinigami");
        if (Entry.Comms?.IsWheelOpen == true) s.ActiveScreens.Add("CommsWheel");
        if (Entry.Comms?.IsChatActive == true) s.ActiveScreens.Add("CommsChat");
        if (Entry.SuperlativesOverlay?.IsShowing == true) s.ActiveScreens.Add("FilmRoom");

        try
        {
            if (NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance) && NMapScreen.Instance.IsOpen)
            {
                s.ActiveScreens.Add("Map");
            }
        }
        catch { }

        try
        {
            if (NOverlayStack.Instance != null && GodotObject.IsInstanceValid(NOverlayStack.Instance) && NOverlayStack.Instance.ScreenCount > 0)
            {
                IOverlayScreen? top = NOverlayStack.Instance.Peek();
                if (top != null)
                {
                    s.TopOverlayType = top.GetType().Name;
                    s.ActiveScreens.Add($"STS2:{s.TopOverlayType}");
                }
            }
        }
        catch { }

        if (!s.InActiveRun)
        {
            try
            {
                var mm = NGame.Instance?.MainMenu;
                if (mm != null && GodotObject.IsInstanceValid(mm) && mm.IsVisibleInTree())
                {
                    object? sub = mm.SubmenuStack?.Peek();
                    s.TopScreen = sub != null ? sub.GetType().Name : "MainMenu";
                    s.ActiveScreens.Add(s.TopScreen);
                }
                else
                {
                    s.TopScreen = s.IsGameOver ? "GameOver" : "Startup";
                }
            }
            catch
            {
                s.TopScreen = s.IsGameOver ? "GameOver" : "Startup";
            }
        }
        else if (s.TopOverlayType.Length > 0)
        {
            s.TopScreen = s.TopOverlayType;
        }
        else if (s.ActiveScreens.Contains("Map"))
        {
            s.TopScreen = "Map";
        }
        else if (s.InCombat)
        {
            s.TopScreen = "Combat";
        }
        else
        {
            s.TopScreen = s.Room;
        }

        s.OverlaySignature = $"{s.TopOverlayType}|{s.LocalPromptKind}";
    }

    private static string BuildEnvJson(ulong nowMs, string reportKind = BugReportUploadHelper.ReportKindManual)
    {
        LiveSnapshot s = CaptureLiveSnapshot(nowMs);
        double gcMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        int canvasNodes = 0;
        try { canvasNodes = Entry.CountBotCanvasNodes(); } catch { }
        SreTelemetrySnapshot sre = BotSreTelemetry.GetSnapshot();

        using var ms = new MemoryStream(4096);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("schema_version", 1);
            w.WriteString("report_kind", BugReportUploadHelper.NormalizeReportKind(reportKind));
            w.WriteString("mod_version", Entry.Version);
            w.WriteString("git_build_tag", GetGitBuildTag());
            w.WriteString("sts2_version", Sts2VersionString);
            w.WriteString("build_flavor", BuildFlavorString);
            w.WriteBoolean("workshop_build", IsWorkshopBuild);
            w.WriteString("os", BugReportRedactor.ScrubText(RuntimeInformation.OSDescription));
            w.WriteString("arch", RuntimeInformation.OSArchitecture.ToString());
            w.WriteString("dotnet_version", System.Environment.Version.ToString());
            w.WriteString("timestamp_utc", FlightRecorderBuffer.FormatUtc(DateTime.UtcNow));

            w.WriteString("active_mode", s.ActiveMode);
            w.WriteString("game_mode", s.GameMode);
            w.WriteBoolean("in_run", s.InActiveRun);
            w.WriteBoolean("is_hybrid", s.IsHybrid);
            w.WriteBoolean("is_dojo", s.IsDojo);
            w.WriteBoolean("is_dread", s.IsDread);
            w.WriteBoolean("afk_active", s.AfkActive);
            w.WriteBoolean("tutor_enabled", TutorWhatIfController.IsTutorEffectivelyEnabled);
            w.WriteString("tutor_play_mode", TutorWhatIfController.EffectivePlayMode.ToString());
            w.WriteBoolean("shinigami_mode", Entry.Config?.ShinigamiMode ?? false);

            w.WriteNumber("act", s.Act);
            w.WriteNumber("floor", s.Floor);
            w.WriteString("room", s.Room);
            w.WriteNumber("round", s.Round);
            w.WriteString("seed", s.Seed);
            w.WriteNumber("ascension", s.Ascension);
            w.WriteNumber("party_size", s.PartySize);

            w.WriteStartArray("party");
            for (int i = 0; i < s.Party.Count; i++)
            {
                PartyMemberInfo p = s.Party[i];
                w.WriteStartObject();
                w.WriteNumber("seat", p.Seat);
                w.WriteString("character", p.Character);
                w.WriteBoolean("is_ai", p.IsAi);
                w.WriteBoolean("is_human", p.IsHuman);
                w.WriteBoolean("is_afk_controlled", p.IsAfkControlled);
                w.WriteNumber("hp", p.Hp);
                w.WriteNumber("max_hp", p.MaxHp);
                w.WriteBoolean("alive", p.Alive);
                w.WriteBoolean("ready_end_turn", p.ReadyToEndTurn);
                w.WriteNumber("hand_count", p.HandCount);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("active_screens");
            for (int i = 0; i < s.ActiveScreens.Count; i++)
            {
                w.WriteStringValue(s.ActiveScreens[i]);
            }
            w.WriteEndArray();

            w.WriteStartObject("diagnostics");
            w.WriteStartObject("run_manager");
            w.WriteBoolean("is_in_progress", s.InActiveRun);
            w.WriteBoolean("is_game_over", s.IsGameOver);
            w.WriteBoolean("has_run_lobby", s.HasRunLobby);
            w.WriteEndObject();

            w.WriteStartObject("combat_state");
            w.WriteBoolean("in_combat", s.InCombat);
            w.WriteNumber("round", s.Round);
            w.WriteString("side", s.CombatSideName);
            w.WriteNumber("enemy_count", s.EnemyCount);
            w.WriteNumber("alive_enemies", s.AliveEnemyCount);
            w.WriteStartArray("ready_to_end_turn");
            for (int i = 0; i < s.ReadyPlayers.Count; i++) w.WriteStringValue(s.ReadyPlayers[i]);
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteStartObject("action_queue");
            w.WriteBoolean("executor_is_running", s.ActionExecutorRunning);
            w.WriteBoolean("queue_set_non_empty", s.ActionQueueNonEmpty);
            w.WriteString("combat_sync_state", s.CombatSyncState);
            w.WriteEndObject();

            w.WriteStartObject("player_choice_sync");
            w.WriteNumber("pending_ai_choices_count", s.PendingChoiceCount);
            w.WriteStartArray("pending_ai_choices");
            for (int i = 0; i < s.PendingChoiceDetails.Count; i++) w.WriteStringValue(s.PendingChoiceDetails[i]);
            w.WriteEndArray();
            w.WriteString("local_active_prompt", s.LocalPromptKind);
            w.WriteEndObject();

            w.WriteStartObject("rest_site_sync");
            w.WriteNumber("local_options_count", s.RestSiteLocalOptionCount);
            w.WriteStartArray("chosen_seats");
            for (int i = 0; i < s.RestSiteChosenSeats.Count; i++) w.WriteStringValue(s.RestSiteChosenSeats[i]);
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteStartObject("afk");
            w.WriteBoolean("local_seat_afk_autopilot", s.AfkActive);
            w.WriteString("local_seat_last_action", BugReportRedactor.ScrubText(s.LocalLastAction));
            w.WriteEndObject();

            w.WriteStartObject("hybrid");
            w.WriteBoolean("is_hybrid", s.IsHybrid);
            w.WriteNumber("local_seat", s.LocalSeat);
            w.WriteNumber("seat_count", s.PartySize);
            w.WriteEndObject();

            w.WriteStartObject("deadlock_watchdog");
            w.WriteBoolean("is_suspect_stalled", BugReportFlightRecorder.Watchdog.IsSuspectStalled);
            w.WriteNumber("stalled_ms", BugReportFlightRecorder.Watchdog.CurrentStalledMs);
            w.WriteString("reason", BugReportFlightRecorder.Watchdog.LastReason);
            w.WriteString("last_alert_utc", BugReportFlightRecorder.Watchdog.LastAlertUtc);
            w.WriteEndObject();

            w.WriteStartObject("perf");
            w.WriteNumber("gc_mb", Math.Round(gcMb, 2));
            w.WriteNumber("canvas_nodes", canvasNodes);
            w.WriteNumber("log_errors", Log.ErrorCount);
            w.WriteNumber("log_warns", Log.WarnCount);
            w.WriteString("sre_session_id", sre.SessionId ?? "");
            w.WriteNumber("sre_errors", sre.ErrorCount);
            w.WriteEndObject();

            w.WriteStartObject("saved_runs");
            w.WriteBoolean("has_saved_ai_run", File.Exists(AiPartyRun.SavedRunPath));
            w.WriteBoolean("has_saved_dojo_run", File.Exists(SpireDojoRun.SavedRunPath));
            w.WriteEndObject();

            w.WriteEndObject();
            WriteCrashRecoveryEnvObject(w, CrashSessionTracker.GetEnvMetadata());
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
