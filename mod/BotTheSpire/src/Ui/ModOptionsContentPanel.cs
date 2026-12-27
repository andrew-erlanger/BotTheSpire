using System;
using System.Collections.Generic;
using Godot;
using BotTheSpire.Brain;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.Telemetry;

namespace BotTheSpire.Ui;

/// <summary>
/// Single-source-of-truth builder for ALL BotTheSpire options controls (Bots &amp; Skill, Tutor,
/// Map &amp; HUD, Brain &amp; Perf). Hosted inside BOTH:
/// <list type="bullet">
/// <item><see cref="ModOptionsOverlay"/> (<c>F5</c> modal with pinned sub-tabs and <c>ScrollContainer</c>), and</item>
/// <item><see cref="NativeSettingsTabMount"/> (native <c>"BotTheSpire"</c> tab inside STS2's <c>NSettingsScreen</c>).</item>
/// </list>
/// Zero drift: every toggle, slider, preset, pill, formula readout, Tutor Surfaces button,
/// Diagnostics card, and save handler is defined once here and synced across hosts from live <see cref="Config"/>.
/// </summary>
public sealed class ModOptionsContentPanel
{
    public enum OptionsTab
    {
        BotsSkill = 0,
        Tutor = 1,
        MapHud = 2,
        BrainPerf = 3,
        Hotkeys = 4,
    }

    private sealed class OptionRowUi
    {
        public PanelContainer Card = null!;
        public Label Title = null!;
        public Label Desc = null!;
        public Button ValueBtn = null!;
    }

    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly AiSeatCoordinator _coord;
    private readonly Action<string> _setStatus;
    private readonly Action _onOpenSquad;
    private readonly Action _onLayoutChanged;
    private readonly Action _onChromeScaleChanged;
    private readonly Action _onSelfMutated;
    private readonly Func<Vector2> _getViewportSize;

    public HBoxContainer TabBar { get; }
    public VBoxContainer ContentBox { get; }
    public Button[] TabButtons { get; } = new Button[5];

    private OptionsTab _activeTab = OptionsTab.BotsSkill;
    private float _uiScale = 1.0f;
    private bool _resetArmed;
    private ulong _resetArmedAtMs;
    private ulong _lastDiagRefreshMs;

    // Live diagnostics labels on Tab 4 (updated periodically while visible)
    private Label? _diagEngineLbl;
    private Label? _diagModelLbl;
    private Label? _diagPlattLbl;
    private Label? _diagVoiceLbl;
    private Label? _diagVersionLbl;

    // Live references for smooth drag-free Bot Temperature (T) slider updates
    private bool _syncingTempSlider;
    private bool _tempSliderDragging;
    private bool _tempSliderDirty;
    private bool _suppressSelfRefresh;
    private int _policyChaos;
    private bool _policyIsHeuristic;
    private HSlider? _tempSlider;
    private PanelContainer? _tempValPill;
    private Label? _tempValLbl;
    private Label? _formulaLbl;
    private PanelContainer? _customPill;
    private Label? _customPillLbl;
    private Button[] _policyPresetBtns = Array.Empty<Button>();
    private Button[] _squadPresetBtns = Array.Empty<Button>();
    private readonly Dictionary<(int SizePx, bool Active, bool Highlight), ImageTexture> _sliderGrabberCache = new();

    public OptionsTab ActiveTab => _activeTab;
    public int ActiveTabIndex => (int)_activeTab;
    public bool SuppressSelfRefresh => _suppressSelfRefresh;
    public float UiScale => _uiScale;

    public ModOptionsContentPanel(
        Config cfg,
        string configPath,
        AiSeatCoordinator coord,
        Action<string> setStatus,
        Action onOpenSquad,
        Action onLayoutChanged,
        Action onChromeScaleChanged,
        Action onSelfMutated,
        Func<Vector2> getViewportSize)
    {
        _cfg = cfg;
        _configPath = configPath;
        _coord = coord;
        _setStatus = setStatus;
        _onOpenSquad = onOpenSquad;
        _onLayoutChanged = onLayoutChanged;
        _onChromeScaleChanged = onChromeScaleChanged;
        _onSelfMutated = onSelfMutated;
        _getViewportSize = getViewportSize;

        TabBar = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        TabBar.AddThemeConstantOverride("separation", 6);

        string[] tabLabels =
        {
            "🤖 Bots & Skill",
            "🎓 Tutor",
            "🗺️ Map & HUD",
            "🧠 Brain & Perf",
            "⌨ Hotkeys",
        };
        for (int i = 0; i < tabLabels.Length; i++)
        {
            int tabIdx = i;
            Button tabBtn = new Button
            {
                Text = tabLabels[i],
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                FocusMode = Control.FocusModeEnum.None,
            };
            tabBtn.Pressed += () => SelectTab((OptionsTab)tabIdx);
            TabButtons[i] = tabBtn;
            TabBar.AddChild(tabBtn);
        }

        ContentBox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ContentBox.AddThemeConstantOverride("separation", 6);
    }

