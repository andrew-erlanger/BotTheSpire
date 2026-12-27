using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using BotTheSpire.Telemetry;
using BotTheSpire.Tutor;

namespace BotTheSpire.Ui;

/// <summary>
/// Sleek, zero-clutter Over-the-Shoulder Hover Whisper for Live Tutor across all 8 STS2 decision types.
/// Plain Godot 4 controls on <c>CanvasLayer Layer = 112</c> (<c>MouseFilter = Ignore</c>, <c>FocusMode = None</c>,
/// zero Control subclassing).
///
/// Renders instant (&lt; 1 ms) 2-sentence grounded English coaching directly underneath whichever top-right
/// pill is visible (<c>Squad Crest</c> or <c>🎓 Live Tutor · [?]</c>). After a ~350 ms hover linger when
/// SpireGPT / Custom LLM / War Room is available, appends a stacked <c>💬 Coach:</c> note cleanly beneath
/// a subtle hairline divider without overwriting the anchored grounded read, scales vector fonts + box
/// dimensions live with <see cref="Sts2Theme.GetEffectiveUiScale"/>, and shows a subtle discoverability footer
/// (<c>Press H or click [?] for full breakdown</c>).
/// </summary>
public sealed class TutorWhisperOverlay
{
    public static TutorWhisperOverlay? Instance { get; private set; }

    private static readonly Color GoldAccent = new Color(0.937f, 0.784f, 0.318f, 1.0f);         // #EFC851 (★ GM Pick)
    private static readonly Color TealAccent = new Color(0.435f, 0.659f, 0.710f, 1.0f);         // #6FA8B5 (≈ Close 2nd)
    private static readonly Color CrimsonAccent = new Color(0.788f, 0.416f, 0.357f, 1.0f);      // #C96A5B (⚠ Blunder)
    private static readonly Color CoachDividerColor = new Color(0.847f, 0.749f, 0.471f, 0.28f); // warm antique-gold 1px hairline
    private static readonly Color CoachTextColor = new Color(0.969f, 0.898f, 0.710f, 1.0f);     // #F7E5B5 warm soft-gold/cream

    private const float FadeDurationMs = 120f;
    private const float CoachFadeDurationMs = 150f;
    private const ulong HoverLingerUpgradeDelayMs = 350UL;
    // Hover linger coach notes stay off for every backend (instant grounded LocalTacticalExplainer reads
    // are crisper). Even if flipped on, local SpireGPT is still refused by
    // LocalTacticalExplainer.EnableLocalSpireGptTutorExplanations / IsTutorUpgradeAllowed below.
    private const bool EnableLlmHoverCoachNotes = false;

    private readonly Config _cfg;
    private readonly TutorWhatIfController _controller;
    private readonly Control _layer;
    private readonly PanelContainer _panel;
    private readonly VBoxContainer _vbox;
    private readonly Label _headerLabel;
    private readonly Label _bodyLabel;
    private readonly ColorRect _coachDivider;
    private readonly Label _coachLabel;
    private readonly ColorRect _hintDivider;
    private readonly Label _hintFooterLabel;

    private bool _fontsAppliedOnce;
    private float _appliedScale = -1f;
    private float _alpha;
    private float _coachAlpha;
    private bool _coachActive;
    private ulong _lastTickMs;
    private string _activeKey = "";
    private string _activeSurface = "Unknown";
    private HoverWhisperTier _activeTier = HoverWhisperTier.None;
    private TutorCritiqueContext? _activeContext;
    private ulong _hoverStartedMs;
    private bool _hoverUpgradeFired;
    private CancellationTokenSource? _hoverUpgradeCts;
    private bool _lastTelemetryVisible;
    private HoverWhisperTier _lastTelemetryTier = HoverWhisperTier.None;
    private string _lastTelemetrySurface = "";
    private Vector2 _lastViewportSize;
    private Rect2 _lastAnchorRect;
    private bool _hasLastAnchor;

