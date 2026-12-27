using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BotTheSpire.Tutor;

public readonly record struct TutorMapCoord(int Row, int Col);

public enum TutorMapRoomType
{
    Unknown,
    Monster,
    Elite,
    RestSite,
    Shop,
    Treasure,
    Boss,
    Ancient,
    Other,
}

public sealed class TutorMapNode
{
    public TutorMapCoord Coord { get; init; }
    public TutorMapRoomType RoomType { get; init; }
    public int FloorNumber { get; init; }
    public bool IsBurningElite { get; init; }
    public bool IsVisited { get; init; }
    public bool IsCurrent { get; init; }
    public IReadOnlyList<TutorMapCoord> Children { get; init; } = Array.Empty<TutorMapCoord>();
}

public readonly struct TutorMapPlayerState
{
    public int CurrentHp { get; init; }
    public int MaxHp { get; init; }
    public int Gold { get; init; }
    public float SquadAvgHpFrac { get; init; }
    public int ActIndex { get; init; }
    public int CurrentFloor { get; init; }

    public float HpFrac => MaxHp > 0 ? Math.Clamp((float)CurrentHp / MaxHp, 0f, 1f) : 1f;
    public float EffectiveAvgHpFrac => SquadAvgHpFrac > 0f ? Math.Clamp(SquadAvgHpFrac, 0f, 1f) : HpFrac;
    public int HpPctInt => (int)MathF.Round(HpFrac * 100f);
}

public enum TutorPathActionKind
{
    GmOptimal,
    PartialTrace,
    CircleObjective,
    NodeVeto,
    GuidedStep,
    MultiPathCompare,
}

public enum TutorRouteGrade
{
    GmOptimal,
    Strong,
    GoodPivot,
    Risky,
    Unreachable,
}

public enum TutorPathSegmentKind
{
    PrimaryGold,
    AutoCompletedBackprop,
    RiskyPinch,
}

public readonly struct TutorPathEdge
{
    public TutorMapCoord From { get; init; }
    public TutorMapCoord To { get; init; }
    public TutorPathSegmentKind Kind { get; init; }
}

public sealed class TutorRouteMetrics
{
    public int ElitesBeforeFirstCampfire { get; init; }
    public int TotalElites { get; init; }
    public int BurningElites { get; init; }
    public int BurningElitesBeforeFirstCampfire { get; init; }
    public int TotalShops { get; init; }
    public int TotalCampfires { get; init; }
    public int TotalUnknowns { get; init; }
    public int TotalMonsters { get; init; }
    public int FirstEliteFloor { get; init; }
    public int FirstCampfireFloor { get; init; }
    public int FirstShopFloor { get; init; }
    public float TotalScore { get; init; }
    public float? EntrySpireNetProb { get; init; }
    public float? EntrySpireNetLogit { get; init; }
}

public sealed class TutorMapPathPlan
{
    public TutorPathActionKind ActionKind { get; init; }
    public TutorRouteGrade Grade { get; init; }
    public bool IsReachable { get; init; } = true;
    public bool WasDrawnTopDown { get; init; }
    public bool VetoWasMandatoryChokepoint { get; init; }
    public IReadOnlyList<TutorMapCoord> FullPath { get; init; } = Array.Empty<TutorMapCoord>();
    public IReadOnlyList<TutorMapCoord> UserTracedCoords { get; init; } = Array.Empty<TutorMapCoord>();
    public IReadOnlyList<TutorMapCoord> AutoCompletedLowerLeg { get; init; } = Array.Empty<TutorMapCoord>();
    public IReadOnlyList<TutorMapCoord> AutoCompletedUpperLeg { get; init; } = Array.Empty<TutorMapCoord>();
    public IReadOnlyList<TutorPathEdge> Edges { get; init; } = Array.Empty<TutorPathEdge>();
    public IReadOnlyList<TutorMapCoord> RiskyPinchCoords { get; init; } = Array.Empty<TutorMapCoord>();
    public IReadOnlyList<TutorMapCoord> VetoedCoords { get; init; } = Array.Empty<TutorMapCoord>();
    public TutorMapCoord? ObjectiveCoord { get; init; }
    public TutorMapCoord? NearestAlternativeCoord { get; init; }
    public IReadOnlyList<TutorMapCoord> GmOptimalPath { get; init; } = Array.Empty<TutorMapCoord>();
    public TutorRouteMetrics Metrics { get; init; } = new TutorRouteMetrics();
    public TutorRouteMetrics? GmMetrics { get; init; }
    public int GuidedStepIndex { get; init; }
    public int GuidedTotalSteps { get; init; }
    public string VerdictTitle { get; init; } = "";
    public string VerdictDetail { get; init; } = "";
    public string RouteSummary { get; init; } = "";
}

public sealed class TutorCandidateComparison
{
    public IReadOnlyList<TutorMapPathPlan> Candidates { get; init; } = Array.Empty<TutorMapPathPlan>();
    public IReadOnlyList<int> RankedCandidateIndices { get; init; } = Array.Empty<int>();
    public int WinnerIndex { get; init; } = -1;
    public TutorMapPathPlan? WinnerPlan =>
        WinnerIndex >= 0 && WinnerIndex < Candidates.Count ? Candidates[WinnerIndex] : null;
    public string VerdictTitle { get; init; } = "";
    public string VerdictDetail { get; init; } = "";
}

/// <summary>
/// Pure-C# (zero Godot/MegaCrit dependencies) directed acyclic graph representation of an STS2 Act map
/// for <see cref="TutorMapPathPlanner"/>.
/// </summary>
public sealed class TutorMapGraph
{
    public IReadOnlyDictionary<TutorMapCoord, TutorMapNode> NodeByCoord => _nodeByCoord;
    public IReadOnlyDictionary<TutorMapCoord, List<TutorMapCoord>> ParentsByCoord => _parentsByCoord;
    public IReadOnlyList<TutorMapCoord> TravelableCoords => _travelableCoords;
    public TutorMapCoord? BossCoord { get; }
    public int MaxRegularRow { get; }
    public int BossOrderRow { get; }
    public IReadOnlyDictionary<TutorMapCoord, float>? SpireNetEntryProbs { get; }
    public IReadOnlyDictionary<TutorMapCoord, float>? SpireNetEntryLogits { get; }

    private readonly Dictionary<TutorMapCoord, TutorMapNode> _nodeByCoord = new Dictionary<TutorMapCoord, TutorMapNode>(80);
    private readonly Dictionary<TutorMapCoord, List<TutorMapCoord>> _childrenByCoord = new Dictionary<TutorMapCoord, List<TutorMapCoord>>(80);
    private readonly Dictionary<TutorMapCoord, List<TutorMapCoord>> _parentsByCoord = new Dictionary<TutorMapCoord, List<TutorMapCoord>>(80);
    private readonly List<TutorMapCoord> _travelableCoords = new List<TutorMapCoord>(8);
    private readonly HashSet<TutorMapCoord> _travelableSet = new HashSet<TutorMapCoord>();

    public TutorMapGraph(
        IEnumerable<TutorMapNode> nodes,
        IEnumerable<TutorMapCoord> travelableCoords,
        TutorMapCoord? bossCoord = null,
        IReadOnlyDictionary<TutorMapCoord, float>? spireNetEntryProbs = null,
        IReadOnlyDictionary<TutorMapCoord, float>? spireNetEntryLogits = null)
    {
        SpireNetEntryProbs = spireNetEntryProbs;
        SpireNetEntryLogits = spireNetEntryLogits;

        int maxRegRow = -1;
        TutorMapCoord? detectedBoss = bossCoord;

        if (nodes != null)
        {
            foreach (TutorMapNode node in nodes)
            {
                if (node == null) continue;
                _nodeByCoord[node.Coord] = node;
                if (node.RoomType == TutorMapRoomType.Boss)
                {
                    detectedBoss ??= node.Coord;
                }
                else if (node.Coord.Row > maxRegRow)
                {
                    maxRegRow = node.Coord.Row;
                }
            }
        }

        BossCoord = detectedBoss;
        MaxRegularRow = Math.Max(0, maxRegRow);
        BossOrderRow = Math.Max(MaxRegularRow + 1, detectedBoss.HasValue ? detectedBoss.Value.Row : MaxRegularRow + 1);

        // Wire deduplicated forward children and reverse parents strictly upward on the DAG
        foreach (KeyValuePair<TutorMapCoord, TutorMapNode> kv in _nodeByCoord)
        {
            TutorMapCoord u = kv.Key;
            TutorMapNode node = kv.Value;
            int uOrder = GetOrderRow(u);
            List<TutorMapCoord> kids = new List<TutorMapCoord>(4);

            if (node.RoomType != TutorMapRoomType.Boss && node.Children != null)
            {
                for (int i = 0; i < node.Children.Count; i++)
                {
                    TutorMapCoord v = node.Children[i];
                    if (v.Equals(u) || !_nodeByCoord.ContainsKey(v)) continue;
                    if (GetOrderRow(v) <= uOrder) continue;
                    if (!kids.Contains(v))
                    {
                        kids.Add(v);
                    }
                }
            }

            // Defensively connect top regular row to Boss if explicit edge wasn't populated
            if (kids.Count == 0
                && BossCoord.HasValue
                && !u.Equals(BossCoord.Value)
                && node.RoomType != TutorMapRoomType.Boss
                && node.Coord.Row >= MaxRegularRow
                && _nodeByCoord.ContainsKey(BossCoord.Value))
            {
                kids.Add(BossCoord.Value);
            }

            kids.Sort((a, b) =>
            {
                int rc = GetOrderRow(a).CompareTo(GetOrderRow(b));
                return rc != 0 ? rc : a.Col.CompareTo(b.Col);
            });

            _childrenByCoord[u] = kids;

            for (int i = 0; i < kids.Count; i++)
            {
                TutorMapCoord v = kids[i];
                if (!_parentsByCoord.TryGetValue(v, out List<TutorMapCoord>? pars))
                {
                    pars = new List<TutorMapCoord>(4);
                    _parentsByCoord[v] = pars;
                }
                if (!pars.Contains(u))
                {
                    pars.Add(u);
                }
            }
        }

        if (travelableCoords != null)
        {
            foreach (TutorMapCoord tc in travelableCoords)
            {
                if (_nodeByCoord.ContainsKey(tc) && _travelableSet.Add(tc))
                {
                    _travelableCoords.Add(tc);
                }
            }
            _travelableCoords.Sort((a, b) =>
            {
                int rc = GetOrderRow(a).CompareTo(GetOrderRow(b));
                return rc != 0 ? rc : a.Col.CompareTo(b.Col);
            });
        }
    }

    public bool IsTravelable(TutorMapCoord coord) => _travelableSet.Contains(coord);

    public IReadOnlyList<TutorMapCoord> GetChildren(TutorMapCoord coord) =>
        _childrenByCoord.TryGetValue(coord, out List<TutorMapCoord>? list)
            ? list
            : Array.Empty<TutorMapCoord>();

    public IReadOnlyList<TutorMapCoord> GetParents(TutorMapCoord coord) =>
        _parentsByCoord.TryGetValue(coord, out List<TutorMapCoord>? list)
            ? list
            : Array.Empty<TutorMapCoord>();

    public int GetOrderRow(TutorMapCoord coord)
    {
        if (_nodeByCoord.TryGetValue(coord, out TutorMapNode? n) && n.RoomType == TutorMapRoomType.Boss)
        {
            return BossOrderRow;
        }
        return coord.Row;
    }

    public bool HasDirectEdge(TutorMapCoord from, TutorMapCoord to)
    {
        if (!_childrenByCoord.TryGetValue(from, out List<TutorMapCoord>? kids)) return false;
        for (int i = 0; i < kids.Count; i++)
        {
            if (kids[i].Equals(to)) return true;
        }
        return false;
    }
}

/// <summary>
/// Pure-C# Bidirectional DAG Map Pathing Solver for Interactive Live Tutor:
///   1. <see cref="SolveGmOptimalPath"/>: Optimal full-Act route from current travelable nodes to Act Boss,
///      anchored to SpireNet entry probabilities/logits when available.
///   2. <see cref="SolveBackpropThroughNode"/>: Given ANY circled node (even 10 floors up), solves the
///      globally optimal legal path Current Floor -&gt; Circled Node -&gt; Act Boss (true bidirectional DP),
///      or cleanly reports unreachable + nearest legal alternative.
///   3. <see cref="SolveBidirectionalTrace"/>: Accepts forward (bottom-up) OR backprop (top-down) partial
///      traces, bridges gaps, auto-completes missing lower &amp; upper legs, detects low-HP Elite pinch points,
///      and grades the route against the GM Optimal route with a crisp grounded verdict (&lt; 1 ms).
///   4. <see cref="SolveWithVeto"/>: Detours cleanly around crossed-out (vetoed) nodes and explains the
///      concrete tradeoff vs. the baseline route.
/// </summary>
public static class TutorMapPathPlanner
{
    public const float LowHpThreshold = 0.50f;
    public const float RiskyEliteHpThreshold = 0.55f;
    public const float BurningEliteRiskHpThreshold = 0.60f;
    public const float BackToBackEliteRiskHpThreshold = 0.65f;
    public const int RichGoldThreshold = 150;
    public const int VeryRichGoldThreshold = 240;

