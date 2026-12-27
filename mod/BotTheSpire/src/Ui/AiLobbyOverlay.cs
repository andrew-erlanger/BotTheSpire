using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Driver;
using BotTheSpire.Net;

namespace BotTheSpire.Ui;

/// <summary>
/// Native STS2 obsidian-and-brass Godot 4 in-run overlay (plain nodes, zero Control subclassing):
///   1. Unified in-run Tabbed Control Deck (<c>AiLobbyOverlay.Deck.cs</c>): ONE draggable browser-style window with a
///      single ~32px titlebar ([Defect] Squad │ Tutor │ 🎬 │ 👁 · [🤖 BRB] [⚙] [–]) for Co-op AND 1P Solo / Spire Dojo
///      runs; auto-opens on run start (<see cref="Config.SquadPanelOpenOnStart"/>, default ON), collapses to the slim
///      ribbon, and remembers its dragged position (<see cref="Config.SquadPanelPosX"/> / <see cref="Config.SquadPanelPosY"/>).
///   2. Top-center AFK Autopilot reminder banner.
///   3. Compact obsidian/brass Activity Toasts with 22×22 portraits (max 2 stacked, 250px wide on 1280×800).
/// </summary>
public sealed partial class AiLobbyOverlay
{
    public static AiLobbyOverlay? Instance { get; private set; }

    private sealed class ToastItem
    {
        public PanelContainer Panel = null!;
        public ulong CreatedMs;
        public ulong ExpiresMs;
    }

    private sealed class SquadStatusRow
    {
        public PanelContainer Root = null!;
        public TextureRect Portrait = null!;
        public Label NameHpLabel = null!;
        public Label? HpLabel;
        public Label ActionLabel = null!;
        public Button? PersonalityBtn;
        public VBoxContainer? PickerWrap;
        public Button[]? PickerChips;
        public Label? EffectLabel;
        public ColorRect? SeatPip;
        public int Seat = -1;
        public string LastChar = "";
        public Color LastSeatColor;
        public bool HasSeatColor;
        public string LastPersonality = "";
        public bool LastBadgePulse;
        public PersonalityBadgeMode LastBadgeMode = PersonalityBadgeMode.Full;
    }

    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly AiSeatCoordinator _coord;
    private readonly Control _layer;

    private readonly PanelContainer _afkBanner;
    private readonly Label _afkBannerLabel;
    private readonly Button _afkBannerBackBtn;

    // Live synced directive state for Client Display Mode (mirrored from Host via BubbleSyncProtocol)
    private CombatStance _remoteStance = CombatStance.Balanced;
    private PotionPolicy _remotePotions = PotionPolicy.Auto;
    private string _remoteFocusName = "";
    private bool _remoteHold;
    private int _remoteMendSeat = -1;

    // Fading out-of-combat activity toasts (top-right, max 2 stacked)
    private readonly VBoxContainer _toastStack;
    private readonly List<ToastItem> _toasts = new List<ToastItem>(3);

    private bool _fontsAppliedOnce;
    private ulong _lastStatusRefreshMs;
    private ulong _lastSaveCheckMs;
    private Vector2 _lastViewportSize;

    public string CurrentFocusEnemyName => BubbleSyncProtocol.IsClientDisplayMode ? _remoteFocusName : _coord.Directives.FocusEnemyName;
    public CombatStance CurrentStance => BubbleSyncProtocol.IsClientDisplayMode ? _remoteStance : _coord.Directives.Stance;
    public PotionPolicy CurrentPotions => BubbleSyncProtocol.IsClientDisplayMode ? _remotePotions : _coord.Directives.Potions;
    public bool CurrentManualHold => BubbleSyncProtocol.IsClientDisplayMode
        ? _remoteHold
        : (_coord.Directives.ManualHoldRequested && !_coord.Directives.ManualHoldIsTelegraph);

