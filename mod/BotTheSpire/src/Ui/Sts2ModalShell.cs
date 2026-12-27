using System;
using System.Collections.Generic;
using Godot;

namespace BotTheSpire.Ui;

/// <summary>Configuration for a <see cref="Sts2ModalShell"/> modal instance.</summary>
public sealed class Sts2ModalShellOptions
{
    public string LayerName { get; init; } = "BotTheSpireModalShell";
    public int Layer { get; init; } = Sts2ModalShellLayout.LayerModOptionsModal;
    public string ScrimName { get; init; } = "BotTheSpireModalScrim";
    public string BackButtonName { get; init; } = "BotTheSpireModalBackButton";
    public string BackButtonTooltip { get; init; } = "Back (Esc)";
    public bool ScrimBlocksInput { get; init; } = true;
    public bool ScrimClickDismisses { get; init; } = true;
    /// <summary>Optional dynamic predicate gating scrim-click dismissal (e.g. Tutor Hint vs. Critique).</summary>
    public Func<bool>? CanScrimClickDismiss { get; init; }
    public bool ShowBackButton { get; init; } = true;
    public bool AnimateOpen { get; init; } = true;
    public float ScrimAlpha { get; init; } = Sts2ModalShellLayout.ScrimAlpha;
    public bool UseXIcon { get; init; } = false;
    public Action? OnDismiss { get; init; }
}

/// <summary>
/// Single canonical native-STS2 modal chrome shell shared across ALL BotTheSpire popup modals
/// (<see cref="BotHubOverlay"/>, <see cref="ModOptionsOverlay"/>, <see cref="TutorSurfacesModal"/>,
/// <see cref="SquadSuperlativesOverlay"/>, <see cref="AiSquadAbandonConfirmModal"/>, <see cref="TutorWhatIfOverlay"/>, and <see cref="BugReportModal"/>).
///
/// Guarantees every modal presents the exact same Slay the Spire 2 visual language:
/// <list type="number">
///   <item>Full-viewport dark night-obsidian scrim (<c>rgba(4, 6, 12, 0.78)</c>) that smoothly dims the screen behind the modal.</item>
///   <item>Native STS2 red/black curved Back button with cream back-arrow icon anchored flush-left on the lower-left edge
///   (<c>scenes/ui/back_button.tscn</c> geometry &amp; textures, with crisp <c>StyleBoxFlat</c> crimson/obsidian fallback).</item>
///   <item>Centered framed <see cref="PanelContainer"/> host, smooth 180ms open fade/pop animation, viewport resize sync,
///   and edge-triggered <c>Escape</c> polling.</item>
/// </list>
/// Uses ONLY plain Godot 4 nodes (zero Control subclassing, zero P/Invokes — 100% Steam Workshop safe
/// across <c>v0.111.1</c>, <c>v0.114.0</c>, and <c>v0.115.0</c>).
/// </summary>
public sealed class Sts2ModalShell
{
    private static readonly Color FallbackNormalBg = new Color(0.369f, 0.086f, 0.094f, 0.97f);  // #5E1618 deep crimson-black
    private static readonly Color FallbackHoverBg = new Color(0.510f, 0.141f, 0.141f, 0.98f);   // #822424 lifted crimson
    private static readonly Color FallbackPressedBg = new Color(0.243f, 0.055f, 0.063f, 0.98f); // #3E0E10 dark ember
    private static readonly Color FallbackRim = new Color(0.722f, 0.263f, 0.227f, 0.96f);       // #B8433A weathered crimson rim
    private static readonly Color NativeShadowModulate = new Color(0f, 0f, 0f, 0.25098f);
    private static readonly Color NativeOutlineGold = new Color(0.941176f, 0.705882f, 0f, 1f);
    private static readonly Color NativeArrowCream = new Color(1f, 0.964706f, 0.886275f, 1f);

    // Lightweight tracker of currently open blocking Sts2ModalShell instances + last Esc dismiss time
    // so vanilla STS2 Pause/Back (NHotkeyManager._UnhandledInput / NTopBarPauseButton.OnRelease) never
    // fires underneath an open modal or on the same Esc keypress that dismissed one.
    private static readonly List<WeakReference<Sts2ModalShell>> OpenBlockingModals = new();
    private static bool _hasEscapeDismissTimestamp;
    private static ulong _lastEscapeDismissMs;

