using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.Tutor;

namespace BotTheSpire.Ui;

/// <summary>
/// Interactive Live Tutor Map Pathing UI &amp; Scrollable Chalk Overlay:
///   1. Discoverable native STS2 obsidian-and-brass Map Legend Pill (<c>CanvasLayer Layer = 108</c>)
///      visible ONLY while <see cref="NMapScreen"/> is open and Live Tutor is effectively enabled
///      (works in Vanilla 1P, Spire Dojo, and Co-op without colliding with Co-op bot map doodles or
///      <see cref="MapColorLegendOverlay"/>):
///        - <c>◯ Circle a node -> "What about here?"</c> (bidirectional backprop through target)
///        - <c>✏ Draw 1+ lines -> Grade or compare paths</c> (single-path grade &amp; completion OR multi-line head-to-head comparison!)
///        - <c>? Draw '?' or [Space] -> "I'm stuck, guide me"</c> (step-by-step hop progression to Boss)
///        - Plus <c>✕</c> node veto detour seamlessly supported whenever drawn!
///   2. Dedicated scrollable Godot <see cref="Node2D"/> / <see cref="Line2D"/> chalk layer attached
///      directly inside <see cref="NMapScreen"/>'s scrollable map container (sibling of <see cref="NMapDrawings"/>),
///      staying 1:1 locked to map scrolling/zooming and NEVER stomping player ink or Co-op doodles.
///   3. Grounded deterministic verdicts (&lt; 1 ms, zero hallucination) displayed inside the pill's
///      feedback strip and bridged cleanly into <see cref="TutorWhisperOverlay"/> when no node is hovered.
/// </summary>
public sealed class TutorMapPathOverlay : IDisposable
{
    public static TutorMapPathOverlay? Instance { get; private set; }

    private const int MaxCandidateRoutes = 4;
    private const float FadeInSec = 0.16f;
    private const float FadeOutSec = 0.12f;
    private const ulong RepositionIntervalMs = 250UL;
    private const ulong WhisperHoldDurationMs = 11_000UL;

    // Chalk / Ink palette (organic parchment-legible tones, zero TRON neon)
    private static readonly Color ChalkHaloColor = new Color(0.055f, 0.095f, 0.125f, 0.54f);
    private static readonly Color GoldChalkColor = new Color(0.945f, 0.800f, 0.345f, 0.96f);
    private static readonly Color BackpropCyanColor = new Color(0.455f, 0.835f, 0.880f, 0.92f);
    private static readonly Color RunnerUpSlateColor = new Color(0.600f, 0.720f, 0.790f, 0.74f);
    private static readonly Color RunnerUpAmberColor = new Color(0.810f, 0.635f, 0.430f, 0.72f);
    private static readonly Color RiskAmberColor = new Color(0.915f, 0.435f, 0.295f, 0.95f);
    private static readonly Color VetoCrimsonColor = new Color(0.840f, 0.345f, 0.300f, 0.90f);
    private static readonly Color ObjectiveCyanAccent = new Color(0.480f, 0.835f, 0.875f, 0.92f);
    private static readonly Color VerdictTealAccent = new Color(0.435f, 0.659f, 0.710f, 1.0f);
    private static readonly Color VerdictAmberAccent = new Color(0.910f, 0.560f, 0.330f, 1.0f);
    private static readonly Color VerdictCrimsonAccent = new Color(0.830f, 0.416f, 0.357f, 1.0f);

    private readonly Config _cfg;
    private readonly Control _layer;
    private readonly PanelContainer _card;
    private readonly VBoxContainer _vbox;
    private readonly HBoxContainer _headerRow;
    private readonly Label _titleLabel;
    private readonly Button _collapseBtn;
    private readonly ColorRect _guideDivider;
    private readonly VBoxContainer _guideBox;
    private readonly Label[] _guideLabels = new Label[3];
    private readonly HBoxContainer _actionsRow;
    private readonly Button _guideMeBtn;
    private readonly Button _clearBtn;
    private readonly ColorRect _verdictDivider;
    private readonly VBoxContainer _verdictBox;
    private readonly Label _verdictTitleLabel;
    private readonly Label _verdictDetailLabel;
    private readonly Label _verdictRouteLabel;
    private readonly Rect2[] _keepoutsScratch = new Rect2[10];

    // Scrollable map chalk layer (attached as sibling of NMapDrawings inside NMapScreen's scrollable container)
    private Node2D? _chalkLayer;
    private NMapScreen? _attachedMapScreen;
    private CanvasItem? _chalkCoordSpace;

    // Per-floor interactive Tutor pathing state
    private AbstractRoom? _trackedRoom;
    private int _trackedAct = -1;
    private int _trackedFloor = -1;
    private readonly HashSet<TutorMapCoord> _floorVetoes = new HashSet<TutorMapCoord>();
    private readonly List<TutorMapPathPlan> _candidateRoutes = new List<TutorMapPathPlan>(MaxCandidateRoutes);
    private TutorCandidateComparison? _activeComparison;
    private TutorMapCoord? _activeObjective;
    private TutorMapPathPlan? _activePlan;
    private int _guidedStepCount;
    private bool _collapsed;
    private bool _chalkDirty;
    private bool _spaceKeyWasDown;

    // Whisper bridge state
    private ulong _whisperExpiresAtMs;
    private int _planRevision;

    // UI animation / responsive layout state
    private bool _fontsAppliedOnce;
    private bool _layoutDirty = true;
    private bool _wasShowing;
    private float _alpha;
    private float _lastAppliedAlpha = -1f;
    private float _lastUiScale = -1f;
    private ulong _lastTickMs;
    private ulong _lastRepositionMs;
    private Vector2 _lastViewportSize;
    private bool _disposed;

    public bool IsVisible => !_disposed && GodotObject.IsInstanceValid(_card) && _card.Visible && _alpha > 0.05f;
    public TutorMapPathPlan? ActivePlan => _activePlan;
    public TutorCandidateComparison? ActiveComparison => _activeComparison;
    public int CandidateRouteCount => _candidateRoutes.Count;
    public int GuidedStepCount => _guidedStepCount;

    /// <summary>
    /// Returns the live screen-space bounding box of the visible Map Tutor pill so
    /// <see cref="MapColorLegendOverlay"/> and map doodlers stay cleanly clear of it.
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

