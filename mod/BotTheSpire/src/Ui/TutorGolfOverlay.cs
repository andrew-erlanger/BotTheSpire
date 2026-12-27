using System;
using System.Globalization;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using BotTheSpire.Tutor;

namespace BotTheSpire.Ui;

/// <summary>
/// Non-blocking Golf / Retroactive Tutor feedback overlay (<c>CanvasLayer Layer = 113</c>,
/// plain Godot 4 nodes, zero Control subclassing).
///
/// Renders directly beneath the top-right Tutor Bar in two zero-interruption forms:
///   1. <c>★ Best</c> / <c>✓ Good</c> -> compact auto-fading grade toast pill (~2.6s, <c>MouseFilter = Ignore</c>).
///   2. <c>?! Inaccuracy</c> / <c>?? Blunder</c> -> prominent dismissible <c>"Oops!"</c> Critique Card
///      with grounded <see cref="LocalTacticalExplainer"/> reasoning and 1-click <c>[🔍 Full Review [H]]</c>.
/// </summary>
public sealed class TutorGolfOverlay
{
    public static TutorGolfOverlay? Instance { get; private set; }

    private static readonly Color BestGold = new Color(0.937f, 0.784f, 0.318f, 1.0f);       // #EFC851 (★ Best)
    private static readonly Color GoodTeal = new Color(0.451f, 0.808f, 0.671f, 1.0f);       // #73CEAB (✓ Good)
    private static readonly Color InaccuracyAmber = new Color(0.937f, 0.690f, 0.310f, 1.0f);// #EFB04F (?! Inaccuracy)
    private static readonly Color BlunderCrimson = new Color(0.910f, 0.459f, 0.400f, 1.0f); // #E87566 (?? Blunder)
    private static readonly Color DividerColor = new Color(0.847f, 0.749f, 0.471f, 0.30f);

    private const float FadeInMs = 120f;
    private const float FadeOutMs = 320f;
    private const ulong PositiveToastDurationMs = 2600UL;
    private const ulong InaccuracyCardDurationMs = 10500UL;
    private const ulong BlunderCardDurationMs = 13500UL;

    private readonly Config _cfg;
    private readonly Control _layer;
    private readonly PanelContainer _panel;
    private readonly VBoxContainer _vbox;

    // Compact positive toast row
    private readonly Label _toastLabel;

    // Prominent "Oops!" critique card sections
    private readonly HBoxContainer _headRow;
    private readonly PanelContainer _gradePill;
    private readonly Label _gradePillLabel;
    private readonly Label _accBadgeLabel;
    private readonly Button _dismissBtn;
    private readonly ColorRect _topDivider;
    private readonly Label _headlineLabel;
    private readonly Label _whyLabel;
    private readonly ColorRect _footDivider;
    private readonly HBoxContainer _footRow;
    private readonly Button _reviewBtn;
    private readonly Label _footHintLabel;

    private StyleBox _bestToastStyle = null!;
    private StyleBox _goodToastStyle = null!;
    private StyleBox _inaccuracyCardStyle = null!;
    private StyleBox _blunderCardStyle = null!;
    private StyleBox _inaccuracyPillStyle = null!;
    private StyleBox _blunderPillStyle = null!;

    private bool _isMistakeMode;
    private TutorMoveGrade _activeGrade = TutorMoveGrade.Unrated;
    private TutorGolfVerdict? _activeVerdict;
    private ulong _shownMs;
    private ulong _holdUntilMs;
    private ulong _lastTickMs;
    private float _alpha;
    private float _appliedScale = -1f;
    private bool _fontsAppliedOnce;
    private Vector2 _lastViewportSize;
    private Rect2 _lastAnchorRect;
    private bool _hasLastAnchor;

    public bool IsVisible => GodotObject.IsInstanceValid(_panel) && _panel.Visible && _alpha > 0.02f;
    public bool IsMistakeCardVisible => IsVisible && _isMistakeMode && _activeVerdict != null;

