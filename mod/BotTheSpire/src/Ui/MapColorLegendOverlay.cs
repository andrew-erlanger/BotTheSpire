using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Driver;
using BotTheSpire.Net;

namespace BotTheSpire.Ui;

/// <summary>
/// Native STS2 obsidian-and-brass Map Drawing Color Legend ("MAP PENS") overlay.
/// Shown ONLY while <see cref="NMapScreen"/> is open in runs with &gt;= 2 players
/// (works in Solo+Bots, Hybrid Steam MP Host, modded PC Friend Client Display Mode,
/// and standard Steam MP). Uses the exact per-seat pen ink from <see cref="SeatColorPalette"/> that our
/// <see cref="NMapDrawings.CreateLineForPlayer"/> postfix paints (distinct even for duplicate characters),
/// 100% click-through (<see cref="Control.MouseFilterEnum.Ignore"/>), dynamic keepout-aware
/// placement, smooth open/close fade, and zero steady-state per-frame allocations.
/// </summary>
public sealed class MapColorLegendOverlay : IDisposable
{
    public static MapColorLegendOverlay? Instance { get; private set; }

    private const int MaxRows = 8;
    private const ulong ActivityWindowMs = 3_000UL;
    private const ulong ActivityFadeTailMs = 900UL;
    private const ulong SyncIntervalMs = 350UL;
    private const ulong RepositionIntervalMs = 250UL;
    private const float FadeInSec = 0.16f;
    private const float FadeOutSec = 0.12f;

    private static readonly Color DividerColor = Sts2Theme.HairlineDivider;
    private static readonly Color SwatchBorderColor = new Color(0.06f, 0.10f, 0.12f, 0.92f);

    private sealed class LegendRow
    {
        public HBoxContainer Root = null!;
        public Panel SwatchPanel = null!;
        public StyleBoxFlat SwatchStyle = null!;
        public TextureRect Portrait = null!;
        public Label NameLabel = null!;
        public Panel ActivityDot = null!;
        public StyleBoxFlat ActivityDotStyle = null!;

        public ulong LastNetId;
        public string LastCharEntry = "";
        public string LastDisplayName = "";
        public Color LastPenColor;
        public bool LastIsLocal;
        public bool LastDotVisible;
        public float LastDotAlpha = -1f;
    }

    private readonly Config _cfg;
    private readonly Control _layer;
    private readonly PanelContainer _card;
    private readonly VBoxContainer _vbox;
    private readonly Label _titleLabel;
    private readonly ColorRect _divider;
    private readonly LegendRow[] _rows = new LegendRow[MaxRows];
    private readonly Rect2[] _keepoutsScratch = new Rect2[10];

    private int _activeRowCount;
    private bool _wasRunInProgress;
    private bool _wasShowing;
    private bool _fontsAppliedOnce;
    private bool _layoutDirty = true;
    private float _alpha;
    private float _lastAppliedAlpha = -1f;
    private float _lastUiScale = -1f;
    private ulong _lastTickMs;
    private ulong _lastSyncMs;
    private ulong _lastRepositionMs;
    private Vector2 _lastViewportSize;
    private bool _disposed;

    public bool IsVisible => !_disposed && GodotObject.IsInstanceValid(_card) && _card.Visible;

    /// <summary>
    /// Returns the live screen-space bounding box of the visible "MAP PENS" legend card,
    /// or null when hidden, so map doodlers never draw underneath or behind it.
    /// </summary>
    public Rect2? GetCardScreenRect()
    {
        if (_disposed || !GodotObject.IsInstanceValid(_card) || !_card.Visible || _alpha <= 0.05f)
        {
            return null;
        }
        Vector2 sz = _card.Size;
        if (sz.X < 10f || sz.Y < 10f) return null;
        return new Rect2(_card.Position, sz);
    }

