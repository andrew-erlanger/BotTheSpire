using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Driver;
using BotTheSpire.FilmRoom;
using BotTheSpire.Net;
using BotTheSpire.Tutor;

namespace BotTheSpire.Ui;

/// <summary>
/// Unified in-run <b>Tabbed Control Deck</b>: ONE draggable, browser-style floating window that replaces the
/// old Squad Crest + separate 1P Solo Tutor bar + left-margin Shinigami HUD box.
/// <code>
/// ┌──────────────────────────────────────────────────────┐
/// │ [Defect] Squad │ Tutor │ 🎬 │ 👁    [🤖 BRB] [⚙] [–] │  ← single ~32px ribbon (also the drag handle)
/// ├──────────────────────────────────────────────────────┤
/// │  Squad · Tutor · 🎬 Film · 👁 Eyes tab body            │
/// └──────────────────────────────────────────────────────┘
/// </code>
/// Auto-open on run start lives only in F5 → Map &amp; HUD (<see cref="Config.SquadPanelOpenOnStart"/>).
/// <c>[–]</c> collapses to the ribbon (there is no separate one-icon mode); clicking any tab while collapsed
/// expands straight to it. Click-vs-drag deadzone, viewport clamping and the persisted normalized anchor
/// (<see cref="Config.SquadPanelPosX"/> / <see cref="Config.SquadPanelPosY"/>) live in the pure
/// <see cref="SquadPanelDeckMath"/>; tab / collapse state in <see cref="DeckTabState"/>.
/// </summary>
public sealed partial class AiLobbyOverlay
{
    private const string DeckIconCharacter = "DEFECT";
    private static readonly Color DeckBg = new Color(0.047f, 0.071f, 0.086f, 0.955f);
    private static readonly Color TitlebarBg = new Color(0.031f, 0.047f, 0.059f, 0.985f);
    private static readonly Color TabActiveBg = new Color(0.157f, 0.216f, 0.243f, 0.990f);
    private static readonly Color TabHoverBg = new Color(0.106f, 0.153f, 0.176f, 0.990f);
    private static readonly Color TabInactiveText = new Color(0.870f, 0.840f, 0.770f, 1f);
    private static readonly Color EyesCrimson = new Color(0.957f, 0.345f, 0.345f, 1f);

    // ---- Deck chrome
    private PanelContainer _deck = null!;
    private StyleBoxFlat _deckStyle = null!;
    private PanelContainer _titleBar = null!;
    private StyleBoxFlat _titleBarStyle = null!;
    private HBoxContainer _titleRow = null!;
    private PanelContainer _deckIconFrame = null!;
    private TextureRect _deckIcon = null!;
    private Label _deckIconFallback = null!;
    private Button _tabSquadBtn = null!;
    private Button _tabTutorBtn = null!;
    private Button _tabFilmBtn = null!;
    private Button _tabEyesBtn = null!;
    private readonly Label[] _tabSeps = new Label[3];
    private Button _afkToggleBtn = null!;
    private Button _pillBugBtn = null!;
    private Button _pillCfgBtn = null!;
    private Button _pillFoldBtn = null!;
    private MarginContainer _deckBodyMargin = null!;
    private ScrollContainer _deckScroll = null!;
    private VBoxContainer _deckBodyVbox = null!;
    private VBoxContainer _squadPage = null!;
    private VBoxContainer _tutorPage = null!;
    private VBoxContainer _filmPage = null!;
    private VBoxContainer _eyesPage = null!;
    private readonly List<Label> _deckWrapLabels = new List<Label>(12);

    // ---- Squad tab (Co-op — tightened 364px mockup, Pure GM = argmax always)
    private VBoxContainer _squadCoopBox = null!;
    private HBoxContainer _squadHeadRow = null!;
    private PanelContainer _scopeDot = null!;
    private StyleBoxFlat _scopeDotStyle = null!;
    private Label _scopeHeaderLabel = null!;
    private Button _pillInsanityBadgeBtn = null!;
    private Label _crestSigilsLabel = null!;
    private Button _pillCommsBtn = null!;
    private PanelContainer _lowHpNudge = null!;
    private Label _lowHpNudgeLabel = null!;
    private Button _lowHpNudgeYesBtn = null!;
    private Button _lowHpNudgeDismissBtn = null!;
    private Label _skillSectionLabel = null!;
    private Label _skillSectionSubLabel = null!;
    private PanelContainer _skillTrack = null!;
    private HBoxContainer _skillSegments = null!;
    private Button _skillGmBtn = null!;
    private Button _skillBalBtn = null!;
    private Button _skillWildBtn = null!;
    private Label _skillConsequenceLabel = null!;
    private Label _botsSectionLabel = null!;
    private Label _botsSectionSubLabel = null!;
    private Label _holdBannerLabel = null!;
    private Label _confirmLabel = null!;
    private Label _ordersSectionLabel = null!;
    private Label _ordersSectionSubLabel = null!;
    private Button _footerDefaultsBtn = null!;
    private Button _footerSaveSquadBtn = null!;
    private Label _brbInfoLabel = null!;
    private SquadStatusRow _localAfkRow = null!;
    private readonly SquadStatusRow[] _squadRows = new SquadStatusRow[3];
    private HFlowContainer _directiveBar = null!;
    private Button _dirWaitBtn = null!;
    private Button _dirFocusBtn = null!;
    private Button _dirStanceBtn = null!;
    private Button _dirPotionsBtn = null!;
    private Button _dirMendBtn = null!;

    // ---- Squad tab (1P Solo / Spire Dojo)
    private VBoxContainer _squadSoloBox = null!;
    private SquadStatusRow _soloRow = null!;
    private Label _soloSummaryLabel = null!;
    private Label _soloNoBotsLabel = null!;

    // ---- Tutor tab (progressive disclosure — rows from SquadPanelDeckMath.ResolveTutorTabLayout)
    private readonly HFlowContainer[] _tutorRows = new HFlowContainer[3];
    private Button _tutorToggleBtn = null!;
    private Button _tutorMulliganBtn = null!;
    private PanelContainer _tutorModeTrack = null!;
    private HBoxContainer _tutorModeSegments = null!;
    private Button _tutorModeLiveBtn = null!;
    private Button _tutorModeGolfBtn = null!;
    private Button _tutorAccBtn = null!;
    private Button _pillMoveBadgesBtn = null!;
    private Button _pillHintBtn = null!;
    private HFlowContainer _tutorSurfacesRow = null!;
    private Button _tutorSurfacesBtn = null!;
    private Label _tutorStatusLabel = null!;
    private Label _tutorHotkeysFooterLabel = null!;

    // ---- 🎬 Film tab
    private Button _filmCaptureBtn = null!;
    private Button _filmOpenBtn = null!;
    private Label _filmCountLabel = null!;
    private readonly Label[] _filmClipLabels = new Label[4];

    // ---- 👁 Eyes tab
    private Button _eyesToggleBtn = null!;
    private VBoxContainer _eyesHost = null!;
    private Label _eyesOffLabel = null!;

    // ---- State
    private readonly SquadCrestAutoOpen _crestAutoOpen = new SquadCrestAutoOpen();
    private readonly DeckTabState _tabs = new DeckTabState();
    private DeckMode _deckMode = DeckMode.Hidden;
    private bool _pressActive;
    private bool _pressFromButton;
    private bool _dragging;
    private ulong _suppressClickUntilMs;
    private Vector2 _pressMouse;
    private Vector2 _pressDeckPos;
    private bool _lastAfkBtnActive;
    private bool _lastTutorBtnActive;
    private bool _lastEyesOn;
    private string _lastTutorStyleSig = "";
    private int _lastInsanityBadgeLevel = -1;
    private int _lastFilmClipCount = -1;
    private string _lastGolfAccText = "";
    private string _lastTabSignature = "";
    private int _pickerOpenSeat = -1;
    private string _lastSkillStyleSig = "";
    private string _confirmText = "";
    private ulong _confirmUntilMs;
    private int _pulseSeat = -1;
    private ulong _pulseUntilMs;
    private object? _nudgeCombatToken;
    private bool _nudgeDismissedThisCombat;
    private bool _lastDirtyOverrides;

    // =====================================================================
    //  Construction
    // =====================================================================

