using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.Telemetry;
using BotTheSpire.Tutor;
using SpireHost.Driver;

namespace BotTheSpire.Ui;

public enum AutopilotDecisionSurface
{
    None,
    Combat,
    CardReward,
    Shop,
    Campfire,
    Event,
    Map,
    Relic,
    CardSelect,
    Bundle,
    Reward,
}

/// <summary>
/// Hand-painted Mega Crit GM <c>%</c> highlight frames and probability pill badges shown while:
///   1. Seat 0 <c>🤖 BRB</c> AFK Autopilot is active (always ON), OR
///   2. Live Tutor is effectively enabled AND <see cref="Config.ShowTutorMoveBadges"/> is ON (opt-in, defaults to <c>false</c>).
/// Anchors directly onto the game's live Godot controls across all 8 SpireNet decision surfaces:
/// Combat (hand cards, potions, End Turn), Card Rewards (cards + Skip/alts), Merchant Shop items,
/// Campfire buttons, Event / Neow buttons, reachable Map nodes, Boss/Treasure Relics, and Card Selections.
/// Uses pooled stock Godot 4 <see cref="Panel"/> highlight frames + <see cref="PanelContainer"/> / <see cref="Label"/>
/// pill badges on <see cref="CanvasLayer"/> Layer 109 with zero <see cref="Control"/> subclassing and zero
/// steady-state GC allocations.
/// </summary>
public sealed class AutopilotProbOverlay
{
    private const int MaxBadges = 3;
    private const int MaxRewardBadges = 6;
    private const int MaxStandardSlots = 6;
    private const int MaxTargetBadges = 6;
    private const ulong AutopilotDecisionTtlMs = 6000UL;

    // High-visibility opaque pill palette with crisp solid black outer borders (Playtest #1):
    // Gold ★ XX% (#4D3C16), rich arcane Teal XX% (#1E5A6E), and Crimson ⚠ 0% (#692223) all clear >7.2:1 WCAG AAA
    // and pop unmistakably against both dark and bright STS2 backgrounds!
    private static readonly Color PillBlackBorder = new Color(0.03f, 0.04f, 0.06f, 0.98f);
    private static readonly Color PillShadowColor = new Color(0.00f, 0.00f, 0.00f, 0.85f);
    private static readonly Color PillTextOutline = new Color(0.02f, 0.025f, 0.035f, 0.98f);

    private static readonly Color TopPillTint = new Color(UiContrastMath.ProbTopBgR, UiContrastMath.ProbTopBgG, UiContrastMath.ProbTopBgB, 0.96f);
    private static readonly Color RunnerPillTint = new Color(UiContrastMath.ProbRunnerBgR, UiContrastMath.ProbRunnerBgG, UiContrastMath.ProbRunnerBgB, 0.96f);
    private static readonly Color LowWarnPillTint = new Color(UiContrastMath.ProbWarnBgR, UiContrastMath.ProbWarnBgG, UiContrastMath.ProbWarnBgB, 0.96f);

    private static readonly Color TopTextColor = new Color(UiContrastMath.ProbTopTextR, UiContrastMath.ProbTopTextG, UiContrastMath.ProbTopTextB, 1.0f);
    private static readonly Color RunnerTextColor = new Color(UiContrastMath.ProbRunnerTextR, UiContrastMath.ProbRunnerTextG, UiContrastMath.ProbRunnerTextB, 1.0f);
    private static readonly Color LowWarnTextColor = new Color(UiContrastMath.ProbWarnTextR, UiContrastMath.ProbWarnTextG, UiContrastMath.ProbWarnTextB, 1.0f);

    // Hand-painted highlight frame colors (Rank #1 warm antique gold #EFC851; Rank #2/#3 soft muted arcane teal #6FA8B5)
    private static readonly Color TopFrameBorder = new Color(0.937f, 0.784f, 0.318f, 0.94f);   // #EFC851
    private static readonly Color TopFrameFill = new Color(0.937f, 0.784f, 0.318f, 0.08f);     // subtle warm gold tint
    private static readonly Color TopFrameShadow = new Color(0.937f, 0.784f, 0.318f, 0.28f);   // soft warm outer glow

    private static readonly Color RunnerFrameBorder = new Color(0.435f, 0.659f, 0.710f, 0.88f);// #6FA8B5 muted arcane teal
    private static readonly Color RunnerFrameFill = new Color(0.435f, 0.659f, 0.710f, 0.05f);  // subtle arcane teal tint
    private static readonly Color RunnerFrameShadow = new Color(0.435f, 0.659f, 0.710f, 0.20f);// soft muted outer shadow

    // Preformatted string tables for zero-GC badge label updates
    private static readonly string[] TopPctStrings = BuildPctTable(prefix: "★ ");
    private static readonly string[] RunnerPctStrings = BuildPctTable(prefix: "");
    private static readonly string[] LowWarnPctStrings = BuildPctTable(prefix: "⚠ ");

    private sealed class BadgeSlot
    {
        public Panel Frame = null!;
        public PanelContainer Panel = null!;
        public Label Label = null!;
        public Control? Anchor;
        public NHandCardHolder? HandHolder;
        public bool IsHandCard;
        public bool IsEndTurn;
        public bool IsLowWarn;
        public BadgeAnchorPlacement Placement;
        public bool Active;
        public bool IsTop;
        public int CachedPct = -1;
        public bool CachedIsTop;
        public bool CachedIsLowWarn;
    }

    private struct AggregatedCandidate
    {
        public string GroupKey;
        public Control Anchor;
        public NHandCardHolder? HandHolder;
        public bool IsHandCard;
        public bool IsEndTurn;
        public BadgeAnchorPlacement Placement;
        public float Prob;
        public int BestRowIndex;
        public long BestRowScoreQ;
        public long BestRowProbQ;
    }

    private struct CombatActionEntry
    {
        public Verb Verb;
        public CardModel? Card;
        public PotionModel? Potion;
        public int SourceIndex;
        public Creature? TargetCreature;
        public float Prob;
        public bool IsGlobalBestRow;
    }

    private struct TargetCandidate
    {
        public Creature Enemy;
        public Control Hitbox;
        /// <summary>Honest unconditional joint probability <c>P(card, target)</c> (never renormalized per card).</summary>
        public float Prob;
        public bool HasGlobalBestRow;
    }

    private readonly Control _layer;
    private readonly Control _framesRoot;
    private readonly Control _pillsRoot;
    private readonly BadgeSlot[] _slots = new BadgeSlot[MaxStandardSlots];
    private readonly BadgeSlot _endTurnSlot;
    private readonly BadgeSlot[] _targetSlots = new BadgeSlot[MaxTargetBadges];

    // Cached scale-dependent StyleBoxes & font sizes (rebuilt ONLY on UI scale changes — zero per-frame GC)
    private StyleBox _topPillStyle;
    private StyleBox _runnerPillStyle;
    private StyleBox _lowWarnPillStyle;
    private StyleBoxFlat _topFrameStyle;
    private StyleBoxFlat _runnerFrameStyle;
    private int _topFontPx;
    private int _runnerFontPx;

    // Reusable scratch buffers (zero steady-state GC allocations)
    private float[] _maskedProbsScratch = new float[64];
    private bool[] _legalMaskScratch = new bool[64];
    private readonly List<AggregatedCandidate> _agg = new List<AggregatedCandidate>(24);
    private readonly List<AggregatedCandidate> _aggOrderedScratch = new List<AggregatedCandidate>(24);
    private readonly List<ActionGroupInput> _groupInputsScratch = new List<ActionGroupInput>(32);
    private readonly List<RestSiteOptionCandidate> _restCandidatesScratch = new List<RestSiteOptionCandidate>(8);
    private readonly List<CombatActionEntry> _combatSnapshotActions = new List<CombatActionEntry>(32);
    private readonly List<TargetCandidate> _targetAgg = new List<TargetCandidate>(8);
    // Global #1 legal-renormalized move probability this turn (millionths); kept for combat badge ranking telemetry.
    private int _globalBestActionMillionths = int.MaxValue;
    private readonly List<NCardHolder> _cardHolderScratch = new List<NCardHolder>(32);
    private readonly List<NCardRewardAlternativeButton> _cardAltScratch = new List<NCardRewardAlternativeButton>(8);
    private readonly List<NMerchantSlot> _shopSlotScratch = new List<NMerchantSlot>(24);
    private readonly List<NRestSiteButton> _restBtnScratch = new List<NRestSiteButton>(8);
    private readonly List<NEventOptionButton> _eventBtnScratch = new List<NEventOptionButton>(8);
    private readonly List<NPotionHolder> _potionHolderScratch = new List<NPotionHolder>(8);
    private readonly List<NRelicBasicHolder> _relicBasicScratch = new List<NRelicBasicHolder>(8);
    private readonly List<NTreasureRoomRelicHolder> _treasureRelicScratch = new List<NTreasureRoomRelicHolder>(8);
    private readonly List<NChoiceSelectionSkipButton> _skipBtnScratch = new List<NChoiceSelectionSkipButton>(4);
    private readonly List<NCardBundle> _bundleScratch = new List<NCardBundle>(8);

    private AutopilotDecisionSurface _surface = AutopilotDecisionSurface.None;
    private AbstractRoom? _snapshotRoom;
    private bool _snapshotInCombat;
    private int _snapshotCombatRound = -1;
    private ulong _snapshotMs;
    private bool _fromTutor;
    private ulong _tutorBoardSig;
    // Merchant view (Shopkeeper vs open item inventory) the current Shop anchors were resolved against.
    private MerchantView _snapshotMerchantView = MerchantView.None;
    private int _activeCount;
    private bool _fontsApplied;
    private float _lastScale = -1f;
    private bool _lastTelemetryVisible;
    private bool _lastTelemetryFromAutopilot;
    private string _lastTelemetrySurface = "None";
    private int _lastTelemetryBadgeCount;

    public AutopilotProbOverlay(Node parent)
    {
        _layer = OverlayHostStack.GetLayerHost(parent, 109, "BotTheSpireAutopilotProbOverlay", OverlayScope.InRunUnderCapstone);
        _layer.Visible = false;

        // Sibling ordering (ZIndex = 0 everywhere) guarantees frames sit behind pills and
        // winner pills sit above runner-up pills without ever escaping OverlayHostStack above
        // BotTheSpireGlobalOverlays or NGame.Transition.
        _framesRoot = new Control
        {
            Name = "FramesRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            ZIndex = 0,
        };
        _framesRoot.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _layer.AddChild(_framesRoot);

        _pillsRoot = new Control
        {
            Name = "PillsRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            ZIndex = 0,
        };
        _pillsRoot.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _layer.AddChild(_pillsRoot);

        _topFontPx = Sts2Theme.ScaledFont(15, 1.0f);
        _runnerFontPx = Sts2Theme.ScaledFont(13, 1.0f);
        _topPillStyle = BuildProbPillStyle(TopPillTint, padH: 10, padV: 3, scale: 1.0f);
        _runnerPillStyle = BuildProbPillStyle(RunnerPillTint, padH: 9, padV: 3, scale: 1.0f);
        _lowWarnPillStyle = BuildProbPillStyle(LowWarnPillTint, padH: 9, padV: 3, scale: 1.0f);
        _topFrameStyle = BuildHighlightFrameStyle(isTop: true, scale: 1.0f);
        _runnerFrameStyle = BuildHighlightFrameStyle(isTop: false, scale: 1.0f);

        for (int i = 0; i < MaxStandardSlots; i++)
        {
            _slots[i] = CreatePooledSlot($"AutopilotHighlightFrame_{i}", $"AutopilotProbBadge_{i}", isTop: i == 0);
        }

        _endTurnSlot = CreatePooledSlot("AutopilotEndTurnFrame", "AutopilotEndTurnBadge", isTop: false);

        for (int i = 0; i < MaxTargetBadges; i++)
        {
            _targetSlots[i] = CreatePooledSlot($"AutopilotTargetFrame_{i}", $"AutopilotTargetBadge_{i}", isTop: i == 0);
        }

        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private BadgeSlot CreatePooledSlot(string frameName, string badgeName, bool isTop)
    {
        Panel frame = new Panel
        {
            Name = frameName,
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            ZIndex = 0,
        };
        frame.AddThemeStyleboxOverride("panel", isTop ? _topFrameStyle : _runnerFrameStyle);
        _framesRoot.AddChild(frame);

        PanelContainer panel = new PanelContainer
        {
            Name = badgeName,
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            ZIndex = 0,
        };
        panel.AddThemeStyleboxOverride("panel", isTop ? _topPillStyle : _runnerPillStyle);

        Label label = new Label
        {
            Name = "PctLabel",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.AddThemeFontSizeOverride("font_size", isTop ? _topFontPx : _runnerFontPx);
        label.AddThemeColorOverride("font_color", isTop ? TopTextColor : RunnerTextColor);
        label.AddThemeColorOverride("font_outline_color", PillTextOutline);
        label.AddThemeConstantOverride("outline_size", 4);

        panel.AddChild(label);
        _pillsRoot.AddChild(panel);

        return new BadgeSlot
        {
            Frame = frame,
            Panel = panel,
            Label = label,
            IsTop = isTop,
            CachedIsTop = isTop,
        };
    }

    private static StyleBoxFlat BuildProbPillStyle(Color bg, int padH, int padV, float scale)
    {
        float s = float.IsFinite(scale) ? Math.Clamp(scale, UiScaleMath.MinScale, UiScaleMath.MaxEffectiveScale) : 1.0f;
        float visualS = MathF.Min(s, 1.55f);
        int borderW = Math.Clamp((int)MathF.Round(2.5f * visualS), 3, 4);
        int radius = Math.Clamp((int)MathF.Round(6f * visualS), 5, 9);
        int shadowSz = Math.Clamp((int)MathF.Round(4f * visualS), 4, 6);

        return new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = PillBlackBorder,
            BorderWidthLeft = borderW,
            BorderWidthTop = borderW,
            BorderWidthRight = borderW,
            BorderWidthBottom = borderW,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
            ShadowColor = PillShadowColor,
            ShadowSize = shadowSz,
            ShadowOffset = new Vector2(0f, 2f),
            AntiAliasing = true,
            AntiAliasingSize = 1.0f,
        };
    }

    private static StyleBoxFlat BuildHighlightFrameStyle(bool isTop, float scale)
    {
        float s = float.IsFinite(scale) ? Math.Clamp(scale, UiScaleMath.MinScale, UiScaleMath.MaxEffectiveScale) : 1.0f;
        int borderW = isTop
            ? Math.Clamp((int)MathF.Round(2.5f * s), 2, 5)
            : Math.Clamp((int)MathF.Round(2.0f * s), 2, 4);
        int radius = isTop
            ? Sts2Theme.ScaledInt(8, s, minPx: 5)
            : Sts2Theme.ScaledInt(7, s, minPx: 4);
        int shadowSz = isTop
            ? Sts2Theme.ScaledInt(6, s, minPx: 4)
            : Sts2Theme.ScaledInt(4, s, minPx: 3);

        return new StyleBoxFlat
        {
            BgColor = isTop ? TopFrameFill : RunnerFrameFill,
            BorderColor = isTop ? TopFrameBorder : RunnerFrameBorder,
            BorderWidthLeft = borderW,
            BorderWidthTop = borderW,
            BorderWidthRight = borderW,
            BorderWidthBottom = borderW,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ShadowColor = isTop ? TopFrameShadow : RunnerFrameShadow,
            ShadowSize = shadowSz,
            ShadowOffset = Vector2.Zero,
            AntiAliasing = true,
            AntiAliasingSize = 1.0f,
        };
    }

    private void OnUiScaleChanged()
    {
        _lastScale = -1f;
        if (_activeCount > 0 && GodotObject.IsInstanceValid(_layer) && _layer.Visible)
        {
            UpdatePositions();
        }
    }

    private static string[] BuildPctTable(string prefix)
    {
        string[] arr = new string[101];
        for (int i = 0; i <= 100; i++)
        {
            arr[i] = prefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
        }
        return arr;
    }

    /// <summary>Returns true if the overlay is already displaying the exact Live Tutor snapshot.</summary>
    public bool IsShowingTutorSnapshot(AutopilotDecisionSurface surface, ulong boardSig)
    {
        return _fromTutor
            && _activeCount > 0
            && _surface == surface
            && _tutorBoardSig == boardSig
            && GodotObject.IsInstanceValid(_layer);
    }

    /// <summary>Clears the overlay ONLY when currently showing Live Tutor highlight boxes (never disturbs BRB Autopilot).</summary>
    public void ClearIfFromTutor()
    {
        if (_fromTutor)
        {
            Clear();
        }
    }

    private static void ResetSlot(BadgeSlot slot)
    {
        slot.Active = false;
        slot.Anchor = null;
        slot.HandHolder = null;
        slot.IsHandCard = false;
        slot.IsEndTurn = false;
        slot.IsLowWarn = false;
        if (GodotObject.IsInstanceValid(slot.Frame))
        {
            slot.Frame.Visible = false;
        }
        if (GodotObject.IsInstanceValid(slot.Panel))
        {
            slot.Panel.Visible = false;
        }
    }

    private static void HideSlotVisuals(BadgeSlot slot)
    {
        if (GodotObject.IsInstanceValid(slot.Frame))
        {
            slot.Frame.Visible = false;
        }
        if (GodotObject.IsInstanceValid(slot.Panel))
        {
            slot.Panel.Visible = false;
        }
    }

    /// <summary>Immediately hides and clears all pooled highlight frames and probability badges.</summary>
    public void Clear()
    {
        bool wasVisible = _lastTelemetryVisible || _activeCount > 0 || (GodotObject.IsInstanceValid(_layer) && _layer.Visible);
        bool wasAutopilotTracked = _lastTelemetryFromAutopilot;
        string prevSurface = _surface != AutopilotDecisionSurface.None ? _surface.ToString() : _lastTelemetrySurface;
        _surface = AutopilotDecisionSurface.None;
        _snapshotRoom = null;
        _snapshotInCombat = false;
        _snapshotCombatRound = -1;
        _fromTutor = false;
        _tutorBoardSig = 0UL;
        _snapshotMerchantView = MerchantView.None;
        _activeCount = 0;
        _combatSnapshotActions.Clear();
        for (int i = 0; i < MaxStandardSlots; i++)
        {
            ResetSlot(_slots[i]);
        }
        ResetSlot(_endTurnSlot);
        for (int i = 0; i < MaxTargetBadges; i++)
        {
            ResetSlot(_targetSlots[i]);
        }
        if (GodotObject.IsInstanceValid(_layer))
        {
            _layer.Visible = false;
        }
        if (wasVisible && wasAutopilotTracked)
        {
            _lastTelemetryVisible = false;
            _lastTelemetryFromAutopilot = false;
            _lastTelemetryBadgeCount = 0;
            _lastTelemetrySurface = "None";
            bool afkActive = AiPartyRun.Current?.IsLocalSeatAfkAutopilot == true;
            BotSreTelemetry.RecordAutopilotBadges(prevSurface, visible: false, badgeCount: 0, afkActive: afkActive);
        }
        else if (wasVisible)
        {
            _lastTelemetryVisible = false;
            _lastTelemetryBadgeCount = 0;
            _lastTelemetrySurface = "None";
        }
    }

    /// <summary>
    /// Updates the live hand-painted highlight frames &amp; decision-% badges from Seat 0's latest SpireNet AFK scoring pass.
    /// No-ops and hides cleanly if <see cref="AiPartyRun.IsLocalSeatAfkAutopilot"/> is false.
    /// </summary>
    public void UpdateDecision(
        AutopilotDecisionSurface surface,
        RunState run,
        IReadOnlyList<LegalAction> actions,
        float[]? actionProbs,
        int seatFilter = -1,
        IReadOnlyList<RestSiteOption>? restOptions = null,
        IReadOnlyList<EventOption>? eventOptions = null,
        IReadOnlyList<RelicModel>? relicOptions = null,
        IReadOnlyList<List<CardModel>>? cardSelectMembers = null)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || !party.IsLocalSeatAfkAutopilot)
        {
            if (!_fromTutor) Clear();
            return;
        }
        if (!TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(ToOcclusionSurfaceKind(surface), CaptureOcclusionSnapshot()))
        {
            if (!_fromTutor) Clear();
            return;
        }

