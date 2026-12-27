using System;
using System.Collections.Generic;
using Godot;
using BotTheSpire.Driver;
using BotTheSpire.Telemetry;

namespace BotTheSpire.Ui;

/// <summary>
/// Crisp, native <see cref="Sts2Theme"/> obsidian-and-brass 5-tab Options Menu (plain Godot 4 nodes,
/// zero Control subclassing, <c>FocusMode = None</c> on all buttons, <c>CanvasLayer Layer = 115</c>).
/// Works cleanly on Main Menu, Character Select, and mid-run (1280×800 Steam Deck through 4K desktop).
/// Delegates all tab content &amp; persistence to <see cref="ModOptionsContentPanel"/> so <c>F5</c>
/// and the native <c>Settings → BotTheSpire</c> tab stay 100% single-source-of-truth.
/// </summary>
public sealed class ModOptionsOverlay
{
    public const string DefaultFooterStatusText = "Auto-saved · Esc";

    public static ModOptionsOverlay? Instance { get; private set; }

    private readonly Config _cfg;
    private readonly Sts2ModalShell _shell;
    private readonly Control _layer;

    // Canonical STS2 dark scrim + bottom-left red/black Back button + centered modal (owned by _shell)
    private readonly PanelContainer _modal;
    private readonly VBoxContainer _modalVbox;
    private readonly Label _titleLbl;
    private readonly Label _versionBadgeLbl;
    private readonly Button _closeBtn;
    private readonly ColorRect _topRule;
    private readonly ScrollContainer _scroll;
    private readonly ColorRect _bottomRule;
    private readonly Label _footerStatusLbl;
    private readonly Button _bugReportBtn;
    private readonly Button _doneBtn;

    private readonly ModOptionsContentPanel _content;

    private Key _toggleKey = Key.F5;
    private bool _toggleKeyWasDown;
    private float _uiScale = 1.0f;
    private Vector2 _lastViewportSize;
    private bool _fontsAppliedOnce;

    public bool IsVisible => GodotObject.IsInstanceValid(_modal) && _modal.Visible;

