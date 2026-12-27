using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class TutorMapPathPlannerTests
{
    /// <summary>
    /// Builds a realistic 15-row Act 1 DAG (rows 0..14 + Boss at row 15) with 3 parallel lanes:
    ///   - Lane 0 (col 0): Safe Campfire + Shop branch (crosses over at row 7 to col 1)
    ///   - Lane 1 (col 1): Aggressive Double-Elite branch (Elites on rows 3, 5, 10; Campfire on row 8, 13)
    ///   - Lane 2 (col 2): Disconnected right-side branch (only reachable if travelable includes (0,2))
    /// All lanes converge onto the Boss at (15, 1).
    /// </summary>
    private static TutorMapGraph BuildRealisticActGraph(
        bool includeLane2Travelable = false,
        IReadOnlyDictionary<TutorMapCoord, float>? spireNetProbs = null,
        IReadOnlyDictionary<TutorMapCoord, float>? spireNetLogits = null)
    {
        var nodes = new List<TutorMapNode>();
        var bossCoord = new TutorMapCoord(15, 1);

        TutorMapRoomType RoomFor(int row, int col)
        {
            if (col == 0)
            {
                return row switch
                {
                    0 => TutorMapRoomType.Monster,
                    1 => TutorMapRoomType.Unknown,
                    2 => TutorMapRoomType.RestSite,
                    3 => TutorMapRoomType.Monster,
                    4 => TutorMapRoomType.Shop,
                    5 => TutorMapRoomType.Unknown,
                    6 => TutorMapRoomType.Elite,
                    7 => TutorMapRoomType.RestSite,
                    8 => TutorMapRoomType.Treasure,
                    9 => TutorMapRoomType.Monster,
                    10 => TutorMapRoomType.Shop,
                    11 => TutorMapRoomType.Unknown,
                    12 => TutorMapRoomType.Elite,
                    13 => TutorMapRoomType.RestSite,
                    _ => TutorMapRoomType.Monster,
                };
            }
            if (col == 1)
            {
                return row switch
                {
                    0 => TutorMapRoomType.Monster,
                    1 => TutorMapRoomType.Monster,
                    2 => TutorMapRoomType.Unknown,
                    3 => TutorMapRoomType.Elite,
                    4 => TutorMapRoomType.Monster,
                    5 => TutorMapRoomType.Elite,
                    6 => TutorMapRoomType.Unknown,
                    7 => TutorMapRoomType.Monster,
                    8 => TutorMapRoomType.RestSite,
                    9 => TutorMapRoomType.Treasure,
                    10 => TutorMapRoomType.Elite,
                    11 => TutorMapRoomType.Shop,
                    12 => TutorMapRoomType.Monster,
                    13 => TutorMapRoomType.RestSite,
                    _ => TutorMapRoomType.Unknown,
                };
            }
            // Lane 2 (isolated branch unless travelable includes (0,2))
            return row switch
            {
                0 => TutorMapRoomType.Monster,
                4 => TutorMapRoomType.Shop,
                6 => TutorMapRoomType.Elite,
                9 => TutorMapRoomType.Elite,
                11 => TutorMapRoomType.RestSite,
                13 => TutorMapRoomType.RestSite,
                _ => TutorMapRoomType.Unknown,
            };
        }

        for (int row = 0; row <= 14; row++)
        {
            for (int col = 0; col <= 2; col++)
            {
                var children = new List<TutorMapCoord>();
                if (row < 14)
                {
                    children.Add(new TutorMapCoord(row + 1, col));
                    // Cross-lane bridge between lane 0 and lane 1 at rows 2 and 7
                    if (row == 2 && col == 0) children.Add(new TutorMapCoord(3, 1));
                    if (row == 7 && col == 0) children.Add(new TutorMapCoord(8, 1));
                    if (row == 7 && col == 1) children.Add(new TutorMapCoord(8, 0));
                }
                else
                {
                    children.Add(bossCoord);
                }

                nodes.Add(new TutorMapNode
                {
                    Coord = new TutorMapCoord(row, col),
                    RoomType = RoomFor(row, col),
                    FloorNumber = row + 1,
                    IsBurningElite = (row == 10 && col == 1),
                    Children = children,
                });
            }
        }

        nodes.Add(new TutorMapNode
        {
            Coord = bossCoord,
            RoomType = TutorMapRoomType.Boss,
            FloorNumber = 16,
            Children = System.Array.Empty<TutorMapCoord>(),
        });

        var travelable = new List<TutorMapCoord>
        {
            new TutorMapCoord(0, 0),
            new TutorMapCoord(0, 1),
        };
        if (includeLane2Travelable)
        {
            travelable.Add(new TutorMapCoord(0, 2));
        }

        return new TutorMapGraph(nodes, travelable, bossCoord, spireNetProbs, spireNetLogits);
    }

    private static void AssertLegalConnectedActPath(TutorMapGraph graph, IReadOnlyList<TutorMapCoord> path)
    {
        Assert.NotEmpty(path);
        Assert.True(graph.IsTravelable(path[0]), $"Path start {path[0]} must be travelable");
        Assert.Equal(graph.BossCoord, path[path.Count - 1]);
        for (int i = 0; i < path.Count - 1; i++)
        {
            Assert.True(
                graph.HasDirectEdge(path[i], path[i + 1]),
                $"Expected legal DAG edge {path[i]} -> {path[i + 1]} at step {i}");
        }
    }

    [Fact]
    public void TopDownBackpropTrace_CompletesLowerAndUpperLegsLegally_AndGradesRoute()
    {
        var probs = new Dictionary<TutorMapCoord, float>
        {
            [new TutorMapCoord(0, 0)] = 0.68f,
            [new TutorMapCoord(0, 1)] = 0.32f,
        };
        TutorMapGraph graph = BuildRealisticActGraph(spireNetProbs: probs);
        var healthyState = new TutorMapPlayerState
        {
            CurrentHp = 72,
            MaxHp = 80,
            Gold = 180,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        // Player draws TOP-DOWN from Floor 14 (row 13) down to Floor 9 (row 8) on Lane 0
        var topDownStroke = new List<TutorMapCoord>
        {
            new TutorMapCoord(13, 0),
            new TutorMapCoord(12, 0),
            new TutorMapCoord(11, 0),
            new TutorMapCoord(10, 0),
            new TutorMapCoord(9, 0),
            new TutorMapCoord(8, 0),
        };

        TutorMapPathPlan plan = TutorMapPathPlanner.SolveBidirectionalTrace(graph, healthyState, topDownStroke);

        Assert.True(plan.IsReachable);
        Assert.True(plan.WasDrawnTopDown);
        Assert.Equal(TutorPathActionKind.PartialTrace, plan.ActionKind);
        AssertLegalConnectedActPath(graph, plan.FullPath);

        // Must have auto-completed Floor 1..8 (rows 0..7) below and Floor 15 + Boss above!
        Assert.Equal(8, plan.AutoCompletedLowerLeg.Count);
        Assert.Equal(0, plan.AutoCompletedLowerLeg[0].Row);
        Assert.Equal(7, plan.AutoCompletedLowerLeg[plan.AutoCompletedLowerLeg.Count - 1].Row);
        Assert.Equal(2, plan.AutoCompletedUpperLeg.Count); // row 14 + Boss row 15
        Assert.Equal(graph.BossCoord, plan.AutoCompletedUpperLeg[plan.AutoCompletedUpperLeg.Count - 1]);

        // All traced nodes must appear in FullPath
        foreach (TutorMapCoord tc in topDownStroke)
        {
            Assert.Contains(tc, plan.FullPath);
        }

        // Visual edge classification must mark lower and upper auto-completed legs as AutoCompletedBackprop
        Assert.Equal(plan.FullPath.Count - 1, plan.Edges.Count);
        Assert.Equal(TutorPathSegmentKind.AutoCompletedBackprop, plan.Edges[0].Kind);
        Assert.Equal(TutorPathSegmentKind.AutoCompletedBackprop, plan.Edges[plan.Edges.Count - 1].Kind);
        Assert.Contains(plan.Edges, e => e.Kind == TutorPathSegmentKind.PrimaryGold);

        Assert.NotEqual(TutorRouteGrade.Unreachable, plan.Grade);
        Assert.False(string.IsNullOrWhiteSpace(plan.VerdictTitle));
        Assert.False(string.IsNullOrWhiteSpace(plan.VerdictDetail));
    }

    [Fact]
    public void BottomUpForwardTrace_CompletesUpperLegToBoss_AndLeavesLowerLegEmptyWhenStartingAtTravelable()
    {
        TutorMapGraph graph = BuildRealisticActGraph();
        var state = new TutorMapPlayerState
        {
            CurrentHp = 70,
            MaxHp = 80,
            Gold = 210,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        // Player draws bottom-up from Floor 1 -> Floor 5 along Lane 0
        var forwardStroke = new List<TutorMapCoord>
        {
            new TutorMapCoord(0, 0),
            new TutorMapCoord(1, 0),
            new TutorMapCoord(2, 0),
            new TutorMapCoord(3, 0),
            new TutorMapCoord(4, 0),
        };

        TutorMapPathPlan plan = TutorMapPathPlanner.SolveBidirectionalTrace(graph, state, forwardStroke);

        Assert.True(plan.IsReachable);
        Assert.False(plan.WasDrawnTopDown);
        AssertLegalConnectedActPath(graph, plan.FullPath);
        Assert.Empty(plan.AutoCompletedLowerLeg);
        Assert.NotEmpty(plan.AutoCompletedUpperLeg);
        Assert.Equal(new TutorMapCoord(0, 0), plan.FullPath[0]);
        Assert.Equal(TutorPathSegmentKind.PrimaryGold, plan.Edges[0].Kind);
        Assert.Equal(TutorPathSegmentKind.AutoCompletedBackprop, plan.Edges[plan.Edges.Count - 1].Kind);
    }

    [Fact]
    public void CircleHighFloorObjective_BackpropsLegalRouteThroughTarget_AndDetectsUnreachableBranch()
    {
        TutorMapGraph graph = BuildRealisticActGraph(includeLane2Travelable: false);
        var state = new TutorMapPlayerState
        {
            CurrentHp = 74,
            MaxHp = 80,
            Gold = 120,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        // 1. Circle a high-floor Burning Elite at row 10, col 1 (11 floors up!) — reachable!
        var highElite = new TutorMapCoord(10, 1);
        TutorMapPathPlan reachablePlan = TutorMapPathPlanner.SolveBackpropThroughNode(graph, state, highElite);

        Assert.True(reachablePlan.IsReachable);
        Assert.Equal(TutorPathActionKind.CircleObjective, reachablePlan.ActionKind);
        Assert.Equal(highElite, reachablePlan.ObjectiveCoord);
        AssertLegalConnectedActPath(graph, reachablePlan.FullPath);
        Assert.Contains(highElite, reachablePlan.FullPath);
        Assert.Equal(10, reachablePlan.AutoCompletedLowerLeg.Count); // rows 0..9
        Assert.NotEmpty(reachablePlan.AutoCompletedUpperLeg);        // rows 11..15

        // 2. Circle an Elite on disconnected Lane 2 (row 9, col 2) — UNREACHABLE!
        var unreachableElite = new TutorMapCoord(9, 2);
        TutorMapPathPlan unreachablePlan = TutorMapPathPlanner.SolveBackpropThroughNode(graph, state, unreachableElite);

        Assert.False(unreachablePlan.IsReachable);
        Assert.Equal(TutorRouteGrade.Unreachable, unreachablePlan.Grade);
        Assert.Contains("Unreachable", unreachablePlan.VerdictTitle);
        Assert.NotNull(unreachablePlan.NearestAlternativeCoord);
        // Nearest legal alternative should be a reachable Elite (lane 0 or lane 1, never lane 2!)
        Assert.NotEqual(2, unreachablePlan.NearestAlternativeCoord!.Value.Col);
        Assert.Equal(TutorMapRoomType.Elite, graph.NodeByCoord[unreachablePlan.NearestAlternativeCoord.Value].RoomType);
        Assert.NotEmpty(unreachablePlan.GmOptimalPath);
    }

    [Fact]
    public void CrossOutVetoNode_DetoursCleanlyAroundVetoedCoord_AndExplainsTradeoff()
    {
        var probs = new Dictionary<TutorMapCoord, float>
        {
            [new TutorMapCoord(0, 0)] = 0.25f,
            [new TutorMapCoord(0, 1)] = 0.75f,
        };
        TutorMapGraph graph = BuildRealisticActGraph(spireNetProbs: probs);
        var healthyState = new TutorMapPlayerState
        {
            CurrentHp = 76,
            MaxHp = 80,
            Gold = 180,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        // Baseline GM optimal takes Lane 1 (high SpireNet + healthy Elites) including row 3 col 1 Elite
        TutorMapPathPlan baseline = TutorMapPathPlanner.SolveGmOptimalPath(graph, healthyState);
        AssertLegalConnectedActPath(graph, baseline.FullPath);
        var contestedElite = new TutorMapCoord(3, 1);
        Assert.Contains(contestedElite, baseline.FullPath);

        // User crosses out (X) row 3 col 1 Elite!
        var vetoes = new HashSet<TutorMapCoord> { contestedElite };
        TutorMapPathPlan detoured = TutorMapPathPlanner.SolveWithVeto(graph, healthyState, vetoes, contestedElite);

        Assert.True(detoured.IsReachable);
        Assert.False(detoured.VetoWasMandatoryChokepoint);
        Assert.Equal(TutorPathActionKind.NodeVeto, detoured.ActionKind);
        AssertLegalConnectedActPath(graph, detoured.FullPath);
        Assert.DoesNotContain(contestedElite, detoured.FullPath);
        Assert.Contains(contestedElite, detoured.VetoedCoords);
        Assert.Contains("Detoured", detoured.VerdictTitle);
        Assert.False(string.IsNullOrWhiteSpace(detoured.VerdictDetail));
    }

    [Fact]
    public void LowHpWarning_FlagsElitesBeforeFirstCampfireWhenHpBelow55Percent()
    {
        TutorMapGraph graph = BuildRealisticActGraph();
        var lowHpState = new TutorMapPlayerState
        {
            CurrentHp = 41,
            MaxHp = 80, // 51.25% HP (< 55%!)
            Gold = 100,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        // Player traces Lane 1 through TWO Elites (row 3, row 5) before the first Campfire (row 8)
        var riskyTrace = new List<TutorMapCoord>
        {
            new TutorMapCoord(0, 1),
            new TutorMapCoord(1, 1),
            new TutorMapCoord(2, 1),
            new TutorMapCoord(3, 1), // Elite #1
            new TutorMapCoord(4, 1),
            new TutorMapCoord(5, 1), // Elite #2 (still no Campfire!)
        };

        TutorMapPathPlan plan = TutorMapPathPlanner.SolveBidirectionalTrace(graph, lowHpState, riskyTrace);

        Assert.True(plan.IsReachable);
        Assert.Equal(TutorRouteGrade.Risky, plan.Grade);
        Assert.True(plan.Metrics.ElitesBeforeFirstCampfire >= 2);
        Assert.Contains(new TutorMapCoord(3, 1), plan.RiskyPinchCoords);
        Assert.Contains(new TutorMapCoord(5, 1), plan.RiskyPinchCoords);
        Assert.Contains(plan.Edges, e => e.Kind == TutorPathSegmentKind.RiskyPinch && e.To.Equals(new TutorMapCoord(5, 1)));
        Assert.Contains("Elites before Campfire", plan.VerdictDetail);
        Assert.Contains("51% HP", plan.VerdictDetail);
    }

    [Fact]
    public void TopDownBackpropThroughDoubleEliteAtLowHp_ReportsRiskyBackprop()
    {
        TutorMapGraph graph = BuildRealisticActGraph();
        var hurtState = new TutorMapPlayerState
        {
            CurrentHp = 42,
            MaxHp = 80, // 52.5% HP
            Gold = 90,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        // Top-down trace from row 7 down to row 2 on Lane 1 (bypasses Lane 0's row 2 Campfire bridge -> 2 Elites before Campfire!)
        var topDownRisky = new List<TutorMapCoord>
        {
            new TutorMapCoord(7, 1),
            new TutorMapCoord(6, 1),
            new TutorMapCoord(5, 1),
            new TutorMapCoord(4, 1),
            new TutorMapCoord(3, 1),
            new TutorMapCoord(2, 1),
        };

        TutorMapPathPlan plan = TutorMapPathPlanner.SolveBidirectionalTrace(graph, hurtState, topDownRisky);

        Assert.True(plan.IsReachable);
        Assert.True(plan.WasDrawnTopDown);
        Assert.Equal(TutorRouteGrade.Risky, plan.Grade);
        Assert.Equal("Risky backprop", plan.VerdictTitle);
        Assert.Contains(new TutorMapCoord(3, 1), plan.RiskyPinchCoords);
        Assert.Contains(new TutorMapCoord(5, 1), plan.RiskyPinchCoords);
        Assert.Equal(2, plan.AutoCompletedLowerLeg.Count); // rows 0..1 on Lane 1
    }

    [Fact]
    public void TopDownBackpropAtLowHp_AutoCompletesLowerLegThroughCampfireBridgeWhenAvailable()
    {
        TutorMapGraph graph = BuildRealisticActGraph();
        var hurtState = new TutorMapPlayerState
        {
            CurrentHp = 42,
            MaxHp = 80, // 52.5% HP
            Gold = 90,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        // Top-down trace stopping at (3,1) leaves the lower leg open -> backprop solver smartly routes through (2,0) Campfire!
        var topDownOpen = new List<TutorMapCoord>
        {
            new TutorMapCoord(7, 1),
            new TutorMapCoord(6, 1),
            new TutorMapCoord(5, 1),
            new TutorMapCoord(4, 1),
            new TutorMapCoord(3, 1),
        };

        TutorMapPathPlan plan = TutorMapPathPlanner.SolveBidirectionalTrace(graph, hurtState, topDownOpen);

        Assert.True(plan.IsReachable);
        Assert.True(plan.WasDrawnTopDown);
        AssertLegalConnectedActPath(graph, plan.FullPath);
        Assert.Contains(new TutorMapCoord(2, 0), plan.AutoCompletedLowerLeg); // Smartly picked Campfire bridge!
        Assert.Equal(0, plan.Metrics.ElitesBeforeFirstCampfire);
    }

    [Fact]
    public void MandatoryChokepointVeto_DegradesGracefullyWithoutCrashing()
    {
        // Tiny diamond graph where (1,0) is a single mandatory chokepoint between (0,0) and Boss (2,0)
        var n0 = new TutorMapNode { Coord = new TutorMapCoord(0, 0), RoomType = TutorMapRoomType.Monster, FloorNumber = 1, Children = new[] { new TutorMapCoord(1, 0) } };
        var n1 = new TutorMapNode { Coord = new TutorMapCoord(1, 0), RoomType = TutorMapRoomType.Treasure, FloorNumber = 2, Children = new[] { new TutorMapCoord(2, 0) } };
        var boss = new TutorMapNode { Coord = new TutorMapCoord(2, 0), RoomType = TutorMapRoomType.Boss, FloorNumber = 3 };
        var graph = new TutorMapGraph(new[] { n0, n1, boss }, new[] { n0.Coord }, boss.Coord);
        var state = new TutorMapPlayerState { CurrentHp = 70, MaxHp = 80, Gold = 100 };

        var vetoes = new HashSet<TutorMapCoord> { n1.Coord };
        TutorMapPathPlan plan = TutorMapPathPlanner.SolveWithVeto(graph, state, vetoes, n1.Coord);

        Assert.True(plan.IsReachable);
        Assert.True(plan.VetoWasMandatoryChokepoint);
        AssertLegalConnectedActPath(graph, plan.FullPath);
        Assert.Contains("chokepoint", plan.VerdictDetail);
    }

    [Fact]
    public void PartialTraceWithMultiRowGap_BridgesIntermediateNodesLegally()
    {
        TutorMapGraph graph = BuildRealisticActGraph();
        var state = new TutorMapPlayerState { CurrentHp = 75, MaxHp = 80, Gold = 150 };

        // User drew quickly grazing only rows 10 and 6 (skipping rows 7, 8, 9) in top-down order
        var sparseTopDown = new List<TutorMapCoord>
        {
            new TutorMapCoord(10, 0),
            new TutorMapCoord(6, 0),
        };

        TutorMapPathPlan plan = TutorMapPathPlanner.SolveBidirectionalTrace(graph, state, sparseTopDown);

        Assert.True(plan.IsReachable);
        Assert.True(plan.WasDrawnTopDown);
        AssertLegalConnectedActPath(graph, plan.FullPath);
        Assert.Contains(new TutorMapCoord(6, 0), plan.FullPath);
        Assert.Contains(new TutorMapCoord(10, 0), plan.FullPath);
    }

    // =========================================================================
    //  Multi-Line Head-to-Head Path Comparison Tests (✏✏)
    // =========================================================================

    [Fact]
    public void CompareCandidateRoutes_SafeShopAndCampfireLineBeatsRiskyDoubleEliteAtLowHp()
    {
        var probs = new Dictionary<TutorMapCoord, float>
        {
            [new TutorMapCoord(0, 0)] = 0.64f,
            [new TutorMapCoord(0, 1)] = 0.36f,
        };
        TutorMapGraph graph = BuildRealisticActGraph(spireNetProbs: probs);
        var hurtRichState = new TutorMapPlayerState
        {
            CurrentHp = 43,
            MaxHp = 80, // 54% HP (< 55%!)
            Gold = 210,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        // Path 1: Aggressive double-Elite Lane 1 (risky at 54% HP!)
        var path1 = TutorMapPathPlanner.SolveBidirectionalTrace(graph, hurtRichState, new[]
        {
            new TutorMapCoord(0, 1),
            new TutorMapCoord(1, 1),
            new TutorMapCoord(2, 1),
            new TutorMapCoord(3, 1),
            new TutorMapCoord(4, 1),
            new TutorMapCoord(5, 1),
        });

        // Path 2: Safe Campfire + Shop Lane 0
        var path2 = TutorMapPathPlanner.SolveBidirectionalTrace(graph, hurtRichState, new[]
        {
            new TutorMapCoord(0, 0),
            new TutorMapCoord(1, 0),
            new TutorMapCoord(2, 0),
            new TutorMapCoord(3, 0),
            new TutorMapCoord(4, 0),
        });

        Assert.False(TutorMapPathPlanner.ArePathsSubstantiallySame(path1.FullPath, path2.FullPath));

        TutorCandidateComparison cmp = TutorMapPathPlanner.CompareCandidateRoutes(
            graph, hurtRichState, new[] { path1, path2 });

        Assert.Equal(1, cmp.WinnerIndex); // Path 2 (index 1) wins!
        Assert.Equal(path2, cmp.WinnerPlan);
        Assert.Equal(new[] { 1, 0 }, cmp.RankedCandidateIndices);
        Assert.Contains("Path 2", cmp.VerdictTitle);
        Assert.Contains("Path 2 wins", cmp.VerdictDetail);
        Assert.Contains("Path 1", cmp.VerdictDetail);
        Assert.Contains("Elites before Campfire", cmp.VerdictDetail);
    }

    [Fact]
    public void CompareCandidateRoutes_ThreeCandidates_RanksAllCleanlyAndDetectsDuplicateTraces()
    {
        var probs = new Dictionary<TutorMapCoord, float>
        {
            [new TutorMapCoord(0, 0)] = 0.25f,
            [new TutorMapCoord(0, 1)] = 0.60f,
            [new TutorMapCoord(0, 2)] = 0.15f,
        };
        TutorMapGraph graph = BuildRealisticActGraph(includeLane2Travelable: true, spireNetProbs: probs);
        var healthyState = new TutorMapPlayerState
        {
            CurrentHp = 78,
            MaxHp = 80,
            Gold = 160,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        var p1 = TutorMapPathPlanner.SolveBidirectionalTrace(graph, healthyState, new[]
        {
            new TutorMapCoord(0, 0), new TutorMapCoord(1, 0), new TutorMapCoord(2, 0),
        });
        var p2 = TutorMapPathPlanner.SolveBidirectionalTrace(graph, healthyState, new[]
        {
            new TutorMapCoord(0, 1), new TutorMapCoord(1, 1), new TutorMapCoord(2, 1), new TutorMapCoord(3, 1),
        });
        var p3 = TutorMapPathPlanner.SolveBidirectionalTrace(graph, healthyState, new[]
        {
            new TutorMapCoord(0, 2), new TutorMapCoord(1, 2), new TutorMapCoord(2, 2),
        });

        TutorCandidateComparison cmp = TutorMapPathPlanner.CompareCandidateRoutes(
            graph, healthyState, new[] { p1, p2, p3 });

        Assert.Equal(3, cmp.RankedCandidateIndices.Count);
        Assert.Equal(1, cmp.WinnerIndex); // Healthy high-SpireNet Elite Lane 1 wins!
        Assert.True(TutorMapPathPlanner.ArePathsSubstantiallySame(p2.FullPath, p2.FullPath));
    }

    // =========================================================================
    //  Step-by-Step "I'm Stuck!" Progression Tests (? / [Space])
    // =========================================================================

    [Fact]
    public void BuildGuidedStepPlan_ProgressesHopByHopFromNextNodeToFullBossPath()
    {
        var probs = new Dictionary<TutorMapCoord, float>
        {
            [new TutorMapCoord(0, 0)] = 0.72f,
            [new TutorMapCoord(0, 1)] = 0.28f,
        };
        TutorMapGraph graph = BuildRealisticActGraph(spireNetProbs: probs);
        var state = new TutorMapPlayerState
        {
            CurrentHp = 60,
            MaxHp = 80,
            Gold = 180,
            ActIndex = 0,
            CurrentFloor = 0,
        };

        // Step 1: ONLY highlights next travelable node
        TutorMapPathPlan step1 = TutorMapPathPlanner.BuildGuidedStepPlan(graph, state, stepCount: 1);
        Assert.True(step1.IsReachable);
        Assert.Equal(TutorPathActionKind.GuidedStep, step1.ActionKind);
        Assert.Equal(1, step1.GuidedStepIndex);
        Assert.True(step1.GuidedTotalSteps >= 15);
        Assert.Single(step1.FullPath);
        Assert.Empty(step1.Edges);
        Assert.True(graph.IsTravelable(step1.FullPath[0]));
        Assert.Equal(step1.FullPath[0], step1.ObjectiveCoord);
        Assert.Contains("Go here next", step1.VerdictTitle);
        Assert.Contains("72% SpireNet", step1.VerdictDetail);

        // Step 2: Extends 1 hop further
        TutorMapPathPlan step2 = TutorMapPathPlanner.BuildGuidedStepPlan(graph, state, stepCount: 2);
        Assert.Equal(2, step2.GuidedStepIndex);
        Assert.Equal(2, step2.FullPath.Count);
        Assert.Single(step2.Edges);
        Assert.Equal(step1.FullPath[0], step2.FullPath[0]);
        Assert.True(graph.HasDirectEdge(step2.FullPath[0], step2.FullPath[1]));
        Assert.Equal(step2.FullPath[1], step2.ObjectiveCoord);
        Assert.Contains("Step 2/", step2.VerdictTitle);

        // Step 4: Extends to 4 nodes
        TutorMapPathPlan step4 = TutorMapPathPlanner.BuildGuidedStepPlan(graph, state, stepCount: 4);
        Assert.Equal(4, step4.FullPath.Count);
        Assert.Equal(3, step4.Edges.Count);
        Assert.Equal(step4.FullPath[3], step4.ObjectiveCoord);

        // Final step: Full path all the way to Boss
        TutorMapPathPlan stepFull = TutorMapPathPlanner.BuildGuidedStepPlan(graph, state, stepCount: step1.GuidedTotalSteps);
        Assert.Equal(step1.GuidedTotalSteps, stepFull.GuidedStepIndex);
        AssertLegalConnectedActPath(graph, stepFull.FullPath);
        Assert.Contains("Full GM Route", stepFull.VerdictTitle);
    }

    // =========================================================================
    //  Pure-C# Geometric '?' Gesture Detector Tests
    // =========================================================================

    private static List<(float X, float Y)> BuildSyntheticQuestionMarkHook(float cx, float cy, float size)
    {
        // Classic handwritten '?' in screen coords (+Y down):
        // Starts mid-upper-left, arches clockwise over top -> right -> curves inward -> straight down stem
        var pts = new List<(float X, float Y)>();
        float r = size * 0.28f;
        float arcCx = cx;
        float arcCy = cy - size * 0.22f;

        // Upper hook arc from ~200 deg clockwise through 270 (top) -> 360 (right) -> 425 (curving back left)
        for (int i = 0; i <= 18; i++)
        {
            float deg = 200f + (225f * i / 18f);
            float rad = deg * System.MathF.PI / 180f;
            pts.Add((arcCx + System.MathF.Cos(rad) * r, arcCy + System.MathF.Sin(rad) * r));
        }
        // Downward stem to bottom center
        var stemTop = pts[pts.Count - 1];
        for (int i = 1; i <= 8; i++)
        {
            float t = i / 8f;
            float x = stemTop.X + (cx - stemTop.X) * t;
            float y = stemTop.Y + ((cy + size * 0.36f) - stemTop.Y) * t;
            pts.Add((x, y));
        }
        return pts;
    }

    [Fact]
    public void QuestionMarkDetector_RecognizesOneStrokeAndTwoStrokeQuestionMarks()
    {
        var hook = BuildSyntheticQuestionMarkHook(cx: 400f, cy: 300f, size: 120f);
        var dot = new List<(float X, float Y)>
        {
            (398f, 362f), (402f, 362f), (402f, 366f), (398f, 366f),
        };

        // 1-stroke '?' (without dot)
        Assert.True(TutorQuestionMarkDetector.IsQuestionMark(new IReadOnlyList<(float, float)>[] { hook }));
        // 2-stroke '?' (hook + dot underneath)
        Assert.True(TutorQuestionMarkDetector.IsQuestionMark(new IReadOnlyList<(float, float)>[] { hook, dot }));
        // 2-stroke '?' in reverse order (dot first, hook second)
        Assert.True(TutorQuestionMarkDetector.IsQuestionMark(new IReadOnlyList<(float, float)>[] { dot, hook }));
    }

    [Fact]
    public void QuestionMarkDetector_RejectsCirclesStraightRouteLinesAndVetoCrosses()
    {
        // 1. Closed circle around a node -> MUST return false!
        var circle = new List<(float X, float Y)>();
        for (int i = 0; i <= 24; i++)
        {
            float ang = System.MathF.Tau * i / 24f;
            circle.Add((400f + System.MathF.Cos(ang) * 48f, 300f + System.MathF.Sin(ang) * 48f));
        }
        Assert.False(TutorQuestionMarkDetector.IsQuestionMark(new IReadOnlyList<(float, float)>[] { circle }));

        // 2. Straight upward route trace -> MUST return false!
        var upwardLine = new List<(float X, float Y)>();
        for (int i = 0; i <= 20; i++)
        {
            upwardLine.Add((350f + i * 2.5f, 500f - i * 14f));
        }
        Assert.False(TutorQuestionMarkDetector.IsQuestionMark(new IReadOnlyList<(float, float)>[] { upwardLine }));

        // 3. Straight downward top-down backprop trace -> MUST return false!
        var downwardLine = new List<(float X, float Y)>();
        for (int i = 0; i <= 20; i++)
        {
            downwardLine.Add((350f - i * 2.0f, 180f + i * 14f));
        }
        Assert.False(TutorQuestionMarkDetector.IsQuestionMark(new IReadOnlyList<(float, float)>[] { downwardLine }));

        // 4. 2-stroke 'X' veto cross -> MUST return false!
        var bar1 = new List<(float X, float Y)> { (360f, 260f), (380f, 280f), (400f, 300f), (420f, 320f), (440f, 340f) };
        var bar2 = new List<(float X, float Y)> { (440f, 260f), (420f, 280f), (400f, 300f), (380f, 320f), (360f, 340f) };
        Assert.False(TutorQuestionMarkDetector.IsQuestionMark(new IReadOnlyList<(float, float)>[] { bar1, bar2 }));
    }
}