    private const float DiscountPerRow = 0.94f;
    private const float SoftVetoPenalty = -1000f;

    // =========================================================================
    //  1. GM Optimal Full-Act Route
    // =========================================================================

    public static TutorMapPathPlan SolveGmOptimalPath(
        TutorMapGraph graph,
        TutorMapPlayerState state,
        IReadOnlySet<TutorMapCoord>? vetoedCoords = null)
    {
        List<TutorMapCoord> vetoList = CopyVetoes(vetoedCoords);
        if (graph == null || graph.TravelableCoords.Count == 0)
        {
            return BuildEmptyUnreachablePlan(TutorPathActionKind.GmOptimal, vetoList, "No travelable nodes on current map.");
        }

        List<TutorMapCoord> gmPath = SolveOptimalFullPath(graph, graph.TravelableCoords, state, vetoedCoords, out float score);
        if (gmPath.Count == 0)
        {
            return BuildEmptyUnreachablePlan(TutorPathActionKind.GmOptimal, vetoList, "No legal Act path found from current floor.");
        }

        TutorRouteMetrics metrics = ComputeMetrics(graph, gmPath, score);
        List<TutorMapCoord> pinchCoords = DetectRiskyPinchCoords(graph, gmPath, state);
        List<TutorPathEdge> edges = ClassifyEdges(gmPath, lowerAutoCount: 0, upperAutoStartIdx: gmPath.Count, pinchCoords);
        string summary = FormatRouteSummary(graph, gmPath);

        string entryNote = FormatEntryProbClause(graph, gmPath[0], metrics.EntrySpireNetProb);
        string statsNote = FormatStatsClause(metrics);
        string riskNote = pinchCoords.Count > 0
            ? $" Watch {FormatFloorList(graph, pinchCoords)} at {state.HpPctInt}% HP."
            : "";

        string title = vetoList.Count > 0 ? "GM Optimal Detour" : "GM Optimal Route";
        string detail = $"{entryNote}{statsNote}.{riskNote}".Trim();

        return new TutorMapPathPlan
        {
            ActionKind = TutorPathActionKind.GmOptimal,
            Grade = TutorRouteGrade.GmOptimal,
            IsReachable = true,
            FullPath = gmPath,
            Edges = edges,
            RiskyPinchCoords = pinchCoords,
            VetoedCoords = vetoList,
            GmOptimalPath = gmPath,
            Metrics = metrics,
            GmMetrics = metrics,
            VerdictTitle = title,
            VerdictDetail = detail,
            RouteSummary = summary,
        };
    }

    // =========================================================================
    //  2. Circle Objective (◯) — True Bidirectional Backprop Through Target Node
    // =========================================================================

    public static TutorMapPathPlan SolveBackpropThroughNode(
        TutorMapGraph graph,
        TutorMapPlayerState state,
        TutorMapCoord targetCoord,
        IReadOnlySet<TutorMapCoord>? vetoedCoords = null)
    {
        List<TutorMapCoord> vetoList = CopyVetoes(vetoedCoords);
        if (graph == null || graph.TravelableCoords.Count == 0 || !graph.NodeByCoord.ContainsKey(targetCoord))
        {
            return BuildEmptyUnreachablePlan(
                TutorPathActionKind.CircleObjective,
                vetoList,
                "Target node is not on the current Act map.",
                objectiveCoord: targetCoord);
        }

        // If user explicitly circled a previously vetoed node, lift veto on that target
        HashSet<TutorMapCoord>? effectiveVetoes = BuildEffectiveVetoesExcluding(vetoedCoords, targetCoord);

        TutorMapPathPlan gmBaseline = SolveGmOptimalPath(graph, state, effectiveVetoes);

        // Lower leg: best legal path from TravelableCoords -> targetCoord
        List<TutorMapCoord> lowerLeg = SolveBestPathToTarget(
            graph, graph.TravelableCoords, targetCoord, state, effectiveVetoes, out float lowerScore);

        if (lowerLeg.Count == 0)
        {
            TutorMapNode targetNode = graph.NodeByCoord[targetCoord];
            TutorMapCoord? nearestAlt = FindNearestReachableAlternative(graph, targetCoord, effectiveVetoes);
            string targetDesc = FormatNodeShort(targetNode);
            string altDesc = nearestAlt.HasValue && graph.NodeByCoord.TryGetValue(nearestAlt.Value, out TutorMapNode? altNode)
                ? $" Nearest legal alternative: {FormatNodeShort(altNode)} (col {altNode.Coord.Col + 1})."
                : "";

            return new TutorMapPathPlan
            {
                ActionKind = TutorPathActionKind.CircleObjective,
                Grade = TutorRouteGrade.Unreachable,
                IsReachable = false,
                ObjectiveCoord = targetCoord,
                NearestAlternativeCoord = nearestAlt,
                VetoedCoords = CopyVetoes(effectiveVetoes),
                GmOptimalPath = gmBaseline.FullPath,
                GmMetrics = gmBaseline.Metrics,
                VerdictTitle = "Unreachable from current node",
                VerdictDetail = $"{targetDesc} isn't connected to your current branch.{altDesc}",
                RouteSummary = "",
            };
        }

        // Upper leg: best legal path from targetCoord -> Boss
        List<TutorMapCoord> upperLeg = SolveOptimalFullPath(
            graph, new[] { targetCoord }, state, effectiveVetoes, out float upperScore);

        List<TutorMapCoord> fullPath = new List<TutorMapCoord>(lowerLeg.Count + Math.Max(0, upperLeg.Count - 1));
        for (int i = 0; i < lowerLeg.Count; i++) fullPath.Add(lowerLeg[i]);
        for (int i = 1; i < upperLeg.Count; i++) fullPath.Add(upperLeg[i]);

        // Auto-completed lower leg excludes the circled objective itself if it wasn't directly travelable
        List<TutorMapCoord> autoLower = lowerLeg.Count > 1
            ? lowerLeg.GetRange(0, lowerLeg.Count - 1)
            : new List<TutorMapCoord>(0);
        List<TutorMapCoord> autoUpper = upperLeg.Count > 1
            ? upperLeg.GetRange(1, upperLeg.Count - 1)
            : new List<TutorMapCoord>(0);

        float combinedScore = EvaluateFixedPathScore(graph, fullPath, state, effectiveVetoes);
        TutorRouteMetrics metrics = ComputeMetrics(graph, fullPath, combinedScore);
        List<TutorMapCoord> pinchCoords = DetectRiskyPinchCoords(graph, fullPath, state);

        // Visually: lower backprop leg leading INTO the circled node is cyan/gold dashed;
        // onward upper leg from the circled node to Boss is solid gold (or amber/red on risky pinches)
        int targetIdx = lowerLeg.Count - 1;
        List<TutorPathEdge> edges = ClassifyEdges(
            fullPath,
            lowerAutoCount: targetIdx,
            upperAutoStartIdx: fullPath.Count,
            pinchCoords);

        TutorRouteGrade grade = GradeRouteAgainstGm(
            graph, fullPath, metrics, gmBaseline.FullPath, gmBaseline.Metrics, state, pinchCoords,
            out string verdictTitle, out string verdictDetail,
            actionKind: TutorPathActionKind.CircleObjective,
            wasDrawnTopDown: true,
            objectiveCoord: targetCoord);

        return new TutorMapPathPlan
        {
            ActionKind = TutorPathActionKind.CircleObjective,
            Grade = grade,
            IsReachable = true,
            WasDrawnTopDown = true,
            FullPath = fullPath,
            AutoCompletedLowerLeg = autoLower,
            AutoCompletedUpperLeg = autoUpper,
            Edges = edges,
            RiskyPinchCoords = pinchCoords,
            VetoedCoords = CopyVetoes(effectiveVetoes),
            ObjectiveCoord = targetCoord,
            GmOptimalPath = gmBaseline.FullPath,
            Metrics = metrics,
            GmMetrics = gmBaseline.Metrics,
            VerdictTitle = verdictTitle,
            VerdictDetail = verdictDetail,
            RouteSummary = FormatRouteSummary(graph, fullPath),
        };
    }

    // =========================================================================
    //  3. Bidirectional Partial Path Trace (✏ — Forward OR Top-Down Backprop!)
    // =========================================================================