    private void BuildControlDeck()
    {
        bool startExpanded = SquadCrestAutoOpen.InitialExpanded(_cfg.SquadPanelOpenOnStart);
        _tabs.SetExpanded(startExpanded);
        _lastEyesOn = _cfg.ShinigamiMode;

        _deckStyle = Sts2Theme.MakePanelBox(DeckBg, Sts2Theme.BrassGold, borderW: 1, radius: 8, padH: 4, padV: 3, shadowSize: 10);
        _deck = new PanelContainer
        {
            Name = "BotTheSpireControlDeck",
            Visible = false,
            Position = new Vector2(290, 56),
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _deck.AddThemeStyleboxOverride("panel", _deckStyle);

        VBoxContainer deckVbox = Ig(new VBoxContainer());
        deckVbox.AddThemeConstantOverride("separation", 0);
        _deck.AddChild(deckVbox);

        // ---- Single browser-style titlebar (also the drag handle)
        _titleBarStyle = Sts2Theme.MakePanelBox(TitlebarBg, new Color(0f, 0f, 0f, 0f), borderW: 0, radius: 6, padH: 3, padV: 1, shadowSize: 0);
        _titleBar = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.Move,
            TooltipText = "BotTheSpire Control Deck — drag this bar to move it (F5 → Map & HUD → Reset Panel Position)",
        };
        _titleBar.AddThemeStyleboxOverride("panel", _titleBarStyle);
        _titleBar.GuiInput += OnDeckDragInput;
        deckVbox.AddChild(_titleBar);

        _titleRow = Ig(new HBoxContainer());
        _titleRow.AddThemeConstantOverride("separation", 3);
        _titleBar.AddChild(_titleRow);

        // Small framed Defect character art (STS2 native ModelDb IconTexture; "🤖" fallback)
        _deckIconFrame = Ig(new PanelContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter });
        _deckIconFrame.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(Sts2Theme.TinyOctagonTeal, padH: 2, padV: 2));
        _titleRow.AddChild(_deckIconFrame);
        _deckIcon = Sts2Theme.MakePortrait(DeckIconCharacter, 22);
        _deckIconFrame.AddChild(_deckIcon);
        _deckIconFallback = Ig(new Label
        {
            Text = "🤖",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visible = false,
        });
        _deckIconFrame.AddChild(_deckIconFallback);
        RefreshDeckIcon();

        _tabSquadBtn = MakeDeckTabButton("Squad", "Squad — bot next-steps, HP / status, ⏸ Wait / ▶ Go & directives", DeckTab.Squad);
        _titleRow.AddChild(_tabSquadBtn);
        _tabSeps[0] = MakeTabSeparator();
        _titleRow.AddChild(_tabSeps[0]);
        _tabTutorBtn = MakeDeckTabButton("Tutor", "Live Tutor — ON/OFF, Live / ⛳ Golf, Mulligan, Run Acc % & 💡 Explain (H)", DeckTab.Tutor);
        _titleRow.AddChild(_tabTutorBtn);
        _tabSeps[1] = MakeTabSeparator();
        _titleRow.AddChild(_tabSeps[1]);
        _tabFilmBtn = MakeDeckTabButton("🎬", "Film Room & Clip Capture (F9)", DeckTab.Film);
        _titleRow.AddChild(_tabFilmBtn);
        _tabSeps[2] = MakeTabSeparator();
        _titleRow.AddChild(_tabSeps[2]);
        _tabEyesBtn = MakeDeckTabButton("👁", "Shinigami Eyes Neural HUD" + HotkeyPolicy.FormatOptionalHotkeySuffix(_cfg.ShinigamiToggleHotkey), DeckTab.Eyes);
        _titleRow.AddChild(_tabEyesBtn);

        _titleRow.AddChild(Ig(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }));

        _afkToggleBtn = MakeTitlebarButton("🤖 BRB", "Hand your seat over to the 90.6% A10 AI brain until you click back in!", OnToggleAfkAutopilotPressed);
        _afkToggleBtn.Visible = false;
        _titleRow.AddChild(_afkToggleBtn);
        _pillBugBtn = MakeTitlebarButton("Bug", "Report a BotTheSpire bug (captures unobstructed screenshot)", () => BugReportModal.OpenGlobal(BotTheSpire.Telemetry.BugReportUploadHelper.ReportKindManual));
        _titleRow.AddChild(_pillBugBtn);
        _pillCfgBtn = MakeTitlebarButton("⚙", "Mod Options (F5)", () => Entry.OptionsOverlay?.Toggle());
        _titleRow.AddChild(_pillCfgBtn);
        _pillFoldBtn = MakeTitlebarButton(startExpanded ? "–" : "+", "Collapse / expand the Control Deck (the bar stays docked)", OnDeckFoldPressed);
        _titleRow.AddChild(_pillFoldBtn);

        // ---- Tab body (scroll-capped so 1280×800 at 1.19×–2.10× never clips the footer)
        _deckBodyMargin = Ig(new MarginContainer { Visible = startExpanded });
        deckVbox.AddChild(_deckBodyMargin);
        _deckScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        _deckBodyMargin.AddChild(_deckScroll);
        _deckBodyVbox = Ig(new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _deckBodyVbox.AddThemeConstantOverride("separation", 6);
        _deckScroll.AddChild(_deckBodyVbox);

        _squadPage = Ig(new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _squadPage.AddThemeConstantOverride("separation", 5);
        _deckBodyVbox.AddChild(_squadPage);
        BuildSquadPage();

        _tutorPage = Ig(new VBoxContainer { Visible = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _tutorPage.AddThemeConstantOverride("separation", 6);
        _deckBodyVbox.AddChild(_tutorPage);
        BuildTutorPage();

        _filmPage = Ig(new VBoxContainer { Visible = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _filmPage.AddThemeConstantOverride("separation", 5);
        _deckBodyVbox.AddChild(_filmPage);
        BuildFilmPage();

        _eyesPage = Ig(new VBoxContainer { Visible = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _eyesPage.AddThemeConstantOverride("separation", 5);
        _deckBodyVbox.AddChild(_eyesPage);
        BuildEyesPage();

        _layer.AddChild(_deck);

        // 👁 Shinigami HUD lives inside the Eyes tab — no separate floating left-margin box.
        Entry.Shinigami?.DockHudInto(_eyesHost);

        ApplyDeckTabUi(reposition: false);
    }

    private void BuildSquadPage()
    {
        _squadCoopBox = Ig(new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _squadCoopBox.AddThemeConstantOverride("separation", 5);
        _squadPage.AddChild(_squadCoopBox);

        // R1: Scope header + compact Banter pill + Comms wheel button
        _squadHeadRow = Ig(new HBoxContainer());
        _squadHeadRow.AddThemeConstantOverride("separation", 5);
        _squadCoopBox.AddChild(_squadHeadRow);

        _scopeDotStyle = new StyleBoxFlat
        {
            BgColor = Sts2Theme.EmeraldOk,
            BorderColor = Sts2Theme.EmeraldOk,
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
        };
        _scopeDot = Ig(new PanelContainer
        {
            CustomMinimumSize = new Vector2(8f, 8f),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        });
        _scopeDot.AddThemeStyleboxOverride("panel", _scopeDotStyle);
        _squadHeadRow.AddChild(_scopeDot);

        _scopeHeaderLabel = Ig(new Label
        {
            Text = "THIS RUN · LIVE",
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
        });
        Sts2Theme.MarkSubtleHint(_scopeHeaderLabel);
        _squadHeadRow.AddChild(_scopeHeaderLabel);

        _pillInsanityBadgeBtn = new Button
        {
            Text = BotInsanityDisplay.FormatCompactBadge(_cfg.EffectiveBotInsanityLevel),
            TooltipText = BotInsanityDisplay.FormatTooltip(_cfg.EffectiveBotInsanityLevel),
            FocusMode = Control.FocusModeEnum.None,
            ClipText = false,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _pillInsanityBadgeBtn.Pressed += OnCycleInsanityBadgePressed;
        _squadHeadRow.AddChild(_pillInsanityBadgeBtn);

        _pillCommsBtn = new Button
        {
            Text = "💬",
            TooltipText = "Spire Comms Emoji & Ping Wheel (C · Hold R3 · Enter to Talk)",
            FocusMode = Control.FocusModeEnum.None,
            ClipText = false,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _pillCommsBtn.Pressed += () => Entry.Comms?.ToggleWheel();
        _squadHeadRow.AddChild(_pillCommsBtn);

        _crestSigilsLabel = Ig(new Label
        {
            Text = "",
            Visible = false,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
        });
        Sts2Theme.MarkSubtleHint(_crestSigilsLabel);
        _squadCoopBox.AddChild(_crestSigilsLabel);

        // Conditional Low-HP Rescue Nudge (only in combat when !PureGm and <= 15% HP)
        _lowHpNudge = Ig(new PanelContainer { Visible = false });
        _lowHpNudge.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(Sts2Theme.TinyOctagonGold, padH: 7, padV: 4));
        HBoxContainer nudgeRow = Ig(new HBoxContainer());
        nudgeRow.AddThemeConstantOverride("separation", 5);
        _lowHpNudge.AddChild(nudgeRow);
        _lowHpNudgeLabel = Ig(new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
        });
        nudgeRow.AddChild(_lowHpNudgeLabel);
        _lowHpNudgeYesBtn = MakeBodyButton("Yes", "Switch the squad to 👑 Pure GM (T=0.0, Chaos OFF, argmax always)", OnLowHpNudgeYes);
        _lowHpNudgeYesBtn.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        nudgeRow.AddChild(_lowHpNudgeYesBtn);
        _lowHpNudgeDismissBtn = MakeBodyButton("✕", "Dismiss for this combat", OnLowHpNudgeDismiss);
        _lowHpNudgeDismissBtn.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        nudgeRow.AddChild(_lowHpNudgeDismissBtn);
        _squadCoopBox.AddChild(_lowHpNudge);

        // R2: BOT SKILL section + segmented track [👑 GM][⚖ Balanced][🔥 Wild]
        (_skillSectionLabel, _skillSectionSubLabel) = MakeSectionRule("BOT SKILL", "(global · live now)", _squadCoopBox);

        HBoxContainer skillWrap = Ig(new HBoxContainer());
        _squadCoopBox.AddChild(skillWrap);
        _skillTrack = Ig(new PanelContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter });
        _skillTrack.AddThemeStyleboxOverride("panel", Sts2Theme.MakeSegmentTrackBox());
        skillWrap.AddChild(_skillTrack);
        _skillSegments = Ig(new HBoxContainer());
        _skillSegments.AddThemeConstantOverride("separation", 2);
        _skillTrack.AddChild(_skillSegments);

        _skillGmBtn = MakeBodyButton(
            SquadSkillMath.FormatSegmentLabel(SquadSkillTier.PureGm),
            SquadSkillMath.FormatTooltip(SquadSkillTier.PureGm),
            () => OnSkillSegmentPressed(SquadSkillTier.PureGm));
        _skillBalBtn = MakeBodyButton(
            SquadSkillMath.FormatSegmentLabel(SquadSkillTier.Balanced),
            SquadSkillMath.FormatTooltip(SquadSkillTier.Balanced),
            () => OnSkillSegmentPressed(SquadSkillTier.Balanced));
        _skillWildBtn = MakeBodyButton(
            SquadSkillMath.FormatSegmentLabel(SquadSkillTier.Wild),
            SquadSkillMath.FormatTooltip(SquadSkillTier.Wild),
            () => OnSkillSegmentPressed(SquadSkillTier.Wild));
        _skillSegments.AddChild(_skillGmBtn);
        _skillSegments.AddChild(_skillBalBtn);
        _skillSegments.AddChild(_skillWildBtn);

        // R3: Dynamic consequence / (T, ε) status line
        _skillConsequenceLabel = MakeWrapLabel(SquadSkillMath.FormatConsequenceLine(SquadSkillTier.PureGm, 0, 0f));
        Sts2Theme.MarkSubtleHint(_skillConsequenceLabel);
        _squadCoopBox.AddChild(_skillConsequenceLabel);

        _holdBannerLabel = MakeWrapLabel("");
        _holdBannerLabel.Visible = false;
        _squadCoopBox.AddChild(_holdBannerLabel);

        // R4: YOUR BOTS (this run) — local AFK card + up to 3 seat cards with inline 2x3 picker
        (_botsSectionLabel, _botsSectionSubLabel) = MakeSectionRule("YOUR BOTS", "(this run)", _squadCoopBox);

        _localAfkRow = MakeSquadRow(Sts2Theme.TinyOctagonGold);
        _squadCoopBox.AddChild(_localAfkRow.Root);
        for (int i = 0; i < _squadRows.Length; i++)
        {
            _squadRows[i] = MakeBotSeatCard(i);
            _squadCoopBox.AddChild(_squadRows[i].Root);
        }

        // R5: Calm 4s inline confirmation (independent of ShowActivityToasts)
        _confirmLabel = MakeWrapLabel("");
        _confirmLabel.Visible = false;
        Sts2Theme.MarkSubtleHint(_confirmLabel);
        _squadCoopBox.AddChild(_confirmLabel);

        // R6: SQUAD ORDERS (all bots) — category labels by default, NO duplicate ⚙ Options button
        (_ordersSectionLabel, _ordersSectionSubLabel) = MakeSectionRule("SQUAD ORDERS", "(all bots)", _squadCoopBox);

        _directiveBar = Ig(new HFlowContainer());
        _directiveBar.AddThemeConstantOverride("h_separation", 4);
        _directiveBar.AddThemeConstantOverride("v_separation", 4);
        _squadCoopBox.AddChild(_directiveBar);

        _dirWaitBtn = MakeQuickDirectiveButton("⏸ Wait", "Hold AI bots indefinitely until you click ▶ Go! or end your turn", () => TriggerDirective("wait"));
        _dirFocusBtn = MakeQuickDirectiveButton("🎯 Focus", "Cycle which living enemy your AI bots should focus fire", () => TriggerDirective("focus"));
        _dirStanceBtn = MakeQuickDirectiveButton("⚔ Stance", "Cycle AI combat stance: Default → Play Safe → Go Aggressive!", () => TriggerDirective("stance"));
        _dirPotionsBtn = MakeQuickDirectiveButton("🧪 Potions", "Cycle AI potion policy: Default → Save Potions → Use Potions!", () => TriggerDirective("potions"));
        _dirMendBtn = MakeQuickDirectiveButton("💖 Mend", "Ask an AI teammate to Mend you at this campfire", () => TriggerDirective("mend"));
        _dirWaitBtn.Visible = false;
        _dirFocusBtn.Visible = false;
        _dirMendBtn.Visible = false;
        _directiveBar.AddChild(_dirWaitBtn);
        _directiveBar.AddChild(_dirFocusBtn);
        _directiveBar.AddChild(_dirStanceBtn);
        _directiveBar.AddChild(_dirPotionsBtn);
        _directiveBar.AddChild(_dirMendBtn);

        // R7: Footer links (borderless AccLabelButton style)
        ColorRect footerRule = Ig(new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0f, 1f),
        });
        _squadCoopBox.AddChild(footerRule);

        HFlowContainer footerRow = Ig(new HFlowContainer());
        footerRow.AddThemeConstantOverride("h_separation", 10);
        footerRow.AddThemeConstantOverride("v_separation", 2);
        _squadCoopBox.AddChild(footerRow);

        _footerDefaultsBtn = MakeBodyButton(
            "⚙ Global defaults (F5) ›",
            "Open F5 Global Defaults (Bots & Skill tab)",
            OnOpenGlobalDefaultsPressed);
        _footerSaveSquadBtn = MakeBodyButton(
            "💾 Save lineup for future runs",
            "Copy this run's live bot personalities into Config.AiPersonalities as your default lineup",
            OnSaveSquadDefaultPressed);
        footerRow.AddChild(_footerDefaultsBtn);
        footerRow.AddChild(_footerSaveSquadBtn);

        _brbInfoLabel = MakeWrapLabel("");
        _brbInfoLabel.Visible = false;
        Sts2Theme.MarkSubtleHint(_brbInfoLabel);
        _squadCoopBox.AddChild(_brbInfoLabel);

        // 1P Solo / Spire Dojo summary
        _squadSoloBox = Ig(new VBoxContainer { Visible = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _squadSoloBox.AddThemeConstantOverride("separation", 5);
        _squadPage.AddChild(_squadSoloBox);
        _soloRow = MakeSquadRow(Sts2Theme.TinyOctagonDeep);
        _squadSoloBox.AddChild(_soloRow.Root);
        _soloSummaryLabel = MakeWrapLabel("");
        _squadSoloBox.AddChild(_soloSummaryLabel);
        _soloNoBotsLabel = MakeWrapLabel("No AI bots this run · Bot Skill lives in F5 for co-op runs.");
        Sts2Theme.MarkSubtleHint(_soloNoBotsLabel);
        _squadSoloBox.AddChild(_soloNoBotsLabel);
    }

    private static (Label Main, Label Sub) MakeSectionRule(string title, string sub, VBoxContainer parent)
    {
        HBoxContainer row = Ig(new HBoxContainer());
        row.AddThemeConstantOverride("separation", 5);
        Label mainLbl = Ig(new Label { Text = title, VerticalAlignment = VerticalAlignment.Center });
        Sts2Theme.MarkSubtleHint(mainLbl);
        row.AddChild(mainLbl);
        Label subLbl = Ig(new Label { Text = sub, VerticalAlignment = VerticalAlignment.Center });
        Sts2Theme.MarkSubtleHint(subLbl);
        row.AddChild(subLbl);
        ColorRect line = Ig(new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(8f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        });
        row.AddChild(line);
        parent.AddChild(row);
        return (mainLbl, subLbl);
    }

    private SquadStatusRow MakeBotSeatCard(int slotIdx)
    {
        PanelContainer wrap = Ig(new PanelContainer { Visible = false });
        wrap.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(Sts2Theme.TinyOctagonDeep, padH: 7, padV: 5));

        VBoxContainer cardVbox = Ig(new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        cardVbox.AddThemeConstantOverride("separation", 4);
        wrap.AddChild(cardVbox);

        HBoxContainer topRow = Ig(new HBoxContainer());
        topRow.AddThemeConstantOverride("separation", 7);
        cardVbox.AddChild(topRow);

        ColorRect pip = Ig(new ColorRect
        {
            Color = new Color(0f, 0f, 0f, 0f),
            CustomMinimumSize = new Vector2(4f, 30f),
            SizeFlagsVertical = Control.SizeFlags.Fill,
        });
        topRow.AddChild(pip);

        VBoxContainer mainVbox = Ig(new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        mainVbox.AddThemeConstantOverride("separation", 2);
        topRow.AddChild(mainVbox);

        // Line 1: Portrait + S# · Name + Right-aligned Personality Badge
        HBoxContainer line1 = Ig(new HBoxContainer());
        line1.AddThemeConstantOverride("separation", 5);
        mainVbox.AddChild(line1);

        TextureRect portrait = Sts2Theme.MakePortrait(null, 18);
        line1.AddChild(portrait);

        Label nameLbl = Ig(new Label
        {
            Text = "",
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
        });
        line1.AddChild(nameLbl);

        Button persBtn = new Button
        {
            Text = BotPersonality.FormatShortBadge(BotPersonality.Balanced) + " ▾",
            FocusMode = Control.FocusModeEnum.None,
            ClipText = false,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        int capturedSlot = slotIdx;
        persBtn.Pressed += () => OnPersonalityBadgePressed(capturedSlot);
        persBtn.GuiInput += ev => OnPersonalityBadgeGuiInput(capturedSlot, ev);
        line1.AddChild(persBtn);

        // Line 2: HP tone pill + clipped action text
        HBoxContainer line2 = Ig(new HBoxContainer());
        line2.AddThemeConstantOverride("separation", 5);
        mainVbox.AddChild(line2);

        Label hpLbl = Ig(new Label { Text = "", VerticalAlignment = VerticalAlignment.Center });
        Sts2Theme.MarkSubtleHint(hpLbl);
        line2.AddChild(hpLbl);

        Label actLbl = Ig(new Label
        {
            Text = "",
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
        });
        Sts2Theme.MarkSubtleHint(actLbl);
        line2.AddChild(actLbl);

        // Inline 2x3 Octagonal Personality Picker (173px/chip at 1x -> zero clipping!)
        VBoxContainer pickerWrap = Ig(new VBoxContainer { Visible = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        pickerWrap.AddThemeConstantOverride("separation", 5);
        cardVbox.AddChild(pickerWrap);

        ColorRect sep = Ig(new ColorRect
        {
            Color = Sts2Theme.HairlineDivider,
            CustomMinimumSize = new Vector2(0f, 1f),
        });
        pickerWrap.AddChild(sep);

        GridContainer grid = Ig(new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        grid.AddThemeConstantOverride("h_separation", 5);
        grid.AddThemeConstantOverride("v_separation", 5);
        pickerWrap.AddChild(grid);

        string[] order = BotPersonalityDisplay.UiCycleOrder;
        Button[] chips = new Button[order.Length];
        for (int c = 0; c < order.Length; c++)
        {
            string pid = order[c];
            Button chip = new Button
            {
                Text = BotPersonalityDisplay.FormatDisplayName(pid),
                TooltipText = BotPersonalityDisplay.FormatTooltip(pid),
                FocusMode = Control.FocusModeEnum.None,
                ClipText = false,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            };
            chip.Pressed += () => OnPersonalityChipPressed(capturedSlot, pid);
            chips[c] = chip;
            grid.AddChild(chip);
        }

        Label effectLbl = MakeWrapLabel("");
        Sts2Theme.MarkSubtleHint(effectLbl);
        pickerWrap.AddChild(effectLbl);

        return new SquadStatusRow
        {
            Root = wrap,
            Portrait = portrait,
            NameHpLabel = nameLbl,
            HpLabel = hpLbl,
            ActionLabel = actLbl,
            PersonalityBtn = persBtn,
            PickerWrap = pickerWrap,
            PickerChips = chips,
            EffectLabel = effectLbl,
            SeatPip = pip,
        };
    }

    private void BuildTutorPage()
    {
        // Row placement comes from the pure layout (Tutor ON / Golf shows every control).
        TutorTabLayout full = SquadPanelDeckMath.ResolveTutorTabLayout(tutorOn: true, isGolf: true);
        for (int i = 0; i < _tutorRows.Length; i++)
        {
            _tutorRows[i] = MakeFlowRow();
            _tutorPage.AddChild(_tutorRows[i]);
        }
        HFlowContainer Row(int r) => _tutorRows[Math.Clamp(r, 1, _tutorRows.Length) - 1];

        // Row 1: [🎓 Tutor: ON/OFF]  [↩ Mulligan: ON/OFF]
        _tutorToggleBtn = MakeBodyButton(
            TutorBarVisibility.FormatSoloTutorToggleLabel(TutorWhatIfController.IsTutorEffectivelyEnabled),
            "Live Tutor for THIS run: catches major blunders in combat, card drafts & campfires + 💡 hint (H)",
            OnToggleRunTutorModePressed);
        Row(full.ToggleRow).AddChild(_tutorToggleBtn);
        _tutorMulliganBtn = MakeBodyButton("↩ Mulligan: OFF",
            "⛳ Golf Mode: pause ONLY before ?? blunders to offer [↺ Take Back] or [Play Anyway]",
            OnToggleMulliganPressed);
        Row(full.MulliganRow).AddChild(_tutorMulliganBtn);

        // Row 2: recessed 2-segment track ┃[⚡ Live][⛳ Golf]┃ + compact "Acc: 87.5%" right beside Golf
        _tutorModeTrack = Ig(new PanelContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter });
        _tutorModeTrack.AddThemeStyleboxOverride("panel", Sts2Theme.MakeSegmentTrackBox());
        Row(full.ModeRow).AddChild(_tutorModeTrack);
        _tutorModeSegments = Ig(new HBoxContainer());
        _tutorModeSegments.AddThemeConstantOverride("separation", 2);
        _tutorModeTrack.AddChild(_tutorModeSegments);
        _tutorModeLiveBtn = MakeBodyButton("⚡ Live",
            "⚡ Live Mode: pre-move GM % boxes & Hover Whispers before you move",
            () => OnTutorModeSegmentPressed(TutorPlayMode.Live));
        _tutorModeSegments.AddChild(_tutorModeLiveBtn);
        _tutorModeGolfBtn = MakeBodyButton("⛳ Golf",
            "⛳ Golf Mode: 100% blind pre-move + Chess.com-style post-move grades & Run Accuracy",
            () => OnTutorModeSegmentPressed(TutorPlayMode.Golf));
        _tutorModeSegments.AddChild(_tutorModeGolfBtn);
        _tutorAccBtn = MakeBodyButton("Acc: —", "Golf Mode Run Accuracy — click to review your last graded move", OnGolfAccPillPressed);
        _tutorAccBtn.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        Row(full.AccRow).AddChild(_tutorAccBtn);

        // Row 3: [% Boxes: ON/OFF]  [💡 Explain (H)]
        _pillMoveBadgesBtn = MakeBodyButton("% Boxes: OFF", "Toggle GM % Highlight Boxes", OnToggleTutorMoveBadgesPressed);
        Row(full.BoxesRow).AddChild(_pillMoveBadgesBtn);
        _pillHintBtn = MakeBodyButton("💡 Explain (H)", "Open Full Grandmaster Breakdown & Play GM Pick (H)",
            () => Entry.TutorController?.RequestActiveHint());
        Row(full.HintRow).AddChild(_pillHintBtn);

        // Row 4 (progressive disclosure: ON only): [Surfaces (8/8)] / [⚠ Surfaces (1/8)]
        _tutorSurfacesRow = MakeFlowRow();
        _tutorPage.AddChild(_tutorSurfacesRow);
        int initSurfMask = _cfg.TutorEnabledSurfacesMask;
        int initSurfCount = TutorSurfacePreferences.CountEnabled(initSurfMask);
        _tutorSurfacesBtn = MakeBodyButton(
            TutorSurfacePreferences.FormatSurfacesButtonLabel(initSurfCount, TutorSurfacePreferences.SurfaceCount),
            TutorSurfacePreferences.FormatSurfacesTooltip(initSurfMask),
            () => Entry.TutorSurfacesModal?.Open());
        _tutorSurfacesRow.AddChild(_tutorSurfacesBtn);

        // Tutor OFF: the single muted helper line under [🎓 Tutor: OFF]
        _tutorStatusLabel = MakeWrapLabel(SquadPanelDeckMath.TutorOffHelperText);
        Sts2Theme.MarkSubtleHint(_tutorStatusLabel);
        _tutorPage.AddChild(_tutorStatusLabel);

        // Compact muted hotkey footer strip (never widens any button; [C] Comms shown in Co-op only)
        _tutorHotkeysFooterLabel = Ig(new Label
        {
            Text = HotkeyPolicy.FormatDeckTutorFooterStrip(_cfg.TutorToggleHotkey, _cfg.GolfToggleHotkey, isCoop: false),
            TooltipText = "In-run hotkeys — open F5 → Hotkeys for full reference",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });
        Sts2Theme.MarkSubtleHint(_tutorHotkeysFooterLabel);
        _tutorPage.AddChild(_tutorHotkeysFooterLabel);
    }

    private void BuildFilmPage()
    {
        _filmCaptureBtn = MakeBodyButton("📸 Capture Clip (F9)", "Clip this exact moment for the Film Room — same as pressing F9", OnFilmCapturePressed);
        _filmCaptureBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _filmPage.AddChild(_filmCaptureBtn);

        _filmCountLabel = MakeWrapLabel("");
        _filmPage.AddChild(_filmCountLabel);
        for (int i = 0; i < _filmClipLabels.Length; i++)
        {
            _filmClipLabels[i] = Ig(new Label { Text = "", Visible = false, ClipText = true });
            _filmPage.AddChild(_filmClipLabels[i]);
        }

        _filmOpenBtn = MakeBodyButton("🎬 Open Film Room (Shift+F9)", "Open the full Fumble Card preview / export gallery",
            () => Entry.OpenFilmRoomQuickPreview());
        _filmOpenBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _filmPage.AddChild(_filmOpenBtn);
    }

    private void BuildEyesPage()
    {
        string eyesSuffix = HotkeyPolicy.FormatOptionalHotkeySuffix(_cfg.ShinigamiToggleHotkey, brackets: true);
        _eyesToggleBtn = MakeBodyButton("👁 Neural HUD & Scan Reticles: OFF" + eyesSuffix,
            "👁 Shinigami Eyes: center-top neural flow strip & neon-red corner scan reticles over hand cards, enemies, relics & teammates" + HotkeyPolicy.FormatOptionalHotkeySuffix(_cfg.ShinigamiToggleHotkey),
            OnEyesTogglePressed);
        _eyesToggleBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _eyesPage.AddChild(_eyesToggleBtn);

        _eyesOffLabel = MakeWrapLabel("Turn ON to stream SpireNet's live P(Win) · ⏳ E[Floors Left] · H(π), the 51-bin HL-Gauss oscilloscope, the neural pulse grid and the co-op mind read right here.");
        _eyesPage.AddChild(_eyesOffLabel);

        _eyesHost = Ig(new VBoxContainer());
        _eyesPage.AddChild(_eyesHost);
    }

    // =====================================================================
    //  Scale / external refresh entry points
    // =====================================================================

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_deck)) return;
        ApplyUiScaleStyling();
        if (_deck.Visible) PositionDeck();
        if (_afkBanner.Visible) PositionAfkBanner();
    }

    public void RefreshDirectiveChromeNow()
    {
        RefreshDirectiveButtons();
        RefreshCrestHeaderSigils();
        if (_deck.Visible) PositionDeck();
    }

    public void RefreshFromExternalConfig()
    {
        RefreshTutorUi();
        RefreshInsanityBadge(force: true);
        RefreshCrestHeaderSigils();
        RefreshHudChrome(Time.GetTicksMsec());
        if (GodotObject.IsInstanceValid(_deck) && _deck.Visible)
        {
            if (_tabs.Expanded) RefreshActivePage(Time.GetTicksMsec());
            PositionDeck();
        }
    }

    private void ApplyUiScaleStyling()
    {
        float s = CurrentUiScale();
        Sts2Theme.StyleLabel(_afkBannerLabel, fontSize: Sts2Theme.ScaledFont(13, s), color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleButton(_afkBannerBackBtn, fontSize: Sts2Theme.ScaledFont(13, s), accentBorder: Sts2Theme.EmeraldOk, textColor: Sts2Theme.GoldText, primary: true, allowFocus: false, padH: Sts2Theme.ScaledInt(10, s, 8), padV: Sts2Theme.ScaledInt(4, s, 3), radius: 6);
        ApplyDeckScaleStyling(s);
    }

    private static T Ig<T>(T c) where T : Control
    {
        c.MouseFilter = Control.MouseFilterEnum.Ignore;
        return c;
    }

    private Label MakeWrapLabel(string text)
    {
        Label l = Ig(new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart });
        _deckWrapLabels.Add(l);
        return l;
    }

    private static HFlowContainer MakeFlowRow()
    {
        HFlowContainer row = Ig(new HFlowContainer());
        row.AddThemeConstantOverride("h_separation", 6);
        row.AddThemeConstantOverride("v_separation", 5);
        return row;
    }

    private static Label MakeTabSeparator()
    {
        Label sep = Ig(new Label { Text = "│", VerticalAlignment = VerticalAlignment.Center });
        Sts2Theme.StyleLabel(sep, fontSize: 13, color: Sts2Theme.BrassDim, bold: false, outlineSize: 0);
        return sep;
    }

    private static SquadStatusRow MakeSquadRow(Color tint)
    {
        PanelContainer wrap = Ig(new PanelContainer { Visible = false });
        wrap.AddThemeStyleboxOverride("panel", Sts2Theme.MakeTinyOctagonBox(tint, padH: 7, padV: 3));
        HBoxContainer row = Ig(new HBoxContainer());
        row.AddThemeConstantOverride("separation", 6);
        wrap.AddChild(row);
        // Per-seat identity pip: same hue family as this seat's map pen (SeatColorPalette).
        ColorRect pip = Ig(new ColorRect
        {
            Color = new Color(0f, 0f, 0f, 0f),
            CustomMinimumSize = new Vector2(4f, 16f),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        });
        row.AddChild(pip);
        TextureRect portrait = Sts2Theme.MakePortrait(null, 18);
        row.AddChild(portrait);
        Label nameHp = Ig(new Label { Text = "", VerticalAlignment = VerticalAlignment.Center });
        row.AddChild(nameHp);
        Label act = Ig(new Label
        {
            Text = "",
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
        });
        row.AddChild(act);
        Sts2Theme.MarkSubtleHint(act);
        return new SquadStatusRow { Root = wrap, Portrait = portrait, NameHpLabel = nameHp, ActionLabel = act, SeatPip = pip };
    }

    private Button MakeDeckTabButton(string text, string tooltip, DeckTab tab)
    {
        Button b = new Button
        {
            Text = text,
            TooltipText = tooltip,
            FocusMode = Control.FocusModeEnum.None,
            ClipText = false,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        b.GuiInput += OnDeckButtonDragInput;
        b.Pressed += () =>
        {
            if (ConsumeDragClick()) return;
            OnDeckTabClicked(tab);
        };
        return b;
    }

    private Button MakeTitlebarButton(string text, string tooltip, Action onClick)
    {
        Button b = new Button
        {
            Text = text,
            TooltipText = tooltip,
            FocusMode = Control.FocusModeEnum.None,
            ClipText = false,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        b.GuiInput += OnDeckButtonDragInput;
        b.Pressed += () =>
        {
            if (ConsumeDragClick()) return;
            onClick();
        };
        return b;
    }

    private static Button MakeBodyButton(string text, string tooltip, Action onClick)
    {
        Button b = new Button
        {
            Text = text,
            TooltipText = tooltip,
            FocusMode = Control.FocusModeEnum.None,
            ClipText = false,
        };
        b.Pressed += onClick;
        return b;
    }

    private void RefreshDeckIcon()
    {
        Texture2D? tex = null;
        try { tex = Sts2Theme.GetCharacterIcon(DeckIconCharacter); } catch { tex = null; }
        bool has = tex != null && GodotObject.IsInstanceValid(tex);
        if (GodotObject.IsInstanceValid(_deckIcon))
        {
            _deckIcon.Texture = has ? tex : null;
            _deckIcon.Visible = has;
        }
        if (GodotObject.IsInstanceValid(_deckIconFallback)) _deckIconFallback.Visible = !has;
    }

    // =====================================================================
    //  Click-vs-drag (6px deadzone) from the single titlebar
    // =====================================================================

    private void OnDeckDragInput(InputEvent ev) => HandleDeckDragInput(ev, fromButton: false);

    private void OnDeckButtonDragInput(InputEvent ev) => HandleDeckDragInput(ev, fromButton: true);

    private void HandleDeckDragInput(InputEvent ev, bool fromButton)
    {
        if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed) BeginDeckPress(mb.GlobalPosition, fromButton);
            else EndDeckPress();
        }
        else if (ev is InputEventMouseMotion mm && _pressActive)
        {
            UpdateDeckDrag(mm.GlobalPosition);
        }
    }

    private void BeginDeckPress(Vector2 mouse, bool fromButton)
    {
        _pressActive = true;
        _pressFromButton = fromButton;
        _dragging = false;
        _pressMouse = mouse;
        _pressDeckPos = _deck.Position;
    }

    private float CurrentTopBarBottomY(Vector2 vp)
    {
        Sts2Theme.TryGetTopBarMetrics(vp, out float topBarBottom, out _);
        return MathF.Max(SquadPanelDeckMath.DefaultTopBarBottomY, topBarBottom);
    }

    private void UpdateDeckDrag(Vector2 mouse)
    {
        float threshold = _pressFromButton
            ? SquadPanelDeckMath.ButtonDragThresholdPx
            : SquadPanelDeckMath.DragThresholdPx;
        if (!_dragging && SquadPanelDeckMath.IsDrag(_pressMouse.X, _pressMouse.Y, mouse.X, mouse.Y, threshold))
        {
            _dragging = true;
        }
        if (!_dragging) return;
        Vector2 vp = ViewportSize();
        Vector2 sz = _deck.Size;
        Vector2 want = _pressDeckPos + (mouse - _pressMouse);
        DeckPoint p = SquadPanelDeckMath.Clamp(
            want.X, want.Y, sz.X, sz.Y, vp.X, vp.Y,
            topBarBottomY: CurrentTopBarBottomY(vp));
        _deck.Position = new Vector2(p.X, p.Y);
        PositionToasts();
        if (_afkBanner.Visible) PositionAfkBanner();
    }

    private void EndDeckPress()
    {
        if (!_pressActive) return;
        _pressActive = false;
        _pressFromButton = false;
        if (!_dragging) return;
        _dragging = false;
        // The Button emits Pressed right after this release event: swallow it so a drag never fires a tab.
        _suppressClickUntilMs = Time.GetTicksMsec() + 120UL;

        Vector2 vp = ViewportSize();
        (float nx, float ny) = SquadPanelDeckMath.ToNormalized(
            _deck.Position.X, _deck.Position.Y, _deck.Size.X, RibbonHeight(), vp.X, vp.Y,
            topBarBottomY: CurrentTopBarBottomY(vp));
        _cfg.SquadPanelPosX = nx;
        _cfg.SquadPanelPosY = ny;
        _cfg.Save(_configPath);
        PositionDeck();
        Log.Info($"[Hud] Control Deck dragged → normalized ({nx:0.000}, {ny:0.000})");
    }

    private bool ConsumeDragClick()
    {
        if (_suppressClickUntilMs == 0UL) return false;
        bool suppress = Time.GetTicksMsec() <= _suppressClickUntilMs;
        _suppressClickUntilMs = 0UL;
        return suppress;
    }

    /// <summary>Per-frame safety net: a release that never reached the titlebar (e.g. deck hidden mid-drag) ends the drag.</summary>
    private void TickDeckDrag()
    {
        if (_pressActive && !Input.IsMouseButtonPressed(MouseButton.Left)) EndDeckPress();
    }

    /// <summary>F5 → Map &amp; HUD → Reset Panel Position.</summary>
    public void ResetDeckPosition()
    {
        _cfg.ResetSquadPanelPosition();
        _cfg.Save(_configPath);
        if (GodotObject.IsInstanceValid(_deck) && _deck.Visible) PositionDeck();
    }

    // =====================================================================
    //  Tabs / collapse
    // =====================================================================

    internal void OpenSquadTab()
    {
        if (!GodotObject.IsInstanceValid(_deck)) return;
        _tabs.SetExpanded(true);
        _tabs.Select(DeckTab.Squad);
        ApplyDeckTabUi();
    }

    private void OnDeckTabClicked(DeckTab tab)
    {
        if (tab != DeckTab.Squad) _pickerOpenSeat = -1;
        if (_tabs.ClickTab(tab)) ApplyDeckTabUi();
    }

    private void OnDeckFoldPressed()
    {
        _tabs.ToggleCollapsed();
        ApplyDeckTabUi();
    }

    internal void SetCrestExpanded(bool expanded)
    {
        _tabs.SetExpanded(expanded);
        ApplyDeckTabUi();
    }

    private void ApplyDeckTabUi(bool reposition = true)
    {
        bool expanded = _tabs.Expanded;
        DeckTab t = _tabs.Active;
        _deckBodyMargin.Visible = expanded;
        _squadPage.Visible = t == DeckTab.Squad;
        _tutorPage.Visible = t == DeckTab.Tutor;
        _filmPage.Visible = t == DeckTab.Film;
        _eyesPage.Visible = t == DeckTab.Eyes;
        _pillFoldBtn.Text = expanded ? "–" : "+";
        _pillFoldBtn.TooltipText = expanded
            ? "Collapse to the slim bar (click any tab to reopen)"
            : "Expand the Control Deck";
        _lastTabSignature = "";
        RefreshTitlebarIndicators();
        if (!reposition) return;
        if (expanded) RefreshActivePage(Time.GetTicksMsec());
        _deck.ResetSize();
        if (_deck.Visible) PositionDeck();
        if (_afkBanner.Visible) PositionAfkBanner();
    }

    /// <summary>Called by <see cref="ShinigamiOverlay.SetMode"/> (F7 / F5 / BotHub / 👁 tab) for an instant tab-dot + tab-switch update.</summary>
    public void NotifyShinigamiModeChanged()
    {
        if (!GodotObject.IsInstanceValid(_deck)) return;
        bool on = _cfg.ShinigamiMode;
        if (on == _lastEyesOn) return;
        _lastEyesOn = on;
        _tabs.OnEyesModeChanged(on);
        RefreshHudChrome(Time.GetTicksMsec());
        ApplyDeckTabUi();
    }

    private void RefreshTitlebarIndicators()
    {
        bool tutorOn = TutorWhatIfController.IsTutorEffectivelyEnabled;
        bool eyesOn = _cfg.ShinigamiMode;
        int clips = FilmRoomTracker.Instance.ManualClipCount;
        string sig = $"{(int)_tabs.Active}|{_tabs.Expanded}|{tutorOn}|{eyesOn}|{clips}|{_deckMode}";
        if (sig == _lastTabSignature) return;
        _lastTabSignature = sig;

        float s = CurrentUiScale();
        DeckTab active = _tabs.Active;
        bool exp = _tabs.Expanded;
        _tabSquadBtn.TooltipText = _deckMode == DeckMode.Solo
            ? "Squad — 1P Solo / Spire Dojo run summary"
            : "Squad — bot next-steps, HP / status, ⏸ Wait / ▶ Go & directives";
        _tabTutorBtn.Text = tutorOn ? "Tutor ●" : "Tutor";
        _tabFilmBtn.Text = SquadPanelDeckMath.FormatFilmTabLabel(clips);
        _tabEyesBtn.Text = eyesOn ? "👁●" : "👁";
        string eyesHk = HotkeyPolicy.FormatOptionalHotkeySuffix(_cfg.ShinigamiToggleHotkey);
        _tabEyesBtn.TooltipText = eyesOn ? $"Shinigami Eyes Neural HUD{eyesHk} — ON" : $"Shinigami Eyes Neural HUD{eyesHk}";
        StyleDeckTab(_tabSquadBtn, exp && active == DeckTab.Squad, null, s);
        StyleDeckTab(_tabTutorBtn, exp && active == DeckTab.Tutor, tutorOn ? Sts2Theme.GoldText : null, s);
        StyleDeckTab(_tabFilmBtn, exp && active == DeckTab.Film, clips > 0 ? Sts2Theme.GoldText : null, s);
        StyleDeckTab(_tabEyesBtn, exp && active == DeckTab.Eyes, eyesOn ? EyesCrimson : null, s);
    }

    // =====================================================================
    //  Per-refresh content
    // =====================================================================

    private void RefreshActivePage(ulong now)
    {
        switch (_tabs.Active)
        {
            case DeckTab.Squad:
                RefreshSquadPage();
                break;
            case DeckTab.Tutor:
                RefreshTutorUi();
                break;
            case DeckTab.Film:
                RefreshFilmPage(force: false);
                break;
            case DeckTab.Eyes:
                RefreshEyesPage();
                break;
        }
    }

    private void RefreshSquadPage()
    {
        bool solo = _deckMode == DeckMode.Solo;
        _squadCoopBox.Visible = !solo;
        _squadSoloBox.Visible = solo;
        RunState? rs = RunManager.Instance?.State;
        if (rs == null) return;

        if (solo)
        {
            _pickerOpenSeat = -1;
            int seat = ResolveLocalPlayerSeat();
            if (seat < 0 || seat >= rs.Players.Count) seat = 0;
            Player? p = seat < rs.Players.Count ? rs.Players[seat] : null;
            if (p != null)
            {
                string ch = p.Character?.Id.Entry ?? "IRONCLAD";
                Color soloColor = SeatColors.Ui(SeatColors.PartyOf(rs.Players), seat);
                UpdateSquadRow(_soloRow, ch, soloColor, $"{Config.FormatCharTitle(ch)} {p.Creature.CurrentHp}/{p.Creature.MaxHp}", "");
            }
            bool tutorOn = TutorWhatIfController.IsTutorEffectivelyEnabled;
            string runKind = SpireDojoRun.IsActive ? "🥋 Spire Dojo · 1P Solo" : (rs.Players.Count > 1 ? "🎮 Co-op (no AI bots)" : "🎮 1P Solo Run");
            string tutorLine = tutorOn
                ? $"🎓 Live Tutor ON · {Config.FormatTutorPlayModeLabel(_cfg.TutorPlayMode)}" +
                  (_cfg.TutorPlayMode == TutorPlayMode.Golf ? $" · {TutorGolfGrader.FormatAccuracyPillText(Entry.TutorController?.GolfStats)}" : "")
                : (TutorWhatIfController.WasTutorActiveInCurrentRun
                    ? "🎓 Live Tutor paused — open the Tutor tab to turn it back ON"
                    : "🎓 Live Tutor OFF — open the Tutor tab to turn it ON");
            string text = $"{runKind} · Act {Math.Max(1, rs.CurrentActIndex + 1)} · Floor {Math.Max(1, rs.TotalFloor)}\n{tutorLine}";
            if (_soloSummaryLabel.Text != text) _soloSummaryLabel.Text = text;
            return;
        }

        ulong now = Time.GetTicksMsec();
        float s = CurrentUiScale();
        Vector2 vp = ViewportSize();
        float deckW = DeckWidth(vp, s);
        float innerW = MathF.Max(160f, deckW - 2f * _deckStyle.ContentMarginLeft - 2f * _deckBodyMargin.GetThemeConstant("margin_left"));
        PersonalityBadgeMode badgeMode = SquadLiveMath.BadgeMode(s, innerW);

        AiPartyRun? party = AiPartyRun.Current;
        bool isClient = party == null || BubbleSyncProtocol.IsClientDisplayMode;
        bool isOver = rs.IsGameOver;
        bool canEdit = !isClient && !isOver;
        bool isHybrid = party?.IsHybridMultiplayer ?? false;
        int humanCount = party != null ? party.HumanSeats.Count : Math.Max(0, rs.Players.Count - CountBotPeers(rs));
        int botCount = party != null ? party.AiSeats.Count : CountBotPeers(rs);

        // R1 Scope Header + dot
        string scopeText = SquadLiveMath.FormatScopeHeader(humanCount, botCount, isHybrid, isClient, isOver);
        if (_scopeHeaderLabel.Text != scopeText) _scopeHeaderLabel.Text = scopeText;
        if (isOver)
        {
            _scopeDotStyle.BgColor = Sts2Theme.MutedParchment;
            _scopeDotStyle.BorderColor = Sts2Theme.MutedParchment;
        }
        else if (isClient)
        {
            _scopeDotStyle.BgColor = new Color(0f, 0f, 0f, 0f);
            _scopeDotStyle.BorderColor = Sts2Theme.ArcaneTeal;
            _scopeDotStyle.SetBorderWidthAll(2);
        }
        else
        {
            _scopeDotStyle.BgColor = Sts2Theme.EmeraldOk;
            _scopeDotStyle.BorderColor = Sts2Theme.EmeraldOk;
            _scopeDotStyle.SetBorderWidthAll(0);
        }

        RefreshInsanityBadge();
        _pillInsanityBadgeBtn.Disabled = !canEdit;
        RefreshCrestHeaderSigils();

        // R2/R3 Bot Skill tier + dynamic consequence line
        SquadSkillTier tier = SquadSkillMath.Resolve(_cfg.BotTemperature, _cfg.PersonalityChaos);
        int effectiveChaos = _cfg.EffectivePersonalityChaos;
        bool isHeuristic = _coord.Brain is not Brain.TcpBrain;
        string skillSig = $"{(int)tier}|{effectiveChaos}|{_cfg.BotTemperature:0.00}|{canEdit}|{isHeuristic}";
        if (skillSig != _lastSkillStyleSig)
        {
            _lastSkillStyleSig = skillSig;
            StyleSkillControls(tier, effectiveChaos, canEdit, isHeuristic, s);
        }
        _skillGmBtn.Disabled = !canEdit;
        _skillBalBtn.Disabled = !canEdit;
        _skillWildBtn.Disabled = !canEdit;

        // Low-HP Rescue Nudge (once per combat when !PureGm and any bot <= 15% HP)
        MegaCrit.Sts2.Core.Combat.CombatManager? cm = MegaCrit.Sts2.Core.Combat.CombatManager.Instance;
        bool inCombat = cm != null && cm.IsInProgress && !isOver;
        object? combatTok = inCombat ? cm!.DebugOnlyGetState() : null;
        if (!ReferenceEquals(combatTok, _nudgeCombatToken))
        {
            _nudgeCombatToken = combatTok;
            _nudgeDismissedThisCombat = false;
        }
        bool showNudge = false;
        string nudgeText = "";
        if (canEdit && party != null && inCombat && !_nudgeDismissedThisCombat && tier != SquadSkillTier.PureGm && effectiveChaos > Brain.BotSoul.ChaosOff)
        {
            foreach (int seat in party.AiSeats)
            {
                AiVirtualClient? c = party.Client(seat);
                if (c == null) continue;
                int hp = c.Player.Creature.CurrentHp;
                int maxHp = c.Player.Creature.MaxHp;
                if (SquadSkillMath.ShouldShowLowHpNudge(hp, maxHp, tier, inCombat, _nudgeDismissedThisCombat, isReadOnly: false, effectiveChaos: effectiveChaos))
                {
                    showNudge = true;
                    string bn = SquadLiveMath.TruncateName(party.GetSeatDisplayName(seat), 10);
                    nudgeText = $"⚠ S{seat} {bn} at {hp}/{maxHp} HP — switch to 👑 Pure GM?";
                    break;
                }
            }
        }
        _lowHpNudge.Visible = showNudge;
        if (showNudge && _lowHpNudgeLabel.Text != nudgeText) _lowHpNudgeLabel.Text = nudgeText;

        // R5 Confirm toast expiry (independent of ShowActivityToasts)
        if (_confirmUntilMs > 0UL && now >= _confirmUntilMs)
        {
            _confirmUntilMs = 0UL;
            _confirmText = "";
        }
        bool hasConfirm = !string.IsNullOrEmpty(_confirmText);
        _confirmLabel.Visible = hasConfirm;
        if (hasConfirm && _confirmLabel.Text != _confirmText) _confirmLabel.Text = _confirmText;

        if (_pulseUntilMs > 0UL && now >= _pulseUntilMs)
        {
            _pulseUntilMs = 0UL;
            _pulseSeat = -1;
        }

        if (party == null)
        {
            // Client Display Mode: mirror bot peers from host (read-only badges, working orders)
            _pickerOpenSeat = -1;
            _holdBannerLabel.Visible = _remoteHold;
            if (_remoteHold) _holdBannerLabel.Text = "⏸ Holding for squad...";
            _localAfkRow.Root.Visible = false;
            _brbInfoLabel.Visible = false;
            string[] clientParty = SeatColors.PartyOf(rs.Players);
            int rowIdx = 0;
            for (int seat = 0; seat < rs.Players.Count && rowIdx < _squadRows.Length; seat++)
            {
                Player p = rs.Players[seat];
                if (!HybridHostBridge.IsBotPeer(p.NetId)) continue;
                string chEntry = p.Character?.Id.Entry ?? "IRONCLAD";
                string botName = HybridHostBridge.TryGetBotDisplayName(p.NetId, out string bn) ? bn : Config.FormatCharTitle(chEntry);
                UpdateBotSeatCard(
                    _squadRows[rowIdx],
                    seat: seat,
                    charEntry: chEntry,
                    seatColor: SeatColors.Ui(clientParty, seat),
                    botName: botName,
                    hp: p.Creature.CurrentHp,
                    maxHp: p.Creature.MaxHp,
                    alive: p.Creature.IsAlive,
                    actionText: "",
                    personality: BotPersonality.Balanced,
                    quirk: "",
                    archetype: Brain.ArchetypeTilt.Auto,
                    effectiveChaos: effectiveChaos,
                    canEdit: false,
                    badgeMode: badgeMode,
                    isClient: true,
                    pulse: false,
                    s: s);
                rowIdx++;
            }
            for (int r = rowIdx; r < _squadRows.Length; r++) _squadRows[r].Root.Visible = false;
            RefreshDirectiveButtons();
            _footerSaveSquadBtn.Disabled = true;
            StyleFooterLink(_footerSaveSquadBtn, dirty: false, disabled: true, s);
            return;
        }

        bool hasBanner = !string.IsNullOrEmpty(_coord.StatusBanner);
        _holdBannerLabel.Visible = hasBanner;
        if (hasBanner) _holdBannerLabel.Text = _coord.StatusBanner;

        string[] runParty = SeatColors.PartyOf(party.Run.Players);
        bool afk = party.IsLocalSeatAfkAutopilot;
        if (afk && party.LocalSeat >= 0 && party.LocalSeat < party.Run.Players.Count)
        {
            Player lp = party.Run.Players[party.LocalSeat];
            string lchEntry = lp.Character?.Id.Entry ?? "IRONCLAD";
            string lch = Config.FormatCharTitle(lchEntry);
            UpdateSquadRow(_localAfkRow, lchEntry, SeatColors.Ui(runParty, party.LocalSeat), $"🤖 YOU (AFK · {lch} {lp.Creature.CurrentHp}/{lp.Creature.MaxHp})", party.LocalSeatLastActionText ?? "");
        }
        else
        {
            _localAfkRow.Root.Visible = false;
        }

        if (!canEdit || (_pickerOpenSeat >= 0 && !party.IsAiSeat(_pickerOpenSeat)))
        {
            _pickerOpenSeat = -1;
        }

        int idx = 0;
        foreach (int seat in party.AiSeats)
        {
            if (idx >= _squadRows.Length) break;
            AiVirtualClient? c = party.Client(seat);
            if (c == null) continue;
            string chEntry = c.Player.Character?.Id.Entry ?? "IRONCLAD";
            string pers = party.GetSeatPersonality(seat);
            UpdateBotSeatCard(
                _squadRows[idx],
                seat: seat,
                charEntry: chEntry,
                seatColor: SeatColors.Ui(runParty, seat),
                botName: party.GetSeatDisplayName(seat),
                hp: c.Player.Creature.CurrentHp,
                maxHp: c.Player.Creature.MaxHp,
                alive: c.Player.Creature.IsAlive,
                actionText: c.LastActionText ?? "",
                personality: pers,
                quirk: party.GetSeatQuirk(seat),
                archetype: party.GetSeatArchetype(seat),
                effectiveChaos: effectiveChaos,
                canEdit: canEdit,
                badgeMode: badgeMode,
                isClient: false,
                pulse: seat == _pulseSeat,
                s: s);
            idx++;
        }
        for (int r = idx; r < _squadRows.Length; r++)
        {
            _squadRows[r].Root.Visible = false;
            _squadRows[r].Seat = -1;
        }

        RefreshDirectiveButtons();

        bool dirty = LiveSquadControl.HasDirtyLineupOverrides(_cfg, party);
        _footerSaveSquadBtn.Disabled = !canEdit || !dirty;
        if (dirty != _lastDirtyOverrides || _footerSaveSquadBtn.Disabled != !canEdit)
        {
            _lastDirtyOverrides = dirty;
        }
        StyleFooterLink(_footerSaveSquadBtn, dirty: dirty && canEdit, disabled: !canEdit || !dirty, s);

        bool canAfk = !isClient && !isOver;
        _brbInfoLabel.Visible = canAfk;
        if (canAfk)
        {
            string info = afk
                ? "🤖 BRB: the A10 AI is driving your seat — click ✋ Back in the bar to reclaim it."
                : "🤖 BRB (in the bar, any tab) hands your seat to the A10 AI until you click back in.";
            if (_brbInfoLabel.Text != info) _brbInfoLabel.Text = info;
        }
    }

    private void UpdateBotSeatCard(
        SquadStatusRow row,
        int seat,
        string charEntry,
        Color seatColor,
        string botName,
        int hp,
        int maxHp,
        bool alive,
        string actionText,
        string personality,
        string quirk,
        string archetype,
        int effectiveChaos,
        bool canEdit,
        PersonalityBadgeMode badgeMode,
        bool isClient,
        bool pulse,
        float s)
    {
        row.Root.Visible = true;
        row.Seat = seat;
        row.Root.Modulate = alive ? Colors.White : new Color(1f, 1f, 1f, 0.58f);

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

        string shortName = SquadLiveMath.TruncateName(botName, 10);
        string identText = $"S{seat} · {shortName}";
        if (row.NameHpLabel.Text != identText) row.NameHpLabel.Text = identText;

        string hpText = SquadLiveMath.FormatHpText(hp, maxHp, alive);
        HpToneKind hpTone = SquadLiveMath.GetHpTone(hp, maxHp, alive);
        Color hpCol = hpTone switch
        {
            HpToneKind.Critical => new Color(1.000f, 0.502f, 0.451f, 1f), // #FF8073
            HpToneKind.Low => new Color(0.961f, 0.651f, 0.290f, 1f),      // #F5A64A
            HpToneKind.Dead => Sts2Theme.MutedParchment,
            _ => Sts2Theme.ParchmentText,
        };
        if (row.HpLabel != null)
        {
            if (row.HpLabel.Text != hpText) row.HpLabel.Text = hpText;
            row.HpLabel.AddThemeColorOverride("font_color", hpCol);
        }

        string actSuffix = SquadLiveMath.FormatActionSuffix(actionText, maxChars: 34);
        row.ActionLabel.Visible = !string.IsNullOrEmpty(actSuffix);
        if (row.ActionLabel.Text != actSuffix) row.ActionLabel.Text = actSuffix;

        string normPers = BotPersonalityDisplay.Normalize(personality);
        string tip = isClient
            ? $"S{seat} · {botName} · {Config.FormatCharTitle(charEntry)} (Host-controlled)"
            : $"S{seat} · {botName} · {Config.FormatCharTitle(charEntry)} · {BotPersonalityDisplay.FormatDisplayName(normPers)}" +
              (string.IsNullOrWhiteSpace(quirk) ? "" : $" · Quirk: \"{quirk}\"") +
              $" · Build: {archetype}";
        row.Root.TooltipText = tip;

        bool expanded = canEdit && _pickerOpenSeat == seat;
        if (row.PersonalityBtn != null)
        {
            string caret = expanded ? "▴" : "▾";
            string badgeTxt = isClient
                ? "🤖 Host"
                : (badgeMode == PersonalityBadgeMode.IconOnly
                    ? $"{BotPersonalityDisplay.FormatIconOnly(normPers)} {caret}"
                    : $"{BotPersonalityDisplay.FormatShortBadge(normPers)} {caret}");
            if (row.PersonalityBtn.Text != badgeTxt) row.PersonalityBtn.Text = badgeTxt;
            row.PersonalityBtn.Disabled = !canEdit;
            row.PersonalityBtn.TooltipText = canEdit
                ? "Click to pick role · Right-click to quick-cycle (this run)"
                : (isClient ? "Only the host can change bot roles." : "Run is over.");

            if (!string.Equals(row.LastPersonality, normPers, StringComparison.Ordinal)
                || row.LastBadgePulse != pulse
                || row.LastBadgeMode != badgeMode)
            {
                row.LastPersonality = normPers;
                row.LastBadgePulse = pulse;
                row.LastBadgeMode = badgeMode;
                StylePersonalityBadge(row.PersonalityBtn, normPers, pulse, !canEdit, s);
            }
        }

        if (row.PickerWrap != null)
        {
            row.PickerWrap.Visible = expanded;
            if (expanded && row.PickerChips != null)
            {
                string[] order = BotPersonalityDisplay.UiCycleOrder;
                for (int c = 0; c < row.PickerChips.Length && c < order.Length; c++)
                {
                    string pid = order[c];
                    bool isSel = string.Equals(pid, normPers, StringComparison.Ordinal);
                    string label = BotPersonalityDisplay.FormatDisplayName(pid) + (isSel ? " ✓" : "");
                    Button chip = row.PickerChips[c];
                    if (chip.Text != label) chip.Text = label;
                    StylePersonalityChip(chip, pid, isSel, s);
                }
                if (row.EffectLabel != null)
                {
                    string effText = SquadLiveMath.FormatPersonalityEffect(normPers, effectiveChaos);
                    if (row.EffectLabel.Text != effText) row.EffectLabel.Text = effText;
                }
            }
        }
    }

    private void ShowSquadConfirm(string msg)
    {
        _confirmText = msg;
        _confirmUntilMs = Time.GetTicksMsec() + 4000UL;
        if (GodotObject.IsInstanceValid(_confirmLabel))
        {
            _confirmLabel.Text = msg;
            _confirmLabel.Visible = true;
        }
    }

    private void OnSkillSegmentPressed(SquadSkillTier tier)
    {
        if (!LiveSquadControl.CanEdit) return;
        LiveSquadControl.SetSkillTier(_cfg, _configPath, tier);
        if (tier == SquadSkillTier.PureGm) _nudgeDismissedThisCombat = true;
        ShowSquadConfirm(tier switch
        {
            SquadSkillTier.PureGm => "✓ Squad → 👑 GM (T=0.00, ε=0% · Argmax)",
            SquadSkillTier.Balanced => "✓ Squad → ⚖ Balanced (T=0.35, ε=1.5%)",
            _ => "✓ Squad → 🔥 Wild (T=0.70, ε=5%)",
        });
        RefreshSquadPage();
        PositionDeck();
    }

    private void OnLowHpNudgeYes() => OnSkillSegmentPressed(SquadSkillTier.PureGm);

    private void OnLowHpNudgeDismiss()
    {
        _nudgeDismissedThisCombat = true;
        RefreshSquadPage();
        PositionDeck();
    }

    private void OnPersonalityBadgePressed(int slotIdx)
    {
        if (!LiveSquadControl.CanEdit || slotIdx < 0 || slotIdx >= _squadRows.Length) return;
        int seat = _squadRows[slotIdx].Seat;
        if (seat < 0) return;
        _pickerOpenSeat = _pickerOpenSeat == seat ? -1 : seat;
        RefreshSquadPage();
        PositionDeck();
    }

    private void OnPersonalityBadgeGuiInput(int slotIdx, InputEvent ev)
    {
        if (ev is not InputEventMouseButton mb || !mb.Pressed || mb.ButtonIndex != MouseButton.Right) return;
        if (!LiveSquadControl.CanEdit || slotIdx < 0 || slotIdx >= _squadRows.Length) return;
        int seat = _squadRows[slotIdx].Seat;
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || seat < 0 || !party.IsAiSeat(seat)) return;
        string next = BotPersonalityDisplay.NextForUi(party.GetSeatPersonality(seat));
        ApplySeatPersonalityLive(seat, next);
    }

    private void OnPersonalityChipPressed(int slotIdx, string personalityId)
    {
        if (!LiveSquadControl.CanEdit || slotIdx < 0 || slotIdx >= _squadRows.Length) return;
        int seat = _squadRows[slotIdx].Seat;
        if (seat < 0) return;
        ApplySeatPersonalityLive(seat, personalityId);
    }

    private void ApplySeatPersonalityLive(int seat, string personalityId)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || !LiveSquadControl.SetSeatPersonality(seat, personalityId)) return;
        _pickerOpenSeat = -1;
        _pulseSeat = seat;
        _pulseUntilMs = Time.GetTicksMsec() + 350UL;
        ShowSquadConfirm(SquadLiveMath.FormatConfirm(seat, party.GetSeatDisplayName(seat), personalityId));
        RefreshSquadPage();
        PositionDeck();
    }

    private void OnSaveSquadDefaultPressed()
    {
        if (!LiveSquadControl.CanEdit) return;
        string summary = LiveSquadControl.PromoteSquadToDefault(_cfg, _configPath);
        if (!string.IsNullOrEmpty(summary))
        {
            ShowSquadConfirm($"✓ Saved defaults ({summary})");
        }
        RefreshSquadPage();
    }

    private void OnOpenGlobalDefaultsPressed()
    {
        Entry.OptionsOverlay?.OpenToTab(0);
    }

    private void StyleSkillControls(SquadSkillTier tier, int effectiveChaos, bool canEdit, bool isHeuristic, float s)
    {
        StyleSegmentButton(_skillGmBtn, tier == SquadSkillTier.PureGm, s);
        StyleSegmentButton(_skillBalBtn, tier == SquadSkillTier.Balanced, s);
        StyleSegmentButton(_skillWildBtn, tier == SquadSkillTier.Wild, s);
        _skillTrack.AddThemeStyleboxOverride("panel", Sts2Theme.MakeSegmentTrackBox(s));
        _skillSegments.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(2, s, minPx: 2));

        string line = SquadSkillMath.FormatConsequenceLine(tier, effectiveChaos, _cfg.BotTemperature, isHeuristic);
        if (_skillConsequenceLabel.Text != line) _skillConsequenceLabel.Text = line;
        Color consCol = isHeuristic
            ? Sts2Theme.MutedParchment
            : tier switch
            {
                SquadSkillTier.PureGm => new Color(0.843f, 0.949f, 0.875f, 1f), // #D7F2DF
                SquadSkillTier.Wild => new Color(1.000f, 0.831f, 0.702f, 1f),   // #FFD4B3
                SquadSkillTier.Custom => Sts2Theme.GoldText,
                _ => Sts2Theme.ParchmentText,
            };
        Sts2Theme.StyleLabel(_skillConsequenceLabel, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), consCol, bold: false, outlineSize: 1);
    }

    private static void StylePersonalityBadge(Button btn, string personality, bool pulse, bool disabled, float s)
    {
        int padH = Sts2Theme.ScaledInt(8, s, minPx: 7);
        int padV = Sts2Theme.ScaledInt(2, s, minPx: 2);
        int fontSize = Sts2Theme.ScaledFont(13, s);
        Color bg = pulse
            ? new Color(0.243f, 0.212f, 0.118f, 0.98f)
            : new Color(0.118f, 0.169f, 0.188f, 0.97f);
        Sts2Theme.OctagonTone tone = pulse ? Sts2Theme.OctagonTone.Gold : Sts2Theme.OctagonTone.Slate;
        StyleBox normal = Sts2Theme.MakeOctagonButtonBox("normal", tone, padH, padV, s, compact: true);
        btn.SetMeta("bot_contrast_bg", bg);
        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", Sts2Theme.MakeOctagonButtonBox("hover", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("pressed", Sts2Theme.MakeOctagonButtonBox("pressed", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("focus", Sts2Theme.MakeOctagonButtonBox("focus", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("disabled", Sts2Theme.MakeOctagonButtonBox("disabled", Sts2Theme.OctagonTone.Slate, padH, padV, s, compact: true));
        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", fontSize);
        (float r, float g, float b) = BotPersonalityDisplay.AccentRgb(personality);
        Color text = disabled
            ? Sts2Theme.MutedParchment
            : (pulse ? Sts2Theme.GoldText : new Color(r, g, b, 1f));
        btn.AddThemeColorOverride("font_color", text);
        btn.AddThemeColorOverride("font_hover_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_focus_color", text);
        btn.AddThemeColorOverride("font_disabled_color", Sts2Theme.MutedParchment);
        btn.AddThemeConstantOverride("outline_size", 2);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);
        btn.CustomMinimumSize = new Vector2(0f, Sts2Theme.ScaledPx(24f, s));
    }

    private static void StylePersonalityChip(Button btn, string personality, bool selected, float s)
    {
        int padH = Sts2Theme.ScaledInt(9, s, minPx: 7);
        int padV = Sts2Theme.ScaledInt(4, s, minPx: 3);
        int fontSize = Sts2Theme.ScaledFont(13, s);
        Sts2Theme.OctagonTone tone = selected ? Sts2Theme.OctagonTone.Gold : Sts2Theme.OctagonTone.Slate;
        Color bg = selected
            ? new Color(UiContrastMath.PillActiveBgR, UiContrastMath.PillActiveBgG, UiContrastMath.PillActiveBgB, 0.98f)
            : new Color(0.118f, 0.169f, 0.188f, 0.97f);
        StyleBox normal = Sts2Theme.MakeOctagonButtonBox("normal", tone, padH, padV, s, compact: true);
        btn.SetMeta("bot_contrast_bg", bg);
        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", Sts2Theme.MakeOctagonButtonBox("hover", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("pressed", Sts2Theme.MakeOctagonButtonBox("pressed", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("focus", Sts2Theme.MakeOctagonButtonBox("focus", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("disabled", Sts2Theme.MakeOctagonButtonBox("disabled", tone, padH, padV, s, compact: true));
        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", fontSize);
        (float r, float g, float b) = BotPersonalityDisplay.AccentRgb(personality);
        Color text = selected
            ? new Color(UiContrastMath.PillActiveTextR, UiContrastMath.PillActiveTextG, UiContrastMath.PillActiveTextB, 1f)
            : new Color(r, g, b, 1f);
        btn.AddThemeColorOverride("font_color", text);
        btn.AddThemeColorOverride("font_hover_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_focus_color", text);
        btn.AddThemeConstantOverride("outline_size", 2);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);
        btn.CustomMinimumSize = new Vector2(0f, Sts2Theme.ScaledPx(26f, s));
    }

    private static void StyleFooterLink(Button btn, bool dirty, bool disabled, float s)
    {
        if (!GodotObject.IsInstanceValid(btn)) return;
        TutorAccTone tone = dirty ? TutorAccTone.Gold : TutorAccTone.Muted;
        StyleAccLabelButton(btn, tone, s);
        btn.AddThemeFontSizeOverride("font_size", Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true));
        Sts2Theme.MarkSubtleHint(btn);
        btn.Modulate = disabled ? new Color(1f, 1f, 1f, 0.55f) : Colors.White;
    }

    private static int CountBotPeers(RunState rs)
    {
        int n = 0;
        for (int s = 0; s < rs.Players.Count; s++)
        {
            if (HybridHostBridge.IsBotPeer(rs.Players[s].NetId)) n++;
        }
        return n;
    }

    private void RefreshFilmPage(bool force)
    {
        FilmRoomTracker fr = FilmRoomTracker.Instance;
        int n = fr.ManualClipCount;
        if (!force && n == _lastFilmClipCount) return;
        _lastFilmClipCount = n;
        _filmCountLabel.Text = n <= 0
            ? "No clips yet this run — press 📸 or F9 to clip a moment."
            : $"🎬 {n} clip{(n == 1 ? "" : "s")} captured this run:";
        IReadOnlyList<string> lines = fr.RecentClipLines;
        for (int i = 0; i < _filmClipLabels.Length; i++)
        {
            bool has = i < lines.Count;
            _filmClipLabels[i].Visible = has;
            if (has) _filmClipLabels[i].Text = (i == 0 ? "◉ " : "• ") + lines[i];
        }
    }

    private void RefreshEyesPage()
    {
        bool on = _cfg.ShinigamiMode;
        string eyesSuffix = HotkeyPolicy.FormatOptionalHotkeySuffix(_cfg.ShinigamiToggleHotkey, brackets: true);
        string txt = on ? $"👁 Neural HUD & Scan Reticles: ON{eyesSuffix}" : $"👁 Neural HUD & Scan Reticles: OFF{eyesSuffix}";
        if (_eyesToggleBtn.Text != txt || on != _lastEyesStyled)
        {
            _lastEyesStyled = on;
            _eyesToggleBtn.Text = txt;
            float s = CurrentUiScale();
            StyleBodyButton(_eyesToggleBtn, on, s);
        }
        _eyesOffLabel.Visible = !on;
        _eyesHost.Visible = on;
    }

    private bool _lastEyesStyled;

    private void OnFilmCapturePressed()
    {
        FilmRoomMoment? m = FilmRoomTracker.Instance.TriggerManualClip();
        if (m == null)
        {
            FilmRoomTracker.Instance.ShowSubtleToast("🎬 Clips can only be captured during a run", durationMs: 1_600UL);
        }
        RefreshFilmPage(force: true);
        _lastTabSignature = "";
        RefreshTitlebarIndicators();
    }

    private void OnEyesTogglePressed()
    {
        if (Entry.Shinigami != null)
        {
            Entry.Shinigami.Toggle("ControlDeck");
        }
        else
        {
            _cfg.ShinigamiMode = !_cfg.ShinigamiMode;
            BotTheSpire.Telemetry.ShinigamiTelemetryHub.CaptureEnabled = _cfg.ShinigamiMode;
            _cfg.Save(_configPath);
            NotifyShinigamiModeChanged();
        }
        Entry.OptionsOverlay?.RefreshIfVisible();
        RefreshEyesPage();
        _deck.ResetSize();
        PositionDeck();
    }

    // =====================================================================
    //  Placement
    // =====================================================================

    private Vector2 ViewportSize() => _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);

    private float DeckWidth(Vector2 vp, float s)
    {
        float w = Sts2Theme.ScaledPx(SquadPanelDeckMath.DeckWidthPx, s);
        float titleMin = GodotObject.IsInstanceValid(_titleBar) ? _titleBar.GetCombinedMinimumSize().X + _deckStyle.ContentMarginLeft + _deckStyle.ContentMarginRight : 0f;
        w = MathF.Max(w, titleMin);
        return MathF.Min(w, MathF.Max(200f, vp.X - 2f * SquadPanelDeckMath.EdgeMarginPx));
    }

    private float RibbonHeight()
    {
        float bar = GodotObject.IsInstanceValid(_titleBar) ? _titleBar.GetCombinedMinimumSize().Y : 26f;
        return bar + _deckStyle.ContentMarginTop + _deckStyle.ContentMarginBottom;
    }

    /// <summary>Top-right home anchor: right-aligned below NTopBar, potions and the Version / Seed / MODDED lines.</summary>
    private Vector2 ComputeDeckHome(Vector2 vp, float w)
    {
        float scale = Sts2Theme.GetUiScale(vp);
        Sts2Theme.TryGetTopBarMetrics(vp, out float topBarBottom, out Rect2? potionRect);
        Node? metaRoot = (Node?)NRun.Instance ?? NGame.Instance;
        Sts2Theme.TryGetTopRightMetaBottomY(metaRoot, vp, out float metaBottomY, out _);
        float padBelowMeta = 8f * scale;
        float y = Math.Max(78f, Math.Max(topBarBottom + padBelowMeta, metaBottomY + padBelowMeta));

        float leftClearX = Math.Max(vp.X <= 1366f ? 215f : 260f, Sts2Theme.GetLeftPortraitsRightX(vp) + 16f);
        if (potionRect.HasValue) leftClearX = Math.Max(leftClearX, potionRect.Value.End.X + 20f);
        float rightMargin = vp.X <= 1366f ? 14f : 18f;
        float maxX = Math.Max(16f, vp.X - w - rightMargin);
        float minX = Math.Min(leftClearX, maxX);
        return new Vector2(Math.Clamp(maxX, minX, maxX), y);
    }

    private void PositionDeck()
    {
        if (!GodotObject.IsInstanceValid(_deck)) return;
        if (_dragging) return;
        Vector2 vp = ViewportSize();
        float s = CurrentUiScale();
        float w = DeckWidth(vp, s);
        _deck.CustomMinimumSize = new Vector2(w, 0f);
        if (GodotObject.IsInstanceValid(_deckScroll) && _deckBodyMargin.Visible)
        {
            float padV = _deckStyle.ContentMarginTop + _deckStyle.ContentMarginBottom;
            float mV = _deckBodyMargin.GetThemeConstant("margin_top") + _deckBodyMargin.GetThemeConstant("margin_bottom");
            float wantH = MathF.Max(60f, _deckBodyVbox.GetCombinedMinimumSize().Y);
            float maxBodyH = MathF.Max(120f, vp.Y - RibbonHeight() - padV - mV - 24f);
            _deckScroll.CustomMinimumSize = new Vector2(0f, MathF.Min(wantH, maxBodyH));
        }
        _deck.ResetSize();
        Vector2 sz = _deck.Size;
        if (sz.X < 80f) sz = new Vector2(w, Sts2Theme.ScaledPx(SquadPanelDeckMath.TitlebarHeightPx, s));
        Vector2 home = ComputeDeckHome(vp, sz.X);
        DeckPoint p = SquadPanelDeckMath.ResolvePosition(
            _cfg.SquadPanelPosX, _cfg.SquadPanelPosY,
            home.X, home.Y,
            sz.X, RibbonHeight(), sz.Y,
            vp.X, vp.Y,
            topBarBottomY: CurrentTopBarBottomY(vp));
        _deck.Position = new Vector2(MathF.Round(p.X), MathF.Round(p.Y));
        PositionToasts();
    }

    private void PositionToasts()
    {
        Vector2 vp = ViewportSize();
        float toastW = vp.X <= 1366f ? 250f : 288f;
        float rightMargin = vp.X <= 1366f ? 14f : 18f;
        _toastStack.CustomMinimumSize = new Vector2(toastW, 0);
        float toastX = Math.Max(16f, vp.X - toastW - rightMargin);
        float toastY = Sts2Theme.GetSafeTopY(vp, pad: 8f);
        if (GodotObject.IsInstanceValid(_deck) && _deck.Visible)
        {
            // Only stack under the deck when it actually sits over the right-hand toast column.
            bool overlapsColumn = _deck.Position.X + _deck.Size.X > toastX && _deck.Position.X < toastX + toastW;
            if (overlapsColumn) toastY = Math.Max(toastY, _deck.Position.Y + Math.Max(30f, _deck.Size.Y) + 8f);
        }
        _toastStack.Position = new Vector2(toastX, Math.Min(toastY, Math.Max(16f, vp.Y - 140f)));
    }

    private void PositionAfkBanner()
    {
        Vector2 vp = ViewportSize();
        Vector2 sz = _afkBanner.Size;
        if (sz.X < 80f) sz = new Vector2(460f, 38f);
        float safeY = Math.Max(78f, Sts2Theme.GetSafeTopY(vp, pad: 8f));
        float x = Math.Max(16f, (vp.X - sz.X) * 0.5f);
        if (GodotObject.IsInstanceValid(_deck) && _deck.Visible)
        {
            Rect2 deck = new Rect2(_deck.Position, _deck.Size);
            Rect2 banner = new Rect2(new Vector2(x, safeY), sz);
            if (deck.Intersects(banner))
            {
                float leftOf = deck.Position.X - 14f - sz.X;
                float rightOf = deck.End.X + 14f;
                if (leftOf >= 16f) x = leftOf;
                else if (rightOf + sz.X <= vp.X - 16f) x = rightOf;
                else safeY = deck.End.Y + 8f;
            }
        }
        _afkBanner.Position = new Vector2(x, safeY);
    }

    internal Rect2? GetSquadCrestRect()
    {
        if (GodotObject.IsInstanceValid(_deck) && _deck.Visible) return Sts2Theme.GetScreenRect(_deck);
        return null;
    }

