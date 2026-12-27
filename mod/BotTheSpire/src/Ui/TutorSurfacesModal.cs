using System;
using System.Collections.Generic;
using Godot;
using BotTheSpire.Tutor;

namespace BotTheSpire.Ui;

/// <summary>
/// Real Godot 4 dark-obsidian &amp; antique-brass octagonal modal allowing players to toggle each of the
/// 8 Live Tutor / Golf coaching surfaces individually or in one click (<c>✓ Turn All ON</c> /
/// <c>✕ Turn All OFF</c>).
/// Uses ONLY plain Godot 4 controls on <c>CanvasLayer Layer = 117</c> (above <see cref="ModOptionsOverlay"/>
/// at 115, below <see cref="DebugScreenshotOverlay"/> at 125), zero Control subclassing,
/// <c>FocusMode = None</c> on all buttons, and instant mid-screen refresh via
/// <see cref="TutorWhatIfController.OnSurfacePreferencesChanged"/>.
/// </summary>
public sealed class TutorSurfacesModal
{
    public static TutorSurfacesModal? Instance { get; private set; }

    private static readonly Color ObsidianFill = new Color(0.055f, 0.082f, 0.102f, 0.97f);
    private static readonly Color RowOnFill = new Color(0.118f, 0.155f, 0.165f, 0.97f);
    private static readonly Color RowOffFill = new Color(0.068f, 0.090f, 0.105f, 0.95f);
    private static readonly Color RowHoverOverlay = new Color(0.937f, 0.784f, 0.318f, 0.10f);
    private static readonly Color RowPressedOverlay = new Color(0.937f, 0.784f, 0.318f, 0.18f);
    private static readonly Color CheckOnFill = new Color(0.937f, 0.784f, 0.318f, 0.98f);
    private static readonly Color CheckOffFill = new Color(0.045f, 0.065f, 0.080f, 0.96f);
    private static readonly Color CheckGlyphDark = new Color(0.060f, 0.050f, 0.025f, 1.0f);
    private static readonly Color StateOnFill = new Color(0.118f, 0.295f, 0.333f, 0.96f);
    private static readonly Color StateOffFill = new Color(0.098f, 0.118f, 0.130f, 0.92f);

    private sealed class SurfaceRowUi
    {
        public TutorSurfaceInfo Info = null!;
        public PanelContainer Card = null!;
        public PanelContainer CheckBox = null!;
        public Label CheckGlyph = null!;
        public Label IconLabel = null!;
        public Label TitleLabel = null!;
        public Label SubtitleLabel = null!;
        public PanelContainer StateChip = null!;
        public Label StateLabel = null!;
        public Button HitBtn = null!;
    }

    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly Sts2ModalShell _shell;
    private readonly PanelContainer _modal;
    private readonly VBoxContainer _modalVbox;
    private readonly Label _titleLbl;
    private readonly Label _countBadgeLbl;
    private readonly Button _closeBtn;
    private readonly ColorRect _topRule;
    private readonly HBoxContainer _actionBar;
    private readonly Button _allOnBtn;
    private readonly Button _allOffBtn;
    private readonly ScrollContainer _scroll;
    private readonly VBoxContainer _listBox;
    private readonly SurfaceRowUi[] _rows;
    private readonly ColorRect _bottomRule;
    private readonly Label _footerLbl;
    private readonly Button _doneBtn;

    private float _uiScale = 1.0f;
    private Vector2 _lastViewportSize;

    public bool IsVisible => GodotObject.IsInstanceValid(_modal) && _modal.Visible;
    public bool EscConsumedThisFrame { get; private set; }