    public static TutorMapPathPlan SolveBidirectionalTrace(
        TutorMapGraph graph,
        TutorMapPlayerState state,
        IReadOnlyList<TutorMapCoord> rawTracedCoords,
        bool? drawnTopDownHint = null,
        IReadOnlySet<TutorMapCoord>? vetoedCoords = null)
    {
        List<TutorMapCoord> vetoList = CopyVetoes(vetoedCoords);
        if (graph == null || graph.TravelableCoords.Count == 0 || rawTracedCoords == null || rawTracedCoords.Count == 0)
        {
            return BuildEmptyUnreachablePlan(TutorPathActionKind.PartialTrace, vetoList, "No valid map nodes matched your stroke.");
        }

        // Filter to valid graph nodes while preserving input stroke order for direction detection
        List<TutorMapCoord> validRaw = new List<TutorMapCoord>(rawTracedCoords.Count);
        HashSet<TutorMapCoord> seenRaw = new HashSet<TutorMapCoord>();
        for (int i = 0; i < rawTracedCoords.Count; i++)
        {
            TutorMapCoord c = rawTracedCoords[i];
            if (!graph.NodeByCoord.ContainsKey(c)) continue;
            // Skip CurrentMapPoint if player started drawing from their already-occupied node
            if (graph.NodeByCoord[c].IsCurrent && rawTracedCoords.Count >= 2) continue;
            if (seenRaw.Add(c))
            {
                validRaw.Add(c);
            }
        }

        if (validRaw.Count == 0)
        {
            return BuildEmptyUnreachablePlan(TutorPathActionKind.PartialTrace, vetoList, "No unvisited map nodes matched your stroke.");
        }

        bool wasDrawnTopDown = drawnTopDownHint ??
            (validRaw.Count >= 2 && graph.GetOrderRow(validRaw[0]) > graph.GetOrderRow(validRaw[validRaw.Count - 1]));

        // Single-node trace degrades cleanly to Backprop Through Objective
        if (validRaw.Count == 1)
        {
            return SolveBackpropThroughNode(graph, state, validRaw[0], vetoedCoords);
        }

        // Sort matched DAG nodes bottom-up by order row
        List<TutorMapCoord> sorted = new List<TutorMapCoord>(validRaw);
        sorted.Sort((a, b) =>
        {
            int rc = graph.GetOrderRow(a).CompareTo(graph.GetOrderRow(b));
            return rc != 0 ? rc : a.Col.CompareTo(b.Col);
        });

        // Lift vetoes on nodes the user explicitly traced through
        HashSet<TutorMapCoord>? effectiveVetoes = BuildEffectiveVetoesExcludingMany(vetoedCoords, sorted);

        TutorMapPathPlan gmBaseline = SolveGmOptimalPath(graph, state, effectiveVetoes);

        // Compute which nodes are reachable from TravelableCoords (respecting effectiveVetoes)
        HashSet<TutorMapCoord> reachableFromCurrent = CollectForwardReachable(graph, graph.TravelableCoords, effectiveVetoes);

        // Find longest legal chain over sorted traced nodes (bridging 1+ row gaps via DAG reachability)
        // Prefer chains whose lowest node is reachable from current floor!
        List<TutorMapCoord> bestChain = ExtractLongestConnectedTracedChain(graph, sorted, reachableFromCurrent, effectiveVetoes, requireReachableStart: true);
        if (bestChain.Count == 0)
        {
            // None of the traced nodes can be reached from current floor -> report unreachable cleanly!
            TutorMapCoord anchor = sorted[0];
            TutorMapCoord? nearestAlt = FindNearestReachableAlternative(graph, anchor, effectiveVetoes);
            string anchorDesc = FormatNodeShort(graph.NodeByCoord[anchor]);
            string altDesc = nearestAlt.HasValue && graph.NodeByCoord.TryGetValue(nearestAlt.Value, out TutorMapNode? altNode)
                ? $" Nearest legal alternative: {FormatNodeShort(altNode)} (col {altNode.Coord.Col + 1})."
                : "";

            return new TutorMapPathPlan
            {
                ActionKind = TutorPathActionKind.PartialTrace,
                Grade = TutorRouteGrade.Unreachable,
                IsReachable = false,
                WasDrawnTopDown = wasDrawnTopDown,
                UserTracedCoords = sorted,
                NearestAlternativeCoord = nearestAlt,
                VetoedCoords = CopyVetoes(effectiveVetoes),
                GmOptimalPath = gmBaseline.FullPath,
                GmMetrics = gmBaseline.Metrics,
                VerdictTitle = "Unreachable from current node",
                VerdictDetail = $"Traced branch starting at {anchorDesc} isn't connected to your current floor.{altDesc}",
                RouteSummary = "",
            };
        }

        // Bridge any multi-row gaps between consecutive nodes in bestChain so the traced middle segment is 100% legal DAG edges
        List<TutorMapCoord> bridgedTraced = new List<TutorMapCoord>(bestChain.Count + 4) { bestChain[0] };
        for (int i = 0; i < bestChain.Count - 1; i++)
        {
            TutorMapCoord u = bestChain[i];
            TutorMapCoord v = bestChain[i + 1];
            if (graph.HasDirectEdge(u, v))
            {
                bridgedTraced.Add(v);
            }
            else
            {
                List<TutorMapCoord> bridge = SolveBestPathToTarget(graph, new[] { u }, v, state, effectiveVetoes, out _);
                if (bridge.Count >= 2)
                {
                    for (int k = 1; k < bridge.Count; k++)
                    {
                        bridgedTraced.Add(bridge[k]);
                    }
                }
                else
                {
                    // Stop cleanly if bridge somehow vanished
                    break;
                }
            }
        }

        TutorMapCoord lowestTraced = bridgedTraced[0];
        TutorMapCoord highestTraced = bridgedTraced[bridgedTraced.Count - 1];

        // Auto-complete missing lower leg: TravelableCoords -> lowestTraced
        List<TutorMapCoord> lowerLeg;
        List<TutorMapCoord> autoLower = new List<TutorMapCoord>();
        if (graph.IsTravelable(lowestTraced))
        {
            lowerLeg = new List<TutorMapCoord> { lowestTraced };
        }
        else
        {
            lowerLeg = SolveBestPathToTarget(graph, graph.TravelableCoords, lowestTraced, state, effectiveVetoes, out _);
            if (lowerLeg.Count == 0)
            {
                TutorMapCoord? nearestAlt = FindNearestReachableAlternative(graph, lowestTraced, effectiveVetoes);
                string anchorDesc = FormatNodeShort(graph.NodeByCoord[lowestTraced]);
                string altDesc = nearestAlt.HasValue && graph.NodeByCoord.TryGetValue(nearestAlt.Value, out TutorMapNode? altNode)
                    ? $" Nearest legal alternative: {FormatNodeShort(altNode)}."
                    : "";
                return new TutorMapPathPlan
                {
                    ActionKind = TutorPathActionKind.PartialTrace,
                    Grade = TutorRouteGrade.Unreachable,
                    IsReachable = false,
                    WasDrawnTopDown = wasDrawnTopDown,
                    UserTracedCoords = bestChain,
                    NearestAlternativeCoord = nearestAlt,
                    VetoedCoords = CopyVetoes(effectiveVetoes),
                    GmOptimalPath = gmBaseline.FullPath,
                    GmMetrics = gmBaseline.Metrics,
                    VerdictTitle = "Unreachable from current node",
                    VerdictDetail = $"Cannot legally connect current floor to {anchorDesc}.{altDesc}",
                    RouteSummary = "",
                };
            }
            for (int i = 0; i < lowerLeg.Count - 1; i++)
            {
                autoLower.Add(lowerLeg[i]);
            }
        }

        // Auto-complete missing upper leg: highestTraced -> Boss
        List<TutorMapCoord> upperLeg = SolveOptimalFullPath(graph, new[] { highestTraced }, state, effectiveVetoes, out _);
        List<TutorMapCoord> autoUpper = new List<TutorMapCoord>();
        for (int i = 1; i < upperLeg.Count; i++)
        {
            autoUpper.Add(upperLeg[i]);
        }

        // Stitch fullPath: autoLower + bridgedTraced + autoUpper
        List<TutorMapCoord> fullPath = new List<TutorMapCoord>(autoLower.Count + bridgedTraced.Count + autoUpper.Count);
        for (int i = 0; i < autoLower.Count; i++) fullPath.Add(autoLower[i]);
        int tracedStartIdx = fullPath.Count;
        for (int i = 0; i < bridgedTraced.Count; i++) fullPath.Add(bridgedTraced[i]);
        int upperAutoStartIdx = fullPath.Count - 1; // edge starting from highestTraced -> autoUpper[0] is auto-completed!
        for (int i = 0; i < autoUpper.Count; i++) fullPath.Add(autoUpper[i]);

        float totalScore = EvaluateFixedPathScore(graph, fullPath, state, effectiveVetoes);
        TutorRouteMetrics metrics = ComputeMetrics(graph, fullPath, totalScore);
        List<TutorMapCoord> pinchCoords = DetectRiskyPinchCoords(graph, fullPath, state);

        // Edges:
        //   [0 .. tracedStartIdx - 1] => AutoCompletedBackprop (lower leg up to lowestTraced)
        //   [tracedStartIdx .. upperAutoStartIdx - 1] => PrimaryGold (user's traced segment)
        //   [upperAutoStartIdx .. end] => AutoCompletedBackprop (upper leg from highestTraced to Boss)
        //   Any edge touching a RiskyPinchCoord (to-node is risky) => RiskyPinch
        List<TutorPathEdge> edges = ClassifyEdges(
            fullPath,
            lowerAutoCount: tracedStartIdx,
            upperAutoStartIdx: autoUpper.Count > 0 ? upperAutoStartIdx : fullPath.Count,
            pinchCoords);

        TutorRouteGrade grade = GradeRouteAgainstGm(
            graph, fullPath, metrics, gmBaseline.FullPath, gmBaseline.Metrics, state, pinchCoords,
            out string verdictTitle, out string verdictDetail,
            actionKind: TutorPathActionKind.PartialTrace,
            wasDrawnTopDown: wasDrawnTopDown,
            objectiveCoord: null);

        return new TutorMapPathPlan
        {
            ActionKind = TutorPathActionKind.PartialTrace,
            Grade = grade,
            IsReachable = true,
            WasDrawnTopDown = wasDrawnTopDown,
            FullPath = fullPath,
            UserTracedCoords = bestChain,
            AutoCompletedLowerLeg = autoLower,
            AutoCompletedUpperLeg = autoUpper,
            Edges = edges,
            RiskyPinchCoords = pinchCoords,
            VetoedCoords = CopyVetoes(effectiveVetoes),
            GmOptimalPath = gmBaseline.FullPath,
            Metrics = metrics,
            GmMetrics = gmBaseline.Metrics,
            VerdictTitle = verdictTitle,
            VerdictDetail = verdictDetail,
            RouteSummary = FormatRouteSummary(graph, fullPath),
        };
    }

    // =========================================================================
    //  4. Node Veto (✕) — Detour Around Crossed-Out Node & Explain Tradeoff
    // =========================================================================

    public static TutorMapPathPlan SolveWithVeto(
        TutorMapGraph graph,
        TutorMapPlayerState state,
        IReadOnlySet<TutorMapCoord> allVetoedCoords,
        TutorMapCoord newlyVetoedCoord,
        TutorMapCoord? activeObjectiveCoord = null)
    {
        HashSet<TutorMapCoord> vetoSet = new HashSet<TutorMapCoord>();
        if (allVetoedCoords != null)
        {
            foreach (TutorMapCoord c in allVetoedCoords) vetoSet.Add(c);
        }
        vetoSet.Add(newlyVetoedCoord);
        List<TutorMapCoord> vetoList = CopyVetoes(vetoSet);

        if (graph == null || graph.TravelableCoords.Count == 0)
        {
            return BuildEmptyUnreachablePlan(TutorPathActionKind.NodeVeto, vetoList, "No travelable nodes on current map.");
        }

        // Baseline without the newly vetoed coord
        HashSet<TutorMapCoord> priorVetoes = new HashSet<TutorMapCoord>(vetoSet);
        priorVetoes.Remove(newlyVetoedCoord);
        TutorMapPathPlan beforePlan = SolveGmOptimalPath(graph, state, priorVetoes);

        // Solve detoured route avoiding all vetoes (preferring active objective if still reachable & not vetoed)
        List<TutorMapCoord> detourPath;
        float detourScore;
        bool keptObjective = false;

        if (activeObjectiveCoord.HasValue && !vetoSet.Contains(activeObjectiveCoord.Value))
        {
            List<TutorMapCoord> low = SolveBestPathToTarget(graph, graph.TravelableCoords, activeObjectiveCoord.Value, state, vetoSet, out _);
            if (low.Count > 0 && !PathContainsCoord(low, newlyVetoedCoord))
            {
                List<TutorMapCoord> up = SolveOptimalFullPath(graph, new[] { activeObjectiveCoord.Value }, state, vetoSet, out _);
                if (up.Count > 0 && !PathContainsCoord(up, newlyVetoedCoord))
                {
                    detourPath = new List<TutorMapCoord>(low.Count + up.Count - 1);
                    detourPath.AddRange(low);
                    for (int i = 1; i < up.Count; i++) detourPath.Add(up[i]);
                    detourScore = EvaluateFixedPathScore(graph, detourPath, state, vetoSet);
                    keptObjective = true;
                }
                else
                {
                    detourPath = SolveOptimalFullPath(graph, graph.TravelableCoords, state, vetoSet, out detourScore);
                }
            }
            else
            {
                detourPath = SolveOptimalFullPath(graph, graph.TravelableCoords, state, vetoSet, out detourScore);
            }
        }
        else
        {
            detourPath = SolveOptimalFullPath(graph, graph.TravelableCoords, state, vetoSet, out detourScore);
        }

        if (detourPath.Count == 0)
        {
            return BuildEmptyUnreachablePlan(TutorPathActionKind.NodeVeto, vetoList, "No legal detour found on current map.");
        }

        bool forcedThroughVeto = PathContainsCoord(detourPath, newlyVetoedCoord);
        TutorRouteMetrics detourMetrics = ComputeMetrics(graph, detourPath, detourScore);
        List<TutorMapCoord> pinchCoords = DetectRiskyPinchCoords(graph, detourPath, state);
        List<TutorPathEdge> edges = ClassifyEdges(detourPath, lowerAutoCount: 0, upperAutoStartIdx: detourPath.Count, pinchCoords);

        string vetoLabel = graph.NodeByCoord.TryGetValue(newlyVetoedCoord, out TutorMapNode? vn)
            ? FormatNodeShort(vn)
            : $"F{newlyVetoedCoord.Row + 1}";

        string title;
        string detail;
        TutorRouteGrade grade;

        if (forcedThroughVeto)
        {
            title = $"Cannot bypass {vetoLabel}";
            detail = $"{vetoLabel} is a mandatory Act chokepoint — every legal branch passes through it.";
            grade = pinchCoords.Count > 0 ? TutorRouteGrade.Risky : TutorRouteGrade.GoodPivot;
        }
        else if (!PathContainsCoord(beforePlan.FullPath, newlyVetoedCoord))
        {
            title = $"Vetoed {vetoLabel}";
            detail = $"{vetoLabel} was already off the GM line — keeping {FormatStatsClause(detourMetrics)}.";
            grade = pinchCoords.Count > 0 ? TutorRouteGrade.Risky : TutorRouteGrade.GmOptimal;
        }
        else
        {
            title = $"Detoured around {vetoLabel}";
            string tradeoff = BuildTradeoffClause(graph, beforePlan.Metrics, detourMetrics, state, detourPath);
            string objClause = keptObjective && activeObjectiveCoord.HasValue && graph.NodeByCoord.TryGetValue(activeObjectiveCoord.Value, out TutorMapNode? on)
                ? $" (still hits {FormatNodeShort(on)})"
                : "";
            detail = $"Rerouted around {vetoLabel}{objClause}: {tradeoff}.";
            grade = pinchCoords.Count > 0 ? TutorRouteGrade.Risky : TutorRouteGrade.GoodPivot;
        }

        return new TutorMapPathPlan
        {
            ActionKind = TutorPathActionKind.NodeVeto,
            Grade = grade,
            IsReachable = true,
            VetoWasMandatoryChokepoint = forcedThroughVeto,
            FullPath = detourPath,
            Edges = edges,
            RiskyPinchCoords = pinchCoords,
            VetoedCoords = vetoList,
            ObjectiveCoord = keptObjective ? activeObjectiveCoord : null,
            GmOptimalPath = beforePlan.FullPath,
            Metrics = detourMetrics,
            GmMetrics = beforePlan.Metrics,
            VerdictTitle = title,
            VerdictDetail = detail,
            RouteSummary = FormatRouteSummary(graph, detourPath),
        };
    }

    // =========================================================================
    //  Core Bidirectional DAG DP Solvers
    // =========================================================================

    private static List<TutorMapCoord> SolveOptimalFullPath(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> starts,
        TutorMapPlayerState state,
        IReadOnlySet<TutorMapCoord>? vetoedCoords,
        out float bestStartTotal)
    {
        bestStartTotal = float.NegativeInfinity;
        if (starts == null || starts.Count == 0) return new List<TutorMapCoord>(0);

        // First try hard-excluding vetoed coords; if no non-vetoed path exists from any start, fall back to soft penalty
        if (vetoedCoords != null && vetoedCoords.Count > 0)
        {
            List<TutorMapCoord> hardPath = SolveOptimalFullPathInternal(
                graph, starts, state, vetoedCoords, hardExcludeVetoes: true, out float hardScore);
            if (hardPath.Count > 0)
            {
                bestStartTotal = hardScore;
                return hardPath;
            }
        }

        return SolveOptimalFullPathInternal(
            graph, starts, state, vetoedCoords, hardExcludeVetoes: false, out bestStartTotal);
    }

