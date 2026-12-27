using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using BotTheSpire.Ui;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Runtime coordinator for dirty-shutdown detection (<c>session.active.json</c> + frozen
/// <c>last_crash/</c> snapshot), Workshop-safe unhandled exception hooks (<c>last_crash.txt</c>),
/// the Main Menu Crash Recovery banner (<c>CanvasLayer 121</c>), and the zero-STS2-dependency
/// Safe Mode boot banner (<c>CanvasLayer 123</c>).
/// </summary>
public static class CrashSessionTracker
{
    private const long BreadcrumbMinIntervalMs = 1_000L;

    private static readonly object Gate = new object();

    private static string _dataDir = "";
    private static string _modVersion = "0.0.0";
    private static string _sts2Version = "unknown";
    private static string _buildFlavor = "unknown";
    private static string _startedUtc = "";
    private static string _godotLogsDir = "";

    private static bool _bootChecked;
    private static bool _hooksInstalled;
    private static bool _treeExitingHooked;
    private static int _wroteTerminatingCrash;

    private static bool _dirtyShutdownDetected;
    private static bool _hasPendingCrashRecovery;
    private static bool _recoveryDismissed;
    private static bool _recoveryPreviewMode;
    private static bool _safeModeBannerDismissed;
    private static bool _safeModePreviewMode;
    private static string _recoveryBannerText = "";
    private static string _frozenCrashTimestampUtc = "";
    private static SessionSentinelInfo? _frozenSession;
    private static string _safeModeShortSummary = "";

    // Lightweight breadcrumb dedupe/throttle state
    private static int _lastCrumbAct = -1;
    private static int _lastCrumbFloor = -1;
    private static string _lastCrumbScreen = "";
    private static long _lastCrumbWriteTickMs;

    // Crash Recovery Banner UI (layer order 121 inside BotTheSpireOverlayRoot)
    private static Control? _recoveryLayer;
    private static PanelContainer? _recoveryPanel;
    private static Label? _recoveryMsgLbl;
    private static Label? _recoverySubLbl;

    // Ultra-defensive pure-Godot Safe Mode Banner UI (CanvasLayer 123 — ZERO MegaCrit/Sts2Theme refs)
    private static CanvasLayer? _safeLayer;
    private static PanelContainer? _safePanel;
    private static Label? _safeMsgLbl;
    private static Label? _safeSubLbl;
    private static Label? _safeStatusLbl;
    private static Button? _safeExportBtn;
    private static bool _safeAttachLoopRunning;

    public static bool DirtyShutdownDetected => _dirtyShutdownDetected;
    public static bool HasPendingCrashRecovery => _hasPendingCrashRecovery;
    public static string RecoveryBannerText => _recoveryBannerText;
    public static string GodotLogsDir => _godotLogsDir;
    public static string FrozenCrashTimestampUtc => _frozenCrashTimestampUtc;
    public static string SafeModeShortSummary => _safeModeShortSummary;

    public static bool IsRecoveryBannerVisible =>
        _recoveryPanel != null && GodotObject.IsInstanceValid(_recoveryPanel) && _recoveryPanel.Visible;

    public static bool IsSafeModeBannerVisible =>
        _safePanel != null && GodotObject.IsInstanceValid(_safePanel) && _safePanel.Visible;

    /// <summary>
    /// MUST run at the very start of <see cref="Entry.Init"/> BEFORE <c>Log.Open(DataDir)</c>,
    /// <c>BotSreTelemetry.Open(DataDir)</c>, or <c>BanterFlightRecorder.Open(DataDir)</c> rotate
    /// the prior session's logs. Freezes prior crash artifacts into <c>&lt;DataDir&gt;/last_crash/</c>
    /// if <c>session.active.json</c> remained on disk from an unclean exit.
    /// </summary>
    public static void OnBootBeforeLogs(
        string dataDir,
        string modVersion,
        string sts2Version,
        string buildFlavor)
    {
        try
        {
            DateTime utcNow = DateTime.UtcNow;
            string logsDir = ResolveGodotLogsDirSafe();

            string safeDataDir = dataDir ?? "";
            lock (Gate)
            {
                _dataDir = safeDataDir;
                _modVersion = modVersion ?? "0.0.0";
                _sts2Version = sts2Version ?? "unknown";
                _buildFlavor = buildFlavor ?? "unknown";
                _startedUtc = FlightRecorderBuffer.FormatUtc(utcNow);
                _godotLogsDir = logsDir;
                _bootChecked = true;
            }

            DirtyShutdownDetectionResult result = CrashRecoveryHelper.DetectAndFreezePreviousSession(
                safeDataDir,
                logsDir,
                utcNow);

            if (result.Detected)
            {
                lock (Gate)
                {
                    _dirtyShutdownDetected = true;
                    _hasPendingCrashRecovery = true;
                    _recoveryDismissed = false;
                    _recoveryBannerText = result.SummaryLine;
                    _frozenCrashTimestampUtc = result.FrozenTimestampUtc;
                    _frozenSession = result.PreviousSession;
                }
            }
            else
            {
                SessionSentinelInfo? existingFrozen = CrashRecoveryHelper.TryLoadFrozenSession(safeDataDir);
                lock (Gate)
                {
                    _dirtyShutdownDetected = false;
                    _hasPendingCrashRecovery = false;
                    _frozenSession = existingFrozen;
                    _frozenCrashTimestampUtc = existingFrozen?.UpdatedUtc ?? existingFrozen?.StartedUtc ?? "";
                }
            }

            // Write fresh active sentinel for the current session.
            _lastCrumbAct = 0;
            _lastCrumbFloor = 0;
            _lastCrumbScreen = "Startup";
            _lastCrumbWriteTickMs = System.Environment.TickCount64;
            CrashRecoveryHelper.WriteSessionSentinelAtomic(safeDataDir, new SessionSentinelInfo
            {
                ModVersion = _modVersion,
                Sts2Version = _sts2Version,
                BuildFlavor = _buildFlavor,
                StartedUtc = _startedUtc,
                UpdatedUtc = _startedUtc,
                Act = 0,
                Floor = 0,
                Screen = "Startup",
            });
        }
        catch
        {
            // Crash tracking must NEVER prevent the mod or game from booting.
        }
    }

    /// <summary>
    /// Installs idempotent Workshop-safe managed unhandled-exception hooks so crashes
    /// synchronously persist a redacted <c>&lt;DataDir&gt;/last_crash.txt</c> with recent
    /// flight-recorder events.
    /// </summary>
    public static void InstallExceptionHooks(
        string dataDir,
        string modVersion,
        string sts2Version,
        string buildFlavor)
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(dataDir)) _dataDir = dataDir;
            if (!string.IsNullOrWhiteSpace(modVersion)) _modVersion = modVersion;
            if (!string.IsNullOrWhiteSpace(sts2Version)) _sts2Version = sts2Version;
            if (!string.IsNullOrWhiteSpace(buildFlavor)) _buildFlavor = buildFlavor;
            if (_hooksInstalled) return;
            _hooksInstalled = true;
        }

        try
        {
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                HandleUnhandledException(args.ExceptionObject as Exception, "AppDomain.UnhandledException", args.IsTerminating);
            };
        }
        catch { }

        try
        {
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                try
                {
                    if (args.Exception != null)
                    {
                        HandleUnhandledException(args.Exception, "TaskScheduler.UnobservedTaskException", isTerminating: false);
                    }
                }
                catch { }
                finally
                {
                    try { args.SetObserved(); } catch { }
                }
            };
        }
        catch { }
    }

    /// <summary>
    /// Subscribes to <c>SceneTree.Root.TreeExiting</c> so normal quits remove <c>session.active.json</c>
    /// even if Godot exits quickly before <c>AppDomain.ProcessExit</c> finishes.
    /// </summary>
    public static void HookRootTreeExiting(Node? root)
    {
        if (root == null || !GodotObject.IsInstanceValid(root)) return;
        lock (Gate)
        {
            if (_treeExitingHooked) return;
            _treeExitingHooked = true;
        }
        try
        {
            root.TreeExiting += OnCleanShutdown;
        }
        catch { }
    }

    public static void UpdateBreadcrumb(int act, int floor, string? screen)
    {
        try
        {
            if (!_bootChecked || string.IsNullOrEmpty(_dataDir) || Entry.IsSafeMode)
            {
                return;
            }
            string cleanScreen = string.IsNullOrWhiteSpace(screen) ? "Startup" : screen.Trim();
            bool posChanged = act != _lastCrumbAct || floor != _lastCrumbFloor;
            bool screenChanged = !string.Equals(cleanScreen, _lastCrumbScreen, StringComparison.Ordinal);
            if (!posChanged && !screenChanged)
            {
                return;
            }

            long nowTick = System.Environment.TickCount64;
            if (!posChanged && (nowTick - _lastCrumbWriteTickMs) < BreadcrumbMinIntervalMs)
            {
                return;
            }

            _lastCrumbAct = act;
            _lastCrumbFloor = floor;
            _lastCrumbScreen = cleanScreen;
            _lastCrumbWriteTickMs = nowTick;

            CrashRecoveryHelper.WriteSessionSentinelAtomic(_dataDir, new SessionSentinelInfo
            {
                ModVersion = _modVersion,
                Sts2Version = _sts2Version,
                BuildFlavor = _buildFlavor,
                StartedUtc = _startedUtc,
                UpdatedUtc = FlightRecorderBuffer.FormatUtc(DateTime.UtcNow),
                Act = act,
                Floor = floor,
                Screen = cleanScreen,
            });
        }
        catch { }
    }

    public static void RecordBootError(
        string dataDir,
        string modVersion,
        string sts2Version,
        string buildFlavor,
        string phase,
        Exception ex)
    {
        try
        {
            string summary = CrashRecoveryHelper.FormatSafeModeSummary(ex);
            lock (Gate)
            {
                if (!string.IsNullOrWhiteSpace(dataDir)) _dataDir = dataDir;
                if (!string.IsNullOrWhiteSpace(modVersion)) _modVersion = modVersion;
                if (!string.IsNullOrWhiteSpace(sts2Version)) _sts2Version = sts2Version;
                if (!string.IsNullOrWhiteSpace(buildFlavor)) _buildFlavor = buildFlavor;
                _safeModeShortSummary = summary;
            }

            string report = CrashRecoveryHelper.FormatBootErrorReport(
                DateTime.UtcNow,
                modVersion,
                sts2Version,
                buildFlavor,
                phase,
                ex);
            CrashRecoveryHelper.WriteCrashReportFile(dataDir, CrashRecoveryHelper.BootErrorFileName, report);
            try { GD.PushError($"[BotTheSpire] SAFE MODE activated ({phase}): {summary}"); } catch { }
        }
        catch { }
    }

    public static void OnCleanShutdown()
    {
        try
        {
            string dir;
            lock (Gate) { dir = _dataDir; }
            if (!string.IsNullOrEmpty(dir))
            {
                CrashRecoveryHelper.DeleteSessionSentinel(dir);
            }
        }
        catch { }
    }

    public static string ResolveGodotLogsDirSafe()
    {
        string? godotUserDir = null;
        try { godotUserDir = OS.GetUserDataDir(); } catch { }
        return CrashRecoveryHelper.ResolveGodotLogsDir(godotUserDir);
    }

    public static CrashRecoveryEnvMetadata GetEnvMetadata()
    {
        lock (Gate)
        {
            SessionSentinelInfo? frozen = _frozenSession;
            return new CrashRecoveryEnvMetadata
            {
                DirtyShutdownDetected = _dirtyShutdownDetected,
                HasPendingRecovery = _hasPendingCrashRecovery,
                SafeMode = Entry.IsSafeMode,
                BootErrorSummary = Entry.IsSafeMode ? (Entry.BootErrorSummary ?? _safeModeShortSummary) : _safeModeShortSummary,
                FrozenCrashExists = frozen != null || (!string.IsNullOrEmpty(_dataDir) && File.Exists(Path.Combine(_dataDir, CrashRecoveryHelper.LastCrashDirName, CrashRecoveryHelper.SessionSentinelFileName))),
                FrozenCrashTimestampUtc = !string.IsNullOrEmpty(_frozenCrashTimestampUtc)
                    ? _frozenCrashTimestampUtc
                    : (frozen?.UpdatedUtc ?? frozen?.StartedUtc ?? ""),
                FrozenCrashModVersion = frozen?.ModVersion ?? "",
                FrozenCrashSts2Version = frozen?.Sts2Version ?? "",
                FrozenCrashAct = frozen?.Act ?? 0,
                FrozenCrashFloor = frozen?.Floor ?? 0,
                FrozenCrashScreen = frozen?.Screen ?? "",
            };
        }
    }

    public static void LogBootRecoveryStatusIfNeeded()
    {
        if (_dirtyShutdownDetected)
        {
            Log.Warn($"[CrashRecovery] Dirty shutdown detected! Frozen prior session snapshot into {Path.Combine(_dataDir, CrashRecoveryHelper.LastCrashDirName)} | {_recoveryBannerText}");
        }
    }

    // ------------------------------------------------------------------
    //  Main Menu Crash Recovery Banner (CanvasLayer 121)
    // ------------------------------------------------------------------

    public static void SyncRecoveryBannerOnMainMenu(Node? root, bool onMainMenuNoSubmenu)
    {
        try
        {
            if (_recoveryPreviewMode)
            {
                return;
            }
            if (Entry.IsSafeMode || Entry.IsSmokeTest || !_hasPendingCrashRecovery || _recoveryDismissed)
            {
                HideRecoveryBanner();
                return;
            }
            if (!onMainMenuNoSubmenu)
            {
                HideRecoveryBanner();
                return;
            }
            if (root != null && GodotObject.IsInstanceValid(root))
            {
                ShowRecoveryBanner(root, _recoveryBannerText);
            }
        }
        catch { }
    }

    public static void HideRecoveryBanner()
    {
        _recoveryPreviewMode = false;
        try
        {
            if (_recoveryPanel != null && GodotObject.IsInstanceValid(_recoveryPanel))
            {
                _recoveryPanel.Visible = false;
            }
        }
        catch { }
    }

    public static void DismissRecoveryBanner()
    {
        lock (Gate)
        {
            _hasPendingCrashRecovery = false;
            _recoveryDismissed = true;
            _recoveryPreviewMode = false;
        }
        HideRecoveryBanner();
    }

    private static void ShowRecoveryBanner(Node root, string messageText)
    {
        if (!EnsureRecoveryBannerUi(root))
        {
            return;
        }
        _recoveryMsgLbl!.Text = BugReportUploadHelper.CrashRecoveryTitle;
        if (_recoverySubLbl != null && GodotObject.IsInstanceValid(_recoverySubLbl))
        {
            SessionSentinelInfo? info = _frozenSession ?? (_recoveryPreviewMode
                ? new SessionSentinelInfo { ModVersion = _modVersion, Sts2Version = _sts2Version, Act = 1, Floor = 4, Screen = "Combat" }
                : null);
            _recoverySubLbl.Text = BugReportUploadHelper.FormatRecoveryBannerSubtitle(info);
        }
        _recoveryPanel!.Visible = true;
        PositionRecoveryBanner();
        Callable.From(PositionRecoveryBanner).CallDeferred();
    }

    private static bool EnsureRecoveryBannerUi(Node root)
    {
        if (_recoveryLayer != null && GodotObject.IsInstanceValid(_recoveryLayer)
            && _recoveryPanel != null && GodotObject.IsInstanceValid(_recoveryPanel))
        {
            return true;
        }

        try
        {
            Sts2Theme.EnsureFontsLoaded();

            _recoveryLayer = OverlayHostStack.GetLayerHost(
                root,
                CrashRecoveryHelper.CrashRecoveryBannerCanvasLayer,
                "BotTheSpireCrashRecoveryBanner",
                OverlayScope.Global);

            Color goldAccent = new Color(0.937f, 0.784f, 0.318f, 1.0f);
            Color tealPillBg = new Color(0.075f, 0.220f, 0.255f, 1.0f);

            var bg = new StyleBoxFlat
            {
                BgColor = new Color(0.067f, 0.129f, 0.157f, 0.97f),
                BorderColor = goldAccent,
                BorderWidthLeft = 5,
                BorderWidthTop = 2,
                BorderWidthRight = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 10,
                CornerRadiusTopRight = 10,
                CornerRadiusBottomLeft = 10,
                CornerRadiusBottomRight = 10,
                ContentMarginLeft = 16,
                ContentMarginRight = 16,
                ContentMarginTop = 12,
                ContentMarginBottom = 12,
                ShadowColor = new Color(0f, 0f, 0f, 0.62f),
                ShadowSize = 14,
            };

            _recoveryPanel = new PanelContainer
            {
                Name = "CrashRecoveryPanel",
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _recoveryPanel.AddThemeStyleboxOverride("panel", bg);

            var outer = new HBoxContainer
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            outer.AddThemeConstantOverride("separation", 14);
            _recoveryPanel.AddChild(outer);

            // Distinct BotTheSpire community-mod emblem tile (Defect icon or robot glyph fallback)
            var emblemWrap = new VBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            outer.AddChild(emblemWrap);

            var emblemBox = new PanelContainer
            {
                CustomMinimumSize = new Vector2(44f, 44f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            emblemBox.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = tealPillBg,
                BorderColor = goldAccent,
                BorderWidthLeft = 2,
                BorderWidthTop = 2,
                BorderWidthRight = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 10,
                CornerRadiusTopRight = 10,
                CornerRadiusBottomLeft = 10,
                CornerRadiusBottomRight = 10,
                ContentMarginLeft = 5,
                ContentMarginRight = 5,
                ContentMarginTop = 5,
                ContentMarginBottom = 5,
            });
            emblemWrap.AddChild(emblemBox);

            Texture2D? iconTex = null;
            try { iconTex = Sts2Theme.GetCharacterIcon("DEFECT"); } catch { iconTex = null; }
            if (iconTex != null && GodotObject.IsInstanceValid(iconTex))
            {
                emblemBox.AddChild(new TextureRect
                {
                    Texture = iconTex,
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    CustomMinimumSize = new Vector2(30f, 30f),
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                });
            }
            else
            {
                var glyph = new Label
                {
                    Text = "🤖",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                };
                glyph.AddThemeFontSizeOverride("font_size", 22);
                emblemBox.AddChild(glyph);
            }

            var textCol = new VBoxContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            textCol.AddThemeConstantOverride("separation", 4);
            outer.AddChild(textCol);

            var pillRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            textCol.AddChild(pillRow);

            var pill = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            pill.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = tealPillBg,
                BorderColor = goldAccent,
                BorderWidthLeft = 1,
                BorderWidthTop = 1,
                BorderWidthRight = 1,
                BorderWidthBottom = 1,
                CornerRadiusTopLeft = 999,
                CornerRadiusTopRight = 999,
                CornerRadiusBottomLeft = 999,
                CornerRadiusBottomRight = 999,
                ContentMarginLeft = 10,
                ContentMarginRight = 10,
                ContentMarginTop = 2,
                ContentMarginBottom = 2,
            });
            pillRow.AddChild(pill);

            var pillLbl = new Label
            {
                Text = BugReportUploadHelper.BrandPillText,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(pillLbl, 10, goldAccent, bold: true, outlineSize: 1);
            pill.AddChild(pillLbl);

            _recoveryMsgLbl = new Label
            {
                Text = BugReportUploadHelper.CrashRecoveryTitle,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                CustomMinimumSize = new Vector2(240f, 0f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(_recoveryMsgLbl, 15, Sts2Theme.GoldText, bold: true, outlineSize: 2);
            textCol.AddChild(_recoveryMsgLbl);

            _recoverySubLbl = new Label
            {
                Text = BugReportUploadHelper.FormatRecoveryBannerSubtitle(_frozenSession),
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                CustomMinimumSize = new Vector2(240f, 0f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(_recoverySubLbl, 12, Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
            textCol.AddChild(_recoverySubLbl);

            var btnRow = new HBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            btnRow.AddThemeConstantOverride("separation", 8);
            outer.AddChild(btnRow);

            var reportBtn = new Button
            {
                Text = "🐞 Report to BotTheSpire...",
                FocusMode = Control.FocusModeEnum.None,
                MouseFilter = Control.MouseFilterEnum.Stop,
            };
            Sts2Theme.StyleButton(reportBtn, fontSize: 12, primary: true, padH: 12, padV: 7);
            reportBtn.Pressed += () =>
            {
                string ctx = !string.IsNullOrWhiteSpace(_recoveryBannerText)
                    ? _recoveryBannerText
                    : CrashRecoveryHelper.FormatRecoveryBannerText(_frozenSession);
                BugReportModal.OpenGlobal(
                    BugReportUploadHelper.ReportKindCrashRecovery,
                    ctx,
                    dismissRecoveryOnSuccess: true);
            };
            btnRow.AddChild(reportBtn);

            var saveZipBtn = new Button
            {
                Text = "💾 Save Zip",
                FocusMode = Control.FocusModeEnum.None,
                MouseFilter = Control.MouseFilterEnum.Stop,
            };
            Sts2Theme.StyleButton(saveZipBtn, fontSize: 12, padH: 10, padV: 7);
            saveZipBtn.Pressed += () =>
            {
                try
                {
                    BugReportExporter.ExportBugReportBundle(
                        userMessage: null,
                        reportKind: BugReportUploadHelper.ReportKindCrashRecovery,
                        showToast: true);
                }
                catch (Exception ex)
                {
                    Log.Warn($"[CrashRecovery] Save Zip button failed: {ex.Message}");
                }
                DismissRecoveryBanner();
            };
            btnRow.AddChild(saveZipBtn);

            var dismissBtn = new Button
            {
                Text = "Dismiss",
                FocusMode = Control.FocusModeEnum.None,
                MouseFilter = Control.MouseFilterEnum.Stop,
            };
            Sts2Theme.StyleButton(dismissBtn, fontSize: 12, padH: 10, padV: 7);
            dismissBtn.Pressed += DismissRecoveryBanner;
            btnRow.AddChild(dismissBtn);

            _recoveryLayer.AddChild(_recoveryPanel);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[CrashRecovery] EnsureRecoveryBannerUi failed: {ex.Message}");
            _recoveryLayer = null;
            _recoveryPanel = null;
            return false;
        }
    }

    private static void PositionRecoveryBanner()
    {
        if (_recoveryPanel == null || !GodotObject.IsInstanceValid(_recoveryPanel) || !_recoveryPanel.Visible)
        {
            return;
        }
        Vector2 vpSize = _recoveryLayer?.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        float maxW = Math.Clamp(vpSize.X - 48f, Math.Min(Sts2ModalShellLayout.TopBannerMinWidth, vpSize.X - 32f), Sts2ModalShellLayout.TopBannerMaxWidth);
        float minW = Math.Min(maxW, 560f);
        _recoveryPanel.CustomMinimumSize = new Vector2(minW, 0f);
        _recoveryPanel.Size = new Vector2(maxW, 0f);
        _recoveryPanel.ResetSize();

        Vector2 sz = _recoveryPanel.GetCombinedMinimumSize();
        float safeTopY = Sts2Theme.GetSafeTopY(vpSize, pad: 12f);
        UiRectBounds rect = Sts2ModalShellLayout.ComputeTopBannerRect(
            vpSize.X,
            vpSize.Y,
            sz.X,
            sz.Y,
            themeSafeTopY: safeTopY + 12f);
        _recoveryPanel.Size = new Vector2(rect.Width, rect.Height);
        _recoveryPanel.Position = new Vector2(rect.X, rect.Y);
    }

    // ------------------------------------------------------------------
    //  Ultra-Defensive Safe Mode Banner (CanvasLayer 123)
    //  PURE GODOT ONLY — ZERO MegaCrit.*, ZERO Sts2Theme, ZERO reflection!
    // ------------------------------------------------------------------

    public static void ScheduleSafeModeBanner(string modVersion, string sts2Version, string shortSummary)
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(modVersion)) _modVersion = modVersion;
            if (!string.IsNullOrWhiteSpace(sts2Version)) _sts2Version = sts2Version;
            if (!string.IsNullOrWhiteSpace(shortSummary)) _safeModeShortSummary = shortSummary;
            if (_safeAttachLoopRunning) return;
            _safeAttachLoopRunning = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                for (int attempt = 0; attempt < 200; attempt++)
                {
                    if (_safeModeBannerDismissed)
                    {
                        break;
                    }
                    try
                    {
                        if (Engine.GetMainLoop() is SceneTree tree && tree.Root != null)
                        {
                            Callable.From(() => TryMountSafeModeBannerOnMainThread(tree.Root)).CallDeferred();
                            return;
                        }
                    }
                    catch { }
                    await Task.Delay(150).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                lock (Gate) { _safeAttachLoopRunning = false; }
            }
        });
    }

    private static void TryMountSafeModeBannerOnMainThread(Node root)
    {
        try
        {
            if (root == null || !GodotObject.IsInstanceValid(root)) return;
            HookRootTreeExiting(root);
            if (_safeModeBannerDismissed) return;
            ShowSafeModeBanner(root, _modVersion, _sts2Version, _safeModeShortSummary);
        }
        catch { }
        finally
        {
            lock (Gate) { _safeAttachLoopRunning = false; }
        }
    }

    public static void HideSafeModeBanner()
    {
        _safeModePreviewMode = false;
        try
        {
            if (_safePanel != null && GodotObject.IsInstanceValid(_safePanel))
            {
                _safePanel.Visible = false;
            }
        }
        catch { }
    }

    private static void ShowSafeModeBanner(Node root, string modVersion, string sts2Version, string shortSummary)
    {
        if (!EnsureSafeModeBannerUi(root))
        {
            return;
        }
        _safeMsgLbl!.Text = BugReportUploadHelper.SafeModeTitle;
        if (_safeSubLbl != null && GodotObject.IsInstanceValid(_safeSubLbl))
        {
            _safeSubLbl.Text = BugReportUploadHelper.FormatSafeModeBannerSubtitle(shortSummary);
        }
        if (_safeStatusLbl != null && GodotObject.IsInstanceValid(_safeStatusLbl))
        {
            _safeStatusLbl.Visible = false;
            _safeStatusLbl.Text = "";
        }
        _safePanel!.Visible = true;
        PositionSafeModeBanner();
        Callable.From(PositionSafeModeBanner).CallDeferred();
    }

    private static bool EnsureSafeModeBannerUi(Node root)
    {
        if (_safeLayer != null && GodotObject.IsInstanceValid(_safeLayer)
            && _safePanel != null && GodotObject.IsInstanceValid(_safePanel))
        {
            return true;
        }

        try
        {
            _safeLayer = new CanvasLayer
            {
                Name = "BotTheSpireSafeModeBanner",
                Layer = CrashRecoveryHelper.SafeModeBannerCanvasLayer,
            };

            Color goldAccent = new Color(0.95f, 0.80f, 0.34f, 1.0f);
            Color safeAccent = new Color(0.88f, 0.42f, 0.31f, 0.98f);
            Color pillBg = new Color(0.28f, 0.10f, 0.09f, 1.0f);

            var bg = new StyleBoxFlat
            {
                BgColor = new Color(0.16f, 0.072f, 0.070f, 0.97f),
                BorderColor = safeAccent,
                BorderWidthLeft = 5,
                BorderWidthTop = 2,
                BorderWidthRight = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 10,
                CornerRadiusTopRight = 10,
                CornerRadiusBottomLeft = 10,
                CornerRadiusBottomRight = 10,
                ContentMarginLeft = 16,
                ContentMarginRight = 16,
                ContentMarginTop = 12,
                ContentMarginBottom = 12,
                ShadowColor = new Color(0f, 0f, 0f, 0.65f),
                ShadowSize = 14,
            };

            _safePanel = new PanelContainer
            {
                Name = "SafeModePanel",
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _safePanel.AddThemeStyleboxOverride("panel", bg);

            var outer = new HBoxContainer
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            outer.AddThemeConstantOverride("separation", 14);
            _safePanel.AddChild(outer);

            // Pure-Godot mod emblem tile (zero MegaCrit/Sts2Theme dependencies)
            var emblemWrap = new VBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            outer.AddChild(emblemWrap);

            var emblemBox = new PanelContainer
            {
                CustomMinimumSize = new Vector2(44f, 44f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            emblemBox.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = pillBg,
                BorderColor = goldAccent,
                BorderWidthLeft = 2,
                BorderWidthTop = 2,
                BorderWidthRight = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 10,
                CornerRadiusTopRight = 10,
                CornerRadiusBottomLeft = 10,
                CornerRadiusBottomRight = 10,
            });
            emblemWrap.AddChild(emblemBox);

            var glyph = new Label
            {
                Text = "🤖",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            glyph.AddThemeFontSizeOverride("font_size", 22);
            emblemBox.AddChild(glyph);

            var textCol = new VBoxContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            textCol.AddThemeConstantOverride("separation", 4);
            outer.AddChild(textCol);

            var pillRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            textCol.AddChild(pillRow);

            var pill = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            pill.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = pillBg,
                BorderColor = goldAccent,
                BorderWidthLeft = 1,
                BorderWidthTop = 1,
                BorderWidthRight = 1,
                BorderWidthBottom = 1,
                CornerRadiusTopLeft = 999,
                CornerRadiusTopRight = 999,
                CornerRadiusBottomLeft = 999,
                CornerRadiusBottomRight = 999,
                ContentMarginLeft = 10,
                ContentMarginRight = 10,
                ContentMarginTop = 2,
                ContentMarginBottom = 2,
            });
            pillRow.AddChild(pill);

            var pillLbl = new Label
            {
                Text = BugReportUploadHelper.SafeModeBrandPillText,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            pillLbl.AddThemeFontSizeOverride("font_size", 10);
            pillLbl.AddThemeColorOverride("font_color", goldAccent);
            pill.AddChild(pillLbl);

            _safeMsgLbl = new Label
            {
                Text = BugReportUploadHelper.SafeModeTitle,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                CustomMinimumSize = new Vector2(220f, 0f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _safeMsgLbl.AddThemeFontSizeOverride("font_size", 15);
            _safeMsgLbl.AddThemeColorOverride("font_color", goldAccent);
            textCol.AddChild(_safeMsgLbl);

            _safeSubLbl = new Label
            {
                Text = BugReportUploadHelper.FormatSafeModeBannerSubtitle(_safeModeShortSummary),
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                CustomMinimumSize = new Vector2(220f, 0f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _safeSubLbl.AddThemeFontSizeOverride("font_size", 12);
            _safeSubLbl.AddThemeColorOverride("font_color", new Color(1.0f, 0.96f, 0.89f, 0.94f));
            textCol.AddChild(_safeSubLbl);

            _safeStatusLbl = new Label
            {
                Visible = false,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                CustomMinimumSize = new Vector2(220f, 0f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _safeStatusLbl.AddThemeFontSizeOverride("font_size", 12);
            _safeStatusLbl.AddThemeColorOverride("font_color", new Color(0.62f, 0.88f, 0.68f, 1.0f));
            textCol.AddChild(_safeStatusLbl);

            var btnRow = new HBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            btnRow.AddThemeConstantOverride("separation", 8);
            outer.AddChild(btnRow);

            _safeExportBtn = MakePureGodotButton("🐞 Send / Export Mod Crash", isPrimary: true);
            _safeExportBtn.Pressed += () =>
            {
                try
                {
                    BugReportModal.OpenGlobal(
                        BugReportUploadHelper.ReportKindSafeMode,
                        _safeModeShortSummary,
                        dismissRecoveryOnSuccess: false);
                }
                catch { }
            };
            btnRow.AddChild(_safeExportBtn);

            Button openLogsBtn = MakePureGodotButton(BugReportExporter.RevealButtonLabel, isPrimary: false);
            openLogsBtn.Pressed += () =>
            {
                try { if (BugReportExporter.RevealBugReportFolder(Entry.DataDir) && BugReportExporter.IsWorkshopCopyOnly && GodotObject.IsInstanceValid(openLogsBtn)) openLogsBtn.Text = "✅ Copied!"; } catch { }
            };
            btnRow.AddChild(openLogsBtn);

            Button dismissBtn = MakePureGodotButton("Dismiss", isPrimary: false);
            dismissBtn.Pressed += () =>
            {
                if (!_safeModePreviewMode)
                {
                    _safeModeBannerDismissed = true;
                }
                HideSafeModeBanner();
            };
            btnRow.AddChild(dismissBtn);

            _safeLayer.AddChild(_safePanel);
            root.AddChild(_safeLayer);
            return true;
        }
        catch
        {
            _safeLayer = null;
            _safePanel = null;
            return false;
        }
    }

    private static Button MakePureGodotButton(string text, bool isPrimary)
    {
        var btn = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        btn.AddThemeFontSizeOverride("font_size", 12);
        btn.AddThemeColorOverride("font_color", new Color(1.0f, 0.96f, 0.89f, 1.0f));
        btn.AddThemeColorOverride("font_hover_color", new Color(1.0f, 0.98f, 0.92f, 1.0f));

        Color fill = isPrimary
            ? new Color(0.32f, 0.25f, 0.12f, 0.98f)
            : new Color(0.14f, 0.19f, 0.21f, 0.96f);
        Color hoverFill = isPrimary
            ? new Color(0.42f, 0.33f, 0.16f, 0.99f)
            : new Color(0.21f, 0.27f, 0.30f, 0.98f);
        Color border = isPrimary
            ? new Color(0.84f, 0.69f, 0.35f, 0.98f)
            : new Color(0.58f, 0.49f, 0.32f, 0.82f);

        btn.AddThemeStyleboxOverride("normal", MakePureButtonBox(fill, border));
        btn.AddThemeStyleboxOverride("hover", MakePureButtonBox(hoverFill, border));
        btn.AddThemeStyleboxOverride("pressed", MakePureButtonBox(fill.Darkened(0.15f), border));
        return btn;
    }

    private static StyleBoxFlat MakePureButtonBox(Color fill, Color border) => new StyleBoxFlat
    {
        BgColor = fill,
        BorderColor = border,
        BorderWidthLeft = 1,
        BorderWidthTop = 1,
        BorderWidthRight = 1,
        BorderWidthBottom = 1,
        CornerRadiusTopLeft = 5,
        CornerRadiusTopRight = 5,
        CornerRadiusBottomLeft = 5,
        CornerRadiusBottomRight = 5,
        ContentMarginLeft = 10,
        ContentMarginRight = 10,
        ContentMarginTop = 5,
        ContentMarginBottom = 5,
    };

    private static void PositionSafeModeBanner()
    {
        if (_safePanel == null || !GodotObject.IsInstanceValid(_safePanel) || !_safePanel.Visible)
        {
            return;
        }
        Vector2 vpSize = _safeLayer?.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        float maxW = Math.Clamp(vpSize.X - 48f, Math.Min(Sts2ModalShellLayout.TopBannerMinWidth, vpSize.X - 32f), Sts2ModalShellLayout.TopBannerMaxWidth);
        float minW = Math.Min(maxW, 560f);
        _safePanel.CustomMinimumSize = new Vector2(minW, 0f);
        _safePanel.Size = new Vector2(maxW, 0f);
        _safePanel.ResetSize();

        Vector2 sz = _safePanel.GetCombinedMinimumSize();
        UiRectBounds rect = Sts2ModalShellLayout.ComputeTopBannerRect(
            vpSize.X,
            vpSize.Y,
            sz.X,
            sz.Y);
        _safePanel.Size = new Vector2(rect.Width, rect.Height);
        _safePanel.Position = new Vector2(rect.X, rect.Y);
    }

    private static void HandleUnhandledException(Exception? ex, string source, bool isTerminating)
    {
        try
        {
            if (ex == null)
            {
                return;
            }
            BugReportFlightRecorder.RecordException(
                isTerminating ? "unhandled" : "unobserved_task",
                ex);

            bool shouldWriteFile = isTerminating
                ? (Interlocked.Exchange(ref _wroteTerminatingCrash, 1) == 0)
                : (Volatile.Read(ref _wroteTerminatingCrash) == 0);

            if (shouldWriteFile && !string.IsNullOrEmpty(_dataDir))
            {
                BugReportEvent[] events = BugReportFlightRecorder.Buffer.GetEventsSnapshot();
                string report = CrashRecoveryHelper.FormatUnhandledCrashReport(
                    DateTime.UtcNow,
                    _modVersion,
                    _sts2Version,
                    _buildFlavor,
                    source,
                    isTerminating,
                    ex,
                    events);
                CrashRecoveryHelper.WriteCrashReportFile(_dataDir, CrashRecoveryHelper.LastCrashFileName, report);
            }

            if (isTerminating)
            {
                Log.Error($"[CrashRecovery] Unhandled terminating exception ({source}): {ex}");
            }
            else
            {
                Log.Warn($"[CrashRecovery] Unobserved task exception ({source}): {ex.GetType().Name}: {ex.Message}");
            }
        }
        catch { }
    }

#if !WORKSHOP_BUILD
    internal static Rect2? GetRecoveryBannerRectForDevApi()
    {
        try
        {
            if (_recoveryPanel != null && GodotObject.IsInstanceValid(_recoveryPanel) && _recoveryPanel.Visible)
            {
                return new Rect2(_recoveryPanel.GlobalPosition, _recoveryPanel.Size);
            }
        }
        catch { }
        return null;
    }

    internal static Rect2? GetSafeModeBannerRectForDevApi()
    {
        try
        {
            if (_safePanel != null && GodotObject.IsInstanceValid(_safePanel) && _safePanel.Visible)
            {
                return new Rect2(_safePanel.GlobalPosition, _safePanel.Size);
            }
        }
        catch { }
        return null;
    }

    internal static bool ShowRecoveryBannerPreviewForDevApi()
    {
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
        {
            return false;
        }
        _recoveryPreviewMode = true;
        string msg = !string.IsNullOrWhiteSpace(_recoveryBannerText)
            ? _recoveryBannerText
            : CrashRecoveryHelper.FormatRecoveryBannerText(new SessionSentinelInfo
            {
                ModVersion = _modVersion,
                Sts2Version = _sts2Version,
                Act = 1,
                Floor = 4,
                Screen = "Combat",
            });
        ShowRecoveryBanner(tree.Root, msg);
        return IsRecoveryBannerVisible;
    }

    internal static bool ShowSafeModeBannerPreviewForDevApi()
    {
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
        {
            return false;
        }
        _safeModePreviewMode = true;
        string summary = !string.IsNullOrWhiteSpace(_safeModeShortSummary)
            ? _safeModeShortSummary
            : "MissingMethodException: Sample preview boot error (Safe Mode UI test)";
        ShowSafeModeBanner(tree.Root, _modVersion, _sts2Version, summary);
        return IsSafeModeBannerVisible;
    }
#endif
}