        ApplyDistribution(
            surface,
            run,
            actions,
            actionProbs,
            fromTutor: false,
            tutorBoardSig: 0UL,
            seatFilter: seatFilter,
            restOptions: restOptions,
            eventOptions: eventOptions,
            relicOptions: relicOptions,
            cardSelectMembers: cardSelectMembers);
    }

    /// <summary>
    /// Feeds Live Tutor's already-computed off-thread SpireNet policy distribution into the hand-painted
    /// highlight frames &amp; <c>%</c> badges across all 8 decision surfaces without redundant inference.
    /// Strictly gated by <see cref="MoveBadgeVisibility.ShouldFeedFromTutor"/> so BRB Autopilot always owns
    /// the overlay while AFK and non-tutor/default runs stay 100% clean.
    /// </summary>
    public void UpdateLiveProbabilitiesFromTutor(
        AutopilotDecisionSurface surface,
        RunState run,
        IReadOnlyList<LegalAction> actions,
        float[]? actionProbs,
        ulong boardSig = 0UL,
        int seatFilter = -1,
        IReadOnlyList<RestSiteOption>? restOptions = null,
        IReadOnlyList<EventOption>? eventOptions = null,
        IReadOnlyList<RelicModel>? relicOptions = null,
        IReadOnlyList<List<CardModel>>? cardSelectMembers = null,
        float[]? actionLogits = null)
    {
        bool isAfk = AiPartyRun.Current?.IsLocalSeatAfkAutopilot == true;
        bool isTutor = TutorWhatIfController.IsTutorEffectivelyEnabled;
        bool showTutorBadges = Entry.Config?.ShowTutorMoveBadges == true && !TutorWhatIfController.IsGolfModeActive;
        if (isAfk)
        {
            return;
        }
        if (!MoveBadgeVisibility.ShouldFeedFromTutor(isAfk, isTutor, showTutorBadges))
        {
            ClearIfFromTutor();
            return;
        }
        TutorSurfaceKind? tutorSurf = ToTutorSurfaceKind(surface);
        if (!tutorSurf.HasValue || !TutorWhatIfController.IsSurfaceEnabled(tutorSurf.Value))
        {
            ClearIfFromTutor();
            return;
        }
        if (!TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(ToOcclusionSurfaceKind(surface), CaptureOcclusionSnapshot()))
        {
            ClearIfFromTutor();
            return;
        }

        ApplyDistribution(
            surface,
            run,
            actions,
            actionProbs,
            fromTutor: true,
            tutorBoardSig: boardSig,
            seatFilter: seatFilter,
            restOptions: restOptions,
            eventOptions: eventOptions,
            relicOptions: relicOptions,
            cardSelectMembers: cardSelectMembers,
            actionLogits: actionLogits);
    }

    private void ApplySlotStyleAndText(BadgeSlot slot, bool isTop, bool isLowWarn, int pct, int zRank)
    {
        _ = zRank;
        slot.IsTop = isTop;
        slot.IsLowWarn = isLowWarn;

        bool styleChanged = slot.CachedIsTop != isTop || slot.CachedIsLowWarn != isLowWarn;
        if (styleChanged)
        {
            slot.CachedIsTop = isTop;
            slot.CachedIsLowWarn = isLowWarn;
            slot.Frame.AddThemeStyleboxOverride("panel", isTop ? _topFrameStyle : _runnerFrameStyle);
            StyleBox pillStyle = isTop ? _topPillStyle : (isLowWarn ? _lowWarnPillStyle : _runnerPillStyle);
            slot.Panel.AddThemeStyleboxOverride("panel", pillStyle);
            slot.Label.AddThemeFontSizeOverride("font_size", isTop ? _topFontPx : _runnerFontPx);
            Color textColor = isTop ? TopTextColor : (isLowWarn ? LowWarnTextColor : RunnerTextColor);
            slot.Label.AddThemeColorOverride("font_color", textColor);
            slot.Label.AddThemeColorOverride("font_outline_color", PillTextOutline);
            slot.Label.AddThemeConstantOverride("outline_size", 4);
            Font? f = Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
            if (f != null) slot.Label.AddThemeFontOverride("font", f);
        }

        if (isTop)
        {
            BringToEnd(_framesRoot, slot.Frame);
            BringToEnd(_pillsRoot, slot.Panel);
        }

        if (slot.CachedPct != pct || styleChanged || string.IsNullOrEmpty(slot.Label.Text))
        {
            slot.CachedPct = pct;
            slot.Label.Text = isTop
                ? TopPctStrings[pct]
                : (isLowWarn ? LowWarnPctStrings[pct] : RunnerPctStrings[pct]);
        }
    }

    private static void BringToEnd(Control container, Control child)
    {
        if (!GodotObject.IsInstanceValid(container) || !GodotObject.IsInstanceValid(child) || child.GetParent() != container)
        {
            return;
        }
        int lastIdx = container.GetChildCount() - 1;
        if (lastIdx > 0 && child.GetIndex() != lastIdx)
        {
            container.MoveChild(child, lastIdx);
        }
    }

    /// <summary>Clears the overlay immediately if its active surface is occluded right now (called on NMapScreen Open / SetTravelEnabled(false)).</summary>
    internal void ClearIfOccludedNow()
    {
        if (_activeCount == 0 && (!GodotObject.IsInstanceValid(_layer) || !_layer.Visible)) return;
        if (_surface == AutopilotDecisionSurface.None
            || !TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(ToOcclusionSurfaceKind(_surface), CaptureOcclusionSnapshot()))
        {
            Clear();
        }
    }

    /// <summary>
    /// Builds the single canonical action-group key shared identically by <see cref="AutopilotProbOverlay"/>,
    /// Hover Whisper, and <c>[?]</c> Hint so summed card/option probability and <c>★</c> Rank #1 NEVER disagree
    /// across multi-target cards, duplicate identical copies in hand, or closed-rug Merchant views.
    /// </summary>
    internal static string BuildCanonicalActionGroupKey(
        AutopilotDecisionSurface surface,
        LegalAction a,
        Player? localPlayer,
        bool isShopRugClosed = false)
    {
        switch (surface)
        {
            case AutopilotDecisionSurface.Combat:
                if (a.Verb == Verb.EndTurn) return "END_TURN";
                if (a.Verb == Verb.PlayCard)
                {
                    CardModel? c = a.Source.Card ?? (a.Source.Object as CardModel);
                    if (c != null)
                    {
                        int cost = SafeCardEnergyCost(c);
                        return $"CARD:{c.Id.Entry}:{c.CurrentUpgradeLevel}:{cost}";
                    }
                    return $"CARD_IDX:{a.Source.Index}";
                }
                if (a.Verb == Verb.UsePotion || a.Verb == Verb.DiscardPotion)
                {
                    PotionModel? pot = ResolveActionPotion(a, localPlayer);
                    return pot != null ? $"{a.Verb}:POT:{pot.Id.Entry}" : $"{a.Verb}:IDX:{a.Source.Index}";
                }
                return $"COMBAT:{a.Verb}:{a.Source.Index}";

            case AutopilotDecisionSurface.CardReward:
                if (a.Verb == Verb.PickOfferCard)
                {
                    CardModel? c = a.Source.Card ?? (a.Source.Object as CardModel);
                    if (c != null) return $"REWARD:{c.Id.Entry}:{c.CurrentUpgradeLevel}";
                }
                return $"REWARD:{a.Verb}:{a.Source.Index}";

            case AutopilotDecisionSurface.Map:
                if ((a.Source.MapPoint ?? a.Source.Object as MapPoint) is MapPoint mp)
                {
                    return $"MAP:{mp.coord.col},{mp.coord.row}";
                }
                return $"MAP:{a.Source.Index}";

            case AutopilotDecisionSurface.Campfire:
                return RestSiteTutorAggregationHelper.BuildOptionGroupKey(a.Source.Index, isProceed: a.Verb == Verb.Proceed);

            case AutopilotDecisionSurface.Shop:
                return ShopTutorSyncHelper.BuildCanonicalShopGroupKey(
                    isProceed: a.Verb == Verb.Proceed,
                    isRugClosed: isShopRugClosed,
                    sourceIndex: a.Source.Index,
                    aux: a.Aux,
                    verb: a.Verb.ToString());

            case AutopilotDecisionSurface.CardSelect:
                if (a.Verb == Verb.SelectCard)
                {
                    CardModel? c = a.Source.Card ?? (a.Source.Object as CardModel);
                    if (c != null) return $"CSEL:{c.Id.Entry}:{c.CurrentUpgradeLevel}";
                }
                return $"CSEL:{a.Verb}:{a.Source.Index}";

            case AutopilotDecisionSurface.Bundle:
                return a.Verb == Verb.Skip ? "BUNDLE:SKIP" : $"BUNDLE:{a.Source.Index}";

            case AutopilotDecisionSurface.Reward:
                return TutorSingleTruthHelper.BuildRewardGroupKey(
                    isProceed: a.Verb == Verb.Proceed,
                    rewardTypeName: (a.Source.Object as Reward)?.GetType().Name,
                    sourceIndex: a.Source.Index,
                    fallbackVerb: a.Verb.ToString());

            default:
                return $"{surface}:{a.Verb}:{a.Source.Index}:{a.Aux}";
        }
    }

    private static int SafeCardEnergyCost(CardModel card)
    {
        try
        {
            if (card.EnergyCost != null)
            {
                return card.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All);
            }
        }
        catch { }
        return 0;
    }

    private static Player? ResolveLocalPlayerForSurface(RunState run)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party != null)
        {
            int localSeat = party.LocalSeat;
            if (localSeat >= 0 && localSeat < run.Players.Count) return run.Players[localSeat];
        }
        return LocalContext.GetMe(run) ?? (run.Players.Count > 0 ? run.Players[0] : null);
    }

    private static bool IsCombatActionCurrentlyPlayable(LegalAction act, Player? localPlayer)
    {
        if (act.Verb == Verb.EndTurn) return true;
        if (localPlayer == null) return true;

        if (act.Verb == Verb.PlayCard)
        {
            CardModel? card = act.Source.Card ?? (act.Source.Object as CardModel);
            if (card == null) return false;
            PlayerCombatState? pcs = localPlayer.PlayerCombatState;
            if (pcs == null) return false;
            IReadOnlyList<CardModel> hand = pcs.Hand.Cards;
            bool inHand = false;
            for (int i = 0; i < hand.Count; i++)
            {
                if (ReferenceEquals(hand[i], card))
                {
                    inHand = true;
                    break;
                }
            }
            if (!inHand) return false;
            try
            {
                Creature? target = act.Target.Creature ?? (act.Target.Object as Creature);
                if (target != null && !target.IsAlive) return false;
                return card.CanPlayTargeting(target);
            }
            catch
            {
                return false;
            }
        }

        if (act.Verb == Verb.UsePotion)
        {
            PotionModel? pot = ResolveActionPotion(act, localPlayer);
            if (pot == null || pot.IsQueued) return false;
            try
            {
                if (!localPlayer.CanUseOrRemovePotions || !pot.PassesCustomUsabilityCheck) return false;
                IReadOnlyList<PotionModel?> slots = localPlayer.PotionSlots;
                bool inBelt = false;
                for (int i = 0; i < slots.Count; i++)
                {
                    if (ReferenceEquals(slots[i], pot))
                    {
                        inBelt = true;
                        break;
                    }
                }
                if (!inBelt) return false;
                Creature? target = act.Target.Creature ?? (act.Target.Object as Creature);
                if (target != null && !target.IsAlive) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    private void ApplyDistribution(
        AutopilotDecisionSurface surface,
        RunState run,
        IReadOnlyList<LegalAction> actions,
        float[]? actionProbs,
        bool fromTutor,
        ulong tutorBoardSig,
        int seatFilter,
        IReadOnlyList<RestSiteOption>? restOptions,
        IReadOnlyList<EventOption>? eventOptions,
        IReadOnlyList<RelicModel>? relicOptions,
        IReadOnlyList<List<CardModel>>? cardSelectMembers,
        float[]? actionLogits = null)
    {
        if (run == null || actions == null || actionProbs == null || actions.Count == 0 || actionProbs.Length == 0)
        {
            Clear();
            return;
        }

        EnsureFonts();

        int count = Math.Min(actions.Count, actionProbs.Length);
        if (count > _maskedProbsScratch.Length)
        {
            int newCap = Math.Max(count, _maskedProbsScratch.Length * 2);
            _maskedProbsScratch = new float[newCap];
            _legalMaskScratch = new bool[newCap];
        }

        Player? localPlayer = surface == AutopilotDecisionSurface.Combat ? ResolveLocalPlayerForSurface(run) : null;
        for (int i = 0; i < count; i++)
        {
            LegalAction act = actions[i];
            bool seatOk = seatFilter < 0 || act.Seat == seatFilter;
            _legalMaskScratch[i] = seatOk && (surface != AutopilotDecisionSurface.Combat || IsCombatActionCurrentlyPlayable(act, localPlayer));
        }

        // Strictly mask & renormalize probability mass over currently legal/playable actions so
        // unplayable or stale cards can NEVER steal probability mass from End Turn.
        int legalCount = MoveBadgeVisibility.MaskAndRenormalizeLegalProbs(actionProbs, _legalMaskScratch, count, _maskedProbsScratch);
        if (legalCount == 0)
        {
            Clear();
            return;
        }

        int bestActionRow = -1;
        float bestActionProb = -1f;
        for (int i = 0; i < count; i++)
        {
            if (!_legalMaskScratch[i]) continue;
            float p = _maskedProbsScratch[i];
            if (p > bestActionProb)
            {
                bestActionProb = p;
                bestActionRow = i;
            }
        }

        _globalBestActionMillionths = bestActionRow >= 0
            ? MoveBadgeVisibility.ToProbMillionths(bestActionProb)
            : int.MaxValue;

        _combatSnapshotActions.Clear();
        bool hasCombatEndTurn = false;
        float combatEndTurnProb = 0f;
        int combatOtherPlayableActions = 0;

        bool isCampfireSurface = surface == AutopilotDecisionSurface.Campfire;
        MerchantView liveMerchantView = surface == AutopilotDecisionSurface.Shop ? ReadLiveMerchantView() : MerchantView.None;
        bool isShopRugClosed = surface == AutopilotDecisionSurface.Shop && liveMerchantView == MerchantView.Room;
        float anchoredMass = 0f;
        _agg.Clear();
        _groupInputsScratch.Clear();
        _restCandidatesScratch.Clear();
        for (int i = 0; i < count; i++)
        {
            if (!_legalMaskScratch[i]) continue;
            LegalAction act = actions[i];
            float p = _maskedProbsScratch[i];

            if (surface == AutopilotDecisionSurface.Combat)
            {
                if (act.Verb == Verb.EndTurn)
                {
                    hasCombatEndTurn = true;
                    combatEndTurnProb += p;
                }
                else if (act.Verb == Verb.PlayCard || act.Verb == Verb.UsePotion)
                {
                    combatOtherPlayableActions++;
                    PotionModel? pot = act.Verb == Verb.UsePotion
                        ? ResolveActionPotion(act, localPlayer)
                        : null;
                    _combatSnapshotActions.Add(new CombatActionEntry
                    {
                        Verb = act.Verb,
                        Card = act.Verb == Verb.PlayCard ? act.Source.Card : null,
                        Potion = pot,
                        SourceIndex = act.Source.Index,
                        TargetCreature = act.Target.Creature,
                        Prob = p,
                        IsGlobalBestRow = i == bestActionRow,
                    });
                }
            }

            if (p <= 0f) continue;

            Control? anchor = ResolveAnchor(
                surface,
                act,
                localPlayer,
                restOptions,
                eventOptions,
                relicOptions,
                cardSelectMembers,
                out BadgeAnchorPlacement placement,
                out NHandCardHolder? handHolder);
            if (anchor == null || !GodotObject.IsInstanceValid(anchor)) continue;

            string rawGroupKey = BuildCanonicalActionGroupKey(surface, act, localPlayer, isShopRugClosed);
            bool isHandCard = handHolder != null;
            bool isEndTurn = surface == AutopilotDecisionSurface.Combat && act.Verb == Verb.EndTurn;
            float rowScore = (actionLogits != null && i < actionLogits.Length && float.IsFinite(actionLogits[i]))
                ? actionLogits[i]
                : p;
            long scQ = MoveBadgeVisibility.QuantizeForRanking(rowScore);
            long pQ = MoveBadgeVisibility.QuantizeForRanking(p);
            int existing = -1;
            for (int j = 0; j < _agg.Count; j++)
            {
                if (string.Equals(_agg[j].GroupKey, rawGroupKey, StringComparison.Ordinal)
                    || ReferenceEquals(_agg[j].Anchor, anchor))
                {
                    existing = j;
                    break;
                }
            }
            string effectiveKey = existing >= 0 ? _agg[existing].GroupKey : rawGroupKey;
            anchoredMass += p;
            if (isCampfireSurface)
            {
                bool isProc = act.Verb == Verb.Proceed;
                bool isMend = !isProc
                    && restOptions != null
                    && act.Source.Index >= 0
                    && act.Source.Index < restOptions.Count
                    && restOptions[act.Source.Index] is MendRestSiteOption;
                _restCandidatesScratch.Add(new RestSiteOptionCandidate
                {
                    RowIndex = i,
                    OptionIndex = act.Source.Index,
                    AuxSeat = act.Aux,
                    IsProceed = isProc,
                    Probability = p,
                    RowScore = rowScore,
                    IsMend = isMend,
                });
            }
            else
            {
                _groupInputsScratch.Add(new ActionGroupInput
                {
                    RowIndex = i,
                    GroupKey = effectiveKey,
                    Probability = p,
                    RowScore = rowScore,
                });
            }

            if (existing >= 0)
            {
                AggregatedCandidate cur = _agg[existing];
                cur.Prob = isCampfireSurface
                    ? RestSiteTutorAggregationHelper.MergeDisplayProbability(cur.Prob, p)
                    : cur.Prob + p;
                bool betterRep = scQ > cur.BestRowScoreQ
                    || (scQ == cur.BestRowScoreQ && (pQ > cur.BestRowProbQ || (pQ == cur.BestRowProbQ && i < cur.BestRowIndex)));
                if (betterRep)
                {
                    cur.BestRowIndex = i;
                    cur.BestRowScoreQ = scQ;
                    cur.BestRowProbQ = pQ;
                    cur.Anchor = anchor;
                    cur.Placement = placement;
                    cur.HandHolder = handHolder;
                    cur.IsHandCard = isHandCard;
                }
                else if (handHolder != null && cur.HandHolder == null)
                {
                    cur.HandHolder = handHolder;
                    cur.IsHandCard = true;
                }
                if (isEndTurn) cur.IsEndTurn = true;
                _agg[existing] = cur;
            }
            else
            {
                _agg.Add(new AggregatedCandidate
                {
                    GroupKey = effectiveKey,
                    Anchor = anchor,
                    HandHolder = handHolder,
                    IsHandCard = isHandCard,
                    IsEndTurn = isEndTurn,
                    Placement = placement,
                    Prob = p,
                    BestRowIndex = i,
                    BestRowScoreQ = scQ,
                    BestRowProbQ = pQ,
                });
            }
        }

        if (_agg.Count == 0 && !hasCombatEndTurn)
        {
            Clear();
            return;
        }

        // When Live Tutor is feeding choices (not BRB autopilot needing to click a forced move),
        // never render badges when <= 1 distinct legal choice remains (e.g., forced End Turn with
        // 0 playable cards & 0 usable potions, or Neow's single mandatory "Continue" button).
        int distinctLegalChoices;
        if (surface == AutopilotDecisionSurface.Combat)
        {
            int otherAnchored = 0;
            for (int i = 0; i < _agg.Count; i++)
            {
                if (!_agg[i].IsEndTurn) otherAnchored++;
            }
            distinctLegalChoices = otherAnchored + (hasCombatEndTurn ? 1 : 0);
        }
        else if (surface == AutopilotDecisionSurface.Reward)
        {
            // Count enabled Proceed even when TacticalSanityOverrides zeroes its prob so a lone
            // remaining Gold/Relic/CardReward button alongside Proceed still renders ★ 100%.
            bool hasProceedAction = false;
            for (int i = 0; i < count; i++)
            {
                if (_legalMaskScratch[i] && actions[i].Verb == Verb.Proceed)
                {
                    hasProceedAction = true;
                    break;
                }
            }
            distinctLegalChoices = _agg.Count + (hasProceedAction ? 1 : 0);
        }
        else
        {
            distinctLegalChoices = _agg.Count;
        }

        if (MoveBadgeVisibility.ShouldSuppressForcedSingleChoice(fromTutor, distinctLegalChoices))
        {
            Clear();
            return;
        }

        // Canonical ranking shared identically with TutorWhatIfController (Lean-verified RankActionGroups
        // on exact quantized integers for non-Campfire; RestSiteTutorAggregationHelper Max rule on Campfire).
        List<RankedActionGroup> ranked = TutorSingleTruthHelper.RankCanonicalActionGroups(
            isCampfireSurface,
            _groupInputsScratch,
            isCampfireSurface ? _restCandidatesScratch : null);
        if (ranked.Count == 0)
        {
            Clear();
            return;
        }

        _aggOrderedScratch.Clear();
        for (int k = 0; k < ranked.Count; k++)
        {
            RankedActionGroup rg = ranked[k];
            for (int j = 0; j < _agg.Count; j++)
            {
                if (string.Equals(_agg[j].GroupKey, rg.GroupKey, StringComparison.Ordinal))
                {
                    AggregatedCandidate item = _agg[j];
                    item.Prob = TutorSingleTruthHelper.ResolveOverlayDisplayProbability(
                        isCampfireSurface,
                        rg.TotalProbability,
                        anchoredMass);
                    _aggOrderedScratch.Add(item);
                    break;
                }
            }
        }
        if (_aggOrderedScratch.Count == 0)
        {
            Clear();
            return;
        }
        _agg.Clear();
        for (int k = 0; k < _aggOrderedScratch.Count; k++)
        {
            _agg.Add(_aggOrderedScratch[k]);
        }

        int maxShown = surface == AutopilotDecisionSurface.Reward ? MaxRewardBadges : MaxBadges;
        int placed = 0;
        bool endTurnInMainSlots = false;
        for (int i = 0; i < _agg.Count && placed < maxShown; i++)
        {
            AggregatedCandidate c = _agg[i];
            if (!MoveBadgeVisibility.MeetsDisplayThreshold(placed, c.Prob)) continue;

            BadgeSlot slot = _slots[placed];
            bool isTop = placed == 0;
            int pct = Math.Clamp((int)MathF.Round(c.Prob * 100f), 1, 100);

            slot.Anchor = c.Anchor;
            slot.HandHolder = c.HandHolder;
            slot.IsHandCard = c.IsHandCard;
            slot.IsEndTurn = c.IsEndTurn;
            slot.Placement = c.Placement;
            slot.Active = true;

            ApplySlotStyleAndText(slot, isTop: isTop, isLowWarn: false, pct: pct, zRank: Math.Min(placed, 2));
            if (c.IsEndTurn) endTurnInMainSlots = true;
            placed++;
        }

        for (int i = placed; i < MaxStandardSlots; i++)
        {
            ResetSlot(_slots[i]);
        }

        // In Combat, show End Turn's secondary % pill ONLY when at least one OTHER playable action
        // (card or potion) is both legal and visibly highlighted — NEVER show a low-% warning on a forced End Turn!
        ResetSlot(_endTurnSlot);
        if (surface == AutopilotDecisionSurface.Combat)
        {
            int otherHighlightedActions = placed - (endTurnInMainSlots ? 1 : 0);
            CombatEndTurnBadgeDecision etDecision = MoveBadgeVisibility.DecideCombatEndTurnBadge(
                fromTutor: fromTutor,
                hasEndTurnAction: hasCombatEndTurn,
                endTurnAlreadyInMainSlots: endTurnInMainSlots,
                renormalizedEndTurnProb: combatEndTurnProb,
                otherPlayableActions: combatOtherPlayableActions,
                otherHighlightedActions: otherHighlightedActions);

            if (etDecision.ShowBadge)
            {
                Control? endTurnAnchor = ResolveEndTurnButtonAnchor();
                if (endTurnAnchor != null && GodotObject.IsInstanceValid(endTurnAnchor))
                {
                    _endTurnSlot.Anchor = endTurnAnchor;
                    _endTurnSlot.IsEndTurn = true;
                    _endTurnSlot.Placement = BadgeAnchorPlacement.AboveCenter;
                    _endTurnSlot.Active = true;
                    ApplySlotStyleAndText(_endTurnSlot, isTop: false, isLowWarn: etDecision.IsLowWarn, pct: etDecision.DisplayPct, zRank: 2);
                }
            }
        }

        for (int i = 0; i < MaxTargetBadges; i++)
        {
            ResetSlot(_targetSlots[i]);
        }

        _activeCount = placed + (_endTurnSlot.Active ? 1 : 0);
        if (_activeCount == 0)
        {
            Clear();
            return;
        }

        _surface = surface;
        _snapshotRoom = run.CurrentRoom;
        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = cm != null && cm.IsInProgress ? cm.DebugOnlyGetState() : null;
        _snapshotInCombat = cs != null;
        _snapshotCombatRound = cs?.RoundNumber ?? -1;
        _snapshotMs = Time.GetTicksMsec();
        _fromTutor = fromTutor;
        _tutorBoardSig = fromTutor ? tutorBoardSig : 0UL;
        // Stamp the view the anchors above were just resolved against (same frame, same nodes as ResolveShopAnchor).
        _snapshotMerchantView = liveMerchantView;

        if (!TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(ToOcclusionSurfaceKind(surface), CaptureOcclusionSnapshot()))
        {
            Clear();
            return;
        }

        _layer.Visible = true;
        UpdatePositions();
    }

    /// <summary>Per-frame zero-GC position tracking and strict AFK / Live Tutor / room / turn visibility guard.</summary>
    public void Tick()
    {
        if (!GodotObject.IsInstanceValid(_layer)) return;

        AiPartyRun? party = AiPartyRun.Current;
        RunManager? rm = RunManager.Instance;
        bool isAfk = party != null && party.IsLocalSeatAfkAutopilot;
        bool isTutor = TutorWhatIfController.IsTutorEffectivelyEnabled;
        bool showTutorBadges = Entry.Config?.ShowTutorMoveBadges == true && !TutorWhatIfController.IsGolfModeActive;
        bool shouldShow = MoveBadgeVisibility.ShouldShow(isAfk, isTutor, showTutorBadges);

        RunState? run = party?.Run ?? (rm != null && rm.IsInProgress ? rm.State : null);

        // Enforce strict ownership transitions:
        // - If overall visibility condition is false -> clear immediately (preserves AUTOPILOT_BADGES_LIFECYCLE <= 16ms!).
        // - If AFK just turned OFF while displaying AFK badges -> clear stale AFK badges immediately so Tutor can take over cleanly.
        // - If AFK just turned ON while displaying Tutor badges -> clear stale Tutor badges so AFK owns the overlay.
        bool modeMismatch = (_fromTutor && isAfk) || (!_fromTutor && !isAfk);
        bool tutorSurfaceDisabled = _fromTutor && !isAfk
            && (!ToTutorSurfaceKind(_surface).HasValue
                || !TutorWhatIfController.IsSurfaceEnabled(ToTutorSurfaceKind(_surface)!.Value));

        if (!shouldShow
            || modeMismatch
            || tutorSurfaceDisabled
            || rm == null
            || !rm.IsInProgress
            || run == null
            || run.IsGameOver
            || _activeCount == 0
            || _surface == AutopilotDecisionSurface.None)
        {
            if (_layer.Visible || _activeCount > 0)
            {
                Clear();
            }
            return;
        }

        // Only expire AFK decisions on TTL; Live Tutor boxes persist while the human thinks on a live surface.
        if (!_fromTutor)
        {
            ulong now = Time.GetTicksMsec();
            if (now >= _snapshotMs + AutopilotDecisionTtlMs)
            {
                Clear();
                return;
            }
        }

        if (!ReferenceEquals(run.CurrentRoom, _snapshotRoom))
        {
            Clear();
            return;
        }

        if (!IsSurfaceStillLive(_surface, party, run))
        {
            Clear();
            return;
        }

        // Consumed/emptied potion slots remain valid visible NPotionHolder controls; drop the
        // stale pre-consumption combat snapshot immediately so a ★ % pill never lingers on an empty slot (#71).
        if (_surface == AutopilotDecisionSurface.Combat && HasEmptyPotionHolderAnchor())
        {
            Clear();
            return;
        }

        // Shop anchors are frozen at paint time: a Shopkeeper box painted with the inventory closed is logically
        // invalid once NMerchantInventory.IsOpen flips (and slot boxes are invalid once it closes). Drop them this
        // frame and let Live Tutor re-anchor its cached ranking onto the live view immediately (no inference).
        if (_surface == AutopilotDecisionSurface.Shop
            && ShopTutorSyncHelper.IsPaintedViewStale(_snapshotMerchantView, ReadLiveMerchantView()))
        {
            bool wasTutor = _fromTutor;
            Clear();
            if (wasTutor) TutorWhatIfController.Instance?.OnMerchantViewChanged();
            return;
        }

        UpdatePositions();
    }

    internal static TutorOverlaySurfaceKind ToOcclusionSurfaceKind(AutopilotDecisionSurface surface) => surface switch
    {
        AutopilotDecisionSurface.Combat => TutorOverlaySurfaceKind.Combat,
        AutopilotDecisionSurface.CardReward => TutorOverlaySurfaceKind.CardReward,
        AutopilotDecisionSurface.Shop => TutorOverlaySurfaceKind.Shop,
        AutopilotDecisionSurface.Campfire => TutorOverlaySurfaceKind.Campfire,
        AutopilotDecisionSurface.Event => TutorOverlaySurfaceKind.Event,
        AutopilotDecisionSurface.Map => TutorOverlaySurfaceKind.Map,
        AutopilotDecisionSurface.Relic => TutorOverlaySurfaceKind.Relic,
        AutopilotDecisionSurface.CardSelect => TutorOverlaySurfaceKind.CardSelect,
        AutopilotDecisionSurface.Bundle => TutorOverlaySurfaceKind.Bundle,
        AutopilotDecisionSurface.Reward => TutorOverlaySurfaceKind.Reward,
        _ => TutorOverlaySurfaceKind.None,
    };

    public static TutorSurfaceKind? ToTutorSurfaceKind(AutopilotDecisionSurface surface) =>
        TutorSurfacePreferences.FromOverlaySurfaceKind(ToOcclusionSurfaceKind(surface));

    /// <summary>
    /// Reads STS2's live screen and occlusion state once on the main thread so both
    /// <see cref="TutorWhatIfController"/> and <see cref="AutopilotProbOverlay"/> always evaluate
    /// the exact same snapshot through <see cref="TutorOverlayOcclusionHelper"/>.
    /// </summary>
    internal static TutorOverlayOcclusionSnapshot CaptureOcclusionSnapshot()
    {
        CombatManager? cm = CombatManager.Instance;
        bool isInCombat = cm != null && cm.IsInProgress;

        NMapScreen? map = NMapScreen.Instance;
        bool mapValid = map != null && GodotObject.IsInstanceValid(map);
        bool isMapOpen = mapValid && map!.IsOpen;
        bool isMapTravelEnabled = isMapOpen && map!.IsTravelEnabled;
        bool isMapTraveling = isMapOpen && map!.IsTraveling;

        NCapstoneContainer? cap = NCapstoneContainer.Instance;
        bool isCapstoneOpen = cap != null && GodotObject.IsInstanceValid(cap) && cap.InUse;

        NGame? ng = NGame.Instance;
        bool isInspectOverlayOpen = ng != null && GodotObject.IsInstanceValid(ng)
            && ((ng.InspectCardScreen != null && GodotObject.IsInstanceValid(ng.InspectCardScreen) && ng.InspectCardScreen.IsVisibleInTree())
                || (ng.InspectRelicScreen != null && GodotObject.IsInstanceValid(ng.InspectRelicScreen) && ng.InspectRelicScreen.IsVisibleInTree()));

        NOverlayStack? stack = NOverlayStack.Instance;
        IOverlayScreen? top = (stack != null && GodotObject.IsInstanceValid(stack)) ? stack.Peek() : null;
        bool hasBlockingOverlay = top != null;

        NPlayerHand? hand = NPlayerHand.Instance;
        bool isHandInCardSelection = hand != null && GodotObject.IsInstanceValid(hand) && hand.IsInCardSelection;

        bool isCardRewardTop = top is NCardRewardSelectionScreen crs && GodotObject.IsInstanceValid(crs);
        bool isBundleTop = top is NChooseABundleSelectionScreen bs
            && GodotObject.IsInstanceValid(bs)
            && bs._completionSource != null
            && !bs._completionSource.Task.IsCompleted;
        bool isCardSelectTop = IsCardSelectOverlay(top);
        bool isChooseRelicTop = top is NChooseARelicSelection chooseRelic
            && GodotObject.IsInstanceValid(chooseRelic)
            && chooseRelic._completionSource != null
            && !chooseRelic._completionSource.Task.IsCompleted;
        bool isRewardsTop = top is NRewardsScreen rs && GodotObject.IsInstanceValid(rs);
        bool isTerminalRewardsTop = isRewardsTop && ((NRewardsScreen)top!)._isTerminal;

        NTreasureRoom? ntr = (NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance))
            ? NRun.Instance.TreasureRoom
            : null;
        bool isTreasureRelicOpen = ntr != null && GodotObject.IsInstanceValid(ntr) && ntr._isRelicCollectionOpen;

        return new TutorOverlayOcclusionSnapshot
        {
            IsInCombat = isInCombat,
            IsMapOpen = isMapOpen,
            IsMapTravelEnabled = isMapTravelEnabled,
            IsMapTraveling = isMapTraveling,
            IsCapstoneOpen = isCapstoneOpen,
            IsInspectOverlayOpen = isInspectOverlayOpen,
            HasBlockingOverlay = hasBlockingOverlay,
            IsHandInCardSelection = isHandInCardSelection,
            IsCardRewardTop = isCardRewardTop,
            IsBundleTop = isBundleTop,
            IsCardSelectTop = isCardSelectTop,
            IsChooseRelicTop = isChooseRelicTop,
            IsRewardsTop = isRewardsTop,
            IsTerminalRewardsTop = isTerminalRewardsTop,
            IsTreasureRelicCollectionOpen = isTreasureRelicOpen,
        };
    }

    private static bool IsCardSelectOverlay(IOverlayScreen? top)
    {
        return top switch
        {
            NChooseACardSelectionScreen ccs when GodotObject.IsInstanceValid(ccs) =>
                ccs._completionSource != null && !ccs._completionSource.Task.IsCompleted,
            NSimpleCardSelectScreen s when GodotObject.IsInstanceValid(s) => true,
            NCombatPileCardSelectScreen s when GodotObject.IsInstanceValid(s) => true,
            NDeckUpgradeSelectScreen s when GodotObject.IsInstanceValid(s) => true,
            NDeckTransformSelectScreen s when GodotObject.IsInstanceValid(s) => true,
            NDeckEnchantSelectScreen s when GodotObject.IsInstanceValid(s) => true,
            NDeckCardSelectScreen s when GodotObject.IsInstanceValid(s) => true,
            _ => false,
        };
    }

    private bool IsSurfaceStillLive(AutopilotDecisionSurface surface, AiPartyRun? party, RunState run)
    {
        TutorOverlayOcclusionSnapshot occ = CaptureOcclusionSnapshot();
        if (!TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(ToOcclusionSurfaceKind(surface), occ))
        {
            return false;
        }

        switch (surface)
        {
            case AutopilotDecisionSurface.Combat:
            {
                CombatManager? cm = CombatManager.Instance;
                if (cm == null || !cm.IsInProgress) return false;
                CombatState? cs = cm.DebugOnlyGetState();
                if (cs == null || cs.CurrentSide != CombatSide.Player || cs.RoundNumber != _snapshotCombatRound) return false;
                Player? localPlayer = null;
                if (party != null)
                {
                    int localSeat = party.LocalSeat;
                    if (localSeat >= 0 && localSeat < run.Players.Count) localPlayer = run.Players[localSeat];
                }
                else
                {
                    localPlayer = LocalContext.GetMe(run) ?? (run.Players.Count > 0 ? run.Players[0] : null);
                }
                if (localPlayer != null && cm.IsPlayerReadyToEndTurn(localPlayer)) return false;
                return true;
            }
            case AutopilotDecisionSurface.Shop:
                return run.CurrentRoom is MerchantRoom
                    || (NRun.Instance?.EventRoom != null && GodotObject.IsInstanceValid(NRun.Instance.EventRoom) && NRun.Instance.EventRoom.CustomEventNode is NFakeMerchant);
            case AutopilotDecisionSurface.Campfire:
                return run.CurrentRoom is RestSiteRoom;
            case AutopilotDecisionSurface.Event:
                return run.CurrentRoom is EventRoom;
            case AutopilotDecisionSurface.Relic:
                return occ.IsChooseRelicTop || run.CurrentRoom is TreasureRoom;
            case AutopilotDecisionSurface.CardReward:
            case AutopilotDecisionSurface.Map:
            case AutopilotDecisionSurface.CardSelect:
            case AutopilotDecisionSurface.Bundle:
            case AutopilotDecisionSurface.Reward:
                return true;
            default:
                return false;
        }
    }

    private void ApplySlotFont(BadgeSlot slot, Font? bold, Font? body)
    {
        if (!GodotObject.IsInstanceValid(slot.Label)) return;
        Font? f = bold ?? body;
        if (f != null)
        {
            slot.Label.AddThemeFontOverride("font", f);
        }
    }

    private void EnsureFonts()
    {
        if (_fontsApplied) return;
        Font? bold = Sts2Theme.BoldFont;
        Font? body = Sts2Theme.BodyFont;
        if (bold == null && body == null) return;
        _fontsApplied = true;
        for (int i = 0; i < MaxStandardSlots; i++)
        {
            ApplySlotFont(_slots[i], bold, body);
        }
        ApplySlotFont(_endTurnSlot, bold, body);
        for (int i = 0; i < MaxTargetBadges; i++)
        {
            ApplySlotFont(_targetSlots[i], bold, body);
        }
    }

    private void RefreshSlotScale(BadgeSlot slot)
    {
        bool isTop = slot.IsTop;
        if (GodotObject.IsInstanceValid(slot.Frame))
        {
            slot.Frame.AddThemeStyleboxOverride("panel", isTop ? _topFrameStyle : _runnerFrameStyle);
        }
        if (GodotObject.IsInstanceValid(slot.Panel))
        {
            StyleBox pillStyle = isTop ? _topPillStyle : (slot.IsLowWarn ? _lowWarnPillStyle : _runnerPillStyle);
            slot.Panel.AddThemeStyleboxOverride("panel", pillStyle);
        }
        if (GodotObject.IsInstanceValid(slot.Label))
        {
            slot.Label.AddThemeFontSizeOverride("font_size", isTop ? _topFontPx : _runnerFontPx);
        }
    }

    private static NHandCardHolder? DetectHoveredHandHolder()
    {
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand == null || !GodotObject.IsInstanceValid(hand)) return null;

        if (hand.FocusedHolder is NHandCardHolder focused && GodotObject.IsInstanceValid(focused) && focused.IsVisibleInTree())
        {
            return focused;
        }

        IReadOnlyList<NHandCardHolder>? holders = hand.ActiveHolders;
        if (holders != null)
        {
            for (int i = 0; i < holders.Count; i++)
            {
                NHandCardHolder h = holders[i];
                if (h != null && GodotObject.IsInstanceValid(h) && h.IsVisibleInTree() && (h._isHovered || h._isFocused))
                {
                    return h;
                }
            }
        }
        return null;
    }

    private bool TryDetectAimedCombatSource(out CardModel? aimedCard, out PotionModel? aimedPotion)
    {
        aimedCard = null;
        aimedPotion = null;

        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand != null && GodotObject.IsInstanceValid(hand)
            && hand.InCardPlay
            && hand._currentCardPlay != null
            && GodotObject.IsInstanceValid(hand._currentCardPlay)
            && hand._currentCardPlay.Card is CardModel card)
        {
            aimedCard = card;
            return true;
        }

        NTargetManager? tm = NTargetManager.Instance;
        if (tm != null && GodotObject.IsInstanceValid(tm) && tm.IsInSelection)
        {
            PotionModel? targetedPot = TryFindTargetedPotion();
            if (targetedPot != null)
            {
                aimedPotion = targetedPot;
                return true;
            }
        }

        return false;
    }

    private PotionModel? TryFindTargetedPotion()
    {
        NRun? nrun = NRun.Instance;
        if (nrun == null || !GodotObject.IsInstanceValid(nrun)) return null;

        NPotionContainer? potContainer = nrun.GlobalUi?.TopBar?.PotionContainer;
        if (potContainer == null || !GodotObject.IsInstanceValid(potContainer)) return null;

#if STS2_V0111
        Node? container = potContainer._potionHolders;
        if (container == null || !GodotObject.IsInstanceValid(container)) return null;
        _potionHolderScratch.Clear();
        CollectControls(container, _potionHolderScratch);
        IReadOnlyList<NPotionHolder> holders = _potionHolderScratch;
#else
        IReadOnlyList<NPotionHolder>? holders = potContainer.Holders;
        if (holders == null) return null;
#endif
        PotionModel? popupFallback = null;
        for (int i = 0; i < holders.Count; i++)
        {
            NPotionHolder h = holders[i];
            if (h == null || !GodotObject.IsInstanceValid(h) || !h.HasPotion) continue;
            PotionModel? model = h.Potion?.Model;
            if (model == null) continue;
            if (h._potionTargeting)
            {
                return model;
            }
            if (popupFallback == null && h._popup != null && GodotObject.IsInstanceValid(h._popup))
            {
                popupFallback = model;
            }
        }
        return popupFallback;
    }

    private int TryRenderAimedEnemyTargets(Vector2 vpSize, float scale, float framePad, float margin)
    {
        if (_surface != AutopilotDecisionSurface.Combat || _combatSnapshotActions.Count == 0)
        {
            return 0;
        }
        if (!TryDetectAimedCombatSource(out CardModel? aimedCard, out PotionModel? aimedPotion))
        {
            return 0;
        }

        NCombatRoom? combatRoom = NCombatRoom.Instance;
        if (combatRoom == null || !GodotObject.IsInstanceValid(combatRoom))
        {
            return 0;
        }

        _targetAgg.Clear();

        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < _combatSnapshotActions.Count; i++)
            {
                CombatActionEntry entry = _combatSnapshotActions[i];
                if (entry.TargetCreature == null || !entry.TargetCreature.IsAlive) continue;

                bool match = false;
                if (aimedCard != null && entry.Verb == Verb.PlayCard && entry.Card != null)
                {
                    match = pass == 0
                        ? ReferenceEquals(entry.Card, aimedCard)
                        : (entry.Card.Id.Entry == aimedCard.Id.Entry
                            && entry.Card.CurrentUpgradeLevel == aimedCard.CurrentUpgradeLevel);
                }
                else if (aimedPotion != null && entry.Verb == Verb.UsePotion && entry.Potion != null)
                {
                    match = pass == 0
                        ? ReferenceEquals(entry.Potion, aimedPotion)
                        : entry.Potion.Id.Entry == aimedPotion.Id.Entry;
                }
                if (!match) continue;

                NCreature? creatureNode = combatRoom.GetCreatureNode(entry.TargetCreature);
                Control? hitbox = (creatureNode != null && GodotObject.IsInstanceValid(creatureNode))
                    ? (creatureNode.Hitbox != null && GodotObject.IsInstanceValid(creatureNode.Hitbox) ? creatureNode.Hitbox : creatureNode)
                    : null;
                if (hitbox == null || !hitbox.IsVisibleInTree()) continue;

                // Honest UNCONDITIONAL joint probability P(card, target) across ALL legal moves this turn.
                float p = float.IsFinite(entry.Prob) && entry.Prob > 0f ? entry.Prob : 0f;

                int existing = -1;
                for (int j = 0; j < _targetAgg.Count; j++)
                {
                    if (ReferenceEquals(_targetAgg[j].Enemy, entry.TargetCreature))
                    {
                        existing = j;
                        break;
                    }
                }
                if (existing >= 0)
                {
                    TargetCandidate cur = _targetAgg[existing];
                    cur.Prob += p;
                    if (entry.IsGlobalBestRow) cur.HasGlobalBestRow = true;
                    _targetAgg[existing] = cur;
                }
                else
                {
                    _targetAgg.Add(new TargetCandidate
                    {
                        Enemy = entry.TargetCreature,
                        Hitbox = hitbox,
                        Prob = p,
                        HasGlobalBestRow = entry.IsGlobalBestRow,
                    });
                }
            }
            if (_targetAgg.Count > 0) break;
        }

        if (_targetAgg.Count == 0)
        {
            return 0;
        }

        // Conditional enemy-target normalization (#106 / BTS-D6BQYE):
        // Feed raw joint target probs (scaled to 0..10000 bps) into Lean-verified
        // TutorSemanticsPolicy.NormalizeTargetPercents + SelectGoldTargetIndex so enemy target
        // pills ALWAYS sum to exact 100% with a unique Gold ★ top target winner.
        var rawTargetProbs = new float[_targetAgg.Count];
        for (int i = 0; i < _targetAgg.Count; i++)
        {
            rawTargetProbs[i] = _targetAgg[i].Prob;
        }
        TutorSemanticsPolicy.NormalizeAimedTargetProbs(
            rawTargetProbs,
            out int[] targetWeightsBps,
            out int[] condPercents,
            out int? goldTargetIdx);

        // Sort descending by (conditional %, raw weight bps, lower original index) so slot 0 is Gold ★.
        var targetOrder = new int[_targetAgg.Count];
        for (int i = 0; i < targetOrder.Length; i++) targetOrder[i] = i;
        for (int i = 1; i < targetOrder.Length; i++)
        {
            int cur = targetOrder[i];
            int j = i - 1;
            while (j >= 0)
            {
                int prev = targetOrder[j];
                bool curBetter = condPercents[cur] > condPercents[prev]
                    || (condPercents[cur] == condPercents[prev] && targetWeightsBps[cur] > targetWeightsBps[prev])
                    || (condPercents[cur] == condPercents[prev] && targetWeightsBps[cur] == targetWeightsBps[prev] && cur < prev);
                if (!curBetter) break;
                targetOrder[j + 1] = prev;
                j--;
            }
            targetOrder[j + 1] = cur;
        }

        // Hide hand-card / potion / End Turn badges so player eyes go straight to enemy target boxes
        for (int i = 0; i < MaxStandardSlots; i++)
        {
            HideSlotVisuals(_slots[i]);
        }
        HideSlotVisuals(_endTurnSlot);

        int shown = 0;
        for (int i = 0; i < targetOrder.Length && shown < MaxTargetBadges; i++)
        {
            int origIdx = targetOrder[i];
            TargetCandidate tc = _targetAgg[origIdx];
            bool isTop = goldTargetIdx.HasValue && goldTargetIdx.Value == origIdx;
            int displayPct = condPercents[origIdx];
            bool isLowWarn = !isTop && displayPct < 12;

            BadgeSlot tSlot = _targetSlots[shown];
            tSlot.Anchor = tc.Hitbox;
            tSlot.Placement = BadgeAnchorPlacement.EnemyTargetTopRight;
            tSlot.IsHandCard = false;
            tSlot.HandHolder = null;
            tSlot.Active = true;
            ApplySlotStyleAndText(tSlot, isTop: isTop, isLowWarn: isLowWarn, pct: displayPct, zRank: Math.Min(shown, 2));

            // Keep every legal enemy target pill visible so conditional percentages sum to 100%;
            // omit hitbox frame only on crimson low-% runner-ups.
            if (PositionStandardSlot(tSlot, vpSize, scale, framePad, margin, showFrame: !isLowWarn))
            {
                shown++;
            }
        }

        for (int i = shown; i < MaxTargetBadges; i++)
        {
            HideSlotVisuals(_targetSlots[i]);
        }

        return shown;
    }

    private bool HasEmptyPotionHolderAnchor()
    {
        for (int i = 0; i < MaxStandardSlots; i++)
        {
            BadgeSlot slot = _slots[i];
            if (slot.Active && slot.Anchor is NPotionHolder ph && GodotObject.IsInstanceValid(ph)
                && (!ph.HasPotion || ph.Potion?.Model == null))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsAnchorVisuallyPresent(Control? ctrl, Rect2 rect, Vector2 vp)
    {
        if (ctrl == null || !GodotObject.IsInstanceValid(ctrl) || !ctrl.IsVisibleInTree())
        {
            return false;
        }

        if (ctrl is NPotionHolder ph && (!ph.HasPotion || ph.Potion?.Model == null))
        {
            return false;
        }

        if (!float.IsFinite(rect.Position.X) || !float.IsFinite(rect.Position.Y)
            || !float.IsFinite(rect.Size.X) || !float.IsFinite(rect.Size.Y)
            || rect.Size.X < 28f || rect.Size.Y < 24f)
        {
            return false;
        }

        if (rect.Position.Y > vp.Y - 24f || rect.End.Y < 16f
            || rect.Position.X > vp.X - 16f || rect.End.X < 16f)
        {
            return false;
        }

        float alpha = 1f;
        Node? cur = ctrl;
        int depth = 0;
        while (cur != null && depth < 16)
        {
            if (cur is CanvasItem ci)
            {
                alpha *= ci.Modulate.A;
                if (alpha <= 0.25f) return false;
            }
            cur = cur.GetParent();
            depth++;
        }
        return true;
    }

    private bool PositionStandardSlot(BadgeSlot slot, Vector2 vpSize, float scale, float framePad, float margin, bool showFrame)
    {
        if (!slot.Active || slot.Anchor == null || !GodotObject.IsInstanceValid(slot.Anchor) || !slot.Anchor.IsVisibleInTree())
        {
            HideSlotVisuals(slot);
            return false;
        }

        Rect2 rect = ScreenRect(slot.Anchor);
        if (!IsAnchorVisuallyPresent(slot.Anchor, rect, vpSize))
        {
            HideSlotVisuals(slot);
            return false;
        }

        float fx = Math.Clamp(rect.Position.X - framePad, 2f, Math.Max(2f, vpSize.X - 12f));
        float fy = Math.Clamp(rect.Position.Y - framePad, 2f, Math.Max(2f, vpSize.Y - 12f));
        float fEndX = Math.Clamp(rect.End.X + framePad, fx + 10f, vpSize.X - 2f);
        float fEndY = Math.Clamp(rect.End.Y + framePad, fy + 10f, vpSize.Y - 2f);
        Rect2 frameRect = new Rect2(fx, fy, fEndX - fx, fEndY - fy);

        if (showFrame)
        {
            slot.Frame.Position = frameRect.Position;
            slot.Frame.Size = frameRect.Size;
            slot.Frame.Visible = true;
        }
        else
        {
            slot.Frame.Visible = false;
        }

        slot.Panel.Visible = true;
        Vector2 badgeSize = slot.Panel.GetCombinedMinimumSize();
        if (badgeSize.X < 28f) badgeSize.X = slot.IsTop ? 68f * scale : 48f * scale;
        if (badgeSize.Y < 18f) badgeSize.Y = slot.IsTop ? 26f * scale : 22f * scale;

        (float x, float y) = MoveBadgeVisibility.ComputeStandardPillPosition(
            slot.Placement,
            frameRect.Position.X,
            frameRect.Position.Y,
            frameRect.Size.X,
            frameRect.Size.Y,
            badgeSize.X,
            badgeSize.Y,
            vpSize.X,
            vpSize.Y,
            scale,
            margin);

        slot.Panel.Position = new Vector2(x, y);
        slot.Panel.Size = badgeSize;
        return true;
    }

    private bool PositionCombatHandSlot(
        BadgeSlot slot,
        NHandCardHolder? hoveredHolder,
        bool whisperVisible,
        Vector2 vpSize,
        float scale,
        float margin)
    {
        // Fanned combat hand cards NEVER draw axis-aligned full-card rectangles (zero overlap across rotated cards!)
        slot.Frame.Visible = false;

        if (!slot.Active || slot.Anchor == null || !GodotObject.IsInstanceValid(slot.Anchor) || !slot.Anchor.IsVisibleInTree())
        {
            slot.Panel.Visible = false;
            return false;
        }

        // Hover-tooltip clearance: when ANY hand card is hovered/focused, immediately hide ALL non-hovered
        // combat hand pills so the zoomed card and its side keyword tooltips (Block/Forge/Stars/etc.) are 100% unobstructed.
        if (hoveredHolder != null)
        {
            bool isThisHovered = slot.HandHolder != null && ReferenceEquals(slot.HandHolder, hoveredHolder);
            if (!isThisHovered || whisperVisible)
            {
                slot.Panel.Visible = false;
                return false;
            }
        }

        Rect2 rect = ScreenRect(slot.Anchor);
        if (!IsAnchorVisuallyPresent(slot.Anchor, rect, vpSize))
        {
            slot.Panel.Visible = false;
            return false;
        }

        slot.Panel.Visible = true;
        Vector2 badgeSize = slot.Panel.GetCombinedMinimumSize();
        if (badgeSize.X < 28f) badgeSize.X = slot.IsTop ? 68f * scale : 48f * scale;
        if (badgeSize.Y < 18f) badgeSize.Y = slot.IsTop ? 26f * scale : 22f * scale;

        float x = rect.Position.X + (rect.Size.X - badgeSize.X) * 0.5f;
        // Lift pill cleanly ABOVE the 1 / 2 / 3 card hotkey number (~24px * scale above card top-center)
        float y = hoveredHolder != null
            ? (rect.Position.Y - badgeSize.Y - 10f * scale)
            : (rect.Position.Y - badgeSize.Y - 24f * scale);

        // If STS2's live hotkey index label (1 / 2 / 3) is visible above this card, guarantee clearance above it too
        if (hoveredHolder == null && slot.HandHolder != null && GodotObject.IsInstanceValid(slot.HandHolder))
        {
            Control? hotkeyLbl = slot.HandHolder._handIndexLabel;
            if (hotkeyLbl != null && GodotObject.IsInstanceValid(hotkeyLbl) && hotkeyLbl.IsVisibleInTree())
            {
                Rect2 hkRect = ScreenRect(hotkeyLbl);
                if (hkRect.Size.Y >= 4f)
                {
                    float aboveHotkeyY = hkRect.Position.Y - badgeSize.Y - 4f * scale;
                    if (aboveHotkeyY < y) y = aboveHotkeyY;
                }
            }
        }

        x = Math.Clamp(x, margin, Math.Max(margin, vpSize.X - badgeSize.X - margin));
        y = Math.Clamp(y, margin, Math.Max(margin, vpSize.Y - badgeSize.Y - margin));

        slot.Panel.Position = new Vector2(x, y);
        slot.Panel.Size = badgeSize;
        return true;
    }

    private void UpdatePositions()
    {
        if (!GodotObject.IsInstanceValid(_layer)) return;
        if (_surface == AutopilotDecisionSurface.None
            || !TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(ToOcclusionSurfaceKind(_surface), CaptureOcclusionSnapshot()))
        {
            _layer.Visible = false;
            return;
        }
        Viewport? vp = _layer.GetViewport();
        if (vp == null) return;
        Vector2 vpSize = vp.GetVisibleRect().Size;
        if (vpSize.X < 100f || vpSize.Y < 100f) return;

        float scale = Sts2Theme.GetEffectiveUiScale(vpSize, Entry.Config);
        if (MathF.Abs(scale - _lastScale) > 0.01f)
        {
            _lastScale = scale;
            _topFontPx = Sts2Theme.ScaledFont(15, scale);
            _runnerFontPx = Sts2Theme.ScaledFont(13, scale);
            _topPillStyle = BuildProbPillStyle(
                TopPillTint,
                padH: Sts2Theme.ScaledInt(10, scale, 8),
                padV: Sts2Theme.ScaledInt(3, scale, 2),
                scale: scale);
            _runnerPillStyle = BuildProbPillStyle(
                RunnerPillTint,
                padH: Sts2Theme.ScaledInt(9, scale, 7),
                padV: Sts2Theme.ScaledInt(3, scale, 2),
                scale: scale);
            _lowWarnPillStyle = BuildProbPillStyle(
                LowWarnPillTint,
                padH: Sts2Theme.ScaledInt(9, scale, 7),
                padV: Sts2Theme.ScaledInt(3, scale, 2),
                scale: scale);
            _topFrameStyle = BuildHighlightFrameStyle(isTop: true, scale: scale);
            _runnerFrameStyle = BuildHighlightFrameStyle(isTop: false, scale: scale);

            for (int i = 0; i < MaxStandardSlots; i++) RefreshSlotScale(_slots[i]);
            RefreshSlotScale(_endTurnSlot);
            for (int i = 0; i < MaxTargetBadges; i++) RefreshSlotScale(_targetSlots[i]);
        }

        float framePad = MathF.Round(3f * scale);
        float margin = 6f * scale;
        int visibleAny = 0;

        // Priority 1 (Combat only): If aiming a targeted card or targeted potion, highlight living enemy targets directly!
        int targetVisible = TryRenderAimedEnemyTargets(vpSize, scale, framePad, margin);
        if (targetVisible > 0)
        {
            visibleAny = targetVisible;
        }
        else
        {
            // Hide any stale enemy target boxes
            for (int i = 0; i < MaxTargetBadges; i++)
            {
                HideSlotVisuals(_targetSlots[i]);
            }

            NHandCardHolder? hoveredHolder = (_surface == AutopilotDecisionSurface.Combat || _surface == AutopilotDecisionSurface.CardSelect)
                ? DetectHoveredHandHolder()
                : null;
            bool whisperVisible = hoveredHolder != null && Entry.TutorWhisper?.IsVisible == true;

            bool anyOtherCombatAnchorAlive = false;
            for (int i = 0; i < MaxStandardSlots; i++)
            {
                BadgeSlot slot = _slots[i];
                if (slot.IsHandCard)
                {
                    if (PositionCombatHandSlot(slot, hoveredHolder, whisperVisible, vpSize, scale, margin))
                    {
                        visibleAny++;
                        if (!slot.IsEndTurn) anyOtherCombatAnchorAlive = true;
                    }
                    else if (hoveredHolder != null
                        && slot.Active
                        && !slot.IsEndTurn
                        && slot.Anchor != null
                        && GodotObject.IsInstanceValid(slot.Anchor)
                        && IsAnchorVisuallyPresent(slot.Anchor, ScreenRect(slot.Anchor), vpSize))
                    {
                        // Temporarily hidden only for hover-tooltip clearance; the alternative card is still in hand!
                        anyOtherCombatAnchorAlive = true;
                    }
                }
                else
                {
                    if (PositionStandardSlot(slot, vpSize, scale, framePad, margin, showFrame: true))
                    {
                        visibleAny++;
                        if (!slot.IsEndTurn) anyOtherCombatAnchorAlive = true;
                    }
                }
            }

            // Show End Turn's secondary % pill above NEndTurnButton ONLY while another playable action anchor is still alive
            // (prevents orphaned ⚠ low-% pills from ever lingering after the player plays their last card or potion!)
            if (_surface == AutopilotDecisionSurface.Combat
                && _endTurnSlot.Active
                && (!_endTurnSlot.IsLowWarn || anyOtherCombatAnchorAlive))
            {
                if (PositionStandardSlot(_endTurnSlot, vpSize, scale, framePad, margin, showFrame: !_endTurnSlot.IsLowWarn))
                {
                    visibleAny++;
                }
            }
            else
            {
                HideSlotVisuals(_endTurnSlot);
            }
        }

        _layer.Visible = visibleAny > 0;
        bool nowVisible = visibleAny > 0;
        string surfName = _surface.ToString();
        bool afkActive = AiPartyRun.Current?.IsLocalSeatAfkAutopilot == true;
        if (!_fromTutor && (nowVisible != _lastTelemetryVisible
            || (nowVisible && (visibleAny != _lastTelemetryBadgeCount || !string.Equals(surfName, _lastTelemetrySurface, StringComparison.Ordinal)))))
        {
            _lastTelemetryVisible = nowVisible;
            _lastTelemetryFromAutopilot = nowVisible;
            _lastTelemetryBadgeCount = visibleAny;
            _lastTelemetrySurface = nowVisible ? surfName : "None";
            BotSreTelemetry.RecordAutopilotBadges(surfName, nowVisible, visibleAny, afkActive);
        }
        else if (_fromTutor)
        {
            _lastTelemetryVisible = nowVisible;
            _lastTelemetryBadgeCount = visibleAny;
            _lastTelemetrySurface = nowVisible ? surfName : "None";
        }
    }

    // =========================================================================
    //  PROVEN CROSS-VERSION GODOT NODE ANCHORING (ALL 8 DECISION SURFACES)
    // =========================================================================

    private static PotionModel? ResolveActionPotion(LegalAction a, Player? localPlayer)
    {
        if (a.Source.Object is PotionModel objPot) return objPot;
        if (localPlayer != null && a.Source.Index >= 0 && a.Source.Index < localPlayer.PotionSlots.Count)
        {
            return localPlayer.PotionSlots[a.Source.Index];
        }
        return null;
    }

    private static Control? ResolveEndTurnButtonAnchor()
    {
        NCombatRoom? cr = NCombatRoom.Instance;
        NEndTurnButton? btn = (cr != null && GodotObject.IsInstanceValid(cr)) ? cr.Ui?.EndTurnButton : null;
        return (btn != null && GodotObject.IsInstanceValid(btn)) ? btn : null;
    }

    private Control? ResolveAnchor(
        AutopilotDecisionSurface surface,
        LegalAction a,
        Player? localPlayer,
        IReadOnlyList<RestSiteOption>? restOptions,
        IReadOnlyList<EventOption>? eventOptions,
        IReadOnlyList<RelicModel>? relicOptions,
        IReadOnlyList<List<CardModel>>? cardSelectMembers,
        out BadgeAnchorPlacement placement,
        out NHandCardHolder? handHolder)
    {
        placement = BadgeAnchorPlacement.TopCenter;
        handHolder = null;

        switch (surface)
        {
            case AutopilotDecisionSurface.Combat:
                return ResolveCombatAnchor(a, localPlayer, out placement, out handHolder);
            case AutopilotDecisionSurface.CardReward:
                return ResolveCardRewardAnchor(a, out placement);
            case AutopilotDecisionSurface.Shop:
                return ResolveShopAnchor(a, out placement);
            case AutopilotDecisionSurface.Campfire:
                return ResolveCampfireAnchor(a, restOptions, out placement);
            case AutopilotDecisionSurface.Event:
                return ResolveEventAnchor(a, eventOptions, out placement);
            case AutopilotDecisionSurface.Map:
                return ResolveMapAnchor(a, out placement);
            case AutopilotDecisionSurface.Relic:
                return ResolveRelicAnchor(a, relicOptions, out placement);
            case AutopilotDecisionSurface.CardSelect:
                return ResolveCardSelectAnchor(a, cardSelectMembers, out placement, out handHolder);
            case AutopilotDecisionSurface.Bundle:
                return ResolveBundleAnchor(a, out placement);
            case AutopilotDecisionSurface.Reward:
                return ResolveRewardAnchor(a, out placement);
            default:
                return null;
        }
    }

    private Control? ResolveCombatAnchor(
        LegalAction a,
        Player? localPlayer,
        out BadgeAnchorPlacement placement,
        out NHandCardHolder? handHolder)
    {
        placement = BadgeAnchorPlacement.TopCenter;
        handHolder = null;
        switch (a.Verb)
        {
            case Verb.PlayCard:
            {
                CardModel? card = a.Source.Card;
                if (card == null) return null;
                NPlayerHand? hand = NPlayerHand.Instance;
                if (hand == null || !GodotObject.IsInstanceValid(hand) || hand.ActiveHolders == null) return null;
                for (int i = 0; i < hand.ActiveHolders.Count; i++)
                {
                    NHandCardHolder h = hand.ActiveHolders[i];
                    if (h != null && GodotObject.IsInstanceValid(h) && h.CardNode != null && ReferenceEquals(h.CardNode.Model, card))
                    {
                        handHolder = h;
                        return (h.Hitbox != null && GodotObject.IsInstanceValid(h.Hitbox)) ? h.Hitbox : h;
                    }
                }
                return null;
            }
            case Verb.UsePotion:
            case Verb.DiscardPotion:
            {
                placement = BadgeAnchorPlacement.BelowCenter;
                NRun? nrun = NRun.Instance;
                if (nrun == null || !GodotObject.IsInstanceValid(nrun)) return null;
                NPotionContainer? potContainer = nrun.GlobalUi?.TopBar?.PotionContainer;
                if (potContainer == null || !GodotObject.IsInstanceValid(potContainer)) return null;

#if STS2_V0111
                Node? container = potContainer._potionHolders;
                if (container == null || !GodotObject.IsInstanceValid(container)) return null;
                _potionHolderScratch.Clear();
                CollectControls(container, _potionHolderScratch);
                IReadOnlyList<NPotionHolder> holders = _potionHolderScratch;
#else
                IReadOnlyList<NPotionHolder>? holders = potContainer.Holders;
                if (holders == null) return null;
#endif
                PotionModel? targetPot = ResolveActionPotion(a, localPlayer);
                if (targetPot != null)
                {
                    // Pass 1: exact PotionModel reference match
                    for (int i = 0; i < holders.Count; i++)
                    {
                        NPotionHolder h = holders[i];
                        if (h != null && GodotObject.IsInstanceValid(h) && h.HasPotion && ReferenceEquals(h.Potion?.Model, targetPot))
                        {
                            return h;
                        }
                    }
                    // Pass 2: identical Potion ID match
                    for (int i = 0; i < holders.Count; i++)
                    {
                        NPotionHolder h = holders[i];
                        if (h != null && GodotObject.IsInstanceValid(h) && h.HasPotion
                            && h.Potion?.Model != null && h.Potion.Model.Id.Entry == targetPot.Id.Entry)
                        {
                            return h;
                        }
                    }
                }

                // Pass 3: direct slot index fallback
                int idx = a.Source.Index;
                if (idx >= 0 && idx < holders.Count)
                {
                    NPotionHolder h = holders[idx];
                    if (h != null && GodotObject.IsInstanceValid(h) && h.HasPotion) return h;
                }
                return null;
            }
            case Verb.EndTurn:
            {
                placement = BadgeAnchorPlacement.AboveCenter;
                return ResolveEndTurnButtonAnchor();
            }
            default:
                return null;
        }
    }

    private Control? ResolveCardRewardAnchor(LegalAction a, out BadgeAnchorPlacement placement)
    {
        placement = BadgeAnchorPlacement.TopCenter;
        if (NOverlayStack.Instance == null || !GodotObject.IsInstanceValid(NOverlayStack.Instance)) return null;
        if (NOverlayStack.Instance.Peek() is not NCardRewardSelectionScreen screen || !GodotObject.IsInstanceValid(screen)) return null;

        if (a.Verb == Verb.PickOfferCard)
        {
            CardModel? card = a.Source.Card;
            if (card == null) return null;
            NCardHolder? holder = null;
            try { holder = screen.GetCardHolder(card); } catch { }
            if (holder == null && screen._cardRow != null && GodotObject.IsInstanceValid(screen._cardRow))
            {
                _cardHolderScratch.Clear();
                CollectControls(screen._cardRow, _cardHolderScratch);
                for (int i = 0; i < _cardHolderScratch.Count; i++)
                {
                    NCardHolder h = _cardHolderScratch[i];
                    if (h != null && GodotObject.IsInstanceValid(h) && !h.IsQueuedForDeletion() && ReferenceEquals(h.CardModel, card))
                    {
                        holder = h;
                        break;
                    }
                }
            }
            if (holder != null && GodotObject.IsInstanceValid(holder))
            {
                return (holder.Hitbox != null && GodotObject.IsInstanceValid(holder.Hitbox)) ? holder.Hitbox : holder;
            }
            return null;
        }

        // Skip or alternate reward button
        placement = BadgeAnchorPlacement.AboveCenter;
        if (screen._rewardAlternativesContainer == null || !GodotObject.IsInstanceValid(screen._rewardAlternativesContainer)) return null;

        int altIdx = -1;
        if (screen._extraOptions != null && a.Source.Object != null)
        {
            for (int i = 0; i < screen._extraOptions.Count; i++)
            {
                if (ReferenceEquals(screen._extraOptions[i], a.Source.Object))
                {
                    altIdx = i;
                    break;
                }
            }
        }
        if (altIdx < 0) altIdx = a.Source.Index;

        _cardAltScratch.Clear();
        CollectControls(screen._rewardAlternativesContainer, _cardAltScratch);
        int validIdx = 0;
        for (int i = 0; i < _cardAltScratch.Count; i++)
        {
            NCardRewardAlternativeButton btn = _cardAltScratch[i];
            if (btn == null || !GodotObject.IsInstanceValid(btn) || btn.IsQueuedForDeletion()) continue;
            if (validIdx == altIdx) return btn;
            validIdx++;
        }
        return null;
    }

    /// <summary>Resolves the live Merchant room / fake-merchant event node and its item inventory (all validity-checked).</summary>
    private static bool TryGetLiveMerchantNodes(out NMerchantRoom? room, out NFakeMerchant? fake, out NMerchantInventory? inv)
    {
        room = null;
        fake = null;
        inv = null;
        NRun? nrun = NRun.Instance;
        if (nrun == null || !GodotObject.IsInstanceValid(nrun)) return false;

        room = nrun.MerchantRoom;
        if (room != null && !GodotObject.IsInstanceValid(room)) room = null;
        fake = (nrun.EventRoom != null && GodotObject.IsInstanceValid(nrun.EventRoom))
            ? nrun.EventRoom.CustomEventNode as NFakeMerchant
            : null;
        if (fake != null && !GodotObject.IsInstanceValid(fake)) fake = null;

        inv = room != null ? room.Inventory : fake?.Inventory;
        if (inv != null && !GodotObject.IsInstanceValid(inv)) inv = null;
        return room != null || fake != null;
    }

    /// <summary>
    /// The Merchant view Shop anchors resolve against right now: <see cref="MerchantView.Inventory"/> iff
    /// <c>NMerchantInventory.IsOpen</c>, <see cref="MerchantView.Room"/> for the Shopkeeper view, else None.
    /// </summary>
    public static MerchantView ReadLiveMerchantView()
    {
        bool hasNode = TryGetLiveMerchantNodes(out _, out _, out NMerchantInventory? inv);
        return ShopTutorSyncHelper.ClassifyView(hasNode, inv != null && inv.IsOpen);
    }

    /// <summary>Composed sig of the Live Tutor snapshot painted on <paramref name="surface"/>, or 0 if none is showing.</summary>
    public ulong ActiveTutorSnapshotSig(AutopilotDecisionSurface surface)
    {
        return (_fromTutor && _activeCount > 0 && _surface == surface && GodotObject.IsInstanceValid(_layer))
            ? _tutorBoardSig
            : 0UL;
    }

    private Control? ResolveShopAnchor(LegalAction a, out BadgeAnchorPlacement placement)
    {
        placement = BadgeAnchorPlacement.TopCenter;
        TryGetLiveMerchantNodes(out NMerchantRoom? room, out NFakeMerchant? fake, out NMerchantInventory? inv);
        if (room == null && fake == null) return null;

        if (a.Verb == Verb.Proceed)
        {
            placement = BadgeAnchorPlacement.AboveCenter;
            Control? btn = (inv != null && inv.IsOpen) ? inv._backButton : (room != null ? room.ProceedButton : fake?._proceedButton);
            return (btn != null && GodotObject.IsInstanceValid(btn)) ? btn : null;
        }

        if (inv != null && inv.IsOpen && a.Source.Object is MerchantEntry entry)
        {
            _shopSlotScratch.Clear();
            CollectControls(inv, _shopSlotScratch);
            for (int i = 0; i < _shopSlotScratch.Count; i++)
            {
                NMerchantSlot slot = _shopSlotScratch[i];
                if (slot != null && GodotObject.IsInstanceValid(slot) && ReferenceEquals(slot.Entry, entry))
                {
                    return (slot.Hitbox != null && GodotObject.IsInstanceValid(slot.Hitbox)) ? slot.Hitbox : slot;
                }
            }
        }
        else if (room != null && room.MerchantButton != null && GodotObject.IsInstanceValid(room.MerchantButton))
        {
            return room.MerchantButton;
        }
        return null;
    }

    private Control? ResolveCampfireAnchor(
        LegalAction a,
        IReadOnlyList<RestSiteOption>? restOptions,
        out BadgeAnchorPlacement placement)
    {
        placement = BadgeAnchorPlacement.AboveCenter;
        NRestSiteRoom? rest = (NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance)) ? NRun.Instance.RestSiteRoom : null;
        if (rest == null || !GodotObject.IsInstanceValid(rest)) return null;

        if (a.Verb == Verb.Proceed)
        {
            return (rest.ProceedButton != null && GodotObject.IsInstanceValid(rest.ProceedButton)) ? rest.ProceedButton : null;
        }

        RestSiteOption? opt = a.Source.RestOption;
        if (opt == null && restOptions != null && a.Source.Index >= 0 && a.Source.Index < restOptions.Count)
        {
            opt = restOptions[a.Source.Index];
        }
        if (opt == null) return null;

        try
        {
            NRestSiteButton? direct = rest.GetButtonForOption(opt);
            if (direct != null && GodotObject.IsInstanceValid(direct) && !direct.IsQueuedForDeletion())
            {
                return direct;
            }
        }
        catch { }

        _restBtnScratch.Clear();
        CollectControls(rest, _restBtnScratch);
        for (int i = 0; i < _restBtnScratch.Count; i++)
        {
            NRestSiteButton b = _restBtnScratch[i];
            if (b != null && GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && ReferenceEquals(b.Option, opt))
            {
                return b;
            }
        }
        return null;
    }

    private Control? ResolveEventAnchor(
        LegalAction a,
        IReadOnlyList<EventOption>? eventOptions,
        out BadgeAnchorPlacement placement)
    {
        placement = BadgeAnchorPlacement.RightMiddle;
        NEventRoom? ev = (NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance)) ? NRun.Instance.EventRoom : null;
        if (ev == null || !GodotObject.IsInstanceValid(ev) || ev.Layout == null || !GodotObject.IsInstanceValid(ev.Layout)) return null;

        IEnumerable<NEventOptionButton>? buttonsEnum = ev.Layout.OptionButtons;
        if (buttonsEnum == null) return null;
        _eventBtnScratch.Clear();
        foreach (NEventOptionButton b in buttonsEnum)
        {
            if (b != null && GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion())
            {
                _eventBtnScratch.Add(b);
            }
        }
        if (_eventBtnScratch.Count == 0) return null;

        if (a.Verb == Verb.Proceed)
        {
            for (int i = 0; i < _eventBtnScratch.Count; i++)
            {
                if (_eventBtnScratch[i].IsVisibleInTree())
                {
                    return _eventBtnScratch[i];
                }
            }
            return null;
        }

        EventOption? opt = a.Source.EventOption;
        if (opt == null && eventOptions != null && a.Source.Index >= 0 && a.Source.Index < eventOptions.Count)
        {
            opt = eventOptions[a.Source.Index];
        }
        if (opt != null)
        {
            for (int i = 0; i < _eventBtnScratch.Count; i++)
            {
                if (ReferenceEquals(_eventBtnScratch[i].Option, opt))
                {
                    return _eventBtnScratch[i];
                }
            }
        }
        int idx = a.Source.Index;
        if (idx >= 0 && idx < _eventBtnScratch.Count)
        {
            return _eventBtnScratch[idx];
        }
        return null;
    }

    private Control? ResolveMapAnchor(LegalAction a, out BadgeAnchorPlacement placement)
    {
        placement = BadgeAnchorPlacement.AboveCenter;
        NMapScreen? map = NMapScreen.Instance;
        if (map == null || !GodotObject.IsInstanceValid(map) || !map.IsOpen) return null;
        MapPoint? mp = a.Source.MapPoint ?? (a.Source.Object as MapPoint);
        if (mp == null) return null;
        return MapDoodleCoordinator.TryFindMapPointNode(map, mp);
    }

    private Control? ResolveRelicAnchor(
        LegalAction a,
        IReadOnlyList<RelicModel>? relicOptions,
        out BadgeAnchorPlacement placement)
    {
        placement = BadgeAnchorPlacement.AboveCenter;

        RelicModel? targetRelic = a.Source.Object as RelicModel;
        if (targetRelic == null && relicOptions != null && a.Source.Index >= 0 && a.Source.Index < relicOptions.Count)
        {
            targetRelic = relicOptions[a.Source.Index];
        }

        // 1. Boss / Ancient / Event Choose-A-Relic overlay screen
        if (NOverlayStack.Instance != null
            && GodotObject.IsInstanceValid(NOverlayStack.Instance)
            && NOverlayStack.Instance.Peek() is NChooseARelicSelection chooseScreen
            && GodotObject.IsInstanceValid(chooseScreen))
        {
            Node searchRoot = (chooseScreen._relicRow != null && GodotObject.IsInstanceValid(chooseScreen._relicRow))
                ? (Node)chooseScreen._relicRow
                : chooseScreen;
            _relicBasicScratch.Clear();
            CollectControls(searchRoot, _relicBasicScratch);

            if (targetRelic != null)
            {
                for (int i = 0; i < _relicBasicScratch.Count; i++)
                {
                    NRelicBasicHolder h = _relicBasicScratch[i];
                    if (h == null || !GodotObject.IsInstanceValid(h) || h.IsQueuedForDeletion()) continue;
                    RelicModel? m = h.Relic?.Model ?? h._model;
                    if (ReferenceEquals(m, targetRelic)) return h;
                }
                for (int i = 0; i < _relicBasicScratch.Count; i++)
                {
                    NRelicBasicHolder h = _relicBasicScratch[i];
                    if (h == null || !GodotObject.IsInstanceValid(h) || h.IsQueuedForDeletion()) continue;
                    RelicModel? m = h.Relic?.Model ?? h._model;
                    if (m != null && m.Id.Entry == targetRelic.Id.Entry) return h;
                }
            }

            int idx = a.Source.Index;
            if (idx >= 0 && idx < _relicBasicScratch.Count)
            {
                NRelicBasicHolder h = _relicBasicScratch[idx];
                if (h != null && GodotObject.IsInstanceValid(h) && !h.IsQueuedForDeletion()) return h;
            }
            return null;
        }

        // 2. Treasure Room chest relic collection holders
        NTreasureRoom? ntr = (NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance))
            ? NRun.Instance.TreasureRoom
            : null;
        if (ntr != null && GodotObject.IsInstanceValid(ntr) && ntr._isRelicCollectionOpen)
        {
            _treasureRelicScratch.Clear();
            CollectControls(ntr, _treasureRelicScratch);
            for (int i = 0; i < _treasureRelicScratch.Count; i++)
            {
                NTreasureRoomRelicHolder h = _treasureRelicScratch[i];
                if (h != null && GodotObject.IsInstanceValid(h) && !h.IsQueuedForDeletion() && h.Index == a.Source.Index)
                {
                    return h;
                }
            }
        }
        return null;
    }

    private Control? ResolveCardSelectAnchor(
        LegalAction a,
        IReadOnlyList<List<CardModel>>? cardSelectMembers,
        out BadgeAnchorPlacement placement,
        out NHandCardHolder? handHolder)
    {
        placement = BadgeAnchorPlacement.TopCenter;
        handHolder = null;

        IOverlayScreen? top = (NOverlayStack.Instance != null && GodotObject.IsInstanceValid(NOverlayStack.Instance))
            ? NOverlayStack.Instance.Peek()
            : null;
        Node? screenNode = IsCardSelectOverlay(top) ? top as Node : null;

        if (a.Verb == Verb.Cancel)
        {
            placement = BadgeAnchorPlacement.AboveCenter;
            NBackButton? closeBtn = top switch
            {
                NDeckUpgradeSelectScreen u when GodotObject.IsInstanceValid(u) => u._closeButton,
                NDeckTransformSelectScreen t when GodotObject.IsInstanceValid(t) => t._closeButton,
                NDeckCardSelectScreen d when GodotObject.IsInstanceValid(d) => d._closeButton,
                NDeckEnchantSelectScreen e when GodotObject.IsInstanceValid(e) => e._closeButton,
                _ => null,
            };
            if (closeBtn != null && GodotObject.IsInstanceValid(closeBtn) && !closeBtn.IsQueuedForDeletion() && closeBtn.IsVisibleInTree())
            {
                return closeBtn;
            }
            return null;
        }

        if (a.Verb == Verb.ConfirmSelection)
        {
            placement = BadgeAnchorPlacement.AboveCenter;
            NConfirmButton? confirmBtn = top switch
            {
                NDeckUpgradeSelectScreen u when GodotObject.IsInstanceValid(u) =>
                    (u._upgradeSinglePreviewContainer != null && u._upgradeSinglePreviewContainer.Visible) ? u._singlePreviewConfirmButton
                    : (u._upgradeMultiPreviewContainer != null && u._upgradeMultiPreviewContainer.Visible) ? u._multiPreviewConfirmButton
                    : null,
                NDeckTransformSelectScreen t when GodotObject.IsInstanceValid(t) =>
                    (t._previewContainer != null && t._previewContainer.Visible) ? t._previewConfirmButton
                    : t._confirmButton,
                NDeckCardSelectScreen d when GodotObject.IsInstanceValid(d) =>
                    (d._previewContainer != null && d._previewContainer.Visible) ? d._previewConfirmButton
                    : d._confirmButton,
                NDeckEnchantSelectScreen e when GodotObject.IsInstanceValid(e) =>
                    (e._enchantSinglePreviewContainer != null && e._enchantSinglePreviewContainer.Visible) ? e._singlePreviewConfirmButton
                    : (e._enchantMultiPreviewContainer != null && e._enchantMultiPreviewContainer.Visible) ? e._multiPreviewConfirmButton
                    : e._confirmButton,
                NSimpleCardSelectScreen s when GodotObject.IsInstanceValid(s) => s._confirmButton,
                NCombatPileCardSelectScreen cp when GodotObject.IsInstanceValid(cp) => cp._confirmButton,
                _ => null,
            };
            if (confirmBtn == null && NPlayerHand.Instance is NPlayerHand h && GodotObject.IsInstanceValid(h) && h.IsInCardSelection)
            {
                confirmBtn = h._selectModeConfirmButton;
            }
            if (confirmBtn != null && GodotObject.IsInstanceValid(confirmBtn) && !confirmBtn.IsQueuedForDeletion() && confirmBtn.IsVisibleInTree() && confirmBtn.IsEnabled)
            {
                return confirmBtn;
            }
            return null;
        }

        if (a.Verb == Verb.Skip)
        {
            placement = BadgeAnchorPlacement.AboveCenter;
            if (screenNode != null && GodotObject.IsInstanceValid(screenNode))
            {
                _skipBtnScratch.Clear();
                CollectControls(screenNode, _skipBtnScratch);
                for (int i = 0; i < _skipBtnScratch.Count; i++)
                {
                    NChoiceSelectionSkipButton btn = _skipBtnScratch[i];
                    if (btn != null && GodotObject.IsInstanceValid(btn) && !btn.IsQueuedForDeletion() && btn.IsVisibleInTree())
                    {
                        return btn;
                    }
                }
            }
            return null;
        }

        if (a.Verb != Verb.SelectCard) return null;

        CardModel? card = a.Source.Card ?? (a.Source.Object as CardModel);
        if (card == null) return null;

        List<CardModel>? memberGroup = (cardSelectMembers != null && a.Source.Index >= 0 && a.Source.Index < cardSelectMembers.Count)
            ? cardSelectMembers[a.Source.Index]
            : null;

        // 1. Overlay card selection screens (ChooseACard, SimpleGrid, DeckUpgrade/Transform/Enchant/Remove, CombatPile)
        if (screenNode != null && GodotObject.IsInstanceValid(screenNode))
        {
            _cardHolderScratch.Clear();
            CollectControls(screenNode, _cardHolderScratch);

            // Pass 1: exact CardModel reference
            for (int i = 0; i < _cardHolderScratch.Count; i++)
            {
                NCardHolder h = _cardHolderScratch[i];
                if (h != null && GodotObject.IsInstanceValid(h) && !h.IsQueuedForDeletion() && h.IsVisibleInTree() && ReferenceEquals(h.CardModel, card))
                {
                    return (h.Hitbox != null && GodotObject.IsInstanceValid(h.Hitbox)) ? h.Hitbox : h;
                }
            }
            // Pass 2: canonical-class merged member match
            if (memberGroup != null)
            {
                for (int i = 0; i < _cardHolderScratch.Count; i++)
                {
                    NCardHolder h = _cardHolderScratch[i];
                    if (h == null || !GodotObject.IsInstanceValid(h) || h.IsQueuedForDeletion() || !h.IsVisibleInTree() || h.CardModel == null) continue;
                    for (int m = 0; m < memberGroup.Count; m++)
                    {
                        if (ReferenceEquals(h.CardModel, memberGroup[m]))
                        {
                            return (h.Hitbox != null && GodotObject.IsInstanceValid(h.Hitbox)) ? h.Hitbox : h;
                        }
                    }
                }
            }
            // Pass 3: identical card ID + upgrade fallback
            for (int i = 0; i < _cardHolderScratch.Count; i++)
            {
                NCardHolder h = _cardHolderScratch[i];
                if (h != null && GodotObject.IsInstanceValid(h) && !h.IsQueuedForDeletion() && h.IsVisibleInTree()
                    && h.CardModel != null
                    && h.CardModel.Id.Entry == card.Id.Entry
                    && h.CardModel.CurrentUpgradeLevel == card.CurrentUpgradeLevel)
                {
                    return (h.Hitbox != null && GodotObject.IsInstanceValid(h.Hitbox)) ? h.Hitbox : h;
                }
            }
            return null;
        }

        // 2. Hand card selection (Discard / Exhaust / Upgrade in hand during combat)
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand != null && GodotObject.IsInstanceValid(hand) && hand.IsInCardSelection && hand.ActiveHolders != null)
        {
            for (int i = 0; i < hand.ActiveHolders.Count; i++)
            {
                NHandCardHolder h = hand.ActiveHolders[i];
                if (h != null && GodotObject.IsInstanceValid(h) && h.CardNode != null && ReferenceEquals(h.CardNode.Model, card))
                {
                    handHolder = h;
                    return (h.Hitbox != null && GodotObject.IsInstanceValid(h.Hitbox)) ? h.Hitbox : h;
                }
            }
            if (memberGroup != null)
            {
                for (int i = 0; i < hand.ActiveHolders.Count; i++)
                {
                    NHandCardHolder h = hand.ActiveHolders[i];
                    if (h == null || !GodotObject.IsInstanceValid(h) || h.CardNode == null) continue;
                    for (int m = 0; m < memberGroup.Count; m++)
                    {
                        if (ReferenceEquals(h.CardNode.Model, memberGroup[m]))
                        {
                            handHolder = h;
                            return (h.Hitbox != null && GodotObject.IsInstanceValid(h.Hitbox)) ? h.Hitbox : h;
                        }
                    }
                }
            }
            for (int i = 0; i < hand.ActiveHolders.Count; i++)
            {
                NHandCardHolder h = hand.ActiveHolders[i];
                if (h != null && GodotObject.IsInstanceValid(h) && h.CardNode?.Model != null
                    && h.CardNode.Model.Id.Entry == card.Id.Entry
                    && h.CardNode.Model.CurrentUpgradeLevel == card.CurrentUpgradeLevel)
                {
                    handHolder = h;
                    return (h.Hitbox != null && GodotObject.IsInstanceValid(h.Hitbox)) ? h.Hitbox : h;
                }
            }
        }
        return null;
    }

    private Control? ResolveBundleAnchor(LegalAction a, out BadgeAnchorPlacement placement)
    {
        placement = BadgeAnchorPlacement.AboveCenter;
        if (NOverlayStack.Instance == null || !GodotObject.IsInstanceValid(NOverlayStack.Instance))
            return null;
        if (NOverlayStack.Instance.Peek() is not NChooseABundleSelectionScreen screen || !GodotObject.IsInstanceValid(screen))
            return null;

        bool previewOpen = screen._bundlePreviewContainer != null
            && GodotObject.IsInstanceValid(screen._bundlePreviewContainer)
            && screen._bundlePreviewContainer.Visible;

        if (previewOpen)
        {
            if (a.Verb == Verb.ChooseOption
                && screen._selectedBundle != null
                && GodotObject.IsInstanceValid(screen._selectedBundle)
                && BundlesMatch(screen._selectedBundle.Bundle, a.Source.Object as IReadOnlyList<CardModel>))
            {
                NConfirmButton? confirm = screen._previewConfirmButton;
                if (confirm != null && GodotObject.IsInstanceValid(confirm) && !confirm.IsQueuedForDeletion() && confirm.IsVisibleInTree())
                {
                    return confirm;
                }
            }
            return null;
        }

        if (a.Verb == Verb.Skip)
        {
#if !STS2_V0111
            NChoiceSelectionSkipButton? skipBtn = screen._skipButton;
            if (skipBtn != null && GodotObject.IsInstanceValid(skipBtn) && !skipBtn.IsQueuedForDeletion() && skipBtn.IsVisibleInTree())
            {
                return skipBtn;
            }
#endif
            return null;
        }

        if (a.Verb != Verb.ChooseOption) return null;

        Node searchRoot = (screen._bundleRow != null && GodotObject.IsInstanceValid(screen._bundleRow))
            ? (Node)screen._bundleRow
            : screen;
        _bundleScratch.Clear();
        CollectControls(searchRoot, _bundleScratch);

        IReadOnlyList<CardModel>? targetBundle = a.Source.Object as IReadOnlyList<CardModel>;
        if (targetBundle != null)
        {
            // Pass 1: exact reference match
            for (int i = 0; i < _bundleScratch.Count; i++)
            {
                NCardBundle nb = _bundleScratch[i];
                if (nb != null && GodotObject.IsInstanceValid(nb) && !nb.IsQueuedForDeletion() && nb.IsVisibleInTree()
                    && ReferenceEquals(nb.Bundle, targetBundle))
                {
                    return (nb.Hitbox != null && GodotObject.IsInstanceValid(nb.Hitbox)) ? nb.Hitbox : nb;
                }
            }
            // Pass 2: card sequence content match
            for (int i = 0; i < _bundleScratch.Count; i++)
            {
                NCardBundle nb = _bundleScratch[i];
                if (nb != null && GodotObject.IsInstanceValid(nb) && !nb.IsQueuedForDeletion() && nb.IsVisibleInTree()
                    && BundlesMatch(nb.Bundle, targetBundle))
                {
                    return (nb.Hitbox != null && GodotObject.IsInstanceValid(nb.Hitbox)) ? nb.Hitbox : nb;
                }
            }
        }

        // Pass 3: index fallback
        int idx = a.Source.Index;
        if (idx >= 0 && idx < _bundleScratch.Count)
        {
            NCardBundle nb = _bundleScratch[idx];
            if (nb != null && GodotObject.IsInstanceValid(nb) && !nb.IsQueuedForDeletion() && nb.IsVisibleInTree())
            {
                return (nb.Hitbox != null && GodotObject.IsInstanceValid(nb.Hitbox)) ? nb.Hitbox : nb;
            }
        }
        return null;
    }

    private static bool BundlesMatch(IReadOnlyList<CardModel>? a, IReadOnlyList<CardModel>? b)
    {
        if (ReferenceEquals(a, b)) return a != null;
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (ReferenceEquals(a[i], b[i])) continue;
            if (a[i] == null || b[i] == null) return false;
            if (a[i].Id.Entry != b[i].Id.Entry || a[i].CurrentUpgradeLevel != b[i].CurrentUpgradeLevel)
                return false;
        }
        return true;
    }

    private Control? ResolveRewardAnchor(LegalAction a, out BadgeAnchorPlacement placement)
    {
        placement = BadgeAnchorPlacement.RightMiddle;
        if (NOverlayStack.Instance == null || !GodotObject.IsInstanceValid(NOverlayStack.Instance)) return null;
        if (NOverlayStack.Instance.Peek() is not NRewardsScreen screen || !GodotObject.IsInstanceValid(screen)) return null;

        if (a.Verb == Verb.Proceed)
        {
            placement = BadgeAnchorPlacement.AboveCenter;
            NProceedButton? proc = screen._proceedButton;
            return (proc != null && GodotObject.IsInstanceValid(proc) && proc.IsEnabled) ? proc : null;
        }

        if (a.Verb == Verb.ChooseOption && a.Source.Object is Reward rw && screen._rewardButtons != null)
        {
            placement = BadgeAnchorPlacement.RightMiddle;
            foreach (Control ctrl in screen._rewardButtons)
            {
                if (ctrl is NRewardButton nb
                    && GodotObject.IsInstanceValid(nb)
                    && !nb.IsQueuedForDeletion()
                    && nb.IsEnabled
                    && ReferenceEquals(nb.Reward, rw))
                {
                    return nb;
                }
            }
            // Fallback: match by reward type + unclaimed enabled non-skipped button
            foreach (Control ctrl in screen._rewardButtons)
            {
                if (ctrl is NRewardButton nb
                    && GodotObject.IsInstanceValid(nb)
                    && !nb.IsQueuedForDeletion()
                    && nb.IsEnabled
                    && nb.Reward != null
                    && !nb.Reward.SuccessfullySelected
                    && nb.Reward.GetType() == rw.GetType()
                    && (screen._skippedRewardButtons == null || !screen._skippedRewardButtons.Contains(nb)))
                {
                    return nb;
                }
            }
        }
        return null;
    }

    private static void CollectControls<T>(Node root, List<T> into) where T : Control
    {
        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            Node child = root.GetChild(i);
            if (child is T match)
            {
                into.Add(match);
            }
            if (child.GetChildCount() > 0)
            {
                CollectControls(child, into);
            }
        }
    }

    /// <summary>Viewport-space bounding box of a Godot Control, including rotation, scale, and 0-size containers.</summary>
    private static Rect2 ScreenRect(Control c)
    {
        if (c == null || !GodotObject.IsInstanceValid(c)) return default;
        Rect2 own = OwnRect(c);
        if (own.Size.X >= 4f && own.Size.Y >= 4f)
        {
            return own;
        }
        Rect2? union = null;
        ChildRects(c, 0, ref union);
        return union ?? own;
    }

    private static void ChildRects(Node n, int depth, ref Rect2? union)
    {
        if (depth > 4 || n == null || !GodotObject.IsInstanceValid(n)) return;
        int cnt = n.GetChildCount();
        for (int i = 0; i < cnt; i++)
        {
            Node child = n.GetChild(i);
            if (child is not Control cc || !GodotObject.IsInstanceValid(cc) || !cc.IsVisibleInTree()) continue;
            Rect2 r = OwnRect(cc);
            if (r.Size.X >= 4f && r.Size.Y >= 4f)
            {
                union = union.HasValue ? union.Value.Merge(r) : r;
                continue;
            }
            ChildRects(cc, depth + 1, ref union);
        }
    }

    private static Rect2 OwnRect(Control c)
    {
        if (c == null || !GodotObject.IsInstanceValid(c)) return default;
        Transform2D t = c.GetGlobalTransformWithCanvas();
        Vector2 s = c.Size;
        Vector2 a = t * Vector2.Zero;
        Vector2 b = t * new Vector2(s.X, 0f);
        Vector2 d = t * new Vector2(0f, s.Y);
        Vector2 e = t * s;
        float minX = Math.Min(Math.Min(a.X, b.X), Math.Min(d.X, e.X));
        float maxX = Math.Max(Math.Max(a.X, b.X), Math.Max(d.X, e.X));
        float minY = Math.Min(Math.Min(a.Y, b.Y), Math.Min(d.Y, e.Y));
        float maxY = Math.Max(Math.Max(a.Y, b.Y), Math.Max(d.Y, e.Y));
        return new Rect2(minX, minY, maxX - minX, maxY - minY);
    }