    public AiLobbyOverlay(Node root, Config cfg, string configPath, AiSeatCoordinator coord)
    {
        Instance = this;
        _cfg = cfg;
        _configPath = configPath;
        _coord = coord;

        Sts2Theme.EnsureFontsLoaded();

        _layer = OverlayHostStack.GetLayerHost(root, 110, "BotTheSpireOverlay", OverlayScope.InRunUnderCapstone);

        // ---- 1. Unified in-run Tabbed Control Deck (Squad · Tutor · 🎬 · 👁), see AiLobbyOverlay.Deck.cs ----
        BuildControlDeck();

        // ---- 1b. Top-Center AFK Autopilot Reminder Banner (TopBar-safe, FocusMode=None) ----
        _afkBanner = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _afkBanner.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            tint: Sts2Theme.WarmOchreTint,
            padH: 12, padV: 6, compact: true));

        HBoxContainer afkBannerRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        afkBannerRow.AddThemeConstantOverride("separation", 10);
        _afkBanner.AddChild(afkBannerRow);

        _afkBannerLabel = new Label
        {
            Text = "🤖 AFK AUTOPILOT ACTIVE — Click anytime to reclaim control",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_afkBannerLabel, fontSize: 13, color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        afkBannerRow.AddChild(_afkBannerLabel);

        _afkBannerBackBtn = new Button
        {
            Text = "I'm Back",
            TooltipText = "Immediately stop AI Autopilot and take back control of your seat",
            CustomMinimumSize = new Vector2(86, 26),
        };
        Sts2Theme.StyleButton(_afkBannerBackBtn, fontSize: 12, accentBorder: Sts2Theme.EmeraldOk, textColor: Sts2Theme.GoldText, primary: true, allowFocus: false, padH: 10, padV: 4, radius: 6);
        _afkBannerBackBtn.Pressed += OnReclaimFromAfkPressed;
        afkBannerRow.AddChild(_afkBannerBackBtn);

        _layer.AddChild(_afkBanner);

        // ---- 2. Out-of-Combat Activity Toast Stack (top-right, max 2 stacked) ----
        _toastStack = new VBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(250, 0),
        };
        _toastStack.AddThemeConstantOverride("separation", 6);
        _layer.AddChild(_toastStack);

        Sts2Theme.MarkSubtleHint(_localAfkRow.ActionLabel);
        for (int i = 0; i < _squadRows.Length; i++)
        {
            Sts2Theme.MarkSubtleHint(_squadRows[i].ActionLabel);
        }
        ApplyUiScaleStyling();
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }
    public void PushActivityToast(int seat, string character, string message)
    {
        if (!_cfg.ShowActivityToasts || Entry.IsSmokeTest) return;
        Sts2Theme.EnsureFontsLoaded();
        ulong now = Time.GetTicksMsec();
        Vector2 vp = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        float toastW = vp.X <= 1366f ? 250f : 288f;
        Color charCol = SeatColors.RunSeatUi(seat, character);
        string nice = Config.FormatCharTitle(character);

        PanelContainer p = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(toastW, 0),
        };
        Color toastTint = Colors.White.Lerp(charCol, 0.14f);
        toastTint.A = 0.97f;
        p.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            tint: toastTint,
            padH: 9, padV: 6, compact: true));

        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 7);
        p.AddChild(row);

        TextureRect portrait = Sts2Theme.MakePortrait(character, 22);
        portrait.Visible = portrait.Texture != null;
        portrait.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(portrait);

        string? speakerName = null;
        if (AiPartyRun.Current is AiPartyRun activeParty && activeParty.IsAiSeat(seat))
        {
            speakerName = activeParty.GetSeatDisplayName(seat);
        }
        else if (RunManager.Instance?.State is RunState liveRun && seat >= 0 && seat < liveRun.Players.Count)
        {
            Player pl = liveRun.Players[seat];
            if (HybridHostBridge.TryGetBotDisplayName(pl.NetId, out string syncedName))
            {
                speakerName = syncedName;
            }
            else
            {
                try
                {
                    var netSvc = RunManager.Instance.NetService;
                    if (netSvc != null && netSvc.Platform != PlatformType.None && pl.NetId != 0UL)
                    {
                        string? rawName = PlatformUtil.GetPlayerName(netSvc.Platform, pl.NetId);
                        if (!string.IsNullOrWhiteSpace(rawName))
                        {
                            string trimmed = rawName.Trim();
                            if (!ulong.TryParse(trimmed, out _)
                                && !string.Equals(trimmed, "Unknown", StringComparison.OrdinalIgnoreCase))
                            {
                                speakerName = trimmed;
                            }
                        }
                    }
                    if (string.IsNullOrWhiteSpace(speakerName) && netSvc != null && pl.NetId == netSvc.NetId)
                    {
                        speakerName = "You";
                    }
                }
                catch { }
            }
        }
        string speakerPrefix = !string.IsNullOrWhiteSpace(speakerName)
            ? speakerName
            : nice;

        Label lbl = new Label
        {
            Text = $"{speakerPrefix}: {message}",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(toastW - 48f, 0),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(lbl, fontSize: vp.X <= 1366f ? 11 : 12, color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        row.AddChild(lbl);

        _toastStack.AddChild(p);
        _toasts.Add(new ToastItem { Panel = p, CreatedMs = now, ExpiresMs = now + 5000 });

        // Max 2 stacked so toasts never clutter the right side!
        while (_toasts.Count > 2)
        {
            RemoveToastAt(0);
        }
        PositionToasts();
    }
    public void Tick()
    {
        ulong now = Time.GetTicksMsec();
        UpdateToasts(now);
        TickDeckDrag();

        if (now - _lastStatusRefreshMs >= 350)
        {
            _lastStatusRefreshMs = now;
            if (!_fontsAppliedOnce)
            {
                Sts2Theme.EnsureFontsLoaded();
                if (Sts2Theme.BodyFont != null)
                {
                    _fontsAppliedOnce = true;
                    ReapplyFontsOnce();
                }
            }
            RefreshHudChrome(now);
        }
    }

    private void ReapplyFontsOnce() => ApplyUiScaleStyling();
    /// <summary>
    /// Crisp octagonal HUD pill button styling (&gt;= 8:1 WCAG AAA contrast)
    /// for Squad Crest &amp; Solo Live Tutor bar controls (<c>🎓 Live Tutor</c>, <c>💡 Explain [H]</c>,
    /// <c>%</c>, <c>⚙</c>, <c>💬</c>, <c>▾</c>) using <see cref="Sts2Theme.MakePillButtonBox"/>,
    /// bright ivory/gold bold text, crisp 2px black text outlines, generous horizontal padding,
    /// and font-measured minimum width so emojis and trailing glyphs never clip at any UI scale (85%–150%).
    /// </summary>
    private static void StyleHighContrastPillButton(
        Button btn,
        bool active,
        int fontSize,
        int padH,
        int padV,
        float minWidthPx = 0f,
        float minHeightPx = 34f,
        bool compactOctagon = false)
    {
        if (!GodotObject.IsInstanceValid(btn)) return;

        Color semanticBg = active
            ? new Color(UiContrastMath.PillActiveBgR, UiContrastMath.PillActiveBgG, UiContrastMath.PillActiveBgB, 0.98f)
            : new Color(UiContrastMath.PillInactiveBgR, UiContrastMath.PillInactiveBgG, UiContrastMath.PillInactiveBgB, 0.97f);

        Color textCol = active
            ? new Color(UiContrastMath.PillActiveTextR, UiContrastMath.PillActiveTextG, UiContrastMath.PillActiveTextB, 1.00f)
            : new Color(UiContrastMath.PillInactiveTextR, UiContrastMath.PillInactiveTextG, UiContrastMath.PillInactiveTextB, 1.00f);

        btn.FocusMode = Control.FocusModeEnum.None;
        btn.ClipText = false;
        btn.SetMeta("bot_contrast_bg", semanticBg);
        StyleBox normalBox = Sts2Theme.MakePillButtonBox("normal", active: active, compactOctagon: compactOctagon, padH: padH, padV: padV);
        btn.AddThemeStyleboxOverride("normal", normalBox);
        btn.AddThemeStyleboxOverride("hover", Sts2Theme.MakePillButtonBox("hover", active: active, compactOctagon: compactOctagon, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("pressed", Sts2Theme.MakePillButtonBox("pressed", active: active, compactOctagon: compactOctagon, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("focus", Sts2Theme.MakePillButtonBox("focus", active: active, compactOctagon: compactOctagon, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("disabled", Sts2Theme.MakePillButtonBox("disabled", active: false, compactOctagon: compactOctagon, padH: padH, padV: padV));

        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", fontSize);
        btn.AddThemeColorOverride("font_color", textCol);
        btn.AddThemeColorOverride("font_hover_color", Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_pressed_color", new Color(UiContrastMath.PillActiveTextR, UiContrastMath.PillActiveTextG, UiContrastMath.PillActiveTextB, 1.00f));
        btn.AddThemeColorOverride("font_focus_color", Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_disabled_color", Sts2Theme.MutedParchment);
        btn.AddThemeConstantOverride("outline_size", 4);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);

        float safeMinW = minWidthPx;
        Font? measureFont = f ?? btn.GetThemeFont("font");
        if (measureFont != null && !string.IsNullOrEmpty(btn.Text))
        {
            float textW = measureFont.GetStringSize(btn.Text, HorizontalAlignment.Left, -1, fontSize).X;
            // Measure against the octagon's real (corner-safe) content margins, not the requested padH.
            float neededW = MathF.Ceiling(textW + normalBox.GetMinimumSize().X + 4f);
            if (neededW > safeMinW) safeMinW = neededW;
        }
        btn.CustomMinimumSize = new Vector2(safeMinW, minHeightPx);
    }

    private void UpdateToasts(ulong now)
    {
        if (_toasts.Count == 0) return;
        for (int i = _toasts.Count - 1; i >= 0; i--)
        {
            ToastItem t = _toasts[i];
            if (!GodotObject.IsInstanceValid(t.Panel) || now >= t.ExpiresMs)
            {
                RemoveToastAt(i);
                continue;
            }
            float alpha = 1f;
            if (now - t.CreatedMs < 160) alpha = Math.Clamp((now - t.CreatedMs) / 160f, 0.1f, 1f);
            else if (t.ExpiresMs - now < 500) alpha = Math.Clamp((t.ExpiresMs - now) / 500f, 0f, 1f);
            t.Panel.Modulate = new Color(1f, 1f, 1f, alpha);
        }
    }

    private void RemoveToastAt(int index)
    {
        if (index < 0 || index >= _toasts.Count) return;
        PanelContainer p = _toasts[index].Panel;
        _toasts.RemoveAt(index);
        if (GodotObject.IsInstanceValid(p))
        {
            p.GetParent()?.RemoveChild(p);
            p.QueueFree();
        }
    }

    /// <summary>Updates client-side directive HUD mirror from Host broadcasts.</summary>
    public void ApplyRemoteDirectiveState(int stance, int potions, string focusName, bool hold, int mendSeat)
    {
        _remoteStance = Enum.IsDefined(typeof(CombatStance), stance) ? (CombatStance)stance : CombatStance.Balanced;
        _remotePotions = Enum.IsDefined(typeof(PotionPolicy), potions) ? (PotionPolicy)potions : PotionPolicy.Auto;
        _remoteFocusName = focusName ?? "";
        _remoteHold = hold;
        _remoteMendSeat = mendSeat;
        RefreshDirectiveChromeNow();
    }

    public void TriggerDirective(string cmd)
    {
        int localSeat = ResolveLocalPlayerSeat();
        if (BubbleSyncProtocol.IsClientDisplayMode)
        {
            BubbleSyncProtocol.SendDirectiveToHost(cmd, localSeat);
        }
        else
        {
            _coord.ApplyRemoteDirective(cmd, localSeat);
            RefreshDirectiveChromeNow();
        }
    }

    private static int ResolveLocalPlayerSeat()
    {
        try
        {
            RunManager? rm = RunManager.Instance;
            RunState? rs = rm?.State;
            ulong myNetId = rm?.NetService?.NetId ?? 0UL;
            if (rs != null && myNetId != 0UL)
            {
                for (int i = 0; i < rs.Players.Count; i++)
                {
                    if (rs.Players[i].NetId == myNetId) return i;
                }
            }
        }
        catch { }
        return 0;
    }

    private void RefreshCrestHeaderSigils()
    {
        bool isClient = BubbleSyncProtocol.IsClientDisplayMode;
        bool inCombat = CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
        bool inRestSite = RunManager.Instance?.State?.CurrentRoom is RestSiteRoom;

        CombatStance stance = isClient ? _remoteStance : _coord.Directives.Stance;
        PotionPolicy potions = isClient ? _remotePotions : _coord.Directives.Potions;
        string focus = isClient ? _remoteFocusName : _coord.Directives.FocusEnemyName;
        bool hold = CurrentManualHold;
        int mendSeat = isClient ? _remoteMendSeat : _coord.Directives.RequestedMendHumanSeat;

        // Only surface non-default directives in the collapsed Crest header!
        string sigils = "";
        if (inCombat && hold)
        {
            sigils = AppendSigil(sigils, "⏸ Waiting");
        }
        if (inCombat && !string.IsNullOrWhiteSpace(focus))
        {
            string shortFocus = focus.Length > 11 ? focus.Substring(0, 10) + "…" : focus;
            sigils = AppendSigil(sigils, $"🎯 {shortFocus}");
        }
        if (stance == CombatStance.PlaySafe)
        {
            sigils = AppendSigil(sigils, "🛡 Safe");
        }
        else if (stance == CombatStance.GoAggressive)
        {
            sigils = AppendSigil(sigils, "⚔ Aggro");
        }
        if (potions == PotionPolicy.SavePotions)
        {
            sigils = AppendSigil(sigils, "🧪 Save");
        }
        else if (potions == PotionPolicy.UsePotions)
        {
            sigils = AppendSigil(sigils, "🧪 Use");
        }
        if (inRestSite && mendSeat >= 0)
        {
            sigils = AppendSigil(sigils, "💖 Mend");
        }

        bool hasSigils = !string.IsNullOrEmpty(sigils);
        _crestSigilsLabel.Visible = hasSigils;
        if (hasSigils)
        {
            _crestSigilsLabel.Text = "· " + sigils;
        }
    }

    private static string AppendSigil(string acc, string part) =>
        string.IsNullOrEmpty(acc) ? part : acc + " · " + part;

    private void RefreshDirectiveButtons()
    {
        if (_directiveBar == null) return;
        bool isClient = BubbleSyncProtocol.IsClientDisplayMode;
        bool inCombat = CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
        bool inRestSite = RunManager.Instance?.State?.CurrentRoom is RestSiteRoom;

        CombatStance stance = isClient ? _remoteStance : _coord.Directives.Stance;
        PotionPolicy potions = isClient ? _remotePotions : _coord.Directives.Potions;
        string focus = isClient ? _remoteFocusName : _coord.Directives.FocusEnemyName;
        bool hold = CurrentManualHold;
        int mendSeat = isClient ? _remoteMendSeat : _coord.Directives.RequestedMendHumanSeat;

        _dirWaitBtn.Visible = inCombat;
        if (inCombat)
        {
            _dirWaitBtn.Text = hold ? "▶ Go! (Bots Waiting)" : "⏸ Wait";
            _dirWaitBtn.AddThemeColorOverride("font_color", hold ? Sts2Theme.EmeraldOk : Sts2Theme.ParchmentText);
        }

        _dirFocusBtn.Visible = inCombat;
        if (inCombat)
        {
            bool hasFocus = !string.IsNullOrWhiteSpace(focus);
            string shortFocus = hasFocus && focus.Length > 12 ? focus.Substring(0, 11) + "…" : focus;
            _dirFocusBtn.Text = hasFocus ? $"🎯 {shortFocus}" : "🎯 Focus";
            _dirFocusBtn.AddThemeColorOverride("font_color", hasFocus ? Sts2Theme.GoldText : Sts2Theme.ParchmentText);
        }

        _dirStanceBtn.Text = SquadLiveMath.FormatStanceOrderLabel((int)stance);
        _dirStanceBtn.AddThemeColorOverride("font_color", stance switch
        {
            CombatStance.PlaySafe => Sts2Theme.ArcaneTeal,
            CombatStance.GoAggressive => Sts2Theme.RoastBorder,
            _ => Sts2Theme.ParchmentText,
        });

        _dirPotionsBtn.Text = SquadLiveMath.FormatPotionsOrderLabel((int)potions);
        _dirPotionsBtn.AddThemeColorOverride("font_color", potions switch
        {
            PotionPolicy.SavePotions => Sts2Theme.GoldText,
            PotionPolicy.UsePotions => Sts2Theme.EmeraldOk,
            _ => Sts2Theme.ParchmentText,
        });

        _dirMendBtn.Visible = inRestSite;
        if (inRestSite)
        {
            int localSeat = ResolveLocalPlayerSeat();
            bool requested = mendSeat >= 0 && mendSeat == localSeat;
            _dirMendBtn.Text = requested ? "💖 Mend ✓" : "💖 Mend";
            _dirMendBtn.AddThemeColorOverride("font_color", requested ? Sts2Theme.GoldText : Sts2Theme.ParchmentText);
        }
    }

    private static Button MakeQuickDirectiveButton(string text, string tooltip, Action onClick)
    {
        Button btn = new Button
        {
            Text = text,
            TooltipText = tooltip,
            CustomMinimumSize = new Vector2(0, 26),
        };
        StyleQuickDirectiveButton(btn, 1.0f);
        btn.Pressed += onClick;
        return btn;
    }

    private static void StyleQuickDirectiveButton(Button btn, float s)
    {
        if (!GodotObject.IsInstanceValid(btn)) return;
        btn.ClipText = false;
        btn.CustomMinimumSize = new Vector2(0, Sts2Theme.ScaledInt(28, s, minPx: 24));
        Sts2Theme.StyleButton(
            btn,
            fontSize: Sts2Theme.ScaledFont(13, s),
            accentBorder: Sts2Theme.BrassDim,
            textColor: Sts2Theme.ParchmentText,
            primary: false,
            allowFocus: false,
            padH: Sts2Theme.ScaledInt(10, s, minPx: 8),
            padV: Sts2Theme.ScaledInt(4, s, minPx: 3),
            radius: 6);
    }
    private void RefreshInsanityBadge(bool force = false)
    {
        if (!GodotObject.IsInstanceValid(_pillInsanityBadgeBtn)) return;
        int lvl = _cfg.EffectiveBotInsanityLevel;
        if (!force && lvl == _lastInsanityBadgeLevel) return;
        _lastInsanityBadgeLevel = lvl;

        Vector2 vp = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        float s = Sts2Theme.GetEffectiveUiScale(vp, _cfg);

        _pillInsanityBadgeBtn.Text = BotInsanityDisplay.FormatCompactBadge(lvl);
        _pillInsanityBadgeBtn.TooltipText = BotInsanityDisplay.FormatTooltip(lvl);

        (float ar, float ag, float ab) = BotInsanityDisplay.GetAccentRgb(lvl);
        (float br, float bg, float bb) = BotInsanityDisplay.GetBgRgb(lvl);
        Color accent = new Color(ar, ag, ab, 0.96f);
        Color fill = new Color(br, bg, bb, 0.94f);
        Color hoverFill = new Color(Math.Min(1f, br + 0.08f), Math.Min(1f, bg + 0.08f), Math.Min(1f, bb + 0.08f), 0.98f);
        Color textCol = lvl >= 5 ? Sts2Theme.GoldText : new Color(Math.Min(1f, ar + 0.14f), Math.Min(1f, ag + 0.14f), Math.Min(1f, ab + 0.14f), 1f);

        int padH = Sts2Theme.ScaledInt(7, s, minPx: 6);
        int padV = Sts2Theme.ScaledInt(2, s, minPx: 2);
        int fontSize = Sts2Theme.ScaledFont(13, s);
        float minH = Sts2Theme.ScaledPx(24f, s);

        StyleBoxFlat normalBox = Sts2Theme.MakeOctagonBox(fill, accent, padH, padV, uiScale: s);
        StyleBoxFlat hoverBox = Sts2Theme.MakeOctagonBox(hoverFill, Sts2Theme.GoldText, padH, padV, uiScale: s);

        _pillInsanityBadgeBtn.FocusMode = Control.FocusModeEnum.None;
        _pillInsanityBadgeBtn.ClipText = false;
        _pillInsanityBadgeBtn.CustomMinimumSize = new Vector2(0f, minH);
        _pillInsanityBadgeBtn.SetMeta("bot_contrast_bg", fill);
        _pillInsanityBadgeBtn.AddThemeStyleboxOverride("normal", normalBox);
        _pillInsanityBadgeBtn.AddThemeStyleboxOverride("hover", hoverBox);
        _pillInsanityBadgeBtn.AddThemeStyleboxOverride("pressed", hoverBox);
        _pillInsanityBadgeBtn.AddThemeStyleboxOverride("focus", hoverBox);
        _pillInsanityBadgeBtn.AddThemeStyleboxOverride("disabled", normalBox);

        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) _pillInsanityBadgeBtn.AddThemeFontOverride("font", f);
        _pillInsanityBadgeBtn.AddThemeFontSizeOverride("font_size", fontSize);
        _pillInsanityBadgeBtn.AddThemeColorOverride("font_color", textCol);
        _pillInsanityBadgeBtn.AddThemeColorOverride("font_hover_color", Sts2Theme.GoldText);
        _pillInsanityBadgeBtn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        _pillInsanityBadgeBtn.AddThemeColorOverride("font_focus_color", textCol);
        _pillInsanityBadgeBtn.AddThemeConstantOverride("outline_size", 2);
        _pillInsanityBadgeBtn.AddThemeColorOverride("font_outline_color", Sts2Theme.OutlineDark);
    }
    /// <param name="seatColor">Distinct per-seat UI tone from <see cref="SeatColors"/> (never keyed on character alone).</param>
    private static void UpdateSquadRow(SquadStatusRow row, string charEntry, Color seatColor, string nameHp, string actionText)
    {
        row.Root.Visible = true;
        if (!string.Equals(row.LastChar, charEntry, StringComparison.OrdinalIgnoreCase))
        {
            row.LastChar = charEntry;
            Texture2D? tex = Sts2Theme.GetCharacterIcon(charEntry);
            row.Portrait.Texture = tex;
            row.Portrait.Visible = tex != null;
        }
        if (!row.HasSeatColor || row.LastSeatColor != seatColor)
        {
            row.HasSeatColor = true;
            row.LastSeatColor = seatColor;
            row.NameHpLabel.AddThemeColorOverride("font_color", seatColor);
            if (row.SeatPip != null) row.SeatPip.Color = seatColor;
        }
        if (row.NameHpLabel.Text != nameHp) row.NameHpLabel.Text = nameHp;
        bool hasAct = !string.IsNullOrWhiteSpace(actionText);
        row.ActionLabel.Visible = hasAct;
        if (hasAct)
        {
            string trimmed = actionText.Length > 28 ? actionText.Substring(0, 27) + "…" : actionText;
            if (row.ActionLabel.Text != trimmed) row.ActionLabel.Text = "· " + trimmed;
        }
    }

#if !WORKSHOP_BUILD
    internal IEnumerable<(string Id, string Kind, Control? Ctrl, bool Visible, bool Enabled, string Text)> EnumerateOverlayControlsForDevApi()
    {
        foreach (var item in EnumerateDeckControlsForDevApi()) yield return item;
        for (int i = 0; i < _toasts.Count; i++)
        {
            ToastItem t = _toasts[i];
            if (GodotObject.IsInstanceValid(t.Panel) && t.Panel.Visible)
            {
                yield return ($"hud.toast.{i}", "toast", t.Panel, true, false, "");
            }
        }
    }
#endif
}
