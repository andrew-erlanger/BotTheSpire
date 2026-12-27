using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;
using BotTheSpire.Brain;
using BotTheSpire.Driver;
using BotTheSpire.Net;

namespace BotTheSpire.Ui;

/// <summary>
/// Sleek native STS2-styled Squad Control (zero Control subclassing) rendered on:
///   1. Multiplayer Host <see cref="NCharacterSelectScreen"/> (<see cref="StartRunLobby"/>)
///   2. Singleplayer <see cref="NCharacterSelectScreen"/> (Solo Staging Mode — 0 bots by default so vanilla Solo stays 100% untouched)
///   3. Multiplayer Host <see cref="NMultiplayerLoadGameScreen"/> (<see cref="LoadRunLobby"/>)
///   4. Dread Mode <c>NDreadScreen</c> (v0.114.0+) as Multiplayer Host or Solo Staging — see <c>NativeLobbyBotPanel.Dread.cs</c>
/// Uses <see cref="Sts2Theme"/> exclusively (Kreon serif fonts, warm obsidian/brass palette, real CharacterModel portraits,
/// tactile character-select SFX, Steam Deck 1280x800 ergonomics, and OSK-safe name editing).
/// </summary>
public sealed partial class NativeLobbyBotPanel
{
    public static NativeLobbyBotPanel? Instance { get; private set; }

    /// <summary>
    /// Explicit front-door staging origin. Stays <see cref="LobbyEntryMode.None"/> on vanilla
    /// Singleplayer and vanilla Multiplayer so those screens remain 100% pure untouched STS2.
    /// </summary>
    public static LobbyEntryMode ActiveEntryMode { get; private set; } = LobbyEntryMode.None;

    private enum LobbyMode
    {
        None,
        SoloStaging,
        MultiplayerStart,
        MultiplayerLoad,
    }

    private sealed class SoloStagedBot
    {
        public string CharacterEntry = "SILENT";
        public string DisplayName = "";
        public string CustomName = ""; // non-empty only when explicitly typed by user
        public string Archetype = ArchetypeTilt.Auto;
        public string Personality = BotPersonality.Balanced;
        public string Quirk = "";
    }

    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly Control _layer;

    // Main top-right Squad Control panel
    private readonly PanelContainer _panel;
    private readonly VBoxContainer _rootVbox;
    private readonly HBoxContainer _headRow;
    private readonly Label _titleLbl;
    private readonly Label _seatBadgeLbl;
    private readonly Button _settingsBtn;
    private readonly Button _foldBtn;
    private readonly VBoxContainer _bodyBox;
    private readonly HBoxContainer _presetRow;
    private readonly Button[] _presetBtns;
    private readonly Label _subtitleLbl;
    private readonly VBoxContainer _botRowsBox;
    private readonly Button _addBotBtn;
    private readonly HBoxContainer _loadQuickRow;
    private readonly Button _loadVibeBtn;
    private readonly Button _loadTrashBtn;
    private readonly HBoxContainer _soloFooterRow;
    private readonly Label _soloReadyLbl;
    private readonly Button _soloClearBtn;
    private readonly Button _soloModeBtn;
    private readonly Label _hintLbl;

    // Compact top-right Spire Dojo badge (shown ONLY when ActiveEntryMode == SpireDojoSolo)
    private readonly PanelContainer _dojoBadge;
    private readonly Label _dojoBadgeLbl;

    // Anchored Bot Config Popover (opens to the left of the clicked bot card)
    private readonly PanelContainer _botPopover;
    private readonly VBoxContainer _botPopoverBody;

    // Anchored Squad Settings Popover (opens to the left of the header when ⚙ is clicked)
    private readonly PanelContainer _settingsPopover;
    private readonly VBoxContainer _settingsPopoverBody;

    private bool _collapsed;
    private float _uiScale = 1.0f;
    private float _panelWidth = 308f;
    private float _innerWidth = 284f;
    private float _popoverWidth = 296f;

    // Active lobby binding
    private LobbyMode _mode = LobbyMode.None;
    private NCharacterSelectScreen? _startScreen;
    // NDreadScreen (typed as Control so v0.111.1, which has no Dread Mode, compiles unchanged)
    private Control? _dreadScreen;
    private StartRunLobby? _startLobby;
    private NMultiplayerLoadGameScreen? _loadScreen;
    private LoadRunLobby? _loadLobby;
    private NetHostGameService? _host;

    // Solo Staging state
    private static bool _prestageNextSoloLobby;
    private readonly List<SoloStagedBot> _soloBots = new List<SoloStagedBot>(3);
    private bool _launchingSoloRun;

    // Active popover selection state
    private ulong? _popoverMpBotId;
    private int _popoverSoloSlot = -1;
    private Control? _popoverAnchorCard;
    private LineEdit? _popoverNameEdit;
    private bool _settingsOpen;
    private bool _escWasDown;

    // Tick & diffing state
    private bool _seenScreenVisible;
    private ulong _boundAtMs;
    private ulong _lastTickMs;
    private string _lastStateSig = "";
    private Vector2 _lastViewportSize;

    private NativeLobbyBotPanel(Node root, Config cfg, string configPath)
    {
        _cfg = cfg;
        _configPath = configPath;

        _layer = OverlayHostStack.GetLayerHost(root, 105, "BotTheSpireNativeLobbyPanel", OverlayScope.Global);

        // ---- Main Top-Right Squad Control ----
        _panel = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };

        _rootVbox = new VBoxContainer();
        _rootVbox.AddThemeConstantOverride("separation", 6);
        _panel.AddChild(_rootVbox);

        // Row 1: Header (Title + Seat Badge + Settings ⚙ + Fold ▾)
        _headRow = new HBoxContainer();
        _headRow.AddThemeConstantOverride("separation", 5);
        _rootVbox.AddChild(_headRow);

        _titleLbl = new Label
        {
            Text = "AI SQUAD",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _headRow.AddChild(_titleLbl);

        _seatBadgeLbl = new Label
        {
            Text = "",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _headRow.AddChild(_seatBadgeLbl);

        _settingsBtn = new Button
        {
            Text = "⚙",
            TooltipText = "Full Mod Options (F5) — Gameplay, Dialog, Map & HUD, Brain",
        };
        _settingsBtn.Pressed += OnOpenFullOptionsPressed;
        _headRow.AddChild(_settingsBtn);

        _foldBtn = new Button
        {
            Text = "▾",
            TooltipText = "Collapse / expand AI Squad panel",
        };
        _headRow.AddChild(_foldBtn);

        // Body container
        _bodyBox = new VBoxContainer();
        _bodyBox.AddThemeConstantOverride("separation", 6);
        _rootVbox.AddChild(_bodyBox);

        _foldBtn.Pressed += () =>
        {
            _collapsed = !_collapsed;
            _foldBtn.Text = _collapsed ? "▸" : "▾";
            _bodyBox.Visible = !_collapsed;
            if (_collapsed)
            {
                CloseAllPopovers();
            }
            PositionPanelDeferred();
        };

        // Row 2: 1-Click Squad Presets (🏆 GM · 🤡 2AM · 🔥 Chaos)
        _presetRow = new HBoxContainer();
        _presetRow.AddThemeConstantOverride("separation", 4);
        _bodyBox.AddChild(_presetRow);

        _presetBtns = new Button[Sts2Theme.SquadPresets.Length];
        for (int i = 0; i < Sts2Theme.SquadPresets.Length; i++)
        {
            Sts2Theme.SquadPreset preset = Sts2Theme.SquadPresets[i];
            Button pBtn = new Button
            {
                Text = preset.ShortLabel,
                TooltipText = preset.Tooltip,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            };
            pBtn.Pressed += () => OnApplySquadPreset(preset);
            _presetBtns[i] = pBtn;
            _presetRow.AddChild(pBtn);
        }

        _subtitleLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _bodyBox.AddChild(_subtitleLbl);

        // Row 3: Bot Portrait Cards
        _botRowsBox = new VBoxContainer();
        _botRowsBox.AddThemeConstantOverride("separation", 5);
        _bodyBox.AddChild(_botRowsBox);

        // Row 4: + Add AI Teammate button
        _addBotBtn = new Button
        {
            Text = "+ Add AI Teammate",
        };
        _addBotBtn.Pressed += OnAddBotPressed;
        _bodyBox.AddChild(_addBotBtn);

        // Load Lobby Quick Vibe / Trash Talk Row (visible only in MultiplayerLoad)
        _loadQuickRow = new HBoxContainer { Visible = false };
        _loadQuickRow.AddThemeConstantOverride("separation", 5);
        _bodyBox.AddChild(_loadQuickRow);

        _loadVibeBtn = new Button
        {
            Text = "",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Cycle AI teammate temperature / creativity",
        };
        _loadVibeBtn.Pressed += OnCycleVibePressed;
        _loadQuickRow.AddChild(_loadVibeBtn);

        _loadTrashBtn = new Button
        {
            Text = "",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Cycle AI teammate banter & roast intensity",
        };
        _loadTrashBtn.Pressed += OnCycleTrashTalkPressed;
        _loadQuickRow.AddChild(_loadTrashBtn);

        // Solo Staging Ready + Clear Row
        _soloFooterRow = new HBoxContainer { Visible = false };
        _soloFooterRow.AddThemeConstantOverride("separation", 5);
        _bodyBox.AddChild(_soloFooterRow);

        _soloReadyLbl = new Label
        {
            Text = "",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _soloFooterRow.AddChild(_soloReadyLbl);

        _soloClearBtn = new Button
        {
            Text = "Clear",
            TooltipText = "Remove all staged AI bots from this lobby",
        };
        _soloClearBtn.Pressed += OnClearSoloBotsPressed;
        _soloFooterRow.AddChild(_soloClearBtn);

        // Standard ⇄ Dread switch (Solo + AI Squad only; hidden on v0.111.1 / Dread locked)
        _soloModeBtn = new Button
        {
            Text = DreadModeLobbyHelper.SoloModeSwitchLabel(currentlyDread: false),
            TooltipText = DreadModeLobbyHelper.SoloModeSwitchTooltip(currentlyDread: false),
            Visible = false,
        };
        _soloModeBtn.Pressed += OnSoloModeSwitchPressed;
        _soloFooterRow.AddChild(_soloModeBtn);

        _hintLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _bodyBox.AddChild(_hintLbl);

        _layer.AddChild(_panel);

        // ---- Sleek Top-Right Spire Dojo Badge (SpireDojoSolo ONLY — zero bot clutter) ----
        _dojoBadge = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dojoBadgeLbl = new Label
        {
            Text = "🥋 SPIRE DOJO · GRANDMASTER AI COACH",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dojoBadge.AddChild(_dojoBadgeLbl);
        _layer.AddChild(_dojoBadge);

        // ---- Anchored Bot Config Popover ----
        _botPopover = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _botPopoverBody = new VBoxContainer();
        _botPopoverBody.AddThemeConstantOverride("separation", 6);
        _botPopover.AddChild(_botPopoverBody);
        _layer.AddChild(_botPopover);

        // ---- Anchored Squad Settings Popover ----
        _settingsPopover = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _settingsPopoverBody = new VBoxContainer();
        _settingsPopoverBody.AddThemeConstantOverride("separation", 5);
        _settingsPopover.AddChild(_settingsPopoverBody);
        _layer.AddChild(_settingsPopover);

        ApplyStaticTheme(Sts2Theme.GetEffectiveUiScale(GetViewportSize(), _cfg));
        Sts2Theme.MarkSubtleHint(_subtitleLbl);
        Sts2Theme.MarkSubtleHint(_soloReadyLbl);
        Sts2Theme.MarkSubtleHint(_hintLbl);
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_panel)) return;
        ApplyStaticTheme(Sts2Theme.GetEffectiveUiScale(GetViewportSize(), _cfg));
        RefreshNow();
    }

    public static NativeLobbyBotPanel Attach(Node root, Config cfg, string configPath)
    {
        if (Instance != null && GodotObject.IsInstanceValid(Instance._layer))
        {
            return Instance;
        }
        Instance = new NativeLobbyBotPanel(root, cfg, configPath);
        return Instance;
    }

    public static NativeLobbyBotPanel? EnsureAttached()
    {
        if (Instance != null && GodotObject.IsInstanceValid(Instance._layer))
        {
            return Instance;
        }
        SceneTree? tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null || tree.Root == null || Entry.Config == null)
        {
            return null;
        }
        return Attach(tree.Root, Entry.Config, Entry.ConfigPath);
    }

    /// <summary>
    /// Launches STS2's native 3D Character Select screen in Singleplayer mode with the player's
    /// configured AI bot squad pre-staged and ready to embark.
    /// </summary>
    public static bool OpenSoloWithBotsLobby() => HybridHostBridge.OpenSoloWithBotsLobby();

    /// <summary>
    /// Launches STS2's native 3D Character Select screen in pure 1P Spire Dojo mode (0 AI bots staged,
    /// isolated <c>saved_dojo_run.json</c>, Live Tutor always ON).
    /// </summary>
    public static bool OpenSoloDojoLobby() => HybridHostBridge.OpenSoloDojoLobby();

    public static void SetEntryMode(LobbyEntryMode mode)
    {
        ActiveEntryMode = mode;
    }

    public static void ClearEntryMode()
    {
        ActiveEntryMode = LobbyEntryMode.None;
        _prestageNextSoloLobby = false;
    }

    internal static void RequestPrestageNextSoloLobby()
    {
        _prestageNextSoloLobby = true;
    }

    internal static void ClearPendingPrestageSoloLobby()
    {
        _prestageNextSoloLobby = false;
    }

    internal void BindStartLobby(NCharacterSelectScreen screen, StartRunLobby lobby, NetHostGameService host)
    {
        BindStartLobbyCore(screen, null, null, lobby, host);
    }

    private void BindStartLobbyCore(
        NCharacterSelectScreen? screen,
        Control? dreadScreen,
        MegaCrit.Sts2.Core.Nodes.Screens.CustomRun.NCustomRunScreen? customScreen,
        StartRunLobby lobby,
        NetHostGameService host)
    {
        UnifiedLobbyScreenKind kind = customScreen != null
            ? UnifiedLobbyScreenKind.Custom
            : (dreadScreen != null ? UnifiedLobbyScreenKind.Dread : UnifiedLobbyScreenKind.CharacterSelect);
        UnifiedPanelBinding binding = UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(
            kind,
            UnifiedLobbyNetRole.Host,
            ActiveEntryMode);
        if (binding != UnifiedPanelBinding.MultiplayerHost)
        {
            UnbindLobby();
            return;
        }

        CloseAllPopovers();
        _carriedSoloBots = null;
        _collapsed = false;
        _foldBtn.Text = "▾";
        _bodyBox.Visible = true;
        _mode = LobbyMode.MultiplayerStart;
        _startScreen = screen;
        _dreadScreen = dreadScreen;
        _customScreen = customScreen;
        _startLobby = lobby;
        _loadScreen = null;
        _loadLobby = null;
        _host = host;
        _soloBots.Clear();
        _launchingSoloRun = false;
        _seenScreenVisible = false;
        _boundAtMs = Time.GetTicksMsec();
        _lastStateSig = "";
        RefreshNow();
    }

    internal void BindSoloLobby(NCharacterSelectScreen screen, StartRunLobby lobby, bool preserveExistingBots = false)
    {
        BindSoloLobbyCore(screen, null, null, lobby, preserveExistingBots);
    }

