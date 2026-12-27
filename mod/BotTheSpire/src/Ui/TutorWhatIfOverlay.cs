using System;
using System.Globalization;
using Godot;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Tutor;

namespace BotTheSpire.Ui;

/// <summary>
/// Native STS2 obsidian-and-gold Live Tutor modal card (plain Godot 4 nodes, zero Control subclassing).
/// Supports two crisp modes, anchored in the upper-center arena — clear of NTopBar, Potions,
/// SquadCrest/Live Tutor pill, and CardHand:
///
///   1. Blunder Critique Mode (<see cref="ShowCritique"/>, header <c>🎓 LIVE TUTOR</c>):
///      - Space:        Switch to GM Pick
///      - Enter / 2:    Play Anyway
///      - Esc / 1:      Cancel / Reconsider
///      - Subtle link:  Skip Tutor This Turn / Mute This Screen
///
///   2. Active Hint Mode (<see cref="ShowHint"/>, header <c>🎓 GRANDMASTER HINT</c>):
///      - Shows #1 Best Move (warm gold + calibrated SpireNet confidence %) vs #2 Runner-Up + plain-English Why
///      - Space:        Do GM Pick
///      - Esc:          Got It (close cleanly so you can play any counterfactual move)
/// </summary>
public sealed class TutorWhatIfOverlay
{
    private readonly Config _cfg;
    private readonly Sts2ModalShell _shell;
    private readonly Control _layer;
    private readonly PanelContainer _card;
    private readonly PanelContainer _innerSurface;
    private readonly VBoxContainer _vbox;
    private readonly HBoxContainer _headRow;
    private readonly ColorRect _topDivider;

    private readonly Label _headerLabel;
    private readonly PanelContainer _severityPill;
    private readonly Label _severityLabel;

    private readonly HBoxContainer _cmpRow;
    private readonly PanelContainer _leftBox;
    private readonly Label _leftTagLabel;
    private readonly Label _leftMoveLabel;

    private readonly PanelContainer _rightBox;
    private readonly Label _rightTagLabel;
    private readonly Label _rightMoveLabel;

    private readonly ScrollContainer _whyScroll;
    private readonly Label _whyLabel;
    private readonly Label _metaLabel;
    private readonly ColorRect _bottomDivider;

    private readonly HBoxContainer _btnRow;
    private readonly Button _primaryBtn;
    private readonly Button _secondaryBtn;
    private readonly HBoxContainer _footRow;
    private readonly Label _hotkeyHintLabel;
    private readonly Button _skipTurnBtn;

    private StyleBox _crimsonPillBox;
    private StyleBox _goldPillBox;
    private StyleBox _tealPillBox;
    private StyleBox _crimsonMoveBox;
    private StyleBox _goldMoveBox;
    private StyleBox _slateMoveBox;

    private Action? _onPrimary;
    private Action? _onSecondary;
    private Action? _onCancel;
    private Action? _onSkipTurn;
    private Func<bool>? _isContextStillValid;

    private bool _isHintMode;
    private bool _isCloseCallHint;
    private bool _isGolfMulliganMode;
    private int _activeToken;
    // Grounded LocalTacticalExplainer text (ExplainDeepParagraph / ExplainCritiqueText) for the active
    // Critique / Hint card. Async upgrades may only append beneath it — never replace it.
    private string _groundedWhyText = "";
    private ulong _openedMs;
    private ulong _autoDismissAtMs;
    private bool _isNodMode;
    private bool _fontsAppliedOnce;
    private float _appliedScale = -1f;
    private Vector2 _lastViewportSize;
    private float _activeCalibratedPwin = -1f;

    // Edge-triggered key state (zero Godot _Input subclassing)
    private bool _escWasDown;
    private bool _key1WasDown;
    private bool _key2WasDown;
    private bool _enterWasDown;
    private bool _spaceWasDown;

    public bool IsVisible => GodotObject.IsInstanceValid(_card) && _card.Visible;
    public bool IsHintMode => IsVisible && _isHintMode;
    public bool IsGolfMulliganMode => IsVisible && _isGolfMulliganMode;
    public bool IsBlockingModalVisible => IsVisible && !_isNodMode;
    public int ActiveToken => _activeToken;

    private static readonly Color CoralMuted = new Color(0.875f, 0.565f, 0.525f); // #DF9086 weathered coral
    private static readonly Color SlateTealTag = new Color(0.600f, 0.820f, 0.870f); // #99D1DE crisp slate-teal tag
    private static readonly Color SolidModalFrayedTint = new Color(0.075f, 0.118f, 0.149f, 0.995f);
    private static readonly Color SolidInnerPanelBg = new Color(0.090f, 0.137f, 0.169f, 0.99f);
    private static readonly Color SolidInnerPanelBorder = new Color(0.760f, 0.640f, 0.380f, 0.45f);
    private static readonly Color DividerColor = new Color(0.847f, 0.749f, 0.471f, 0.32f);

