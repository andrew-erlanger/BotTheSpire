using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Driver;
using BotTheSpire.FilmRoom;

namespace BotTheSpire.Ui;

/// <summary>
/// Post-run native STS2 modal hosting both:
/// <list type="number">
///   <item><b>🏆 Squad Superlatives</b> — hand-painted 2×2 <c>hover_tip.png</c> award plaques with real character portraits.</item>
///   <item><b>🎬 Film Room &amp; Fumble Cards</b> — live scaled <see cref="SubViewport"/> preview and 1-click PNG export
///   for all 5 Spire Fumble Card templates (auto-tailored to 1P Solo with zero bot clutter vs. Co-op Squad).</item>
/// </list>
/// Uses ONLY plain Godot 4 nodes (zero Control subclassing, zero P/Invokes, zero Process calls —
/// 100% Steam Workshop safe) on <c>CanvasLayer Layer = 115</c>.
/// </summary>
public sealed class SquadSuperlativesOverlay
{
    private const float CardWidth = 1040f;
    private const float PlaqueWidth = 440f;
    private const float PlaqueMinHeight = 82f;
    private const ulong ExportToastDurationMs = 4500UL;

    private readonly Config _cfg;
    private readonly Sts2ModalShell _shell;
    private readonly Control _layer;
    private readonly PanelContainer _card;
    private readonly VBoxContainer _cardVbox;
    private readonly HBoxContainer _headerRow;
    private readonly Label _titleLbl;
    private readonly PanelContainer _outcomeBadge;
    private readonly StyleBox _victoryBadgeStyle;
    private readonly StyleBox _defeatBadgeStyle;
    private readonly Label _outcomeLbl;

    // Top Mode Tab Toggle (Superlatives | Film Room & Fumble Cards)
    private readonly HBoxContainer _modeTabRow;
    private readonly Button _superlativesTabBtn;
    private readonly Button _filmRoomTabBtn;

    // Scroll-capped modal body so Defeat Continue / Main Menu buttons stay strictly unobstructed
    private readonly ScrollContainer _bodyScroll;

    // View 1: Squad Superlatives
    private readonly VBoxContainer _superlativesView;
    private readonly PanelContainer _lineupBox;
    private readonly HBoxContainer _lineupRow;
    private readonly ColorRect _superlativesDivider;
    private readonly GridContainer _grid;
    private readonly InteractiveWinGraphControl _superlativesGraph;

    // View 2: Film Room & Fumble Cards Gallery
    private readonly VBoxContainer _filmRoomView;
    private readonly HBoxContainer _templatePillRow;
    private readonly HBoxContainer _momentSwitcherRow;
    private readonly Button _prevMomentBtn;
    private readonly Label _momentInfoLbl;
    private readonly Button _nextMomentBtn;
    private readonly HBoxContainer _filmSplitRow;
    private readonly VBoxContainer _filmGraphCol;
    private readonly InteractiveWinGraphControl _filmRoomGraph;
    private readonly PanelContainer _expandedInspectorBar;
    private readonly Label _inspTitleLbl;
    private readonly Label _inspDeltaLbl;
    private readonly Label _inspCompareLbl;
    private readonly Label _inspWhyLbl;
    private readonly PanelContainer _previewFrame;
    private readonly TextureRect _previewTexRect;
    private readonly HBoxContainer _filmActionRow;
    private readonly Button _savePngBtn;
    private readonly Button _openFolderBtn;
    private readonly Label _exportToastLbl;

    // Footer
    private readonly ColorRect _footerDivider;
    private readonly HBoxContainer _footerRow;
    private readonly Label _watermarkLbl;
    private readonly Button _dismissBtn;

    // Post-run persistent launcher / reopen button (Co-op Superlatives + Film Room OR 1P Solo Film Room)
    private readonly Button _soloFilmBtn;
    private readonly EndGameRecapReopenHelper _reopenState = new EndGameRecapReopenHelper();

    private bool _isShowing;
    private bool _isManualPreview;
    private bool _chartExpanded;
    private ulong _lastTickMs;
    private Vector2 _lastViewportSize;
    private float? _lastGameOverButtonsTopY;
    private UiRectBounds? _lastDeckRect;
    private RecapOverlayTab _activeTab = RecapOverlayTab.Superlatives;
    private SquadSuperlativesSummary? _lastSummary;
    // Ordered (index = seat) characters of the displayed lineup, for distinct SeatColorPalette accents.
    private string[] _seatParty = Array.Empty<string>();
    private FumbleCardPayload? _explicitFilmPayload;
    private FumbleCardPayload? _activeFilmPayload;
    private FumbleCardTemplate _selectedTemplate = FumbleCardTemplate.ConceptA_FomoReceipt;
    private int _selectedMomentIndex;
    private SubViewport? _previewViewport;
    private bool _isExporting;
    private ulong _toastExpiresAtMs;

    public bool IsShowing => _isShowing;

    public SquadSuperlativesOverlay(Node root, Config cfg)
    {
        _cfg = cfg;
        Sts2Theme.EnsureFontsLoaded();

        _shell = new Sts2ModalShell(root, new Sts2ModalShellOptions
        {
            LayerName = "BotTheSpireSquadSuperlatives",
            Layer = Sts2ModalShellLayout.LayerSuperlativesModal,
            ScrimName = "BotTheSpireSuperlativesScrim",
            BackButtonName = "BotTheSpireSuperlativesBackButton",
            BackButtonTooltip = "Dismiss Recap (Esc)",
            // Keep Game Over Continue / Main Menu buttons strictly clickable underneath the dark scrim
            ScrimBlocksInput = false,
            ScrimClickDismisses = false,
            OnDismiss = Hide,
        });
        _layer = _shell.Layer;
        _card = _shell.Modal;
        _dismissBtn = _shell.DismissButton;
        _card.CustomMinimumSize = new Vector2(CardWidth, 0);
        _card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeFrayedModalBox(
            padH: 26,
            padTop: 18,
            padBottom: 20));

        _cardVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _cardVbox.AddThemeConstantOverride("separation", 7);
        _card.AddChild(_cardVbox);

        // Header Row: Title + Run Outcome Badge
        _headerRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _headerRow.AddThemeConstantOverride("separation", 12);
        _cardVbox.AddChild(_headerRow);

        _titleLbl = new Label
        {
            Text = "◈ SQUAD SUPERLATIVES",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_titleLbl, fontSize: 24, color: Sts2Theme.GoldText, bold: true, outlineSize: 3);
        _headerRow.AddChild(_titleLbl);

        _outcomeBadge = new PanelContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _victoryBadgeStyle = Sts2Theme.MakeTinyOctagonBox(Sts2Theme.TinyOctagonSage, padH: 12, padV: 5);
        _defeatBadgeStyle = Sts2Theme.MakeTinyOctagonBox(Sts2Theme.TinyOctagonCrimson, padH: 12, padV: 5);
        _outcomeBadge.AddThemeStyleboxOverride("panel", _victoryBadgeStyle);
        _headerRow.AddChild(_outcomeBadge);