    private void BindSoloLobbyCore(
        NCharacterSelectScreen? screen,
        Control? dreadScreen,
        MegaCrit.Sts2.Core.Nodes.Screens.CustomRun.NCustomRunScreen? customScreen,
        StartRunLobby lobby,
        bool preserveExistingBots)
    {
        LobbyEntryMode entry = ActiveEntryMode;
        UnifiedLobbyScreenKind kind = customScreen != null
            ? UnifiedLobbyScreenKind.Custom
            : (dreadScreen != null ? UnifiedLobbyScreenKind.Dread : UnifiedLobbyScreenKind.CharacterSelect);
        UnifiedPanelBinding binding = UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(
            kind,
            UnifiedLobbyNetRole.Singleplayer,
            entry,
            preserveExistingBots ? _soloBots.Count : 0);

        if (binding == UnifiedPanelBinding.None)
        {
            _prestageNextSoloLobby = false;
            UnbindLobby();
            return;
        }

        bool showDojoBadge = binding == UnifiedPanelBinding.DojoBadge;

        CloseAllPopovers();
        _collapsed = false;
        _foldBtn.Text = "▾";
        _bodyBox.Visible = true;
        _mode = LobbyMode.SoloStaging;
        _startScreen = screen;
        _dreadScreen = dreadScreen;
        _customScreen = customScreen;
        _startLobby = lobby;
        _loadScreen = null;
        _loadLobby = null;
        _host = null;
        _launchingSoloRun = false;
        _seenScreenVisible = false;
        _boundAtMs = Time.GetTicksMsec();
        _lastStateSig = "";

        bool shouldPrestage = _prestageNextSoloLobby;
        _prestageNextSoloLobby = false;

        if (showDojoBadge)
        {
            _soloBots.Clear();
        }
        else if (!preserveExistingBots)
        {
            _soloBots.Clear();
            // Pure vanilla Singleplayer opens with 0 bots (compact AI Teammates drawer).
            // Only pre-stage from config when explicitly requested by OpenSoloWithBotsLobby / OpenSoloDreadWithBotsLobby.
            if (shouldPrestage && entry == LobbyEntryMode.SoloWithBots && !TryRestoreCarriedSoloBots())
            {
                PopulateSoloBotsFromConfig();
            }
        }

        RefreshNow();
    }

    internal void StageSoloSquadFromConfig(NCharacterSelectScreen screen)
    {
        ActiveEntryMode = LobbyEntryMode.SoloWithBots;
        if (_mode != LobbyMode.SoloStaging || !ReferenceEquals(_startScreen, screen))
        {
            if (screen._lobby != null)
            {
                _prestageNextSoloLobby = true;
                BindSoloLobby(screen, screen._lobby);
            }
            return;
        }

        if (_soloBots.Count == 0)
        {
            PopulateSoloBotsFromConfig();
        }
        RefreshNow();
    }

    internal void ClearSoloStagedBotsForDojo(NCharacterSelectScreen screen)
    {
        ActiveEntryMode = LobbyEntryMode.SpireDojoSolo;
        _prestageNextSoloLobby = false;
        if (_mode != LobbyMode.SoloStaging || !ReferenceEquals(_startScreen, screen))
        {
            if (screen._lobby != null)
            {
                BindSoloLobby(screen, screen._lobby, preserveExistingBots: false);
            }
            return;
        }

        _soloBots.Clear();
        CloseAllPopovers();
        RefreshNow();
    }

    internal void BindLoadLobby(NMultiplayerLoadGameScreen screen, LoadRunLobby lobby, NetHostGameService host)
    {
        CloseAllPopovers();
        _mode = LobbyMode.MultiplayerLoad;
        _startScreen = null;
        _dreadScreen = null;
        _customScreen = null;
        _startLobby = null;
        _loadScreen = screen;
        _loadLobby = lobby;
        _host = host;
        _soloBots.Clear();
        _launchingSoloRun = false;
        _seenScreenVisible = false;
        _boundAtMs = Time.GetTicksMsec();
        _lastStateSig = "";
        RefreshNow();
    }

    internal void UnbindLobby()
    {
        CloseAllPopovers();
        _mode = LobbyMode.None;
        _startScreen = null;
        _dreadScreen = null;
        _customScreen = null;
        _startLobby = null;
        _loadScreen = null;
        _loadLobby = null;
        _host = null;
        _soloBots.Clear();
        _seenScreenVisible = false;
        _lastStateSig = "";
        if (GodotObject.IsInstanceValid(_botRowsBox))
        {
            ClearChildren(_botRowsBox);
        }
        if (GodotObject.IsInstanceValid(_panel))
        {
            _panel.Visible = false;
        }
        if (GodotObject.IsInstanceValid(_dojoBadge))
        {
            _dojoBadge.Visible = false;
        }
    }

    internal int StagedSoloBotCountFor(Control screen)
    {
        if (_mode != LobbyMode.SoloStaging || !ReferenceEquals(BoundStartScreen(), screen) || _launchingSoloRun)
        {
            return 0;
        }
        return _soloBots.Count;
    }

    internal bool HasStagedSoloBotsFor(Control screen)
    {
        return StagedSoloBotCountFor(screen) > 0;
    }

    internal bool IsSpireDojoSoloFor(NCharacterSelectScreen screen)
    {
        return _mode == LobbyMode.SoloStaging
            && ActiveEntryMode == LobbyEntryMode.SpireDojoSolo
            && ReferenceEquals(_startScreen, screen)
            && _soloBots.Count == 0
            && !_launchingSoloRun;
    }

    internal void LaunchSpireDojoRun(NCharacterSelectScreen screen)
    {
        if (_launchingSoloRun) return;
        _launchingSoloRun = true;

        try
        {
            CharacterModel? humanModel = null;
            if (screen._selectedButton != null && !screen._selectedButton.IsLocked)
            {
                if (screen._selectedButton.IsRandom)
                {
                    List<CharacterModel> allChars = ModelDb.AllCharacters.ToList();
                    if (allChars.Count > 0)
                    {
                        humanModel = allChars[new Random().Next(allChars.Count)];
                    }
                }
                else
                {
                    humanModel = screen._selectedButton.Character;
                }
            }
            humanModel ??= screen._lobby?.LocalPlayer.character;
            if (humanModel == null)
            {
                humanModel = ModelDb.AllCharacters.FirstOrDefault();
            }
            if (humanModel == null)
            {
                _launchingSoloRun = false;
                return;
            }

            int asc = 0;
            try
            {
                asc = screen._ascensionPanel != null
                    ? screen._ascensionPanel.Ascension
                    : (screen._lobby?.Ascension ?? _cfg.Ascension);
            }
            catch
            {
                asc = screen._lobby?.Ascension ?? _cfg.Ascension;
            }

            _cfg.HumanCharacter = Config.NormalizeChar(humanModel.Id.Entry);
            _cfg.Ascension = Math.Clamp(asc, 0, 10);
            _cfg.Save(_configPath);

            try
            {
                screen._embarkButton?.Disable();
                screen._backButton?.Disable();
            }
            catch { }

            try
            {
                string? transSfx = humanModel.CharacterTransitionSfx;
                if (!string.IsNullOrWhiteSpace(transSfx))
                {
                    SfxCmd.Play(transSfx);
                }
            }
            catch { }

            Log.Info($"[NativeLobbyBotPanel] Embarking 1P Spire Dojo ({humanModel.Id.Entry}, A{_cfg.Ascension}) via isolated SpireDojoRun.");
            CloseAllPopovers();
            if (GodotObject.IsInstanceValid(_dojoBadge))
            {
                _dojoBadge.Visible = false;
            }

            _ = LaunchSpireDojoRunAsync(screen, humanModel, _cfg.Ascension);
        }
        catch (Exception e)
        {
            _launchingSoloRun = false;
            Log.Error($"[NativeLobbyBotPanel] LaunchSpireDojoRun setup failed: {e}");
            try
            {
                screen._embarkButton?.Enable();
                screen._backButton?.Enable();
            }
            catch { }
        }
    }

    private async Task LaunchSpireDojoRunAsync(NCharacterSelectScreen screen, CharacterModel humanModel, int asc)
    {
        try
        {
            string? err = await SpireDojoRun.LaunchNewRunAsync(humanModel, asc);
            if (string.IsNullOrEmpty(err))
            {
                UnbindLobby();
                if (GodotObject.IsInstanceValid(screen) && screen._lobby != null)
                {
                    try { screen.CleanUpLobby(disconnectSession: true); } catch { }
                }
            }
            else
            {
                Log.Error($"[NativeLobbyBotPanel] Spire Dojo launch failed: {err}");
                _launchingSoloRun = false;
                if (GodotObject.IsInstanceValid(screen))
                {
                    try
                    {
                        screen._embarkButton?.Enable();
                        screen._backButton?.Enable();
                        if (screen._lobby != null)
                        {
                            BindSoloLobby(screen, screen._lobby, preserveExistingBots: false);
                        }
                    }
                    catch { }
                }
            }
        }
        catch (Exception e)
        {
            Log.Error($"[NativeLobbyBotPanel] LaunchSpireDojoRunAsync exception: {e}");
            _launchingSoloRun = false;
        }
    }

    internal void LaunchStagedSoloRun(NCharacterSelectScreen screen)
    {
        if (_launchingSoloRun || _soloBots.Count == 0) return;

        // Resolve human character (supporting STS2's Random character button cleanly!)
        CharacterModel? humanModel = null;
        if (screen._selectedButton != null && !screen._selectedButton.IsLocked)
        {
            if (screen._selectedButton.IsRandom)
            {
                List<CharacterModel> allChars = ModelDb.AllCharacters.ToList();
                if (allChars.Count > 0)
                {
                    humanModel = allChars[new Random().Next(allChars.Count)];
                }
            }
            else
            {
                humanModel = screen._selectedButton.Character;
            }
        }
        humanModel ??= screen._lobby?.LocalPlayer.character;

        int asc = 0;
        try
        {
            asc = screen._ascensionPanel != null
                ? screen._ascensionPanel.Ascension
                : (screen._lobby?.Ascension ?? _cfg.Ascension);
        }
        catch
        {
            asc = screen._lobby?.Ascension ?? _cfg.Ascension;
        }

        LaunchStagedSoloRunCore(
            screen,
            humanModel,
            asc,
            dread: false,
            setScreenButtonsEnabled: enabled =>
            {
                if (enabled)
                {
                    screen._embarkButton?.Enable();
                    screen._backButton?.Enable();
                }
                else
                {
                    screen._embarkButton?.Disable();
                    screen._backButton?.Disable();
                }
            },
            lobbyOf: () => screen._lobby,
            cleanUpLobby: () => screen.CleanUpLobby(disconnectSession: true),
            rebind: lobby => BindSoloLobby(screen, lobby, preserveExistingBots: true));
    }

    /// <summary>
    /// Writes the staged squad (and the human seat) into <see cref="Config"/> exactly as an embark would, so the
    /// next <see cref="AiPartyRun.LaunchNewRunAsync"/> (or a Standard ⇄ Dread lobby switch) sees the same squad.
    /// Dread launches never overwrite the player's Standard ascension preference.
    /// </summary>
    private void PersistSoloSquadToConfig(string humanEntry, int asc, bool dread, string?[]? stagedDisplayNames)
    {
        _cfg.HumanCharacter = humanEntry;
        _cfg.PartySize = Math.Clamp(1 + _soloBots.Count, 2, 4);
        if (!dread)
        {
            _cfg.Ascension = DreadModeLobbyHelper.EffectiveAscension(dread: false, asc);
        }
        EnsureConfigSlotArrays();

        for (int i = 0; i < _soloBots.Count && i < 3; i++)
        {
            SoloStagedBot b = _soloBots[i];
            string ch = Config.NormalizeChar(b.CharacterEntry);
            string normPers = BotPersonality.Normalize(b.Personality);
            _cfg.AiCharacters[i] = ch;
            _cfg.AiPersonalities[i] = normPers;
            _cfg.AiArchetypes[i] = ArchetypeTilt.NormalizeArchetype(ch, b.Archetype);
            _cfg.AiNames[i] = BotNameGenerator.Sanitize(b.CustomName);
            _cfg.SeatQuirks[i] = string.IsNullOrWhiteSpace(b.Quirk)
                ? _cfg.GetSeatQuirk(i)
                : BotSoul.SanitizeQuirk(b.Quirk);
            _cfg.SeatOceans[i] = BotSoul.CanonicalOceanForPersonality(normPers);
            if (stagedDisplayNames != null && i < stagedDisplayNames.Length)
            {
                stagedDisplayNames[i] = b.DisplayName;
            }
        }
        _cfg.Save(_configPath);
    }

    private void LaunchStagedSoloRunCore(
        Control screen,
        CharacterModel? humanModel,
        int asc,
        bool dread,
        Action<bool> setScreenButtonsEnabled,
        Func<StartRunLobby?> lobbyOf,
        Action cleanUpLobby,
        Action<StartRunLobby> rebind,
        string? seedOverride = null,
        IReadOnlyList<ModifierModel>? modifiersOverride = null,
        bool isCustom = false,
        GameMode? gameModeOverride = null)
    {
        if (_launchingSoloRun || _soloBots.Count == 0) return;
        _launchingSoloRun = true;

        try
        {
            // Commit any active custom name before reading staged bots
            CommitPopoverNameIfFocused();

            string humanEntry = Config.NormalizeChar(humanModel?.Id.Entry ?? _cfg.HumanCharacter);
            int effAsc = DreadModeLobbyHelper.EffectiveAscension(dread, asc);

            // Persist staged squad into Config (using LocalAiHostNetService + isolated saved_ai_run.json)
            string?[] stagedDisplayNames = new string?[3];
            PersistSoloSquadToConfig(humanEntry, effAsc, dread, stagedDisplayNames);
            HybridHostBridge.SetPendingSoloLaunchNames(stagedDisplayNames);

            try { setScreenButtonsEnabled(false); } catch { }

            // Play tactile transition SFX matching STS2's embark feel
            try
            {
                string? transSfx = humanModel?.CharacterTransitionSfx;
                if (!string.IsNullOrWhiteSpace(transSfx))
                {
                    SfxCmd.Play(transSfx);
                }
            }
            catch { }

            string customTag = isCustom ? $", CUSTOM({modifiersOverride?.Count ?? 0} mods)" : "";
            Log.Info($"[NativeLobbyBotPanel] Embarking Solo + {_soloBots.Count} AI bot(s) ({humanEntry}, A{effAsc}{(dread ? ", DREAD" : "")}{customTag}) via AiPartyRun.");
            CloseAllPopovers();
            if (GodotObject.IsInstanceValid(_panel))
            {
                _panel.Visible = false;
            }

            _ = LaunchStagedSoloRunAsync(screen, dread, effAsc, setScreenButtonsEnabled, lobbyOf, cleanUpLobby, rebind, seedOverride, modifiersOverride, isCustom, gameModeOverride);
        }
        catch (Exception e)
        {
            _launchingSoloRun = false;
            HybridHostBridge.ClearPendingSoloLaunchNames();
            Log.Error($"[NativeLobbyBotPanel] LaunchStagedSoloRun setup failed: {e}");
            try { setScreenButtonsEnabled(true); } catch { }
        }
    }

