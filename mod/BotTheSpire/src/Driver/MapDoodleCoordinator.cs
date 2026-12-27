using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Flavor;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Brain;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.FilmRoom;
using BotTheSpire.Net;
using BotTheSpire.PureCs;
using BotTheSpire.Telemetry;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using BotTheSpire.Voice;

namespace BotTheSpire.Driver;

public enum DoodleKind
{
    None,
    NodeCircle,
    Scribble,
    RouteTrace,
    NodeVeto,
    NodeCallout,
    ArtisticDoodle,
}

/// <summary>
/// Bidirectional Map Route Wars, Tactical-vs-Artistic Stroke Classifier &amp; Reactive Co-Doodling Coordinator:
///   1. Full-Act Competing Route Wars (<see cref="MapRoutePlanner"/>):
///      When the Map Screen opens, queries SpireNet top-2 map candidates per AI seat, solves each bot's
///      personality- and state-weighted full-Act path to the Boss, sketches Bot A's full route with
///      organic personality-tuned jitter/wobble, and ~1.5s later sketches Bot B's competing route +
///      an 'X' over a contested node on Bot A's path + a dry, numbers-grounded 2-beat route debate.
///      Also adds subtle contextual state marks (shaky '!' on Burning/dangerous Elites when squad HP &lt; 55%,
///      quick '$' on Shops when someone has &gt;= 280g).
///   2. Debounced Map-Graph Stroke Classifier (<see cref="MapStrokeClassifier"/>):
///      After a ~650ms idle pause following human drawing strokes, projects the exact 2D ActMap graph
///      and cleanly separates <see cref="MapStrokeIntent.RouteTrace"/>, <see cref="MapStrokeIntent.NodeVeto"/>,
///      <see cref="MapStrokeIntent.NodeCallout"/>, and <see cref="MapStrokeIntent.ArtisticDoodle"/>.
///   3. Reactive Canvas Co-Doodling (<see cref="MapCoDoodleGenerator"/>):
///      On <see cref="MapStrokeIntent.ArtisticDoodle"/> (NEVER misread as a map vote!), a Gremlin or Hype Man
///      teammate sketches pure-geometry reactive art directly around/beside the human's doodle (museum frame,
///      tiny 3-point crown, arrow + '?', or scuffed mirrored/warped mini-echo of the human's own polyline!),
///      strictly capped at max 1 co-doodle per floor.
/// </summary>
public static class MapDoodleCoordinator
{
    private const ulong StrokeWindowMs = 18_000;
    private const int MaxRecentStrokesPerPlayer = 32;
    private const int MaxActiveStrokePoints = 512;
    private const float MinSampleDistSq = 16f; // 4px minimum distance between captured raw points

    // Multi-stroke human artistic sketch grouping (keep fast 650ms for tactical routes/vetos/callouts!)
    // Artistic pause is configurable via Config.SketchWaitSeconds (default 5s = 5000ms), clustering window >= max(18s, wait*3).
    private const float ArtisticClusterMarginPx = 150f;
    private const int MaxFloorCoDoodles = 2;
    private const int MaxFloorBotDoodles = 24;
    private const int MaxFloorPettyRedraws = 2;

    private const ulong SusDoodleCooldownMs = 8_000;
    private const ulong TacticalReactCooldownMs = 5_000;
    private const ulong ArtReactCooldownMs = 18_000;
    private const ulong RecognizedArtReactCooldownMs = 7_500;
    private const ulong BotDoodleInteractCooldownMs = 2_500;

    private const ulong MapOpenSettleDelayMs = 550;
    private const ulong BotBRouteWarDelayMs = 1_500;
    private const ulong DebateBeat1DelayMs = 2_100;
    private const ulong DebateBeat2GapMs = 2_450;
    private const ulong ContextualMarkDelayMs = 2_750;
    private const ulong BotStrokeEmitIntervalMs = 50;
    private const int DefaultBotStrokeEventsPerPacket = 4;

    private static readonly string[] DryArtReactions =
    {
        "solid art, we still need a node.",
        "bold map strategy.",
        "not sure that gets us to the boss.",
        "very abstract pathing.",
        "museum piece. now pick a floor.",
    };

    private static readonly string[] CoDoodleFrameReactions =
    {
        "framed it for you.",
        "put it in a frame, it's canon now.",
    };

    private static readonly string[] CoDoodleCrownReactions =
    {
        "gave it a crown. still need a node though.",
        "crowned it. now click a room.",
    };

    private static readonly string[] CoDoodleQuestionReactions =
    {
        "what am i even looking at.",
        "genuinely what is that.",
    };

    private static readonly string[] CoDoodleEchoReactions =
    {
        "mine's better.",
        "drew you a matching one.",
    };

    private readonly struct ReactedSpatialCluster
    {
        public Rect2 Bounds { get; init; }
        public ulong ReactedAtMs { get; init; }
        public bool IsSusDoodle { get; init; }
    }

    private sealed class PlayerStrokeBuffer
    {
        public List<Vector2>? ActivePoints;
        public readonly List<CompletedStroke> RecentStrokes = new List<CompletedStroke>(MaxRecentStrokesPerPlayer);
        public readonly List<CompletedStroke> PendingBatch = new List<CompletedStroke>(12);
        public readonly List<ReactedSpatialCluster> RecentReactedClusters = new List<ReactedSpatialCluster>(8);
        public bool IsActivelyDrawing;
        public bool PendingClassification;
        public bool PendingArtisticWait;
        public ulong LastStrokeEndMs;
        public int StrokeRevision;
        public int LastSusEvaluatedRevision = -1;
        public int LastHighConfEvaluatedRevision = -1;
        public SketchPrediction CachedPenUpPred;
        public int CachedPenUpPredRevision = -1;
    }

    public sealed class CompletedStroke
    {
        public Vector2[] Points = Array.Empty<Vector2>();
        public Vector2[] Resampled = Array.Empty<Vector2>();
        public ulong TimestampMs;
        public Rect2 Bounds;
        public float Diag;
        public float PathLength;
        public float TotalAbsTurn;
        public Vector2 Centroid;
        public Vector2 Start;
        public Vector2 End;
        public Vector2 MajorAxis;
        public Vector2 MinorAxis;
        public float MinU;
        public float MaxU;
        public float MinV;
        public float MaxV;
        public float MajorSpan;
        public float MinorSpan;
        public float ObbAspectRatio;
        public Vector2 EndMinU;
        public Vector2 EndMaxU;
        public bool Reacted;
        public bool SusReacted;
    }

    private sealed class BotDrawingJob
    {
        public ulong BotPeerId;
        public int Seat;
        public MapCoord TargetCoord;
        public List<BotStrokeSegment> Strokes = new List<BotStrokeSegment>(6);
        public int EventsPerPacket = DefaultBotStrokeEventsPerPacket;
        public int StrokeIndex;
        public int PointIndex;
        public bool StrokeStarted;
        public bool ClearedPrevious; // true => additive mark / co-doodle (preserves bot's existing route!)
        public bool IsIdleDoodle;
        public ulong StartAtMs;
        public ulong LastEmitMs;
        public Action? OnCompleted;
    }

    private sealed class BotFloorDrawRecord
    {
        public ulong BotPeerId;
        public int Seat;
        public MapCoord Node0;
        public PlannedActRoute? Route;
        public List<(MapCoord From, MapCoord To)> DrawnEdges = new List<(MapCoord, MapCoord)>(16);
    }

    private sealed class PendingSeatResolution
    {
        public int Seat;
        public ulong BotPeerId;
        public Player Player = null!;
        public string Personality = BotPersonality.Balanced;
        public string DisplayName = "";
        public string CharId = "";
        public int Order;
        public TcpBrain.MapTopCandidates Top2;
    }

    private sealed class ScheduledMapBanter
    {
        public int Generation;
        public int Seat;
        public string Message = "";
        public ulong FireAtMs;
        public ulong DurationMs;
        public bool IsRoast;
    }

    private sealed class ScheduledCanvasPileOn
    {
        public int Generation;
        public int SpeakerSeat;
        public int HumanSeat;
        public string CanvasEvent = "";
        public string EventDetail = "";
        public string ArtLabel = "doodle";
        public bool IsDeface;
        public bool IsPhallic;
        public ulong FireAtMs;
        public ulong DurationMs;
        public bool IsRoast;
        public Rect2? AnchorBounds;
        public List<int> RemainingSeats = new List<int>(2);
        public int StepIndex; // 0 = Beat 1, 1 = Bot B, 2 = Bot C
        public string? PreferredFallbackLine;
        public bool BypassBanterGate;
        public bool AllowNeuralSilent = true;
    }

    private static bool _installed;
    private static readonly Random _rng = new Random();
    private static readonly Dictionary<ulong, PlayerStrokeBuffer> _humanBuffers = new Dictionary<ulong, PlayerStrokeBuffer>();
    private static readonly Dictionary<ulong, ulong> _lastDrawActivityMs = new Dictionary<ulong, ulong>(8);
    private static bool _hasPendingHumanClassification;

    private static ulong _lastSusDoodleReactMs;
    private static ulong _lastTacticalReactMs;
    private static ulong _lastArtReactMs;
    private static ulong _lastBotDoodleInteractMs;
    private static int _lastArtLineIdx = -1;

    // Bot -> Map drawing & route war state (reset per room / run)
    private static AbstractRoom? _lastRoom;
    private static readonly MapSuggestionStateTracker _suggestionState = new MapSuggestionStateTracker();
    private static (int Act, int Floor) _pendingBatchFloorKey = MapSuggestionStateTracker.None;
    private static RunState? _resolvedBatchRun;
    private static List<MapPoint>? _resolvedBatchTravelable;
    private static bool _wasMapOpen;
    private static ulong _mapOpenedAtMs;
    private static int _suggestionGeneration;
    private static readonly List<BotDrawingJob> _activeBotJobs = new List<BotDrawingJob>(6);
    private static readonly Dictionary<ulong, BotFloorDrawRecord> _floorBotRecords = new Dictionary<ulong, BotFloorDrawRecord>();
    private static readonly HashSet<ulong> _floorVotedBots = new HashSet<ulong>();
    private static readonly Dictionary<MapCoord, int> _floorCircleCountPerNode = new Dictionary<MapCoord, int>();
    private static readonly HashSet<(MapCoord From, MapCoord To)> _floorDrawnEdges = new HashSet<(MapCoord, MapCoord)>();
    private static readonly List<ScheduledMapBanter> _scheduledBanter = new List<ScheduledMapBanter>(4);
    private static readonly List<ScheduledCanvasPileOn> _scheduledCanvasPileOns = new List<ScheduledCanvasPileOn>(4);

    // Per-floor batch collector for coordinated Bot A vs Bot B Route Wars
    private static int _pendingBatchGen;
    private static int _pendingBatchExpected;
    private static bool _pendingBatchFinalized;
    private static readonly List<PendingSeatResolution> _pendingBatchResolutions = new List<PendingSeatResolution>(4);

    // Per-floor human tactical overrides & co-doodle cap
    private static readonly HashSet<MapCoord> _floorVetoedCoords = new HashSet<MapCoord>();
    private static MapCoord? _floorHumanGuidedNextCoord;
    private static MapCoord? _floorHumanPreferredWaypoint;
    private static List<MapPoint>? _floorHumanTracedPath;
    private static int _floorCoDoodleCount;
    private static int _floorPettyRedrawCount;

    // Tracked bot-drawn doodles on the current floor (for defacement & collaboration detection)
    private static readonly List<MapIdleDoodler.BotDrawnRecord> _floorBotDoodles = new List<MapIdleDoodler.BotDrawnRecord>(12);

    // Structured MapCanvasEvent ring buffer (ready for SpireGPT SpireVoiceRequest.CanvasEvent)
    private static string _latestCanvasEvent = "";
    private static readonly List<string> _recentCanvasEvents = new List<string>(16);

    public static string LatestCanvasEvent => _latestCanvasEvent;
    public static IReadOnlyList<string> RecentCanvasEvents => _recentCanvasEvents;
    public static IReadOnlyList<MapIdleDoodler.BotDrawnRecord> FloorBotDoodles => _floorBotDoodles;

    // J7.5 Idle bot-to-bot marginalia doodling state (scaled by Config.BotInsanityLevel: 0/2/4/8/14 beats/floor!)
    private static ulong _lastHumanMapActivityMs;
    private static float _lastMapScrollY = float.NaN;
    private static bool _floorIdleExchangeDone;
    private static int _floorIdleBeatCount;
    private static ulong _lastIdleBeatCompletedMs;
    private static int _lastIdleSpeakerSeat = -1;
    private static int _idleGeneration;
    private static MapIdleDoodler.IdleDoodleSession? _activeIdleSession;

    // Silence-first map choreography, floor-to-floor run memory & per-run no-repeat fallback deck
    private static readonly MapChoreographyPlanner _choreographyPlanner = new MapChoreographyPlanner();
    private static readonly MapRunMemoryTracker _runMemory = new MapRunMemoryTracker();
    private static readonly NonRepeatingLineDeck _fallbackDeck = new NonRepeatingLineDeck();
    private static MapChoreographyMode _currentFloorChoreographyMode = MapChoreographyMode.SilentLockIn;
    private static ulong _currentFloorIdleDelayOverrideMs;
    private static readonly Dictionary<int, int> _roomEntryHpBySeat = new Dictionary<int, int>(4);
    private static bool _recordedCombatOutcomeForRoom;
    private static readonly List<(MapCoord Node0, string DisplayName)> _prevFloorBotChoices = new List<(MapCoord, string)>(4);

    public static MapChoreographyMode CurrentFloorChoreographyMode => _currentFloorChoreographyMode;
    public static MapRunMemorySnapshot CurrentRunMemory => _runMemory.GetSnapshot();

    public static void Install(Harmony harmony)
    {
        if (_installed) return;
        _installed = true;

        PatchMethod(harmony, typeof(NMapDrawings), nameof(NMapDrawings.BeginLine),
            postfix: nameof(BeginLinePostfix));
        PatchMethod(harmony, typeof(NMapDrawings), nameof(NMapDrawings.UpdateCurrentLinePosition),
            postfix: nameof(UpdateLinePostfix));
        PatchMethod(harmony, typeof(NMapDrawings), nameof(NMapDrawings.StopDrawingLine),
            prefix: nameof(StopDrawingLinePrefix));
        PatchMethod(harmony, typeof(NMapDrawings), nameof(NMapDrawings.ClearAllLinesForPlayer),
            postfix: nameof(ClearAllLinesForPlayerPostfix));
        // Distinct per-seat pen ink (SeatColorPalette): 4× Necrobinder no longer draws 4 identical purple lines.
        // CreateLineForPlayer(Player, bool isEraser) -> Line2D is identical in v0.111.1 / v0.114.0 / v0.115.0 and is
        // the single choke point for local strokes, remote/bot MapDrawingMessages and LoadDrawings save restores.
        PatchMethod(harmony, typeof(NMapDrawings), nameof(NMapDrawings.CreateLineForPlayer),
            postfix: nameof(CreateLineForPlayerPostfix));

        Log.Info("[MapDoodle] Installed NMapDrawings hooks for J7.1/J7.2 route wars, tactical/artistic classifier & reactive co-doodling.");
    }

    public static void Tick()
    {
        if (BubbleSyncProtocol.IsClientDisplayMode)
        {
            if (_activeBotJobs.Count > 0) _activeBotJobs.Clear();
            return;
        }

        AiPartyRun? party = AiPartyRun.Current;
        RunManager? rm = RunManager.Instance;
        bool soloTutorCapture = party == null
            && rm != null
            && rm.IsInProgress
            && rm.State != null
            && !rm.State.IsGameOver
            && TutorWhatIfController.IsTutorEffectivelyEnabled
            && !Entry.IsSmokeTest;

        if ((party == null && !soloTutorCapture) || rm == null || !rm.IsInProgress || (party != null && party.Run.IsGameOver))
        {
            if (_humanBuffers.Count > 0 || _activeBotJobs.Count > 0 || _floorBotRecords.Count > 0 || _wasMapOpen || _scheduledBanter.Count > 0 || _scheduledCanvasPileOns.Count > 0)
            {
                ResetRunState();
            }
            return;
        }

        RunState run = party != null ? party.Run : rm.State!;
        if (!ReferenceEquals(run.CurrentRoom, _lastRoom))
        {
            if (party != null)
            {
                RecordRoomTransitionMemory(party, run);
            }
            _lastRoom = run.CurrentRoom;
            _humanBuffers.Clear();
            _hasPendingHumanClassification = false;
            if (party != null && _activeBotJobs.Count > 0)
            {
                FinishOrAbortBotJobs(party);
            }
            ClearFloorDrawingTracking();
            _suggestionGeneration++;
        }

        if (party != null && !_recordedCombatOutcomeForRoom && run.CurrentRoom is CombatRoom finishedCombat)
        {
            bool combatActive = CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
            if (!combatActive && _roomEntryHpBySeat.Count > 0)
            {
                RecordCombatOutcomeMemory(party, run, finishedCombat);
            }
        }

        NMapScreen? mapScreen = NMapScreen.Instance;
        bool mapOpen = mapScreen != null
            && GodotObject.IsInstanceValid(mapScreen)
            && mapScreen.IsOpen
            && mapScreen.Drawings != null
            && GodotObject.IsInstanceValid(mapScreen.Drawings)
            && mapScreen.Drawings._initialized;

        ulong nowMs = Time.GetTicksMsec();
        if (!mapOpen)
        {
            _wasMapOpen = false;
            if (party != null)
            {
                AbortIdleDoodle(party);
                if (_activeBotJobs.Count > 0)
                {
                    FinishOrAbortBotJobs(party);
                }
            }
            if (_scheduledBanter.Count > 0)
            {
                _scheduledBanter.Clear();
            }
            if (_scheduledCanvasPileOns.Count > 0)
            {
                _scheduledCanvasPileOns.Clear();
            }
            return;
        }

        if (!_wasMapOpen)
        {
            _wasMapOpen = true;
            _mapOpenedAtMs = nowMs;
            _lastHumanMapActivityMs = nowMs;
            _lastMapScrollY = float.NaN;
        }

        // 1P Solo Live Tutor fast-path: capture & classify human map strokes ONLY (zero Co-op bot logic!)
        if (party == null)
        {
            if (_hasPendingHumanClassification && !Entry.IsSmokeTest)
            {
                PumpPendingHumanClassifications(party: null, run, mapScreen!, nowMs);
            }
            return;
        }

        // If any human is actively drawing, dragging the map, traveling, or has cast a map vote,
        // reset the idle clock and immediately yield/abort any active idle marginalia doodle!
        if (IsHumanActiveOrVotedOnMap(party, rm, run, mapScreen!))
        {
            _lastHumanMapActivityMs = nowMs;
            if (_activeIdleSession != null && !_activeIdleSession.Aborted)
            {
                AbortIdleDoodle(party);
            }
            else if (HasActiveIdleDoodleJobs())
            {
                AbortIdleDoodle(party);
            }
        }

        // 1. Debounced human stroke classification (~650ms idle pause after pen-up) — runs even if BotMapDrawing is OFF
        //    so human RouteTrace / NodeVeto / NodeCallout still align bot votes cleanly!
        if (_hasPendingHumanClassification && !Entry.IsSmokeTest)
        {
            PumpPendingHumanClassifications(party, run, mapScreen!, nowMs);
        }

        // 2. Fire any scheduled 2-beat route debate / concession lines (zero allocations in steady state)
        if (_scheduledBanter.Count > 0)
        {
            PumpScheduledBanter(party, nowMs);
        }

        // 2.5. Fire staggered multi-bot SpireGPT pile-on chains on human drawings / defacements
        if (_scheduledCanvasPileOns.Count > 0 && !Entry.IsSmokeTest)
        {
            PumpScheduledCanvasPileOns(party, run, mapScreen!, mapScreen!.Drawings!, nowMs);
        }

        if (!Entry.Config.BotMapDrawing)
        {
            if (_activeBotJobs.Count > 0)
            {
                FinishOrAbortBotJobs(party);
            }
            return;
        }

        // 3. Trigger once-per-floor full-Act competing route plans + route wars when map opens
        if (!Entry.IsSmokeTest && nowMs - _mapOpenedAtMs >= MapOpenSettleDelayMs)
        {
            TryStartFloorBotSuggestions(party, rm, run, mapScreen!, nowMs);
        }

        // 4. Pump any active smooth hand-drawn bot route, contextual mark, or reactive co-doodle strokes
        if (_activeBotJobs.Count > 0)
        {
            PumpActiveBotJobs(party, nowMs);
        }

        // 5. J7.5 Idle bot-to-bot marginalia doodling when human pauses on map >= 7s (max 1 exchange/floor!)
        if (!Entry.IsSmokeTest)
        {
            if (Entry.Config.IdleMapDoodling)
            {
                PumpIdleMarginaliaDoodling(party, rm, run, mapScreen!, nowMs);
            }
            else if (_activeIdleSession != null)
            {
                AbortIdleDoodle(party);
            }
        }
    }

    // =========================================================================
    //  Public Map Vote Alignment Helpers (used by AiSeatCoordinator)
    // =========================================================================