        _outcomeLbl = new Label
        {
            Text = "",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_outcomeLbl, fontSize: 14, color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        _outcomeBadge.AddChild(_outcomeLbl);

        // Top Mode Tab Toggle Row: 🏆 Superlatives | 🎬 Film Room & Fumble Cards
        _modeTabRow = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _modeTabRow.AddThemeConstantOverride("separation", 10);
        _cardVbox.AddChild(_modeTabRow);

        _superlativesTabBtn = new Button
        {
            Text = "🏆 Superlatives",
            FocusMode = Control.FocusModeEnum.None,
        };
        _superlativesTabBtn.Pressed += () => SwitchTab(RecapOverlayTab.Superlatives);
        _modeTabRow.AddChild(_superlativesTabBtn);

        _filmRoomTabBtn = new Button
        {
            Text = "🎬 Film Room & Fumble Cards",
            FocusMode = Control.FocusModeEnum.None,
        };
        _filmRoomTabBtn.Pressed += () => SwitchTab(RecapOverlayTab.FilmRoom);
        _modeTabRow.AddChild(_filmRoomTabBtn);

        // Scroll-capped body container (shows zero scrollbar when budget fits; guarantees bottom clearance on Defeat / 720p / 1.5× scale)
        _bodyScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            FollowFocus = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        _cardVbox.AddChild(_bodyScroll);

        VBoxContainer bodyVbox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        bodyVbox.AddThemeConstantOverride("separation", 0);
        _bodyScroll.AddChild(bodyVbox);

        // =====================================================================
        //  VIEW 1: SQUAD SUPERLATIVES (2x2 Award Plaques + Interactive Win Graph)
        // =====================================================================
        _superlativesView = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _superlativesView.AddThemeConstantOverride("separation", 6);
        bodyVbox.AddChild(_superlativesView);

        _lineupBox = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _lineupBox.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.TinyOctagonDeep,
            padH: 12,
            padV: 5));
        _superlativesView.AddChild(_lineupBox);

        _lineupRow = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _lineupRow.AddThemeConstantOverride("separation", 16);
        _lineupBox.AddChild(_lineupRow);

        _superlativesDivider = new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0, 1),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _superlativesView.AddChild(_superlativesDivider);

        _grid = new GridContainer
        {
            Columns = 2,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _grid.AddThemeConstantOverride("h_separation", 12);
        _grid.AddThemeConstantOverride("v_separation", 10);
        _superlativesView.AddChild(_grid);

        _superlativesGraph = new InteractiveWinGraphControl("◈ WIN PROBABILITY & TURNING POINTS", showExpandButton: true);
        _superlativesGraph.ExpandToggled += ToggleChartExpanded;
        _superlativesGraph.PinSelected += OnSuperlativesPinSelected;
        _superlativesView.AddChild(_superlativesGraph.Root);

        // =====================================================================
        //  VIEW 2: FILM ROOM & FUMBLE CARDS (Interactive Graph + Live Card Preview)
        // =====================================================================
        _filmRoomView = new VBoxContainer
        {
            Visible = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _filmRoomView.AddThemeConstantOverride("separation", 6);
        bodyVbox.AddChild(_filmRoomView);

        // Template Selector Pills
        _templatePillRow = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _templatePillRow.AddThemeConstantOverride("separation", 8);
        _filmRoomView.AddChild(_templatePillRow);

        // Moment Switcher Row (◀ Prev | Clip 1/2 · Floor 24 vs. Nibbit | Next ▶)
        _momentSwitcherRow = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _momentSwitcherRow.AddThemeConstantOverride("separation", 10);
        _filmRoomView.AddChild(_momentSwitcherRow);

        _prevMomentBtn = new Button
        {
            Text = "◀ Prev",
            FocusMode = Control.FocusModeEnum.None,
        };
        _prevMomentBtn.Pressed += () => StepMoment(-1);
        _momentSwitcherRow.AddChild(_prevMomentBtn);

        _momentInfoLbl = new Label
        {
            Text = "",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_momentInfoLbl, fontSize: 13, color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        _momentSwitcherRow.AddChild(_momentInfoLbl);

        _nextMomentBtn = new Button
        {
            Text = "Next ▶",
            FocusMode = Control.FocusModeEnum.None,
        };
        _nextMomentBtn.Pressed += () => StepMoment(+1);
        _momentSwitcherRow.AddChild(_nextMomentBtn);

        // Generous 2-Column Split: Left = Interactive Zoom/Pan Graph · Right = Live Fumble Card Preview
        _filmSplitRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _filmSplitRow.AddThemeConstantOverride("separation", 12);
        _filmRoomView.AddChild(_filmSplitRow);

        _filmGraphCol = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _filmGraphCol.AddThemeConstantOverride("separation", 8);
        _filmSplitRow.AddChild(_filmGraphCol);

        _filmRoomGraph = new InteractiveWinGraphControl("◈ INTERACTIVE RUN TIMELINE", showExpandButton: true);
        _filmRoomGraph.ExpandToggled += ToggleChartExpanded;
        _filmRoomGraph.PinSelected += OnFilmRoomPinSelected;
        _filmGraphCol.AddChild(_filmRoomGraph.Root);

        // Compact Selected Moment Inspector Bar (visible when Expanded so full-width graph still inspects Fumble Cards!)
        _expandedInspectorBar = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _expandedInspectorBar.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            new Color(0.068f, 0.102f, 0.125f, 0.96f),
            Sts2Theme.BrassDim,
            borderW: 1,
            radius: 8,
            padH: 14,
            padV: 8,
            shadowSize: 4));
        _filmGraphCol.AddChild(_expandedInspectorBar);

        VBoxContainer inspVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        inspVbox.AddThemeConstantOverride("separation", 3);
        _expandedInspectorBar.AddChild(inspVbox);

        HBoxContainer inspTop = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        inspTop.AddThemeConstantOverride("separation", 10);
        inspVbox.AddChild(inspTop);

        _inspTitleLbl = new Label
        {
            Text = "",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_inspTitleLbl, fontSize: 13, color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        inspTop.AddChild(_inspTitleLbl);

        _inspDeltaLbl = new Label
        {
            Text = "",
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_inspDeltaLbl, fontSize: 13, color: Sts2Theme.DangerRed, bold: true, outlineSize: 1);
        inspTop.AddChild(_inspDeltaLbl);

        _inspCompareLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_inspCompareLbl, fontSize: 12, color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        inspVbox.AddChild(_inspCompareLbl);

        _inspWhyLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_inspWhyLbl, fontSize: 11, color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        inspVbox.AddChild(_inspWhyLbl);

        // Right Column: Live Scaled Fumble Card SubViewport Preview Stage
        _previewFrame = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _previewFrame.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            new Color(0.045f, 0.068f, 0.085f, 0.96f),
            Sts2Theme.BrassDim,
            borderW: 1,
            radius: 10,
            padH: 6,
            padV: 6,
            shadowSize: 6));
        _filmSplitRow.AddChild(_previewFrame);

        _previewTexRect = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            CustomMinimumSize = new Vector2(260, 320),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _previewFrame.AddChild(_previewTexRect);

        // Action Bar: 💾 Save PNG Card + 📂 Open Cards Folder
        _filmActionRow = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _filmActionRow.AddThemeConstantOverride("separation", 12);
        _filmRoomView.AddChild(_filmActionRow);

        _savePngBtn = new Button
        {
            Text = "💾 Save PNG Card",
            FocusMode = Control.FocusModeEnum.None,
        };
        _savePngBtn.Pressed += OnSavePngPressed;
        _filmActionRow.AddChild(_savePngBtn);

        _openFolderBtn = new Button
        {
#if WORKSHOP_BUILD
            Text = "📋 Copy Cards Path",
#else
            Text = "📂 Open Cards Folder",
#endif
            FocusMode = Control.FocusModeEnum.None,
        };
        _openFolderBtn.Pressed += OnOpenFolderPressed;
        _filmActionRow.AddChild(_openFolderBtn);

        // Inline Export Toast Status
        _exportToastLbl = new Label
        {
            Text = "",
            Visible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_exportToastLbl, fontSize: 13, color: Sts2Theme.EmeraldOk, bold: true, outlineSize: 1);
        _filmRoomView.AddChild(_exportToastLbl);

        // Footer Divider
        _footerDivider = new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0, 1),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _cardVbox.AddChild(_footerDivider);

        // Footer Row: Watermark (dismissal uses canonical bottom-left native STS2 Back button on _shell)
        _footerRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _footerRow.AddThemeConstantOverride("separation", 12);
        _cardVbox.AddChild(_footerRow);

        _watermarkLbl = new Label
        {
            Text = "Screenshot or save crisp PNG · BotTheSpire",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_watermarkLbl, fontSize: 12, color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        _footerRow.AddChild(_watermarkLbl);

        // Post-run persistent launcher / reopen button (Co-op Superlatives + Film Room OR 1P Solo Film Room)
        _soloFilmBtn = new Button
        {
            Name = "BotTheSpireSoloFilmRoomBtn",
            Text = EndGameRecapReopenHelper.GetReopenButtonLabel(hasCoopSummary: false),
            Visible = false,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _soloFilmBtn.Pressed += () =>
        {
            if (_lastSummary != null)
            {
                Show(_lastSummary);
                return;
            }
            FumbleCardPayload? p = _explicitFilmPayload ?? _activeFilmPayload;
            if (p != null)
            {
                ShowFilmRoom(p);
            }
        };
        _layer.AddChild(_soloFilmBtn);

        Sts2Theme.MarkSubtleHint(_watermarkLbl);
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    /// <summary>Clears cached run payloads and hides all post-run Film Room / Superlatives UI for a fresh run.</summary>
    public void ResetForNewRun()
    {
        _reopenState.OnResetForNewRun();
        _explicitFilmPayload = null;
        _activeFilmPayload = null;
        _lastSummary = null;
        _lastGameOverButtonsTopY = null;
        _lastDeckRect = null;
        _chartExpanded = false;
        _superlativesGraph.SetExpandedVisual(false);
        _filmRoomGraph.SetExpandedVisual(false);
        Hide();
        if (GodotObject.IsInstanceValid(_soloFilmBtn))
        {
            _soloFilmBtn.Visible = false;
        }
    }

    /// <summary>
    /// Shows a crisp, non-intrusive <c>🎬 Film Room &amp; Fumble Cards</c> button on the 1P Solo Game Over screen
    /// so players can open their Solo Film Room gallery (templates A/B/D/E, zero bot clutter) with 1 click.
    /// </summary>
    public void ShowSoloFilmRoomButton(FumbleCardPayload payload)
    {
        if (payload == null || !GodotObject.IsInstanceValid(_soloFilmBtn)) return;
        _explicitFilmPayload = payload;
        _activeFilmPayload = payload;
        _lastSummary = null;
        _reopenState.OnShowSoloFilmRoomButton();

        try
        {
            Sts2Theme.EnsureFontsLoaded();
            StyleAndPositionSoloFilmButton();
            _soloFilmBtn.Visible = _reopenState.ShouldShowReopenButton;
            Log.Info($"[FilmRoom] Displayed 1P Solo Film Room button (victory={payload.IsVictory}, floor={payload.FinalFloor}, moments={payload.Moments.Count}).");
        }
        catch (Exception ex)
        {
            Log.Warn($"[FilmRoom] ShowSoloFilmRoomButton failed: {ex.Message}");
        }
    }

    public void HideSoloFilmRoomButton()
    {
        _reopenState.OnResetForNewRun();
        if (GodotObject.IsInstanceValid(_soloFilmBtn))
        {
            _soloFilmBtn.Visible = false;
        }
    }

    private void StyleAndPositionSoloFilmButton()
    {
        if (!GodotObject.IsInstanceValid(_soloFilmBtn)) return;
        Vector2 vp = GetViewportSizeSafe();
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);

        _soloFilmBtn.Text = _reopenState.ReopenButtonLabel;
        Sts2Theme.StyleRibbonButton(
            _soloFilmBtn,
            confirm: true,
            fontSize: Sts2Theme.ScaledFont(14, s),
            textColor: Sts2Theme.GoldText,
            allowFocus: false,
            padH: Sts2Theme.ScaledInt(16, s, 12),
            padV: Sts2Theme.ScaledInt(8, s, 5));

        float minW = _reopenState.HasCoopSummary ? 286f : 248f;
        _soloFilmBtn.CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(minW, s), Sts2Theme.ScaledPx(38f, s));
        _soloFilmBtn.ResetSize();
        Vector2 sz = _soloFilmBtn.Size;
        if (sz.X < 180f) sz = _soloFilmBtn.CustomMinimumSize;

        float safeTop = Sts2Theme.GetSafeTopY(vp, pad: 12f);
        UiRectBounds? deckBounds = TryGetControlDeckBounds();
        float? goButtonsTopY = TryGetGameOverButtonsTopY();
        _lastDeckRect = deckBounds;
        _lastGameOverButtonsTopY = goButtonsTopY;
        (float x, float y) = EndGameRecapReopenHelper.ComputeReopenButtonPosition(
            vp.X,
            vp.Y,
            sz.X,
            sz.Y,
            safeTop,
            s,
            deckBounds,
            goButtonsTopY);
        _soloFilmBtn.Position = new Vector2(x, y);
    }

    /// <summary>
    /// Attaches a real captured <see cref="FumbleCardPayload"/> (e.g. from <c>FilmRoomTracker</c>)
    /// so the post-run Film Room tab previews and exports real run telemetry and screenshots.
    /// </summary>
    public void SetFilmRoomPayload(FumbleCardPayload? payload)
    {
        _explicitFilmPayload = payload;
        if (_isShowing && payload != null)
        {
            _activeFilmPayload = payload;
            EnsureValidSelectedTemplate();
            RefreshSuperlativesGraph(preserveViewport: true);
            if (_activeTab == RecapOverlayTab.FilmRoom)
            {
                RebuildFilmRoomUi();
            }
        }
    }

    private void OnUiScaleChanged()
    {
        if (_reopenState.ShouldShowReopenButton && GodotObject.IsInstanceValid(_soloFilmBtn) && _soloFilmBtn.Visible)
        {
            StyleAndPositionSoloFilmButton();
        }
        if (!_isShowing || !GodotObject.IsInstanceValid(_card) || !_card.Visible) return;
        RecapOverlayTab prevTab = _activeTab;
        if (_lastSummary != null)
        {
            bool showSup = ShouldShowSuperlativesTabNow();
            bool isVictory = _lastSummary.IsVictory;
            int act = _lastSummary.Act;
            int floor = _lastSummary.Floor;
            int asc = _lastSummary.Ascension;
            _activeTab = showSup ? prevTab : RecapOverlayTab.FilmRoom;
            PopulateSuperlativesView(_lastSummary);
            ApplySharedChromeStyling(isVictory, act, floor, asc, showSuperlativesTab: showSup);
            ApplyActiveTabVisibility();
            _card.ResetSize();
            PositionCardCentered();
            Callable.From(PositionCardCentered).CallDeferred();
        }
        else if (_activeFilmPayload != null)
        {
            ShowFilmRoom(_activeFilmPayload, isManualPreview: _isManualPreview);
        }
    }

    private static bool HasSuperlativesSummary(SquadSuperlativesSummary? summary) =>
        summary != null && summary.Lineup.Count > 1 && summary.Awards.Count > 0;

    private bool ShouldShowSuperlativesTabNow() =>
        EndGameRecapReopenHelper.ShouldShowSuperlativesTab(
            hasCoopSuperlativesSummary: HasSuperlativesSummary(_lastSummary),
            isManualPreview: _isManualPreview,
            inGameOver: IsGameOverActive());

    private void PopulateSuperlativesView(SquadSuperlativesSummary summary)
    {
        _seatParty = BuildSeatParty(summary);
        ClearChildren(_lineupRow);
        for (int i = 0; i < summary.Lineup.Count; i++)
        {
            _lineupRow.AddChild(BuildLineupBadge(summary.Lineup[i]));
        }

        ClearChildren(_grid);
        int awardCount = Math.Min(4, summary.Awards.Count);
        for (int i = 0; i < awardCount; i++)
        {
            _grid.AddChild(BuildAwardPlaque(summary.Awards[i]));
        }

        RefreshSuperlativesGraph(preserveViewport: false);
    }

    /// <summary>
    /// Populates and displays the post-run modal starting on <b>🏆 Superlatives</b> (Co-op)
    /// or directly on <b>🎬 Film Room</b> when invoked for a 1P Solo run (zero bot clutter).
    /// </summary>
    public void Show(SquadSuperlativesSummary summary)
    {
        if (!_cfg.ShowSquadSuperlatives || summary == null || !GodotObject.IsInstanceValid(_card)) return;
        _isManualPreview = false;
        _lastSummary = summary;
        _activeFilmPayload = _explicitFilmPayload ?? BuildFallbackPayloadFromSummary(summary);
        _selectedMomentIndex = 0;
        _chartExpanded = false;
        _superlativesGraph.SetExpandedVisual(false);
        _filmRoomGraph.SetExpandedVisual(false);

        bool hasSupTab = HasSuperlativesSummary(summary);
        if (hasSupTab)
        {
            _reopenState.OnShowSuperlatives();
        }
        else
        {
            _reopenState.OnShowFilmRoom(isManualPreview: false);
            _reopenState.SetHasSuperlativesAwards(false);
        }

        _activeTab = hasSupTab ? RecapOverlayTab.Superlatives : RecapOverlayTab.FilmRoom;
        EnsureValidSelectedTemplate();

        try
        {
            Sts2Theme.EnsureFontsLoaded();
            ApplySharedChromeStyling(
                summary.IsVictory,
                summary.Act,
                summary.Floor,
                summary.Ascension,
                showSuperlativesTab: hasSupTab);

            PopulateSuperlativesView(summary);
            ApplyActiveTabVisibility();
            PresentOverlay();
            int awardCount = Math.Min(4, summary.Awards.Count);
            Log.Info($"[Superlatives] Displayed end-of-run overlay (victory={summary.IsVictory}, floor={summary.Floor}, awards={awardCount}, hasSupTab={hasSupTab}).");
        }
        catch (Exception e)
        {
            Log.Warn($"[Superlatives] Failed to display awards card: {e.Message}");
        }
    }

    /// <summary>
    /// Opens the post-run overlay directly onto the <b>🎬 Film Room &amp; Fumble Cards</b> gallery.
    /// Keeps the shared <b>🏆 Superlatives │ 🎬 Film Room &amp; Fumble Cards</b> tab bar visible whenever
    /// a Co-op Superlatives summary exists (including Game Over previews); hides it cleanly on 1P Solo.
    /// </summary>
    public void ShowFilmRoom(FumbleCardPayload payload, bool isManualPreview = false)
    {
        if (payload == null || !GodotObject.IsInstanceValid(_card)) return;
        _isManualPreview = isManualPreview;
        _explicitFilmPayload = payload;
        _activeFilmPayload = payload;
        _selectedMomentIndex = 0;
        _chartExpanded = false;
        _superlativesGraph.SetExpandedVisual(false);
        _filmRoomGraph.SetExpandedVisual(false);
        _activeTab = RecapOverlayTab.FilmRoom;
        _reopenState.OnShowFilmRoom(isManualPreview);
        bool hasCoopSuperlatives = ShouldShowSuperlativesTabNow();
        _reopenState.SetHasSuperlativesAwards(HasSuperlativesSummary(_lastSummary));
        EnsureValidSelectedTemplate();

        try
        {
            Sts2Theme.EnsureFontsLoaded();
            ApplySharedChromeStyling(
                payload.IsVictory,
                payload.Act,
                payload.FinalFloor,
                payload.Ascension,
                showSuperlativesTab: hasCoopSuperlatives);

            if (hasCoopSuperlatives && _lastSummary != null)
            {
                PopulateSuperlativesView(_lastSummary);
            }

            ApplyActiveTabVisibility();
            PresentOverlay();
            Log.Info($"[FilmRoom] Displayed Film Room gallery (manual={isManualPreview}, solo={payload.IsSolo}, victory={payload.IsVictory}, floor={payload.FinalFloor}, moments={payload.Moments.Count}, supTab={hasCoopSuperlatives}).");
        }
        catch (Exception e)
        {
            Log.Warn($"[FilmRoom] Failed to display Film Room gallery: {e.Message}");
        }
    }

    /// <summary>Hides the modal immediately and disposes any preview SubViewport cleanly, showing the persistent reopen button while still on Game Over.</summary>
    public void Hide()
    {
        bool gameOverOpen = IsGameOverActive();
        _isShowing = false;
        _isManualPreview = false;
        bool showReopen = _reopenState.OnDismiss(gameOverOpen);
        DisposePreviewViewport();
        _shell.Hide();
        if (showReopen && GodotObject.IsInstanceValid(_soloFilmBtn))
        {
            StyleAndPositionSoloFilmButton();
            _soloFilmBtn.Visible = true;
        }
        else if (GodotObject.IsInstanceValid(_soloFilmBtn))
        {
            _soloFilmBtn.Visible = false;
        }
    }

    private static bool IsGameOverActive()
    {
        if (NOverlayStack.Instance?.Peek() is NGameOverScreen go && GodotObject.IsInstanceValid(go))
        {
            return true;
        }
        RunManager? rm = RunManager.Instance;
        if (rm != null && rm.IsInProgress)
        {
#if STS2_V0111
            if (rm.IsGameOver) return true;
#else
            if (rm.IsGameOver || rm.HasRunEnded) return true;
#endif
        }
        return false;
    }

    /// <summary>Per-frame animation + toast timeout + automatic dismissal on Return to Main Menu.</summary>
    public void Tick()
    {
        bool escEdge = _shell.PollEscapeEdge();

        bool soloBtnActive = _reopenState.ShouldShowReopenButton && GodotObject.IsInstanceValid(_soloFilmBtn) && _soloFilmBtn.Visible;
        if (!_isShowing && !soloBtnActive) return;

        if (_isShowing && escEdge)
        {
            Hide();
            return;
        }

        if (!_isManualPreview)
        {
            var mainMenu = NGame.Instance?.MainMenu;
            bool onMainMenu = mainMenu != null && GodotObject.IsInstanceValid(mainMenu) && mainMenu.IsVisibleInTree();
            RunManager? rm = RunManager.Instance;
            bool runInProgress = rm != null && rm.IsInProgress;
            bool gameOverOpen = IsGameOverActive();
            if (_reopenState.ShouldAutoClearOnTick(gameOverOpen, runInProgress, onMainMenu))
            {
                HideSoloFilmRoomButton();
                Hide();
                return;
            }
        }

        if (!_isShowing)
        {
            Vector2 vpSolo = _layer.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
            UiRectBounds? deckNow = TryGetControlDeckBounds();
            float? goTopNow = TryGetGameOverButtonsTopY();
            bool deckChanged = !Nullable.Equals(deckNow, _lastDeckRect);
            bool goChanged = NullableFloatDiffers(goTopNow, _lastGameOverButtonsTopY, 2f);
            if ((vpSolo.X > 100f && vpSolo.Y > 100f && vpSolo != _lastViewportSize) || deckChanged || goChanged)
            {
                if (vpSolo.X > 100f && vpSolo.Y > 100f) _lastViewportSize = vpSolo;
                StyleAndPositionSoloFilmButton();
            }
            return;
        }

        if (!GodotObject.IsInstanceValid(_card) || !_card.Visible)
        {
            _isShowing = false;
            DisposePreviewViewport();
            _shell.Hide();
            return;
        }

        ulong now = Time.GetTicksMsec();
        double dt = _lastTickMs > 0UL && now >= _lastTickMs
            ? Math.Clamp((now - _lastTickMs) / 1000.0, 0.0, 0.05)
            : 1.0 / 60.0;
        _lastTickMs = now;

        // Smooth zoom/pan preset transitions on visible interactive graphs
        if (_activeTab == RecapOverlayTab.Superlatives)
        {
            _superlativesGraph.Tick(dt);
        }
        else
        {
            _filmRoomGraph.Tick(dt);
        }

        // Fade out export toast once expired
        if (_exportToastLbl.Visible && _toastExpiresAtMs > 0UL && now >= _toastExpiresAtMs)
        {
            _exportToastLbl.Visible = false;
            _toastExpiresAtMs = 0UL;
        }

        // Smooth canonical modal open fade-in + subtle pop-in scale (owned by _shell)
        _shell.TickAnimation();

        Vector2 vp = _layer.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        float? liveGoTopY = TryGetGameOverButtonsTopY();
        bool goTopChanged = NullableFloatDiffers(liveGoTopY, _lastGameOverButtonsTopY, 2f);
        if (vp.X > 100f && vp.Y > 100f && (vp != _lastViewportSize || goTopChanged))
        {
            _shell.SyncScrimAndBackButton(vp);
            ApplyResponsiveBudget(vp);
            if (_activeTab == RecapOverlayTab.FilmRoom && !_chartExpanded)
            {
                UpdatePreviewFrameDimensions(vp);
            }
            UpdateBodyScrollCap(vp);
            _card.ResetSize();
            PositionCardCentered();
        }
        else if (vp.X > 100f && vp.Y > 100f)
        {
            float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
            float reserve = EndGameRecapReopenHelper.ComputeBottomReserve(vp.Y, s, liveGoTopY);
            float maxCardH = MathF.Floor(Math.Max(320f, vp.Y - reserve - EndGameRecapReopenHelper.ModalTopSafePx));
            if (_card.Size.Y > maxCardH + 2f)
            {
                UpdateBodyScrollCap(vp);
                _card.ResetSize();
                PositionCardCentered();
            }
        }
    }

    // =========================================================================
    //  TAB SWITCHING, EXPANDED TERMINAL & FILM ROOM GALLERY MANAGEMENT
    // =========================================================================
    private void ToggleChartExpanded()
    {
        _chartExpanded = !_chartExpanded;
        _superlativesGraph.SetExpandedVisual(_chartExpanded);
        _filmRoomGraph.SetExpandedVisual(_chartExpanded);
        ApplyActiveTabVisibility();
        _card.ResetSize();
        PositionCardCentered();
        Callable.From(PositionCardCentered).CallDeferred();
    }

    private void OnSuperlativesPinSelected(int pointIndex, int linkedMomentIndex)
    {
        if (_activeFilmPayload == null) return;
        _selectedMomentIndex = linkedMomentIndex >= 0 ? linkedMomentIndex : 0;
        if (_activeTab != RecapOverlayTab.FilmRoom)
        {
            _activeTab = RecapOverlayTab.FilmRoom;
            _reopenState.SwitchTab(RecapOverlayTab.FilmRoom, IsGameOverActive());
            ApplyActiveTabVisibility();
        }
        else
        {
            RebuildFilmRoomUi();
        }
        if (linkedMomentIndex >= 0)
        {
            _filmRoomGraph.SetSelectedMomentIndex(linkedMomentIndex, focusGraph: true);
        }
        else
        {
            WinGraphDataset ds = _superlativesGraph.CurrentDataset;
            if (pointIndex >= 0 && pointIndex < ds.Points.Count)
            {
                _filmRoomGraph.FocusFloor(ds.Points[pointIndex].Floor, animate: true);
            }
        }
        _card.ResetSize();
        PositionCardCentered();
        Callable.From(PositionCardCentered).CallDeferred();
    }

    private void OnFilmRoomPinSelected(int pointIndex, int linkedMomentIndex)
    {
        FumbleCardPayload payload = _activeFilmPayload ?? FumbleCardPayload.CreateDemoPayload(isSolo: true, isVictory: false);
        List<FumbleMomentCard> templateMoments = SelectMomentsForTemplate(payload, _selectedTemplate);
        if (linkedMomentIndex >= 0 && linkedMomentIndex < templateMoments.Count)
        {
            _selectedMomentIndex = linkedMomentIndex;
            RebuildFilmRoomUi(preserveGraphViewport: true);
            return;
        }
        // Fallback: jump to closest moment by floor when clicking a notable non-linked pin
        WinGraphDataset ds = _filmRoomGraph.CurrentDataset;
        if (pointIndex >= 0 && pointIndex < ds.Points.Count && templateMoments.Count > 0)
        {
            int targetFloor = ds.Points[pointIndex].Floor;
            int bestIdx = 0;
            int bestDist = int.MaxValue;
            for (int i = 0; i < templateMoments.Count; i++)
            {
                int d = Math.Abs(templateMoments[i].Floor - targetFloor);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }
            if (bestDist <= 2)
            {
                _selectedMomentIndex = bestIdx;
                RebuildFilmRoomUi(preserveGraphViewport: true);
            }
        }
    }

    private void SwitchTab(RecapOverlayTab tab)
    {
        bool inGameOver = IsGameOverActive();
        if (tab == RecapOverlayTab.Superlatives && !ShouldShowSuperlativesTabNow())
        {
            return;
        }
        if (_activeTab == tab) return;
        _reopenState.SwitchTab(tab, inGameOver);
        _activeTab = tab;
        if (tab == RecapOverlayTab.Superlatives && _lastSummary != null && _grid.GetChildCount() == 0)
        {
            PopulateSuperlativesView(_lastSummary);
        }
        ApplyActiveTabVisibility();
        _card.ResetSize();
        PositionCardCentered();
        Callable.From(PositionCardCentered).CallDeferred();
    }

    private void ApplyResponsiveBudget(Vector2 vp)
    {
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        bool onSuperlatives = _activeTab == RecapOverlayTab.Superlatives;
        float? goButtonsTopY = TryGetGameOverButtonsTopY();
        _lastGameOverButtonsTopY = goButtonsTopY;
        OverlayGraphBudget budget = InteractiveWinGraphMath.ComputeOverlayLayoutBudget(
            vp.X, vp.Y, s, _chartExpanded, onSuperlatives, goButtonsTopY);

        _card.CustomMinimumSize = new Vector2(budget.ModalWidth, 0f);
        _superlativesGraph.ApplyUiScale(s);
        _filmRoomGraph.ApplyUiScale(s);
        _superlativesGraph.SetChartHeight(budget.ChartHeight);
        _filmRoomGraph.SetChartHeight(budget.ChartHeight);
        UpdateBodyScrollCap(vp);
    }

    private float EstimateCardChromeHeight(float s)
    {
        float padV = 38f; // MakeFrayedModalBox padTop=18 + padBottom=20
        float headerH = GodotObject.IsInstanceValid(_headerRow) ? Math.Max(30f, _headerRow.GetCombinedMinimumSize().Y) : Sts2Theme.ScaledPx(32f, Math.Min(s, 1.2f));
        float tabH = GodotObject.IsInstanceValid(_modeTabRow) && _modeTabRow.Visible
            ? Math.Max(30f, _modeTabRow.GetCombinedMinimumSize().Y)
            : 0f;
        float divH = GodotObject.IsInstanceValid(_footerDivider) ? Math.Max(1f, _footerDivider.GetCombinedMinimumSize().Y) : 1f;
        float footerH = GodotObject.IsInstanceValid(_footerRow) ? Math.Max(30f, _footerRow.GetCombinedMinimumSize().Y) : Sts2Theme.ScaledPx(34f, Math.Min(s, 1.2f));
        int gaps = tabH > 0f ? 4 : 3;
        return padV + headerH + tabH + divH + footerH + gaps * 7f;
    }

    private void UpdateBodyScrollCap(Vector2 vp)
    {
        if (!GodotObject.IsInstanceValid(_bodyScroll)) return;
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        float? goButtonsTopY = _lastGameOverButtonsTopY ?? TryGetGameOverButtonsTopY();
        float bottomReserve = EndGameRecapReopenHelper.ComputeBottomReserve(vp.Y, s, goButtonsTopY);
        float maxCardH = MathF.Floor(Math.Max(320f, vp.Y - bottomReserve - EndGameRecapReopenHelper.ModalTopSafePx));
        float maxBodyH = Math.Max(120f, maxCardH - EstimateCardChromeHeight(s));
        Control activeView = _activeTab == RecapOverlayTab.FilmRoom ? _filmRoomView : _superlativesView;
        float desiredBodyH = GodotObject.IsInstanceValid(activeView) ? activeView.GetCombinedMinimumSize().Y : maxBodyH;
        if (desiredBodyH < 100f) desiredBodyH = maxBodyH;
        _bodyScroll.CustomMinimumSize = new Vector2(0f, MathF.Ceiling(Math.Min(desiredBodyH, maxBodyH)));
    }

    private FilmRoomRunSummary? GetMatchingLiveSummary(FumbleCardPayload payload)
    {
        if (_isManualPreview) return null;
        FilmRoomRunSummary? live = FilmRoomTracker.Instance?.LastCompletedSummary;
        if (live == null) return null;
        if (live.IsSolo != payload.IsSolo || live.FinalFloor != payload.FinalFloor) return null;
        if (!string.IsNullOrWhiteSpace(live.SeedString)
            && !string.IsNullOrWhiteSpace(payload.Seed)
            && !string.Equals(live.SeedString.Trim(), payload.Seed.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return live;
    }

    private void RefreshSuperlativesGraph(bool preserveViewport)
    {
        FumbleCardPayload payload = _activeFilmPayload ?? FumbleCardPayload.CreateDemoPayload(isSolo: false, isVictory: false);
        WinGraphDataset ds = InteractiveWinGraphMath.BuildDataset(
            payload,
            matchingSummary: GetMatchingLiveSummary(payload),
            partyOverride: _seatParty.Length > 0 ? _seatParty : null,
            activeMomentList: payload.Moments);
        _superlativesGraph.SetDataset(ds, selectedMomentIndex: _selectedMomentIndex, preserveViewport: preserveViewport);
    }

    private void ApplySharedChromeStyling(bool isVictory, int act, int floor, int ascension, bool showSuperlativesTab)
    {
        Vector2 vp = GetViewportSizeSafe();
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);

        ApplyResponsiveBudget(vp);
        Sts2Theme.StyleLabel(_titleLbl, fontSize: Sts2Theme.ScaledFont(22, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 3);
        Sts2Theme.StyleLabel(_watermarkLbl, fontSize: Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);

        // Outcome badge
        string ascSuffix = ascension > 0 ? $" · A{ascension}" : "";
        if (isVictory)
        {
            _outcomeLbl.Text = $"🏆 VICTORY · Act {Math.Max(1, act)} Floor {floor}{ascSuffix}";
            _outcomeBadge.AddThemeStyleboxOverride("panel", _victoryBadgeStyle);
            Sts2Theme.StyleLabel(_outcomeLbl, fontSize: Sts2Theme.ScaledFont(14, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        }
        else
        {
            _outcomeLbl.Text = $"💀 DEFEAT · Floor {floor}{ascSuffix}";
            _outcomeBadge.AddThemeStyleboxOverride("panel", _defeatBadgeStyle);
            Sts2Theme.StyleLabel(_outcomeLbl, fontSize: Sts2Theme.ScaledFont(14, s), color: Sts2Theme.ParchmentText, bold: true, outlineSize: 2);
        }

        // Top tab strip: keep BOTH tabs persistently visible whenever a Superlatives summary exists;
        // hide the Superlatives tab cleanly on pure 1P Solo runs (zero dead tabs).
        _modeTabRow.Visible = showSuperlativesTab;
        _superlativesTabBtn.Visible = showSuperlativesTab;
        _superlativesTabBtn.Disabled = false;
        _filmRoomTabBtn.Disabled = false;
    }

    private void ApplyActiveTabVisibility()
    {
        Vector2 vp = GetViewportSizeSafe();
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);

        bool showSupTab = ShouldShowSuperlativesTabNow();
        if (!showSupTab && _activeTab == RecapOverlayTab.Superlatives)
        {
            _activeTab = RecapOverlayTab.FilmRoom;
        }
        _modeTabRow.Visible = showSupTab;
        _superlativesTabBtn.Visible = showSupTab;
        _superlativesTabBtn.Disabled = false;
        _filmRoomTabBtn.Disabled = false;

        bool onFilm = _activeTab == RecapOverlayTab.FilmRoom;
        _superlativesView.Visible = !onFilm;
        _filmRoomView.Visible = onFilm;

        // Expanded Trading Terminal mode hides non-essential sections so the graph gets maximum room!
        _lineupBox.Visible = !onFilm && !_chartExpanded;
        _superlativesDivider.Visible = !onFilm && !_chartExpanded;
        _grid.Visible = !onFilm && !_chartExpanded;
        _previewFrame.Visible = onFilm && !_chartExpanded;
        _expandedInspectorBar.Visible = onFilm && _chartExpanded;

        _titleLbl.Text = onFilm
            ? "🎬 FILM ROOM & FUMBLE CARDS"
            : "◈ SQUAD SUPERLATIVES";

        int tabFont = Sts2Theme.ScaledFont(13, s);
        int tabPadH = Sts2Theme.ScaledInt(14, s, 10);
        int tabPadV = Sts2Theme.ScaledInt(6, s, 4);
        Sts2Theme.StyleSettingsTabButton(_superlativesTabBtn, selected: !onFilm, fontSize: tabFont, padH: tabPadH, padV: tabPadV);
        Sts2Theme.StyleSettingsTabButton(_filmRoomTabBtn, selected: onFilm, fontSize: tabFont, padH: tabPadH, padV: tabPadV);

        ApplyResponsiveBudget(vp);

        if (onFilm)
        {
            RebuildFilmRoomUi(preserveGraphViewport: _chartExpanded);
        }
        else
        {
            DisposePreviewViewport();
            RefreshSuperlativesGraph(preserveViewport: _chartExpanded);
        }
        UpdateBodyScrollCap(vp);
    }

    private void RebuildFilmRoomUi(bool preserveGraphViewport = false, bool focusSelectedMoment = false)
    {
        FumbleCardPayload payload = _activeFilmPayload ?? FumbleCardPayload.CreateDemoPayload(isSolo: true, isVictory: false);
        Vector2 vp = GetViewportSizeSafe();
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);

        EnsureValidSelectedTemplate();

        // 1. Template Selector Pills (strictly tailored to Solo vs Co-op)
        ClearChildren(_templatePillRow);
        IReadOnlyList<FumbleCardTemplate> templates = FumbleCardFileHelper.SelectAvailableTemplates(
            payload.IsSolo,
            payload.IsVictory,
            payload.HasBotReceipts);

        int pillFont = Sts2Theme.ScaledFont(13, s);
        int pillPadH = Sts2Theme.ScaledInt(10, s, 7);
        int pillPadV = Sts2Theme.ScaledInt(5, s, 3);
        foreach (FumbleCardTemplate tpl in templates)
        {
            FumbleCardTemplate captured = tpl;
            bool isSelected = captured == _selectedTemplate;
            var btn = new Button
            {
                Text = FumbleCardFileHelper.GetTemplateTabLabel(captured, payload.IsSolo),
                FocusMode = Control.FocusModeEnum.None,
            };
            Sts2Theme.StyleButton(
                btn,
                fontSize: pillFont,
                textColor: isSelected ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
                primary: isSelected,
                allowFocus: false,
                padH: pillPadH,
                padV: pillPadV);
            btn.Pressed += () =>
            {
                if (_selectedTemplate == captured) return;
                _selectedTemplate = captured;
                List<FumbleMomentCard> nextMoments = SelectMomentsForTemplate(payload, _selectedTemplate);
                if (nextMoments.Count == 0 || _selectedMomentIndex >= nextMoments.Count)
                {
                    _selectedMomentIndex = 0;
                }
                RebuildFilmRoomUi(preserveGraphViewport: true);
                _card.ResetSize();
                PositionCardCentered();
                Callable.From(PositionCardCentered).CallDeferred();
            };
            _templatePillRow.AddChild(btn);
        }

        // 2. Moment Switcher Row (◀ Prev / Next ▶ when multiple moments exist)
        List<FumbleMomentCard> templateMoments = SelectMomentsForTemplate(payload, _selectedTemplate);
        int momentCount = templateMoments.Count;
        bool templateUsesMoment = _selectedTemplate != FumbleCardTemplate.ConceptE_CarryTrophy;
        _momentSwitcherRow.Visible = templateUsesMoment && momentCount > 0;
        FumbleMomentCard? activeMoment = null;
        if (_momentSwitcherRow.Visible)
        {
            _selectedMomentIndex = Math.Clamp(_selectedMomentIndex, 0, momentCount - 1);
            bool multi = momentCount > 1;
            _prevMomentBtn.Visible = multi;
            _nextMomentBtn.Visible = multi;
            if (multi)
            {
                Sts2Theme.StyleButton(_prevMomentBtn, fontSize: Sts2Theme.ScaledFont(13, s), primary: false, padH: Sts2Theme.ScaledInt(10, s, 6), padV: Sts2Theme.ScaledInt(4, s, 3));
                Sts2Theme.StyleButton(_nextMomentBtn, fontSize: Sts2Theme.ScaledFont(13, s), primary: false, padH: Sts2Theme.ScaledInt(10, s, 6), padV: Sts2Theme.ScaledInt(4, s, 3));
            }

            activeMoment = templateMoments[_selectedMomentIndex];
            _momentInfoLbl.Text = FumbleCardFileHelper.FormatMomentSwitcherLabel(activeMoment, _selectedMomentIndex, momentCount);
            Sts2Theme.StyleLabel(_momentInfoLbl, fontSize: Sts2Theme.ScaledFont(13, s), color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        }

        // 3. Interactive Zoomable & Pannable Win-Rate / Blunder Graph (linked directly to active Fumble Cards!)
        WinGraphDataset ds = InteractiveWinGraphMath.BuildDataset(
            payload,
            matchingSummary: GetMatchingLiveSummary(payload),
            partyOverride: _seatParty.Length > 0 ? _seatParty : null,
            activeMomentList: templateMoments);
        _filmRoomGraph.SetDataset(ds, selectedMomentIndex: templateUsesMoment ? _selectedMomentIndex : -1, preserveViewport: preserveGraphViewport);
        if (focusSelectedMoment && templateUsesMoment && activeMoment != null)
        {
            _filmRoomGraph.SetSelectedMomentIndex(_selectedMomentIndex, focusGraph: true);
        }

        // Populate Expanded Moment Inspector strip underneath full-width graph
        UpdateExpandedInspector(activeMoment ?? (templateMoments.Count > 0 ? templateMoments[0] : null), s);

        // 4. Action Buttons (💾 Save PNG Card + 📂 Open Cards Folder)
        int btnFont = Sts2Theme.ScaledFont(13, s);
        int btnPadH = Sts2Theme.ScaledInt(14, s, 10);
        int btnPadV = Sts2Theme.ScaledInt(6, s, 4);
        _savePngBtn.CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(170f, s), Sts2Theme.ScaledPx(34f, s));
        _openFolderBtn.CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(176f, s), Sts2Theme.ScaledPx(34f, s));
        Sts2Theme.StyleButton(_savePngBtn, fontSize: btnFont, textColor: Sts2Theme.GoldText, primary: true, allowFocus: false, padH: btnPadH, padV: btnPadV);
        Sts2Theme.StyleButton(_openFolderBtn, fontSize: btnFont, textColor: Sts2Theme.ParchmentText, primary: false, allowFocus: false, padH: btnPadH, padV: btnPadV);
        Sts2Theme.StyleLabel(_exportToastLbl, fontSize: Sts2Theme.ScaledFont(13, s), color: Sts2Theme.EmeraldOk, bold: true, outlineSize: 1);

        // 5. Live Scaled SubViewport Preview (compact mode only — full-width graph in expanded mode!)
        if (!_chartExpanded)
        {
            UpdatePreviewFrameDimensions(vp);
            RebuildPreviewViewport(payload);
        }
        else
        {
            DisposePreviewViewport();
        }
    }

    private void UpdateExpandedInspector(FumbleMomentCard? m, float s)
    {
        if (!GodotObject.IsInstanceValid(_expandedInspectorBar)) return;
        if (m == null)
        {
            _inspTitleLbl.Text = "Click any blunder or clutch pin above to inspect its Fumble Card details.";
            _inspDeltaLbl.Text = "";
            _inspCompareLbl.Text = "";
            _inspWhyLbl.Text = "";
            return;
        }

        string enc = string.IsNullOrWhiteSpace(m.EncounterName) ? "Spire Combat" : m.EncounterName.Trim();
        string turnTag = m.Turn > 0 ? $" · Turn {m.Turn}" : "";
        _inspTitleLbl.Text = $"Floor {m.Floor} · {FumbleCardFileHelper.FormatRomanAct(m.Act)}{turnTag} · vs. {enc}";

        FumbleDeltaTone tone = m.IsManualClip
            ? FumbleDeltaTone.Neutral
            : FumbleCardFileHelper.ClassifyDeltaTone(m.DeltaPwin);
        Color deltaColor = tone switch
        {
            FumbleDeltaTone.Positive => Sts2Theme.EmeraldOk,
            FumbleDeltaTone.Neutral => Sts2Theme.GoldText,
            _ => new Color(0.918f, 0.431f, 0.396f),
        };
        _inspDeltaLbl.Text = $"{FumbleCardFileHelper.FormatPercent(m.WinProbBefore, 1)} → {FumbleCardFileHelper.FormatPercent(m.WinProbAfter, 1)}  ({FumbleCardFileHelper.FormatSignedPercent(m.DeltaPwin, 1)} ΔP(win))";
        Sts2Theme.StyleLabel(_inspDeltaLbl, fontSize: Sts2Theme.ScaledFont(13, s), color: deltaColor, bold: true, outlineSize: 1);

        string played = string.IsNullOrWhiteSpace(m.PlayedSummary) ? "—" : m.PlayedSummary.Trim();
        string gmPick = string.IsNullOrWhiteSpace(m.GmPickSummary) ? "—" : m.GmPickSummary.Trim();
        _inspCompareLbl.Text = $"✕ Your Play: {played}   |   ★ GM Best: {gmPick}";
        _inspWhyLbl.Text = string.IsNullOrWhiteSpace(m.GroundedWhy) ? "" : $"WHY: {m.GroundedWhy.Trim()}";
        _inspWhyLbl.Visible = !string.IsNullOrWhiteSpace(_inspWhyLbl.Text);
    }

    private static List<FumbleMomentCard> SelectMomentsForTemplate(
        FumbleCardPayload payload,
        FumbleCardTemplate template)
    {
        return payload.SelectMomentsForTemplate(template);
    }

    private void StepMoment(int delta)
    {
        FumbleCardPayload? payload = _activeFilmPayload;
        if (payload == null) return;
        List<FumbleMomentCard> templateMoments = SelectMomentsForTemplate(payload, _selectedTemplate);
        int n = templateMoments.Count;
        if (n <= 1) return;
        _selectedMomentIndex = ((_selectedMomentIndex + delta) % n + n) % n;
        RebuildFilmRoomUi(preserveGraphViewport: true, focusSelectedMoment: true);
    }

    private void UpdatePreviewFrameDimensions(Vector2 vp)
    {
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        float? goButtonsTopY = _lastGameOverButtonsTopY ?? TryGetGameOverButtonsTopY();
        OverlayGraphBudget budget = InteractiveWinGraphMath.ComputeOverlayLayoutBudget(
            vp.X, vp.Y, s, expanded: false, onSuperlativesTab: false, gameOverButtonsTopY: goButtonsTopY);
        (int nativeW, int nativeH) = FumbleCardFileHelper.GetCanvasSize(_selectedTemplate);
        float aspect = nativeW / (float)Math.Max(1, nativeH);

        float maxH = Math.Max(200f, budget.PreviewMaxHeight);
        float maxW = Math.Max(220f, budget.PreviewMaxWidth);

        float targetW = maxW;
        float targetH = targetW / aspect;
        if (targetH > maxH)
        {
            targetH = maxH;
            targetW = targetH * aspect;
        }

        _previewTexRect.CustomMinimumSize = new Vector2(MathF.Round(targetW), MathF.Round(targetH));
    }

    private void RebuildPreviewViewport(FumbleCardPayload payload)
    {
        DisposePreviewViewport();
        try
        {
            _previewViewport = FumbleCardRenderer.CreatePreviewViewport(_selectedTemplate, payload, _selectedMomentIndex);
            _layer.AddChild(_previewViewport);
            _previewViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            _previewTexRect.Texture = _previewViewport.GetTexture();

            // Queue one extra deferred refresh so fonts & layout containers finish resolving on frame 2
            SubViewport capturedVp = _previewViewport;
            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(capturedVp))
                {
                    capturedVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
                }
            }).CallDeferred();
        }
        catch (Exception ex)
        {
            Log.Warn($"[FilmRoom] Live preview render failed: {ex.Message}");
        }
    }

    private void DisposePreviewViewport()
    {
        if (GodotObject.IsInstanceValid(_previewTexRect))
        {
            _previewTexRect.Texture = null;
        }
        if (_previewViewport != null && GodotObject.IsInstanceValid(_previewViewport))
        {
            _previewViewport.GetParent()?.RemoveChild(_previewViewport);
            _previewViewport.QueueFree();
        }
        _previewViewport = null;
    }

    private async void OnSavePngPressed()
    {
        if (_isExporting) return;
        FumbleCardPayload payload = _activeFilmPayload ?? FumbleCardPayload.CreateDemoPayload(isSolo: true, isVictory: false);
        _isExporting = true;
        _savePngBtn.Disabled = true;
        _savePngBtn.Text = "⏳ Rendering PNG…";

        try
        {
            FumbleCardExportResult res = await FumbleCardRenderer.ExportToPngAsync(
                _layer,
                _selectedTemplate,
                payload,
                _selectedMomentIndex);

            if (res.Success)
            {
                ShowToast($"✓ Saved: {res.FileName}", isError: false);
            }
            else
            {
                ShowToast($"✕ Export failed: {res.ErrorMessage}", isError: true);
            }
        }
        catch (Exception ex)
        {
            ShowToast($"✕ Export failed: {ex.Message}", isError: true);
        }
        finally
        {
            _isExporting = false;
            if (GodotObject.IsInstanceValid(_savePngBtn))
            {
                _savePngBtn.Disabled = false;
                _savePngBtn.Text = "💾 Save PNG Card";
            }
        }
    }

    private void OnOpenFolderPressed()
    {
        bool ok = FumbleCardRenderer.OpenExportFolder();
        if (ok)
        {
#if WORKSHOP_BUILD
            ShowToast($"📋 Path copied to clipboard: {FumbleCardRenderer.ResolveExportDirectory()}", isError: false);
#else
            ShowToast($"📂 Opened: {FumbleCardRenderer.ResolveExportDirectory()}", isError: false);
#endif
        }
        else
        {
#if WORKSHOP_BUILD
            ShowToast("✕ Could not copy cards folder path on this platform.", isError: true);
#else
            ShowToast("✕ Could not open cards folder on this platform.", isError: true);
#endif
        }
    }

    private void ShowToast(string message, bool isError)
    {
        if (!GodotObject.IsInstanceValid(_exportToastLbl)) return;
        Vector2 vp = GetViewportSizeSafe();
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        _exportToastLbl.Text = message;
        Sts2Theme.StyleLabel(
            _exportToastLbl,
            fontSize: Sts2Theme.ScaledFont(13, s),
            color: isError ? Sts2Theme.DangerRed : Sts2Theme.EmeraldOk,
            bold: true,
            outlineSize: 1);
        _exportToastLbl.Visible = true;
        _toastExpiresAtMs = Time.GetTicksMsec() + ExportToastDurationMs;
    }

    private void EnsureValidSelectedTemplate()
    {
        FumbleCardPayload payload = _activeFilmPayload ?? FumbleCardPayload.CreateDemoPayload(isSolo: true, isVictory: false);
        IReadOnlyList<FumbleCardTemplate> avail = FumbleCardFileHelper.SelectAvailableTemplates(
            payload.IsSolo,
            payload.IsVictory,
            payload.HasBotReceipts);
        if (avail.Count > 0 && !avail.Contains(_selectedTemplate))
        {
            _selectedTemplate = avail[0];
        }
    }

    private void PresentOverlay()
    {
        _isShowing = true;
        if (GodotObject.IsInstanceValid(_soloFilmBtn))
        {
            _soloFilmBtn.Visible = false;
        }
        Vector2 vp = GetViewportSizeSafe();
        _lastTickMs = Time.GetTicksMsec();
        _shell.ResetEscapeEdge();
        _shell.Show(vp);
        UpdateBodyScrollCap(vp);
        _card.ResetSize();
        PositionCardCentered();
        Callable.From(PositionCardCentered).CallDeferred();
    }

    /// <summary>
    /// Builds a clean fallback <see cref="FumbleCardPayload"/> populated with the real run metadata
    /// from <see cref="SquadSuperlativesSummary"/> whenever <see cref="SetFilmRoomPayload"/> has not
    /// been supplied yet.
    /// </summary>
    private static FumbleCardPayload BuildFallbackPayloadFromSummary(SquadSuperlativesSummary summary)
    {
        bool isSolo = summary.Lineup.Count <= 1;
        FumbleCardPayload payload = FumbleCardPayload.CreateDemoPayload(isSolo: isSolo, isVictory: summary.IsVictory);
        payload.Act = Math.Max(1, summary.Act);
        payload.FinalFloor = Math.Max(1, summary.Floor);
        payload.Ascension = summary.Ascension;
        payload.SquadSize = Math.Max(1, summary.Lineup.Count);

        SquadMemberBadge? host = summary.Lineup.FirstOrDefault(m => !m.IsAi) ?? summary.Lineup.FirstOrDefault();
        if (host != null)
        {
            payload.HostDisplayName = string.IsNullOrWhiteSpace(host.DisplayName) ? "You" : host.DisplayName;
            payload.HostCharacterId = string.IsNullOrWhiteSpace(host.CharacterId) ? "IRONCLAD" : host.CharacterId;
        }

        if (!isSolo && summary.Lineup.Count > 1)
        {
            var seatBars = new List<FumbleWpaBar>(summary.Lineup.Count);
            for (int i = 0; i < summary.Lineup.Count; i++)
            {
                SquadMemberBadge m = summary.Lineup[i];
                SuperlativeAward? award = summary.Awards.FirstOrDefault(a => a.Seat == m.Seat);
                float estDelta = award?.CategoryKey switch
                {
                    "hard_carry" => +0.34f,
                    "guardian_angel" => +0.16f,
                    "biggest_throw" => -0.28f,
                    "biggest_menace" => -0.19f,
                    _ => m.IsAi ? -0.06f : +0.14f,
                };
                seatBars.Add(new FumbleWpaBar
                {
                    Seat = m.Seat,
                    DisplayName = string.IsNullOrWhiteSpace(m.DisplayName) ? $"Seat {m.Seat + 1}" : m.DisplayName,
                    CharacterId = m.CharacterId,
                    IsAi = m.IsAi,
                    WpaDelta = estDelta,
                    GmAgreement = m.IsAi ? 0.68f : 0.88f,
                    RoleSubtitle = award != null ? award.Title : (m.IsAi ? "AI Teammate" : "Host"),
                    SoulTag = m.IsAi ? "AI BOT" : "",
                    WorstCrimeQuote = award != null && !string.IsNullOrWhiteSpace(award.StatText) ? $"\"{award.StatText}\"" : "",
                });
            }
            payload.SeatWpas = seatBars;
        }

        return payload;
    }

    private Vector2 GetViewportSizeSafe() => _shell.GetViewportSize();

    private void PositionCardCentered()
    {
        if (!GodotObject.IsInstanceValid(_card)) return;
        Vector2 vp = GetViewportSizeSafe();
        _lastViewportSize = vp;
        _shell.SyncScrimAndBackButton(vp);
        float? goButtonsTopY = TryGetGameOverButtonsTopY();
        _lastGameOverButtonsTopY = goButtonsTopY;
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);

        // Enforce scroll-cap height before measuring so Defeat Continue / Main Menu buttons stay strictly clear
        float bottomReserve = EndGameRecapReopenHelper.ComputeBottomReserve(vp.Y, s, goButtonsTopY);
        float maxCardH = MathF.Floor(Math.Max(320f, vp.Y - bottomReserve - EndGameRecapReopenHelper.ModalTopSafePx));
        UpdateBodyScrollCap(vp);
        _card.ResetSize();

        Vector2 sz = _card.Size;
        if (sz.X < CardWidth * 0.5f) sz.X = CardWidth;
        if (sz.Y < 260f) sz.Y = Math.Min(470f, maxCardH);
        if (sz.Y > maxCardH)
        {
            sz.Y = maxCardH;
            _card.Size = new Vector2(_card.Size.X > 10f ? _card.Size.X : sz.X, maxCardH);
        }

        (float x, float y) = EndGameRecapReopenHelper.ComputeModalPosition(vp.X, vp.Y, sz.X, sz.Y, s, goButtonsTopY);
        Sts2BackButtonLayout back = Sts2ModalShellLayout.ComputeBackButtonLayout(vp.X, vp.Y);
        var cardRect = new UiRectBounds(x, y, sz.X, sz.Y);
        if (cardRect.OverlapArea(back.HitRect) > 0.1f)
        {
            float clearX = back.HitRect.Right + Sts2ModalShellLayout.MinBackButtonGapPx;
            float maxX = Math.Max(16f, vp.X - sz.X - 16f);
            if (clearX <= maxX) x = clearX;
        }
        _card.Position = new Vector2(x, y);
    }

    private static float? TryGetGameOverButtonsTopY()
    {
        try
        {
            if (NOverlayStack.Instance?.Peek() is not NGameOverScreen go || !GodotObject.IsInstanceValid(go))
            {
                return null;
            }
            float? minY = null;
            void Consider(Control? btn)
            {
                if (btn == null || !GodotObject.IsInstanceValid(btn) || !btn.IsVisibleInTree()) return;
                Rect2 r = Sts2Theme.GetScreenRect(btn);
                if (r.Size.X < 12f || r.Size.Y < 12f) return;
                if (!minY.HasValue || r.Position.Y < minY.Value) minY = r.Position.Y;
            }
            Consider(go._continueButton);
            Consider(go._mainMenuButton);
            return minY;
        }
        catch
        {
            return null;
        }
    }

    private static UiRectBounds? TryGetControlDeckBounds()
    {
        try
        {
            Rect2? raw = AiLobbyOverlay.Instance?.GetSquadCrestRect();
            if (raw is Rect2 r && r.Size.X > 1f && r.Size.Y > 1f)
            {
                return new UiRectBounds(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y);
            }
        }
        catch { }
        return null;
    }

    private static bool NullableFloatDiffers(float? a, float? b, float tol)
    {
        if (!a.HasValue && !b.HasValue) return false;
        if (a.HasValue != b.HasValue) return true;
        return MathF.Abs(a!.Value - b!.Value) > tol;
    }

    // =========================================================================
    //  SUPERLATIVES VIEW HELPERS (Preserved Native Mega Crit Styling)
    // =========================================================================
    private HBoxContainer BuildLineupBadge(SquadMemberBadge member)
    {
        HBoxContainer item = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        item.AddThemeConstantOverride("separation", 6);

        Texture2D? icon = ResolveCharacterIcon(member.Seat, member.CharacterId);
        if (icon != null)
        {
            TextureRect tex = new TextureRect
            {
                Texture = icon,
                CustomMinimumSize = new Vector2(22, 22),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            item.AddChild(tex);
        }

        Color accent = SeatColors.Ui(_seatParty, member.Seat);
        string roleTag = member.IsAi ? "AI" : $"P{member.Seat + 1}";
        string hpTag = member.Alive ? $"{member.Hp}/{member.MaxHp}" : "☠";
        Label lbl = new Label
        {
            Text = $"{member.DisplayName} ({roleTag}) · {hpTag}",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        float s = Sts2Theme.GetEffectiveUiScale(GetViewportSizeSafe(), _cfg);
        Sts2Theme.StyleLabel(lbl, fontSize: Sts2Theme.ScaledFont(13, s), color: member.Alive ? accent : Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        item.AddChild(lbl);
        return item;
    }

    private PanelContainer BuildAwardPlaque(SuperlativeAward award)
    {
        Vector2 vp = GetViewportSizeSafe();
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        float ps = Math.Min(s, 1.15f);
        float? goButtonsTopY = _lastGameOverButtonsTopY ?? TryGetGameOverButtonsTopY();
        OverlayGraphBudget budget = InteractiveWinGraphMath.ComputeOverlayLayoutBudget(
            vp.X, vp.Y, s, expanded: false, onSuperlativesTab: true, gameOverButtonsTopY: goButtonsTopY);
        Color themeAccent = CategoryAccent(award.CategoryKey);
        Color charAccent = SeatColors.Ui(_seatParty, award.Seat);
        Color plaqueTint = Colors.White.Lerp(themeAccent, 0.14f);
        plaqueTint.A = 0.98f;

        PanelContainer plaque = new PanelContainer
        {
            CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(PlaqueWidth, ps), Math.Min(budget.PlaqueMinHeight, PlaqueMinHeight * ps)),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        plaque.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            tint: plaqueTint,
            padH: Sts2Theme.ScaledInt(11, ps, 8),
            padV: Sts2Theme.ScaledInt(6, ps, 5),
            wide: false));

        VBoxContainer box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(3, ps, 2));
        plaque.AddChild(box);

        // Top Ribbon: Award Title + subtle right tagline
        HBoxContainer topRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        topRow.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(6, ps, 4));
        box.AddChild(topRow);

        Label awardTitle = new Label
        {
            Text = award.Title,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(awardTitle, fontSize: Sts2Theme.ScaledFont(14, s), color: themeAccent, bold: true, outlineSize: 2);
        topRow.AddChild(awardTitle);

        if (!string.IsNullOrWhiteSpace(award.Tagline))
        {
            Label tagLbl = new Label
            {
                Text = award.Tagline,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.MarkSubtleHint(tagLbl);
            Sts2Theme.StyleLabel(tagLbl, fontSize: Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
            topRow.AddChild(tagLbl);
        }

        // Main Content Row: Character Portrait + Winner Name & Receipt Stat
        HBoxContainer mainRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        mainRow.AddThemeConstantOverride("separation", 10);
        box.AddChild(mainRow);

        // Framed Portrait
        PanelContainer portraitFrame = new PanelContainer
        {
            CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(44f, ps), Sts2Theme.ScaledPx(44f, ps)),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        portraitFrame.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.ObsidianDeep,
            padH: 3,
            padV: 3));
        mainRow.AddChild(portraitFrame);

        Texture2D? iconTex = ResolveCharacterIcon(award.Seat, award.CharacterId);
        if (iconTex != null)
        {
            TextureRect portrait = new TextureRect
            {
                Texture = iconTex,
                CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(36f, ps), Sts2Theme.ScaledPx(36f, ps)),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            portraitFrame.AddChild(portrait);
        }
        else
        {
            string mono = string.IsNullOrWhiteSpace(award.CharacterId) ? "?" : award.CharacterId.Substring(0, 1);
            Label monoLbl = new Label
            {
                Text = mono,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(36f, ps), Sts2Theme.ScaledPx(36f, ps)),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(monoLbl, fontSize: Sts2Theme.ScaledFont(20, ps), color: charAccent, bold: true, outlineSize: 2);
            portraitFrame.AddChild(monoLbl);
        }

        // Right Column: Winner Name + Character Tag + Stat Receipt + Detail
        VBoxContainer infoCol = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        infoCol.AddThemeConstantOverride("separation", 2);
        mainRow.AddChild(infoCol);

        HBoxContainer nameRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        nameRow.AddThemeConstantOverride("separation", 6);
        infoCol.AddChild(nameRow);

        Label nameLbl = new Label
        {
            Text = award.DisplayName,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(nameLbl, fontSize: Sts2Theme.ScaledFont(16, s), color: Sts2Theme.ParchmentText, bold: true, outlineSize: 2);
        nameRow.AddChild(nameLbl);

        string charTitle = Config.FormatCharTitle(award.CharacterId);
        if (!string.Equals(award.DisplayName, charTitle, StringComparison.OrdinalIgnoreCase))
        {
            Label charLbl = new Label
            {
                Text = $"· {charTitle}",
                VerticalAlignment = VerticalAlignment.Bottom,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(charLbl, fontSize: Sts2Theme.ScaledFont(12, s), color: charAccent, bold: false, outlineSize: 1);
            nameRow.AddChild(charLbl);
        }

        Label statLbl = new Label
        {
            Text = award.StatText,
            CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(340f, s), 0),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(statLbl, fontSize: Sts2Theme.ScaledFont(13, s), color: StatColor(award.CategoryKey), bold: false, outlineSize: 2);
        infoCol.AddChild(statLbl);

        if (!string.IsNullOrWhiteSpace(award.DetailText))
        {
            Label detailLbl = new Label
            {
                Text = award.DetailText,
                CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(340f, s), 0),
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.MarkSubtleHint(detailLbl);
            Sts2Theme.StyleLabel(detailLbl, fontSize: Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
            infoCol.AddChild(detailLbl);
        }

        return plaque;
    }

    /// <summary>Lineup characters placed at their seat index (gaps stay empty) so accents match the run's map pens.</summary>
    private static string[] BuildSeatParty(SquadSuperlativesSummary summary)
    {
        int n = 0;
        foreach (SquadMemberBadge m in summary.Lineup)
        {
            if (m.Seat >= 0 && m.Seat < 16) n = Math.Max(n, m.Seat + 1);
        }
        string[] party = new string[n];
        for (int i = 0; i < n; i++) party[i] = "";
        foreach (SquadMemberBadge m in summary.Lineup)
        {
            if (m.Seat >= 0 && m.Seat < n) party[m.Seat] = m.CharacterId ?? "";
        }
        return party;
    }

    private static Texture2D? ResolveCharacterIcon(int seat, string characterId)
    {
        try
        {
            RunState? run = RunManager.Instance?.State;
            if (run != null && seat >= 0 && seat < run.Players.Count)
            {
                CharacterModel? ch = run.Players[seat].Character;
                if (ch != null && ch.IconTexture != null && GodotObject.IsInstanceValid(ch.IconTexture)
                    && (string.IsNullOrWhiteSpace(characterId)
                        || string.Equals(ch.Id.Entry, characterId, StringComparison.OrdinalIgnoreCase)))
                {
                    return ch.IconTexture;
                }
            }
            if (!string.IsNullOrWhiteSpace(characterId))
            {
                return Sts2Theme.GetCharacterIcon(characterId);
            }
        }
        catch { }
        return null;
    }

    private static void ClearChildren(Node parent)
    {
        foreach (Node child in parent.GetChildren())
        {
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }

    private static Color CategoryAccent(string key) => key switch
    {
        "hard_carry" => Sts2Theme.GoldText,                       // #EFC851 StsColors.gold
        "biggest_throw" => new Color(0.800f, 0.412f, 0.388f),     // #CC6963 weathered crimson
        "guardian_angel" => Sts2Theme.EmeraldOk,                  // #6CA382 dusty sage
        "biggest_menace" => new Color(0.808f, 0.541f, 0.369f),    // #CE8A5E muted ember ochre
        "human_shield" => Sts2Theme.ArcaneTeal,                   // #4D8F94 muted sea-teal
        "card_addict" => new Color(0.651f, 0.518f, 0.729f),       // #A684BA dusty plum
        "unbothered" => new Color(0.518f, 0.678f, 0.553f),        // #84AD8D sage moss
        _ => Sts2Theme.GoldText,
    };

    private static Color StatColor(string key) => key switch
    {
        "biggest_throw" => new Color(0.910f, 0.733f, 0.706f),     // warm weathered rose-cream
        "biggest_menace" => new Color(0.937f, 0.804f, 0.647f),    // warm sand-cream
        "guardian_angel" => new Color(0.769f, 0.878f, 0.812f),    // pale dusty sage
        "unbothered" => new Color(0.788f, 0.882f, 0.804f),        // soft sage-cream
        _ => Sts2Theme.ParchmentText,                             // #FFF6E2 StsColors.cream
    };

#if !WORKSHOP_BUILD
    internal Control? GetCardControlForDevApi() =>
        GodotObject.IsInstanceValid(_card) ? _card : null;

    internal Rect2? GetModalRectForDevApi() =>
        _isShowing && GodotObject.IsInstanceValid(_card) && _card.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_card)
            : null;

    internal Button? GetSuperlativesTabButtonForDevApi() =>
        GodotObject.IsInstanceValid(_superlativesTabBtn) ? _superlativesTabBtn : null;

    internal Button? GetFilmRoomTabButtonForDevApi() =>
        GodotObject.IsInstanceValid(_filmRoomTabBtn) ? _filmRoomTabBtn : null;

    internal string GetActiveTabKeyForDevApi() =>
        _activeTab == RecapOverlayTab.Superlatives ? "superlatives" : "film_room";
#endif
}