    public bool IsVisible => GodotObject.IsInstanceValid(_panel) && _panel.Visible && _alpha > 0.02f;

    public TutorWhisperOverlay(Node root, Config cfg, TutorWhatIfController controller)
    {
        Instance = this;
        _cfg = cfg;
        _controller = controller;

        Sts2Theme.EnsureFontsLoaded();

        _layer = OverlayHostStack.GetLayerHost(root, 112, "BotTheSpireTutorWhisperLayer", OverlayScope.InRunUnderCapstone);

        _panel = new PanelContainer
        {
            Visible = false,
            CustomMinimumSize = new Vector2(368f, 0f),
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

        _headerLabel = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        _vbox.AddChild(_headerLabel);

        _bodyLabel = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        _vbox.AddChild(_bodyLabel);

        _coachDivider = new ColorRect
        {
            Color = CoachDividerColor,
            Visible = false,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            Modulate = new Color(1f, 1f, 1f, 0f),
        };
        _vbox.AddChild(_coachDivider);

        _coachLabel = new Label
        {
            Text = "",
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            Modulate = new Color(1f, 1f, 1f, 0f),
        };
        _vbox.AddChild(_coachLabel);

        _hintDivider = new ColorRect
        {
            Color = new Color(0.910f, 0.776f, 0.376f, 0.34f),
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        _vbox.AddChild(_hintDivider);

        _hintFooterLabel = new Label
        {
            Text = "💡 Press [H] for Full Breakdown",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.MarkSubtleHint(_hintFooterLabel);
        _vbox.AddChild(_hintFooterLabel);

        ApplyScaleStyling(GetViewportSize());
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;

        _lastTickMs = Time.GetTicksMsec();
    }

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_panel)) return;
        _appliedScale = -1f;
        ApplyScaleStyling(GetViewportSize());
        if (_panel.Visible)
        {
            PositionWhisper();
        }
    }