    private async Task LaunchStagedSoloRunAsync(
        Control screen,
        bool dread,
        int asc,
        Action<bool> setScreenButtonsEnabled,
        Func<StartRunLobby?> lobbyOf,
        Action cleanUpLobby,
        Action<StartRunLobby> rebind,
        string? seedOverride = null,
        IReadOnlyList<ModifierModel>? modifiersOverride = null,
        bool isCustom = false,
        GameMode? gameModeOverride = null)
    {
        try
        {
            string? err = await AiPartyRun.LaunchNewRunAsync(
                _cfg,
                seedOverride: seedOverride,
                useDreadMode: dread,
                ascensionOverride: asc,
                modifiersOverride: modifiersOverride,
                isCustom: isCustom,
                gameModeOverride: gameModeOverride);
            if (string.IsNullOrEmpty(err))
            {
                UnbindLobby();
                if (GodotObject.IsInstanceValid(screen) && lobbyOf() != null)
                {
                    try { cleanUpLobby(); } catch { }
                }
            }
            else
            {
                Log.Error($"[NativeLobbyBotPanel] Solo AI launch failed: {err}");
                HybridHostBridge.ClearPendingSoloLaunchNames();
                _launchingSoloRun = false;
                if (GodotObject.IsInstanceValid(screen))
                {
                    try
                    {
                        setScreenButtonsEnabled(true);
                        StartRunLobby? lobby = lobbyOf();
                        if (lobby != null)
                        {
                            rebind(lobby);
                        }
                    }
                    catch { }
                }
            }
        }
        catch (Exception e)
        {
            Log.Error($"[NativeLobbyBotPanel] LaunchStagedSoloRunAsync exception: {e}");
            HybridHostBridge.ClearPendingSoloLaunchNames();
            _launchingSoloRun = false;
        }
    }

    public void RefreshNow()
    {
        _lastStateSig = "";
        UpdatePanelState(force: true);
    }

#if !WORKSHOP_BUILD
    internal bool OpenSoloBotPopoverForAudit(int slot = 0)
    {
        if (_mode != LobbyMode.SoloStaging || slot < 0 || slot >= _soloBots.Count) return false;
        if (_collapsed)
        {
            _collapsed = false;
            _foldBtn.Text = "▾";
            _bodyBox.Visible = true;
        }
        CloseSettingsPopover();
        _popoverSoloSlot = slot;
        _popoverMpBotId = null;
        RefreshNow();
        return GodotObject.IsInstanceValid(_botPopover) && _botPopover.Visible;
    }

    internal void CloseAllPopoversForAudit()
    {
        CloseAllPopovers();
        RefreshNow();
    }

    internal bool LaunchStagedSoloForAudit()
    {
        if (_startScreen == null || !GodotObject.IsInstanceValid(_startScreen)) return false;
        if (_soloBots.Count == 0) PopulateSoloBotsFromConfig();
        if (_soloBots.Count == 0) return false;
        LaunchStagedSoloRun(_startScreen);
        return true;
    }

    internal int StagedSoloBotCountForQa => _soloBots.Count;

    internal bool EmbarkPureSoloForQa()
    {
        if (_startScreen == null || !GodotObject.IsInstanceValid(_startScreen)) return false;
        if (_startScreen._embarkButton == null || !GodotObject.IsInstanceValid(_startScreen._embarkButton) || !_startScreen._embarkButton.IsEnabled)
            return false;
        _startScreen._embarkButton.ForceClick();
        return true;
    }

    internal NCharacterSelectScreen? GetStartScreenForAudit() =>
        _startScreen != null && GodotObject.IsInstanceValid(_startScreen) ? _startScreen : null;

    internal Control? GetPanelControlForAudit() =>
        GodotObject.IsInstanceValid(_panel) ? _panel : null;

    internal Rect2? GetPanelRectForAudit() =>
        GodotObject.IsInstanceValid(_panel) && _panel.Visible ? Sts2Theme.GetScreenRect(_panel) : null;

    internal Rect2? GetContentRectForAudit() =>
        GodotObject.IsInstanceValid(_panel) && _panel.Visible && GodotObject.IsInstanceValid(_rootVbox)
            ? Sts2Theme.GetScreenRect(_rootVbox)
            : null;

    internal Rect2? GetBotPopoverRectForAudit() =>
        GodotObject.IsInstanceValid(_botPopover) && _botPopover.Visible ? Sts2Theme.GetScreenRect(_botPopover) : null;

    internal Rect2? GetDojoBadgeRectForAudit() =>
        GodotObject.IsInstanceValid(_dojoBadge) && _dojoBadge.Visible ? Sts2Theme.GetScreenRect(_dojoBadge) : null;

    internal bool IsDojoBadgeVisibleForQa =>
        GodotObject.IsInstanceValid(_dojoBadge) && _dojoBadge.Visible;

    internal bool ApplyPresetForQa(int presetIndex)
    {
        if (presetIndex < 0 || presetIndex >= Sts2Theme.SquadPresets.Length) return false;
        OnApplySquadPreset(Sts2Theme.SquadPresets[presetIndex]);
        RefreshNow();
        return true;
    }

    internal bool AddBotForDevApi()
    {
        if (_mode != LobbyMode.SoloStaging && _mode != LobbyMode.MultiplayerStart) return false;
        if (!GodotObject.IsInstanceValid(_addBotBtn) || _addBotBtn.Disabled) return false;
        OnAddBotPressed();
        return true;
    }

    internal bool ClearSoloBotsForDevApi()
    {
        if (_mode != LobbyMode.SoloStaging) return false;
        OnClearSoloBotsPressed();
        return true;
    }

    internal Control? GetAddBotButtonControlForDevApi() =>
        GodotObject.IsInstanceValid(_addBotBtn) && _addBotBtn.IsVisibleInTree() ? _addBotBtn : null;

    internal Control? GetClearButtonControlForDevApi() =>
        GodotObject.IsInstanceValid(_soloClearBtn) && _soloClearBtn.IsVisibleInTree() ? _soloClearBtn : null;

    internal string GetSoloBotDisplayNameForQa(int slot = 0)
    {
        if (_mode != LobbyMode.SoloStaging || slot < 0 || slot >= _soloBots.Count) return "";
        return _soloBots[slot].DisplayName ?? "";
    }

    internal string RerollSoloBotNameForQa(int slot = 0)
    {
        if (_mode != LobbyMode.SoloStaging || slot < 0 || slot >= _soloBots.Count) return "";
        string rolled = BotNameGenerator.PickRandom(CollectSoloUsedNames(excludeSlot: -1));
        _soloBots[slot].CustomName = "";
        _soloBots[slot].DisplayName = rolled;
        SaveSlotCustomName(slot, "");
        RefreshNow();
        return rolled;
    }

    internal bool StageSoloRosterForQa(string humanChar, params string[] botChars)
    {
        if (_mode != LobbyMode.SoloStaging || _startScreen == null || !GodotObject.IsInstanceValid(_startScreen))
            return false;
        if (botChars == null || botChars.Length == 0 || botChars.Length > 3)
            return false;

        string normHuman = Config.NormalizeChar(humanChar);
        _cfg.HumanCharacter = normHuman;

        // Click matching human character button on NCharacterSelectScreen if visible
        try
        {
            Queue<Node> q = new Queue<Node>();
            q.Enqueue(_startScreen);
            int visited = 0;
            while (q.Count > 0 && visited < 800)
            {
                Node n = q.Dequeue();
                visited++;
                if (!GodotObject.IsInstanceValid(n)) continue;
                if (n is NCharacterSelectButton cb && !cb.IsLocked && !cb.IsRandom
                    && cb.Character != null
                    && string.Equals(cb.Character.Id.Entry, normHuman, StringComparison.OrdinalIgnoreCase))
                {
                    cb.ForceClick();
                    break;
                }
                int cnt = n.GetChildCount();
                for (int i = 0; i < cnt; i++) q.Enqueue(n.GetChild(i));
            }
        }
        catch { }

        _soloBots.Clear();
        List<string> usedNames = new List<string>(botChars.Length);
        for (int i = 0; i < botChars.Length; i++)
        {
            string ch = Config.NormalizeChar(botChars[i]);
            string name = BotNameGenerator.PickRandom(usedNames);
            usedNames.Add(name);
            _soloBots.Add(new SoloStagedBot
            {
                CharacterEntry = ch,
                DisplayName = name,
                CustomName = "",
                Archetype = ArchetypeTilt.Auto,
                Personality = BotPersonality.Balanced,
                Quirk = _cfg.GetSeatQuirk(i),
            });
        }

        _cfg.PartySize = 1 + _soloBots.Count;
        CloseAllPopovers();
        RefreshNow();
        return _soloBots.Count == botChars.Length;
    }
#endif

    public void Tick()
    {
        if (_mode == LobbyMode.None)
        {
            if (GodotObject.IsInstanceValid(_panel) && _panel.Visible)
            {
                _panel.Visible = false;
                CloseAllPopovers();
            }
            if (GodotObject.IsInstanceValid(_dojoBadge) && _dojoBadge.Visible)
            {
                _dojoBadge.Visible = false;
            }
            return;
        }

        // Responsive Escape / Cancel popover close (checked every frame for snappy gamepad/KB feel)
        HandleEscapeClose();

        ulong now = Time.GetTicksMsec();
        if (now - _lastTickMs < 180)
        {
            return;
        }
        _lastTickMs = now;
        UpdatePanelState(force: false);
    }

    private void HandleEscapeClose()
    {
        bool escDown = Input.IsKeyPressed(Key.Escape);
        bool triggered = escDown && !_escWasDown;
        _escWasDown = escDown;

        if (!triggered) return;
        if (Entry.OptionsOverlay?.IsVisible == true) return;

        if (IsPopoverNameEditing())
        {
            // Exit name editing cleanly without dismissing the whole popover
            Sts2ModalShell.NotifyEscapeDismissed();
            CommitPopoverNameIfFocused();
            return;
        }

        if ((GodotObject.IsInstanceValid(_botPopover) && _botPopover.Visible)
            || (GodotObject.IsInstanceValid(_settingsPopover) && _settingsPopover.Visible))
        {
            Sts2ModalShell.NotifyEscapeDismissed();
            CloseAllPopovers();
            RefreshNow();
        }
    }

    private void UpdatePanelState(bool force)
    {
        if (!GodotObject.IsInstanceValid(_panel)) return;

        if (RunManager.Instance != null && RunManager.Instance.IsInProgress)
        {
            ClearEntryMode();
            UnbindLobby();
            return;
        }

        // Update responsive scale whenever viewport changes
        Vector2 vp = GetViewportSize();
        float newScale = Sts2Theme.GetUiScale(vp);
        if (Math.Abs(newScale - _uiScale) > 0.01f || _lastViewportSize == Vector2.Zero)
        {
            ApplyStaticTheme(newScale);
            force = true;
        }

        if (_mode == LobbyMode.SoloStaging)
        {
            Control? soloScreen = BoundStartScreen();
            if (soloScreen == null || _startLobby == null
                || !ReferenceEquals(BoundScreenLobby(), _startLobby))
            {
                UnbindLobby();
                return;
            }

            if (_launchingSoloRun)
            {
                return;
            }

            bool vis = soloScreen.IsVisibleInTree();
            if (vis) _seenScreenVisible = true;
            else if (_seenScreenVisible || (Time.GetTicksMsec() - _boundAtMs > 2500))
            {
                UnbindLobby();
                return;
            }

            if (HideForDreadOverlay()) return;
            RenderSoloStagingLobby(force, vp);
            return;
        }

        if (_host == null || !_host.IsConnected)
        {
            UnbindLobby();
            return;
        }

        Control? mpScreen = _mode == LobbyMode.MultiplayerStart ? BoundStartScreen() : null;
        if (_mode == LobbyMode.MultiplayerStart && _startLobby != null && mpScreen != null)
        {
            if (!ReferenceEquals(BoundScreenLobby(), _startLobby))
            {
                UnbindLobby();
                return;
            }

            bool vis = mpScreen.IsVisibleInTree();
            if (vis) _seenScreenVisible = true;
            else if (_seenScreenVisible || (Time.GetTicksMsec() - _boundAtMs > 2500))
            {
                UnbindLobby();
                return;
            }

            if (HideForDreadOverlay()) return;
            RenderMultiplayerStartLobby(_startLobby, force, vp);
            return;
        }

        if (_mode == LobbyMode.MultiplayerLoad && _loadLobby != null && _loadScreen != null)
        {
            if (!GodotObject.IsInstanceValid(_loadScreen) || !ReferenceEquals(_loadScreen._runLobby, _loadLobby))
            {
                UnbindLobby();
                return;
            }

            bool vis = _loadScreen.IsVisibleInTree();
            if (vis) _seenScreenVisible = true;
            else if (_seenScreenVisible || (Time.GetTicksMsec() - _boundAtMs > 2500))
            {
                UnbindLobby();
                return;
            }

            RenderLoadLobby(_loadLobby, force, vp);
            return;
        }

        UnbindLobby();
    }

    // ---- Mode 1: Multiplayer Host (StartRunLobby) ----