    private static StyleBoxFlat BuildSolidMoveCardStyle(Color bg, Color border, int padH, int padV)
    {
        return new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            BorderWidthLeft = 2,
            BorderWidthTop = 2,
            BorderWidthRight = 2,
            BorderWidthBottom = 2,
            CornerRadiusTopLeft = 7,
            CornerRadiusTopRight = 7,
            CornerRadiusBottomLeft = 7,
            CornerRadiusBottomRight = 7,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
            ShadowColor = new Color(0.0f, 0.0f, 0.0f, 0.45f),
            ShadowSize = 3,
            ShadowOffset = new Vector2(0f, 2f),
            AntiAliasing = true,
            AntiAliasingSize = 1.0f,
        };
    }

    public TutorWhatIfOverlay(Node root, Config cfg)
    {
        _cfg = cfg;
        Sts2Theme.EnsureFontsLoaded();

        _crimsonPillBox = Sts2Theme.MakeTinyOctagonBox(new Color(0.294f, 0.125f, 0.118f, 0.98f), padH: 9, padV: 3);
        _goldPillBox = Sts2Theme.MakeTinyOctagonBox(new Color(0.243f, 0.196f, 0.106f, 0.98f), padH: 9, padV: 3);
        _tealPillBox = Sts2Theme.MakeTinyOctagonBox(new Color(0.114f, 0.251f, 0.290f, 0.98f), padH: 9, padV: 3);
        _crimsonMoveBox = BuildSolidMoveCardStyle(
            bg: new Color(0.247f, 0.106f, 0.106f, 0.99f),
            border: new Color(0.760f, 0.340f, 0.290f, 0.92f),
            padH: 12, padV: 8);
        _goldMoveBox = BuildSolidMoveCardStyle(
            bg: new Color(0.184f, 0.153f, 0.082f, 0.99f),
            border: new Color(0.910f, 0.765f, 0.345f, 0.95f),
            padH: 12, padV: 8);
        _slateMoveBox = BuildSolidMoveCardStyle(
            bg: new Color(0.098f, 0.176f, 0.212f, 0.99f),
            border: new Color(0.380f, 0.620f, 0.680f, 0.92f),
            padH: 12, padV: 8);

        _shell = new Sts2ModalShell(root, new Sts2ModalShellOptions
        {
            LayerName = "BotTheSpireTutorLayer",
            Layer = Sts2ModalShellLayout.LayerTutorWhatIfModal,
            ScrimName = "TutorModalBackdropScrim",
            BackButtonName = "TutorModalBackButton",
            BackButtonTooltip = "Close (Esc)",
            ScrimBlocksInput = true,
            ScrimClickDismisses = false,
            CanScrimClickDismiss = () => _isHintMode,
            // Instant crisp display for reactive in-combat Critique / Golf Mulligan / [H] Hint decisions
            AnimateOpen = false,
            OnDismiss = InvokeCancel,
        });
        _layer = _shell.Layer;
        _card = _shell.Modal;
        _card.CustomMinimumSize = new Vector2(600f, 0f);
        _card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeFrayedModalBox(
            tint: SolidModalFrayedTint, padH: 26, padTop: 22, padBottom: 26));

        // Solid non-transparent obsidian inner surface so text & move cards have zero background bleed-through
        _innerSurface = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _innerSurface.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: SolidInnerPanelBg,
            border: SolidInnerPanelBorder,
            borderW: 1,
            radius: 7,
            padH: 14,
            padV: 12,
            shadowSize: 0));
        _card.AddChild(_innerSurface);

        _vbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _vbox.AddThemeConstantOverride("separation", 10);
        _innerSurface.AddChild(_vbox);

        // ---- 1. Header Row: [🎓 LIVE TUTOR / 🎓 GRANDMASTER HINT] [Badge Pill] [✕] ----
        _headRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _headRow.AddThemeConstantOverride("separation", 10);
        _vbox.AddChild(_headRow);

        _headerLabel = new Label
        {
            Text = "🎓 LIVE TUTOR",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_headerLabel, fontSize: 22, color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        _headRow.AddChild(_headerLabel);

        _severityPill = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _severityPill.AddThemeStyleboxOverride("panel", _crimsonPillBox);
        _severityLabel = new Label
        {
            Text = "Est. -6% pwin · 88% GM",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_severityLabel, fontSize: 16, color: Sts2Theme.RoastHeader, bold: true, outlineSize: 1);
        _severityPill.AddChild(_severityLabel);
        _headRow.AddChild(_severityPill);

        _topDivider = new ColorRect
        {
            Color = DividerColor,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _vbox.AddChild(_topDivider);

        // ---- 2. Comparison Strip: Critique [YOUR MOVE | GRANDMASTER PICK] or Hint [#1 BEST MOVE | #2 RUNNER-UP] ----
        _cmpRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _cmpRow.AddThemeConstantOverride("separation", 10);
        _vbox.AddChild(_cmpRow);

        _leftBox = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _leftBox.AddThemeStyleboxOverride("panel", _crimsonMoveBox);
        VBoxContainer lVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        lVbox.AddThemeConstantOverride("separation", 3);
        _leftBox.AddChild(lVbox);

        _leftTagLabel = new Label
        {
            Text = "YOUR MOVE",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.MarkSubtleHint(_leftTagLabel);
        Sts2Theme.StyleLabel(_leftTagLabel, fontSize: 14, color: CoralMuted, bold: true, outlineSize: 1);
        lVbox.AddChild(_leftTagLabel);

        _leftMoveLabel = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_leftMoveLabel, fontSize: 18, color: Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        lVbox.AddChild(_leftMoveLabel);
        _cmpRow.AddChild(_leftBox);

        _rightBox = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _rightBox.AddThemeStyleboxOverride("panel", _goldMoveBox);
        VBoxContainer rVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        rVbox.AddThemeConstantOverride("separation", 3);
        _rightBox.AddChild(rVbox);

        _rightTagLabel = new Label
        {
            Text = "GRANDMASTER PICK",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.MarkSubtleHint(_rightTagLabel);
        Sts2Theme.StyleLabel(_rightTagLabel, fontSize: 14, color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        rVbox.AddChild(_rightTagLabel);

        _rightMoveLabel = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_rightMoveLabel, fontSize: 18, color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        rVbox.AddChild(_rightMoveLabel);
        _cmpRow.AddChild(_rightBox);

        // ---- 3. Full Grounded Why Explanation (tight auto-sizing + ScrollContainer overflow guard) ----
        _whyScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FollowFocus = false,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        _vbox.AddChild(_whyScroll);

        _whyLabel = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_whyLabel, fontSize: 17, color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        _whyScroll.AddChild(_whyLabel);

        _metaLabel = new Label
        {
            Text = "",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.MarkSubtleHint(_metaLabel);
        Sts2Theme.StyleLabel(_metaLabel, fontSize: 14, color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        _vbox.AddChild(_metaLabel);

        _bottomDivider = new ColorRect
        {
            Color = DividerColor,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _vbox.AddChild(_bottomDivider);

        // ---- 4. Two Big Zero-Typing Action Buttons (Mouse + Gamepad + Touch + Hotkeys) ----
        _btnRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _btnRow.AddThemeConstantOverride("separation", 10);
        _vbox.AddChild(_btnRow);

        _primaryBtn = new Button
        {
            Text = "★ Switch to GM Pick [Space]",
            TooltipText = "Execute Grandmaster's recommended move (Space)",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = false,
            CustomMinimumSize = new Vector2(0, 46),
        };
        Sts2Theme.StyleRibbonButton(_primaryBtn, confirm: true, fontSize: 17, textColor: Sts2Theme.ParchmentText, allowFocus: true, padH: 16, padV: 8);
        _primaryBtn.Pressed += InvokePrimary;
        _btnRow.AddChild(_primaryBtn);

        _secondaryBtn = new Button
        {
            Text = "→ Play Anyway [Enter]",
            TooltipText = "Commit your original move (Enter / 2)",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = false,
            CustomMinimumSize = new Vector2(0, 46),
        };
        Sts2Theme.StyleRibbonButton(_secondaryBtn, confirm: false, fontSize: 17, textColor: Sts2Theme.ParchmentText, allowFocus: true, padH: 16, padV: 8);
        _secondaryBtn.Pressed += InvokeSecondary;
        _btnRow.AddChild(_secondaryBtn);

        // Wire horizontal Gamepad D-pad neighbor navigation between the two primary buttons
        _primaryBtn.FocusNeighborRight = _secondaryBtn.GetPath();
        _secondaryBtn.FocusNeighborLeft = _primaryBtn.GetPath();

        // ---- 5. Subtle Bottom Strip (Key Hints + "Skip Tutor This Turn") ----
        _footRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _footRow.AddThemeConstantOverride("separation", 10);
        _vbox.AddChild(_footRow);

        _hotkeyHintLabel = new Label
        {
            Text = "Space: Switch  ·  Enter: Play Anyway  ·  Esc: Reconsider",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.MarkSubtleHint(_hotkeyHintLabel);
        Sts2Theme.StyleLabel(_hotkeyHintLabel, fontSize: 14, color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        _footRow.AddChild(_hotkeyHintLabel);

        _skipTurnBtn = new Button
        {
            Text = "Skip Tutor This Turn",
            TooltipText = "Commit your move and silence Live Tutor critiques for the rest of this turn",
            Flat = true,
            ClipText = false,
            FocusMode = Control.FocusModeEnum.None,
        };
        StyleSkipLink(_skipTurnBtn, 1.0f);
        _skipTurnBtn.Pressed += InvokeSkipTurn;
        _footRow.AddChild(_skipTurnBtn);

        ApplyScaleStyling(GetViewportSize());
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private Vector2 GetViewportSize() =>
        _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_card)) return;
        _appliedScale = -1f;
        ApplyScaleStyling(GetViewportSize());
        if (IsVisible)
        {
            PositionCard();
        }
    }

    private static void StyleSkipLink(Button btn, float scale)
    {
        if (Sts2Theme.BodyFont != null) btn.AddThemeFontOverride("font", Sts2Theme.BodyFont);
        btn.AddThemeFontSizeOverride("font_size", Sts2Theme.ScaledFont(15, scale));
        btn.AddThemeColorOverride("font_color", Sts2Theme.MutedParchment);
        btn.AddThemeColorOverride("font_hover_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.BrassGold);
    }

    public int ShowCritique(
        TutorCritiqueContext ctx,
        TutorExplanation instantExplanation,
        Action onSwitchGm,
        Action onPlayAnyway,
        Action onCancel,
        Action onSkipTurn,
        Func<bool> isContextStillValid)
    {
        PrepareOpen(ctx.CalibratedPwin, isHintMode: false);
        int token = _activeToken;

        _onPrimary = onSwitchGm;
        _onSecondary = onPlayAnyway;
        _onCancel = onCancel;
        _onSkipTurn = onSkipTurn;
        _isContextStillValid = isContextStillValid;

        // Restore full critique layout (in case previous display was a compact Coach Nod)
        _topDivider.Visible = true;
        _cmpRow.Visible = true;
        _bottomDivider.Visible = true;
        _btnRow.Visible = true;
        _footRow.Visible = true;

        float s = Sts2Theme.GetEffectiveUiScale(GetViewportSize(), _cfg);
        _severityPill.Visible = true;
        _severityPill.AddThemeStyleboxOverride("panel", _crimsonPillBox);
        Sts2Theme.StyleLabel(_severityLabel, fontSize: Sts2Theme.ScaledFont(16, s), color: Sts2Theme.RoastHeader, bold: true, outlineSize: 1);

        int gmPct = (int)MathF.Round(Math.Clamp(ctx.GmProb * 100f, 1f, 99f));
        if (ctx.EstimatedPwinDropPct >= 0.8f)
        {
            string impactLabel = ctx.Kind == TutorDecisionKind.Map && !float.IsFinite(ctx.CalibratedPwin)
                ? "Est. impact (policy)"
                : "Δpwin";
            _severityLabel.Text = ctx.Kind == TutorDecisionKind.Map
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "Est. -{0:0.#}pp (policy) · {1}% GM",
                    ctx.EstimatedPwinDropPct,
                    gmPct)
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "-{0:0}% {1} · {2}% GM",
                    MathF.Round(ctx.EstimatedPwinDropPct),
                    impactLabel,
                    gmPct);
        }
        else
        {
            _severityLabel.Text = $"{gmPct}% GM Confidence";
        }

        // Critique Comparison Strip: Left = YOUR MOVE (coral), Right = GRANDMASTER PICK (warm gold)
        _leftBox.Visible = true;
        _leftBox.AddThemeStyleboxOverride("panel", _crimsonMoveBox);
        Sts2Theme.StyleLabel(_leftTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: CoralMuted, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_leftMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        _leftMoveLabel.Text = string.IsNullOrWhiteSpace(ctx.HumanActionLabel) ? "Your Move" : ctx.HumanActionLabel;

        _rightBox.Visible = true;
        _rightBox.AddThemeStyleboxOverride("panel", _goldMoveBox);
        Sts2Theme.StyleLabel(_rightTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_rightMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        _rightMoveLabel.Text = string.IsNullOrWhiteSpace(ctx.GmActionLabel) ? "Grandmaster Pick" : ctx.GmActionLabel;

        _groundedWhyText = instantExplanation.Text ?? "";
        _whyLabel.Text = _groundedWhyText;
        UpdateMetaFooter(instantExplanation.Source, ctx.CalibratedPwin);

        _primaryBtn.Visible = true;
        _secondaryBtn.Visible = true;

        if (ctx.IsDrawnRouteCoach)
        {
            _headerLabel.Text = "🧭 MAP ROUTE COACH";
            _shell.SetBackButtonTooltip("Dismiss (Esc / 1)");
            _leftTagLabel.Text = "YOUR DRAWN LINE";
            _rightTagLabel.Text = "GRANDMASTER ROUTE";
            _primaryBtn.Text = "★ Vote GM Pick [Space]";
            _primaryBtn.TooltipText = "Vote for Grandmaster's recommended route (Space)";
            _secondaryBtn.Text = "→ Keep My Line [Enter]";
            _secondaryBtn.TooltipText = "Keep your drawn line (Enter / 2)";
            _hotkeyHintLabel.Text = "Space: Vote GM  ·  Enter: Keep Line  ·  Esc: Dismiss";
        }
        else
        {
            _headerLabel.Text = "🎓 LIVE TUTOR";
            _shell.SetBackButtonTooltip("Reconsider (Esc / 1)");
            _leftTagLabel.Text = "YOUR MOVE";
            _rightTagLabel.Text = "GRANDMASTER PICK";
            _primaryBtn.Text = (ctx.Kind == TutorDecisionKind.Shop && ctx.GmIsSaveGold)
                ? "★ Save Gold (Skip) [Space]"
                : "★ Switch to GM Pick [Space]";
            _primaryBtn.TooltipText = "Execute Grandmaster's recommended move (Space)";
            _secondaryBtn.Text = "→ Play Anyway [Enter]";
            _secondaryBtn.TooltipText = "Commit your original move (Enter / 2)";
            _hotkeyHintLabel.Text = "Space: Switch to GM  ·  Enter: Play Anyway  ·  Esc: Reconsider";
        }

        _skipTurnBtn.Visible = true;
        _skipTurnBtn.Text = ctx.IsDrawnRouteCoach
            ? "Mute Map Coach"
            : (ctx.Kind is TutorDecisionKind.CombatPlayCard or TutorDecisionKind.CombatEndTurn
                ? "Skip Tutor This Turn"
                : "Mute This Screen");

        ShowModalChrome();
        PositionCard();
        return token;
    }

    /// <summary>
    /// Golf Mode optional mid-air Mulligan modal: pauses ONLY right before a <c>?? Blunder</c>
    /// resolves so the player can cleanly <c>[↺ Take Back]</c> or <c>[→ Play Anyway]</c>.
    /// </summary>
    public int ShowGolfMulligan(
        TutorGolfVerdict verdict,
        TutorCritiqueContext? ctx,
        Action onTakeBack,
        Action onPlayAnyway,
        Func<bool> isContextStillValid)
    {
        float calPwin = ctx?.CalibratedPwin ?? -1f;
        PrepareOpen(calPwin, isHintMode: false);
        _isGolfMulliganMode = true;
        int token = _activeToken;

        _onPrimary = onTakeBack;
        _onSecondary = onPlayAnyway;
        _onCancel = onTakeBack;
        _onSkipTurn = null;
        _isContextStillValid = isContextStillValid;

        _topDivider.Visible = true;
        _cmpRow.Visible = true;
        _bottomDivider.Visible = true;
        _btnRow.Visible = true;
        _footRow.Visible = true;

        float s = Sts2Theme.GetEffectiveUiScale(GetViewportSize(), _cfg);
        _headerLabel.Text = "⛳ GOLF MULLIGAN";
        _shell.SetBackButtonTooltip("Take Back (Esc)");

        _severityPill.Visible = true;
        _severityPill.AddThemeStyleboxOverride("panel", _crimsonPillBox);
        Sts2Theme.StyleLabel(_severityLabel, fontSize: Sts2Theme.ScaledFont(16, s), color: Sts2Theme.RoastHeader, bold: true, outlineSize: 1);
        _severityLabel.Text = verdict.DeltaPwinPp >= 0.05f
            ? string.Format(CultureInfo.InvariantCulture, "?? Blunder (-{0:0.0}pp)", verdict.DeltaPwinPp)
            : "?? Blunder";

        _leftBox.Visible = true;
        _leftBox.AddThemeStyleboxOverride("panel", _crimsonMoveBox);
        Sts2Theme.StyleLabel(_leftTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: CoralMuted, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_leftMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        _leftTagLabel.Text = $"YOUR MOVE · {verdict.ChosenPct}%";
        _leftMoveLabel.Text = verdict.ChosenLabel;

        _rightBox.Visible = true;
        _rightBox.AddThemeStyleboxOverride("panel", _goldMoveBox);
        Sts2Theme.StyleLabel(_rightTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_rightMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        _rightTagLabel.Text = $"GRANDMASTER PICK · {verdict.GmPct}%";
        _rightMoveLabel.Text = verdict.GmLabel;

        _whyLabel.Text = verdict.WhyExplanation;
        UpdateMetaFooter("Golf Tutor · SpireNet", calPwin);

        _primaryBtn.Visible = true;
        _primaryBtn.Text = "↺ Take Back [Space]";
        _primaryBtn.TooltipText = "Undo this move before it resolves and pick again (Space / Esc)";
        _secondaryBtn.Visible = true;
        _secondaryBtn.Text = "→ Play Anyway [Enter]";
        _secondaryBtn.TooltipText = "Commit your original move and record it on your scorecard (Enter / 2)";

        _hotkeyHintLabel.Text = "Space / Esc: Take Back  ·  Enter: Play Anyway";
        _skipTurnBtn.Visible = false;

        ShowModalChrome();
        PositionCard();
        return token;
    }

    /// <summary>
    /// On-demand Golf Move Review modal opened by clicking the <c>Acc</c> pill on the Tutor Bar,
    /// clicking <c>[🔍 Review [H]]</c> on an Oops! card, or pressing <c>H</c> while an Oops! card is visible.
    /// </summary>
    public int ShowGolfReview(
        TutorGolfVerdict verdict,
        TutorGolfSessionStats stats,
        Action? onClose = null)
    {
        float calPwin = verdict.CritiqueContext?.CalibratedPwin ?? -1f;
        PrepareOpen(calPwin, isHintMode: true);
        int token = _activeToken;

        Action closeCb = onClose ?? (() => { });
        _onPrimary = null;
        _onSecondary = closeCb;
        _onCancel = closeCb;
        _onSkipTurn = null;
        _isContextStillValid = null;

        float s = Sts2Theme.GetEffectiveUiScale(GetViewportSize(), _cfg);
        _headerLabel.Text = "⛳ GOLF MOVE REVIEW";
        _shell.SetBackButtonTooltip("Close (Esc)");

        bool isBlunder = verdict.Grade == TutorMoveGrade.Blunder;
        bool isBest = verdict.Grade == TutorMoveGrade.Best;
        bool isGood = verdict.Grade == TutorMoveGrade.Good;
        _isCloseCallHint = isGood;

        _severityPill.Visible = true;
        _severityPill.AddThemeStyleboxOverride("panel", isBlunder ? _crimsonPillBox : (isGood ? _tealPillBox : _goldPillBox));
        Color pillTextCol = isBlunder ? Sts2Theme.RoastHeader : (isGood ? Sts2Theme.ParchmentText : Sts2Theme.GoldText);
        Sts2Theme.StyleLabel(_severityLabel, fontSize: Sts2Theme.ScaledFont(16, s), color: pillTextCol, bold: true, outlineSize: 1);
        string deltaTag = verdict.DeltaPwinPp >= 0.05f
            ? string.Format(CultureInfo.InvariantCulture, " (-{0:0.0}pp)", verdict.DeltaPwinPp)
            : "";
        _severityLabel.Text = $"{verdict.GradeSymbol} {verdict.GradeLabel}{deltaTag} · {TutorGolfGrader.FormatAccuracyPillText(stats)}";

        _topDivider.Visible = true;
        _cmpRow.Visible = true;

        _leftBox.Visible = true;
        _leftBox.AddThemeStyleboxOverride("panel", isBest ? _goldMoveBox : (isGood ? _slateMoveBox : _crimsonMoveBox));
        Color leftTagCol = isBest ? Sts2Theme.GoldText : (isGood ? SlateTealTag : CoralMuted);
        Sts2Theme.StyleLabel(_leftTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: leftTagCol, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_leftMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: isBest ? Sts2Theme.GoldText : Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        _leftTagLabel.Text = $"YOU PLAYED · {verdict.ChosenPct}%";
        _leftMoveLabel.Text = verdict.ChosenLabel;

        bool showRight = !string.Equals(verdict.ChosenLabel, verdict.GmLabel, StringComparison.OrdinalIgnoreCase) || !isBest;
        _rightBox.Visible = showRight;
        if (showRight)
        {
            _rightBox.AddThemeStyleboxOverride("panel", _goldMoveBox);
            Sts2Theme.StyleLabel(_rightTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
            Sts2Theme.StyleLabel(_rightMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
            _rightTagLabel.Text = $"GRANDMASTER PICK · {verdict.GmPct}%";
            _rightMoveLabel.Text = verdict.GmLabel;
        }

        _whyLabel.Text = verdict.WhyExplanation;
        _metaLabel.Text = stats.FormatScorecardSummary();
        _metaLabel.Visible = true;

        _bottomDivider.Visible = true;
        _btnRow.Visible = true;
        _footRow.Visible = true;
        _primaryBtn.Visible = false;
        _secondaryBtn.Visible = true;
        _secondaryBtn.Text = "Got It [Esc]";
        _secondaryBtn.TooltipText = "Close Golf Move Review (Esc)";
        _hotkeyHintLabel.Text = "Esc / H: Close";
        _skipTurnBtn.Visible = false;

        ShowModalChrome();
        PositionCard();
        return token;
    }

    /// <summary>
    /// Displays a quick, non-blocking gold confirmation nod (e.g. when the human's drawn map route
    /// matches SpireNet's Grandmaster pick) that auto-dismisses cleanly after <paramref name="autoDismissMs"/>.
    /// </summary>
    public int ShowCoachNod(
        string header,
        string pillText,
        string message,
        float calibratedPwin,
        Func<bool>? isContextStillValid,
        ulong autoDismissMs = 4200UL)
    {
        PrepareOpen(calibratedPwin, isHintMode: false);
        int token = _activeToken;
        _autoDismissAtMs = _openedMs + Math.Max(1500UL, autoDismissMs);
        _isNodMode = true;

        _onPrimary = null;
        _onSecondary = null;
        _onCancel = null;
        _onSkipTurn = null;
        _isContextStillValid = isContextStillValid;

        float s = Sts2Theme.GetEffectiveUiScale(GetViewportSize(), _cfg);
        _headerLabel.Text = string.IsNullOrWhiteSpace(header) ? "🧭 MAP ROUTE COACH" : header;
        _severityPill.Visible = true;
        _severityPill.AddThemeStyleboxOverride("panel", _goldPillBox);
        Sts2Theme.StyleLabel(_severityLabel, fontSize: Sts2Theme.ScaledFont(16, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        _severityLabel.Text = string.IsNullOrWhiteSpace(pillText) ? "✓ Matches GM" : pillText;

        _topDivider.Visible = false;
        _cmpRow.Visible = false;
        _bottomDivider.Visible = false;
        _btnRow.Visible = false;
        _footRow.Visible = false;
        _shell.Show(GetViewportSize(), animate: false, showScrim: false, showBackButton: false);

        _whyLabel.Text = message;
        UpdateMetaFooter("SpireNet", calibratedPwin);

        PositionCard();
        return token;
    }

    public int ShowHint(
        TutorCritiqueContext ctx,
        TutorExplanation instantExplanation,
        Action? onDoGmPick,
        Action onGotIt,
        Func<bool> isContextStillValid)
    {
        PrepareOpen(ctx.CalibratedPwin, isHintMode: true);
        int token = _activeToken;

        _onPrimary = onDoGmPick ?? onGotIt;
        _onSecondary = onGotIt;
        _onCancel = onGotIt;
        _onSkipTurn = null;
        _isContextStillValid = isContextStillValid;

        float s = Sts2Theme.GetEffectiveUiScale(GetViewportSize(), _cfg);
        _headerLabel.Text = ctx.IsHoverComparison ? "🎓 GRANDMASTER BREAKDOWN" : "🎓 GRANDMASTER HINT";
        _shell.SetBackButtonTooltip("Got It (Esc)");

        int gmPct = (int)MathF.Round(Math.Clamp(ctx.GmProb * 100f, 1f, 99f));
        bool hasRunnerUp = !string.IsNullOrWhiteSpace(ctx.HumanActionLabel);
        int ruPct = (int)MathF.Round(Math.Clamp(ctx.HumanProb * 100f, 0f, 99f));
        bool closeCall = hasRunnerUp && (ctx.GmProb - ctx.HumanProb) <= 0.18f;
        bool slamDunk = !hasRunnerUp || (ctx.GmProb >= 0.72f && (ctx.GmProb - ctx.HumanProb) >= 0.35f);
        _isCloseCallHint = closeCall;

        _severityPill.Visible = true;
        _severityPill.AddThemeStyleboxOverride("panel", closeCall ? _tealPillBox : _goldPillBox);
        Sts2Theme.StyleLabel(_severityLabel, fontSize: Sts2Theme.ScaledFont(16, s), color: closeCall ? Sts2Theme.ParchmentText : Sts2Theme.GoldText, bold: true, outlineSize: 1);
        _severityLabel.Text = slamDunk
            ? $"{gmPct}% GM · Slam Dunk"
            : (closeCall ? $"{gmPct}% GM · Close Call" : $"{gmPct}% GM Confidence");

        // Hint Comparison Strip: Left = #1 BEST MOVE (warm gold rim), Right = #2 RUNNER-UP / HOVERED MOVE (crisp slate-teal rim)
        _topDivider.Visible = true;
        _cmpRow.Visible = true;
        _leftBox.Visible = true;
        _leftBox.AddThemeStyleboxOverride("panel", _goldMoveBox);
        Sts2Theme.StyleLabel(_leftTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_leftMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        _leftTagLabel.Text = $"#1 BEST MOVE · {gmPct}% GM";
        _leftMoveLabel.Text = string.IsNullOrWhiteSpace(ctx.GmActionLabel) ? "Grandmaster Pick" : ctx.GmActionLabel;

        _rightBox.Visible = hasRunnerUp;
        if (hasRunnerUp)
        {
            _rightBox.AddThemeStyleboxOverride("panel", _slateMoveBox);
            Sts2Theme.StyleLabel(_rightTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: SlateTealTag, bold: true, outlineSize: 1);
            Sts2Theme.StyleLabel(_rightMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
            _rightTagLabel.Text = ctx.IsHoverComparison
                ? $"HOVERED CHOICE · {ruPct}%"
                : $"#2 RUNNER-UP · {ruPct}%";
            _rightMoveLabel.Text = ctx.HumanActionLabel;
        }

        _groundedWhyText = instantExplanation.Text ?? "";
        _whyLabel.Text = _groundedWhyText;
        UpdateMetaFooter(instantExplanation.Source, ctx.CalibratedPwin);

        _bottomDivider.Visible = true;
        _btnRow.Visible = true;
        _footRow.Visible = true;

        bool canExecute = onDoGmPick != null;
        _primaryBtn.Visible = canExecute;
        _primaryBtn.Text = "★ Play GM Pick [Space]";
        _primaryBtn.TooltipText = "Execute Grandmaster's #1 Pick immediately (Space)";
        _secondaryBtn.Visible = true;
        _secondaryBtn.Text = "Got It [Esc]";
        _secondaryBtn.TooltipText = "Close breakdown so you can play any move you want (Esc)";

        _hotkeyHintLabel.Text = canExecute
            ? "Space: Play GM Pick  ·  Esc: Close"
            : "Esc: Close";
        _skipTurnBtn.Visible = false;

        ShowModalChrome();
        PositionCard();
        return token;
    }

    public int ShowInfoHint(string badgeText, string message, Func<bool>? isContextStillValid = null)
    {
        PrepareOpen(-1f, isHintMode: true);
        int token = _activeToken;

        _onPrimary = null;
        _onSecondary = () => { };
        _onCancel = () => { };
        _onSkipTurn = null;
        _isContextStillValid = isContextStillValid;

        float s = Sts2Theme.GetEffectiveUiScale(GetViewportSize(), _cfg);
        _headerLabel.Text = "🎓 GRANDMASTER HINT";
        _shell.SetBackButtonTooltip("Got It (Esc)");

        _isCloseCallHint = true;
        _severityPill.Visible = !string.IsNullOrWhiteSpace(badgeText);
        _severityPill.AddThemeStyleboxOverride("panel", _tealPillBox);
        Sts2Theme.StyleLabel(_severityLabel, fontSize: Sts2Theme.ScaledFont(16, s), color: Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        _severityLabel.Text = badgeText;

        _topDivider.Visible = true;
        _cmpRow.Visible = false;
        _bottomDivider.Visible = true;
        _btnRow.Visible = true;
        _footRow.Visible = true;
        _whyLabel.Text = message;
        _metaLabel.Visible = false;

        _primaryBtn.Visible = false;
        _secondaryBtn.Visible = true;
        _secondaryBtn.Text = "Got It [Esc]";
        _secondaryBtn.TooltipText = "Close hint (Esc)";
        _hotkeyHintLabel.Text = "Esc: Close";
        _skipTurnBtn.Visible = false;

        ShowModalChrome();
        PositionCard();
        return token;
    }

    private void ShowModalChrome()
    {
        _shell.Show(GetViewportSize(), animate: false, showScrim: true, showBackButton: true);
    }

    private void PrepareOpen(float calibratedPwin, bool isHintMode)
    {
        Vector2 vp = GetViewportSize();
        Sts2Theme.EnsureFontsLoaded();
        float scale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        if ((!_fontsAppliedOnce && Sts2Theme.BodyFont != null) || MathF.Abs(scale - _appliedScale) >= 0.005f)
        {
            if (Sts2Theme.BodyFont != null) _fontsAppliedOnce = true;
            ApplyScaleStyling(vp);
        }

        _activeToken++;
        _groundedWhyText = "";
        _isHintMode = isHintMode;
        _isGolfMulliganMode = false;
        _isNodMode = false;
        _autoDismissAtMs = 0UL;
        _openedMs = Time.GetTicksMsec();
        _activeCalibratedPwin = calibratedPwin;

        // Snapshot current key states so held keys during click don't fire on frame 0
        _escWasDown = Input.IsPhysicalKeyPressed(Key.Escape);
        _key1WasDown = Input.IsPhysicalKeyPressed(Key.Key1);
        _key2WasDown = Input.IsPhysicalKeyPressed(Key.Key2);
        _enterWasDown = Input.IsPhysicalKeyPressed(Key.Enter) || Input.IsPhysicalKeyPressed(Key.KpEnter);
        _spaceWasDown = Input.IsPhysicalKeyPressed(Key.Space);
    }

    public void Shutdown()
    {
        Sts2Theme.UiScaleChanged -= OnUiScaleChanged;
        Hide();
    }

    public void UpdateExplanationIfTokenMatches(int token, TutorExplanation upgraded)
    {
#if !WORKSHOP_BUILD
        if (FreezeExplanationUpdatesForAudit) return;
#endif
        if (token != _activeToken || !IsVisible || string.IsNullOrWhiteSpace(upgraded.Text))
        {
            return;
        }
        // Never overwrite the grounded explanation (Golf / Live [H] Hint, Blunder Critique, Route Coach):
        // local SpireGPT is refused outright, and an allowed Custom LLM note is only stacked underneath.
        if (string.IsNullOrWhiteSpace(_groundedWhyText)
            || !LocalTacticalExplainer.IsTutorUpgradeAllowed(upgraded, LocalTacticalExplainer.IsCustomTutorLlmConfigured()))
        {
            return;
        }
        string composed = LocalTacticalExplainer.ComposeTutorExplanationWithUpgrade(
            _groundedWhyText,
            upgraded,
            LocalTacticalExplainer.IsCustomTutorLlmConfigured());
        if (string.Equals(composed, _groundedWhyText, StringComparison.Ordinal))
        {
            return;
        }
        _whyLabel.Text = composed;
        UpdateMetaFooter($"SpireNet + {upgraded.Source}", _activeCalibratedPwin);
        PositionCard();
    }

    private void UpdateMetaFooter(string source, float calibratedPwin)
    {
        string srcLabel = string.IsNullOrWhiteSpace(source) ? "SpireNet" : source;
        if (calibratedPwin >= 0f && calibratedPwin <= 1f)
        {
            int pwPct = (int)MathF.Round(calibratedPwin * 100f);
            _metaLabel.Text = $"{srcLabel} · Calibrated Win Rate {pwPct}%";
            _metaLabel.Visible = true;
        }
        else
        {
            _metaLabel.Text = srcLabel;
            _metaLabel.Visible = !string.IsNullOrWhiteSpace(source);
        }
    }

    public void Hide()
    {
        _activeToken++;
        _isHintMode = false;
        _isGolfMulliganMode = false;
        _autoDismissAtMs = 0UL;
        _isNodMode = false;
        _onPrimary = null;
        _onSecondary = null;
        _onCancel = null;
        _onSkipTurn = null;
        _isContextStillValid = null;

        if (GodotObject.IsInstanceValid(_primaryBtn) && _primaryBtn.HasFocus())
        {
            _primaryBtn.ReleaseFocus();
        }
        if (GodotObject.IsInstanceValid(_secondaryBtn) && _secondaryBtn.HasFocus())
        {
            _secondaryBtn.ReleaseFocus();
        }
        _shell.Hide();
    }

    public void Tick()
    {
        if (!IsVisible) return;

        // Auto-dismiss if the run ended, underlying screen/combat turn ended externally, or Tutor was toggled off
        RunManager? rm = RunManager.Instance;
#if STS2_V0111
        bool isGameOver = rm?.IsGameOver == true;
#else
        bool isGameOver = rm?.IsGameOver == true || rm?.HasRunEnded == true;
#endif
        if (isGameOver || !TutorWhatIfController.IsTutorEffectivelyEnabled || (_isContextStillValid != null && !_isContextStillValid()))
        {
            Hide();
            return;
        }

        ulong nowTick = Time.GetTicksMsec();
        if (_autoDismissAtMs > 0UL && nowTick >= _autoDismissAtMs)
        {
            Hide();
            return;
        }

        Vector2 vp = GetViewportSize();
        float scale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        if (vp != _lastViewportSize || MathF.Abs(scale - _appliedScale) >= 0.005f)
        {
            _lastViewportSize = vp;
            ApplyScaleStyling(vp);
            PositionCard();
        }
        else if (GodotObject.IsInstanceValid(_card))
        {
            // Re-sync card height once Godot finishes deferred WordSmart label layout (shrink OR grow!)
            Vector2 minSz = _card.GetCombinedMinimumSize();
            float safeTop = Math.Max(86f, Sts2Theme.GetSafeTopY(vp, pad: 12f));
            float handTop = Sts2Theme.GetCombatHandSafeTopY(vp);
            float maxCardH = Math.Max(220f, handTop - safeTop - 24f);
            float expectedH = Math.Min(minSz.Y, maxCardH);
            if (MathF.Abs(_card.Size.Y - expectedH) > 8f || _card.Size.Y > maxCardH + 2f)
            {
                PositionCard();
            }
        }

        // Compact nod toast doesn't steal Space/Enter/1/2 hotkeys (only Esc closes early)
        if (_isNodMode)
        {
            bool escNod = Input.IsPhysicalKeyPressed(Key.Escape);
            if (escNod && !_escWasDown && (nowTick - _openedMs) >= 180UL)
            {
                Sts2ModalShell.NotifyEscapeDismissed();
                Hide();
            }
            _escWasDown = escNod;
            return;
        }

        // Ignore keyboard shortcuts while chat input is open
        if (Entry.Comms?.IsChatActive == true) return;

        bool escDown = Input.IsPhysicalKeyPressed(Key.Escape);
        bool k1Down = Input.IsPhysicalKeyPressed(Key.Key1);
        bool k2Down = Input.IsPhysicalKeyPressed(Key.Key2);
        bool enterDown = Input.IsPhysicalKeyPressed(Key.Enter) || Input.IsPhysicalKeyPressed(Key.KpEnter);
        bool spaceDown = Input.IsPhysicalKeyPressed(Key.Space);

        ulong now = Time.GetTicksMsec();
        bool pastDebounce = (now - _openedMs) >= 120UL;

        if (pastDebounce)
        {
            if (_isHintMode)
            {
                if (escDown && !_escWasDown)
                {
                    Sts2ModalShell.NotifyEscapeDismissed();
                    InvokeCancel();
                }
                else if (spaceDown && !_spaceWasDown && _primaryBtn.Visible)
                {
                    InvokePrimary();
                }
            }
            else
            {
                if ((escDown && !_escWasDown) || (k1Down && !_key1WasDown))
                {
                    if (escDown && !_escWasDown) Sts2ModalShell.NotifyEscapeDismissed();
                    InvokeCancel();
                }
                else if (spaceDown && !_spaceWasDown)
                {
                    InvokePrimary();
                }
                else if ((enterDown && !_enterWasDown) || (k2Down && !_key2WasDown))
                {
                    InvokeSecondary();
                }
            }
        }

        _escWasDown = escDown;
        _key1WasDown = k1Down;
        _key2WasDown = k2Down;
        _enterWasDown = enterDown;
        _spaceWasDown = spaceDown;
    }

    private void InvokePrimary()
    {
        Action? cb = _onPrimary;
        Hide();
        cb?.Invoke();
    }

    private void InvokeSecondary()
    {
        Action? cb = _onSecondary;
        Hide();
        cb?.Invoke();
    }

    private void InvokeCancel()
    {
        Action? cb = _onCancel;
        Hide();
        cb?.Invoke();
    }

    private void InvokeSkipTurn()
    {
        Action? cb = _onSkipTurn;
        Hide();
        cb?.Invoke();
    }

    private void PositionCard()
    {
        Vector2 vp = GetViewportSize();
        _lastViewportSize = vp;
        float scale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        if (MathF.Abs(scale - _appliedScale) >= 0.005f)
        {
            ApplyScaleStyling(vp);
        }

        // Keep full-viewport backdrop scrim & left-side native Back button synced to live viewport dimensions
        if (!_isNodMode)
        {
            _shell.SyncScrimAndBackButton(vp);
        }

        // Upper-center arena: strictly below NTopBar/Potions and strictly above Combat Hand!
        float safeTop = Math.Max(86f, Sts2Theme.GetSafeTopY(vp, pad: 12f));
        float handTop = Sts2Theme.GetCombatHandSafeTopY(vp);
        float maxCardH = Math.Max(220f, handTop - safeTop - 24f);

        float baseW = vp.X <= 1366f ? 460f : 600f;
        float maxAvailW = vp.X - 48f;
        // Leave room for the top-right Whisper / Squad Crest during side-by-side layout on wide screens
        Rect2? crest = AiLobbyOverlay.Instance?.GetSquadCrestRect();
        float targetW = Math.Min(Sts2Theme.ScaledPx(baseW, scale), maxAvailW);

        int padH = Math.Max(26, Sts2Theme.ScaledInt(26, scale, minPx: 26));
        int innerPadH = Sts2Theme.ScaledInt(14, scale, minPx: 10);
        // Pin autowrap labels to real inner width BEFORE ResetSize() so Godot never computes
        // a 1-char-wide 1800px tall minimum height on first open!
        float innerW = Math.Max(220f, targetW - (padH + innerPadH) * 2f);
        float halfInnerW = Math.Max(110f, (innerW - Sts2Theme.ScaledPx(12f, scale)) * 0.5f - Sts2Theme.ScaledPx(28f, scale));
        if (GodotObject.IsInstanceValid(_whyLabel))
            _whyLabel.CustomMinimumSize = new Vector2(innerW - 6f, 0f);
        if (GodotObject.IsInstanceValid(_leftMoveLabel))
            _leftMoveLabel.CustomMinimumSize = new Vector2(halfInnerW, 0f);
        if (GodotObject.IsInstanceValid(_rightMoveLabel))
            _rightMoveLabel.CustomMinimumSize = new Vector2(halfInnerW, 0f);

        // Compute tight auto-size height for the paragraph ScrollContainer (scroll only if it exceeds safe max!)
        if (GodotObject.IsInstanceValid(_whyScroll) && GodotObject.IsInstanceValid(_whyLabel))
        {
            float chromeBudget = _isNodMode
                ? Sts2Theme.ScaledPx(140f, scale)
                : Sts2Theme.ScaledPx(300f, scale);
            float maxScrollH = Math.Max(Sts2Theme.ScaledPx(96f, scale), maxCardH - chromeBudget);
            int fontPx = Sts2Theme.ScaledFont(17, scale);
            float charsPerLine = Math.Max(24f, (innerW - 14f) / Math.Max(6.5f, fontPx * 0.52f));
            string txt = _whyLabel.Text ?? "";
            int estLines = Math.Max(2, (int)MathF.Ceiling(txt.Length / charsPerLine) + 1);
            float estWhyH = estLines * (fontPx * 1.38f) + 6f;
            float measuredWhyH = _whyLabel.GetCombinedMinimumSize().Y;
            float desiredWhyH = measuredWhyH > 12f ? Math.Max(measuredWhyH + 4f, estWhyH) : estWhyH;
            _whyScroll.CustomMinimumSize = new Vector2(innerW, Math.Min(desiredWhyH, maxScrollH));
        }

        _card.CustomMinimumSize = new Vector2(targetW, 0f);
        _card.Size = new Vector2(targetW, 0f);
        _card.ResetSize();

        Vector2 sz = _card.Size;
        if (sz.X < 100f) sz = new Vector2(targetW, Sts2Theme.ScaledPx(260f, scale));
        if (sz.Y > maxCardH)
        {
            sz = new Vector2(sz.X, maxCardH);
            _card.Size = sz;
        }

        float maxBottomY = Math.Max(safeTop + sz.Y, handTop - 16f);
        float desiredY = Math.Clamp(safeTop + 12f, safeTop, Math.Max(safeTop, maxBottomY - sz.Y));

        float leftSafe = Math.Max(18f, Sts2Theme.GetLeftPortraitsRightX(vp) + 14f);
        float desiredX = (vp.X - sz.X) * 0.5f;

        // Avoid touching the top-right Squad Crest or Solo Live Tutor pill (or Whisper docked below it)
        float rightSafeX = vp.X - 16f;
        if (crest.HasValue && desiredY < crest.Value.End.Y + 8f)
        {
            rightSafeX = Math.Min(rightSafeX, crest.Value.Position.X - 14f);
        }
        if (TutorWhisperOverlay.Instance?.IsVisible == true)
        {
            Rect2? wr = null;
#if !WORKSHOP_BUILD
            wr = TutorWhisperOverlay.Instance.GetPanelRectForAudit();
#endif
            if (wr.HasValue && desiredY < wr.Value.End.Y + 8f)
            {
                rightSafeX = Math.Min(rightSafeX, wr.Value.Position.X - 14f);
            }
        }
        if (desiredX + sz.X > rightSafeX)
        {
            float shifted = rightSafeX - sz.X;
            desiredX = shifted >= leftSafe ? shifted : Math.Max(16f, shifted);
        }

        desiredX = Math.Clamp(desiredX, 16f, Math.Max(16f, vp.X - sz.X - 16f));
        if (!_isNodMode)
        {
            Sts2BackButtonLayout back = Sts2ModalShellLayout.ComputeBackButtonLayout(vp.X, vp.Y);
            var cardRect = new UiRectBounds(desiredX, desiredY, sz.X, sz.Y);
            if (cardRect.OverlapArea(back.HitRect) > 0.1f)
            {
                float clearX = back.HitRect.Right + Sts2ModalShellLayout.MinBackButtonGapPx;
                float maxX = Math.Max(16f, vp.X - sz.X - 16f);
                if (clearX <= maxX) desiredX = clearX;
            }
        }
        _card.Position = new Vector2(desiredX, desiredY);
    }

    private void ApplyScaleStyling(Vector2 vp)
    {
        Sts2Theme.EnsureFontsLoaded();
        if (Sts2Theme.BodyFont != null) _fontsAppliedOnce = true;

        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        _appliedScale = s;

        int padH = Math.Max(26, Sts2Theme.ScaledInt(26, s, minPx: 26));
        int padTop = Math.Max(22, Sts2Theme.ScaledInt(22, s, minPx: 22));
        int padBottom = Math.Max(26, Sts2Theme.ScaledInt(26, s, minPx: 26));
        _card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeFrayedModalBox(
            tint: SolidModalFrayedTint, padH: padH, padTop: padTop, padBottom: padBottom));

        int innerPadH = Sts2Theme.ScaledInt(14, s, minPx: 10);
        int innerPadV = Sts2Theme.ScaledInt(12, s, minPx: 9);
        _innerSurface.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            bg: SolidInnerPanelBg,
            border: SolidInnerPanelBorder,
            borderW: 1,
            radius: 7,
            padH: innerPadH,
            padV: innerPadV,
            shadowSize: 0));

        int sep = Sts2Theme.ScaledInt(10, s, minPx: 6);
        _vbox.AddThemeConstantOverride("separation", sep);
        _headRow.AddThemeConstantOverride("separation", sep);
        _cmpRow.AddThemeConstantOverride("separation", sep);
        _btnRow.AddThemeConstantOverride("separation", sep);
        _footRow.AddThemeConstantOverride("separation", sep);

        int pillPadH = Sts2Theme.ScaledInt(11, s, minPx: 8);
        int pillPadV = Sts2Theme.ScaledInt(4, s, minPx: 3);
        int movePadH = Sts2Theme.ScaledInt(12, s, minPx: 9);
        int movePadV = Sts2Theme.ScaledInt(9, s, minPx: 6);
        _crimsonPillBox = Sts2Theme.MakeTinyOctagonBox(new Color(0.294f, 0.125f, 0.118f, 0.98f), padH: pillPadH, padV: pillPadV);
        _goldPillBox = Sts2Theme.MakeTinyOctagonBox(new Color(0.243f, 0.196f, 0.106f, 0.98f), padH: pillPadH, padV: pillPadV);
        _tealPillBox = Sts2Theme.MakeTinyOctagonBox(new Color(0.114f, 0.251f, 0.290f, 0.98f), padH: pillPadH, padV: pillPadV);
        _crimsonMoveBox = BuildSolidMoveCardStyle(
            bg: new Color(0.247f, 0.106f, 0.106f, 0.99f),
            border: new Color(0.760f, 0.340f, 0.290f, 0.92f),
            padH: movePadH, padV: movePadV);
        _goldMoveBox = BuildSolidMoveCardStyle(
            bg: new Color(0.184f, 0.153f, 0.082f, 0.99f),
            border: new Color(0.910f, 0.765f, 0.345f, 0.95f),
            padH: movePadH, padV: movePadV);
        _slateMoveBox = BuildSolidMoveCardStyle(
            bg: new Color(0.098f, 0.176f, 0.212f, 0.99f),
            border: new Color(0.380f, 0.620f, 0.680f, 0.92f),
            padH: movePadH, padV: movePadV);

        Color sevColor = _isNodMode
            ? Sts2Theme.GoldText
            : (_isHintMode ? (_isCloseCallHint ? Sts2Theme.ParchmentText : Sts2Theme.GoldText) : Sts2Theme.RoastHeader);
        StyleBox sevBox = _isNodMode
            ? _goldPillBox
            : (_isHintMode ? (_isCloseCallHint ? _tealPillBox : _goldPillBox) : _crimsonPillBox);
        _severityPill.AddThemeStyleboxOverride("panel", sevBox);

        _leftBox.AddThemeStyleboxOverride("panel", _isHintMode ? _goldMoveBox : _crimsonMoveBox);
        _rightBox.AddThemeStyleboxOverride("panel", _isHintMode ? _slateMoveBox : _goldMoveBox);

        Sts2Theme.StyleLabel(_headerLabel, fontSize: Sts2Theme.ScaledFont(22, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        Sts2Theme.StyleLabel(_severityLabel, fontSize: Sts2Theme.ScaledFont(16, s), color: sevColor, bold: true, outlineSize: 1);

        Sts2Theme.StyleLabel(_leftTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: _isHintMode ? Sts2Theme.GoldText : CoralMuted, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_leftMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: _isHintMode ? Sts2Theme.GoldText : Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_rightTagLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: _isHintMode ? SlateTealTag : Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_rightMoveLabel, fontSize: Sts2Theme.ScaledFont(18, s), color: _isHintMode ? Sts2Theme.ParchmentText : Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_whyLabel, fontSize: Sts2Theme.ScaledFont(17, s), color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_metaLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);

        float btnH = Sts2Theme.ScaledPx(46f, s);
        _primaryBtn.ClipText = false;
        _secondaryBtn.ClipText = false;
        _primaryBtn.CustomMinimumSize = new Vector2(0f, btnH);
        _secondaryBtn.CustomMinimumSize = new Vector2(0f, btnH);
        Sts2Theme.StyleRibbonButton(_primaryBtn, confirm: true, fontSize: Sts2Theme.ScaledFont(17, s), textColor: Sts2Theme.ParchmentText, allowFocus: true, padH: Sts2Theme.ScaledInt(16, s, 10), padV: Sts2Theme.ScaledInt(8, s, 5));
        Sts2Theme.StyleRibbonButton(_secondaryBtn, confirm: false, fontSize: Sts2Theme.ScaledFont(17, s), textColor: Sts2Theme.ParchmentText, allowFocus: true, padH: Sts2Theme.ScaledInt(16, s, 10), padV: Sts2Theme.ScaledInt(8, s, 5));
        Sts2Theme.StyleLabel(_hotkeyHintLabel, fontSize: Sts2Theme.ScaledFont(14, s, allowSubtleSmall: true), color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        StyleSkipLink(_skipTurnBtn, s);
    }

#if !WORKSHOP_BUILD
    internal bool FreezeExplanationUpdatesForAudit { get; set; }

    internal bool ClickSwitchToGmForQa()
    {
        if (!IsVisible) return false;
        InvokePrimary();
        return true;
    }

    public bool ClickTakeBackForQa()
    {
        if (!IsGolfMulliganMode) return false;
        InvokePrimary();
        return true;
    }

    internal bool ClickPlayAnywayForQa()
    {
        if (!IsVisible) return false;
        InvokeSecondary();
        return true;
    }

    internal bool ClickSkipTurnForQa()
    {
        if (!IsVisible || !GodotObject.IsInstanceValid(_skipTurnBtn) || !_skipTurnBtn.Visible) return false;
        InvokeSkipTurn();
        return true;
    }

    internal bool ClickCancelForQa()
    {
        if (!IsVisible) return false;
        InvokeCancel();
        return true;
    }

    internal string GetBodyTextForQa() =>
        GodotObject.IsInstanceValid(_whyLabel) ? (_whyLabel.Text ?? "") : "";

    internal string GetHeaderTextForQa() =>
        GodotObject.IsInstanceValid(_headerLabel) ? (_headerLabel.Text ?? "") : "";

    internal Control? GetCardControlForAudit() =>
        GodotObject.IsInstanceValid(_card) ? _card : null;

    internal int GetWhyFontSizeForAudit() =>
        GodotObject.IsInstanceValid(_whyLabel) ? _whyLabel.GetThemeFontSize("font_size") : 0;

    internal Rect2? GetCardRectForAudit() =>
        IsVisible ? Sts2Theme.GetScreenRect(_card) : null;

    internal bool IsGolfMulliganModalOpenForDevApi => IsGolfMulliganMode;

    internal Rect2? GetModalRectForDevApi() =>
        IsVisible && GodotObject.IsInstanceValid(_card) && _card.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_card)
            : null;
#endif
}