    /// <summary>
    /// If a human traced a <see cref="MapStrokeIntent.RouteTrace"/> or called out a
    /// <see cref="MapStrokeIntent.NodeCallout"/> on this floor that resolves to one of
    /// <paramref name="candidates"/>, returns it so bots align their map votes cleanly.
    /// Never triggered by <see cref="MapStrokeIntent.ArtisticDoodle"/>!
    /// </summary>
    public static bool TryGetHumanDrawnNextFloor(
        RunState run,
        IReadOnlyList<MapPoint> candidates,
        out MapPoint? target)
    {
        target = null;
        if (run == null || candidates == null || candidates.Count == 0) return false;

        if (_floorHumanGuidedNextCoord.HasValue)
        {
            MapCoord guided = _floorHumanGuidedNextCoord.Value;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].coord.Equals(guided))
                {
                    target = candidates[i];
                    return true;
                }
            }
        }

        if (_floorHumanPreferredWaypoint.HasValue && run.Map != null)
        {
            MapPoint? via = MapRoutePlanner.FindBestTravelableToReach(run, candidates, _floorHumanPreferredWaypoint.Value);
            if (via != null)
            {
                target = via;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true if a human explicitly vetoed <paramref name="coord"/> ('X' or dense scribble) on this floor.
    /// </summary>
    public static bool IsCoordVetoedByHuman(MapCoord coord) =>
        _floorVetoedCoords.Count > 0 && _floorVetoedCoords.Contains(coord);

    /// <summary>
    /// Returns a bot's current planned/detoured next-floor node if it belongs to <paramref name="candidates"/>.
    /// </summary>
    public static bool TryGetBotPlannedNextFloor(
        int seat,
        IReadOnlyList<MapPoint> candidates,
        out MapPoint? target)
    {
        target = null;
        if (candidates == null || candidates.Count == 0 || _floorBotRecords.Count == 0) return false;
        foreach (BotFloorDrawRecord rec in _floorBotRecords.Values)
        {
            if (rec.Seat != seat) continue;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].coord.Equals(rec.Node0))
                {
                    target = candidates[i];
                    return true;
                }
            }
        }
        return false;
    }

    private static void ClearFloorDrawingTracking()
    {
        _floorBotRecords.Clear();
        _floorVotedBots.Clear();
        _floorCircleCountPerNode.Clear();
        _floorDrawnEdges.Clear();
        _scheduledBanter.Clear();
        _scheduledCanvasPileOns.Clear();
        _pendingBatchResolutions.Clear();
        _pendingBatchExpected = 0;
        _pendingBatchFinalized = false;
        _pendingBatchFloorKey = MapSuggestionStateTracker.None;
        _resolvedBatchRun = null;
        _resolvedBatchTravelable = null;
        _suggestionState.ClearPending(clearRendered: false);
        _floorVetoedCoords.Clear();
        _floorHumanGuidedNextCoord = null;
        _floorHumanPreferredWaypoint = null;
        _floorHumanTracedPath = null;
        _floorCoDoodleCount = 0;
        _floorPettyRedrawCount = 0;
        _floorBotDoodles.Clear();
        _floorIdleExchangeDone = false;
        _floorIdleBeatCount = 0;
        _lastIdleBeatCompletedMs = 0;
        _lastIdleSpeakerSeat = -1;
        _idleGeneration++;
        _activeIdleSession = null;
        _lastMapScrollY = float.NaN;
        _currentFloorChoreographyMode = MapChoreographyMode.SilentLockIn;
        _currentFloorIdleDelayOverrideMs = 0UL;
    }

    private static int GetMaxFloorCoDoodles() => (Entry.Config?.EffectiveBotInsanityLevel ?? Config.BotInsanityDefault) switch
    {
        1 => 1,
        2 => MaxFloorCoDoodles,
        3 => 4,
        4 => 8,
        _ => 14,
    };

    private static ulong GetScaledMapArtCooldownMs(ulong baseMs)
    {
        int insanity = Entry.Config.EffectiveBotInsanityLevel;
        return insanity switch
        {
            1 => Math.Max(baseMs, 20_000UL),
            2 => Math.Min(Math.Max(baseMs, 10_000UL), 14_000UL),
            3 => Math.Min(baseMs, 9_500UL),
            4 => Math.Min(baseMs, 5_000UL),
            _ => Math.Min(baseMs, 3_200UL),
        };
    }

    private static ulong GetArtisticSketchDebounceMs()
    {
        int sec = Config.NormalizeSketchWaitSeconds(Entry.Config?.SketchWaitSeconds ?? 5);
        return (ulong)sec * 1000UL;
    }

    private static ulong GetArtisticClusterWindowMs()
    {
        ulong waitMs = GetArtisticSketchDebounceMs();
        return Math.Max(18_000UL, waitMs * 3UL);
    }

    private static void RegisterBotDrawnDoodle(
        int seat,
        ulong botPeerId,
        string label,
        Rect2 bounds,
        IReadOnlyList<List<(float X, float Y)>>? localStrokes,
        ulong nowMs)
    {
        if (string.IsNullOrWhiteSpace(label)) return;
        if (bounds.Size.X < 4f || bounds.Size.Y < 4f) return;

        if (_floorBotDoodles.Count >= MaxFloorBotDoodles)
        {
            _floorBotDoodles.RemoveAt(0);
        }

        _floorBotDoodles.Add(new MapIdleDoodler.BotDrawnRecord
        {
            Seat = seat,
            BotPeerId = botPeerId,
            Label = label.Trim(),
            Bounds = bounds,
            Centroid = bounds.GetCenter(),
            StrokePoints = MapIdleDoodler.FlattenLocalStrokes(localStrokes),
            CreatedAtMs = nowMs,
            WasDefaced = false,
            WasAddedTo = false,
        });
    }

    private static void ClearBotDrawnDoodlesForPeer(ulong botPeerId, ulong nowMs)
    {
        for (int i = _floorBotDoodles.Count - 1; i >= 0; i--)
        {
            if (_floorBotDoodles[i].BotPeerId == botPeerId && _floorBotDoodles[i].CreatedAtMs <= nowMs)
            {
                _floorBotDoodles.RemoveAt(i);
            }
        }
    }

    private static SpireVoiceRequest RecordAndBuildCanvasVoiceRequest(
        AiPartyRun party,
        RunState run,
        int speakerSeat,
        string canvasEvent,
        int humanSeat = 0,
        string eventDetail = "",
        bool recordEvent = true,
        string? extraStateSuffix = null,
        float? temperatureOverride = null,
        int timeoutMs = 1800)
    {
        if (recordEvent)
        {
            _latestCanvasEvent = canvasEvent;
            if (_recentCanvasEvents.Count >= 16)
            {
                _recentCanvasEvents.RemoveAt(0);
            }
            _recentCanvasEvents.Add(canvasEvent);
            Log.Info($"[CanvasEvent] {canvasEvent}");
        }

        int act = Math.Max(1, run.CurrentActIndex + 1);
        int floor = Math.Max(1, run.TotalFloor + 1);
        BotSoul soul = speakerSeat >= 0
            ? party.GetSeatSoul(speakerSeat)
            : new BotSoul(BotPersonality.Balanced, "", "");
        string charName = (speakerSeat >= 0 && speakerSeat < run.Players.Count)
            ? Config.FormatCharTitle(run.Players[speakerSeat].Character?.Id.Entry)
            : "Ironclad";
        string rel = (speakerSeat >= 0 && humanSeat >= 0 && Entry.Coordinator != null)
            ? Entry.Coordinator.Relationships.GetDynamic(speakerSeat, humanSeat).ToString()
            : "Neutral";

        string stateSummary = BuildMapVoiceStateSummary(run, speakerSeat);
        if (!string.IsNullOrWhiteSpace(extraStateSuffix))
        {
            stateSummary = string.IsNullOrEmpty(stateSummary)
                ? extraStateSuffix.Trim()
                : $"{stateSummary} | {extraStateSuffix.Trim()}";
        }
        string[]? recentChat = Entry.Coordinator?.GetRecentSquadChatSnapshot();
        float reqTemp = temperatureOverride ?? MapChoreographyPlanner.ComputeSpireGptTemperature(Entry.Config?.EffectiveBotInsanityLevel ?? Config.BotInsanityDefault);

        return new SpireVoiceRequest
        {
            Mode = "CANVAS_CHAT",
            SpeakerSeat = Math.Max(0, speakerSeat),
            Personality = soul.Personality,
            OceanTag = soul.Ocean,
            Quirk = soul.Quirk,
            RelationDynamic = rel,
            StateSummary = stateSummary,
            EventDetail = eventDetail,
            RecentSquadChat = recentChat,
            Screen = "MAP",
            Act = act,
            Floor = floor,
            RoundNumber = 0,
            Character = charName,
            EventType = "CANVAS_CHAT",
            CanvasEvent = canvasEvent,
            MaxTokens = 48,
            TemperatureOverride = temperatureOverride,
            Temperature = reqTemp,
            TimeoutMs = timeoutMs > 0 ? timeoutMs : 1800,
        };
    }

    private static string BuildMapVoiceStateSummary(RunState run, int seat)
    {
        if (run?.Players == null || run.Players.Count == 0) return "";
        if (seat >= 0 && seat < run.Players.Count)
        {
            Player p = run.Players[seat];
            return $"{p.Creature.CurrentHp}/{Math.Max(1, p.Creature.MaxHp)}HP {p.Gold}g";
        }
        return "";
    }

    private static (string Trigger, string FallbackSource) ClassifyMapVoiceTrigger(SpireVoiceRequest req, bool isIdleOrigin)
    {
        string ce = req.CanvasEvent ?? "";
        if (ce.Contains("sus_doodle", StringComparison.OrdinalIgnoreCase)
            || ce.Contains("phallic", StringComparison.OrdinalIgnoreCase)
            || ce.Contains("WILD_CANVAS", StringComparison.OrdinalIgnoreCase))
        {
            return ("sus_doodle", "sus_doodle");
        }
        if (ce.Contains("ROUTE_WAR", StringComparison.OrdinalIgnoreCase)
            || ce.Contains("DEBATE", StringComparison.OrdinalIgnoreCase))
        {
            return ("map_route_war", "map_route_planner");
        }
        if (ce.Contains("UNANIMOUS", StringComparison.OrdinalIgnoreCase))
        {
            return ("map_unanimous", "map_route_planner");
        }
        if (ce.Contains("PRE_BOSS", StringComparison.OrdinalIgnoreCase)
            || ce.Contains("BOSS", StringComparison.OrdinalIgnoreCase))
        {
            return ("map_pre_boss", "map_route_planner");
        }
        if (isIdleOrigin || ce.Contains("IDLE", StringComparison.OrdinalIgnoreCase))
        {
            return ("idle_banter", "template");
        }
        return ("map_doodle_react", "template");
    }

    private static void DispatchCanvasVoiceReaction(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        int speakerSeat,
        SpireVoiceRequest req,
        string fallbackLine,
        ulong durationMs,
        bool isRoast = false,
        Rect2? anchorBounds = null,
        Action? onSpoken = null,
        int? requiredIdleGen = null,
        Action<string?, bool>? onDone = null,
        bool bypassBanterGate = false,
        bool allowNeuralSilent = true)
    {
        if (speakerSeat < 0 || speakerSeat >= run.Players.Count) return;
        if (!CanEmitMapBanter(bypassBanterGate)) return;

        bool isIdleOrigin = requiredIdleGen.HasValue;
        var (mapTrigger, fallbackSource) = ClassifyMapVoiceTrigger(req, isIdleOrigin);

        ISpireVoice? voice = Entry.Voice;
        if (voice == null || !voice.IsNeuralLoaded)
        {
            if (!string.IsNullOrWhiteSpace(fallbackLine))
            {
                EmitBotReactionForSeat(party, speakerSeat, fallbackLine, durationMs, isRoast, bypassBanterGate,
                    meta: new BanterSpeechMeta { Trigger = mapTrigger, Source = fallbackSource });
                onSpoken?.Invoke();
                onDone?.Invoke(null, true);
            }
            else
            {
                onDone?.Invoke(null, false);
            }
            return;
        }

        int genCap = _suggestionGeneration;
        int seatCap = speakerSeat;
        string fbCap = fallbackLine;
        bool bypassCap = bypassBanterGate;
        bool allowSilentCap = allowNeuralSilent;
        string trigCap = mapTrigger;
        string fbSrcCap = fallbackSource;

        _ = Task.Run(async () =>
        {
            SpireVoiceReply reply = SpireVoiceReply.SilentFallback;
            try
            {
                reply = await voice.GenerateAsync(req).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Warn($"[SpireVoice] CANVAS_CHAT GenerateAsync error: {e.Message}");
            }

            Callable.From(() =>
            {
                try
                {
                    if (_suggestionGeneration != genCap || !_wasMapOpen) return;
                    if (requiredIdleGen.HasValue && _idleGeneration != requiredIdleGen.Value) return;
                    if (!ReferenceEquals(AiPartyRun.Current, party) || party.Run.IsGameOver) return;
                    if (!CanEmitMapBanter(bypassCap)) return;
                    if (seatCap < 0 || seatCap >= party.Run.Players.Count || !party.Run.Players[seatCap].Creature.IsAlive) return;

                    if (reply.IsFromNeural)
                    {
                        string? executedDoodle = null;
                        if (reply.HasDoodle
                            && GodotObject.IsInstanceValid(mapScreen)
                            && GodotObject.IsInstanceValid(drawings))
                        {
                            if (TryExecuteVoiceDoodleOnParchment(
                                party, party.Run, mapScreen, drawings, seatCap,
                                reply.DoodleCommand!, anchorBounds, Time.GetTicksMsec(), isIdleOrigin))
                            {
                                executedDoodle = reply.DoodleCommand;
                            }
                        }

                        if (reply.IsSilent || string.IsNullOrWhiteSpace(reply.Text))
                        {
                            if (!allowSilentCap && !string.IsNullOrWhiteSpace(fbCap))
                            {
                                Log.Info($"[SpireVoice] CANVAS_CHAT S{seatCap} returned [SILENT] on high-priority canvas beat -> using crisp fallback: \"{fbCap}\"");
                                EmitBotReactionForSeat(party, seatCap, fbCap, durationMs, isRoast, bypassCap,
                                    meta: new BanterSpeechMeta
                                    {
                                        Trigger = trigCap,
                                        Source = fbSrcCap,
                                        Prompt = reply.Prompt,
                                        RawOutput = reply.RawOutput,
                                        LatencyMs = reply.LatencyMs,
                                    });
                                onSpoken?.Invoke();
                                onDone?.Invoke(executedDoodle, true);
                                return;
                            }
                            Log.Info($"[SpireVoice] CANVAS_CHAT S{seatCap} chose [SILENT] ({reply.Source}, doodle={reply.DoodleCommand ?? "none"}).");
                            onDone?.Invoke(executedDoodle, false);
                            return;
                        }

                        Log.Info($"[SpireVoice] CANVAS_CHAT ({reply.Source}, {reply.LatencyMs:0}ms, doodle={reply.DoodleCommand ?? "none"}): S{seatCap} -> \"{reply.Text}\"");
                        _fallbackDeck.MarkUsed(reply.Text);
                        EmitBotReactionForSeat(party, seatCap, reply.Text, durationMs, isRoast, bypassCap,
                            meta: new BanterSpeechMeta
                            {
                                Trigger = trigCap,
                                Source = reply.Source,
                                Prompt = reply.Prompt,
                                RawOutput = reply.RawOutput,
                                LatencyMs = reply.LatencyMs,
                            });
                        onSpoken?.Invoke();
                        onDone?.Invoke(executedDoodle, true);
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(fbCap))
                    {
                        EmitBotReactionForSeat(party, seatCap, fbCap, durationMs, isRoast, bypassCap,
                            meta: new BanterSpeechMeta
                            {
                                Trigger = trigCap,
                                Source = fbSrcCap,
                                Prompt = reply.Prompt,
                                RawOutput = reply.RawOutput,
                                LatencyMs = reply.LatencyMs,
                            });
                        onSpoken?.Invoke();
                        onDone?.Invoke(null, true);
                    }
                    else
                    {
                        onDone?.Invoke(null, false);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"[SpireVoice] CANVAS_CHAT main-thread apply error: {ex.Message}");
                }
            }).CallDeferred();
        });
    }

    private static List<int> CollectDistinctOtherAliveAiSeats(AiPartyRun party, RunState run, int excludeSeat)
    {
        List<int> others = new List<int>(3);
        for (int i = 0; i < party.AiSeats.Count; i++)
        {
            int s = party.AiSeats[i];
            if (s == excludeSeat) continue;
            if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            if (!others.Contains(s))
            {
                others.Add(s);
            }
        }
        // Shuffle so Bot B / Bot C pile-on order feels natural & varied
        for (int i = others.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (others[i], others[j]) = (others[j], others[i]);
        }
        return others;
    }

    private static void StartCanvasPileOnChain(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        int botASeat,
        int humanSeat,
        string canvasEventStr,
        string artLabel,
        bool isDeface,
        bool isPhallic,
        SpireVoiceRequest botAReq,
        string botAFallbackLine,
        ulong durationMs,
        bool isRoast,
        Rect2? anchorBounds)
    {
        // Cancel any previous human drawing pile-on chain so chains never interleave
        _scheduledCanvasPileOns.Clear();

        int maxResponders = Entry.Config.MaxPileOnResponders;
        List<int> followUpSeats = maxResponders > 1
            ? CollectDistinctOtherAliveAiSeats(party, run, botASeat)
            : new List<int>(0);
        int maxExtras = Math.Min(Math.Max(0, maxResponders - 1), followUpSeats.Count);
        if (followUpSeats.Count > maxExtras)
        {
            followUpSeats.RemoveRange(maxExtras, followUpSeats.Count - maxExtras);
        }

        int genCap = _suggestionGeneration;
        string botAName = party.GetSeatDisplayName(botASeat);

        DispatchCanvasVoiceReaction(
            party, run, mapScreen, drawings, botASeat, botAReq, botAFallbackLine,
            durationMs, isRoast: isRoast, anchorBounds: anchorBounds,
            onDone: (doodleA, spokeA) =>
            {
                if (_suggestionGeneration != genCap || !_wasMapOpen) return;
                if (followUpSeats.Count == 0) return;

                int botBSeat = followUpSeats[0];
                List<int> rem = followUpSeats.Count > 1
                    ? new List<int> { followUpSeats[1] }
                    : new List<int>(0);

                string doodleNote = !string.IsNullOrWhiteSpace(doodleA) ? $" and drew [DOODLE:{doodleA}]" : "";
                string detail = spokeA
                    ? $"{botAName} (S{botASeat}) just reacted{doodleNote}; chime in on the map drawing"
                    : $"React to the map drawing";
                int insanity = Entry.Config.EffectiveBotInsanityLevel;
                ulong delayMs = insanity >= 5 ? 1_450UL : 1_500UL;

                _scheduledCanvasPileOns.Add(new ScheduledCanvasPileOn
                {
                    Generation = genCap,
                    SpeakerSeat = botBSeat,
                    HumanSeat = humanSeat,
                    CanvasEvent = canvasEventStr,
                    EventDetail = detail,
                    ArtLabel = artLabel,
                    IsDeface = isDeface,
                    IsPhallic = isPhallic,
                    FireAtMs = Time.GetTicksMsec() + delayMs,
                    DurationMs = isPhallic ? Entry.Config.EffectiveRoastDurationMs : 4400UL,
                    IsRoast = isRoast,
                    AnchorBounds = anchorBounds,
                    RemainingSeats = rem,
                    StepIndex = 1,
                });
            });
    }

    private static void PumpScheduledCanvasPileOns(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        ulong nowMs)
    {
        for (int i = _scheduledCanvasPileOns.Count - 1; i >= 0; i--)
        {
            ScheduledCanvasPileOn item = _scheduledCanvasPileOns[i];
            if (item.Generation != _suggestionGeneration || !_wasMapOpen)
            {
                _scheduledCanvasPileOns.RemoveAt(i);
                continue;
            }
            if (nowMs < item.FireAtMs) continue;

            _scheduledCanvasPileOns.RemoveAt(i);
            if (!CanEmitMapBanter(item.BypassBanterGate)) continue;
            if (item.SpeakerSeat < 0 || item.SpeakerSeat >= run.Players.Count || !run.Players[item.SpeakerSeat].Creature.IsAlive)
            {
                continue;
            }

            string pers = party.GetSeatPersonality(item.SpeakerSeat);
            string speakerName = party.GetSeatDisplayName(item.SpeakerSeat);
            string fallback = !string.IsNullOrWhiteSpace(item.PreferredFallbackLine)
                ? item.PreferredFallbackLine!
                : MapIdleDoodler.BuildCanvasPileOnFallbackLine(
                    pers, item.StepIndex, item.IsDeface, item.IsPhallic, item.ArtLabel, _rng);

            // Freshly builds request so RecentSquadChat includes Bot A's (and Bot B's) just-spoken replies + this seat's BotSoul!
            SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
                party, run, item.SpeakerSeat, item.CanvasEvent, item.HumanSeat, item.EventDetail, recordEvent: false);

            int genCap = item.Generation;
            ScheduledCanvasPileOn itemCap = item;

            DispatchCanvasVoiceReaction(
                party, run, mapScreen, drawings, item.SpeakerSeat, req, fallback,
                item.DurationMs, isRoast: item.IsRoast, anchorBounds: item.AnchorBounds,
                onDone: (doodleB, spokeB) =>
                {
                    if (_suggestionGeneration != genCap || !_wasMapOpen) return;
                    if (itemCap.RemainingSeats.Count == 0) return;

                    int nextSeat = itemCap.RemainingSeats[0];
                    if (nextSeat == itemCap.SpeakerSeat) return;

                    string doodleNote = !string.IsNullOrWhiteSpace(doodleB) ? $" and drew [DOODLE:{doodleB}]" : "";
                    string nextDetail = spokeB
                        ? $"{speakerName} (S{itemCap.SpeakerSeat}) piled on{doodleNote}; add your take on the map drawing"
                        : itemCap.EventDetail;
                    ulong delayMs = 1_700UL;

                    _scheduledCanvasPileOns.Add(new ScheduledCanvasPileOn
                    {
                        Generation = genCap,
                        SpeakerSeat = nextSeat,
                        HumanSeat = itemCap.HumanSeat,
                        CanvasEvent = itemCap.CanvasEvent,
                        EventDetail = nextDetail,
                        ArtLabel = itemCap.ArtLabel,
                        IsDeface = itemCap.IsDeface,
                        IsPhallic = itemCap.IsPhallic,
                        FireAtMs = Time.GetTicksMsec() + delayMs,
                        DurationMs = itemCap.DurationMs,
                        IsRoast = itemCap.IsRoast,
                        AnchorBounds = itemCap.AnchorBounds,
                        RemainingSeats = new List<int>(0),
                        StepIndex = itemCap.StepIndex + 1,
                        BypassBanterGate = itemCap.BypassBanterGate,
                        AllowNeuralSilent = itemCap.AllowNeuralSilent,
                    });
                },
                bypassBanterGate: item.BypassBanterGate,
                allowNeuralSilent: item.AllowNeuralSilent);
        }
    }

    private static bool TryExecuteVoiceDoodleOnParchment(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        int speakerSeat,
        string doodleKindRaw,
        Rect2? anchorBounds,
        ulong nowMs,
        bool isIdleOrigin = false)
    {
        if (!Entry.Config.BotMapDrawing || !Entry.Config.IdleMapDoodling) return false;
        if (_floorCoDoodleCount >= GetMaxFloorCoDoodles() + 1) return false;
        AiVirtualClient? client = party.Client(speakerSeat);
        if (client == null || !client.Player.Creature.IsAlive) return false;

        string kind = MapCanvasEvent.NormalizeToken(doodleKindRaw, "");
        if (string.IsNullOrEmpty(kind)) return false;

        MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
        if (!parchment.HasParchment) return false;

        string pers = party.GetSeatPersonality(speakerSeat);
        ulong seed = unchecked(client.NetId ^ (nowMs * 0x9E3779B97F4A7C15UL) ^ (ulong)kind.GetHashCode());

        // 1. Geometric co-doodles around anchorBounds (X, frame, arrow_q, echo)
        if (kind == "x" || kind == "frame" || kind == "arrow_q" || kind == "echo")
        {
            Rect2 targetRect = anchorBounds ?? new Rect2(parchment.EffectiveSafeLocal.GetCenter() - new Vector2(40f, 40f), new Vector2(80f, 80f));
            List<BotStrokeSegment> geoStrokes = kind switch
            {
                "x" => MapIdleDoodler.BuildSmallCriticX(drawings, targetRect, seed, parchment.EffectiveSafeLocal),
                "frame" => MapCoDoodleGenerator.BuildSpecificCoDoodle(drawings, CoDoodleKind.MuseumFrame, targetRect, parchment.MapNodeBoundsLocal, seed, parchment.EffectiveSafeLocal),
                "arrow_q" => MapCoDoodleGenerator.BuildSpecificCoDoodle(drawings, CoDoodleKind.ArrowQuestion, targetRect, parchment.MapNodeBoundsLocal, seed, parchment.EffectiveSafeLocal),
                "echo" => MapCoDoodleGenerator.BuildSpecificCoDoodle(drawings, CoDoodleKind.TinyCrown, targetRect, parchment.MapNodeBoundsLocal, seed, parchment.EffectiveSafeLocal),
                _ => new List<BotStrokeSegment>(),
            };
            if (geoStrokes.Count == 0) return false;

            _floorCoDoodleCount++;
            EnqueueBotJob(new BotDrawingJob
            {
                BotPeerId = client.NetId,
                Seat = speakerSeat,
                TargetCoord = default,
                Strokes = geoStrokes,
                EventsPerPacket = 3,
                StrokeIndex = 0,
                PointIndex = 0,
                StrokeStarted = false,
                ClearedPrevious = true,
                IsIdleDoodle = isIdleOrigin,
                StartAtMs = nowMs + 220UL,
                LastEmitMs = 0,
            }, "bot_codoodle", run, mapScreen, drawings);
            Log.Info($"[SpireVoice] Executed [DOODLE:{kind}] (geometric) by S{speakerSeat} ({pers}) on parchment.");
            return true;
        }

        // 2. QuickDraw library sketch on open visible parchment margin (supports underscore tokens like smiley_face / coffee_cup)
        string qdClass = kind;
        if (!QuickDrawLibrary.HasClass(qdClass))
        {
            string spaced = kind.Replace('_', ' ');
            if (QuickDrawLibrary.HasClass(spaced))
            {
                qdClass = spaced;
            }
            else
            {
                return false;
            }
        }

        List<Rect2> occupied = CollectOccupiedIdleRects(_activeIdleSession);
        int prefSide = (anchorBounds.HasValue && parchment.HasVisibleParchment && anchorBounds.Value.GetCenter().X < parchment.VisibleParchmentSafeLocal.GetCenter().X) ? 1 : -1;
        if (!MapIdleDoodler.TryPickVisibleMarginaliaZone(
            parchment, occupied, prefSide, _rng,
            out Vector2 center, out float size, out _))
        {
            return false;
        }

        List<BotStrokeSegment> qdStrokes = MapIdleDoodler.RenderQuickDrawStrokes(
            drawings, qdClass, center, size, pers, seed,
            out List<List<(float X, float Y)>> localStrokes,
            out Rect2 renderedBounds,
            parchment.EffectiveSafeLocal);
        if (qdStrokes.Count == 0) return false;

        _floorCoDoodleCount++;
        RegisterBotDrawnDoodle(speakerSeat, client.NetId, qdClass, renderedBounds, localStrokes, nowMs);
        EnqueueBotJob(new BotDrawingJob
        {
            BotPeerId = client.NetId,
            Seat = speakerSeat,
            TargetCoord = default,
            Strokes = qdStrokes,
            EventsPerPacket = 3,
            StrokeIndex = 0,
            PointIndex = 0,
            StrokeStarted = false,
            ClearedPrevious = true,
            IsIdleDoodle = isIdleOrigin,
            StartAtMs = nowMs + 220UL,
            LastEmitMs = 0,
        }, "bot_codoodle", run, mapScreen, drawings);
        Log.Info($"[SpireVoice] Executed [DOODLE:{qdClass}] (QuickDraw) by S{speakerSeat} ({pers}) on parchment.");
        return true;
    }

    private static void RebuildFloorDrawIndexes()
    {
        _floorCircleCountPerNode.Clear();
        _floorDrawnEdges.Clear();
        foreach (BotFloorDrawRecord rec in _floorBotRecords.Values)
        {
            _floorCircleCountPerNode[rec.Node0] =
                (_floorCircleCountPerNode.TryGetValue(rec.Node0, out int c) ? c : 0) + 1;
            for (int i = 0; i < rec.DrawnEdges.Count; i++)
            {
                _floorDrawnEdges.Add(rec.DrawnEdges[i]);
            }
        }
    }

    /// <summary>
    /// Returns the last <see cref="Time.GetTicksMsec"/> timestamp when <paramref name="playerId"/>
    /// drew a pen stroke on <see cref="NMapDrawings"/> (works for humans &amp; bots on both Host and Client).
    /// </summary>
    public static ulong GetLastDrawActivityMs(ulong playerId) =>
        _lastDrawActivityMs.TryGetValue(playerId, out ulong ts) ? ts : 0UL;

    /// <summary>Clears cached per-player map pen activity timestamps (e.g., on run exit).</summary>
    public static void ClearDrawActivityHistory() => _lastDrawActivityMs.Clear();

    private static void ResetRunState()
    {
        _lastRoom = null;
        _suggestionState.ClearPending(clearRendered: true);
        _wasMapOpen = false;
        _mapOpenedAtMs = 0;
        _lastHumanMapActivityMs = 0;
        _lastMapScrollY = float.NaN;
        _suggestionGeneration++;
        _humanBuffers.Clear();
        _lastDrawActivityMs.Clear();
        _hasPendingHumanClassification = false;
        _activeBotJobs.Clear();
        _latestCanvasEvent = "";
        _recentCanvasEvents.Clear();
        _choreographyPlanner.ResetRun();
        _runMemory.ResetRun();
        _fallbackDeck.ResetRun();
        _roomEntryHpBySeat.Clear();
        _prevFloorBotChoices.Clear();
        _recordedCombatOutcomeForRoom = false;
        ClearFloorDrawingTracking();
    }

    private static void RecordRoomTransitionMemory(AiPartyRun party, RunState run)
    {
        // Snapshot the outgoing floor's bot choices so we can attribute which bot's node the squad picked!
        if (_floorBotRecords.Count > 0)
        {
            _prevFloorBotChoices.Clear();
            foreach (BotFloorDrawRecord rec in _floorBotRecords.Values)
            {
                string name = party.GetSeatDisplayName(rec.Seat);
                _prevFloorBotChoices.Add((rec.Node0, name));
            }
        }

        MapPoint? curPt = run.CurrentMapPoint;
        if (curPt != null)
        {
            bool isUnknown = curPt.PointType == MapPointType.Unknown;
            string? followedBot = null;
            for (int i = 0; i < _prevFloorBotChoices.Count; i++)
            {
                if (_prevFloorBotChoices[i].Node0.Equals(curPt.coord))
                {
                    followedBot = _prevFloorBotChoices[i].DisplayName;
                    break;
                }
            }
            _runMemory.RecordRoomEntered(isUnknown, followedBot);
        }

        // Snapshot living player HP at room entry so we can compute exact HP lost once combat ends
        _roomEntryHpBySeat.Clear();
        _recordedCombatOutcomeForRoom = false;
        if (run.Players != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player p = run.Players[i];
                if (p?.Creature != null && p.Creature.IsAlive)
                {
                    _roomEntryHpBySeat[i] = p.Creature.CurrentHp;
                }
            }
        }
    }

    private static void RecordCombatOutcomeMemory(AiPartyRun party, RunState run, CombatRoom combatRoom)
    {
        _recordedCombatOutcomeForRoom = true;
        int maxHpLost = 0;
        string victimName = "";

        if (run.Players != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                if (!_roomEntryHpBySeat.TryGetValue(i, out int entryHp)) continue;
                Player p = run.Players[i];
                int curHp = p?.Creature != null ? Math.Max(0, p.Creature.CurrentHp) : 0;
                int lost = Math.Max(0, entryHp - curHp);
                if (lost > maxHpLost)
                {
                    maxHpLost = lost;
                    victimName = party.GetSeatDisplayName(i);
                }
            }
        }

        bool wasElite = combatRoom.RoomType == RoomType.Elite;
        _runMemory.RecordCombatOutcome(maxHpLost, wasElite, victimName);
    }

    // =========================================================================
    //  PART A: Human Map Stroke Capture & Two-Stage Debounced Classification
    //          (Fast 650ms for Tactical Routes/Vetos/Callouts, 1400ms for Multi-Stroke Art)
    // =========================================================================

    private static bool IsAiPlayerId(AiPartyRun party, ulong playerId)
    {
        if (HybridHostBridge.IsBotPeer(playerId)) return true;
        return party.ClientOf(playerId) != null;
    }

    private static bool ShouldCaptureHumanStroke(ulong playerId, out AiPartyRun? party)
    {
        party = null;
        if (BubbleSyncProtocol.IsClientDisplayMode) return false;

        party = AiPartyRun.Current;
        if (party != null)
        {
            return !IsAiPlayerId(party, playerId);
        }

        // 1P Solo / Spire Dojo Live Tutor map pathing stroke capture!
        if (!TutorWhatIfController.IsTutorEffectivelyEnabled || Entry.IsSmokeTest) return false;
        RunManager? rm = RunManager.Instance;
        return rm != null && rm.IsInProgress && rm.State != null && !rm.State.IsGameOver;
    }

    private static void BeginLinePostfix(NMapDrawings __instance, NMapDrawings.DrawingState state, Vector2 position, DrawingMode? overrideDrawingMode)
    {
        try
        {
            if (state == null) return;
            DrawingMode mode = overrideDrawingMode ?? state.drawingMode;
            if (mode != DrawingMode.Erasing)
            {
                _lastDrawActivityMs[state.playerId] = Time.GetTicksMsec();
            }

            if (!ShouldCaptureHumanStroke(state.playerId, out AiPartyRun? party)) return;

            if (mode == DrawingMode.Erasing) return;

            ulong nowMs = Time.GetTicksMsec();
            PlayerStrokeBuffer buf = GetOrCreateBuffer(state.playerId);
            buf.IsActivelyDrawing = true;
            // Reset artistic pause timer whenever the human touches pen down for another stroke!
            buf.PendingArtisticWait = false;
            if (buf.PendingClassification)
            {
                buf.LastStrokeEndMs = nowMs;
            }
            buf.ActivePoints = new List<Vector2>(64) { position };
            _lastHumanMapActivityMs = nowMs;
            if (party != null && _activeIdleSession != null && !_activeIdleSession.Aborted)
            {
                AbortIdleDoodle(party);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[MapDoodle] BeginLinePostfix error: {e.Message}");
        }
    }

    private static void UpdateLinePostfix(NMapDrawings __instance, NMapDrawings.DrawingState state, Vector2 position)
    {
        try
        {
            if (state == null) return;
            if (state.CurrentDrawingMode != DrawingMode.Erasing)
            {
                _lastDrawActivityMs[state.playerId] = Time.GetTicksMsec();
            }

            if (!ShouldCaptureHumanStroke(state.playerId, out _)) return;
            if (state.CurrentDrawingMode == DrawingMode.Erasing) return;

            if (!_humanBuffers.TryGetValue(state.playerId, out PlayerStrokeBuffer? buf) || buf.ActivePoints == null)
            {
                return;
            }
            if (buf.ActivePoints.Count >= MaxActiveStrokePoints) return;

            Vector2 last = buf.ActivePoints[buf.ActivePoints.Count - 1];
            if (last.DistanceSquaredTo(position) >= MinSampleDistSq)
            {
                buf.ActivePoints.Add(position);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[MapDoodle] UpdateLinePostfix error: {e.Message}");
        }
    }

    private static void StopDrawingLinePrefix(NMapDrawings __instance, NMapDrawings.DrawingState state)
    {
        try
        {
            if (state == null || !state.IsDrawing) return;
            if (state.CurrentDrawingMode != DrawingMode.Erasing)
            {
                _lastDrawActivityMs[state.playerId] = Time.GetTicksMsec();
            }

            if (!ShouldCaptureHumanStroke(state.playerId, out _)) return;

            if (!_humanBuffers.TryGetValue(state.playerId, out PlayerStrokeBuffer? buf) || buf.ActivePoints == null)
            {
                return;
            }

            List<Vector2> raw = buf.ActivePoints;
            buf.ActivePoints = null;
            buf.IsActivelyDrawing = false;

            if (state.CurrentDrawingMode == DrawingMode.Erasing) return;
            ulong nowMs = Time.GetTicksMsec();
            if (buf.PendingClassification)
            {
                // Even tiny dot/detail strokes reset the artistic wait countdown cleanly!
                buf.LastStrokeEndMs = nowMs;
            }
            if (raw.Count == 0) return;

            CompletedStroke? stroke = raw.Count >= 4 ? AnalyzeStroke(raw, nowMs) : null;
            if (stroke != null && stroke.PathLength < 20f) stroke = null;
            if (stroke == null)
            {
                // Preserve short dot strokes (? / ! dots!) when drawn near an active/recent stroke cluster,
                // while still ignoring isolated stray clicks with no nearby drawing.
                stroke = TryBuildNearbyDotStroke(raw, buf, nowMs);
                if (stroke == null) return;
            }

            PruneOldStrokes(buf.RecentStrokes, nowMs);
            PruneReactedSpatialClusters(buf.RecentReactedClusters, nowMs);
            buf.RecentStrokes.Add(stroke);
            while (buf.RecentStrokes.Count > MaxRecentStrokesPerPlayer)
            {
                buf.RecentStrokes.RemoveAt(0);
            }

            // Per-cluster AlreadyReacted spatial guard: if the player adds a tiny follow-up dot/detail stroke
            // right inside a recently-reacted sketch/SusDoodle bounds within 8s, absorb silently without re-firing!
            if (ShouldAbsorbIntoRecentReactedCluster(buf.RecentReactedClusters, stroke, nowMs))
            {
                stroke.Reacted = true;
                stroke.SusReacted = true;
                return;
            }

            buf.PendingBatch.Add(stroke);
            if (buf.PendingBatch.Count > 24)
            {
                buf.PendingBatch.RemoveAt(0);
            }
            buf.LastStrokeEndMs = nowMs;
            buf.StrokeRevision++;
            buf.LastSusEvaluatedRevision = -1;
            buf.LastHighConfEvaluatedRevision = -1;
            buf.PendingArtisticWait = false;
            buf.PendingClassification = true;
            _hasPendingHumanClassification = true;
        }
        catch (Exception e)
        {
            Log.Warn($"[MapDoodle] StopDrawingLinePrefix error: {e.Message}");
        }
    }

    /// <summary>
    /// Repaints a freshly created draw line with the seat's <see cref="SeatColorPalette"/> ink (vanilla only knows
    /// <c>CharacterModel.MapDrawingColor</c>, so duplicate characters collide). Seat order comes from the drawing
    /// node's own player collection, so every modded peer paints identical colors. Eraser lines are untouched.
    /// Positional <c>__0</c>/<c>__1</c> args keep the patch independent of per-version parameter names.
    /// </summary>
    private static void CreateLineForPlayerPostfix(NMapDrawings __instance, Player __0, bool __1, Line2D __result)
    {
        try
        {
            if (__1 || __0 == null || __result == null || !GodotObject.IsInstanceValid(__result)) return;
            IReadOnlyList<Player>? players = __instance?._playerCollection?.Players ?? SeatColors.LivePlayers();
            if (!SeatColors.TryPenFor(players, __0, out Color pen))
            {
                if (!SeatColors.TryPenFor(SeatColors.LivePlayers(), __0, out pen)) return;
            }
            pen.A = __result.DefaultColor.A > 0.01f ? __result.DefaultColor.A : 1f;
            __result.DefaultColor = pen;
        }
        catch (Exception e)
        {
            Log.Warn($"[MapDoodle] CreateLineForPlayerPostfix error: {e.Message}");
        }
    }

    private static void ClearAllLinesForPlayerPostfix(NMapDrawings.DrawingState state)
    {
        try
        {
            if (state == null) return;
            _lastDrawActivityMs.Remove(state.playerId);
            if (_humanBuffers.TryGetValue(state.playerId, out PlayerStrokeBuffer? buf))
            {
                buf.ActivePoints = null;
                buf.IsActivelyDrawing = false;
                buf.PendingClassification = false;
                buf.PendingArtisticWait = false;
                buf.StrokeRevision++;
                buf.LastSusEvaluatedRevision = -1;
                buf.LastHighConfEvaluatedRevision = -1;
                buf.CachedPenUpPredRevision = -1;
                buf.PendingBatch.Clear();
                buf.RecentStrokes.Clear();
                buf.RecentReactedClusters.Clear();
            }
        }
        catch { }
    }

    private static PlayerStrokeBuffer GetOrCreateBuffer(ulong playerId)
    {
        if (!_humanBuffers.TryGetValue(playerId, out PlayerStrokeBuffer? buf))
        {
            buf = new PlayerStrokeBuffer();
            _humanBuffers[playerId] = buf;
        }
        return buf;
    }

    private static void PruneOldStrokes(List<CompletedStroke> strokes, ulong nowMs)
    {
        ulong keepWindowMs = Math.Max(StrokeWindowMs, GetArtisticClusterWindowMs());
        for (int i = strokes.Count - 1; i >= 0; i--)
        {
            if (nowMs < strokes[i].TimestampMs || nowMs - strokes[i].TimestampMs > keepWindowMs)
            {
                strokes.RemoveAt(i);
            }
        }
    }

    private static void PruneReactedSpatialClusters(List<ReactedSpatialCluster> clusters, ulong nowMs)
    {
        for (int i = clusters.Count - 1; i >= 0; i--)
        {
            if (nowMs < clusters[i].ReactedAtMs
                || nowMs - clusters[i].ReactedAtMs > SusDoodleDetector.RecentClusterAbsorbWindowMs)
            {
                clusters.RemoveAt(i);
            }
        }
    }

    private static bool ShouldAbsorbIntoRecentReactedCluster(
        List<ReactedSpatialCluster> clusters,
        CompletedStroke stroke,
        ulong nowMs)
    {
        if (clusters.Count == 0 || stroke.Diag > 68f) return false;
        for (int i = clusters.Count - 1; i >= 0; i--)
        {
            ReactedSpatialCluster c = clusters[i];
            if (nowMs < c.ReactedAtMs || nowMs - c.ReactedAtMs > SusDoodleDetector.RecentClusterAbsorbWindowMs) continue;
            Rect2 padded = c.Bounds.Grow(38f);
            if (padded.Encloses(stroke.Bounds) || (padded.HasPoint(stroke.Centroid) && stroke.Diag <= 52f))
            {
                return true;
            }
        }
        return false;
    }

    private static void RecordReactedSpatialCluster(PlayerStrokeBuffer buf, Rect2 bounds, ulong nowMs, bool isSusDoodle)
    {
        PruneReactedSpatialClusters(buf.RecentReactedClusters, nowMs);
        if (buf.RecentReactedClusters.Count >= 8)
        {
            buf.RecentReactedClusters.RemoveAt(0);
        }
        buf.RecentReactedClusters.Add(new ReactedSpatialCluster
        {
            Bounds = bounds,
            ReactedAtMs = nowMs,
            IsSusDoodle = isSusDoodle,
        });
    }

    private static void PumpPendingHumanClassifications(
        AiPartyRun? party,
        RunState run,
        NMapScreen mapScreen,
        ulong nowMs)
    {
        bool anyStillPending = false;
        NMapDrawings? drawings = mapScreen.Drawings;
        if (drawings == null || !GodotObject.IsInstanceValid(drawings)) return;

        ulong artisticFallbackMs = Math.Min(GetArtisticSketchDebounceMs(), SusDoodleDetector.ArtisticFallbackCapMs);

        foreach (KeyValuePair<ulong, PlayerStrokeBuffer> kv in _humanBuffers)
        {
            ulong drawerId = kv.Key;
            PlayerStrokeBuffer buf = kv.Value;
            if (!buf.PendingClassification) continue;

            if (buf.IsActivelyDrawing || nowMs < buf.LastStrokeEndMs)
            {
                anyStillPending = true;
                continue;
            }

            if (buf.PendingBatch.Count == 0)
            {
                buf.PendingClassification = false;
                buf.PendingArtisticWait = false;
                continue;
            }

            ulong idleMs = nowMs - buf.LastStrokeEndMs;

            // Stage 0 (Continuous Pen-Up Re-Evaluation: ~380ms SusDoodle, ~460ms High-Conf Sketch-CNN!):
            // Re-evaluate on EVERY pen-up like a human watching a friend draw — instant reaction once the final
            // stroke lands, zero 5-second blind wait, while staying silent on ambiguous mid-drawing strokes!
            if (party != null && idleMs >= SusDoodleDetector.SusDoodlePenUpGuardMs)
            {
                if (buf.LastSusEvaluatedRevision != buf.StrokeRevision)
                {
                    buf.LastSusEvaluatedRevision = buf.StrokeRevision;
                    PruneOldStrokes(buf.RecentStrokes, nowMs);

                    if (TryDispatchImmediateSusDoodle(party, run, mapScreen, drawings, drawerId, buf, nowMs))
                    {
                        continue;
                    }
                }

                if (idleMs >= SusDoodleDetector.HighConfSketchPenUpGuardMs
                    && buf.LastHighConfEvaluatedRevision != buf.StrokeRevision)
                {
                    buf.LastHighConfEvaluatedRevision = buf.StrokeRevision;
                    if (TryDispatchImmediateHighConfSketch(party, run, mapScreen, drawings, drawerId, buf, nowMs))
                    {
                        continue;
                    }
                }
            }

            // Stage 1 (650ms): Fast check for tactical RouteTrace / NodeVeto / NodeCallout / Tutor '?' so responses stay snappy.
            // If strokes look off-graph / ambiguous, keep accumulating strokes until idle fallback timeout (<= 2.8s).
            if (!buf.PendingArtisticWait)
            {
                if (idleMs < MapStrokeClassifier.IdleDebounceMs)
                {
                    anyStillPending = true;
                    continue;
                }

                PruneOldStrokes(buf.RecentStrokes, nowMs);
                if (TryDispatchImmediateTacticalBatch(party, run, mapScreen, drawings, drawerId, buf.PendingBatch, nowMs))
                {
                    MarkStrokesReacted(buf.PendingBatch);
                    buf.PendingBatch.Clear();
                    buf.PendingClassification = false;
                    buf.PendingArtisticWait = false;
                    continue;
                }

                // In 1P Solo Live Tutor mode (no Co-op AI teammates), don't hold artistic sketches for bot co-doodling
                if (party == null)
                {
                    buf.PendingBatch.Clear();
                    buf.PendingClassification = false;
                    buf.PendingArtisticWait = false;
                    continue;
                }

                if (idleMs < artisticFallbackMs)
                {
                    buf.PendingArtisticWait = true;
                    anyStillPending = true;
                    continue;
                }
            }
            else if (idleMs < artisticFallbackMs)
            {
                anyStillPending = true;
                continue;
            }

            // Stage 2 (Fallback <= 2.8s): Ambiguous / multi-stroke artistic sketch pause complete!
            buf.PendingClassification = false;
            buf.PendingArtisticWait = false;
            if (buf.PendingBatch.Count == 0 || party == null) continue;

            List<CompletedStroke> batchCopy = new List<CompletedStroke>(buf.PendingBatch);
            buf.PendingBatch.Clear();
            PruneOldStrokes(buf.RecentStrokes, nowMs);

            ClassifyAndHandleHumanBatch(party, run, mapScreen, drawings, drawerId, buf.RecentStrokes, batchCopy, nowMs, buf: buf);
        }

        _hasPendingHumanClassification = anyStillPending;
    }

    private static bool TryDispatchImmediateSusDoodle(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        ulong drawerPlayerId,
        PlayerStrokeBuffer buf,
        ulong nowMs)
    {
        try
        {
            List<CompletedStroke> candidateCluster = BuildSusDoodleCandidateCluster(
                buf.RecentStrokes, buf.PendingBatch, nowMs, out Rect2 unifiedBounds);
            if (candidateCluster.Count == 0) return false;

            SketchPrediction cnnPred = MapIdleDoodler.ClassifyCompletedStrokes(candidateCluster);
            buf.CachedPenUpPred = cnnPred;
            buf.CachedPenUpPredRevision = buf.StrokeRevision;

            List<IReadOnlyList<(float X, float Y)>> polylines = ExtractPolylines(candidateCluster);
            SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(polylines, cnnPred);
            if (!eval.IsSusDoodle) return false;

            MarkStrokesReacted(candidateCluster, markSusReacted: true);
            MarkStrokesReacted(buf.PendingBatch, markSusReacted: true);
            RecordReactedSpatialCluster(buf, unifiedBounds, nowMs, isSusDoodle: true);
            buf.PendingBatch.Clear();
            buf.PendingClassification = false;
            buf.PendingArtisticWait = false;

            HandleHumanSusDoodle(party, run, mapScreen, drawings, drawerPlayerId, candidateCluster, unifiedBounds, eval, cnnPred, nowMs);
            return true;
        }
        catch (Exception e)
        {
            Log.Warn($"[MapDoodle] TryDispatchImmediateSusDoodle error: {e.Message}");
            return false;
        }
    }

    private static bool TryDispatchImmediateHighConfSketch(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        ulong drawerPlayerId,
        PlayerStrokeBuffer buf,
        ulong nowMs)
    {
        try
        {
            if (buf.CachedPenUpPredRevision != buf.StrokeRevision) return false;
            SketchPrediction pred = buf.CachedPenUpPred;
            if (!SusDoodleDetector.IsHighConfidenceNonSusSketch(pred)) return false;

            // Ensure we NEVER hijack a tactical RouteTrace / NodeVeto / NodeCallout / Tutor '?'!
            List<MapPoint> travelable = GetTravelablePoints(run);
            HashSet<MapCoord>? botCoords = CollectBotRouteCoords();
            MapStrokeClassifier.MapGraphProjection? proj =
                MapStrokeClassifier.BuildGraphProjection(run, mapScreen, drawings, travelable, botCoords);
            if (proj == null) return false;

            bool tutorEnabled = TutorWhatIfController.IsTutorEffectivelyEnabled && !Entry.IsSmokeTest;
            MapStrokeClassification cls = MapStrokeClassifier.ClassifyBatch(
                run, proj, travelable, buf.PendingBatch, allowQuestionMarkHelp: tutorEnabled);
            if (cls.Intent != MapStrokeIntent.ArtisticDoodle) return false;

            List<CompletedStroke> batchCopy = new List<CompletedStroke>(buf.PendingBatch);
            buf.PendingBatch.Clear();
            buf.PendingClassification = false;
            buf.PendingArtisticWait = false;
            PruneOldStrokes(buf.RecentStrokes, nowMs);

            HandleHumanArtisticDoodle(party, run, mapScreen, drawings, proj, drawerPlayerId, buf.RecentStrokes, batchCopy, cls, nowMs, buf: buf, precomputedPred: pred);
            return true;
        }
        catch (Exception e)
        {
            Log.Warn($"[MapDoodle] TryDispatchImmediateHighConfSketch error: {e.Message}");
            return false;
        }
    }

    private static bool TryDispatchImmediateTacticalBatch(
        AiPartyRun? party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        ulong drawerPlayerId,
        List<CompletedStroke> batch,
        ulong nowMs)
    {
        try
        {
            List<MapPoint> travelable = GetTravelablePoints(run);
            HashSet<MapCoord>? botCoords = party != null ? CollectBotRouteCoords() : null;
            MapStrokeClassifier.MapGraphProjection? proj =
                MapStrokeClassifier.BuildGraphProjection(run, mapScreen, drawings, travelable, botCoords);
            if (proj == null) return false;

            bool tutorEnabled = TutorWhatIfController.IsTutorEffectivelyEnabled && !Entry.IsSmokeTest;
            MapStrokeClassification cls = MapStrokeClassifier.ClassifyBatch(
                run, proj, travelable, batch, allowQuestionMarkHelp: tutorEnabled);

            switch (cls.Intent)
            {
                case MapStrokeIntent.RouteTrace:
                    if (tutorEnabled)
                    {
                        Entry.TutorMapPathOverlay?.OnHumanMapGesture(run, mapScreen, drawerPlayerId, cls);
                    }
                    if (party != null)
                    {
                        HandleHumanRouteTrace(party, run, mapScreen, drawings, drawerPlayerId, cls, nowMs);
                    }
                    return true;

                case MapStrokeIntent.NodeVeto:
                    if (tutorEnabled)
                    {
                        Entry.TutorMapPathOverlay?.OnHumanMapGesture(run, mapScreen, drawerPlayerId, cls);
                    }
                    if (party != null)
                    {
                        HandleHumanNodeVeto(party, run, mapScreen, drawings, travelable, drawerPlayerId, cls, nowMs);
                    }
                    return true;

                case MapStrokeIntent.NodeCallout:
                    if (tutorEnabled)
                    {
                        Entry.TutorMapPathOverlay?.OnHumanMapGesture(run, mapScreen, drawerPlayerId, cls);
                    }
                    if (party != null)
                    {
                        HandleHumanNodeCallout(party, run, mapScreen, drawings, travelable, drawerPlayerId, cls, nowMs);
                    }
                    return true;

                case MapStrokeIntent.QuestionMarkHelp:
                    if (tutorEnabled)
                    {
                        Entry.TutorMapPathOverlay?.OnHumanMapGesture(run, mapScreen, drawerPlayerId, cls);
                        return true;
                    }
                    return false;

                default:
                    return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[MapDoodle] TryDispatchImmediateTacticalBatch error: {e.Message}");
            return false;
        }
    }

    private static void MarkStrokesReacted(List<CompletedStroke> strokes, bool markSusReacted = false)
    {
        for (int i = 0; i < strokes.Count; i++)
        {
            strokes[i].Reacted = true;
            if (markSusReacted)
            {
                strokes[i].SusReacted = true;
            }
        }
    }

    private static void ClassifyAndHandleHumanBatch(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        ulong drawerPlayerId,
        List<CompletedStroke> recentStrokes,
        List<CompletedStroke> batch,
        ulong nowMs,
        PlayerStrokeBuffer? buf = null)
    {
        try
        {
            List<MapPoint> travelable = GetTravelablePoints(run);
            HashSet<MapCoord>? botCoords = CollectBotRouteCoords();
            MapStrokeClassifier.MapGraphProjection? proj =
                MapStrokeClassifier.BuildGraphProjection(run, mapScreen, drawings, travelable, botCoords);
            if (proj == null) return;

            MapStrokeClassification cls = MapStrokeClassifier.ClassifyBatch(
                run, proj, travelable, batch);

            switch (cls.Intent)
            {
                case MapStrokeIntent.RouteTrace:
                    MarkStrokesReacted(batch);
                    HandleHumanRouteTrace(party, run, mapScreen, drawings, drawerPlayerId, cls, nowMs);
                    break;

                case MapStrokeIntent.NodeVeto:
                    MarkStrokesReacted(batch);
                    HandleHumanNodeVeto(party, run, mapScreen, drawings, travelable, drawerPlayerId, cls, nowMs);
                    break;

                case MapStrokeIntent.NodeCallout:
                    MarkStrokesReacted(batch);
                    HandleHumanNodeCallout(party, run, mapScreen, drawings, travelable, drawerPlayerId, cls, nowMs);
                    break;

                case MapStrokeIntent.ArtisticDoodle:
                    HandleHumanArtisticDoodle(party, run, mapScreen, drawings, proj, drawerPlayerId, recentStrokes, batch, cls, nowMs, buf: buf);
                    break;

                case MapStrokeIntent.None:
                    // Even compact strokes (< MinArtisticInkPx) that directly intersect an active bot doodle
                    // should still trigger defacement or collaboration detection!
                    if (_floorBotDoodles.Count > 0)
                    {
                        TryHandleCompactBotDoodleInteraction(party, run, mapScreen, drawings, drawerPlayerId, recentStrokes, batch, cls, nowMs);
                    }
                    break;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[MapDoodle] ClassifyAndHandleHumanBatch error: {e.Message}");
        }
    }

    // =========================================================================
    //  Handlers for the 4 Classified Human Stroke Intents
    // =========================================================================

    private static void HandleHumanRouteTrace(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        ulong drawerPlayerId,
        MapStrokeClassification cls,
        ulong nowMs)
    {
        if (cls.TracedPath.Count == 0) return;

        string humanName = ResolveHumanDisplayName(party, drawerPlayerId);
        if (cls.ResolvedNextFloorNode != null)
        {
            _floorHumanGuidedNextCoord = cls.ResolvedNextFloorNode.coord;
        }
        _floorHumanTracedPath = cls.TracedPath;

        Log.Info($"[MapDoodle] Classified RouteTrace by {humanName} (nodes={cls.TracedPath.Count}, adherence={cls.EdgeAdherence:0.00}, next={cls.ResolvedNextFloorNode?.coord.ToString() ?? "none"}): {FormatRouteSummary(cls.TracedPath)}");

        // Live Tutor Map Coach: when Interactive TutorMapPathOverlay is attached, it responds non-blockingly
        // via scrollable chalk + Map Legend / Whisper verdict; fall back to modal critique only if absent.
        if (Entry.TutorMapPathOverlay == null)
        {
            Entry.TutorController?.OnHumanMapRouteTraced(run, drawerPlayerId, cls.TracedPath, cls.ResolvedNextFloorNode);
        }

        // Find matching bot (already wanted this next node) and dissenting bot(s)
        BotFloorDrawRecord? matchingBot = null;
        List<BotFloorDrawRecord> dissentingBots = new List<BotFloorDrawRecord>(3);
        foreach (BotFloorDrawRecord rec in _floorBotRecords.Values)
        {
            bool agrees = cls.ResolvedNextFloorNode != null && rec.Node0.Equals(cls.ResolvedNextFloorNode.coord);
            if (!agrees && rec.Route != null)
            {
                // Also count as agreeing if their route hits the traced path's primary target
                for (int i = 0; i < cls.TracedPath.Count; i++)
                {
                    if (rec.Route.ContainsCoord(cls.TracedPath[i].coord))
                    {
                        agrees = true;
                        break;
                    }
                }
            }

            if (agrees)
            {
                matchingBot ??= rec;
            }
            else
            {
                dissentingBots.Add(rec);
            }
        }

        // Dissenting bots concede and align their drawings to the human's traced route!
        if (Entry.Config.BotMapDrawing && cls.ResolvedNextFloorNode != null)
        {
            for (int i = 0; i < dissentingBots.Count; i++)
            {
                BotFloorDrawRecord dis = dissentingBots[i];
                if (dis.Seat < 0 || dis.Seat >= run.Players.Count) continue;
                Player p = run.Players[dis.Seat];
                if (!p.Creature.IsAlive) continue;

                string pers = party.GetSeatPersonality(dis.Seat);
                string disp = party.GetSeatDisplayName(dis.Seat);
                string chId = p.Character?.Id.Entry ?? $"SEAT {dis.Seat}";
                PlannedActRoute? aligned = MapRoutePlanner.PlanFullActRouteFromNode(
                    run, dis.Seat, dis.BotPeerId, p, pers, disp, chId, cls.ResolvedNextFloorNode,
                    vetoedCoords: _floorVetoedCoords.Count > 0 ? _floorVetoedCoords : null,
                    preferredWaypoint: cls.TracedPath.Count >= 2 ? cls.TracedPath[cls.TracedPath.Count - 1].coord : null);
                if (aligned != null)
                {
                    QueuePlannedRouteDrawing(
                        party, run, mapScreen, drawings, aligned,
                        startDelayMs: (ulong)(350 + i * 350),
                        isRedraw: true,
                        forceCircleOnly: true, // keep map clean over human's own traced line!
                        extraXNode: null);
                }
            }
        }

        // Emit crisp non-repeating banter via SpireGptVoice + NonRepeatingLineDeck fallback
        if (!CanEmitMapBanter() || (_lastTacticalReactMs != 0 && nowMs - _lastTacticalReactMs < TacticalReactCooldownMs))
        {
            return;
        }
        _lastTacticalReactMs = nowMs;

        int insanity = Entry.Config.EffectiveBotInsanityLevel;
        float temp = MapChoreographyPlanner.ComputeSpireGptTemperature(insanity);
        string memPrompt = _runMemory.BuildPromptMemorySummary();
        string roomLabel = cls.ResolvedNextFloorNode != null ? FormatShortRoom(cls.ResolvedNextFloorNode.PointType) : "path";
        int fl = cls.ResolvedNextFloorNode != null ? MapRoutePlanner.EstimateFloorNumber(run, run.Map, cls.ResolvedNextFloorNode) : run.TotalFloor + 1;
        MapLineTokens tok = new MapLineTokens { Floor = fl, RoomName = roomLabel, HumanName = humanName };

        if (matchingBot != null)
        {
            string pers = party.GetSeatPersonality(matchingBot.Seat);
            string gloatFallback = _fallbackDeck.DrawMapLine(MapFallbackSituation.HumanAligned, pers, tok, _rng, insanity);
            string ev = $"HUMAN_ROUTE_TRACE(node=F{fl}_{roomLabel.ToUpperInvariant()}, agreed=S{matchingBot.Seat})";
            string detail = $"{humanName} traced your exact line to F{fl} {roomLabel}" + (string.IsNullOrEmpty(memPrompt) ? "" : $" | {memPrompt}");
            SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
                party, run, matchingBot.Seat, ev, humanSeat: 0, eventDetail: detail,
                temperatureOverride: temp, timeoutMs: 1200);
            DispatchCanvasVoiceReaction(party, run, mapScreen, drawings, matchingBot.Seat, req, gloatFallback, 4400, allowNeuralSilent: false);

            if (dissentingBots.Count > 0)
            {
                string dPers = party.GetSeatPersonality(dissentingBots[0].Seat);
                string concedeFallback = _fallbackDeck.DrawMapLine(MapFallbackSituation.HumanAligned, dPers, tok, _rng, insanity);
                ScheduleBanter(dissentingBots[0].Seat, concedeFallback, nowMs + 1_900UL, 4000);
            }
        }
        else if (dissentingBots.Count > 0)
        {
            int seat = dissentingBots[0].Seat;
            string pers = party.GetSeatPersonality(seat);
            string concedeFallback = _fallbackDeck.DrawMapLine(MapFallbackSituation.HumanAligned, pers, tok, _rng, insanity);
            string ev = $"HUMAN_ROUTE_TRACE(node=F{fl}_{roomLabel.ToUpperInvariant()}, rerouted=S{seat})";
            string detail = $"{humanName} traced a route to F{fl} {roomLabel}; acknowledge rerouting" + (string.IsNullOrEmpty(memPrompt) ? "" : $" | {memPrompt}");
            SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
                party, run, seat, ev, humanSeat: 0, eventDetail: detail,
                temperatureOverride: temp, timeoutMs: 1200);
            DispatchCanvasVoiceReaction(party, run, mapScreen, drawings, seat, req, concedeFallback, 4400, allowNeuralSilent: false);
        }
        else
        {
            int seat = PickAliveAiSeat(party);
            if (seat >= 0)
            {
                string pers = party.GetSeatPersonality(seat);
                string fallback = _fallbackDeck.DrawMapLine(MapFallbackSituation.HumanAligned, pers, tok, _rng, insanity);
                EmitBotReactionForSeat(party, seat, fallback, 4200);
            }
        }
    }

    private static void HandleHumanNodeVeto(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        IReadOnlyList<MapPoint> travelable,
        ulong drawerPlayerId,
        MapStrokeClassification cls,
        ulong nowMs)
    {
        MapPoint? vetoed = cls.TargetNode;
        if (vetoed == null) return;

        _floorVetoedCoords.Add(vetoed.coord);
        if (_floorHumanGuidedNextCoord.HasValue && _floorHumanGuidedNextCoord.Value.Equals(vetoed.coord))
        {
            _floorHumanGuidedNextCoord = null;
        }
        if (_floorHumanPreferredWaypoint.HasValue && _floorHumanPreferredWaypoint.Value.Equals(vetoed.coord))
        {
            _floorHumanPreferredWaypoint = null;
        }

        int vetoFloor = MapRoutePlanner.EstimateFloorNumber(run, run.Map, vetoed);
        string shortRoom = FormatShortRoom(vetoed.PointType);
        Log.Info($"[MapDoodle] Classified NodeVeto ({(cls.IsVetoCross ? "X" : "scribble")}) on {shortRoom} f{vetoFloor} ({vetoed.coord.row},{vetoed.coord.col})");

        // Find bots whose drawn route passed through the vetoed node and detour them cleanly!
        List<BotFloorDrawRecord> affected = new List<BotFloorDrawRecord>(3);
        foreach (BotFloorDrawRecord rec in _floorBotRecords.Values)
        {
            if (rec.Node0.Equals(vetoed.coord) || (rec.Route != null && rec.Route.ContainsCoord(vetoed.coord)))
            {
                affected.Add(rec);
            }
        }

        int reactorSeat = affected.Count > 0 ? affected[0].Seat : PickAliveAiSeat(party);

        if (Entry.Config.BotMapDrawing && affected.Count > 0 && travelable.Count > 0)
        {
            for (int i = 0; i < affected.Count; i++)
            {
                BotFloorDrawRecord rec = affected[i];
                if (rec.Seat < 0 || rec.Seat >= run.Players.Count) continue;
                Player p = run.Players[rec.Seat];
                if (!p.Creature.IsAlive) continue;

                string pers = party.GetSeatPersonality(rec.Seat);
                string disp = party.GetSeatDisplayName(rec.Seat);
                string chId = p.Character?.Id.Entry ?? $"SEAT {rec.Seat}";

                PlannedActRoute? detour = MapRoutePlanner.PlanFullActRoute(
                    run, rec.Seat, rec.BotPeerId, p, pers, disp, chId,
                    travelable,
                    spireNetTop2: default,
                    vetoedCoords: _floorVetoedCoords,
                    preferredWaypoint: _floorHumanPreferredWaypoint);
                if (detour != null)
                {
                    QueuePlannedRouteDrawing(
                        party, run, mapScreen, drawings, detour,
                        startDelayMs: (ulong)(220 + i * 420),
                        isRedraw: true,
                        forceCircleOnly: false,
                        extraXNode: null);
                }
            }
        }

        if (reactorSeat >= 0 && CanEmitMapBanter() && (_lastTacticalReactMs == 0 || nowMs - _lastTacticalReactMs >= TacticalReactCooldownMs))
        {
            _lastTacticalReactMs = nowMs;
            int insanity = Entry.Config.EffectiveBotInsanityLevel;
            float temp = MapChoreographyPlanner.ComputeSpireGptTemperature(insanity);
            string pers = party.GetSeatPersonality(reactorSeat);
            string memPrompt = _runMemory.BuildPromptMemorySummary();
            string fallback = _fallbackDeck.DrawMapLine(
                MapFallbackSituation.HumanVetoAck, pers,
                new MapLineTokens { Floor = vetoFloor, RoomName = shortRoom }, _rng, insanity);
            string ev = $"HUMAN_VETO(node=F{vetoFloor}_{FormatCanvasNodeType(vetoed.PointType)})";
            string detail = $"Human crossed out F{vetoFloor} {FormatRoomType(vetoed.PointType)}; acknowledge detouring" + (string.IsNullOrEmpty(memPrompt) ? "" : $" | {memPrompt}");
            SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
                party, run, reactorSeat, ev, humanSeat: 0, eventDetail: detail,
                temperatureOverride: temp, timeoutMs: 1200);
            DispatchCanvasVoiceReaction(party, run, mapScreen, drawings, reactorSeat, req, fallback, 4400, allowNeuralSilent: false);
        }
    }

    private static void HandleHumanNodeCallout(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        IReadOnlyList<MapPoint> travelable,
        ulong drawerPlayerId,
        MapStrokeClassification cls,
        ulong nowMs)
    {
        MapPoint? called = cls.TargetNode;
        if (called == null) return;

        _floorHumanPreferredWaypoint = called.coord;
        if (cls.ResolvedNextFloorNode != null)
        {
            _floorHumanGuidedNextCoord = cls.ResolvedNextFloorNode.coord;
        }

        int nodeFloor = MapRoutePlanner.EstimateFloorNumber(run, run.Map, called);
        string shortRoom = FormatShortRoom(called.PointType);
        Log.Info($"[MapDoodle] Classified NodeCallout ({(cls.IsArrowCallout ? "arrow" : "circle")}) on {shortRoom} f{nodeFloor} ({called.coord.row},{called.coord.col}) -> next={cls.ResolvedNextFloorNode?.coord.ToString() ?? "none"}");

        // Reroute any dissenting bot to route cleanly through the called-out waypoint
        if (Entry.Config.BotMapDrawing && travelable.Count > 0)
        {
            int idx = 0;
            foreach (BotFloorDrawRecord rec in new List<BotFloorDrawRecord>(_floorBotRecords.Values))
            {
                if (rec.Route != null && rec.Route.ContainsCoord(called.coord)) continue;
                if (rec.Seat < 0 || rec.Seat >= run.Players.Count) continue;
                Player p = run.Players[rec.Seat];
                if (!p.Creature.IsAlive) continue;

                string pers = party.GetSeatPersonality(rec.Seat);
                string disp = party.GetSeatDisplayName(rec.Seat);
                string chId = p.Character?.Id.Entry ?? $"SEAT {rec.Seat}";

                PlannedActRoute? updated = MapRoutePlanner.PlanFullActRoute(
                    run, rec.Seat, rec.BotPeerId, p, pers, disp, chId,
                    travelable,
                    spireNetTop2: default,
                    vetoedCoords: _floorVetoedCoords.Count > 0 ? _floorVetoedCoords : null,
                    preferredWaypoint: called.coord);
                if (updated != null && updated.ContainsCoord(called.coord))
                {
                    QueuePlannedRouteDrawing(
                        party, run, mapScreen, drawings, updated,
                        startDelayMs: (ulong)(260 + idx * 380),
                        isRedraw: true,
                        forceCircleOnly: idx > 0,
                        extraXNode: null);
                    idx++;
                }
            }
        }

        if (!CanEmitMapBanter() || (_lastTacticalReactMs != 0 && nowMs - _lastTacticalReactMs < TacticalReactCooldownMs))
        {
            return;
        }
        _lastTacticalReactMs = nowMs;

        int seat = PickAliveAiSeat(party);
        if (seat < 0) return;

        Player speaker = run.Players[seat];
        int hp = speaker.Creature?.CurrentHp ?? 50;
        int maxHp = speaker.Creature?.MaxHp ?? 80;
        int gold = speaker.Gold;
        int insanity = Entry.Config.EffectiveBotInsanityLevel;
        float temp = MapChoreographyPlanner.ComputeSpireGptTemperature(insanity);
        string speakerPers = party.GetSeatPersonality(seat);
        string memPrompt = _runMemory.BuildPromptMemorySummary();
        string fallback = _fallbackDeck.DrawMapLine(
            MapFallbackSituation.HumanCalloutAck, speakerPers,
            new MapLineTokens { Floor = nodeFloor, Hp = hp, MaxHp = maxHp, Gold = gold, RoomName = shortRoom }, _rng, insanity);
        string ev = $"HUMAN_CALLOUT(node=F{nodeFloor}_{FormatCanvasNodeType(called.PointType)})";
        string detail = $"Human circled/pointed to F{nodeFloor} {FormatRoomType(called.PointType)}; acknowledge routing there" + (string.IsNullOrEmpty(memPrompt) ? "" : $" | {memPrompt}");
        SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
            party, run, seat, ev, humanSeat: 0, eventDetail: detail,
            temperatureOverride: temp, timeoutMs: 1200);
        DispatchCanvasVoiceReaction(party, run, mapScreen, drawings, seat, req, fallback, 4400, allowNeuralSilent: false);
    }

    private static void TryHandleCompactBotDoodleInteraction(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        ulong drawerPlayerId,
        List<CompletedStroke> recentStrokes,
        List<CompletedStroke> batch,
        MapStrokeClassification cls,
        ulong nowMs)
    {
        List<CompletedStroke> clustered = BuildUnifiedArtisticCluster(recentStrokes, batch, nowMs, out Rect2 unifiedBounds);
        if (clustered.Count == 0)
        {
            unifiedBounds = cls.CombinedBounds;
        }
        MapIdleDoodler.HumanBotDoodleInteraction interaction = MapIdleDoodler.EvaluateHumanVsBotDoodles(
            clustered, unifiedBounds, _floorBotDoodles);
        if (!interaction.IsMatch) return;

        MarkStrokesReacted(clustered);
        MarkStrokesReacted(batch);
        MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
        HandleHumanBotDoodleInteraction(party, run, mapScreen, drawings, drawerPlayerId, interaction, parchment, nowMs);
    }

    private static void HandleHumanBotDoodleInteraction(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        ulong drawerPlayerId,
        MapIdleDoodler.HumanBotDoodleInteraction interaction,
        MapIdleDoodler.ParchmentBoundsInfo parchment,
        ulong nowMs)
    {
        MapIdleDoodler.BotDrawnRecord? rec = interaction.Target;
        if (rec == null) return;

        int humanSeat = ResolveHumanSeat(party, drawerPlayerId);
        int speakerSeat = (rec.Seat >= 0 && rec.Seat < run.Players.Count && run.Players[rec.Seat].Creature.IsAlive)
            ? rec.Seat
            : PickAliveAiSeat(party);
        string speakerPers = speakerSeat >= 0 ? party.GetSeatPersonality(speakerSeat) : BotPersonality.Balanced;
        RelationshipDynamic rel = (speakerSeat >= 0 && humanSeat >= 0 && Entry.Coordinator != null)
            ? Entry.Coordinator.Relationships.GetDynamic(speakerSeat, humanSeat)
            : RelationshipDynamic.Neutral;

        if (interaction.Kind == MapIdleDoodler.HumanBotDoodleInteractionKind.Defaced)
        {
            bool firstDeface = !rec.WasDefaced;
            rec.WasDefaced = true;
            if (firstDeface && speakerSeat >= 0 && humanSeat >= 0)
            {
                Entry.Coordinator?.Relationships.Adjust(speakerSeat, humanSeat, -1, "doodle_defaced");
            }

            string canvasEv = MapCanvasEvent.DefacedBotDoodle(rec.Seat, rec.Label, interaction.Style, interaction.OverlapPct);
            SpireVoiceRequest defaceReq = RecordAndBuildCanvasVoiceRequest(party, run, speakerSeat, canvasEv, humanSeat);

            // Optionally petty-redraw if the vandalized bot is Gremlin (or Tryhard rival / X-crossed)!
            bool didPettyRedraw = false;
            bool eligiblePetty = speakerSeat == rec.Seat
                && Entry.Config.BotMapDrawing
                && Entry.Config.IdleMapDoodling
                && _floorPettyRedrawCount < MaxFloorPettyRedraws
                && QuickDrawLibrary.HasClass(rec.Label)
                && (string.Equals(speakerPers, BotPersonality.Gremlin, StringComparison.Ordinal)
                    || (string.Equals(speakerPers, BotPersonality.Tryhard, StringComparison.Ordinal)
                        && (rel == RelationshipDynamic.Rivalry || string.Equals(interaction.Style, "X_SCRIBBLE", StringComparison.Ordinal))));

            if (eligiblePetty)
            {
                AiVirtualClient? client = party.Client(rec.Seat);
                if (client != null && client.Player.Creature.IsAlive)
                {
                    List<Rect2> occupied = CollectOccupiedIdleRects(_activeIdleSession);
                    int prefSide = parchment.HasVisibleParchment && rec.Centroid.X < parchment.VisibleParchmentSafeLocal.GetCenter().X ? -1 : 1;
                    if (MapIdleDoodler.TryPickVisibleMarginaliaZone(
                        parchment, occupied, prefSide, _rng,
                        out Vector2 redrawCenter, out float redrawSize, out _))
                    {
                        ulong seed = unchecked(client.NetId ^ (nowMs * 0xBF58476D1CE4E5B9UL) ^ 0x77UL);
                        List<BotStrokeSegment> redrawStrokes = MapIdleDoodler.RenderQuickDrawStrokes(
                            drawings, rec.Label, redrawCenter, redrawSize, speakerPers, seed,
                            out List<List<(float X, float Y)>> redrawLocal,
                            out Rect2 redrawBounds,
                            parchment.EffectiveSafeLocal);
                        if (redrawStrokes.Count > 0)
                        {
                            didPettyRedraw = true;
                            _floorPettyRedrawCount++;
                            RegisterBotDrawnDoodle(rec.Seat, client.NetId, rec.Label, redrawBounds, redrawLocal, nowMs);
                            EnqueueBotJob(new BotDrawingJob
                            {
                                BotPeerId = client.NetId,
                                Seat = rec.Seat,
                                TargetCoord = default,
                                Strokes = redrawStrokes,
                                EventsPerPacket = 3,
                                StrokeIndex = 0,
                                PointIndex = 0,
                                StrokeStarted = false,
                                ClearedPrevious = true,
                                StartAtMs = nowMs + 280UL,
                                LastEmitMs = 0,
                            }, "bot_doodle", run, mapScreen, drawings);
                            Log.Info($"[MapDoodle] Petty redraw of '{rec.Label}' queued by S{rec.Seat} ({speakerPers}) after human defacement ({interaction.Style}, {interaction.OverlapPct}%)");
                        }
                    }
                }
            }

            if (speakerSeat >= 0 && CanEmitMapBanter() && (_lastBotDoodleInteractMs == 0 || nowMs - _lastBotDoodleInteractMs >= BotDoodleInteractCooldownMs))
            {
                _lastBotDoodleInteractMs = nowMs;
                string line = MapIdleDoodler.BuildDefacedBotDoodleReactionLine(
                    rec.Label, interaction.Style, speakerPers, didPettyRedraw, _rng);
                Log.Info($"[MapDoodle] Defacement reaction by S{speakerSeat} ({speakerPers}) for '{rec.Label}' -> \"{line}\"");
                FilmRoomTracker.Instance.RecordMapDefacement(
                    party, run, humanSeat, rec.Seat, rec.Label, interaction.Style, interaction.OverlapPct, line);
                StartCanvasPileOnChain(
                    party, run, mapScreen, drawings, speakerSeat, humanSeat,
                    canvasEv, rec.Label, isDeface: true, isPhallic: false,
                    defaceReq, line, 4600, isRoast: false, anchorBounds: rec.Bounds);
            }
            else if (firstDeface)
            {
                FilmRoomTracker.Instance.RecordMapDefacement(
                    party, run, humanSeat, rec.Seat, rec.Label, interaction.Style, interaction.OverlapPct, "");
            }
            return;
        }

        if (interaction.Kind == MapIdleDoodler.HumanBotDoodleInteractionKind.AddedTo)
        {
            bool firstAdd = !rec.WasAddedTo;
            rec.WasAddedTo = true;
            if (firstAdd && speakerSeat >= 0 && humanSeat >= 0)
            {
                Entry.Coordinator?.Relationships.Adjust(speakerSeat, humanSeat, +1, "doodle_collab");
            }

            string canvasEv = MapCanvasEvent.AddedToBotDoodle(rec.Seat, rec.Label, interaction.Position);
            SpireVoiceRequest addedReq = RecordAndBuildCanvasVoiceRequest(party, run, speakerSeat, canvasEv, humanSeat);

            if (speakerSeat >= 0 && CanEmitMapBanter() && (_lastBotDoodleInteractMs == 0 || nowMs - _lastBotDoodleInteractMs >= BotDoodleInteractCooldownMs))
            {
                _lastBotDoodleInteractMs = nowMs;
                string line = MapIdleDoodler.BuildAddedToBotDoodleReactionLine(
                    run, rec.Label, interaction.Position, speakerPers, rel, _rng);
                Log.Info($"[MapDoodle] Collaboration reaction by S{speakerSeat} ({speakerPers}) for '{rec.Label}' ({interaction.Position}) -> \"{line}\"");
                StartCanvasPileOnChain(
                    party, run, mapScreen, drawings, speakerSeat, humanSeat,
                    canvasEv, rec.Label, isDeface: false, isPhallic: false,
                    addedReq, line, 4400, isRoast: false, anchorBounds: rec.Bounds);
            }
        }
    }

    private static void HandleHumanSusDoodle(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        ulong drawerPlayerId,
        List<CompletedStroke> clustered,
        Rect2 unifiedBounds,
        SusDoodleEvaluation susEval,
        SketchPrediction sketchPred,
        ulong nowMs)
    {
        // SusDoodle NEVER touches _floorHumanGuidedNextCoord / _floorVetoedCoords / _floorHumanPreferredWaypoint!
        Entry.Coordinator?.Superlatives.RecordMapDoodle(party, run, drawerPlayerId, isPhallic: true);

        int humanSeat = ResolveHumanSeat(party, drawerPlayerId);
        float reportedConf = MathF.Max(susEval.GeometricScore, susEval.CnnSusProb);
        string canvasEventStr = MapCanvasEvent.DrewMargin(
            MapIdleDoodler.SusDoodleLabel,
            Math.Clamp(reportedConf, 0.72f, 0.99f),
            Math.Max(1, clustered.Count));

        // Cooldown guard (8s flat so repeated spam doesn't lag the UI, without stretching to 14–20s)
        if (_lastSusDoodleReactMs != 0 && nowMs >= _lastSusDoodleReactMs && nowMs - _lastSusDoodleReactMs < SusDoodleCooldownMs)
        {
            Log.Info($"[MapDoodle] SusDoodle detected ({susEval.MatchedStyle}, geo={susEval.GeometricScore:0.00}, cnn={susEval.CnnSusProb:P0}) within {SusDoodleCooldownMs}ms cooldown — skipping duplicate pile-on.");
            return;
        }
        _lastSusDoodleReactMs = nowMs;

        // Collect all alive AI seats with personalities for the 1–3 bot staggered pile-on!
        List<(int Seat, string Personality)> aliveAi = new List<(int, string)>(party.AiSeats.Count);
        for (int i = 0; i < party.AiSeats.Count; i++)
        {
            int s = party.AiSeats[i];
            if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            aliveAi.Add((s, party.GetSeatPersonality(s)));
        }
        if (aliveAi.Count == 0) return;

        // Compute run context (floor, act, min alive HP fraction, upcoming campfire) for crisp grounded comedy!
        int floor = Math.Max(1, run.TotalFloor + 1);
        int act = Math.Max(1, run.CurrentActIndex + 1);
        float minHpFrac = 1.0f;
        for (int i = 0; i < run.Players.Count; i++)
        {
            Player p = run.Players[i];
            if (p?.Creature == null || !p.Creature.IsAlive || p.Creature.MaxHp <= 0) continue;
            float frac = (float)p.Creature.CurrentHp / p.Creature.MaxHp;
            if (frac < minHpFrac) minHpFrac = frac;
        }
        bool hasCampfire = false;
        List<MapPoint> travelable = GetTravelablePoints(run);
        for (int i = 0; i < travelable.Count; i++)
        {
            if (travelable[i].PointType == MapPointType.RestSite)
            {
                hasCampfire = true;
                break;
            }
        }

        SusDoodleReactionPlan plan = SusDoodleReactionPlanner.BuildPlan(
            aliveAi, floor, act, minHpFrac, hasCampfire, _rng);
        if (plan.Beats.Count == 0) return;

        int beat1Seat = plan.Beats[0].Seat;
        _ = RecordAndBuildCanvasVoiceRequest(party, run, beat1Seat, canvasEventStr, humanSeat);

        // Cancel any previous low-priority canvas pile-on so this 2–3 beat comedy sequence plays cleanly!
        _scheduledCanvasPileOns.Clear();

        // Schedule reactive co-doodle (MuseumFrame, TinyCrown, ArrowQuestion, CensorBar, or TinyBowtie!)
        // On >= 2 bots this runs on Beat 2 (~+1.05s so ink appears right as Bot 2 piles on); on 1 bot it runs on Beat 1!
        string visualTag = "none";
        if (Entry.Config.BotMapDrawing && plan.CoDoodleSeat >= 0 && _floorCoDoodleCount < GetMaxFloorCoDoodles() + 2)
        {
            AiVirtualClient? coClient = party.Client(plan.CoDoodleSeat);
            if (coClient != null && coClient.Player.Creature.IsAlive)
            {
                MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
                Rect2? safeOpt = parchment.HasParchment ? parchment.EffectiveSafeLocal : (Rect2?)null;
                CoDoodleKind coKind = MapCoDoodleGenerator.ToCoDoodleKind(plan.CoDoodle);
                ulong seed = unchecked(coClient.NetId ^ (nowMs * 0x9E3779B97F4A7C15UL) ^ (ulong)coKind);
                List<BotStrokeSegment> coStrokes = MapCoDoodleGenerator.BuildSpecificCoDoodle(
                    drawings, coKind, unifiedBounds, parchment.MapNodeBoundsLocal, seed, safeOpt);

                if (coStrokes.Count > 0)
                {
                    _floorCoDoodleCount++;
                    visualTag = coKind.ToString();
                    string coPers = party.GetSeatPersonality(plan.CoDoodleSeat);
                    EnqueueBotJob(new BotDrawingJob
                    {
                        BotPeerId = coClient.NetId,
                        Seat = plan.CoDoodleSeat,
                        TargetCoord = default,
                        Strokes = coStrokes,
                        EventsPerPacket = MapCoDoodleGenerator.GetStyleForPersonality(coPers).EventsPerPacket,
                        StrokeIndex = 0,
                        PointIndex = 0,
                        StrokeStarted = false,
                        ClearedPrevious = true, // Additive — NEVER erases bot's tactical route!
                        StartAtMs = nowMs + plan.CoDoodleDelayMs,
                        LastEmitMs = 0,
                    }, "bot_codoodle", run, mapScreen, drawings);
                }
            }
        }

        FilmRoomTracker.Instance.RecordMapDefacement(
            party, run, humanSeat, beat1Seat, MapIdleDoodler.SusDoodleLabel, "WILD_CANVAS",
            (int)Math.Round(reportedConf * 100f), plan.Beats[0].Line);

        Log.Info($"[MapDoodle] SusDoodle MEGA-REACT ({susEval.MatchedStyle}, geo={susEval.GeometricScore:0.00}, cnn={susEval.CnnSusProb:P0}, beats={plan.Beats.Count}, coDoodle={visualTag}@S{plan.CoDoodleSeat}) -> Beat1 S{beat1Seat}: \"{plan.Beats[0].Line}\"");

        // Schedule all 1–3 staggered beats (+0.1s, +1.3s, +2.6s) bypassing low-priority banter gates & neural [SILENT]!
        ulong roastDurMs = Math.Clamp(Entry.Config.EffectiveRoastDurationMs, 6_000UL, 10_000UL);
        for (int b = 0; b < plan.Beats.Count; b++)
        {
            SusDoodleBeat beat = plan.Beats[b];
            string detail = beat.BeatIndex switch
            {
                0 => "The human just drew a classic cheeky doodle on the map; deliver a 1-sentence dry streamer-safe deadpan roast.",
                1 => $"You just drew a {plan.CoDoodle} onto their sketchy map doodle; deliver a 1-sentence dry follow-up about your co-doodle.",
                _ => "Two teammates just roasted the human's sketchy map doodle; deliver a 1-sentence dry closer telling them to click a node.",
            };

            _scheduledCanvasPileOns.Add(new ScheduledCanvasPileOn
            {
                Generation = _suggestionGeneration,
                SpeakerSeat = beat.Seat,
                HumanSeat = humanSeat,
                CanvasEvent = canvasEventStr,
                EventDetail = detail,
                ArtLabel = MapIdleDoodler.SusDoodleLabel,
                IsDeface = false,
                IsPhallic = true,
                FireAtMs = nowMs + beat.DelayMs,
                DurationMs = beat.IsRoast ? roastDurMs : 6_200UL,
                IsRoast = beat.IsRoast,
                AnchorBounds = unifiedBounds,
                RemainingSeats = new List<int>(0),
                StepIndex = beat.BeatIndex,
                PreferredFallbackLine = beat.Line,
                BypassBanterGate = true,
                AllowNeuralSilent = false,
            });
        }
    }

    private static void HandleHumanArtisticDoodle(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        MapStrokeClassifier.MapGraphProjection? proj,
        ulong drawerPlayerId,
        List<CompletedStroke> recentStrokes,
        List<CompletedStroke> batch,
        MapStrokeClassification cls,
        ulong nowMs,
        PlayerStrokeBuffer? buf = null,
        SketchPrediction? precomputedPred = null)
    {
        // ArtisticDoodle NEVER touches _floorHumanGuidedNextCoord / _floorVetoedCoords / _floorHumanPreferredWaypoint!

        // 0. Build ONE unified multi-stroke cluster from all un-reacted recent human artistic strokes
        //    within max(18s, wait*3) & ~150px of the latest stroke (transitive expansion so multi-part sketches like
        //    head + ears + eyes + whiskers of a cat stay together without merging already-reacted art!)
        List<CompletedStroke> clustered = BuildUnifiedArtisticCluster(recentStrokes, batch, nowMs, out Rect2 unifiedBounds);
        if (clustered.Count == 0)
        {
            unifiedBounds = cls.CombinedBounds;
        }
        // Mark all clustered strokes as reacted so future drawings start completely clean!
        MarkStrokesReacted(clustered);
        MarkStrokesReacted(batch);

        MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
        Rect2? safeOpt = parchment.HasParchment ? parchment.EffectiveSafeLocal : (Rect2?)null;

        // 0.5 Check geometric overlap/proximity with active bot-drawn doodles on this floor
        //     (HUMAN_DEFACED_BOT_DOODLE vs HUMAN_ADDED_TO_BOT_DOODLE)!
        if (_floorBotDoodles.Count > 0 && clustered.Count > 0)
        {
            MapIdleDoodler.HumanBotDoodleInteraction interaction = MapIdleDoodler.EvaluateHumanVsBotDoodles(
                clustered, unifiedBounds, _floorBotDoodles);
            if (interaction.IsMatch)
            {
                Entry.Coordinator?.Superlatives.RecordMapDoodle(party, run, drawerPlayerId, isPhallic: false);
                HandleHumanBotDoodleInteraction(party, run, mapScreen, drawings, drawerPlayerId, interaction, parchment, nowMs);
                return;
            }
        }

        // 1. J7.5 QuickDraw Sketch-CNN recognition on ALL multi-stroke human artistic doodles (83 classes)!
        //    3-tier confidence: Confident (>=0.62 & >=2.2x top2), Hedged (0.42..0.62), Abstract (<0.42).
        SketchPrediction sketchPred = precomputedPred ?? default;
        if (!sketchPred.IsValid && clustered.Count > 0)
        {
            sketchPred = MapIdleDoodler.ClassifyCompletedStrokes(clustered);
            if (sketchPred.IsValid)
            {
                Log.Info($"[SketchCNN] Human sketch ({clustered.Count} strokes) -> top1={sketchPred.Top1Label} ({sketchPred.Top1Prob:P0}), top2={sketchPred.Top2Label} ({sketchPred.Top2Prob:P0})");
            }
        }

        // 1.1 Check hybrid Pure-C# Geometric + Sketch-CNN SusDoodle detector (safety net if Stage 0 didn't already dispatch!)
        if (clustered.Count > 0)
        {
            SusDoodleEvaluation susEval = SusDoodleDetector.Evaluate(ExtractPolylines(clustered), sketchPred);
            if (cls.IsSusDoodle || susEval.IsSusDoodle)
            {
                MarkStrokesReacted(clustered, markSusReacted: true);
                MarkStrokesReacted(batch, markSusReacted: true);
                if (buf != null)
                {
                    RecordReactedSpatialCluster(buf, unifiedBounds, nowMs, isSusDoodle: true);
                }
                HandleHumanSusDoodle(party, run, mapScreen, drawings, drawerPlayerId, clustered, unifiedBounds, susEval, sketchPred, nowMs);
                return;
            }
        }

        bool trashTalkEnabled = Entry.Config.TrashTalkLevel >= 1;
        bool isSusDoodleRaw = sketchPred.IsValid && MapIdleDoodler.IsSusDoodleLabel(sketchPred.Top1Label);

        MapIdleDoodler.SketchConfidenceTier confTier = MapIdleDoodler.GetHumanSketchConfidenceTier(sketchPred, allowSusDoodle: true);
        bool sketchRecognized = confTier == MapIdleDoodler.SketchConfidenceTier.Confident;
        bool sketchHedged = confTier == MapIdleDoodler.SketchConfidenceTier.Hedged;
        bool isConfidentSusDoodle = isSusDoodleRaw && sketchRecognized;
        bool suppressSusDoodleQuietly = false;

        if (buf != null && (sketchRecognized || sketchHedged))
        {
            RecordReactedSpatialCluster(buf, unifiedBounds, nowMs, isSusDoodle: false);
        }

        Entry.Coordinator?.Superlatives.RecordMapDoodle(party, run, drawerPlayerId, isPhallic: isConfidentSusDoodle);

        // 1.5 Emit canonical structured [CanvasEvent] ready for SpireGPT (HUMAN_DREW_NEAR_NODE vs HUMAN_DREW_MARGIN)
        string canvasArtLabel = suppressSusDoodleQuietly
            ? "abstract"
            : ((sketchRecognized || sketchHedged) ? sketchPred.Top1Label : "abstract");
        float canvasArtProb = suppressSusDoodleQuietly
            ? 0.0f
            : (sketchPred.IsValid ? sketchPred.Top1Prob : 0.0f);
        int humanSeat = ResolveHumanSeat(party, drawerPlayerId);
        int canvasPreviewSeat = PickAliveAiSeat(party);

        string canvasEventStr;
        if (!isConfidentSusDoodle && !cls.IsInMargin && TryFindNearestProjectedNode(proj, unifiedBounds.GetCenter(), 125f, out MapPoint? nearNode) && nearNode != null)
        {
            int nearFloor = MapRoutePlanner.EstimateFloorNumber(run, run.Map, nearNode);
            canvasEventStr = MapCanvasEvent.DrewNearNode(canvasArtLabel, canvasArtProb, nearFloor, FormatCanvasNodeType(nearNode.PointType));
        }
        else
        {
            canvasEventStr = MapCanvasEvent.DrewMargin(canvasArtLabel, canvasArtProb, Math.Max(1, clustered.Count));
        }
        _ = RecordAndBuildCanvasVoiceRequest(party, run, canvasPreviewSeat, canvasEventStr, humanSeat);

        // TrashTalkLevel == 0 + sus_doodle -> zero visual or verbal reaction
        if (suppressSusDoodleQuietly)
        {
            return;
        }

        // 2. Visual Drawing Response (Paired QuickDraw when Sketch-CNN is confident, else pure-geometry Co-Doodle!)
        //    Strictly clamped inside parchment scroll bounds (never draws off paper!).
        CoDoodleKind? coDoodleKind = null;
        string? pairedResponseTag = null;
        string? pairedBanterLine = null;
        int coDoodlerSeat = -1;

        if (Entry.Config.BotMapDrawing && Entry.Config.IdleMapDoodling && _floorCoDoodleCount < GetMaxFloorCoDoodles())
        {
            // For confident sus_doodle, pick uniformly across alive bots so Gremlin/HypeMan crown it
            // AND Tryhard/Stoic cross it out with an 'X'!
            int candidateSeat = isConfidentSusDoodle
                ? PickAliveAiSeat(party)
                : PickCoDoodlerSeat(party, run, allowAllFallback: sketchRecognized);
            if (candidateSeat >= 0)
            {
                AiVirtualClient? client = party.Client(candidateSeat);
                if (client != null)
                {
                    string pers = party.GetSeatPersonality(candidateSeat);
                    ulong seed = unchecked(client.NetId ^ (nowMs * 0x9E3779B97F4A7C15UL));

                    if (sketchRecognized)
                    {
                        MapIdleDoodler.PairedResponseResult paired = MapIdleDoodler.BuildPairedHumanSketchResponse(
                            run, drawings, sketchPred.Top1Label, unifiedBounds, parchment, pers, seed, _rng);
                        if (paired.IsValid)
                        {
                            _floorCoDoodleCount++;
                            coDoodlerSeat = candidateSeat;
                            pairedResponseTag = paired.ResponseTag;
                            pairedBanterLine = paired.BanterLine;

                            if (!string.Equals(paired.ResponseTag, "critic_x", StringComparison.Ordinal))
                            {
                                RegisterBotDrawnDoodle(
                                    candidateSeat, client.NetId, paired.ResponseTag,
                                    paired.RenderedBoundsLocal, paired.RenderedStrokesLocal, nowMs);
                            }

                            EnqueueBotJob(new BotDrawingJob
                            {
                                BotPeerId = client.NetId,
                                Seat = candidateSeat,
                                TargetCoord = default,
                                Strokes = paired.Strokes,
                                EventsPerPacket = 3,
                                StrokeIndex = 0,
                                PointIndex = 0,
                                StrokeStarted = false,
                                ClearedPrevious = true,
                                StartAtMs = nowMs + 320UL,
                                LastEmitMs = 0,
                            }, "bot_codoodle", run, mapScreen, drawings);
                            Log.Info($"[MapDoodle] Paired QuickDraw response '{paired.ResponseTag}' queued by Seat {candidateSeat} ({pers}) for human '{sketchPred.Top1Label}' ({sketchPred.Top1Prob:P0}, {clustered.Count} strokes)");
                        }
                    }
                    else
                    {
                        List<BotStrokeSegment> coStrokes = MapCoDoodleGenerator.BuildReactiveCoDoodle(
                            drawings, cls, pers, seed, out CoDoodleKind kind,
                            parchmentSafeLocal: safeOpt,
                            overrideArtBounds: unifiedBounds);

                        if (coStrokes.Count > 0)
                        {
                            _floorCoDoodleCount++;
                            coDoodleKind = kind;
                            coDoodlerSeat = candidateSeat;

                            // Additive job (ClearedPrevious = true so it NEVER wipes the bot's tactical route!)
                            EnqueueBotJob(new BotDrawingJob
                            {
                                BotPeerId = client.NetId,
                                Seat = candidateSeat,
                                TargetCoord = default,
                                Strokes = coStrokes,
                                EventsPerPacket = MapCoDoodleGenerator.GetStyleForPersonality(pers).EventsPerPacket,
                                StrokeIndex = 0,
                                PointIndex = 0,
                                StrokeStarted = false,
                                ClearedPrevious = true,
                                StartAtMs = nowMs + 340UL,
                                LastEmitMs = 0,
                            }, "bot_codoodle", run, mapScreen, drawings);
                            Log.Info($"[MapDoodle] Reactive Co-Doodle ({kind}) queued by Seat {candidateSeat} ({pers}) around human ArtisticDoodle (margin={cls.IsInMargin}, tier={confTier})");
                        }
                    }
                }
            }
        }

        // 3. Dry reaction banter (strictly gated by TrashTalkLevel > 0)
        if (!CanEmitMapBanter()) return;

        if (isConfidentSusDoodle)
        {
            ulong susCooldown = GetScaledMapArtCooldownMs(SusDoodleCooldownMs);
            if (_lastSusDoodleReactMs == 0 || nowMs - _lastSusDoodleReactMs >= susCooldown)
            {
                _lastSusDoodleReactMs = nowMs;
                string line = !string.IsNullOrEmpty(pairedBanterLine)
                    ? pairedBanterLine!
                    : MapIdleDoodler.BuildSusDoodleReactionLine(run, _rng);
                int speaker = coDoodlerSeat >= 0 ? coDoodlerSeat : PickAliveAiSeat(party);
                if (speaker >= 0)
                {
                    string visualTag = pairedResponseTag ?? "none";
                    Log.Info($"[MapDoodle] Classified ArtisticDoodle (sus_doodle:{sketchPred.Top1Prob:P0}, visual={visualTag}) -> \"{line}\"");
                    FilmRoomTracker.Instance.RecordMapDefacement(
                        party, run, humanSeat, speaker, "sus_doodle", "WILD_CANVAS",
                        (int)Math.Round(sketchPred.Top1Prob * 100f), line);
                    SpireVoiceRequest susReq = RecordAndBuildCanvasVoiceRequest(party, run, speaker, canvasEventStr, humanSeat, recordEvent: false);
                    StartCanvasPileOnChain(
                        party, run, mapScreen, drawings, speaker, humanSeat,
                        canvasEventStr, "sus_doodle", isDeface: false, isPhallic: true,
                        susReq, line, Entry.Config.EffectiveRoastDurationMs, isRoast: true, anchorBounds: unifiedBounds);
                }
            }
            return;
        }

        ulong artCooldown = GetScaledMapArtCooldownMs((sketchRecognized || sketchHedged) ? RecognizedArtReactCooldownMs : ArtReactCooldownMs);
        if (_lastArtReactMs == 0 || nowMs - _lastArtReactMs >= artCooldown)
        {
            _lastArtReactMs = nowMs;
            string line;
            if (!string.IsNullOrEmpty(pairedBanterLine))
            {
                line = pairedBanterLine!;
            }
            else if (sketchRecognized)
            {
                line = MapIdleDoodler.BuildHumanSketchReactionLine(run, sketchPred.Top1Label, sketchPred.Top1Prob, _rng);
            }
            else if (sketchHedged)
            {
                line = MapIdleDoodler.BuildHedgedHumanSketchLine(run, sketchPred, _rng);
            }
            else if (coDoodleKind.HasValue)
            {
                line = coDoodleKind.Value switch
                {
                    CoDoodleKind.MuseumFrame => CoDoodleFrameReactions[_rng.Next(CoDoodleFrameReactions.Length)],
                    CoDoodleKind.TinyCrown => CoDoodleCrownReactions[_rng.Next(CoDoodleCrownReactions.Length)],
                    CoDoodleKind.ArrowQuestion => CoDoodleQuestionReactions[_rng.Next(CoDoodleQuestionReactions.Length)],
                    CoDoodleKind.MirroredEcho => CoDoodleEchoReactions[_rng.Next(CoDoodleEchoReactions.Length)],
                    _ => PickNonRepeating(DryArtReactions, ref _lastArtLineIdx),
                };
            }
            else
            {
                line = PickNonRepeating(DryArtReactions, ref _lastArtLineIdx);
            }

            int speaker = coDoodlerSeat >= 0 ? coDoodlerSeat : PickAliveAiSeat(party);
            if (speaker >= 0)
            {
                string visualTag = pairedResponseTag ?? coDoodleKind?.ToString() ?? "none";
                Log.Info($"[MapDoodle] Classified ArtisticDoodle (tier={confTier}, sketch={(sketchPred.IsValid ? $"{sketchPred.Top1Label}:{sketchPred.Top1Prob:P0}" : "none")}, visual={visualTag}) -> \"{line}\"");
                SpireVoiceRequest artReq = RecordAndBuildCanvasVoiceRequest(party, run, speaker, canvasEventStr, humanSeat, recordEvent: false);
                StartCanvasPileOnChain(
                    party, run, mapScreen, drawings, speaker, humanSeat,
                    canvasEventStr, canvasArtLabel, isDeface: false, isPhallic: false,
                    artReq, line, 4400, isRoast: false, anchorBounds: unifiedBounds);
            }
        }
    }

    private static bool TryFindNearestProjectedNode(
        MapStrokeClassifier.MapGraphProjection? proj,
        Vector2 pointLocal,
        float maxDistPx,
        out MapPoint? nearestPoint)
    {
        nearestPoint = null;
        if (proj == null || proj.Nodes.Count == 0) return false;
        float bestDist = maxDistPx;
        for (int i = 0; i < proj.Nodes.Count; i++)
        {
            var pn = proj.Nodes[i];
            float d = pn.Center.DistanceTo(pointLocal);
            if (d <= bestDist)
            {
                bestDist = d;
                nearestPoint = pn.Point;
            }
        }
        return nearestPoint != null;
    }

    private static string FormatCanvasNodeType(MapPointType type) => type switch
    {
        MapPointType.Elite => "ELITE",
        MapPointType.RestSite => "CAMPFIRE",
        MapPointType.Shop => "SHOP",
        MapPointType.Treasure => "TREASURE",
        MapPointType.Unknown => "MYSTERY",
        MapPointType.Boss => "BOSS",
        MapPointType.Monster => "FIGHT",
        MapPointType.Ancient => "ANCIENT",
        _ => "NODE",
    };

    private static int ResolveHumanSeat(AiPartyRun party, ulong playerId)
    {
        for (int i = 0; i < party.Run.Players.Count; i++)
        {
            if (party.Run.Players[i].NetId == playerId) return i;
        }
        return party.HumanSeats.Count > 0 ? party.HumanSeats[0] : 0;
    }

    private static List<CompletedStroke> BuildUnifiedArtisticCluster(
        List<CompletedStroke> recentStrokes,
        List<CompletedStroke> batch,
        ulong nowMs,
        out Rect2 unifiedBounds)
    {
        List<CompletedStroke> cluster = new List<CompletedStroke>(Math.Max(batch.Count, 8));
        HashSet<CompletedStroke> included = new HashSet<CompletedStroke>();
        bool hasBounds = false;
        unifiedBounds = default;

        // Seed cluster with all un-reacted strokes from the latest batch
        for (int i = 0; i < batch.Count; i++)
        {
            CompletedStroke st = batch[i];
            if (st.Reacted) continue;
            if (included.Add(st))
            {
                cluster.Add(st);
                unifiedBounds = hasBounds ? unifiedBounds.Merge(st.Bounds) : st.Bounds;
                hasBounds = true;
            }
        }
        if (cluster.Count == 0 && batch.Count > 0)
        {
            for (int i = 0; i < batch.Count; i++)
            {
                CompletedStroke st = batch[i];
                if (included.Add(st))
                {
                    cluster.Add(st);
                    unifiedBounds = hasBounds ? unifiedBounds.Merge(st.Bounds) : st.Bounds;
                    hasBounds = true;
                }
            }
        }
        if (!hasBounds) return cluster;

        // Iteratively expand cluster to include all recent un-reacted strokes within max(18s, wait*3) & 150px
        ulong clusterWindowMs = GetArtisticClusterWindowMs();
        bool addedAny = true;
        int guard = 0;
        while (addedAny && guard++ < 16)
        {
            addedAny = false;
            Rect2 probe = unifiedBounds.Grow(ArtisticClusterMarginPx);
            for (int i = 0; i < recentStrokes.Count; i++)
            {
                CompletedStroke st = recentStrokes[i];
                if (st.Reacted || included.Contains(st)) continue;
                if (nowMs < st.TimestampMs || nowMs - st.TimestampMs > clusterWindowMs) continue;
                if (st.Bounds.Intersects(probe))
                {
                    included.Add(st);
                    cluster.Add(st);
                    unifiedBounds = unifiedBounds.Merge(st.Bounds);
                    addedAny = true;
                }
            }
        }

        // Preserve chronological stroke order
        cluster.Sort((a, b) => a.TimestampMs.CompareTo(b.TimestampMs));
        return cluster;
    }

    /// <summary>
    /// Builds a spatial candidate cluster for continuous pen-up <c>SusDoodle</c> re-evaluation.
    /// Unlike <see cref="BuildUnifiedArtisticCluster"/>, includes recent strokes within 10s &amp; 150px
    /// that have NOT yet fired a <c>SusDoodle</c> (<c>!st.SusReacted</c>), so even if Stroke 1 (left circle)
    /// paused &gt;650ms near a map node and triggered a tentative <c>NodeCallout</c>, completing Strokes 2 &amp; 3
    /// still snaps together and fires <c>SusDoodle</c> immediately!
    /// </summary>
    private static List<CompletedStroke> BuildSusDoodleCandidateCluster(
        List<CompletedStroke> recentStrokes,
        List<CompletedStroke> batch,
        ulong nowMs,
        out Rect2 unifiedBounds)
    {
        List<CompletedStroke> cluster = new List<CompletedStroke>(Math.Max(batch.Count, 8));
        HashSet<CompletedStroke> included = new HashSet<CompletedStroke>();
        bool hasBounds = false;
        unifiedBounds = default;

        for (int i = 0; i < batch.Count; i++)
        {
            CompletedStroke st = batch[i];
            if (st.SusReacted) continue;
            if (included.Add(st))
            {
                cluster.Add(st);
                unifiedBounds = hasBounds ? unifiedBounds.Merge(st.Bounds) : st.Bounds;
                hasBounds = true;
            }
        }
        if (!hasBounds) return cluster;

        const ulong susClusterWindowMs = 10_000UL;
        bool addedAny = true;
        int guard = 0;
        while (addedAny && guard++ < 16)
        {
            addedAny = false;
            Rect2 probe = unifiedBounds.Grow(ArtisticClusterMarginPx);
            for (int i = 0; i < recentStrokes.Count; i++)
            {
                CompletedStroke st = recentStrokes[i];
                if (st.SusReacted || included.Contains(st)) continue;
                if (nowMs < st.TimestampMs || nowMs - st.TimestampMs > susClusterWindowMs) continue;
                if (st.Bounds.Intersects(probe))
                {
                    included.Add(st);
                    cluster.Add(st);
                    unifiedBounds = unifiedBounds.Merge(st.Bounds);
                    addedAny = true;
                }
            }
        }

        cluster.Sort((a, b) => a.TimestampMs.CompareTo(b.TimestampMs));
        return cluster;
    }

    private static List<IReadOnlyList<(float X, float Y)>> ExtractPolylines(IReadOnlyList<CompletedStroke> strokes)
    {
        var list = new List<IReadOnlyList<(float X, float Y)>>(strokes.Count);
        for (int i = 0; i < strokes.Count; i++)
        {
            Vector2[] src = (strokes[i].Points != null && strokes[i].Points.Length >= 2)
                ? strokes[i].Points
                : strokes[i].Resampled;
            if (src == null || src.Length < 2) continue;
            var pts = new (float X, float Y)[src.Length];
            for (int k = 0; k < src.Length; k++)
            {
                pts[k] = (src[k].X, src[k].Y);
            }
            list.Add(pts);
        }
        return list;
    }

    private static int PickCoDoodlerSeat(AiPartyRun party, RunState run, bool allowAllFallback = false)
    {
        // Prefer Gremlin or HypeMan alive bots; for recognized sketches (or fallback) allow Balanced / other alive bots
        List<int> primary = new List<int>(3);
        List<int> secondary = new List<int>(3);
        for (int i = 0; i < party.AiSeats.Count; i++)
        {
            int s = party.AiSeats[i];
            if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            string pers = party.GetSeatPersonality(s);
            if (string.Equals(pers, BotPersonality.Gremlin, StringComparison.Ordinal)
                || string.Equals(pers, BotPersonality.HypeMan, StringComparison.Ordinal)
                || string.Equals(pers, BotPersonality.Clown, StringComparison.Ordinal))
            {
                primary.Add(s);
            }
            else if (allowAllFallback)
            {
                secondary.Add(s);
            }
        }
        if (primary.Count > 0) return primary[_rng.Next(primary.Count)];
        if (secondary.Count > 0) return secondary[_rng.Next(secondary.Count)];
        return -1;
    }

    private static HashSet<MapCoord>? CollectBotRouteCoords()
    {
        if (_floorBotRecords.Count == 0) return null;
        HashSet<MapCoord> set = new HashSet<MapCoord>(32);
        foreach (BotFloorDrawRecord rec in _floorBotRecords.Values)
        {
            set.Add(rec.Node0);
            if (rec.Route != null)
            {
                for (int i = 0; i < rec.Route.Nodes.Count; i++)
                {
                    set.Add(rec.Route.Nodes[i].coord);
                }
            }
        }
        return set;
    }

    // =========================================================================
    //  Banter & Speaker Helpers (Strictly respects TrashTalkLevel == 0!)
    // =========================================================================

    private static bool CanEmitMapBanter(bool bypassTrashTalkGate = false) =>
        !Entry.IsSmokeTest
        && (bypassTrashTalkGate
            ? (Entry.Config.SpeechBubbles || Entry.Config.ShowActivityToasts)
            : Entry.Config.TrashTalkLevel > 0);

    private static void ScheduleBanter(int seat, string message, ulong fireAtMs, ulong durationMs, bool isRoast = false)
    {
        if (string.IsNullOrWhiteSpace(message) || !CanEmitMapBanter()) return;
        if (_scheduledBanter.Count >= 4) _scheduledBanter.RemoveAt(0);
        _scheduledBanter.Add(new ScheduledMapBanter
        {
            Generation = _suggestionGeneration,
            Seat = seat,
            Message = message,
            FireAtMs = fireAtMs,
            DurationMs = durationMs,
            IsRoast = isRoast,
        });
    }

    private static void PumpScheduledBanter(AiPartyRun party, ulong nowMs)
    {
        for (int i = _scheduledBanter.Count - 1; i >= 0; i--)
        {
            ScheduledMapBanter item = _scheduledBanter[i];
            if (item.Generation != _suggestionGeneration)
            {
                _scheduledBanter.RemoveAt(i);
                continue;
            }
            if (nowMs < item.FireAtMs) continue;

            _scheduledBanter.RemoveAt(i);
            if (CanEmitMapBanter())
            {
                EmitBotReactionForSeat(party, item.Seat, item.Message, item.DurationMs, item.IsRoast);
            }
        }
    }

    private static int PickAliveAiSeat(AiPartyRun party)
    {
        if (party.AiSeats.Count == 0) return -1;
        List<int> aliveSeats = new List<int>(party.AiSeats.Count);
        for (int i = 0; i < party.AiSeats.Count; i++)
        {
            int s = party.AiSeats[i];
            if (s >= 0 && s < party.Run.Players.Count && party.Run.Players[s].Creature.IsAlive)
            {
                aliveSeats.Add(s);
            }
        }
        if (aliveSeats.Count > 0) return aliveSeats[_rng.Next(aliveSeats.Count)];
        return party.AiSeats[_rng.Next(party.AiSeats.Count)];
    }

    private static void EmitBotReactionForSeat(
        AiPartyRun party,
        int chosenSeat,
        string message,
        ulong durationMs,
        bool isRoast = false,
        bool bypassBanterGate = false,
        BanterSpeechMeta? meta = null)
    {
        if (string.IsNullOrWhiteSpace(message) || !CanEmitMapBanter(bypassBanterGate)) return;
        if (chosenSeat < 0 || chosenSeat >= party.Run.Players.Count) return;

        Player speaker = party.Run.Players[chosenSeat];
        string charId = speaker.Character?.Id.Entry ?? $"SEAT {chosenSeat}";

        if (!Entry.IsSmokeTest)
        {
            string safeForLog = SpireGptTextSanitizer.SanitizeBubbleText(
                message,
                allowPwinJargon: BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled,
                out _,
                out _);
            if (!string.IsNullOrWhiteSpace(safeForLog))
            {
                BanterFlightContext ctx = BanterFlightContextBuilder.CaptureLive(
                    seat: chosenSeat,
                    party: party,
                    run: party.Run,
                    speakerOverride: party.GetSeatDisplayName(chosenSeat),
                    characterOverride: charId,
                    screenOverride: "MAP");
                BanterFlightRecorder.RecordUtterance(
                    in ctx,
                    trigger: !string.IsNullOrWhiteSpace(meta?.Trigger) ? meta!.Value.Trigger : "map_doodle_react",
                    source: !string.IsNullOrWhiteSpace(meta?.Source) ? meta!.Value.Source : "map_route_planner",
                    finalText: safeForLog,
                    prompt: meta?.Prompt,
                    rawOutput: meta?.RawOutput,
                    latencyMs: meta?.LatencyMs ?? 0.0);
            }
        }

        Entry.Coordinator?.RecordSquadChat($"S{chosenSeat}/{party.GetSeatDisplayName(chosenSeat)}", message);
        if (isRoast) Entry.Coordinator?.Superlatives.RecordRoast(party, party.Run, chosenSeat);

        bool bubbleShown = Entry.Config.SpeechBubbles && Entry.SpeechBubbles != null;
        if (bubbleShown)
        {
            Entry.SpeechBubbles!.ShowCallout(speaker, chosenSeat, message, durationMs, isRoast, recordInFlightRecorder: false);
        }
        else if (Entry.Config.ShowActivityToasts)
        {
            Entry.Overlay?.PushActivityToast(chosenSeat, charId, message);
        }

        if (party.IsHybridMultiplayer)
        {
            BubbleSyncProtocol.BroadcastBubble(
                chosenSeat,
                charId,
                message,
                isHold: false,
                holdDurationSec: durationMs / 1000.0,
                isRoast: isRoast);
            if (!bubbleShown && Entry.Config.ShowActivityToasts)
            {
                BubbleSyncProtocol.BroadcastToast(chosenSeat, charId, message);
            }
        }
    }

    private static string ResolveHumanDisplayName(AiPartyRun party, ulong playerId)
    {
        try
        {
            string? platName = PlatformUtil.GetPlayerName(party.Net.Platform, playerId);
            if (!string.IsNullOrWhiteSpace(platName) && !platName.StartsWith("Player", StringComparison.OrdinalIgnoreCase))
            {
                string trimmed = platName.Trim();
                return trimmed.Length > 16 ? trimmed.Substring(0, 16) : trimmed;
            }
        }
        catch { }

        for (int i = 0; i < party.Run.Players.Count; i++)
        {
            Player p = party.Run.Players[i];
            if (p.NetId == playerId)
            {
                return Config.FormatCharTitle(p.Character?.Id.Entry);
            }
        }
        return "you";
    }

    private static string PickNonRepeating(string[] pool, ref int lastIdx)
    {
        if (pool.Length == 0) return "";
        if (pool.Length == 1) { lastIdx = 0; return pool[0]; }
        int idx = _rng.Next(pool.Length);
        if (idx == lastIdx) idx = (idx + 1 + _rng.Next(pool.Length - 1)) % pool.Length;
        lastIdx = idx;
        return pool[idx];
    }

    public static string FormatRoomType(MapPointType type) => type switch
    {
        MapPointType.Elite => "Elite",
        MapPointType.RestSite => "Campfire",
        MapPointType.Shop => "Shop",
        MapPointType.Treasure => "Treasure",
        MapPointType.Unknown => "Mystery room",
        MapPointType.Boss => "Boss",
        MapPointType.Monster => "Fight",
        MapPointType.Ancient => "Ancient",
        _ => "node",
    };

    private static string FormatShortRoom(MapPointType type) => type switch
    {
        MapPointType.Elite => "elite",
        MapPointType.RestSite => "campfire",
        MapPointType.Shop => "shop",
        MapPointType.Treasure => "chest",
        MapPointType.Unknown => "?",
        MapPointType.Boss => "boss",
        MapPointType.Monster => "fight",
        MapPointType.Ancient => "ancient",
        _ => "node",
    };

    // =========================================================================
    //  Pure-Math Stroke Analyzer (shared with MapStrokeClassifier)
    // =========================================================================

    private static CompletedStroke? TryBuildNearbyDotStroke(
        IReadOnlyList<Vector2> raw,
        PlayerStrokeBuffer buf,
        ulong nowMs)
    {
        if (raw == null || raw.Count == 0 || buf.RecentStrokes.Count == 0) return null;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        float pathLen = 0f;
        Vector2[] pts = new Vector2[raw.Count];
        Vector2 sum = Vector2.Zero;
        for (int i = 0; i < raw.Count; i++)
        {
            Vector2 p = raw[i];
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) return null;
            pts[i] = p;
            sum += p;
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
            if (i > 0) pathLen += pts[i - 1].DistanceTo(p);
        }
        Vector2 centroid = sum / pts.Length;

        // Only keep a short dot stroke if there is an unreacted recent stroke within 6s and ~130px
        bool nearRecent = false;
        for (int i = buf.RecentStrokes.Count - 1; i >= 0; i--)
        {
            CompletedStroke prev = buf.RecentStrokes[i];
            if (prev.Reacted) continue;
            if (nowMs < prev.TimestampMs || nowMs - prev.TimestampMs > 6_000UL) continue;
            if (prev.Bounds.Grow(130f).HasPoint(centroid))
            {
                nearRecent = true;
                break;
            }
        }
        if (!nearRecent) return null;

        float w = MathF.Max(2f, maxX - minX);
        float h = MathF.Max(2f, maxY - minY);
        Rect2 bounds = new Rect2(minX, minY, w, h);
        return new CompletedStroke
        {
            Points = pts,
            Resampled = pts,
            TimestampMs = nowMs,
            Bounds = bounds,
            Diag = MathF.Sqrt(w * w + h * h),
            PathLength = pathLen,
            TotalAbsTurn = 0f,
            Centroid = centroid,
            Start = pts[0],
            End = pts[pts.Length - 1],
            MajorAxis = Vector2.Right,
            MinorAxis = Vector2.Down,
            MajorSpan = MathF.Max(w, h),
            MinorSpan = MathF.Min(w, h),
            ObbAspectRatio = 1f,
            EndMinU = pts[0],
            EndMaxU = pts[pts.Length - 1],
            Reacted = false,
        };
    }

    public static CompletedStroke? AnalyzeStroke(IReadOnlyList<Vector2> raw, ulong timestampMs)
    {
        if (raw == null || raw.Count < 3) return null;

        int n = raw.Count;
        Vector2[] pts = new Vector2[n];
        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        float pathLen = 0f;

        for (int i = 0; i < n; i++)
        {
            Vector2 p = raw[i];
            pts[i] = p;
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
            if (i > 0) pathLen += pts[i - 1].DistanceTo(p);
        }

        if (pathLen < 12f) return null;

        float step = Math.Clamp(pathLen / 36f, 8f, 18f);
        Vector2[] resampled = ResampleByArcLength(pts, pathLen, step);
        if (resampled.Length < 4) resampled = pts;

        Vector2 centroid = Vector2.Zero;
        for (int i = 0; i < resampled.Length; i++) centroid += resampled[i];
        centroid /= resampled.Length;

        float cxx = 0f, cxy = 0f, cyy = 0f;
        for (int i = 0; i < resampled.Length; i++)
        {
            float dx = resampled[i].X - centroid.X;
            float dy = resampled[i].Y - centroid.Y;
            cxx += dx * dx;
            cxy += dx * dy;
            cyy += dy * dy;
        }
        float angle = 0.5f * MathF.Atan2(2f * cxy, cxx - cyy);
        Vector2 major = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        Vector2 minor = new Vector2(-major.Y, major.X);

        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;
        for (int i = 0; i < resampled.Length; i++)
        {
            Vector2 d = resampled[i] - centroid;
            float u = d.Dot(major);
            float v = d.Dot(minor);
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        float spanU = maxU - minU;
        float spanV = maxV - minV;
        if (spanV > spanU)
        {
            (major, minor) = (minor, new Vector2(-minor.Y, minor.X));
            (minU, maxU, minV, maxV) = (minV, maxV, -maxU, -minU);
            (spanU, spanV) = (spanV, spanU);
        }

        Vector2 sumMinU = Vector2.Zero, sumMaxU = Vector2.Zero;
        int cntMinU = 0, cntMaxU = 0;
        float endBand = MathF.Max(10f, spanU * 0.14f);
        for (int i = 0; i < resampled.Length; i++)
        {
            float u = (resampled[i] - centroid).Dot(major);
            if (u <= minU + endBand) { sumMinU += resampled[i]; cntMinU++; }
            if (u >= maxU - endBand) { sumMaxU += resampled[i]; cntMaxU++; }
        }
        Vector2 endMinU = cntMinU > 0 ? sumMinU / cntMinU : centroid + major * minU;
        Vector2 endMaxU = cntMaxU > 0 ? sumMaxU / cntMaxU : centroid + major * maxU;

        float totalTurn = ComputeTotalAbsTurn(resampled);

        float w = maxX - minX;
        float h = maxY - minY;
        float diag = MathF.Sqrt(w * w + h * h);
        float obbAspect = spanU / MathF.Max(1f, spanV);

        return new CompletedStroke
        {
            Points = pts,
            Resampled = resampled,
            TimestampMs = timestampMs,
            Bounds = new Rect2(minX, minY, w, h),
            Diag = diag,
            PathLength = pathLen,
            TotalAbsTurn = totalTurn,
            Centroid = centroid,
            Start = pts[0],
            End = pts[n - 1],
            MajorAxis = major,
            MinorAxis = minor,
            MinU = minU,
            MaxU = maxU,
            MinV = minV,
            MaxV = maxV,
            MajorSpan = spanU,
            MinorSpan = spanV,
            ObbAspectRatio = obbAspect,
            EndMinU = endMinU,
            EndMaxU = endMaxU,
        };
    }

    private static Vector2[] ResampleByArcLength(Vector2[] pts, float totalLen, float step)
    {
        int est = Math.Clamp((int)(totalLen / step) + 2, 4, 96);
        List<Vector2> outPts = new List<Vector2>(est) { pts[0] };
        float accum = 0f;
        for (int i = 1; i < pts.Length; i++)
        {
            Vector2 a = pts[i - 1];
            Vector2 b = pts[i];
            float seg = a.DistanceTo(b);
            if (seg < 0.001f) continue;

            while (accum + seg >= step)
            {
                float t = (step - accum) / seg;
                Vector2 np = a.Lerp(b, t);
                outPts.Add(np);
                if (outPts.Count >= 96) return outPts.ToArray();
                a = np;
                seg = a.DistanceTo(b);
                accum = 0f;
            }
            accum += seg;
        }
        if (outPts[outPts.Count - 1].DistanceSquaredTo(pts[pts.Length - 1]) > 4f)
        {
            outPts.Add(pts[pts.Length - 1]);
        }
        return outPts.ToArray();
    }

    private static float ComputeTotalAbsTurn(Vector2[] pts)
    {
        if (pts.Length < 3) return 0f;
        float total = 0f;
        Vector2 prevDir = Vector2.Zero;
        bool hasPrev = false;
        for (int i = 1; i < pts.Length; i++)
        {
            Vector2 seg = pts[i] - pts[i - 1];
            float len = seg.Length();
            if (len < 2f) continue;
            Vector2 dir = seg / len;
            if (hasPrev)
            {
                float dot = Math.Clamp(prevDir.Dot(dir), -1f, 1f);
                total += MathF.Acos(dot);
            }
            prevDir = dir;
            hasPrev = true;
        }
        return total;
    }

    public static bool IsClosedLoopCandidate(CompletedStroke s)
    {
        if (s.Bounds.Size.X < 26f || s.Bounds.Size.Y < 26f) return false;
        if (s.Bounds.Size.X > 300f || s.Bounds.Size.Y > 300f) return false;
        if (s.ObbAspectRatio > 2.15f) return false;

        float closedDist = s.Start.DistanceTo(s.End);
        if (closedDist > MathF.Max(52f, 0.50f * s.Diag)) return false;

        if (s.TotalAbsTurn < 3.8f || s.TotalAbsTurn > 13.0f) return false;
        float avgDiam = 0.5f * (s.MajorSpan + s.MinorSpan);
        if (s.PathLength < 2.00f * avgDiam) return false;

        return true;
    }

    // =========================================================================
    //  PART B: Full-Act Competing Route Wars & Contextual State Marks
    // =========================================================================

    /// <summary>
    /// Called by <see cref="AiSeatCoordinator"/> whenever an AI seat casts its map vote.
    /// If the bot changed its mind from its initial map suggestion, clears ONLY that bot's
    /// old strokes and sketches its aligned circle + route.
    /// </summary>
    public static void NotifyBotMapVote(
        AiPartyRun party,
        RunState run,
        int seat,
        AiVirtualClient client,
        MapCoord votedCoord)
    {
        if (BubbleSyncProtocol.IsClientDisplayMode || !Entry.Config.BotMapDrawing || Entry.IsSmokeTest) return;
        if (party == null || run == null || client == null) return;

        MapPoint? target = run.Map?.GetPoint(votedCoord);
        if (target == null)
        {
            List<MapPoint> travelable = GetTravelablePoints(run);
            for (int i = 0; i < travelable.Count; i++)
            {
                if (travelable[i].coord.Equals(votedCoord))
                {
                    target = travelable[i];
                    break;
                }
            }
        }
        if (target == null) return;

        _floorVotedBots.Add(client.NetId);
        if (_floorBotRecords.TryGetValue(client.NetId, out BotFloorDrawRecord? existing)
            && existing.Node0.Equals(target.coord))
        {
            return;
        }

        NMapScreen? mapScreen = NMapScreen.Instance;
        if (mapScreen == null || !GodotObject.IsInstanceValid(mapScreen) || !mapScreen.IsOpen) return;
        NMapDrawings? drawings = mapScreen.Drawings;
        if (drawings == null || !GodotObject.IsInstanceValid(drawings) || !drawings._initialized) return;

        string pers = party.GetSeatPersonality(seat);
        string disp = party.GetSeatDisplayName(seat);
        string charId = client.Player.Character?.Id.Entry ?? $"SEAT {seat}";
        PlannedActRoute? route = MapRoutePlanner.PlanFullActRouteFromNode(
            run, seat, client.NetId, client.Player, pers, disp, charId, target,
            vetoedCoords: _floorVetoedCoords.Count > 0 ? _floorVetoedCoords : null,
            preferredWaypoint: _floorHumanPreferredWaypoint);
        if (route != null)
        {
            QueuePlannedRouteDrawing(
                party, run, mapScreen, drawings, route,
                startDelayMs: 0UL,
                isRedraw: true,
                forceCircleOnly: HasOverlappingRouteAlreadyDrawn(route, excludePeer: client.NetId),
                extraXNode: null);
        }
    }

    /// <summary>
    /// Compatibility helper used by <see cref="AiSeatCoordinator"/> for compact route logging.
    /// Delegates to <see cref="MapRoutePlanner.PlanFullActRouteFromNode"/>.
    /// </summary>
    public static List<MapPoint> PlanLookaheadRoute(RunState run, Player? botPlayer, ulong botPeerId, MapPoint node0)
    {
        if (run?.Map == null || node0 == null) return new List<MapPoint>();
        int seat = -1;
        string pers = BotPersonality.Balanced;
        if (AiPartyRun.Current != null && botPlayer != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                if (ReferenceEquals(run.Players[i], botPlayer))
                {
                    seat = i;
                    pers = AiPartyRun.Current.GetSeatPersonality(i);
                    break;
                }
            }
        }
        PlannedActRoute? planned = MapRoutePlanner.PlanFullActRouteFromNode(
            run, seat, botPeerId, botPlayer, pers, "", "", node0);
        return planned != null && planned.Nodes.Count > 0 ? planned.Nodes : new List<MapPoint> { node0 };
    }

    public static string FormatRouteSummary(IReadOnlyList<MapPoint> route)
    {
        if (route == null || route.Count == 0) return "(none)";
        int limit = Math.Min(route.Count, 6);
        string[] parts = new string[limit];
        for (int i = 0; i < limit; i++)
        {
            MapPoint pt = route[i];
            parts[i] = $"{FormatRoomType(pt.PointType)} ({pt.coord.row},{pt.coord.col})";
        }
        string head = string.Join(" -> ", parts);
        return route.Count > limit ? $"{head} -> ... ({route.Count} nodes)" : head;
    }

    private static void TryStartFloorBotSuggestions(
        AiPartyRun party,
        RunManager rm,
        RunState run,
        NMapScreen mapScreen,
        ulong nowMs)
    {
        (int Act, int Floor) floorKey = (run.CurrentActIndex, run.TotalFloor);
        MapSuggestionTickAction tickAction = _suggestionState.Evaluate(floorKey);
        if (tickAction == MapSuggestionTickAction.AlreadyRendered) return;

        bool inCombat = CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
        if (inCombat && !mapScreen.IsTravelEnabled) return;

        MapSelectionSynchronizer? mapSync = rm.MapSelectionSynchronizer;
        if (mapSync != null && party.HumanSeats.Count > 0)
        {
            bool allHumansVoted = true;
            foreach (int hs in party.HumanSeats)
            {
                if (hs >= 0 && hs < run.Players.Count && !mapSync.GetVote(run.Players[hs]).HasValue)
                {
                    allHumansVoted = false;
                    break;
                }
            }
            if (allHumansVoted) return;
        }

        if (tickAction == MapSuggestionTickAction.RenderRetained)
        {
            IReadOnlyList<MapPoint> retainedTravelable = _resolvedBatchTravelable ?? GetTravelablePoints(run);
            if (FinalizeFloorRoutePlans(party, _resolvedBatchRun ?? run, retainedTravelable, floorKey))
            {
                _suggestionState.MarkRendered(floorKey);
                _resolvedBatchRun = null;
                _resolvedBatchTravelable = null;
            }
            return;
        }

        if (tickAction == MapSuggestionTickAction.AwaitInFlight) return;

        List<MapPoint> travelable = GetTravelablePoints(run);
        if (travelable.Count == 0) return;

        IBotBrain? brain = Entry.Coordinator?.Brain;
        if (brain == null) return;

        List<int> activeSeats = new List<int>(party.AiSeats.Count);
        for (int i = 0; i < party.AiSeats.Count; i++)
        {
            int s = party.AiSeats[i];
            if (s < 0 || s >= run.Players.Count) continue;
            AiVirtualClient? client = party.Client(s);
            if (client == null || !client.Player.Creature.IsAlive) continue;
            activeSeats.Add(s);
        }
        if (activeSeats.Count == 0) return;

        ClearFloorDrawingTracking();
        int gen = ++_suggestionGeneration;
        _suggestionState.MarkRequested(floorKey);
        _pendingBatchFloorKey = floorKey;
        _pendingBatchGen = gen;
        _pendingBatchExpected = activeSeats.Count;
        _pendingBatchFinalized = false;
        _pendingBatchResolutions.Clear();

        for (int idx = 0; idx < activeSeats.Count; idx++)
        {
            int seatCap = activeSeats[idx];
            AiVirtualClient client = party.Client(seatCap)!;
            ulong botPeerId = client.NetId;
            Player playerCap = client.Player;
            string charCap = playerCap.Character?.Id.Entry ?? $"SEAT {seatCap}";
            string persCap = party.GetSeatPersonality(seatCap);
            string dispCap = party.GetSeatDisplayName(seatCap);
            int orderCap = idx;

            if (brain is TcpBrain tcpMap)
            {
                var (frame, actions) = tcpMap.EncodeMapOnMainThread(run, seatCap, travelable);
                if (frame != null && actions.Count > 0)
                {
                    _ = Task.Run(() =>
                    {
                        TcpBrain.MapTopCandidates top2 = tcpMap.ResolveMapTopCandidatesOffThread(
                            frame, actions, charCap, seatCap, persCap);
                        Callable.From(() =>
                        {
                            if (gen != _suggestionGeneration || AiPartyRun.Current != party) return;
                            if (top2.Top1 == null)
                            {
                                top2 = BuildFallbackTopCandidates(brain, run, playerCap, seatCap, travelable);
                            }
                            OnBotFloorTopCandidatesResolved(party, run, travelable, gen, new PendingSeatResolution
                            {
                                Seat = seatCap,
                                BotPeerId = botPeerId,
                                Player = playerCap,
                                Personality = persCap,
                                DisplayName = dispCap,
                                CharId = charCap,
                                Order = orderCap,
                                Top2 = top2,
                            });
                        }).CallDeferred();
                    });
                    continue;
                }
            }

            TcpBrain.MapTopCandidates syncTop2 = BuildFallbackTopCandidates(brain, run, playerCap, seatCap, travelable);
            OnBotFloorTopCandidatesResolved(party, run, travelable, gen, new PendingSeatResolution
            {
                Seat = seatCap,
                BotPeerId = botPeerId,
                Player = playerCap,
                Personality = persCap,
                DisplayName = dispCap,
                CharId = charCap,
                Order = orderCap,
                Top2 = syncTop2,
            });
        }
    }

    private static TcpBrain.MapTopCandidates BuildFallbackTopCandidates(
        IBotBrain brain,
        RunState run,
        Player player,
        int seat,
        IReadOnlyList<MapPoint> travelable)
    {
        MapPoint? p1 = brain.ChooseMapNode(run, player, seat, travelable, humanVote: null);
        MapPoint? p2 = null;
        if (travelable.Count >= 2 && p1 != null)
        {
            for (int i = 0; i < travelable.Count; i++)
            {
                if (!travelable[i].coord.Equals(p1.coord))
                {
                    p2 = travelable[i];
                    break;
                }
            }
        }
        return new TcpBrain.MapTopCandidates
        {
            Top1 = p1,
            Top2 = p2,
            Top1Prob = 0.55f,
            Top2Prob = p2 != null ? 0.45f : 0f,
            HasLogits = false,
        };
    }

    private static void OnBotFloorTopCandidatesResolved(
        AiPartyRun party,
        RunState run,
        IReadOnlyList<MapPoint> travelable,
        int gen,
        PendingSeatResolution res)
    {
        if (gen != _pendingBatchGen || _pendingBatchFinalized) return;
        _pendingBatchResolutions.Add(res);
        if (_pendingBatchResolutions.Count < _pendingBatchExpected) return;

        _pendingBatchFinalized = true;
        (int Act, int Floor) floorKey = _pendingBatchFloorKey;
        _resolvedBatchRun = run;
        _resolvedBatchTravelable = travelable is List<MapPoint> tl ? tl : new List<MapPoint>(travelable);
        _suggestionState.MarkResolved(floorKey);
        if (FinalizeFloorRoutePlans(party, run, travelable, floorKey))
        {
            _suggestionState.MarkRendered(floorKey);
            _resolvedBatchRun = null;
            _resolvedBatchTravelable = null;
        }
    }

    private static bool FinalizeFloorRoutePlans(
        AiPartyRun party,
        RunState run,
        IReadOnlyList<MapPoint> travelable,
        (int Act, int Floor) floorKey)
    {
        if (!Entry.Config.BotMapDrawing || Entry.IsSmokeTest) return false;

        NMapScreen? mapScreen = NMapScreen.Instance;
        if (mapScreen == null || !GodotObject.IsInstanceValid(mapScreen) || !mapScreen.IsOpen) return false;
        NMapDrawings? drawings = mapScreen.Drawings;
        if (drawings == null || !GodotObject.IsInstanceValid(drawings) || !drawings._initialized) return false;

        _pendingBatchResolutions.Sort((a, b) => a.Order.CompareTo(b.Order));

        // 1. Solve each bot's full-Act route from current floor all the way to the Boss
        List<PlannedActRoute> planned = new List<PlannedActRoute>(_pendingBatchResolutions.Count);
        for (int i = 0; i < _pendingBatchResolutions.Count; i++)
        {
            PendingSeatResolution r = _pendingBatchResolutions[i];
            if (_floorVotedBots.Contains(r.BotPeerId)) continue;

            PlannedActRoute? route = MapRoutePlanner.PlanFullActRoute(
                run, r.Seat, r.BotPeerId, r.Player, r.Personality, r.DisplayName, r.CharId,
                travelable, r.Top2,
                vetoedCoords: _floorVetoedCoords.Count > 0 ? _floorVetoedCoords : null,
                preferredWaypoint: _floorHumanPreferredWaypoint);
            if (route != null && route.Nodes.Count > 0)
            {
                planned.Add(route);
            }
        }
        if (planned.Count == 0) return true;

        // 2. Evaluate fork context, update floor-to-floor run memory & plan silence-first choreography!
        RouteWarAnalysis? war = MapRoutePlanner.AnalyzeRouteWar(run, planned, _rng);
        ulong nowMs = Time.GetTicksMsec();
        int insanity = Entry.Config.EffectiveBotInsanityLevel;

        MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
        Rect2? safeParchment = parchment.HasParchment ? parchment.ParchmentSafeLocal : (Rect2?)null;

        MapForkContext forkCtx = BuildMapForkContext(run, travelable, planned, war, insanity, out MapPoint? standoutNode, out MapPoint? dangerNode, out string forkSummary);
        _runMemory.UpdateSquadVitals(forkCtx.RichestPlayerGold, forkCtx.SquadMinHpFrac, forkCtx.FloorsUntilBoss);

        PlannedActRoute leadBot = planned[_rng.Next(planned.Count)];
        MapChoreographyPlan plan = _choreographyPlanner.PlanFloor(forkCtx, _rng, _runMemory, _fallbackDeck, leadBot.Personality);
        if (plan.Mode == MapChoreographyMode.RouteWar && war == null)
        {
            plan = new MapChoreographyPlan
            {
                Mode = MapChoreographyMode.SilentLockIn,
                EmitSpeech = false,
                DrawMinimalArrowOnly = true,
                SpireGptTemperature = plan.SpireGptTemperature,
                Weights = plan.Weights,
                MemoryHook = "",
                ReasonTag = "route_war_no_divergence_silent",
            };
        }

        _currentFloorChoreographyMode = plan.Mode;
        _currentFloorIdleDelayOverrideMs = plan.IdleMarginaliaDelayMs;
        string memoryPrompt = _runMemory.BuildPromptMemorySummary();

        Log.Info(
            $"[MapDoodle] CHOREOGRAPHY={plan.Mode} ({plan.ReasonTag}) | act={forkCtx.Act} f={forkCtx.Floor} " +
            $"insanity={insanity} temp={plan.SpireGptTemperature:0.00} highStakes={forkCtx.IsHighStakesFork} " +
            $"wSilent={plan.Weights.SilentLockIn:P0} wWar={plan.Weights.RouteWar:P0} mem=\"{memoryPrompt}\"");

        if (!Entry.IsSmokeTest)
        {
            BanterFlightContext mapCtx = BanterFlightContextBuilder.CaptureLive(
                seat: leadBot.Seat,
                party: party,
                run: run,
                screenOverride: "MAP");
            BanterFlightRecorder.RecordMapChoreography(
                in mapCtx,
                choreographyMode: plan.Mode.ToString(),
                reasonTag: plan.ReasonTag,
                detail: $"highStakes={forkCtx.IsHighStakesFork} wSilent={plan.Weights.SilentLockIn:0.00} wWar={plan.Weights.RouteWar:0.00} {forkSummary}");
            if (plan.Mode == MapChoreographyMode.SilentLockIn || plan.Mode == MapChoreographyMode.IdleMarginalia)
            {
                BanterFlightRecorder.RecordSilence(
                    in mapCtx,
                    trigger: plan.Mode == MapChoreographyMode.SilentLockIn ? "map_silent_lock_in" : "map_idle_marginalia",
                    source: "map_route_planner",
                    reason: plan.ReasonTag);
            }
        }

        MapCoord? excludeMarkCoord = null;

        switch (plan.Mode)
        {
            case MapChoreographyMode.SilentLockIn:
                ExecuteSilentLockInChoreography(party, run, mapScreen, drawings, planned, safeParchment, nowMs);
                // Silence-first: ZERO speech bubbles and ZERO cluttered extra marks/ROI icons!
                return true;

            case MapChoreographyMode.IdleMarginalia:
                // Quiet at map open; if human ponders > 6s, PumpIdleMarginaliaDoodling triggers Gremlin/HypeMan corner art!
                ExecuteSilentLockInChoreography(party, run, mapScreen, drawings, planned, safeParchment, nowMs, drawSubtleArrowChance: 0.35);
                return true;

            case MapChoreographyMode.UnanimousPileIn:
                ExecuteUnanimousPileInChoreography(
                    party, run, mapScreen, drawings, planned, standoutNode ?? planned[0].Nodes[0],
                    forkCtx, plan, forkSummary, memoryPrompt, insanity);
                break;

            case MapChoreographyMode.PreBossTension:
                MapPoint tensionNode = dangerNode ?? run.Map?.BossMapPoint ?? planned[0].Nodes[0];
                excludeMarkCoord = tensionNode.coord;
                ExecutePreBossTensionChoreography(
                    party, run, mapScreen, drawings, planned, tensionNode, safeParchment,
                    forkCtx, plan, forkSummary, memoryPrompt, insanity, nowMs);
                break;

            case MapChoreographyMode.RouteWar:
                excludeMarkCoord = war!.ContestedNodeOnA.coord;
                ExecuteRouteWarChoreography(
                    party, run, mapScreen, drawings, planned, war!,
                    forkCtx, plan, forkSummary, memoryPrompt, insanity, nowMs);
                break;
        }

        // 3. Contextual state marks (shaky '!' beside Burning/dangerous Elite when squad avg HP < 55%,
        //    quick '$' beside upcoming Shop when someone has >= 280g) — strictly clamped inside parchment bounds!
        List<ContextualMarkSpec> marks = MapRoutePlanner.PlanContextualStateMarks(
            run, planned, excludeCoord: excludeMarkCoord);
        for (int i = 0; i < marks.Count; i++)
        {
            ContextualMarkSpec mark = marks[i];
            ulong seed = unchecked(mark.AnnotatorPeerId ^ ((ulong)run.TotalFloor * 0x9E3779B97F4A7C15UL) ^ (ulong)i);
            List<BotStrokeSegment> markStrokes = mark.Kind switch
            {
                ContextualMarkKind.DangerExclamation => MapCoDoodleGenerator.BuildExclamationMarkStrokes(mapScreen, drawings, mark.TargetNode, seed, safeParchment),
                ContextualMarkKind.RichShopDollar => MapCoDoodleGenerator.BuildDollarSignStrokes(mapScreen, drawings, mark.TargetNode, seed, safeParchment),
                _ => new List<BotStrokeSegment>(),
            };
            if (markStrokes.Count == 0) continue;

            // Additive mark (ClearedPrevious = true so it doesn't wipe the bot's route!)
            EnqueueBotJob(new BotDrawingJob
            {
                BotPeerId = mark.AnnotatorPeerId,
                Seat = mark.AnnotatorSeat,
                TargetCoord = mark.TargetNode.coord,
                Strokes = markStrokes,
                EventsPerPacket = MapCoDoodleGenerator.GetStyleForPersonality(mark.AnnotatorPersonality).EventsPerPacket,
                StrokeIndex = 0,
                PointIndex = 0,
                StrokeStarted = false,
                ClearedPrevious = true,
                StartAtMs = nowMs + ContextualMarkDelayMs + (ulong)(i * 400),
                LastEmitMs = 0,
            }, "bot_route", run, mapScreen, drawings);
            Log.Info($"[MapDoodle] Queued contextual state mark {mark.Kind} by Seat {mark.AnnotatorSeat} beside {FormatRoomType(mark.TargetNode.PointType)} ({mark.TargetNode.coord.row},{mark.TargetNode.coord.col})");
        }

        // 4. J7.5 Room-of-Interest QuickDraw icons beside notable upcoming rooms (max 2, strictly inside parchment!)
        MapCoord? roiExclude = excludeMarkCoord ?? (marks.Count > 0 ? marks[0].TargetNode.coord : (MapCoord?)null);
        List<MapIdleDoodler.RoomInterestDoodleSpec> roiSpecs = MapIdleDoodler.PlanRoomOfInterestDoodles(
            run, mapScreen, drawings, planned, roiExclude, _rng);
        if (roiSpecs.Count > 0)
        {
            for (int i = 0; i < roiSpecs.Count; i++)
            {
                MapIdleDoodler.RoomInterestDoodleSpec roi = roiSpecs[i];
                // Skip if a contextual state mark already annotated this exact node
                bool alreadyMarked = false;
                for (int m = 0; m < marks.Count; m++)
                {
                    if (marks[m].TargetNode.coord.Equals(roi.TargetNode.coord))
                    {
                        alreadyMarked = true;
                        break;
                    }
                }
                if (alreadyMarked) continue;

                ulong roiSeed = unchecked(roi.AnnotatorPeerId ^ ((ulong)(run.TotalFloor + 17) * 0x9E3779B97F4A7C15UL) ^ (ulong)(i * 131));
                List<BotStrokeSegment> roiStrokes = MapIdleDoodler.BuildRoomInterestIconStrokes(
                    mapScreen, drawings, roi, parchment, roiSeed,
                    out List<List<(float X, float Y)>> roiLocal,
                    out Rect2 roiBounds);
                if (roiStrokes.Count == 0) continue;

                ulong roiStartMs = nowMs + ContextualMarkDelayMs + 550UL + (ulong)(i * 600);
                RegisterBotDrawnDoodle(
                    roi.AnnotatorSeat, roi.AnnotatorPeerId, roi.QuickDrawClass,
                    roiBounds, roiLocal, roiStartMs);

                EnqueueBotJob(new BotDrawingJob
                {
                    BotPeerId = roi.AnnotatorPeerId,
                    Seat = roi.AnnotatorSeat,
                    TargetCoord = roi.TargetNode.coord,
                    Strokes = roiStrokes,
                    EventsPerPacket = 3,
                    StrokeIndex = 0,
                    PointIndex = 0,
                    StrokeStarted = false,
                    ClearedPrevious = true,
                    StartAtMs = roiStartMs,
                    LastEmitMs = 0,
                }, "bot_route_icon", run, mapScreen, drawings);
                Log.Info($"[MapDoodle] Queued Room-of-Interest QuickDraw '{roi.QuickDrawClass}' ({roi.ReasonTag}) by Seat {roi.AnnotatorSeat} beside {FormatRoomType(roi.TargetNode.PointType)} ({roi.TargetNode.coord.row},{roi.TargetNode.coord.col})");
            }
        }
        return true;
    }

    private static MapForkContext BuildMapForkContext(
        RunState run,
        IReadOnlyList<MapPoint> travelable,
        IReadOnlyList<PlannedActRoute> planned,
        RouteWarAnalysis? war,
        int insanityLevel,
        out MapPoint? standoutNode,
        out MapPoint? dangerNode,
        out string forkSummary)
    {
        float minHpFrac = 1.0f;
        float sumHpFrac = 0.0f;
        int aliveCount = 0;
        int richestGold = 0;

        if (run.Players != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player p = run.Players[i];
                if (p == null) continue;
                if (p.Gold > richestGold) richestGold = p.Gold;
                if (p.Creature != null && p.Creature.IsAlive && p.Creature.MaxHp > 0)
                {
                    float frac = (float)p.Creature.CurrentHp / p.Creature.MaxHp;
                    if (frac < minHpFrac) minHpFrac = frac;
                    sumHpFrac += frac;
                    aliveCount++;
                }
            }
        }
        float avgHpFrac = aliveCount > 0 ? sumHpFrac / aliveCount : 1.0f;

        int curRow = run.CurrentMapPoint != null ? run.CurrentMapPoint.coord.row : -1;
        int totalRows = 15;
        try
        {
            if (run.Map != null) totalRows = Math.Max(1, run.Map.GetRowCount());
        }
        catch { }
        int floorsUntilBoss = Math.Max(1, totalRows - Math.Max(0, curRow + 1));

        bool hasBurning = false;
        bool hasCampfire = false;
        bool hasElite = false;
        bool hasShop = false;
        MapPoint? campfireNode = null;
        MapPoint? shopNode = null;
        MapPoint? burningNode = null;
        MapPoint? earliestElite = null;

        List<string> forkTags = new List<string>(travelable.Count);
        for (int i = 0; i < travelable.Count; i++)
        {
            MapPoint pt = travelable[i];
            if (pt == null) continue;
            bool isBurn = MapRoutePlanner.IsBurningOrQuestElite(pt);
            if (isBurn)
            {
                hasBurning = true;
                burningNode ??= pt;
                forkTags.Add("BurningElite");
            }
            else
            {
                forkTags.Add(FormatRoomType(pt.PointType));
            }

            if (pt.PointType == MapPointType.RestSite) { hasCampfire = true; campfireNode ??= pt; }
            else if (pt.PointType == MapPointType.Shop) { hasShop = true; shopNode ??= pt; }
            else if (pt.PointType == MapPointType.Elite) { hasElite = true; earliestElite ??= pt; }
            else if (pt.PointType == MapPointType.Boss) { floorsUntilBoss = 1; }
        }

        // Also inspect contested node & upcoming 3-floor horizon for Burning Elite / Elite / Campfire / Shop forks
        if (war?.ContestedNodeOnA != null)
        {
            MapPoint cn = war.ContestedNodeOnA;
            if (MapRoutePlanner.IsBurningOrQuestElite(cn)) { hasBurning = true; burningNode ??= cn; }
            if (cn.PointType == MapPointType.Elite) { hasElite = true; earliestElite ??= cn; }
            if (cn.PointType == MapPointType.RestSite) { hasCampfire = true; campfireNode ??= cn; }
            if (cn.PointType == MapPointType.Shop) { hasShop = true; shopNode ??= cn; }
        }
        for (int r = 0; r < planned.Count; r++)
        {
            if (planned[r].BurningEliteNode != null)
            {
                int idx = planned[r].Nodes.IndexOf(planned[r].BurningEliteNode!);
                if (idx >= 0 && idx <= 3)
                {
                    hasBurning = true;
                    burningNode ??= planned[r].BurningEliteNode;
                }
            }
        }

        bool unanimous = planned.Count > 0;
        if (planned.Count >= 2)
        {
            MapCoord firstCoord = planned[0].Nodes[0].coord;
            for (int i = 1; i < planned.Count; i++)
            {
                if (!planned[i].Nodes[0].coord.Equals(firstCoord))
                {
                    unanimous = false;
                    break;
                }
            }
        }

        // Detect live Pareto tail-spike across active AI seats (triggers dramatic RouteWar eligibility!)
        bool hasTailSpike = false;
        for (int i = 0; i < planned.Count; i++)
        {
            if (BotHumanDynamics.Shared.GetSeat(planned[i].Seat).LastImpulse.Tier == ImpulseTier.TailSpike)
            {
                hasTailSpike = true;
                break;
            }
        }

        // Choose clear standout node (Low HP -> Campfire, Rich -> Shop, else unanimous next node)
        standoutNode = null;
        if (campfireNode != null && (minHpFrac < 0.55f || avgHpFrac < 0.62f))
        {
            standoutNode = campfireNode;
        }
        else if (shopNode != null && richestGold >= MapRunMemoryTracker.RichGoldThreshold)
        {
            standoutNode = shopNode;
        }
        else if (unanimous && planned.Count > 0)
        {
            standoutNode = planned[0].Nodes[0];
        }

        dangerNode = burningNode
            ?? (floorsUntilBoss <= 3 ? run.Map?.BossMapPoint : null)
            ?? earliestElite;

        string standoutType = standoutNode != null
            ? (MapRoutePlanner.IsBurningOrQuestElite(standoutNode) ? "BurningElite" : FormatRoomType(standoutNode.PointType))
            : (planned.Count > 0 ? FormatRoomType(planned[0].Nodes[0].PointType) : "Fight");

        forkSummary = forkTags.Count > 0 ? string.Join("/", forkTags) : standoutType;

        return new MapForkContext
        {
            Act = Math.Max(1, run.CurrentActIndex + 1),
            Floor = Math.Max(1, run.TotalFloor + 1),
            FloorsUntilBoss = floorsUntilBoss,
            TravelableCount = travelable.Count,
            HasDivergingBotRoutes = war != null,
            HasUnanimousNextNode = unanimous,
            StandoutNodeType = standoutType,
            HasBurningEliteOnFork = hasBurning,
            HasCampfireOnFork = hasCampfire,
            HasEliteOnFork = hasElite,
            HasShopOnFork = hasShop,
            SquadMinHpFrac = minHpFrac,
            SquadAvgHpFrac = avgHpFrac,
            RichestPlayerGold = richestGold,
            HasParetoTailSpike = hasTailSpike,
            InsanityLevel = insanityLevel,
            Memory = _runMemory.GetSnapshot(),
        };
    }

    private static void ExecuteSilentLockInChoreography(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        IReadOnlyList<PlannedActRoute> planned,
        Rect2? safeParchment,
        ulong nowMs,
        double drawSubtleArrowChance = 0.65)
    {
        // Always record planned next nodes quietly so TryGetBotPlannedNextFloor & run memory stay synced
        for (int i = 0; i < planned.Count; i++)
        {
            PlannedActRoute r = planned[i];
            if (r.Nodes.Count == 0) continue;
            _floorBotRecords[r.BotPeerId] = new BotFloorDrawRecord
            {
                BotPeerId = r.BotPeerId,
                Seat = r.Seat,
                Node0 = r.Nodes[0].coord,
                Route = r,
            };
        }
        RebuildFloorDrawIndexes();

        // Optionally let 1 bot draw a subtle minimal arrow pointing to its preferred node (ZERO speech bubble!)
        if (_rng.NextDouble() < drawSubtleArrowChance && planned.Count > 0)
        {
            PlannedActRoute pointer = planned[_rng.Next(planned.Count)];
            MapPoint target = pointer.Nodes[0];
            ulong seed = unchecked(pointer.BotPeerId ^ ((ulong)run.TotalFloor * 0x9E3779B97F4A7C15UL));
            List<BotStrokeSegment> arrowStrokes = MapCoDoodleGenerator.BuildMinimalNodeArrowStrokes(
                mapScreen, drawings, target, pointer.Personality, seed, safeParchment);
            if (arrowStrokes.Count > 0)
            {
                EnqueueBotJob(new BotDrawingJob
                {
                    BotPeerId = pointer.BotPeerId,
                    Seat = pointer.Seat,
                    TargetCoord = target.coord,
                    Strokes = arrowStrokes,
                    EventsPerPacket = MapCoDoodleGenerator.GetStyleForPersonality(pointer.Personality).EventsPerPacket,
                    StrokeIndex = 0,
                    PointIndex = 0,
                    StrokeStarted = false,
                    ClearedPrevious = false,
                    StartAtMs = nowMs + 180UL,
                    LastEmitMs = 0,
                }, "bot_route", run, mapScreen, drawings);
            }
        }
    }

    private static void ExecuteUnanimousPileInChoreography(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        IReadOnlyList<PlannedActRoute> planned,
        MapPoint standoutNode,
        MapForkContext forkCtx,
        MapChoreographyPlan plan,
        string forkSummary,
        string memoryPrompt,
        int insanity)
    {
        // Bots independently circle the same standout node (clean concentric circles, zero spaghetti lines!)
        for (int i = 0; i < planned.Count; i++)
        {
            PlannedActRoute orig = planned[i];
            PlannedActRoute circleRoute = new PlannedActRoute
            {
                Seat = orig.Seat,
                BotPeerId = orig.BotPeerId,
                Personality = orig.Personality,
                DisplayName = orig.DisplayName,
                CharId = orig.CharId,
                Nodes = new List<MapPoint> { standoutNode },
                TotalScore = orig.TotalScore,
            };
            QueuePlannedRouteDrawing(
                party, run, mapScreen, drawings, circleRoute,
                startDelayMs: (ulong)(i * 320),
                isRedraw: false,
                forceCircleOnly: true,
                extraXNode: null);
        }

        if (!CanEmitMapBanter()) return;

        PlannedActRoute speaker = planned[_rng.Next(planned.Count)];
        Player? p = (speaker.Seat >= 0 && speaker.Seat < run.Players.Count) ? run.Players[speaker.Seat] : null;
        int nodeFloor = MapRoutePlanner.EstimateFloorNumber(run, run.Map, standoutNode);

        MapFallbackSituation sit = standoutNode.PointType switch
        {
            MapPointType.RestSite => MapFallbackSituation.UnanimousCampfire,
            MapPointType.Shop => MapFallbackSituation.UnanimousShop,
            _ => MapFallbackSituation.UnanimousGeneric,
        };

        MapLineTokens tokens = new MapLineTokens
        {
            Floor = nodeFloor,
            Hp = p?.Creature?.CurrentHp ?? 50,
            MaxHp = p?.Creature?.MaxHp ?? 80,
            Gold = Math.Max(p?.Gold ?? 0, forkCtx.RichestPlayerGold),
            HpLost = forkCtx.Memory.LastFightHpLost,
            UnknownStreak = forkCtx.Memory.ConsecutiveUnknownRooms,
            FloorsUntilBoss = forkCtx.FloorsUntilBoss,
            RoomName = FormatShortRoom(standoutNode.PointType),
            BotName = forkCtx.Memory.LastFollowedBotName,
        };

        string fallback = !string.IsNullOrWhiteSpace(plan.MemoryHook) && _rng.NextDouble() < 0.55
            ? plan.MemoryHook
            : _fallbackDeck.DrawMapLine(sit, speaker.Personality, tokens, _rng, insanity);

        string nodeTag = FormatCanvasNodeType(standoutNode.PointType);
        string ev = $"MAP_UNANIMOUS(node=F{nodeFloor}_{nodeTag}, reason={plan.ReasonTag})";
        string detail = $"Whole squad circled F{nodeFloor} {FormatRoomType(standoutNode.PointType)}; drop 1 crisp line agreeing";
        if (!string.IsNullOrEmpty(memoryPrompt)) detail += $" | {memoryPrompt}";

        SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
            party, run, speaker.Seat, ev, humanSeat: 0,
            eventDetail: detail,
            recordEvent: true,
            extraStateSuffix: $"Fork={forkSummary} MinHP={(int)MathF.Round(forkCtx.SquadMinHpFrac * 100f)}%",
            temperatureOverride: plan.SpireGptTemperature,
            timeoutMs: 1250);

        DispatchCanvasVoiceReaction(
            party, run, mapScreen, drawings, speaker.Seat, req, fallback, 4400,
            allowNeuralSilent: false);
    }

    private static void ExecutePreBossTensionChoreography(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        IReadOnlyList<PlannedActRoute> planned,
        MapPoint dangerNode,
        Rect2? safeParchment,
        MapForkContext forkCtx,
        MapChoreographyPlan plan,
        string forkSummary,
        string memoryPrompt,
        int insanity,
        ulong nowMs)
    {
        // Quietly register routes so vote alignment works cleanly
        for (int i = 0; i < planned.Count; i++)
        {
            PlannedActRoute r = planned[i];
            if (r.Nodes.Count == 0) continue;
            _floorBotRecords[r.BotPeerId] = new BotFloorDrawRecord
            {
                BotPeerId = r.BotPeerId,
                Seat = r.Seat,
                Node0 = r.Nodes[0].coord,
                Route = r,
            };
        }
        RebuildFloorDrawIndexes();

        // Pick Stoic/Tryhard or first alive bot to sketch the shaky '!' beside the danger node
        PlannedActRoute speaker = planned[0];
        for (int i = 0; i < planned.Count; i++)
        {
            if (string.Equals(planned[i].Personality, BotPersonality.Stoic, StringComparison.Ordinal)
                || string.Equals(planned[i].Personality, BotPersonality.Tryhard, StringComparison.Ordinal))
            {
                speaker = planned[i];
                break;
            }
        }

        ulong seed = unchecked(speaker.BotPeerId ^ ((ulong)run.TotalFloor * 0xBF58476D1CE4E5B9UL));
        List<BotStrokeSegment> exclStrokes = MapCoDoodleGenerator.BuildExclamationMarkStrokes(
            mapScreen, drawings, dangerNode, seed, safeParchment);
        if (exclStrokes.Count > 0)
        {
            EnqueueBotJob(new BotDrawingJob
            {
                BotPeerId = speaker.BotPeerId,
                Seat = speaker.Seat,
                TargetCoord = dangerNode.coord,
                Strokes = exclStrokes,
                EventsPerPacket = MapCoDoodleGenerator.GetStyleForPersonality(speaker.Personality).EventsPerPacket,
                StrokeIndex = 0,
                PointIndex = 0,
                StrokeStarted = false,
                ClearedPrevious = false,
                StartAtMs = nowMs + 260UL,
                LastEmitMs = 0,
            }, "bot_route", run, mapScreen, drawings);
        }

        if (!CanEmitMapBanter()) return;

        Player? p = (speaker.Seat >= 0 && speaker.Seat < run.Players.Count) ? run.Players[speaker.Seat] : null;
        int dangerFloor = MapRoutePlanner.EstimateFloorNumber(run, run.Map, dangerNode);
        MapLineTokens tokens = new MapLineTokens
        {
            Floor = dangerFloor,
            Hp = p?.Creature?.CurrentHp ?? 50,
            MaxHp = p?.Creature?.MaxHp ?? 80,
            Gold = Math.Max(p?.Gold ?? 0, forkCtx.RichestPlayerGold),
            HpLost = forkCtx.Memory.LastFightHpLost,
            UnknownStreak = forkCtx.Memory.ConsecutiveUnknownRooms,
            FloorsUntilBoss = forkCtx.FloorsUntilBoss,
            RoomName = MapRoutePlanner.IsBurningOrQuestElite(dangerNode) ? "burning elite" : FormatShortRoom(dangerNode.PointType),
            BotName = forkCtx.Memory.LastFollowedBotName,
        };

        string fallback = !string.IsNullOrWhiteSpace(plan.MemoryHook) && _rng.NextDouble() < 0.40
            ? plan.MemoryHook
            : _fallbackDeck.DrawMapLine(MapFallbackSituation.PreBossTension, speaker.Personality, tokens, _rng, insanity);

        string dangerTag = MapRoutePlanner.IsBurningOrQuestElite(dangerNode) ? "BURNING_ELITE" : FormatCanvasNodeType(dangerNode.PointType);
        string ev = $"MAP_PREBOSS(danger=F{dangerFloor}_{dangerTag}, floors_left={forkCtx.FloorsUntilBoss})";
        string detail = $"Drew shaky '!' beside {dangerTag} ({forkCtx.FloorsUntilBoss} floors until boss); 1 taut tactical line";
        if (!string.IsNullOrEmpty(memoryPrompt)) detail += $" | {memoryPrompt}";

        SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
            party, run, speaker.Seat, ev, humanSeat: 0,
            eventDetail: detail,
            recordEvent: true,
            extraStateSuffix: $"Fork={forkSummary} MinHP={(int)MathF.Round(forkCtx.SquadMinHpFrac * 100f)}%",
            temperatureOverride: plan.SpireGptTemperature,
            timeoutMs: 1250);

        DispatchCanvasVoiceReaction(
            party, run, mapScreen, drawings, speaker.Seat, req, fallback, 4600,
            allowNeuralSilent: false);
    }

    private static void ExecuteRouteWarChoreography(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        IReadOnlyList<PlannedActRoute> planned,
        RouteWarAnalysis war,
        MapForkContext forkCtx,
        MapChoreographyPlan plan,
        string forkSummary,
        string memoryPrompt,
        int insanity,
        ulong nowMs)
    {
        // Bot A sketches its full-Act route immediately
        QueuePlannedRouteDrawing(
            party, run, mapScreen, drawings, war.BotA,
            startDelayMs: 0UL,
            isRedraw: false,
            forceCircleOnly: false,
            extraXNode: null);

        // Any non-A, non-B teammates sketch staggered around +800ms (deduplicated to circle-only if same path as A)
        int otherIdx = 0;
        for (int i = 0; i < planned.Count; i++)
        {
            PlannedActRoute r = planned[i];
            if (r.BotPeerId == war.BotA.BotPeerId || r.BotPeerId == war.BotB.BotPeerId) continue;
            bool dup = HasOverlappingRouteAlreadyDrawn(r, excludePeer: r.BotPeerId);
            QueuePlannedRouteDrawing(
                party, run, mapScreen, drawings, r,
                startDelayMs: (ulong)(800 + otherIdx * 450),
                isRedraw: false,
                forceCircleOnly: dup,
                extraXNode: null);
            otherIdx++;
        }

        // Bot B sketches its competing full-Act route ~1.5s later AND scribbles 'X' over Bot A's contested node!
        QueuePlannedRouteDrawing(
            party, run, mapScreen, drawings, war.BotB,
            startDelayMs: BotBRouteWarDelayMs,
            isRedraw: false,
            forceCircleOnly: false,
            extraXNode: war.ContestedNodeOnA);

        int contestedFloor = MapRoutePlanner.EstimateFloorNumber(run, run.Map, war.ContestedNodeOnA);
        Player? pA = (war.BotA.Seat >= 0 && war.BotA.Seat < run.Players.Count) ? run.Players[war.BotA.Seat] : null;
        Player? pB = (war.BotB.Seat >= 0 && war.BotB.Seat < run.Players.Count) ? run.Players[war.BotB.Seat] : null;

        MapLineTokens tokB = new MapLineTokens
        {
            Floor = contestedFloor,
            Hp = pB?.Creature?.CurrentHp ?? 50,
            MaxHp = pB?.Creature?.MaxHp ?? 80,
            Gold = pB?.Gold ?? forkCtx.RichestPlayerGold,
            HpLost = forkCtx.Memory.LastFightHpLost,
            UnknownStreak = forkCtx.Memory.ConsecutiveUnknownRooms,
            FloorsUntilBoss = forkCtx.FloorsUntilBoss,
            RoomName = FormatShortRoom(war.ContestedNodeOnA.PointType),
            BotName = war.BotA.DisplayName,
        };
        MapLineTokens tokA = new MapLineTokens
        {
            Floor = contestedFloor,
            Hp = pA?.Creature?.CurrentHp ?? 50,
            MaxHp = pA?.Creature?.MaxHp ?? 80,
            Gold = pA?.Gold ?? forkCtx.RichestPlayerGold,
            HpLost = forkCtx.Memory.LastFightHpLost,
            UnknownStreak = forkCtx.Memory.ConsecutiveUnknownRooms,
            FloorsUntilBoss = forkCtx.FloorsUntilBoss,
            RoomName = FormatShortRoom(war.ContestedNodeOnA.PointType),
            BotName = war.BotB.DisplayName,
        };

        // Strict per-run no-repeat fallback selection (memory hook OR unused RouteWar line OR expanded deck!)
        string beat1Fallback;
        if (!string.IsNullOrWhiteSpace(plan.MemoryHook) && _rng.NextDouble() < 0.45)
        {
            beat1Fallback = plan.MemoryHook;
        }
        else if (!string.IsNullOrWhiteSpace(war.Beat1Line) && !_fallbackDeck.HasUsed(war.Beat1Line) && _rng.NextDouble() < 0.40)
        {
            _fallbackDeck.MarkUsed(war.Beat1Line);
            beat1Fallback = war.Beat1Line;
        }
        else
        {
            beat1Fallback = _fallbackDeck.DrawMapLine(MapFallbackSituation.RouteWarChallenge, war.BotB.Personality, tokB, _rng, insanity);
        }

        string beat2Fallback;
        if (!string.IsNullOrWhiteSpace(war.Beat2Line) && !_fallbackDeck.HasUsed(war.Beat2Line) && _rng.NextDouble() < 0.40)
        {
            _fallbackDeck.MarkUsed(war.Beat2Line);
            beat2Fallback = war.Beat2Line;
        }
        else
        {
            beat2Fallback = _fallbackDeck.DrawMapLine(MapFallbackSituation.RouteWarDefense, war.BotA.Personality, tokA, _rng, insanity);
        }

        if (CanEmitMapBanter())
        {
            string contestedType = FormatCanvasNodeType(war.ContestedNodeOnA.PointType);
            string debateEv = $"MAP_DEBATE(contested=F{contestedFloor}_{contestedType}, botA=S{war.BotA.Seat}, botB=S{war.BotB.Seat})";
            string b1Detail = $"S{war.BotB.Seat} crossed out S{war.BotA.Seat}'s {FormatRoomType(war.ContestedNodeOnA.PointType)} route on a high-stakes fork";
            if (!string.IsNullOrEmpty(memoryPrompt)) b1Detail += $" | {memoryPrompt}";

            if (Entry.Voice?.IsNeuralLoaded == true)
            {
                string stateSuffix = $"Fork={forkSummary} MinHP={(int)MathF.Round(forkCtx.SquadMinHpFrac * 100f)}%";
                SpireVoiceRequest b1Req = RecordAndBuildCanvasVoiceRequest(
                    party, run, war.BotB.Seat, debateEv, humanSeat: war.BotA.Seat,
                    eventDetail: b1Detail,
                    recordEvent: true,
                    extraStateSuffix: stateSuffix,
                    temperatureOverride: plan.SpireGptTemperature,
                    timeoutMs: 1350);

                RouteWarAnalysis warCap = war;
                string b2FallbackCap = beat2Fallback;
                string memCap = memoryPrompt;
                float tempCap = plan.SpireGptTemperature;

                DispatchCanvasVoiceReaction(
                    party, run, mapScreen, drawings, war.BotB.Seat, b1Req, beat1Fallback, 4800,
                    onSpoken: () =>
                    {
                        string b2Detail = $"S{warCap.BotA.Seat} defending their {FormatRoomType(warCap.ContestedNodeOnA.PointType)} route against S{warCap.BotB.Seat}'s X veto";
                        if (!string.IsNullOrEmpty(memCap)) b2Detail += $" | {memCap}";
                        SpireVoiceRequest b2Req = RecordAndBuildCanvasVoiceRequest(
                            party, run, warCap.BotA.Seat, debateEv, humanSeat: warCap.BotB.Seat,
                            eventDetail: b2Detail,
                            recordEvent: false,
                            extraStateSuffix: stateSuffix,
                            temperatureOverride: tempCap,
                            timeoutMs: 1350);
                        DispatchCanvasVoiceReaction(
                            party, run, mapScreen, drawings, warCap.BotA.Seat, b2Req, b2FallbackCap, 4800,
                            allowNeuralSilent: false);
                    },
                    allowNeuralSilent: false);
            }
            else
            {
                ScheduleBanter(war.BotB.Seat, beat1Fallback, nowMs + DebateBeat1DelayMs, 4800);
                ScheduleBanter(war.BotA.Seat, beat2Fallback, nowMs + DebateBeat1DelayMs + DebateBeat2GapMs, 4800);
            }
        }

        Log.Info($"[MapDoodle] ROUTE WAR: S{war.BotA.Seat}({war.BotA.Personality}) vs S{war.BotB.Seat}({war.BotB.Personality}) | X on {FormatRoomType(war.ContestedNodeOnA.PointType)} ({war.ContestedNodeOnA.coord.row},{war.ContestedNodeOnA.coord.col}) | Beat1=\"{beat1Fallback}\" -> Beat2=\"{beat2Fallback}\"");
    }

    private static bool HasOverlappingRouteAlreadyDrawn(PlannedActRoute candidate, ulong excludePeer)
    {
        if (candidate.Nodes.Count < 2) return false;
        int overlap = 0;
        int totalEdges = candidate.Nodes.Count - 1;
        for (int i = 0; i < totalEdges; i++)
        {
            if (_floorDrawnEdges.Contains((candidate.Nodes[i].coord, candidate.Nodes[i + 1].coord)))
            {
                overlap++;
            }
        }
        return overlap >= Math.Max(1, (int)(totalEdges * 0.75f));
    }

    private static void QueuePlannedRouteDrawing(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        PlannedActRoute route,
        ulong startDelayMs,
        bool isRedraw,
        bool forceCircleOnly,
        MapPoint? extraXNode)
    {
        if (route.Nodes.Count == 0) return;

        if (isRedraw)
        {
            AbortBotJob(party, route.BotPeerId);
            if (_floorBotRecords.Remove(route.BotPeerId))
            {
                RebuildFloorDrawIndexes();
            }
        }
        else
        {
            AbortBotJob(party, route.BotPeerId);
        }

        MapPoint node0 = route.Nodes[0];
        int overlapIdx = _floorCircleCountPerNode.TryGetValue(node0.coord, out int c) ? c : 0;

        List<BotStrokeSegment> strokes = MapCoDoodleGenerator.BuildFullActRouteStrokes(
            mapScreen, drawings, route.Nodes,
            route.Seat, route.BotPeerId, run.CurrentActIndex, run.TotalFloor,
            route.Personality, overlapIdx, forceCircleOnly, _rng,
            out List<(MapCoord From, MapCoord To)> claimedEdges);

        if (strokes.Count == 0) return;

        if (extraXNode != null)
        {
            ulong xSeed = unchecked(route.BotPeerId ^ ((ulong)(uint)((extraXNode.coord.row << 16) ^ extraXNode.coord.col) * 0xBF58476D1CE4E5B9UL));
            List<BotStrokeSegment> xStrokes = MapCoDoodleGenerator.BuildNodeXStrokes(
                mapScreen, drawings, extraXNode, route.Personality, xSeed);
            if (xStrokes.Count > 0)
            {
                // Brief natural beat after finishing route before crossing out the rival node
                BotStrokeSegment last = strokes[strokes.Count - 1];
                strokes[strokes.Count - 1] = new BotStrokeSegment
                {
                    NetPoints = last.NetPoints,
                    IsAtomic = last.IsAtomic,
                    PostPauseMs = 180UL,
                };
                for (int i = 0; i < xStrokes.Count; i++)
                {
                    strokes.Add(xStrokes[i]);
                }
            }
        }

        _floorBotRecords[route.BotPeerId] = new BotFloorDrawRecord
        {
            BotPeerId = route.BotPeerId,
            Seat = route.Seat,
            Node0 = node0.coord,
            Route = route,
            DrawnEdges = claimedEdges,
        };
        RebuildFloorDrawIndexes();

        ulong nowMs = Time.GetTicksMsec();
        EnqueueBotJob(new BotDrawingJob
        {
            BotPeerId = route.BotPeerId,
            Seat = route.Seat,
            TargetCoord = node0.coord,
            Strokes = strokes,
            EventsPerPacket = MapCoDoodleGenerator.GetStyleForPersonality(route.Personality).EventsPerPacket,
            StrokeIndex = 0,
            PointIndex = 0,
            StrokeStarted = false,
            ClearedPrevious = false,
            StartAtMs = nowMs + startDelayMs,
            LastEmitMs = 0,
        }, "bot_route", run, mapScreen, drawings);

        string tag = isRedraw ? " (redraw)" : "";
        string xTag = extraXNode != null ? $" + X({extraXNode.coord.row},{extraXNode.coord.col})" : "";
        string dupTag = forceCircleOnly ? ", circle-only" : "";
        Log.Info($"[MapDoodle] Queued full-Act route{tag}: Seat {route.Seat} ({route.CharId}/{route.Personality}) -> {FormatRouteSummary(route.Nodes)} [{claimedEdges.Count} edge(s){xTag}{dupTag}]");
    }

    private static void EnqueueBotJob(
        BotDrawingJob job,
        string source,
        RunState? run,
        NMapScreen? mapScreen,
        NMapDrawings? drawings)
    {
        int totalPts = 0;
        int oobClampedPts = 0;
        try
        {
            bool hasBounds = false;
            float minX = -2.95f, maxX = 2.95f, minY = -1.95f, maxY = 1.95f;
            if (run != null && mapScreen != null && drawings != null
                && GodotObject.IsInstanceValid(mapScreen) && GodotObject.IsInstanceValid(drawings))
            {
                MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
                if (parchment.HasParchment)
                {
                    bool usesFullScroll = string.Equals(source, "bot_route", StringComparison.Ordinal)
                        || string.Equals(source, "bot_route_icon", StringComparison.Ordinal);
                    Rect2 safeLocal = usesFullScroll
                        ? parchment.ParchmentSafeLocal
                        : parchment.EffectiveSafeLocal;
                    if (safeLocal.Size.X > 10f && safeLocal.Size.Y > 10f)
                    {
                        Vector2 netA = drawings.ToNetPosition(safeLocal.Position);
                        Vector2 netB = drawings.ToNetPosition(safeLocal.End);
                        if (float.IsFinite(netA.X) && float.IsFinite(netA.Y)
                            && float.IsFinite(netB.X) && float.IsFinite(netB.Y))
                        {
                            minX = Math.Clamp(MathF.Min(netA.X, netB.X), -2.95f, 2.95f);
                            maxX = Math.Clamp(MathF.Max(netA.X, netB.X), -2.95f, 2.95f);
                            minY = Math.Clamp(MathF.Min(netA.Y, netB.Y), -1.95f, 1.95f);
                            maxY = Math.Clamp(MathF.Max(netA.Y, netB.Y), -1.95f, 1.95f);
                            hasBounds = maxX > minX + 1e-4f && maxY > minY + 1e-4f;
                        }
                    }
                }
            }

            const float eps = 1e-3f;
            for (int s = 0; s < job.Strokes.Count; s++)
            {
                List<Vector2>? pts = job.Strokes[s].NetPoints;
                if (pts == null) continue;
                for (int k = 0; k < pts.Count; k++)
                {
                    totalPts++;
                    Vector2 pt = pts[k];
                    bool invalid = !float.IsFinite(pt.X) || !float.IsFinite(pt.Y);
                    if (invalid)
                    {
                        pts[k] = new Vector2((minX + maxX) * 0.5f, (minY + maxY) * 0.5f);
                        oobClampedPts++;
                    }
                    else if (hasBounds
                        && (pt.X < minX - eps || pt.X > maxX + eps || pt.Y < minY - eps || pt.Y > maxY + eps))
                    {
                        pts[k] = new Vector2(Math.Clamp(pt.X, minX, maxX), Math.Clamp(pt.Y, minY, maxY));
                        oobClampedPts++;
                    }
                }
            }
        }
        catch { }

        if (totalPts > 0)
        {
            BotSreTelemetry.RecordMapStrokeBounds(source, totalPts, oobClampedPts);
        }
        _activeBotJobs.Add(job);
    }

    private static void PumpActiveBotJobs(AiPartyRun party, ulong nowMs)
    {
        for (int i = _activeBotJobs.Count - 1; i >= 0; i--)
        {
            BotDrawingJob job = _activeBotJobs[i];
            if (nowMs < job.StartAtMs) continue;
            if (job.LastEmitMs != 0 && nowMs - job.LastEmitMs < BotStrokeEmitIntervalMs) continue;

            try
            {
                if (!job.ClearedPrevious)
                {
                    job.ClearedPrevious = true;
                    ClearBotDrawnDoodlesForPeer(job.BotPeerId, nowMs);
                    HybridHostBridge.InjectBotMessage(party.Net, default(ClearMapDrawingsMessage), job.BotPeerId);
                    job.LastEmitMs = nowMs;
                    continue;
                }

                if (job.StrokeIndex >= job.Strokes.Count)
                {
                    _activeBotJobs.RemoveAt(i);
                    continue;
                }

                BotStrokeSegment seg = job.Strokes[job.StrokeIndex];
                List<Vector2> pts = seg.NetPoints;
                MapDrawingMessage msg = new MapDrawingMessage();
                int budget = seg.IsAtomic ? pts.Count : Math.Max(2, job.EventsPerPacket);
                int emitted = 0;

                while (job.PointIndex < pts.Count && emitted < budget)
                {
                    MapDrawingEventType evType = job.PointIndex == 0
                        ? MapDrawingEventType.BeginLine
                        : MapDrawingEventType.ContinueLine;

                    bool added = msg.TryAddEvent(new NetMapDrawingEvent
                    {
                        type = evType,
                        position = pts[job.PointIndex],
                        overrideDrawingMode = DrawingMode.Drawing,
                    });
                    if (!added) break;
                    if (evType == MapDrawingEventType.BeginLine)
                    {
                        job.StrokeStarted = true;
                    }
                    job.PointIndex++;
                    emitted++;
                }

                bool finishedStroke = false;
                if (job.PointIndex >= pts.Count)
                {
                    if (msg.TryAddEvent(new NetMapDrawingEvent
                    {
                        type = MapDrawingEventType.EndLine,
                    }))
                    {
                        job.StrokeStarted = false;
                        job.StrokeIndex++;
                        job.PointIndex = 0;
                        finishedStroke = true;
                    }
                }

                if (msg.Events.Count > 0)
                {
                    HybridHostBridge.InjectBotMessage(party.Net, msg, job.BotPeerId);
                    job.LastEmitMs = nowMs;
                }

                if (finishedStroke && seg.PostPauseMs > 0 && job.StrokeIndex < job.Strokes.Count)
                {
                    job.StartAtMs = nowMs + seg.PostPauseMs;
                }

                if (job.StrokeIndex >= job.Strokes.Count)
                {
                    Action? done = job.OnCompleted;
                    _activeBotJobs.RemoveAt(i);
                    done?.Invoke();
                }
            }
            catch (Exception e)
            {
                Log.Warn($"[MapDoodle] Bot route emit error (peer={job.BotPeerId}): {e.Message}");
                _activeBotJobs.RemoveAt(i);
            }
        }
    }

    // =========================================================================
    //  PART C: J7.5 Idle Bot-to-Bot Marginalia Doodling & Escalation (Beats 1–4)
    // =========================================================================

    private static bool IsHumanActiveOrVotedOnMap(AiPartyRun party, RunManager rm, RunState run, NMapScreen mapScreen)
    {
        try
        {
            if (mapScreen.IsTraveling || mapScreen._isDragging) return true;
            if (Input.IsMouseButtonPressed(MouseButton.Left) || Input.IsMouseButtonPressed(MouseButton.Right))
            {
                return true;
            }
            Control? container = mapScreen._mapContainer;
            if (container != null && GodotObject.IsInstanceValid(container))
            {
                float curY = container.Position.Y;
                if (!float.IsNaN(_lastMapScrollY) && MathF.Abs(curY - _lastMapScrollY) > 2.0f)
                {
                    _lastMapScrollY = curY;
                    return true;
                }
                _lastMapScrollY = curY;
            }
        }
        catch { }

        foreach (PlayerStrokeBuffer buf in _humanBuffers.Values)
        {
            if (buf.IsActivelyDrawing) return true;
        }

        MapSelectionSynchronizer? mapSync = rm.MapSelectionSynchronizer;
        if (mapSync != null && party.HumanSeats.Count > 0)
        {
            for (int i = 0; i < party.HumanSeats.Count; i++)
            {
                int hs = party.HumanSeats[i];
                if (hs >= 0 && hs < run.Players.Count && mapSync.GetVote(run.Players[hs]).HasValue)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool HasActiveIdleDoodleJobs()
    {
        for (int i = 0; i < _activeBotJobs.Count; i++)
        {
            if (_activeBotJobs[i].IsIdleDoodle) return true;
        }
        return false;
    }

    private static void AbortIdleDoodle(AiPartyRun party)
    {
        _idleGeneration++;
        if (_activeIdleSession != null)
        {
            _activeIdleSession.Aborted = true;
            _activeIdleSession = null;
        }

        for (int i = _activeBotJobs.Count - 1; i >= 0; i--)
        {
            BotDrawingJob job = _activeBotJobs[i];
            if (!job.IsIdleDoodle) continue;
            if (job.StrokeStarted)
            {
                try
                {
                    MapDrawingMessage endMsg = new MapDrawingMessage();
                    endMsg.TryAddEvent(new NetMapDrawingEvent { type = MapDrawingEventType.EndLine });
                    HybridHostBridge.InjectBotMessage(party.Net, endMsg, job.BotPeerId);
                }
                catch { }
            }
            _activeBotJobs.RemoveAt(i);
        }
    }

    private static void PumpIdleMarginaliaDoodling(
        AiPartyRun party,
        RunManager rm,
        RunState run,
        NMapScreen mapScreen,
        ulong nowMs)
    {
        NMapDrawings? drawings = mapScreen.Drawings;
        if (drawings == null || !GodotObject.IsInstanceValid(drawings) || !drawings._initialized) return;

        int insanity = Entry.Config.EffectiveBotInsanityLevel;
        int beatCap = MapIdleDoodler.GetIdleBeatCap(insanity);
        if (beatCap <= 0 || !MapIdleDoodler.IsIdleDoodlingAllowed(insanity))
        {
            if (_activeIdleSession != null || HasActiveIdleDoodleJobs())
            {
                AbortIdleDoodle(party);
            }
            return;
        }

        ulong triggerDelayMs = MapIdleDoodler.GetIdleTriggerDelayMs(insanity);
        if (_currentFloorChoreographyMode == MapChoreographyMode.IdleMarginalia && _currentFloorIdleDelayOverrideMs > 0UL)
        {
            triggerDelayMs = Math.Min(triggerDelayMs, _currentFloorIdleDelayOverrideMs);
        }
        ulong escalationDelayMs = MapIdleDoodler.GetIdleEscalationDelayMs(insanity);
        ulong beat3GapMs = MapIdleDoodler.GetIdleBeat3GapMs(insanity);
        ulong loopIntervalMs = MapIdleDoodler.GetIdleLoopIntervalMs(insanity);
        int humanSeat = party.HumanSeats.Count > 0 ? party.HumanSeats[0] : 0;

        // Active session progression: Beat 2 (Bot B watches) -> Beat 3 (idle escalation!) -> Beat 4 (closing beat)
        if (_activeIdleSession != null)
        {
            MapIdleDoodler.IdleDoodleSession sess = _activeIdleSession;
            if (sess.Aborted || sess.Generation != _suggestionGeneration)
            {
                _activeIdleSession = null;
                return;
            }

            // Beat 2: Bot B watches Bot A finish, runs SketchClassifier, reacts via SpireGPT & draws crown / campfire / 'X'
            if (sess.BeatStage == 1 && sess.BotAFinished && !sess.BotBReacted && nowMs >= sess.BotAFinishedAtMs + MapIdleDoodler.BotBReactionDelayMs)
            {
                sess.BotBReacted = true;
                sess.BeatStage = 2;
                _floorIdleBeatCount++;
                _lastIdleSpeakerSeat = sess.BotBSeat;

                MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
                var (line, followupStrokes, followupLocal, followupTag, followupBounds, pred) = MapIdleDoodler.BuildBotBWatchReaction(
                    run, drawings, sess, parchment, _rng);

                sess.BotBFollowupTag = followupTag;
                if (followupBounds.Size.X > 4f && followupBounds.Size.Y > 4f)
                {
                    sess.OccupiedRects.Add(followupBounds);
                }

                string seenLabel = (pred.IsValid && !MapIdleDoodler.IsUnknownSketchLabel(pred.Top1Label)) ? pred.Top1Label : sess.IntendedClass;
                Log.Info($"[MapDoodle] Idle Beat 2/{beatCap}: Bot B (S{sess.BotBSeat}) watched Bot A (S{sess.BotASeat}, intended='{sess.IntendedClass}'): SketchCNN recognized '{pred.Top1Label}' ({pred.Top1Prob:P0}, {pred.InferMs:F2}ms), followup={followupTag} -> \"{line}\"");

                if (CanEmitMapBanter() && !string.IsNullOrWhiteSpace(line))
                {
                    int idleGenCap = _idleGeneration;
                    string idleEv = $"BOT_IDLE_DOODLE(artist=S{sess.BotASeat}, art={MapCanvasEvent.NormalizeToken(seenLabel, "doodle")}, followup={followupTag})";
                    SpireVoiceRequest b2Req = RecordAndBuildCanvasVoiceRequest(
                        party, run, sess.BotBSeat, idleEv, humanSeat,
                        eventDetail: $"S{sess.BotASeat} drew a {seenLabel} in the map margin while waiting; you react ({followupTag})",
                        recordEvent: false);
                    DispatchCanvasVoiceReaction(
                        party, run, mapScreen, drawings, sess.BotBSeat, b2Req, line, 4600,
                        anchorBounds: sess.DoodleBoundsLocal, requiredIdleGen: idleGenCap);
                }

                bool stopAfterBeat2 = _floorIdleBeatCount >= beatCap;
                if (followupStrokes.Count > 0 && Entry.Config.BotMapDrawing && Entry.Config.IdleMapDoodling && sess.BotBPeerId != 0)
                {
                    if (!string.Equals(followupTag, "critic_x", StringComparison.Ordinal)
                        && !string.Equals(followupTag, "none", StringComparison.Ordinal))
                    {
                        RegisterBotDrawnDoodle(sess.BotBSeat, sess.BotBPeerId, followupTag, followupBounds, followupLocal, nowMs);
                    }
                    EnqueueBotJob(new BotDrawingJob
                    {
                        BotPeerId = sess.BotBPeerId,
                        Seat = sess.BotBSeat,
                        TargetCoord = default,
                        Strokes = followupStrokes,
                        EventsPerPacket = 3,
                        StrokeIndex = 0,
                        PointIndex = 0,
                        StrokeStarted = false,
                        ClearedPrevious = true,
                        IsIdleDoodle = true,
                        StartAtMs = nowMs + 280UL,
                        LastEmitMs = 0,
                        OnCompleted = () =>
                        {
                            ulong doneMs = Time.GetTicksMsec();
                            _lastIdleBeatCompletedMs = doneMs;
                            if (_activeIdleSession != null && ReferenceEquals(_activeIdleSession, sess) && !sess.Aborted)
                            {
                                sess.BotBFinishedAtMs = doneMs;
                                if (stopAfterBeat2)
                                {
                                    _activeIdleSession = null;
                                }
                            }
                        },
                    }, "bot_codoodle", run, mapScreen, drawings);
                }
                else
                {
                    sess.BotBFinishedAtMs = nowMs;
                    _lastIdleBeatCompletedMs = nowMs;
                    if (stopAfterBeat2)
                    {
                        _activeIdleSession = null;
                    }
                }
                return;
            }

            // Beat 3 (when beatCap >= 3):
            //   - If Bot B 'X'd Bot A's art -> Bot A petty-draws a second copy nearby ("don't touch my art")!
            //   - If Bot B crowned it (or campfire/none) -> Bot C draws a rival doodle on the opposite parchment margin ("watch a real artist")!
            if (sess.BeatStage == 2
                && _floorIdleBeatCount < beatCap
                && sess.BotBFinishedAtMs > 0
                && _activeBotJobs.Count == 0
                && !_hasPendingHumanClassification
                && _lastHumanMapActivityMs > 0
                && nowMs >= _lastHumanMapActivityMs + escalationDelayMs
                && nowMs >= sess.BotBFinishedAtMs + beat3GapMs)
            {
                if (!Entry.Config.BotMapDrawing || !Entry.Config.IdleMapDoodling || IsHumanActiveOrVotedOnMap(party, rm, run, mapScreen))
                {
                    _activeIdleSession = null;
                    return;
                }

                MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
                List<Rect2> occupied = CollectOccupiedIdleRects(sess);

                bool isPettyRedraw = string.Equals(sess.BotBFollowupTag, "critic_x", StringComparison.Ordinal);
                int actorSeat;
                string drawClass;
                int preferredSide;
                string escalationLine;

                if (isPettyRedraw)
                {
                    actorSeat = sess.BotASeat;
                    drawClass = sess.IntendedClass;
                    preferredSide = sess.BotASide;
                    escalationLine = MapIdleDoodler.BuildBeat3PettyRedrawLine(drawClass, _rng);
                }
                else
                {
                    actorSeat = PickIdleRivalBotC(party, run, sess.BotASeat, sess.BotBSeat);
                    drawClass = PickDifferentIdleClass(sess.IntendedClass);
                    preferredSide = sess.BotASide != 0 ? -sess.BotASide : 0;
                    escalationLine = MapIdleDoodler.BuildBeat3RivalLine(
                        wasCrowned: string.Equals(sess.BotBFollowupTag, "crown", StringComparison.Ordinal),
                        _rng);
                }

                AiVirtualClient? actorClient = actorSeat >= 0 ? party.Client(actorSeat) : null;
                if (actorClient == null
                    || !actorClient.Player.Creature.IsAlive
                    || !MapIdleDoodler.TryPickVisibleMarginaliaZone(parchment, occupied, preferredSide, _rng, out Vector2 b3Center, out float b3Size, out _))
                {
                    // No clean on-parchment margin slot left -> close initial arc cleanly instead of ever drawing off-paper!
                    sess.BeatStage = 4;
                    _lastIdleBeatCompletedMs = nowMs;
                    _activeIdleSession = null;
                    return;
                }

                string actorPers = party.GetSeatPersonality(actorSeat);
                ulong b3Seed = unchecked(actorClient.NetId ^ (nowMs * 0xBF58476D1CE4E5B9UL) ^ 0x33UL);
                List<BotStrokeSegment> b3Strokes = MapIdleDoodler.RenderQuickDrawStrokes(
                    drawings, drawClass, b3Center, b3Size, actorPers, b3Seed,
                    out List<List<(float X, float Y)>> b3Local,
                    out Rect2 b3Bounds,
                    parchment.EffectiveSafeLocal);

                if (b3Strokes.Count == 0)
                {
                    sess.BeatStage = 4;
                    _lastIdleBeatCompletedMs = nowMs;
                    _activeIdleSession = null;
                    return;
                }

                sess.BeatStage = 3;
                sess.EscalationKind = isPettyRedraw ? "petty_redraw" : "rival_doodle";
                sess.Beat3Seat = actorSeat;
                sess.Beat3Class = drawClass;
                sess.Beat3RenderedStrokes = b3Local;
                sess.OccupiedRects.Add(b3Bounds);
                _floorIdleBeatCount++;
                _lastIdleSpeakerSeat = actorSeat;
                RegisterBotDrawnDoodle(actorSeat, actorClient.NetId, drawClass, b3Bounds, b3Local, nowMs);

                if (CanEmitMapBanter() && !string.IsNullOrWhiteSpace(escalationLine))
                {
                    int idleGenCap = _idleGeneration;
                    string idleEv = $"BOT_IDLE_ESCALATION(actor=S{actorSeat}, kind={sess.EscalationKind}, art={MapCanvasEvent.NormalizeToken(drawClass, "doodle")})";
                    SpireVoiceRequest b3Req = RecordAndBuildCanvasVoiceRequest(
                        party, run, actorSeat, idleEv, humanSeat,
                        eventDetail: isPettyRedraw
                            ? $"S{sess.BotBSeat} crossed out your {drawClass}, so you petty-draw a second one"
                            : $"Drawing a rival {drawClass} on the opposite map margin",
                        recordEvent: false);
                    DispatchCanvasVoiceReaction(
                        party, run, mapScreen, drawings, actorSeat, b3Req, escalationLine, 4400,
                        anchorBounds: b3Bounds, requiredIdleGen: idleGenCap);
                }

                EnqueueBotJob(new BotDrawingJob
                {
                    BotPeerId = actorClient.NetId,
                    Seat = actorSeat,
                    TargetCoord = default,
                    Strokes = b3Strokes,
                    EventsPerPacket = 2,
                    StrokeIndex = 0,
                    PointIndex = 0,
                    StrokeStarted = false,
                    ClearedPrevious = true,
                    IsIdleDoodle = true,
                    StartAtMs = nowMs + 220UL,
                    LastEmitMs = 0,
                    OnCompleted = () =>
                    {
                        ulong doneMs = Time.GetTicksMsec();
                        _lastIdleBeatCompletedMs = doneMs;
                        if (_activeIdleSession != null && ReferenceEquals(_activeIdleSession, sess) && !sess.Aborted)
                        {
                            sess.Beat3Finished = true;
                            sess.Beat3FinishedAtMs = doneMs;
                        }
                    },
                }, "bot_doodle", run, mapScreen, drawings);

                Log.Info($"[MapDoodle] Idle Beat 3/{beatCap} ({sess.EscalationKind}): Seat {actorSeat} ({actorPers}) drawing '{drawClass}' at ({b3Center.X:0},{b3Center.Y:0}) sz={b3Size:0}px -> \"{escalationLine}\"");
                return;
            }

            // Beat 4 (Closing 1-liner of initial arc; at Insanity 4–5 hands off to continuous idle loop!)
            if (sess.BeatStage == 3 && sess.Beat3Finished && nowMs >= sess.Beat3FinishedAtMs + MapIdleDoodler.IdleBeat4ClosingDelayMs)
            {
                sess.BeatStage = 4;
                _activeIdleSession = null;
                _floorIdleBeatCount++;
                _lastIdleBeatCompletedMs = nowMs;

                if (CanEmitMapBanter())
                {
                    int closerSeat = string.Equals(sess.EscalationKind, "petty_redraw", StringComparison.Ordinal)
                        ? sess.BotBSeat
                        : (sess.BotASeat != sess.Beat3Seat ? sess.BotASeat : sess.BotBSeat);
                    string closingLine = MapIdleDoodler.BuildBeat4ClosingLine(run, sess, _rng);
                    if (closerSeat >= 0 && !string.IsNullOrWhiteSpace(closingLine))
                    {
                        _lastIdleSpeakerSeat = closerSeat;
                        int idleGenCap = _idleGeneration;
                        string idleEv = $"BOT_IDLE_VERDICT(kind={sess.EscalationKind}, art={MapCanvasEvent.NormalizeToken(sess.Beat3Class, "doodle")})";
                        SpireVoiceRequest b4Req = RecordAndBuildCanvasVoiceRequest(
                            party, run, closerSeat, idleEv, humanSeat,
                            eventDetail: $"React to S{sess.Beat3Seat}'s {sess.Beat3Class} on the map while waiting for a floor vote",
                            recordEvent: false);
                        DispatchCanvasVoiceReaction(
                            party, run, mapScreen, drawings, closerSeat, b4Req, closingLine, 4400,
                            anchorBounds: sess.DoodleBoundsLocal, requiredIdleGen: idleGenCap);
                        Log.Info($"[MapDoodle] Idle Beat 4/{beatCap}: Seat {closerSeat} -> \"{closingLine}\"");
                    }
                }
            }
            return;
        }

        // Common idle preconditions
        if (_floorIdleBeatCount >= beatCap) return;
        if (_activeBotJobs.Count > 0 || _hasPendingHumanClassification) return;
        if (_lastHumanMapActivityMs == 0 || nowMs < _lastHumanMapActivityMs) return;
        if (nowMs - _lastHumanMapActivityMs < triggerDelayMs) return;

        bool inCombat = CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
        if (inCombat && !mapScreen.IsTravelEnabled) return;
        if (IsHumanActiveOrVotedOnMap(party, rm, run, mapScreen)) return;

        // Continuous Idle Loop (Beats 5..beatCap for Insanity Level 4 Rowdy & Level 5 Full Insanity!)
        if (_floorIdleExchangeDone)
        {
            if (beatCap <= 4) return;
            if (_lastIdleBeatCompletedMs > 0UL && nowMs >= _lastIdleBeatCompletedMs && (nowMs - _lastIdleBeatCompletedMs) < loopIntervalMs)
            {
                return;
            }
            TriggerContinuousIdleLoopBeat(party, run, mapScreen, drawings, humanSeat, beatCap, nowMs);
            return;
        }

        // Beat 1: Trigger initial idle doodle when human waits >= triggerDelayMs without picking a floor or drawing
        // Pick Bot A (prefer Gremlin / HypeMan, fallback to any alive non-Stoic bot)
        int botASeat = PickIdleDoodlerBotA(party, run);
        if (botASeat < 0) return;
        AiVirtualClient? clientA = party.Client(botASeat);
        if (clientA == null) return;

        // Pick Bot B (different alive bot to watch & roast; falls back to Bot A self-commenting in 1-bot runs)
        int botBSeat = PickIdleWatcherBotB(party, run, botASeat);
        AiVirtualClient? clientB = botBSeat >= 0 ? party.Client(botBSeat) : null;

        MapIdleDoodler.ParchmentBoundsInfo parchmentBounds = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
        List<Rect2> occupiedRects = CollectOccupiedIdleRects(null);

        if (!MapIdleDoodler.TryPickVisibleMarginaliaZone(
            parchmentBounds, occupiedRects, preferredSide: 0, _rng,
            out Vector2 centerLocal, out float doodleSize, out int chosenSide))
        {
            return;
        }

        string chosenClass = QuickDrawLibrary.IdleMarginaliaPool[_rng.Next(QuickDrawLibrary.IdleMarginaliaPool.Length)];
        string persA = party.GetSeatPersonality(botASeat);
        string persB = botBSeat >= 0 ? party.GetSeatPersonality(botBSeat) : persA;
        ulong seed = unchecked(clientA.NetId ^ (nowMs * 0x9E3779B97F4A7C15UL) ^ (ulong)run.TotalFloor);

        List<BotStrokeSegment> strokes = MapIdleDoodler.RenderQuickDrawStrokes(
            drawings, chosenClass, centerLocal, doodleSize, persA, seed,
            out List<List<(float X, float Y)>> renderedLocal,
            out Rect2 renderedBounds,
            parchmentBounds.EffectiveSafeLocal);

        if (strokes.Count == 0) return;

        _floorIdleExchangeDone = true;
        _floorIdleBeatCount++;
        _lastIdleSpeakerSeat = botASeat;
        int genCap = _suggestionGeneration;
        var session = new MapIdleDoodler.IdleDoodleSession
        {
            Generation = genCap,
            BotASeat = botASeat,
            BotAPeerId = clientA.NetId,
            BotAPersonality = persA,
            BotBSeat = botBSeat >= 0 ? botBSeat : botASeat,
            BotBPeerId = clientB != null ? clientB.NetId : 0UL,
            BotBPersonality = persB,
            IntendedClass = chosenClass,
            BotASide = chosenSide,
            DoodleBoundsLocal = renderedBounds,
            RenderedStrokesLocal = renderedLocal,
        };
        session.OccupiedRects.Add(renderedBounds);
        _activeIdleSession = session;
        RegisterBotDrawnDoodle(botASeat, clientA.NetId, chosenClass, renderedBounds, renderedLocal, nowMs);

        // Slowly sketch stroke-by-stroke (2 points/packet) as an additive job (ClearedPrevious = true)
        EnqueueBotJob(new BotDrawingJob
        {
            BotPeerId = clientA.NetId,
            Seat = botASeat,
            TargetCoord = default,
            Strokes = strokes,
            EventsPerPacket = 2,
            StrokeIndex = 0,
            PointIndex = 0,
            StrokeStarted = false,
            ClearedPrevious = true,
            IsIdleDoodle = true,
            StartAtMs = nowMs + 120UL,
            LastEmitMs = 0,
            OnCompleted = () =>
            {
                ulong doneMs = Time.GetTicksMsec();
                _lastIdleBeatCompletedMs = doneMs;
                if (_activeIdleSession != null && ReferenceEquals(_activeIdleSession, session) && !session.Aborted)
                {
                    session.BotAFinished = true;
                    session.BotAFinishedAtMs = doneMs;
                }
            },
        }, "bot_doodle", run, mapScreen, drawings);

        Rect2 pSafe = parchmentBounds.EffectiveSafeLocal;
        Log.Info($"[MapDoodle] Idle Beat 1/{beatCap} (insanity={insanity}): QuickDraw '{chosenClass}' by Seat {botASeat} ({persA}) at ({centerLocal.X:0},{centerLocal.Y:0}) sz={doodleSize:0}px parchment=[{pSafe.Position.X:0}..{pSafe.End.X:0}, {pSafe.Position.Y:0}..{pSafe.End.Y:0}] bg={parchmentBounds.UsedBgControl} (watcher=S{session.BotBSeat})");
    }

    private static void TriggerContinuousIdleLoopBeat(
        AiPartyRun party,
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        int humanSeat,
        int beatCap,
        ulong nowMs)
    {
        // Cycle cleanly across all alive AI seats (never repeating the last speaker when another seat is alive!)
        List<int> others = CollectDistinctOtherAliveAiSeats(party, run, _lastIdleSpeakerSeat);
        int actorSeat = others.Count > 0 ? others[0] : PickAliveAiSeat(party);
        if (actorSeat < 0 || actorSeat >= run.Players.Count || !run.Players[actorSeat].Creature.IsAlive) return;
        AiVirtualClient? client = party.Client(actorSeat);
        if (client == null) return;

        string actorPers = party.GetSeatPersonality(actorSeat);
        MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
        int idleGenCap = _idleGeneration;

        _floorIdleBeatCount++;
        _lastIdleSpeakerSeat = actorSeat;
        _lastIdleBeatCompletedMs = nowMs;

        // Option A (~45% when another bot has a doodle on this floor): crown / campfire / cross-out another bot's art!
        MapIdleDoodler.BotDrawnRecord? otherBotArt = null;
        for (int i = _floorBotDoodles.Count - 1; i >= 0; i--)
        {
            if (_floorBotDoodles[i].Seat != actorSeat)
            {
                otherBotArt = _floorBotDoodles[i];
                break;
            }
        }

        bool tryCritique = otherBotArt != null && _rng.NextDouble() < 0.45 && Entry.Config.BotMapDrawing && Entry.Config.IdleMapDoodling;
        if (tryCritique && otherBotArt != null)
        {
            ulong seed = unchecked(client.NetId ^ (nowMs * 0xBF58476D1CE4E5B9UL) ^ (ulong)_floorIdleBeatCount);
            var (critStrokes, critLocal, actionTag, critBounds) = MapIdleDoodler.BuildIdleLoopCritiqueDoodle(
                drawings, otherBotArt, actorPers, parchment, seed, _rng);
            if (critStrokes.Count > 0)
            {
                if (!string.Equals(actionTag, "critic_x", StringComparison.Ordinal))
                {
                    RegisterBotDrawnDoodle(actorSeat, client.NetId, actionTag, critBounds, critLocal, nowMs);
                }
                EnqueueBotJob(new BotDrawingJob
                {
                    BotPeerId = client.NetId,
                    Seat = actorSeat,
                    TargetCoord = default,
                    Strokes = critStrokes,
                    EventsPerPacket = 3,
                    StrokeIndex = 0,
                    PointIndex = 0,
                    StrokeStarted = false,
                    ClearedPrevious = true,
                    IsIdleDoodle = true,
                    StartAtMs = nowMs + 180UL,
                    LastEmitMs = 0,
                    OnCompleted = () => _lastIdleBeatCompletedMs = Time.GetTicksMsec(),
                }, "bot_codoodle", run, mapScreen, drawings);

                string fallback = MapIdleDoodler.BuildContinuousIdleLoopBanterLine(run, actorPers, actionTag, otherBotArt.Label, _rng);
                string ev = $"BOT_IDLE_CRITIQUE(critic=S{actorSeat}, target=S{otherBotArt.Seat}, art={MapCanvasEvent.NormalizeToken(otherBotArt.Label, "doodle")}, action={actionTag})";
                if (CanEmitMapBanter())
                {
                    SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
                        party, run, actorSeat, ev, humanSeat,
                        eventDetail: $"You added a {actionTag} to S{otherBotArt.Seat}'s {otherBotArt.Label} on the map while waiting for a floor vote",
                        recordEvent: false);
                    DispatchCanvasVoiceReaction(
                        party, run, mapScreen, drawings, actorSeat, req, fallback, 4400,
                        anchorBounds: otherBotArt.Bounds, requiredIdleGen: idleGenCap);
                }
                Log.Info($"[MapDoodle] Idle Loop Beat {_floorIdleBeatCount}/{beatCap}: S{actorSeat} ({actorPers}) -> {actionTag} on S{otherBotArt.Seat}'s '{otherBotArt.Label}'");
                return;
            }
        }

        // Option B: Draw a fresh QuickDraw doodle on a clean visible parchment margin slot!
        if (Entry.Config.BotMapDrawing && Entry.Config.IdleMapDoodling)
        {
            List<Rect2> occupied = CollectOccupiedIdleRects(null);
            int prefSide = (_floorIdleBeatCount % 2 == 0) ? -1 : 1;
            if (MapIdleDoodler.TryPickVisibleMarginaliaZone(
                parchment, occupied, prefSide, _rng,
                out Vector2 centerLocal, out float doodleSize, out _))
            {
                string drawClass = QuickDrawLibrary.IdleMarginaliaPool[_rng.Next(QuickDrawLibrary.IdleMarginaliaPool.Length)];
                ulong seed = unchecked(client.NetId ^ (nowMs * 0x9E3779B97F4A7C15UL) ^ (ulong)_floorIdleBeatCount);
                List<BotStrokeSegment> qdStrokes = MapIdleDoodler.RenderQuickDrawStrokes(
                    drawings, drawClass, centerLocal, doodleSize, actorPers, seed,
                    out List<List<(float X, float Y)>> localStrokes,
                    out Rect2 renderedBounds,
                    parchment.EffectiveSafeLocal);
                if (qdStrokes.Count > 0)
                {
                    RegisterBotDrawnDoodle(actorSeat, client.NetId, drawClass, renderedBounds, localStrokes, nowMs);
                    EnqueueBotJob(new BotDrawingJob
                    {
                        BotPeerId = client.NetId,
                        Seat = actorSeat,
                        TargetCoord = default,
                        Strokes = qdStrokes,
                        EventsPerPacket = 2,
                        StrokeIndex = 0,
                        PointIndex = 0,
                        StrokeStarted = false,
                        ClearedPrevious = true,
                        IsIdleDoodle = true,
                        StartAtMs = nowMs + 160UL,
                        LastEmitMs = 0,
                        OnCompleted = () => _lastIdleBeatCompletedMs = Time.GetTicksMsec(),
                    }, "bot_doodle", run, mapScreen, drawings);

                    string fallback = MapIdleDoodler.BuildContinuousIdleLoopBanterLine(run, actorPers, "draw", drawClass, _rng);
                    string ev = $"BOT_IDLE_DOODLE(artist=S{actorSeat}, art={MapCanvasEvent.NormalizeToken(drawClass, "doodle")}, beat={_floorIdleBeatCount})";
                    if (CanEmitMapBanter())
                    {
                        SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
                            party, run, actorSeat, ev, humanSeat,
                            eventDetail: $"You just doodled a {drawClass} in the map margin while the squad waits on floor {Math.Max(1, run.TotalFloor + 1)}",
                            recordEvent: false);
                        DispatchCanvasVoiceReaction(
                            party, run, mapScreen, drawings, actorSeat, req, fallback, 4400,
                            anchorBounds: renderedBounds, requiredIdleGen: idleGenCap);
                    }
                    Log.Info($"[MapDoodle] Idle Loop Beat {_floorIdleBeatCount}/{beatCap}: S{actorSeat} ({actorPers}) drew '{drawClass}' at ({centerLocal.X:0},{centerLocal.Y:0})");
                    return;
                }
            }
        }

        // Option C: Pure SpireGPT banter beat when open parchment margins are full (never goes off-paper!)
        if (CanEmitMapBanter())
        {
            string fallback = MapIdleDoodler.BuildContinuousIdleLoopBanterLine(run, actorPers, "banter", "doodle", _rng);
            string ev = $"BOT_IDLE_BANTER(speaker=S{actorSeat}, floor={Math.Max(1, run.TotalFloor + 1)}, beat={_floorIdleBeatCount})";
            SpireVoiceRequest req = RecordAndBuildCanvasVoiceRequest(
                party, run, actorSeat, ev, humanSeat,
                eventDetail: $"Squad is still idling on floor {Math.Max(1, run.TotalFloor + 1)} map; banter with teammates while waiting for a vote",
                recordEvent: false);
            DispatchCanvasVoiceReaction(
                party, run, mapScreen, drawings, actorSeat, req, fallback, 4400,
                requiredIdleGen: idleGenCap);
            Log.Info($"[MapDoodle] Idle Loop Beat {_floorIdleBeatCount}/{beatCap} (banter): S{actorSeat} ({actorPers})");
        }
    }

    private static List<Rect2> CollectOccupiedIdleRects(MapIdleDoodler.IdleDoodleSession? sess)
    {
        List<Rect2> occupied = new List<Rect2>(12);
        foreach (PlayerStrokeBuffer buf in _humanBuffers.Values)
        {
            for (int i = 0; i < buf.RecentStrokes.Count; i++)
            {
                occupied.Add(buf.RecentStrokes[i].Bounds);
            }
        }
        if (sess != null)
        {
            for (int i = 0; i < sess.OccupiedRects.Count; i++)
            {
                occupied.Add(sess.OccupiedRects[i]);
            }
        }
        for (int i = 0; i < _floorBotDoodles.Count; i++)
        {
            occupied.Add(_floorBotDoodles[i].Bounds);
        }
        return occupied;
    }

    private static int PickIdleRivalBotC(AiPartyRun party, RunState run, int botASeat, int botBSeat)
    {
        List<int> thirdBots = new List<int>(2);
        for (int i = 0; i < party.AiSeats.Count; i++)
        {
            int s = party.AiSeats[i];
            if (s == botASeat || s == botBSeat) continue;
            if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            thirdBots.Add(s);
        }
        if (thirdBots.Count > 0) return thirdBots[_rng.Next(thirdBots.Count)];
        if (botBSeat >= 0 && botBSeat != botASeat && botBSeat < run.Players.Count && run.Players[botBSeat].Creature.IsAlive)
        {
            return botBSeat;
        }
        return botASeat;
    }

    private static string PickDifferentIdleClass(string excludeClass)
    {
        string[] pool = QuickDrawLibrary.IdleMarginaliaPool;
        if (pool.Length <= 1) return pool.Length == 1 ? pool[0] : "cat";
        for (int tries = 0; tries < 8; tries++)
        {
            string pick = pool[_rng.Next(pool.Length)];
            if (!string.Equals(pick, excludeClass, StringComparison.OrdinalIgnoreCase))
            {
                return pick;
            }
        }
        return pool[0];
    }

    private static int PickIdleDoodlerBotA(AiPartyRun party, RunState run)
    {
        List<int> primary = new List<int>(3);
        List<int> fallback = new List<int>(3);
        for (int i = 0; i < party.AiSeats.Count; i++)
        {
            int s = party.AiSeats[i];
            if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            string pers = party.GetSeatPersonality(s);
            if (string.Equals(pers, BotPersonality.Gremlin, StringComparison.Ordinal)
                || string.Equals(pers, BotPersonality.HypeMan, StringComparison.Ordinal)
                || string.Equals(pers, BotPersonality.Clown, StringComparison.Ordinal))
            {
                primary.Add(s);
            }
            else if (!string.Equals(pers, BotPersonality.Stoic, StringComparison.Ordinal))
            {
                fallback.Add(s);
            }
        }
        if (primary.Count > 0) return primary[_rng.Next(primary.Count)];
        if (fallback.Count > 0) return fallback[_rng.Next(fallback.Count)];
        return -1;
    }

    private static int PickIdleWatcherBotB(AiPartyRun party, RunState run, int excludeSeat)
    {
        List<int> dryCritics = new List<int>(3);
        List<int> others = new List<int>(3);
        for (int i = 0; i < party.AiSeats.Count; i++)
        {
            int s = party.AiSeats[i];
            if (s == excludeSeat) continue;
            if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            string pers = party.GetSeatPersonality(s);
            if (string.Equals(pers, BotPersonality.Tryhard, StringComparison.Ordinal)
                || string.Equals(pers, BotPersonality.Stoic, StringComparison.Ordinal))
            {
                dryCritics.Add(s);
            }
            else
            {
                others.Add(s);
            }
        }
        if (dryCritics.Count > 0) return dryCritics[_rng.Next(dryCritics.Count)];
        if (others.Count > 0) return others[_rng.Next(others.Count)];
        return -1;
    }

    private static void AbortBotJob(AiPartyRun party, ulong botPeerId)
    {
        for (int i = _activeBotJobs.Count - 1; i >= 0; i--)
        {
            BotDrawingJob job = _activeBotJobs[i];
            if (job.BotPeerId != botPeerId) continue;
            if (job.StrokeStarted)
            {
                try
                {
                    MapDrawingMessage endMsg = new MapDrawingMessage();
                    endMsg.TryAddEvent(new NetMapDrawingEvent { type = MapDrawingEventType.EndLine });
                    HybridHostBridge.InjectBotMessage(party.Net, endMsg, job.BotPeerId);
                }
                catch { }
            }
            _activeBotJobs.RemoveAt(i);
        }
    }

    private static void FinishOrAbortBotJobs(AiPartyRun party)
    {
        for (int i = _activeBotJobs.Count - 1; i >= 0; i--)
        {
            BotDrawingJob job = _activeBotJobs[i];
            if (job.StrokeStarted)
            {
                try
                {
                    MapDrawingMessage endMsg = new MapDrawingMessage();
                    endMsg.TryAddEvent(new NetMapDrawingEvent { type = MapDrawingEventType.EndLine });
                    HybridHostBridge.InjectBotMessage(party.Net, endMsg, job.BotPeerId);
                }
                catch { }
            }
        }
        _activeBotJobs.Clear();
    }

    // =========================================================================
    //  Coordinate & Map Lookup Helpers (defensive across v0.115/v0.114/v0.111)
    // =========================================================================

    internal static Vector2 GetNodeCenterInDrawings(NMapPoint node, NMapDrawings drawings)
    {
        Transform2D ptXf = node.GetGlobalTransform();
        Transform2D drawInv = drawings.GetGlobalTransform().Inverse();
        Vector2 localCenter = node.PivotOffset.LengthSquared() > 0.01f ? node.PivotOffset : node.Size * 0.5f;
        return drawInv * (ptXf * localCenter);
    }

    internal static NMapPoint? TryFindMapPointNode(NMapScreen mapScreen, MapPoint mp)
    {
        if (mapScreen == null || mp == null) return null;
        try
        {
            if (mapScreen._mapPointDictionary != null && mapScreen._mapPointDictionary.TryGetValue(mp.coord, out NMapPoint? found))
            {
                return found;
            }
            if (mp.PointType == MapPointType.Boss)
            {
                if (mapScreen._bossPointNode != null && GodotObject.IsInstanceValid(mapScreen._bossPointNode)
                    && mapScreen._bossPointNode.Point != null && mapScreen._bossPointNode.Point.coord.Equals(mp.coord))
                {
                    return mapScreen._bossPointNode;
                }
                if (mapScreen._secondBossPointNode != null && GodotObject.IsInstanceValid(mapScreen._secondBossPointNode)
                    && mapScreen._secondBossPointNode.Point != null && mapScreen._secondBossPointNode.Point.coord.Equals(mp.coord))
                {
                    return mapScreen._secondBossPointNode;
                }
            }
        }
        catch { }
        return null;
    }

    private static List<MapPoint> GetTravelablePoints(RunState run)
    {
        List<MapPoint> pts = new List<MapPoint>();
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
            foreach (MapPoint c in cur.Children) pts.Add(c);
        }
        return pts;
    }

    private static void PatchMethod(Harmony h, Type targetType, string methodName, string? prefix = null, string? postfix = null)
    {
        try
        {
            MethodInfo? m = AccessTools.Method(targetType, methodName);
            if (m == null)
            {
                Log.Warn($"[MapDoodle] Could not find {targetType.Name}.{methodName}");
                return;
            }
            HarmonyMethod? pre = prefix != null
                ? new HarmonyMethod(typeof(MapDoodleCoordinator).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static))
                : null;
            HarmonyMethod? post = postfix != null
                ? new HarmonyMethod(typeof(MapDoodleCoordinator).GetMethod(postfix, BindingFlags.NonPublic | BindingFlags.Static))
                : null;
            h.Patch(m, prefix: pre, postfix: post);
            Log.Info($"[MapDoodle] Patched {targetType.Name}.{methodName}");
        }
        catch (Exception e)
        {
            Log.Warn($"[MapDoodle] Failed to patch {targetType.Name}.{methodName}: {e.Message}");
        }
    }