    public MapColorLegendOverlay(Node root, Config cfg)
    {
        Instance = this;
        _cfg = cfg;
        Sts2Theme.EnsureFontsLoaded();

        _layer = OverlayHostStack.GetLayerHost(root, 107, "BotTheSpireMapColorLegend", OverlayScope.InRunUnderCapstone);

        _card = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            Modulate = new Color(1f, 1f, 1f, 0f),
        };
        _card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            tint: new Color(0.95f, 0.98f, 1.0f, 0.96f),
            padH: 14,
            padV: 11,
            compact: true));
        _layer.AddChild(_card);

        _vbox = new VBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        _vbox.AddThemeConstantOverride("separation", 5);
        _card.AddChild(_vbox);

        _titleLabel = new Label
        {
            Text = "MAP PENS",
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleLabel(_titleLabel, fontSize: 13, color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        _vbox.AddChild(_titleLabel);

        _divider = new ColorRect
        {
            Color = DividerColor,
            CustomMinimumSize = new Vector2(0, 1),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        _vbox.AddChild(_divider);

        for (int i = 0; i < MaxRows; i++)
        {
            LegendRow row = CreateRow();
            _rows[i] = row;
            _vbox.AddChild(row.Root);
        }

        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private void OnUiScaleChanged()
    {
        _lastUiScale = -1f;
        if (!GodotObject.IsInstanceValid(_card)) return;
        Vector2 vp = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        UpdateResponsiveSizing(vp);
        if (_card.Visible && NMapScreen.Instance is NMapScreen mapScreen && GodotObject.IsInstanceValid(mapScreen))
        {
            PositionCard(mapScreen, vp);
        }
    }

    private LegendRow CreateRow()
    {
        HBoxContainer root = new HBoxContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        root.AddThemeConstantOverride("separation", 7);

        StyleBoxFlat swatchStyle = new StyleBoxFlat
        {
            BgColor = Sts2Theme.GoldText,
            BorderColor = SwatchBorderColor,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
        };
        Panel swatch = new Panel
        {
            CustomMinimumSize = new Vector2(20, 8),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        swatch.AddThemeStyleboxOverride("panel", swatchStyle);
        root.AddChild(swatch);

        TextureRect portrait = new TextureRect
        {
            Visible = false,
            CustomMinimumSize = new Vector2(18, 18),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        root.AddChild(portrait);

        Label nameLbl = new Label
        {
            Text = "",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleLabel(nameLbl, fontSize: 12, color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        root.AddChild(nameLbl);

        StyleBoxFlat dotStyle = new StyleBoxFlat
        {
            BgColor = Sts2Theme.GoldText,
            BorderColor = SwatchBorderColor,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
            ShadowColor = _cfg.LowSpecMode ? Colors.Transparent : new Color(0.04f, 0.07f, 0.09f, 0.45f),
            ShadowSize = _cfg.LowSpecMode ? 0 : 2,
        };
        Panel dot = new Panel
        {
            Visible = false,
            CustomMinimumSize = new Vector2(7, 7),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        dot.AddThemeStyleboxOverride("panel", dotStyle);
        root.AddChild(dot);

        return new LegendRow
        {
            Root = root,
            SwatchPanel = swatch,
            SwatchStyle = swatchStyle,
            Portrait = portrait,
            NameLabel = nameLbl,
            ActivityDot = dot,
            ActivityDotStyle = dotStyle,
        };
    }

    public void Tick()
    {
        if (_disposed || !GodotObject.IsInstanceValid(_layer) || !GodotObject.IsInstanceValid(_card))
        {
            return;
        }

        ulong nowMs = Time.GetTicksMsec();
        float dt = _lastTickMs > 0 && nowMs >= _lastTickMs
            ? Math.Clamp((nowMs - _lastTickMs) / 1000f, 0f, 0.1f)
            : 0.016f;
        _lastTickMs = nowMs;

        RunManager? rm = RunManager.Instance;
        bool inRun = rm != null && rm.IsInProgress;
        if (!inRun)
        {
            if (_wasRunInProgress)
            {
                _wasRunInProgress = false;
                MapDoodleCoordinator.ClearDrawActivityHistory();
            }
            if (_card.Visible || _alpha > 0f)
            {
                _alpha = 0f;
                _lastAppliedAlpha = 0f;
                _wasShowing = false;
                _card.Visible = false;
                _card.Modulate = new Color(1f, 1f, 1f, 0f);
            }
            return;
        }
        _wasRunInProgress = true;

        RunState? run = rm!.State;
        IReadOnlyList<Player>? players = run?.Players;
        NMapScreen? mapScreen = NMapScreen.Instance;
        bool mapOpen = mapScreen != null
            && GodotObject.IsInstanceValid(mapScreen)
            && mapScreen.IsOpen;
        bool shouldShow = _cfg.ShowMapColorLegend && mapOpen && players != null && players.Count >= 2;

        if (!shouldShow && !_card.Visible && _alpha <= 0f)
        {
            return;
        }

        if (shouldShow)
        {
            if (!_fontsAppliedOnce)
            {
                Sts2Theme.EnsureFontsLoaded();
                if (Sts2Theme.BodyFont != null)
                {
                    _fontsAppliedOnce = true;
                    ApplyFonts();
                }
            }

            Vector2 vpSize = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
            if (vpSize != _lastViewportSize)
            {
                _lastViewportSize = vpSize;
                UpdateResponsiveSizing(vpSize);
                _layoutDirty = true;
            }

            bool justOpened = !_wasShowing;
            _wasShowing = true;

            if (justOpened || nowMs - _lastSyncMs >= SyncIntervalMs)
            {
                _lastSyncMs = nowMs;
                if (SyncPlayers(players!, rm))
                {
                    _layoutDirty = true;
                }
            }

            if (_layoutDirty || justOpened || nowMs - _lastRepositionMs >= RepositionIntervalMs)
            {
                _lastRepositionMs = nowMs;
                if (_layoutDirty)
                {
                    _card.ResetSize();
                    _layoutDirty = false;
                }
                PositionCard(mapScreen!, vpSize);
            }

            UpdateActivityDots(mapScreen!.Drawings, nowMs);

            _alpha = Math.Min(1f, _alpha + dt / FadeInSec);
            if (!_card.Visible)
            {
                _card.Visible = true;
            }
            ApplyAlphaIfChanged();
        }
        else
        {
            _wasShowing = false;
            _alpha = Math.Max(0f, _alpha - dt / FadeOutSec);
            ApplyAlphaIfChanged();
            if (_alpha <= 0.005f)
            {
                _alpha = 0f;
                _lastAppliedAlpha = 0f;
                _card.Visible = false;
            }
        }
    }

    private void ApplyAlphaIfChanged()
    {
        if (Math.Abs(_alpha - _lastAppliedAlpha) < 0.003f) return;
        _lastAppliedAlpha = _alpha;
        _card.Modulate = new Color(1f, 1f, 1f, _alpha);
    }

    private void ApplyFonts()
    {
        float scale = _lastUiScale > 0f ? _lastUiScale : 1f;
        Sts2Theme.StyleLabel(_titleLabel, Sts2Theme.ScaledFont(13, scale), Sts2Theme.GoldText, bold: true, outlineSize: 2);
        int rowFontPx = Sts2Theme.ScaledFont(13, scale);
        for (int i = 0; i < MaxRows; i++)
        {
            LegendRow row = _rows[i];
            Color c = row.LastIsLocal ? Sts2Theme.GoldText : Sts2Theme.ParchmentText;
            Sts2Theme.StyleLabel(row.NameLabel, rowFontPx, c, bold: row.LastIsLocal, outlineSize: 1);
        }
    }

    private void UpdateResponsiveSizing(Vector2 vpSize)
    {
        float scale = Sts2Theme.GetEffectiveUiScale(vpSize, _cfg);
        if (Math.Abs(scale - _lastUiScale) < 0.01f) return;
        _lastUiScale = scale;

        int titleFontPx = Sts2Theme.ScaledFont(13, scale);
        int rowFontPx = Sts2Theme.ScaledFont(13, scale);
        int iconPx = Sts2Theme.ScaledInt(18, scale, 15);
        int swatchW = Sts2Theme.ScaledInt(20, scale, 16);
        int swatchH = Sts2Theme.ScaledInt(8, scale, 6);
        int dotPx = Sts2Theme.ScaledInt(7, scale, 6);
        float minCardW = vpSize.X <= 1366f ? Sts2Theme.ScaledPx(176f, scale) : Sts2Theme.ScaledPx(200f, scale);

        _card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            tint: new Color(0.95f, 0.98f, 1.0f, 0.96f),
            padH: Sts2Theme.ScaledInt(14, scale, 10),
            padV: Sts2Theme.ScaledInt(11, scale, 8),
            compact: true));
        _vbox.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(5, scale, 3));
        _card.CustomMinimumSize = new Vector2(minCardW, 0f);
        Sts2Theme.StyleLabel(_titleLabel, titleFontPx, Sts2Theme.GoldText, bold: true, outlineSize: 2);

        for (int i = 0; i < MaxRows; i++)
        {
            LegendRow row = _rows[i];
            row.SwatchPanel.CustomMinimumSize = new Vector2(swatchW, swatchH);
            row.Portrait.CustomMinimumSize = new Vector2(iconPx, iconPx);
            row.ActivityDot.CustomMinimumSize = new Vector2(dotPx, dotPx);
            Color c = row.LastIsLocal ? Sts2Theme.GoldText : Sts2Theme.ParchmentText;
            Sts2Theme.StyleLabel(row.NameLabel, rowFontPx, c, bold: row.LastIsLocal, outlineSize: 1);
        }
    }

    /// <summary>
    /// Updates row contents ONLY when player identity, character, pen color, or display name changed.
    /// Returns true if card dimensions may have changed.
    /// </summary>
    private bool SyncPlayers(IReadOnlyList<Player> players, RunManager rm)
    {
        bool changed = false;
        int count = Math.Min(players.Count, MaxRows);
        if (count != _activeRowCount)
        {
            _activeRowCount = count;
            changed = true;
        }

        AiPartyRun? party = AiPartyRun.Current;
        ulong localNetId = 0UL;
        PlatformType platform = PlatformType.None;
        try
        {
            var netSvc = rm.NetService;
            if (netSvc != null)
            {
                localNetId = netSvc.NetId;
                platform = netSvc.Platform;
            }
        }
        catch { }

        float scale = _lastUiScale > 0f ? _lastUiScale : 1f;
        int rowFontPx = Sts2Theme.ScaledFont(12, scale);
        // Same resolver as the real pen (MapDoodleCoordinator.CreateLineForPlayerPostfix): swatches match lines 1-to-1.
        SeatColor[] seatColors = SeatColorPalette.AssignAll(SeatColors.PartyOf(players));

        for (int i = 0; i < count; i++)
        {
            Player p = players[i];
            LegendRow row = _rows[i];
            if (!row.Root.Visible)
            {
                row.Root.Visible = true;
                changed = true;
            }

            ulong netId = p.NetId;
            string charEntry = p.Character?.Id.Entry ?? "";
            Color penColor = SeatColors.ToGodot(seatColors[i].Ink);

            bool isAi = (party != null && party.IsAiSeat(i)) || HybridHostBridge.IsBotPeer(netId);
            bool isLocal = !isAi && (localNetId != 0UL
                ? netId == localNetId
                : (party != null ? i == party.LocalSeat : i == 0));

            string displayName = ResolvePlayerDisplayName(p, i, charEntry, isAi, isLocal, party, platform);

            if (row.LastNetId != netId)
            {
                row.LastNetId = netId;
                row.LastDotVisible = false;
                row.LastDotAlpha = -1f;
                row.ActivityDot.Visible = false;
            }

            if (row.LastPenColor != penColor)
            {
                row.LastPenColor = penColor;
                row.SwatchStyle.BgColor = penColor;
                Color dotColor = penColor;
                dotColor.A = 1f;
                row.ActivityDotStyle.BgColor = dotColor;
                if (!_cfg.LowSpecMode)
                {
                    row.ActivityDotStyle.ShadowColor = new Color(0.04f, 0.07f, 0.09f, 0.45f);
                }
            }

            bool portraitInvalid = row.Portrait.Texture != null && !GodotObject.IsInstanceValid(row.Portrait.Texture);
            if (!string.Equals(row.LastCharEntry, charEntry, StringComparison.OrdinalIgnoreCase) || portraitInvalid)
            {
                row.LastCharEntry = charEntry;
                Texture2D? icon = Sts2Theme.GetCharacterIcon(charEntry);
                bool validIcon = icon != null && GodotObject.IsInstanceValid(icon);
                row.Portrait.Texture = validIcon ? icon : null;
                row.Portrait.Visible = validIcon;
                changed = true;
            }

            if (row.LastIsLocal != isLocal)
            {
                row.LastIsLocal = isLocal;
                Color textColor = isLocal ? Sts2Theme.GoldText : Sts2Theme.ParchmentText;
                Sts2Theme.StyleLabel(row.NameLabel, rowFontPx, textColor, bold: isLocal, outlineSize: 1);
            }

            if (!string.Equals(row.LastDisplayName, displayName, StringComparison.Ordinal))
            {
                row.LastDisplayName = displayName;
                row.NameLabel.Text = displayName;
                changed = true;
            }
        }

        for (int i = count; i < MaxRows; i++)
        {
            LegendRow row = _rows[i];
            if (row.Root.Visible)
            {
                row.Root.Visible = false;
                row.LastNetId = 0UL;
                row.LastDotVisible = false;
                row.ActivityDot.Visible = false;
                changed = true;
            }
        }

        return changed;
    }

    private static string ResolvePlayerDisplayName(
        Player player,
        int seat,
        string charEntry,
        bool isAi,
        bool isLocal,
        AiPartyRun? party,
        PlatformType platform)
    {
        if (isAi)
        {
            string baseName = "";
            if (party != null && party.IsAiSeat(seat))
            {
                baseName = party.GetSeatDisplayName(seat);
            }
            else if (HybridHostBridge.TryGetBotDisplayName(player.NetId, out string syncedName))
            {
                baseName = syncedName;
            }
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = Config.FormatCharTitle(charEntry);
            }
            baseName = TrimDisplayName(baseName, 15);
            return baseName + " (AI)";
        }

        if (isLocal)
        {
            return "You";
        }

        if (platform != PlatformType.None && player.NetId != 0UL)
        {
            try
            {
                string? rawName = PlatformUtil.GetPlayerName(platform, player.NetId);
                if (!string.IsNullOrWhiteSpace(rawName))
                {
                    string trimmed = rawName.Trim();
                    if (!ulong.TryParse(trimmed, out _)
                        && !string.Equals(trimmed, "Unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        return TrimDisplayName(trimmed, 18);
                    }
                }
            }
            catch { }
        }

        string fallback = Config.FormatCharTitle(charEntry);
        return string.IsNullOrWhiteSpace(fallback) ? $"Player {seat + 1}" : fallback;
    }

    private static string TrimDisplayName(string raw, int maxChars)
    {
        string s = raw.Trim();
        if (s.Length <= maxChars) return s;
        return s.Substring(0, maxChars - 1).TrimEnd() + "…";
    }

    /// <summary>
    /// Updates subtle active pen indicator dots with ZERO heap allocations and ZERO side effects
    /// (reads <c>NMapDrawings._drawingStates</c> directly instead of calling <c>IsDrawing()</c>,
    /// which would lazily instantiate SubViewports for players who have never drawn).
    /// </summary>
    private void UpdateActivityDots(NMapDrawings? drawings, ulong nowMs)
    {
        List<NMapDrawings.DrawingState>? states = null;
        if (drawings != null && GodotObject.IsInstanceValid(drawings))
        {
            states = drawings._drawingStates;
        }

        for (int i = 0; i < _activeRowCount; i++)
        {
            LegendRow row = _rows[i];
            ulong netId = row.LastNetId;
            if (netId == 0UL) continue;

            bool activelyDrawing = false;
            if (states != null)
            {
                int sc = states.Count;
                for (int j = 0; j < sc; j++)
                {
                    NMapDrawings.DrawingState st = states[j];
                    if (st != null && st.playerId == netId && st.IsDrawing && st.CurrentDrawingMode != DrawingMode.Erasing)
                    {
                        activelyDrawing = true;
                        break;
                    }
                }
            }

            ulong lastDrawMs = MapDoodleCoordinator.GetLastDrawActivityMs(netId);
            ulong elapsedMs = (!activelyDrawing && lastDrawMs > 0UL && nowMs >= lastDrawMs)
                ? (nowMs - lastDrawMs)
                : ulong.MaxValue;

            bool showDot = activelyDrawing || elapsedMs <= ActivityWindowMs;
            if (!showDot)
            {
                if (row.LastDotVisible)
                {
                    row.LastDotVisible = false;
                    row.LastDotAlpha = 0f;
                    row.ActivityDot.Visible = false;
                }
                continue;
            }

            float dotAlpha;
            if (activelyDrawing)
            {
                // Gentle pulse between 0.65 and 1.0 while pen is down
                float phase = (nowMs % 700UL) / 700f * MathF.Tau;
                dotAlpha = 0.82f + 0.18f * MathF.Sin(phase);
            }
            else if (elapsedMs > ActivityWindowMs - ActivityFadeTailMs)
            {
                float rem = (float)(ActivityWindowMs - elapsedMs) / ActivityFadeTailMs;
                dotAlpha = Math.Clamp(rem, 0f, 1f);
            }
            else
            {
                dotAlpha = 0.90f;
            }

            if (!row.LastDotVisible)
            {
                row.LastDotVisible = true;
                row.ActivityDot.Visible = true;
            }
            if (Math.Abs(dotAlpha - row.LastDotAlpha) >= 0.02f)
            {
                row.LastDotAlpha = dotAlpha;
                row.ActivityDot.Modulate = new Color(1f, 1f, 1f, dotAlpha);
            }
        }
    }

    /// <summary>
    /// Dynamically positions the legend card clear of NTopBar, PotionContainer, RelicInventory,
    /// MultiplayerPlayerContainer, SquadCrest, and NMapScreen's native controls (_backButton,
    /// _drawingTools, _mapLegend, _shareButton). Zero heap allocations.
    /// </summary>
    private void PositionCard(NMapScreen mapScreen, Vector2 vpSize)
    {
        Vector2 cardSize = _card.Size;
        if (cardSize.X < 60f || cardSize.Y < 30f)
        {
            float scale = _lastUiScale > 0f ? _lastUiScale : 1f;
            cardSize = new Vector2(
                Math.Max(184f, 196f * scale),
                Math.Max(68f, (36f + _activeRowCount * 24f) * scale));
        }

        float marginX = vpSize.X <= 1366f ? 14f : 18f;
        float safeTopY = Sts2Theme.GetSafeTopY(vpSize, pad: 10f);

        // Push safeTopY below any visible top-left relics so we never touch the relic bar
        float relicBottomY = MeasureTopLeftRelicsBottomY(vpSize, marginX + cardSize.X + 24f);
        if (relicBottomY > 0f)
        {
            safeTopY = Math.Max(safeTopY, relicBottomY + 10f);
        }

        // Collect live native keepout rects (zero allocations via fixed scratch buffer)
        int keepoutCount = 0;
        Rect2? mpRect = MeasureLeftMultiplayerStackRect(vpSize);
        if (mpRect.HasValue)
        {
            AddKeepout(ref keepoutCount, mpRect.Value);
        }

        Rect2? backRect = TryGetControlRect(mapScreen._backButton, vpSize);
        if (backRect.HasValue)
        {
            AddKeepout(ref keepoutCount, backRect.Value);
        }

        Rect2? drawToolsRect = TryGetControlRect(mapScreen._drawingTools, vpSize);
        if (drawToolsRect.HasValue)
        {
            AddKeepout(ref keepoutCount, drawToolsRect.Value);
        }

        Rect2? mapLegendRect = TryGetControlRect(mapScreen._mapLegend, vpSize);
        if (mapLegendRect.HasValue)
        {
            AddKeepout(ref keepoutCount, mapLegendRect.Value);
        }

        Rect2? shareRect = TryGetControlRect(mapScreen._shareButton, vpSize);
        if (shareRect.HasValue)
        {
            AddKeepout(ref keepoutCount, shareRect.Value);
        }

        Rect2? crestRect = AiLobbyOverlay.Instance?.GetSquadCrestRect();
        if (crestRect.HasValue)
        {
            AddKeepout(ref keepoutCount, crestRect.Value);
        }

        Rect2? tutorMapRect = TutorMapPathOverlay.Instance?.GetCardScreenRect();
        if (tutorMapRect.HasValue)
        {
            AddKeepout(ref keepoutCount, tutorMapRect.Value);
        }

        Rect2? commsDockRect = AiCommsOverlay.Instance?.GetCommsDockRect();
        if (commsDockRect.HasValue)
        {
            AddKeepout(ref keepoutCount, commsDockRect.Value);
        }

        float maxX = Math.Max(marginX, vpSize.X - cardSize.X - marginX);
        float maxY = Math.Max(safeTopY, vpSize.Y - cardSize.Y - 16f);

        // Candidate 1 (Primary): Top-left cleanly below NTopBar & RelicInventory
        Vector2 candTopLeft = new Vector2(marginX, safeTopY);
        if (IsPlacementClear(candTopLeft, cardSize, vpSize, safeTopY, keepoutCount))
        {
            _card.Position = candTopLeft;
            return;
        }

        // Candidate 2: Left column directly underneath MultiplayerPlayerContainer (above _backButton)
        if (mpRect.HasValue)
        {
            Vector2 candBelowMp = new Vector2(marginX, mpRect.Value.End.Y + 12f);
            if (IsPlacementClear(candBelowMp, cardSize, vpSize, safeTopY, keepoutCount))
            {
                _card.Position = candBelowMp;
                return;
            }
        }

        // Candidate 3: Bottom-left cleanly above _backButton (or bottom margin)
        float bottomLeftY = backRect.HasValue && backRect.Value.Position.X < vpSize.X * 0.4f
            ? backRect.Value.Position.Y - cardSize.Y - 12f
            : vpSize.Y - cardSize.Y - 24f;
        Vector2 candBottomLeft = new Vector2(marginX, bottomLeftY);
        if (IsPlacementClear(candBottomLeft, cardSize, vpSize, safeTopY, keepoutCount))
        {
            _card.Position = candBottomLeft;
            return;
        }

        // Candidate 4: Top-left just to the right of MultiplayerPlayerContainer (still left of map center)
        if (mpRect.HasValue)
        {
            float rightOfMpX = mpRect.Value.End.X + 14f;
            if (rightOfMpX + cardSize.X <= vpSize.X * 0.44f)
            {
                Vector2 candRightOfMp = new Vector2(rightOfMpX, safeTopY);
                if (IsPlacementClear(candRightOfMp, cardSize, vpSize, safeTopY, keepoutCount))
                {
                    _card.Position = candRightOfMp;
                    return;
                }
            }
        }

        // Candidate 5: Right column cleanly below Squad Crest and above native _mapLegend / _drawingTools
        float rightY = crestRect.HasValue ? Math.Max(safeTopY, crestRect.Value.End.Y + 10f) : safeTopY;
        Vector2 candTopRight = new Vector2(maxX, rightY);
        if (IsPlacementClear(candTopRight, cardSize, vpSize, safeTopY, keepoutCount))
        {
            _card.Position = candTopRight;
            return;
        }

        // Safe clamped fallback (left column, below MP portraits if present)
        float fallbackY = mpRect.HasValue ? mpRect.Value.End.Y + 12f : safeTopY;
        _card.Position = new Vector2(
            Math.Clamp(marginX, marginX, maxX),
            Math.Clamp(fallbackY, safeTopY, maxY));
    }

    private void AddKeepout(ref int count, Rect2 rect)
    {
        if (count >= _keepoutsScratch.Length) return;
        _keepoutsScratch[count++] = rect.Grow(6f);
    }

    private bool IsPlacementClear(Vector2 pos, Vector2 size, Vector2 vpSize, float safeTopY, int keepoutCount)
    {
        if (pos.X < 8f || pos.Y < safeTopY - 1f) return false;
        if (pos.X + size.X > vpSize.X - 8f || pos.Y + size.Y > vpSize.Y - 12f) return false;

        Rect2 cand = new Rect2(pos, size);
        for (int i = 0; i < keepoutCount; i++)
        {
            if (cand.Intersects(_keepoutsScratch[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static Rect2? TryGetControlRect(Control? ctrl, Vector2 vpSize)
    {
        if (ctrl == null || !GodotObject.IsInstanceValid(ctrl) || !ctrl.IsVisibleInTree())
        {
            return null;
        }
        try
        {
            if (ctrl.Modulate.A <= 0.02f) return null;
            Rect2 r = Sts2Theme.GetScreenRect(ctrl);
            if (r.Size.X < 6f || r.Size.Y < 6f) return null;
            // Ignore full-screen anchor wrappers
            if (r.Size.X > vpSize.X * 0.85f && r.Size.Y > vpSize.Y * 0.85f) return null;
            return r;
        }
        catch
        {
            return null;
        }
    }

    internal static float MeasureTopLeftRelicsBottomY(Vector2 vpSize, float maxCheckX)
    {
        float bottomY = 0f;
        try
        {
            NRelicInventory? relics = NRun.Instance?.GlobalUi?.RelicInventory;
            if (relics == null || !GodotObject.IsInstanceValid(relics) || !relics.IsVisibleInTree())
            {
                return 0f;
            }

            float maxReasonableY = vpSize.Y * 0.30f;
            float maxSingleHeight = vpSize.Y * 0.22f;
            InspectRelicBranch(relics, maxCheckX, maxReasonableY, maxSingleHeight, depth: 0, ref bottomY);
        }
        catch { }

        return bottomY;
    }

    private static void InspectRelicBranch(
        Node node,
        float maxCheckX,
        float maxReasonableY,
        float maxSingleHeight,
        int depth,
        ref float bottomY)
    {
        if (depth > 2) return;
        int count = Math.Min(node.GetChildCount(), 32);
        for (int i = 0; i < count; i++)
        {
            Node child = node.GetChild(i);
            if (child is Control c && GodotObject.IsInstanceValid(c) && c.IsVisibleInTree())
            {
                Rect2 r = Sts2Theme.GetScreenRect(c);
                if (r.Size.X >= 10f && r.Size.Y >= 10f
                    && r.Size.Y <= maxSingleHeight
                    && r.Position.X < maxCheckX
                    && r.End.Y <= maxReasonableY)
                {
                    if (r.End.Y > bottomY) bottomY = r.End.Y;
                }
                if (depth < 2 && c.GetChildCount() > 0)
                {
                    InspectRelicBranch(c, maxCheckX, maxReasonableY, maxSingleHeight, depth + 1, ref bottomY);
                }
            }
        }
    }

    internal static Rect2? MeasureLeftMultiplayerStackRect(Vector2 vpSize)
    {
        try
        {
            NMultiplayerPlayerStateContainer? mp = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
            if (mp == null || !GodotObject.IsInstanceValid(mp) || !mp.IsVisibleInTree() || mp._hidden)
            {
                return null;
            }

            float maxReasonableX = vpSize.X * 0.35f;
            bool found = false;
            Rect2 union = default;

            int childCount = mp.GetChildCount();
            for (int i = 0; i < childCount; i++)
            {
                if (mp.GetChild(i) is Control c && GodotObject.IsInstanceValid(c) && c.IsVisibleInTree())
                {
                    Rect2 r = Sts2Theme.GetScreenRect(c);
                    if (r.Size.X >= 16f && r.Size.Y >= 16f && r.End.X <= maxReasonableX)
                    {
                        union = found ? union.Merge(r) : r;
                        found = true;
                    }
                }
            }

            if (found) return union;

            Rect2 mr = Sts2Theme.GetScreenRect(mp);
            if (mr.Size.X >= 20f && mr.Size.Y >= 20f && mr.End.X <= maxReasonableX && mr.Size.Y < vpSize.Y * 0.85f)
            {
                return mr;
            }
        }
        catch { }

        return null;
    }

#if !WORKSHOP_BUILD
    internal Control? GetCardControlForAudit() =>
        GodotObject.IsInstanceValid(_card) ? _card : null;
#endif

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Sts2Theme.UiScaleChanged -= OnUiScaleChanged;
        if (ReferenceEquals(Instance, this))
        {
            Instance = null;
        }
        try
        {
            if (GodotObject.IsInstanceValid(_layer))
            {
                _layer.GetParent()?.RemoveChild(_layer);
                _layer.QueueFree();
            }
        }
        catch { }
    }
}