    public TutorSurfacesModal(Node root, Config cfg, string configPath)
    {
        Instance = this;
        _cfg = cfg;
        _configPath = configPath;

        Sts2Theme.EnsureFontsLoaded();

        _shell = new Sts2ModalShell(root, new Sts2ModalShellOptions
        {
            LayerName = "BotTheSpireTutorSurfacesModal",
            Layer = Sts2ModalShellLayout.LayerTutorSurfacesModal,
            ScrimName = "BotTheSpireTutorSurfacesScrim",
            BackButtonName = "BotTheSpireTutorSurfacesBackButton",
            BackButtonTooltip = "Close Tutor Surfaces (Esc)",
            ScrimClickDismisses = true,
            OnDismiss = Close,
        });
        _modal = _shell.Modal;
        _closeBtn = _shell.DismissButton;

        _modalVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _modal.AddChild(_modalVbox);

        // Header: title + active count badge
        HBoxContainer headRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        headRow.AddThemeConstantOverride("separation", 8);
        _modalVbox.AddChild(headRow);

        _titleLbl = new Label
        {
            Text = "🎛 TUTOR SURFACES",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        headRow.AddChild(_titleLbl);

        _countBadgeLbl = new Label
        {
            Text = "8/8",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        headRow.AddChild(_countBadgeLbl);

        _topRule = new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0, 1),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _modalVbox.AddChild(_topRule);

        // Top quick-action bar: [✓ Turn All ON] [✕ Turn All OFF]
        _actionBar = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _modalVbox.AddChild(_actionBar);

        _allOnBtn = new Button
        {
            Text = "✓ Turn All ON",
            TooltipText = "Enable Tutor highlights, hints & Golf grading on all 8 screens immediately",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
        };
        _allOnBtn.Pressed += () => ApplyAll(true);
        _actionBar.AddChild(_allOnBtn);

        _allOffBtn = new Button
        {
            Text = "✕ Turn All OFF",
            TooltipText = "Disable all 8 screens in one click — then check just the ones you want (e.g. Card Rewards)",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
        };
        _allOffBtn.Pressed += () => ApplyAll(false);
        _actionBar.AddChild(_allOffBtn);

        // Scroll-safe 8-row checklist (zero scrolling needed at 1280×800 / 1920×1080 / 2560×1440 at 1×)
        _scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        _modalVbox.AddChild(_scroll);

        _listBox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _scroll.AddChild(_listBox);

        _rows = new SurfaceRowUi[TutorSurfacePreferences.All.Count];
        for (int i = 0; i < TutorSurfacePreferences.All.Count; i++)
        {
            TutorSurfaceInfo info = TutorSurfacePreferences.All[i];
            SurfaceRowUi row = BuildRow(info);
            _rows[i] = row;
            _listBox.AddChild(row.Card);
        }

        _bottomRule = new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0, 1),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _modalVbox.AddChild(_bottomRule);

        // Footer: live active summary + Done button
        HBoxContainer footerRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        footerRow.AddThemeConstantOverride("separation", 8);
        _modalVbox.AddChild(footerRow);

        _footerLbl = new Label
        {
            Text = "All 8 surfaces active",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        footerRow.AddChild(_footerLbl);

        _doneBtn = new Button
        {
            Text = "Done",
            TooltipText = "Save & close (Esc)",
            FocusMode = Control.FocusModeEnum.None,
        };
        _doneBtn.Pressed += Close;
        footerRow.AddChild(_doneBtn);

        ApplyLayoutAndStyle(GetViewportSize());
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private SurfaceRowUi BuildRow(TutorSurfaceInfo info)
    {
        PanelContainer card = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };

        MarginContainer contentPad = new MarginContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        card.AddChild(contentPad);

        HBoxContainer hbox = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        contentPad.AddChild(hbox);

        PanelContainer checkBox = new PanelContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Label checkGlyph = new Label
        {
            Text = "✓",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        checkBox.AddChild(checkGlyph);
        hbox.AddChild(checkBox);

        Label iconLbl = new Label
        {
            Text = info.Icon,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        hbox.AddChild(iconLbl);

        VBoxContainer textCol = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        textCol.AddThemeConstantOverride("separation", 0);
        hbox.AddChild(textCol);

        Label titleLbl = new Label
        {
            Text = info.Title,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        textCol.AddChild(titleLbl);

        Label subLbl = new Label
        {
            Text = info.Subtitle,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.MarkSubtleHint(subLbl);
        textCol.AddChild(subLbl);

        PanelContainer stateChip = new PanelContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Label stateLbl = new Label
        {
            Text = "ON",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        stateChip.AddChild(stateLbl);
        hbox.AddChild(stateChip);

        // Full-row transparent click overlay with crisp gold hover/press tint
        Button hitBtn = new Button
        {
            Text = "",
            TooltipText = $"Toggle {info.Title} ({info.Subtitle})",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        StyleBoxFlat empty = new StyleBoxFlat
        {
            BgColor = new Color(0f, 0f, 0f, 0f),
            ContentMarginLeft = 0,
            ContentMarginRight = 0,
            ContentMarginTop = 0,
            ContentMarginBottom = 0,
        };
        StyleBoxFlat hover = new StyleBoxFlat
        {
            BgColor = RowHoverOverlay,
            CornerDetail = 1,
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
            ContentMarginLeft = 0,
            ContentMarginRight = 0,
            ContentMarginTop = 0,
            ContentMarginBottom = 0,
        };
        StyleBoxFlat press = new StyleBoxFlat
        {
            BgColor = RowPressedOverlay,
            CornerDetail = 1,
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
            ContentMarginLeft = 0,
            ContentMarginRight = 0,
            ContentMarginTop = 0,
            ContentMarginBottom = 0,
        };
        hitBtn.AddThemeStyleboxOverride("normal", empty);
        hitBtn.AddThemeStyleboxOverride("hover", hover);
        hitBtn.AddThemeStyleboxOverride("pressed", press);
        hitBtn.AddThemeStyleboxOverride("focus", empty);
        hitBtn.Pressed += () => ToggleSurface(info.Kind);
        card.AddChild(hitBtn);

        return new SurfaceRowUi
        {
            Info = info,
            Card = card,
            CheckBox = checkBox,
            CheckGlyph = checkGlyph,
            IconLabel = iconLbl,
            TitleLabel = titleLbl,
            SubtitleLabel = subLbl,
            StateChip = stateChip,
            StateLabel = stateLbl,
            HitBtn = hitBtn,
        };
    }

    public void Open()
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        Sts2Theme.EnsureFontsLoaded();
        Entry.Comms?.CloseAll();
        Vector2 vp = GetViewportSize();
        ApplyLayoutAndStyle(vp);
        _shell.ResetEscapeEdge();
        _shell.Show(vp);
        RefreshState();
        CenterModal(vp);
        Callable.From(() => CenterModal(GetViewportSize())).CallDeferred();
    }

    public void Close()
    {
        _shell.Hide();
    }

    public void Toggle()
    {
        if (IsVisible) Close();
        else Open();
    }

    public void Tick()
    {
        EscConsumedThisFrame = false;
        bool escEdge = _shell.PollEscapeEdge();

        if (!IsVisible) return;

        _shell.TickAnimation();

        if (escEdge)
        {
            EscConsumedThisFrame = true;
            Close();
            return;
        }

        Vector2 vp = GetViewportSize();
        if (vp.DistanceSquaredTo(_lastViewportSize) > 4f)
        {
            ApplyLayoutAndStyle(vp);
            CenterModal(vp);
        }
    }

    public void Shutdown()
    {
        Sts2Theme.UiScaleChanged -= OnUiScaleChanged;
        Close();
    }

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        Vector2 vp = GetViewportSize();
        ApplyLayoutAndStyle(vp);
        if (IsVisible)
        {
            CenterModal(vp);
        }
    }

    private void ApplyAll(bool enabled)
    {
        _cfg.SetAllTutorSurfaces(enabled);
        PersistAndNotify();
    }

    private void ToggleSurface(TutorSurfaceKind kind)
    {
        _cfg.ToggleTutorSurface(kind);
        PersistAndNotify();
    }

    private void PersistAndNotify()
    {
        _cfg.Save(_configPath);
        Entry.TutorController?.OnSurfacePreferencesChanged();
        if (Entry.TutorController == null)
        {
            Entry.Overlay?.RefreshTutorUiExternal();
            Entry.OptionsOverlay?.RefreshIfVisible();
        }
        RefreshState();
    }

    public void RefreshState()
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        int mask = _cfg.TutorEnabledSurfacesMask;
        int enabledCount = TutorSurfacePreferences.CountEnabled(mask);
        float s = _uiScale;
        TutorSurfacesModalLayout layout = TutorSurfacePreferences.ComputeModalLayout(_lastViewportSize.X, _lastViewportSize.Y, s);

        _countBadgeLbl.Text = TutorSurfacePreferences.FormatSummaryLabel(mask);
        Color badgeColor = enabledCount == TutorSurfacePreferences.SurfaceCount
            ? Sts2Theme.ArcaneTeal
            : (enabledCount == 0 ? Sts2Theme.RoastBorder : Sts2Theme.GoldText);
        Sts2Theme.StyleLabel(_countBadgeLbl, Math.Max(12, layout.ButtonFontPx), badgeColor, bold: true, outlineSize: 2);

        _footerLbl.Text = TutorSurfacePreferences.FormatFooterSummary(mask);
        Color footerColor = enabledCount == 0 ? Sts2Theme.MutedParchment : (enabledCount < 8 ? Sts2Theme.GoldText : Sts2Theme.ParchmentText);
        Sts2Theme.StyleLabel(_footerLbl, layout.SubtitleFontPx, footerColor, bold: enabledCount > 0 && enabledCount < 8, outlineSize: 1);

        StyleOctagonActionButton(
            _allOnBtn,
            enabledCount == TutorSurfacePreferences.SurfaceCount ? Sts2Theme.OctagonTone.Teal : Sts2Theme.OctagonTone.Gold,
            enabledCount == TutorSurfacePreferences.SurfaceCount ? Sts2Theme.ParchmentText : Sts2Theme.GoldText,
            layout.ButtonFontPx,
            s);
        StyleOctagonActionButton(
            _allOffBtn,
            enabledCount == 0 ? Sts2Theme.OctagonTone.Slate : Sts2Theme.OctagonTone.Crimson,
            enabledCount == 0 ? Sts2Theme.MutedParchment : Sts2Theme.ParchmentText,
            layout.ButtonFontPx,
            s);

        int chkSize = Math.Max(20, (int)MathF.Round(22f * s));
        int chkPad = Math.Max(1, (int)MathF.Round(2f * s));
        for (int i = 0; i < _rows.Length; i++)
        {
            SurfaceRowUi row = _rows[i];
            bool on = TutorSurfacePreferences.IsEnabled(mask, row.Info.Kind);

            StyleBoxFlat cardBox = Sts2Theme.MakeOctagonBox(
                on ? RowOnFill : RowOffFill,
                on ? Sts2Theme.BrassGold : new Color(Sts2Theme.BrassDim.R, Sts2Theme.BrassDim.G, Sts2Theme.BrassDim.B, 0.52f),
                padH: 4,
                padV: 3,
                uiScale: s,
                compact: true);
            cardBox.ContentMarginLeft = 2;
            cardBox.ContentMarginRight = 2;
            cardBox.ContentMarginTop = 2;
            cardBox.ContentMarginBottom = 2;
            row.Card.AddThemeStyleboxOverride("panel", cardBox);
            row.Card.SetMeta("bot_contrast_bg", on ? RowOnFill : RowOffFill);

            StyleBoxFlat chkBox = Sts2Theme.MakeOctagonBox(
                on ? CheckOnFill : CheckOffFill,
                on ? Sts2Theme.GoldText : Sts2Theme.BrassDim,
                padH: chkPad,
                padV: chkPad,
                uiScale: s,
                compact: true);
            chkBox.ContentMarginLeft = 0;
            chkBox.ContentMarginRight = 0;
            chkBox.ContentMarginTop = 0;
            chkBox.ContentMarginBottom = 0;
            row.CheckBox.CustomMinimumSize = new Vector2(chkSize, chkSize);
            row.CheckBox.AddThemeStyleboxOverride("panel", chkBox);
            row.CheckGlyph.Text = on ? "✓" : "";
            Sts2Theme.StyleLabel(row.CheckGlyph, Math.Max(12, layout.RowFontPx + 1), CheckGlyphDark, bold: true, outlineSize: 0);

            Sts2Theme.StyleLabel(row.IconLabel, Math.Max(14, layout.RowFontPx + 2), on ? Colors.White : new Color(1f, 1f, 1f, 0.55f), bold: false, outlineSize: 0);
            Sts2Theme.StyleLabel(row.TitleLabel, layout.RowFontPx, on ? Sts2Theme.ParchmentText : Sts2Theme.MutedParchment, bold: true, outlineSize: 1);
            Sts2Theme.StyleLabel(row.SubtitleLabel, layout.SubtitleFontPx, on ? new Color(0.81f, 0.80f, 0.74f, 0.96f) : new Color(0.62f, 0.63f, 0.61f, 0.88f), bold: false, outlineSize: 0);

            StyleBoxFlat chipBox = Sts2Theme.MakeOctagonBox(
                on ? StateOnFill : StateOffFill,
                on ? Sts2Theme.ArcaneTeal : new Color(0.35f, 0.40f, 0.42f, 0.55f),
                padH: 6,
                padV: 2,
                uiScale: s,
                compact: true);
            row.StateChip.CustomMinimumSize = new Vector2(Math.Max(42, (int)MathF.Round(44f * s)), 0);
            row.StateChip.AddThemeStyleboxOverride("panel", chipBox);
            row.StateLabel.Text = on ? "ON" : "OFF";
            Sts2Theme.StyleLabel(row.StateLabel, layout.SubtitleFontPx, on ? Sts2Theme.ParchmentText : Sts2Theme.MutedParchment, bold: true, outlineSize: 1);
        }
    }

    private void ApplyLayoutAndStyle(Vector2 vp)
    {
        _lastViewportSize = vp;
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        _uiScale = s;
        TutorSurfacesModalLayout layout = TutorSurfacePreferences.ComputeModalLayout(vp.X, vp.Y, s);

        StyleBoxFlat modalBox = Sts2Theme.MakeOctagonBox(
            ObsidianFill,
            Sts2Theme.BrassGold,
            padH: layout.PaddingPx,
            padV: layout.PaddingPx,
            uiScale: s,
            compact: false);
        modalBox.ShadowColor = new Color(0f, 0f, 0f, 0.62f);
        modalBox.ShadowSize = 14;
        modalBox.ShadowOffset = new Vector2(0f, 6f);
        _modal.AddThemeStyleboxOverride("panel", modalBox);
        _modal.CustomMinimumSize = new Vector2(layout.Width, 0f);

        _modalVbox.AddThemeConstantOverride("separation", Math.Max(6, (int)MathF.Round(8f * s)));
        _actionBar.AddThemeConstantOverride("separation", Math.Max(6, (int)MathF.Round(8f * s)));
        _listBox.AddThemeConstantOverride("separation", Math.Max(4, (int)MathF.Round(5f * s)));

        Sts2Theme.StyleLabel(_titleLbl, layout.HeaderFontPx, Sts2Theme.GoldText, bold: true, outlineSize: 2);

        StyleOctagonActionButton(_doneBtn, Sts2Theme.OctagonTone.Gold, Sts2Theme.GoldText, layout.ButtonFontPx, s);
        _doneBtn.CustomMinimumSize = new Vector2(Math.Max(78f, MathF.Round(88f * s)), Math.Max(30f, MathF.Round(32f * s)));

        int btnH = Math.Max(32, (int)MathF.Round(34f * s));
        _allOnBtn.CustomMinimumSize = new Vector2(0f, btnH);
        _allOffBtn.CustomMinimumSize = new Vector2(0f, btnH);

        _scroll.CustomMinimumSize = new Vector2(0f, layout.ListMaxHeight);

        int padH = Math.Max(8, (int)MathF.Round(10f * s));
        int padV = Math.Max(5, (int)MathF.Round(6f * s));
        int sep = Math.Max(7, (int)MathF.Round(9f * s));
        for (int i = 0; i < _rows.Length; i++)
        {
            SurfaceRowUi row = _rows[i];
            if (row.Card.GetChild(0) is MarginContainer pad)
            {
                pad.AddThemeConstantOverride("margin_left", padH);
                pad.AddThemeConstantOverride("margin_right", padH);
                pad.AddThemeConstantOverride("margin_top", padV);
                pad.AddThemeConstantOverride("margin_bottom", padV);
                if (pad.GetChild(0) is HBoxContainer hbox)
                {
                    hbox.AddThemeConstantOverride("separation", sep);
                }
            }
            row.IconLabel.CustomMinimumSize = new Vector2(Math.Max(22f, MathF.Round(24f * s)), 0f);
        }

        RefreshState();
    }

    private static void StyleOctagonActionButton(Button btn, Sts2Theme.OctagonTone tone, Color textColor, int fontPx, float s)
    {
        int padH = Math.Max(10, (int)MathF.Round(12f * s));
        int padV = Math.Max(4, (int)MathF.Round(5f * s));
        StyleBoxFlat normal = Sts2Theme.MakeOctagonButtonBox("normal", tone, padH, padV, s, compact: true);
        btn.SetMeta("bot_contrast_bg", normal.BgColor);
        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", Sts2Theme.MakeOctagonButtonBox("hover", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("pressed", Sts2Theme.MakeOctagonButtonBox("pressed", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("focus", Sts2Theme.MakeOctagonButtonBox("focus", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("disabled", Sts2Theme.MakeOctagonButtonBox("disabled", tone, padH, padV, s, compact: true));
        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", Math.Max(11, fontPx));
        btn.AddThemeColorOverride("font_color", textColor);
        btn.AddThemeColorOverride("font_hover_color", Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_focus_color", textColor);
        btn.AddThemeConstantOverride("outline_size", 2);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);
    }

    private void CenterModal(Vector2 vp)
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        TutorSurfacesModalLayout layout = TutorSurfacePreferences.ComputeModalLayout(vp.X, vp.Y, _uiScale);
        _modal.ResetSize();
        Vector2 sz = _modal.Size;
        if (sz.X < 200f) sz.X = layout.Width;
        if (sz.Y < 160f) sz.Y = layout.Height;

        float maxH = Math.Max(220f, vp.Y - 32f);
        if (sz.Y > maxH)
        {
            float shrunk = Math.Max(120f, _scroll.CustomMinimumSize.Y - (sz.Y - maxH) - 6f);
            _scroll.CustomMinimumSize = new Vector2(0f, shrunk);
            _modal.ResetSize();
            sz = _modal.Size;
        }

        _shell.PositionModal(vp, sz.X, sz.Y, verticalBias: 0.50f);
    }

    private Vector2 GetViewportSize() => _shell.GetViewportSize();

#if !WORKSHOP_BUILD
    internal void SetAllForDevApi(bool enabled) => ApplyAll(enabled);

    internal void ToggleSurfaceForDevApi(TutorSurfaceKind kind) => ToggleSurface(kind);

    internal IEnumerable<(string Id, string Kind, Control? Ctrl, bool Visible, bool Enabled, string Text)> EnumerateControlsForDevApi()
    {
        bool vis = IsVisible;
        yield return ("tutor.surfaces.modal", "modal", _modal, vis, vis, _titleLbl.Text ?? "");
        yield return ("tutor.surfaces.all_on", "button", _allOnBtn, vis && _allOnBtn.IsVisibleInTree(), true, _allOnBtn.Text ?? "");
        yield return ("tutor.surfaces.all_off", "button", _allOffBtn, vis && _allOffBtn.IsVisibleInTree(), true, _allOffBtn.Text ?? "");
        yield return ("tutor.surfaces.close", "button", _closeBtn, vis && _closeBtn.IsVisibleInTree(), true, string.IsNullOrEmpty(_closeBtn.Text) ? "← Back" : _closeBtn.Text);
        yield return ("tutor.surfaces.done", "button", _doneBtn, vis && _doneBtn.IsVisibleInTree(), true, _doneBtn.Text ?? "");
        yield return ("tutor.surfaces.footer", "label", _footerLbl, vis && _footerLbl.IsVisibleInTree(), false, _footerLbl.Text ?? "");
        for (int i = 0; i < _rows.Length; i++)
        {
            SurfaceRowUi row = _rows[i];
            yield return (
                $"tutor.surfaces.toggle.{row.Info.Key}",
                "button",
                row.Card,
                vis && row.Card.IsVisibleInTree(),
                true,
                $"{row.Info.Title}: {(row.StateLabel.Text ?? "")}");
        }
    }
#endif
}