    public TutorGolfOverlay(Node root, Config cfg)
    {
        Instance = this;
        _cfg = cfg;
        Sts2Theme.EnsureFontsLoaded();

        _layer = OverlayHostStack.GetLayerHost(root, 113, "BotTheSpireTutorGolfLayer", OverlayScope.InRunUnderCapstone);

        _panel = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            Modulate = new Color(1f, 1f, 1f, 0f),
        };
        _layer.AddChild(_panel);

        _vbox = new VBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        _panel.AddChild(_vbox);

        // ---- 1. Compact Positive Grade Toast (★ Best / ✓ Good) ----
        _toastLabel = new Label
        {
            Text = "",
            Visible = false,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        _vbox.AddChild(_toastLabel);

        // ---- 2. Prominent "Oops!" Critique Card (?! Inaccuracy / ?? Blunder) ----
        _headRow = new HBoxContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _vbox.AddChild(_headRow);

        _gradePill = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _gradePillLabel = new Label
        {
            Text = "?? Blunder",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _gradePill.AddChild(_gradePillLabel);
        _headRow.AddChild(_gradePill);

        _accBadgeLabel = new Label
        {
            Text = "",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _headRow.AddChild(_accBadgeLabel);

        _dismissBtn = new Button
        {
            Text = "✕",
            TooltipText = "Dismiss",
            ClipText = false,
            FocusMode = Control.FocusModeEnum.None,
        };
        _dismissBtn.Pressed += HideImmediate;
        _headRow.AddChild(_dismissBtn);

        _topDivider = new ColorRect
        {
            Visible = false,
            Color = DividerColor,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _vbox.AddChild(_topDivider);

        _headlineLabel = new Label
        {
            Text = "",
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _vbox.AddChild(_headlineLabel);

        _whyLabel = new Label
        {
            Text = "",
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _vbox.AddChild(_whyLabel);

        _footDivider = new ColorRect
        {
            Visible = false,
            Color = DividerColor,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _vbox.AddChild(_footDivider);

        _footRow = new HBoxContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _vbox.AddChild(_footRow);

        _reviewBtn = new Button
        {
            Text = "🔍 Review [H]",
            TooltipText = "Open full Golf Move Review card (H)",
            ClipText = false,
            FocusMode = Control.FocusModeEnum.None,
        };
        _reviewBtn.Pressed += () =>
        {
            TutorGolfVerdict? cap = _activeVerdict;
            HideImmediate();
            if (cap != null)
            {
                Entry.TutorController?.OpenGolfReview(cap);
            }
        };
        _footRow.AddChild(_reviewBtn);

        _footHintLabel = new Label
        {
            Text = "Click Acc pill to review anytime",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.MarkSubtleHint(_footHintLabel);
        _footRow.AddChild(_footHintLabel);

        ApplyScaleStyling(GetViewportSize());
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
        _lastTickMs = Time.GetTicksMsec();
    }

    private Vector2 GetViewportSize() =>
        _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_panel)) return;
        _appliedScale = -1f;
        ApplyScaleStyling(GetViewportSize());
        if (_panel.Visible)
        {
            PositionPanel();
        }
    }

    public void ShowVerdict(TutorGolfVerdict verdict, TutorGolfSessionStats stats)
    {
        if (verdict == null || !verdict.IsRated || !GodotObject.IsInstanceValid(_panel)) return;

        EnsureFontsAndScale();
        ulong now = Time.GetTicksMsec();
        _activeVerdict = verdict;
        _activeGrade = verdict.Grade;
        _shownMs = now;

        if (verdict.IsMistake)
        {
            _isMistakeMode = true;
            _holdUntilMs = now + (verdict.Grade == TutorMoveGrade.Blunder ? BlunderCardDurationMs : InaccuracyCardDurationMs);
            _panel.MouseFilter = Control.MouseFilterEnum.Stop;

            bool isBlunder = verdict.Grade == TutorMoveGrade.Blunder;
            _panel.AddThemeStyleboxOverride("panel", isBlunder ? _blunderCardStyle : _inaccuracyCardStyle);
            _gradePill.AddThemeStyleboxOverride("panel", isBlunder ? _blunderPillStyle : _inaccuracyPillStyle);

            string deltaStr = verdict.DeltaPwinPp >= 0.05f
                ? string.Format(CultureInfo.InvariantCulture, " (-{0:0.0}pp)", verdict.DeltaPwinPp)
                : "";
            _gradePillLabel.Text = $"{verdict.GradeSymbol} {verdict.GradeLabel}{deltaStr}";
            _gradePillLabel.AddThemeColorOverride("font_color", isBlunder ? BlunderCrimson : InaccuracyAmber);
            _accBadgeLabel.Text = TutorGolfGrader.FormatAccuracyPillText(stats);

            _headlineLabel.Text = $"You played {verdict.ChosenLabel} ({verdict.ChosenPct}%) vs GM {verdict.GmLabel} ({verdict.GmPct}%)";
            _whyLabel.Text = verdict.WhyExplanation;

            _toastLabel.Visible = false;
            _headRow.Visible = true;
            _topDivider.Visible = true;
            _headlineLabel.Visible = true;
            _whyLabel.Visible = !string.IsNullOrWhiteSpace(verdict.WhyExplanation);
            _footDivider.Visible = true;
            _footRow.Visible = true;
        }
        else
        {
            _isMistakeMode = false;
            _holdUntilMs = now + PositiveToastDurationMs;
            _panel.MouseFilter = Control.MouseFilterEnum.Ignore;

            bool isBest = verdict.Grade == TutorMoveGrade.Best;
            _panel.AddThemeStyleboxOverride("panel", isBest ? _bestToastStyle : _goodToastStyle);
            _toastLabel.Text = TutorGolfGrader.FormatPositiveToastText(verdict, stats);
            _toastLabel.AddThemeColorOverride("font_color", isBest ? BestGold : GoodTeal);

            _toastLabel.Visible = true;
            _headRow.Visible = false;
            _topDivider.Visible = false;
            _headlineLabel.Visible = false;
            _whyLabel.Visible = false;
            _footDivider.Visible = false;
            _footRow.Visible = false;
        }

        _panel.Visible = true;
        if (_alpha < 0.25f) _alpha = 0.25f;
        _panel.Modulate = new Color(1f, 1f, 1f, _alpha);
        PositionPanel();
    }

    public void HideImmediate()
    {
        _activeVerdict = null;
        _activeGrade = TutorMoveGrade.Unrated;
        _isMistakeMode = false;
        _alpha = 0f;
        _holdUntilMs = 0UL;
        if (GodotObject.IsInstanceValid(_panel))
        {
            _panel.Visible = false;
            _panel.Modulate = new Color(1f, 1f, 1f, 0f);
        }
    }

    public void Shutdown()
    {
        Sts2Theme.UiScaleChanged -= OnUiScaleChanged;
        HideImmediate();
        if (ReferenceEquals(Instance, this)) Instance = null;
    }

    public void Tick()
    {
        if (!GodotObject.IsInstanceValid(_panel) || !_panel.Visible) return;

        ulong now = Time.GetTicksMsec();
        float dtMs = _lastTickMs > 0UL && now >= _lastTickMs
            ? Math.Min(100f, (float)(now - _lastTickMs))
            : 16.6f;
        _lastTickMs = now;

        if (!TutorWhatIfController.IsGolfModeActive
            || Entry.IsSmokeTest
            || Entry.TutorOverlay?.IsBlockingModalVisible == true)
        {
            HideImmediate();
            return;
        }

        // Pause fade-out timer while player hovers over an Oops! Critique Card to read it
        bool pointerInsideMistakeCard = _isMistakeMode && IsPointerInsidePanel();
        if (pointerInsideMistakeCard && now >= _holdUntilMs - 800UL)
        {
            _holdUntilMs = now + 1500UL;
        }

        bool fadingOut = !pointerInsideMistakeCard && now >= _holdUntilMs;
        if (fadingOut)
        {
            _alpha = MathF.Max(0f, _alpha - dtMs / FadeOutMs);
            if (_alpha <= 0.005f)
            {
                HideImmediate();
                return;
            }
        }
        else if (_alpha < 1f)
        {
            _alpha = MathF.Min(1f, _alpha + dtMs / FadeInMs);
        }

        _panel.Modulate = new Color(1f, 1f, 1f, _alpha);
        RepositionIfAnchorChanged();
    }

    private bool IsPointerInsidePanel()
    {
        try
        {
            Viewport? vp = _layer.GetViewport();
            if (vp == null || !GodotObject.IsInstanceValid(_panel)) return false;
            Vector2 mouse = vp.GetMousePosition();
            Rect2 rect = Sts2Theme.GetScreenRect(_panel);
            return rect.HasPoint(mouse);
        }
        catch
        {
            return false;
        }
    }

    private void EnsureFontsAndScale()
    {
        Vector2 vp = GetViewportSize();
        float scale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        bool needFonts = !_fontsAppliedOnce && Sts2Theme.BodyFont != null;
        if (!needFonts && MathF.Abs(scale - _appliedScale) < 0.005f) return;
        if (needFonts) _fontsAppliedOnce = true;
        ApplyScaleStyling(vp);
    }

    private void ApplyScaleStyling(Vector2 vp)
    {
        Sts2Theme.EnsureFontsLoaded();
        if (Sts2Theme.BodyFont != null) _fontsAppliedOnce = true;

        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        _appliedScale = s;

        int toastPadH = Sts2Theme.ScaledInt(14, s, minPx: 11);
        int toastPadV = Sts2Theme.ScaledInt(7, s, minPx: 5);
        int cardPadH = Sts2Theme.ScaledInt(16, s, minPx: 12);
        int cardPadV = Sts2Theme.ScaledInt(12, s, minPx: 9);

        _bestToastStyle = Sts2Theme.MakePanelBox(
            bg: new Color(0.086f, 0.133f, 0.145f, 0.96f),
            border: new Color(0.937f, 0.784f, 0.318f, 0.90f),
            borderW: 2,
            radius: 8,
            padH: toastPadH,
            padV: toastPadV,
            shadowSize: 4);

        _goodToastStyle = Sts2Theme.MakePanelBox(
            bg: new Color(0.075f, 0.137f, 0.145f, 0.96f),
            border: new Color(0.451f, 0.808f, 0.671f, 0.86f),
            borderW: 2,
            radius: 8,
            padH: toastPadH,
            padV: toastPadV,
            shadowSize: 4);

        _inaccuracyCardStyle = Sts2Theme.MakePanelBox(
            bg: new Color(0.094f, 0.125f, 0.149f, 0.985f),
            border: new Color(0.910f, 0.660f, 0.280f, 0.94f),
            borderW: 2,
            radius: 9,
            padH: cardPadH,
            padV: cardPadV,
            shadowSize: 6);

        _blunderCardStyle = Sts2Theme.MakePanelBox(
            bg: new Color(0.118f, 0.086f, 0.098f, 0.985f),
            border: new Color(0.860f, 0.380f, 0.320f, 0.96f),
            borderW: 2,
            radius: 9,
            padH: cardPadH,
            padV: cardPadV,
            shadowSize: 6);

        _inaccuracyPillStyle = Sts2Theme.MakeTinyOctagonBox(new Color(0.263f, 0.188f, 0.086f, 0.98f), padH: Sts2Theme.ScaledInt(9, s, 7), padV: Sts2Theme.ScaledInt(3, s, 2));
        _blunderPillStyle = Sts2Theme.MakeTinyOctagonBox(new Color(0.310f, 0.118f, 0.114f, 0.98f), padH: Sts2Theme.ScaledInt(9, s, 7), padV: Sts2Theme.ScaledInt(3, s, 2));

        _vbox.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(6, s, minPx: 4));
        _headRow.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(8, s, minPx: 5));
        _footRow.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(8, s, minPx: 5));

        Sts2Theme.StyleLabel(_toastLabel, fontSize: Sts2Theme.ScaledFont(16, s), color: _activeGrade == TutorMoveGrade.Good ? GoodTeal : BestGold, bold: true, outlineSize: 2);
        Sts2Theme.StyleLabel(_gradePillLabel, fontSize: Sts2Theme.ScaledFont(15, s), color: _activeGrade == TutorMoveGrade.Blunder ? BlunderCrimson : InaccuracyAmber, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_accBadgeLabel, fontSize: Sts2Theme.ScaledFont(14, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_headlineLabel, fontSize: Sts2Theme.ScaledFont(16, s), color: Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_whyLabel, fontSize: Sts2Theme.ScaledFont(15, s), color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_footHintLabel, fontSize: Sts2Theme.ScaledFont(13, s, allowSubtleSmall: true), color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);

        int btnSize = Sts2Theme.ScaledInt(28, s, minPx: 24);
        _dismissBtn.CustomMinimumSize = new Vector2(btnSize, btnSize);
        Sts2Theme.StyleButton(_dismissBtn, fontSize: Sts2Theme.ScaledFont(14, s), accentBorder: Sts2Theme.BrassDim, textColor: Sts2Theme.ParchmentText, primary: false, allowFocus: false, padH: 6, padV: 2, radius: 6);
        Sts2Theme.StyleButton(_reviewBtn, fontSize: Sts2Theme.ScaledFont(14, s), accentBorder: Sts2Theme.BrassGold, textColor: Sts2Theme.GoldText, primary: false, allowFocus: false, padH: Sts2Theme.ScaledInt(10, s, 8), padV: Sts2Theme.ScaledInt(4, s, 3), radius: 6);

        if (_panel.Visible)
        {
            if (_isMistakeMode)
            {
                bool isBlunder = _activeGrade == TutorMoveGrade.Blunder;
                _panel.AddThemeStyleboxOverride("panel", isBlunder ? _blunderCardStyle : _inaccuracyCardStyle);
                _gradePill.AddThemeStyleboxOverride("panel", isBlunder ? _blunderPillStyle : _inaccuracyPillStyle);
            }
            else
            {
                bool isBest = _activeGrade == TutorMoveGrade.Best;
                _panel.AddThemeStyleboxOverride("panel", isBest ? _bestToastStyle : _goodToastStyle);
            }
        }
    }

    private void RepositionIfAnchorChanged()
    {
        Vector2 vp = GetViewportSize();
        float scale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        Rect2? anchor = AiLobbyOverlay.Instance?.GetSquadCrestRect();
        bool hasAnchor = anchor.HasValue;
        bool scaleChanged = MathF.Abs(scale - _appliedScale) >= 0.005f;
        bool sizeDrift = GodotObject.IsInstanceValid(_panel)
            && MathF.Abs(_panel.Size.Y - _panel.GetCombinedMinimumSize().Y) > 4f;
        if (scaleChanged || sizeDrift || vp != _lastViewportSize || hasAnchor != _hasLastAnchor || (hasAnchor && anchor!.Value != _lastAnchorRect))
        {
            if (scaleChanged) ApplyScaleStyling(vp);
            PositionPanel();
        }
    }

    private void PositionPanel()
    {
        if (!GodotObject.IsInstanceValid(_panel)) return;
        Vector2 vp = GetViewportSize();
        _lastViewportSize = vp;
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        if (MathF.Abs(s - _appliedScale) >= 0.005f)
        {
            ApplyScaleStyling(vp);
        }

        if (_isMistakeMode)
        {
            float baseW = vp.X <= 1366f
                ? MathF.Min(290f, MathF.Round(vp.X * 0.27f))
                : MathF.Min(368f, MathF.Round(vp.X * 0.23f));
            float maxCapW = MathF.Min(vp.X * 0.36f, vp.X - 36f);
            float cardW = MathF.Min(Sts2Theme.ScaledPx(baseW, s), maxCapW);
            int padH = Sts2Theme.ScaledInt(16, s, minPx: 12);
            float innerW = MathF.Max(210f, cardW - padH * 2f);

            _headlineLabel.CustomMinimumSize = new Vector2(innerW, 0f);
            _whyLabel.CustomMinimumSize = new Vector2(innerW, 0f);
            _topDivider.CustomMinimumSize = new Vector2(innerW, 1f);
            _footDivider.CustomMinimumSize = new Vector2(innerW, 1f);

            _panel.CustomMinimumSize = new Vector2(cardW, 0f);
            _panel.Size = new Vector2(cardW, 0f);
            _panel.ResetSize();
        }
        else
        {
            _headlineLabel.CustomMinimumSize = Vector2.Zero;
            _whyLabel.CustomMinimumSize = Vector2.Zero;
            _panel.CustomMinimumSize = Vector2.Zero;
            _panel.Size = Vector2.Zero;
            _panel.ResetSize();
        }

        Vector2 sz = _panel.Size;
        if (sz.X < 64f) sz.X = _isMistakeMode ? Sts2Theme.ScaledPx(340f, s) : Sts2Theme.ScaledPx(180f, s);
        if (sz.Y < 28f) sz.Y = _isMistakeMode ? Sts2Theme.ScaledPx(120f, s) : Sts2Theme.ScaledPx(38f, s);

        float rightMargin = vp.X <= 1366f ? 14f : 18f;
        float desiredX = MathF.Max(16f, vp.X - sz.X - rightMargin);

        Rect2? anchor = AiLobbyOverlay.Instance?.GetSquadCrestRect();
        _hasLastAnchor = anchor.HasValue;
        _lastAnchorRect = anchor ?? default;

        float desiredY;
        if (anchor.HasValue && anchor.Value.Size.Y > 8f)
        {
            desiredY = anchor.Value.End.Y + Sts2Theme.ScaledPx(8f, s);
            float pillRight = anchor.Value.End.X;
            if (pillRight > 200f && pillRight <= vp.X)
            {
                desiredX = MathF.Max(16f, pillRight - sz.X);
            }
        }
        else
        {
            Sts2Theme.TryGetTopBarMetrics(vp, out float topBarBottom, out _);
            Node? metaRoot = (Node?)NRun.Instance ?? NGame.Instance;
            Sts2Theme.TryGetTopRightMetaBottomY(metaRoot, vp, out float metaBottomY, out _);
            float padBelowMeta = Sts2Theme.ScaledPx(8f, s);
            desiredY = MathF.Max(82f, MathF.Max(topBarBottom + padBelowMeta, metaBottomY + padBelowMeta));
        }

        float handTop = Sts2Theme.GetCombatHandSafeTopY(vp);
        float maxY = MathF.Max(82f, MathF.Min(vp.Y - sz.Y - 16f, handTop - sz.Y - 12f));
        desiredY = Math.Clamp(desiredY, 64f, maxY);
        desiredX = Math.Clamp(desiredX, 16f, MathF.Max(16f, vp.X - sz.X - 12f));

        _panel.Position = new Vector2(desiredX, desiredY);
    }

#if !WORKSHOP_BUILD
    internal Rect2? GetPanelRectForDevApi() =>
        IsVisible ? Sts2Theme.GetScreenRect(_panel) : null;

    internal TutorGolfVerdict? ActiveVerdictForDevApi => _activeVerdict;

    internal string ActiveHeadlineForDevApi =>
        IsVisible ? (_isMistakeMode ? (_headlineLabel.Text ?? "") : (_toastLabel.Text ?? "")) : "";
#endif
}
