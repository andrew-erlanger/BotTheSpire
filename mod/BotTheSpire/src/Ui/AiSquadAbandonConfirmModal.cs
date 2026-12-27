using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace BotTheSpire.Ui;

/// <summary>
/// Clean native-styled confirmation modal shown when pressing Main Menu <c>Abandon Run</c> while an
/// AI Squad save (<c>saved_ai_run.json</c>) occupies the unified Singleplayer slot (#128).
/// Built on the shared <see cref="Sts2ModalShell"/> (zero ad-hoc scrims, native bottom-left Back
/// button, Escape-to-cancel, 100% Steam Workshop safe across v0.111.1 / v0.114.0 / v0.115.0).
/// </summary>
public sealed class AiSquadAbandonConfirmModal
{
    public static AiSquadAbandonConfirmModal? Instance { get; private set; }

    private readonly Sts2ModalShell _shell;
    private readonly PanelContainer _modal;
    private readonly Label _titleLbl;
    private readonly Label _bodyLbl;
    private readonly Button _confirmBtn;
    private readonly Button _cancelBtn;

    private NMainMenu? _targetMenu;
    private Action? _onConfirmed;
    private Vector2 _lastViewportSize;
    private float _uiScale = 1f;

    public bool IsVisible => _shell.IsVisible;
    public bool EscConsumedThisFrame { get; private set; }

    public AiSquadAbandonConfirmModal(Node root)
    {
        Instance = this;

        _shell = new Sts2ModalShell(root, new Sts2ModalShellOptions
        {
            LayerName = "BotTheSpireAiAbandonConfirmModal",
            Layer = Sts2ModalShellLayout.LayerAiAbandonConfirmModal,
            ScrimName = "BotTheSpireAiAbandonConfirmScrim",
            BackButtonName = "BotTheSpireAiAbandonConfirmBackButton",
            BackButtonTooltip = "Cancel (Esc)",
            ScrimBlocksInput = true,
            ScrimClickDismisses = true,
            ShowBackButton = true,
            AnimateOpen = true,
            OnDismiss = Close,
        });
        _modal = _shell.Modal;
        _modal.Name = "BotTheSpireAiAbandonConfirmCard";

        VBoxContainer vbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 12);
        _modal.AddChild(vbox);

        _titleLbl = new Label
        {
            Text = MainMenuSingleplayerSlotHelper.AbandonModalTitleText,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        vbox.AddChild(_titleLbl);

        vbox.AddChild(new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });

        _bodyLbl = new Label
        {
            Text = "",
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        vbox.AddChild(_bodyLbl);

        HBoxContainer btnRow = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        btnRow.AddThemeConstantOverride("separation", 12);
        vbox.AddChild(btnRow);

        _confirmBtn = new Button
        {
            Name = "ConfirmAbandonAiRunButton",
            Text = "Abandon Run",
            TooltipText = "End your saved AI Squad run",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _confirmBtn.Pressed += OnConfirmPressed;
        btnRow.AddChild(_confirmBtn);

        _cancelBtn = new Button
        {
            Name = "CancelAbandonAiRunButton",
            Text = "Cancel",
            TooltipText = "Keep your saved AI Squad run (Esc)",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _cancelBtn.Pressed += Close;
        btnRow.AddChild(_cancelBtn);

        ApplyScaleAndStyle(1f, new Vector2(1920f, 1080f));
    }

    public void Open(NMainMenu mainMenu, MainMenuSingleplayerSlotState state, Action onConfirmed)
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        _targetMenu = mainMenu;
        _onConfirmed = onConfirmed;

        _titleLbl.Text = string.IsNullOrWhiteSpace(state.AbandonModalTitle)
            ? MainMenuSingleplayerSlotHelper.AbandonModalTitleText
            : state.AbandonModalTitle;
        _bodyLbl.Text = string.IsNullOrWhiteSpace(state.AbandonModalBody)
            ? MainMenuSingleplayerSlotHelper.FormatAbandonModalBody(0, 0, 0)
            : state.AbandonModalBody;

        Vector2 vp = _shell.GetViewportSize();
        _lastViewportSize = vp;
        _uiScale = Sts2Theme.GetEffectiveUiScale(vp, Entry.Config);
        ApplyScaleAndStyle(_uiScale, vp);

        _shell.ResetEscapeEdge();
        _shell.Show(vp);
        CenterModal(vp);
    }

    public void Close()
    {
        _targetMenu = null;
        _onConfirmed = null;
        _shell.Hide();
    }

    public void Tick()
    {
        EscConsumedThisFrame = false;
        if (!_shell.IsVisible)
        {
            return;
        }

        if (_shell.PollEscapeEdge())
        {
            EscConsumedThisFrame = true;
            Close();
            return;
        }

        // Automatically dismiss if the Main Menu went away (e.g. run started externally)
        if (_targetMenu != null && (!GodotObject.IsInstanceValid(_targetMenu) || !_targetMenu.IsVisibleInTree()))
        {
            Close();
            return;
        }

        Vector2 vp = _shell.GetViewportSize();
        float s = Sts2Theme.GetEffectiveUiScale(vp, Entry.Config);
        bool sizeChanged = Math.Abs(vp.X - _lastViewportSize.X) > 1f || Math.Abs(vp.Y - _lastViewportSize.Y) > 1f;
        bool scaleChanged = Math.Abs(s - _uiScale) > 0.01f;
        if (sizeChanged || scaleChanged)
        {
            _lastViewportSize = vp;
            _uiScale = s;
            ApplyScaleAndStyle(s, vp);
            CenterModal(vp);
        }

        _shell.TickAnimation(vp);
    }

    private void OnConfirmPressed()
    {
        Action? callback = _onConfirmed;
        Close();
        callback?.Invoke();
    }

    private void ApplyScaleAndStyle(float s, Vector2 vp)
    {
        int padH = Math.Clamp((int)MathF.Round(24f * s), 16, 34);
        int padV = Math.Clamp((int)MathF.Round(20f * s), 14, 28);
        _modal.AddThemeStyleboxOverride("panel", Sts2Theme.MakeFrayedModalBox(padH: padH, padV: padV));

        float maxW = Math.Max(320f, vp.X - 64f);
        float targetW = Math.Clamp(MathF.Round(460f * s), Math.Min(360f, maxW), Math.Min(560f, maxW));
        _modal.CustomMinimumSize = new Vector2(targetW, 0f);
        _bodyLbl.CustomMinimumSize = new Vector2(Math.Max(260f, targetW - padH * 2f), 0f);

        Sts2Theme.StyleLabel(_titleLbl, Sts2Theme.ScaledFont(19, s), Sts2Theme.GoldText, bold: true, outlineSize: 2);
        Sts2Theme.StyleLabel(_bodyLbl, Sts2Theme.ScaledFont(14, s), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);

        int btnH = Math.Max(36, (int)MathF.Round(40f * s));
        _confirmBtn.CustomMinimumSize = new Vector2(0f, btnH);
        _cancelBtn.CustomMinimumSize = new Vector2(0f, btnH);
        Sts2Theme.StyleButton(
            _confirmBtn,
            fontSize: Sts2Theme.ScaledFont(14, s),
            accentBorder: Sts2Theme.DangerRed,
            textColor: Sts2Theme.ParchmentText,
            primary: true,
            allowFocus: false,
            danger: true,
            padH: 14,
            padV: 6);
        Sts2Theme.StyleButton(
            _cancelBtn,
            fontSize: Sts2Theme.ScaledFont(14, s),
            accentBorder: Sts2Theme.BrassDim,
            textColor: Sts2Theme.ParchmentText,
            primary: false,
            allowFocus: false,
            padH: 14,
            padV: 6);
    }

    private void CenterModal(Vector2 vp)
    {
        Vector2 minSz = _modal.GetCombinedMinimumSize();
        float cw = Math.Max(_modal.CustomMinimumSize.X, minSz.X);
        float ch = Math.Max(180f, minSz.Y);
        _modal.Size = new Vector2(cw, ch);
        _shell.PositionModal(vp, cw, ch, verticalBias: 0.46f);
    }

#if !WORKSHOP_BUILD
    internal IEnumerable<(string Id, string Kind, Control? Ctrl, bool Visible, bool Enabled, string Text)> EnumerateControlsForDevApi()
    {
        if (!IsVisible) yield break;
        yield return ("menu.abandon_modal.window", "modal", _modal, true, true, _titleLbl.Text ?? "");
        yield return ("menu.abandon_modal.confirm", "button", _confirmBtn, _confirmBtn.IsVisibleInTree(), !_confirmBtn.Disabled, _confirmBtn.Text ?? "");
        yield return ("menu.abandon_modal.cancel", "button", _cancelBtn, _cancelBtn.IsVisibleInTree(), !_cancelBtn.Disabled, _cancelBtn.Text ?? "");
    }

    internal bool ClickConfirmForDevApi()
    {
        if (!IsVisible) return false;
        OnConfirmPressed();
        return true;
    }

    internal bool ClickCancelForDevApi()
    {
        if (!IsVisible) return false;
        Close();
        return true;
    }
#endif
}