    private readonly Sts2ModalShellOptions _opts;
    private readonly Action? _onDismiss;
    private readonly ColorRect _scrim;
    private readonly PanelContainer _modal;
    private readonly Button _backBtn;
    private readonly TextureRect? _backShadow;
    private readonly TextureRect? _backOutline;
    private readonly TextureRect? _backImage;
    private readonly TextureRect? _backIcon;

    private bool _usesNativeBackTex;
    private bool _backHovered;
    private bool _backPressed;
    private bool _escWasDown;
    private bool _animating;
    private bool _scrimActive;
    private bool _backActive;
    private bool _registeredAsBlocking;
    private ulong _shownAtMs;
    private Vector2 _lastSyncedVp;
    private float _targetScrimAlpha;

    /// <summary>Records that an Esc keypress dismissed a BotTheSpire modal or popover just now.</summary>
    public static void NotifyEscapeDismissed() => NotifyEscapeDismissed(Time.GetTicksMsec());

    /// <summary>Records an Esc dismissal at <paramref name="nowMs"/> for the 250ms Pause/Back grace guard.</summary>
    public static void NotifyEscapeDismissed(ulong nowMs)
    {
        _hasEscapeDismissTimestamp = true;
        _lastEscapeDismissMs = nowMs;
    }

    /// <summary>Returns <c>true</c> if any blocking <see cref="Sts2ModalShell"/> modal is currently visible.</summary>
    public static bool HasAnyVisibleBlockingModal()
    {
        bool anyOpen = false;
        for (int i = OpenBlockingModals.Count - 1; i >= 0; i--)
        {
            if (!OpenBlockingModals[i].TryGetTarget(out Sts2ModalShell? shell)
                || !shell._registeredAsBlocking
                || !shell.IsVisible)
            {
                OpenBlockingModals.RemoveAt(i);
                continue;
            }
            anyOpen = true;
        }
        return anyOpen;
    }

    /// <summary>
    /// Returns <c>true</c> whenever ANY blocking <see cref="Sts2ModalShell"/> modal is visible OR
    /// <paramref name="nowMs"/> falls inside the 250ms grace window after an Esc dismissal.
    /// </summary>
    public static bool ShouldSuppressVanillaPause(ulong nowMs) =>
        Sts2ModalShellEscapeGuard.ShouldSuppressVanillaPause(
            HasAnyVisibleBlockingModal(),
            _hasEscapeDismissTimestamp,
            _lastEscapeDismissMs,
            nowMs);

    private void SetRegisteredAsBlocking(bool blocking)
    {
        _registeredAsBlocking = blocking;
        for (int i = OpenBlockingModals.Count - 1; i >= 0; i--)
        {
            if (!OpenBlockingModals[i].TryGetTarget(out Sts2ModalShell? shell))
            {
                OpenBlockingModals.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(shell, this))
            {
                if (!blocking)
                {
                    OpenBlockingModals.RemoveAt(i);
                }
                return;
            }
        }
        if (blocking)
        {
            OpenBlockingModals.Add(new WeakReference<Sts2ModalShell>(this));
        }
    }

    public Control Layer { get; }
    public ColorRect Scrim => _scrim;
    public PanelContainer Modal => _modal;
    public Button DismissButton => _backBtn;
    public bool UsesNativeBackTexture => _usesNativeBackTex;
    public Color TargetScrimColor => new Color(
        Sts2ModalShellLayout.ScrimR,
        Sts2ModalShellLayout.ScrimG,
        Sts2ModalShellLayout.ScrimB,
        _targetScrimAlpha);

    public bool IsVisible => GodotObject.IsInstanceValid(_modal) && _modal.Visible;