#if !WORKSHOP_BUILD
    internal readonly record struct DevRenderedPillSnapshot(
        string Slot,
        bool VisibleInTree,
        string Text,
        bool IsStar,
        string Surface,
        Rect2 Rect,
        Control? Anchor,
        bool AnchorValid,
        bool AnchorVisible,
        bool AnchorClickable,
        string AnchorName,
        Rect2 AnchorRect);

    internal readonly record struct DevPillFlickerSnapshot(
        long SampledFrames,
        long VisibleFrames,
        long HiddenFrames,
        long Transitions,
        long TransitionsWhileOccluded,
        long VisibleFramesWhileOccluded);

    private long _flickerSampledFrames;
    private long _flickerVisibleFrames;
    private long _flickerHiddenFrames;
    private long _flickerTransitions;
    private long _flickerTransitionsWhileOccluded;
    private long _flickerVisibleFramesWhileOccluded;
    private bool _flickerHasPrev;
    private bool _flickerPrevVisible;
    private bool _flickerPrevOccluded;

    internal bool IsLayerVisibleForQa => GodotObject.IsInstanceValid(_layer) && _layer.Visible;

    internal void RecordFlickerFrameForDevApi()
    {
        bool vis = VisibleBadgeCountForQa > 0;
        TutorOverlayOcclusionSnapshot occ = CaptureOcclusionSnapshot();
        bool occluded = (occ.IsMapOpen && !occ.IsMapTravelEnabled)
            || occ.IsCapstoneOpen
            || occ.IsInspectOverlayOpen;

        BotTheSpire.DevApi.DevLifecycleAndTelemetryHelper.RecordFlickerFrame(
            visible: vis,
            occluded: occluded,
            ref _flickerHasPrev,
            ref _flickerPrevVisible,
            ref _flickerPrevOccluded,
            ref _flickerSampledFrames,
            ref _flickerVisibleFrames,
            ref _flickerHiddenFrames,
            ref _flickerTransitions,
            ref _flickerTransitionsWhileOccluded,
            ref _flickerVisibleFramesWhileOccluded);
    }

    internal DevPillFlickerSnapshot GetFlickerSnapshotForDevApi(bool reset)
    {
        var snap = new DevPillFlickerSnapshot(
            _flickerSampledFrames,
            _flickerVisibleFrames,
            _flickerHiddenFrames,
            _flickerTransitions,
            _flickerTransitionsWhileOccluded,
            _flickerVisibleFramesWhileOccluded);
        if (reset)
        {
            _flickerSampledFrames = 0;
            _flickerVisibleFrames = 0;
            _flickerHiddenFrames = 0;
            _flickerTransitions = 0;
            _flickerTransitionsWhileOccluded = 0;
            _flickerVisibleFramesWhileOccluded = 0;
            _flickerHasPrev = false;
            _flickerPrevVisible = false;
            _flickerPrevOccluded = false;
        }
        return snap;
    }

    internal List<DevRenderedPillSnapshot> GetRenderedPillsForDevApi()
    {
        var list = new List<DevRenderedPillSnapshot>();
        if (!GodotObject.IsInstanceValid(_layer) || !_layer.Visible) return list;

        string surf = _surface.ToString();
        void AddSlot(string slotName, BadgeSlot? s)
        {
            if (s == null || !GodotObject.IsInstanceValid(s.Panel) || !s.Panel.IsVisibleInTree()) return;
            string text = GodotObject.IsInstanceValid(s.Label) ? (s.Label.Text ?? "") : "";
            bool isStar = s.IsTop || text.Contains('★');
            Rect2 pillRect = OwnRect(s.Panel);
            Control? anchor = s.Anchor;
            bool anchorValid = anchor != null && GodotObject.IsInstanceValid(anchor);
            bool anchorVis = false;
            bool anchorClickable = false;
            string anchorName = "";
            Rect2 anchorRect = default;
            if (anchorValid && anchor != null)
            {
                try
                {
                    anchorVis = anchor.IsVisibleInTree();
                    anchorName = anchor.Name.ToString();
                    anchorRect = ScreenRect(anchor);
                    if (anchor is BaseButton bb)
                    {
                        anchorClickable = anchorVis && !bb.Disabled;
                    }
                    else if (anchor is MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl nc)
                    {
                        anchorClickable = anchorVis && nc.IsEnabled;
                    }
                    else
                    {
                        anchorClickable = anchorVis && anchor.MouseFilter != Control.MouseFilterEnum.Ignore;
                    }
                }
                catch
                {
                    anchorValid = false;
                }
            }

            list.Add(new DevRenderedPillSnapshot(
                slotName,
                true,
                text,
                isStar,
                surf,
                pillRect,
                anchorValid ? anchor : null,
                anchorValid,
                anchorVis,
                anchorClickable,
                anchorName,
                anchorRect));
        }

        for (int i = 0; i < MaxStandardSlots; i++)
        {
            AddSlot($"slot_{i}", _slots[i]);
        }
        AddSlot("end_turn", _endTurnSlot);
        for (int i = 0; i < MaxTargetBadges; i++)
        {
            AddSlot($"target_{i}", _targetSlots[i]);
        }
        return list;
    }

    internal int VisibleBadgeCountForQa
    {
        get
        {
            if (!GodotObject.IsInstanceValid(_layer) || !_layer.Visible) return 0;
            int cnt = 0;
            for (int i = 0; i < MaxStandardSlots; i++)
            {
                BadgeSlot slot = _slots[i];
                if (slot != null && GodotObject.IsInstanceValid(slot.Panel) && slot.Panel.Visible)
                {
                    cnt++;
                }
            }
            if (_endTurnSlot != null && GodotObject.IsInstanceValid(_endTurnSlot.Panel) && _endTurnSlot.Panel.Visible)
            {
                cnt++;
            }
            for (int i = 0; i < MaxTargetBadges; i++)
            {
                BadgeSlot slot = _targetSlots[i];
                if (slot != null && GodotObject.IsInstanceValid(slot.Panel) && slot.Panel.Visible)
                {
                    cnt++;
                }
            }
            return cnt;
        }
    }

    internal List<(string Id, string Text, Rect2 Rect)> GetVisibleBadgesForDevApi()
    {
        var list = new List<(string, string, Rect2)>();
        if (!GodotObject.IsInstanceValid(_layer) || !_layer.Visible) return list;
        for (int i = 0; i < MaxStandardSlots; i++)
        {
            BadgeSlot s = _slots[i];
            if (s != null && GodotObject.IsInstanceValid(s.Panel) && s.Panel.Visible)
            {
                list.Add(($"tutor.badge.{i}", s.Label?.Text ?? "", OwnRect(s.Panel)));
            }
        }
        if (_endTurnSlot != null && GodotObject.IsInstanceValid(_endTurnSlot.Panel) && _endTurnSlot.Panel.Visible)
        {
            list.Add(("tutor.badge.end_turn", _endTurnSlot.Label?.Text ?? "", OwnRect(_endTurnSlot.Panel)));
        }
        for (int i = 0; i < MaxTargetBadges; i++)
        {
            BadgeSlot s = _targetSlots[i];
            if (s != null && GodotObject.IsInstanceValid(s.Panel) && s.Panel.Visible)
            {
                list.Add(($"tutor.target_badge.{i}", s.Label?.Text ?? "", OwnRect(s.Panel)));
            }
        }
        return list;
    }
#endif
}