    public ModOptionsOverlay(Node root, Config cfg, string configPath, AiSeatCoordinator coord)
    {
        Instance = this;
        _cfg = cfg;
        if (Enum.TryParse<Key>(cfg.ToggleKey, true, out Key k)) _toggleKey = k;

        Sts2Theme.EnsureFontsLoaded();

        _shell = new Sts2ModalShell(root, new Sts2ModalShellOptions
        {
            LayerName = "BotTheSpireModOptions",
            Layer = Sts2ModalShellLayout.LayerModOptionsModal,
            ScrimName = "BotTheSpireModOptionsScrim",
            BackButtonName = "BotTheSpireModOptionsBackButton",
            BackButtonTooltip = "Close Options (Esc / F5)",
            ScrimClickDismisses = true,
            OnDismiss = Close,
        });
        _layer = _shell.Layer;
        _modal = _shell.Modal;
        _closeBtn = _shell.DismissButton;

        _modalVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _modalVbox.AddThemeConstantOverride("separation", 8);
        _modal.AddChild(_modalVbox);

        // Header Row: Title + Version Badge
        HBoxContainer headRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        headRow.AddThemeConstantOverride("separation", 8);
        _modalVbox.AddChild(headRow);

        _titleLbl = new Label
        {
            Text = "⚙ BOT THE SPIRE — OPTIONS",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        headRow.AddChild(_titleLbl);

        _versionBadgeLbl = new Label
        {
            Text = Entry.ModVersionDisplay,
            TooltipText = $"BotTheSpire {Entry.ModVersionFullBadge}",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        headRow.AddChild(_versionBadgeLbl);

        _content = new ModOptionsContentPanel(
            cfg,
            configPath,
            coord,
            setStatus: SetFooterStatus,
            onOpenSquad: OpenSquadFromOptions,
            onLayoutChanged: () =>
            {
                if (!IsVisible) return;
                Vector2 vp = GetViewportSize();
                CenterModal(vp);
                Callable.From(() => CenterModal(GetViewportSize())).CallDeferred();
            },
            onChromeScaleChanged: () =>
            {
                if (GodotObject.IsInstanceValid(_modal))
                {
                    ApplyChromeScale(GetViewportSize());
                }
            },
            onSelfMutated: () => NativeSettingsTabMount.RefreshIfVisible(),
            getViewportSize: GetViewportSize);

        // Pinned 5-Tab Bar (above ScrollContainer)
        _modalVbox.AddChild(_content.TabBar);

        _topRule = new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0, 1),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _modalVbox.AddChild(_topRule);

        // Scroll-safe tab body (zero scrolling needed on 1080p+, graceful scroll on compact/115% scale)
        _scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        _modalVbox.AddChild(_scroll);
        _scroll.AddChild(_content.ContentBox);

        _bottomRule = new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0, 1),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _modalVbox.AddChild(_bottomRule);

        // Footer Row: Feedback + Bug Report + Done
        HBoxContainer footerRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        footerRow.AddThemeConstantOverride("separation", 8);
        _modalVbox.AddChild(footerRow);

        _footerStatusLbl = new Label
        {
            Text = DefaultFooterStatusText,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        footerRow.AddChild(_footerStatusLbl);

        _bugReportBtn = new Button
        {
            Text = "🐞 Report Bug (BotTheSpire)",
            TooltipText = "Open the BotTheSpire (community mod) bug-report popup to add a note and upload or save a redacted zip.",
            FocusMode = Control.FocusModeEnum.None,
        };
        _bugReportBtn.Pressed += _content.ExportBugReport;
        footerRow.AddChild(_bugReportBtn);

        _doneBtn = new Button
        {
            Text = "Done",
            TooltipText = "Close Options (Esc / F5)",
            FocusMode = Control.FocusModeEnum.None,
        };
        _doneBtn.Pressed += Close;
        footerRow.AddChild(_doneBtn);

        ApplyChromeScale(GetViewportSize());
        Sts2Theme.MarkSubtleHint(_versionBadgeLbl);
        Sts2Theme.MarkSubtleHint(_footerStatusLbl);
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private void OpenSquadFromOptions()
    {
        if (MegaCrit.Sts2.Core.Runs.RunManager.Instance?.IsInProgress != true) return;
        Close();
        Entry.Overlay?.OpenSquadTab();
    }

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        Vector2 vp = GetViewportSize();
        ApplyChromeScale(vp);
        if (IsVisible)
        {
            _content.RebuildTabContent();
            CenterModal(vp);
        }
    }

    public void Shutdown()
    {
        Sts2Theme.UiScaleChanged -= OnUiScaleChanged;
        Close();
    }

    public void OpenToTab(int tabIndex)
    {
        _content.SetActiveTabWithoutRebuild(tabIndex);
        Open();
    }

    public void Open()
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        Sts2Theme.EnsureFontsLoaded();
        Entry.Comms?.CloseAll();
        Entry.BotHub?.Close();
        NativeLobbyBotPanel.Instance?.ClosePopoversExternal();

        _content.ResetTransientState();
        Vector2 vp = GetViewportSize();
        ApplyChromeScale(vp);
        _content.RebuildTabContent();
        _shell.ResetEscapeEdge();
        _shell.Show(vp);
        CenterModal(vp);
        Callable.From(() => CenterModal(GetViewportSize())).CallDeferred();
    }

    public void Close()
    {
        _content.ResetTransientState();
        _shell.Hide();
    }

    public void Toggle()
    {
        if (IsVisible) Close();
        else Open();
    }

    /// <summary>
    /// Rebuilds the active tab in both <c>F5</c> Options and <c>Settings → BotTheSpire</c>
    /// so toggles changed elsewhere (e.g. Squad Crest footer, Tutor Surfaces, DevApi) stay in sync.
    /// </summary>
    public void RefreshIfVisible()
    {
        if (!_content.SuppressSelfRefresh && IsVisible)
        {
            _content.RebuildTabContent();
        }
        NativeSettingsTabMount.RefreshIfVisible();
    }

