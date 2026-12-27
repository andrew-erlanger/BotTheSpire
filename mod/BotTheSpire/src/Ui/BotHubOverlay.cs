using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.PureCs;
using BotTheSpire.Tutor;
using BotTheSpire.Voice;

namespace BotTheSpire.Ui;

/// <summary>
/// Hand-painted Mega Crit 3-Box Command Center Hub modal opened from the permanent
/// <c>◈ Bot the Spire</c> Main Menu entry.
///
/// Features three distinct elevated horizontal cards plus a dark unboxed 3-model live diagnostics footer:
///   1. <c>⚙ GLOBAL SETTINGS · APPLIES TO ALL RUNS</c> (master top control bar: Live Tutor ON/OFF global default for Vanilla 1P + Co-op + Dojo, Bot Insanity 1–5 segmented selector, All Options ⚙ ▸)
///   2. <c>◈ CO-OP AI SQUAD</c> (New Solo + AI Squad, Host Friends + AI Bots, conditional Saved AI Run resume, native-screen tip)
///   3. <c>🥋 SPIRE DOJO · SOLO RUN + GRANDMASTER AI COACH</c> (isolated 1P training save <c>saved_dojo_run.json</c> with Continue Dojo / New Dojo Run + always-ON Live Tutor + <c>?</c> inline explainer)
///
/// Uses ONLY plain Godot 4 controls on <c>CanvasLayer Layer = 114</c> (zero Control subclassing,
/// <c>FocusMode = None</c> on all buttons, click-outside dark scrim, <c>Esc</c> / <c>✕</c> close,
/// responsive from 1280×800 Steam Deck to 4K desktop, generous corner-safe frayed-modal padding).
/// </summary>
public sealed class BotHubOverlay
{
    public static BotHubOverlay? Instance { get; private set; }

    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly AiSeatCoordinator _coord;

    private readonly Sts2ModalShell _shell;
    private readonly Control _layer;
    private readonly PanelContainer _modal;
    private readonly VBoxContainer _modalVbox;

    // Header
    private readonly Label _titleLbl;
    private readonly Label _subtitleLbl;

    // Native STS2 bottom-left red/black Back button (owned by _shell)
    private readonly Button _backBtn;

    // Card 1 (TOP) — Global Settings (Applies to All Runs)
    private readonly PanelContainer _globalSettingsCard;
    private readonly VBoxContainer _globalSettingsVbox;
    private readonly Label _globalSettingsHeaderLbl;
    private readonly Label _globalFeedbackLbl;
    private readonly HBoxContainer _globalSettingsRow;
    private readonly Button _globalTutorToggleBtn;
    private readonly HBoxContainer _globalTutorGolfRow;
    private readonly Label _globalTutorModeLbl;
    private readonly Button _globalTutorModeBtn;
    private readonly Button _globalGolfMulliganBtn;
    private readonly Button _globalFreeChatBtn;
    private readonly Label _insanityLbl;
    private readonly HBoxContainer _insanitySegRow;
    private readonly Button[] _insanityBtns = new Button[5];
    private readonly Button _allOptionsBtn;

    // Card 2 (MIDDLE) — Co-op AI Squad
    private readonly PanelContainer _coopSectionCard;
    private readonly VBoxContainer _coopSectionVbox;
    private readonly Label _coopHeaderLbl;
    private readonly PanelContainer _tipBanner;
    private readonly Label _tipLbl;
    private readonly PanelContainer _savedRunCard;
    private readonly Label _savedRunSummaryLbl;
    private readonly Button _continueSavedBtn;
    private readonly Button _newSoloBtn;
    private readonly Button _hostFriendsBtn;
    private readonly PanelContainer _coopOverwriteBar;
    private readonly Label _coopOverwriteLbl;
    private readonly Button _coopOverwriteCancelBtn;

    // Card 3 (BOTTOM) — Spire Dojo (Solo Run + Grandmaster AI Coach, isolated saved_dojo_run.json)
    private readonly PanelContainer _dojoCard;
    private readonly VBoxContainer _dojoVbox;
    private readonly Label _dojoHeaderLbl;
    private readonly Label _dojoSubtitleLbl;
    private readonly HBoxContainer _dojoCoachRow;
    private readonly Label _dojoCoachModeLbl;
    private readonly Button _dojoCoachModeBtn;
    private readonly Button _dojoCoachMulliganBtn;
    private readonly PanelContainer _dojoSavedRunCard;
    private readonly Label _dojoSavedRunSummaryLbl;
    private readonly Button _continueDojoBtn;
    private readonly MarginContainer _dojoCtaPad;
    private readonly HBoxContainer _dojoCtaRow;
    private readonly Button _playTutorBtn;
    private readonly Button _dojoInfoBtn;
    private readonly PanelContainer _dojoOverwriteBar;
    private readonly Label _dojoOverwriteLbl;
    private readonly Button _dojoOverwriteCancelBtn;
    private readonly PanelContainer _explainerCard;
    private readonly Label _explainerBodyLbl;
    private readonly Label _explainerModelsLbl;
    private readonly Button _explainerGotItBtn;

    // Inline feedback
    private readonly Label _statusLbl;

    // Footer Strip: Compact 3-Model Live Diagnostics + 1-click Film Room gallery trigger
    private readonly ColorRect _diagDivider;
    private readonly PanelContainer _diagCard;
    private readonly HBoxContainer _diagRow;
    private readonly Label _diagModelsLineLbl;
    private readonly Label _diagDetailLineLbl;
    private readonly Button _filmRoomBtn;
    private readonly Button _shinigamiBtn;

    private bool _dojoOnlyMode;
    private bool _resuming;
    private bool _resumingDojo;
    private bool _confirmNewSoloOverwrite;
    private bool _confirmDojoOverwrite;
    private bool _fontsAppliedOnce;
    private float _uiScale = 1.0f;
    private Vector2 _lastViewportSize;
    private ulong _lastDiagRefreshMs;
    private AiSavedRunSummary? _cachedSave;
    private DojoSavedRunSummary? _cachedDojoSave;

    public bool IsVisible => GodotObject.IsInstanceValid(_modal) && _modal.Visible;