    public void SetUiScale(float scale)
    {
        _uiScale = scale;
        ContentBox.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(6, scale, 5));
        UpdateTabButtonStyles();
    }

    public void ResetTransientState()
    {
        _resetArmed = false;
        _tempSliderDragging = false;
        _tempSliderDirty = false;
    }

    public void SelectTab(OptionsTab tab)
    {
        if (_activeTab == tab) return;
        _activeTab = tab;
        _resetArmed = false;
        UpdateTabButtonStyles();
        RebuildTabContent();
        _onLayoutChanged();
    }

    public bool SelectTabIndex(int tabIndex)
    {
        if (tabIndex < 0 || tabIndex >= TabButtons.Length) return false;
        SelectTab((OptionsTab)tabIndex);
        return (int)_activeTab == tabIndex;
    }

    public void SetActiveTabWithoutRebuild(int tabIndex)
    {
        if (tabIndex >= 0 && tabIndex < TabButtons.Length)
        {
            _activeTab = (OptionsTab)tabIndex;
        }
    }

    public void UpdateTabButtonStyles()
    {
        float s = _uiScale;
        int tabH = Sts2Theme.ScaledInt(34, s, 28);
        for (int i = 0; i < TabButtons.Length; i++)
        {
            bool active = (int)_activeTab == i;
            Button btn = TabButtons[i];
            if (!GodotObject.IsInstanceValid(btn)) continue;
            btn.CustomMinimumSize = new Vector2(0, tabH);
            Sts2Theme.StyleSettingsTabButton(
                btn,
                selected: active,
                fontSize: Sts2Theme.ScaledFont(13, s),
                padH: 8,
                padV: 4);
        }
    }

    public void TickPeriodic()
    {
        ulong now = Time.GetTicksMsec();
        if (_resetArmed && now >= _resetArmedAtMs && (now - _resetArmedAtMs) >= 4000UL)
        {
            _resetArmed = false;
            if (_activeTab == OptionsTab.BrainPerf)
            {
                RebuildTabContent();
                _onLayoutChanged();
            }
        }

        if (_activeTab == OptionsTab.BrainPerf && now - _lastDiagRefreshMs >= 500UL)
        {
            _lastDiagRefreshMs = now;
            RefreshBrainDiagnostics();
        }
    }

    public void ExportBugReport()
    {
        BugReportModal.OpenGlobal(BugReportUploadHelper.ReportKindManual);
        _setStatus("Opened BotTheSpire Bug Report popup");
    }

    public void RebuildTabContent()
    {
        if (!GodotObject.IsInstanceValid(ContentBox)) return;
        ClearChildren(ContentBox);
        _diagEngineLbl = null;
        _diagModelLbl = null;
        _diagPlattLbl = null;
        _diagVoiceLbl = null;
        _diagVersionLbl = null;
        _tempSliderDragging = false;
        _tempSliderDirty = false;
        _syncingTempSlider = false;
        _tempSlider = null;
        _tempValPill = null;
        _tempValLbl = null;
        _formulaLbl = null;
        _customPill = null;
        _customPillLbl = null;
        _policyPresetBtns = Array.Empty<Button>();
        _squadPresetBtns = Array.Empty<Button>();

        if (MegaCrit.Sts2.Core.Runs.RunManager.Instance?.IsInProgress == true)
        {
            BuildInRunBanner();
        }

        switch (_activeTab)
        {
            case OptionsTab.BotsSkill:
                BuildBotsSkillTab();
                break;
            case OptionsTab.Tutor:
                BuildTutorTab();
                break;
            case OptionsTab.MapHud:
                BuildMapHudTab();
                break;
            case OptionsTab.BrainPerf:
                BuildBrainPerfTab();
                break;
            case OptionsTab.Hotkeys:
                BuildHotkeysTab();
                break;
        }
    }

    private void BuildHotkeysTab()
    {
        BuildSectionHeader("⌨ KEYBOARD SHORTCUTS");

        float s = _uiScale;
        PanelContainer card = MakeRowCard(s);
        VBoxContainer box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(8, s, 6));
        card.AddChild(box);

        IReadOnlyList<HotkeyLegendEntry> entries = HotkeyPolicy.BuildHotkeysTabEntries(
            _cfg.TutorToggleHotkey,
            _cfg.GolfToggleHotkey,
            _cfg.ShinigamiToggleHotkey);

        int keyCapMinW = Sts2Theme.ScaledInt(74, s, 62);
        int keyFont = Sts2Theme.ScaledFont(12, s);
        int descFont = Sts2Theme.ScaledFont(12, s);
        for (int i = 0; i < entries.Count; i++)
        {
            HotkeyLegendEntry entry = entries[i];
            HBoxContainer item = new HBoxContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            item.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(12, s, 8));

            PanelContainer cap = new PanelContainer
            {
                CustomMinimumSize = new Vector2(keyCapMinW, 0),
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            cap.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
                Sts2Theme.TinyOctagonTeal,
                padH: Sts2Theme.ScaledInt(8, s, 6),
                padV: Sts2Theme.ScaledInt(3, s, 2)));
            Label keyLbl = new Label
            {
                Text = $"[{entry.KeyLabel}]",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(keyLbl, keyFont, Sts2Theme.GoldText, bold: true, outlineSize: 1);
            cap.AddChild(keyLbl);
            item.AddChild(cap);

            Label descLbl = new Label
            {
                Text = entry.Description,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                VerticalAlignment = VerticalAlignment.Center,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(descLbl, descFont, Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
            item.AddChild(descLbl);

            box.AddChild(item);
        }

        box.AddChild(new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });

        Label noteLbl = new Label
        {
            Text = HotkeyPolicy.FormatTutorToggleOffNote(_cfg.TutorToggleHotkey, _cfg.GolfToggleHotkey),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.MarkSubtleHint(noteLbl);
        Sts2Theme.StyleLabel(noteLbl, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        box.AddChild(noteLbl);

        ContentBox.AddChild(card);
    }

    private void BuildInRunBanner()
    {
        float s = _uiScale;
        PanelContainer card = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.TinyOctagonSage,
            padH: Math.Max(9, (int)Math.Round(11f * s)),
            padV: Math.Max(6, (int)Math.Round(7f * s))));

        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", Math.Max(8, (int)Math.Round(10f * s)));
        card.AddChild(row);

        Label msg = new Label
        {
            Text = "▶ IN A RUN — Bot Temperature (T), Max Regret Cap (ε), Banter & Pacing apply to THIS run instantly. Per-bot roles: Control Deck › Squad.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(msg, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), new Color(0.894f, 0.969f, 0.918f, 1f), bold: true, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(msg);
        row.AddChild(msg);

        Button openSquadBtn = new Button
        {
            Text = "🎛 Open Live Squad",
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        Sts2Theme.StyleButton(
            openSquadBtn,
            fontSize: Sts2Theme.ScaledFont(12, s),
            accentBorder: Sts2Theme.BrassGold,
            textColor: Sts2Theme.GoldText,
            primary: true,
            allowFocus: false,
            padH: 10,
            padV: 4,
            radius: 7);
        openSquadBtn.Pressed += _onOpenSquad;
        row.AddChild(openSquadBtn);

        ContentBox.AddChild(card);
    }

    private void BuildSectionHeader(string title)
    {
        float s = _uiScale;
        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 8);
        Label lbl = new Label
        {
            Text = title,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(lbl, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(lbl);
        row.AddChild(lbl);
        row.AddChild(new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(8f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });
        ContentBox.AddChild(row);
    }

    private void AddLiveTagIfInRun(OptionRowUi ui)
    {
        if (MegaCrit.Sts2.Core.Runs.RunManager.Instance?.IsInProgress != true) return;
        float s = _uiScale;
        if (ui.Title.GetParent() is Control parent)
        {
            int idx = ui.Title.GetIndex();
            HBoxContainer headRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            headRow.AddThemeConstantOverride("separation", 6);
            parent.RemoveChild(ui.Title);
            headRow.AddChild(ui.Title);
            Label live = new Label
            {
                Text = "LIVE",
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(live, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), new Color(0.510f, 0.902f, 0.612f, 1f), bold: true, outlineSize: 1);
            Sts2Theme.MarkSubtleHint(live);
            headRow.AddChild(live);
            parent.AddChild(headRow);
            parent.MoveChild(headRow, idx);
        }
    }

    // =========================================================================
    //  TAB 1: 🤖 Bots & Skill (Skill & Pacing + Banter talk-only)
    // =========================================================================

    private void BuildBotsSkillTab()
    {
        BuildSectionHeader("⚔ SKILL & PACING");
        BuildPresetStripRow();
        BuildDecisionParametersCard();

        string speedText = _cfg.StepDelayMs switch
        {
            <= 300 => "Fast (250 ms)",
            <= 650 => "Normal (550 ms)",
            _ => "Relaxed (950 ms)",
        };
        OptionRowUi paceRow = AddOptionRow(
            "Decision Pacing",
            "Pause between AI card plays and room decisions so teammate turns stay easy to follow.",
            speedText,
            Sts2Theme.ParchmentText,
            Sts2Theme.BrassDim,
            () =>
            {
                _cfg.StepDelayMs = _cfg.StepDelayMs switch
                {
                    <= 300 => 550,
                    <= 650 => 950,
                    _ => 250,
                };
                SaveAndNotify($"Decision Pacing → {(_cfg.StepDelayMs <= 300 ? "Fast" : _cfg.StepDelayMs <= 650 ? "Normal" : "Relaxed")}");
            });
        AddLiveTagIfInRun(paceRow);

        OptionRowUi holdRow = AddOptionRow(
            "Hold Wait Time",
            "How long AI bots pause when yielding for your setup play (10s / 16s / 25s / Until ▶ Go).",
            Config.FormatHoldWaitLabel(_cfg.HoldWaitSeconds),
            _cfg.HoldWaitSeconds <= 0 ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
            _cfg.HoldWaitSeconds <= 0 ? Sts2Theme.BrassGold : Sts2Theme.BrassDim,
            () =>
            {
                _cfg.HoldWaitSeconds = Config.NextHoldWaitSeconds(_cfg.HoldWaitSeconds);
                SaveAndNotify($"Hold Wait Time → {Config.FormatHoldWaitLabel(_cfg.HoldWaitSeconds)}");
            });
        AddLiveTagIfInRun(holdRow);

        AddToggleRow(
            "Smart Yield Filter",
            "Skip trivial pauses when your hand only holds plain non-lethal Strikes or Defends.",
            _cfg.SmartHumanYield,
            () =>
            {
                _cfg.SmartHumanYield = !_cfg.SmartHumanYield;
                SaveAndNotify($"Smart Yield Filter → {(_cfg.SmartHumanYield ? "ON" : "OFF")}");
            });

        BuildSectionHeader("💬 BANTER (TALK ONLY)");
        BuildBanterRows();
    }

    private void BuildDecisionParametersCard()
    {
        float s = _uiScale;
        float curTemp = SquadSkillMath.NormalizeTemp(_cfg.BotTemperature);
        int curChaos = BotSoul.NormalizePersonalityChaos(_cfg.PersonalityChaos);
        bool epsIsZero = curChaos == BotSoul.ChaosOff;
        SquadSkillTier activeTier = SquadSkillMath.Resolve(curTemp, curChaos);
        bool isLive = MegaCrit.Sts2.Core.Runs.RunManager.Instance?.IsInProgress == true;
        bool isHeuristic = _coord.Brain is not Brain.TcpBrain;

        _policyChaos = curChaos;
        _policyIsHeuristic = isHeuristic;

        PanelContainer card = MakeRowCard(s);
        VBoxContainer box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(7f * s)));
        card.AddChild(box);

        // Header + Quick Presets (GM / Balanced / Wild) + explicit Custom pill when off-preset
        HBoxContainer head = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddThemeConstantOverride("separation", 6);
        box.AddChild(head);

        Label title = new Label { Text = "Decision Policy (T, ε)", MouseFilter = Control.MouseFilterEnum.Ignore };
        Sts2Theme.StyleLabel(title, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        head.AddChild(title);

        if (isLive)
        {
            Label live = new Label { Text = "LIVE", VerticalAlignment = VerticalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
            Sts2Theme.StyleLabel(live, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), new Color(0.510f, 0.902f, 0.612f, 1f), bold: true, outlineSize: 1);
            Sts2Theme.MarkSubtleHint(live);
            head.AddChild(live);
        }

        Label presetHint = new Label
        {
            Text = "Presets reset both T & ε",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(presetHint, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(presetHint);
        head.AddChild(presetHint);

        HBoxContainer presetStrip = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        presetStrip.AddThemeConstantOverride("separation", 5);
        box.AddChild(presetStrip);

        int btnH = Math.Max(26, (int)Math.Round(29f * s));
        SquadSkillTier[] tiers = { SquadSkillTier.PureGm, SquadSkillTier.Balanced, SquadSkillTier.Wild };
        _policyPresetBtns = new Button[tiers.Length];
        for (int i = 0; i < tiers.Length; i++)
        {
            SquadSkillTier captured = tiers[i];
            Button btn = new Button
            {
                Text = SquadSkillMath.FormatSegmentLabel(captured),
                TooltipText = SquadSkillMath.FormatTooltip(captured),
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(0, btnH),
                FocusMode = Control.FocusModeEnum.None,
            };
            ApplyPolicyPresetButtonStyle(btn, captured, activeTier == captured, s);
            btn.Pressed += () =>
            {
                LiveSquadControl.SetSkillTier(_cfg, _configPath, captured);
                (float pt, int pc) = SquadSkillMath.Values(captured);
                _setStatus($"Saved · {SquadSkillMath.FormatSegmentLabel(captured)} (T={pt:0.00}, ε={SquadSkillMath.FormatRegretCapShort(pc)})");
                _onSelfMutated();
            };
            _policyPresetBtns[i] = btn;
            presetStrip.AddChild(btn);
        }

        _customPill = new PanelContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(0, btnH),
            TooltipText = "Non-preset (T, ε) combination. Click GM, Balanced, or Wild to reset both.",
            MouseFilter = Control.MouseFilterEnum.Stop,
            Visible = activeTier == SquadSkillTier.Custom,
        };
        _customPill.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.TinyOctagonTeal,
            padH: Math.Max(7, (int)Math.Round(9f * s)),
            padV: Math.Max(3, (int)Math.Round(4f * s))));
        _customPillLbl = new Label
        {
            Text = SquadSkillMath.FormatCustomBadge(curTemp, curChaos),
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(_customPillLbl, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(_customPillLbl);
        _customPill.AddChild(_customPillLbl);
        presetStrip.AddChild(_customPill);

        box.AddChild(new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(8f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });

        // Row 1 — Bot Temperature (T): plain-English subtitle + continuous HSlider (0.00..1.20) + gold readout pill
        VBoxContainer tempBlock = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        tempBlock.AddThemeConstantOverride("separation", Math.Max(2, (int)Math.Round(3f * s)));
        box.AddChild(tempBlock);

        Label tempTitle = new Label
        {
            Text = "Bot Temperature (T)",
            TooltipText = "Softmax sampling temperature over tilted logits (effective T = clamp(T + role_offset·scale(ε), 0.0, 1.5) when T > 0 and ε > 0%).",
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        Sts2Theme.StyleLabel(tempTitle, Sts2Theme.ScaledFont(12, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        tempBlock.AddChild(tempTitle);

        Label tempPlainLbl = new Label
        {
            Text = SquadSkillMath.BotTemperaturePlainEnglish,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(tempPlainLbl, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(tempPlainLbl);
        tempBlock.AddChild(tempPlainLbl);

        HBoxContainer tempControlRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        tempControlRow.AddThemeConstantOverride("separation", Math.Max(8, (int)Math.Round(10f * s)));
        tempBlock.AddChild(tempControlRow);

        VBoxContainer sliderCol = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        sliderCol.AddThemeConstantOverride("separation", Math.Max(1, (int)Math.Round(2f * s)));
        tempControlRow.AddChild(sliderCol);

        int sliderH = Math.Max(24, (int)Math.Round(26f * s));
        HSlider tempSlider = new HSlider
        {
            MinValue = SquadSkillMath.MinTemp,
            MaxValue = SquadSkillMath.MaxTemp,
            Step = SquadSkillMath.TempStep,
            Rounded = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, sliderH),
            FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Drag to set Bot Temperature (T) from 0.00 (always #1 pick) to 1.20 (maximum variety within the Max Regret Cap).",
        };
        ApplyTempSliderStyle(tempSlider, s, epsIsZero);
        _syncingTempSlider = true;
        try
        {
            tempSlider.Value = curTemp;
        }
        finally
        {
            _syncingTempSlider = false;
        }
        tempSlider.DragStarted += () =>
        {
            _tempSliderDragging = true;
            _tempSliderDirty = false;
        };
        tempSlider.ValueChanged += (double rawVal) =>
        {
            if (_syncingTempSlider) return;
            float next = SquadSkillMath.NormalizeTemp((float)rawVal);
            if (_tempSliderDragging)
            {
                _tempSliderDirty = true;
                UpdateDecisionPolicyPreview(next);
                _setStatus($"Adjusting · Bot Temperature T = {next:0.00}");
            }
            else
            {
                CommitTempFromSlider(next);
            }
        };
        tempSlider.DragEnded += (bool valueChanged) =>
        {
            bool shouldCommit = valueChanged || _tempSliderDirty;
            _tempSliderDragging = false;
            _tempSliderDirty = false;
            if (!shouldCommit || !GodotObject.IsInstanceValid(tempSlider)) return;
            CommitTempFromSlider((float)tempSlider.Value);
        };
        _tempSlider = tempSlider;
        sliderCol.AddChild(tempSlider);

        // Scale ticks & range labels aligned accurately under the slider track
        int scaleH = Math.Max(18, (int)Math.Round(20f * s));
        Control scaleRow = new Control
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, scaleH),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        sliderCol.AddChild(scaleRow);

        int tickFontPx = Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true);
        int tickH = Math.Max(3, (int)Math.Round(4f * s));
        for (int i = 0; i < SquadSkillMath.TempScaleTicks.Length; i++)
        {
            (float tickVal, string tickText) = SquadSkillMath.TempScaleTicks[i];
            float frac = SquadSkillMath.TempScaleFraction(tickVal);
            bool isFirst = i == 0;
            bool isLast = i == SquadSkillMath.TempScaleTicks.Length - 1;

            ColorRect tickMark = new ColorRect
            {
                Color = Sts2Theme.BrassDim,
                AnchorLeft = frac,
                AnchorRight = frac,
                AnchorTop = 0f,
                AnchorBottom = 0f,
                OffsetLeft = isLast ? -1f : (isFirst ? 0f : -0.5f),
                OffsetRight = isLast ? 0f : (isFirst ? 1f : 0.5f),
                OffsetTop = 0f,
                OffsetBottom = tickH,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            scaleRow.AddChild(tickMark);

            Label tickLbl = new Label
            {
                Text = tickText,
                AnchorTop = 0f,
                AnchorBottom = 1f,
                OffsetTop = tickH - 1f,
                OffsetBottom = 0f,
                VerticalAlignment = VerticalAlignment.Top,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            if (isFirst)
            {
                tickLbl.AnchorLeft = 0f;
                tickLbl.AnchorRight = 0.26f;
                tickLbl.HorizontalAlignment = HorizontalAlignment.Left;
            }
            else if (isLast)
            {
                tickLbl.AnchorLeft = 0.74f;
                tickLbl.AnchorRight = 1f;
                tickLbl.HorizontalAlignment = HorizontalAlignment.Right;
            }
            else
            {
                tickLbl.AnchorLeft = frac;
                tickLbl.AnchorRight = frac;
                tickLbl.OffsetLeft = -Math.Max(22f, 26f * s);
                tickLbl.OffsetRight = Math.Max(22f, 26f * s);
                tickLbl.HorizontalAlignment = HorizontalAlignment.Center;
            }
            Sts2Theme.StyleLabel(tickLbl, tickFontPx, Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
            Sts2Theme.MarkSubtleHint(tickLbl);
            scaleRow.AddChild(tickLbl);
        }

        // Bold gold-rimmed current-value pill directly beside the slider
        _tempValPill = new PanelContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkBegin,
            CustomMinimumSize = new Vector2(Math.Max(82, (int)Math.Round(90f * s)), sliderH + Math.Max(2, (int)Math.Round(3f * s))),
            TooltipText = epsIsZero
                ? "Current Bot Temperature (ignored while Max Regret Cap ε = 0%)."
                : "Current Bot Temperature (T).",
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _tempValLbl = new Label
        {
            Text = SquadSkillMath.FormatTempPillText(curTemp, curChaos),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _tempValPill.AddChild(_tempValLbl);
        ApplyTempPillStyle(_tempValPill, _tempValLbl, epsIsZero, s);
        tempControlRow.AddChild(_tempValPill);

        // Row 2 — Max Regret Cap (ε)
        VBoxContainer epsBlock = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        epsBlock.AddThemeConstantOverride("separation", Math.Max(2, (int)Math.Round(3f * s)));
        box.AddChild(epsBlock);

        HBoxContainer epsHead = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        epsHead.AddThemeConstantOverride("separation", 6);
        epsBlock.AddChild(epsHead);

        Label epsTitle = new Label
        {
            Text = "Max Regret Cap (ε)",
            TooltipText = "Hard per-move combat win-probability drop ceiling (ΔP(win) ≤ ε). Enforced mathematically by SafeRegretProjector.",
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        Sts2Theme.StyleLabel(epsTitle, Sts2Theme.ScaledFont(12, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        epsHead.AddChild(epsTitle);

        Label epsVal = new Label
        {
            Text = $"ε = {SquadSkillMath.FormatRegretCapLabel(curChaos)}",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Color epsValColor = curChaos switch
        {
            BotSoul.ChaosOff => new Color(0.843f, 0.949f, 0.875f, 1f),
            BotSoul.ChaosFullGremlin => Sts2Theme.RoastHeader,
            _ => Sts2Theme.GoldText,
        };
        Sts2Theme.StyleLabel(epsVal, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), epsValColor, bold: true, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(epsVal);
        epsHead.AddChild(epsVal);

        Label epsPlainLbl = new Label
        {
            Text = SquadSkillMath.MaxRegretCapPlainEnglish,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(epsPlainLbl, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(epsPlainLbl);
        epsBlock.AddChild(epsPlainLbl);

        HBoxContainer epsStrip = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        epsStrip.AddThemeConstantOverride("separation", 5);
        epsBlock.AddChild(epsStrip);

        foreach (int lvl in SquadSkillMath.RegretCapLevels)
        {
            int capturedLvl = lvl;
            bool isSelected = curChaos == lvl;
            bool isMax = lvl == BotSoul.ChaosFullGremlin;
            Button eBtn = new Button
            {
                Text = SquadSkillMath.FormatRegretCapLabel(lvl),
                TooltipText = SquadSkillMath.FormatRegretCapTooltip(lvl),
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(0, btnH),
                FocusMode = Control.FocusModeEnum.None,
            };
            Color border = isSelected
                ? (isMax ? Sts2Theme.RoastBorder : Sts2Theme.BrassGold)
                : Sts2Theme.BrassDim;
            Sts2Theme.StyleButton(
                eBtn,
                fontSize: Sts2Theme.ScaledFont(11, s),
                accentBorder: border,
                textColor: isSelected ? (isMax ? Sts2Theme.RoastHeader : Sts2Theme.GoldText) : Sts2Theme.ParchmentText,
                primary: isSelected,
                allowFocus: false,
                padH: 6,
                padV: 3,
                radius: 7);
            eBtn.Pressed += () =>
            {
                LiveSquadControl.SetChaos(_cfg, _configPath, capturedLvl);
                _setStatus($"Saved · Max Regret Cap ε = {SquadSkillMath.FormatRegretCapLabel(capturedLvl)}");
                _onSelfMutated();
            };
            epsStrip.AddChild(eBtn);
        }

        box.AddChild(new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(8f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });

        // Row 3 — Live 1-line mathematical formula readout
        _formulaLbl = new Label
        {
            TooltipText = SquadSkillMath.FormatFormulaTooltip(),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        ApplyFormulaReadout(_formulaLbl, curTemp, curChaos, isHeuristic, s);
        box.AddChild(_formulaLbl);

        ContentBox.AddChild(card);
    }

    private void CommitTempFromSlider(float rawTemp)
    {
        float norm = SquadSkillMath.NormalizeTemp(rawTemp);
        _suppressSelfRefresh = true;
        try
        {
            LiveSquadControl.SetTemperature(_cfg, _configPath, norm);
        }
        finally
        {
            _suppressSelfRefresh = false;
        }
        UpdateDecisionPolicyPreview(norm);
        _setStatus($"Saved · Bot Temperature T = {norm:0.00}");
        _onSelfMutated();
    }

    private void UpdateDecisionPolicyPreview(float temp)
    {
        float s = _uiScale;
        float norm = SquadSkillMath.NormalizeTemp(temp);
        int curChaos = _policyChaos;
        bool epsIsZero = curChaos == BotSoul.ChaosOff;
        SquadSkillTier activeTier = SquadSkillMath.Resolve(norm, curChaos);

        if (_tempValLbl != null && GodotObject.IsInstanceValid(_tempValLbl))
        {
            _tempValLbl.Text = SquadSkillMath.FormatTempPillText(norm, curChaos);
        }
        if (_tempValPill != null && GodotObject.IsInstanceValid(_tempValPill) && _tempValLbl != null && GodotObject.IsInstanceValid(_tempValLbl))
        {
            ApplyTempPillStyle(_tempValPill, _tempValLbl, epsIsZero, s);
        }

        SquadSkillTier[] tiers = { SquadSkillTier.PureGm, SquadSkillTier.Balanced, SquadSkillTier.Wild };
        for (int i = 0; i < tiers.Length && i < _policyPresetBtns.Length; i++)
        {
            Button btn = _policyPresetBtns[i];
            if (GodotObject.IsInstanceValid(btn))
            {
                ApplyPolicyPresetButtonStyle(btn, tiers[i], activeTier == tiers[i], s);
            }
        }

        if (_customPill != null && GodotObject.IsInstanceValid(_customPill))
        {
            _customPill.Visible = activeTier == SquadSkillTier.Custom;
        }
        if (_customPillLbl != null && GodotObject.IsInstanceValid(_customPillLbl))
        {
            _customPillLbl.Text = SquadSkillMath.FormatCustomBadge(norm, curChaos);
        }

        for (int i = 0; i < Sts2Theme.SquadPresets.Length && i < _squadPresetBtns.Length; i++)
        {
            Button pBtn = _squadPresetBtns[i];
            if (!GodotObject.IsInstanceValid(pBtn)) continue;
            Sts2Theme.SquadPreset preset = Sts2Theme.SquadPresets[i];
            bool isActive = SquadSkillMath.PresetsMatch(
                norm, curChaos, _cfg.TrashTalkLevel,
                preset.Temperature, preset.Chaos, preset.TrashTalkLevel);
            Color border = preset.Id == "chaos"
                ? Sts2Theme.RoastBorder
                : (isActive ? Sts2Theme.BrassGold : Sts2Theme.BrassDim);
            Sts2Theme.StyleButton(
                pBtn,
                fontSize: Sts2Theme.ScaledFont(11, s),
                accentBorder: border,
                textColor: isActive ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
                primary: isActive,
                allowFocus: false,
                padH: 7,
                padV: 3,
                radius: 7);
        }

        if (_formulaLbl != null && GodotObject.IsInstanceValid(_formulaLbl))
        {
            ApplyFormulaReadout(_formulaLbl, norm, curChaos, _policyIsHeuristic, s);
        }
    }

    private static void ApplyPolicyPresetButtonStyle(Button btn, SquadSkillTier tier, bool isActive, float s)
    {
        Color border = tier == SquadSkillTier.Wild && isActive
            ? Sts2Theme.RoastBorder
            : (isActive ? Sts2Theme.BrassGold : Sts2Theme.BrassDim);
        Sts2Theme.StyleButton(
            btn,
            fontSize: Sts2Theme.ScaledFont(12, s),
            accentBorder: border,
            textColor: isActive ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
            primary: isActive,
            allowFocus: false,
            padH: 8,
            padV: 3,
            radius: 7);
    }

    private static void ApplyTempPillStyle(PanelContainer pill, Label lbl, bool epsIsZero, float s)
    {
        Color fill = epsIsZero ? Sts2Theme.TinyOctagonDeep : Sts2Theme.TinyOctagonGold;
        Color border = epsIsZero ? Sts2Theme.BrassDim : Sts2Theme.GoldText;
        Color textCol = epsIsZero ? Sts2Theme.MutedParchment : Sts2Theme.GoldText;
        pill.AddThemeStyleboxOverride("panel", Sts2Theme.MakeOctagonBox(
            fill,
            border,
            padH: Math.Max(9, (int)Math.Round(10f * s)),
            padV: Math.Max(3, (int)Math.Round(4f * s)),
            uiScale: s,
            compact: true));
        Sts2Theme.StyleLabel(
            lbl,
            Sts2Theme.ScaledFont(epsIsZero ? 11 : 12, s, allowSubtleSmall: epsIsZero),
            textCol,
            bold: !epsIsZero,
            outlineSize: epsIsZero ? 1 : 2);
        if (epsIsZero)
        {
            Sts2Theme.MarkSubtleHint(lbl);
        }
        else if (lbl.HasMeta("bot_subtle_hint"))
        {
            lbl.RemoveMeta("bot_subtle_hint");
        }
    }

    private static void ApplyFormulaReadout(Label lbl, float curTemp, int curChaos, bool isHeuristic, float s)
    {
        string formulaText = SquadSkillMath.FormatFormulaLine(curTemp, curChaos);
        if (isHeuristic)
        {
            formulaText += "  [Heuristic brain active — T & ε ignored]";
        }
        lbl.Text = formulaText;
        Color formulaCol = isHeuristic
            ? Sts2Theme.MutedParchment
            : curChaos == BotSoul.ChaosOff
                ? new Color(0.843f, 0.949f, 0.875f, 1f)
                : curTemp <= BotPersonalityDisplay.PureGmTempEpsilon
                    ? Sts2Theme.GoldText
                    : curChaos == BotSoul.ChaosFullGremlin
                        ? new Color(1.000f, 0.831f, 0.702f, 1f)
                        : Sts2Theme.MutedParchment;
        Sts2Theme.StyleLabel(lbl, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), formulaCol, bold: false, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(lbl);
    }

    private void ApplyTempSliderStyle(HSlider slider, float s, bool epsIsZero)
    {
        int trackHalfV = Math.Max(4, (int)Math.Round(4f * s));
        int radius = Math.Max(3, (int)Math.Round(4f * s));
        StyleBoxFlat track = new StyleBoxFlat
        {
            BgColor = new Color(0.055f, 0.094f, 0.114f, 0.96f),
            BorderColor = Sts2Theme.BrassDim,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginTop = trackHalfV,
            ContentMarginBottom = trackHalfV,
            ContentMarginLeft = 2,
            ContentMarginRight = 2,
            AntiAliasing = true,
        };
        StyleBoxFlat fill = new StyleBoxFlat
        {
            BgColor = epsIsZero ? new Color(0.38f, 0.36f, 0.30f, 0.85f) : Sts2Theme.BrassGold,
            BorderColor = epsIsZero ? Sts2Theme.BrassDim : Sts2Theme.GoldText,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginTop = trackHalfV,
            ContentMarginBottom = trackHalfV,
            AntiAliasing = true,
        };
        StyleBoxFlat fillHi = new StyleBoxFlat
        {
            BgColor = epsIsZero ? new Color(0.48f, 0.45f, 0.38f, 0.92f) : Sts2Theme.GoldText,
            BorderColor = epsIsZero ? Sts2Theme.MutedParchment : Sts2Theme.ParchmentText,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginTop = trackHalfV,
            ContentMarginBottom = trackHalfV,
            AntiAliasing = true,
        };
        slider.AddThemeStyleboxOverride("slider", track);
        slider.AddThemeStyleboxOverride("grabber_area", fill);
        slider.AddThemeStyleboxOverride("grabber_area_highlight", fillHi);

        int grabberPx = Math.Clamp((int)Math.Round(18f * s), 16, 26);
        ImageTexture grabNormal = GetSliderGrabberIcon(grabberPx, active: !epsIsZero, highlight: false);
        ImageTexture grabHi = GetSliderGrabberIcon(grabberPx, active: !epsIsZero, highlight: true);
        slider.AddThemeIconOverride("grabber", grabNormal);
        slider.AddThemeIconOverride("grabber_highlight", grabHi);
        slider.AddThemeIconOverride("grabber_disabled", grabNormal);
    }

    private ImageTexture GetSliderGrabberIcon(int sizePx, bool active, bool highlight)
    {
        var key = (sizePx, active, highlight);
        if (_sliderGrabberCache.TryGetValue(key, out ImageTexture? cached) && GodotObject.IsInstanceValid(cached))
        {
            return cached;
        }

        Color outer = new Color(0.055f, 0.094f, 0.114f, 0.98f);
        Color rim = active
            ? (highlight ? Sts2Theme.ParchmentText : Sts2Theme.GoldText)
            : (highlight ? Sts2Theme.MutedParchment : Sts2Theme.BrassDim);
        Color core = active
            ? (highlight ? Sts2Theme.GoldText : Sts2Theme.BrassGold)
            : (highlight ? new Color(0.48f, 0.45f, 0.38f, 0.96f) : new Color(0.32f, 0.31f, 0.27f, 0.96f));

        byte[] rgba = new byte[sizePx * sizePx * 4];
        float c = (sizePx - 1) * 0.5f;
        float rOuter = sizePx * 0.5f - 0.5f;
        float rRim = rOuter - 1.3f;
        float rCore = rRim - 2.1f;

        for (int y = 0; y < sizePx; y++)
        {
            for (int x = 0; x < sizePx; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                float alpha = Math.Clamp(rOuter + 0.5f - d, 0f, 1f);
                if (alpha <= 0.001f) continue;

                Color col;
                if (d <= rCore)
                {
                    col = core;
                }
                else if (d <= rRim)
                {
                    float t = Math.Clamp((d - rCore) / Math.Max(0.01f, rRim - rCore), 0f, 1f);
                    col = core.Lerp(rim, t > 0.25f ? 1f : t / 0.25f);
                }
                else
                {
                    float t = Math.Clamp((d - rRim) / Math.Max(0.01f, rOuter - rRim), 0f, 1f);
                    col = rim.Lerp(outer, Math.Clamp(t * 1.4f, 0f, 1f));
                }

                int idx = (y * sizePx + x) * 4;
                rgba[idx] = (byte)Math.Clamp((int)MathF.Round(col.R * 255f), 0, 255);
                rgba[idx + 1] = (byte)Math.Clamp((int)MathF.Round(col.G * 255f), 0, 255);
                rgba[idx + 2] = (byte)Math.Clamp((int)MathF.Round(col.B * 255f), 0, 255);
                rgba[idx + 3] = (byte)Math.Clamp((int)MathF.Round(alpha * col.A * 255f), 0, 255);
            }
        }

        using Image img = Image.CreateFromData(sizePx, sizePx, false, Image.Format.Rgba8, rgba);
        ImageTexture tex = ImageTexture.CreateFromImage(img);
        _sliderGrabberCache[key] = tex;
        return tex;
    }

    // =========================================================================
    //  TAB 2: 🎓 Tutor
    // =========================================================================

    private void BuildTutorTab()
    {
        BuildSectionHeader("🎓 LIVE TUTOR & GOLF MODE");

        AddToggleRow(
            "🎓 Live Tutor",
            "Opt-in Grandmaster coaching: pauses before big blunders & adds an in-run [?] Ask Grandmaster button (H).",
            _cfg.TutorWhatIfMode,
            () =>
            {
                _cfg.TutorWhatIfMode = !_cfg.TutorWhatIfMode;
                BotTheSpire.Tutor.TutorWhatIfController.OnGlobalTutorSettingChanged();
                BotTheSpire.Tutor.TutorSurfaceRegistry.ShowTutorToggleToast(_cfg.TutorWhatIfMode);
                SaveAndNotify($"Live Tutor → {(_cfg.TutorWhatIfMode ? "ON" : "OFF")}");
            },
            onColor: Sts2Theme.ArcaneTeal);

        bool isGolfMode = _cfg.TutorPlayMode == BotTheSpire.Tutor.TutorPlayMode.Golf;
        AddOptionRow(
            "Tutor Play Mode",
            "Live shows pre-move % & Hover Whispers. ⛳ Golf hides pre-move spoilers and grades moves retroactively with Run Accuracy %.",
            isGolfMode ? "⛳ Golf (Blind + Grade)" : "🎓 Live (Pre-Move)",
            isGolfMode ? Sts2Theme.GoldText : Sts2Theme.ArcaneTeal,
            isGolfMode ? Sts2Theme.GoldText : Sts2Theme.ArcaneTeal,
            () =>
            {
                _cfg.TutorPlayMode = isGolfMode
                    ? BotTheSpire.Tutor.TutorPlayMode.Live
                    : BotTheSpire.Tutor.TutorPlayMode.Golf;
                BotTheSpire.Tutor.TutorWhatIfController.Instance?.OnPlayModeChanged();
                SaveAndNotify($"Tutor Mode → {Config.FormatTutorPlayModeLabel(_cfg.TutorPlayMode)}");
            });

        AddToggleRow(
            "⛳ Mulligan on Blunder (Golf Mode)",
            "Stays 100% blind on good moves and pauses ONLY before ?? blunders to offer [↺ Take Back] or [Play Anyway].",
            _cfg.GolfMulliganOnBlunder,
            () =>
            {
                _cfg.GolfMulliganOnBlunder = !_cfg.GolfMulliganOnBlunder;
                BotTheSpire.Tutor.TutorWhatIfController.Instance?.OnPlayModeChanged();
                SaveAndNotify($"Mulligan on Blunder → {(_cfg.GolfMulliganOnBlunder ? "ON" : "OFF")}");
            },
            onColor: Sts2Theme.GoldText);

        AddOptionRow(
            "Tutor Blunder Threshold",
            "Minimum win-probability drop required before Live Tutor flags a better line.",
            Config.FormatTutorBlunderThresholdLabel(_cfg.TutorBlunderThresholdPct),
            _cfg.TutorWhatIfMode ? Sts2Theme.ArcaneTeal : Sts2Theme.MutedParchment,
            _cfg.TutorWhatIfMode ? Sts2Theme.ArcaneTeal : Sts2Theme.BrassDim,
            () =>
            {
                _cfg.TutorBlunderThresholdPct = Config.NextTutorBlunderThresholdPct(_cfg.TutorBlunderThresholdPct);
                SaveAndNotify($"Tutor Blunder Threshold → {Config.FormatTutorBlunderThresholdLabel(_cfg.TutorBlunderThresholdPct)}");
            });

        AddOptionRow(
            "Live Tutor Hotkey",
            "Quick hotkey to toggle Live Tutor ON/OFF or switch from Golf → Live mid-run.",
            Config.FormatTutorToggleHotkeyLabel(_cfg.TutorToggleHotkey),
            Sts2Theme.ArcaneTeal,
            Sts2Theme.ArcaneTeal,
            () =>
            {
                _cfg.TutorToggleHotkey = Config.NextTutorToggleHotkey(_cfg.TutorToggleHotkey);
                SaveAndNotify($"Live Tutor Hotkey → {Config.FormatTutorToggleHotkeyLabel(_cfg.TutorToggleHotkey)}");
            });

        AddOptionRow(
            "Golf Mode Hotkey",
            "Quick hotkey to toggle blind Golf Mode ON/OFF or switch from Live → Golf mid-run.",
            Config.FormatGolfToggleHotkeyLabel(_cfg.GolfToggleHotkey),
            Sts2Theme.GoldText,
            Sts2Theme.BrassGold,
            () =>
            {
                _cfg.GolfToggleHotkey = Config.NextGolfToggleHotkey(_cfg.GolfToggleHotkey);
                SaveAndNotify($"Golf Mode Hotkey → {Config.FormatGolfToggleHotkeyLabel(_cfg.GolfToggleHotkey)}");
            });

        AddToggleRow(
            "Live Tutor % Highlight Boxes",
            "Draws hand-painted gold/teal GM % boxes on top choices while Live Tutor is active.",
            _cfg.ShowTutorMoveBadges,
            () =>
            {
                _cfg.ShowTutorMoveBadges = !_cfg.ShowTutorMoveBadges;
                BotTheSpire.Tutor.TutorWhatIfController.Instance?.OnShowMoveBadgesChanged();
                SaveAndNotify($"Live Tutor % Highlight Boxes → {(_cfg.ShowTutorMoveBadges ? "ON" : "OFF")}");
            },
            onColor: Sts2Theme.GoldText);

        int surfacesMask = _cfg.TutorEnabledSurfacesMask;
        int surfacesCount = BotTheSpire.Tutor.TutorSurfacePreferences.CountEnabled(surfacesMask);
        bool surfacesPartial = surfacesCount > 0 && surfacesCount < BotTheSpire.Tutor.TutorSurfacePreferences.SurfaceCount;
        bool surfacesZero = surfacesCount == 0;
        Color surfText = surfacesZero
            ? new Color(1.000f, 0.839f, 0.788f, 1f)
            : (surfacesPartial ? new Color(1.000f, 0.831f, 0.439f, 1f) : Sts2Theme.ArcaneTeal);
        Color surfBorder = surfacesZero
            ? new Color(0.878f, 0.353f, 0.278f, 1f)
            : (surfacesPartial ? new Color(0.961f, 0.651f, 0.290f, 1f) : Sts2Theme.ArcaneTeal);
        OptionRowUi surfacesRow = AddOptionRow(
            "Tutor Surfaces",
            "Pick exactly which screens show Live highlights, Hover Whispers, hints & Golf grading (e.g. Card Rewards only).",
            BotTheSpire.Tutor.TutorSurfacePreferences.FormatSurfacesButtonLabel(surfacesCount, BotTheSpire.Tutor.TutorSurfacePreferences.SurfaceCount),
            surfText,
            surfBorder,
            () => Entry.TutorSurfacesModal?.Open());
        surfacesRow.ValueBtn.TooltipText = BotTheSpire.Tutor.TutorSurfacePreferences.FormatSurfacesTooltip(surfacesMask);
        if (surfacesPartial || surfacesZero)
        {
            ApplySurfacesWarningStyle(surfacesRow.ValueBtn, isZero: surfacesZero, _uiScale);
        }
    }

    private void BuildPresetStripRow()
    {
        float s = _uiScale;
        PanelContainer card = MakeRowCard(s);
        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", Math.Max(6, (int)Math.Round(8f * s)));
        card.AddChild(row);

        VBoxContainer left = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        left.AddThemeConstantOverride("separation", 1);
        row.AddChild(left);

        Label title = new Label
        {
            Text = "1-Click Squad Presets",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(title, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        left.AddChild(title);

        Label desc = new Label
        {
            Text = "Resets T, ε, Banter, and seat roles in one click (live in-run + defaults).",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(desc, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(desc);
        left.AddChild(desc);

        HBoxContainer btnGroup = new HBoxContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        btnGroup.AddThemeConstantOverride("separation", 5);
        row.AddChild(btnGroup);

        int btnH = Math.Max(26, (int)Math.Round(29f * s));
        _squadPresetBtns = new Button[Sts2Theme.SquadPresets.Length];
        for (int i = 0; i < Sts2Theme.SquadPresets.Length; i++)
        {
            Sts2Theme.SquadPreset preset = Sts2Theme.SquadPresets[i];
            bool isActive = SquadSkillMath.PresetsMatch(
                _cfg.BotTemperature, _cfg.PersonalityChaos, _cfg.TrashTalkLevel,
                preset.Temperature, preset.Chaos, preset.TrashTalkLevel);
            Button pBtn = new Button
            {
                Text = preset.ShortLabel,
                TooltipText = preset.Tooltip,
                CustomMinimumSize = new Vector2((int)Math.Round(68f * s), btnH),
                FocusMode = Control.FocusModeEnum.None,
            };
            Color border = preset.Id == "chaos"
                ? Sts2Theme.RoastBorder
                : (isActive ? Sts2Theme.BrassGold : Sts2Theme.BrassDim);
            Sts2Theme.StyleButton(
                pBtn,
                fontSize: Sts2Theme.ScaledFont(11, s),
                accentBorder: border,
                textColor: isActive ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
                primary: isActive,
                allowFocus: false,
                padH: 7,
                padV: 3,
                radius: 7);
            pBtn.Pressed += () => ApplySquadPreset(preset);
            _squadPresetBtns[i] = pBtn;
            btnGroup.AddChild(pBtn);
        }

        ContentBox.AddChild(card);
    }

    // =========================================================================
    //  Banter (talk & map doodles only) — nested inside Bots & Skill tab
    // =========================================================================

    private void BuildBanterRows()
    {
        BuildBotInsanityRow();

        AddToggleRow(
            "Speech Bubbles",
            "Floating 3D click-through callouts, banter, roasts, and setup hold prompts above teammates.",
            _cfg.SpeechBubbles,
            () =>
            {
                _cfg.SpeechBubbles = !_cfg.SpeechBubbles;
                if (!_cfg.SpeechBubbles) _coord.Bubbles?.ClearAll();
                SaveAndNotify($"Speech Bubbles → {(_cfg.SpeechBubbles ? "ON" : "OFF")}");
            });

        AddOptionRow(
            "Dialog Hold Time",
            "Scales how long passive callouts, banter, and clapbacks stay readable (default 3× ≈ 12s).",
            Config.FormatDialogDurationScaleLabel(_cfg.DialogDurationScale),
            Sts2Theme.GoldText,
            Sts2Theme.BrassGold,
            () =>
            {
                _cfg.DialogDurationScale = Config.NextDialogDurationScale(_cfg.DialogDurationScale);
                SaveAndNotify($"Dialog Hold Time → {Config.FormatDialogDurationScaleLabel(_cfg.DialogDurationScale)}");
            });

        AddOptionRow(
            "Roast Hold Time",
            "Duration for molten-amber blunder roasts and spicy callouts (8s / 14s / 20s / 28s).",
            Config.FormatRoastDurationLabel(_cfg.RoastDurationSec),
            Sts2Theme.RoastHeader,
            Sts2Theme.RoastBorder,
            () =>
            {
                _cfg.RoastDurationSec = Config.NextRoastDurationSec(_cfg.RoastDurationSec);
                SaveAndNotify($"Roast Hold Time → {Config.FormatRoastDurationLabel(_cfg.RoastDurationSec)}");
            });

        Color trashCol = _cfg.TrashTalkLevel switch
        {
            2 => Sts2Theme.RoastHeader,
            1 => Sts2Theme.GoldText,
            _ => Sts2Theme.MutedParchment,
        };
        Color trashBorder = _cfg.TrashTalkLevel >= 2 ? Sts2Theme.RoastBorder : (_cfg.TrashTalkLevel == 1 ? Sts2Theme.BrassGold : Sts2Theme.BrassDim);
        AddOptionRow(
            "Banter / Trash Talk",
            "Teammate roast & banter intensity on blunders, map debates, drafts, and clutch fights.",
            Config.FormatTrashTalkLabel(_cfg.TrashTalkLevel),
            trashCol,
            trashBorder,
            () =>
            {
                _cfg.TrashTalkLevel = (_cfg.TrashTalkLevel + 1) % 3;
                SaveAndNotify($"Banter / Trash Talk → {Config.FormatTrashTalkLabel(_cfg.TrashTalkLevel)}");
            });

        AddToggleRow(
            "Bot Chemistry & Clapbacks",
            "2-beat bot-on-bot clapbacks, deadpan double-takes, and evolving rivalries or bromances.",
            _cfg.BotChemistryEnabled,
            () =>
            {
                _cfg.BotChemistryEnabled = !_cfg.BotChemistryEnabled;
                SaveAndNotify($"Bot Chemistry → {(_cfg.BotChemistryEnabled ? "ON" : "OFF")}");
            });

        AddToggleRow(
            "Absurd-Build Reactions",
            "Bots react to 1 HP survivals, 150+ mega-hits, 14-card turns, meme decks, and huge stats.",
            _cfg.EmergentMomentsEnabled,
            () =>
            {
                _cfg.EmergentMomentsEnabled = !_cfg.EmergentMomentsEnabled;
                SaveAndNotify($"Absurd-Build Reactions → {(_cfg.EmergentMomentsEnabled ? "ON" : "OFF")}");
            });

        AddToggleRow(
            "Activity Toasts",
            "Compact top-right summary pills for out-of-combat teammate drafts, buys, and pings.",
            _cfg.ShowActivityToasts,
            () =>
            {
                _cfg.ShowActivityToasts = !_cfg.ShowActivityToasts;
                SaveAndNotify($"Activity Toasts → {(_cfg.ShowActivityToasts ? "ON" : "OFF")}");
            });

        AddToggleRow(
            "Experimental: Free-Text Chat Box [Enter]",
            "Show the bottom-left 💬 Talk [Enter] free-text chat box (OFF by default — best with custom BYO-LLM). ⚡ [C] Quick-Ping Wheel & ▶ Go! always remain active.",
            _cfg.EnableFreeChatBox,
            () =>
            {
                _cfg.EnableFreeChatBox = !_cfg.EnableFreeChatBox;
                if (!_cfg.EnableFreeChatBox) Entry.Comms?.CloseAll();
                BotHubOverlay.Instance?.RefreshGlobalFreeChatToggle();
                SaveAndNotify($"Experimental: Free-Text Chat Box [Enter] → {(_cfg.EnableFreeChatBox ? "ON" : "OFF")}");
            });
    }

    private void BuildBotInsanityRow()
    {
        const string overviewTooltip =
            "Talk & map doodles only — never changes gameplay skill.\n" +
            "Scales multi-bot pile-on chains (1–3 seats on drawings, chat & blunders), map idle chatter/doodling loop, and banter cooldowns.\n" +
            "• 1 Quiet: 1 responder max, 20s cooldowns, 0 idle map doodles\n" +
            "• 2 Chill: 1 responder, 14s cooldowns, max 2 idle map beats\n" +
            "• 3 Lively (Default): up to 2 bots pile on, 9-10s cooldowns, up to 4 idle beats\n" +
            "• 4 Rowdy: up to 3 bots pile on, 5-6s cooldowns, continuous map idle loop (cap 8)\n" +
            "• 5 2AM: all 3 bots pile on in 1.4-2.0s SpireGPT chains + continuous idle loop (cap 14)!";

        float s = _uiScale;
        int curLvl = _cfg.EffectiveBotInsanityLevel;

        PanelContainer card = MakeRowCard(s);
        card.TooltipText = overviewTooltip;

        VBoxContainer box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride("separation", Math.Max(5, (int)Math.Round(6f * s)));
        card.AddChild(box);

        HBoxContainer head = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddThemeConstantOverride("separation", 8);
        box.AddChild(head);

        Label title = new Label
        {
            Text = "💬 Banter Level (talk only)",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(title, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        head.AddChild(title);

        Color badgeColor = curLvl switch
        {
            1 => Sts2Theme.MutedParchment,
            2 => Sts2Theme.ParchmentText,
            3 => Sts2Theme.GoldText,
            4 => Sts2Theme.RoastHeader,
            _ => Sts2Theme.RoastHeader,
        };
        Label badge = new Label
        {
            Text = BotInsanityDisplay.FormatBadge(curLvl),
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(badge, Sts2Theme.ScaledFont(12, s), badgeColor, bold: true, outlineSize: 1);
        head.AddChild(badge);

        Label desc = new Label
        {
            Text = "Talk & map doodles only — never affects gameplay skill. Scales pile-on chains and banter cooldowns.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(desc, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(desc);
        box.AddChild(desc);

        HBoxContainer strip = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        strip.AddThemeConstantOverride("separation", 5);
        box.AddChild(strip);

        int btnH = Math.Max(26, (int)Math.Round(29f * s));
        for (int lvl = Config.BotInsanityMin; lvl <= Config.BotInsanityMax; lvl++)
        {
            int capturedLvl = lvl;
            bool isActive = curLvl == lvl;
            Color accentBorder = lvl switch
            {
                5 => Sts2Theme.RoastBorder,
                4 => isActive ? Sts2Theme.RoastBorder : Sts2Theme.BrassDim,
                _ => isActive ? Sts2Theme.BrassGold : Sts2Theme.BrassDim,
            };
            Color textColor = isActive
                ? (lvl >= 4 ? Sts2Theme.RoastHeader : Sts2Theme.GoldText)
                : (lvl == 5 ? Sts2Theme.RoastHeader : Sts2Theme.ParchmentText);

            Button segBtn = new Button
            {
                Text = $"{lvl} {Config.FormatBotInsanityShortLabel(lvl)}",
                TooltipText = $"{Config.FormatBotInsanityTooltip(lvl)}\n\n{overviewTooltip}",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(0, btnH),
                FocusMode = Control.FocusModeEnum.None,
            };
            Sts2Theme.StyleButton(
                segBtn,
                fontSize: Sts2Theme.ScaledFont(11, s),
                accentBorder: accentBorder,
                textColor: textColor,
                primary: isActive,
                allowFocus: false,
                padH: 6,
                padV: 3,
                radius: 7);
            segBtn.Pressed += () =>
            {
                LiveSquadControl.SetBanter(_cfg, _configPath, capturedLvl);
                _setStatus($"Saved · Banter → {BotInsanityDisplay.FormatBadge(capturedLvl)}");
                _onSelfMutated();
            };
            strip.AddChild(segBtn);
        }

        ContentBox.AddChild(card);
    }

    // =========================================================================
    //  TAB 3: 🗺️ Map & HUD
    // =========================================================================

    private void BuildMapHudTab()
    {
        BuildUiScaleRow();

        AddToggleRow(
            "Open Control Panel on Run Start",
            "Tabbed Control Deck (Squad · Tutor · 🎬 · 👁) starts open each run. OFF keeps it collapsed to the slim titlebar.",
            _cfg.SquadPanelOpenOnStart,
            () =>
            {
                _cfg.SquadPanelOpenOnStart = !_cfg.SquadPanelOpenOnStart;
                SaveAndNotify($"Open Control Panel on Run Start → {(_cfg.SquadPanelOpenOnStart ? "ON" : "OFF")}");
            });

        bool customPos = _cfg.HasCustomSquadPanelPosition;
        AddOptionRow(
            "Reset Panel Position",
            customPos
                ? "Moves the dragged Control Deck back to its top-right home spot below the top bar."
                : "The Control Deck is at its top-right home spot. Drag its titlebar in a run to move it.",
            "↺ Reset",
            customPos ? Sts2Theme.GoldText : Sts2Theme.MutedParchment,
            customPos ? Sts2Theme.BrassGold : Sts2Theme.BrassDim,
            () =>
            {
                _cfg.ResetSquadPanelPosition();
                Entry.Overlay?.ResetDeckPosition();
                SaveAndNotify("Control Deck position → top-right home");
            });

        AddToggleRow(
            "Bot Map Drawing & Route Wars",
            "Teammates sketch competing full-Act paths, mark risky elites, and debate routes on the map.",
            _cfg.BotMapDrawing,
            () =>
            {
                _cfg.BotMapDrawing = !_cfg.BotMapDrawing;
                SaveAndNotify($"Bot Map Drawing → {(_cfg.BotMapDrawing ? "ON" : "OFF")}");
            });

        AddToggleRow(
            "Idle Marginalia Doodling",
            "Playful bots doodle in map margins when idle and reactively frame your map drawings.",
            _cfg.IdleMapDoodling,
            () =>
            {
                _cfg.IdleMapDoodling = !_cfg.IdleMapDoodling;
                SaveAndNotify($"Idle Marginalia Doodling → {(_cfg.IdleMapDoodling ? "ON" : "OFF")}");
            });

        BuildSketchWaitRow();

        AddToggleRow(
            "Map Pen Color Legend",
            "Displays a compact MAP PENS color key on the map screen matching each player's ink.",
            _cfg.ShowMapColorLegend,
            () =>
            {
                _cfg.ShowMapColorLegend = !_cfg.ShowMapColorLegend;
                SaveAndNotify($"Map Pen Color Legend → {(_cfg.ShowMapColorLegend ? "ON" : "OFF")}");
            });

        AddToggleRow(
            "👁 Shinigami Eyes" + HotkeyPolicy.FormatOptionalHotkeySuffix(_cfg.ShinigamiToggleHotkey),
            "Neural glass-box HUD in the Control Deck's 👁 tab (51-bin value read, pulse grid, bot moods) + attention web over cards & enemies.",
            _cfg.ShinigamiMode,
            () =>
            {
                _cfg.ShinigamiMode = !_cfg.ShinigamiMode;
                BotTheSpire.Telemetry.ShinigamiTelemetryHub.CaptureEnabled = _cfg.ShinigamiMode;
                if (!_cfg.ShinigamiMode) Entry.Shinigami?.Hide();
                SaveAndNotify($"👁 Shinigami Eyes → {(_cfg.ShinigamiMode ? "ON" : "OFF")}");
            });

        AddToggleRow(
            "Follow Human Map Vote",
            "AI teammates follow your voted floor node instead of locking an independent route.",
            _cfg.FollowHumanMapVote,
            () =>
            {
                _cfg.FollowHumanMapVote = !_cfg.FollowHumanMapVote;
                SaveAndNotify($"Follow Human Map Vote → {(_cfg.FollowHumanMapVote ? "ON" : "OFF")}");
            });

        AddToggleRow(
            "End-of-Run Superlatives",
            "Shows the screenshot-ready 2×2 Squad Superlatives awards plaque on Victory or Defeat.",
            _cfg.ShowSquadSuperlatives,
            () =>
            {
                _cfg.ShowSquadSuperlatives = !_cfg.ShowSquadSuperlatives;
                if (!_cfg.ShowSquadSuperlatives) Entry.SuperlativesOverlay?.Hide();
                SaveAndNotify($"End-of-Run Superlatives → {(_cfg.ShowSquadSuperlatives ? "ON" : "OFF")}");
            });
    }

    private void BuildUiScaleRow()
    {
        const string subtitle = "Scales both text and all BotTheSpire panels live (85%–150%).";
        float s = _uiScale;
        float userScale = UiScaleMath.ComputeUserScale(_getViewportSize().Y, _cfg.UiScaleOverride);
        int activeIdx = UiScaleMath.NearestPresetIndex(userScale);

        PanelContainer card = MakeRowCard(s);
        card.TooltipText = subtitle;

        VBoxContainer box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(6, s, 4));
        card.AddChild(box);

        HBoxContainer head = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(8, s, 6));
        box.AddChild(head);

        Label title = new Label
        {
            Text = "Global UI Scale",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(title, Sts2Theme.ScaledFont(14, s), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        head.AddChild(title);

        string badgeText = _cfg.UiScaleOverride <= 0.01f
            ? $"Auto ({Math.Round(userScale * 100f):0}%)"
            : Config.FormatUiScaleOverrideLabel(_cfg.UiScaleOverride);
        Label badge = new Label
        {
            Text = badgeText,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(badge, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        head.AddChild(badge);

        Label desc = new Label
        {
            Text = subtitle,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.MarkSubtleHint(desc);
        Sts2Theme.StyleLabel(desc, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        box.AddChild(desc);

        HBoxContainer strip = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        strip.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(5, s, 4));
        box.AddChild(strip);

        int btnH = Sts2Theme.ScaledInt(30, s, 26);
        float[] presets = Config.UiScalePresets;
        for (int i = 0; i < presets.Length; i++)
        {
            float presetVal = presets[i];
            int pctInt = (int)Math.Round(presetVal * 100f);
            bool isActive = i == activeIdx;
            Button segBtn = new Button
            {
                Text = $"{pctInt}%",
                TooltipText = $"Set Global UI Scale to {pctInt}% (scales both text and all mod panels live)",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(0, btnH),
                FocusMode = Control.FocusModeEnum.None,
            };
            Sts2Theme.StyleButton(
                segBtn,
                fontSize: Sts2Theme.ScaledFont(13, s),
                accentBorder: isActive ? Sts2Theme.BrassGold : Sts2Theme.BrassDim,
                textColor: isActive ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
                primary: isActive,
                allowFocus: false,
                padH: 6,
                padV: 3,
                radius: 7);
            segBtn.Pressed += () =>
            {
                _cfg.UiScaleOverride = presetVal;
                _cfg.Save(_configPath);
                Sts2Theme.NotifyUiScaleChanged();
                _setStatus($"Saved · UI Scale → {pctInt}%");
                Entry.Overlay?.RefreshFromExternalConfig();
                Entry.BotHub?.RefreshIfVisible();
                NativeLobbyBotPanel.Instance?.RefreshNow();
                _onSelfMutated();
            };
            strip.AddChild(segBtn);
        }

        ContentBox.AddChild(card);
    }

    private void BuildSketchWaitRow()
    {
        const string tooltip = "How long bots wait after you lift the pen before reacting to off-graph drawings (route lines stay fast).";
        float s = _uiScale;
        PanelContainer card = MakeRowCard(s);
        card.TooltipText = tooltip;

        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", Math.Max(8, (int)Math.Round(10f * s)));
        card.AddChild(row);

        VBoxContainer left = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        left.AddThemeConstantOverride("separation", 1);
        row.AddChild(left);

        Label title = new Label
        {
            Text = "Sketch Assessment Delay",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(title, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        left.AddChild(title);

        Label desc = new Label
        {
            Text = tooltip,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(desc, Sts2Theme.ScaledFont(11, s), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        left.AddChild(desc);

        HBoxContainer btnGroup = new HBoxContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        btnGroup.AddThemeConstantOverride("separation", 5);
        row.AddChild(btnGroup);

        int curSec = Config.NormalizeSketchWaitSeconds(_cfg.SketchWaitSeconds);
        int[] presets = { 2, 5, 8 };
        int btnW = Math.Max(50, (int)Math.Round(58f * s));
        int btnH = Math.Max(26, (int)Math.Round(30f * s));
        for (int i = 0; i < presets.Length; i++)
        {
            int sec = presets[i];
            bool isActive = curSec == sec;
            Button pBtn = new Button
            {
                Text = $"{sec}s",
                TooltipText = sec == 5 ? $"{tooltip} (Default: 5s)" : tooltip,
                CustomMinimumSize = new Vector2(btnW, btnH),
                FocusMode = Control.FocusModeEnum.None,
            };
            Sts2Theme.StyleButton(
                pBtn,
                fontSize: Sts2Theme.ScaledFont(12, s),
                accentBorder: isActive ? Sts2Theme.BrassGold : Sts2Theme.BrassDim,
                textColor: isActive ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
                primary: isActive,
                allowFocus: false,
                padH: 8,
                padV: 4,
                radius: 7);
            pBtn.Pressed += () =>
            {
                _cfg.SketchWaitSeconds = sec;
                SaveAndNotify($"Sketch Assessment Delay → {Config.FormatSketchWaitLabel(sec)}");
            };
            btnGroup.AddChild(pBtn);
        }

        ContentBox.AddChild(card);
    }

    // =========================================================================
    //  TAB 4: 🧠 Brain & Perf
    // =========================================================================

    private void BuildBrainPerfTab()
    {
        string modeNorm = (_cfg.BrainMode ?? "purecs").Trim().ToLowerInvariant();
#if WORKSHOP_BUILD
        string brainVal = modeNorm == "heuristic" ? "Heuristic (Built-in)" : "Pure C# SIMD (In-Process)";
        string brainDesc = "Steam Workshop Pure C# build: 100% in-process SIMD neural inference or lightweight Heuristic.";
#else
        string brainVal = modeNorm switch
        {
            "tcp" => $"Remote TCP ({_cfg.ServerHost}:{_cfg.ServerPort})",
            "heuristic" => "Heuristic (Built-in)",
            _ => "Pure C# SIMD (In-Process)",
        };
        string brainDesc = "Choose neural backend: in-process Pure C# SIMD, Remote TCP, or Heuristic.";
#endif
        AddOptionRow(
            "Brain Engine",
            brainDesc,
            brainVal,
            modeNorm == "heuristic" ? Sts2Theme.MutedParchment : Sts2Theme.ArcaneTeal,
            modeNorm == "heuristic" ? Sts2Theme.BrassDim : Sts2Theme.ArcaneTeal,
            () =>
            {
                string cur = (_cfg.BrainMode ?? "purecs").Trim().ToLowerInvariant();
#if WORKSHOP_BUILD
                _cfg.BrainMode = cur == "heuristic" ? "purecs" : "heuristic";
#else
                _cfg.BrainMode = cur switch
                {
                    "purecs" => "tcp",
                    "tcp" => "heuristic",
                    _ => "purecs",
                };
#endif
                _coord.ReloadBrain();
                SaveAndNotify($"Brain Engine → {_cfg.BrainMode}");
            });

        string qualVal = _cfg.EffectiveModelPrecision == "int8"
            ? (_cfg.LowSpecMode ? "INT8 (via Low-Spec)" : "INT8 Compact (~20 MB)")
            : "FP16 Full (~38 MB)";
        AddOptionRow(
            "Model Quality",
            "Full FP16 precision for max accuracy or compact INT8 for faster CPU load & lower RAM.",
            qualVal,
            Sts2Theme.ParchmentText,
            Sts2Theme.BrassDim,
            () =>
            {
                _cfg.ModelPrecision = string.Equals(_cfg.ModelPrecision, "int8", StringComparison.OrdinalIgnoreCase) ? "fp16" : "int8";
                SaveAndNotify($"Model Quality → {_cfg.EffectiveModelPrecision.ToUpperInvariant()}");
            });

        AddToggleRow(
            "Low-Spec / Battery Mode",
            "Caps inference to 2 threads, forces INT8 weights, softens shadows, and eases pacing.",
            _cfg.LowSpecMode,
            () =>
            {
                _cfg.LowSpecMode = !_cfg.LowSpecMode;
                if (string.Equals(_cfg.BrainMode, "purecs", StringComparison.OrdinalIgnoreCase))
                {
                    _coord.ReloadBrain();
                }
                Entry.ReloadVoice();
                SaveAndNotify($"Low-Spec Mode → {(_cfg.LowSpecMode ? "ON" : "OFF")}");
                _onChromeScaleChanged();
            },
            onColor: Sts2Theme.GoldText);

#if !WORKSHOP_BUILD
        BuildCustomVoiceUrlRow();
#endif

        OptionRowUi resetRow = AddOptionRow(
            "Reset All Defaults",
            "Restores all Gameplay, Dialog, Map & HUD, and Brain options back to balanced defaults.",
            _resetArmed ? "⚠ Click Again to Reset" : "Reset Defaults",
            _resetArmed ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
            _resetArmed ? Sts2Theme.RoastBorder : Sts2Theme.DangerRed,
            () =>
            {
                if (!_resetArmed)
                {
                    _resetArmed = true;
                    _resetArmedAtMs = Time.GetTicksMsec();
                    _setStatus("Click Reset again within 4s to confirm restoring all defaults...");
                    RebuildTabContent();
                    _onLayoutChanged();
                    return;
                }
                _resetArmed = false;
                string prevBrain = _cfg.BrainMode ?? "purecs";
                bool prevLowSpec = _cfg.LowSpecMode;
                string prevPrec = _cfg.ModelPrecision ?? "fp16";
                _cfg.ResetOptionsToDefaults();
                BotTheSpire.Tutor.TutorWhatIfController.OnGlobalTutorSettingChanged();
                BotTheSpire.Tutor.TutorWhatIfController.Instance?.OnPlayModeChanged();
                BotTheSpire.Tutor.TutorWhatIfController.Instance?.OnShowMoveBadgesChanged();
                Sts2Theme.NotifyUiScaleChanged();
                if (!string.Equals(prevBrain, _cfg.BrainMode, StringComparison.OrdinalIgnoreCase)
                    || prevLowSpec != _cfg.LowSpecMode
                    || !string.Equals(prevPrec, _cfg.ModelPrecision, StringComparison.OrdinalIgnoreCase))
                {
                    _coord.ReloadBrain();
                }
                Entry.ReloadVoice();
                SaveAndNotify("All options restored to defaults!");
                _onChromeScaleChanged();
                RebuildTabContent();
                _onLayoutChanged();
            });
        Sts2Theme.StyleRibbonButton(
            resetRow.ValueBtn,
            confirm: false,
            fontSize: Sts2Theme.ScaledFont(12, _uiScale),
            textColor: _resetArmed ? Sts2Theme.GoldText : Sts2Theme.ParchmentText,
            allowFocus: false,
            padH: 12,
            padV: 4);

        // Live Engine & Calibration Status Strip
        BuildDiagnosticsCard();
        RefreshBrainDiagnostics();
    }

#if !WORKSHOP_BUILD
    private void BuildCustomVoiceUrlRow()
    {
        float s = _uiScale;
        PanelContainer card = MakeRowCard(s);
        card.TooltipText = "Optional OpenAI-compatible chat completions endpoint (e.g. local Ollama http://127.0.0.1:11434/v1/chat/completions). Leave blank for built-in offline SpireGPT.";

        VBoxContainer box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride("separation", Math.Max(4, (int)Math.Round(5f * s)));
        card.AddChild(box);

        Label title = new Label
        {
            Text = "Custom Voice URL (Optional · Ollama / OpenAI)",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(title, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        box.AddChild(title);

        Label desc = new Label
        {
            Text = "Point to a local Ollama or OpenAI-compatible URL (1.8s timeout, silent fallback). Leave blank for local .sgpt.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(desc, Sts2Theme.ScaledFont(11, s), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        box.AddChild(desc);

        HBoxContainer inputRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        inputRow.AddThemeConstantOverride("separation", 5);
        box.AddChild(inputRow);

        int ctrlH = Math.Max(26, (int)Math.Round(28f * s));
        LineEdit urlEdit = new LineEdit
        {
            Text = _cfg.CustomVoiceUrl ?? "",
            PlaceholderText = "http://127.0.0.1:11434/v1/chat/completions",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, ctrlH),
            FocusMode = Control.FocusModeEnum.Click,
        };
        Sts2Theme.StyleLineEdit(urlEdit, fontSize: Sts2Theme.ScaledFont(11, s));
        inputRow.AddChild(urlEdit);

        LineEdit modelEdit = new LineEdit
        {
            Text = _cfg.CustomVoiceModel ?? "",
            PlaceholderText = "llama3.2:3b",
            CustomMinimumSize = new Vector2((int)Math.Round(116f * s), ctrlH),
            FocusMode = Control.FocusModeEnum.Click,
        };
        Sts2Theme.StyleLineEdit(modelEdit, fontSize: Sts2Theme.ScaledFont(11, s));
        inputRow.AddChild(modelEdit);

        void ApplyCustomVoice()
        {
            _cfg.CustomVoiceUrl = (urlEdit.Text ?? "").Trim();
            _cfg.CustomVoiceModel = (modelEdit.Text ?? "").Trim();
            Entry.ReloadVoice();
            SaveAndNotify(string.IsNullOrWhiteSpace(_cfg.CustomVoiceUrl)
                ? "Voice -> Local SpireGPT"
                : $"Custom Voice URL saved ({_cfg.CustomVoiceModel})");
        }

        urlEdit.TextSubmitted += _ => ApplyCustomVoice();
        modelEdit.TextSubmitted += _ => ApplyCustomVoice();

        Button saveBtn = new Button
        {
            Text = "Save",
            CustomMinimumSize = new Vector2((int)Math.Round(56f * s), ctrlH),
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleButton(saveBtn, fontSize: Sts2Theme.ScaledFont(11, s), accentBorder: Sts2Theme.BrassGold, textColor: Sts2Theme.GoldText, primary: false, allowFocus: false, padH: 8, padV: 3, radius: 6);
        saveBtn.Pressed += ApplyCustomVoice;
        inputRow.AddChild(saveBtn);

        if (!string.IsNullOrWhiteSpace(_cfg.CustomVoiceUrl))
        {
            Button clearBtn = new Button
            {
                Text = "Clear",
                CustomMinimumSize = new Vector2((int)Math.Round(54f * s), ctrlH),
                FocusMode = Control.FocusModeEnum.None,
            };
            Sts2Theme.StyleButton(clearBtn, fontSize: Sts2Theme.ScaledFont(11, s), accentBorder: Sts2Theme.BrassDim, textColor: Sts2Theme.MutedParchment, primary: false, allowFocus: false, padH: 8, padV: 3, radius: 6);
            clearBtn.Pressed += () =>
            {
                _cfg.CustomVoiceUrl = "";
                _cfg.CustomVoiceModel = "";
                Entry.ReloadVoice();
                SaveAndNotify("Custom Voice URL cleared");
            };
            inputRow.AddChild(clearBtn);
        }

        ContentBox.AddChild(card);
    }
#endif

    private void BuildDiagnosticsCard()
    {
        float s = _uiScale;
        PanelContainer card = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.TinyOctagonTeal,
            padH: Math.Max(10, (int)Math.Round(12f * s)),
            padV: Math.Max(7, (int)Math.Round(9f * s))));

        VBoxContainer box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride("separation", 3);
        card.AddChild(box);

        Label hdr = new Label
        {
            Text = "◈ LIVE ENGINE & CALIBRATION STATUS",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(hdr, Sts2Theme.ScaledFont(11, s), Sts2Theme.ArcaneTeal, bold: true, outlineSize: 1);
        box.AddChild(hdr);

        _diagEngineLbl = MakeDiagLine(box, s, Sts2Theme.ParchmentText);
        _diagModelLbl = MakeDiagLine(box, s, Sts2Theme.GoldText);
        _diagPlattLbl = MakeDiagLine(box, s, Sts2Theme.EmeraldOk);
        _diagVoiceLbl = MakeDiagLine(box, s, Sts2Theme.ArcaneTeal);
        _diagVersionLbl = MakeDiagLine(box, s, Sts2Theme.MutedParchment);

        ContentBox.AddChild(card);
    }

    private static Label MakeDiagLine(VBoxContainer parent, float scale, Color color)
    {
        Label lbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(lbl, Sts2Theme.ScaledFont(11, scale), color, bold: false, outlineSize: 1);
        parent.AddChild(lbl);
        return lbl;
    }

    public void RefreshBrainDiagnostics()
    {
        if (_diagEngineLbl == null || !GodotObject.IsInstanceValid(_diagEngineLbl)) return;
        var diag = _coord.GetBrainDiagnostics();
        _diagEngineLbl.Text = $"Active Engine:  {diag.Engine}";
        if (_diagModelLbl != null && GodotObject.IsInstanceValid(_diagModelLbl))
        {
            _diagModelLbl.Text = $"Active Model:   {diag.Model}";
        }
        if (_diagPlattLbl != null && GodotObject.IsInstanceValid(_diagPlattLbl))
        {
            _diagPlattLbl.Text = $"Platt pwin:       {diag.Platt}";
        }
        if (_diagVoiceLbl != null && GodotObject.IsInstanceValid(_diagVoiceLbl))
        {
            string voiceStatus = Entry.Voice?.StatusLabel ?? "Fallback (no .sgpt)";
            _diagVoiceLbl.Text = $"SpireGPT Voice: {voiceStatus}";
        }
        if (_diagVersionLbl != null && GodotObject.IsInstanceValid(_diagVersionLbl))
        {
#if WORKSHOP_BUILD
            const string flavor = "Steam Workshop (100% Pure C#)";
#else
            const string flavor = "Standard Build";
#endif
            _diagVersionLbl.Text = $"Version:           BotTheSpire {Entry.ModVersionFullBadge} · {flavor} · Threads: {_cfg.EffectiveLocalThreads}";
        }
    }

    // =========================================================================
    //  ROW BUILDERS & ACTIONS
    // =========================================================================

    private void AddToggleRow(string title, string description, bool isOn, Action onToggle, Color? onColor = null)
    {
        float s = _uiScale;
        Color activeColor = onColor ?? Sts2Theme.EmeraldOk;
        Texture2D? tickTex = Sts2Theme.GetTickboxTexture(isOn);

        OptionRowUi ui = AddOptionRow(
            title,
            description,
            tickTex != null ? "" : (isOn ? "ON" : "OFF"),
            isOn ? activeColor : Sts2Theme.MutedParchment,
            isOn ? activeColor : Sts2Theme.BrassDim,
            onToggle);

        if (tickTex != null)
        {
            int chkPx = Math.Max(18, (int)Math.Round(21f * s));
            HBoxContainer inner = new HBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            inner.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            inner.AddThemeConstantOverride("separation", 7);

            TextureRect chkIcon = new TextureRect
            {
                Texture = tickTex,
                CustomMinimumSize = new Vector2(chkPx, chkPx),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            inner.AddChild(chkIcon);

            Label stateLbl = new Label
            {
                Text = isOn ? "ON" : "OFF",
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.StyleLabel(stateLbl, Sts2Theme.ScaledFont(12, s), isOn ? activeColor : Sts2Theme.MutedParchment, bold: isOn, outlineSize: 2);
            inner.AddChild(stateLbl);

            ui.ValueBtn.AddChild(inner);
        }
    }

    private static void ApplySurfacesWarningStyle(Button btn, bool isZero, float s)
    {
        if (!GodotObject.IsInstanceValid(btn)) return;
        int padH = Math.Max(10, (int)Math.Round(12f * s));
        int padV = Math.Max(4, (int)Math.Round(5f * s));
        int fontSize = Sts2Theme.ScaledFont(12, s);
        Color bg = isZero ? new Color(0.320f, 0.105f, 0.088f, 0.985f) : new Color(0.275f, 0.176f, 0.055f, 0.985f);
        Color bgHover = isZero ? new Color(0.420f, 0.145f, 0.118f, 0.995f) : new Color(0.365f, 0.235f, 0.075f, 0.995f);
        Color bgPressed = isZero ? new Color(0.235f, 0.075f, 0.062f, 0.990f) : new Color(0.205f, 0.130f, 0.040f, 0.990f);
        Color border = isZero ? new Color(0.878f, 0.353f, 0.278f, 1f) : new Color(0.961f, 0.651f, 0.290f, 1f);
        Color fg = isZero ? new Color(1.000f, 0.839f, 0.788f, 1f) : new Color(1.000f, 0.831f, 0.439f, 1f);

        StyleBoxFlat MakeBox(Color fill, Color edge) => new StyleBoxFlat
        {
            BgColor = fill,
            BorderColor = edge,
            BorderWidthLeft = 2,
            BorderWidthTop = 2,
            BorderWidthRight = 2,
            BorderWidthBottom = 2,
            CornerRadiusTopLeft = 7,
            CornerRadiusTopRight = 7,
            CornerRadiusBottomLeft = 7,
            CornerRadiusBottomRight = 7,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
        };

        StyleBoxFlat normal = MakeBox(bg, border);
        btn.SetMeta("bot_contrast_bg", bg);
        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", MakeBox(bgHover, Sts2Theme.GoldText));
        btn.AddThemeStyleboxOverride("pressed", MakeBox(bgPressed, border));
        btn.AddThemeStyleboxOverride("focus", MakeBox(bgHover, Sts2Theme.GoldText));
        btn.AddThemeStyleboxOverride("disabled", MakeBox(bg, border));

        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", fontSize);
        btn.AddThemeColorOverride("font_color", fg);
        btn.AddThemeColorOverride("font_hover_color", Colors.White);
        btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        btn.AddThemeConstantOverride("outline_size", 2);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);

        float minW = btn.CustomMinimumSize.X;
        Font? measureFont = f ?? btn.GetThemeFont("font");
        if (measureFont != null && !string.IsNullOrEmpty(btn.Text))
        {
            float needed = MathF.Ceiling(measureFont.GetStringSize(btn.Text, HorizontalAlignment.Left, -1, fontSize).X + normal.GetMinimumSize().X + 8f);
            if (needed > minW) minW = needed;
        }
        btn.CustomMinimumSize = new Vector2(minW, btn.CustomMinimumSize.Y);
    }

    private OptionRowUi AddOptionRow(
        string title,
        string description,
        string valueText,
        Color valueTextColor,
        Color valueBorderColor,
        Action onPress)
    {
        float s = _uiScale;
        PanelContainer card = MakeRowCard(s);

        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", Math.Max(8, (int)Math.Round(10f * s)));
        card.AddChild(row);

        VBoxContainer left = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        left.AddThemeConstantOverride("separation", 1);
        row.AddChild(left);

        Label titleLbl = new Label
        {
            Text = title,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(titleLbl, Sts2Theme.ScaledFont(13, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        left.AddChild(titleLbl);

        Label descLbl = new Label
        {
            Text = description,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleLabel(descLbl, Sts2Theme.ScaledFont(11, s), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        left.AddChild(descLbl);

        int btnW = Math.Max(148, (int)Math.Round(186f * s));
        int btnH = Math.Max(26, (int)Math.Round(30f * s));
        Button valBtn = new Button
        {
            Text = valueText,
            CustomMinimumSize = new Vector2(btnW, btnH),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleButton(
            valBtn,
            fontSize: Sts2Theme.ScaledFont(12, s),
            accentBorder: valueBorderColor,
            textColor: valueTextColor,
            primary: false,
            allowFocus: false,
            padH: 10,
            padV: 4,
            radius: 7);
        valBtn.Pressed += onPress;
        row.AddChild(valBtn);

        ContentBox.AddChild(card);
        return new OptionRowUi
        {
            Card = card,
            Title = titleLbl,
            Desc = descLbl,
            ValueBtn = valBtn,
        };
    }

    private static PanelContainer MakeRowCard(float s)
    {
        PanelContainer card = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(
            Sts2Theme.TinyOctagonDeep,
            padH: Math.Max(9, (int)Math.Round(11f * s)),
            padV: Math.Max(5, (int)Math.Round(6f * s))));
        return card;
    }

    private void ApplySquadPreset(Sts2Theme.SquadPreset preset)
    {
        string summary = LiveSquadControl.ApplyPreset(_cfg, _configPath, preset);
        _setStatus($"Saved · Preset {summary}");
        RebuildTabContent();
        _onLayoutChanged();
        _onSelfMutated();
    }

    private void SaveAndNotify(string statusText)
    {
        _cfg.Save(_configPath);
        _setStatus($"Saved · {statusText}");
        RebuildTabContent();
        _onLayoutChanged();
        Entry.Overlay?.RefreshFromExternalConfig();
        Entry.BotHub?.RefreshIfVisible();
        NativeLobbyBotPanel.Instance?.RefreshNow();
        _onSelfMutated();
    }

    private static void ClearChildren(Node parent)
    {
        foreach (Node child in parent.GetChildren())
        {
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }
}