    private static List<TutorMapCoord> SolveOptimalFullPathInternal(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> starts,
        TutorMapPlayerState state,
        IReadOnlySet<TutorMapCoord>? vetoedCoords,
        bool hardExcludeVetoes,
        out float bestStartTotal)
    {
        bestStartTotal = float.NegativeInfinity;

        // Collect forward-reachable subgraph from starts
        HashSet<TutorMapCoord> reachable = new HashSet<TutorMapCoord>();
        Queue<TutorMapCoord> q = new Queue<TutorMapCoord>(64);
        for (int i = 0; i < starts.Count; i++)
        {
            TutorMapCoord s = starts[i];
            if (!graph.NodeByCoord.ContainsKey(s)) continue;
            if (hardExcludeVetoes && vetoedCoords != null && vetoedCoords.Contains(s)) continue;
            if (reachable.Add(s)) q.Enqueue(s);
        }

        if (reachable.Count == 0) return new List<TutorMapCoord>(0);

        while (q.Count > 0)
        {
            TutorMapCoord cur = q.Dequeue();
            IReadOnlyList<TutorMapCoord> kids = graph.GetChildren(cur);
            for (int i = 0; i < kids.Count; i++)
            {
                TutorMapCoord ch = kids[i];
                if (hardExcludeVetoes && vetoedCoords != null && vetoedCoords.Contains(ch)) continue;
                if (reachable.Add(ch)) q.Enqueue(ch);
            }
        }

        // If Boss exists and is reachable, restrict to nodes that can actually reach Boss so we never pick a dead-end
        if (graph.BossCoord.HasValue && reachable.Contains(graph.BossCoord.Value))
        {
            HashSet<TutorMapCoord> canReachBoss = CollectReverseReachableWithin(graph, graph.BossCoord.Value, reachable);
            if (canReachBoss.Count > 0)
            {
                reachable = canReachBoss;
            }
        }
        else if (hardExcludeVetoes && graph.BossCoord.HasValue && !vetoedCoords!.Contains(graph.BossCoord.Value))
        {
            // Hard exclusion severed all paths to Boss -> fail so caller retries with soft penalty!
            return new List<TutorMapCoord>(0);
        }

        List<TutorMapCoord> topo = new List<TutorMapCoord>(reachable);
        topo.Sort((a, b) =>
        {
            int rc = graph.GetOrderRow(b).CompareTo(graph.GetOrderRow(a)); // descending (Boss first)
            return rc != 0 ? rc : a.Col.CompareTo(b.Col);
        });

        Dictionary<TutorMapCoord, float> bestVal = new Dictionary<TutorMapCoord, float>(topo.Count);
        Dictionary<TutorMapCoord, TutorMapCoord?> bestNext = new Dictionary<TutorMapCoord, TutorMapCoord?>(topo.Count);

        for (int i = 0; i < topo.Count; i++)
        {
            TutorMapCoord u = topo[i];
            TutorMapNode node = graph.NodeByCoord[u];
            float score = ScoreNode(node, state);
            if (vetoedCoords != null && vetoedCoords.Contains(u))
            {
                score += SoftVetoPenalty;
            }

            IReadOnlyList<TutorMapCoord> kids = graph.GetChildren(u);
            float bestChild = float.NegativeInfinity;
            TutorMapCoord? chosenChild = null;

            for (int j = 0; j < kids.Count; j++)
            {
                TutorMapCoord v = kids[j];
                if (!bestVal.TryGetValue(v, out float cv)) continue;
                float edgeBonus = ScoreEdgeSynergy(node, graph.NodeByCoord[v], state);
                float cand = DiscountPerRow * cv + edgeBonus;
                if (cand > bestChild)
                {
                    bestChild = cand;
                    chosenChild = v;
                }
            }

            bestVal[u] = score + (chosenChild.HasValue ? bestChild : 0f);
            bestNext[u] = chosenChild;
        }

        // Select best start (anchored to SpireNet entry probs/logits when solving from TravelableCoords)
        TutorMapCoord? bestStart = null;
        bool useSpireNetEntry = starts.Count > 1;
        for (int i = 0; i < starts.Count; i++)
        {
            TutorMapCoord s = starts[i];
            if (!bestVal.TryGetValue(s, out float total)) continue;
            if (useSpireNetEntry)
            {
                total += ScoreSpireNetEntryAnchor(graph, s);
            }
            if (total > bestStartTotal)
            {
                bestStartTotal = total;
                bestStart = s;
            }
        }

        if (!bestStart.HasValue) return new List<TutorMapCoord>(0);

        return ReconstructPath(bestStart.Value, bestNext, stopAt: null);
    }

    /// <summary>
    /// True reverse-reachability + forward-DP solver finding the optimal legal DAG path
    /// from any node in <paramref name="starts"/> ending exactly at <paramref name="target"/>.
    /// </summary>
    private static List<TutorMapCoord> SolveBestPathToTarget(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> starts,
        TutorMapCoord target,
        TutorMapPlayerState state,
        IReadOnlySet<TutorMapCoord>? vetoedCoords,
        out float bestTotal)
    {
        bestTotal = float.NegativeInfinity;
        if (starts == null || starts.Count == 0 || !graph.NodeByCoord.ContainsKey(target))
        {
            return new List<TutorMapCoord>(0);
        }

        // First try with hard veto exclusion (never excluding target itself)
        if (vetoedCoords != null && vetoedCoords.Count > 0)
        {
            List<TutorMapCoord> hard = SolveBestPathToTargetInternal(
                graph, starts, target, state, vetoedCoords, hardExcludeVetoes: true, out float hardScore);
            if (hard.Count > 0)
            {
                bestTotal = hardScore;
                return hard;
            }
        }

        return SolveBestPathToTargetInternal(
            graph, starts, target, state, vetoedCoords, hardExcludeVetoes: false, out bestTotal);
    }

    private static List<TutorMapCoord> SolveBestPathToTargetInternal(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> starts,
        TutorMapCoord target,
        TutorMapPlayerState state,
        IReadOnlySet<TutorMapCoord>? vetoedCoords,
        bool hardExcludeVetoes,
        out float bestTotal)
    {
        bestTotal = float.NegativeInfinity;

        // 1. Reverse BFS from target to collect all nodes that can legally reach target
        HashSet<TutorMapCoord> canReachTarget = new HashSet<TutorMapCoord> { target };
        Queue<TutorMapCoord> rq = new Queue<TutorMapCoord>(48);
        rq.Enqueue(target);

        while (rq.Count > 0)
        {
            TutorMapCoord cur = rq.Dequeue();
            IReadOnlyList<TutorMapCoord> pars = graph.GetParents(cur);
            for (int i = 0; i < pars.Count; i++)
            {
                TutorMapCoord p = pars[i];
                if (hardExcludeVetoes && vetoedCoords != null && vetoedCoords.Contains(p)) continue;
                if (canReachTarget.Add(p)) rq.Enqueue(p);
            }
        }

        // 2. Check which starts belong to canReachTarget
        List<TutorMapCoord> validStarts = new List<TutorMapCoord>(starts.Count);
        for (int i = 0; i < starts.Count; i++)
        {
            TutorMapCoord s = starts[i];
            if (canReachTarget.Contains(s))
            {
                validStarts.Add(s);
            }
        }
        if (validStarts.Count == 0) return new List<TutorMapCoord>(0);

        // 3. Forward BFS from validStarts intersected with canReachTarget -> exact diamond subgraph
        HashSet<TutorMapCoord> diamond = new HashSet<TutorMapCoord>();
        Queue<TutorMapCoord> fq = new Queue<TutorMapCoord>(48);
        for (int i = 0; i < validStarts.Count; i++)
        {
            if (diamond.Add(validStarts[i])) fq.Enqueue(validStarts[i]);
        }
        while (fq.Count > 0)
        {
            TutorMapCoord cur = fq.Dequeue();
            if (cur.Equals(target)) continue;
            IReadOnlyList<TutorMapCoord> kids = graph.GetChildren(cur);
            for (int i = 0; i < kids.Count; i++)
            {
                TutorMapCoord ch = kids[i];
                if (canReachTarget.Contains(ch) && diamond.Add(ch))
                {
                    fq.Enqueue(ch);
                }
            }
        }

        // 4. Topological DP from target downward
        List<TutorMapCoord> topo = new List<TutorMapCoord>(diamond);
        topo.Sort((a, b) =>
        {
            int rc = graph.GetOrderRow(b).CompareTo(graph.GetOrderRow(a));
            return rc != 0 ? rc : a.Col.CompareTo(b.Col);
        });

        Dictionary<TutorMapCoord, float> bestVal = new Dictionary<TutorMapCoord, float>(topo.Count);
        Dictionary<TutorMapCoord, TutorMapCoord?> bestNext = new Dictionary<TutorMapCoord, TutorMapCoord?>(topo.Count);

        for (int i = 0; i < topo.Count; i++)
        {
            TutorMapCoord u = topo[i];
            TutorMapNode node = graph.NodeByCoord[u];
            float score = ScoreNode(node, state);
            if (!u.Equals(target) && vetoedCoords != null && vetoedCoords.Contains(u))
            {
                score += SoftVetoPenalty;
            }

            if (u.Equals(target))
            {
                bestVal[u] = score;
                bestNext[u] = null;
                continue;
            }

            IReadOnlyList<TutorMapCoord> kids = graph.GetChildren(u);
            float bestChild = float.NegativeInfinity;
            TutorMapCoord? chosenChild = null;
            for (int j = 0; j < kids.Count; j++)
            {
                TutorMapCoord v = kids[j];
                if (!bestVal.TryGetValue(v, out float cv)) continue;
                float edgeBonus = ScoreEdgeSynergy(node, graph.NodeByCoord[v], state);
                float cand = DiscountPerRow * cv + edgeBonus;
                if (cand > bestChild)
                {
                    bestChild = cand;
                    chosenChild = v;
                }
            }

            if (chosenChild.HasValue)
            {
                bestVal[u] = score + bestChild;
                bestNext[u] = chosenChild;
            }
        }

        TutorMapCoord? bestStart = null;
        bool useSpireNetEntry = validStarts.Count > 1 && graph.IsTravelable(validStarts[0]);
        for (int i = 0; i < validStarts.Count; i++)
        {
            TutorMapCoord s = validStarts[i];
            if (!bestVal.TryGetValue(s, out float total)) continue;
            if (useSpireNetEntry)
            {
                total += ScoreSpireNetEntryAnchor(graph, s) * 0.65f;
            }
            if (total > bestTotal)
            {
                bestTotal = total;
                bestStart = s;
            }
        }

        if (!bestStart.HasValue) return new List<TutorMapCoord>(0);

        return ReconstructPath(bestStart.Value, bestNext, stopAt: target);
    }

    private static List<TutorMapCoord> ExtractLongestConnectedTracedChain(
        TutorMapGraph graph,
        List<TutorMapCoord> sorted,
        HashSet<TutorMapCoord> reachableFromCurrent,
        IReadOnlySet<TutorMapCoord>? vetoedCoords,
        bool requireReachableStart)
    {
        int n = sorted.Count;
        if (n == 0) return new List<TutorMapCoord>(0);

        // Precompute DAG reachability between pairs (i < j) in sorted
        int[] dpLen = new int[n];
        int[] dpPrev = new int[n];
        bool[] canStart = new bool[n];

        for (int i = 0; i < n; i++)
        {
            canStart[i] = !requireReachableStart || reachableFromCurrent.Contains(sorted[i]);
            dpLen[i] = canStart[i] ? 1 : 0;
            dpPrev[i] = -1;
        }

        for (int i = 0; i < n; i++)
        {
            if (dpLen[i] <= 0) continue;
            HashSet<TutorMapCoord> reachFromI = CollectForwardReachable(graph, new[] { sorted[i] }, vetoedCoords);
            for (int j = i + 1; j < n; j++)
            {
                if (graph.GetOrderRow(sorted[j]) <= graph.GetOrderRow(sorted[i])) continue;
                if (!reachFromI.Contains(sorted[j])) continue;
                if (dpLen[i] + 1 > dpLen[j])
                {
                    dpLen[j] = dpLen[i] + 1;
                    dpPrev[j] = i;
                }
            }
        }

        int bestEnd = -1;
        int bestLen = 0;
        for (int i = 0; i < n; i++)
        {
            if (dpLen[i] > bestLen)
            {
                bestLen = dpLen[i];
                bestEnd = i;
            }
        }

        if (bestEnd < 0 || bestLen == 0) return new List<TutorMapCoord>(0);

        List<TutorMapCoord> chain = new List<TutorMapCoord>(bestLen);
        int cur = bestEnd;
        while (cur >= 0)
        {
            chain.Add(sorted[cur]);
            cur = dpPrev[cur];
        }
        chain.Reverse();
        return chain;
    }

    // =========================================================================
    //  Scoring, Risk Detection & Grading Against GM Optimal
    // =========================================================================