    public BotHubOverlay(Node root, Config cfg, string configPath, AiSeatCoordinator coord)
    {
        Instance = this;
        _cfg = cfg;
        _configPath = configPath;
        _coord = coord;
        Sts2Theme.EnsureFontsLoaded();

        _shell = new Sts2ModalShell(root, new Sts2ModalShellOptions
        {
            LayerName = "BotTheSpireCommandCenter",
            Layer = Sts2ModalShellLayout.LayerBotHubModal,
            ScrimName = "BotTheSpireCommandCenterScrim",
            BackButtonName = "BotTheSpireCommandCenterBackButton",
            BackButtonTooltip = "Return to Main Menu (Esc)",
            ScrimClickDismisses = true,
            OnDismiss = Close,
        });
        _layer = _shell.Layer;
        _modal = _shell.Modal;
        _backBtn = _shell.DismissButton;

        _modalVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _modalVbox.AddThemeConstantOverride("separation", 8);
        _modal.AddChild(_modalVbox);

        // ---- 1. Header Row ----
        HBoxContainer headerRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        headerRow.AddThemeConstantOverride("separation", 10);
        _modalVbox.AddChild(headerRow);

        VBoxContainer titleCol = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        titleCol.AddThemeConstantOverride("separation", 1);
        headerRow.AddChild(titleCol);

        _titleLbl = new Label
        {
            Text = "BOT THE SPIRE",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        titleCol.AddChild(_titleLbl);

        _subtitleLbl = new Label
        {
            Text = "GLOBAL SETTINGS · CO-OP AI SQUAD · DOJO",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        titleCol.AddChild(_subtitleLbl);

        // ---- 2. CARD 1 (TOP) — ⚙ GLOBAL SETTINGS · APPLIES TO ALL RUNS ----
        _globalSettingsCard = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _globalSettingsVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _globalSettingsVbox.AddThemeConstantOverride("separation", 6);
        _globalSettingsCard.AddChild(_globalSettingsVbox);
        _modalVbox.AddChild(_globalSettingsCard);

        HBoxContainer globalHeaderRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        globalHeaderRow.AddThemeConstantOverride("separation", 8);
        _globalSettingsVbox.AddChild(globalHeaderRow);

        _globalSettingsHeaderLbl = new Label
        {
            Text = "⚙ GLOBAL SETTINGS · APPLIES TO ALL RUNS",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        globalHeaderRow.AddChild(_globalSettingsHeaderLbl);

        _globalFeedbackLbl = new Label
        {
            Text = "",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        globalHeaderRow.AddChild(_globalFeedbackLbl);

        _globalSettingsRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _globalSettingsRow.AddThemeConstantOverride("separation", 8);
        _globalSettingsVbox.AddChild(_globalSettingsRow);

        _globalTutorToggleBtn = new Button
        {
            Text = "🎓 Live Tutor: OFF",
            TooltipText = "Global Live Tutor default for Vanilla Singleplayer, Co-op AI Squad & Spire Dojo (bots stay 100% out of Vanilla Singleplayer; Spire Dojo always enables Live Tutor).",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _globalTutorToggleBtn.Pressed += OnGlobalTutorTogglePressed;
        _globalSettingsRow.AddChild(_globalTutorToggleBtn);

        HBoxContainer insanityWrap = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        insanityWrap.AddThemeConstantOverride("separation", 5);
        _globalSettingsRow.AddChild(insanityWrap);

        _insanityLbl = new Label
        {
            Text = "Banter:",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        insanityWrap.AddChild(_insanityLbl);

        _insanitySegRow = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _insanitySegRow.AddThemeConstantOverride("separation", 3);
        insanityWrap.AddChild(_insanitySegRow);

        for (int i = 0; i < 5; i++)
        {
            int level = Config.BotInsanityMin + i;
            Button btn = new Button
            {
                Text = level.ToString(),
                TooltipText = $"{BotInsanityDisplay.FormatBadge(level)} — {Config.FormatBotInsanityTooltip(level)}",
                FocusMode = Control.FocusModeEnum.None,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            };
            btn.Pressed += () => OnGlobalInsanitySelected(level);
            _insanityBtns[i] = btn;
            _insanitySegRow.AddChild(btn);
        }

        _allOptionsBtn = new Button
        {
            Text = "All Options ⚙ ▸",
            TooltipText = "Open the full 5-tab Mod Options menu (F5)",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _allOptionsBtn.Pressed += () =>
        {
            Close();
            Entry.OptionsOverlay?.Open();
        };
        _globalSettingsRow.AddChild(_allOptionsBtn);

        // Compact Tutor Mode sub-row inside Global Settings: [Tutor Mode: Live / ⛳ Golf] [☐ Mulligan on Blunder]
        _globalTutorGolfRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _globalTutorGolfRow.AddThemeConstantOverride("separation", 8);
        _globalSettingsVbox.AddChild(_globalTutorGolfRow);

        _globalTutorModeLbl = new Label
        {
            Text = "Tutor Mode:",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _globalTutorGolfRow.AddChild(_globalTutorModeLbl);

        _globalTutorModeBtn = new Button
        {
            Text = "Live",
            TooltipText = "Switch Tutor Mode: Live (pre-move % boxes & whispers) ↔ ⛳ Golf (100% blind pre-move + Chess.com-style post-move grades & Run Accuracy %).",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _globalTutorModeBtn.Pressed += OnGlobalTutorPlayModeTogglePressed;
        _globalTutorGolfRow.AddChild(_globalTutorModeBtn);

        _globalGolfMulliganBtn = new Button
        {
            Text = "☐ Mulligan on Blunder",
            TooltipText = "In ⛳ Golf Mode: stay 100% blind on good moves and pause ONLY right before ?? blunders to offer [↺ Take Back] or [Play Anyway].",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _globalGolfMulliganBtn.Pressed += OnGlobalGolfMulliganTogglePressed;
        _globalTutorGolfRow.AddChild(_globalGolfMulliganBtn);

        // Compact Experimental Free-Text Chat Box toggle inside Global Settings (OFF by default)
        HBoxContainer experimentalRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        experimentalRow.AddThemeConstantOverride("separation", 8);
        _globalSettingsVbox.AddChild(experimentalRow);

        _globalFreeChatBtn = new Button
        {
            Text = "☐ Experimental: Free-Text Chat Box [Enter]",
            TooltipText = "Enable the bottom-left 💬 Talk [Enter] free-text chat box (OFF by default — best for power users / BYO-LLM). ⚡ [C] Quick-Ping Wheel & ▶ Go! stay always available.",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _globalFreeChatBtn.Pressed += OnGlobalFreeChatTogglePressed;
        experimentalRow.AddChild(_globalFreeChatBtn);

        // ---- 3. CARD 2 (MIDDLE) — ◈ CO-OP AI SQUAD ----
        _coopSectionCard = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _coopSectionVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _coopSectionVbox.AddThemeConstantOverride("separation", 6);
        _coopSectionCard.AddChild(_coopSectionVbox);
        _modalVbox.AddChild(_coopSectionCard);

        _coopHeaderLbl = new Label
        {
            Text = "🤖 AI TEAMMATES IN SINGLEPLAYER & MULTIPLAYER",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _coopSectionVbox.AddChild(_coopHeaderLbl);

        // Subtle teaching tip banner
        _tipBanner = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _tipLbl = new Label
        {
            Text = "Pick Singleplayer or Multiplayer → Host (Standard, Dread & Custom) to add 1–3 AI teammates directly in the lobby.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _tipBanner.AddChild(_tipLbl);
        _coopSectionVbox.AddChild(_tipBanner);

        // Conditional Saved AI Run Card (shown ONLY when AiPartyRun.HasSavedAiRun() is true!)
        _savedRunCard = new PanelContainer
        {
            Visible = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        VBoxContainer savedVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        savedVbox.AddThemeConstantOverride("separation", 5);
        _savedRunCard.AddChild(savedVbox);

        _savedRunSummaryLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        savedVbox.AddChild(_savedRunSummaryLbl);

        _continueSavedBtn = new Button
        {
            Text = "▶ Continue Saved AI Run",
            TooltipText = "Resume your auto-saved Solo + AI Squad co-op run exactly where you left off",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
        };
        _continueSavedBtn.Pressed += OnContinueSavedPressed;
        savedVbox.AddChild(_continueSavedBtn);
        _coopSectionVbox.AddChild(_savedRunCard);

        // Duplicate Solo/Host launchers hidden in the unified menu flow so Singleplayer & Multiplayer
        // remain the single un-confusing homes for AI teammates (kept alive for legacy DevApi calls).
        HBoxContainer playRow = new HBoxContainer
        {
            Visible = UnifiedMenuFlowHelper.ShouldShowDuplicateHubLaunchers(),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        playRow.AddThemeConstantOverride("separation", 9);
        _coopSectionVbox.AddChild(playRow);

        _newSoloBtn = new Button
        {
            Text = "⚔️ New Solo + AI Squad",
            TooltipText = "Open Character Select with your AI bot squad staged and ready for a new run",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
        };
        _newSoloBtn.Pressed += OnNewSoloPressed;
        playRow.AddChild(_newSoloBtn);

        _hostFriendsBtn = new Button
        {
            Text = "👥 Host Friends + AI Bots",
            TooltipText = "Open STS2's native Multiplayer → Host lobby to invite Steam friends and fill seats with AI bots",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
        };
        _hostFriendsBtn.Pressed += OnHostFriendsPressed;
        playRow.AddChild(_hostFriendsBtn);

        // Inline 2-click Save Overwrite Confirm for New Solo + AI Squad (hidden until needed)
        _coopOverwriteBar = new PanelContainer
        {
            Visible = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        HBoxContainer coopWarnRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        coopWarnRow.AddThemeConstantOverride("separation", 8);
        _coopOverwriteBar.AddChild(coopWarnRow);

        _coopOverwriteLbl = new Label
        {
            Text = "⚠ Replaces saved AI Squad run — Click again to Start New",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        coopWarnRow.AddChild(_coopOverwriteLbl);

        _coopOverwriteCancelBtn = new Button
        {
            Text = "Cancel",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _coopOverwriteCancelBtn.Pressed += ClearOverwriteConfirms;
        coopWarnRow.AddChild(_coopOverwriteCancelBtn);
        _coopSectionVbox.AddChild(_coopOverwriteBar);

        // ---- 4. CARD 3 (BOTTOM) — 🥋 SPIRE DOJO · SOLO RUN + GRANDMASTER AI COACH ----
        _dojoCard = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dojoVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _dojoVbox.AddThemeConstantOverride("separation", 6);
        _dojoCard.AddChild(_dojoVbox);
        _modalVbox.AddChild(_dojoCard);

        _dojoHeaderLbl = new Label
        {
            Text = "DOJO · SOLO RUN + GRANDMASTER AI COACH",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dojoVbox.AddChild(_dojoHeaderLbl);

        _dojoSubtitleLbl = new Label
        {
            Text = "Solo Run + Grandmaster AI Coach — Live Hints, Golf Review & Interactive Map Pathing",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dojoVbox.AddChild(_dojoSubtitleLbl);

        // Compact Coach Mode strip shown ONLY in the dedicated Main Menu "Dojo" modal
        _dojoCoachRow = new HBoxContainer
        {
            Visible = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dojoCoachRow.AddThemeConstantOverride("separation", 8);
        _dojoVbox.AddChild(_dojoCoachRow);

        _dojoCoachModeLbl = new Label
        {
            Text = "Coach Mode:",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dojoCoachRow.AddChild(_dojoCoachModeLbl);

        _dojoCoachModeBtn = new Button
        {
            Text = "Live",
            TooltipText = "Switch Dojo Coach Mode: Live (pre-move % boxes & whispers) ↔ Golf (100% blind pre-move + post-move grades & Run Accuracy %).",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _dojoCoachModeBtn.Pressed += OnGlobalTutorPlayModeTogglePressed;
        _dojoCoachRow.AddChild(_dojoCoachModeBtn);

        _dojoCoachMulliganBtn = new Button
        {
            Text = "☐ Mulligan on Blunder",
            TooltipText = "In Golf Mode: stay 100% blind on good moves and pause ONLY right before ?? blunders to offer [↺ Take Back] or [Play Anyway].",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _dojoCoachMulliganBtn.Pressed += OnGlobalGolfMulliganTogglePressed;
        _dojoCoachRow.AddChild(_dojoCoachMulliganBtn);

        // Conditional Saved Dojo Run Card (shown ONLY when SpireDojoRun.HasSavedDojoRun() is true!)
        _dojoSavedRunCard = new PanelContainer
        {
            Visible = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        VBoxContainer dojoSavedVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        dojoSavedVbox.AddThemeConstantOverride("separation", 5);
        _dojoSavedRunCard.AddChild(dojoSavedVbox);

        _dojoSavedRunSummaryLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        dojoSavedVbox.AddChild(_dojoSavedRunSummaryLbl);

        _continueDojoBtn = new Button
        {
            Text = "▶ Continue Dojo",
            TooltipText = "Resume your isolated Spire Dojo training run (never touches your Vanilla Singleplayer save!)",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
        };
        _continueDojoBtn.Pressed += OnContinueDojoPressed;
        dojoSavedVbox.AddChild(_continueDojoBtn);
        _dojoVbox.AddChild(_dojoSavedRunCard);

        // Primary 1-click New Dojo Run CTA + crisp rounded [?] info button (padded so banner frayed edges never clip)
        _dojoCtaPad = new MarginContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dojoVbox.AddChild(_dojoCtaPad);

        _dojoCtaRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dojoCtaRow.AddThemeConstantOverride("separation", 12);
        _dojoCtaPad.AddChild(_dojoCtaRow);

        _playTutorBtn = new Button
        {
            Text = "New Dojo Run",
            TooltipText = "Open Character Select for an isolated 1P Dojo training run with Live Tutor always ON — uses its own saved_dojo_run.json so your Vanilla Singleplayer save stays 100% safe!",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            FocusMode = Control.FocusModeEnum.None,
        };
        _playTutorBtn.Pressed += OnPlayWithLiveTutorPressed;
        _dojoCtaRow.AddChild(_playTutorBtn);

        _dojoInfoBtn = new Button
        {
            Text = "?",
            TooltipText = "How Spire Dojo & Live Tutor work",
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            FocusMode = Control.FocusModeEnum.None,
        };
        _dojoInfoBtn.Pressed += OnToggleDojoExplainerPressed;
        _dojoCtaRow.AddChild(_dojoInfoBtn);

        // Inline 2-click Save Overwrite Confirm for Spire Dojo vs existing saved_dojo_run.json (NEVER touches Vanilla 1P save!)
        _dojoOverwriteBar = new PanelContainer
        {
            Visible = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        HBoxContainer dojoWarnRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        dojoWarnRow.AddThemeConstantOverride("separation", 8);
        _dojoOverwriteBar.AddChild(dojoWarnRow);

        _dojoOverwriteLbl = new Label
        {
            Text = "⚠ Replaces saved Spire Dojo run (Vanilla 1P save stays safe) — Click again to Start New",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        dojoWarnRow.AddChild(_dojoOverwriteLbl);

        _dojoOverwriteCancelBtn = new Button
        {
            Text = "Cancel",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _dojoOverwriteCancelBtn.Pressed += ClearOverwriteConfirms;
        dojoWarnRow.AddChild(_dojoOverwriteCancelBtn);
        _dojoVbox.AddChild(_dojoOverwriteBar);

        // Collapsible hand-painted Spire Dojo Explainer Sub-Card (toggled by [?])
        _explainerCard = new PanelContainer
        {
            Visible = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        VBoxContainer expVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        expVbox.AddThemeConstantOverride("separation", 6);
        _explainerCard.AddChild(expVbox);

        _explainerBodyLbl = new Label
        {
            Text = "Train solo in an isolated Dojo save slot (never touches your Vanilla 1P save!). Live Tutor stays silent while you play — pausing right before big blunders (-5%+ Win Rate) to show Your Move vs. Grandmaster Pick + Why. Press [H] anytime for hints, try ⛳ Golf Mode for blind post-move grading, or circle map nodes for Interactive Map Pathing!",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        expVbox.AddChild(_explainerBodyLbl);

        HBoxContainer expFootRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        expFootRow.AddThemeConstantOverride("separation", 8);
        expVbox.AddChild(expFootRow);

        _explainerModelsLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        expFootRow.AddChild(_explainerModelsLbl);
        RefreshDojoExplainerFooter();

        _explainerGotItBtn = new Button
        {
            Text = "Got It",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _explainerGotItBtn.Pressed += () => SetExplainerVisible(false);
        expFootRow.AddChild(_explainerGotItBtn);
        _dojoVbox.AddChild(_explainerCard);

        // Status Feedback (only shown when non-empty)
        _statusLbl = new Label
        {
            Text = "",
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _modalVbox.AddChild(_statusLbl);

        // Divider above Footer Diagnostics Strip
        _diagDivider = new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0, 1),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _modalVbox.AddChild(_diagDivider);

        // ---- 5. Compact 3-Model Live Diagnostics Footer Strip + 1-click Film Room Button ----
        _diagCard = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _diagRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _diagRow.AddThemeConstantOverride("separation", 10);
        _diagCard.AddChild(_diagRow);

        VBoxContainer diagVbox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        diagVbox.AddThemeConstantOverride("separation", 2);
        _diagRow.AddChild(diagVbox);

        _diagModelsLineLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        diagVbox.AddChild(_diagModelsLineLbl);

        _diagDetailLineLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        diagVbox.AddChild(_diagDetailLineLbl);

        _filmRoomBtn = new Button
        {
            Text = "🎬 Film Room",
            TooltipText = "Preview & save all 5 Film Room Fumble Cards (A–E) anytime — also Shift+F9",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _filmRoomBtn.Pressed += () =>
        {
            Close();
            Entry.OpenFilmRoomQuickPreview(toggleIfShowing: false);
        };
        _diagRow.AddChild(_filmRoomBtn);

        _shinigamiBtn = new Button
        {
            Text = ShinigamiButtonText(),
            TooltipText = "👁 Shinigami Eyes — live neural glass-box HUD (attention web, 51-bin value read, bot moods)." + (HotkeyPolicy.NormalizeOptionalHotkey(_cfg.ShinigamiToggleHotkey) is { Length: > 0 } eyesHk ? $" Also {eyesHk}." : ""),
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _shinigamiBtn.Pressed += () =>
        {
            if (Entry.Shinigami != null) Entry.Shinigami.Toggle("BotHub");
            else
            {
                _cfg.ShinigamiMode = !_cfg.ShinigamiMode;
                BotTheSpire.Telemetry.ShinigamiTelemetryHub.CaptureEnabled = _cfg.ShinigamiMode;
                _cfg.Save(_configPath);
            }
            _shinigamiBtn.Text = ShinigamiButtonText();
            _globalFeedbackLbl.Text = $"✓ 👁 Shinigami Eyes: {(_cfg.ShinigamiMode ? "ON" : "OFF")}";
        };
        _diagRow.AddChild(_shinigamiBtn);
        _modalVbox.AddChild(_diagCard);

        ApplyChromeScale(GetViewportSize());
        Sts2Theme.MarkSubtleHint(_subtitleLbl);
        Sts2Theme.MarkSubtleHint(_globalFeedbackLbl);
        Sts2Theme.MarkSubtleHint(_explainerModelsLbl);
        Sts2Theme.MarkSubtleHint(_diagModelsLineLbl);
        Sts2Theme.MarkSubtleHint(_diagDetailLineLbl);
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        Vector2 vp = GetViewportSize();
        ApplyChromeScale(vp);
        if (IsVisible)
        {
            RefreshDynamicContent();
            CenterModal(vp);
        }
    }

    public void Open() => OpenInternal(dojoOnly: false);

    /// <summary>
    /// Opens the clean, focused <c>DOJO</c> modal (Continue Dojo, New Dojo Run, Coach Mode: Live/Golf,
    /// Mulligan on Blunder, and <c>?</c> explainer) without the full 3-box BotTheSpire Hub clutter.
    /// Launched by the Main Menu <c>Dojo</c> button; BotTheSpire settings live under the Main Menu
    /// <c>BotTheSpire vX.Y.Z</c> icon badge (<c>F5</c>).
    /// </summary>
    public void OpenDojo() => OpenInternal(dojoOnly: true);

    private void OpenInternal(bool dojoOnly)
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        Sts2Theme.EnsureFontsLoaded();
        Entry.Comms?.CloseAll();
        Entry.OptionsOverlay?.Close();
        NativeLobbyBotPanel.Instance?.ClosePopoversExternal();

        _dojoOnlyMode = dojoOnly;
        ApplyModeVisibility();

        _resuming = false;
        _resumingDojo = false;
        _explainerCard.Visible = false;
        ResetOverwriteConfirmsInternal();
        SetStatus("");
        _globalFeedbackLbl.Text = "";

        Vector2 vp = GetViewportSize();
        ApplyChromeScale(vp);
        RefreshDynamicContent();
        _shell.ResetEscapeEdge();
        _shell.Show(vp);
        CenterModal(vp);
        Callable.From(() => CenterModal(GetViewportSize())).CallDeferred();
    }

    private void ApplyModeVisibility()
    {
        bool dojo = _dojoOnlyMode;
        if (GodotObject.IsInstanceValid(_titleLbl))
        {
            _titleLbl.Text = dojo ? "DOJO" : "BOT THE SPIRE";
        }
        if (GodotObject.IsInstanceValid(_subtitleLbl))
        {
            _subtitleLbl.Text = dojo
                ? "SOLO TRAINING · GRANDMASTER AI COACH"
                : "GLOBAL SETTINGS · CO-OP AI SQUAD · DOJO";
        }
        if (GodotObject.IsInstanceValid(_globalSettingsCard)) _globalSettingsCard.Visible = !dojo;
        if (GodotObject.IsInstanceValid(_coopSectionCard)) _coopSectionCard.Visible = !dojo;
        if (GodotObject.IsInstanceValid(_dojoCard)) _dojoCard.Visible = true;
        if (GodotObject.IsInstanceValid(_dojoHeaderLbl)) _dojoHeaderLbl.Visible = !dojo;
        if (GodotObject.IsInstanceValid(_dojoCoachRow)) _dojoCoachRow.Visible = dojo;
        if (GodotObject.IsInstanceValid(_diagDivider)) _diagDivider.Visible = !dojo;
        if (GodotObject.IsInstanceValid(_diagCard)) _diagCard.Visible = !dojo;
    }

    public void Close()
    {
        ResetOverwriteConfirmsInternal();
        _shell.Hide();
    }

    public void Toggle()
    {
        if (IsVisible) Close();
        else Open();
    }

    public void RefreshIfVisible()
    {
        if (!IsVisible) return;
        RefreshDynamicContent();
        CenterModal(GetViewportSize());
    }

    public void Tick()
    {
        bool escEdge = _shell.PollEscapeEdge();

        if (!IsVisible) return;

        _shell.TickAnimation();

        // Auto-close cleanly if a run starts
        if (RunManager.Instance != null && RunManager.Instance.IsInProgress)
        {
            Close();
            return;
        }

        if (escEdge)
        {
            if (_confirmNewSoloOverwrite || _confirmDojoOverwrite)
            {
                ClearOverwriteConfirms();
            }
            else if (_explainerCard.Visible)
            {
                SetExplainerVisible(false);
            }
            else
            {
                Close();
            }
            return;
        }

        Vector2 vp = GetViewportSize();
        float desiredScale = Sts2Theme.GetUiScale(vp);
        if (!_fontsAppliedOnce && Sts2Theme.BodyFont != null)
        {
            _fontsAppliedOnce = true;
            ApplyChromeScale(vp);
            RefreshDynamicContent();
            CenterModal(vp);
        }
        else if (vp != _lastViewportSize || Math.Abs(desiredScale - _uiScale) > 0.01f)
        {
            ApplyChromeScale(vp);
            RefreshDynamicContent();
            CenterModal(vp);
        }

        ulong now = Time.GetTicksMsec();
        if (now - _lastDiagRefreshMs >= 1000UL)
        {
            _lastDiagRefreshMs = now;
            RefreshDiagnosticsFooter();
        }
    }

    // =========================================================================
    //  ACTIONS
    // =========================================================================

    private void ResetOverwriteConfirmsInternal()
    {
        _confirmNewSoloOverwrite = false;
        _confirmDojoOverwrite = false;
        if (GodotObject.IsInstanceValid(_coopOverwriteBar)) _coopOverwriteBar.Visible = false;
        if (GodotObject.IsInstanceValid(_dojoOverwriteBar)) _dojoOverwriteBar.Visible = false;
        if (GodotObject.IsInstanceValid(_newSoloBtn)) _newSoloBtn.Text = "⚔️ New Solo + AI Squad";
        if (GodotObject.IsInstanceValid(_playTutorBtn)) _playTutorBtn.Text = "New Dojo Run";
    }

    private void ClearOverwriteConfirms()
    {
        ResetOverwriteConfirmsInternal();
        Vector2 vp = GetViewportSize();
        CenterModal(vp);
        Callable.From(() => CenterModal(GetViewportSize())).CallDeferred();
    }

    private void OnContinueSavedPressed()
    {
        if (_resuming || _resumingDojo) return;
        ResetOverwriteConfirmsInternal();
        TutorWhatIfController.ClearPendingDojoTutor();
        _resuming = true;
        _continueSavedBtn.Disabled = true;
        _continueSavedBtn.Text = "Resuming Saved AI Run...";
        SetStatus("Loading saved AI squad run...");
        _ = ContinueSavedRunFlowAsync();
    }

    private void OnContinueDojoPressed()
    {
        if (_resuming || _resumingDojo) return;
        ResetOverwriteConfirmsInternal();
        _resumingDojo = true;
        _continueDojoBtn.Disabled = true;
        _continueDojoBtn.Text = "Resuming Dojo Run...";
        SetStatus("Loading isolated Spire Dojo run...");
        _ = ContinueDojoRunFlowAsync();
    }

    private async Task ContinueDojoRunFlowAsync()
    {
        try
        {
            string? err = await SpireDojoRun.ContinueSavedRunAsync();
            Callable.From(() =>
            {
                _resumingDojo = false;
                if (string.IsNullOrEmpty(err))
                {
                    Close();
                }
                else
                {
                    SetStatus($"Could not resume Dojo: {err}");
                    RefreshDynamicContent();
                    CenterModal(GetViewportSize());
                }
            }).CallDeferred();
        }
        catch (Exception ex)
        {
            Callable.From(() =>
            {
                _resumingDojo = false;
                SetStatus($"Dojo resume error: {ex.Message}");
                RefreshDynamicContent();
                CenterModal(GetViewportSize());
            }).CallDeferred();
        }
    }

    private async Task ContinueSavedRunFlowAsync()
    {
        try
        {
            string? err = await AiPartyRun.ContinueSavedRunAsync();
            Callable.From(() =>
            {
                _resuming = false;
                if (string.IsNullOrEmpty(err))
                {
                    Close();
                }
                else
                {
                    SetStatus($"Could not resume: {err}");
                    RefreshDynamicContent();
                    CenterModal(GetViewportSize());
                }
            }).CallDeferred();
        }
        catch (Exception ex)
        {
            Callable.From(() =>
            {
                _resuming = false;
                SetStatus($"Resume error: {ex.Message}");
                RefreshDynamicContent();
                CenterModal(GetViewportSize());
            }).CallDeferred();
        }
    }

    private void OnNewSoloPressed()
    {
        if (AiPartyRun.HasSavedAiRun() && !_confirmNewSoloOverwrite)
        {
            ResetOverwriteConfirmsInternal();
            _confirmNewSoloOverwrite = true;
            _coopOverwriteBar.Visible = true;
            _newSoloBtn.Text = "⚠ Confirm Start New";
            Vector2 vp = GetViewportSize();
            CenterModal(vp);
            Callable.From(() => CenterModal(GetViewportSize())).CallDeferred();
            return;
        }

        ResetOverwriteConfirmsInternal();
        TutorWhatIfController.ClearPendingDojoTutor();
        Close();
        if (!NativeLobbyBotPanel.OpenSoloWithBotsLobby())
        {
            Open();
            SetStatus("Return to the Main Menu to start a new Co-op run.");
            CenterModal(GetViewportSize());
        }
    }

    private void OnHostFriendsPressed()
    {
        ResetOverwriteConfirmsInternal();
        TutorWhatIfController.ClearPendingDojoTutor();
        Close();
        if (!HybridHostBridge.OpenMultiplayerHostMenu())
        {
            Open();
            SetStatus("Return to the Main Menu to open Multiplayer → Host.");
            CenterModal(GetViewportSize());
        }
    }

    private void OnPlayWithLiveTutorPressed()
    {
        if (SpireDojoRun.HasSavedDojoRun() && !_confirmDojoOverwrite)
        {
            ResetOverwriteConfirmsInternal();
            _confirmDojoOverwrite = true;
            _dojoOverwriteBar.Visible = true;
            _playTutorBtn.Text = "⚠ Confirm New Dojo Run";
            Vector2 vp = GetViewportSize();
            CenterModal(vp);
            Callable.From(() => CenterModal(GetViewportSize())).CallDeferred();
            return;
        }

        ResetOverwriteConfirmsInternal();
        // Shadow Live Tutor ON for this Spire Dojo run ONLY — never mutate global Config.TutorWhatIfMode!
        TutorWhatIfController.StagePendingDojoTutor();

        Close();
        if (!NativeLobbyBotPanel.OpenSoloDojoLobby())
        {
            TutorWhatIfController.ClearPendingDojoTutor();
            OpenInternal(_dojoOnlyMode);
            SetStatus("Return to the Main Menu to open Dojo.");
            RefreshGlobalTutorButton();
            CenterModal(GetViewportSize());
        }
    }

    private void OnToggleDojoExplainerPressed()
    {
        SetExplainerVisible(!_explainerCard.Visible);
    }

    private void SetExplainerVisible(bool visible)
    {
        if (visible)
        {
            RefreshDojoExplainerFooter();
        }
        _explainerCard.Visible = visible;
        RefreshDojoInfoButton();
        Vector2 vp = GetViewportSize();
        CenterModal(vp);
        Callable.From(() => CenterModal(GetViewportSize())).CallDeferred();
    }

    private void OnGlobalTutorTogglePressed()
    {
        _cfg.TutorWhatIfMode = !_cfg.TutorWhatIfMode;
        TutorWhatIfController.OnGlobalTutorSettingChanged();
        _cfg.Save(_configPath);
        Entry.Overlay?.RefreshFromExternalConfig();
        NativeLobbyBotPanel.Instance?.RefreshNow();
        RefreshGlobalTutorButton();
        _globalFeedbackLbl.Text = $"✓ Live Tutor: {(_cfg.TutorWhatIfMode ? "ON" : "OFF")}";
        CenterModal(GetViewportSize());
    }

    private void OnGlobalTutorPlayModeTogglePressed()
    {
        _cfg.TutorPlayMode = _cfg.TutorPlayMode == TutorPlayMode.Golf
            ? TutorPlayMode.Live
            : TutorPlayMode.Golf;
        _cfg.Save(_configPath);
        Entry.TutorController?.OnPlayModeChanged();
        Entry.Overlay?.RefreshFromExternalConfig();
        RefreshGlobalTutorModeControls();
        _globalFeedbackLbl.Text = $"✓ Tutor Mode: {Config.FormatTutorPlayModeLabel(_cfg.TutorPlayMode)}";
        CenterModal(GetViewportSize());
    }

    private void OnGlobalGolfMulliganTogglePressed()
    {
        _cfg.GolfMulliganOnBlunder = !_cfg.GolfMulliganOnBlunder;
        _cfg.Save(_configPath);
        Entry.TutorController?.OnPlayModeChanged();
        Entry.Overlay?.RefreshFromExternalConfig();
        RefreshGlobalTutorModeControls();
        _globalFeedbackLbl.Text = $"✓ Mulligan on Blunder: {(_cfg.GolfMulliganOnBlunder ? "ON" : "OFF")}";
        CenterModal(GetViewportSize());
    }

    private void OnGlobalFreeChatTogglePressed()
    {
        _cfg.EnableFreeChatBox = !_cfg.EnableFreeChatBox;
        _cfg.Save(_configPath);
        if (!_cfg.EnableFreeChatBox) Entry.Comms?.CloseAll();
        RefreshGlobalFreeChatToggle();
        _globalFeedbackLbl.Text = $"✓ Free-Text Chat Box [Enter]: {(_cfg.EnableFreeChatBox ? "ON" : "OFF")}";
        CenterModal(GetViewportSize());
    }

    public void RefreshGlobalFreeChatToggle()
    {
        if (!GodotObject.IsInstanceValid(_globalFreeChatBtn)) return;
        float s = _uiScale;
        bool on = _cfg.EnableFreeChatBox;
        _globalFreeChatBtn.Text = on
            ? "☑ Experimental: Free-Text Chat Box [Enter]"
            : "☐ Experimental: Free-Text Chat Box [Enter]";
        Sts2Theme.StyleButton(
            _globalFreeChatBtn,
            fontSize: Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true),
            accentBorder: on ? Sts2Theme.EmeraldOk : Sts2Theme.BrassDim,
            textColor: on ? Sts2Theme.GoldText : Sts2Theme.MutedParchment,
            primary: on,
            allowFocus: false,
            padH: 10,
            padV: 3,
            radius: 7);
    }

    private void OnGlobalInsanitySelected(int level)
    {
        int norm = Config.NormalizeBotInsanityLevel(level);
        _cfg.BotInsanityLevel = norm;
        _cfg.Save(_configPath);
        Entry.Overlay?.RefreshFromExternalConfig();
        NativeLobbyBotPanel.Instance?.RefreshNow();
        RefreshGlobalInsanityButtons();
        _globalFeedbackLbl.Text = $"✓ {Config.FormatBotInsanityLabel(norm)}";
        CenterModal(GetViewportSize());
    }

    // =========================================================================
    //  REFRESH & STYLING
    // =========================================================================

    private string ShinigamiButtonText() => _cfg.ShinigamiMode ? "👁 Shinigami: ON" : "👁 Shinigami: OFF";

    private void RefreshDynamicContent()
    {
        if (GodotObject.IsInstanceValid(_shinigamiBtn)) _shinigamiBtn.Text = ShinigamiButtonText();
        _cachedSave = AiPartyRun.HasSavedAiRun() ? AiPartyRun.TryPeekSavedRun() : null;
        bool hasSave = _cachedSave != null;
        _savedRunCard.Visible = hasSave;
        if (hasSave)
        {
            AiSavedRunSummary sv = _cachedSave!;
            string asc = sv.IsDread ? $" · ☠ Dread A{sv.Ascension}" : (sv.Ascension > 0 ? $" · A{sv.Ascension}" : "");
            _savedRunSummaryLbl.Text = $"Saved {sv.SeatCount}P AI Run{asc} · {sv.LineupSummary}";
            _continueSavedBtn.Disabled = _resuming;
            _continueSavedBtn.Text = _resuming
                ? "Resuming Saved AI Run..."
                : $"▶ Continue Saved AI Run (Act {sv.Act} · Floor {sv.Floor})";
        }

        _cachedDojoSave = SpireDojoRun.HasSavedDojoRun() ? SpireDojoRun.TryPeekSavedRun() : null;
        bool hasDojoSave = _cachedDojoSave != null;
        _dojoSavedRunCard.Visible = hasDojoSave;
        if (hasDojoSave)
        {
            DojoSavedRunSummary dsv = _cachedDojoSave!;
            string asc = dsv.Ascension > 0 ? $" · A{dsv.Ascension}" : "";
            _dojoSavedRunSummaryLbl.Text = $"Saved Dojo Run{asc} · {dsv.CharacterTitle} (Vanilla 1P save stays separate)";
            _continueDojoBtn.Disabled = _resumingDojo || _resuming;
            _continueDojoBtn.Text = _resumingDojo
                ? "Resuming Dojo Run..."
                : $"▶ Continue Dojo (Act {dsv.Act} · Floor {dsv.Floor})";
        }

        RefreshGlobalTutorButton();
        RefreshGlobalTutorModeControls();
        RefreshGlobalFreeChatToggle();
        RefreshGlobalInsanityButtons();
        RefreshDojoInfoButton();
        RefreshDojoExplainerFooter();
        RefreshDiagnosticsFooter();
    }

    private void RefreshGlobalTutorButton()
    {
        float s = _uiScale;
        bool on = _cfg.TutorWhatIfMode;
        _globalTutorToggleBtn.Text = on ? "🎓 Live Tutor: ON" : "🎓 Live Tutor: OFF";
        Sts2Theme.StyleButton(
            _globalTutorToggleBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: on ? Sts2Theme.EmeraldOk : Sts2Theme.BrassDim,
            textColor: on ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
            primary: on,
            allowFocus: false,
            padH: 10,
            padV: 5,
            radius: 7);
    }

    private void RefreshGlobalTutorModeControls()
    {
        float s = _uiScale;
        bool isGolf = _cfg.TutorPlayMode == TutorPlayMode.Golf;
        bool mulligan = _cfg.GolfMulliganOnBlunder;

        _globalTutorModeBtn.Text = isGolf ? "⛳ Golf (Blind)" : "🎓 Live (Pre-Move)";
        Sts2Theme.StyleButton(
            _globalTutorModeBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: isGolf ? Sts2Theme.GoldText : Sts2Theme.ArcaneTeal,
            textColor: isGolf ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
            primary: isGolf,
            allowFocus: false,
            padH: 10,
            padV: 4,
            radius: 7);

        _globalGolfMulliganBtn.Text = mulligan ? "☑ Mulligan on Blunder" : "☐ Mulligan on Blunder";
        Sts2Theme.StyleButton(
            _globalGolfMulliganBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: mulligan ? Sts2Theme.EmeraldOk : Sts2Theme.BrassDim,
            textColor: mulligan ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
            primary: mulligan,
            allowFocus: false,
            padH: 10,
            padV: 4,
            radius: 7);

        if (GodotObject.IsInstanceValid(_dojoCoachModeBtn))
        {
            _dojoCoachModeBtn.Text = isGolf ? "Golf (Blind)" : "Live (Pre-Move)";
            Sts2Theme.StyleButton(
                _dojoCoachModeBtn,
                fontSize: Sts2Theme.ScaledFont(13, s),
                accentBorder: isGolf ? Sts2Theme.GoldText : Sts2Theme.ArcaneTeal,
                textColor: isGolf ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
                primary: isGolf,
                allowFocus: false,
                padH: 10,
                padV: 4,
                radius: 7);
        }

        if (GodotObject.IsInstanceValid(_dojoCoachMulliganBtn))
        {
            _dojoCoachMulliganBtn.Text = mulligan ? "☑ Mulligan on Blunder" : "☐ Mulligan on Blunder";
            Sts2Theme.StyleButton(
                _dojoCoachMulliganBtn,
                fontSize: Sts2Theme.ScaledFont(13, s),
                accentBorder: mulligan ? Sts2Theme.EmeraldOk : Sts2Theme.BrassDim,
                textColor: mulligan ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
                primary: mulligan,
                allowFocus: false,
                padH: 10,
                padV: 4,
                radius: 7);
        }
    }

    private void RefreshGlobalInsanityButtons()
    {
        float s = _uiScale;
        int curLvl = _cfg.EffectiveBotInsanityLevel;
        int segW = Math.Max(26, (int)Math.Round(30f * s));
        int segH = Math.Max(26, (int)Math.Round(30f * s));
        int fontSize = Sts2Theme.ScaledFont(13, s);

        for (int i = 0; i < _insanityBtns.Length; i++)
        {
            int lvl = Config.BotInsanityMin + i;
            bool isActive = curLvl == lvl;
            Button btn = _insanityBtns[i];
            btn.CustomMinimumSize = new Vector2(segW, segH);
            StyleInsanityButton(btn, lvl, isActive, fontSize);
        }
    }

    private static void StyleInsanityButton(Button btn, int level, bool isActive, int fontSize)
    {
        btn.FocusMode = Control.FocusModeEnum.None;

        if (isActive)
        {
            Color fillBg = level switch
            {
                5 => new Color(0.36f, 0.14f, 0.13f, 0.96f),
                4 => new Color(0.34f, 0.21f, 0.12f, 0.96f),
                _ => new Color(0.33f, 0.26f, 0.12f, 0.96f),
            };
            Color hoverBg = level switch
            {
                5 => new Color(0.44f, 0.18f, 0.17f, 0.98f),
                4 => new Color(0.42f, 0.26f, 0.15f, 0.98f),
                _ => new Color(0.41f, 0.33f, 0.16f, 0.98f),
            };
            Color border = level >= 4 ? Sts2Theme.RoastBorder : Sts2Theme.BrassGold;

            StyleBoxFlat activeNormal = Sts2Theme.MakeOctagonBox(fillBg, border, 4, 3, compact: true);
            StyleBoxFlat activeHover = Sts2Theme.MakeOctagonBox(hoverBg, border, 4, 3, compact: true);
            btn.AddThemeStyleboxOverride("normal", activeNormal);
            btn.AddThemeStyleboxOverride("hover", activeHover);
            btn.AddThemeStyleboxOverride("pressed", activeNormal);
            btn.AddThemeStyleboxOverride("focus", activeHover);
        }
        else
        {
            Color clear = new Color(0f, 0f, 0f, 0f);
            StyleBoxFlat unselectedNormal = Sts2Theme.MakeOctagonBox(clear, clear, 4, 3, compact: true);
            Color hoverFill = level == 5
                ? new Color(0.32f, 0.14f, 0.13f, 0.45f)
                : new Color(0.18f, 0.36f, 0.40f, 0.50f);
            Color hoverRim = level == 5
                ? new Color(0.75f, 0.35f, 0.31f, 0.65f)
                : new Color(0.48f, 0.68f, 0.68f, 0.55f);
            StyleBoxFlat unselectedHover = Sts2Theme.MakeOctagonBox(hoverFill, hoverRim, 4, 3, compact: true);
            btn.AddThemeStyleboxOverride("normal", unselectedNormal);
            btn.AddThemeStyleboxOverride("hover", unselectedHover);
            btn.AddThemeStyleboxOverride("pressed", unselectedHover);
            btn.AddThemeStyleboxOverride("focus", unselectedNormal);
        }

        Font? f = isActive ? Sts2Theme.BoldFont : Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", fontSize);

        Color textColor = isActive
            ? Sts2Theme.GoldText
            : (level == 5 ? new Color(0.92f, 0.52f, 0.48f, 0.96f) : Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_color", textColor);
        btn.AddThemeColorOverride("font_hover_color", isActive ? Sts2Theme.GoldText : Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_focus_color", textColor);
        btn.AddThemeConstantOverride("outline_size", 2);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.OutlineDark);
    }

    private void RefreshDojoInfoButton()
    {
        float s = _uiScale;
        bool open = _explainerCard.Visible;

        // Crisp self-contained rounded StyleBoxFlat antique-brass/teal '?' button
        // (zero clipped frayed texture edges; >= 8:1 open / >= 11:1 closed WCAG AAA contrast!)
        Color normalBg = open
            ? new Color(0.240f, 0.190f, 0.095f, 0.98f)
            : new Color(0.105f, 0.220f, 0.255f, 0.96f);
        Color hoverBg = open
            ? new Color(0.310f, 0.245f, 0.125f, 0.98f)
            : new Color(0.155f, 0.305f, 0.345f, 0.98f);
        Color pressedBg = open
            ? new Color(0.190f, 0.148f, 0.072f, 0.98f)
            : new Color(0.080f, 0.175f, 0.205f, 0.98f);
        Color normalRim = open ? Sts2Theme.GoldText : Sts2Theme.BrassGold;
        Color fg = open ? Sts2Theme.GoldText : Sts2Theme.ParchmentText;

        StyleBoxFlat normalBox = Sts2Theme.MakePanelBox(normalBg, normalRim, borderW: 2, radius: 10, padH: 0, padV: 0, shadowSize: 3);
        StyleBoxFlat hoverBox = Sts2Theme.MakePanelBox(hoverBg, Sts2Theme.GoldText, borderW: 2, radius: 10, padH: 0, padV: 0, shadowSize: 4);
        StyleBoxFlat pressedBox = Sts2Theme.MakePanelBox(pressedBg, Sts2Theme.BrassGold, borderW: 2, radius: 10, padH: 0, padV: 0, shadowSize: 1);

        _dojoInfoBtn.FocusMode = Control.FocusModeEnum.None;
        _dojoInfoBtn.AddThemeStyleboxOverride("normal", normalBox);
        _dojoInfoBtn.AddThemeStyleboxOverride("hover", hoverBox);
        _dojoInfoBtn.AddThemeStyleboxOverride("pressed", pressedBox);
        _dojoInfoBtn.AddThemeStyleboxOverride("focus", hoverBox);

        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) _dojoInfoBtn.AddThemeFontOverride("font", f);
        _dojoInfoBtn.AddThemeFontSizeOverride("font_size", Math.Max(18, Sts2Theme.ScaledFont(20, s)));
        _dojoInfoBtn.AddThemeColorOverride("font_color", fg);
        _dojoInfoBtn.AddThemeColorOverride("font_hover_color", Sts2Theme.GoldText);
        _dojoInfoBtn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        _dojoInfoBtn.AddThemeColorOverride("font_focus_color", fg);
        _dojoInfoBtn.AddThemeConstantOverride("outline_size", 2);
        _dojoInfoBtn.AddThemeColorOverride("font_outline_color", Sts2Theme.OutlineDark);
    }

    private void RefreshDojoExplainerFooter()
    {
        if (!GodotObject.IsInstanceValid(_explainerModelsLbl)) return;
        DojoExplainerModelSnapshot snapshot = _coord.GetDojoExplainerModelSnapshot();
        string text = DojoExplainerModelFooterHelper.FormatFooter(snapshot);
        if (!string.Equals(_explainerModelsLbl.Text, text, StringComparison.Ordinal))
        {
            _explainerModelsLbl.Text = text;
            if (GodotObject.IsInstanceValid(_explainerCard) && _explainerCard.Visible && IsVisible)
            {
                Vector2 vp = GetViewportSize();
                CenterModal(vp);
                Callable.From(() => CenterModal(GetViewportSize())).CallDeferred();
            }
        }
    }

    private void RefreshDiagnosticsFooter()
    {
        RefreshDojoExplainerFooter();
        var diag = _coord.GetBrainDiagnostics();
        string brainKind = FormatBrainLabel(diag.Engine);
        string spireNetTag = FormatSpireNetBadge(diag.Model);
        string sketchTag = GetSketchCnnStatus();
        string voiceTag = GetSpireGptVoiceStatus();

        _diagModelsLineLbl.Text = $"◈ {spireNetTag}  ·  {sketchTag}  ·  {voiceTag}";

        string plattShort = FormatPlattLabel(diag.Platt);
        _diagDetailLineLbl.Text = $"Engine: {brainKind}  ·  Platt pwin: {plattShort}";
    }

    private static string FormatBrainLabel(string rawEngine)
    {
        if (string.IsNullOrWhiteSpace(rawEngine)) return "Pure-C#";
        if (rawEngine.Contains("Pure", StringComparison.OrdinalIgnoreCase)) return "Pure-C#";
        if (rawEngine.Contains("Local", StringComparison.OrdinalIgnoreCase)
            || rawEngine.Contains("ONNX", StringComparison.OrdinalIgnoreCase)) return "Local ONNX";
        if (rawEngine.Contains("TCP", StringComparison.OrdinalIgnoreCase)) return "TCP";
        if (rawEngine.Contains("Heuristic", StringComparison.OrdinalIgnoreCase)) return "Heuristic";
        return rawEngine;
    }

    private static string FormatSpireNetBadge(string rawModel) =>
        DojoExplainerModelFooterHelper.FormatSpireNetBadge(rawModel);

    private static string FormatPlattLabel(string rawPlatt)
    {
        if (string.IsNullOrWhiteSpace(rawPlatt)) return "N/A";
        return rawPlatt.Length > 30 ? rawPlatt.Substring(0, 30).TrimEnd() + "…" : rawPlatt;
    }

    private static string GetSketchCnnStatus()
    {
        try
        {
            SketchClassifier? clf = SketchClassifier.TryGetShared();
            if (clf != null)
            {
                return $"Sketch-CNN v2.1 ({clf.NumClasses} cls)";
            }
        }
        catch { }
        return "Sketch-CNN v2.1 (83 cls)";
    }

    private string GetSpireGptVoiceStatus()
    {
        if (_cfg.LowSpecMode) return "SpireGPT (Low-Spec)";
        try
        {
            if (Entry.Voice?.IsNeuralLoaded == true)
            {
                return "SpireGPT";
            }
            string? modelPath = SpireGptVoice.DiscoverModelPath(Entry.ModDir);
            if (!string.IsNullOrEmpty(modelPath))
            {
                return "SpireGPT";
            }
        }
        catch { }
        return "SpireGPT (Fallback)";
    }

    private void SetStatus(string msg)
    {
        _statusLbl.Text = msg;
        _statusLbl.Visible = !string.IsNullOrWhiteSpace(msg);
    }

    private float ComputeModalWidth(Vector2 vp, float s)
    {
        float baseW = _dojoOnlyMode ? 600f : 700f;
        return Math.Clamp((float)Math.Round(baseW * s), 520f, Math.Max(520f, vp.X - 32f));
    }

    private void ApplyChromeScale(Vector2 vp)
    {
        _lastViewportSize = vp;
        _uiScale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        float s = _uiScale;

        int padH = Math.Max(28, (int)Math.Round(30f * s));
        int padTop = Math.Max(24, (int)Math.Round(26f * s));
        int padBottom = Math.Max(28, (int)Math.Round(30f * s));
        float modalW = ComputeModalWidth(vp, s);
        float contentW = Math.Max(360f, modalW - padH * 2f);

        _modal.CustomMinimumSize = new Vector2(modalW, 0f);
        _modal.AddThemeStyleboxOverride("panel", Sts2Theme.MakeFrayedModalBox(
            padH: padH,
            padTop: padTop,
            padBottom: padBottom));

        _modalVbox.CustomMinimumSize = new Vector2(contentW, 0f);
        _modalVbox.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(8f * s)));

        Sts2Theme.StyleLabel(_titleLbl, Sts2Theme.ScaledFont(20, s), Sts2Theme.GoldText, bold: true, outlineSize: 2);
        Sts2Theme.StyleLabel(_subtitleLbl, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: true, outlineSize: 1);

        int secPadH = Math.Max(11, (int)Math.Round(13f * s));
        int secPadV = Math.Max(8, (int)Math.Round(10f * s));
        float cardInnerW = Math.Max(320f, contentW - secPadH * 2f);

        // Card 1 (TOP): ⚙ GLOBAL SETTINGS · APPLIES TO ALL RUNS (lifted arcane-teal bar with bright arcane-teal/brass rim)
        _globalSettingsCard.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: new Color(0.125f, 0.278f, 0.318f, 0.94f),
            border: new Color(0.56f, 0.72f, 0.63f, 0.80f),
            borderW: 1,
            radius: 8,
            padH: secPadH,
            padV: secPadV,
            shadowSize: 0));
        _globalSettingsVbox.AddThemeConstantOverride("separation", Math.Max(5, (int)Math.Round(6f * s)));
        Sts2Theme.StyleLabel(_globalSettingsHeaderLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_globalFeedbackLbl, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.EmeraldOk, bold: true, outlineSize: 1);

        _globalSettingsRow.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(8f * s)));
        int ctrlH = Math.Max(28, (int)Math.Round(32f * s));
        _globalTutorToggleBtn.CustomMinimumSize = new Vector2(Math.Max(136, (int)Math.Round(152f * s)), ctrlH);
        RefreshGlobalTutorButton();

        _globalTutorGolfRow.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(8f * s)));
        Sts2Theme.StyleLabel(_globalTutorModeLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        int subCtrlH = Math.Max(26, (int)Math.Round(30f * s));
        _globalTutorModeBtn.CustomMinimumSize = new Vector2(Math.Max(132, (int)Math.Round(148f * s)), subCtrlH);
        _globalGolfMulliganBtn.CustomMinimumSize = new Vector2(Math.Max(166, (int)Math.Round(186f * s)), subCtrlH);
        RefreshGlobalTutorModeControls();
        _globalFreeChatBtn.CustomMinimumSize = new Vector2(Math.Max(260, (int)Math.Round(296f * s)), Math.Max(24, (int)Math.Round(26f * s)));
        RefreshGlobalFreeChatToggle();

        Sts2Theme.StyleLabel(_insanityLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        _insanitySegRow.AddThemeConstantOverride("separation", Math.Max(3, (int)Math.Round(4f * s)));
        RefreshGlobalInsanityButtons();

        _allOptionsBtn.CustomMinimumSize = new Vector2(Math.Max(114, (int)Math.Round(128f * s)), ctrlH);
        Sts2Theme.StyleButton(
            _allOptionsBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: Sts2Theme.BrassDim,
            textColor: Sts2Theme.ParchmentText,
            primary: false,
            allowFocus: false,
            padH: 10,
            padV: 5,
            radius: 7);

        // Card 2 (MIDDLE): ◈ CO-OP AI SQUAD (lifted muted slate-jade card distinct from dark modal & brighter Global Settings)
        _coopSectionCard.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: new Color(0.118f, 0.215f, 0.228f, 0.94f),
            border: new Color(0.42f, 0.56f, 0.51f, 0.72f),
            borderW: 1,
            radius: 8,
            padH: secPadH,
            padV: secPadV,
            shadowSize: 0));
        _coopSectionVbox.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(7f * s)));
        Sts2Theme.StyleLabel(_coopHeaderLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 1);

        int tipPadH = Math.Max(10, (int)Math.Round(11f * s));
        int tipPadV = Math.Max(6, (int)Math.Round(7f * s));
        _tipBanner.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: new Color(0.082f, 0.155f, 0.175f, 0.90f),
            border: new Color(0.32f, 0.50f, 0.50f, 0.45f),
            borderW: 1,
            radius: 6,
            padH: tipPadH,
            padV: tipPadV,
            shadowSize: 0));
        _tipLbl.CustomMinimumSize = new Vector2(Math.Max(260f, cardInnerW - tipPadH * 2f), 0f);
        Sts2Theme.StyleLabel(_tipLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);

        int savedPadH = Math.Max(10, (int)Math.Round(12f * s));
        int savedPadV = Math.Max(7, (int)Math.Round(8f * s));
        _savedRunCard.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: Sts2Theme.TinyOctagonSage,
            border: new Color(0.40f, 0.60f, 0.48f, 0.68f),
            borderW: 1,
            radius: 6,
            padH: savedPadH,
            padV: savedPadV,
            shadowSize: 0));
        _savedRunSummaryLbl.CustomMinimumSize = new Vector2(Math.Max(260f, cardInnerW - savedPadH * 2f), 0f);
        Sts2Theme.StyleLabel(_savedRunSummaryLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);

        int ctaH = Math.Max(34, (int)Math.Round(38f * s));
        _continueSavedBtn.CustomMinimumSize = new Vector2(0, ctaH);
        Sts2Theme.StyleButton(
            _continueSavedBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: Sts2Theme.EmeraldOk,
            textColor: Sts2Theme.GoldText,
            primary: true,
            allowFocus: false,
            padH: 14,
            padV: 6,
            radius: 8);

        _newSoloBtn.CustomMinimumSize = new Vector2(0, ctaH);
        Sts2Theme.StyleButton(
            _newSoloBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: Sts2Theme.BrassGold,
            textColor: Sts2Theme.GoldText,
            primary: true,
            allowFocus: false,
            padH: 12,
            padV: 6,
            radius: 8);

        _hostFriendsBtn.CustomMinimumSize = new Vector2(0, ctaH);
        Sts2Theme.StyleButton(
            _hostFriendsBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: Sts2Theme.ArcaneTeal,
            textColor: Sts2Theme.ParchmentText,
            primary: false,
            allowFocus: false,
            padH: 12,
            padV: 6,
            radius: 8);

        StyleOverwriteConfirmBar(_coopOverwriteBar, _coopOverwriteLbl, _coopOverwriteCancelBtn, s, cardInnerW);

        // Card 3 (BOTTOM): 🥋 SPIRE DOJO · SOLO RUN + GRANDMASTER AI COACH (warm bronze/amber surface at the bottom)
        _dojoCard.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: Sts2Theme.TinyOctagonGold,
            border: new Color(0.70f, 0.57f, 0.32f, 0.75f),
            borderW: 1,
            radius: 8,
            padH: secPadH,
            padV: secPadV,
            shadowSize: 0));
        _dojoVbox.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(7f * s)));
        Sts2Theme.StyleLabel(_dojoHeaderLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 2);
        _dojoSubtitleLbl.CustomMinimumSize = new Vector2(cardInnerW, 0f);
        Sts2Theme.StyleLabel(_dojoSubtitleLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        _dojoCoachRow.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(8f * s)));
        Sts2Theme.StyleLabel(_dojoCoachModeLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        _dojoCoachModeBtn.CustomMinimumSize = new Vector2(Math.Max(128, (int)Math.Round(144f * s)), subCtrlH);
        _dojoCoachMulliganBtn.CustomMinimumSize = new Vector2(Math.Max(166, (int)Math.Round(186f * s)), subCtrlH);
        RefreshGlobalTutorModeControls();

        _dojoSavedRunCard.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: new Color(0.145f, 0.185f, 0.125f, 0.92f),
            border: new Color(0.62f, 0.55f, 0.30f, 0.72f),
            borderW: 1,
            radius: 6,
            padH: savedPadH,
            padV: savedPadV,
            shadowSize: 0));
        _dojoSavedRunSummaryLbl.CustomMinimumSize = new Vector2(Math.Max(260f, cardInnerW - savedPadH * 2f), 0f);
        Sts2Theme.StyleLabel(_dojoSavedRunSummaryLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);

        _continueDojoBtn.CustomMinimumSize = new Vector2(0, ctaH);
        Sts2Theme.StyleButton(
            _continueDojoBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: Sts2Theme.EmeraldOk,
            textColor: Sts2Theme.GoldText,
            primary: true,
            allowFocus: false,
            padH: 14,
            padV: 6,
            radius: 8);

        // Clean inner horizontal padding so the blue ribbon's frayed edges never clip against the card or '?' button
        int dojoPadH = Math.Max(4, (int)Math.Round(5f * s));
        _dojoCtaPad.AddThemeConstantOverride("margin_left", dojoPadH);
        _dojoCtaPad.AddThemeConstantOverride("margin_right", dojoPadH);
        _dojoCtaPad.AddThemeConstantOverride("margin_top", 2);
        _dojoCtaPad.AddThemeConstantOverride("margin_bottom", 2);
        _dojoCtaRow.AddThemeConstantOverride("separation", Math.Max(12, (int)Math.Round(12f * s)));

        int infoSz = Math.Max(42, (int)Math.Round(46f * s));
        _playTutorBtn.CustomMinimumSize = new Vector2(0, infoSz);
        Sts2Theme.StyleRibbonButton(
            _playTutorBtn,
            confirm: true,
            fontSize: Sts2Theme.ScaledFont(14, s),
            textColor: Sts2Theme.GoldText,
            allowFocus: false,
            padH: 18,
            padV: 8);

        _dojoInfoBtn.CustomMinimumSize = new Vector2(infoSz, infoSz);
        RefreshDojoInfoButton();

        StyleOverwriteConfirmBar(_dojoOverwriteBar, _dojoOverwriteLbl, _dojoOverwriteCancelBtn, s, cardInnerW);

        int expPadH = Math.Max(11, (int)Math.Round(12f * s));
        int expPadV = Math.Max(8, (int)Math.Round(9f * s));
        _explainerCard.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: new Color(0.105f, 0.228f, 0.265f, 0.94f),
            border: new Color(0.42f, 0.62f, 0.62f, 0.65f),
            borderW: 1,
            radius: 6,
            padH: expPadH,
            padV: expPadV,
            shadowSize: 0));
        float expInnerW = Math.Max(260f, cardInnerW - expPadH * 2f);
        int gotItW = Math.Max(68, (int)Math.Round(76f * s));
        _explainerBodyLbl.CustomMinimumSize = new Vector2(expInnerW, 0f);
        _explainerModelsLbl.CustomMinimumSize = new Vector2(Math.Max(180f, expInnerW - gotItW - 12f), 0f);
        Sts2Theme.StyleLabel(_explainerBodyLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_explainerModelsLbl, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.GoldText, bold: false, outlineSize: 1);
        _explainerGotItBtn.CustomMinimumSize = new Vector2(gotItW, Math.Max(26, (int)Math.Round(28f * s)));
        Sts2Theme.StyleButton(
            _explainerGotItBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: Sts2Theme.BrassGold,
            textColor: Sts2Theme.GoldText,
            primary: true,
            allowFocus: false,
            padH: 10,
            padV: 4,
            radius: 7);

        _statusLbl.CustomMinimumSize = new Vector2(contentW, 0f);
        Sts2Theme.StyleLabel(_statusLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: false, outlineSize: 1);

        // Dark, unboxed Compact 3-Model Live Diagnostics Footer Strip + 1-click Film Room button
        int diagPadH = Math.Max(6, (int)Math.Round(8f * s));
        int diagPadV = Math.Max(3, (int)Math.Round(4f * s));
        _diagCard.AddThemeStyleboxOverride("panel", new StyleBoxEmpty
        {
            ContentMarginLeft = diagPadH,
            ContentMarginRight = diagPadH,
            ContentMarginTop = diagPadV,
            ContentMarginBottom = diagPadV,
        });
        _diagRow.AddThemeConstantOverride("separation", Math.Max(8, (int)Math.Round(10f * s)));

        int filmBtnW = Math.Max(132, (int)Math.Round(144f * s));
        int filmBtnH = Math.Max(32, (int)Math.Round(36f * s));
        _filmRoomBtn.CustomMinimumSize = new Vector2(filmBtnW, filmBtnH);
        StyleFilmRoomButton(s);
        int shinBtnW = Math.Max(150, (int)Math.Round(164f * s));
        _shinigamiBtn.CustomMinimumSize = new Vector2(shinBtnW, filmBtnH);
        StyleShinigamiButton(s);

        float diagTextW = Math.Max(220f, contentW - diagPadH * 2f - filmBtnW - shinBtnW - 24f);
        _diagModelsLineLbl.CustomMinimumSize = new Vector2(diagTextW, 0f);
        _diagDetailLineLbl.CustomMinimumSize = new Vector2(diagTextW, 0f);
        Sts2Theme.StyleLabel(_diagModelsLineLbl, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_diagDetailLineLbl, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
    }

    private void StyleFilmRoomButton(float s)
    {
        // High-contrast dark sea-slate pill with antique brass rim (> 11:1 WCAG AAA contrast)
        Color normalBg = new Color(0.110f, 0.210f, 0.245f, 0.96f);
        Color hoverBg = new Color(0.160f, 0.290f, 0.330f, 0.98f);
        Color pressedBg = new Color(0.085f, 0.170f, 0.200f, 0.98f);

        StyleBoxFlat normalBox = Sts2Theme.MakeOctagonBox(normalBg, Sts2Theme.BrassGold, 11, 5, uiScale: s);
        StyleBoxFlat hoverBox = Sts2Theme.MakeOctagonBox(hoverBg, Sts2Theme.GoldText, 11, 5, uiScale: s);
        StyleBoxFlat pressedBox = Sts2Theme.MakeOctagonBox(pressedBg, Sts2Theme.BrassGold, 11, 5, uiScale: s);

        _filmRoomBtn.FocusMode = Control.FocusModeEnum.None;
        _filmRoomBtn.AddThemeStyleboxOverride("normal", normalBox);
        _filmRoomBtn.AddThemeStyleboxOverride("hover", hoverBox);
        _filmRoomBtn.AddThemeStyleboxOverride("pressed", pressedBox);
        _filmRoomBtn.AddThemeStyleboxOverride("focus", hoverBox);

        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) _filmRoomBtn.AddThemeFontOverride("font", f);
        _filmRoomBtn.AddThemeFontSizeOverride("font_size", Sts2Theme.ScaledFont(13, s));
        _filmRoomBtn.AddThemeColorOverride("font_color", Sts2Theme.ParchmentText);
        _filmRoomBtn.AddThemeColorOverride("font_hover_color", Sts2Theme.GoldText);
        _filmRoomBtn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        _filmRoomBtn.AddThemeColorOverride("font_focus_color", Sts2Theme.ParchmentText);
        _filmRoomBtn.AddThemeConstantOverride("outline_size", 2);
        _filmRoomBtn.AddThemeColorOverride("font_outline_color", Sts2Theme.OutlineDark);
    }

    private void StyleShinigamiButton(float s)
    {
        // Obsidian #0D0C12 pill with crimson #DC2626 rim / pale-gold #FDE68A hover text (Shinigami Eyes palette)
        Color normalBg = new Color(0.051f, 0.047f, 0.071f, 0.96f);
        Color hoverBg = new Color(0.12f, 0.05f, 0.07f, 0.98f);
        Color pressedBg = new Color(0.035f, 0.03f, 0.05f, 0.98f);
        Color crimson = new Color(0.863f, 0.149f, 0.149f, 0.95f);
        Color paleGold = new Color(0.992f, 0.902f, 0.541f, 1f);

        StyleBoxFlat normalBox = Sts2Theme.MakeOctagonBox(normalBg, crimson, 11, 5, uiScale: s);
        StyleBoxFlat hoverBox = Sts2Theme.MakeOctagonBox(hoverBg, paleGold, 11, 5, uiScale: s);
        StyleBoxFlat pressedBox = Sts2Theme.MakeOctagonBox(pressedBg, crimson, 11, 5, uiScale: s);

        _shinigamiBtn.FocusMode = Control.FocusModeEnum.None;
        _shinigamiBtn.AddThemeStyleboxOverride("normal", normalBox);
        _shinigamiBtn.AddThemeStyleboxOverride("hover", hoverBox);
        _shinigamiBtn.AddThemeStyleboxOverride("pressed", pressedBox);
        _shinigamiBtn.AddThemeStyleboxOverride("focus", hoverBox);

        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) _shinigamiBtn.AddThemeFontOverride("font", f);
        _shinigamiBtn.AddThemeFontSizeOverride("font_size", Sts2Theme.ScaledFont(13, s));
        _shinigamiBtn.AddThemeColorOverride("font_color", Sts2Theme.ParchmentText);
        _shinigamiBtn.AddThemeColorOverride("font_hover_color", paleGold);
        _shinigamiBtn.AddThemeColorOverride("font_pressed_color", paleGold);
        _shinigamiBtn.AddThemeColorOverride("font_focus_color", Sts2Theme.ParchmentText);
        _shinigamiBtn.AddThemeConstantOverride("outline_size", 2);
        _shinigamiBtn.AddThemeColorOverride("font_outline_color", Sts2Theme.OutlineDark);
    }

    private static void StyleOverwriteConfirmBar(PanelContainer bar, Label lbl, Button cancelBtn, float s, float cardInnerW)
    {
        int padH = Math.Max(10, (int)Math.Round(11f * s));
        int padV = Math.Max(6, (int)Math.Round(7f * s));
        int cancelW = Math.Max(68, (int)Math.Round(74f * s));
        bar.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: new Color(0.255f, 0.110f, 0.114f, 0.94f),
            border: Sts2Theme.RoastBorder,
            borderW: 1,
            radius: 6,
            padH: padH,
            padV: padV,
            shadowSize: 0));
        lbl.CustomMinimumSize = new Vector2(Math.Max(180f, cardInnerW - padH * 2f - cancelW - 12f), 0f);
        Sts2Theme.StyleLabel(lbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        cancelBtn.CustomMinimumSize = new Vector2(cancelW, Math.Max(26, (int)Math.Round(28f * s)));
        Sts2Theme.StyleButton(
            cancelBtn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: Sts2Theme.BrassDim,
            textColor: Sts2Theme.ParchmentText,
            primary: false,
            allowFocus: false,
            padH: 10,
            padV: 4,
            radius: 6);
    }

    private void CenterModal(Vector2 vp)
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        float s = _uiScale;

        float modalW = ComputeModalWidth(vp, s);
        _modal.CustomMinimumSize = new Vector2(modalW, 0f);
        _modal.Size = new Vector2(modalW, 0f);

        Vector2 minSz = _modal.GetCombinedMinimumSize();
        float maxH = Math.Max(240f, vp.Y - 48f);
        float finalW = Math.Clamp(Math.Max(modalW, minSz.X), 520f, Math.Max(520f, vp.X - 32f));
        float finalH = Math.Clamp(minSz.Y, 200f, maxH);
        _modal.Size = new Vector2(finalW, finalH);

        _shell.PositionModal(vp, finalW, finalH, verticalBias: 0.48f);
    }

    private Vector2 GetViewportSize() => _shell.GetViewportSize();

#if !WORKSHOP_BUILD
    internal Control? GetModalControlForAudit() =>
        GodotObject.IsInstanceValid(_modal) ? _modal : null;

    internal Rect2? GetModalRectForAudit() =>
        IsVisible ? Sts2Theme.GetScreenRect(_modal) : null;

    internal Rect2? GetContentRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_modalVbox)
            ? Sts2Theme.GetScreenRect(_modalVbox)
            : null;

    internal Rect2? GetCoopBoxRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_coopSectionCard) && _coopSectionCard.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_coopSectionCard)
            : null;

    internal Rect2? GetDojoBoxRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_dojoCard) && _dojoCard.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_dojoCard)
            : null;

    internal Rect2? GetGlobalSettingsBoxRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_globalSettingsCard) && _globalSettingsCard.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_globalSettingsCard)
            : null;

    internal Rect2? GetDiagFooterRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_diagCard) && _diagCard.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_diagCard)
            : null;

    internal void SetDojoExplainerForAudit(bool visible) => SetExplainerVisible(visible);

    internal Rect2? GetExplainerRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_explainerCard) && _explainerCard.Visible
            ? Sts2Theme.GetScreenRect(_explainerCard)
            : null;

    internal Rect2? GetCloseButtonRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_backBtn) && _backBtn.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_backBtn)
            : null;

    internal Control? GetBackButtonControlForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_backBtn) ? _backBtn : null;

    internal Rect2? GetDojoInfoButtonRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_dojoInfoBtn) && _dojoInfoBtn.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_dojoInfoBtn)
            : null;

    internal Rect2? GetFilmRoomButtonRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_filmRoomBtn) && _filmRoomBtn.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_filmRoomBtn)
            : null;

    internal Rect2? GetPlayTutorButtonRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_playTutorBtn) && _playTutorBtn.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_playTutorBtn)
            : null;

    internal Rect2? GetNewSoloButtonRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_newSoloBtn) && _newSoloBtn.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_newSoloBtn)
            : null;

    internal void ClickPlayWithLiveTutorForQa()
    {
        OnPlayWithLiveTutorPressed();
        if (_confirmDojoOverwrite)
        {
            OnPlayWithLiveTutorPressed();
        }
    }

    internal void ClickGlobalTutorToggleForQa() => OnGlobalTutorTogglePressed();

    internal void ClickGlobalBotInsanityForQa(int level) => OnGlobalInsanitySelected(level);

    internal System.Collections.Generic.IEnumerable<(string Id, string Kind, Control? Ctrl, bool Visible, bool Enabled, string Text)> EnumerateControlsForDevApi()
    {
        bool vis = IsVisible;
        yield return ("hub.window", "modal", _modal, vis, vis, _dojoOnlyMode ? "DOJO" : "Bot the Spire Hub");
        yield return ("hub.back", "button", _backBtn, vis && GodotObject.IsInstanceValid(_backBtn) && _backBtn.Visible, true, string.IsNullOrEmpty(_backBtn.Text) ? "← Back" : _backBtn.Text);
        yield return ("hub.global.tutor_toggle", "button", _globalTutorToggleBtn, vis && GodotObject.IsInstanceValid(_globalTutorToggleBtn) && _globalTutorToggleBtn.IsVisibleInTree(), true, _globalTutorToggleBtn.Text ?? "");
        yield return ("hub.global.tutor_mode", "button", _globalTutorModeBtn, vis && GodotObject.IsInstanceValid(_globalTutorModeBtn) && _globalTutorModeBtn.IsVisibleInTree(), true, _globalTutorModeBtn.Text ?? "");
        yield return ("hub.global.all_options", "button", _allOptionsBtn, vis && GodotObject.IsInstanceValid(_allOptionsBtn) && _allOptionsBtn.IsVisibleInTree(), true, _allOptionsBtn.Text ?? "");
        yield return ("hub.coop.new_solo", "button", _newSoloBtn, vis && GodotObject.IsInstanceValid(_newSoloBtn) && _newSoloBtn.IsVisibleInTree(), !_newSoloBtn.Disabled, _newSoloBtn.Text ?? "");
        yield return ("hub.coop.continue", "button", _continueSavedBtn, vis && GodotObject.IsInstanceValid(_continueSavedBtn) && _continueSavedBtn.IsVisibleInTree(), !_continueSavedBtn.Disabled, _continueSavedBtn.Text ?? "");
        yield return ("hub.coop.host_friends", "button", _hostFriendsBtn, vis && GodotObject.IsInstanceValid(_hostFriendsBtn) && _hostFriendsBtn.IsVisibleInTree(), !_hostFriendsBtn.Disabled, _hostFriendsBtn.Text ?? "");
        yield return ("hub.dojo.new", "button", _playTutorBtn, vis && GodotObject.IsInstanceValid(_playTutorBtn) && _playTutorBtn.IsVisibleInTree(), !_playTutorBtn.Disabled, _playTutorBtn.Text ?? "");
        yield return ("hub.dojo.continue", "button", _continueDojoBtn, vis && GodotObject.IsInstanceValid(_continueDojoBtn) && _continueDojoBtn.IsVisibleInTree(), !_continueDojoBtn.Disabled, _continueDojoBtn.Text ?? "");
        yield return ("hub.dojo.info", "button", _dojoInfoBtn, vis && GodotObject.IsInstanceValid(_dojoInfoBtn) && _dojoInfoBtn.IsVisibleInTree(), true, _dojoInfoBtn.Text ?? "");
        yield return ("hub.footer.film_room", "button", _filmRoomBtn, vis && GodotObject.IsInstanceValid(_filmRoomBtn) && _filmRoomBtn.IsVisibleInTree(), true, _filmRoomBtn.Text ?? "");
        yield return ("hub.footer.shinigami", "button", _shinigamiBtn, vis && GodotObject.IsInstanceValid(_shinigamiBtn) && _shinigamiBtn.IsVisibleInTree(), true, _shinigamiBtn.Text ?? "");
    }

    internal bool ClickControlForDevApi(string id)
    {
        switch (id)
        {
            case "hub.open": Open(); return true;
            case "hub.close":
            case "hub.back": Close(); return true;
            case "hub.global.tutor_toggle": OnGlobalTutorTogglePressed(); return true;
            case "hub.global.tutor_mode": OnGlobalTutorPlayModeTogglePressed(); return true;
            case "hub.global.all_options": Close(); Entry.OptionsOverlay?.Open(); return true;
            case "hub.coop.new_solo":
                OnNewSoloPressed();
                if (_confirmNewSoloOverwrite) OnNewSoloPressed();
                return true;
            case "hub.coop.continue":
                if (GodotObject.IsInstanceValid(_continueSavedBtn) && _continueSavedBtn.Visible && !_continueSavedBtn.Disabled)
                {
                    OnContinueSavedPressed();
                    return true;
                }
                return false;
            case "hub.coop.host_friends": OnHostFriendsPressed(); return true;
            case "hub.dojo.new": ClickPlayWithLiveTutorForQa(); return true;
            case "hub.dojo.continue":
                if (GodotObject.IsInstanceValid(_continueDojoBtn) && _continueDojoBtn.Visible && !_continueDojoBtn.Disabled)
                {
                    OnContinueDojoPressed();
                    return true;
                }
                return false;
            case "hub.dojo.info": OnToggleDojoExplainerPressed(); return true;
            case "hub.footer.film_room": Close(); Entry.OpenFilmRoomQuickPreview(toggleIfShowing: false); return true;
            case "hub.footer.shinigami":
                if (Entry.Shinigami != null) Entry.Shinigami.Toggle("BotHub/DevApi");
                RefreshIfVisible();
                return true;
            default:
                return false;
        }
    }
#endif
}