    private void RenderMultiplayerStartLobby(StartRunLobby lobby, bool force, Vector2 vp)
    {
        UnifiedLobbyScreenKind kind = IsCustomBound()
            ? UnifiedLobbyScreenKind.Custom
            : (IsDreadBound() ? UnifiedLobbyScreenKind.Dread : UnifiedLobbyScreenKind.CharacterSelect);
        if (UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(kind, UnifiedLobbyNetRole.Host, ActiveEntryMode)
            != UnifiedPanelBinding.MultiplayerHost)
        {
            _panel.Visible = false;
            _dojoBadge.Visible = false;
            CloseAllPopovers();
            return;
        }

        _dojoBadge.Visible = false;
        if (!force && IsPopoverNameEditing()) return;

        bool customBound = IsCustomBound();
        int customMods = customBound ? BoundCustomModifierCount() : 0;
        string customMode = customBound ? BoundCustomGameModeName() : "";

        bool hostReady = false;
        List<StartRunLobbyPlayer> bots = new List<StartRunLobbyPlayer>(3);
        StringBuilder sig = new StringBuilder(160);
        sig.Append("MP|").Append(kind).Append('|').Append(customMods).Append('|').Append(customMode)
           .Append('|').Append(lobby.Players.Count).Append('|').Append(lobby._maxPlayers)
           .Append('|').Append(lobby._isBeginningRun ? '1' : '0')
           .Append('|').Append(_cfg.BotTemperature.ToString("F2"))
           .Append('|').Append(_cfg.TrashTalkLevel)
           .Append('|').Append(_popoverMpBotId?.ToString() ?? "-")
           .Append('|').Append(_settingsOpen ? 'S' : 's');

        for (int i = 0; i < lobby.Players.Count; i++)
        {
            StartRunLobbyPlayer p = lobby.Players[i];
            if (p.id == lobby.NetService.NetId) hostReady = p.isReady;
            if (HybridHostBridge.IsBotPeer(p.id))
            {
                bots.Add(p);
                string chEntry = p.character?.Id.Entry ?? "IRONCLAD";
                string arch = ArchetypeTilt.NormalizeArchetype(chEntry, HybridHostBridge.GetBotArchetype(p.id));
                string pers = HybridHostBridge.GetBotPersonality(p.id);
                sig.Append('|').Append(p.id)
                   .Append(':').Append(HybridHostBridge.GetBotDisplayName(p.id))
                   .Append(':').Append(chEntry)
                   .Append(':').Append(arch)
                   .Append(':').Append(pers)
                   .Append(':').Append(p.isReady ? 'R' : 'W');
            }
            else
            {
                // Human seat characters feed the distinct seat palette of every bot card.
                sig.Append("|h").Append(i).Append(':').Append(p.character?.Id.Entry ?? "");
            }
        }
        sig.Append('|').Append(hostReady ? 'H' : 'h');

        string nextSig = sig.ToString();
        if (!force && nextSig == _lastStateSig && vp == _lastViewportSize && _panel.Visible)
        {
            return;
        }
        _lastStateSig = nextSig;
        _lastViewportSize = vp;

        bool locked = hostReady || lobby._isBeginningRun;
        if (locked && _popoverMpBotId.HasValue)
        {
            CloseBotPopover();
        }
        else if (_popoverMpBotId.HasValue && !bots.Any(b => b.id == _popoverMpBotId.Value))
        {
            CloseBotPopover();
        }

        int maxPlayers = Math.Max(2, lobby._maxPlayers);
        int humans = lobby.Players.Count - bots.Count;

        _titleLbl.Text = "AI SQUAD";
        _seatBadgeLbl.Visible = true;
        _seatBadgeLbl.Text = $"{lobby.Players.Count}/{maxPlayers}";
        _foldBtn.Visible = true;
        _bodyBox.Visible = !_collapsed;
        _botRowsBox.Visible = true;
        _subtitleLbl.Text = customBound
            ? UnifiedMenuFlowHelper.BuildCustomSubtitle(isMultiplayer: true, humans, bots.Count, customMods, customMode)
            : (IsDreadBound()
                ? DreadModeLobbyHelper.BuildDreadSubtitle(humans, bots.Count)
                : $"{humans} Human · {bots.Count} AI Teammate{(bots.Count == 1 ? "" : "s")}");
        _subtitleLbl.Visible = true;

        _presetRow.Visible = true;
        RefreshPresetButtons(locked: locked, currentPersonalities: bots.Select(b => HybridHostBridge.GetBotPersonality(b.id)).ToList());

        RebuildMultiplayerBotCards(bots, locked);

        bool canAdd = UnifiedMenuFlowHelper.CanAddBotToLobby(humans, bots.Count, maxPlayers, locked)
            && HybridHostBridge.AllocateNextBotPeerId(lobby).HasValue;
        _addBotBtn.Visible = true;
        _addBotBtn.Disabled = !canAdd;
        _addBotBtn.Text = lobby.Players.Count >= maxPlayers
            ? $"Squad Full ({lobby.Players.Count}/{maxPlayers})"
            : (locked ? "Unready to Edit Squad" : "+ Add AI Teammate");

        _loadQuickRow.Visible = false;
        _soloFooterRow.Visible = false;

        _hintLbl.Visible = true;
        _hintLbl.Text = bots.Count == 0
            ? (customBound
                ? "Add 1–3 AI bots to play Custom modifiers together!"
                : "Add 1–3 AI bots or invite Steam friends.")
            : "Click any bot card to customize · Bots auto-ready.";

        _panel.Visible = true;
        PositionPanelDeferred();

        if (_popoverMpBotId.HasValue && !_collapsed)
        {
            StartRunLobbyPlayer target = bots.FirstOrDefault(b => b.id == _popoverMpBotId.Value);
            if (target.id == _popoverMpBotId.Value)
            {
                RebuildBotPopoverForMp(target);
            }
        }
        if (_settingsOpen && !_collapsed)
        {
            RebuildSettingsPopover();
        }
    }

    // ---- Mode 2: Singleplayer Solo Staging (Standard / Dread / Custom) ----

    private void RenderSoloStagingLobby(bool force, Vector2 vp)
    {
        UnifiedLobbyScreenKind kind = IsCustomBound()
            ? UnifiedLobbyScreenKind.Custom
            : (IsDreadBound() ? UnifiedLobbyScreenKind.Dread : UnifiedLobbyScreenKind.CharacterSelect);
        UnifiedPanelBinding binding = UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(
            kind,
            UnifiedLobbyNetRole.Singleplayer,
            ActiveEntryMode,
            _soloBots.Count);

        if (binding == UnifiedPanelBinding.DojoBadge)
        {
            _panel.Visible = false;
            CloseAllPopovers();
            if (force || !_dojoBadge.Visible || vp != _lastViewportSize)
            {
                _lastViewportSize = vp;
                _dojoBadge.Visible = true;
                PositionDojoBadgeDeferred();
            }
            return;
        }

        if (binding != UnifiedPanelBinding.SoloDrawer && binding != UnifiedPanelBinding.SoloExpanded)
        {
            _panel.Visible = false;
            _dojoBadge.Visible = false;
            CloseAllPopovers();
            return;
        }

        _dojoBadge.Visible = false;
        if (!force && IsPopoverNameEditing()) return;

        bool compactDrawer = binding == UnifiedPanelBinding.SoloDrawer;
        bool customSolo = IsCustomBound();
        int customMods = customSolo ? BoundCustomModifierCount() : 0;
        string customMode = customSolo ? BoundCustomGameModeName() : "";

        string humanChar = BoundHumanCharacterEntry();
        bool dreadSolo = IsDreadBound();
        bool offerModeSwitch = ShouldOfferSoloModeSwitch();
        int asc = 0;
        try { asc = dreadSolo ? DreadModeLobbyHelper.DreadAscension : (_startScreen?._ascensionPanel?.Ascension ?? _customScreen?._ascensionPanel?.Ascension ?? _startLobby?.Ascension ?? 0); } catch { }

        StringBuilder sig = new StringBuilder(160);
        sig.Append("SOLO|").Append(kind).Append('|').Append(compactDrawer ? 'C' : 'E')
           .Append('|').Append(customMods).Append('|').Append(customMode)
           .Append('|').Append(humanChar).Append('|').Append(asc)
           .Append('|').Append(dreadSolo ? 'D' : 'd').Append(offerModeSwitch ? 'M' : 'm')
           .Append('|').Append(_soloBots.Count)
           .Append('|').Append(_cfg.BotTemperature.ToString("F2"))
           .Append('|').Append(_cfg.TrashTalkLevel)
           .Append('|').Append(_popoverSoloSlot)
           .Append('|').Append(_settingsOpen ? 'S' : 's');

        for (int i = 0; i < _soloBots.Count; i++)
        {
            SoloStagedBot b = _soloBots[i];
            sig.Append('|').Append(i)
               .Append(':').Append(b.DisplayName)
               .Append(':').Append(b.CharacterEntry)
               .Append(':').Append(b.Archetype)
               .Append(':').Append(b.Personality);
        }

        string nextSig = sig.ToString();
        if (!force && nextSig == _lastStateSig && vp == _lastViewportSize && _panel.Visible)
        {
            return;
        }
        _lastStateSig = nextSig;
        _lastViewportSize = vp;

        if (compactDrawer)
        {
            CloseBotPopover();
            _collapsed = false;
            _titleLbl.Text = UnifiedMenuFlowHelper.BuildCompactDrawerLabel(0);
            _seatBadgeLbl.Visible = false;
            _foldBtn.Visible = false;
            _bodyBox.Visible = true;
            _presetRow.Visible = false;
            _subtitleLbl.Visible = false;
            _botRowsBox.Visible = false;
            ClearChildren(_botRowsBox);
            _loadQuickRow.Visible = false;
            _soloFooterRow.Visible = false;
            _hintLbl.Visible = true;
            _hintLbl.Text = MainMenuSingleplayerSlotHelper.SoloDrawerSaveHintText;
            _addBotBtn.Visible = true;
            _addBotBtn.Disabled = false;
            _addBotBtn.Text = "+ Add Bot";
            _panel.Visible = true;
            PositionPanelDeferred();
            if (_settingsOpen)
            {
                RebuildSettingsPopover();
            }
            return;
        }

        if (_popoverSoloSlot >= _soloBots.Count)
        {
            CloseBotPopover();
        }

        int totalParty = 1 + _soloBots.Count;
        _titleLbl.Text = "AI SQUAD";
        _seatBadgeLbl.Visible = true;
        _seatBadgeLbl.Text = _soloBots.Count == 0 ? "Solo" : $"{totalParty}/4";
        _foldBtn.Visible = true;
        _bodyBox.Visible = !_collapsed;
        _botRowsBox.Visible = true;
        _subtitleLbl.Visible = _soloBots.Count > 0 || dreadSolo || customSolo;
        _subtitleLbl.Text = customSolo
            ? UnifiedMenuFlowHelper.BuildCustomSubtitle(isMultiplayer: false, 1, _soloBots.Count, customMods, customMode)
            : (dreadSolo
                ? DreadModeLobbyHelper.BuildDreadSubtitle(1, _soloBots.Count)
                : $"1 Human · {_soloBots.Count} AI Teammate{(_soloBots.Count == 1 ? "" : "s")}");

        _presetRow.Visible = true;
        RefreshPresetButtons(locked: false, currentPersonalities: _soloBots.Select(b => b.Personality).ToList());

        RebuildSoloBotCards();

        _addBotBtn.Visible = true;
        _addBotBtn.Disabled = _soloBots.Count >= 3;
        _addBotBtn.Text = _soloBots.Count >= 3
            ? "Squad Full (4/4)"
            : "+ Add AI Teammate";

        _loadQuickRow.Visible = false;

        _soloModeBtn.Visible = offerModeSwitch;
        _soloModeBtn.Text = DreadModeLobbyHelper.SoloModeSwitchLabel(dreadSolo);
        _soloModeBtn.TooltipText = DreadModeLobbyHelper.SoloModeSwitchTooltip(dreadSolo);
        if (_soloBots.Count > 0)
        {
            _soloFooterRow.Visible = true;
            _soloClearBtn.Visible = true;
            _soloReadyLbl.Text = customSolo
                ? $"✓ {totalParty}P Custom · Press Embark!"
                : (dreadSolo
                    ? $"☠ {totalParty}P Dread · Press Embark!"
                    : $"✓ {totalParty}P Co-op · Press Embark!");
            _hintLbl.Visible = false;
        }
        else
        {
            _soloFooterRow.Visible = offerModeSwitch;
            _soloClearBtn.Visible = false;
            _soloReadyLbl.Text = "";
            _hintLbl.Visible = true;
            _hintLbl.Text = dreadSolo
                ? "Add 1–3 AI teammates, or press Embark for a vanilla solo Dread run."
                : "Add 1–3 AI teammates, or press Embark for Solo.";
        }

        _panel.Visible = true;
        PositionPanelDeferred();

        if (_popoverSoloSlot >= 0 && _popoverSoloSlot < _soloBots.Count && !_collapsed)
        {
            RebuildBotPopoverForSolo(_popoverSoloSlot);
        }
        if (_settingsOpen && !_collapsed)
        {
            RebuildSettingsPopover();
        }
    }

    // ---- Mode 3: Multiplayer Load Lobby (NMultiplayerLoadGameScreen) ----

    private void RenderLoadLobby(LoadRunLobby lobby, bool force, Vector2 vp)
    {
        List<SerializablePlayer> savedBots = lobby.Run?.Players != null
            ? lobby.Run.Players.Where(p => HybridHostBridge.IsBotPeer(p.NetId)).ToList()
            : new List<SerializablePlayer>();

        bool hasSavedBots = savedBots.Count > 0;
        if (!hasSavedBots || !LobbyEntryPolicy.ShouldShowBotPanel(ActiveEntryMode, isMpLoadWithBots: hasSavedBots))
        {
            _panel.Visible = false;
            _dojoBadge.Visible = false;
            CloseAllPopovers();
            return;
        }
        _dojoBadge.Visible = false;

        StringBuilder sig = new StringBuilder(140);
        sig.Append("LOAD|").Append(lobby.Players.Count)
           .Append('|').Append(_cfg.BotTemperature.ToString("F2"))
           .Append('|').Append(_cfg.TrashTalkLevel)
           .Append('|').Append(_settingsOpen ? 'S' : 's');

        List<(ulong BotId, string Name, string CharEntry, string State, bool Ready, string Personality)> rows =
            new List<(ulong, string, string, string, bool, string)>(savedBots.Count);
        foreach (SerializablePlayer sb in savedBots)
        {
            int idx = lobby.Players.FindIndex(p => p.id == sb.NetId);
            bool joined = idx >= 0;
            bool ready = joined && lobby.Players[idx].isReady;
            string name = HybridHostBridge.GetBotDisplayName(sb.NetId);
            string chEntry = sb.CharacterId?.Entry ?? "IRONCLAD";
            string state = ready ? "Ready" : (joined ? "Joined" : "Rejoining...");
            string pers = HybridHostBridge.GetBotPersonality(sb.NetId);
            rows.Add((sb.NetId, name, chEntry, state, ready, pers));
            sig.Append('|').Append(sb.NetId).Append(':').Append(name).Append(':').Append(chEntry).Append(':').Append(state).Append(':').Append(pers);
        }

        string nextSig = sig.ToString();
        if (!force && nextSig == _lastStateSig && vp == _lastViewportSize && _panel.Visible)
        {
            return;
        }
        _lastStateSig = nextSig;
        _lastViewportSize = vp;

        int totalSaved = lobby.Run?.Players.Count ?? lobby.Players.Count;
        _titleLbl.Text = "SAVED AI SQUAD";
        _seatBadgeLbl.Visible = true;
        _seatBadgeLbl.Text = $"{lobby.Players.Count}/{totalSaved}";
        _foldBtn.Visible = true;
        _bodyBox.Visible = !_collapsed;
        _botRowsBox.Visible = true;
        _subtitleLbl.Visible = true;
        _subtitleLbl.Text = $"{savedBots.Count} AI teammate{(savedBots.Count == 1 ? "" : "s")} auto-rejoined";

        _presetRow.Visible = false;
        _addBotBtn.Visible = false;
        _soloFooterRow.Visible = false;

        RebuildLoadBotCards(rows);

        _loadQuickRow.Visible = true;
        RefreshLoadQuickButtons();

        _hintLbl.Visible = true;
        _hintLbl.Text = "Click a personality tag to swap, or Embark to resume.";

        _panel.Visible = true;
        PositionPanelDeferred();

        if (_settingsOpen && !_collapsed)
        {
            RebuildSettingsPopover();
        }
    }

    // ---- Card Builders ----

    private void RebuildMultiplayerBotCards(List<StartRunLobbyPlayer> bots, bool locked)
    {
        ClearChildren(_botRowsBox);
        _popoverAnchorCard = null;
        string[] mpParty = MpLobbyParty();

        for (int i = 0; i < bots.Count; i++)
        {
            StartRunLobbyPlayer bot = bots[i];
            ulong botId = bot.id;
            string charEntry = bot.character?.Id.Entry ?? "IRONCLAD";
            string name = HybridHostBridge.GetBotDisplayName(botId);
            string arch = ArchetypeTilt.NormalizeArchetype(charEntry, HybridHostBridge.GetBotArchetype(botId));
            string pers = HybridHostBridge.GetBotPersonality(botId);
            bool selected = _popoverMpBotId.HasValue && _popoverMpBotId.Value == botId;

            Button card = BuildClickableBotCard(
                name: name,
                charEntry: charEntry,
                seatColor: SeatColors.Ui(mpParty, MpLobbySeat(botId)),
                archetype: arch,
                personality: pers,
                isSelected: selected,
                isReadyBadge: locked || bot.isReady,
                disabled: locked,
                onClick: () =>
                {
                    if (_popoverMpBotId.HasValue && _popoverMpBotId.Value == botId)
                    {
                        CloseBotPopover();
                    }
                    else
                    {
                        CloseSettingsPopover();
                        _popoverMpBotId = botId;
                        _popoverSoloSlot = -1;
                    }
                    RefreshNow();
                });

            if (selected) _popoverAnchorCard = card;
            _botRowsBox.AddChild(card);
        }
    }