    private static float ScoreNode(TutorMapNode node, TutorMapPlayerState state)
    {
        TutorMapRoomType t = node.RoomType;
        float score = t switch
        {
            TutorMapRoomType.Treasure => 1.60f,
            TutorMapRoomType.Ancient => 1.25f,
            TutorMapRoomType.RestSite => 0.95f,
            TutorMapRoomType.Shop => 0.65f,
            TutorMapRoomType.Elite => 0.70f,
            TutorMapRoomType.Unknown => 0.55f,
            TutorMapRoomType.Boss => 0.50f,
            TutorMapRoomType.Monster => 0.35f,
            _ => 0.25f,
        };

        float hp = state.HpFrac;
        float avgHp = state.EffectiveAvgHpFrac;

        if (hp < LowHpThreshold || avgHp < 0.45f)
        {
            if (t == TutorMapRoomType.RestSite) score += 3.20f;
            else if (t == TutorMapRoomType.Elite) score -= node.IsBurningElite ? 3.20f : 2.10f;
        }
        else if (hp < 0.62f)
        {
            if (t == TutorMapRoomType.RestSite) score += 1.40f;
            else if (t == TutorMapRoomType.Elite) score -= node.IsBurningElite ? 1.50f : 0.60f;
        }
        else if (hp >= 0.70f && avgHp >= 0.65f)
        {
            if (t == TutorMapRoomType.Elite) score += node.IsBurningElite ? 1.85f : 1.55f;
        }

        if (t == TutorMapRoomType.Shop)
        {
            if (state.Gold >= VeryRichGoldThreshold) score += 2.90f;
            else if (state.Gold >= RichGoldThreshold) score += 2.10f;
            else if (state.Gold < 90) score -= 0.45f;
        }

        return score;
    }

    private static float ScoreEdgeSynergy(TutorMapNode from, TutorMapNode to, TutorMapPlayerState state)
    {
        float bonus = 0f;
        if (from.RoomType == TutorMapRoomType.Elite && to.RoomType == TutorMapRoomType.RestSite)
        {
            bonus += 1.35f;
        }
        if (from.RoomType == TutorMapRoomType.Elite
            && to.RoomType == TutorMapRoomType.Elite
            && state.HpFrac < BackToBackEliteRiskHpThreshold)
        {
            bonus -= 1.65f;
        }
        if (from.RoomType == TutorMapRoomType.Shop
            && to.RoomType == TutorMapRoomType.Elite
            && state.Gold >= RichGoldThreshold)
        {
            bonus += 0.90f;
        }
        return bonus;
    }

    private static float ScoreSpireNetEntryAnchor(TutorMapGraph graph, TutorMapCoord entryCoord)
    {
        float bonus = 0f;
        if (graph.SpireNetEntryProbs != null
            && graph.SpireNetEntryProbs.TryGetValue(entryCoord, out float prob)
            && float.IsFinite(prob))
        {
            bonus += Math.Clamp(prob, 0f, 1f) * 8.5f;
        }
        if (graph.SpireNetEntryLogits != null
            && graph.SpireNetEntryLogits.TryGetValue(entryCoord, out float logit)
            && float.IsFinite(logit))
        {
            // Normalize logit relative to max travelable logit so scale stays bounded
            float maxLogit = float.NegativeInfinity;
            foreach (KeyValuePair<TutorMapCoord, float> kv in graph.SpireNetEntryLogits)
            {
                if (float.IsFinite(kv.Value) && kv.Value > maxLogit) maxLogit = kv.Value;
            }
            if (float.IsFinite(maxLogit))
            {
                float delta = Math.Clamp(logit - maxLogit, -4f, 0f);
                bonus += delta * 1.1f;
            }
        }
        return bonus;
    }

    private static float EvaluateFixedPathScore(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> path,
        TutorMapPlayerState state,
        IReadOnlySet<TutorMapCoord>? vetoedCoords)
    {
        if (path.Count == 0) return 0f;
        float total = 0f;
        float disc = 1f;
        for (int i = 0; i < path.Count; i++)
        {
            TutorMapNode node = graph.NodeByCoord[path[i]];
            float s = ScoreNode(node, state);
            if (vetoedCoords != null && vetoedCoords.Contains(path[i])) s += SoftVetoPenalty;
            total += disc * s;
            if (i + 1 < path.Count)
            {
                total += disc * ScoreEdgeSynergy(node, graph.NodeByCoord[path[i + 1]], state);
            }
            disc *= DiscountPerRow;
        }
        total += ScoreSpireNetEntryAnchor(graph, path[0]);
        return total;
    }

    private static TutorRouteMetrics ComputeMetrics(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> path,
        float totalScore)
    {
        int elitesBeforeFire = 0;
        int burningBeforeFire = 0;
        bool seenFire = false;
        int totalElites = 0;
        int burningElites = 0;
        int totalShops = 0;
        int totalFires = 0;
        int totalUnknowns = 0;
        int totalMonsters = 0;
        int firstEliteFloor = 0;
        int firstFireFloor = 0;
        int firstShopFloor = 0;

        for (int i = 0; i < path.Count; i++)
        {
            if (!graph.NodeByCoord.TryGetValue(path[i], out TutorMapNode? node)) continue;
            int fl = node.FloorNumber > 0 ? node.FloorNumber : node.Coord.Row + 1;

            switch (node.RoomType)
            {
                case TutorMapRoomType.Elite:
                    totalElites++;
                    if (firstEliteFloor == 0) firstEliteFloor = fl;
                    if (!seenFire) elitesBeforeFire++;
                    if (node.IsBurningElite)
                    {
                        burningElites++;
                        if (!seenFire) burningBeforeFire++;
                    }
                    break;
                case TutorMapRoomType.RestSite:
                    totalFires++;
                    if (!seenFire)
                    {
                        seenFire = true;
                        firstFireFloor = fl;
                    }
                    break;
                case TutorMapRoomType.Shop:
                    totalShops++;
                    if (firstShopFloor == 0) firstShopFloor = fl;
                    break;
                case TutorMapRoomType.Unknown:
                    totalUnknowns++;
                    break;
                case TutorMapRoomType.Monster:
                    totalMonsters++;
                    break;
            }
        }

        float? entryProb = null;
        float? entryLogit = null;
        if (path.Count > 0)
        {
            if (graph.SpireNetEntryProbs != null
                && graph.SpireNetEntryProbs.TryGetValue(path[0], out float p)
                && float.IsFinite(p))
            {
                entryProb = Math.Clamp(p, 0f, 1f);
            }
            if (graph.SpireNetEntryLogits != null
                && graph.SpireNetEntryLogits.TryGetValue(path[0], out float l)
                && float.IsFinite(l))
            {
                entryLogit = l;
            }
        }

        return new TutorRouteMetrics
        {
            ElitesBeforeFirstCampfire = elitesBeforeFire,
            BurningElitesBeforeFirstCampfire = burningBeforeFire,
            TotalElites = totalElites,
            BurningElites = burningElites,
            TotalShops = totalShops,
            TotalCampfires = totalFires,
            TotalUnknowns = totalUnknowns,
            TotalMonsters = totalMonsters,
            FirstEliteFloor = firstEliteFloor,
            FirstCampfireFloor = firstFireFloor,
            FirstShopFloor = firstShopFloor,
            TotalScore = totalScore,
            EntrySpireNetProb = entryProb,
            EntrySpireNetLogit = entryLogit,
        };
    }

    private static List<TutorMapCoord> DetectRiskyPinchCoords(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> path,
        TutorMapPlayerState state)
    {
        List<TutorMapCoord> risky = new List<TutorMapCoord>(4);
        HashSet<TutorMapCoord> added = new HashSet<TutorMapCoord>();

        float hp = state.HpFrac;
        bool seenCampfire = false;
        int elitesBeforeFire = 0;
        TutorMapRoomType prevType = TutorMapRoomType.Other;

        for (int i = 0; i < path.Count; i++)
        {
            if (!graph.NodeByCoord.TryGetValue(path[i], out TutorMapNode? node)) continue;

            if (node.RoomType == TutorMapRoomType.RestSite)
            {
                seenCampfire = true;
            }
            else if (node.RoomType == TutorMapRoomType.Elite)
            {
                if (!seenCampfire)
                {
                    elitesBeforeFire++;
                    bool tooManyElitesLowHp = elitesBeforeFire >= 2 && hp < RiskyEliteHpThreshold;
                    bool lowHpElite = hp < 0.42f;
                    bool burningHurt = node.IsBurningElite && hp < BurningEliteRiskHpThreshold;
                    bool firstOfMultiLowHp = false;

                    if (tooManyElitesLowHp || lowHpElite || burningHurt)
                    {
                        if (added.Add(node.Coord)) risky.Add(node.Coord);
                    }
                    else if (hp < RiskyEliteHpThreshold && elitesBeforeFire == 1)
                    {
                        // Check if a second Elite also appears before the first Campfire — if so, flag both!
                        firstOfMultiLowHp = HasAnotherEliteBeforeCampfire(graph, path, i + 1);
                        if (firstOfMultiLowHp && added.Add(node.Coord))
                        {
                            risky.Add(node.Coord);
                        }
                    }
                }
                else if (prevType == TutorMapRoomType.Elite && hp < BackToBackEliteRiskHpThreshold)
                {
                    if (added.Add(node.Coord)) risky.Add(node.Coord);
                }
            }

            prevType = node.RoomType;
        }

        return risky;
    }

    private static bool HasAnotherEliteBeforeCampfire(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> path,
        int startIdx)
    {
        for (int i = startIdx; i < path.Count; i++)
        {
            if (!graph.NodeByCoord.TryGetValue(path[i], out TutorMapNode? n)) continue;
            if (n.RoomType == TutorMapRoomType.RestSite) return false;
            if (n.RoomType == TutorMapRoomType.Elite) return true;
        }
        return false;
    }

    private static TutorRouteGrade GradeRouteAgainstGm(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> path,
        TutorRouteMetrics m,
        IReadOnlyList<TutorMapCoord> gmPath,
        TutorRouteMetrics gm,
        TutorMapPlayerState state,
        IReadOnlyList<TutorMapCoord> pinchCoords,
        out string verdictTitle,
        out string verdictDetail,
        TutorPathActionKind actionKind,
        bool wasDrawnTopDown,
        TutorMapCoord? objectiveCoord)
    {
        bool sameEntry = path.Count > 0 && gmPath.Count > 0 && path[0].Equals(gmPath[0]);
        bool sameFullPath = PathsEqual(path, gmPath);
        float scoreDelta = m.TotalScore - gm.TotalScore;

        bool lowHpMultiElite = m.ElitesBeforeFirstCampfire >= 2 && state.HpFrac < RiskyEliteHpThreshold;
        bool burningRisk = m.BurningElitesBeforeFirstCampfire >= 1 && state.HpFrac < BurningEliteRiskHpThreshold;
        bool criticalHpElite = m.ElitesBeforeFirstCampfire >= 1 && state.HpFrac < 0.42f;
        bool severeSpireNetDrop = !sameEntry
            && m.EntrySpireNetProb.HasValue
            && gm.EntrySpireNetProb.HasValue
            && (gm.EntrySpireNetProb.Value - m.EntrySpireNetProb.Value) >= 0.38f;

        bool missedShopRich = state.Gold >= 200 && m.TotalShops == 0 && gm.TotalShops > 0;

        string modeTag = actionKind == TutorPathActionKind.CircleObjective && objectiveCoord.HasValue && graph.NodeByCoord.TryGetValue(objectiveCoord.Value, out TutorMapNode? objNode)
            ? $"Backprop via {FormatNodeShort(objNode)}"
            : (wasDrawnTopDown ? "Backprop route" : "Route");

        // 1. Risky route
        if (lowHpMultiElite || burningRisk || criticalHpElite || pinchCoords.Count > 0 || (severeSpireNetDrop && scoreDelta < -2.0f))
        {
            verdictTitle = wasDrawnTopDown || actionKind == TutorPathActionKind.CircleObjective
                ? "Risky backprop"
                : "Risky route";

            List<string> reasons = new List<string>(3);
            if (lowHpMultiElite)
            {
                reasons.Add($"{m.ElitesBeforeFirstCampfire} Elites before Campfire at {state.HpPctInt}% HP");
            }
            else if (burningRisk)
            {
                reasons.Add($"Burning Elite before Campfire at {state.HpPctInt}% HP");
            }
            else if (criticalHpElite)
            {
                reasons.Add($"Early Elite at {state.HpPctInt}% HP with no Campfire first");
            }
            else if (pinchCoords.Count > 0)
            {
                reasons.Add($"Dangerous Elite pinch on {FormatFloorList(graph, pinchCoords)} at {state.HpPctInt}% HP");
            }

            if (missedShopRich)
            {
                reasons.Add($"skips Shop while holding {state.Gold}g");
            }

            string gmHint = BuildGmComparisonTail(graph, gmPath, gm, m, sameEntry);
            verdictDetail = $"{string.Join("; ", reasons)}.{gmHint}";
            return TutorRouteGrade.Risky;
        }

        // 2. Matches GM Optimal closely
        if (sameFullPath || (sameEntry && scoreDelta >= -1.0f && !missedShopRich))
        {
            verdictTitle = sameFullPath ? "GM Optimal match" : "Strong route";
            string entryClause = FormatEntryProbClause(graph, path[0], m.EntrySpireNetProb);
            verdictDetail = $"{modeTag} aligns with GM — {entryClause}{FormatStatsClause(m)}.";
            return sameFullPath ? TutorRouteGrade.GmOptimal : TutorRouteGrade.Strong;
        }

        // 3. Strong alternative (high score, close SpireNet entry, no major misses)
        bool closeEntryProb = sameEntry
            || !m.EntrySpireNetProb.HasValue
            || !gm.EntrySpireNetProb.HasValue
            || (gm.EntrySpireNetProb.Value - m.EntrySpireNetProb.Value) <= 0.22f;

        if (scoreDelta >= -1.8f && closeEntryProb && !missedShopRich)
        {
            verdictTitle = "Strong route";
            string tradeoff = BuildTradeoffClause(graph, gm, m, state, path);
            verdictDetail = $"{modeTag}: {tradeoff}.";
            return TutorRouteGrade.Strong;
        }

        // 4. Good Pivot (intentional divergence with clear tradeoff)
        verdictTitle = "Good pivot";
        string pivotTradeoff = BuildTradeoffClause(graph, gm, m, state, path);
        string extra = missedShopRich ? $" Note: skips Shop with {state.Gold}g." : "";
        string gmTail = BuildGmComparisonTail(graph, gmPath, gm, m, sameEntry);
        verdictDetail = $"{modeTag}: {pivotTradeoff}.{extra}{gmTail}";
        return TutorRouteGrade.GoodPivot;
    }