#if !WORKSHOP_BUILD
    internal static bool HasBotRouteDrawnForQa => _floorBotRecords.Count > 0;

    /// <summary>
    /// Injects a synthetic human RouteTrace polyline connecting 2-3 consecutive projected map nodes
    /// through the real <see cref="TryDispatchImmediateTacticalBatch"/> pipeline.
    /// </summary>
    internal static bool InjectHumanRouteTraceForQa(ulong humanPlayerId, out string detail)
    {
        detail = "preconditions missing";
        AiPartyRun? party = AiPartyRun.Current;
        RunState? run = party?.Run;
        NMapScreen? mapScreen = NMapScreen.Instance;
        NMapDrawings? drawings = mapScreen?.Drawings;
        if (party == null || run == null || mapScreen == null || drawings == null
            || !GodotObject.IsInstanceValid(mapScreen) || !GodotObject.IsInstanceValid(drawings))
        {
            return false;
        }

        List<MapPoint> travelable = GetTravelablePoints(run);
        if (travelable.Count == 0)
        {
            detail = "no travelable map points";
            return false;
        }

        MapStrokeClassifier.MapGraphProjection? proj =
            MapStrokeClassifier.BuildGraphProjection(run, mapScreen, drawings, travelable, CollectBotRouteCoords());
        if (proj == null)
        {
            detail = "graph projection unavailable";
            return false;
        }

        // Build a 3-node connected chain from a travelable point upward through its children
        List<Vector2> chainCenters = new List<Vector2>(3);
        MapPoint cur = travelable[0];
        for (int hop = 0; hop < 3 && cur != null; hop++)
        {
            if (proj.IndexByCoord.TryGetValue(cur.coord, out int idx) && idx >= 0 && idx < proj.Nodes.Count)
            {
                chainCenters.Add(proj.Nodes[idx].Center);
            }
            MapPoint? next = null;
            if (cur.Children != null)
            {
                foreach (MapPoint child in cur.Children)
                {
                    if (proj.IndexByCoord.ContainsKey(child.coord))
                    {
                        next = child;
                        break;
                    }
                }
            }
            cur = next!;
        }

        if (chainCenters.Count < 2)
        {
            detail = $"insufficient projected chain nodes ({chainCenters.Count})";
            return false;
        }

        List<Vector2> pts = new List<Vector2>(24);
        for (int seg = 0; seg < chainCenters.Count - 1; seg++)
        {
            Vector2 a = chainCenters[seg];
            Vector2 b = chainCenters[seg + 1];
            int steps = 8;
            for (int k = 0; k <= steps; k++)
            {
                if (seg > 0 && k == 0) continue;
                pts.Add(a.Lerp(b, k / (float)steps));
            }
        }

        ulong nowMs = Time.GetTicksMsec();
        CompletedStroke? stroke = AnalyzeStroke(pts, nowMs);
        if (stroke == null)
        {
            detail = "AnalyzeStroke returned null";
            return false;
        }

        PlayerStrokeBuffer buf = GetOrCreateBuffer(humanPlayerId);
        buf.RecentStrokes.Add(stroke);
        List<CompletedStroke> batch = new List<CompletedStroke> { stroke };
        _lastTacticalReactMs = 0;
        bool dispatched = TryDispatchImmediateTacticalBatch(party, run, mapScreen, drawings, humanPlayerId, batch, nowMs);
        MarkStrokesReacted(batch);
        detail = $"dispatched={dispatched}, nodes={chainCenters.Count}, guidedNext={(_floorHumanGuidedNextCoord.HasValue ? _floorHumanGuidedNextCoord.Value.ToString() : "none")}";
        return dispatched || _floorHumanGuidedNextCoord.HasValue;
    }

    /// <summary>
    /// Injects a synthetic multi-stroke human artistic sketch ("question mark", "duck", or "heart")
    /// on the open parchment margin and routes it through the real <see cref="ClassifyAndHandleHumanBatch"/>
    /// pipeline so [SketchCNN] and [CanvasEvent] fire end-to-end.
    /// </summary>
    internal static bool InjectHumanArtisticSketchForQa(ulong humanPlayerId, string sketchKind, int slotOffset, out string detail)
    {
        detail = "preconditions missing";
        AiPartyRun? party = AiPartyRun.Current;
        RunState? run = party?.Run;
        NMapScreen? mapScreen = NMapScreen.Instance;
        NMapDrawings? drawings = mapScreen?.Drawings;
        if (party == null || run == null || mapScreen == null || drawings == null
            || !GodotObject.IsInstanceValid(mapScreen) || !GodotObject.IsInstanceValid(drawings))
        {
            return false;
        }

        MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
        Rect2 safe = parchment.HasVisibleParchment
            ? parchment.VisibleParchmentSafeLocal
            : (parchment.HasParchment ? parchment.EffectiveSafeLocal : new Rect2(120f, 120f, 900f, 520f));

        // Pick an open margin spot on the left or right parchment wing verified clear of ALL projected map graph nodes
        // so random Act 1 layouts never cause an artistic sketch (e.g. duck or closed-loop heart) to overlap a node!
        float size = Math.Clamp(Math.Min(safe.Size.X, safe.Size.Y) * 0.20f, 105f, 155f);
        List<MapPoint> travelable = GetTravelablePoints(run);
        MapStrokeClassifier.MapGraphProjection? proj =
            MapStrokeClassifier.BuildGraphProjection(run, mapScreen, drawings, travelable, CollectBotRouteCoords());

        float half = size * 0.5f;
        float minY = safe.Position.Y + half + 12f;
        float maxY = Math.Max(minY, safe.End.Y - half - 12f);
        float leftX = safe.Position.X + half + 14f;
        float rightX = Math.Max(leftX, safe.End.X - half - 14f);
        if (proj != null && proj.HasBounds)
        {
            // Push cleanly into the outer margin outside proj.NodeBounds whenever wing room exists
            float outsideLeft = proj.NodeBounds.Position.X - half - 68f;
            float outsideRight = proj.NodeBounds.End.X + half + 68f;
            if (outsideLeft >= safe.Position.X + half + 8f) leftX = outsideLeft;
            if (outsideRight <= safe.End.X - half - 8f) rightX = outsideRight;
        }

        // Evaluate a grid of candidate margin spots (alternating preferred wing by slotOffset) and pick the clearest spot
        List<Vector2> candidates = new List<Vector2>(16);
        float[] xs = (slotOffset % 2 == 0)
            ? new[] { leftX, safe.Position.X + half + 10f, rightX, safe.End.X - half - 10f }
            : new[] { rightX, safe.End.X - half - 10f, leftX, safe.Position.X + half + 10f };
        float[] yFracs = (slotOffset / 2 == 0)
            ? new[] { 0.25f, 0.50f, 0.75f, 0.15f, 0.85f }
            : new[] { 0.75f, 0.25f, 0.50f, 0.85f, 0.15f };
        for (int xi = 0; xi < xs.Length; xi++)
        {
            for (int yi = 0; yi < yFracs.Length; yi++)
            {
                candidates.Add(new Vector2(xs[xi], Mathf.Lerp(minY, maxY, yFracs[yi])));
            }
        }

        Vector2 bestCenter = candidates[0];
        float bestClearance = float.NegativeInfinity;
        for (int ci = 0; ci < candidates.Count; ci++)
        {
            Vector2 c = candidates[ci];
            float minDist = float.PositiveInfinity;
            if (proj != null && proj.Nodes.Count > 0)
            {
                for (int ni = 0; ni < proj.Nodes.Count; ni++)
                {
                    float d = c.DistanceTo(proj.Nodes[ni].Center) - proj.Nodes[ni].Radius;
                    if (d < minDist) minDist = d;
                }
            }
            else
            {
                minDist = 999f;
            }
            // Prefer the first spot that clears all nodes comfortably; otherwise maximize clearance
            if (minDist >= half + 64f)
            {
                bestCenter = c;
                bestClearance = minDist;
                break;
            }
            if (minDist > bestClearance)
            {
                bestClearance = minDist;
                bestCenter = c;
            }
        }
        Vector2 origin = new Vector2(bestCenter.X - half, bestCenter.Y - half);

        List<List<Vector2>> rawStrokes = BuildSyntheticSketchStrokesForQa(sketchKind, origin, size);
        if (rawStrokes.Count == 0)
        {
            detail = $"no synthetic strokes built for '{sketchKind}'";
            return false;
        }

        ulong nowMs = Time.GetTicksMsec();
        PlayerStrokeBuffer buf = GetOrCreateBuffer(humanPlayerId);
        // Mark any earlier strokes reacted so each QA sketch forms a clean independent cluster
        MarkStrokesReacted(buf.RecentStrokes);
        List<CompletedStroke> batch = new List<CompletedStroke>(rawStrokes.Count);
        for (int i = 0; i < rawStrokes.Count; i++)
        {
            CompletedStroke? s = AnalyzeStroke(rawStrokes[i], nowMs);
            if (s != null)
            {
                buf.RecentStrokes.Add(s);
                batch.Add(s);
            }
        }
        if (batch.Count == 0)
        {
            detail = $"AnalyzeStroke rejected strokes for '{sketchKind}'";
            return false;
        }

        int prevEvents = _recentCanvasEvents.Count;
        string prevLatest = _latestCanvasEvent;
        _lastArtReactMs = 0;
        ClassifyAndHandleHumanBatch(party, run, mapScreen, drawings, humanPlayerId, buf.RecentStrokes, batch, nowMs);
        bool fired = _recentCanvasEvents.Count > prevEvents || !string.Equals(_latestCanvasEvent, prevLatest, StringComparison.Ordinal);
        detail = $"kind='{sketchKind}', strokes={batch.Count}, canvasEvent='{_latestCanvasEvent}'";
        return fired;
    }

    /// <summary>
    /// Ensures a tracked bot doodle exists on the current floor, then injects a bold crossing X-scribble
    /// directly over its bounding box through <see cref="ClassifyAndHandleHumanBatch"/> so the real
    /// <c>HUMAN_DEFACED_BOT_DOODLE</c> [CanvasEvent] and bot reaction fire cleanly.
    /// </summary>
    internal static bool InjectBotDoodleDefacementForQa(ulong humanPlayerId, out string detail)
    {
        detail = "preconditions missing";
        AiPartyRun? party = AiPartyRun.Current;
        RunState? run = party?.Run;
        NMapScreen? mapScreen = NMapScreen.Instance;
        NMapDrawings? drawings = mapScreen?.Drawings;
        if (party == null || run == null || mapScreen == null || drawings == null
            || !GodotObject.IsInstanceValid(mapScreen) || !GodotObject.IsInstanceValid(drawings))
        {
            return false;
        }

        ulong nowMs = Time.GetTicksMsec();
        if (_floorBotDoodles.Count == 0)
        {
            int botSeat = PickAliveAiSeat(party);
            AiVirtualClient? client = botSeat >= 0 ? party.Client(botSeat) : null;
            if (client != null)
            {
                MapIdleDoodler.ParchmentBoundsInfo parchment = MapIdleDoodler.ComputeParchmentSafeBounds(run, mapScreen, drawings);
                Rect2 safe = parchment.HasVisibleParchment
                    ? parchment.VisibleParchmentSafeLocal
                    : (parchment.HasParchment ? parchment.EffectiveSafeLocal : new Rect2(120f, 120f, 900f, 520f));
                float dSize = Math.Clamp(Math.Min(safe.Size.X, safe.Size.Y) * 0.20f, 110f, 160f);
                Vector2 center = new Vector2(safe.End.X - dSize * 0.72f, safe.GetCenter().Y);
                List<BotStrokeSegment> segs = MapIdleDoodler.RenderQuickDrawStrokes(
                    drawings, "star", center, dSize, BotPersonality.Gremlin, 0x51A7UL,
                    out List<List<(float X, float Y)>> localPolys,
                    out Rect2 bBounds,
                    parchment.HasParchment ? parchment.EffectiveSafeLocal : (Rect2?)null);
                if (segs.Count > 0 && bBounds.Size.X > 10f && bBounds.Size.Y > 10f)
                {
                    RegisterBotDrawnDoodle(botSeat, client.NetId, "star", bBounds, localPolys, nowMs);
                }
            }
        }

        if (_floorBotDoodles.Count == 0)
        {
            detail = "could not create tracked bot doodle";
            return false;
        }

        MapIdleDoodler.BotDrawnRecord target = _floorBotDoodles[_floorBotDoodles.Count - 1];
        Rect2 b = target.Bounds;
        List<Vector2> diag1 = new List<Vector2>(10);
        List<Vector2> diag2 = new List<Vector2>(10);
        Vector2 tl = new Vector2(b.Position.X - 6f, b.Position.Y - 6f);
        Vector2 br = new Vector2(b.End.X + 6f, b.End.Y + 6f);
        Vector2 tr = new Vector2(b.End.X + 6f, b.Position.Y - 6f);
        Vector2 bl = new Vector2(b.Position.X - 6f, b.End.Y + 6f);
        for (int k = 0; k <= 8; k++)
        {
            float t = k / 8f;
            diag1.Add(tl.Lerp(br, t));
            diag2.Add(tr.Lerp(bl, t));
        }

        PlayerStrokeBuffer buf = GetOrCreateBuffer(humanPlayerId);
        MarkStrokesReacted(buf.RecentStrokes);
        List<CompletedStroke> batch = new List<CompletedStroke>(2);
        CompletedStroke? s1 = AnalyzeStroke(diag1, nowMs);
        CompletedStroke? s2 = AnalyzeStroke(diag2, nowMs);
        if (s1 != null) { buf.RecentStrokes.Add(s1); batch.Add(s1); }
        if (s2 != null) { buf.RecentStrokes.Add(s2); batch.Add(s2); }
        if (batch.Count == 0)
        {
            detail = "AnalyzeStroke rejected defacement strokes";
            return false;
        }

        _lastBotDoodleInteractMs = 0;
        ClassifyAndHandleHumanBatch(party, run, mapScreen, drawings, humanPlayerId, buf.RecentStrokes, batch, nowMs);
        bool defaced = target.WasDefaced || _latestCanvasEvent.Contains("DEFACED", StringComparison.OrdinalIgnoreCase);
        detail = $"target='{target.Label}', wasDefaced={target.WasDefaced}, canvasEvent='{_latestCanvasEvent}'";
        return defaced;
    }

    private static List<List<Vector2>> BuildSyntheticSketchStrokesForQa(string sketchKind, Vector2 origin, float size)
    {
        string low = (sketchKind ?? "").Trim().ToLowerInvariant();
        if (low == "duck" && QuickDrawLibrary.HasClass("duck"))
        {
            List<List<Vector2>> qd = QuickDrawLibrary.GetNormalizedStrokes("duck", 0);
            Vector2 center = origin + new Vector2(size * 0.5f, size * 0.5f);
            List<List<Vector2>> converted = new List<List<Vector2>>(qd.Count);
            foreach (List<Vector2> stroke in qd)
            {
                List<Vector2> pts = new List<Vector2>(stroke.Count);
                foreach (Vector2 p in stroke)
                {
                    pts.Add(center + p * size);
                }
                if (pts.Count >= 2) converted.Add(pts);
            }
            if (converted.Count > 0) return converted;
        }

        if (low == "question mark")
        {
            // Classic 2-stroke question mark: arched hook + vertical stem, and a crisp bottom dot circle
            List<Vector2> hook = new List<Vector2>
            {
                origin + new Vector2(0.28f * size, 0.25f * size),
                origin + new Vector2(0.36f * size, 0.12f * size),
                origin + new Vector2(0.54f * size, 0.08f * size),
                origin + new Vector2(0.70f * size, 0.16f * size),
                origin + new Vector2(0.74f * size, 0.30f * size),
                origin + new Vector2(0.64f * size, 0.44f * size),
                origin + new Vector2(0.50f * size, 0.54f * size),
                origin + new Vector2(0.50f * size, 0.68f * size),
            };
            List<Vector2> dot = new List<Vector2>(8);
            Vector2 dc = origin + new Vector2(0.50f * size, 0.86f * size);
            float dr = Math.Max(6f, 0.045f * size);
            for (int i = 0; i <= 6; i++)
            {
                float a = (float)(i * Math.PI * 2.0 / 6.0);
                dot.Add(dc + new Vector2(MathF.Cos(a) * dr, MathF.Sin(a) * dr));
            }
            return new List<List<Vector2>> { hook, dot };
        }

        // Default / "heart": classic parametric heart polyline
        List<Vector2> heart = new List<Vector2>(32);
        for (int i = 0; i <= 28; i++)
        {
            float t = (float)(i * Math.PI * 2.0 / 28.0);
            float hx = 16f * MathF.Pow(MathF.Sin(t), 3f);
            float hy = -(13f * MathF.Cos(t) - 5f * MathF.Cos(2f * t) - 2f * MathF.Cos(3f * t) - MathF.Cos(4f * t));
            float nx = 0.5f + hx / 38f;
            float ny = 0.48f + hy / 38f;
            heart.Add(origin + new Vector2(nx * size, ny * size));
        }
        return new List<List<Vector2>> { heart };
    }
#endif
}
