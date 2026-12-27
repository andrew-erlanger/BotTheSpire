using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

namespace BotTheSpire.Ui;

/// <summary>
/// Reusable high-DPI, TradingView-style interactive win-probability &amp; blunder graph widget built
/// exclusively from plain Godot 4 nodes + <see cref="CanvasItem.Draw"/> / <see cref="Control.GuiInput"/>
/// signals (zero Control subclassing, zero P/Invokes, zero Process calls, zero unsafe blocks —
/// 100% Steam Workshop safe).
/// </summary>
public sealed class InteractiveWinGraphControl
{
    private const float PlotPadLeft = 50f;
    private const float PlotPadRight = 18f;
    private const float PlotPadTop = 24f;
    private const float PlotPadBottom = 28f;
    private const float MinimapHeightPx = 38f;
    private const float MinimapPadH = 8f;
    private const float MinimapPadV = 6f;
    private const float DragThresholdPx = 5f;

    // ---- Low-Chroma Authentic Mega Crit Chart Palette ----
    private static readonly Color BgFrame = new Color(0.047f, 0.071f, 0.088f, 0.96f);
    private static readonly Color BgPlotA = new Color(0.055f, 0.082f, 0.102f, 1.00f);
    private static readonly Color BgPlotB = new Color(0.069f, 0.100f, 0.122f, 1.00f);
    private static readonly Color GridLine = new Color(0.84f, 0.86f, 0.82f, 0.085f);
    private static readonly Color MidLine50 = new Color(0.937f, 0.784f, 0.318f, 0.28f);
    private static readonly Color AxisLine = new Color(0.84f, 0.86f, 0.82f, 0.24f);
    private static readonly Color ActSeamColor = new Color(0.722f, 0.604f, 0.353f, 0.22f);
    private static readonly Color SageLine = new Color(0.494f, 0.788f, 0.620f, 1.00f);
    private static readonly Color CrimsonLine = new Color(0.918f, 0.431f, 0.396f, 1.00f);
    private static readonly Color AmberLine = new Color(0.937f, 0.784f, 0.318f, 1.00f);
    private static readonly Color ClipTeal = new Color(0.380f, 0.740f, 0.760f, 1.00f);
    private static readonly Color TextDim = new Color(0.78f, 0.77f, 0.72f, 0.64f);
    private static readonly Color TextCream = Sts2Theme.ParchmentText;
    private static readonly Color TextGold = Sts2Theme.GoldText;
    private static readonly Color CrosshairColor = new Color(0.937f, 0.784f, 0.318f, 0.52f);
    private static readonly Color CurtainColor = new Color(0.02f, 0.03f, 0.04f, 0.62f);

    private readonly PanelContainer _root;
    private readonly VBoxContainer _outerVbox;

    // Toolbar Row 1: Title + Zoom Range Badge + Preset Pills + -/+ + Expand
    private readonly HBoxContainer _toolbarRow;
    private readonly Label _headerLbl;
    private readonly PanelContainer _rangeBadge;
    private readonly Label _rangeLbl;
    private readonly HBoxContainer _presetRow;
    private readonly Dictionary<WinGraphPreset, Button> _presetBtns = new Dictionary<WinGraphPreset, Button>();
    private readonly Button _zoomOutBtn;
    private readonly Button _zoomInBtn;
    private readonly Button _expandBtn;

    // Toolbar Row 2: Co-op Seat Filter Chips (hidden in 1P Solo)
    private readonly HBoxContainer _seatChipRow;

    // Interactive Main Canvas + Floating Tooltip
    private readonly Control _chartCanvas;
    private readonly PanelContainer _tooltipPanel;
    private readonly Label _ttHeaderLbl;
    private readonly HBoxContainer _ttStatRow;
    private readonly Label _ttProbLbl;
    private readonly PanelContainer _ttDeltaBadge;
    private readonly Label _ttDeltaLbl;
    private readonly Label _ttPlayedLbl;
    private readonly Label _ttGmLbl;
    private readonly Label _ttHintLbl;

    // Interactive Bottom Minimap Scrub Bar
    private readonly Control _minimapCanvas;

    private WinGraphDataset _dataset = new WinGraphDataset();
    private WinGraphViewport _viewport = WinGraphViewport.Full;
    private WinGraphViewport _targetViewport = WinGraphViewport.Full;
    private bool _animatingViewport;
    private WinGraphPreset _activePreset = WinGraphPreset.All;
    private int _selectedMomentIndex = -1;
    private int _seatFilter = -1;
    private int _hoveredPointIdx = -1;
    private int _hoveredPinIdx = -1;
    private bool _isExpanded;
    private bool _showExpandButton = true;
    private float _uiScale = 1.0f;

    // Drag / Pan State (Main Chart)
    private bool _chartPointerDown;
    private bool _chartDragging;
    private Vector2 _chartDownPos;
    private double _chartDownViewStart;
    private double _chartDownViewEnd;

    // Drag / Resize State (Minimap)
    private WinGraphMinimapDragMode _minimapDragMode = WinGraphMinimapDragMode.None;
    private float _minimapDownX;
    private double _minimapDownStart;
    private double _minimapDownEnd;

    public Control Root => _root;
    public WinGraphViewport CurrentViewport => _viewport;
    public WinGraphDataset CurrentDataset => _dataset;

    /// <summary>Fired when the user clicks a blunder/clutch pin. Args: <c>(pointIndex, linkedMomentIndex)</c>.</summary>
    public event Action<int, int>? PinSelected;

    /// <summary>Fired when the user clicks the <c>⤢ Expand</c> / <c>⤡ Compact</c> button.</summary>
    public event Action? ExpandToggled;

