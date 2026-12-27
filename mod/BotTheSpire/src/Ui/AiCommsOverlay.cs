using System;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Driver;
using BotTheSpire.Driver.Agency;
using BotTheSpire.Net;

namespace BotTheSpire.Ui;

/// <summary>
/// "Spire Comms" Native STS2 Cross-Device Bot Interaction Suite (plain Godot nodes, zero Control subclassing):
///   1. Layer 109: Always-visible bottom-left Comms Dock (<c>💬 Talk [Enter]</c> + <c>⚡ [C]</c>) across ALL
///      screen resolutions (Desktop &amp; Steam Deck) whenever a Co-op AI Squad run is active, plus a crisp
///      fading player sent-message echo strip so players always see their message send.
///   2. Layer 109: 8-Tile 1-Tap Emoji &amp; Quick-Ping Wheel (2×4 touch/gamepad-friendly grid, FocusMode = None),
///      triggerable via Comms Dock ⚡ [C], Squad Crest 💬, keyboard C, or Gamepad Hold R3 + Right Stick.
///   3. Layer 109: Enter-to-Chat Strip (bottom-left obsidian/brass LineEdit, SpireGPT-ready)
///      routing natural language into interrogation, directives, archetype tilts, &amp; bot banter with strict focus cleanup.
///   4. Layer 106: Middle-Click Enemy Focus + pulsing antique-brass "🎯 FOCUSED" Reticle (MouseFilter = Ignore).
/// </summary>
public sealed class AiCommsOverlay
{
    public static AiCommsOverlay? Instance { get; private set; }

    private const ulong BanterCooldownMs = 4000UL;
    private const ulong SentEchoDurationMs = 3600UL;
    private const ulong SentEchoFadeMs = 600UL;
    private const float StickDeadzone = 0.30f;

    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly AiSeatCoordinator _coord;

    // Layer 106: Click-through Enemy Focus Reticle
    private readonly Control _reticleLayer;
    private readonly PanelContainer _reticlePanel;
    private readonly Label _reticleLabel;

    // Layer 109: Spire Comms Wheel, Always-Visible Bottom-Left Comms Dock, Sent Echo, & Enter-to-Chat Strip
    private readonly Control _commsLayer;
    private readonly PanelContainer _wheelPanel;
    private readonly Label _wheelHintLabel;
    private readonly Button[] _tileBtns = new Button[8];
    private readonly StyleBox _tileNormStyle;
    private readonly StyleBox _tileHoverStyle;
    private readonly StyleBox _tilePressStyle;
    private readonly StyleBox _tileHighlightStyle;
    private readonly StyleBox _tileDisabledStyle;

    // Always-visible bottom-left Comms Dock ("💬 Talk [Enter]" + "⚡ [C]" + conditional "▶ Go! (Bots Waiting)")
    private readonly PanelContainer _commsDockPanel;
    private readonly Button _talkBtn;
    private readonly Button _pingWheelBtn;
    private readonly Button _resumeHoldBtn;

    // Fading player sent-message confirmation pill ("💬 You: ...") right above the Comms Dock / Chat Strip
    private readonly PanelContainer _sentEchoPanel;
    private readonly Label _sentEchoLabel;

    // Bottom-left Enter-to-Chat Strip
    private readonly PanelContainer _chatPanel;
    private readonly LineEdit _chatInput;
    private readonly Label _chatPromptLbl;

    // Input edge tracking & state (zero per-frame allocations)
    private bool _cWasDown;
    private bool _enterWasDown;
    private bool _escWasDown;
    private bool _midMouseWasDown;
    private bool _r3HoldActive;
    private int _r3Device = -1;
    private int _r3HighlightedIdx = -1;
    private ulong _chatOpenedAtMs;
    private ulong _chatClosedAtMs;
    private ulong _sentEchoExpiresAtMs;
    private ulong _banterCooldownUntilMs;
    private bool _banterCooldownShown;
    private bool _fontsRefreshedOnce;
    private AbstractRoom? _lastRoom;
    private Vector2 _lastViewportSize;

    public bool IsWheelOpen => _wheelPanel.Visible;
    public bool IsChatActive => _chatPanel.Visible;