    // =========================================================================
    //  Visual Edge Classification & Formatting Helpers
    // =========================================================================

    private static List<TutorPathEdge> ClassifyEdges(
        IReadOnlyList<TutorMapCoord> fullPath,
        int lowerAutoCount,
        int upperAutoStartIdx,
        IReadOnlyList<TutorMapCoord> pinchCoords)
    {
        int edgeCount = Math.Max(0, fullPath.Count - 1);
        List<TutorPathEdge> edges = new List<TutorPathEdge>(edgeCount);
        HashSet<TutorMapCoord>? pinchSet = pinchCoords.Count > 0 ? new HashSet<TutorMapCoord>(pinchCoords) : null;

        for (int i = 0; i < edgeCount; i++)
        {
            TutorMapCoord from = fullPath[i];
            TutorMapCoord to = fullPath[i + 1];

            TutorPathSegmentKind kind;
            if (pinchSet != null && pinchSet.Contains(to))
            {
                kind = TutorPathSegmentKind.RiskyPinch;
            }
            else if (i < lowerAutoCount || i >= upperAutoStartIdx)
            {
                kind = TutorPathSegmentKind.AutoCompletedBackprop;
            }
            else
            {
                kind = TutorPathSegmentKind.PrimaryGold;
            }

            edges.Add(new TutorPathEdge
            {
                From = from,
                To = to,
                Kind = kind,
            });
        }

        return edges;
    }

    private static TutorMapCoord? FindNearestReachableAlternative(
        TutorMapGraph graph,
        TutorMapCoord targetCoord,
        IReadOnlySet<TutorMapCoord>? vetoedCoords)
    {
        HashSet<TutorMapCoord> reachable = CollectForwardReachable(graph, graph.TravelableCoords, vetoedCoords);
        if (reachable.Count == 0) return null;

        TutorMapNode? targetNode = graph.NodeByCoord.TryGetValue(targetCoord, out TutorMapNode? tn) ? tn : null;
        int targetOrderRow = graph.GetOrderRow(targetCoord);

        TutorMapCoord? best = null;
        float bestDist = float.MaxValue;

        foreach (TutorMapCoord c in reachable)
        {
            if (c.Equals(targetCoord)) continue;
            if (!graph.NodeByCoord.TryGetValue(c, out TutorMapNode? cand)) continue;
            if (cand.RoomType == TutorMapRoomType.Boss && targetNode?.RoomType != TutorMapRoomType.Boss) continue;

            float dRow = MathF.Abs(graph.GetOrderRow(c) - targetOrderRow);
            float dCol = MathF.Abs(c.Col - targetCoord.Col);
            float dist = dRow * 1.6f + dCol;

            // Strongly prefer same room type (e.g. nearest legal Elite or Shop)
            if (targetNode != null && cand.RoomType == targetNode.RoomType)
            {
                dist -= 6.0f;
            }

            if (dist < bestDist)
            {
                bestDist = dist;
                best = c;
            }
        }

        return best;
    }

    private static HashSet<TutorMapCoord> CollectForwardReachable(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> starts,
        IReadOnlySet<TutorMapCoord>? vetoedCoords)
    {
        HashSet<TutorMapCoord> visited = new HashSet<TutorMapCoord>();
        Queue<TutorMapCoord> q = new Queue<TutorMapCoord>(64);
        for (int i = 0; i < starts.Count; i++)
        {
            TutorMapCoord s = starts[i];
            if (!graph.NodeByCoord.ContainsKey(s)) continue;
            if (vetoedCoords != null && vetoedCoords.Contains(s)) continue;
            if (visited.Add(s)) q.Enqueue(s);
        }
        while (q.Count > 0)
        {
            TutorMapCoord cur = q.Dequeue();
            IReadOnlyList<TutorMapCoord> kids = graph.GetChildren(cur);
            for (int i = 0; i < kids.Count; i++)
            {
                TutorMapCoord ch = kids[i];
                if (vetoedCoords != null && vetoedCoords.Contains(ch)) continue;
                if (visited.Add(ch)) q.Enqueue(ch);
            }
        }
        return visited;
    }

    private static HashSet<TutorMapCoord> CollectReverseReachableWithin(
        TutorMapGraph graph,
        TutorMapCoord sink,
        HashSet<TutorMapCoord> allowed)
    {
        HashSet<TutorMapCoord> res = new HashSet<TutorMapCoord>();
        if (!allowed.Contains(sink)) return res;
        Queue<TutorMapCoord> q = new Queue<TutorMapCoord>(64);
        res.Add(sink);
        q.Enqueue(sink);
        while (q.Count > 0)
        {
            TutorMapCoord cur = q.Dequeue();
            IReadOnlyList<TutorMapCoord> pars = graph.GetParents(cur);
            for (int i = 0; i < pars.Count; i++)
            {
                TutorMapCoord p = pars[i];
                if (allowed.Contains(p) && res.Add(p)) q.Enqueue(p);
            }
        }
        return res;
    }

    private static List<TutorMapCoord> ReconstructPath(
        TutorMapCoord start,
        Dictionary<TutorMapCoord, TutorMapCoord?> bestNext,
        TutorMapCoord? stopAt)
    {
        List<TutorMapCoord> path = new List<TutorMapCoord>(18);
        HashSet<TutorMapCoord> seen = new HashSet<TutorMapCoord>();
        TutorMapCoord? cursor = start;
        int guard = 0;
        while (cursor.HasValue && guard++ < 48 && seen.Add(cursor.Value))
        {
            path.Add(cursor.Value);
            if (stopAt.HasValue && cursor.Value.Equals(stopAt.Value)) break;
            if (!bestNext.TryGetValue(cursor.Value, out cursor)) break;
        }
        return path;
    }

    private static string BuildTradeoffClause(
        TutorMapGraph graph,
        TutorRouteMetrics baseline,
        TutorRouteMetrics candidate,
        TutorMapPlayerState state,
        IReadOnlyList<TutorMapCoord> candidatePath)
    {
        List<string> parts = new List<string>(4);

        if (candidate.EntrySpireNetProb.HasValue)
        {
            int pct = (int)MathF.Round(candidate.EntrySpireNetProb.Value * 100f);
            parts.Add($"entry {pct}% SpireNet");
        }

        int dElites = candidate.TotalElites - baseline.TotalElites;
        int dFires = candidate.TotalCampfires - baseline.TotalCampfires;
        int dShops = candidate.TotalShops - baseline.TotalShops;

        if (dElites != 0) parts.Add($"{(dElites > 0 ? "+" : "")}{dElites} Elite{(Math.Abs(dElites) == 1 ? "" : "s")}");
        if (dFires != 0) parts.Add($"{(dFires > 0 ? "+" : "")}{dFires} Campfire{(Math.Abs(dFires) == 1 ? "" : "s")}");
        if (dShops != 0) parts.Add($"{(dShops > 0 ? "+" : "")}{dShops} Shop{(Math.Abs(dShops) == 1 ? "" : "s")}");

        if (candidate.FirstCampfireFloor > 0
            && state.HpFrac < 0.65f
            && (baseline.FirstCampfireFloor == 0 || candidate.FirstCampfireFloor < baseline.FirstCampfireFloor))
        {
            parts.Add($"earlier F{candidate.FirstCampfireFloor} Campfire at {state.HpPctInt}% HP");
        }
        else if (candidate.FirstShopFloor > 0 && state.Gold >= RichGoldThreshold && baseline.TotalShops == 0)
        {
            parts.Add($"hits F{candidate.FirstShopFloor} Shop with {state.Gold}g");
        }

        if (parts.Count == 0)
        {
            return FormatStatsClause(candidate);
        }

        return string.Join(", ", parts);
    }

    private static string BuildGmComparisonTail(
        TutorMapGraph graph,
        IReadOnlyList<TutorMapCoord> gmPath,
        TutorRouteMetrics gm,
        TutorRouteMetrics cand,
        bool sameEntry)
    {
        if (gmPath.Count == 0) return "";
        if (sameEntry)
        {
            if (gm.FirstCampfireFloor > 0 && (cand.FirstCampfireFloor == 0 || gm.FirstCampfireFloor < cand.FirstCampfireFloor))
            {
                return $" GM pivots to F{gm.FirstCampfireFloor} Campfire.";
            }
            return "";
        }

        TutorMapNode gmEntry = graph.NodeByCoord[gmPath[0]];
        string probStr = gm.EntrySpireNetProb.HasValue
            ? $" ({(int)MathF.Round(gm.EntrySpireNetProb.Value * 100f)}%)"
            : "";
        return $" GM prefers {FormatNodeShort(gmEntry)}{probStr}.";
    }

    private static string FormatEntryProbClause(TutorMapGraph graph, TutorMapCoord entryCoord, float? entryProb)
    {
        string entry = graph.NodeByCoord.TryGetValue(entryCoord, out TutorMapNode? n) ? FormatNodeShort(n) : "start";
        if (entryProb.HasValue)
        {
            int pct = (int)MathF.Round(entryProb.Value * 100f);
            return $"{entry} ({pct}% SpireNet) · ";
        }
        return $"{entry} · ";
    }

    private static string FormatStatsClause(TutorRouteMetrics m)
    {
        List<string> parts = new List<string>(3);
        parts.Add($"{m.TotalElites} Elite{(m.TotalElites == 1 ? "" : "s")}");
        parts.Add($"{m.TotalCampfires} Campfire{(m.TotalCampfires == 1 ? "" : "s")}");
        if (m.TotalShops > 0)
        {
            parts.Add(m.FirstShopFloor > 0
                ? $"{m.TotalShops} Shop{(m.TotalShops == 1 ? "" : "s")} (F{m.FirstShopFloor})"
                : $"{m.TotalShops} Shop{(m.TotalShops == 1 ? "" : "s")}");
        }
        return string.Join(", ", parts);
    }

    public static string FormatNodeShort(TutorMapNode node)
    {
        if (node.RoomType == TutorMapRoomType.Boss) return "Boss";
        int fl = node.FloorNumber > 0 ? node.FloorNumber : node.Coord.Row + 1;
        string room = node.RoomType switch
        {
            TutorMapRoomType.Elite => node.IsBurningElite ? "Burning Elite" : "Elite",
            TutorMapRoomType.RestSite => "Campfire",
            TutorMapRoomType.Shop => "Shop",
            TutorMapRoomType.Treasure => "Chest",
            TutorMapRoomType.Unknown => "Event",
            TutorMapRoomType.Monster => "Fight",
            TutorMapRoomType.Ancient => "Ancient",
            _ => "Node",
        };
        return string.Create(CultureInfo.InvariantCulture, $"F{fl} {room}");
    }

    private static string FormatFloorList(TutorMapGraph graph, IReadOnlyList<TutorMapCoord> coords)
    {
        StringBuilder sb = new StringBuilder(24);
        for (int i = 0; i < coords.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            if (graph.NodeByCoord.TryGetValue(coords[i], out TutorMapNode? n))
            {
                int fl = n.FloorNumber > 0 ? n.FloorNumber : n.Coord.Row + 1;
                sb.Append('F').Append(fl);
            }
        }
        return sb.ToString();
    }

    private static string FormatRouteSummary(TutorMapGraph graph, IReadOnlyList<TutorMapCoord> path)
    {
        if (path.Count == 0) return "";
        List<string> highlights = new List<string>(6);
        for (int i = 0; i < path.Count; i++)
        {
            if (!graph.NodeByCoord.TryGetValue(path[i], out TutorMapNode? n)) continue;
            bool isKey = i == 0
                || i == path.Count - 1
                || n.RoomType == TutorMapRoomType.Elite
                || n.RoomType == TutorMapRoomType.RestSite
                || n.RoomType == TutorMapRoomType.Shop
                || n.RoomType == TutorMapRoomType.Boss;
            if (!isKey) continue;
            highlights.Add(FormatNodeShort(n));
            if (highlights.Count >= 5 && i < path.Count - 1)
            {
                if (graph.NodeByCoord.TryGetValue(path[path.Count - 1], out TutorMapNode? last))
                {
                    highlights.Add(FormatNodeShort(last));
                }
                break;
            }
        }
        return string.Join(" → ", highlights);
    }

    private static TutorMapPathPlan BuildEmptyUnreachablePlan(
        TutorPathActionKind kind,
        List<TutorMapCoord> vetoes,
        string detail,
        TutorMapCoord? objectiveCoord = null)
    {
        return new TutorMapPathPlan
        {
            ActionKind = kind,
            Grade = TutorRouteGrade.Unreachable,
            IsReachable = false,
            VetoedCoords = vetoes,
            ObjectiveCoord = objectiveCoord,
            VerdictTitle = "Unreachable from current node",
            VerdictDetail = detail,
        };
    }