    private Vector2 GetViewportSize() =>
        _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);

    private void CancelHoverUpgrade()
    {
        CancellationTokenSource? old = _hoverUpgradeCts;
        _hoverUpgradeCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    private void ResetCoachSection()
    {
        _coachActive = false;
        _coachAlpha = 0f;
        if (GodotObject.IsInstanceValid(_coachDivider))
        {
            _coachDivider.Visible = false;
            _coachDivider.Modulate = new Color(1f, 1f, 1f, 0f);
        }
        if (GodotObject.IsInstanceValid(_coachLabel))
        {
            _coachLabel.Visible = false;
            _coachLabel.Text = "";
            _coachLabel.Modulate = new Color(1f, 1f, 1f, 0f);
        }
    }

    public void HideImmediate()
    {
        CancelHoverUpgrade();
        ResetCoachSection();
        bool wasVis = _lastTelemetryVisible;
        string prevSurface = string.IsNullOrEmpty(_lastTelemetrySurface) ? _activeSurface : _lastTelemetrySurface;
        _alpha = 0f;
        _activeKey = "";
        _activeTier = HoverWhisperTier.None;
        _activeContext = null;
        _hoverUpgradeFired = false;
        if (GodotObject.IsInstanceValid(_panel))
        {
            _panel.Visible = false;
            _panel.Modulate = new Color(1f, 1f, 1f, 0f);
        }
        if (wasVis)
        {
            _lastTelemetryVisible = false;
            _lastTelemetryTier = HoverWhisperTier.None;
            BotSreTelemetry.RecordTutorWhisper(prevSurface, "hidden", visible: false);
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
        if (!GodotObject.IsInstanceValid(_panel)) return;

        ulong now = Time.GetTicksMsec();
        float dtMs = _lastTickMs > 0UL && now >= _lastTickMs
            ? Math.Min(100f, (float)(now - _lastTickMs))
            : 16.6f;
        _lastTickMs = now;

        if (!TutorWhatIfController.IsTutorEffectivelyEnabled
            || Entry.TutorSurfacesModal?.IsVisible == true
            || Entry.IsSmokeTest)
        {
            if (_panel.Visible) HideImmediate();
            return;
        }

        // Never show whisper while blocking Tutor modal is open
#if !WORKSHOP_BUILD
        if (Entry.TutorOverlay?.IsBlockingModalVisible == true && !AllowAlongsideBlockingModalForAudit)
#else
        if (Entry.TutorOverlay?.IsBlockingModalVisible == true)
#endif
        {
            if (_panel.Visible) HideImmediate();
            return;
        }

        bool hasHover = _controller.TryEvaluateHoveredTarget(out HoverWhisperVerdict verdict);
        if (!hasHover && Entry.TutorMapPathOverlay != null)
        {
            hasHover = Entry.TutorMapPathOverlay.TryGetWhisperVerdict(out verdict);
        }
        float targetAlpha = hasHover ? 1f : 0f;

        if (hasHover)
        {
            EnsureFontsAndScale();
            bool contentChanged = !string.Equals(_activeKey, verdict.CacheKey, StringComparison.Ordinal);
            if (contentChanged)
            {
                CancelHoverUpgrade();
                ResetCoachSection();
                _activeKey = verdict.CacheKey;
                _activeContext = verdict.Context;
                _hoverStartedMs = now;
                _hoverUpgradeFired = false;
                ApplyVerdict(verdict);
                PositionWhisper();
            }
            else
            {
                // Debounced ~350 ms hover linger async LLM upgrade
                if (EnableLlmHoverCoachNotes
                    && !_hoverUpgradeFired
                    && _activeContext != null
                    && (now - _hoverStartedMs) >= HoverLingerUpgradeDelayMs)
                {
                    _hoverUpgradeFired = true;
                    StartHoverLingerUpgrade(_activeKey, _activeContext, _activeTier);
                }

                // Reposition only if viewport, UI scale, or top-right anchor pill moved/resized
                RepositionIfAnchorChanged();
            }
        }
        else if (_hoverUpgradeCts != null)
        {
            CancelHoverUpgrade();
            _activeContext = null;
            _hoverUpgradeFired = false;
        }

        // Smooth 120ms fade-in / fade-out (zero Tween allocations!)
        float step = dtMs / FadeDurationMs;
        if (_alpha < targetAlpha)
        {
            _alpha = MathF.Min(targetAlpha, _alpha + step);
        }
        else if (_alpha > targetAlpha)
        {
            _alpha = MathF.Max(targetAlpha, _alpha - step);
        }

        if (_alpha <= 0.005f)
        {
            if (_panel.Visible)
            {
                CancelHoverUpgrade();
                ResetCoachSection();
                _panel.Visible = false;
                _activeKey = "";
                _activeTier = HoverWhisperTier.None;
                _activeContext = null;
                _hoverUpgradeFired = false;
            }
            if (_lastTelemetryVisible)
            {
                string prevSurface = string.IsNullOrEmpty(_lastTelemetrySurface) ? _activeSurface : _lastTelemetrySurface;
                _lastTelemetryVisible = false;
                _lastTelemetryTier = HoverWhisperTier.None;
                BotSreTelemetry.RecordTutorWhisper(prevSurface, "hidden", visible: false);
            }
        }
        else
        {
            if (!_panel.Visible)
            {
                _panel.Visible = true;
                PositionWhisper();
            }
            _panel.Modulate = new Color(1f, 1f, 1f, _alpha);

            // Smooth 150ms fade-in for stacked async coach note (zero Tween allocations!)
            if (_coachActive && _coachAlpha < 1f)
            {
                float coachStep = dtMs / CoachFadeDurationMs;
                _coachAlpha = MathF.Min(1f, _coachAlpha + coachStep);
                Color coachMod = new Color(1f, 1f, 1f, _coachAlpha);
                if (GodotObject.IsInstanceValid(_coachDivider))
                {
                    _coachDivider.Modulate = coachMod;
                }
                if (GodotObject.IsInstanceValid(_coachLabel))
                {
                    _coachLabel.Modulate = coachMod;
                }
            }

            if (!_lastTelemetryVisible || _lastTelemetryTier != _activeTier || !string.Equals(_lastTelemetrySurface, _activeSurface, StringComparison.Ordinal))
            {
                _lastTelemetryVisible = true;
                _lastTelemetryTier = _activeTier;
                _lastTelemetrySurface = _activeSurface;
                string tierStr = _activeTier switch
                {
                    HoverWhisperTier.GmPick => "gm_pick",
                    HoverWhisperTier.CloseAlternative => "close_alt",
                    HoverWhisperTier.Blunder => "blunder",
                    _ => "hidden",
                };
                BotSreTelemetry.RecordTutorWhisper(_activeSurface, tierStr, visible: true);
            }
        }
    }

    private void StartHoverLingerUpgrade(string keyCap, TutorCritiqueContext ctxCap, HoverWhisperTier tierCap)
    {
        CancelHoverUpgrade();
        CancellationTokenSource cts = new CancellationTokenSource();
        _hoverUpgradeCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                TutorExplanation? upgraded = await _controller.TryUpgradeHoverAsync(ctxCap, tierCap, cts.Token).ConfigureAwait(false);
                if (upgraded.HasValue && !cts.IsCancellationRequested && !string.IsNullOrWhiteSpace(upgraded.Value.Text)
                    && LocalTacticalExplainer.IsTutorUpgradeAllowed(upgraded.Value, LocalTacticalExplainer.IsCustomTutorLlmConfigured()))
                {
                    string rawCoachNote = upgraded.Value.Text;
                    Callable.From(() =>
                    {
#if !WORKSHOP_BUILD
                        if (FreezeExplanationUpdatesForAudit) return;
#endif
                        if (cts.IsCancellationRequested
                            || !GodotObject.IsInstanceValid(_panel)
                            || !GodotObject.IsInstanceValid(_bodyLabel)
                            || !GodotObject.IsInstanceValid(_coachDivider)
                            || !GodotObject.IsInstanceValid(_coachLabel))
                            return;
                        if (!string.Equals(_activeKey, keyCap, StringComparison.Ordinal))
                            return;

                        string? formattedCoach = LocalTacticalExplainer.FormatStackedCoachNote(_bodyLabel.Text, rawCoachNote);
                        if (string.IsNullOrEmpty(formattedCoach))
                            return;

                        // Keep _bodyLabel.Text permanently anchored at top — append async coach note underneath!
                        _coachLabel.Text = formattedCoach;
                        _coachActive = true;
                        _coachAlpha = 0f;
                        _coachDivider.Modulate = new Color(1f, 1f, 1f, 0f);
                        _coachLabel.Modulate = new Color(1f, 1f, 1f, 0f);
                        _coachDivider.Visible = _bodyLabel.Visible;
                        _coachLabel.Visible = true;
                        PositionWhisper();
                    }).CallDeferred();
                }
            }
            catch
            {
                // Keep rich instant grounded whisper intact on cancellation or offline LLM!
            }
        });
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

        float scale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        _appliedScale = scale;

        int padH = Sts2Theme.ScaledInt(18, scale, minPx: 14);
        int padTop = Sts2Theme.ScaledInt(13, scale, minPx: 10);
        int padBottom = Sts2Theme.ScaledInt(14, scale, minPx: 10);
        _panel.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            padH: padH, padTop: padTop, padBottom: padBottom, compact: true));
        _vbox.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(6, scale, minPx: 4));

        Color hdrColor = _activeTier switch
        {
            HoverWhisperTier.CloseAlternative => TealAccent,
            HoverWhisperTier.Blunder => CrimsonAccent,
            _ => GoldAccent,
        };
        Sts2Theme.StyleLabel(_headerLabel, fontSize: Sts2Theme.ScaledFont(19, scale), color: hdrColor, bold: true, outlineSize: 2);
        Sts2Theme.StyleLabel(_bodyLabel, fontSize: Sts2Theme.ScaledFont(17, scale), color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_coachLabel, fontSize: Sts2Theme.ScaledFont(16, scale), color: CoachTextColor, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_hintFooterLabel, fontSize: Sts2Theme.ScaledFont(14, scale, allowSubtleSmall: true), color: GoldAccent, bold: true, outlineSize: 2);
        _hintFooterLabel.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);
    }

    private void ApplyVerdict(HoverWhisperVerdict verdict)
    {
        _activeSurface = string.IsNullOrWhiteSpace(verdict.SurfaceName) ? "Unknown" : verdict.SurfaceName;
        _headerLabel.Text = verdict.Header ?? "";
        _bodyLabel.Text = verdict.Body ?? "";
        _bodyLabel.Visible = !string.IsNullOrWhiteSpace(verdict.Body);

        if (_activeTier != verdict.Tier)
        {
            _activeTier = verdict.Tier;
            Color hdrColor = verdict.Tier switch
            {
                HoverWhisperTier.CloseAlternative => TealAccent,
                HoverWhisperTier.Blunder => CrimsonAccent,
                _ => GoldAccent,
            };
            _headerLabel.AddThemeColorOverride("font_color", hdrColor);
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
        bool changed = scaleChanged
            || sizeDrift
            || vp != _lastViewportSize
            || hasAnchor != _hasLastAnchor
            || (hasAnchor && anchor!.Value != _lastAnchorRect);
        if (changed)
        {
            if (scaleChanged) ApplyScaleStyling(vp);
            PositionWhisper();
        }
    }

    private void PositionWhisper()
    {
        if (!GodotObject.IsInstanceValid(_panel)) return;
        Vector2 vp = GetViewportSize();
        _lastViewportSize = vp;

        float scale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        if (MathF.Abs(scale - _appliedScale) >= 0.005f)
        {
            ApplyScaleStyling(vp);
        }

        // Promoted 100% baseline (~1.40x effective scale): comfortably wide (~500px on 1920p) while
        // clamping strictly to vp.X * 0.34f max whisper width & preserving >= 1.18x growth from 100% -> 130%.
        float baseW = vp.X <= 1366f
            ? MathF.Min(256f, MathF.Round(vp.X * 0.24f))
            : MathF.Min(356f, MathF.Round(vp.X * 0.20f));
        float maxCapW = MathF.Min(vp.X * 0.34f, vp.X - 36f);
        float maxW = MathF.Min(Sts2Theme.ScaledPx(baseW, scale), maxCapW);
        int padH = Sts2Theme.ScaledInt(18, scale, minPx: 14);
        float innerW = MathF.Max(200f, maxW - padH * 2f);
        _headerLabel.CustomMinimumSize = new Vector2(innerW, 0f);
        _bodyLabel.CustomMinimumSize = new Vector2(innerW, 0f);
        _coachDivider.CustomMinimumSize = new Vector2(innerW, 1f);
        _coachLabel.CustomMinimumSize = new Vector2(innerW, 0f);
        _hintDivider.CustomMinimumSize = new Vector2(innerW, 1f);
        _hintFooterLabel.CustomMinimumSize = new Vector2(innerW, 0f);

        _panel.CustomMinimumSize = new Vector2(maxW, 0f);
        _panel.Size = new Vector2(maxW, 0f);
        _panel.ResetSize();

        Vector2 sz = _panel.Size;
        if (sz.X < 120f) sz.X = maxW;
        if (sz.X > maxW)
        {
            sz.X = maxW;
            _panel.Size = new Vector2(maxW, sz.Y);
        }
        if (sz.Y < 32f) sz.Y = Sts2Theme.ScaledPx(76f, scale);

        float rightMargin = vp.X <= 1366f ? 14f : 18f;
        float desiredX = MathF.Max(16f, vp.X - sz.X - rightMargin);

        // Anchor directly below whichever top-right pill is visible (Squad Crest or 🎓 Live Tutor · [?])
        Rect2? anchor = AiLobbyOverlay.Instance?.GetSquadCrestRect();
        _hasLastAnchor = anchor.HasValue;
        _lastAnchorRect = anchor ?? default;

        float desiredY;
        if (anchor.HasValue && anchor.Value.Size.Y > 8f)
        {
            desiredY = anchor.Value.End.Y + Sts2Theme.ScaledPx(8f, scale);
            // Align right edge with the top-right pill for crisp vertical framing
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
            float padBelowMeta = Sts2Theme.ScaledPx(8f, scale);
            desiredY = MathF.Max(82f, MathF.Max(topBarBottom + padBelowMeta, metaBottomY + padBelowMeta));
        }

        // Stay strictly above the combat hand and within viewport bounds
        float handTop = Sts2Theme.GetCombatHandSafeTopY(vp);
        float maxY = MathF.Max(82f, MathF.Min(vp.Y - sz.Y - 16f, handTop - sz.Y - 12f));
        desiredY = Math.Clamp(desiredY, 64f, maxY);
        // If a tall stacked whisper clamps upward into the Squad Crest pill on compact viewports, dock cleanly to its left
        if (anchor.HasValue && anchor.Value.Size.Y > 8f && desiredY < anchor.Value.End.Y + 4f)
        {
            float leftOfAnchor = anchor.Value.Position.X - sz.X - Sts2Theme.ScaledPx(10f, scale);
            if (leftOfAnchor >= 16f)
            {
                desiredX = leftOfAnchor;
            }
        }
        desiredX = Math.Clamp(desiredX, 16f, MathF.Max(16f, vp.X - sz.X - 12f));

        _panel.Position = new Vector2(desiredX, desiredY);
    }

#if !WORKSHOP_BUILD
    internal bool AllowAlongsideBlockingModalForAudit { get; set; }
    internal bool FreezeExplanationUpdatesForAudit { get; set; }
    internal HoverWhisperTier ActiveTierForQa => _activeTier;
    internal string ActiveSurfaceForQa => _activeSurface;
    internal string HeaderTextForQa => GodotObject.IsInstanceValid(_headerLabel) ? (_headerLabel.Text ?? "") : "";
    internal string BodyTextForQa => GodotObject.IsInstanceValid(_bodyLabel) ? (_bodyLabel.Text ?? "") : "";
    internal string CoachTextForQa => GodotObject.IsInstanceValid(_coachLabel) ? (_coachLabel.Text ?? "") : "";
    internal bool IsCoachVisibleForQa => GodotObject.IsInstanceValid(_coachLabel) && _coachLabel.Visible && _coachAlpha > 0.02f;
    internal Control? GetPanelControlForAudit() => GodotObject.IsInstanceValid(_panel) ? _panel : null;
    internal int GetBodyFontSizeForAudit() => GodotObject.IsInstanceValid(_bodyLabel) ? _bodyLabel.GetThemeFontSize("font_size") : 0;
    internal int GetCoachFontSizeForAudit() => GodotObject.IsInstanceValid(_coachLabel) ? _coachLabel.GetThemeFontSize("font_size") : 0;
    internal Rect2? GetPanelRectForAudit() => IsVisible ? Sts2Theme.GetScreenRect(_panel) : null;

    internal void ForceFullAlphaForAudit()
    {
        if (!GodotObject.IsInstanceValid(_panel) || !_panel.Visible) return;
        _alpha = 1f;
        _panel.Modulate = new Color(1f, 1f, 1f, 1f);
        if (_coachActive)
        {
            _coachAlpha = 1f;
            if (GodotObject.IsInstanceValid(_coachDivider)) _coachDivider.Modulate = new Color(1f, 1f, 1f, 1f);
            if (GodotObject.IsInstanceValid(_coachLabel)) _coachLabel.Modulate = new Color(1f, 1f, 1f, 1f);
        }
        Vector2 vp = GetViewportSize();
        float scale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);
        if (MathF.Abs(scale - _appliedScale) >= 0.005f || vp != _lastViewportSize)
        {
            ApplyScaleStyling(vp);
            PositionWhisper();
        }
    }
#endif
}