    public AiCommsOverlay(Node root, Config cfg, string configPath, AiSeatCoordinator coord)
    {
        Instance = this;
        _cfg = cfg;
        _configPath = configPath;
        _coord = coord;
        Sts2Theme.EnsureFontsLoaded();

        // ---- Layer 106: Muted Aged-Gold Enemy Focus Reticle (100% click-through, under NOverlayStack) ----
        _reticleLayer = OverlayHostStack.GetLayerHost(root, 106, "BotTheSpireFocusReticle", OverlayScope.InRunUnderOverlay);

        _reticlePanel = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _reticlePanel.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.TinyOctagonGold,
            padH: 10,
            padV: 4));

        _reticleLabel = new Label
        {
            Text = "🎯 FOCUSED",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_reticleLabel, fontSize: 12, color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        _reticlePanel.AddChild(_reticleLabel);
        _reticleLayer.AddChild(_reticlePanel);

        // ---- Layer 109: Spire Comms UI (under NOverlayStack so vanilla modal red Back button draws on top) ----
        _commsLayer = OverlayHostStack.GetLayerHost(root, 109, "BotTheSpireComms", OverlayScope.InRunUnderOverlay);

        // Shared preallocated painted StyleBoxes for the 8 wheel tiles (zero allocs during R3 stick sweep!)
        _tileNormStyle = Sts2Theme.MakePaintedButtonBox("normal", active: false, danger: false, padH: 6, padV: 5, tall: true);
        _tileHoverStyle = Sts2Theme.MakePaintedButtonBox("hover", active: false, danger: false, padH: 6, padV: 5, tall: true);
        _tilePressStyle = Sts2Theme.MakePaintedButtonBox("pressed", active: false, danger: false, padH: 6, padV: 5, tall: true);
        _tileHighlightStyle = Sts2Theme.MakePaintedButtonBox("hover", active: true, danger: false, padH: 6, padV: 5, tall: true);
        _tileDisabledStyle = Sts2Theme.MakePaintedButtonBox("disabled", active: false, danger: false, padH: 6, padV: 5, tall: true);

        // 8-Tile Emoji & Quick-Ping Wheel Panel
        _wheelPanel = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _wheelPanel.AddThemeStyleboxOverride("panel", Sts2Theme.MakeFrayedModalBox(
            padH: 26, padTop: 22, padBottom: 26));

        VBoxContainer wheelVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        wheelVbox.AddThemeConstantOverride("separation", 8);
        _wheelPanel.AddChild(wheelVbox);

        HBoxContainer wheelHead = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        wheelHead.AddThemeConstantOverride("separation", 8);
        wheelVbox.AddChild(wheelHead);

        Label wheelTitle = new Label
        {
            Text = "◈ SPIRE COMMS",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(wheelTitle, fontSize: 13, color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        wheelHead.AddChild(wheelTitle);

        _wheelHintLabel = new Label
        {
            Text = "C · Hold R3 · Enter Chat",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_wheelHintLabel, fontSize: 11, color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        wheelHead.AddChild(_wheelHintLabel);

        Button wheelCloseBtn = new Button
        {
            Text = "✕",
            CustomMinimumSize = new Vector2(26, 24),
        };
        Sts2Theme.StyleButton(wheelCloseBtn, fontSize: 13, accentBorder: Sts2Theme.BrassDim, textColor: Sts2Theme.MutedParchment, primary: false, allowFocus: false, padH: 5, padV: 2, radius: 6);
        wheelCloseBtn.Pressed += CloseWheel;
        wheelHead.AddChild(wheelCloseBtn);

        GridContainer grid = new GridContainer
        {
            Columns = 4,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        grid.AddThemeConstantOverride("h_separation", 8);
        grid.AddThemeConstantOverride("v_separation", 8);
        wheelVbox.AddChild(grid);

        string[] defaultTexts =
        {
            "🔥\nCook!",
            "🤡\nBro...",
            "🙏\nTy!",
            "💀\nCooked",
            "👑\nCarry Me",
            "🛑\nWait",
            "🎯\nFocus",
            "🛡\nSafe",
        };
        string[] tooltips =
        {
            "Hype up your AI squad for a sick play",
            "Clap back at a bot roast or questionable play",
            "Thank an AI teammate for a save, Mend, or buff",
            "Signal panic when things look cooked",
            "Ask your AI squad to carry the fight",
            "Hold AI bots indefinitely until you click ▶ Go! or end your turn",
            "Cycle which living enemy your AI bots focus fire",
            "Campfire: Request Mend · Combat: Cycle Stance (Bal / Safe / Aggro)",
        };

        for (int i = 0; i < 8; i++)
        {
            int tileIdx = i;
            Button btn = new Button
            {
                Text = defaultTexts[i],
                TooltipText = tooltips[i],
                CustomMinimumSize = new Vector2(84, 56),
                FocusMode = Control.FocusModeEnum.None,
                ClipText = false,
            };
            ApplyTileButtonBaseStyle(btn, highlighted: false);
            btn.Pressed += () => ExecuteTile(tileIdx);
            grid.AddChild(btn);
            _tileBtns[i] = btn;
        }
        _commsLayer.AddChild(_wheelPanel);

        // ---- Always-Visible Bottom-Left Comms Dock ("💬 Talk [Enter]" + "⚡ [C]") on ALL resolutions ----
        _commsDockPanel = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _commsDockPanel.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.TinyOctagonDeep, padH: 7, padV: 5));

        HBoxContainer dockRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        dockRow.AddThemeConstantOverride("separation", 6);
        _commsDockPanel.AddChild(dockRow);

        _talkBtn = new Button
        {
            Text = "💬 Talk [Enter]",
            TooltipText = "Chat with your AI squad (Enter) — ask why they played a card, give orders, or banter",
            ClipText = false,
            Visible = AiCommsInputGate.ShouldShowTalkButton(_cfg.EnableFreeChatBox),
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleButton(_talkBtn, fontSize: 13, accentBorder: Sts2Theme.BrassGold, textColor: Sts2Theme.GoldText, primary: true, allowFocus: false, padH: 10, padV: 5, radius: 6);
        _talkBtn.Pressed += OpenChatFromButton;
        dockRow.AddChild(_talkBtn);

        _pingWheelBtn = new Button
        {
            Text = "⚡ [C]",
            TooltipText = "Open Spire Comms Emoji & Quick-Ping Wheel (C · Hold R3)",
            ClipText = false,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleButton(_pingWheelBtn, fontSize: 13, accentBorder: Sts2Theme.BrassDim, textColor: Sts2Theme.ParchmentText, primary: false, allowFocus: false, padH: 9, padV: 5, radius: 6);
        _pingWheelBtn.Pressed += ToggleWheel;
        dockRow.AddChild(_pingWheelBtn);

        _resumeHoldBtn = new Button
        {
            Text = "▶ Go! (Bots Waiting)",
            TooltipText = "Bots are holding for you — click to let your AI squad resume playing!",
            ClipText = false,
            Visible = false,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleButton(_resumeHoldBtn, fontSize: 13, accentBorder: Sts2Theme.EmeraldOk, textColor: Sts2Theme.EmeraldOk, primary: true, allowFocus: false, padH: 10, padV: 5, radius: 6);
        _resumeHoldBtn.Pressed += OnResumeHoldPressed;
        dockRow.AddChild(_resumeHoldBtn);

        _commsLayer.AddChild(_commsDockPanel);

        // ---- Fading Player Sent-Message Confirmation Strip ("💬 You: ...") ----
        _sentEchoPanel = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _sentEchoPanel.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.TinyOctagonTeal, padH: 10, padV: 5));

        _sentEchoLabel = new Label
        {
            Text = "",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_sentEchoLabel, fontSize: 13, color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        _sentEchoPanel.AddChild(_sentEchoLabel);
        _commsLayer.AddChild(_sentEchoPanel);

        // ---- Enter-to-Chat Strip (bottom-left obsidian/brass LineEdit, SpireGPT-ready!) ----
        _chatPanel = new PanelContainer
        {
            Visible = false,
            CustomMinimumSize = new Vector2(420, 0),
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _chatPanel.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            padH: 14, padTop: 12, padBottom: 14, wide: false));

        VBoxContainer chatVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        chatVbox.AddThemeConstantOverride("separation", 4);
        _chatPanel.AddChild(chatVbox);

        _chatPromptLbl = new Label
        {
            Text = "◈ SQUAD COMMS  ·  Enter to send · Esc to cancel",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_chatPromptLbl, fontSize: 11, color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        chatVbox.AddChild(_chatPromptLbl);

        _chatInput = new LineEdit
        {
            PlaceholderText = "Talk to bots... (e.g. 'why did you block?', 'focus boss', 'nice')",
            MaxLength = 120,
            CustomMinimumSize = new Vector2(392, 30),
            FocusMode = Control.FocusModeEnum.None,
            CaretBlink = true,
        };
        Sts2Theme.StyleLineEdit(_chatInput, fontSize: 13, accentBorder: Sts2Theme.BrassGold);
        _chatInput.GuiInput += OnChatGuiInput;
        _chatInput.TextSubmitted += OnChatTextSubmitted;
        _chatInput.FocusExited += OnChatFocusExited;
        chatVbox.AddChild(_chatInput);

        _commsLayer.AddChild(_chatPanel);
        Sts2Theme.MarkSubtleHint(_wheelHintLabel);
        Sts2Theme.MarkSubtleHint(_chatPromptLbl);
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_wheelPanel)) return;
        Vector2 vp = _commsLayer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        UpdateResponsiveLayout(vp);
    }

    public void ToggleWheel()
    {
        if (_wheelPanel.Visible)
        {
            CloseWheel();
        }
        else
        {
            OpenWheel(fromGamepadHold: false);
        }
    }

    public void OpenChatFromButton()
    {
        if (!_cfg.EnableFreeChatBox || !HasActiveBotRun()) return;
        Vector2 vpSize = _commsLayer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        OpenChat(vpSize);
    }

    private void OnResumeHoldPressed()
    {
        if (BubbleSyncProtocol.IsClientDisplayMode)
        {
            BubbleSyncProtocol.SendSkipYieldToHost();
        }
        else
        {
            _coord.SkipHumanYield();
            AiLobbyOverlay.Instance?.RefreshDirectiveChromeNow();
        }
    }

    public void CloseAll()
    {
        CloseWheel();
        CloseChat();
    }

#if !WORKSHOP_BUILD
    internal void OpenWheelForAudit() => OpenWheel(fromGamepadHold: false);

    internal void OpenChatForAudit()
    {
        Vector2 vpSize = _commsLayer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        OpenChat(vpSize);
    }

    internal Control? GetWheelControlForAudit() => GodotObject.IsInstanceValid(_wheelPanel) ? _wheelPanel : null;
    internal Control? GetChatControlForAudit() => GodotObject.IsInstanceValid(_chatPanel) ? _chatPanel : null;
    internal Control? GetCommsDockControlForAudit() => GodotObject.IsInstanceValid(_commsDockPanel) ? _commsDockPanel : null;
#endif

    internal Rect2? GetFocusReticleRect() =>
        GodotObject.IsInstanceValid(_reticlePanel) && _reticlePanel.Visible
            ? Sts2Theme.GetScreenRect(_reticlePanel)
            : null;

    internal Rect2? GetWheelRect() =>
        GodotObject.IsInstanceValid(_wheelPanel) && _wheelPanel.Visible
            ? Sts2Theme.GetScreenRect(_wheelPanel)
            : null;

    internal Rect2? GetChatRect() =>
        GodotObject.IsInstanceValid(_chatPanel) && _chatPanel.Visible
            ? Sts2Theme.GetScreenRect(_chatPanel)
            : null;

    internal Rect2? GetCommsDockRect() =>
        GodotObject.IsInstanceValid(_commsDockPanel) && _commsDockPanel.Visible
            ? Sts2Theme.GetScreenRect(_commsDockPanel)
            : null;

    internal Rect2? GetSentEchoRect() =>
        GodotObject.IsInstanceValid(_sentEchoPanel) && _sentEchoPanel.Visible
            ? Sts2Theme.GetScreenRect(_sentEchoPanel)
            : null;

    public void Tick()
    {
        bool hasActiveRun = HasActiveBotRun();
        if (!hasActiveRun)
        {
            if (_wheelPanel.Visible) CloseWheel();
            if (_chatPanel.Visible) CloseChat();
            if (_reticlePanel.Visible) _reticlePanel.Visible = false;
            if (_commsDockPanel.Visible) _commsDockPanel.Visible = false;
            if (_sentEchoPanel.Visible) _sentEchoPanel.Visible = false;
            _sentEchoExpiresAtMs = 0UL;
            _lastRoom = null;
            return;
        }

        ulong now = Time.GetTicksMsec();
        Viewport? vp = _commsLayer.GetViewport();
        Vector2 vpSize = vp?.GetVisibleRect().Size ?? new Vector2(1920, 1080);

        if (!_fontsRefreshedOnce)
        {
            Sts2Theme.EnsureFontsLoaded();
            if (Sts2Theme.BodyFont != null)
            {
                _fontsRefreshedOnce = true;
                ReapplyFontsOnce();
            }
        }

        // Auto-close chat & wheel cleanly on room change
        AbstractRoom? curRoom = RunManager.Instance?.State?.CurrentRoom;
        if (!ReferenceEquals(curRoom, _lastRoom))
        {
            _lastRoom = curRoom;
            if (_chatPanel.Visible) CloseChat();
            if (_wheelPanel.Visible && !_r3HoldActive) CloseWheel();
        }

        bool modalOpen = (ModOptionsOverlay.Instance?.IsVisible ?? false)
            || (Entry.BotHub?.IsVisible ?? false)
            || (Entry.TutorOverlay?.IsVisible ?? false);
        if (modalOpen)
        {
            if (_wheelPanel.Visible) CloseWheel();
            if (_chatPanel.Visible) CloseChat();
        }

        if (vpSize != _lastViewportSize)
        {
            _lastViewportSize = vpSize;
            UpdateResponsiveLayout(vpSize);
        }

        // Always-visible bottom-left Comms Dock (conditional "💬 Talk [Enter]" + "⚡ [C]" + conditional "▶ Go! (Bots Waiting)")
        bool enableFreeChat = _cfg.EnableFreeChatBox;
        if (!enableFreeChat && _chatPanel.Visible)
        {
            CloseChat();
        }
        bool showTalkBtn = AiCommsInputGate.ShouldShowTalkButton(enableFreeChat);
        bool talkVisChanged = _talkBtn.Visible != showTalkBtn;
        if (talkVisChanged)
        {
            _talkBtn.Visible = showTalkBtn;
        }
        bool inCombatNow = CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
        bool botsHoldingNow = inCombatNow && (AiLobbyOverlay.Instance?.CurrentManualHold ?? false);
        bool resumeVisChanged = _resumeHoldBtn.Visible != botsHoldingNow;
        if (resumeVisChanged)
        {
            _resumeHoldBtn.Visible = botsHoldingNow;
        }
        bool showCommsDock = AiCommsInputGate.ShouldShowCommsDock(hasActiveRun, modalOpen, _chatPanel.Visible);
        if (_commsDockPanel.Visible != showCommsDock || (showCommsDock && (resumeVisChanged || talkVisChanged)))
        {
            _commsDockPanel.Visible = showCommsDock;
            if (showCommsDock)
            {
                _commsDockPanel.ResetSize();
                PositionCommsDock(vpSize);
            }
        }

        // Update fading player sent-chat echo pill
        TickSentEcho(now, modalOpen, vpSize);

        // Update banter cooldown dimming while wheel is open
        if (_wheelPanel.Visible)
        {
            bool onCd = now < _banterCooldownUntilMs;
            if (onCd != _banterCooldownShown)
            {
                _banterCooldownShown = onCd;
                RefreshTileStates(now);
            }
        }

        // ---- Input Polling (Keyboard C / Enter / Esc, Gamepad Hold R3, Middle-Click Focus) ----
        // IMPORTANT: Check ONLY active text inputs (LineEdit/TextEdit/CodeEdit), NEVER focusOwner == null,
        // because clicking any STS2 Button leaves GuiGetFocusOwner() non-null and would silently break Enter & C!
        Control? focusOwner = vp?.GuiGetFocusOwner();
        bool anyTextFocus = focusOwner is LineEdit || focusOwner is TextEdit
            || AiCommsInputGate.IsTextInputControlTypeName(focusOwner?.GetType().Name);
        bool modifierHeld = Input.IsKeyPressed(Key.Ctrl)
            || Input.IsKeyPressed(Key.Meta)
            || Input.IsKeyPressed(Key.Alt)
            || Input.IsKeyPressed(Key.Shift);
        bool bugModalOpen = Entry.BugReportModal?.IsVisible == true;

        // 1. Esc closes click/C-opened wheel
        bool escDown = Input.IsPhysicalKeyPressed(Key.Escape);
        if (escDown && !_escWasDown && _wheelPanel.Visible && !_r3HoldActive && !_chatPanel.Visible)
        {
            CloseWheel();
        }
        _escWasDown = escDown;

        // 2. Keyboard C toggles Emoji & Quick-Ping Wheel (never steals C while typing, holding modifiers, or in modals!)
        bool cDown = Input.IsPhysicalKeyPressed(Key.C);
        if (cDown && !_cWasDown
            && !modifierHeld
            && !bugModalOpen
            && AiCommsInputGate.CanToggleWheel(hasActiveRun, modalOpen, _chatPanel.Visible, anyTextFocus))
        {
            ToggleWheel();
        }
        _cWasDown = cDown;

        // 3. Enter opens bottom-left Chat Strip ONLY when Experimental Free-Text Chat Box is enabled
        //    (works even after clicking STS2 buttons; never steals from text inputs!)
        bool enterDown = Input.IsPhysicalKeyPressed(Key.Enter) || Input.IsPhysicalKeyPressed(Key.KpEnter);
        if (enterDown && !_enterWasDown
            && AiCommsInputGate.CanOpenChat(hasActiveRun, modalOpen, _wheelPanel.Visible, _chatPanel.Visible, anyTextFocus, now, _chatClosedAtMs, enableFreeChatBox: enableFreeChat))
        {
            OpenChat(vpSize);
        }
        _enterWasDown = enterDown;

        // 4. Steam Deck / Gamepad Hold R3 + Right Stick sector highlight (zero FocusOwner pollution!)
        if (!modalOpen && !_chatPanel.Visible)
        {
            PollGamepadR3Wheel(vpSize);
        }
        else if (_r3HoldActive)
        {
            _r3HoldActive = false;
            _r3Device = -1;
            SetR3Highlight(-1);
        }

        // 5. Middle-Click Enemy Focus + Pulsing Brass Focus Reticle (Layer 106)
        TickEnemyFocusAndReticle(vp, now, modalOpen);
    }

    private void PollGamepadR3Wheel(Vector2 vpSize)
    {
        if (!_r3HoldActive)
        {
            // Check devices 0..3 with zero allocations
            for (int d = 0; d < 4; d++)
            {
                if (Input.IsJoyButtonPressed(d, JoyButton.RightStick))
                {
                    _r3HoldActive = true;
                    _r3Device = d;
                    OpenWheel(fromGamepadHold: true);
                    UpdateR3StickSector(d);
                    break;
                }
            }
            return;
        }

        if (_r3Device >= 0 && Input.IsJoyButtonPressed(_r3Device, JoyButton.RightStick))
        {
            UpdateR3StickSector(_r3Device);
        }
        else
        {
            int chosen = _r3HighlightedIdx;
            _r3HoldActive = false;
            _r3Device = -1;
            SetR3Highlight(-1);
            CloseWheel();
            if (chosen >= 0 && chosen < 8)
            {
                ExecuteTile(chosen);
            }
        }
    }

    private void UpdateR3StickSector(int device)
    {
        float rx = Input.GetJoyAxis(device, JoyAxis.RightX);
        float ry = Input.GetJoyAxis(device, JoyAxis.RightY);
        float magSq = rx * rx + ry * ry;
        if (magSq < StickDeadzone * StickDeadzone)
        {
            SetR3Highlight(-1);
            return;
        }

        // Map 360-degree stick angle cleanly onto the 2x4 grid (top row = 0..3 left-to-right, bottom row = 4..7 left-to-right)
        float angle = MathF.Atan2(ry, rx); // -PI..PI; negative = up, positive = down
        int idx;
        if (angle < 0f)
        {
            // Top half (-PI .. 0) split into 4 equal 45-degree wedges
            float norm = (angle + MathF.PI) / MathF.PI; // 0 (left) .. 1 (right)
            int col = Math.Clamp((int)(norm * 4f), 0, 3);
            idx = col;
        }
        else
        {
            // Bottom half (0 .. PI): 0 is right (col 3), PI is left (col 0)
            float norm = 1f - (angle / MathF.PI); // 0 (left) .. 1 (right)
            int col = Math.Clamp((int)(norm * 4f), 0, 3);
            idx = 4 + col;
        }
        SetR3Highlight(idx);
    }

    private void SetR3Highlight(int newIdx)
    {
        if (newIdx == _r3HighlightedIdx) return;
        if (_r3HighlightedIdx >= 0 && _r3HighlightedIdx < 8)
        {
            ApplyTileButtonBaseStyle(_tileBtns[_r3HighlightedIdx], highlighted: false);
        }
        _r3HighlightedIdx = newIdx;
        if (_r3HighlightedIdx >= 0 && _r3HighlightedIdx < 8)
        {
            ApplyTileButtonBaseStyle(_tileBtns[_r3HighlightedIdx], highlighted: true);
        }
    }

    private void OpenWheel(bool fromGamepadHold)
    {
        Sts2Theme.EnsureFontsLoaded();
        CloseChat();
        ulong now = Time.GetTicksMsec();
        Vector2 vpSize = _commsLayer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        UpdateResponsiveLayout(vpSize);
        RefreshTileStates(now);
        _wheelHintLabel.Text = fromGamepadHold
            ? "Aim Right Stick · Release to send · Center cancels"
            : (_cfg.EnableFreeChatBox ? "G · Hold R3 · Enter Chat" : "G · Hold R3");
        _wheelPanel.Visible = true;
        _wheelPanel.ResetSize();
        PositionWheel(vpSize);
    }

    private void CloseWheel()
    {
        _wheelPanel.Visible = false;
        SetR3Highlight(-1);
        _r3HoldActive = false;
        _r3Device = -1;
    }

    private void OpenChat(Vector2 vpSize)
    {
        Sts2Theme.EnsureFontsLoaded();
        CloseWheel();
        // Release any stale non-text Button focus left behind by clicking STS2 UI controls
        _commsLayer.GetViewport()?.GuiReleaseFocus();
        _commsDockPanel.Visible = false;
        _chatOpenedAtMs = Time.GetTicksMsec();
        _chatInput.Text = "";
        _chatInput.FocusMode = Control.FocusModeEnum.All;
        _chatPanel.Visible = true;
        _chatPanel.ResetSize();
        PositionChat(vpSize);
        if (_sentEchoPanel.Visible) PositionSentEcho(vpSize);
        _chatInput.GrabFocus();
        Callable.From(EnsureChatInputFocusedDeferred).CallDeferred();
    }

    private void EnsureChatInputFocusedDeferred()
    {
        if (GodotObject.IsInstanceValid(_chatPanel) && _chatPanel.Visible
            && GodotObject.IsInstanceValid(_chatInput) && !_chatInput.HasFocus())
        {
            _chatInput.GrabFocus();
        }
    }

    private void CloseChat()
    {
        if (!_chatPanel.Visible && _chatInput.FocusMode == Control.FocusModeEnum.None) return;
        _chatClosedAtMs = Time.GetTicksMsec();
        if (GodotObject.IsInstanceValid(_chatInput))
        {
            if (_chatInput.HasFocus()) _chatInput.ReleaseFocus();
            _chatInput.FocusMode = Control.FocusModeEnum.None;
            _chatInput.Text = "";
        }
        _chatPanel.Visible = false;
    }

    private void OnChatGuiInput(InputEvent ev)
    {
        if (!_chatPanel.Visible) return;
        if (ev is InputEventKey ke && ke.Pressed)
        {
            if (ke.Keycode == Key.Escape)
            {
                CloseChat();
                _chatInput.AcceptEvent();
                _commsLayer.GetViewport()?.SetInputAsHandled();
            }
            else if (ke.Keycode == Key.Enter || ke.Keycode == Key.KpEnter)
            {
                string text = _chatInput.Text;
                if (AiCommsInputGate.ShouldIgnoreImmediateEmptyEnter(text, Time.GetTicksMsec(), _chatOpenedAtMs))
                {
                    _chatInput.AcceptEvent();
                    _commsLayer.GetViewport()?.SetInputAsHandled();
                    return;
                }
                CloseChat();
                _chatInput.AcceptEvent();
                _commsLayer.GetViewport()?.SetInputAsHandled();
                SubmitChat(text);
            }
        }
    }

    private void OnChatTextSubmitted(string text)
    {
        if (!_chatPanel.Visible) return;
        if (AiCommsInputGate.ShouldIgnoreImmediateEmptyEnter(text, Time.GetTicksMsec(), _chatOpenedAtMs))
        {
            return;
        }
        CloseChat();
        SubmitChat(text);
    }

    private void OnChatFocusExited()
    {
        if (!_chatPanel.Visible) return;
        if (AiCommsInputGate.IsWithinOpenFocusGrace(Time.GetTicksMsec(), _chatOpenedAtMs))
        {
            Callable.From(EnsureChatInputFocusedDeferred).CallDeferred();
            return;
        }
        CloseChat();
    }

    private void ShowSentEcho(string rawMessage)
    {
        string formatted = AiCommsReplyFallback.FormatPlayerSentEcho(rawMessage, maxChars: 64);
        if (string.IsNullOrEmpty(formatted)) return;

        ulong now = Time.GetTicksMsec();
        _sentEchoLabel.Text = formatted;
        _sentEchoExpiresAtMs = now + SentEchoDurationMs;
        _sentEchoPanel.Modulate = Colors.White;
        _sentEchoPanel.Visible = true;
        _sentEchoPanel.ResetSize();
        Vector2 vpSize = _commsLayer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        PositionSentEcho(vpSize);
    }

    private void TickSentEcho(ulong now, bool modalOpen, Vector2 vpSize)
    {
        if (_sentEchoExpiresAtMs == 0UL)
        {
            if (_sentEchoPanel.Visible) _sentEchoPanel.Visible = false;
            return;
        }
        if (modalOpen || now >= _sentEchoExpiresAtMs)
        {
            _sentEchoPanel.Visible = false;
            if (now >= _sentEchoExpiresAtMs) _sentEchoExpiresAtMs = 0UL;
            return;
        }
        if (!_sentEchoPanel.Visible)
        {
            _sentEchoPanel.Visible = true;
            PositionSentEcho(vpSize);
        }
        ulong remaining = _sentEchoExpiresAtMs - now;
        float alpha = remaining < SentEchoFadeMs ? Math.Clamp((float)remaining / SentEchoFadeMs, 0f, 1f) : 1f;
        _sentEchoPanel.Modulate = new Color(1f, 1f, 1f, alpha);
    }

    private void ExecuteTile(int idx)
    {
        if (!_r3HoldActive) CloseWheel();

        switch (idx)
        {
            case 0: TriggerBanter("nice", fromTypedChat: false); break;
            case 1: TriggerBanter("bro", fromTypedChat: false); break;
            case 2: TriggerBanter("thanks", fromTypedChat: false); break;
            case 3: TriggerBanter("panic", fromTypedChat: false); break;
            case 4: TriggerBanter("carry", fromTypedChat: false); break;
            case 5: TriggerDirective("wait"); break;
            case 6: TriggerDirective("focus"); break;
            case 7:
            {
                bool inRest = RunManager.Instance?.State?.CurrentRoom is RestSiteRoom;
                TriggerDirective(inRest ? "mend" : "stance");
                break;
            }
        }
    }

    private void TriggerBanter(string kind, bool fromTypedChat = false)
    {
        ulong now = Time.GetTicksMsec();
        if (!fromTypedChat)
        {
            if (now < _banterCooldownUntilMs) return;
            _banterCooldownUntilMs = now + BanterCooldownMs;
        }

        if (BubbleSyncProtocol.IsClientDisplayMode)
        {
            BubbleSyncProtocol.SendBanterReplyToHost(kind);
        }
        else
        {
            _coord.HandleHumanBanterReply(ResolveLocalPlayerNetId(), kind, bypassCooldown: fromTypedChat);
        }
    }

    private void TriggerDirective(string cmd)
    {
        int localSeat = ResolveLocalPlayerSeat();
        if (BubbleSyncProtocol.IsClientDisplayMode)
        {
            BubbleSyncProtocol.SendDirectiveToHost(cmd, localSeat);
        }
        else
        {
            _coord.ApplyRemoteDirective(cmd, localSeat);
            AiLobbyOverlay.Instance?.RefreshDirectiveChromeNow();
        }
    }

    /// <summary>
    /// Routes natural language from the Enter-to-Chat strip directly into interrogation, live tactical directives,
    /// archetype draft tilts, and banter comebacks (SpireGPT-backed with guaranteed non-empty offline fallback).
    /// </summary>
    private void SubmitChat(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        string trimmed = raw.Trim();
        string lower = trimmed.ToLowerInvariant();
        int localSeat = ResolveLocalPlayerSeat();
        bool inCombat = CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
        bool inRest = RunManager.Instance?.State?.CurrentRoom is RestSiteRoom;

        // Instant local visual confirmation so the player ALWAYS knows their message sent!
        ShowSentEcho(trimmed);

        // 0a. Beat 1 Telegraph Counter-Ping: terse "no"/"stop"/"wait" during a bot's 1.5s telegraph window aborts the impulse!
        //     If the player explicitly typed "wait"/"hold"/"stop"/"pause" in combat, ALSO engage indefinite manual hold
        //     so bots actually keep waiting instead of immediately picking another card on the next tick!
        if (!BubbleSyncProtocol.IsClientDisplayMode
            && TelegraphPolicy.IsAbortCounterPingText(trimmed)
            && _coord.TryAbortActiveTelegraph(localSeat))
        {
            if (inCombat && ManualHoldPolicy.IsWaitChatCommand(trimmed))
            {
                TriggerDirective("wait:hold");
            }
            return;
        }

        // 0b. Beat 2 Accountable Interrogation ("why did you...", "why didn't you...", "wtf", "bro why", "what was that", "?")
        //     Checked BEFORE regex directives/banter so "why didn't you use pot" or "why did you block"
        //     triggers causal self-defense instead of being misread as a command or generic "bro" banter.
        if (ActionEpisodeBuffer.IsInterrogationQuery(trimmed))
        {
            if (BubbleSyncProtocol.IsClientDisplayMode)
            {
                BubbleSyncProtocol.SendBanterReplyToHost("bro");
                return;
            }
            if (_coord.HandleInterrogationQuery(ResolveLocalPlayerNetId(), trimmed))
            {
                return;
            }
            // No episode logged yet (e.g. Turn 1 before bots acted or outside combat) — still guarantee a snappy reply!
            _coord.HandleFreeChatMessage(ResolveLocalPlayerNetId(), trimmed, regexFallback: null, isInterrogationWithoutEpisode: true);
            return;
        }

        // 1. Execute exact, unambiguous tactical directives immediately (0 ms latency, deterministic)
        //    so commands like "wait", "focus left", "save pot", "aggro", "auto pot", "balanced"
        //    never stall or misfire behind an async LLM decode.
        if (TrySubmitChatRegexDirective(trimmed, lower, localSeat, inCombat, inRest))
        {
            return;
        }

        // 2. Route free-form natural language chat to SpireGPT (FREE_CHAT / DIRECTIVE smart router) on Host
        //    when loaded, with guaranteed non-empty offline fallback (zero dead air!), or banter reaction on clients.
        if (BubbleSyncProtocol.IsClientDisplayMode)
        {
            BubbleSyncProtocol.SendBanterReplyToHost("nice");
        }
        else
        {
            _coord.HandleFreeChatMessage(ResolveLocalPlayerNetId(), trimmed, regexFallback: null, isInterrogationWithoutEpisode: false);
        }
    }

    private bool TrySubmitChatRegexDirective(string trimmed, string lower, int localSeat, bool inCombat, bool inRest)
    {
        // 1. Hold / Wait / Resume (combat-only so typing "wait" on Map/Shop still gets a free-chat reply!)
        //    Typing "wait"/"hold"/"stop"/"pause" ALWAYS holds indefinitely ("wait:hold") and never accidentally toggles hold off!
        if (inCombat && ManualHoldPolicy.IsWaitChatCommand(trimmed))
        {
            TriggerDirective("wait:hold");
            return true;
        }
        if (ManualHoldPolicy.IsResumeChatCommand(trimmed)
            && (AiLobbyOverlay.Instance?.CurrentManualHold ?? false))
        {
            OnResumeHoldPressed();
            return true;
        }

        // 2. Focus Enemy (direct name, clear, or cycle)
        if (lower == "unfocus" || lower == "focus clear" || lower == "clear focus" || lower == "free target" || lower == "any target")
        {
            TriggerDirective("focus_clear");
            return true;
        }
        if (inCombat && lower == "focus")
        {
            TriggerDirective("focus");
            return true;
        }
        string? focusQuery = inCombat ? ExtractPrefixedTarget(trimmed, "focus ", "kill ", "target ", "hit ") : null;
        if (!string.IsNullOrEmpty(focusQuery))
        {
            if (BubbleSyncProtocol.IsClientDisplayMode)
            {
                BubbleSyncProtocol.SendDirectiveToHost($"focus_name:{focusQuery}", localSeat);
            }
            else if (!_coord.ApplyFocusEnemyByName(focusQuery, localSeat))
            {
                _coord.ApplyFocusNextEnemy(localSeat);
            }
            AiLobbyOverlay.Instance?.RefreshDirectiveChromeNow();
            return true;
        }

        // 3. Potion Policy
        if (ContainsAny(lower, "save pot", "hold pot", "no pot", "keep pot"))
        {
            TriggerDirective("potions:save");
            return true;
        }
        if (ContainsAny(lower, "use pot", "pop pot", "drink pot", "throw pot"))
        {
            TriggerDirective("potions:use");
            return true;
        }
        if (ContainsAny(lower, "auto pot", "reset pot"))
        {
            TriggerDirective("potions:auto");
            return true;
        }

        // 4. Campfire Mend
        if (ContainsAny(lower, "mend", "heal me", "campfire heal") || (inRest && lower == "heal"))
        {
            TriggerDirective("mend");
            return true;
        }

        // 5. Explicit Archetype Build Hints (frost / poison / claw / block build / strength / shiv / etc.)
        string? archHint = ParseArchetypeHint(lower, inCombat);
        if (archHint != null)
        {
            if (BubbleSyncProtocol.IsClientDisplayMode)
            {
                BubbleSyncProtocol.SendDirectiveToHost($"arch:{archHint}", localSeat);
                return true;
            }
            if (_coord.ApplyArchetypeHint(archHint, localSeat))
            {
                return true;
            }
        }

        // 6. Combat Stance (Play Safe / Go Aggressive / Balanced)
        if (ContainsAny(lower, "safe", "play safe", "defend", "defensive", "turtle", "careful")
            || (inCombat && (lower == "block" || lower.Contains("stack block", StringComparison.Ordinal))))
        {
            TriggerDirective("stance:safe");
            return true;
        }
        if (ContainsAny(lower, "aggro", "all in", "all-in", "full send", "send it", "go aggressive", "attack", "max damage"))
        {
            TriggerDirective("stance:aggro");
            return true;
        }
        if (ContainsAny(lower, "balanced", "reset stance", "normal stance"))
        {
            TriggerDirective("stance:balanced");
            return true;
        }

        // 7. Social Emoji Reactions ("nice" | "bro" | "thanks" | "panic" | "carry")
        //    Only intercept when running as a remote client or when neural SpireGPT is offline/unloaded;
        //    when SpireGPT is loaded on Host, let conversational free chat ("are we cooked?", "nice block",
        //    "bro you're crazy", "gg") flow directly into HandleFreeChatMessage (FREE_CHAT mode)!
        if (!BubbleSyncProtocol.IsClientDisplayMode && Entry.Voice?.IsNeuralLoaded == true)
        {
            return false;
        }
        if (ContainsAny(lower, "cooked", "rip", "panic", "we're dead", "were dead", "we dead", "uh oh", "monkas", "help"))
        {
            TriggerBanter("panic", fromTypedChat: true);
            return true;
        }
        if (ContainsAny(lower, "carry", "carry me", "save me"))
        {
            TriggerBanter("carry", fromTypedChat: true);
            return true;
        }
        if (ContainsAny(lower, "ty", "thanks", "thx", "thank you", "appreciate"))
        {
            TriggerBanter("thanks", fromTypedChat: true);
            return true;
        }
        if (ContainsAny(lower, "bro", "wtf", "bruh", "throw", "clown", "int"))
        {
            TriggerBanter("bro", fromTypedChat: true);
            return true;
        }
        if (ContainsAny(lower, "nice", "gg", "wp", "cook", "goat", "clutch", "clean", "sick", "wp"))
        {
            TriggerBanter("nice", fromTypedChat: true);
            return true;
        }

        return false;
    }

    private static string? ParseArchetypeHint(string lower, bool inCombat)
    {
        if (lower.Contains("frost", StringComparison.Ordinal)) return "Frost";
        if (lower.Contains("lightning", StringComparison.Ordinal)) return "Lightning";
        if (lower.Contains("dark orb", StringComparison.Ordinal) || lower == "dark") return "Dark";
        if (lower.Contains("claw", StringComparison.Ordinal) || lower.Contains("0-cost", StringComparison.Ordinal) || lower.Contains("zero cost", StringComparison.Ordinal)) return "0-Cost";
        if (lower.Contains("poison", StringComparison.Ordinal)) return "Poison";
        if (lower.Contains("shiv", StringComparison.Ordinal)) return "Shiv";
        if (lower.Contains("discard", StringComparison.Ordinal)) return "Discard";
        if (lower.Contains("strength", StringComparison.Ordinal) || lower == "str") return "Strength";
        if (lower.Contains("exhaust", StringComparison.Ordinal)) return "Exhaust";
        if (lower.Contains("vulnerable", StringComparison.Ordinal) || lower == "vuln") return "Vulnerable";
        if (lower.Contains("osty", StringComparison.Ordinal)) return "Osty";
        if (lower.Contains("doom", StringComparison.Ordinal)) return "Doom";
        if (lower.Contains("soul", StringComparison.Ordinal)) return "Soul";
        if (lower.Contains("forge", StringComparison.Ordinal)) return "Forge";
        if (lower.Contains("star", StringComparison.Ordinal)) return "Stars";
        if (lower.Contains("arrow", StringComparison.Ordinal)) return "Arrows";
        if (lower.Contains("melody", StringComparison.Ordinal)) return "Melody";
        if (lower.Contains("block build", StringComparison.Ordinal) || lower.Contains("defense build", StringComparison.Ordinal)
            || (!inCombat && (lower == "block" || lower == "defense")))
        {
            return "Block";
        }
        return null;
    }

    private static string? ExtractPrefixedTarget(string raw, params string[] prefixes)
    {
        string lower = raw.ToLowerInvariant();
        for (int i = 0; i < prefixes.Length; i++)
        {
            if (lower.StartsWith(prefixes[i], StringComparison.Ordinal))
            {
                string rest = raw.Substring(prefixes[i].Length).Trim();
                if (!string.IsNullOrEmpty(rest)) return rest;
            }
        }
        return null;
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        for (int i = 0; i < needles.Length; i++)
        {
            string n = needles[i];
            if (n.Length <= 3)
            {
                // Short tokens like "ty", "gg", "wp", "bro", "rip", "int" match whole words so "city" doesn't match "ty"!
                if (MatchesWord(haystack, n)) return true;
            }
            else if (haystack.Contains(n, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesWord(string haystack, string word)
    {
        int idx = 0;
        while ((idx = haystack.IndexOf(word, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            int end = idx + word.Length;
            bool rightOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk) return true;
            idx = end;
        }
        return false;
    }

    // ---- Middle-Click Enemy Focus + Pulsing Brass Focus Reticle (Layer 106) ----
    private void TickEnemyFocusAndReticle(Viewport? vp, ulong now, bool modalOpen)
    {
        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
        NCombatRoom? combatRoom = NCombatRoom.Instance;
        bool mapOpen = NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance) && NMapScreen.Instance.IsOpen;
        bool combatLive = cs != null && !mapOpen && combatRoom != null && GodotObject.IsInstanceValid(combatRoom);

        bool midDown = Input.IsMouseButtonPressed(MouseButton.Middle);
        if (midDown && !_midMouseWasDown && combatLive && !modalOpen && !_wheelPanel.Visible && !_chatPanel.Visible && vp != null)
        {
            TryMiddleClickFocusEnemy(vp.GetMousePosition(), cs!, combatRoom!);
        }
        _midMouseWasDown = midDown;

        if (!combatLive)
        {
            if (_reticlePanel.Visible) _reticlePanel.Visible = false;
            return;
        }

        Creature? focusedEnemy = FindFocusedLivingEnemy(cs!);
        NCreature? creatureNode = focusedEnemy != null ? combatRoom!.GetCreatureNode(focusedEnemy) : null;
        Control? hitbox = creatureNode?.Hitbox;
        if (creatureNode == null || hitbox == null || !GodotObject.IsInstanceValid(hitbox) || !hitbox.IsVisibleInTree())
        {
            if (_reticlePanel.Visible) _reticlePanel.Visible = false;
            return;
        }

        if (!_reticlePanel.Visible)
        {
            _reticlePanel.Visible = true;
            _reticlePanel.ResetSize();
        }

        Rect2 r = Sts2Theme.GetScreenRect(hitbox);
        Vector2 sz = _reticlePanel.Size;
        if (sz.X < 40f) sz = new Vector2(106f, 26f);
        Vector2 vpSize = vp?.GetVisibleRect().Size ?? new Vector2(1920, 1080);

        // Anchor BELOW the enemy's feet & HP bar (never above their head where STS2 renders enemy Intent!)
        float bottomY = ComputeEnemyBottomY(creatureNode, r);
        float desiredY = bottomY + 8f;
        float handSafeMaxY = Sts2Theme.GetCombatHandSafeTopY(vpSize) - sz.Y;
        float maxY = Math.Max(r.End.Y + 6f, Math.Min(vpSize.Y - sz.Y - 16f, handSafeMaxY));
        float minY = Math.Min(r.End.Y + 6f, maxY);

        float rx = Math.Clamp(r.Position.X + (r.Size.X - sz.X) * 0.5f, 12f, Math.Max(12f, vpSize.X - sz.X - 12f));
        float ry = Math.Clamp(desiredY, minY, maxY);
        _reticlePanel.Position = new Vector2(rx, ry);

        // Subtle muted aged-gold breathing pulse (zero allocations, zero neon)
        float pulse = 0.5f + 0.5f * MathF.Sin(now * 0.005f);
        _reticlePanel.Modulate = new Color(
            0.94f + 0.06f * pulse,
            0.92f + 0.08f * pulse,
            0.86f + 0.08f * pulse,
            0.86f + 0.14f * pulse);
    }

    private static float ComputeEnemyBottomY(NCreature creatureNode, Rect2 hitboxRect)
    {
        float bottomY = hitboxRect.End.Y;
        float maxExtend = hitboxRect.End.Y + 140f;
        bool sawHpBar = false;

        try
        {
            NCreatureStateDisplay? stateDisplay = creatureNode._stateDisplay;
            if (stateDisplay != null && GodotObject.IsInstanceValid(stateDisplay) && stateDisplay.IsVisibleInTree())
            {
                void Consider(Control? c, bool isHpBar)
                {
                    if (c == null || !GodotObject.IsInstanceValid(c) || !c.IsVisibleInTree()) return;
                    Rect2 cr = Sts2Theme.GetScreenRect(c);
                    if (cr.Size.Y < 2f || cr.End.Y > maxExtend) return;
                    if (cr.End.Y > bottomY) bottomY = cr.End.Y;
                    if (isHpBar && cr.End.Y >= hitboxRect.End.Y - 2f) sawHpBar = true;
                }

                Consider(stateDisplay._healthBar, isHpBar: true);
                Consider(stateDisplay._hpBarHitbox, isHpBar: true);

                Control? powers = stateDisplay._powerContainer;
                if (powers != null && GodotObject.IsInstanceValid(powers) && powers.IsVisibleInTree() && powers.GetChildCount() > 0)
                {
                    Consider(powers, isHpBar: false);
                }
            }
        }
        catch { /* safe fallback */ }

        // If STS2's HP bar wasn't laid out below the hitbox yet, leave safe clearance for a standard ~28px HP bar
        if (!sawHpBar && bottomY <= hitboxRect.End.Y + 4f)
        {
            bottomY = hitboxRect.End.Y + 32f;
        }
        return bottomY;
    }

    private void TryMiddleClickFocusEnemy(Vector2 mousePos, CombatState cs, NCombatRoom combatRoom)
    {
        foreach (Creature enemy in cs.Enemies)
        {
            if (enemy.IsPlayer || !enemy.IsAlive || !enemy.CombatId.HasValue) continue;
            Control? hitbox = combatRoom.GetCreatureNode(enemy)?.Hitbox;
            if (hitbox == null || !GodotObject.IsInstanceValid(hitbox) || !hitbox.IsVisibleInTree()) continue;

            Rect2 rect = ScreenRect(hitbox).Grow(12f);
            if (!rect.HasPoint(mousePos)) continue;

            uint cid = enemy.CombatId.Value;
            int localSeat = ResolveLocalPlayerSeat();
            if (BubbleSyncProtocol.IsClientDisplayMode)
            {
                BubbleSyncProtocol.SendDirectiveToHost($"focus_id:{cid}", localSeat);
            }
            else
            {
                _coord.ApplyFocusEnemyById(cid, localSeat, toggleIfSame: true);
                AiLobbyOverlay.Instance?.RefreshDirectiveChromeNow();
            }
            return;
        }

        // Beat 2 "?" ping: middle-clicking a living AI teammate interrogates their most salient recent play!
        if (!BubbleSyncProtocol.IsClientDisplayMode && AiPartyRun.Current is AiPartyRun party)
        {
            RunState run = party.Run;
            foreach (int aiSeat in party.AiSeats)
            {
                if (aiSeat < 0 || aiSeat >= run.Players.Count) continue;
                Creature ally = run.Players[aiSeat].Creature;
                if (!ally.IsAlive) continue;
                Control? hitbox = combatRoom.GetCreatureNode(ally)?.Hitbox;
                if (hitbox == null || !GodotObject.IsInstanceValid(hitbox) || !hitbox.IsVisibleInTree()) continue;

                Rect2 rect = ScreenRect(hitbox).Grow(12f);
                if (!rect.HasPoint(mousePos)) continue;

                _coord.HandleInterrogationQuery(ResolveLocalPlayerNetId(), "?", forcedTargetSeat: aiSeat);
                return;
            }
        }
    }

    private Creature? FindFocusedLivingEnemy(CombatState cs)
    {
        if (!BubbleSyncProtocol.IsClientDisplayMode)
        {
            if (_coord.Directives.FocusEnemyCombatId is not uint targetId) return null;
            foreach (Creature e in cs.Enemies)
            {
                if (!e.IsPlayer && e.IsAlive && e.CombatId.HasValue && e.CombatId.Value == targetId)
                {
                    return e;
                }
            }
            return null;
        }

        string remoteName = AiLobbyOverlay.Instance?.CurrentFocusEnemyName ?? "";
        if (string.IsNullOrWhiteSpace(remoteName)) return null;
        foreach (Creature e in cs.Enemies)
        {
            if (!e.IsPlayer && e.IsAlive && string.Equals(e.Name, remoteName, StringComparison.OrdinalIgnoreCase))
            {
                return e;
            }
        }
        return null;
    }

    private void RefreshTileStates(ulong now)
    {
        bool onCooldown = now < _banterCooldownUntilMs;
        _banterCooldownShown = onCooldown;
        for (int i = 0; i < 5; i++)
        {
            _tileBtns[i].Disabled = onCooldown;
        }

        bool inCombat = CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
        bool inRest = RunManager.Instance?.State?.CurrentRoom is RestSiteRoom;
        bool hold = AiLobbyOverlay.Instance?.CurrentManualHold ?? false;
        CombatStance stance = AiLobbyOverlay.Instance?.CurrentStance ?? CombatStance.Balanced;

        _tileBtns[5].Text = hold ? "▶\nGo!" : "🛑\nWait";
        _tileBtns[5].Disabled = !inCombat;

        _tileBtns[6].Text = "🎯\nFocus";
        _tileBtns[6].Disabled = !inCombat;

        if (inRest)
        {
            _tileBtns[7].Text = "💖\nMend";
            _tileBtns[7].Disabled = false;
        }
        else
        {
            _tileBtns[7].Text = stance switch
            {
                CombatStance.PlaySafe => "🛡\nSafe",
                CombatStance.GoAggressive => "⚔\nAggro",
                _ => "🛡\nSafe / Bal",
            };
            _tileBtns[7].Disabled = false;
        }
    }

    private void UpdateResponsiveLayout(Vector2 vpSize)
    {
        float scale = Sts2Theme.GetEffectiveUiScale(vpSize, _cfg);
        float tileW = Math.Max(76f, Sts2Theme.ScaledPx(92f, scale));
        float tileH = Math.Max(52f, Sts2Theme.ScaledPx(60f, scale));
        int tileFont = Sts2Theme.ScaledFont(13, scale);
        int dockFont = Sts2Theme.ScaledFont(13, scale);

        for (int i = 0; i < 8; i++)
        {
            _tileBtns[i].CustomMinimumSize = new Vector2(tileW, tileH);
            _tileBtns[i].AddThemeFontSizeOverride("font_size", tileFont);
        }

        int dockPadH = Math.Max(8, (int)MathF.Round(Sts2Theme.ScaledPx(10f, scale)));
        int dockPadV = Math.Max(4, (int)MathF.Round(Sts2Theme.ScaledPx(5f, scale)));
        Sts2Theme.StyleButton(_talkBtn, fontSize: dockFont, accentBorder: Sts2Theme.BrassGold, textColor: Sts2Theme.GoldText, primary: true, allowFocus: false, padH: dockPadH, padV: dockPadV, radius: 6);
        Sts2Theme.StyleButton(_pingWheelBtn, fontSize: dockFont, accentBorder: Sts2Theme.BrassDim, textColor: Sts2Theme.ParchmentText, primary: false, allowFocus: false, padH: Math.Max(7, dockPadH - 1), padV: dockPadV, radius: 6);
        Sts2Theme.StyleButton(_resumeHoldBtn, fontSize: dockFont, accentBorder: Sts2Theme.EmeraldOk, textColor: Sts2Theme.EmeraldOk, primary: true, allowFocus: false, padH: dockPadH, padV: dockPadV, radius: 6);
        Sts2Theme.StyleLabel(_sentEchoLabel, fontSize: Sts2Theme.ScaledFont(13, scale), color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);

        Sts2Theme.StyleLabel(_reticleLabel, fontSize: Sts2Theme.ScaledFont(13, scale), color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        Sts2Theme.StyleLabel(_wheelHintLabel, fontSize: Sts2Theme.ScaledFont(12, scale, allowSubtleSmall: true), color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_chatPromptLbl, fontSize: Sts2Theme.ScaledFont(12, scale, allowSubtleSmall: true), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLineEdit(_chatInput, fontSize: Sts2Theme.ScaledFont(13, scale), accentBorder: Sts2Theme.BrassGold);

        if (_wheelPanel.Visible) PositionWheel(vpSize);
        if (_chatPanel.Visible) PositionChat(vpSize);
        if (_commsDockPanel.Visible) PositionCommsDock(vpSize);
        if (_sentEchoPanel.Visible) PositionSentEcho(vpSize);
    }

    private void PositionWheel(Vector2 vpSize)
    {
        _wheelPanel.ResetSize();
        Vector2 sz = _wheelPanel.Size;
        if (sz.X < 100f) sz = new Vector2(380f, 168f);

        // Keep strictly clear of TopBar/PotionContainer, left co-op portraits, Squad Crest, and bottom hand cards
        float leftClearX = Math.Max(16f, Sts2Theme.GetLeftPortraitsRightX(vpSize) + 16f);
        float maxX = Math.Max(leftClearX, vpSize.X - sz.X - 16f);
        float x = Math.Clamp((vpSize.X - sz.X) * 0.5f, leftClearX, maxX);

        float minY = Math.Max(110f, Sts2Theme.GetSafeTopY(vpSize, pad: 14f));
        if (AiLobbyOverlay.Instance?.GetSquadCrestRect() is Rect2 crestRect)
        {
            bool horizOverlap = x < crestRect.End.X + 8f && (x + sz.X) > crestRect.Position.X - 8f;
            if (horizOverlap)
            {
                minY = Math.Max(minY, crestRect.End.Y + 12f);
            }
        }
        float maxY = Math.Max(minY, vpSize.Y - sz.Y - 120f);
        float y = Math.Clamp(vpSize.Y * 0.56f - sz.Y * 0.5f, minY, maxY);
        _wheelPanel.Position = new Vector2(x, y);
    }

    private void PositionChat(Vector2 vpSize)
    {
        float w = Math.Min(420f, vpSize.X - 32f);
        _chatPanel.CustomMinimumSize = new Vector2(w, 0);
        _chatInput.CustomMinimumSize = new Vector2(w - 28f, 30);
        _chatPanel.ResetSize();
        Vector2 sz = _chatPanel.Size;
        if (sz.Y < 40f) sz = new Vector2(w, 66f);
        // Bottom-left clear of STS2's Energy Orb, Draw Pile, and Hand cards
        float x = 22f;
        float bottomClear = Math.Max(190f, vpSize.Y * 0.205f);
        float y = Math.Clamp(vpSize.Y - sz.Y - bottomClear, 110f, Math.Max(110f, vpSize.Y - sz.Y - 170f));
        _chatPanel.Position = new Vector2(x, y);
    }

    private void PositionCommsDock(Vector2 vpSize)
    {
        _commsDockPanel.ResetSize();
        Vector2 sz = _commsDockPanel.Size;
        if (sz.X < 80f) sz = new Vector2(204f, 40f);
        // Anchor directly above STS2's bottom-left Draw Pile & Energy Orb (same anchor band as _chatPanel!)
        // so clicking "💬 Talk [Enter]" opens the chat strip seamlessly in place, clear of Map Legend & Tutor Bar.
        var (x, y) = AiCommsInputGate.ComputeCommsDockPosition(
            vpSize.X,
            vpSize.Y,
            sz.X,
            sz.Y,
            Sts2Theme.GetSafeTopY(vpSize, pad: 12f));
        _commsDockPanel.Position = new Vector2(x, y);
    }

    private void PositionSentEcho(Vector2 vpSize)
    {
        _sentEchoPanel.ResetSize();
        Vector2 sz = _sentEchoPanel.Size;
        if (sz.Y < 20f) sz = new Vector2(220f, 30f);

        float anchorTopY;
        if (_chatPanel.Visible)
        {
            anchorTopY = _chatPanel.Position.Y;
        }
        else if (_commsDockPanel.Visible)
        {
            anchorTopY = _commsDockPanel.Position.Y;
        }
        else
        {
            float bottomClear = Math.Max(190f, vpSize.Y * 0.205f);
            anchorTopY = vpSize.Y - bottomClear - 40f;
        }

        float x = 22f;
        float minY = Math.Max(110f, Sts2Theme.GetSafeTopY(vpSize, pad: 12f));
        float y = Math.Max(minY, anchorTopY - sz.Y - 6f);
        _sentEchoPanel.Position = new Vector2(x, y);
    }

    private void ApplyTileButtonBaseStyle(Button btn, bool highlighted)
    {
        btn.FocusMode = Control.FocusModeEnum.None;
        btn.AddThemeStyleboxOverride("normal", highlighted ? _tileHighlightStyle : _tileNormStyle);
        btn.AddThemeStyleboxOverride("hover", _tileHoverStyle);
        btn.AddThemeStyleboxOverride("pressed", _tilePressStyle);
        btn.AddThemeStyleboxOverride("focus", _tileHighlightStyle);
        btn.AddThemeStyleboxOverride("disabled", _tileDisabledStyle);

        Font? f = Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", 13);
        btn.AddThemeColorOverride("font_color", highlighted ? Sts2Theme.GoldText : Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_hover_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_disabled_color", new Color(0.50f, 0.48f, 0.45f, 0.72f));
        btn.AddThemeConstantOverride("outline_size", 1);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.OutlineDark);
    }

    private void ReapplyFontsOnce()
    {
        Vector2 vp = _commsLayer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        int dockFont = Sts2Theme.ScaledFont(13, s);
        int dockPadH = Math.Max(8, (int)MathF.Round(Sts2Theme.ScaledPx(10f, s)));
        int dockPadV = Math.Max(4, (int)MathF.Round(Sts2Theme.ScaledPx(5f, s)));
        Sts2Theme.StyleButton(_talkBtn, fontSize: dockFont, accentBorder: Sts2Theme.BrassGold, textColor: Sts2Theme.GoldText, primary: true, allowFocus: false, padH: dockPadH, padV: dockPadV, radius: 6);
        Sts2Theme.StyleButton(_pingWheelBtn, fontSize: dockFont, accentBorder: Sts2Theme.BrassDim, textColor: Sts2Theme.ParchmentText, primary: false, allowFocus: false, padH: Math.Max(7, dockPadH - 1), padV: dockPadV, radius: 6);
        Sts2Theme.StyleButton(_resumeHoldBtn, fontSize: dockFont, accentBorder: Sts2Theme.EmeraldOk, textColor: Sts2Theme.EmeraldOk, primary: true, allowFocus: false, padH: dockPadH, padV: dockPadV, radius: 6);
        Sts2Theme.StyleLabel(_sentEchoLabel, fontSize: Sts2Theme.ScaledFont(13, s), color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_reticleLabel, fontSize: Sts2Theme.ScaledFont(13, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        Sts2Theme.StyleLabel(_wheelHintLabel, fontSize: Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_chatPromptLbl, fontSize: Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLineEdit(_chatInput, fontSize: Sts2Theme.ScaledFont(13, s), accentBorder: Sts2Theme.BrassGold);
        Font? f = Sts2Theme.BodyFont;
        if (f != null)
        {
            for (int i = 0; i < 8; i++)
            {
                _tileBtns[i].AddThemeFontOverride("font", f);
            }
        }
        if (_commsDockPanel.Visible) PositionCommsDock(vp);
        if (_sentEchoPanel.Visible) PositionSentEcho(vp);
    }

    private static bool HasActiveBotRun()
    {
        if (AiPartyRun.Current is AiPartyRun party)
        {
            return party.AiSeats.Count > 0 && !party.Run.IsGameOver;
        }
        if (BubbleSyncProtocol.IsClientDisplayMode && RunManager.Instance != null && RunManager.Instance.IsInProgress)
        {
            RunState? rs = RunManager.Instance.State;
            if (rs != null && !rs.IsGameOver)
            {
                for (int i = 0; i < rs.Players.Count; i++)
                {
                    if (HybridHostBridge.IsBotPeer(rs.Players[i].NetId)) return true;
                }
            }
        }
        return false;
    }

    private static int ResolveLocalPlayerSeat()
    {
        try
        {
            RunManager? rm = RunManager.Instance;
            RunState? rs = rm?.State;
            ulong myNetId = rm?.NetService?.NetId ?? 0UL;
            if (rs != null && myNetId != 0UL)
            {
                for (int i = 0; i < rs.Players.Count; i++)
                {
                    if (rs.Players[i].NetId == myNetId) return i;
                }
            }
        }
        catch { }
        return 0;
    }

    private static ulong ResolveLocalPlayerNetId()
    {
        try
        {
            ulong netId = RunManager.Instance?.NetService?.NetId ?? 0UL;
            if (netId != 0UL) return netId;
            AiPartyRun? party = AiPartyRun.Current;
            if (party != null && party.HumanSeats.Count > 0)
            {
                int hs = party.HumanSeats[0];
                if (hs >= 0 && hs < party.Run.Players.Count)
                {
                    return party.Run.Players[hs].NetId;
                }
            }
        }
        catch { }
        return 1UL;
    }

    private static Rect2 ScreenRect(Control c)
    {
        Transform2D xf = c.GetGlobalTransformWithCanvas();
        Vector2 p0 = xf * Vector2.Zero;
        Vector2 p1 = xf * c.Size;
        Vector2 min = new Vector2(Math.Min(p0.X, p1.X), Math.Min(p0.Y, p1.Y));
        Vector2 max = new Vector2(Math.Max(p0.X, p1.X), Math.Max(p0.Y, p1.Y));
        return new Rect2(min, max - min);
    }

#if !WORKSHOP_BUILD
    internal bool IsCommsDockVisibleForQa =>
        GodotObject.IsInstanceValid(_commsDockPanel) && _commsDockPanel.Visible;

    internal bool IsResumeHoldButtonVisibleForQa =>
        GodotObject.IsInstanceValid(_resumeHoldBtn) && _resumeHoldBtn.Visible;

    internal void ExecuteWheelTileForQa(int tileIndex)
    {
        ExecuteTile(tileIndex);
    }

    internal void SubmitChatForQa(string text)
    {
        SubmitChat(text);
    }
#endif
}