    private static List<TutorMapCoord> CopyVetoes(IReadOnlySet<TutorMapCoord>? vetoes)
    {
        if (vetoes == null || vetoes.Count == 0) return new List<TutorMapCoord>(0);
        List<TutorMapCoord> list = new List<TutorMapCoord>(vetoes.Count);
        foreach (TutorMapCoord c in vetoes) list.Add(c);
        list.Sort((a, b) => a.Row != b.Row ? a.Row.CompareTo(b.Row) : a.Col.CompareTo(b.Col));
        return list;
    }

    private static HashSet<TutorMapCoord>? BuildEffectiveVetoesExcluding(
        IReadOnlySet<TutorMapCoord>? vetoes,
        TutorMapCoord exclude)
    {
        if (vetoes == null || vetoes.Count == 0) return null;
        HashSet<TutorMapCoord> copy = new HashSet<TutorMapCoord>(vetoes);
        copy.Remove(exclude);
        return copy.Count > 0 ? copy : null;
    }

    private static HashSet<TutorMapCoord>? BuildEffectiveVetoesExcludingMany(
        IReadOnlySet<TutorMapCoord>? vetoes,
        IReadOnlyList<TutorMapCoord> excludes)
    {
        if (vetoes == null || vetoes.Count == 0) return null;
        HashSet<TutorMapCoord> copy = new HashSet<TutorMapCoord>(vetoes);
        for (int i = 0; i < excludes.Count; i++) copy.Remove(excludes[i]);
        return copy.Count > 0 ? copy : null;
    }

    private static bool PathContainsCoord(IReadOnlyList<TutorMapCoord> path, TutorMapCoord coord)
    {
        for (int i = 0; i < path.Count; i++)
        {
            if (path[i].Equals(coord)) return true;
        }
        return false;
    }

    private static bool PathsEqual(IReadOnlyList<TutorMapCoord> a, IReadOnlyList<TutorMapCoord> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!a[i].Equals(b[i])) return false;
        }
        return true;
    }

    // =========================================================================
    //  5. Multi-Line Head-to-Head Path Comparison (✏✏ 2+ Candidate Routes)
    // =========================================================================

    /// <summary>
    /// Returns true when two full-Act paths share the same entry node and &gt;= 85% of their nodes
    /// (prevents accidental double-tracing of the same branch from registering as two competing candidates).
    /// </summary>
    public static bool ArePathsSubstantiallySame(
        IReadOnlyList<TutorMapCoord> a,
        IReadOnlyList<TutorMapCoord> b)
    {
        if (a == null || b == null || a.Count == 0 || b.Count == 0) return false;
        if (PathsEqual(a, b)) return true;
        if (!a[0].Equals(b[0])) return false;

        HashSet<TutorMapCoord> setA = new HashSet<TutorMapCoord>(a);
        int shared = 0;
        for (int i = 0; i < b.Count; i++)
        {
            if (setA.Contains(b[i])) shared++;
        }
        int denom = Math.Max(a.Count, b.Count);
        return (float)shared / denom >= 0.85f;
    }

    /// <summary>
    /// Compares 2+ candidate routes drawn by the player head-to-head, ranking them by composite
    /// Act utility (SpireNet entry anchoring + DAG value - low-HP Elite risk penalties) and
    /// producing a crisp, concrete comparative explanation of which path wins and WHY.
    /// </summary>
    public static TutorCandidateComparison CompareCandidateRoutes(
        TutorMapGraph graph,
        TutorMapPlayerState state,
        IReadOnlyList<TutorMapPathPlan> candidates)
    {
        if (candidates == null || candidates.Count == 0)
        {
            return new TutorCandidateComparison
            {
                VerdictTitle = "No candidate routes",
                VerdictDetail = "Draw two or more routes on the map to compare them head-to-head.",
            };
        }

        int n = candidates.Count;
        float[] utilities = new float[n];
        int[] indices = new int[n];

        for (int i = 0; i < n; i++)
        {
            indices[i] = i;
            utilities[i] = ComputeComparisonUtility(candidates[i], state);
        }

        // Stable descending sort by composite utility (tie-break: fewer risky pinches, then earlier drawn)
        Array.Sort(indices, (ia, ib) =>
        {
            int cmp = utilities[ib].CompareTo(utilities[ia]);
            if (cmp != 0) return cmp;
            int rCmp = candidates[ia].RiskyPinchCoords.Count.CompareTo(candidates[ib].RiskyPinchCoords.Count);
            return rCmp != 0 ? rCmp : ia.CompareTo(ib);
        });

        int winnerIdx = indices[0];
        TutorMapPathPlan winner = candidates[winnerIdx];
        int winnerNum = winnerIdx + 1;

        if (!winner.IsReachable)
        {
            return new TutorCandidateComparison
            {
                Candidates = candidates,
                RankedCandidateIndices = indices,
                WinnerIndex = winnerIdx,
                VerdictTitle = "None of these paths are reachable",
                VerdictDetail = "None of your drawn routes connect to your current floor.",
            };
        }

        if (n == 1)
        {
            return new TutorCandidateComparison
            {
                Candidates = candidates,
                RankedCandidateIndices = indices,
                WinnerIndex = winnerIdx,
                VerdictTitle = winner.VerdictTitle,
                VerdictDetail = winner.VerdictDetail,
            };
        }

        int runnerUpIdx = indices[1];
        TutorMapPathPlan runnerUp = candidates[runnerUpIdx];
        int runnerUpNum = runnerUpIdx + 1;

        string title;
        string detail;

        if (!runnerUp.IsReachable)
        {
            title = $"Path {winnerNum} wins";
            detail = $"Path {winnerNum} is legally reachable ({FormatStatsClause(winner.Metrics)}); Path {runnerUpNum} isn't connected to your current node.";
        }
        else
        {
            float utilDiff = utilities[winnerIdx] - utilities[runnerUpIdx];
            bool closeRace = utilDiff < 1.15f && winner.RiskyPinchCoords.Count == runnerUp.RiskyPinchCoords.Count;

            string edgeTag = BuildComparisonEdgeTag(winner, runnerUp, utilDiff);
            title = closeRace
                ? $"Path {winnerNum} edges out Path {runnerUpNum}"
                : $"Path {winnerNum} wins";

            string winReasons = BuildWinnerAdvantageSummary(graph, winner, runnerUp, state);
            string loseReason = BuildRunnerUpWeaknessSummary(runnerUp, winner, state, runnerUpNum);

            detail = string.IsNullOrEmpty(loseReason)
                ? $"Path {winnerNum} wins{edgeTag}: {winReasons}."
                : $"Path {winnerNum} wins{edgeTag}: {winReasons}; {loseReason}.";
        }

        return new TutorCandidateComparison
        {
            Candidates = candidates,
            RankedCandidateIndices = indices,
            WinnerIndex = winnerIdx,
            VerdictTitle = title,
            VerdictDetail = detail,
        };
    }

    private static float ComputeComparisonUtility(TutorMapPathPlan plan, TutorMapPlayerState state)
    {
        if (plan == null || !plan.IsReachable || plan.FullPath.Count == 0)
        {
            return float.NegativeInfinity;
        }

        float util = plan.Metrics.TotalScore;

        // Heavily penalize dangerous low-HP Elite gauntlets so safe lines clearly beat throws!
        if (plan.RiskyPinchCoords.Count > 0)
        {
            util -= 4.5f + 2.5f * plan.RiskyPinchCoords.Count;
        }
        if (plan.Metrics.ElitesBeforeFirstCampfire >= 2 && state.HpFrac < RiskyEliteHpThreshold)
        {
            util -= 4.5f;
        }
        if (plan.Metrics.BurningElitesBeforeFirstCampfire >= 1 && state.HpFrac < BurningEliteRiskHpThreshold)
        {
            util -= 3.5f;
        }
        if (plan.Grade == TutorRouteGrade.Risky)
        {
            util -= 2.0f;
        }

        // Reward hitting a Shop when holding substantial gold
        if (state.Gold >= 200 && plan.Metrics.TotalShops > 0)
        {
            util += 1.6f;
        }

        return util;
    }

    private static string BuildComparisonEdgeTag(TutorMapPathPlan winner, TutorMapPathPlan runnerUp, float utilDiff)
    {
        if (winner.Metrics.EntrySpireNetProb.HasValue && runnerUp.Metrics.EntrySpireNetProb.HasValue)
        {
            int deltaPct = (int)MathF.Round((winner.Metrics.EntrySpireNetProb.Value - runnerUp.Metrics.EntrySpireNetProb.Value) * 100f);
            if (deltaPct >= 4)
            {
                return $" (+{deltaPct}% SpireNet)";
            }
        }
        int scorePct = Math.Clamp((int)MathF.Round(utilDiff * 4.5f), 2, 40);
        return $" (+{scorePct}% route score)";
    }

    private static string BuildWinnerAdvantageSummary(
        TutorMapGraph graph,
        TutorMapPathPlan winner,
        TutorMapPathPlan runnerUp,
        TutorMapPlayerState state)
    {
        List<string> pros = new List<string>(3);
        TutorRouteMetrics wm = winner.Metrics;
        TutorRouteMetrics rm = runnerUp.Metrics;

        if (wm.TotalShops > rm.TotalShops && state.Gold >= RichGoldThreshold && wm.FirstShopFloor > 0)
        {
            pros.Add($"hits F{wm.FirstShopFloor} Shop ({state.Gold}g)");
        }
        if (state.HpFrac < 0.65f
            && wm.FirstCampfireFloor > 0
            && (rm.FirstCampfireFloor == 0 || wm.FirstCampfireFloor < rm.FirstCampfireFloor))
        {
            pros.Add($"earlier F{wm.FirstCampfireFloor} Campfire");
        }
        else if (wm.TotalCampfires > rm.TotalCampfires && state.HpFrac < 0.70f)
        {
            pros.Add($"+{wm.TotalCampfires - rm.TotalCampfires} Campfire");
        }

        if (wm.TotalElites > rm.TotalElites && state.HpFrac >= 0.60f && winner.RiskyPinchCoords.Count == 0)
        {
            pros.Add($"{wm.TotalElites} Elite{(wm.TotalElites == 1 ? "" : "s")} while healthy ({state.HpPctInt}% HP)");
        }
        else if (wm.TotalCampfires > 0 && wm.ElitesBeforeFirstCampfire < rm.ElitesBeforeFirstCampfire && state.HpFrac < 0.65f)
        {
            pros.Add("rests before heavy Elites");
        }

        if (pros.Count == 0)
        {
            pros.Add(FormatStatsClause(wm));
        }

        return string.Join(" + ", pros);
    }

    private static string BuildRunnerUpWeaknessSummary(
        TutorMapPathPlan runnerUp,
        TutorMapPathPlan winner,
        TutorMapPlayerState state,
        int runnerUpNum)
    {
        TutorRouteMetrics rm = runnerUp.Metrics;
        if (rm.ElitesBeforeFirstCampfire >= 2 && state.HpFrac < RiskyEliteHpThreshold)
        {
            return $"Path {runnerUpNum} forces {rm.ElitesBeforeFirstCampfire} Elites before Campfire at {state.HpPctInt}% HP";
        }
        if (rm.BurningElitesBeforeFirstCampfire >= 1 && state.HpFrac < BurningEliteRiskHpThreshold)
        {
            return $"Path {runnerUpNum} runs into a Burning Elite before Campfire at {state.HpPctInt}% HP";
        }
        if (runnerUp.RiskyPinchCoords.Count > winner.RiskyPinchCoords.Count)
        {
            return $"Path {runnerUpNum} takes a riskier Elite line at {state.HpPctInt}% HP";
        }
        if (state.Gold >= 200 && rm.TotalShops == 0 && winner.Metrics.TotalShops > 0)
        {
            return $"Path {runnerUpNum} skips Shop while holding {state.Gold}g";
        }
        if (rm.TotalElites < winner.Metrics.TotalElites && state.HpFrac >= 0.70f)
        {
            return $"Path {runnerUpNum} leaves {winner.Metrics.TotalElites - rm.TotalElites} Elite{(winner.Metrics.TotalElites - rm.TotalElites == 1 ? "" : "s")} on the table";
        }
        return $"Path {runnerUpNum} has {FormatStatsClause(rm)}";
    }

    // =========================================================================
    //  6. Step-by-Step "I'm Stuck!" Helper (? Gesture or [Space] / Guide Me)
    // =========================================================================

    /// <summary>
    /// Progressively reveals the GM Optimal route one hop at a time:
    ///   - <paramref name="stepCount"/> = 1: highlights ONLY the next travelable node with a crisp 1-line reason.
    ///   - <paramref name="stepCount"/> = k: extends the Tutor Gold chalk line to hop k (with a ring on hop k).
    ///   - <paramref name="stepCount"/> &gt;= FullPath.Count: reveals the complete GM route to the Act Boss.
    /// </summary>
    public static TutorMapPathPlan BuildGuidedStepPlan(
        TutorMapGraph graph,
        TutorMapPlayerState state,
        int stepCount,
        IReadOnlySet<TutorMapCoord>? vetoedCoords = null)
    {
        TutorMapPathPlan fullGm = SolveGmOptimalPath(graph, state, vetoedCoords);
        if (!fullGm.IsReachable || fullGm.FullPath.Count == 0)
        {
            return fullGm;
        }

        int totalSteps = fullGm.FullPath.Count;
        int revealed = Math.Clamp(stepCount, 1, totalSteps);
        List<TutorMapCoord> visiblePath = new List<TutorMapCoord>(revealed);
        for (int i = 0; i < revealed; i++)
        {
            visiblePath.Add(fullGm.FullPath[i]);
        }

        TutorMapCoord latestCoord = visiblePath[revealed - 1];
        TutorMapNode latestNode = graph.NodeByCoord[latestCoord];

        // Keep only risky pinches that fall inside the revealed prefix
        List<TutorMapCoord> visiblePinches = new List<TutorMapCoord>(fullGm.RiskyPinchCoords.Count);
        for (int i = 0; i < fullGm.RiskyPinchCoords.Count; i++)
        {
            if (PathContainsCoord(visiblePath, fullGm.RiskyPinchCoords[i]))
            {
                visiblePinches.Add(fullGm.RiskyPinchCoords[i]);
            }
        }

        List<TutorPathEdge> visibleEdges = ClassifyEdges(
            visiblePath,
            lowerAutoCount: 0,
            upperAutoStartIdx: visiblePath.Count,
            visiblePinches);

        string title;
        string detail;

        if (revealed == 1)
        {
            title = $"Go here next: {FormatNodeShort(latestNode)}";
            string entryProb = fullGm.Metrics.EntrySpireNetProb.HasValue
                ? $" ({(int)MathF.Round(fullGm.Metrics.EntrySpireNetProb.Value * 100f)}% SpireNet)"
                : "";
            detail = $"{FormatNodeShort(latestNode)}{entryProb} keeps the {FormatStatsClause(fullGm.Metrics)} line open. Press [Space] for next hop.";
        }
        else if (revealed < totalSteps)
        {
            title = $"Step {revealed}/{totalSteps}: Next → {FormatNodeShort(latestNode)}";
            detail = BuildStepHopReason(latestNode, fullGm.Metrics, state) + " Press [Space] to extend.";
        }
        else
        {
            title = "Full GM Route to Boss";
            detail = fullGm.VerdictDetail;
        }

        return new TutorMapPathPlan
        {
            ActionKind = TutorPathActionKind.GuidedStep,
            Grade = visiblePinches.Count > 0 ? TutorRouteGrade.Risky : TutorRouteGrade.GmOptimal,
            IsReachable = true,
            FullPath = visiblePath,
            Edges = visibleEdges,
            RiskyPinchCoords = visiblePinches,
            VetoedCoords = fullGm.VetoedCoords,
            ObjectiveCoord = latestCoord,
            GmOptimalPath = fullGm.FullPath,
            Metrics = fullGm.Metrics,
            GmMetrics = fullGm.Metrics,
            GuidedStepIndex = revealed,
            GuidedTotalSteps = totalSteps,
            VerdictTitle = title,
            VerdictDetail = detail,
            RouteSummary = FormatRouteSummary(graph, visiblePath),
        };
    }

    private static string BuildStepHopReason(TutorMapNode node, TutorRouteMetrics fullMetrics, TutorMapPlayerState state)
    {
        string label = FormatNodeShort(node);
        return node.RoomType switch
        {
            TutorMapRoomType.RestSite => state.HpFrac < 0.62f
                ? $"{label} gives crucial recovery at {state.HpPctInt}% HP before tougher fights."
                : $"{label} lets you Smith a key upgrade while healthy ({state.HpPctInt}% HP).",
            TutorMapRoomType.Elite => node.IsBurningElite
                ? $"{label} pushes relic/key value — verify potions & HP ({state.HpPctInt}% HP)."
                : (fullMetrics.FirstCampfireFloor > node.FloorNumber
                    ? $"{label} farms relic value with F{fullMetrics.FirstCampfireFloor} Campfire ahead."
                    : $"{label} builds relic power before the Act Boss."),
            TutorMapRoomType.Shop => state.Gold >= RichGoldThreshold
                ? $"{label} converts your {state.Gold}g into card removes, potions, or relics."
                : $"{label} keeps the cleanest upper branch connected.",
            TutorMapRoomType.Treasure => $"{label} secures a free relic on the way up.",
            TutorMapRoomType.Unknown => $"{label} keeps high-value upper nodes connected.",
            TutorMapRoomType.Boss => "Act Boss — full optimal path locked in.",
            _ => $"{label} builds card rewards & gold while keeping your upper line open.",
        };
    }
}