#if !WORKSHOP_BUILD
    internal Control? GetSquadCrestControlForAudit() =>
        GodotObject.IsInstanceValid(_deck) && _deck.Visible ? _deck : null;
#endif

    // =====================================================================
    //  Run-start / visibility
    // =====================================================================

    /// <summary>
    /// Applies <see cref="Config.SquadPanelOpenOnStart"/> exactly once when a new run's deck first appears
    /// (expanded on <c>Squad</c> in Co-op / <c>Tutor</c> in 1P Solo, or collapsed to the ribbon); a <c>null</c>
    /// token (not in a run) re-arms it. Never touches mid-run manual toggles.
    /// </summary>
    private void ApplyRunStartCrestState(object? runToken)
    {
        bool tutorActive = TutorWhatIfController.IsTutorEffectivelyEnabled;
        bool tutorWasActive = TutorWhatIfController.WasTutorActiveInCurrentRun;
        bool openOnStart = SquadPanelDeckMath.ShouldAutoExpandOnRunStart(
            _cfg.SquadPanelOpenOnStart,
            _deckMode,
            tutorActive,
            tutorWasActive,
            _cfg.ShinigamiMode);
        bool? wantExpanded = _crestAutoOpen.Observe(runToken, _deck.Visible, openOnStart);
        if (wantExpanded is bool expanded)
        {
            _tabs.ApplyRunStart(expanded, isSolo: _deckMode == DeckMode.Solo);
            // Vanilla 1P run where the deck only appeared because 👁 Eyes is ON: open straight on 👁.
            bool soloEyesOnly = _deckMode == DeckMode.Solo
                && _cfg.ShinigamiMode
                && !tutorActive
                && !tutorWasActive;
            if (soloEyesOnly) _tabs.Select(DeckTab.Eyes);
            ApplyDeckTabUi();
        }
    }

    private void RefreshHudChrome(ulong now)
    {
        Vector2 vp = ViewportSize();
        if (vp != _lastViewportSize)
        {
            _lastViewportSize = vp;
            if (_deck.Visible) PositionDeck();
            PositionToasts();
            if (_afkBanner.Visible) PositionAfkBanner();
        }

        if (_cfg.ShinigamiMode != _lastEyesOn)
        {
            _lastEyesOn = _cfg.ShinigamiMode;
            if (_tabs.OnEyesModeChanged(_lastEyesOn)) ApplyDeckTabUi(reposition: false);
        }

        AiPartyRun? party = AiPartyRun.Current;
        RunManager? rm = RunManager.Instance;
        bool inRun = rm != null && rm.IsInProgress;
        RunState? rs = inRun ? rm!.State : null;
        var mainMenu = NGame.Instance?.MainMenu;
        bool onMainMenu = !inRun && mainMenu != null && GodotObject.IsInstanceValid(mainMenu);
        bool submenuOpen = onMainMenu && mainMenu!.SubmenuStack?.Peek() != null;

        int botCount = 0;
        if (party != null) botCount = party.AiSeats.Count;
        else if (BubbleSyncProtocol.IsClientDisplayMode && rs != null) botCount = CountBotPeers(rs);

        bool runLive = inRun && rs != null && !rs.IsGameOver;
        bool tutorActive = TutorWhatIfController.IsTutorEffectivelyEnabled;
        if (runLive && tutorActive) TutorWhatIfController.MarkTutorActiveInCurrentRun();
        DeckMode mode = SquadPanelDeckMath.ResolveMode(
            inRun: inRun && (botCount > 0 || runLive),
            squadBotCount: botCount,
            tutorEffectivelyEnabled: tutorActive,
            tutorWasActiveThisRun: TutorWhatIfController.WasTutorActiveInCurrentRun,
            shinigamiOn: _cfg.ShinigamiMode);
        bool modeChanged = mode != _deckMode;
        _deckMode = mode;
        bool wasVisible = _deck.Visible;
        _deck.Visible = mode != DeckMode.Hidden;
        if (!_deck.Visible && _pressActive) { _pressActive = false; _dragging = false; }

        if (!inRun)
        {
            RefreshAfkUi(null);
            ApplyRunStartCrestState(null); // back out of any run → re-arm auto-open for the next run
            if (onMainMenu && mainMenu != null)
            {
                bool nativeMenuMounted = NativeMainMenuButton.IsMountedFor(mainMenu) || NativeMainMenuButton.EnsureMounted(mainMenu);
                if (nativeMenuMounted) NativeMainMenuButton.VerifyTopOrder(mainMenu);
            }
            if (onMainMenu && !submenuOpen && now - _lastSaveCheckMs >= 2500)
            {
                _lastSaveCheckMs = now;
                NativeMainMenuButton.UpdateSavedRunLabel(AiPartyRun.TryPeekSavedRun());
            }
            return;
        }

        ApplyRunStartCrestState(party != null ? party.Run : rs);
        RefreshAfkUi(party);
        if (!_deck.Visible) return;

        if (!wasVisible && _deckIcon.Texture == null) RefreshDeckIcon(); // ModelDb art can land after attach
        if (modeChanged) _lastTabSignature = "";
        RefreshTitlebarIndicators();
        RefreshTutorUi();
        if (_tabs.Expanded) RefreshActivePage(now);
        if (!wasVisible || modeChanged || _tabs.Expanded) PositionDeck();
        if (_afkBanner.Visible) PositionAfkBanner();
    }

    // =====================================================================
    //  BRB / Tutor / Insanity handlers & styling
    // =====================================================================

    private void RefreshAfkUi(AiPartyRun? party)
    {
        bool canUseAfk = party != null && !BubbleSyncProtocol.IsClientDisplayMode && !party.Run.IsGameOver;
        bool active = canUseAfk && _coord.IsLocalSeatAfkAutopilot;
        _afkToggleBtn.Visible = canUseAfk && _deck.Visible;
        if (canUseAfk)
        {
            string text = active ? "✋ Back" : "🤖 BRB";
            if (_afkToggleBtn.Text != text) _afkToggleBtn.Text = text;
            _afkToggleBtn.TooltipText = active
                ? "AFK Autopilot is driving your seat! Click to immediately reclaim control."
                : "Hand your seat over to the 90.6% A10 AI brain until you click back in!";
            if (active != _lastAfkBtnActive)
            {
                _lastAfkBtnActive = active;
                StyleAfkToggleButton(active);
            }
        }

        _afkBanner.Visible = active;
        if (active)
        {
            _afkBanner.ResetSize();
            PositionAfkBanner();
        }
    }

    private void OnToggleAfkAutopilotPressed()
    {
        if (BubbleSyncProtocol.IsClientDisplayMode) return;
        _coord.ToggleLocalSeatAfkAutopilot();
        RefreshAfkUi(AiPartyRun.Current);
        if (_tabs.Expanded && _tabs.Active == DeckTab.Squad) RefreshSquadPage();
        PositionDeck();
        if (_afkBanner.Visible) PositionAfkBanner();
    }

    private void OnReclaimFromAfkPressed()
    {
        if (BubbleSyncProtocol.IsClientDisplayMode) return;
        _coord.SetLocalSeatAfkAutopilot(false);
        RefreshAfkUi(AiPartyRun.Current);
        PositionDeck();
    }

    private void StyleAfkToggleButton(bool active)
    {
        float s = CurrentUiScale();
        StyleTitlebarButton(_afkToggleBtn, active, s);
    }

    private void OnCycleInsanityBadgePressed()
    {
        if (!LiveSquadControl.CanEdit) return;
        int next = BotInsanityDisplay.NextLevel(_cfg.EffectiveBotInsanityLevel);
        LiveSquadControl.SetBanter(_cfg, _configPath, next);
        ShowSquadConfirm($"✓ Banter → {BotInsanityDisplay.FormatBadge(next)} (talk only)");
        RefreshInsanityBadge(force: true);
        if (_deck.Visible) PositionDeck();
    }

    private void OnToggleRunTutorModePressed()
    {
        bool next = !TutorWhatIfController.IsTutorEffectivelyEnabled;
        TutorWhatIfController.SetRunTutorOverride(next);
        string toast = TutorSurfaceRegistry.ShowTutorToggleToast(next);
        Log.Info($"[Tutor] Control Deck toggled Live Tutor -> {toast}");
        RefreshTutorUi();
        RefreshCrestHeaderSigils();
        RefreshHudChrome(Time.GetTicksMsec());
        if (_deck.Visible) PositionDeck();
    }

    private void OnToggleTutorMoveBadgesPressed()
    {
        _cfg.ShowTutorMoveBadges = !_cfg.ShowTutorMoveBadges;
        _cfg.Save(_configPath);
        Entry.TutorController?.OnShowMoveBadgesChanged();
        if (!_cfg.ShowTutorMoveBadges) Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        Entry.OptionsOverlay?.RefreshIfVisible();
        RefreshTutorUi();
        if (_deck.Visible) PositionDeck();
    }

    private void OnTutorModeSegmentPressed(TutorPlayMode mode)
    {
        if (_cfg.TutorPlayMode == mode) return; // clicking the lit segment is a no-op
        _cfg.TutorPlayMode = mode;
        _cfg.Save(_configPath);
        Entry.TutorController?.OnPlayModeChanged();
        Entry.OptionsOverlay?.RefreshIfVisible();
        Entry.BotHub?.RefreshIfVisible();
        RefreshTutorUi();
        if (_deck.Visible) PositionDeck();
    }

    private void OnToggleMulliganPressed()
    {
        _cfg.GolfMulliganOnBlunder = !_cfg.GolfMulliganOnBlunder;
        _cfg.Save(_configPath);
        Entry.TutorController?.OnPlayModeChanged();
        Entry.OptionsOverlay?.RefreshIfVisible();
        Entry.BotHub?.RefreshIfVisible();
        RefreshTutorUi();
        if (_deck.Visible) PositionDeck();
    }

    private void OnGolfAccPillPressed() => Entry.TutorController?.OpenLastGolfReview();

    public void RefreshTutorGolfStats()
    {
        if (!GodotObject.IsInstanceValid(_tutorAccBtn)) return;
        TutorGolfSessionStats? stats = Entry.TutorController?.GolfStats;
        int graded = stats?.TotalGraded ?? 0;
        float pct = stats?.AccuracyPct ?? 0f;
        bool isGolf = _cfg.TutorPlayMode == TutorPlayMode.Golf;
        string accText = SquadPanelDeckMath.FormatTutorAccLabel(graded, pct);
        // Live mode never grades moves: keep the label in place (stable layout) but muted.
        TutorAccTone tone = isGolf ? SquadPanelDeckMath.ResolveTutorAccTone(graded, pct) : TutorAccTone.Muted;
        _tutorAccBtn.TooltipText = stats != null && graded > 0
            ? $"{stats.FormatScorecardSummary()} — Click to review your last graded move"
            : (isGolf
                ? "⛳ Golf Run Accuracy — play blind and click here anytime to review your last graded move"
                : "Run Accuracy is graded in ⛳ Golf mode — switch to Golf to start grading your moves");
        string sig = $"{accText}|{(int)tone}";
        if (string.Equals(sig, _lastGolfAccText, StringComparison.Ordinal)) return;
        _lastGolfAccText = sig;
        _tutorAccBtn.Text = accText;
        StyleAccLabelButton(_tutorAccBtn, tone, CurrentUiScale());
        if (_deck.Visible && _tabs.Expanded) PositionDeck();
    }

    public void RefreshTutorUiExternal()
    {
        if (!GodotObject.IsInstanceValid(_deck)) return;
        RefreshTutorUi();
        if (_deck.Visible) PositionDeck();
    }

    private void RefreshTutorUi()
    {
        bool active = TutorWhatIfController.IsTutorEffectivelyEnabled;
        bool isGolf = _cfg.TutorPlayMode == TutorPlayMode.Golf;
        int surfacesMask = _cfg.TutorEnabledSurfacesMask;
        TutorTabLayout layout = SquadPanelDeckMath.ResolveTutorTabLayout(active, isGolf);

        if (active != _lastTutorBtnActive || _tutorToggleBtn.Text.Length == 0)
        {
            _lastTutorBtnActive = active;
            StyleTutorToggleButton(active);
        }
        string sig = $"{active}|{isGolf}|{_cfg.GolfMulliganOnBlunder}|{_cfg.ShowTutorMoveBadges}|{surfacesMask}|{_cfg.TutorToggleHotkey}|{_cfg.GolfToggleHotkey}|{_deckMode}";
        if (sig != _lastTutorStyleSig)
        {
            _lastTutorStyleSig = sig;
            StyleTutorControls(layout, CurrentUiScale());
        }
        if (layout.ShowAcc) RefreshTutorGolfStats();

        _tutorMulliganBtn.Visible = layout.ShowMulligan;
        _tutorModeTrack.Visible = layout.ShowModeSegment;
        _tutorAccBtn.Visible = layout.ShowAcc;
        _pillMoveBadgesBtn.Visible = layout.ShowBoxes;
        _pillHintBtn.Visible = layout.ShowHint;
        _tutorSurfacesBtn.Visible = active;
        _tutorSurfacesRow.Visible = active;
        _tutorRows[1].Visible = layout.ShowModeSegment || layout.ShowAcc;
        _tutorRows[2].Visible = layout.ShowBoxes || layout.ShowHint;
        _tutorStatusLabel.Visible = layout.ShowOffHelper;
        string hotkeysStrip = HotkeyPolicy.FormatDeckTutorFooterStrip(
            _cfg.TutorToggleHotkey,
            _cfg.GolfToggleHotkey,
            isCoop: _deckMode == DeckMode.Coop);
        if (_tutorHotkeysFooterLabel.Text != hotkeysStrip)
        {
            _tutorHotkeysFooterLabel.Text = hotkeysStrip;
            _tutorHotkeysFooterLabel.TooltipText = $"{hotkeysStrip} — open F5 → Hotkeys for full reference";
        }
        _tutorHotkeysFooterLabel.Visible = true;

        if (GodotObject.IsInstanceValid(_tabTutorBtn)) RefreshTitlebarIndicators();
    }

    private void StyleTutorToggleButton(bool active)
    {
        if (!GodotObject.IsInstanceValid(_tutorToggleBtn)) return;
        string tHk = Config.FormatTutorToggleHotkeyLabel(_cfg.TutorToggleHotkey);
        string tHint = tHk == "OFF" ? "" : $" ({tHk})";
        _tutorToggleBtn.Text = TutorBarVisibility.FormatSoloTutorToggleLabel(active);
        _tutorToggleBtn.TooltipText = active
            ? $"Live Tutor ON for this run — click to pause it{tHint} (the deck stays docked so you can turn it back ON anytime)"
            : $"Live Tutor is OFF for this run — click to turn Live Tutor ON{tHint}";
        StyleBodyButton(_tutorToggleBtn, active, CurrentUiScale());
    }

    /// <summary>Re-labels and re-styles every Tutor-tab control for the current ON/OFF · Live/Golf · Mulligan · Boxes state.</summary>
    private void StyleTutorControls(TutorTabLayout layout, float s)
    {
        bool isGolf = layout.GolfSegmentActive;
        bool mulligan = _cfg.GolfMulliganOnBlunder;
        bool badgesOn = _cfg.ShowTutorMoveBadges;

        _tutorMulliganBtn.Text = mulligan ? "↩ Mulligan: ON" : "↩ Mulligan: OFF";
        _tutorMulliganBtn.TooltipText = layout.MulliganDimmed
            ? "↩ Mulligan applies in ⛳ Golf mode: it pauses ONLY before ?? blunders to offer [↺ Take Back] or [Play Anyway]. You can pre-set it here."
            : (mulligan
                ? "↩ Mulligan ON: Golf pauses ONLY before ?? blunders to offer [↺ Take Back] or [Play Anyway]. Click to turn OFF."
                : "↩ Mulligan OFF: blunders are graded after you commit, no take-backs. Click to turn ON.");
        StyleBodyButton(_tutorMulliganBtn, mulligan && !layout.MulliganDimmed, s);
        _tutorMulliganBtn.Modulate = layout.MulliganDimmed ? DimmedControl : Colors.White;

        StyleSegmentButton(_tutorModeLiveBtn, layout.LiveSegmentActive, s);
        StyleSegmentButton(_tutorModeGolfBtn, layout.GolfSegmentActive, s);
        string tHk = Config.FormatTutorToggleHotkeyLabel(_cfg.TutorToggleHotkey);
        string gHk = Config.FormatGolfToggleHotkeyLabel(_cfg.GolfToggleHotkey);
        string liveKeyHint = tHk == "OFF" ? "" : $" ({tHk})";
        string golfKeyHint = gHk == "OFF" ? "" : $" ({gHk})";
        _tutorModeLiveBtn.TooltipText = layout.LiveSegmentActive
            ? $"⚡ Live Mode (active){liveKeyHint}: pre-move GM % boxes & Hover Whispers before you move"
            : $"Switch to ⚡ Live Mode{liveKeyHint}: pre-move GM % boxes & Hover Whispers before you move";
        string mulliganHint = mulligan ? " (Mulligan ON)" : " (Mulligan OFF)";
        _tutorModeGolfBtn.TooltipText = isGolf
            ? $"⛳ Golf Mode (active){golfKeyHint}{mulliganHint}: 100% blind pre-move + post-move grades & Run Accuracy"
            : $"Switch to ⛳ Golf Mode{golfKeyHint}{mulliganHint}: 100% blind pre-move + Chess.com-style post-move grades";
        _tutorModeTrack.AddThemeStyleboxOverride("panel", Sts2Theme.MakeSegmentTrackBox(s));
        _tutorModeSegments.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(2, s, minPx: 2));

        _pillMoveBadgesBtn.Text = badgesOn ? "% Boxes: ON" : "% Boxes: OFF";
        _pillMoveBadgesBtn.TooltipText = layout.BoxesDimmed
            ? "GM % Highlight Boxes show pre-move in ⚡ Live mode (⛳ Golf is blind). You can pre-set them here."
            : (badgesOn ? "GM % Highlight Boxes ON — click to hide them" : "GM % Highlight Boxes OFF — click to show them before you move");
        StyleBodyButton(_pillMoveBadgesBtn, badgesOn && !layout.BoxesDimmed, s);
        _pillMoveBadgesBtn.Modulate = layout.BoxesDimmed ? DimmedControl : Colors.White;

        StyleBodyButton(_pillHintBtn, false, s);
        int surfMask = _cfg.TutorEnabledSurfacesMask;
        int surfCount = TutorSurfacePreferences.CountEnabled(surfMask);
        _tutorSurfacesBtn.Text = TutorSurfacePreferences.FormatSurfacesButtonLabel(surfCount, TutorSurfacePreferences.SurfaceCount);
        _tutorSurfacesBtn.TooltipText = TutorSurfacePreferences.FormatSurfacesTooltip(surfMask);
        if (surfCount < TutorSurfacePreferences.SurfaceCount)
        {
            StyleSurfacesWarningButton(_tutorSurfacesBtn, isZero: surfCount == 0, s);
        }
        else
        {
            StyleBodyButton(_tutorSurfacesBtn, active: false, s);
        }
        _tutorSurfacesBtn.Modulate = Colors.White;
        if (_tutorStatusLabel.Text != SquadPanelDeckMath.TutorOffHelperText) _tutorStatusLabel.Text = SquadPanelDeckMath.TutorOffHelperText;
        _lastGolfAccText = "";
        RefreshTutorGolfStats();
    }

    private float CurrentUiScale() => Sts2Theme.GetEffectiveUiScale(ViewportSize(), _cfg);

    // ---- Shared styling

    private void StyleDeckTab(Button btn, bool active, Color? accentText, float s)
    {
        if (!GodotObject.IsInstanceValid(btn)) return;
        int padH = Sts2Theme.ScaledInt(9, s, minPx: 7);
        int padV = Sts2Theme.ScaledInt(2, s, minPx: 2);
        Color bg = active ? TabActiveBg : TitlebarBg;
        StyleBoxFlat Make(Color fill, bool underline)
        {
            var sb = new StyleBoxFlat
            {
                BgColor = fill,
                BorderColor = Sts2Theme.GoldText,
                CornerRadiusTopLeft = 6,
                CornerRadiusTopRight = 6,
                CornerRadiusBottomLeft = 2,
                CornerRadiusBottomRight = 2,
                ContentMarginLeft = padH,
                ContentMarginRight = padH,
                ContentMarginTop = padV,
                ContentMarginBottom = padV,
            };
            sb.BorderWidthBottom = underline ? Math.Max(2, Sts2Theme.ScaledInt(2, s, 2)) : 0;
            return sb;
        }
        btn.SetMeta("bot_contrast_bg", bg);
        btn.AddThemeStyleboxOverride("normal", Make(bg, active));
        btn.AddThemeStyleboxOverride("hover", Make(active ? TabActiveBg : TabHoverBg, active));
        btn.AddThemeStyleboxOverride("pressed", Make(TabActiveBg, true));
        btn.AddThemeStyleboxOverride("focus", Make(bg, active));
        btn.AddThemeStyleboxOverride("disabled", Make(TitlebarBg, false));
        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        Color text = accentText ?? (active ? Sts2Theme.ParchmentText : TabInactiveText);
        btn.AddThemeFontSizeOverride("font_size", Sts2Theme.ScaledFont(13, s));
        btn.AddThemeColorOverride("font_color", text);
        btn.AddThemeColorOverride("font_hover_color", accentText ?? Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_pressed_color", accentText ?? Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_focus_color", text);
        btn.AddThemeConstantOverride("outline_size", 2);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);
        btn.CustomMinimumSize = new Vector2(0f, Sts2Theme.ScaledPx(24f, s));
    }

    private static void StyleTitlebarButton(Button btn, bool active, float s)
    {
        float h = Sts2Theme.ScaledPx(24f, s);
        StyleHighContrastPillButton(
            btn,
            active: active,
            fontSize: Sts2Theme.ScaledFont(13, s),
            padH: Sts2Theme.ScaledInt(7, s, minPx: 5),
            padV: Sts2Theme.ScaledInt(1, s, minPx: 1),
            minWidthPx: h,
            minHeightPx: h,
            compactOctagon: true);
    }

    private static void StyleBodyButton(Button btn, bool active, float s)
    {
        StyleHighContrastPillButton(
            btn,
            active: active,
            fontSize: Sts2Theme.ScaledFont(13, s),
            padH: Sts2Theme.ScaledInt(10, s, minPx: 8),
            padV: Sts2Theme.ScaledInt(3, s, minPx: 2),
            minWidthPx: 0f,
            minHeightPx: Sts2Theme.ScaledPx(28f, s),
            compactOctagon: true);
    }

    private static void StyleSurfacesWarningButton(Button btn, bool isZero, float s)
    {
        if (!GodotObject.IsInstanceValid(btn)) return;
        int padH = Sts2Theme.ScaledInt(10, s, minPx: 8);
        int padV = Sts2Theme.ScaledInt(3, s, minPx: 2);
        int fontSize = Sts2Theme.ScaledFont(13, s);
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
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
        };

        StyleBoxFlat normal = MakeBox(bg, border);
        btn.FocusMode = Control.FocusModeEnum.None;
        btn.ClipText = false;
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
        btn.AddThemeColorOverride("font_focus_color", fg);
        btn.AddThemeConstantOverride("outline_size", 3);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);

        float minW = 0f;
        Font? measureFont = f ?? btn.GetThemeFont("font");
        if (measureFont != null && !string.IsNullOrEmpty(btn.Text))
        {
            minW = MathF.Ceiling(measureFont.GetStringSize(btn.Text, HorizontalAlignment.Left, -1, fontSize).X + normal.GetMinimumSize().X + 6f);
        }
        btn.CustomMinimumSize = new Vector2(minW, Sts2Theme.ScaledPx(28f, s));
    }

    private static readonly Color DimmedControl = new Color(1f, 1f, 1f, 0.72f);

    /// <summary>One segment of the recessed <c>[⚡ Live][⛳ Golf]</c> track: lit warm gold when active, muted dark slate (still clickable) otherwise.</summary>
    private static void StyleSegmentButton(Button btn, bool active, float s)
    {
        if (!GodotObject.IsInstanceValid(btn)) return;
        int padH = Sts2Theme.ScaledInt(10, s, minPx: 8);
        int padV = Sts2Theme.ScaledInt(3, s, minPx: 2);
        int fontSize = Sts2Theme.ScaledFont(13, s);
        Sts2Theme.OctagonTone tone = active ? Sts2Theme.OctagonTone.Gold : Sts2Theme.OctagonTone.Slate;
        StyleBox normal = Sts2Theme.MakeOctagonButtonBox("normal", tone, padH, padV, s, compact: true);
        btn.FocusMode = Control.FocusModeEnum.None;
        btn.ClipText = false;
        btn.SetMeta("bot_contrast_bg", active
            ? new Color(UiContrastMath.PillActiveBgR, UiContrastMath.PillActiveBgG, UiContrastMath.PillActiveBgB, 0.98f)
            : new Color(0.118f, 0.169f, 0.188f, 0.97f));
        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", Sts2Theme.MakeOctagonButtonBox("hover", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("pressed", Sts2Theme.MakeOctagonButtonBox("pressed", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("focus", Sts2Theme.MakeOctagonButtonBox("focus", tone, padH, padV, s, compact: true));
        btn.AddThemeStyleboxOverride("disabled", Sts2Theme.MakeOctagonButtonBox("disabled", tone, padH, padV, s, compact: true));
        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", fontSize);
        Color text = active
            ? new Color(UiContrastMath.PillActiveTextR, UiContrastMath.PillActiveTextG, UiContrastMath.PillActiveTextB, 1f)
            : TabInactiveText;
        btn.AddThemeColorOverride("font_color", text);
        btn.AddThemeColorOverride("font_hover_color", active ? text : Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_focus_color", text);
        btn.AddThemeConstantOverride("outline_size", 3);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);
        float minW = 0f;
        if (f != null && !string.IsNullOrEmpty(btn.Text))
        {
            minW = MathF.Ceiling(f.GetStringSize(btn.Text, HorizontalAlignment.Left, -1, fontSize).X + normal.GetMinimumSize().X + 4f);
        }
        btn.CustomMinimumSize = new Vector2(minW, Sts2Theme.ScaledPx(26f, s));
    }

    /// <summary>Compact borderless <c>Acc: 87.5%</c> label (still clickable → last graded move review).</summary>
    private static void StyleAccLabelButton(Button btn, TutorAccTone tone, float s)
    {
        if (!GodotObject.IsInstanceValid(btn)) return;
        int padH = Sts2Theme.ScaledInt(6, s, minPx: 4);
        int padV = Sts2Theme.ScaledInt(3, s, minPx: 2);
        StyleBoxEmpty Empty() => new StyleBoxEmpty
        {
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
        };
        btn.FocusMode = Control.FocusModeEnum.None;
        btn.ClipText = false;
        btn.SetMeta("bot_contrast_bg", DeckBg);
        foreach (string st in new[] { "normal", "hover", "pressed", "focus", "disabled" })
        {
            btn.AddThemeStyleboxOverride(st, Empty());
        }
        Color c = tone switch
        {
            TutorAccTone.Gold => Sts2Theme.GoldText,
            TutorAccTone.Teal => new Color(0.494f, 0.776f, 0.780f, 1f), // #7EC6C7 bright sea-teal
            TutorAccTone.Amber => new Color(0.961f, 0.651f, 0.290f, 1f), // #F5A64A warm amber
            _ => Sts2Theme.MutedParchment,
        };
        Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", Sts2Theme.ScaledFont(13, s));
        btn.AddThemeColorOverride("font_color", c);
        btn.AddThemeColorOverride("font_hover_color", Sts2Theme.ParchmentText);
        btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
        btn.AddThemeColorOverride("font_focus_color", c);
        btn.AddThemeConstantOverride("outline_size", 3);
        btn.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);
        btn.CustomMinimumSize = new Vector2(0f, Sts2Theme.ScaledPx(26f, s));
    }

    private void ApplyDeckScaleStyling(float s)
    {
        Vector2 vp = ViewportSize();
        float w = DeckWidth(vp, s);
        int padH = Sts2Theme.ScaledInt(4, s, minPx: 3);
        int padV = Sts2Theme.ScaledInt(3, s, minPx: 2);
        _deckStyle.ContentMarginLeft = padH;
        _deckStyle.ContentMarginRight = padH;
        _deckStyle.ContentMarginTop = padV;
        _deckStyle.ContentMarginBottom = padV;
        _titleBarStyle.ContentMarginLeft = Sts2Theme.ScaledInt(3, s, minPx: 2);
        _titleBarStyle.ContentMarginRight = Sts2Theme.ScaledInt(3, s, minPx: 2);
        _titleRow.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(3, s, minPx: 2));

        float iconPx = Sts2Theme.ScaledPx(22f, s);
        _deckIcon.CustomMinimumSize = new Vector2(iconPx, iconPx);
        _deckIconFallback.CustomMinimumSize = new Vector2(iconPx, iconPx);
        Sts2Theme.StyleLabel(_deckIconFallback, Sts2Theme.ScaledFont(14, s), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        RefreshDeckIcon();
        foreach (Label sep in _tabSeps)
        {
            Sts2Theme.StyleLabel(sep, Sts2Theme.ScaledFont(13, s), Sts2Theme.BrassDim, bold: false, outlineSize: 0);
        }
        _lastTabSignature = "";
        RefreshTitlebarIndicators();
        StyleTitlebarButton(_afkToggleBtn, _lastAfkBtnActive, s);
        StyleTitlebarButton(_pillBugBtn, false, s);
        StyleTitlebarButton(_pillCfgBtn, false, s);
        StyleTitlebarButton(_pillFoldBtn, false, s);

        int m = Sts2Theme.ScaledInt(8, s, minPx: 6);
        _deckBodyMargin.AddThemeConstantOverride("margin_left", m);
        _deckBodyMargin.AddThemeConstantOverride("margin_right", m);
        _deckBodyMargin.AddThemeConstantOverride("margin_top", Sts2Theme.ScaledInt(7, s, minPx: 5));
        _deckBodyMargin.AddThemeConstantOverride("margin_bottom", Sts2Theme.ScaledInt(5, s, minPx: 4));
        float innerW = MathF.Max(160f, w - 2f * padH - 2f * m);
        foreach (Label l in _deckWrapLabels)
        {
            l.CustomMinimumSize = new Vector2(innerW, 0f);
            Sts2Theme.StyleLabel(l, Sts2Theme.ScaledFont(12, s), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        }
        Sts2Theme.StyleLabel(_holdBannerLabel, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_brbInfoLabel, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_tutorStatusLabel, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        _tutorHotkeysFooterLabel.CustomMinimumSize = new Vector2(innerW, 0f);
        Sts2Theme.StyleLabel(_tutorHotkeysFooterLabel, Sts2Theme.ScaledFont(10, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_eyesOffLabel, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_filmCountLabel, Sts2Theme.ScaledFont(13, s), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        foreach (Label l in _filmClipLabels)
        {
            l.CustomMinimumSize = new Vector2(innerW, 0f);
            Sts2Theme.StyleLabel(l, Sts2Theme.ScaledFont(12, s), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        }
        Sts2Theme.StyleLabel(_scopeHeaderLabel, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_crestSigilsLabel, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_skillSectionLabel, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_skillSectionSubLabel, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_botsSectionLabel, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_botsSectionSubLabel, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_ordersSectionLabel, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_ordersSectionSubLabel, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_lowHpNudgeLabel, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), new Color(1.000f, 0.910f, 0.678f, 1f), bold: true, outlineSize: 1);
        Sts2Theme.MarkSubtleHint(_lowHpNudgeLabel);
        StyleBodyButton(_lowHpNudgeYesBtn, active: true, s);
        StyleTitlebarButton(_lowHpNudgeDismissBtn, active: false, s);
        Sts2Theme.StyleLabel(_confirmLabel, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.GoldText, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(_soloNoBotsLabel, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        StyleFooterLink(_footerDefaultsBtn, dirty: false, disabled: false, s);
        StyleFooterLink(_footerSaveSquadBtn, dirty: _lastDirtyOverrides, disabled: !_lastDirtyOverrides, s);
        _lastSkillStyleSig = "";
        StyleTitlebarButton(_pillCommsBtn, false, s);
        RefreshInsanityBadge(force: true);

        StyleRowFonts(_localAfkRow, Sts2Theme.GoldText, s);
        StyleRowFonts(_soloRow, Sts2Theme.ParchmentText, s);
        foreach (SquadStatusRow r in _squadRows)
        {
            StyleRowFonts(r, Sts2Theme.ParchmentText, s);
            if (r.HpLabel != null)
            {
                Sts2Theme.StyleLabel(r.HpLabel, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.ParchmentText, bold: true, outlineSize: 1);
            }
            if (r.EffectLabel != null)
            {
                Sts2Theme.StyleLabel(r.EffectLabel, Sts2Theme.ScaledFont(11, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
                r.EffectLabel.CustomMinimumSize = new Vector2(MathF.Max(120f, innerW - 24f), 0f);
            }
            r.LastPersonality = "";
        }
        StyleQuickDirectiveButton(_dirWaitBtn, s);
        StyleQuickDirectiveButton(_dirFocusBtn, s);
        StyleQuickDirectiveButton(_dirStanceBtn, s);
        StyleQuickDirectiveButton(_dirPotionsBtn, s);
        StyleQuickDirectiveButton(_dirMendBtn, s);

        // Tutor / Film / Eyes body buttons
        _lastTutorBtnActive = TutorWhatIfController.IsTutorEffectivelyEnabled;
        StyleTutorToggleButton(_lastTutorBtnActive);
        _lastTutorStyleSig = "";
        RefreshTutorUi();
        StyleBodyButton(_filmCaptureBtn, true, s);
        StyleBodyButton(_filmOpenBtn, false, s);
        _lastEyesStyled = !_cfg.ShinigamiMode;
        RefreshEyesPage();
        _eyesHost.CustomMinimumSize = new Vector2(0f, 0f);
    }

    private static void StyleRowFonts(SquadStatusRow r, Color nameColor, float s)
    {
        Sts2Theme.StyleLabel(r.NameHpLabel, Sts2Theme.ScaledFont(13, s), nameColor, bold: true, outlineSize: 1);
        Sts2Theme.StyleLabel(r.ActionLabel, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        r.Portrait.CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(18f, s), Sts2Theme.ScaledPx(18f, s));
        r.LastChar = ""; // re-apply portrait on next refresh
        r.HasSeatColor = false; // re-apply per-seat color over the base font color on next refresh
    }

#if !WORKSHOP_BUILD
    /// <summary>1P Solo / Spire Dojo flavour of the deck is on screen (FeatureQA "solo tutor bar never vanishes" gate).</summary>
    internal bool IsSoloTutorPillVisibleForQa =>
        GodotObject.IsInstanceValid(_deck) && _deck.Visible && _deckMode == DeckMode.Solo;

    internal string SoloTutorToggleLabelForQa =>
        GodotObject.IsInstanceValid(_tutorToggleBtn) ? (_tutorToggleBtn.Text ?? "") : "";

    internal void ClickSoloTutorToggleForQa() => OnToggleRunTutorModePressed();

    internal bool IsInRunHudVisibleForQa =>
        (GodotObject.IsInstanceValid(_deck) && _deck.Visible)
        || (GodotObject.IsInstanceValid(_afkBanner) && _afkBanner.Visible);

    internal string ActiveDeckTabForDevApi => _tabs.Active.ToString().ToLowerInvariant();
    internal bool IsDeckExpandedForDevApi => _tabs.Expanded;
    internal bool IsDeckVisibleForDevApi => GodotObject.IsInstanceValid(_deck) && _deck.Visible;

    internal bool SelectDeckTabForDevApi(string tabName)
    {
        if (!GodotObject.IsInstanceValid(_deck) || !_deck.Visible) return false;
        DeckTab tab = (tabName ?? "").Trim().ToLowerInvariant() switch
        {
            "squad" => DeckTab.Squad,
            "tutor" => DeckTab.Tutor,
            "film" => DeckTab.Film,
            "eyes" => DeckTab.Eyes,
            _ => (DeckTab)(-1),
        };
        if ((int)tab < 0) return false;
        if (_tabs.ClickTab(tab)) ApplyDeckTabUi();
        else if (_tabs.Active != tab || !_tabs.Expanded)
        {
            _tabs.SetExpanded(true);
            _tabs.Select(tab);
            ApplyDeckTabUi();
        }
        return true;
    }

    internal void ClickBrbForDevApi() => OnToggleAfkAutopilotPressed();
    internal void ClickClipForDevApi() => OnFilmCapturePressed();
    internal void ClickCollapseForDevApi() => OnDeckFoldPressed();
    internal void ClickTutorToggleForDevApi() => OnToggleRunTutorModePressed();
    internal void ClickTutorModeForDevApi(bool golf) => OnTutorModeSegmentPressed(golf ? TutorPlayMode.Golf : TutorPlayMode.Live);
    internal void ClickTutorMulliganForDevApi() => OnToggleMulliganPressed();
    internal void ClickTutorMoveBadgesForDevApi() => OnToggleTutorMoveBadgesPressed();
    internal void ClickTutorSurfacesForDevApi() => Entry.TutorSurfacesModal?.Open();
    internal void ClickEyesToggleForDevApi() => OnEyesTogglePressed();
    internal void ClickInsanityCycleForDevApi() => OnCycleInsanityBadgePressed();

    internal IEnumerable<(string Id, string Kind, Control? Ctrl, bool Visible, bool Enabled, string Text)> EnumerateDeckControlsForDevApi()
    {
        yield return ("deck.window", "panel", _deck, GodotObject.IsInstanceValid(_deck) && _deck.Visible, true, _tabs.Active.ToString());
        yield return ("deck.tab.squad", "tab", _tabSquadBtn, GodotObject.IsInstanceValid(_tabSquadBtn) && _tabSquadBtn.IsVisibleInTree(), !_tabSquadBtn.Disabled, _tabSquadBtn.Text ?? "");
        yield return ("deck.tab.tutor", "tab", _tabTutorBtn, GodotObject.IsInstanceValid(_tabTutorBtn) && _tabTutorBtn.IsVisibleInTree(), !_tabTutorBtn.Disabled, _tabTutorBtn.Text ?? "");
        yield return ("deck.tab.film", "tab", _tabFilmBtn, GodotObject.IsInstanceValid(_tabFilmBtn) && _tabFilmBtn.IsVisibleInTree(), !_tabFilmBtn.Disabled, _tabFilmBtn.Text ?? "");
        yield return ("deck.tab.eyes", "tab", _tabEyesBtn, GodotObject.IsInstanceValid(_tabEyesBtn) && _tabEyesBtn.IsVisibleInTree(), !_tabEyesBtn.Disabled, _tabEyesBtn.Text ?? "");
        yield return ("deck.btn.brb", "button", _afkToggleBtn, GodotObject.IsInstanceValid(_afkToggleBtn) && _afkToggleBtn.IsVisibleInTree(), !_afkToggleBtn.Disabled, _afkToggleBtn.Text ?? "");
        yield return ("deck.btn.bug", "button", _pillBugBtn, GodotObject.IsInstanceValid(_pillBugBtn) && _pillBugBtn.IsVisibleInTree(), !_pillBugBtn.Disabled, _pillBugBtn.Text ?? "");
        yield return ("deck.btn.options", "button", _pillCfgBtn, GodotObject.IsInstanceValid(_pillCfgBtn) && _pillCfgBtn.IsVisibleInTree(), !_pillCfgBtn.Disabled, _pillCfgBtn.Text ?? "");
        yield return ("deck.btn.collapse", "button", _pillFoldBtn, GodotObject.IsInstanceValid(_pillFoldBtn) && _pillFoldBtn.IsVisibleInTree(), !_pillFoldBtn.Disabled, _pillFoldBtn.Text ?? "");
        yield return ("deck.squad.insanity", "button", _pillInsanityBadgeBtn, GodotObject.IsInstanceValid(_pillInsanityBadgeBtn) && _pillInsanityBadgeBtn.IsVisibleInTree(), true, _pillInsanityBadgeBtn.Text ?? "");
        yield return ("deck.squad.comms", "button", _pillCommsBtn, GodotObject.IsInstanceValid(_pillCommsBtn) && _pillCommsBtn.IsVisibleInTree(), true, _pillCommsBtn.Text ?? "");
        yield return ("deck.squad.directive.wait", "button", _dirWaitBtn, GodotObject.IsInstanceValid(_dirWaitBtn) && _dirWaitBtn.IsVisibleInTree(), true, _dirWaitBtn.Text ?? "");
        yield return ("deck.squad.directive.focus", "button", _dirFocusBtn, GodotObject.IsInstanceValid(_dirFocusBtn) && _dirFocusBtn.IsVisibleInTree(), true, _dirFocusBtn.Text ?? "");
        yield return ("deck.squad.directive.stance", "button", _dirStanceBtn, GodotObject.IsInstanceValid(_dirStanceBtn) && _dirStanceBtn.IsVisibleInTree(), true, _dirStanceBtn.Text ?? "");
        yield return ("deck.squad.directive.potions", "button", _dirPotionsBtn, GodotObject.IsInstanceValid(_dirPotionsBtn) && _dirPotionsBtn.IsVisibleInTree(), true, _dirPotionsBtn.Text ?? "");
        yield return ("deck.squad.directive.mend", "button", _dirMendBtn, GodotObject.IsInstanceValid(_dirMendBtn) && _dirMendBtn.IsVisibleInTree(), true, _dirMendBtn.Text ?? "");
        yield return ("deck.tutor.toggle", "button", _tutorToggleBtn, GodotObject.IsInstanceValid(_tutorToggleBtn) && _tutorToggleBtn.IsVisibleInTree(), true, _tutorToggleBtn.Text ?? "");
        yield return ("deck.tutor.mulligan", "button", _tutorMulliganBtn, GodotObject.IsInstanceValid(_tutorMulliganBtn) && _tutorMulliganBtn.IsVisibleInTree(), true, _tutorMulliganBtn.Text ?? "");
        yield return ("deck.tutor.mode_live", "button", _tutorModeLiveBtn, GodotObject.IsInstanceValid(_tutorModeLiveBtn) && _tutorModeLiveBtn.IsVisibleInTree(), true, _tutorModeLiveBtn.Text ?? "");
        yield return ("deck.tutor.mode_golf", "button", _tutorModeGolfBtn, GodotObject.IsInstanceValid(_tutorModeGolfBtn) && _tutorModeGolfBtn.IsVisibleInTree(), true, _tutorModeGolfBtn.Text ?? "");
        yield return ("deck.tutor.acc", "button", _tutorAccBtn, GodotObject.IsInstanceValid(_tutorAccBtn) && _tutorAccBtn.IsVisibleInTree(), true, _tutorAccBtn.Text ?? "");
        yield return ("deck.tutor.boxes", "button", _pillMoveBadgesBtn, GodotObject.IsInstanceValid(_pillMoveBadgesBtn) && _pillMoveBadgesBtn.IsVisibleInTree(), true, _pillMoveBadgesBtn.Text ?? "");
        yield return ("deck.tutor.hint", "button", _pillHintBtn, GodotObject.IsInstanceValid(_pillHintBtn) && _pillHintBtn.IsVisibleInTree(), true, _pillHintBtn.Text ?? "");
        yield return ("deck.tutor.surfaces", "button", _tutorSurfacesBtn, GodotObject.IsInstanceValid(_tutorSurfacesBtn) && _tutorSurfacesBtn.IsVisibleInTree(), true, _tutorSurfacesBtn.Text ?? "");
        yield return ("deck.btn.clip", "button", _filmCaptureBtn, GodotObject.IsInstanceValid(_filmCaptureBtn) && _filmCaptureBtn.IsVisibleInTree(), true, _filmCaptureBtn.Text ?? "");
        yield return ("deck.film.open", "button", _filmOpenBtn, GodotObject.IsInstanceValid(_filmOpenBtn) && _filmOpenBtn.IsVisibleInTree(), true, _filmOpenBtn.Text ?? "");
        yield return ("deck.eyes.toggle", "button", _eyesToggleBtn, GodotObject.IsInstanceValid(_eyesToggleBtn) && _eyesToggleBtn.IsVisibleInTree(), true, _eyesToggleBtn.Text ?? "");
        yield return ("deck.afk_banner", "banner", _afkBanner, GodotObject.IsInstanceValid(_afkBanner) && _afkBanner.Visible, true, GodotObject.IsInstanceValid(_afkBannerLabel) ? (_afkBannerLabel.Text ?? "") : "");
    }
#endif
}