    public InteractiveWinGraphControl(string titleText = "◈ WIN PROBABILITY TRAJECTORY", bool showExpandButton = true)
    {
        _showExpandButton = showExpandButton;
        Sts2Theme.EnsureFontsLoaded();

        _root = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _root.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            BgFrame,
            Sts2Theme.BrassDim,
            borderW: 1,
            radius: 10,
            padH: 10,
            padV: 8,
            shadowSize: 4));

        _outerVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _outerVbox.AddThemeConstantOverride("separation", 6);
        _root.AddChild(_outerVbox);

        // ---- Toolbar Row 1 ----
        _toolbarRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _toolbarRow.AddThemeConstantOverride("separation", 6);
        _outerVbox.AddChild(_toolbarRow);

        _headerLbl = new Label
        {
            Text = titleText,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_headerLbl, fontSize: 12, color: Sts2Theme.BrassGold, bold: true, outlineSize: 1);
        _toolbarRow.AddChild(_headerLbl);

        _rangeBadge = new PanelContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _rangeBadge.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(Sts2Theme.TinyOctagonDeep, padH: 8, padV: 2));
        _toolbarRow.AddChild(_rangeBadge);

        _rangeLbl = new Label
        {
            Text = "NO DATA",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_rangeLbl, fontSize: 11, color: TextGold, bold: true, outlineSize: 1);
        _rangeBadge.AddChild(_rangeLbl);

        _toolbarRow.AddChild(new Control
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });

        _presetRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _presetRow.AddThemeConstantOverride("separation", 4);
        _toolbarRow.AddChild(_presetRow);

        AddPresetButton(WinGraphPreset.All, "All");
        AddPresetButton(WinGraphPreset.Act1, "Act 1");
        AddPresetButton(WinGraphPreset.Act2, "Act 2");
        AddPresetButton(WinGraphPreset.Act3, "Act 3");
        AddPresetButton(WinGraphPreset.WorstBlunder, "Worst Blunder");
        AddPresetButton(WinGraphPreset.Reset, "Reset");

        _zoomOutBtn = new Button
        {
            Text = "−",
            TooltipText = "Zoom out",
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(28, 24),
        };
        _zoomOutBtn.Pressed += () => StepZoom(InteractiveWinGraphMath.DefaultZoomOutFactor);
        _toolbarRow.AddChild(_zoomOutBtn);

        _zoomInBtn = new Button
        {
            Text = "+",
            TooltipText = "Zoom in",
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(28, 24),
        };
        _zoomInBtn.Pressed += () => StepZoom(InteractiveWinGraphMath.DefaultZoomInFactor);
        _toolbarRow.AddChild(_zoomInBtn);

        _expandBtn = new Button
        {
            Text = "⤢ Expand",
            TooltipText = "Expand interactive chart",
            FocusMode = Control.FocusModeEnum.None,
            Visible = _showExpandButton,
        };
        _expandBtn.Pressed += () => ExpandToggled?.Invoke();
        _toolbarRow.AddChild(_expandBtn);

        // ---- Toolbar Row 2: Co-op Seat Filter Chips ----
        _seatChipRow = new HBoxContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _seatChipRow.AddThemeConstantOverride("separation", 6);
        _outerVbox.AddChild(_seatChipRow);

        // ---- Main Interactive Plot Canvas ----
        _chartCanvas = new Control
        {
            CustomMinimumSize = new Vector2(360f, 240f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipContents = true,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.Cross,
        };
        _chartCanvas.Draw += OnChartDraw;
        _chartCanvas.GuiInput += OnChartGuiInput;
        _chartCanvas.MouseExited += OnChartMouseExited;
        _chartCanvas.Resized += OnChartResized;
        _outerVbox.AddChild(_chartCanvas);

        // Floating Hover Tooltip (sole child of _chartCanvas, so ZIndex = 0 keeps it above OnChartDraw
        // without escaping BotTheSpireOverlayRoot above modals or NGame.Transition).
        _tooltipPanel = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            ZIndex = 0,
        };
        _tooltipPanel.AddThemeStyleboxOverride("panel", Sts2Theme.MakePanelBox(
            new Color(0.062f, 0.094f, 0.118f, 0.97f),
            Sts2Theme.BrassGold,
            borderW: 1,
            radius: 8,
            padH: 10,
            padV: 8,
            shadowSize: 8));
        _chartCanvas.AddChild(_tooltipPanel);

        VBoxContainer ttVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        ttVbox.AddThemeConstantOverride("separation", 3);
        _tooltipPanel.AddChild(ttVbox);

        _ttHeaderLbl = MakeTooltipLabel("", 12, TextGold, bold: true);
        ttVbox.AddChild(_ttHeaderLbl);

        _ttStatRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _ttStatRow.AddThemeConstantOverride("separation", 6);
        ttVbox.AddChild(_ttStatRow);

        _ttProbLbl = MakeTooltipLabel("", 12, TextCream, bold: true);
        _ttStatRow.AddChild(_ttProbLbl);

        _ttDeltaBadge = new PanelContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _ttDeltaBadge.AddThemeStyleboxOverride("panel", MakeDeltaBadgeStyle(0f));
        _ttStatRow.AddChild(_ttDeltaBadge);

        _ttDeltaLbl = MakeTooltipLabel("", 11, TextCream, bold: true);
        _ttDeltaBadge.AddChild(_ttDeltaLbl);

        _ttPlayedLbl = MakeTooltipLabel("", 11, CrimsonLine, bold: false);
        _ttPlayedLbl.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _ttPlayedLbl.CustomMinimumSize = new Vector2(218f, 0f);
        ttVbox.AddChild(_ttPlayedLbl);

        _ttGmLbl = MakeTooltipLabel("", 11, SageLine, bold: false);
        _ttGmLbl.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _ttGmLbl.CustomMinimumSize = new Vector2(218f, 0f);
        ttVbox.AddChild(_ttGmLbl);

        _ttHintLbl = MakeTooltipLabel("Click pin to inspect moment →", 10, TextDim, bold: false);
        ttVbox.AddChild(_ttHintLbl);

        // ---- Bottom Interactive Minimap Scrub Bar ----
        _minimapCanvas = new Control
        {
            CustomMinimumSize = new Vector2(360f, MinimapHeightPx),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipContents = true,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        _minimapCanvas.Draw += OnMinimapDraw;
        _minimapCanvas.GuiInput += OnMinimapGuiInput;
        _minimapCanvas.MouseExited += () =>
        {
            if (_minimapDragMode == WinGraphMinimapDragMode.None && GodotObject.IsInstanceValid(_minimapCanvas))
            {
                _minimapCanvas.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
            }
        };
        _outerVbox.AddChild(_minimapCanvas);

        ApplyUiScale(1.0f);
    }

    public void SetShowExpandButton(bool visible)
    {
        _showExpandButton = visible;
        if (GodotObject.IsInstanceValid(_expandBtn))
        {
            _expandBtn.Visible = visible;
        }
    }

    public void SetExpandedVisual(bool expanded)
    {
        _isExpanded = expanded;
        if (GodotObject.IsInstanceValid(_expandBtn))
        {
            _expandBtn.Text = expanded ? "⤡ Compact" : "⤢ Expand";
            _expandBtn.TooltipText = expanded ? "Return to side-by-side view" : "Expand interactive chart";
            StyleToolbarButtons();
        }
    }

    public void SetChartHeight(float heightPx)
    {
        if (!GodotObject.IsInstanceValid(_chartCanvas)) return;
        float h = Math.Clamp(float.IsFinite(heightPx) ? heightPx : 240f, 140f, 620f);
        _chartCanvas.CustomMinimumSize = new Vector2(320f, MathF.Round(h));
        QueueAllRedraw();
    }

    public void ApplyUiScale(float uiScale)
    {
        _uiScale = float.IsFinite(uiScale) && uiScale > 0f ? Math.Clamp(uiScale, 0.7f, 1.8f) : 1.0f;
        Sts2Theme.StyleLabel(_headerLbl, fontSize: Sts2Theme.ScaledFont(12, _uiScale), color: Sts2Theme.BrassGold, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_rangeLbl, fontSize: Sts2Theme.ScaledFont(11, _uiScale), color: TextGold, bold: true, outlineSize: 1);
        StyleToolbarButtons();
        RebuildSeatFilterChips();
        QueueAllRedraw();
    }

    public void SetDataset(WinGraphDataset? dataset, int selectedMomentIndex = -1, bool preserveViewport = false)
    {
        _dataset = dataset ?? new WinGraphDataset();
        _selectedMomentIndex = selectedMomentIndex;
        _hoveredPointIdx = -1;
        _hoveredPinIdx = -1;
        _tooltipPanel.Visible = false;

        if (_dataset.IsSolo || _seatFilter >= _dataset.Seats.Count)
        {
            _seatFilter = -1;
        }

        if (!preserveViewport || _dataset.Points.Count <= 3)
        {
            _viewport = WinGraphViewport.Full;
            _targetViewport = WinGraphViewport.Full;
            _animatingViewport = false;
            _activePreset = WinGraphPreset.All;
        }
        else
        {
            double minSpan = InteractiveWinGraphMath.ComputeMinSpan(_dataset.Points.Count);
            if (_viewport.Span < minSpan)
            {
                _viewport = InteractiveWinGraphMath.CenterOnNormalizedX(new WinGraphViewport(0, minSpan), (_viewport.Start + _viewport.End) * 0.5);
                _targetViewport = _viewport;
            }
        }

        RebuildSeatFilterChips();
        UpdateRangeBadge();
        StyleToolbarButtons();
        QueueAllRedraw();
    }

    public void SetSelectedMomentIndex(int momentIndex, bool focusGraph = true)
    {
        _selectedMomentIndex = momentIndex;
        if (focusGraph && momentIndex >= 0)
        {
            int ptIdx = FindPointIndexByMoment(momentIndex);
            if (ptIdx >= 0)
            {
                WinGraphViewport focused = InteractiveWinGraphMath.ComputeFocusViewport(_dataset, ptIdx, preferredSpan: 0.30);
                if (!focused.IsFull)
                {
                    _activePreset = WinGraphPreset.Reset; // custom zoom
                    SetTargetViewport(focused, animate: true);
                }
            }
        }
        QueueAllRedraw();
    }

    public void FocusFloor(int floor, bool animate = true)
    {
        if (_dataset.Points.Count <= 3) return;
        WinGraphViewport target = InteractiveWinGraphMath.ComputeFocusViewportForFloor(_dataset, floor, windowFloors: 10.0);
        SetTargetViewport(target, animate);
        QueueAllRedraw();
    }

    public void ApplyPreset(WinGraphPreset preset, bool animate = true)
    {
        WinGraphViewport target = InteractiveWinGraphMath.ComputePresetViewport(_dataset, preset);
        _activePreset = preset == WinGraphPreset.Reset ? WinGraphPreset.All : preset;
        SetTargetViewport(target, animate);
        StyleToolbarButtons();
        QueueAllRedraw();
    }

    public void ResetView(bool animate = false) => ApplyPreset(WinGraphPreset.All, animate);

    /// <summary>Advances smooth zoom/pan transition animation (no-op when idle).</summary>
    public void Tick(double dtSeconds)
    {
        if (!_animatingViewport) return;
        WinGraphViewport next = InteractiveWinGraphMath.LerpViewport(_viewport, _targetViewport, dtSeconds);
        _viewport = next;
        if (_viewport.Equals(_targetViewport))
        {
            _viewport = _targetViewport;
            _animatingViewport = false;
        }
        UpdateRangeBadge();
        if (_hoveredPointIdx >= 0)
        {
            UpdateTooltipPositionAndContent(_hoveredPointIdx);
        }
        QueueAllRedraw();
    }

    // =========================================================================
    //  TOOLBAR & SEAT FILTER CHIPS
    // =========================================================================
    private void AddPresetButton(WinGraphPreset preset, string label)
    {
        var btn = new Button
        {
            Text = label,
            FocusMode = Control.FocusModeEnum.None,
        };
        btn.Pressed += () => ApplyPreset(preset, animate: true);
        _presetRow.AddChild(btn);
        _presetBtns[preset] = btn;
    }

    private void StyleToolbarButtons()
    {
        int font = Sts2Theme.ScaledFont(11, _uiScale, allowSubtleSmall: true);
        int padH = Sts2Theme.ScaledInt(9, _uiScale, 7);
        int padV = Sts2Theme.ScaledInt(3, _uiScale, 2);

        foreach (var kv in _presetBtns)
        {
            WinGraphPreset preset = kv.Key;
            Button btn = kv.Value;
            bool hasData = InteractiveWinGraphMath.PresetHasData(_dataset, preset);
            bool selected = preset == _activePreset && preset != WinGraphPreset.Reset;
            btn.Disabled = !hasData && preset != WinGraphPreset.Reset && preset != WinGraphPreset.All;
            Sts2Theme.StyleButton(
                btn,
                fontSize: font,
                textColor: selected ? TextGold : (btn.Disabled ? TextDim : TextCream),
                primary: selected,
                danger: preset == WinGraphPreset.WorstBlunder && hasData && !selected,
                allowFocus: false,
                padH: padH,
                padV: padV,
                iconCompact: true);
        }

        _zoomOutBtn.CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(28f, _uiScale), Sts2Theme.ScaledPx(24f, _uiScale));
        _zoomInBtn.CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(28f, _uiScale), Sts2Theme.ScaledPx(24f, _uiScale));
        Sts2Theme.StyleButton(_zoomOutBtn, fontSize: Sts2Theme.ScaledFont(13, _uiScale), primary: false, padH: 5, padV: 2, iconCompact: true);
        Sts2Theme.StyleButton(_zoomInBtn, fontSize: Sts2Theme.ScaledFont(13, _uiScale), primary: false, padH: 5, padV: 2, iconCompact: true);

        if (_showExpandButton)
        {
            Sts2Theme.StyleButton(
                _expandBtn,
                fontSize: font,
                textColor: _isExpanded ? TextGold : TextCream,
                primary: _isExpanded,
                allowFocus: false,
                padH: padH,
                padV: padV,
                iconCompact: true);
        }
    }

    private void RebuildSeatFilterChips()
    {
        if (!GodotObject.IsInstanceValid(_seatChipRow)) return;
        foreach (Node child in _seatChipRow.GetChildren())
        {
            _seatChipRow.RemoveChild(child);
            child.QueueFree();
        }

        if (_dataset.IsSolo || _dataset.Seats.Count <= 1)
        {
            _seatChipRow.Visible = false;
            return;
        }

        _seatChipRow.Visible = true;
        int font = Sts2Theme.ScaledFont(11, _uiScale, allowSubtleSmall: true);

        Label filterLbl = new Label
        {
            Text = "SEATS:",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(filterLbl, fontSize: font, color: TextDim, bold: true, outlineSize: 0);
        _seatChipRow.AddChild(filterLbl);

        var allBtn = new Button
        {
            Text = "All Seats",
            FocusMode = Control.FocusModeEnum.None,
        };
        bool allSel = _seatFilter < 0;
        Sts2Theme.StyleButton(allBtn, fontSize: font, textColor: allSel ? TextGold : TextCream, primary: allSel, padH: 8, padV: 2, iconCompact: true);
        allBtn.Pressed += () =>
        {
            _seatFilter = -1;
            RebuildSeatFilterChips();
            QueueAllRedraw();
        };
        _seatChipRow.AddChild(allBtn);

        for (int i = 0; i < _dataset.Seats.Count; i++)
        {
            WinGraphSeatSeries s = _dataset.Seats[i];
            int capturedSeat = s.Seat;
            bool selected = _seatFilter == capturedSeat;
            Color seatCol = SeatColors.ToGodot(s.ColorRgb);
            string wpaStr = MathF.Abs(s.WpaDelta) > 0.004f
                ? $" ({FumbleCardFileHelper.FormatSignedPercent(s.WpaDelta, 0)})"
                : (s.PinCount > 0 ? $" · {s.PinCount}" : "");

            string shortName = s.DisplayName.Length > 14 ? s.DisplayName.Substring(0, 13).TrimEnd() + "…" : s.DisplayName;
            var chip = new Button
            {
                Text = $"● {shortName}{wpaStr}",
                FocusMode = Control.FocusModeEnum.None,
            };
            Sts2Theme.StyleButton(
                chip,
                fontSize: font,
                textColor: selected ? seatCol : seatCol.Lerp(TextCream, 0.35f),
                primary: selected,
                padH: 8,
                padV: 2,
                iconCompact: true);
            chip.Pressed += () =>
            {
                _seatFilter = _seatFilter == capturedSeat ? -1 : capturedSeat;
                RebuildSeatFilterChips();
                QueueAllRedraw();
            };
            _seatChipRow.AddChild(chip);
        }
    }

    private void StepZoom(double factor)
    {
        if (_dataset.Points.Count <= 3) return;
        double minSpan = InteractiveWinGraphMath.ComputeMinSpan(_dataset.Points.Count);
        WinGraphViewport next = InteractiveWinGraphMath.ZoomAtNormalizedX(_targetViewport, 0.5, factor, minSpan);
        _activePreset = next.IsFull ? WinGraphPreset.All : WinGraphPreset.Reset;
        SetTargetViewport(next, animate: true);
        StyleToolbarButtons();
    }

    private void SetTargetViewport(WinGraphViewport target, bool animate)
    {
        _targetViewport = target;
        if (!animate)
        {
            _viewport = target;
            _animatingViewport = false;
            UpdateRangeBadge();
            QueueAllRedraw();
        }
        else
        {
            _animatingViewport = !_viewport.Equals(_targetViewport);
            if (!_animatingViewport)
            {
                UpdateRangeBadge();
            }
        }
    }

    private void UpdateRangeBadge()
    {
        if (GodotObject.IsInstanceValid(_rangeLbl))
        {
            _rangeLbl.Text = InteractiveWinGraphMath.FormatZoomBadge(_dataset, _viewport);
        }
    }

    // =========================================================================
    //  INPUT HANDLING — MAIN CHART (Wheel, Pinch, Pan, Click Pin, Double-Click)
    // =========================================================================
    private void OnChartGuiInput(InputEvent ev)
    {
        if (!GodotObject.IsInstanceValid(_chartCanvas)) return;
        WinGraphRect plot = GetPlotRect();

        if (ev is InputEventMagnifyGesture mag && _dataset.Points.Count > 3)
        {
            double factor = 1.0 / Math.Clamp(mag.Factor, 0.5f, 2.0f);
            ApplyCursorZoom(mag.Position.X, factor, plot);
            _chartCanvas.AcceptEvent();
            return;
        }

        if (ev is InputEventPanGesture pan && _dataset.Points.Count > 3 && !_viewport.IsFull)
        {
            double delta = pan.Delta.X * 0.025 * _viewport.Span;
            _animatingViewport = false;
            _viewport = InteractiveWinGraphMath.PanByDeltaNormalized(_viewport, delta);
            _targetViewport = _viewport;
            _activePreset = WinGraphPreset.Reset;
            UpdateRangeBadge();
            QueueAllRedraw();
            _chartCanvas.AcceptEvent();
            return;
        }

        if (ev is InputEventMouseButton mb)
        {
            if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelUp)
            {
                if (_dataset.Points.Count > 3)
                {
                    ApplyCursorZoom(mb.Position.X, InteractiveWinGraphMath.DefaultZoomInFactor, plot);
                    _chartCanvas.AcceptEvent();
                }
                return;
            }
            if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelDown)
            {
                if (_dataset.Points.Count > 3)
                {
                    ApplyCursorZoom(mb.Position.X, InteractiveWinGraphMath.DefaultZoomOutFactor, plot);
                    _chartCanvas.AcceptEvent();
                }
                return;
            }
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    if (mb.DoubleClick && _dataset.Points.Count > 3)
                    {
                        if (_viewport.IsFull)
                        {
                            double cursorNorm = InteractiveWinGraphMath.PixelXToDataNorm(mb.Position.X, _viewport, plot);
                            WinGraphViewport zoom = InteractiveWinGraphMath.CenterOnNormalizedX(
                                new WinGraphViewport(0.0, Math.Clamp(InteractiveWinGraphMath.ComputeMinSpan(_dataset.Points.Count) * 1.4, 0.16, 0.35)),
                                cursorNorm);
                            _activePreset = WinGraphPreset.Reset;
                            SetTargetViewport(zoom, animate: true);
                        }
                        else
                        {
                            ApplyPreset(WinGraphPreset.All, animate: true);
                        }
                        StyleToolbarButtons();
                        _chartCanvas.AcceptEvent();
                        return;
                    }

                    _chartPointerDown = true;
                    _chartDragging = false;
                    _chartDownPos = mb.Position;
                    _chartDownViewStart = _viewport.Start;
                    _chartDownViewEnd = _viewport.End;
                }
                else if (_chartPointerDown)
                {
                    bool wasDrag = _chartDragging;
                    _chartPointerDown = false;
                    _chartDragging = false;
                    _chartCanvas.MouseDefaultCursorShape = _hoveredPinIdx >= 0
                        ? Control.CursorShape.PointingHand
                        : Control.CursorShape.Cross;

                    if (!wasDrag)
                    {
                        int hitPin = InteractiveWinGraphMath.HitTestPinIndex(
                            _dataset, _viewport, plot, mb.Position.X, mb.Position.Y, hitRadiusPx: 16f, seatFilter: _seatFilter);
                        if (hitPin >= 0)
                        {
                            WinGraphPoint pt = _dataset.Points[hitPin];
                            if (pt.LinkedMomentIndex >= 0)
                            {
                                _selectedMomentIndex = pt.LinkedMomentIndex;
                            }
                            PinSelected?.Invoke(hitPin, pt.LinkedMomentIndex);
                            QueueAllRedraw();
                        }
                    }
                }
                _chartCanvas.AcceptEvent();
                return;
            }
        }

        if (ev is InputEventMouseMotion mm)
        {
            if (_chartPointerDown && _dataset.Points.Count > 3)
            {
                float dist = mm.Position.DistanceTo(_chartDownPos);
                if (!_chartDragging && dist >= DragThresholdPx)
                {
                    _chartDragging = true;
                    _chartCanvas.MouseDefaultCursorShape = Control.CursorShape.Move;
                }

                if (_chartDragging && plot.Width > 1f)
                {
                    double downSpan = _chartDownViewEnd - _chartDownViewStart;
                    double dxNorm = -(mm.Position.X - _chartDownPos.X) / plot.Width * downSpan;
                    _animatingViewport = false;
                    _viewport = InteractiveWinGraphMath.PanByDeltaNormalized(
                        new WinGraphViewport(_chartDownViewStart, _chartDownViewEnd),
                        dxNorm);
                    _targetViewport = _viewport;
                    _activePreset = _viewport.IsFull ? WinGraphPreset.All : WinGraphPreset.Reset;
                    _tooltipPanel.Visible = false;
                    UpdateRangeBadge();
                    StyleToolbarButtons();
                    QueueAllRedraw();
                    _chartCanvas.AcceptEvent();
                    return;
                }
            }

            UpdateHover(mm.Position, plot);
        }
    }

    private void ApplyCursorZoom(float cursorX, double factor, WinGraphRect plot)
    {
        double anchorInView = plot.Width > 1f
            ? Math.Clamp((cursorX - plot.X) / plot.Width, 0.0, 1.0)
            : 0.5;
        double minSpan = InteractiveWinGraphMath.ComputeMinSpan(_dataset.Points.Count);
        _animatingViewport = false;
        _viewport = InteractiveWinGraphMath.ZoomAtNormalizedX(_viewport, anchorInView, factor, minSpan);
        _targetViewport = _viewport;
        _activePreset = _viewport.IsFull ? WinGraphPreset.All : WinGraphPreset.Reset;
        UpdateRangeBadge();
        StyleToolbarButtons();
        if (_hoveredPointIdx >= 0)
        {
            UpdateTooltipPositionAndContent(_hoveredPointIdx);
        }
        QueueAllRedraw();
    }

    private void UpdateHover(Vector2 mousePos, WinGraphRect plot)
    {
        if (_dataset.Points.Count == 0 || mousePos.X < plot.X - 6f || mousePos.X > plot.Right + 6f)
        {
            ClearHover();
            return;
        }

        int pinIdx = InteractiveWinGraphMath.HitTestPinIndex(
            _dataset, _viewport, plot, mousePos.X, mousePos.Y, hitRadiusPx: 16f, seatFilter: _seatFilter);
        int nearestIdx = pinIdx >= 0
            ? pinIdx
            : InteractiveWinGraphMath.FindNearestPointIndex(_dataset, _viewport, plot, mousePos.X, mousePos.Y, maxHorizontalSnapPx: 140f);

        _hoveredPinIdx = pinIdx;
        if (!_chartDragging)
        {
            _chartCanvas.MouseDefaultCursorShape = pinIdx >= 0
                ? Control.CursorShape.PointingHand
                : Control.CursorShape.Cross;
        }

        if (nearestIdx != _hoveredPointIdx)
        {
            _hoveredPointIdx = nearestIdx;
            if (_hoveredPointIdx >= 0)
            {
                UpdateTooltipPositionAndContent(_hoveredPointIdx);
            }
            else
            {
                _tooltipPanel.Visible = false;
            }
            _chartCanvas.QueueRedraw();
        }
        else if (_hoveredPointIdx >= 0)
        {
            UpdateTooltipPositionAndContent(_hoveredPointIdx);
        }
    }

    private void ClearHover()
    {
        bool changed = _hoveredPointIdx >= 0 || _hoveredPinIdx >= 0 || _tooltipPanel.Visible;
        _hoveredPointIdx = -1;
        _hoveredPinIdx = -1;
        _tooltipPanel.Visible = false;
        if (changed && GodotObject.IsInstanceValid(_chartCanvas))
        {
            _chartCanvas.QueueRedraw();
        }
    }

    private void OnChartMouseExited()
    {
        if (!_chartDragging)
        {
            ClearHover();
        }
    }

    private void OnChartResized()
    {
        if (_hoveredPointIdx >= 0)
        {
            UpdateTooltipPositionAndContent(_hoveredPointIdx);
        }
        QueueAllRedraw();
    }

    // =========================================================================
    //  INPUT HANDLING — MINIMAP SCRUB BAR
    // =========================================================================
    private void OnMinimapGuiInput(InputEvent ev)
    {
        if (_dataset.Points.Count <= 3 || !GodotObject.IsInstanceValid(_minimapCanvas)) return;
        float barX = MinimapPadH;
        float barW = Math.Max(10f, _minimapCanvas.Size.X - MinimapPadH * 2f);
        double minSpan = InteractiveWinGraphMath.ComputeMinSpan(_dataset.Points.Count);

        if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                WinGraphMinimapDragMode mode = InteractiveWinGraphMath.HitTestMinimapMode(mb.Position.X, barX, barW, _viewport);
                _minimapDragMode = mode;
                _minimapDownX = mb.Position.X;
                _minimapDownStart = _viewport.Start;
                _minimapDownEnd = _viewport.End;

                if (mode == WinGraphMinimapDragMode.JumpToClick)
                {
                    double targetCenter = Math.Clamp((mb.Position.X - barX) / barW, 0.0, 1.0);
                    WinGraphViewport jumped = _viewport.IsFull
                        ? InteractiveWinGraphMath.CenterOnNormalizedX(new WinGraphViewport(0.0, Math.Clamp(minSpan * 1.4, 0.18, 0.36)), targetCenter)
                        : InteractiveWinGraphMath.CenterOnNormalizedX(_viewport, targetCenter);
                    _activePreset = WinGraphPreset.Reset;
                    _minimapDragMode = WinGraphMinimapDragMode.MoveWindow;
                    _minimapDownStart = jumped.Start;
                    _minimapDownEnd = jumped.End;
                    SetTargetViewport(jumped, animate: false);
                    StyleToolbarButtons();
                }
                _minimapCanvas.AcceptEvent();
            }
            else
            {
                _minimapDragMode = WinGraphMinimapDragMode.None;
                _minimapCanvas.AcceptEvent();
            }
            return;
        }

        if (ev is InputEventMouseMotion mm)
        {
            if (_minimapDragMode == WinGraphMinimapDragMode.None)
            {
                WinGraphMinimapDragMode hoverMode = InteractiveWinGraphMath.HitTestMinimapMode(mm.Position.X, barX, barW, _viewport);
                _minimapCanvas.MouseDefaultCursorShape = hoverMode switch
                {
                    WinGraphMinimapDragMode.ResizeLeft => Control.CursorShape.Hsize,
                    WinGraphMinimapDragMode.ResizeRight => Control.CursorShape.Hsize,
                    WinGraphMinimapDragMode.MoveWindow => Control.CursorShape.Move,
                    _ => Control.CursorShape.PointingHand,
                };
                return;
            }

            double deltaNorm = (mm.Position.X - _minimapDownX) / barW;
            _animatingViewport = false;
            if (_minimapDragMode == WinGraphMinimapDragMode.MoveWindow)
            {
                _viewport = InteractiveWinGraphMath.PanByDeltaNormalized(
                    new WinGraphViewport(_minimapDownStart, _minimapDownEnd),
                    deltaNorm);
            }
            else if (_minimapDragMode == WinGraphMinimapDragMode.ResizeLeft)
            {
                _viewport = InteractiveWinGraphMath.SetViewportFromMinimapBounds(
                    _minimapDownStart + deltaNorm,
                    _minimapDownEnd,
                    minSpan,
                    anchorRight: true);
            }
            else if (_minimapDragMode == WinGraphMinimapDragMode.ResizeRight)
            {
                _viewport = InteractiveWinGraphMath.SetViewportFromMinimapBounds(
                    _minimapDownStart,
                    _minimapDownEnd + deltaNorm,
                    minSpan,
                    anchorRight: false);
            }

            _targetViewport = _viewport;
            _activePreset = _viewport.IsFull ? WinGraphPreset.All : WinGraphPreset.Reset;
            UpdateRangeBadge();
            StyleToolbarButtons();
            QueueAllRedraw();
            _minimapCanvas.AcceptEvent();
        }
    }

    // =========================================================================
    //  HIGH-DPI VECTOR DRAWING — MAIN CHART
    // =========================================================================
    private void OnChartDraw()
    {
        if (!GodotObject.IsInstanceValid(_chartCanvas)) return;
        Vector2 size = _chartCanvas.Size;
        if (size.X < 60f || size.Y < 60f) return;

        WinGraphRect plot = GetPlotRect();
        Font? font = Sts2Theme.BodyFont;
        Font? boldFont = Sts2Theme.BoldFont ?? font;

        // Base background
        _chartCanvas.DrawRect(new Rect2(Vector2.Zero, size), BgPlotA);

        // Act I / II / III subtle vertical bands
        for (int i = 0; i < _dataset.ActSpans.Count; i++)
        {
            WinGraphActSpan act = _dataset.ActSpans[i];
            float x0 = InteractiveWinGraphMath.ProjectPoint(act.StartNorm, 0.5f, _viewport, plot).X;
            float x1 = InteractiveWinGraphMath.ProjectPoint(act.EndNorm, 0.5f, _viewport, plot).X;
            float cx0 = Math.Max(plot.X, x0);
            float cx1 = Math.Min(plot.Right, x1);
            if (cx1 <= cx0 + 1f) continue;

            if (act.Act % 2 == 0)
            {
                _chartCanvas.DrawRect(new Rect2(cx0, plot.Y, cx1 - cx0, plot.Height), BgPlotB);
            }
            if (i > 0 && x0 > plot.X + 2f && x0 < plot.Right - 2f)
            {
                DrawDashed(_chartCanvas, new Vector2(x0, plot.Y), new Vector2(x0, plot.Bottom), ActSeamColor, 1f, 4f, 4f);
            }
            if (font != null && cx1 - cx0 >= 44f)
            {
                float lx = (cx0 + cx1) * 0.5f - 18f;
                _chartCanvas.DrawString(boldFont ?? font, new Vector2(lx, plot.Y - 7f), act.Label, HorizontalAlignment.Left, -1f, 10, new Color(0.84f, 0.72f, 0.44f, act.HasData ? 0.62f : 0.25f));
            }
        }

        // Horizontal gridlines (0%, 25%, 50%, 75%, 100%)
        for (int i = 0; i <= 4; i++)
        {
            float frac = i * 0.25f;
            float y = plot.Y + plot.Height * (1f - frac);
            if (i == 2)
            {
                DrawDashed(_chartCanvas, new Vector2(plot.X, y), new Vector2(plot.Right, y), MidLine50, 1.2f, 6f, 5f);
            }
            else
            {
                _chartCanvas.DrawLine(new Vector2(plot.X, y), new Vector2(plot.Right, y), i == 0 ? AxisLine : GridLine, 1f);
            }

            if (font != null)
            {
                string pctTxt = $"{(int)(frac * 100)}%";
                Color lblCol = i == 2 ? new Color(TextGold.R, TextGold.G, TextGold.B, 0.72f) : TextDim;
                _chartCanvas.DrawString(font, new Vector2(6f, y + 4f), pctTxt, HorizontalAlignment.Right, PlotPadLeft - 12f, 10, lblCol);
            }
        }

        // Vertical floor grid ticks (adaptive density based on zoom!)
        List<WinGraphTick> ticks = InteractiveWinGraphMath.ComputeNiceXGridTicks(_dataset, _viewport, maxTicks: Math.Max(4, (int)(plot.Width / 85f)));
        for (int i = 0; i < ticks.Count; i++)
        {
            float x = InteractiveWinGraphMath.ProjectPoint(ticks[i].DataNorm, 0.5f, _viewport, plot).X;
            if (x < plot.X - 1f || x > plot.Right + 1f) continue;
            _chartCanvas.DrawLine(new Vector2(x, plot.Y), new Vector2(x, plot.Bottom), new Color(0.84f, 0.86f, 0.82f, 0.045f), 1f);
            if (font != null)
            {
                _chartCanvas.DrawString(font, new Vector2(x - 16f, plot.Bottom + 16f), ticks[i].Label, HorizontalAlignment.Center, 32f, 10, TextDim);
            }
        }

        // Plot border frame
        _chartCanvas.DrawRect(new Rect2(plot.X, plot.Y, plot.Width, plot.Height), AxisLine, filled: false, width: 1f);

        // Empty or 1-point graceful state
        if (_dataset.Points.Count == 0)
        {
            if (font != null)
            {
                _chartCanvas.DrawString(
                    font,
                    new Vector2(plot.X, plot.Y + plot.Height * 0.5f),
                    "No win-probability telemetry recorded for this run yet.",
                    HorizontalAlignment.Center,
                    plot.Width,
                    13,
                    TextDim);
            }
            return;
        }

        // Project all points (draw slightly beyond edges so lines clip seamlessly at plot border!)
        int n = _dataset.Points.Count;
        var screenPts = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            (float px, float py) = InteractiveWinGraphMath.ProjectPoint(_dataset.Points[i].DataNorm, _dataset.Points[i].WinProbAfter, _viewport, plot);
            screenPts[i] = new Vector2(px, py);
        }

        // Area fill under visible curve segments (clipped strictly to plotRect!)
        if (n >= 2)
        {
            float baseY = plot.Bottom;
            for (int i = 0; i < n - 1; i++)
            {
                Vector2 a = screenPts[i];
                Vector2 b = screenPts[i + 1];
                if (b.X < plot.X - 4f || a.X > plot.Right + 4f) continue;

                // Clip segment horizontally to [plot.X, plot.Right]
                if (!ClipSegmentToPlotX(ref a, ref b, plot.X, plot.Right)) continue;

                Color segCol = SegmentColor(_dataset.Points[i + 1]);
                float avgP = (a.Y + b.Y) * 0.5f;
                float midY = plot.Y + plot.Height * 0.5f;
                Color fillCol = avgP > midY + 10f && _dataset.Points[i + 1].DeltaPwin < -0.05f
                    ? new Color(CrimsonLine.R, CrimsonLine.G, CrimsonLine.B, 0.14f)
                    : new Color(segCol.R, segCol.G, segCol.B, 0.12f);

                Vector2[] quad = { a, b, new Vector2(b.X, baseY), new Vector2(a.X, baseY) };
                _chartCanvas.DrawColoredPolygon(quad, fillCol);
            }

            // Dual-pass glowing antialiased curve strokes
            for (int i = 0; i < n - 1; i++)
            {
                Vector2 a = screenPts[i];
                Vector2 b = screenPts[i + 1];
                if (!ClipSegmentToPlotX(ref a, ref b, plot.X, plot.Right)) continue;

                WinGraphPoint nextPt = _dataset.Points[i + 1];
                Color segCol = SegmentColor(nextPt);
                bool isCliff = nextPt.Kind == WinGraphPointKind.Fumble || nextPt.Kind == WinGraphPointKind.BotThrow || nextPt.DeltaPwin <= InteractiveWinGraphMath.SteepDropThreshold;

                _chartCanvas.DrawLine(a, b, new Color(segCol.R, segCol.G, segCol.B, 0.22f), isCliff ? 8f : 6f, antialiased: true);
                _chartCanvas.DrawLine(a, b, segCol, isCliff ? 3.2f : 2.5f, antialiased: true);
            }
        }

        // Small decision nodes when zoomed in so individual turns feel super tactile!
        int visibleCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (screenPts[i].X >= plot.X && screenPts[i].X <= plot.Right) visibleCount++;
        }
        bool showDetailDots = n == 1 || visibleCount <= 34 || _viewport.Span <= 0.55;
        if (showDetailDots)
        {
            for (int i = 0; i < n; i++)
            {
                if (_dataset.Points[i].IsNotablePin) continue;
                Vector2 p = screenPts[i];
                if (p.X < plot.X - 2f || p.X > plot.Right + 2f) continue;
                _chartCanvas.DrawCircle(p, 3.2f, BgPlotA);
                _chartCanvas.DrawArc(p, 3.2f, 0f, MathF.Tau, 12, new Color(SageLine.R, SageLine.G, SageLine.B, 0.72f), 1.4f, antialiased: true);
            }
        }

        // Draw notable Blunder / Bot Throw / Clutch / Manual Clip pins + non-overlapping compact callouts
        var placedLabels = new List<Rect2>(8);
        int maxCallouts = _viewport.Span < 0.55 ? 6 : 3;
        int calloutsDrawn = 0;
        for (int i = 0; i < n; i++)
        {
            WinGraphPoint pt = _dataset.Points[i];
            if (!pt.IsNotablePin && pt.Kind != WinGraphPointKind.Victory && pt.Kind != WinGraphPointKind.Defeat) continue;
            Vector2 p = screenPts[i];
            if (p.X < plot.X - 4f || p.X > plot.Right + 4f) continue;

            bool matchesFilter = InteractiveWinGraphMath.MatchesSeatFilter(pt, _seatFilter);
            bool isSelected = _selectedMomentIndex >= 0 && pt.LinkedMomentIndex == _selectedMomentIndex;
            bool isHovered = i == _hoveredPinIdx;

            Color pinCol = ResolvePinColor(pt);
            float alpha = matchesFilter || isSelected ? 1.0f : 0.25f;

            // Selected pin vertical guide beam
            if (isSelected)
            {
                DrawDashed(_chartCanvas, new Vector2(p.X, plot.Y), new Vector2(p.X, plot.Bottom), new Color(TextGold.R, TextGold.G, TextGold.B, 0.45f), 1.5f, 4f, 4f);
                _chartCanvas.DrawArc(p, 13.5f, 0f, MathF.Tau, 24, TextGold, 2.0f, antialiased: true);
            }

            float haloR = isHovered || isSelected ? 10.5f : 8.5f;
            _chartCanvas.DrawCircle(p, haloR, new Color(pinCol.R, pinCol.G, pinCol.B, 0.28f * alpha));

            if (pt.Kind == WinGraphPointKind.Clutch)
            {
                // Crisp 4-point diamond/star for clutch plays
                DrawDiamond(_chartCanvas, p, isHovered ? 7.5f : 6.2f, BgPlotA, new Color(pinCol.R, pinCol.G, pinCol.B, alpha), 2.2f);
            }
            else if (pt.Kind == WinGraphPointKind.ManualClip)
            {
                DrawDiamond(_chartCanvas, p, isHovered ? 7.2f : 5.8f, new Color(ClipTeal.R, ClipTeal.G, ClipTeal.B, 0.25f * alpha), new Color(ClipTeal.R, ClipTeal.G, ClipTeal.B, alpha), 2.2f);
            }
            else
            {
                _chartCanvas.DrawCircle(p, isHovered ? 6.2f : 5.0f, BgPlotA);
                _chartCanvas.DrawArc(p, isHovered ? 6.2f : 5.0f, 0f, MathF.Tau, 18, new Color(pinCol.R, pinCol.G, pinCol.B, alpha), 2.4f, antialiased: true);
                if (pt.ActorSeat >= 0 && !_dataset.IsSolo)
                {
                    Color seatCol = ResolveSeatColor(pt.ActorSeat);
                    _chartCanvas.DrawCircle(p, 2.6f, new Color(seatCol.R, seatCol.G, seatCol.B, alpha));
                }
            }

            // Compact non-overlapping callout label
            if (font != null && matchesFilter && !string.IsNullOrWhiteSpace(pt.CalloutLabel) && (isSelected || calloutsDrawn < maxCallouts))
            {
                string shortLbl = pt.CalloutLabel.Length > 20 ? pt.CalloutLabel.Substring(0, 19) + "…" : pt.CalloutLabel;
                float lw = Math.Clamp(shortLbl.Length * 6.0f + 10f, 44f, 150f);
                float lh = 16f;
                bool below = p.Y < plot.Y + 34f;
                float lx = Math.Clamp(p.X - lw * 0.5f, plot.X + 4f, plot.Right - lw - 4f);
                float ly = below ? Math.Min(plot.Bottom - lh - 4f, p.Y + 12f) : Math.Max(plot.Y + 4f, p.Y - lh - 11f);
                Rect2 cand = new Rect2(lx, ly, lw, lh);

                bool overlaps = false;
                for (int r = 0; r < placedLabels.Count; r++)
                {
                    if (placedLabels[r].Intersects(cand))
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (!overlaps)
                {
                    placedLabels.Add(cand);
                    calloutsDrawn++;
                    _chartCanvas.DrawRect(cand, new Color(0.05f, 0.08f, 0.10f, 0.88f));
                    _chartCanvas.DrawRect(cand, new Color(pinCol.R, pinCol.G, pinCol.B, 0.65f), filled: false, width: 1f);
                    _chartCanvas.DrawString(boldFont ?? font, new Vector2(cand.Position.X + 4f, cand.Position.Y + 12f), shortLbl, HorizontalAlignment.Center, cand.Size.X - 8f, 9, TextCream);
                }
            }
        }

        // Crosshair hover lines + axis readouts
        if (_hoveredPointIdx >= 0 && _hoveredPointIdx < n)
        {
            WinGraphPoint hp = _dataset.Points[_hoveredPointIdx];
            Vector2 p = screenPts[_hoveredPointIdx];
            if (p.X >= plot.X - 2f && p.X <= plot.Right + 2f)
            {
                DrawDashed(_chartCanvas, new Vector2(p.X, plot.Y), new Vector2(p.X, plot.Bottom), CrosshairColor, 1f, 4f, 4f);
                DrawDashed(_chartCanvas, new Vector2(plot.X, p.Y), new Vector2(plot.Right, p.Y), new Color(CrosshairColor.R, CrosshairColor.G, CrosshairColor.B, 0.36f), 1f, 4f, 4f);
                _chartCanvas.DrawCircle(p, 7.5f, new Color(TextGold.R, TextGold.G, TextGold.B, 0.25f));
                _chartCanvas.DrawCircle(p, 4.0f, TextGold);

                if (font != null)
                {
                    // Y-axis live readout pill
                    string yTxt = FumbleCardFileHelper.FormatPercent(hp.WinProbAfter, 1);
                    Rect2 yPill = new Rect2(2f, Math.Clamp(p.Y - 9f, plot.Y, plot.Bottom - 18f), PlotPadLeft - 5f, 18f);
                    _chartCanvas.DrawRect(yPill, new Color(0.18f, 0.14f, 0.06f, 0.96f));
                    _chartCanvas.DrawRect(yPill, TextGold, filled: false, width: 1f);
                    _chartCanvas.DrawString(boldFont ?? font, new Vector2(yPill.Position.X, yPill.Position.Y + 13f), yTxt, HorizontalAlignment.Center, yPill.Size.X, 10, TextGold);

                    // X-axis live readout pill
                    string xTxt = hp.Turn > 0 ? $"F{hp.Floor}·T{hp.Turn}" : $"F{hp.Floor}";
                    float xw = Math.Max(38f, xTxt.Length * 7f + 10f);
                    Rect2 xPill = new Rect2(Math.Clamp(p.X - xw * 0.5f, plot.X, plot.Right - xw), plot.Bottom + 4f, xw, 18f);
                    _chartCanvas.DrawRect(xPill, new Color(0.18f, 0.14f, 0.06f, 0.96f));
                    _chartCanvas.DrawRect(xPill, TextGold, filled: false, width: 1f);
                    _chartCanvas.DrawString(boldFont ?? font, new Vector2(xPill.Position.X, xPill.Position.Y + 13f), xTxt, HorizontalAlignment.Center, xPill.Size.X, 10, TextGold);
                }
            }
        }

        // Single-sample friendly caption OR subtle interaction hint
        if (font != null)
        {
            if (n == 1)
            {
                _chartCanvas.DrawString(font, new Vector2(plot.X + 8f, plot.Y + 18f), "Early run — 1 floor sample captured", HorizontalAlignment.Left, -1f, 11, TextDim);
            }
            else if (_viewport.IsFull && _hoveredPointIdx < 0)
            {
                _chartCanvas.DrawString(font, new Vector2(plot.X, plot.Bottom - 7f), "Scroll to zoom · Drag to pan · Click pin to inspect", HorizontalAlignment.Right, plot.Width - 8f, 10, new Color(TextDim.R, TextDim.G, TextDim.B, 0.48f));
            }
        }
    }

    // =========================================================================
    //  HIGH-DPI VECTOR DRAWING — MINIMAP SCRUB BAR
    // =========================================================================
    private void OnMinimapDraw()
    {
        if (!GodotObject.IsInstanceValid(_minimapCanvas)) return;
        Vector2 size = _minimapCanvas.Size;
        if (size.X < 40f || size.Y < 16f) return;

        float bx = MinimapPadH;
        float by = MinimapPadV;
        float bw = size.X - MinimapPadH * 2f;
        float bh = size.Y - MinimapPadV * 2f;

        _minimapCanvas.DrawRect(new Rect2(bx, by, bw, bh), BgPlotA);

        int n = _dataset.Points.Count;
        if (n >= 2)
        {
            var pts = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                WinGraphPoint p = _dataset.Points[i];
                pts[i] = new Vector2(
                    bx + (float)p.DataNorm * bw,
                    by + (1f - Math.Clamp(p.WinProbAfter, 0f, 1f)) * bh);
            }

            // Soft full-run silhouette
            var poly = new Vector2[n + 2];
            for (int i = 0; i < n; i++) poly[i] = pts[i];
            poly[n] = new Vector2(pts[n - 1].X, by + bh);
            poly[n + 1] = new Vector2(pts[0].X, by + bh);
            _minimapCanvas.DrawColoredPolygon(poly, new Color(SageLine.R, SageLine.G, SageLine.B, 0.14f));
            _minimapCanvas.DrawPolyline(pts, new Color(SageLine.R, SageLine.G, SageLine.B, 0.72f), 1.4f, antialiased: true);

            // Notable pin ticks along minimap
            for (int i = 0; i < n; i++)
            {
                WinGraphPoint p = _dataset.Points[i];
                if (!p.IsNotablePin) continue;
                Color c = ResolvePinColor(p);
                float tx = bx + (float)p.DataNorm * bw;
                _minimapCanvas.DrawLine(new Vector2(tx, by + 2f), new Vector2(tx, by + bh - 2f), new Color(c.R, c.G, c.B, 0.55f), 1.5f);
            }
        }

        // Act dividers
        for (int i = 1; i < _dataset.ActSpans.Count; i++)
        {
            float ax = bx + (float)_dataset.ActSpans[i].StartNorm * bw;
            if (ax > bx + 2f && ax < bx + bw - 2f)
            {
                _minimapCanvas.DrawLine(new Vector2(ax, by), new Vector2(ax, by + bh), ActSeamColor, 1f);
            }
        }

        // Active viewport highlight box + dimmed outer curtains
        float wx = bx + (float)_viewport.Start * bw;
        float ww = Math.Max(10f, (float)_viewport.Span * bw);
        if (wx > bx + 1f)
        {
            _minimapCanvas.DrawRect(new Rect2(bx, by, wx - bx, bh), CurtainColor);
        }
        if (wx + ww < bx + bw - 1f)
        {
            _minimapCanvas.DrawRect(new Rect2(wx + ww, by, bx + bw - (wx + ww), bh), CurtainColor);
        }

        _minimapCanvas.DrawRect(new Rect2(wx, by, ww, bh), new Color(TextGold.R, TextGold.G, TextGold.B, 0.08f));
        _minimapCanvas.DrawRect(new Rect2(wx, by, ww, bh), new Color(TextGold.R, TextGold.G, TextGold.B, _viewport.IsFull ? 0.38f : 0.90f), filled: false, width: 1.5f);

        // Left & right resize grip handles when zoomed
        if (!_viewport.IsFull)
        {
            _minimapCanvas.DrawRect(new Rect2(wx - 2f, by + 3f, 4f, bh - 6f), TextGold);
            _minimapCanvas.DrawRect(new Rect2(wx + ww - 2f, by + 3f, 4f, bh - 6f), TextGold);
        }

        _minimapCanvas.DrawRect(new Rect2(bx, by, bw, bh), AxisLine, filled: false, width: 1f);
    }

    // =========================================================================
    //  HOVER TOOLTIP (Strictly Clamped Inside Chart Bounds)
    // =========================================================================
    private void UpdateTooltipPositionAndContent(int pointIdx)
    {
        if (pointIdx < 0 || pointIdx >= _dataset.Points.Count || !GodotObject.IsInstanceValid(_tooltipPanel))
        {
            if (GodotObject.IsInstanceValid(_tooltipPanel)) _tooltipPanel.Visible = false;
            return;
        }

        WinGraphPoint pt = _dataset.Points[pointIdx];
        string turnPart = pt.Turn > 0 ? $" · Turn {pt.Turn}" : "";
        string roomPart = !string.IsNullOrWhiteSpace(pt.RoomOrEncounter) ? $" · {pt.RoomOrEncounter}" : "";
        string seatPart = !_dataset.IsSolo && !string.IsNullOrWhiteSpace(pt.ActorName) ? $" ({pt.ActorName})" : "";
        _ttHeaderLbl.Text = $"Floor {pt.Floor} · {FumbleCardFileHelper.FormatRomanAct(pt.Act)}{turnPart}{roomPart}{seatPart}";

        _ttProbLbl.Text = $"P(win): {FumbleCardFileHelper.FormatPercent(pt.WinProbBefore, 1)} → {FumbleCardFileHelper.FormatPercent(pt.WinProbAfter, 1)}";
        _ttDeltaLbl.Text = FumbleCardFileHelper.FormatSignedPercent(pt.DeltaPwin, 1);
        _ttDeltaBadge.AddThemeStyleboxOverride("panel", MakeDeltaBadgeStyle(pt.DeltaPwin));

        bool hasPlayed = !string.IsNullOrWhiteSpace(pt.PlayedSummary);
        bool hasGm = !string.IsNullOrWhiteSpace(pt.GmPickSummary);
        _ttPlayedLbl.Visible = hasPlayed;
        if (hasPlayed) _ttPlayedLbl.Text = $"✕ Your Play: {Truncate(pt.PlayedSummary, 48)}";

        _ttGmLbl.Visible = hasGm;
        if (hasGm) _ttGmLbl.Text = $"★ GM Best: {Truncate(pt.GmPickSummary, 48)}";

        _ttHintLbl.Visible = pt.LinkedMomentIndex >= 0;
        _ttHintLbl.Text = pt.LinkedMomentIndex >= 0 ? "Click pin to open Fumble Card →" : "";

        _tooltipPanel.Visible = true;
        _tooltipPanel.ResetSize();
        Vector2 ttSz = _tooltipPanel.Size;
        if (ttSz.X < 180f) ttSz = new Vector2(238f, hasPlayed || hasGm ? 96f : 58f);

        WinGraphRect plot = GetPlotRect();
        (float ax, float ay) = InteractiveWinGraphMath.ProjectPoint(pt.DataNorm, pt.WinProbAfter, _viewport, plot);
        WinGraphRect placed = InteractiveWinGraphMath.ComputeTooltipRect(ax, ay, ttSz.X, ttSz.Y, plot, pad: 8f);
        _tooltipPanel.Position = new Vector2(placed.X, placed.Y);
    }

    // =========================================================================
    //  HELPERS
    // =========================================================================
    private WinGraphRect GetPlotRect()
    {
        Vector2 sz = GodotObject.IsInstanceValid(_chartCanvas) ? _chartCanvas.Size : new Vector2(600f, 240f);
        float w = Math.Max(40f, sz.X - PlotPadLeft - PlotPadRight);
        float h = Math.Max(40f, sz.Y - PlotPadTop - PlotPadBottom);
        return new WinGraphRect(PlotPadLeft, PlotPadTop, w, h);
    }

    private Color SegmentColor(WinGraphPoint nextPt)
    {
        if (nextPt.Kind == WinGraphPointKind.BotThrow) return AmberLine;
        if (nextPt.Kind == WinGraphPointKind.Fumble || nextPt.DeltaPwin <= InteractiveWinGraphMath.SteepDropThreshold) return CrimsonLine;
        if (nextPt.Kind == WinGraphPointKind.ManualClip) return ClipTeal;
        return SageLine;
    }

    private Color ResolvePinColor(WinGraphPoint pt) => pt.Kind switch
    {
        WinGraphPointKind.Clutch => SageLine,
        WinGraphPointKind.Victory => TextGold,
        WinGraphPointKind.BotThrow => AmberLine,
        WinGraphPointKind.ManualClip => ClipTeal,
        _ => CrimsonLine,
    };

    private Color ResolveSeatColor(int seat)
    {
        for (int i = 0; i < _dataset.Seats.Count; i++)
        {
            if (_dataset.Seats[i].Seat == seat)
            {
                return SeatColors.ToGodot(_dataset.Seats[i].ColorRgb);
            }
        }
        return TextGold;
    }

    private int FindPointIndexByMoment(int momentIndex)
    {
        for (int i = 0; i < _dataset.Points.Count; i++)
        {
            if (_dataset.Points[i].LinkedMomentIndex == momentIndex)
            {
                return i;
            }
        }
        return -1;
    }

    private void QueueAllRedraw()
    {
        if (GodotObject.IsInstanceValid(_chartCanvas)) _chartCanvas.QueueRedraw();
        if (GodotObject.IsInstanceValid(_minimapCanvas)) _minimapCanvas.QueueRedraw();
    }

    private static bool ClipSegmentToPlotX(ref Vector2 a, ref Vector2 b, float minX, float maxX)
    {
        if ((a.X < minX && b.X < minX) || (a.X > maxX && b.X > maxX)) return false;
        float dx = b.X - a.X;
        if (MathF.Abs(dx) > 1e-4f)
        {
            if (a.X < minX)
            {
                float t = (minX - a.X) / dx;
                a = new Vector2(minX, a.Y + (b.Y - a.Y) * t);
            }
            else if (a.X > maxX)
            {
                float t = (maxX - a.X) / dx;
                a = new Vector2(maxX, a.Y + (b.Y - a.Y) * t);
            }
            if (b.X < minX)
            {
                float t = (minX - a.X) / dx;
                b = new Vector2(minX, a.Y + (b.Y - a.Y) * t);
            }
            else if (b.X > maxX)
            {
                float t = (maxX - a.X) / dx;
                b = new Vector2(maxX, a.Y + (b.Y - a.Y) * t);
            }
        }
        return true;
    }

    private static void DrawDashed(CanvasItem canvas, Vector2 from, Vector2 to, Color color, float width, float dash, float gap)
    {
        Vector2 delta = to - from;
        float len = delta.Length();
        if (len < 1f) return;
        Vector2 dir = delta / len;
        float step = Math.Max(2f, dash + gap);
        for (float d = 0f; d < len; d += step)
        {
            float end = Math.Min(len, d + dash);
            canvas.DrawLine(from + dir * d, from + dir * end, color, width);
        }
    }

    private static void DrawDiamond(CanvasItem canvas, Vector2 center, float radius, Color fill, Color border, float borderW)
    {
        Vector2[] pts =
        {
            new Vector2(center.X, center.Y - radius),
            new Vector2(center.X + radius, center.Y),
            new Vector2(center.X, center.Y + radius),
            new Vector2(center.X - radius, center.Y),
        };
        canvas.DrawColoredPolygon(pts, fill);
        Vector2[] ring = { pts[0], pts[1], pts[2], pts[3], pts[0] };
        canvas.DrawPolyline(ring, border, borderW, antialiased: true);
    }

    private static StyleBoxFlat MakeDeltaBadgeStyle(float delta)
    {
        Color bg = delta < -0.005f
            ? new Color(0.42f, 0.13f, 0.13f, 0.96f)
            : (delta > 0.005f ? new Color(0.11f, 0.28f, 0.20f, 0.96f) : new Color(0.15f, 0.18f, 0.22f, 0.96f));
        Color border = delta < -0.005f ? CrimsonLine : (delta > 0.005f ? SageLine : Sts2Theme.BrassDim);
        return new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
            ContentMarginLeft = 6,
            ContentMarginRight = 6,
            ContentMarginTop = 1,
            ContentMarginBottom = 1,
        };
    }

    private static Label MakeTooltipLabel(string text, int fontSize, Color color, bool bold)
    {
        var lbl = new Label
        {
            Text = text,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(lbl, fontSize: fontSize, color: color, bold: bold, outlineSize: 1);
        return lbl;
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s.Substring(0, Math.Max(1, maxLen - 1)).TrimEnd() + "…";
}