    private void RebuildSoloBotCards()
    {
        ClearChildren(_botRowsBox);
        _popoverAnchorCard = null;
        string[] soloParty = SoloLobbyParty();

        for (int i = 0; i < _soloBots.Count; i++)
        {
            int slot = i;
            SoloStagedBot bot = _soloBots[i];
            bool selected = _popoverSoloSlot == slot;

            Button card = BuildClickableBotCard(
                name: bot.DisplayName,
                charEntry: bot.CharacterEntry,
                seatColor: SeatColors.Ui(soloParty, slot + 1),
                archetype: bot.Archetype,
                personality: bot.Personality,
                isSelected: selected,
                isReadyBadge: false,
                disabled: false,
                onClick: () =>
                {
                    if (_popoverSoloSlot == slot)
                    {
                        CloseBotPopover();
                    }
                    else
                    {
                        CloseSettingsPopover();
                        _popoverSoloSlot = slot;
                        _popoverMpBotId = null;
                    }
                    RefreshNow();
                });

            if (selected) _popoverAnchorCard = card;
            _botRowsBox.AddChild(card);
        }
    }

    // ---- Distinct per-seat colors (SeatColorPalette) ----

    /// <summary>MP start-lobby party in lobby seat order (the order the run's players are created in).</summary>
    private string[] MpLobbyParty()
    {
        List<StartRunLobbyPlayer>? players = _startLobby?.Players;
        if (players == null || players.Count == 0) return Array.Empty<string>();
        string[] party = new string[players.Count];
        for (int i = 0; i < players.Count; i++) party[i] = players[i].character?.Id.Entry ?? "";
        return party;
    }

    private int MpLobbySeat(ulong playerId)
    {
        List<StartRunLobbyPlayer>? players = _startLobby?.Players;
        return players == null ? -1 : players.FindIndex(p => p.id == playerId);
    }

    /// <summary>Solo staging party: seat 0 = the human's selected character, seats 1..3 = staged bots.</summary>
    private string[] SoloLobbyParty()
    {
        string human = BoundHumanCharacterEntry();
        string[] party = new string[1 + _soloBots.Count];
        party[0] = human;
        for (int i = 0; i < _soloBots.Count; i++) party[i + 1] = _soloBots[i].CharacterEntry;
        return party;
    }