    public void Tick()
    {
        // Hotkey toggle (default F5) — works on Main Menu, Character Select, and mid-run!
        bool toggleDown = Input.IsPhysicalKeyPressed(_toggleKey);
        bool toggleEdge = toggleDown && !_toggleKeyWasDown;
        _toggleKeyWasDown = toggleDown;

        if (toggleEdge && !(Entry.Comms?.IsChatActive ?? false) && !IsTextInputFocused())
        {
            if (Entry.TutorSurfacesModal?.IsVisible == true) Entry.TutorSurfacesModal.Close();
            Toggle();
            return;
        }

        bool escEdge = _shell.PollEscapeEdge();

        bool childVisible = Entry.TutorSurfacesModal?.IsVisible == true || Entry.BugReportModal?.IsVisible == true;
        bool childConsumed = Entry.TutorSurfacesModal?.EscConsumedThisFrame == true || Entry.BugReportModal?.EscConsumedThisFrame == true;
        if (childVisible || childConsumed)
        {
            return;
        }

        if (!IsVisible) return;

        _shell.TickAnimation();

        if (Sts2ModalShellLayout.ShouldHandleEscape(childVisible, childConsumed, IsVisible, escEdge))
        {
            Close();
            return;
        }

        Vector2 vp = GetViewportSize();
        float desiredScale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        if (!_fontsAppliedOnce && Sts2Theme.BodyFont != null)
        {
            _fontsAppliedOnce = true;
            ApplyChromeScale(vp);
            _content.RebuildTabContent();
            CenterModal(vp);
        }
        else if (vp != _lastViewportSize || Math.Abs(desiredScale - _uiScale) > 0.01f)
        {
            ApplyChromeScale(vp);
            _content.RebuildTabContent();
            CenterModal(vp);
        }

        _content.TickPeriodic();
    }

    private void ApplyChromeScale(Vector2 vp)
    {
        _lastViewportSize = vp;
        _uiScale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        float s = _uiScale;

        int padH = Math.Max(26, Sts2Theme.ScaledInt(28, s, 26));
        int padTop = Math.Max(22, Sts2Theme.ScaledInt(24, s, 22));
        int padBottom = Math.Max(26, Sts2Theme.ScaledInt(28, s, 26));
        _modal.AddThemeStyleboxOverride("panel", Sts2Theme.MakeFrayedModalBox(
            padH: padH,
            padTop: padTop,
            padBottom: padBottom));

        _modalVbox.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(8, s, 6));

        Sts2Theme.StyleLabel(_titleLbl, Sts2Theme.ScaledFont(18, s), Sts2Theme.GoldText, bold: true, outlineSize: 2);
        Sts2Theme.StyleLabel(_versionBadgeLbl, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        _versionBadgeLbl.Text = Entry.ModVersionDisplay;
        _versionBadgeLbl.TooltipText = $"BotTheSpire {Entry.ModVersionFullBadge}";
        Sts2Theme.StyleLabel(_footerStatusLbl, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);

        int footH = Sts2Theme.ScaledInt(34, s, 28);
        _bugReportBtn.CustomMinimumSize = new Vector2(Sts2Theme.ScaledInt(124, s, 108), footH);
        Sts2Theme.StyleButton(_bugReportBtn, fontSize: Sts2Theme.ScaledFont(13, s), accentBorder: Sts2Theme.ArcaneTeal, textColor: Sts2Theme.GoldText, primary: false, allowFocus: false, padH: 10, padV: 4, radius: 7);

        _doneBtn.CustomMinimumSize = new Vector2(Sts2Theme.ScaledInt(104, s, 88), footH);
        Sts2Theme.StyleRibbonButton(_doneBtn, confirm: true, fontSize: Sts2Theme.ScaledFont(13, s), textColor: Sts2Theme.ParchmentText, allowFocus: false, padH: 14, padV: 4);

        _content.SetUiScale(s);
    }

    private void SetFooterStatus(string text)
    {
        if (GodotObject.IsInstanceValid(_footerStatusLbl))
        {
            _footerStatusLbl.Text = text;
        }
    }

    private void CenterModal(Vector2 vp)
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        float s = _uiScale;