    public Sts2ModalShell(Node root, Sts2ModalShellOptions options)
    {
        _opts = options ?? new Sts2ModalShellOptions();
        _onDismiss = _opts.OnDismiss;
        _targetScrimAlpha = Math.Clamp(_opts.ScrimAlpha, 0f, 1f);

        Sts2Theme.EnsureFontsLoaded();

        Layer = OverlayHostStack.GetLayerHost(root, _opts.Layer, _opts.LayerName, OverlayScope.Global);

        // 1. Full-viewport dark translucent backdrop scrim (exact vanilla STS2 night-obsidian dim)
        _scrim = new ColorRect
        {
            Name = _opts.ScrimName,
            Visible = false,
            Color = new Color(
                Sts2ModalShellLayout.ScrimR,
                Sts2ModalShellLayout.ScrimG,
                Sts2ModalShellLayout.ScrimB,
                _targetScrimAlpha),
            Position = Vector2.Zero,
            Size = new Vector2(Sts2ModalShellLayout.RefViewportWidth, Sts2ModalShellLayout.RefViewportHeight),
            MouseFilter = _opts.ScrimBlocksInput
                ? Control.MouseFilterEnum.Stop
                : Control.MouseFilterEnum.Ignore,
        };
        if (_opts.ScrimBlocksInput && (_opts.ScrimClickDismisses || _opts.CanScrimClickDismiss != null))
        {
            _scrim.GuiInput += OnScrimGuiInput;
        }
        Layer.AddChild(_scrim);

        // 2. Centered framed modal container (caller populates children and may override panel StyleBox)
        _modal = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _modal.AddThemeStyleboxOverride("panel", Sts2Theme.MakeFrayedModalBox());
        Layer.AddChild(_modal);

        // 3. Native STS2 red/black bottom-left Back button (mounted AFTER _modal so it stays clickable above scrim)
        _backBtn = new Button
        {
            Name = _opts.BackButtonName,
            Visible = false,
            Text = "",
            TooltipText = _opts.BackButtonTooltip,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            ClipContents = false,
            Flat = true,
        };
        _backBtn.SetMeta("bot_contrast_bg", FallbackNormalBg);

        Texture2D? backTex = Sts2Theme.LoadUiTexture(Sts2Theme.TexBackButton);
        Texture2D? iconTex = Sts2Theme.LoadUiTexture(
            _opts.UseXIcon ? Sts2Theme.TexBackButtonX : Sts2Theme.TexBackButtonArrow);
        Texture2D? outlineTex = Sts2Theme.LoadUiTexture(Sts2Theme.TexBackButtonOutline);

        if (backTex != null && iconTex != null)
        {
            _usesNativeBackTex = true;
            _backBtn.SetMeta("bot_native_texture_btn", true);

            StyleBoxEmpty empty = new StyleBoxEmpty();
            _backBtn.AddThemeStyleboxOverride("normal", empty);
            _backBtn.AddThemeStyleboxOverride("hover", empty);
            _backBtn.AddThemeStyleboxOverride("pressed", empty);
            _backBtn.AddThemeStyleboxOverride("focus", empty);

            _backShadow = new TextureRect
            {
                Name = "Shadow",
                Texture = backTex,
                Modulate = NativeShadowModulate,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _backBtn.AddChild(_backShadow);

            if (outlineTex != null)
            {
                _backOutline = new TextureRect
                {
                    Name = "Outline",
                    Texture = outlineTex,
                    Modulate = new Color(NativeOutlineGold.R, NativeOutlineGold.G, NativeOutlineGold.B, 0f),
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                };
                _backBtn.AddChild(_backOutline);
            }

            _backImage = new TextureRect
            {
                Name = "Image",
                Texture = backTex,
                Modulate = Colors.White,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _backBtn.AddChild(_backImage);

            _backIcon = new TextureRect
            {
                Name = "Icon",
                Texture = iconTex,
                Modulate = NativeArrowCream,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _backImage.AddChild(_backIcon);
        }
        else
        {
            ApplyFallbackBackButtonStyle(1f);
        }

        _backBtn.MouseEntered += () =>
        {
            _backHovered = true;
            ApplyBackButtonVisualState();
        };
        _backBtn.MouseExited += () =>
        {
            _backHovered = false;
            _backPressed = false;
            ApplyBackButtonVisualState();
        };
        _backBtn.ButtonDown += () =>
        {
            _backPressed = true;
            ApplyBackButtonVisualState();
        };
        _backBtn.ButtonUp += () =>
        {
            _backPressed = false;
            ApplyBackButtonVisualState();
        };
        _backBtn.Pressed += () => _onDismiss?.Invoke();
        Layer.AddChild(_backBtn);
    }

    public Vector2 GetViewportSize() =>
        Layer.GetViewport()?.GetVisibleRect().Size
        ?? new Vector2(Sts2ModalShellLayout.RefViewportWidth, Sts2ModalShellLayout.RefViewportHeight);

    /// <summary>Shows the modal chrome (dark scrim + native Back button + optional smooth open animation).</summary>
    public void Show(
        Vector2? viewportSize = null,
        bool? animate = null,
        bool? showScrim = null,
        bool? showBackButton = null)
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;
        Vector2 vp = viewportSize ?? GetViewportSize();
        bool useScrim = showScrim ?? true;
        bool useBack = showBackButton ?? _opts.ShowBackButton;
        bool doAnim = animate ?? _opts.AnimateOpen;

        _scrimActive = useScrim;
        _backActive = useBack;
        _backHovered = false;
        _backPressed = false;
        ApplyBackButtonVisualState();

        SyncScrimAndBackButton(vp);

        _shownAtMs = Time.GetTicksMsec();
        if (doAnim)
        {
            _animating = true;
            if (useScrim && GodotObject.IsInstanceValid(_scrim))
            {
                _scrim.Color = new Color(
                    Sts2ModalShellLayout.ScrimR,
                    Sts2ModalShellLayout.ScrimG,
                    Sts2ModalShellLayout.ScrimB,
                    0f);
                _scrim.Visible = true;
            }
            else if (GodotObject.IsInstanceValid(_scrim))
            {
                _scrim.Visible = false;
            }
            _modal.Modulate = new Color(1f, 1f, 1f, Sts2ModalShellLayout.OpenStartCardAlpha);
            float s0 = Sts2ModalShellLayout.OpenStartScale;
            _modal.Scale = new Vector2(s0, s0);
            if (_backActive && GodotObject.IsInstanceValid(_backBtn))
            {
                _backBtn.Modulate = new Color(1f, 1f, 1f, 0.1f);
                _backBtn.Visible = true;
            }
            else if (GodotObject.IsInstanceValid(_backBtn))
            {
                _backBtn.Visible = false;
            }
        }
        else
        {
            _animating = false;
            if (GodotObject.IsInstanceValid(_scrim))
            {
                _scrim.Color = TargetScrimColor;
                _scrim.Visible = useScrim;
            }
            _modal.Modulate = Colors.White;
            _modal.Scale = Vector2.One;
            _modal.PivotOffset = Vector2.Zero;
            if (GodotObject.IsInstanceValid(_backBtn))
            {
                _backBtn.Modulate = Colors.White;
                _backBtn.Visible = useBack;
            }
        }

        _modal.Visible = true;
        SetRegisteredAsBlocking(useScrim || useBack);
    }

    /// <summary>Hides the modal, dark scrim, and left-side Back button immediately.</summary>
    public void Hide()
    {
        _animating = false;
        _scrimActive = false;
        _backActive = false;
        _backHovered = false;
        _backPressed = false;
        SetRegisteredAsBlocking(false);
        if (GodotObject.IsInstanceValid(_modal))
        {
            _modal.Visible = false;
            _modal.Modulate = Colors.White;
            _modal.Scale = Vector2.One;
            _modal.PivotOffset = Vector2.Zero;
        }
        if (GodotObject.IsInstanceValid(_scrim))
        {
            _scrim.Visible = false;
        }
        if (GodotObject.IsInstanceValid(_backBtn))
        {
            _backBtn.Visible = false;
            _backBtn.Modulate = Colors.White;
            ApplyBackButtonVisualState();
        }
    }

    /// <summary>Advances the smooth open fade/scale transition and keeps scrim/Back button sized to viewport.</summary>
    public void TickAnimation(Vector2? viewportSize = null)
    {
        if (!IsVisible) return;

        Vector2 vp = viewportSize ?? GetViewportSize();
        if (vp.X > 100f && vp.Y > 100f && vp.DistanceSquaredTo(_lastSyncedVp) > 1f)
        {
            SyncScrimAndBackButton(vp);
        }

        if (!_animating) return;

        ulong now = Time.GetTicksMsec();
        ulong ageMs = now >= _shownAtMs ? now - _shownAtMs : Sts2ModalShellLayout.FadeInDurationMs;
        if (ageMs >= Sts2ModalShellLayout.FadeInDurationMs)
        {
            _animating = false;
            if (_scrimActive && GodotObject.IsInstanceValid(_scrim))
            {
                _scrim.Color = TargetScrimColor;
            }
            if (GodotObject.IsInstanceValid(_modal))
            {
                _modal.Modulate = Colors.White;
                _modal.Scale = Vector2.One;
                _modal.PivotOffset = Vector2.Zero;
            }
            if (_backActive && GodotObject.IsInstanceValid(_backBtn))
            {
                _backBtn.Modulate = Colors.White;
            }
            return;
        }

        float ease = Sts2ModalShellLayout.ComputeEaseOut(ageMs);
        if (_scrimActive && GodotObject.IsInstanceValid(_scrim))
        {
            _scrim.Color = new Color(
                Sts2ModalShellLayout.ScrimR,
                Sts2ModalShellLayout.ScrimG,
                Sts2ModalShellLayout.ScrimB,
                Sts2ModalShellLayout.ComputeScrimAlphaAtAge(ageMs, _targetScrimAlpha));
        }
        if (GodotObject.IsInstanceValid(_modal))
        {
            _modal.Modulate = new Color(1f, 1f, 1f, Sts2ModalShellLayout.ComputeCardAlphaAtAge(ageMs));
            Vector2 sz = _modal.Size;
            if (sz.X > 10f && sz.Y > 10f)
            {
                float sc = Sts2ModalShellLayout.ComputeCardScaleAtAge(ageMs);
                _modal.PivotOffset = sz * 0.5f;
                _modal.Scale = new Vector2(sc, sc);
            }
        }
        if (_backActive && GodotObject.IsInstanceValid(_backBtn))
        {
            _backBtn.Modulate = new Color(1f, 1f, 1f, Math.Clamp(0.1f + 0.9f * ease, 0.1f, 1f));
        }
    }

    /// <summary>Resizes the dark scrim to fill the viewport and positions the native left-side Back button.</summary>
    public void SyncScrimAndBackButton(Vector2 vp)
    {
        if (vp.X <= 10f || vp.Y <= 10f) return;
        _lastSyncedVp = vp;

        if (GodotObject.IsInstanceValid(_scrim))
        {
            _scrim.Position = Vector2.Zero;
            _scrim.Size = vp;
        }

        if (!GodotObject.IsInstanceValid(_backBtn)) return;

        Sts2BackButtonLayout lay = Sts2ModalShellLayout.ComputeBackButtonLayout(vp.X, vp.Y);
        _backBtn.Position = new Vector2(lay.HitRect.X, lay.HitRect.Y);
        _backBtn.Size = new Vector2(lay.HitRect.Width, lay.HitRect.Height);
        _backBtn.CustomMinimumSize = new Vector2(lay.HitRect.Width, lay.HitRect.Height);
        _backBtn.PivotOffset = new Vector2(0f, lay.HitRect.Height * 0.5f);

        if (_usesNativeBackTex)
        {
            ApplyRect(_backShadow, lay.ShadowRect);
            ApplyRect(_backOutline, lay.OutlineRect);
            ApplyRect(_backImage, lay.ImageRect);
            ApplyRect(_backIcon, lay.IconRect);
        }
        else
        {
            ApplyFallbackBackButtonStyle(lay.ViewportScale);
        }
    }

    /// <summary>Positions the centered modal card via <see cref="Sts2ModalShellLayout.ComputeCenteredModalRect"/>.</summary>
    public void PositionModal(
        Vector2 vp,
        float cardW,
        float cardH,
        float verticalBias = 0.48f,
        bool avoidBackButton = true,
        float? gameOverButtonsTopY = null,
        float minGameOverGapPx = EndGameRecapReopenHelper.MinGameOverButtonGapPx)
    {
        SyncScrimAndBackButton(vp);
        if (!GodotObject.IsInstanceValid(_modal)) return;
        UiRectBounds r = Sts2ModalShellLayout.ComputeCenteredModalRect(
            vp.X,
            vp.Y,
            cardW,
            cardH,
            verticalBias: verticalBias,
            avoidBackButton: avoidBackButton && _backActive,
            gameOverButtonsTopY: gameOverButtonsTopY,
            minGameOverGapPx: minGameOverGapPx);
        _modal.Position = new Vector2(r.X, r.Y);
    }

    /// <summary>Returns <c>true</c> on the rising edge of <see cref="Key.Escape"/>.</summary>
    public bool PollEscapeEdge()
    {
        bool escDown = Input.IsKeyPressed(Key.Escape);
        bool escEdge = escDown && !_escWasDown;
        _escWasDown = escDown;
        if (escEdge && IsVisible)
        {
            NotifyEscapeDismissed();
        }
        return escEdge;
    }

    /// <summary>Snapshots Escape state on open so a held key cannot immediately dismiss frame 0.</summary>
    public void ResetEscapeEdge()
    {
        _escWasDown = Input.IsKeyPressed(Key.Escape);
    }

    public Rect2? GetBackButtonRect() =>
        IsVisible && _backActive && GodotObject.IsInstanceValid(_backBtn) && _backBtn.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_backBtn)
            : null;

    public Rect2? GetModalRect() =>
        IsVisible && GodotObject.IsInstanceValid(_modal)
            ? Sts2Theme.GetScreenRect(_modal)
            : null;

    public void SetBackButtonTooltip(string tooltip)
    {
        if (GodotObject.IsInstanceValid(_backBtn))
        {
            _backBtn.TooltipText = tooltip ?? "";
        }
    }

    private void OnScrimGuiInput(InputEvent @event)
    {
        if (!IsVisible) return;
        if (@event is not InputEventMouseButton mb || !mb.Pressed || mb.ButtonIndex != MouseButton.Left) return;
        bool allowed = _opts.CanScrimClickDismiss != null
            ? _opts.CanScrimClickDismiss()
            : _opts.ScrimClickDismisses;
        if (allowed)
        {
            _onDismiss?.Invoke();
        }
    }

    private void ApplyBackButtonVisualState()
    {
        if (!GodotObject.IsInstanceValid(_backBtn)) return;
        if (!_usesNativeBackTex) return;

        float scale = _backPressed ? 0.96f : (_backHovered ? 1.06f : 1.0f);
        _backBtn.Scale = new Vector2(scale, scale);

        if (GodotObject.IsInstanceValid(_backOutline))
        {
            float glowA = _backPressed ? 0.55f : (_backHovered ? 0.96f : 0f);
            _backOutline.Modulate = new Color(NativeOutlineGold.R, NativeOutlineGold.G, NativeOutlineGold.B, glowA);
        }
        if (GodotObject.IsInstanceValid(_backImage))
        {
            _backImage.Modulate = _backPressed
                ? new Color(0.84f, 0.80f, 0.78f, 1f)
                : (_backHovered ? new Color(1.12f, 1.08f, 1.04f, 1f) : Colors.White);
        }
    }

    private void ApplyFallbackBackButtonStyle(float vs)
    {
        _backBtn.Flat = false;
        _backBtn.Text = "← Back";
        int padL = Math.Max(14, (int)MathF.Round(20f * vs));
        int padR = Math.Max(16, (int)MathF.Round(22f * vs));
        int padV = Math.Max(8, (int)MathF.Round(10f * vs));

        static StyleBoxFlat MakeTabBox(Color bg, Color border, int pL, int pR, int pV, int shadow) => new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            BorderWidthLeft = 0,
            BorderWidthTop = 2,
            BorderWidthRight = 2,
            BorderWidthBottom = 2,
            CornerRadiusTopLeft = 0,
            CornerRadiusBottomLeft = 0,
            CornerRadiusTopRight = 12,
            CornerRadiusBottomRight = 12,
            ContentMarginLeft = pL,
            ContentMarginRight = pR,
            ContentMarginTop = pV,
            ContentMarginBottom = pV,
            ShadowColor = new Color(0.02f, 0.03f, 0.05f, 0.58f),
            ShadowSize = shadow,
            ShadowOffset = new Vector2(2f, 3f),
        };

        _backBtn.AddThemeStyleboxOverride("normal", MakeTabBox(FallbackNormalBg, FallbackRim, padL, padR, padV, shadow: 6));
        _backBtn.AddThemeStyleboxOverride("hover", MakeTabBox(FallbackHoverBg, Sts2Theme.GoldText, padL, padR, padV, shadow: 8));
        _backBtn.AddThemeStyleboxOverride("pressed", MakeTabBox(FallbackPressedBg, FallbackRim, padL, padR, padV, shadow: 2));
        _backBtn.AddThemeStyleboxOverride("focus", MakeTabBox(FallbackHoverBg, Sts2Theme.GoldText, padL, padR, padV, shadow: 6));

        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) _backBtn.AddThemeFontOverride("font", f);
        _backBtn.AddThemeFontSizeOverride("font_size", Math.Max(16, (int)MathF.Round(21f * vs)));
        _backBtn.AddThemeColorOverride("font_color", Sts2Theme.ParchmentText);
        _backBtn.AddThemeColorOverride("font_hover_color", Sts2Theme.GoldText);
        _backBtn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        _backBtn.AddThemeColorOverride("font_focus_color", Sts2Theme.ParchmentText);
        _backBtn.AddThemeConstantOverride("outline_size", 2);
        _backBtn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);
    }

    private static void ApplyRect(Control? ctrl, UiRectBounds rect)
    {
        if (ctrl == null || !GodotObject.IsInstanceValid(ctrl)) return;
        ctrl.Position = new Vector2(rect.X, rect.Y);
        ctrl.Size = new Vector2(rect.Width, rect.Height);
    }
}