    public TutorMapPathOverlay(Node root, Config cfg)
    {
        Instance = this;
        _cfg = cfg;
        Sts2Theme.EnsureFontsLoaded();

        _layer = OverlayHostStack.GetLayerHost(root, 108, "BotTheSpireTutorMapPathLayer", OverlayScope.InRunUnderCapstone);

        _card = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
            FocusMode = Control.FocusModeEnum.None,
            Modulate = new Color(1f, 1f, 1f, 0f),
        };
        _card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            tint: new Color(0.95f, 0.98f, 1.0f, 0.96f),
            padH: 13,
            padV: 10,
            compact: true));
        _layer.AddChild(_card);

        _vbox = new VBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Pass,
            FocusMode = Control.FocusModeEnum.None,
        };
        _vbox.AddThemeConstantOverride("separation", 5);
        _card.AddChild(_vbox);

        // Header Row: "MAP TUTOR" + compact collapse toggle ("−" / "?")
        _headerRow = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Pass,
            FocusMode = Control.FocusModeEnum.None,
        };
        _headerRow.AddThemeConstantOverride("separation", 8);
        _vbox.AddChild(_headerRow);

        _titleLabel = new Label
        {
            Text = "MAP TUTOR",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleLabel(_titleLabel, fontSize: 13, color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        _headerRow.AddChild(_titleLabel);

        _collapseBtn = new Button
        {
            Text = "−",
            TooltipText = "Collapse / expand map tutor legend",
            CustomMinimumSize = new Vector2(26f, 24f),
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleButton(_collapseBtn, fontSize: 12, padH: 5, padV: 2, iconCompact: true);
        _collapseBtn.Pressed += OnCollapsePressed;
        _headerRow.AddChild(_collapseBtn);

        // Ultra-clean 3-line Gesture Guide (collapsible)
        _guideDivider = CreateDivider();
        _vbox.AddChild(_guideDivider);

        _guideBox = new VBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        _guideBox.AddThemeConstantOverride("separation", 3);
        _vbox.AddChild(_guideBox);

        string[] guideTexts =
        {
            "◯ Circle a node → \"What about here?\"",
            "✏ Draw 1+ lines → Grade or compare paths",
            "? Draw '?' or [Space] → \"I'm stuck, guide me\"",
        };
        for (int i = 0; i < 3; i++)
        {
            Label lbl = new Label
            {
                Text = guideTexts[i],
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                FocusMode = Control.FocusModeEnum.None,
            };
            Sts2Theme.StyleLabel(lbl, fontSize: 12, color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
            _guideLabels[i] = lbl;
            _guideBox.AddChild(lbl);
        }

        // Action Buttons Row: [Guide Me [Space]] [Clear]
        _actionsRow = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Pass,
            FocusMode = Control.FocusModeEnum.None,
        };
        _actionsRow.AddThemeConstantOverride("separation", 6);
        _vbox.AddChild(_actionsRow);

        _guideMeBtn = new Button
        {
            Text = "Guide Me [Space]",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleButton(_guideMeBtn, fontSize: 12, primary: false, padH: 8, padV: 4);
        _guideMeBtn.Pressed += OnGuideMePressed;
        _actionsRow.AddChild(_guideMeBtn);

        _clearBtn = new Button
        {
            Text = "Clear",
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleButton(_clearBtn, fontSize: 12, primary: false, padH: 8, padV: 4);
        _clearBtn.Pressed += OnClearPressed;
        _actionsRow.AddChild(_clearBtn);

        // Tactical Verdict feedback strip (shown when a route/circle/veto/compare/guide plan is active)
        _verdictDivider = CreateDivider();
        _verdictDivider.Visible = false;
        _vbox.AddChild(_verdictDivider);

        _verdictBox = new VBoxContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        _verdictBox.AddThemeConstantOverride("separation", 2);
        _vbox.AddChild(_verdictBox);

        _verdictTitleLabel = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleLabel(_verdictTitleLabel, fontSize: 13, color: Sts2Theme.GoldText, bold: true, outlineSize: 2);
        _verdictBox.AddChild(_verdictTitleLabel);

        _verdictDetailLabel = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleLabel(_verdictDetailLabel, fontSize: 12, color: Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        _verdictBox.AddChild(_verdictDetailLabel);

        _verdictRouteLabel = new Label
        {
            Text = "",
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleLabel(_verdictRouteLabel, fontSize: 11, color: Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        _verdictBox.AddChild(_verdictRouteLabel);

        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private static ColorRect CreateDivider() => new ColorRect
    {
        Color = Sts2Theme.HairlineDivider,
        CustomMinimumSize = new Vector2(0f, 1f),
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        MouseFilter = Control.MouseFilterEnum.Ignore,
        FocusMode = Control.FocusModeEnum.None,
    };

    // =========================================================================
    //  Public Hooks (MapDoodleCoordinator, TutorWhatIfController, TutorWhisperOverlay)
    // =========================================================================

    /// <summary>
    /// Called by <see cref="MapDoodleCoordinator"/> whenever the local human finishes a
    /// tactical drawing gesture (<see cref="MapStrokeIntent.RouteTrace"/>,
    /// <see cref="MapStrokeIntent.NodeCallout"/>, <see cref="MapStrokeIntent.NodeVeto"/>,
    /// or <see cref="MapStrokeIntent.QuestionMarkHelp"/>) while Live Tutor is active
    /// (works in Vanilla 1P, Spire Dojo, and Co-op!).
    /// </summary>
    public void OnHumanMapGesture(
        RunState run,
        NMapScreen mapScreen,
        ulong drawerPlayerId,
        MapStrokeClassification cls)
    {
        if (_disposed
            || !TutorWhatIfController.IsTutorEffectivelyEnabled
            || !TutorWhatIfController.IsSurfaceEnabled(TutorSurfaceKind.Map)
            || Entry.IsSmokeTest) return;
        if (run == null || mapScreen == null || cls == null) return;

        try
        {
            Player? localPlayer = ResolveLocalHumanPlayer(run);
            if (localPlayer == null) return;
            // Only respond to the local human's strokes (in Co-op ignore remote human peers if any)
            if (drawerPlayerId != 0UL && localPlayer.NetId != 0UL && localPlayer.NetId != drawerPlayerId)
            {
                return;
            }

            SyncFloorTracking(run);

            if (cls.Intent == MapStrokeIntent.QuestionMarkHelp)
            {
                AdvanceGuidedStep(run, mapScreen, triggerWhisper: true);
                Log.Info($"[TutorMapPath] QuestionMarkHelp (?) -> guided step {_guidedStepCount}");
                return;
            }

            TutorMapGraph? graph = BuildTutorMapGraph(run);
            if (graph == null) return;
            TutorMapPlayerState pState = BuildPlayerState(run, localPlayer);

            switch (cls.Intent)
            {
                case MapStrokeIntent.RouteTrace:
                    if (cls.TracedPath != null && cls.TracedPath.Count > 0)
                    {
                        List<TutorMapCoord> coords = new List<TutorMapCoord>(cls.TracedPath.Count);
                        for (int i = 0; i < cls.TracedPath.Count; i++)
                        {
                            coords.Add(ToTutorCoord(cls.TracedPath[i].coord));
                        }

                        _guidedStepCount = 0;
                        _activeObjective = null;
                        TutorMapPathPlan tracedPlan = TutorMapPathPlanner.SolveBidirectionalTrace(
                            graph, pState, coords, drawnTopDownHint: cls.IsDrawnTopDown, vetoedCoords: _floorVetoes);

                        HandleCandidateTrace(tracedPlan, graph, pState, mapScreen, run);
                        Log.Info($"[TutorMapPath] RouteTrace (topDown={cls.IsDrawnTopDown}, candidates={_candidateRoutes.Count}) -> {(_activeComparison != null ? _activeComparison.VerdictTitle : tracedPlan.VerdictTitle)}");
                    }
                    break;

                case MapStrokeIntent.NodeCallout:
                    if (cls.TargetNode != null)
                    {
                        TutorMapCoord target = ToTutorCoord(cls.TargetNode.coord);
                        _floorVetoes.Remove(target);
                        _candidateRoutes.Clear();
                        _activeComparison = null;
                        _guidedStepCount = 0;
                        _activeObjective = target;

                        TutorMapPathPlan circlePlan = TutorMapPathPlanner.SolveBackpropThroughNode(
                            graph, pState, target, vetoedCoords: _floorVetoes);
                        ApplyActivePlan(circlePlan, comparison: null, mapScreen, run, triggerWhisper: true);
                        Log.Info($"[TutorMapPath] CircleObjective ({target.Row},{target.Col}) -> {circlePlan.Grade}: {circlePlan.VerdictTitle}");
                    }
                    break;

                case MapStrokeIntent.NodeVeto:
                    if (cls.TargetNode != null)
                    {
                        TutorMapCoord vetoed = ToTutorCoord(cls.TargetNode.coord);
                        _floorVetoes.Add(vetoed);
                        if (_activeObjective.HasValue && _activeObjective.Value.Equals(vetoed))
                        {
                            _activeObjective = null;
                        }
                        _candidateRoutes.Clear();
                        _activeComparison = null;
                        _guidedStepCount = 0;

                        TutorMapPathPlan vetoPlan = TutorMapPathPlanner.SolveWithVeto(
                            graph, pState, _floorVetoes, vetoed, activeObjectiveCoord: _activeObjective);
                        ApplyActivePlan(vetoPlan, comparison: null, mapScreen, run, triggerWhisper: true);
                        Log.Info($"[TutorMapPath] NodeVeto ({vetoed.Row},{vetoed.Col}) -> {vetoPlan.Grade}: {vetoPlan.VerdictTitle}");
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[TutorMapPath] OnHumanMapGesture error: {ex.Message}");
        }
    }

    private void HandleCandidateTrace(
        TutorMapPathPlan tracedPlan,
        TutorMapGraph graph,
        TutorMapPlayerState pState,
        NMapScreen mapScreen,
        RunState run)
    {
        if (!tracedPlan.IsReachable)
        {
            // Keep existing candidates intact if user grazed an unreachable branch, just surface unreachable cleanly
            ApplyActivePlan(tracedPlan, comparison: null, mapScreen, run, triggerWhisper: true);
            return;
        }

        // Deduplicate against already-drawn candidate routes on this floor
        int replacedIdx = -1;
        for (int i = 0; i < _candidateRoutes.Count; i++)
        {
            if (TutorMapPathPlanner.ArePathsSubstantiallySame(_candidateRoutes[i].FullPath, tracedPlan.FullPath))
            {
                _candidateRoutes[i] = tracedPlan;
                replacedIdx = i;
                break;
            }
        }

        if (replacedIdx < 0)
        {
            if (_candidateRoutes.Count >= MaxCandidateRoutes)
            {
                _candidateRoutes.RemoveAt(0);
            }
            _candidateRoutes.Add(tracedPlan);
        }

        if (_candidateRoutes.Count >= 2)
        {
            TutorCandidateComparison cmp = TutorMapPathPlanner.CompareCandidateRoutes(graph, pState, _candidateRoutes);
            TutorMapPathPlan primaryPlan = cmp.WinnerPlan ?? tracedPlan;
            ApplyActivePlan(primaryPlan, comparison: cmp, mapScreen, run, triggerWhisper: true);
        }
        else
        {
            ApplyActivePlan(tracedPlan, comparison: null, mapScreen, run, triggerWhisper: true);
        }
    }

    /// <summary>
    /// Called when <see cref="TutorWhatIfController"/> finishes evaluating SpireNet's map entry
    /// probabilities/logits off-thread, so an active guided step refreshes with exact SpireNet %.
    /// </summary>
    public void HideImmediate()
    {
        if (_disposed) return;
        _spaceKeyWasDown = false;
        SetChalkVisible(false);
        HideImmediateOrFade(dt: 0f, immediate: true);
    }

    public void OnMapSpireNetEvalReady()
    {
        if (_disposed
            || _guidedStepCount <= 0
            || !TutorWhatIfController.IsTutorEffectivelyEnabled
            || !TutorWhatIfController.IsSurfaceEnabled(TutorSurfaceKind.Map)) return;
        RunManager? rm = RunManager.Instance;
        RunState? run = rm != null && rm.IsInProgress ? rm.State : null;
        NMapScreen? mapScreen = NMapScreen.Instance;
        if (run == null || mapScreen == null || !GodotObject.IsInstanceValid(mapScreen) || !mapScreen.IsOpen) return;

        RenderGuidedStep(run, mapScreen, _guidedStepCount, triggerWhisper: false);
    }

    /// <summary>
    /// Supplies a grounded, non-blocking map pathing verdict to <see cref="TutorWhisperOverlay"/>
    /// for a few seconds after a pathing gesture, comparison, or Guide Me step whenever the user
    /// is not actively hovering a specific map point.
    /// </summary>
    public bool TryGetWhisperVerdict(out HoverWhisperVerdict verdict)
    {
        verdict = default;
        if (_disposed || (_activePlan == null && _activeComparison == null)
            || !TutorWhatIfController.IsTutorEffectivelyEnabled
            || !TutorWhatIfController.IsSurfaceEnabled(TutorSurfaceKind.Map)
            || Entry.IsSmokeTest)
        {
            return false;
        }

        NMapScreen? mapScreen = NMapScreen.Instance;
        if (mapScreen == null || !GodotObject.IsInstanceValid(mapScreen) || !mapScreen.IsOpen)
        {
            return false;
        }

        ulong nowMs = Time.GetTicksMsec();
        if (nowMs >= _whisperExpiresAtMs)
        {
            return false;
        }

        if (_activeComparison != null && _activeComparison.WinnerPlan != null)
        {
            TutorMapPathPlan win = _activeComparison.WinnerPlan;
            HoverWhisperTier cmpTier = win.Grade == TutorRouteGrade.Risky
                ? HoverWhisperTier.Blunder
                : HoverWhisperTier.GmPick;
            string cmpBody = string.IsNullOrWhiteSpace(win.RouteSummary)
                ? _activeComparison.VerdictDetail
                : $"{_activeComparison.VerdictDetail}\n★ {win.RouteSummary}";

            verdict = new HoverWhisperVerdict
            {
                Tier = cmpTier,
                SurfaceName = "MapPathing",
                Header = $"★ {_activeComparison.VerdictTitle}",
                Body = cmpBody,
                CacheKey = $"map_cmp_{_trackedAct}_{_trackedFloor}_{_planRevision}",
                Context = null,
            };
            return true;
        }

        TutorMapPathPlan plan = _activePlan!;
        HoverWhisperTier tier = plan.Grade switch
        {
            TutorRouteGrade.GmOptimal or TutorRouteGrade.Strong => HoverWhisperTier.GmPick,
            TutorRouteGrade.GoodPivot => HoverWhisperTier.CloseAlternative,
            _ => HoverWhisperTier.Blunder,
        };

        string icon = plan.Grade switch
        {
            TutorRouteGrade.GmOptimal or TutorRouteGrade.Strong => "★",
            TutorRouteGrade.GoodPivot => "✦",
            TutorRouteGrade.Risky => "⚠",
            _ => "⊘",
        };

        string body = string.IsNullOrWhiteSpace(plan.RouteSummary)
            ? plan.VerdictDetail
            : $"{plan.VerdictDetail}\n{plan.RouteSummary}";

        verdict = new HoverWhisperVerdict
        {
            Tier = tier,
            SurfaceName = "MapPathing",
            Header = $"{icon} {plan.VerdictTitle}",
            Body = body,
            CacheKey = $"map_path_{_trackedAct}_{_trackedFloor}_{_planRevision}",
            Context = null,
        };
        return true;
    }

    // =========================================================================
    //  Per-Frame Tick (Zero Allocations in Steady State)
    // =========================================================================

    public void Tick()
    {
        if (_disposed || !GodotObject.IsInstanceValid(_layer) || !GodotObject.IsInstanceValid(_card))
        {
            return;
        }

        ulong nowMs = Time.GetTicksMsec();
        float dt = _lastTickMs > 0UL && nowMs >= _lastTickMs
            ? Math.Clamp((nowMs - _lastTickMs) / 1000f, 0f, 0.1f)
            : 0.016f;
        _lastTickMs = nowMs;

        RunManager? rm = RunManager.Instance;
        RunState? run = (rm != null && rm.IsInProgress && rm.State != null && !rm.State.IsGameOver) ? rm.State : null;
        if (run == null)
        {
            _spaceKeyWasDown = false;
            if (_trackedRoom != null || _activePlan != null || _floorVetoes.Count > 0)
            {
                ResetFloorState();
            }
            HideImmediateOrFade(dt, immediate: true);
            SetChalkVisible(false);
            return;
        }

        SyncFloorTracking(run);

        NMapScreen? mapScreen = NMapScreen.Instance;
        bool mapOpen = mapScreen != null
            && GodotObject.IsInstanceValid(mapScreen)
            && mapScreen.IsOpen;

        bool tutorEnabled = TutorWhatIfController.IsTutorEffectivelyEnabled
            && TutorWhatIfController.IsSurfaceEnabled(TutorSurfaceKind.Map)
            && !Entry.IsSmokeTest;
        bool shouldShow = tutorEnabled && mapOpen;

        if (!shouldShow)
        {
            _spaceKeyWasDown = false;
            SetChalkVisible(false);
            HideImmediateOrFade(dt, immediate: !tutorEnabled);
            return;
        }

        // Poll [Space] hotkey for "I'm stuck, guide me" step-by-step progression on Map Screen
        PollSpaceGuideHotkey(run, mapScreen!);

        // Map is open & Live Tutor is ON!
        if (!_fontsAppliedOnce)
        {
            Sts2Theme.EnsureFontsLoaded();
            if (Sts2Theme.BodyFont != null)
            {
                _fontsAppliedOnce = true;
                ApplyFontsAndSizing(_layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f), force: true);
            }
        }

        Vector2 vpSize = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        if (vpSize != _lastViewportSize)
        {
            _lastViewportSize = vpSize;
            ApplyFontsAndSizing(vpSize, force: false);
            _layoutDirty = true;
        }

        bool justOpened = !_wasShowing;
        _wasShowing = true;

        // Reattach scrollable chalk layer if NMapScreen instance changed
        if (!ReferenceEquals(mapScreen, _attachedMapScreen) || _chalkLayer == null || !GodotObject.IsInstanceValid(_chalkLayer))
        {
            AttachChalkLayer(mapScreen!);
            if (_activePlan != null || _activeComparison != null)
            {
                _chalkDirty = true;
            }
        }

        if (_chalkDirty && (_activePlan != null || _activeComparison != null))
        {
            _chalkDirty = false;
            RedrawChalk(mapScreen!, run);
        }
        SetChalkVisible(_activePlan != null || _activeComparison != null);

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

        _alpha = Math.Min(1f, _alpha + dt / FadeInSec);
        if (!_card.Visible)
        {
            _card.Visible = true;
        }
        ApplyAlphaIfChanged();
    }

    private void PollSpaceGuideHotkey(RunState run, NMapScreen mapScreen)
    {
        bool spaceDown = Input.IsPhysicalKeyPressed(Key.Space);
        bool risingEdge = spaceDown && !_spaceKeyWasDown;
        _spaceKeyWasDown = spaceDown;
        if (!risingEdge) return;

        if (Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Meta) || Input.IsKeyPressed(Key.Alt))
            return;
        if (Entry.Comms?.IsChatActive == true) return;
        if (Entry.OptionsOverlay?.IsVisible == true
            || Entry.BotHub?.IsVisible == true
            || Entry.TutorOverlay?.IsBlockingModalVisible == true)
            return;

        try
        {
            if (Engine.GetMainLoop() is SceneTree tree)
            {
                Control? focused = tree.Root?.GetViewport()?.GuiGetFocusOwner();
                if (focused is LineEdit or TextEdit) return;
            }
        }
        catch { }

        AdvanceGuidedStep(run, mapScreen, triggerWhisper: true);
    }

    // =========================================================================
    //  Button Callbacks & Guided Step Progression
    // =========================================================================

    private void OnCollapsePressed()
    {
        _collapsed = !_collapsed;
        _guideDivider.Visible = !_collapsed;
        _guideBox.Visible = !_collapsed;
        _collapseBtn.Text = _collapsed ? "?" : "−";
        _layoutDirty = true;
    }

    private void OnGuideMePressed()
    {
        RunManager? rm = RunManager.Instance;
        RunState? run = rm != null && rm.IsInProgress ? rm.State : null;
        NMapScreen? mapScreen = NMapScreen.Instance;
        if (run == null || mapScreen == null || !GodotObject.IsInstanceValid(mapScreen) || !mapScreen.IsOpen)
        {
            return;
        }

        AdvanceGuidedStep(run, mapScreen, triggerWhisper: true);
    }

    private void OnClearPressed()
    {
        ClearVisualPlan(clearVetoes: true);
    }

    private void AdvanceGuidedStep(RunState run, NMapScreen mapScreen, bool triggerWhisper)
    {
        _candidateRoutes.Clear();
        _activeComparison = null;
        _activeObjective = null;

        int nextStep;
        if (_guidedStepCount <= 0)
        {
            nextStep = 1;
        }
        else if (_activePlan?.ActionKind == TutorPathActionKind.GuidedStep
                 && _activePlan.GuidedTotalSteps > 0
                 && _guidedStepCount >= _activePlan.GuidedTotalSteps)
        {
            // Wrap cleanly back to Step 1 after full Boss path so player can walk up again anytime
            nextStep = 1;
        }
        else
        {
            nextStep = _guidedStepCount + 1;
        }

        RenderGuidedStep(run, mapScreen, nextStep, triggerWhisper);
    }

    private void RenderGuidedStep(RunState run, NMapScreen mapScreen, int stepCount, bool triggerWhisper)
    {
        Player? localPlayer = ResolveLocalHumanPlayer(run);
        if (localPlayer == null) return;
        TutorMapGraph? graph = BuildTutorMapGraph(run);
        if (graph == null) return;
        TutorMapPlayerState pState = BuildPlayerState(run, localPlayer);

        TutorMapPathPlan stepPlan = TutorMapPathPlanner.BuildGuidedStepPlan(graph, pState, stepCount, _floorVetoes);
        _guidedStepCount = stepPlan.GuidedStepIndex;
        ApplyActivePlan(stepPlan, comparison: null, mapScreen, run, triggerWhisper);
    }

    private void ApplyActivePlan(
        TutorMapPathPlan plan,
        TutorCandidateComparison? comparison,
        NMapScreen mapScreen,
        RunState run,
        bool triggerWhisper)
    {
        _activePlan = plan;
        _activeComparison = comparison;
        _planRevision++;
        if (triggerWhisper)
        {
            _whisperExpiresAtMs = Time.GetTicksMsec() + WhisperHoldDurationMs;
        }

        UpdateGuideButtonStyle();
        UpdateVerdictUi(plan, comparison);

        if (!ReferenceEquals(mapScreen, _attachedMapScreen) || _chalkLayer == null || !GodotObject.IsInstanceValid(_chalkLayer))
        {
            AttachChalkLayer(mapScreen);
        }
        RedrawChalk(mapScreen, run);
        SetChalkVisible(true);
        _layoutDirty = true;
    }

    private void ClearVisualPlan(bool clearVetoes)
    {
        if (clearVetoes)
        {
            _floorVetoes.Clear();
        }
        _candidateRoutes.Clear();
        _activeComparison = null;
        _activeObjective = null;
        _activePlan = null;
        _guidedStepCount = 0;
        _whisperExpiresAtMs = 0UL;
        _chalkDirty = false;
        ClearChalkChildren();
        SetChalkVisible(false);
        UpdateGuideButtonStyle();
        UpdateVerdictUi(null, null);
        _layoutDirty = true;
    }

    private void SyncFloorTracking(RunState run)
    {
        if (!ReferenceEquals(run.CurrentRoom, _trackedRoom)
            || run.CurrentActIndex != _trackedAct
            || run.TotalFloor != _trackedFloor)
        {
            _trackedRoom = run.CurrentRoom;
            _trackedAct = run.CurrentActIndex;
            _trackedFloor = run.TotalFloor;
            ClearVisualPlan(clearVetoes: true);
        }
    }

    private void ResetFloorState()
    {
        _trackedRoom = null;
        _trackedAct = -1;
        _trackedFloor = -1;
        ClearVisualPlan(clearVetoes: true);
        DetachChalkLayer();
    }

    private void UpdateGuideButtonStyle()
    {
        if (!GodotObject.IsInstanceValid(_guideMeBtn)) return;
        float scale = _lastUiScale > 0f ? _lastUiScale : 1f;
        int btnFont = Sts2Theme.ScaledFont(12, scale);
        bool activeGuide = _guidedStepCount > 0 && _activePlan?.ActionKind == TutorPathActionKind.GuidedStep;
        if (!activeGuide)
        {
            _guideMeBtn.Text = "Guide Me [Space]";
        }
        else if (_activePlan != null && _activePlan.GuidedTotalSteps > 0 && _guidedStepCount >= _activePlan.GuidedTotalSteps)
        {
            _guideMeBtn.Text = "Full Path ✓ [Space]";
        }
        else
        {
            _guideMeBtn.Text = "Next Step [Space]";
        }
        Sts2Theme.StyleButton(_guideMeBtn, fontSize: btnFont, primary: activeGuide, padH: 8, padV: 4);
    }

    private void UpdateVerdictUi(TutorMapPathPlan? plan, TutorCandidateComparison? comparison)
    {
        if (plan == null && comparison == null)
        {
            _verdictDivider.Visible = false;
            _verdictBox.Visible = false;
            _verdictTitleLabel.Text = "";
            _verdictDetailLabel.Text = "";
            _verdictRouteLabel.Text = "";
            _verdictRouteLabel.Visible = false;
            return;
        }

        float scale = _lastUiScale > 0f ? _lastUiScale : 1f;

        if (comparison != null && comparison.WinnerPlan != null)
        {
            TutorMapPathPlan win = comparison.WinnerPlan;
            Color cmpColor = win.Grade == TutorRouteGrade.Risky ? VerdictAmberAccent : Sts2Theme.GoldText;
            _verdictTitleLabel.Text = $"★ {comparison.VerdictTitle} ({comparison.Candidates.Count} paths)";
            Sts2Theme.StyleLabel(_verdictTitleLabel, Sts2Theme.ScaledFont(13, scale), cmpColor, bold: true, outlineSize: 2);
            _verdictDetailLabel.Text = comparison.VerdictDetail;
            _verdictRouteLabel.Text = string.IsNullOrWhiteSpace(win.RouteSummary) ? "" : $"Best: {win.RouteSummary}";
            _verdictRouteLabel.Visible = !string.IsNullOrWhiteSpace(_verdictRouteLabel.Text);
            _verdictDivider.Visible = true;
            _verdictBox.Visible = true;
            return;
        }

        TutorMapPathPlan p = plan!;
        string icon = p.Grade switch
        {
            TutorRouteGrade.GmOptimal or TutorRouteGrade.Strong => "★",
            TutorRouteGrade.GoodPivot => "✦",
            TutorRouteGrade.Risky => "⚠",
            _ => "⊘",
        };
        Color titleColor = p.Grade switch
        {
            TutorRouteGrade.GmOptimal or TutorRouteGrade.Strong => Sts2Theme.GoldText,
            TutorRouteGrade.GoodPivot => VerdictTealAccent,
            TutorRouteGrade.Risky => VerdictAmberAccent,
            _ => VerdictCrimsonAccent,
        };

        _verdictTitleLabel.Text = $"{icon} {p.VerdictTitle}";
        Sts2Theme.StyleLabel(_verdictTitleLabel, Sts2Theme.ScaledFont(13, scale), titleColor, bold: true, outlineSize: 2);
        _verdictDetailLabel.Text = p.VerdictDetail;
        _verdictRouteLabel.Text = p.RouteSummary;
        _verdictRouteLabel.Visible = !string.IsNullOrWhiteSpace(p.RouteSummary);
        _verdictDivider.Visible = true;
        _verdictBox.Visible = true;
    }

    // =========================================================================
    //  Dedicated Scrollable Godot Line2D Chalk/Ink Layer
    // =========================================================================

    private void AttachChalkLayer(NMapScreen mapScreen)
    {
        DetachChalkLayer();

        Node? parent = null;
        try
        {
            if (mapScreen.Drawings != null && GodotObject.IsInstanceValid(mapScreen.Drawings))
            {
                parent = mapScreen.Drawings.GetParent();
            }
            parent ??= mapScreen._mapContainer;
        }
        catch { }

        if (parent == null || !GodotObject.IsInstanceValid(parent)) return;

        Node? existing = parent.GetNodeOrNull("BotTheSpireTutorChalkLayer");
        if (existing != null && GodotObject.IsInstanceValid(existing))
        {
            existing.GetParent()?.RemoveChild(existing);
            existing.QueueFree();
        }

        _chalkLayer = new Node2D
        {
            Name = "BotTheSpireTutorChalkLayer",
            ZIndex = 15,
            Visible = false,
        };
        parent.AddChild(_chalkLayer);
        _attachedMapScreen = mapScreen;
        _chalkCoordSpace = parent as CanvasItem ?? mapScreen.Drawings;
    }

    private void DetachChalkLayer()
    {
        if (_chalkLayer != null)
        {
            try
            {
                if (GodotObject.IsInstanceValid(_chalkLayer))
                {
                    _chalkLayer.GetParent()?.RemoveChild(_chalkLayer);
                    _chalkLayer.QueueFree();
                }
            }
            catch { }
            _chalkLayer = null;
        }
        _attachedMapScreen = null;
        _chalkCoordSpace = null;
    }

    private void ClearChalkChildren()
    {
        if (_chalkLayer == null || !GodotObject.IsInstanceValid(_chalkLayer)) return;
        int n = _chalkLayer.GetChildCount();
        for (int i = n - 1; i >= 0; i--)
        {
            Node child = _chalkLayer.GetChild(i);
            _chalkLayer.RemoveChild(child);
            child.QueueFree();
        }
    }

    private void SetChalkVisible(bool visible)
    {
        if (_chalkLayer != null && GodotObject.IsInstanceValid(_chalkLayer) && _chalkLayer.Visible != visible)
        {
            _chalkLayer.Visible = visible;
        }
    }

    private void RedrawChalk(NMapScreen mapScreen, RunState run)
    {
        if (_chalkLayer == null || !GodotObject.IsInstanceValid(_chalkLayer)) return;
        if (_chalkCoordSpace == null || !GodotObject.IsInstanceValid(_chalkCoordSpace)) return;

        ClearChalkChildren();

        Transform2D layerInv;
        try
        {
            layerInv = _chalkCoordSpace.GetGlobalTransform().Inverse();
        }
        catch
        {
            return;
        }

        Dictionary<TutorMapCoord, (Vector2 Center, float Radius, MapPoint Point)> geo =
            new Dictionary<TutorMapCoord, (Vector2, float, MapPoint)>(64);

        void ResolveCoord(TutorMapCoord tc)
        {
            if (geo.ContainsKey(tc)) return;
            MapPoint? mp = FindMapPointByCoord(run, tc);
            if (mp == null) return;
            NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, mp);
            if (ui == null || !GodotObject.IsInstanceValid(ui)) return;

            try
            {
                Transform2D ptXf = ui.GetGlobalTransform();
                Vector2 localCenter = ui.PivotOffset.LengthSquared() > 0.01f ? ui.PivotOffset : ui.Size * 0.5f;
                Vector2 center = layerInv * (ptXf * localCenter);
                if (!float.IsFinite(center.X) || !float.IsFinite(center.Y)) return;

                float halfSpan = MathF.Max(ui.Size.X, ui.Size.Y) * 0.5f;
                if (halfSpan < 20f) halfSpan = 34f;
                Vector2 edgePt = layerInv * (ptXf * (localCenter + new Vector2(halfSpan, 0f)));
                float radius = mp.PointType == MapPointType.Boss
                    ? Math.Clamp(center.DistanceTo(edgePt), 44f, 84f)
                    : Math.Clamp(center.DistanceTo(edgePt), 26f, 44f);
                geo[tc] = (center, radius, mp);
            }
            catch { }
        }

        // Head-to-head multi-line comparison rendering:
        // Draw runner-up paths first in muted cool/amber secondary chalk, then winner on top in bold Tutor Gold!
        if (_activeComparison != null && _activeComparison.Candidates.Count >= 2 && _activeComparison.WinnerPlan != null)
        {
            TutorCandidateComparison cmp = _activeComparison;
            for (int c = 0; c < cmp.Candidates.Count; c++)
            {
                TutorMapPathPlan cp = cmp.Candidates[c];
                for (int i = 0; i < cp.FullPath.Count; i++) ResolveCoord(cp.FullPath[i]);
                for (int i = 0; i < cp.RiskyPinchCoords.Count; i++) ResolveCoord(cp.RiskyPinchCoords[i]);
                for (int i = 0; i < cp.VetoedCoords.Count; i++) ResolveCoord(cp.VetoedCoords[i]);
            }

            // 1. Draw runner-up paths (muted secondary chalk)
            int secondaryIdx = 0;
            for (int r = cmp.RankedCandidateIndices.Count - 1; r >= 1; r--)
            {
                int candIdx = cmp.RankedCandidateIndices[r];
                TutorMapPathPlan runner = cmp.Candidates[candIdx];
                if (!runner.IsReachable || runner.FullPath.Count == 0) continue;

                Color mutedColor = (secondaryIdx++ % 2 == 0) ? RunnerUpSlateColor : RunnerUpAmberColor;
                DrawSecondaryComparisonRoute(runner, geo, run, mutedColor, labelText: $"#{candIdx + 1}");
            }

            // 2. Draw winning route bold on top in bright Tutor Gold!
            TutorMapPathPlan winner = cmp.WinnerPlan;
            DrawSinglePlanChalk(winner, geo, run, boldGoldOverride: true);
            if (winner.FullPath.Count > 0 && geo.TryGetValue(winner.FullPath[0], out var gWin))
            {
                AddChalkBadgeLabel(
                    gWin.Center + new Vector2(gWin.Radius + 10f, -14f),
                    $"★ Path {cmp.WinnerIndex + 1}",
                    Sts2Theme.GoldText);
            }
            return;
        }

        if (_activePlan == null) return;

        TutorMapPathPlan plan = _activePlan;
        for (int i = 0; i < plan.FullPath.Count; i++) ResolveCoord(plan.FullPath[i]);
        for (int i = 0; i < plan.RiskyPinchCoords.Count; i++) ResolveCoord(plan.RiskyPinchCoords[i]);
        for (int i = 0; i < plan.VetoedCoords.Count; i++) ResolveCoord(plan.VetoedCoords[i]);
        if (plan.ObjectiveCoord.HasValue) ResolveCoord(plan.ObjectiveCoord.Value);
        if (plan.NearestAlternativeCoord.HasValue) ResolveCoord(plan.NearestAlternativeCoord.Value);

        DrawSinglePlanChalk(plan, geo, run, boldGoldOverride: false);
    }

    private void DrawSecondaryComparisonRoute(
        TutorMapPathPlan runner,
        Dictionary<TutorMapCoord, (Vector2 Center, float Radius, MapPoint Point)> geo,
        RunState run,
        Color mutedColor,
        string labelText)
    {
        for (int i = 0; i < runner.Edges.Count; i++)
        {
            TutorPathEdge edge = runner.Edges[i];
            if (!geo.TryGetValue(edge.From, out var gFrom) || !geo.TryGetValue(edge.To, out var gTo)) continue;

            Vector2 delta = gTo.Center - gFrom.Center;
            float dist = delta.Length();
            if (!float.IsFinite(dist) || dist < 12f) continue;
            Vector2 dir = delta / dist;

            float trimStart = MathF.Min(gFrom.Radius * 0.72f, dist * 0.28f);
            float trimEnd = MathF.Min(gTo.Radius * 0.72f, dist * 0.28f);
            Vector2 p0 = gFrom.Center + dir * trimStart;
            Vector2 p1 = gTo.Center - dir * trimEnd;

            ulong seed = BuildVisualSeed(run.CurrentActIndex, run.TotalFloor, edge.From, edge.To) ^ 0x3311UL;
            Vector2[] wobbly = BuildWobblyPolyline(p0, p1, seed, jitterPx: 1.8f, bowScale: 0.055f);

            Color edgeColor = edge.Kind == TutorPathSegmentKind.RiskyPinch
                ? new Color(RiskAmberColor.R, RiskAmberColor.G, RiskAmberColor.B, 0.78f)
                : mutedColor;
            AddDashedChalkLine(wobbly, edgeColor, width: 3.4f, dashLen: 15f, gapLen: 10f);
        }

        if (runner.FullPath.Count > 0 && geo.TryGetValue(runner.FullPath[0], out var gStart))
        {
            AddChalkBadgeLabel(
                gStart.Center + new Vector2(-gStart.Radius - 32f, -12f),
                labelText,
                mutedColor);
        }
    }

    private void DrawSinglePlanChalk(
        TutorMapPathPlan plan,
        Dictionary<TutorMapCoord, (Vector2 Center, float Radius, MapPoint Point)> geo,
        RunState run,
        bool boldGoldOverride)
    {
        Vector2 lastTip = Vector2.Zero;
        Vector2 lastDir = new Vector2(0f, -1f);
        bool hasTip = false;
        float goldW = boldGoldOverride ? 5.6f : 4.8f;

        // 1. Draw route edges (solid gold, cyan/gold dashed backprop, or amber/red risky pinch)
        for (int i = 0; i < plan.Edges.Count; i++)
        {
            TutorPathEdge edge = plan.Edges[i];
            if (!geo.TryGetValue(edge.From, out var gFrom) || !geo.TryGetValue(edge.To, out var gTo)) continue;

            Vector2 delta = gTo.Center - gFrom.Center;
            float dist = delta.Length();
            if (!float.IsFinite(dist) || dist < 12f) continue;
            Vector2 dir = delta / dist;

            float trimStart = MathF.Min(gFrom.Radius * 0.72f, dist * 0.28f);
            float trimEnd = MathF.Min(gTo.Radius * 0.72f, dist * 0.28f);
            Vector2 p0 = gFrom.Center + dir * trimStart;
            Vector2 p1 = gTo.Center - dir * trimEnd;

            ulong seed = BuildVisualSeed(run.CurrentActIndex, run.TotalFloor, edge.From, edge.To);
            Vector2[] wobbly = BuildWobblyPolyline(p0, p1, seed, jitterPx: 2.0f, bowScale: 0.045f);

            switch (edge.Kind)
            {
                case TutorPathSegmentKind.AutoCompletedBackprop:
                    if (boldGoldOverride)
                    {
                        AddSolidChalkLine(wobbly, GoldChalkColor, width: goldW);
                    }
                    else
                    {
                        AddDashedChalkLine(wobbly, BackpropCyanColor, width: 4.4f, dashLen: 18f, gapLen: 11f);
                    }
                    break;
                case TutorPathSegmentKind.RiskyPinch:
                    AddSolidChalkLine(wobbly, RiskAmberColor, width: 5.2f);
                    break;
                default:
                    AddSolidChalkLine(wobbly, GoldChalkColor, width: goldW);
                    break;
            }

            if (i == plan.Edges.Count - 1)
            {
                lastTip = p1;
                lastDir = dir;
                hasTip = true;
            }
        }

        // 2. Entry node chalk ring + crisp V-arrowhead at destination
        if (plan.FullPath.Count > 0 && geo.TryGetValue(plan.FullPath[0], out var gStart))
        {
            Color startColor = (!boldGoldOverride && plan.Edges.Count > 0 && plan.Edges[0].Kind == TutorPathSegmentKind.AutoCompletedBackprop)
                ? BackpropCyanColor
                : GoldChalkColor;
            ulong sSeed = BuildVisualSeed(run.CurrentActIndex, run.TotalFloor, plan.FullPath[0], plan.FullPath[0]);
            AddSolidChalkLine(BuildWobblyCircle(gStart.Center, gStart.Radius * 0.98f, sSeed, wobble: 0.045f), startColor, width: boldGoldOverride ? 4.8f : 4.2f);
        }

        if (hasTip)
        {
            Color tipColor = (!boldGoldOverride && plan.Edges.Count > 0 && plan.Edges[plan.Edges.Count - 1].Kind == TutorPathSegmentKind.AutoCompletedBackprop)
                ? BackpropCyanColor
                : GoldChalkColor;
            AddArrowhead(lastTip, lastDir, tipColor, wingLen: 17f);
        }

        // 3. Objective / Guided Step focus halo ring
        if (plan.ObjectiveCoord.HasValue && geo.TryGetValue(plan.ObjectiveCoord.Value, out var gObj))
        {
            ulong oSeed = BuildVisualSeed(run.CurrentActIndex, run.TotalFloor, plan.ObjectiveCoord.Value, new TutorMapCoord(77, 77));
            Color objColor = !plan.IsReachable
                ? VerdictCrimsonAccent
                : (plan.ActionKind == TutorPathActionKind.GuidedStep ? GoldChalkColor : ObjectiveCyanAccent);
            AddSolidChalkLine(BuildWobblyCircle(gObj.Center, gObj.Radius * 1.14f, oSeed, wobble: 0.04f), objColor, width: 4.6f);
            if (plan.IsReachable)
            {
                AddSolidChalkLine(BuildWobblyCircle(gObj.Center, gObj.Radius * 0.90f, oSeed ^ 0x55AAUL, wobble: 0.03f), GoldChalkColor, width: 3.4f);
            }
        }

        // 4. Nearest legal alternative ring when unreachable
        if (!plan.IsReachable && plan.NearestAlternativeCoord.HasValue && geo.TryGetValue(plan.NearestAlternativeCoord.Value, out var gAlt))
        {
            ulong aSeed = BuildVisualSeed(run.CurrentActIndex, run.TotalFloor, plan.NearestAlternativeCoord.Value, new TutorMapCoord(88, 88));
            AddDashedChalkLine(BuildWobblyCircle(gAlt.Center, gAlt.Radius * 1.10f, aSeed, wobble: 0.035f), BackpropCyanColor, width: 4.2f, dashLen: 14f, gapLen: 9f);
        }

        // 5. Amber/Red warning rings on every risky pinch node (low-HP Elite before Campfire, etc.)
        for (int i = 0; i < plan.RiskyPinchCoords.Count; i++)
        {
            TutorMapCoord pc = plan.RiskyPinchCoords[i];
            if (!geo.TryGetValue(pc, out var gPinch)) continue;
            ulong pSeed = BuildVisualSeed(run.CurrentActIndex, run.TotalFloor, pc, new TutorMapCoord(99, 13));
            AddSolidChalkLine(BuildWobblyCircle(gPinch.Center, gPinch.Radius * 1.16f, pSeed, wobble: 0.055f), RiskAmberColor, width: 4.8f);
        }

        // 6. Subtle '✕' chalk marks on every vetoed node
        for (int i = 0; i < plan.VetoedCoords.Count; i++)
        {
            TutorMapCoord vc = plan.VetoedCoords[i];
            if (!geo.TryGetValue(vc, out var gVeto)) continue;
            float r = gVeto.Radius * 0.78f;
            ulong vSeed = BuildVisualSeed(run.CurrentActIndex, run.TotalFloor, vc, new TutorMapCoord(66, 66));
            Vector2[] bar1 = BuildWobblyPolyline(
                gVeto.Center + new Vector2(-r, -r),
                gVeto.Center + new Vector2(r, r),
                vSeed, jitterPx: 1.6f, bowScale: 0.03f);
            Vector2[] bar2 = BuildWobblyPolyline(
                gVeto.Center + new Vector2(r, -r),
                gVeto.Center + new Vector2(-r, r),
                vSeed ^ 0x9E3779B97F4A7C15UL, jitterPx: 1.6f, bowScale: 0.03f);
            AddSolidChalkLine(bar1, VetoCrimsonColor, width: 4.0f);
            AddSolidChalkLine(bar2, VetoCrimsonColor, width: 4.0f);
        }
    }

    private void AddChalkBadgeLabel(Vector2 pos, string text, Color color)
    {
        if (_chalkLayer == null || string.IsNullOrWhiteSpace(text)) return;
        Label lbl = new Label
        {
            Text = text,
            Position = pos,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
        };
        Sts2Theme.StyleLabel(lbl, fontSize: 16, color: color, bold: true, outlineSize: 3);
        lbl.AddThemeColorOverride("font_outline_color", Sts2Theme.CrispBlackOutline);
        _chalkLayer.AddChild(lbl);
    }

    private void AddSolidChalkLine(Vector2[] pts, Color color, float width)
    {
        if (_chalkLayer == null || pts.Length < 2) return;

        Line2D halo = new Line2D
        {
            Points = pts,
            Width = width + 3.6f,
            DefaultColor = ChalkHaloColor,
            JointMode = Line2D.LineJointMode.Round,
            BeginCapMode = Line2D.LineCapMode.Round,
            EndCapMode = Line2D.LineCapMode.Round,
            Antialiased = true,
        };
        _chalkLayer.AddChild(halo);

        Line2D core = new Line2D
        {
            Points = pts,
            Width = width,
            DefaultColor = color,
            JointMode = Line2D.LineJointMode.Round,
            BeginCapMode = Line2D.LineCapMode.Round,
            EndCapMode = Line2D.LineCapMode.Round,
            Antialiased = true,
        };
        _chalkLayer.AddChild(core);
    }

    private void AddDashedChalkLine(Vector2[] pts, Color color, float width, float dashLen, float gapLen)
    {
        if (_chalkLayer == null || pts.Length < 2) return;

        List<Vector2> currentDash = new List<Vector2>(8);
        bool drawing = true;
        float remaining = dashLen;
        currentDash.Add(pts[0]);

        for (int i = 1; i < pts.Length; i++)
        {
            Vector2 a = pts[i - 1];
            Vector2 b = pts[i];
            float segLen = a.DistanceTo(b);
            if (segLen < 0.01f) continue;

            float consumed = 0f;
            while (consumed < segLen)
            {
                float step = MathF.Min(remaining, segLen - consumed);
                consumed += step;
                remaining -= step;
                Vector2 p = a.Lerp(b, consumed / segLen);

                if (drawing)
                {
                    currentDash.Add(p);
                }

                if (remaining <= 0.01f)
                {
                    if (drawing && currentDash.Count >= 2)
                    {
                        AddSolidChalkLine(currentDash.ToArray(), color, width);
                    }
                    currentDash.Clear();
                    drawing = !drawing;
                    remaining = drawing ? dashLen : gapLen;
                    if (drawing)
                    {
                        currentDash.Add(p);
                    }
                }
            }
        }

        if (drawing && currentDash.Count >= 2)
        {
            AddSolidChalkLine(currentDash.ToArray(), color, width);
        }
    }

    private void AddArrowhead(Vector2 tip, Vector2 dir, Color color, float wingLen)
    {
        Vector2 back = -dir.Normalized();
        Vector2 perp = new Vector2(-back.Y, back.X);
        Vector2 leftWing = tip + back * wingLen + perp * (wingLen * 0.62f);
        Vector2 rightWing = tip + back * wingLen - perp * (wingLen * 0.62f);
        AddSolidChalkLine(new[] { leftWing, tip, rightWing }, color, width: 4.4f);
    }

    private static Vector2[] BuildWobblyPolyline(Vector2 a, Vector2 b, ulong seed, float jitterPx, float bowScale)
    {
        Vector2 delta = b - a;
        float len = delta.Length();
        if (len < 4f) return new[] { a, b };

        Vector2 dir = delta / len;
        Vector2 perp = new Vector2(-dir.Y, dir.X);
        int steps = Math.Clamp((int)MathF.Ceiling(len / 18f), 3, 18);
        Vector2[] pts = new Vector2[steps + 1];

        float bowSign = ((seed & 1UL) == 0UL) ? 1f : -1f;
        float bowAmp = bowSign * MathF.Min(12f, len * bowScale);

        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            Vector2 p = a.Lerp(b, t);
            if (i > 0 && i < steps)
            {
                float bow = 4f * t * (1f - t) * bowAmp;
                float n = (HashUnit(seed, (ulong)i) - 0.5f) * 2f * jitterPx;
                p += perp * (bow + n);
            }
            pts[i] = p;
        }
        return pts;
    }

    private static Vector2[] BuildWobblyCircle(Vector2 center, float radius, ulong seed, float wobble)
    {
        const int segs = 26;
        Vector2[] pts = new Vector2[segs + 2];
        float startAngle = HashUnit(seed, 0UL) * MathF.Tau;
        float sweep = MathF.Tau * 1.04f;

        for (int i = 0; i <= segs + 1; i++)
        {
            float t = (float)i / (segs + 1);
            float ang = startAngle + t * sweep;
            float rJitter = 1f + wobble * (MathF.Sin(ang * 2f + startAngle) * 0.6f + (HashUnit(seed, (ulong)(i + 1)) - 0.5f));
            float r = radius * rJitter;
            pts[i] = center + new Vector2(MathF.Cos(ang) * r, MathF.Sin(ang) * r);
        }
        return pts;
    }

    private static ulong BuildVisualSeed(int actIdx, int floor, TutorMapCoord a, TutorMapCoord b)
    {
        unchecked
        {
            ulong h = (ulong)(uint)(actIdx * 397 ^ floor * 31) * 0x9E3779B97F4A7C15UL;
            h ^= (ulong)(uint)((a.Row << 16) ^ a.Col) * 0xBF58476D1CE4E5B9UL;
            h ^= (ulong)(uint)((b.Row << 16) ^ b.Col) * 0x94D049BB133111EBUL;
            return h;
        }
    }

    private static float HashUnit(ulong seed, ulong idx)
    {
        unchecked
        {
            ulong h = seed ^ (idx * 0xD6E8FEB86659FD93UL);
            h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            h ^= h >> 31;
            return (h & 0xFFFFUL) / 65535f;
        }
    }

    // =========================================================================
    //  STS2 RunState -> Pure TutorMapGraph Bridge
    // =========================================================================

    private static TutorMapGraph? BuildTutorMapGraph(RunState run)
    {
        ActMap? map = run.Map;
        if (map == null) return null;

        List<MapPoint> travelableRaw = GetTravelablePoints(run);
        if (travelableRaw.Count == 0) return null;

        HashSet<MapCoord> visited = new HashSet<MapCoord>();
        if (run.VisitedMapCoords != null)
        {
            for (int i = 0; i < run.VisitedMapCoords.Count; i++)
            {
                visited.Add(run.VisitedMapCoords[i]);
            }
        }
        MapCoord? curCoord = run.CurrentMapCoord;

        Dictionary<TutorMapCoord, TutorMapNode> byCoord = new Dictionary<TutorMapCoord, TutorMapNode>(80);

        void AddPoint(MapPoint? mp)
        {
            if (mp == null) return;
            TutorMapCoord tc = ToTutorCoord(mp.coord);
            if (byCoord.ContainsKey(tc)) return;

            List<MapPoint> fwd = MapRoutePlanner.GetForwardChildren(map, mp);
            List<TutorMapCoord> kids = new List<TutorMapCoord>(fwd.Count);
            for (int i = 0; i < fwd.Count; i++)
            {
                kids.Add(ToTutorCoord(fwd[i].coord));
            }

            byCoord[tc] = new TutorMapNode
            {
                Coord = tc,
                RoomType = MapRoomType(mp.PointType),
                FloorNumber = MapRoutePlanner.EstimateFloorNumber(run, map, mp),
                IsBurningElite = MapRoutePlanner.IsBurningOrQuestElite(mp),
                IsVisited = visited.Contains(mp.coord),
                IsCurrent = curCoord.HasValue && curCoord.Value.Equals(mp.coord),
                Children = kids,
            };
        }

        try
        {
            foreach (MapPoint mp in map.GetAllMapPoints())
            {
                AddPoint(mp);
            }
            AddPoint(map.BossMapPoint);
            AddPoint(map.SecondBossMapPoint);
        }
        catch (Exception ex)
        {
            Log.Warn($"[TutorMapPath] BuildTutorMapGraph scan error: {ex.Message}");
        }

        if (byCoord.Count == 0) return null;

        List<TutorMapCoord> travelableCoords = new List<TutorMapCoord>(travelableRaw.Count);
        for (int i = 0; i < travelableRaw.Count; i++)
        {
            if (travelableRaw[i] != null)
            {
                travelableCoords.Add(ToTutorCoord(travelableRaw[i].coord));
            }
        }

        TutorMapCoord? bossCoord = map.BossMapPoint != null ? ToTutorCoord(map.BossMapPoint.coord) : null;

        Dictionary<TutorMapCoord, float>? spireProbs = null;
        Dictionary<TutorMapCoord, float>? spireLogits = null;
        if (Entry.TutorController != null
            && Entry.TutorController.TryGetCachedMapSpireNetScores(
                out Dictionary<MapCoord, float> rawProbs,
                out Dictionary<MapCoord, float> rawLogits))
        {
            if (rawProbs.Count > 0)
            {
                spireProbs = new Dictionary<TutorMapCoord, float>(rawProbs.Count);
                foreach (KeyValuePair<MapCoord, float> kv in rawProbs)
                {
                    spireProbs[ToTutorCoord(kv.Key)] = kv.Value;
                }
            }
            if (rawLogits.Count > 0)
            {
                spireLogits = new Dictionary<TutorMapCoord, float>(rawLogits.Count);
                foreach (KeyValuePair<MapCoord, float> kv in rawLogits)
                {
                    spireLogits[ToTutorCoord(kv.Key)] = kv.Value;
                }
            }
        }

        return new TutorMapGraph(byCoord.Values, travelableCoords, bossCoord, spireProbs, spireLogits);
    }

    private static TutorMapPlayerState BuildPlayerState(RunState run, Player localPlayer)
    {
        int hp = localPlayer.Creature?.CurrentHp ?? 60;
        int maxHp = Math.Max(1, localPlayer.Creature?.MaxHp ?? 80);
        int gold = localPlayer.Gold;

        float sumHp = 0f;
        int alive = 0;
        if (run.Players != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player p = run.Players[i];
                if (p?.Creature != null && p.Creature.IsAlive && p.Creature.MaxHp > 0)
                {
                    sumHp += (float)p.Creature.CurrentHp / p.Creature.MaxHp;
                    alive++;
                }
            }
        }

        float squadAvg = alive > 0 ? sumHp / alive : (float)hp / maxHp;
        return new TutorMapPlayerState
        {
            CurrentHp = hp,
            MaxHp = maxHp,
            Gold = gold,
            SquadAvgHpFrac = squadAvg,
            ActIndex = run.CurrentActIndex,
            CurrentFloor = run.TotalFloor,
        };
    }

    private static Player? ResolveLocalHumanPlayer(RunState run)
    {
        if (run?.Players == null || run.Players.Count == 0) return null;
        AiPartyRun? party = AiPartyRun.Current;
        if (party != null && party.LocalSeat >= 0 && party.LocalSeat < run.Players.Count)
        {
            return run.Players[party.LocalSeat];
        }
        try
        {
            ulong localNetId = RunManager.Instance?.NetService?.NetId ?? 0UL;
            if (localNetId != 0UL)
            {
                for (int i = 0; i < run.Players.Count; i++)
                {
                    if (run.Players[i].NetId == localNetId) return run.Players[i];
                }
            }
        }
        catch { }
        return run.Players[0];
    }

    private static List<MapPoint> GetTravelablePoints(RunState run)
    {
        List<MapPoint> pts = new List<MapPoint>(6);
        if (run?.Map == null) return pts;
        MapPoint? cur = run.CurrentMapPoint;
        if (cur == null)
        {
            foreach (MapPoint p in run.Map.GetAllMapPoints())
            {
                if (p.coord.row == 0) pts.Add(p);
            }
        }
        else if (cur.Children != null)
        {
            foreach (MapPoint c in cur.Children)
            {
                if (c != null) pts.Add(c);
            }
        }
        return pts;
    }

    private static MapPoint? FindMapPointByCoord(RunState run, TutorMapCoord tc)
    {
        ActMap? map = run.Map;
        if (map == null) return null;
        try
        {
            if (map.BossMapPoint != null && map.BossMapPoint.coord.row == tc.Row && map.BossMapPoint.coord.col == tc.Col)
                return map.BossMapPoint;
            if (map.SecondBossMapPoint != null && map.SecondBossMapPoint.coord.row == tc.Row && map.SecondBossMapPoint.coord.col == tc.Col)
                return map.SecondBossMapPoint;
            foreach (MapPoint mp in map.GetAllMapPoints())
            {
                if (mp.coord.row == tc.Row && mp.coord.col == tc.Col) return mp;
            }
        }
        catch { }
        return null;
    }

    private static TutorMapCoord ToTutorCoord(MapCoord c) => new TutorMapCoord(c.row, c.col);

    private static TutorMapRoomType MapRoomType(MapPointType t) => t switch
    {
        MapPointType.Elite => TutorMapRoomType.Elite,
        MapPointType.RestSite => TutorMapRoomType.RestSite,
        MapPointType.Shop => TutorMapRoomType.Shop,
        MapPointType.Treasure => TutorMapRoomType.Treasure,
        MapPointType.Boss => TutorMapRoomType.Boss,
        MapPointType.Monster => TutorMapRoomType.Monster,
        MapPointType.Unknown => TutorMapRoomType.Unknown,
        MapPointType.Ancient => TutorMapRoomType.Ancient,
        _ => TutorMapRoomType.Other,
    };

    // =========================================================================
    //  Responsive Sizing, Fade & Non-Blocking Corner Placement
    // =========================================================================

    private void OnUiScaleChanged()
    {
        _lastUiScale = -1f;
        if (!GodotObject.IsInstanceValid(_card)) return;
        Vector2 vp = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        ApplyFontsAndSizing(vp, force: true);
        if (_card.Visible && NMapScreen.Instance is NMapScreen mapScreen && GodotObject.IsInstanceValid(mapScreen))
        {
            PositionCard(mapScreen, vp);
        }
    }

    private void ApplyFontsAndSizing(Vector2 vpSize, bool force)
    {
        float scale = Sts2Theme.GetEffectiveUiScale(vpSize, _cfg);
        if (!force && MathF.Abs(scale - _lastUiScale) < 0.01f) return;
        _lastUiScale = scale;

        int padH = Sts2Theme.ScaledInt(13, scale, 10);
        int padV = Sts2Theme.ScaledInt(10, scale, 8);
        float maxW = MathF.Min(Sts2Theme.ScaledPx(vpSize.X <= 1366f ? 268f : 302f, scale), vpSize.X * 0.28f);
        float innerW = MathF.Max(180f, maxW - padH * 2f);

        _card.AddThemeStyleboxOverride("panel", Sts2Theme.MakeHoverTipBox(
            tint: new Color(0.95f, 0.98f, 1.0f, 0.96f),
            padH: padH,
            padV: padV,
            compact: true));
        _card.CustomMinimumSize = new Vector2(maxW, 0f);
        _vbox.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(5, scale, 3));

        Sts2Theme.StyleLabel(_titleLabel, Sts2Theme.ScaledFont(13, scale), Sts2Theme.GoldText, bold: true, outlineSize: 2);
        int guideFont = Sts2Theme.ScaledFont(12, scale);
        for (int i = 0; i < _guideLabels.Length; i++)
        {
            _guideLabels[i].CustomMinimumSize = new Vector2(innerW, 0f);
            Sts2Theme.StyleLabel(_guideLabels[i], guideFont, Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        }

        int btnFont = Sts2Theme.ScaledFont(12, scale);
        _collapseBtn.CustomMinimumSize = new Vector2(Sts2Theme.ScaledPx(26f, scale), Sts2Theme.ScaledPx(24f, scale));
        Sts2Theme.StyleButton(_collapseBtn, fontSize: btnFont, padH: 5, padV: 2, iconCompact: true);
        UpdateGuideButtonStyle();
        Sts2Theme.StyleButton(_clearBtn, fontSize: btnFont, primary: false, padH: 8, padV: 4);

        _verdictTitleLabel.CustomMinimumSize = new Vector2(innerW, 0f);
        _verdictDetailLabel.CustomMinimumSize = new Vector2(innerW, 0f);
        _verdictRouteLabel.CustomMinimumSize = new Vector2(innerW, 0f);
        Sts2Theme.StyleLabel(_verdictDetailLabel, Sts2Theme.ScaledFont(12, scale), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        Sts2Theme.StyleLabel(_verdictRouteLabel, Sts2Theme.ScaledFont(11, scale, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);
        if (_activePlan != null || _activeComparison != null)
        {
            UpdateVerdictUi(_activePlan, _activeComparison);
        }
    }

    private void HideImmediateOrFade(float dt, bool immediate)
    {
        _wasShowing = false;
        if (immediate)
        {
            _alpha = 0f;
            _lastAppliedAlpha = 0f;
            _card.Visible = false;
            _card.Modulate = new Color(1f, 1f, 1f, 0f);
            return;
        }
        if (!_card.Visible && _alpha <= 0f) return;

        _alpha = Math.Max(0f, _alpha - dt / FadeOutSec);
        ApplyAlphaIfChanged();
        if (_alpha <= 0.005f)
        {
            _alpha = 0f;
            _lastAppliedAlpha = 0f;
            _card.Visible = false;
        }
    }

    private void ApplyAlphaIfChanged()
    {
        if (MathF.Abs(_alpha - _lastAppliedAlpha) < 0.003f) return;
        _lastAppliedAlpha = _alpha;
        _card.Modulate = new Color(1f, 1f, 1f, _alpha);
    }

    private void PositionCard(NMapScreen mapScreen, Vector2 vpSize)
    {
        Vector2 cardSize = _card.Size;
        if (cardSize.X < 80f || cardSize.Y < 40f)
        {
            float scale = _lastUiScale > 0f ? _lastUiScale : 1f;
            cardSize = new Vector2(
                Math.Max(220f, 286f * scale),
                Math.Max(78f, (_collapsed ? 84f : 156f) * scale));
        }

        float marginX = vpSize.X <= 1366f ? 14f : 18f;
        float safeTopY = Sts2Theme.GetSafeTopY(vpSize, pad: 10f);

        int keepoutCount = 0;
        Rect2? backRect = TryGetControlRect(mapScreen._backButton, vpSize);
        if (backRect.HasValue) AddKeepout(ref keepoutCount, backRect.Value);

        Rect2? drawToolsRect = TryGetControlRect(mapScreen._drawingTools, vpSize);
        if (drawToolsRect.HasValue) AddKeepout(ref keepoutCount, drawToolsRect.Value);

        Rect2? mapLegendRect = TryGetControlRect(mapScreen._mapLegend, vpSize);
        if (mapLegendRect.HasValue) AddKeepout(ref keepoutCount, mapLegendRect.Value);

        Rect2? shareRect = TryGetControlRect(mapScreen._shareButton, vpSize);
        if (shareRect.HasValue) AddKeepout(ref keepoutCount, shareRect.Value);

        Rect2? penLegendRect = MapColorLegendOverlay.Instance?.GetCardScreenRect();
        if (penLegendRect.HasValue) AddKeepout(ref keepoutCount, penLegendRect.Value);

        Rect2? crestRect = AiLobbyOverlay.Instance?.GetSquadCrestRect();
        if (crestRect.HasValue) AddKeepout(ref keepoutCount, crestRect.Value);

        Rect2? mpRect = MeasureLeftMultiplayerStackRect(vpSize);
        if (mpRect.HasValue) AddKeepout(ref keepoutCount, mpRect.Value);

        float maxX = MathF.Max(marginX, vpSize.X - cardSize.X - marginX);
        float maxY = MathF.Max(safeTopY, vpSize.Y - cardSize.Y - 18f);

        // Candidate 1 (Primary): Bottom-left cleanly above STS2's _backButton
        float bottomLeftY = backRect.HasValue && backRect.Value.Position.X < vpSize.X * 0.4f
            ? backRect.Value.Position.Y - cardSize.Y - 14f
            : vpSize.Y - cardSize.Y - 24f;
        Vector2 candBottomLeft = new Vector2(marginX, Math.Clamp(bottomLeftY, safeTopY, maxY));
        if (IsPlacementClear(candBottomLeft, cardSize, vpSize, safeTopY, keepoutCount))
        {
            _card.Position = candBottomLeft;
            return;
        }

        // Candidate 2: Top-left cleanly below MapColorLegend / MultiplayerPlayerContainer / top-left relics
        float topLeftY = safeTopY;
        float relicBottomY = MeasureTopLeftRelicsBottomY(vpSize, marginX + cardSize.X + 24f);
        if (relicBottomY > 0f) topLeftY = MathF.Max(topLeftY, relicBottomY + 10f);
        if (penLegendRect.HasValue && penLegendRect.Value.Position.X < vpSize.X * 0.4f)
        {
            topLeftY = MathF.Max(topLeftY, penLegendRect.Value.End.Y + 12f);
        }
        if (mpRect.HasValue)
        {
            topLeftY = MathF.Max(topLeftY, mpRect.Value.End.Y + 12f);
        }
        Vector2 candTopLeft = new Vector2(marginX, topLeftY);
        if (IsPlacementClear(candTopLeft, cardSize, vpSize, safeTopY, keepoutCount))
        {
            _card.Position = candTopLeft;
            return;
        }

        // Candidate 3: Bottom-left to the right of _backButton
        if (backRect.HasValue && backRect.Value.Position.X < vpSize.X * 0.35f)
        {
            float rightOfBackX = backRect.Value.End.X + 14f;
            Vector2 candRightOfBack = new Vector2(rightOfBackX, maxY);
            if (rightOfBackX + cardSize.X <= vpSize.X * 0.45f
                && IsPlacementClear(candRightOfBack, cardSize, vpSize, safeTopY, keepoutCount))
            {
                _card.Position = candRightOfBack;
                return;
            }
        }

        // Safe clamped fallback
        _card.Position = new Vector2(
            Math.Clamp(marginX, marginX, maxX),
            Math.Clamp(bottomLeftY, safeTopY, maxY));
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
            if (cand.Intersects(_keepoutsScratch[i])) return false;
        }
        return true;
    }

    private static Rect2? TryGetControlRect(Control? ctrl, Vector2 vpSize)
    {
        if (ctrl == null || !GodotObject.IsInstanceValid(ctrl) || !ctrl.IsVisibleInTree()) return null;
        try
        {
            if (ctrl.Modulate.A <= 0.02f) return null;
            Rect2 r = Sts2Theme.GetScreenRect(ctrl);
            if (r.Size.X < 6f || r.Size.Y < 6f) return null;
            if (r.Size.X > vpSize.X * 0.85f && r.Size.Y > vpSize.Y * 0.85f) return null;
            return r;
        }
        catch
        {
            return null;
        }
    }

    private static float MeasureTopLeftRelicsBottomY(Vector2 vpSize, float maxCheckX)
    {
        float bottomY = 0f;
        try
        {
            NRelicInventory? relics = NRun.Instance?.GlobalUi?.RelicInventory;
            if (relics == null || !GodotObject.IsInstanceValid(relics) || !relics.IsVisibleInTree()) return 0f;

            float maxReasonableY = vpSize.Y * 0.30f;
            float maxSingleHeight = vpSize.Y * 0.22f;
            int count = Math.Min(relics.GetChildCount(), 32);
            for (int i = 0; i < count; i++)
            {
                if (relics.GetChild(i) is Control c && GodotObject.IsInstanceValid(c) && c.IsVisibleInTree())
                {
                    Rect2 r = Sts2Theme.GetScreenRect(c);
                    if (r.Size.X >= 10f && r.Size.Y >= 10f && r.Size.Y <= maxSingleHeight
                        && r.Position.X < maxCheckX && r.End.Y <= maxReasonableY)
                    {
                        if (r.End.Y > bottomY) bottomY = r.End.Y;
                    }
                }
            }
        }
        catch { }
        return bottomY;
    }

    private static Rect2? MeasureLeftMultiplayerStackRect(Vector2 vpSize)
    {
        try
        {
            NMultiplayerPlayerStateContainer? mp = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
            if (mp == null || !GodotObject.IsInstanceValid(mp) || !mp.IsVisibleInTree() || mp._hidden) return null;

            float maxReasonableX = vpSize.X * 0.35f;
            bool found = false;
            Rect2 union = default;
            int count = mp.GetChildCount();
            for (int i = 0; i < count; i++)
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
        }
        catch { }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Sts2Theme.UiScaleChanged -= OnUiScaleChanged;
        if (ReferenceEquals(Instance, this))
        {
            Instance = null;
        }
        DetachChalkLayer();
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