/// <summary>
/// Pure-C# (zero Godot/MegaCrit dependencies) forgiving geometric detector for a handwritten
/// question mark (<c>?</c>) drawn on the map ("I'm stuck — guide me!").
/// Supports both 1-stroke (<c>?</c> hook+stem without dot) and 2-stroke (<c>?</c> hook+stem + dot),
/// while strictly rejecting closed circles and straight upward/downward route lines.
/// Coordinates are in screen/local space where <c>+Y</c> points downward.
/// </summary>
public static class TutorQuestionMarkDetector
{
    public static bool IsQuestionMark(IReadOnlyList<IReadOnlyList<(float X, float Y)>>? strokes)
    {
        if (strokes == null || strokes.Count == 0 || strokes.Count > 2)
        {
            return false;
        }

        if (strokes.Count == 1)
        {
            return IsQuestionMarkHookStroke(strokes[0], out _, out _, out _);
        }

        // 2-stroke '?': one stroke is the upper hook + downward stem, the other is a compact bottom dot
        if (IsQuestionMarkHookStroke(strokes[0], out (float X, float Y) end0, out float w0, out float h0)
            && IsDotBelowStem(strokes[1], end0, w0, h0))
        {
            return true;
        }

        if (IsQuestionMarkHookStroke(strokes[1], out (float X, float Y) end1, out float w1, out float h1)
            && IsDotBelowStem(strokes[0], end1, w1, h1))
        {
            return true;
        }

        return false;
    }

    private static bool IsQuestionMarkHookStroke(
        IReadOnlyList<(float X, float Y)> raw,
        out (float X, float Y) stemEnd,
        out float width,
        out float height)
    {
        stemEnd = default;
        width = 0f;
        height = 0f;
        if (raw == null || raw.Count < 6) return false;

        // Compute bounding box & raw length
        float minX = float.MaxValue, maxX = float.MinValue;
        float minY = float.MaxValue, maxY = float.MinValue;
        float pathLen = 0f;

        for (int i = 0; i < raw.Count; i++)
        {
            var p = raw[i];
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) return false;
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
            if (i > 0)
            {
                pathLen += Dist(raw[i - 1], p);
            }
        }

        width = maxX - minX;
        height = maxY - minY;
        if (height < 34f || height > 420f) return false;
        if (width < 14f || width > 320f) return false;

        // Aspect ratio: '?' is taller than wide (or near square for chunky handwriting), never a flat horizontal bar or needle
        float aspect = height / MathF.Max(1f, width);
        if (aspect < 0.72f || aspect > 4.6f) return false;

        // Resample to 32 uniform points so slow/fast mouse drawing behaves identically
        const int N = 32;
        var pts = ResampleUniform(raw, N);
        var start = pts[0];
        var end = pts[N - 1];
        stemEnd = end;

        // 1. Start in upper half, end near bottom, and clearly open (rejects closed circles!)
        if (start.Y > minY + 0.56f * height) return false;
        if (end.Y < minY + 0.65f * height) return false;
        float startEndDist = Dist(start, end);
        if (startEndDist < 0.24f * height) return false;

        // 2. Must curve meaningfully (rejects straight route traces!)
        float lengthRatio = pathLen / MathF.Max(1f, startEndDist);
        if (lengthRatio < 1.32f || lengthRatio > 4.2f) return false;

        float totalAbsTurn = 0f;
        float upperSignedTurn = 0f; // clockwise in +Y-down screen space => positive cross product!
        int upperCutoff = (int)(N * 0.72f);

        for (int i = 1; i < N - 1; i++)
        {
            float vx1 = pts[i].X - pts[i - 1].X;
            float vy1 = pts[i].Y - pts[i - 1].Y;
            float vx2 = pts[i + 1].X - pts[i].X;
            float vy2 = pts[i + 1].Y - pts[i].Y;
            float l1 = MathF.Sqrt(vx1 * vx1 + vy1 * vy1);
            float l2 = MathF.Sqrt(vx2 * vx2 + vy2 * vy2);
            if (l1 < 1e-3f || l2 < 1e-3f) continue;
            float dot = Math.Clamp((vx1 * vx2 + vy1 * vy2) / (l1 * l2), -1f, 1f);
            float cross = (vx1 * vy2 - vy1 * vx2) / (l1 * l2);
            float ang = MathF.Acos(dot);
            totalAbsTurn += ang;
            if (i <= upperCutoff)
            {
                upperSignedTurn += cross >= 0f ? ang : -ang;
            }
        }

        // Typical '?' hook+stem has totalAbsTurn around 2.6..5.2 rad; straight lines < 1.0 rad; chaotic scribbles > 9.5 rad
        if (totalAbsTurn < 1.75f || totalAbsTurn > 9.5f) return false;

        // Upper hook must curve clockwise (left -> top -> right -> down) in screen coordinates (+Y down)
        if (upperSignedTurn < 1.15f) return false;

        // 3. Upper hook geometry: reaches near top AND extends to the right before descending into stem
        float topPeakY = float.MaxValue;
        int topPeakIdx = 0;
        float upperMaxX = float.MinValue;
        int upperMaxXIdx = 0;

        for (int i = 0; i <= upperCutoff; i++)
        {
            if (pts[i].Y < topPeakY)
            {
                topPeakY = pts[i].Y;
                topPeakIdx = i;
            }
            if (pts[i].X > upperMaxX)
            {
                upperMaxX = pts[i].X;
                upperMaxXIdx = i;
            }
        }

        if (topPeakY > minY + 0.22f * height) return false;
        if (upperMaxX < minX + 0.62f * width) return false;
        // Top arch comes before or alongside right bulge (not a backwards upside-down hook)
        if (topPeakIdx > (int)(N * 0.55f) || upperMaxXIdx < 2) return false;

        // 4. Lower stem geometry: final ~28% moves predominantly downward into the bottom center
        int stemStartIdx = (int)(N * 0.72f);
        var stemStart = pts[stemStartIdx];
        float stemDy = end.Y - stemStart.Y;
        float stemDx = MathF.Abs(end.X - stemStart.X);
        if (stemDy < 0.14f * height) return false;
        if (stemDx > 0.68f * width + 10f) return false;

        // End of stem shouldn't shoot off to the far-right outer edge (rejects 'C' / open half-loops)
        if (end.X > maxX - 0.08f * width && width > 28f) return false;

        return true;
    }

    private static bool IsDotBelowStem(
        IReadOnlyList<(float X, float Y)> dot,
        (float X, float Y) stemEnd,
        float hookWidth,
        float hookHeight)
    {
        if (dot == null || dot.Count == 0) return false;

        float minX = float.MaxValue, maxX = float.MinValue;
        float minY = float.MaxValue, maxY = float.MinValue;
        float sumX = 0f, sumY = 0f;
        for (int i = 0; i < dot.Count; i++)
        {
            var p = dot[i];
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) return false;
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
            sumX += p.X;
            sumY += p.Y;
        }

        float dw = maxX - minX;
        float dh = maxY - minY;
        float diag = MathF.Sqrt(dw * dw + dh * dh);
        if (diag > MathF.Max(28f, 0.36f * hookHeight)) return false;

        float cx = sumX / dot.Count;
        float cy = sumY / dot.Count;

        // Dot must sit beneath the stem tip (small tolerance upward for sloppy dots)
        if (cy < stemEnd.Y - 10f) return false;
        if (cy > stemEnd.Y + 0.60f * hookHeight + 30f) return false;
        if (MathF.Abs(cx - stemEnd.X) > MathF.Max(34f, 0.68f * hookWidth)) return false;

        return true;
    }

    private static (float X, float Y)[] ResampleUniform(IReadOnlyList<(float X, float Y)> raw, int count)
    {
        float[] cum = new float[raw.Count];
        float total = 0f;
        for (int i = 1; i < raw.Count; i++)
        {
            total += Dist(raw[i - 1], raw[i]);
            cum[i] = total;
        }

        var res = new (float X, float Y)[count];
        res[0] = raw[0];
        res[count - 1] = raw[raw.Count - 1];
        if (total < 1e-4f)
        {
            for (int i = 1; i < count - 1; i++) res[i] = raw[0];
            return res;
        }

        int seg = 1;
        for (int i = 1; i < count - 1; i++)
        {
            float target = total * i / (count - 1);
            while (seg < raw.Count - 1 && cum[seg] < target) seg++;
            float prevD = cum[seg - 1];
            float span = MathF.Max(1e-5f, cum[seg] - prevD);
            float t = Math.Clamp((target - prevD) / span, 0f, 1f);
            res[i] = (
                raw[seg - 1].X + (raw[seg].X - raw[seg - 1].X) * t,
                raw[seg - 1].Y + (raw[seg].Y - raw[seg - 1].Y) * t);
        }
        return res;
    }

    private static float Dist((float X, float Y) a, (float X, float Y) b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}