        int padH = Math.Max(26, (int)Math.Round(28f * s));
        float modalW = Math.Clamp((float)Math.Round(740f * s), 540f, Math.Max(540f, vp.X - 32f));
        float maxModalH = Math.Max(380f, vp.Y - 40f);
        float chromeAllowance = Math.Max(176f, (float)Math.Round(196f * s));
        float scrollMaxH = Math.Max(200f, maxModalH - chromeAllowance);

        // Target natural height of active tab content so 1080p+ has zero scrollbar and Steam Deck fits cleanly
        float preferredScrollH = Math.Min(scrollMaxH, Math.Max(260f, (float)Math.Round(390f * s)));
        float scrollW = Math.Max(420f, modalW - (padH * 2) - 4f);
        _scroll.CustomMinimumSize = new Vector2(scrollW, preferredScrollH);
        _modal.CustomMinimumSize = new Vector2(modalW, 0f);
        _modal.ResetSize();

        Vector2 sz = _modal.Size;
        if (sz.X < 200f) sz.X = modalW;
        if (sz.Y < 200f) sz.Y = Math.Min(maxModalH, preferredScrollH + chromeAllowance);

        // If modal exceeds viewport height, tighten scroll height cleanly
        if (sz.Y > maxModalH)
        {
            float tightened = Math.Max(180f, preferredScrollH - (sz.Y - maxModalH) - 4f);
            _scroll.CustomMinimumSize = new Vector2(scrollW, tightened);
            _modal.ResetSize();
            sz = _modal.Size;
        }

        _shell.PositionModal(vp, sz.X, sz.Y, verticalBias: 0.48f);
    }

#if !WORKSHOP_BUILD
    internal Control? GetModalControlForAudit() =>
        GodotObject.IsInstanceValid(_modal) ? _modal : null;

    internal int GetTitleFontSizeForAudit() =>
        GodotObject.IsInstanceValid(_titleLbl) ? _titleLbl.GetThemeFontSize("font_size") : 0;

    internal Rect2? GetModalRectForAudit() =>
        IsVisible ? Sts2Theme.GetScreenRect(_modal) : null;

    internal Rect2? GetContentRectForAudit() =>
        IsVisible && GodotObject.IsInstanceValid(_modalVbox)
            ? Sts2Theme.GetScreenRect(_modalVbox)
            : null;

    internal int ActiveTabIndexForAudit => _content.ActiveTabIndex;

    internal bool SelectTabForAudit(int tabIndex) => _content.SelectTabIndex(tabIndex);

    internal IEnumerable<(string Id, string Kind, Control? Ctrl, bool Visible, bool Enabled, string Text)> EnumerateControlsForDevApi()
    {
        bool vis = IsVisible;
        yield return ("options.window", "modal", _modal, vis, vis, _titleLbl.Text ?? "");
        yield return ("options.close", "button", _closeBtn, vis && GodotObject.IsInstanceValid(_closeBtn) && _closeBtn.IsVisibleInTree(), true, string.IsNullOrEmpty(_closeBtn.Text) ? "← Back" : _closeBtn.Text);
        yield return ("options.bug_report", "button", _bugReportBtn, vis && GodotObject.IsInstanceValid(_bugReportBtn) && _bugReportBtn.IsVisibleInTree(), true, _bugReportBtn.Text ?? "");
        yield return ("options.done", "button", _doneBtn, vis && GodotObject.IsInstanceValid(_doneBtn) && _doneBtn.IsVisibleInTree(), true, _doneBtn.Text ?? "");
        string[] tabIds = { "options.tab.gameplay", "options.tab.dialog", "options.tab.maphud", "options.tab.brainperf", "options.tab.hotkeys" };
        for (int i = 0; i < tabIds.Length && i < _content.TabButtons.Length; i++)
        {
            Button b = _content.TabButtons[i];
            yield return (tabIds[i], "tab", b, vis && GodotObject.IsInstanceValid(b) && b.IsVisibleInTree(), true, b.Text ?? "");
        }
    }
#endif

    private Vector2 GetViewportSize()
    {
        return _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
    }

    private bool IsTextInputFocused()
    {
        try
        {
            Control? focused = _layer.GetViewport()?.GuiGetFocusOwner();
            return focused is LineEdit || focused is TextEdit;
        }
        catch
        {
            return false;
        }
    }
}