    private Button BuildClickableBotCard(
        string name,
        string charEntry,
        Color seatColor,
        string archetype,
        string personality,
        bool isSelected,
        bool isReadyBadge,
        bool disabled,
        Action onClick)
    {
        float s = _uiScale;
        int cardH = Math.Max(42, (int)Math.Round(50f * s));
        int portraitPx = Math.Max(26, (int)Math.Round(32f * s));
        Color charColor = seatColor; // distinct per-seat (SeatColorPalette), matches the in-run map pen hue
        Color border = isSelected
            ? Sts2Theme.BrassGold
            : new Color(charColor.R, charColor.G, charColor.B, 0.50f);

        Button cardBtn = new Button
        {
            Text = "",
            CustomMinimumSize = new Vector2(_innerWidth, cardH),
            Disabled = disabled,
            TooltipText = disabled
                ? "Unready to edit AI teammates"
                : $"Click to customize {name} ({Config.FormatCharTitle(charEntry)})",
        };
        Sts2Theme.StyleButton(
            cardBtn,
            fontSize: Sts2Theme.ScaledFont(12, s),
            accentBorder: border,
            primary: isSelected,
            allowFocus: true,
            padH: 6,
            padV: 4,
            radius: 8);
        cardBtn.Pressed += onClick;

        MarginContainer pad = new MarginContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        pad.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        int ph = Math.Max(6, (int)Math.Round(8f * s));
        int pv = Math.Max(4, (int)Math.Round(5f * s));
        pad.AddThemeConstantOverride("margin_left", ph);
        pad.AddThemeConstantOverride("margin_right", ph);
        pad.AddThemeConstantOverride("margin_top", pv);
        pad.AddThemeConstantOverride("margin_bottom", pv);
        cardBtn.AddChild(pad);

        HBoxContainer row = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        row.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(8f * s)));
        pad.AddChild(row);

        // Portrait frame
        PanelContainer portraitWrap = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        portraitWrap.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.ObsidianDeep,
            padH: 2,
            padV: 2));
        TextureRect portrait = Sts2Theme.MakePortrait(charEntry, portraitPx);
        portraitWrap.AddChild(portrait);
        row.AddChild(portraitWrap);

        // Middle text stack: Name + [Char · Personality · Archetype]
        VBoxContainer info = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        info.AddThemeConstantOverride("separation", 1);
        row.AddChild(info);

        Label nameLbl = new Label
        {
            Text = name,
            ClipText = true,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(nameLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 2);
        info.AddChild(nameLbl);

        HBoxContainer metaRow = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        metaRow.AddThemeConstantOverride("separation", Math.Max(4, (int)Math.Round(6f * s)));
        info.AddChild(metaRow);

        Label persLbl = new Label
        {
            Text = BotPersonality.FormatShortBadge(personality),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(persLbl, Sts2Theme.ScaledFont(11, s), BotPersonality.AccentColor(personality), bold: false, outlineSize: 1);
        metaRow.AddChild(persLbl);

        bool tilted = ArchetypeTilt.IsActive(archetype);
        Label archLbl = new Label
        {
            Text = tilted ? $"⚡ {archetype}" : Config.FormatCharTitle(charEntry),
            ClipText = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(
            archLbl,
            Sts2Theme.ScaledFont(11, s),
            tilted ? Sts2Theme.GoldText : charColor,
            bold: false,
            outlineSize: 1);
        metaRow.AddChild(archLbl);

        // Right chevron / ready glyph
        Label chevron = new Label
        {
            Text = disabled ? (isReadyBadge ? "✓" : "") : (isSelected ? "◂" : "⚙"),
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(
            chevron,
            Sts2Theme.ScaledFont(12, s),
            disabled ? Sts2Theme.EmeraldOk : (isSelected ? Sts2Theme.GoldText : Sts2Theme.MutedParchment),
            bold: true,
            outlineSize: 1);
        row.AddChild(chevron);

        return cardBtn;
    }

    private void RebuildLoadBotCards(List<(ulong BotId, string Name, string CharEntry, string State, bool Ready, string Personality)> rows)
    {
        ClearChildren(_botRowsBox);
        float s = _uiScale;
        int portraitPx = Math.Max(26, (int)Math.Round(30f * s));

        for (int i = 0; i < rows.Count; i++)
        {
            var info = rows[i];
            ulong botId = info.BotId;

            PanelContainer card = new PanelContainer();
            card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
                Sts2Theme.TinyOctagonDeep,
                padH: Math.Max(6, (int)Math.Round(8f * s)),
                padV: Math.Max(5, (int)Math.Round(6f * s))));

            HBoxContainer row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(8f * s)));
            card.AddChild(row);

            PanelContainer portraitWrap = new PanelContainer
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            };
            portraitWrap.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
                Sts2Theme.ObsidianDeep,
                padH: 2,
                padV: 2));
            portraitWrap.AddChild(Sts2Theme.MakePortrait(info.CharEntry, portraitPx));
            row.AddChild(portraitWrap);

            VBoxContainer textCol = new VBoxContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            textCol.AddThemeConstantOverride("separation", 1);
            row.AddChild(textCol);

            Label nameLbl = new Label
            {
                Text = info.Name,
                ClipText = true,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(nameLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 2);
            textCol.AddChild(nameLbl);

            Label statusLbl = new Label
            {
                Text = info.Ready ? $"✓ {info.State}" : $"⏳ {info.State}",
                ClipText = true,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(
                statusLbl,
                Sts2Theme.ScaledFont(11, s),
                info.Ready ? Sts2Theme.EmeraldOk : Sts2Theme.MutedParchment,
                bold: false,
                outlineSize: 1);
            textCol.AddChild(statusLbl);

            Button persBtn = new Button
            {
                Text = BotPersonality.FormatShortBadge(info.Personality),
                TooltipText = BotPersonality.FormatTooltip(info.Personality),
                CustomMinimumSize = new Vector2((int)Math.Round(78f * s), (int)Math.Round(26f * s)),
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            };
            Color persColor = BotPersonality.AccentColor(info.Personality);
            Sts2Theme.StyleButton(
                persBtn,
                fontSize: Sts2Theme.ScaledFont(11, s),
                accentBorder: new Color(persColor.R, persColor.G, persColor.B, 0.72f),
                textColor: persColor,
                allowFocus: true,
                padH: 6,
                padV: 3,
                radius: 6);
            persBtn.Pressed += () => OnCycleMpBotPersonality(botId);
            row.AddChild(persBtn);

            _botRowsBox.AddChild(card);
        }
    }

    // ---- Anchored Bot Config Popover ----

    private void RebuildBotPopoverForMp(StartRunLobbyPlayer bot)
    {
        ulong botId = bot.id;
        int slotIdx = HybridHostBridge.BotSlotIndex(botId);
        string charEntry = bot.character?.Id.Entry ?? "IRONCLAD";
        string displayName = HybridHostBridge.GetBotDisplayName(botId);
        string archetype = ArchetypeTilt.NormalizeArchetype(charEntry, HybridHostBridge.GetBotArchetype(botId));
        string personality = HybridHostBridge.GetBotPersonality(botId);
        string quirk = HybridHostBridge.GetBotQuirk(botId);
        string ocean = HybridHostBridge.GetBotOcean(botId);

        BuildBotPopoverContents(
            displayName: displayName,
            charEntry: charEntry,
            seatColor: SeatColors.Ui(MpLobbyParty(), MpLobbySeat(botId)),
            archetype: archetype,
            personality: personality,
            quirk: quirk,
            ocean: ocean,
            onPickCharacter: model =>
            {
                if (_startLobby == null || _host == null || !_host.IsConnected) return;
                HybridHostBridge.ChangeBotCharacterInStartLobby(_startLobby, _host, botId, model);
                Sts2Theme.TryPlayCharacterSfx(model);
                RefreshNow();
            },
            onCommitName: raw =>
            {
                string sanitized = BotNameGenerator.Sanitize(raw);
                string finalName = HybridHostBridge.SetBotCustomName(botId, sanitized);
                SaveSlotCustomName(slotIdx, sanitized);
                RefreshNow();
                return finalName;
            },
            onRerollName: () =>
            {
                string rolled = HybridHostBridge.RerollBotName(botId);
                SaveSlotCustomName(slotIdx, "");
                RefreshNow();
                return rolled;
            },
            onCycleArchetype: () =>
            {
                string next = ArchetypeTilt.NextArchetype(charEntry, HybridHostBridge.GetBotArchetype(botId));
                HybridHostBridge.SetBotArchetype(botId, next);
                SaveSlotArchetype(slotIdx, next);
                RefreshNow();
            },
            onCyclePersonality: () => OnCycleMpBotPersonality(botId),
            onRerollQuirk: () =>
            {
                string rolled = HybridHostBridge.RerollBotQuirk(botId);
                SaveSlotQuirk(slotIdx, rolled);
                RefreshNow();
                return rolled;
            },
            onRemove: () =>
            {
                CloseBotPopover();
                if (_startLobby != null && _host != null)
                {
                    HybridHostBridge.RemoveBotFromStartLobby(_startLobby, _host, botId);
                }
                RefreshNow();
            });
    }

    private void RebuildBotPopoverForSolo(int slot)
    {
        if (slot < 0 || slot >= _soloBots.Count)
        {
            CloseBotPopover();
            return;
        }
        SoloStagedBot bot = _soloBots[slot];
        string charEntry = bot.CharacterEntry;
        string quirk = string.IsNullOrWhiteSpace(bot.Quirk) ? _cfg.GetSeatQuirk(slot) : bot.Quirk;
        bot.Quirk = quirk;
        string ocean = BotSoul.CanonicalOceanForPersonality(bot.Personality);

        BuildBotPopoverContents(
            displayName: bot.DisplayName,
            charEntry: charEntry,
            seatColor: SeatColors.Ui(SoloLobbyParty(), slot + 1),
            archetype: bot.Archetype,
            personality: bot.Personality,
            quirk: quirk,
            ocean: ocean,
            onPickCharacter: model =>
            {
                if (slot < 0 || slot >= _soloBots.Count) return;
                string entry = Config.NormalizeChar(model.Id.Entry);
                _soloBots[slot].CharacterEntry = entry;
                _soloBots[slot].Archetype = ArchetypeTilt.NormalizeArchetype(entry, _soloBots[slot].Archetype);
                Sts2Theme.TryPlayCharacterSfx(model);
                RefreshNow();
            },
            onCommitName: raw =>
            {
                if (slot < 0 || slot >= _soloBots.Count) return raw;
                string sanitized = BotNameGenerator.Sanitize(raw);
                if (string.IsNullOrEmpty(sanitized))
                {
                    _soloBots[slot].CustomName = "";
                    _soloBots[slot].DisplayName = BotNameGenerator.PickRandom(CollectSoloUsedNames(excludeSlot: slot));
                }
                else
                {
                    _soloBots[slot].CustomName = sanitized;
                    _soloBots[slot].DisplayName = sanitized;
                }
                SaveSlotCustomName(slot, _soloBots[slot].CustomName);
                RefreshNow();
                return _soloBots[slot].DisplayName;
            },
            onRerollName: () =>
            {
                if (slot < 0 || slot >= _soloBots.Count) return "";
                string rolled = BotNameGenerator.PickRandom(CollectSoloUsedNames(excludeSlot: -1));
                _soloBots[slot].CustomName = "";
                _soloBots[slot].DisplayName = rolled;
                SaveSlotCustomName(slot, "");
                RefreshNow();
                return rolled;
            },
            onCycleArchetype: () =>
            {
                if (slot < 0 || slot >= _soloBots.Count) return;
                string next = ArchetypeTilt.NextArchetype(_soloBots[slot].CharacterEntry, _soloBots[slot].Archetype);
                _soloBots[slot].Archetype = next;
                SaveSlotArchetype(slot, next);
                RefreshNow();
            },
            onCyclePersonality: () =>
            {
                if (slot < 0 || slot >= _soloBots.Count) return;
                string next = BotPersonality.Next(_soloBots[slot].Personality);
                _soloBots[slot].Personality = next;
                SaveSlotPersonality(slot, next);
                RefreshNow();
            },
            onRerollQuirk: () =>
            {
                if (slot < 0 || slot >= _soloBots.Count) return "";
                List<string> used = new List<string>(_soloBots.Count);
                for (int i = 0; i < _soloBots.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(_soloBots[i].Quirk))
                        used.Add(_soloBots[i].Quirk);
                }
                string rolled = BotSoul.PickRandomQuirk(Random.Shared, excludeQuirk: _soloBots[slot].Quirk, avoidQuirks: used);
                _soloBots[slot].Quirk = rolled;
                SaveSlotQuirk(slot, rolled);
                RefreshNow();
                return rolled;
            },
            onRemove: () =>
            {
                CloseBotPopover();
                if (slot >= 0 && slot < _soloBots.Count)
                {
                    _soloBots.RemoveAt(slot);
                }
                RefreshNow();
            });
    }

    private void BuildBotPopoverContents(
        string displayName,
        string charEntry,
        Color seatColor,
        string archetype,
        string personality,
        string quirk,
        string ocean,
        Action<CharacterModel> onPickCharacter,
        Func<string, string> onCommitName,
        Func<string> onRerollName,
        Action onCycleArchetype,
        Action onCyclePersonality,
        Func<string> onRerollQuirk,
        Action onRemove)
    {
        ClearChildren(_botPopoverBody);
        _popoverNameEdit = null;

        float s = _uiScale;
        int popPadH = Math.Max(14, (int)Math.Round(15f * s));
        int popPadTop = Math.Max(12, (int)Math.Round(13f * s));
        int popPadBottom = Math.Max(14, (int)Math.Round(15f * s));
        float innerW = _popoverWidth - (popPadH * 2);
        Color charColor = seatColor;

        _botPopover.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            padH: popPadH,
            padTop: popPadTop,
            padBottom: popPadBottom,
            wide: false));
        _botPopover.CustomMinimumSize = new Vector2(_popoverWidth, 0);

        // Header: Portrait + Name + Character + Close ✕
        HBoxContainer head = new HBoxContainer { CustomMinimumSize = new Vector2(innerW, 0) };
        head.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(8f * s)));
        _botPopoverBody.AddChild(head);

        head.AddChild(Sts2Theme.MakePortrait(charEntry, Math.Max(26, (int)Math.Round(30f * s))));

        VBoxContainer headText = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        headText.AddThemeConstantOverride("separation", 0);
        head.AddChild(headText);

        Label hName = new Label { Text = displayName, ClipText = true, MouseFilter = Control.MouseFilterEnum.Ignore };
        Sts2Theme.StyleLabel(hName, Sts2Theme.ScaledFont(14, s), Sts2Theme.GoldText, bold: true, outlineSize: 2);
        headText.AddChild(hName);

        Label hChar = new Label { Text = Config.FormatCharTitle(charEntry), ClipText = true, MouseFilter = Control.MouseFilterEnum.Ignore };
        Sts2Theme.StyleLabel(hChar, Sts2Theme.ScaledFont(11, s), charColor, bold: false, outlineSize: 1);
        headText.AddChild(hChar);

        Button closeBtn = new Button
        {
            Text = "✕",
            TooltipText = "Close (Esc)",
            CustomMinimumSize = new Vector2((int)Math.Round(26f * s), (int)Math.Round(26f * s)),
        };
        Sts2Theme.StyleButton(closeBtn, fontSize: Sts2Theme.ScaledFont(12, s), allowFocus: true, padH: 4, padV: 2, radius: 6);
        closeBtn.Pressed += () =>
        {
            CloseBotPopover();
            RefreshNow();
        };
        head.AddChild(closeBtn);

        // Section 1: Character 6-Icon Picker Row
        Label charSecLbl = new Label { Text = "CLASS", MouseFilter = Control.MouseFilterEnum.Ignore };
        Sts2Theme.StyleLabel(charSecLbl, Sts2Theme.ScaledFont(10, s), Sts2Theme.MutedParchment, bold: true, outlineSize: 1);
        _botPopoverBody.AddChild(charSecLbl);

        HBoxContainer charRow = new HBoxContainer { CustomMinimumSize = new Vector2(innerW, 0) };
        charRow.AddThemeConstantOverride("separation", 4);
        _botPopoverBody.AddChild(charRow);

        List<CharacterModel> allChars = ModelDb.AllCharacters.ToList();
        int iconBtnSz = Math.Max(34, (int)Math.Round(40f * s));
        for (int i = 0; i < allChars.Count; i++)
        {
            CharacterModel model = allChars[i];
            string entry = model.Id.Entry;
            bool isCur = string.Equals(entry, charEntry, StringComparison.OrdinalIgnoreCase);
            Color cAccent = Sts2Theme.GetCharacterColor(entry);

            Button cBtn = new Button
            {
                Icon = Sts2Theme.GetCharacterIcon(entry),
                ExpandIcon = true,
                IconAlignment = HorizontalAlignment.Center,
                TooltipText = Config.FormatCharTitle(entry),
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(iconBtnSz, iconBtnSz),
            };
            if (cBtn.Icon == null)
            {
                cBtn.Text = Config.FormatCharTitle(entry).Substring(0, 2);
            }
            Sts2Theme.StyleButton(
                cBtn,
                fontSize: Sts2Theme.ScaledFont(11, s),
                accentBorder: isCur ? cAccent : Sts2Theme.BrassDim,
                primary: isCur,
                allowFocus: true,
                padH: 4,
                padV: 4,
                radius: 7);
            cBtn.Pressed += () => onPickCharacter(model);
            charRow.AddChild(cBtn);
        }

        // Section 2: Name Row (OSK-safe: non-editable until user explicitly clicks ✎!)
        Label nameSecLbl = new Label { Text = "NAME", MouseFilter = Control.MouseFilterEnum.Ignore };
        Sts2Theme.StyleLabel(nameSecLbl, Sts2Theme.ScaledFont(10, s), Sts2Theme.MutedParchment, bold: true, outlineSize: 1);
        _botPopoverBody.AddChild(nameSecLbl);

        HBoxContainer nameRow = new HBoxContainer { CustomMinimumSize = new Vector2(innerW, 0) };
        nameRow.AddThemeConstantOverride("separation", 4);
        _botPopoverBody.AddChild(nameRow);

        string lastCommitted = displayName;
        int rowH = Math.Max(26, (int)Math.Round(30f * s));
        LineEdit nameEdit = new LineEdit
        {
            Text = displayName,
            PlaceholderText = "Random name...",
            MaxLength = BotNameGenerator.MaxNameLength,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, rowH),
            Editable = false,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleLineEdit(nameEdit, fontSize: Sts2Theme.ScaledFont(12, s));
        _popoverNameEdit = nameEdit;

        void FinishNameEdit()
        {
            if (!GodotObject.IsInstanceValid(nameEdit)) return;
            string raw = nameEdit.Text;
            nameEdit.Editable = false;
            nameEdit.FocusMode = Control.FocusModeEnum.None;
            nameEdit.ReleaseFocus();
            if (raw != lastCommitted)
            {
                lastCommitted = onCommitName(raw);
                if (GodotObject.IsInstanceValid(nameEdit))
                {
                    nameEdit.Text = lastCommitted;
                }
            }
        }

        nameEdit.TextSubmitted += _ => FinishNameEdit();
        nameEdit.FocusExited += FinishNameEdit;
        nameRow.AddChild(nameEdit);

        Button editNameBtn = new Button
        {
            Text = "✎",
            TooltipText = "Edit bot name (tap to open keyboard)",
            CustomMinimumSize = new Vector2(rowH, rowH),
        };
        Sts2Theme.StyleButton(editNameBtn, fontSize: Sts2Theme.ScaledFont(13, s), allowFocus: true, padH: 4, padV: 2, radius: 6);
        editNameBtn.Pressed += () =>
        {
            if (!GodotObject.IsInstanceValid(nameEdit)) return;
            nameEdit.Editable = true;
            nameEdit.FocusMode = Control.FocusModeEnum.All;
            nameEdit.GrabFocus();
            nameEdit.SelectAll();
        };
        nameRow.AddChild(editNameBtn);

        Button rerollBtn = new Button
        {
            Text = "🎲",
            TooltipText = "Roll a random gamer tag",
            CustomMinimumSize = new Vector2(rowH, rowH),
        };
        Sts2Theme.StyleButton(rerollBtn, fontSize: Sts2Theme.ScaledFont(13, s), allowFocus: true, padH: 4, padV: 2, radius: 6);
        rerollBtn.Pressed += () =>
        {
            string rolled = onRerollName();
            lastCommitted = rolled;
            if (GodotObject.IsInstanceValid(nameEdit))
            {
                nameEdit.Text = rolled;
            }
        };
        nameRow.AddChild(rerollBtn);

        // Section 3: Archetype Tilt Cycle
        bool tilted = ArchetypeTilt.IsActive(archetype);
        Button archBtn = new Button
        {
            Text = tilted ? $"Build Focus: ⚡ {archetype}  ↻" : "Build Focus: Auto  ↻",
            TooltipText = "Tilt this bot's card drafts, shop buys, and upgrades toward an archetype",
            CustomMinimumSize = new Vector2(innerW, rowH),
            Alignment = HorizontalAlignment.Left,
        };
        Sts2Theme.StyleButton(
            archBtn,
            fontSize: Sts2Theme.ScaledFont(12, s),
            accentBorder: tilted ? Sts2Theme.BrassGold : Sts2Theme.BrassDim,
            textColor: tilted ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
            allowFocus: true,
            padH: 10,
            padV: 4,
            radius: 7);
        archBtn.Pressed += onCycleArchetype;
        _botPopoverBody.AddChild(archBtn);

        // Section 4: Personality Cycle
        Color persColor = BotPersonality.AccentColor(personality);
        Button persBtn = new Button
        {
            Text = $"Personality: {BotPersonality.FormatDisplayName(personality)}  ↻",
            TooltipText = BotPersonality.FormatTooltip(personality),
            CustomMinimumSize = new Vector2(innerW, rowH),
            Alignment = HorizontalAlignment.Left,
        };
        Sts2Theme.StyleButton(
            persBtn,
            fontSize: Sts2Theme.ScaledFont(12, s),
            accentBorder: new Color(persColor.R, persColor.G, persColor.B, 0.72f),
            textColor: persColor,
            allowFocus: true,
            padH: 10,
            padV: 4,
            radius: 7);
        persBtn.Pressed += onCyclePersonality;
        _botPopoverBody.AddChild(persBtn);

        // Section 4.5: Compact Spire Quirk + 🎲 Reroll Button
        HBoxContainer quirkRow = new HBoxContainer { CustomMinimumSize = new Vector2(innerW, rowH) };
        quirkRow.AddThemeConstantOverride("separation", 4);
        _botPopoverBody.AddChild(quirkRow);

        PanelContainer quirkPill = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, rowH),
            TooltipText = $"Spire Quirk: \"{quirk}\"\nOCEAN: {ocean}",
        };
        quirkPill.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.TinyOctagonDeep,
            padH: Math.Max(7, (int)Math.Round(8f * s)),
            padV: Math.Max(3, (int)Math.Round(4f * s))));
        Label quirkLbl = new Label
        {
            Text = $"“{quirk}”",
            ClipText = true,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(quirkLbl, Sts2Theme.ScaledFont(11, s), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        quirkPill.AddChild(quirkLbl);
        quirkRow.AddChild(quirkPill);

        Button rerollQuirkBtn = new Button
        {
            Text = "🎲",
            TooltipText = "Roll a new Spire quirk",
            CustomMinimumSize = new Vector2(rowH, rowH),
        };
        Sts2Theme.StyleButton(rerollQuirkBtn, fontSize: Sts2Theme.ScaledFont(13, s), allowFocus: true, padH: 4, padV: 2, radius: 6);
        rerollQuirkBtn.Pressed += () =>
        {
            string rolled = onRerollQuirk();
            if (!string.IsNullOrWhiteSpace(rolled) && GodotObject.IsInstanceValid(quirkLbl))
            {
                quirkLbl.Text = $"“{rolled}”";
                quirkPill.TooltipText = $"Spire Quirk: \"{rolled}\"\nOCEAN: {ocean}";
            }
        };
        quirkRow.AddChild(rerollQuirkBtn);

        // Section 5: Remove Bot
        Button removeBtn = new Button
        {
            Text = "✕ Remove Teammate",
            CustomMinimumSize = new Vector2(innerW, rowH),
        };
        Sts2Theme.StyleButton(
            removeBtn,
            fontSize: Sts2Theme.ScaledFont(12, s),
            accentBorder: new Color(Sts2Theme.DangerRed.R, Sts2Theme.DangerRed.G, Sts2Theme.DangerRed.B, 0.78f),
            textColor: Sts2Theme.DangerRed,
            allowFocus: true,
            padH: 10,
            padV: 4,
            radius: 7);
        removeBtn.Pressed += onRemove;
        _botPopoverBody.AddChild(removeBtn);

        _botPopover.Visible = true;
        PositionPopoversDeferred();
    }

    // ---- Anchored Squad Settings Popover (⚙) ----

    private void RebuildSettingsPopover()
    {
        ClearChildren(_settingsPopoverBody);

        float s = _uiScale;
        float popW = Math.Max(248f, (float)Math.Round(284f * s));
        int popPadH = Math.Max(14, (int)Math.Round(15f * s));
        int popPadTop = Math.Max(12, (int)Math.Round(13f * s));
        int popPadBottom = Math.Max(14, (int)Math.Round(15f * s));
        float innerW = popW - (popPadH * 2);
        int rowH = Math.Max(26, (int)Math.Round(30f * s));

        _settingsPopover.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            padH: popPadH,
            padTop: popPadTop,
            padBottom: popPadBottom,
            wide: false));
        _settingsPopover.CustomMinimumSize = new Vector2(popW, 0);

        HBoxContainer head = new HBoxContainer { CustomMinimumSize = new Vector2(innerW, 0) };
        head.AddThemeConstantOverride("separation", 6);
        _settingsPopoverBody.AddChild(head);

        Label title = new Label
        {
            Text = "⚙ SQUAD SETTINGS",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(title, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 2);
        head.AddChild(title);

        Button closeBtn = new Button
        {
            Text = "✕",
            TooltipText = "Close (Esc)",
            CustomMinimumSize = new Vector2((int)Math.Round(26f * s), (int)Math.Round(26f * s)),
        };
        Sts2Theme.StyleButton(closeBtn, fontSize: Sts2Theme.ScaledFont(12, s), allowFocus: true, padH: 4, padV: 2, radius: 6);
        closeBtn.Pressed += () =>
        {
            CloseSettingsPopover();
            RefreshNow();
        };
        head.AddChild(closeBtn);

        AddSettingRow(_settingsPopoverBody, innerW, rowH,
            $"Skill: {FormatVibeShort(_cfg.BotTemperature, _cfg.PersonalityChaos)}",
            "Cycle AI decision creativity (Grandmaster 0.0 · Balanced 0.5 · Chaos 1.2)",
            Sts2Theme.GoldText,
            OnCycleVibePressed);

        AddSettingRow(_settingsPopoverBody, innerW, rowH,
            $"Trash Talk: {Config.FormatTrashTalkLabel(_cfg.TrashTalkLevel)}",
            "Cycle teammate banter & roast intensity",
            _cfg.TrashTalkLevel >= 2 ? Sts2Theme.RoastHeader : Sts2Theme.ParchmentText,
            OnCycleTrashTalkPressed);

        AddSettingRow(_settingsPopoverBody, innerW, rowH,
            $"Speech Bubbles: {(_cfg.SpeechBubbles ? "ON" : "OFF")}",
            "Toggle in-combat AI callout bubbles",
            _cfg.SpeechBubbles ? Sts2Theme.EmeraldOk : Sts2Theme.MutedParchment,
            () =>
            {
                _cfg.SpeechBubbles = !_cfg.SpeechBubbles;
                if (!_cfg.SpeechBubbles) Entry.SpeechBubbles?.ClearAll();
                _cfg.Save(_configPath);
                RebuildSettingsPopover();
                RefreshNow();
            });

        AddSettingRow(_settingsPopoverBody, innerW, rowH,
            $"Map Doodles: {(_cfg.BotMapDrawing ? "ON" : "OFF")}",
            "Allow AI teammates to sketch proposed routes on the map",
            _cfg.BotMapDrawing ? Sts2Theme.EmeraldOk : Sts2Theme.MutedParchment,
            () =>
            {
                _cfg.BotMapDrawing = !_cfg.BotMapDrawing;
                _cfg.Save(_configPath);
                RebuildSettingsPopover();
                RefreshNow();
            });

        string speedLabel = _cfg.StepDelayMs <= 300 ? "Fast" : (_cfg.StepDelayMs <= 650 ? "Normal" : "Relaxed");
        AddSettingRow(_settingsPopoverBody, innerW, rowH,
            $"Bot Pacing: {speedLabel}",
            "Cycle pause between AI card plays",
            Sts2Theme.ParchmentText,
            () =>
            {
                _cfg.StepDelayMs = _cfg.StepDelayMs switch
                {
                    <= 300 => 550,
                    <= 650 => 950,
                    _ => 250,
                };
                _cfg.Save(_configPath);
                RebuildSettingsPopover();
                RefreshNow();
            });

        AddSettingRow(_settingsPopoverBody, innerW, rowH,
            $"Hold Wait: {Config.FormatHoldWaitLabel(_cfg.HoldWaitSeconds)}",
            "How long AI bots wait for your setup play before acting (10s / 16s / 25s / Until ▶ Go)",
            _cfg.HoldWaitSeconds <= 0 ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
            () =>
            {
                _cfg.HoldWaitSeconds = Config.NextHoldWaitSeconds(_cfg.HoldWaitSeconds);
                _cfg.Save(_configPath);
                RebuildSettingsPopover();
                RefreshNow();
            });

        AddSettingRow(_settingsPopoverBody, innerW, rowH,
            $"Low-Spec / Deck Saver: {(_cfg.LowSpecMode ? "ON" : "OFF")}",
            "Reduces CPU threads and uses lighter INT8 inference for battery life",
            _cfg.LowSpecMode ? Sts2Theme.GoldText : Sts2Theme.MutedParchment,
            () =>
            {
                _cfg.LowSpecMode = !_cfg.LowSpecMode;
                _cfg.Save(_configPath);
                if (string.Equals(_cfg.BrainMode, "purecs", StringComparison.OrdinalIgnoreCase))
                {
                    Entry.Coordinator?.ReloadBrain();
                }
                RebuildSettingsPopover();
                RefreshNow();
            });

        _settingsPopover.Visible = true;
        PositionPopoversDeferred();
    }

    private void AddSettingRow(VBoxContainer parent, float width, int height, string text, string tooltip, Color textColor, Action onPress)
    {
        Button btn = new Button
        {
            Text = text,
            TooltipText = tooltip,
            CustomMinimumSize = new Vector2(width, height),
            Alignment = HorizontalAlignment.Left,
        };
        Sts2Theme.StyleButton(
            btn,
            fontSize: Sts2Theme.ScaledFont(12, _uiScale),
            textColor: textColor,
            allowFocus: true,
            padH: 10,
            padV: 4,
            radius: 7);
        btn.Pressed += onPress;
        parent.AddChild(btn);
    }

    // ---- User Actions ----

    private void OnApplySquadPreset(Sts2Theme.SquadPreset preset)
    {
        int normChaos = BotSoul.NormalizePersonalityChaos(preset.Chaos);
        float normTemp = SquadSkillMath.NormalizeTemp(preset.Temperature);
        bool isGm = normTemp <= BotPersonalityDisplay.PureGmTempEpsilon && normChaos == BotSoul.ChaosOff;
        _cfg.BotTemperature = isGm ? SquadSkillMath.PureGmTemp : normTemp;
        _cfg.PersonalityChaos = normChaos;
        _cfg.TrashTalkLevel = preset.TrashTalkLevel;
        EnsureConfigSlotArrays();
        for (int i = 0; i < 3 && i < preset.Personalities.Length; i++)
        {
            string normP = BotPersonality.Normalize(preset.Personalities[i]);
            _cfg.AiPersonalities[i] = normP;
            _cfg.SeatOceans[i] = BotSoul.CanonicalOceanForPersonality(normP);
        }
        _cfg.Save(_configPath);

        CharacterModel? sfxModel = null;

        if (_mode == LobbyMode.MultiplayerStart && _startLobby != null && _host != null && _host.IsConnected)
        {
            bool locked = _startLobby._isBeginningRun
                || _startLobby.Players.Any(p => p.id == _startLobby.NetService.NetId && p.isReady);
            if (locked) return;

            int existingBots = _startLobby.Players.Count(p => HybridHostBridge.IsBotPeer(p.id));
            if (existingBots == 0)
            {
                // Fill up to 3 AI bots (respecting lobby max players)
                int maxPlayers = Math.Max(2, _startLobby._maxPlayers);
                while (_startLobby.Players.Count < maxPlayers)
                {
                    ulong? nextId = HybridHostBridge.AllocateNextBotPeerId(_startLobby);
                    if (!nextId.HasValue) break;
                    CharacterModel? chosen = PickDefaultCharacterForNewMpBot(_startLobby);
                    if (chosen == null) break;
                    if (HybridHostBridge.AddBotToStartLobby(_startLobby, _host, nextId.Value, chosen))
                    {
                        sfxModel ??= chosen;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            // Apply preset personalities to every active bot
            for (int i = 0; i < _startLobby.Players.Count; i++)
            {
                ulong pid = _startLobby.Players[i].id;
                if (!HybridHostBridge.IsBotPeer(pid)) continue;
                int slotIdx = HybridHostBridge.BotSlotIndex(pid);
                string pers = (slotIdx >= 0 && slotIdx < preset.Personalities.Length)
                    ? preset.Personalities[slotIdx]
                    : BotPersonality.Balanced;
                string normP = BotPersonality.Normalize(pers);
                HybridHostBridge.SetBotPersonality(pid, normP);
                HybridHostBridge.SetBotOcean(pid, BotSoul.CanonicalOceanForPersonality(normP), normP);
            }
        }
        else if (_mode == LobbyMode.SoloStaging)
        {
            if (_soloBots.Count == 0)
            {
                for (int i = 0; i < 3; i++)
                {
                    CharacterModel? added = AddOneSoloBotInternal(playSfx: false);
                    if (added != null) sfxModel ??= added;
                }
            }

            for (int i = 0; i < _soloBots.Count; i++)
            {
                string pers = i < preset.Personalities.Length ? preset.Personalities[i] : BotPersonality.Balanced;
                _soloBots[i].Personality = BotPersonality.Normalize(pers);
            }
        }

        if (sfxModel != null)
        {
            Sts2Theme.TryPlayCharacterSfx(sfxModel);
        }
        RefreshNow();
    }

    private void OnAddBotPressed()
    {
        if (_mode == LobbyMode.MultiplayerStart)
        {
            if (_startLobby == null || _host == null || !_host.IsConnected) return;
            ulong? nextId = HybridHostBridge.AllocateNextBotPeerId(_startLobby);
            if (!nextId.HasValue) return;

            CharacterModel? chosen = PickDefaultCharacterForNewMpBot(_startLobby);
            if (chosen == null)
            {
                Log.Warn("[NativeLobbyBotPanel] No CharacterModel available in ModelDb.AllCharacters.");
                return;
            }

            if (HybridHostBridge.AddBotToStartLobby(_startLobby, _host, nextId.Value, chosen))
            {
                Sts2Theme.TryPlayCharacterSfx(chosen);
            }
            RefreshNow();
            return;
        }

        if (_mode == LobbyMode.SoloStaging)
        {
            AddOneSoloBotInternal(playSfx: true);
            RefreshNow();
        }
    }

    private CharacterModel? AddOneSoloBotInternal(bool playSfx)
    {
        if (_soloBots.Count >= 3) return null;
        int slot = _soloBots.Count;
        CharacterModel? chosen = PickDefaultCharacterForNewSoloBot();
        if (chosen == null) return null;

        string chEntry = Config.NormalizeChar(chosen.Id.Entry);
        string customName = (_cfg.AiNames != null && slot < _cfg.AiNames.Length)
            ? BotNameGenerator.Sanitize(_cfg.AiNames[slot])
            : "";
        string displayName = !string.IsNullOrEmpty(customName)
            ? customName
            : BotNameGenerator.PickRandom(CollectSoloUsedNames(excludeSlot: -1));
        string pers = (_cfg.AiPersonalities != null && slot < _cfg.AiPersonalities.Length)
            ? BotPersonality.Normalize(_cfg.AiPersonalities[slot])
            : BotPersonality.Balanced;
        string arch = (_cfg.AiArchetypes != null && slot < _cfg.AiArchetypes.Length)
            ? ArchetypeTilt.NormalizeArchetype(chEntry, _cfg.AiArchetypes[slot])
            : ArchetypeTilt.Auto;

        _soloBots.Add(new SoloStagedBot
        {
            CharacterEntry = chEntry,
            DisplayName = displayName,
            CustomName = customName,
            Personality = pers,
            Archetype = arch,
            Quirk = _cfg.GetSeatQuirk(slot),
        });

        if (playSfx)
        {
            Sts2Theme.TryPlayCharacterSfx(chosen);
        }
        return chosen;
    }

    private void PopulateSoloBotsFromConfig()
    {
        _soloBots.Clear();
        int targetBots = Math.Clamp(_cfg.PartySize - 1, 1, 3);
        EnsureConfigSlotArrays();

        List<CharacterModel> all = ModelDb.AllCharacters.ToList();
        for (int i = 0; i < targetBots; i++)
        {
            string pref = Config.NormalizeChar(_cfg.AiCharacters[i]);
            CharacterModel? model = all.FirstOrDefault(c => c.Id.Entry.Equals(pref, StringComparison.OrdinalIgnoreCase))
                ?? PickDefaultCharacterForNewSoloBot();
            string chEntry = Config.NormalizeChar(model?.Id.Entry ?? pref);
            string customName = BotNameGenerator.Sanitize(_cfg.AiNames[i]);
            string displayName = !string.IsNullOrEmpty(customName)
                ? customName
                : BotNameGenerator.PickRandom(CollectSoloUsedNames(excludeSlot: -1));

            _soloBots.Add(new SoloStagedBot
            {
                CharacterEntry = chEntry,
                DisplayName = displayName,
                CustomName = customName,
                Personality = BotPersonality.Normalize(_cfg.AiPersonalities[i]),
                Archetype = ArchetypeTilt.NormalizeArchetype(chEntry, _cfg.AiArchetypes[i]),
                Quirk = _cfg.GetSeatQuirk(i),
            });
        }
    }

    private void OnClearSoloBotsPressed()
    {
        if (_mode != LobbyMode.SoloStaging) return;
        CloseBotPopover();
        _soloBots.Clear();
        RefreshNow();
    }

    private void OnCycleMpBotPersonality(ulong botPeerId)
    {
        if (_host == null || !_host.IsConnected) return;
        if (_startLobby == null && _loadLobby == null) return;
        string cur = HybridHostBridge.GetBotPersonality(botPeerId);
        string next = BotPersonality.Next(cur);
        HybridHostBridge.SetBotPersonality(botPeerId, next);
        HybridHostBridge.SetBotOcean(botPeerId, BotSoul.CanonicalOceanForPersonality(next), next);
        SaveSlotPersonality(HybridHostBridge.BotSlotIndex(botPeerId), next);
        RefreshNow();
    }

    internal void ClosePopoversExternal()
    {
        CloseAllPopovers();
    }

    private void OnOpenFullOptionsPressed()
    {
        CloseAllPopovers();
        if (Entry.OptionsOverlay != null)
        {
            Entry.OptionsOverlay.Toggle();
        }
        else
        {
            OnToggleSettingsPopover();
        }
    }

    private void OnToggleSettingsPopover()
    {
        if (_settingsOpen)
        {
            CloseSettingsPopover();
        }
        else
        {
            CloseBotPopover();
            _settingsOpen = true;
            if (_collapsed)
            {
                _collapsed = false;
                _foldBtn.Text = "▾";
                _bodyBox.Visible = true;
            }
            RebuildSettingsPopover();
        }
        RefreshNow();
    }

    private void OnCycleVibePressed()
    {
        SquadSkillTier cur = SquadSkillMath.Resolve(_cfg.BotTemperature, _cfg.PersonalityChaos);
        SquadSkillTier next = SquadSkillMath.NextTier(cur);
        (float temp, int chaos) = SquadSkillMath.Values(next);
        _cfg.BotTemperature = temp;
        _cfg.PersonalityChaos = chaos;
        _cfg.Save(_configPath);
        if (_settingsOpen) RebuildSettingsPopover();
        RefreshNow();
    }

    private void OnCycleTrashTalkPressed()
    {
        _cfg.TrashTalkLevel = (_cfg.TrashTalkLevel + 1) % 3;
        _cfg.Save(_configPath);
        if (_settingsOpen) RebuildSettingsPopover();
        RefreshNow();
    }

    // ---- Popover & Config Helpers ----

    private void CloseBotPopover()
    {
        CommitPopoverNameIfFocused();
        _popoverMpBotId = null;
        _popoverSoloSlot = -1;
        _popoverAnchorCard = null;
        _popoverNameEdit = null;
        if (GodotObject.IsInstanceValid(_botPopover))
        {
            _botPopover.Visible = false;
        }
    }

    private void CloseSettingsPopover()
    {
        _settingsOpen = false;
        if (GodotObject.IsInstanceValid(_settingsPopover))
        {
            _settingsPopover.Visible = false;
        }
    }

    private void CloseAllPopovers()
    {
        CloseBotPopover();
        CloseSettingsPopover();
    }

    private bool IsPopoverNameEditing()
    {
        return _popoverNameEdit != null
            && GodotObject.IsInstanceValid(_popoverNameEdit)
            && _popoverNameEdit.Editable
            && _popoverNameEdit.HasFocus();
    }

    private void CommitPopoverNameIfFocused()
    {
        if (_popoverNameEdit != null && GodotObject.IsInstanceValid(_popoverNameEdit) && _popoverNameEdit.HasFocus())
        {
            _popoverNameEdit.ReleaseFocus();
        }
    }

    private void EnsureConfigSlotArrays()
    {
        if (_cfg.AiCharacters == null || _cfg.AiCharacters.Length < 3)
        {
            _cfg.AiCharacters = new[] { "SILENT", "DEFECT", "NECROBINDER" };
        }
        if (_cfg.AiPersonalities == null || _cfg.AiPersonalities.Length < 3)
        {
            _cfg.AiPersonalities = new[] { BotPersonality.Balanced, BotPersonality.Balanced, BotPersonality.Balanced };
        }
        if (_cfg.AiArchetypes == null || _cfg.AiArchetypes.Length < 3)
        {
            _cfg.AiArchetypes = new[] { ArchetypeTilt.Auto, ArchetypeTilt.Auto, ArchetypeTilt.Auto };
        }
        if (_cfg.AiNames == null || _cfg.AiNames.Length < 3)
        {
            _cfg.AiNames = new[] { "", "", "" };
        }
        _cfg.EnsureSeatSoulArrays();
    }

    private void SaveSlotCustomName(int slotIdx, string sanitized)
    {
        if (slotIdx < 0 || slotIdx >= 3) return;
        EnsureConfigSlotArrays();
        _cfg.AiNames[slotIdx] = sanitized;
        _cfg.Save(_configPath);
    }

    private void SaveSlotPersonality(int slotIdx, string personality)
    {
        if (slotIdx < 0 || slotIdx >= 3) return;
        EnsureConfigSlotArrays();
        string norm = BotPersonality.Normalize(personality);
        _cfg.AiPersonalities[slotIdx] = norm;
        _cfg.SeatOceans[slotIdx] = BotSoul.CanonicalOceanForPersonality(norm);
        _cfg.Save(_configPath);
    }

    private void SaveSlotQuirk(int slotIdx, string quirk)
    {
        if (slotIdx < 0 || slotIdx >= 3) return;
        EnsureConfigSlotArrays();
        string clean = BotSoul.SanitizeQuirk(quirk);
        _cfg.SeatQuirks[slotIdx] = string.IsNullOrEmpty(clean) ? BotSoul.PickDeterministicQuirk(slotIdx) : clean;
        _cfg.Save(_configPath);
    }

    private void SaveSlotArchetype(int slotIdx, string archetype)
    {
        if (slotIdx < 0 || slotIdx >= 3) return;
        EnsureConfigSlotArrays();
        _cfg.AiArchetypes[slotIdx] = archetype;
        _cfg.Save(_configPath);
    }

    private List<string> CollectSoloUsedNames(int excludeSlot)
    {
        List<string> used = new List<string>(_soloBots.Count);
        for (int i = 0; i < _soloBots.Count; i++)
        {
            if (i == excludeSlot) continue;
            if (!string.IsNullOrWhiteSpace(_soloBots[i].DisplayName))
            {
                used.Add(_soloBots[i].DisplayName);
            }
        }
        return used;
    }

    private CharacterModel? PickDefaultCharacterForNewMpBot(StartRunLobby lobby)
    {
        HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lobby.Players.Count; i++)
        {
            string? entry = lobby.Players[i].character?.Id.Entry;
            if (!string.IsNullOrEmpty(entry)) used.Add(entry);
        }
        return PickPreferredUnusedCharacter(used);
    }

    private CharacterModel? PickDefaultCharacterForNewSoloBot()
    {
        HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? human = BoundHumanCharacterEntryOrNull();
        if (!string.IsNullOrEmpty(human)) used.Add(human);
        for (int i = 0; i < _soloBots.Count; i++)
        {
            if (!string.IsNullOrEmpty(_soloBots[i].CharacterEntry)) used.Add(_soloBots[i].CharacterEntry);
        }
        return PickPreferredUnusedCharacter(used);
    }

    private CharacterModel? PickPreferredUnusedCharacter(HashSet<string> used)
    {
        // Concrete characters only: Dread's StartRunLobby.BeginRunLocally throws on Random/Rotating seats.
        List<CharacterModel> all = ModelDb.AllCharacters
            .Where(c => c != null && DreadModeLobbyHelper.IsConcreteCharacterEntry(c.Id.Entry))
            .ToList();
        if (all.Count == 0) return null;

        string? pick = DreadModeLobbyHelper.PickBotCharacter(
            all.Select(c => c.Id.Entry).ToList(),
            used,
            _cfg.AiCharacters);
        return all.FirstOrDefault(c => string.Equals(c.Id.Entry, pick, StringComparison.OrdinalIgnoreCase)) ?? all[0];
    }

    // ---- Styling & Responsive Layout ----

    private void ApplyStaticTheme(float scale)
    {
        _uiScale = scale;
        int padH = Math.Max(26, (int)Math.Round(28f * scale));
        int padTop = Math.Max(22, (int)Math.Round(24f * scale));
        int padBottom = Math.Max(26, (int)Math.Round(28f * scale));
        _panelWidth = Math.Max(272f, (float)Math.Round(332f * scale));
        _innerWidth = _panelWidth - (padH * 2);
        _popoverWidth = Math.Max(264f, (float)Math.Round(312f * scale));

        _panel.CustomMinimumSize = new Vector2(_panelWidth, 0);
        _panel.AddThemeStyleboxOverride("panel", Sts2Theme.MakeFrayedModalBox(
            padH: padH,
            padTop: padTop,
            padBottom: padBottom));

        _rootVbox.CustomMinimumSize = new Vector2(_innerWidth, 0);
        _headRow.CustomMinimumSize = new Vector2(_innerWidth, 0);
        _bodyBox.CustomMinimumSize = new Vector2(_innerWidth, 0);
        _presetRow.CustomMinimumSize = new Vector2(_innerWidth, 0);
        _subtitleLbl.CustomMinimumSize = new Vector2(_innerWidth, 0);
        _botRowsBox.CustomMinimumSize = new Vector2(_innerWidth, 0);
        _loadQuickRow.CustomMinimumSize = new Vector2(_innerWidth, 0);
        _soloFooterRow.CustomMinimumSize = new Vector2(_innerWidth, 0);
        _hintLbl.CustomMinimumSize = new Vector2(_innerWidth, 0);

        Sts2Theme.StyleLabel(_titleLbl, Sts2Theme.ScaledFont(14, scale), Sts2Theme.GoldText, bold: true, outlineSize: 2);
        Sts2Theme.StyleLabel(_seatBadgeLbl, Sts2Theme.ScaledFont(13, scale), Sts2Theme.MutedParchment, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_subtitleLbl, Sts2Theme.ScaledFont(12, scale, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_soloReadyLbl, Sts2Theme.ScaledFont(12, scale, allowSubtleSmall: true), Sts2Theme.EmeraldOk, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_hintLbl, Sts2Theme.ScaledFont(12, scale, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);

        int iconBtnH = Math.Max(24, (int)Math.Round(26f * scale));
        _settingsBtn.CustomMinimumSize = new Vector2(iconBtnH, iconBtnH);
        Sts2Theme.StyleButton(_settingsBtn, fontSize: Sts2Theme.ScaledFont(13, scale), allowFocus: true, padH: 4, padV: 2, radius: 6);

        _foldBtn.CustomMinimumSize = new Vector2(iconBtnH, iconBtnH);
        Sts2Theme.StyleButton(_foldBtn, fontSize: Sts2Theme.ScaledFont(13, scale), allowFocus: true, padH: 4, padV: 2, radius: 6);

        int addBtnH = Math.Max(30, (int)Math.Round(34f * scale));
        _addBotBtn.CustomMinimumSize = new Vector2(_innerWidth, addBtnH);
        Sts2Theme.StyleButton(_addBotBtn, fontSize: Sts2Theme.ScaledFont(13, scale), primary: true, allowFocus: true, padH: 10, padV: 5, radius: 8);

        int smBtnH = Math.Max(24, (int)Math.Round(28f * scale));
        _soloClearBtn.CustomMinimumSize = new Vector2((int)Math.Round(54f * scale), smBtnH);
        Sts2Theme.StyleButton(_soloClearBtn, fontSize: Sts2Theme.ScaledFont(13, scale), textColor: Sts2Theme.MutedParchment, allowFocus: true, padH: 8, padV: 3, radius: 6);

        _loadVibeBtn.CustomMinimumSize = new Vector2(0, smBtnH);
        Sts2Theme.StyleButton(_loadVibeBtn, fontSize: Sts2Theme.ScaledFont(13, scale), textColor: Sts2Theme.GoldText, allowFocus: true, padH: 6, padV: 4, radius: 7);

        _loadTrashBtn.CustomMinimumSize = new Vector2(0, smBtnH);
        Sts2Theme.StyleButton(_loadTrashBtn, fontSize: Sts2Theme.ScaledFont(13, scale), textColor: Sts2Theme.ParchmentText, allowFocus: true, padH: 6, padV: 4, radius: 7);

        // Sleek compact top-right antique-gold Spire Dojo badge (SpireDojoSolo ONLY)
        _dojoBadge.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: new Color(0.180f, 0.142f, 0.082f, 0.94f),
            border: Sts2Theme.BrassGold,
            borderW: 2,
            radius: 10,
            padH: Math.Max(14, (int)Math.Round(16f * scale)),
            padV: Math.Max(8, (int)Math.Round(9f * scale)),
            shadowSize: 6));
        Sts2Theme.StyleLabel(
            _dojoBadgeLbl,
            Math.Max(14, Sts2Theme.ScaledFont(14, scale)),
            Sts2Theme.GoldText,
            bold: true,
            outlineSize: 2);
        if (GodotObject.IsInstanceValid(_dojoBadge) && _dojoBadge.Visible)
        {
            PositionDojoBadgeDeferred();
        }
    }

    private void RefreshPresetButtons(bool locked, List<string> currentPersonalities)
    {
        float s = _uiScale;
        int btnH = Math.Max(25, (int)Math.Round(28f * s));
        for (int i = 0; i < _presetBtns.Length; i++)
        {
            Sts2Theme.SquadPreset p = Sts2Theme.SquadPresets[i];
            Button btn = _presetBtns[i];
            btn.Disabled = locked;
            btn.CustomMinimumSize = new Vector2(0, btnH);

            bool tempMatch = SquadSkillMath.PresetsMatch(
                _cfg.BotTemperature, _cfg.PersonalityChaos, _cfg.TrashTalkLevel,
                p.Temperature, p.Chaos, p.TrashTalkLevel);
            bool persMatch = currentPersonalities.Count > 0;
            for (int k = 0; k < currentPersonalities.Count && k < p.Personalities.Length && persMatch; k++)
            {
                if (!string.Equals(BotPersonality.Normalize(currentPersonalities[k]), p.Personalities[k], StringComparison.Ordinal))
                {
                    persMatch = false;
                }
            }
            bool isActive = tempMatch && persMatch;

            Sts2Theme.StyleButton(
                btn,
                fontSize: Sts2Theme.ScaledFont(11, s),
                accentBorder: isActive ? Sts2Theme.BrassGold : Sts2Theme.BrassDim,
                textColor: isActive ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
                primary: isActive,
                allowFocus: true,
                padH: 5,
                padV: 3,
                radius: 7);
        }
    }

    private void RefreshLoadQuickButtons()
    {
        _loadVibeBtn.Text = $"Skill: {FormatVibeShort(_cfg.BotTemperature, _cfg.PersonalityChaos)}";
        string ttShort = _cfg.TrashTalkLevel switch
        {
            1 => "Mild",
            2 => "Spicy",
            _ => "OFF",
        };
        _loadTrashBtn.Text = $"Banter: {ttShort}";
    }

    private static string FormatVibeShort(float temp, int chaos = BotSoul.ChaosOff) =>
        SquadSkillMath.FormatShortLabel(temp, chaos);

    private void PositionPanelDeferred()
    {
        PositionPanelNow();
        PositionPopoversNow();
        Callable.From(() =>
        {
            PositionPanelNow();
            PositionPopoversNow();
        }).CallDeferred();
    }

    private void PositionPopoversDeferred()
    {
        PositionPopoversNow();
        Callable.From(PositionPopoversNow).CallDeferred();
    }

    private void PositionDojoBadgeDeferred()
    {
        PositionDojoBadgeNow();
        Callable.From(PositionDojoBadgeNow).CallDeferred();
    }

    private void PositionDojoBadgeNow()
    {
        if (!GodotObject.IsInstanceValid(_dojoBadge) || !_dojoBadge.Visible) return;
        _dojoBadge.ResetSize();
        Vector2 vp = GetViewportSize();
        float margin = Math.Max(16f, (float)Math.Round(22f * _uiScale));
        float w = Math.Max(200f, _dojoBadge.Size.X);
        float x = Math.Max(margin, vp.X - w - margin);
        float y = margin;
        _dojoBadge.Position = new Vector2(x, y);
    }

    private void PositionPanelNow()
    {
        if (!GodotObject.IsInstanceValid(_panel) || !_panel.Visible) return;
        _panel.Size = new Vector2(_panelWidth, 0f);
        _panel.ResetSize();
        Vector2 vp = GetViewportSize();
        float margin = Math.Max(14f, (float)Math.Round(20f * _uiScale));
        float w = Math.Max(_panelWidth, _panel.Size.X);
        // Clean top-right corner — zero overlap with Embark (bottom-right), Back (bottom-left),
        // InfoPanel & RemotePlayerContainer (left), AscensionPanel & CharSelectButtons (bottom-center).
        float x = Math.Max(margin, vp.X - w - margin);
        float y = margin;
        if (IsDreadBound())
        {
            // NDreadScreen has its own top-right furniture (Info button, win-streak chain, score labels) —
            // slide the panel down its column until it clears every live Dread control.
            float bottomReserve = Math.Max(110f, (float)Math.Round(140f * _uiScale));
            y = ResolveDreadPanelTopY(new Vector2(x, y), new Vector2(w, _panel.Size.Y), vp, margin, bottomReserve);
        }
        else if (IsCustomBound())
        {
            // NCustomRunScreen hosts the modifiers list and seed/mode controls — pick an obstacle-free slot.
            float bottomReserve = Math.Max(110f, (float)Math.Round(140f * _uiScale));
            (float cx, float cy) = ResolveCustomPanelPosition(new Vector2(w, _panel.Size.Y), vp, margin, bottomReserve);
            x = cx;
            y = cy;
        }
        _panel.Position = new Vector2(x, y);
    }

    private void PositionPopoversNow()
    {
        Vector2 vp = GetViewportSize();
        float gap = Math.Max(8f, (float)Math.Round(10f * _uiScale));
        float margin = Math.Max(12f, (float)Math.Round(18f * _uiScale));
        // Reserve bottom space so popovers never overlap STS2's bottom character-select icon bar
        float bottomReserve = Math.Max(110f, (float)Math.Round(140f * _uiScale));

        if (GodotObject.IsInstanceValid(_botPopover) && _botPopover.Visible && GodotObject.IsInstanceValid(_panel))
        {
            _botPopover.Size = new Vector2(_popoverWidth, 0f);
            _botPopover.ResetSize();
            float pw = Math.Max(_popoverWidth, _botPopover.Size.X);
            float ph = _botPopover.Size.Y;
            float x = Math.Max(margin, _panel.Position.X - pw - gap);
            float anchorY = (_popoverAnchorCard != null && GodotObject.IsInstanceValid(_popoverAnchorCard))
                ? _popoverAnchorCard.GlobalPosition.Y
                : _panel.Position.Y;
            float maxY = Math.Max(margin, vp.Y - bottomReserve - ph);
            float y = Math.Clamp(anchorY, margin, maxY);
            _botPopover.Position = new Vector2(x, y);
        }

        if (GodotObject.IsInstanceValid(_settingsPopover) && _settingsPopover.Visible && GodotObject.IsInstanceValid(_panel))
        {
            _settingsPopover.ResetSize();
            float sw = _settingsPopover.Size.X;
            float sh = _settingsPopover.Size.Y;
            float x = Math.Max(margin, _panel.Position.X - sw - gap);
            float maxY = Math.Max(margin, vp.Y - bottomReserve - sh);
            float y = Math.Clamp(_panel.Position.Y, margin, maxY);
            _settingsPopover.Position = new Vector2(x, y);
        }
    }

    private Vector2 GetViewportSize()
    {
        return _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
    }

    private static void ClearChildren(Node parent)
    {
        foreach (Node child in parent.GetChildren())
        {
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }
}
