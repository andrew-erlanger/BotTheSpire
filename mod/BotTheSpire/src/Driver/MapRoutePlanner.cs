using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Brain;

namespace BotTheSpire.Driver;

/// <summary>
/// Full-Act planned route for a single AI teammate from the next travelable floor all the way
/// to the Act Boss, complete with concrete stats (Elites before campfire, Shop/Campfire floors,
/// Burning/Quest Elites) for route-war divergence detection and numbers-grounded banter.
/// </summary>
public sealed class PlannedActRoute
{
    public int Seat { get; init; }
    public ulong BotPeerId { get; init; }
    public string Personality { get; init; } = BotPersonality.Balanced;
    public string DisplayName { get; init; } = "";
    public string CharId { get; init; } = "";
    public List<MapPoint> Nodes { get; init; } = new List<MapPoint>(16);
    public float TotalScore { get; init; }

    public MapPoint? NextFloorNode => Nodes.Count > 0 ? Nodes[0] : null;
    public int ElitesBeforeFirstCampfire { get; init; }
    public int TotalElites { get; init; }
    public int BurningElites { get; init; }
    public int TotalShops { get; init; }
    public int TotalCampfires { get; init; }
    public int TotalUnknowns { get; init; }
    public MapPoint? FirstElite { get; init; }
    public int FirstEliteFloor { get; init; }
    public MapPoint? FirstShop { get; init; }
    public int FirstShopFloor { get; init; }
    public MapPoint? FirstCampfire { get; init; }
    public int FirstCampfireFloor { get; init; }
    public MapPoint? BurningEliteNode { get; init; }

    public bool ContainsCoord(MapCoord coord)
    {
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].coord.Equals(coord)) return true;
        }
        return false;
    }
}

public enum ContextualMarkKind
{
    None,
    DangerExclamation, // Shaky '!' beside Burning/dangerous Elite when squad avg HP < 55%
    RichShopDollar,    // Quick '$' beside Shop when someone has >= 280g
}

public readonly struct ContextualMarkSpec
{
    public ContextualMarkKind Kind { get; init; }
    public MapPoint TargetNode { get; init; }
    public int AnnotatorSeat { get; init; }
    public ulong AnnotatorPeerId { get; init; }
    public string AnnotatorPersonality { get; init; }
}

public sealed class RouteWarAnalysis
{
    public PlannedActRoute BotA { get; init; } = null!;
    public PlannedActRoute BotB { get; init; } = null!;
    public MapPoint ContestedNodeOnA { get; init; } = null!;
    public string Beat1Line { get; init; } = "";
    public string Beat2Line { get; init; } = "";
}

/// <summary>
/// Full-Act Competing Route Planner:
///   - Traverses STS2's real <see cref="ActMap"/> DAG from current floor all the way to the Boss.
///   - Anchors next-floor preference to SpireNet's top-2 map logits when close so competing bots
///     champion genuinely plausible paths instead of suicidal nonsense.
///   - Weights onward Act nodes by each bot's actual HP, gold, and personality:
///       * Tryhard: Elites + high-gold Shops
///       * Gremlin: '?' Unknowns + Burning/Quest Elites
///       * Stoic / low-HP (&lt; 50% HP): RestSite Campfires
///       * Rich (&gt;= 150g): pulls toward Shops
///   - Detects meaningful route-war divergences between teammates and generates terse, dry,
///     numbers-grounded 2-beat route debates.
/// </summary>
public static class MapRoutePlanner
{
    public const float LowHpThreshold = 0.50f;
    public const int RichGoldThreshold = 150;
    public const int ShopMarkGoldThreshold = 280;
    public const float SquadLowHpMarkThreshold = 0.55f;
    private const float DiscountPerRow = 0.94f;
    private const float VetoPenalty = -120f;
    private const float WaypointBonus = 18f;

    public readonly struct BotStateContext
    {
        public float BotHpFrac { get; init; }
        public int BotHp { get; init; }
        public int BotMaxHp { get; init; }
        public int BotGold { get; init; }
        public float MinPartyHpFrac { get; init; }
        public float AvgPartyHpFrac { get; init; }
        public int MaxPartyGold { get; init; }
        public string Personality { get; init; }

        public bool IsLowHp => BotHpFrac < LowHpThreshold || MinPartyHpFrac < 0.42f;
        public bool IsHealthy => BotHpFrac >= 0.70f && AvgPartyHpFrac >= 0.65f;
        public bool IsRich => BotGold >= RichGoldThreshold;
    }

    public static bool IsBurningOrQuestElite(MapPoint? pt)
    {
        if (pt == null || pt.PointType != MapPointType.Elite) return false;
        try
        {
            return pt.Quests != null && pt.Quests.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public static int EstimateFloorNumber(RunState run, ActMap? map, MapPoint pt)
    {
        if (run == null || pt == null) return 1;
        MapPoint? cur = run.CurrentMapPoint;
        int curRow = cur != null ? cur.coord.row : -1;
        int ptRow = pt.coord.row;
        if (pt.PointType == MapPointType.Boss && map != null)
        {
            int rows = SafeGetRowCount(map);
            if (rows > ptRow) ptRow = rows;
        }
        int delta = Math.Max(1, ptRow - curRow);
        return Math.Max(1, run.TotalFloor + delta);
    }

    public static BotStateContext ComputeBotContext(RunState run, Player? botPlayer, string? personality)
    {
        int botHp = 60, botMax = 80, botGold = 0;
        float botHpFrac = 1f;
        if (botPlayer != null)
        {
            botGold = botPlayer.Gold;
            if (botPlayer.Creature != null && botPlayer.Creature.MaxHp > 0)
            {
                botHp = botPlayer.Creature.CurrentHp;
                botMax = botPlayer.Creature.MaxHp;
                botHpFrac = (float)botHp / botMax;
            }
        }

        float minAlive = 1f;
        float sumAlive = 0f;
        int aliveCount = 0;
        int maxGold = botGold;

        if (run?.Players != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player p = run.Players[i];
                if (p == null) continue;
                if (p.Gold > maxGold) maxGold = p.Gold;
                if (p.Creature != null && p.Creature.IsAlive && p.Creature.MaxHp > 0)
                {
                    float frac = (float)p.Creature.CurrentHp / p.Creature.MaxHp;
                    if (frac < minAlive) minAlive = frac;
                    sumAlive += frac;
                    aliveCount++;
                }
            }
        }

        float avgAlive = aliveCount > 0 ? sumAlive / aliveCount : botHpFrac;
        return new BotStateContext
        {
            BotHpFrac = botHpFrac,
            BotHp = botHp,
            BotMaxHp = botMax,
            BotGold = botGold,
            MinPartyHpFrac = aliveCount > 0 ? minAlive : botHpFrac,
            AvgPartyHpFrac = avgAlive,
            MaxPartyGold = maxGold,
            Personality = BotPersonality.Normalize(personality),
        };
    }

    /// <summary>
    /// Computes a full-Act route for a bot across the real <see cref="ActMap"/> DAG, anchoring the
    /// first step to SpireNet's top-2 logits when close and scoring all onward nodes up to the Boss
    /// by the bot's actual HP, gold, and personality.
    /// </summary>
    public static PlannedActRoute? PlanFullActRoute(
        RunState run,
        int seat,
        ulong botPeerId,
        Player? botPlayer,
        string? personality,
        string displayName,
        string charId,
        IReadOnlyList<MapPoint> travelable,
        TcpBrain.MapTopCandidates spireNetTop2,
        HashSet<MapCoord>? vetoedCoords = null,
        MapCoord? preferredWaypoint = null,
        MapPoint? forcedStart = null)
    {
        if (run?.Map == null || travelable == null || travelable.Count == 0) return null;

        ActMap map = run.Map;
        string normPers = BotPersonality.Normalize(personality);
        BotStateContext ctx = ComputeBotContext(run, botPlayer, normPers);

        // Gather all reachable nodes in the Act DAG starting from travelable (or forcedStart)
        List<MapPoint> starts = new List<MapPoint>(forcedStart != null ? 1 : travelable.Count);
        if (forcedStart != null)
        {
            starts.Add(forcedStart);
        }
        else
        {
            for (int i = 0; i < travelable.Count; i++)
            {
                if (travelable[i] != null) starts.Add(travelable[i]);
            }
        }
        if (starts.Count == 0) return null;

        // BFS from starts to collect reachable subgraph
        Dictionary<MapCoord, MapPoint> byCoord = new Dictionary<MapCoord, MapPoint>(64);
        Queue<MapPoint> q = new Queue<MapPoint>(64);
        for (int i = 0; i < starts.Count; i++)
        {
            MapPoint sp = starts[i];
            if (byCoord.TryAdd(sp.coord, sp)) q.Enqueue(sp);
        }

        while (q.Count > 0)
        {
            MapPoint cur = q.Dequeue();
            List<MapPoint> children = GetForwardChildren(map, cur);
            for (int i = 0; i < children.Count; i++)
            {
                MapPoint ch = children[i];
                if (byCoord.TryAdd(ch.coord, ch)) q.Enqueue(ch);
            }
        }

        // Topological sort bottom-up (highest row / Boss first)
        List<MapPoint> topo = new List<MapPoint>(byCoord.Values);
        topo.Sort((a, b) =>
        {
            int ra = NodeOrderRow(map, a);
            int rb = NodeOrderRow(map, b);
            int cmp = rb.CompareTo(ra); // descending row so Boss & upper rows are solved first
            return cmp != 0 ? cmp : a.coord.col.CompareTo(b.coord.col);
        });

        // Precompute which nodes can reach preferredWaypoint (if any)
        HashSet<MapCoord>? canReachWaypoint = null;
        if (preferredWaypoint.HasValue && byCoord.ContainsKey(preferredWaypoint.Value))
        {
            canReachWaypoint = new HashSet<MapCoord> { preferredWaypoint.Value };
            for (int i = 0; i < topo.Count; i++)
            {
                MapPoint pt = topo[i];
                if (canReachWaypoint.Contains(pt.coord)) continue;
                List<MapPoint> ch = GetForwardChildren(map, pt);
                for (int j = 0; j < ch.Count; j++)
                {
                    if (canReachWaypoint.Contains(ch[j].coord))
                    {
                        canReachWaypoint.Add(pt.coord);
                        break;
                    }
                }
            }
        }

        // Bottom-up DP: bestValue[coord], bestNext[coord]
        Dictionary<MapCoord, float> bestVal = new Dictionary<MapCoord, float>(topo.Count);
        Dictionary<MapCoord, MapPoint?> bestNext = new Dictionary<MapCoord, MapPoint?>(topo.Count);

        int actIdx = run.CurrentActIndex;
        int floor = run.TotalFloor;

        for (int i = 0; i < topo.Count; i++)
        {
            MapPoint pt = topo[i];
            float nodeScore = ScoreNodeForBot(pt, in ctx);
            if (vetoedCoords != null && vetoedCoords.Contains(pt.coord))
            {
                nodeScore += VetoPenalty;
            }
            if (canReachWaypoint != null && pt.coord.Equals(preferredWaypoint!.Value))
            {
                nodeScore += WaypointBonus;
            }

            List<MapPoint> children = GetForwardChildren(map, pt);
            if (children.Count == 0 || pt.PointType == MapPointType.Boss)
            {
                bestVal[pt.coord] = nodeScore;
                bestNext[pt.coord] = null;
                continue;
            }

            float bestChildScore = float.NegativeInfinity;
            MapPoint? chosenChild = null;
            for (int j = 0; j < children.Count; j++)
            {
                MapPoint ch = children[j];
                if (!bestVal.TryGetValue(ch.coord, out float cv)) continue;
                float edgeBonus = ScoreEdgeSynergy(pt, ch, in ctx);
                float tie = ComputeDeterministicTie(botPeerId, actIdx, floor, pt.coord, ch.coord);
                float cand = DiscountPerRow * cv + edgeBonus + tie;
                if (cand > bestChildScore)
                {
                    bestChildScore = cand;
                    chosenChild = ch;
                }
            }

            bestVal[pt.coord] = nodeScore + (chosenChild != null ? bestChildScore : 0f);
            bestNext[pt.coord] = chosenChild;
        }

        // Choose the best starting node from `starts`, anchored to SpireNet top-2 when available
        MapPoint bestStart = starts[0];
        float bestStartTotal = float.NegativeInfinity;

        bool topTwoClose = spireNetTop2.AreTopTwoClose;
        float logitGap = spireNetTop2.HasLogits && float.IsFinite(spireNetTop2.Top1Logit) && float.IsFinite(spireNetTop2.Top2Logit)
            ? MathF.Max(0f, spireNetTop2.Top1Logit - spireNetTop2.Top2Logit)
            : (topTwoClose ? 0.45f : 1.5f);

        for (int i = 0; i < starts.Count; i++)
        {
            MapPoint sp = starts[i];
            float score = bestVal.TryGetValue(sp.coord, out float v) ? v : 0f;

            // Anchor to SpireNet's top-2 logits when close; lock harder onto Top1 when SpireNet is confident
            if (forcedStart == null && spireNetTop2.Top1 != null)
            {
                if (sp.coord.Equals(spireNetTop2.Top1.coord))
                {
                    score += topTwoClose ? 4.5f : 11.0f;
                }
                else if (spireNetTop2.Top2 != null && sp.coord.Equals(spireNetTop2.Top2.coord))
                {
                    if (topTwoClose)
                    {
                        // Close top-2: allow personality + full-Act DP to swing freely between Top1 & Top2
                        score += MathF.Max(2.2f, 4.5f - logitGap * 2.1f);
                    }
                    else
                    {
                        score += 1.5f;
                    }
                }
                else if (!topTwoClose)
                {
                    // Mildly discourage off-policy branches when SpireNet strongly likes Top1
                    score -= 2.5f;
                }
            }

            // If human called out a higher-floor waypoint, strongly prefer a start that can reach it
            if (canReachWaypoint != null && canReachWaypoint.Contains(sp.coord))
            {
                score += WaypointBonus;
            }

            score += ComputeDeterministicTie(botPeerId, actIdx, floor, sp.coord, null);

            if (score > bestStartTotal)
            {
                bestStartTotal = score;
                bestStart = sp;
            }
        }

        // Reconstruct full-Act node list from bestStart -> ... -> Boss
        List<MapPoint> path = new List<MapPoint>(18);
        HashSet<MapCoord> seen = new HashSet<MapCoord>();
        MapPoint? cursor = bestStart;
        int guard = 0;
        while (cursor != null && guard++ < 32 && seen.Add(cursor.coord))
        {
            path.Add(cursor);
            if (cursor.PointType == MapPointType.Boss) break;
            bestNext.TryGetValue(cursor.coord, out cursor);
        }

        return BuildRouteRecord(run, map, seat, botPeerId, normPers, displayName, charId, path, bestStartTotal);
    }

    public static PlannedActRoute? PlanFullActRouteFromNode(
        RunState run,
        int seat,
        ulong botPeerId,
        Player? botPlayer,
        string? personality,
        string displayName,
        string charId,
        MapPoint startNode,
        HashSet<MapCoord>? vetoedCoords = null,
        MapCoord? preferredWaypoint = null)
    {
        if (run?.Map == null || startNode == null) return null;
        return PlanFullActRoute(
            run,
            seat,
            botPeerId,
            botPlayer,
            personality,
            displayName,
            charId,
            new[] { startNode },
            default,
            vetoedCoords,
            preferredWaypoint,
            forcedStart: startNode);
    }

    public static bool CanReachCoord(ActMap? map, MapPoint? start, MapCoord target)
    {
        if (map == null || start == null) return false;
        if (start.coord.Equals(target)) return true;
        HashSet<MapCoord> visited = new HashSet<MapCoord> { start.coord };
        Queue<MapPoint> q = new Queue<MapPoint>(24);
        q.Enqueue(start);
        int guard = 0;
        while (q.Count > 0 && guard++ < 128)
        {
            MapPoint cur = q.Dequeue();
            List<MapPoint> ch = GetForwardChildren(map, cur);
            for (int i = 0; i < ch.Count; i++)
            {
                MapPoint next = ch[i];
                if (next.coord.Equals(target)) return true;
                if (visited.Add(next.coord)) q.Enqueue(next);
            }
        }
        return false;
    }

    public static MapPoint? FindBestTravelableToReach(RunState run, IReadOnlyList<MapPoint> travelable, MapCoord target)
    {
        if (run?.Map == null || travelable == null || travelable.Count == 0) return null;
        for (int i = 0; i < travelable.Count; i++)
        {
            if (travelable[i].coord.Equals(target)) return travelable[i];
        }
        for (int i = 0; i < travelable.Count; i++)
        {
            if (CanReachCoord(run.Map, travelable[i], target)) return travelable[i];
        }
        return null;
    }

    /// <summary>
    /// Evaluates competing full-Act routes across active AI bots. If two bots genuinely diverge on
    /// upcoming Elites, Shops, or Campfires, returns a <see cref="RouteWarAnalysis"/> identifying
    /// Bot A, Bot B, the contested node on Bot A's path for Bot B to cross out with 'X', and a
    /// crisp, dry, numbers-grounded 2-beat route debate.
    /// </summary>
    public static RouteWarAnalysis? AnalyzeRouteWar(
        RunState run,
        IReadOnlyList<PlannedActRoute> routes,
        Random rng)
    {
        if (run == null || routes == null || routes.Count < 2) return null;

        PlannedActRoute? bestA = null;
        PlannedActRoute? bestB = null;
        MapPoint? bestContested = null;
        float bestConflictScore = 0f;

        for (int i = 0; i < routes.Count; i++)
        {
            PlannedActRoute a = routes[i];
            if (a.Nodes.Count == 0) continue;

            for (int j = i + 1; j < routes.Count; j++)
            {
                PlannedActRoute b = routes[j];
                if (b.Nodes.Count == 0) continue;

                // Evaluate divergence within the first 7 floors (where tactical routing matters most!)
                int divergeIdx = FindFirstDivergenceIndex(a.Nodes, b.Nodes);
                if (divergeIdx < 0 || divergeIdx >= 6) continue;

                // Find a high-value contested node on A's path that B avoids (within next 6 hops)
                MapPoint? contestedOnA = FindContestedNode(a, b, maxDepth: 6);
                MapPoint? contestedOnB = FindContestedNode(b, a, maxDepth: 6);

                // Prefer Bot A = first staggered drawer, Bot B = challenger who X's Bot A's contested node
                MapPoint? chosenContested = contestedOnA;
                PlannedActRoute chosenA = a;
                PlannedActRoute chosenB = b;

                if (chosenContested == null && contestedOnB != null)
                {
                    chosenA = b;
                    chosenB = a;
                    chosenContested = contestedOnB;
                }
                if (chosenContested == null) continue;

                float conflict = 1.0f;
                if (chosenContested.PointType == MapPointType.Elite) conflict += 2.5f;
                if (IsBurningOrQuestElite(chosenContested)) conflict += 1.5f;
                if (chosenContested.PointType == MapPointType.Shop || chosenContested.PointType == MapPointType.RestSite) conflict += 1.5f;
                if (!chosenA.Nodes[0].coord.Equals(chosenB.Nodes[0].coord)) conflict += 1.2f;
                if (!string.Equals(chosenA.Personality, chosenB.Personality, StringComparison.Ordinal)) conflict += 0.8f;

                if (conflict > bestConflictScore)
                {
                    bestConflictScore = conflict;
                    bestA = chosenA;
                    bestB = chosenB;
                    bestContested = chosenContested;
                }
            }
        }

        if (bestA == null || bestB == null || bestContested == null) return null;

        var (beat1, beat2) = BuildRouteDebateLines(run, bestA, bestB, bestContested, rng);
        return new RouteWarAnalysis
        {
            BotA = bestA,
            BotB = bestB,
            ContestedNodeOnA = bestContested,
            Beat1Line = beat1,
            Beat2Line = beat2,
        };
    }

    /// <summary>
    /// Computes at most 1–2 tiny contextual state marks for the open map:
    ///   - Shaky '!' beside a Burning/Quest Elite (or earliest upcoming Elite) when squad avg HP &lt; 55%
    ///   - Quick '$' beside an upcoming Shop when any teammate has &gt;= 280g
    /// </summary>
    public static List<ContextualMarkSpec> PlanContextualStateMarks(
        RunState run,
        IReadOnlyList<PlannedActRoute> routes,
        MapCoord? excludeCoord = null)
    {
        List<ContextualMarkSpec> marks = new List<ContextualMarkSpec>(2);
        if (run?.Map == null || routes == null || routes.Count == 0) return marks;

        // Compute squad avg HP and richest player gold
        float sumHp = 0f;
        int aliveCount = 0;
        int richestGold = 0;
        int richestSeat = -1;
        for (int i = 0; i < run.Players.Count; i++)
        {
            Player p = run.Players[i];
            if (p == null) continue;
            if (p.Gold > richestGold)
            {
                richestGold = p.Gold;
                richestSeat = i;
            }
            if (p.Creature != null && p.Creature.IsAlive && p.Creature.MaxHp > 0)
            {
                sumHp += (float)p.Creature.CurrentHp / p.Creature.MaxHp;
                aliveCount++;
            }
        }
        float avgHp = aliveCount > 0 ? sumHp / aliveCount : 1f;

        // 1. Shaky '!' beside Burning/Quest Elite (or nearest reachable Elite) when squad avg HP < 55%
        if (avgHp < SquadLowHpMarkThreshold)
        {
            MapPoint? dangerElite = null;
            for (int r = 0; r < routes.Count; r++)
            {
                if (routes[r].BurningEliteNode != null
                    && (!excludeCoord.HasValue || !routes[r].BurningEliteNode!.coord.Equals(excludeCoord.Value)))
                {
                    dangerElite = routes[r].BurningEliteNode;
                    break;
                }
            }
            if (dangerElite == null)
            {
                // Scan reachable map for any Burning/Quest Elite within 6 rows, or earliest Elite on routes
                MapPoint? cur = run.CurrentMapPoint;
                int curRow = cur != null ? cur.coord.row : -1;
                foreach (MapPoint pt in run.Map.GetAllMapPoints())
                {
                    if (!IsBurningOrQuestElite(pt)) continue;
                    if (pt.coord.row <= curRow || pt.coord.row > curRow + 7) continue;
                    if (excludeCoord.HasValue && pt.coord.Equals(excludeCoord.Value)) continue;
                    dangerElite = pt;
                    break;
                }
            }
            if (dangerElite != null)
            {
                // Prefer Stoic or Balanced or lowest-HP bot to draw the warning '!'
                PlannedActRoute marker = PickAnnotator(routes, preferPersonality: BotPersonality.Stoic);
                marks.Add(new ContextualMarkSpec
                {
                    Kind = ContextualMarkKind.DangerExclamation,
                    TargetNode = dangerElite,
                    AnnotatorSeat = marker.Seat,
                    AnnotatorPeerId = marker.BotPeerId,
                    AnnotatorPersonality = marker.Personality,
                });
            }
        }

        // 2. Quick '$' beside upcoming Shop when someone has >= 280g
        if (richestGold >= ShopMarkGoldThreshold)
        {
            MapPoint? shopNode = null;
            PlannedActRoute? shopRoute = null;
            for (int r = 0; r < routes.Count; r++)
            {
                if (routes[r].FirstShop != null && routes[r].Nodes.IndexOf(routes[r].FirstShop!) <= 4)
                {
                    if (!excludeCoord.HasValue || !routes[r].FirstShop!.coord.Equals(excludeCoord.Value))
                    {
                        shopNode = routes[r].FirstShop;
                        shopRoute = routes[r];
                        break;
                    }
                }
            }
            if (shopNode != null && shopRoute != null)
            {
                PlannedActRoute marker = shopRoute;
                // If the richest player is a bot in routes, let them draw the '$'
                for (int r = 0; r < routes.Count; r++)
                {
                    if (routes[r].Seat == richestSeat)
                    {
                        marker = routes[r];
                        break;
                    }
                }
                marks.Add(new ContextualMarkSpec
                {
                    Kind = ContextualMarkKind.RichShopDollar,
                    TargetNode = shopNode,
                    AnnotatorSeat = marker.Seat,
                    AnnotatorPeerId = marker.BotPeerId,
                    AnnotatorPersonality = marker.Personality,
                });
            }
        }

        return marks;
    }

    // =========================================================================
    //  Internal Scoring, Graph Traversal & Dry Debate Builder
    // =========================================================================

    private static PlannedActRoute PickAnnotator(IReadOnlyList<PlannedActRoute> routes, string preferPersonality)
    {
        for (int i = 0; i < routes.Count; i++)
        {
            if (string.Equals(routes[i].Personality, preferPersonality, StringComparison.Ordinal))
            {
                return routes[i];
            }
        }
        return routes[0];
    }

    private static float ScoreNodeForBot(MapPoint pt, in BotStateContext ctx)
    {
        MapPointType t = pt.PointType;
        bool isBurning = IsBurningOrQuestElite(pt);

        float score = t switch
        {
            MapPointType.Treasure => 1.5f,
            MapPointType.Ancient => 1.2f,
            MapPointType.RestSite => 0.9f,
            MapPointType.Shop => 0.65f,
            MapPointType.Boss => 0.5f,
            MapPointType.Unknown => 0.55f,
            MapPointType.Elite => 0.6f,
            MapPointType.Monster => 0.35f,
            _ => 0.25f,
        };

        // Universal state pulls: low HP (<50%) pulls toward Campfire, rich (>=150g) pulls toward Shop
        if (ctx.BotHpFrac < LowHpThreshold)
        {
            if (t == MapPointType.RestSite) score += 3.2f;
            else if (t == MapPointType.Elite) score -= (isBurning ? 2.8f : 1.9f);
        }
        else if (ctx.IsHealthy)
        {
            if (t == MapPointType.Elite) score += 1.4f;
        }

        if (ctx.BotGold >= RichGoldThreshold && t == MapPointType.Shop)
        {
            score += ctx.BotGold >= 260 ? 2.9f : 2.1f;
        }

        // Personality-specific full-Act weighting
        switch (ctx.Personality)
        {
            case BotPersonality.Tryhard:
                if (t == MapPointType.Elite)
                {
                    score += ctx.BotHpFrac >= 0.52f ? (isBurning ? 2.4f : 2.0f) : -0.6f;
                }
                else if (t == MapPointType.Shop && ctx.BotGold >= RichGoldThreshold)
                {
                    score += 1.35f;
                }
                else if (t == MapPointType.Unknown)
                {
                    score -= 0.15f;
                }
                break;

            case BotPersonality.Gremlin:
                if (t == MapPointType.Unknown)
                {
                    score += 1.95f;
                }
                else if (t == MapPointType.Elite)
                {
                    score += isBurning ? 3.4f : 2.0f;
                    // Gremlin still greeds Elites unless genuinely near death (<32% HP)
                    if (ctx.BotHpFrac < LowHpThreshold && ctx.BotHpFrac >= 0.32f)
                    {
                        score += 1.8f;
                    }
                }
                else if (t == MapPointType.RestSite && ctx.BotHpFrac >= 0.38f)
                {
                    score -= 1.05f;
                }
                break;

            case BotPersonality.Stoic:
                if (t == MapPointType.RestSite)
                {
                    score += ctx.BotHpFrac < 0.72f ? 2.1f : 1.1f;
                }
                else if (t == MapPointType.Elite && ctx.BotHpFrac < 0.68f)
                {
                    score -= isBurning ? 2.2f : 1.4f;
                }
                else if (t == MapPointType.Shop && ctx.BotGold >= RichGoldThreshold)
                {
                    score += 0.8f;
                }
                else if (t == MapPointType.Monster)
                {
                    score += 0.35f;
                }
                break;

            case BotPersonality.HypeMan:
                if (t == MapPointType.Elite && ctx.BotHpFrac >= 0.55f)
                {
                    score += 1.35f;
                }
                else if (t == MapPointType.Treasure || t == MapPointType.Unknown)
                {
                    score += 0.75f;
                }
                break;

            case BotPersonality.Clown:
                // Clown loves mystery '?' rooms for maximum theatrics, plus Elites when healthy
                if (t == MapPointType.Unknown)
                {
                    score += 2.35f;
                }
                else if (t == MapPointType.Elite && ctx.BotHpFrac >= 0.52f)
                {
                    score += isBurning ? 2.1f : 1.45f;
                }
                else if (t == MapPointType.Treasure)
                {
                    score += 0.85f;
                }
                break;

            default: // Balanced
                if (t == MapPointType.Elite && ctx.IsHealthy) score += 0.75f;
                if (t == MapPointType.RestSite && ctx.AvgPartyHpFrac < 0.65f) score += 1.1f;
                break;
        }

        return score;
    }

    private static float ScoreEdgeSynergy(MapPoint from, MapPoint to, in BotStateContext ctx)
    {
        float bonus = 0f;
        // Elite -> Campfire is a classic strong line
        if (from.PointType == MapPointType.Elite && to.PointType == MapPointType.RestSite)
        {
            bonus += 1.35f;
        }
        // Back-to-back Elites when hurt is sketchy (except for Chaos Gremlin)
        if (from.PointType == MapPointType.Elite && to.PointType == MapPointType.Elite
            && ctx.BotHpFrac < 0.65f
            && !string.Equals(ctx.Personality, BotPersonality.Gremlin, StringComparison.Ordinal))
        {
            bonus -= 1.4f;
        }
        // Shop right before an Elite when rich lets you buy potions/relics for the fight
        if (from.PointType == MapPointType.Shop && to.PointType == MapPointType.Elite && ctx.IsRich)
        {
            bonus += 0.9f;
        }
        return bonus;
    }

    private static PlannedActRoute BuildRouteRecord(
        RunState run,
        ActMap map,
        int seat,
        ulong botPeerId,
        string personality,
        string displayName,
        string charId,
        List<MapPoint> nodes,
        float totalScore)
    {
        int elitesBeforeFire = 0;
        bool seenFire = false;
        int totalElites = 0;
        int burningElites = 0;
        int totalShops = 0;
        int totalFires = 0;
        int totalUnknowns = 0;
        MapPoint? firstElite = null;
        int firstEliteFloor = 0;
        MapPoint? firstShop = null;
        int firstShopFloor = 0;
        MapPoint? firstFire = null;
        int firstFireFloor = 0;
        MapPoint? burningNode = null;

        for (int i = 0; i < nodes.Count; i++)
        {
            MapPoint mp = nodes[i];
            switch (mp.PointType)
            {
                case MapPointType.Elite:
                    totalElites++;
                    if (!seenFire) elitesBeforeFire++;
                    if (firstElite == null)
                    {
                        firstElite = mp;
                        firstEliteFloor = EstimateFloorNumber(run, map, mp);
                    }
                    if (IsBurningOrQuestElite(mp))
                    {
                        burningElites++;
                        burningNode ??= mp;
                    }
                    break;
                case MapPointType.RestSite:
                    totalFires++;
                    if (!seenFire)
                    {
                        seenFire = true;
                        firstFire = mp;
                        firstFireFloor = EstimateFloorNumber(run, map, mp);
                    }
                    break;
                case MapPointType.Shop:
                    totalShops++;
                    if (firstShop == null)
                    {
                        firstShop = mp;
                        firstShopFloor = EstimateFloorNumber(run, map, mp);
                    }
                    break;
                case MapPointType.Unknown:
                    totalUnknowns++;
                    break;
            }
        }

        return new PlannedActRoute
        {
            Seat = seat,
            BotPeerId = botPeerId,
            Personality = personality,
            DisplayName = displayName,
            CharId = charId,
            Nodes = nodes,
            TotalScore = totalScore,
            ElitesBeforeFirstCampfire = elitesBeforeFire,
            TotalElites = totalElites,
            BurningElites = burningElites,
            TotalShops = totalShops,
            TotalCampfires = totalFires,
            TotalUnknowns = totalUnknowns,
            FirstElite = firstElite,
            FirstEliteFloor = firstEliteFloor,
            FirstShop = firstShop,
            FirstShopFloor = firstShopFloor,
            FirstCampfire = firstFire,
            FirstCampfireFloor = firstFireFloor,
            BurningEliteNode = burningNode,
        };
    }

    private static int FindFirstDivergenceIndex(IReadOnlyList<MapPoint> a, IReadOnlyList<MapPoint> b)
    {
        int len = Math.Min(a.Count, b.Count);
        for (int i = 0; i < len; i++)
        {
            if (!a[i].coord.Equals(b[i].coord)) return i;
        }
        return -1;
    }

    private static MapPoint? FindContestedNode(PlannedActRoute a, PlannedActRoute b, int maxDepth)
    {
        int limit = Math.Min(a.Nodes.Count, maxDepth);
        MapPoint? bestElite = null;
        MapPoint? bestShopOrFire = null;
        MapPoint? firstDiverged = null;

        for (int i = 0; i < limit; i++)
        {
            MapPoint pt = a.Nodes[i];
            if (pt.PointType == MapPointType.Boss) continue;
            if (b.ContainsCoord(pt.coord)) continue;

            firstDiverged ??= pt;
            if (pt.PointType == MapPointType.Elite)
            {
                if (bestElite == null || IsBurningOrQuestElite(pt))
                {
                    bestElite = pt;
                    if (IsBurningOrQuestElite(pt)) break;
                }
            }
            else if ((pt.PointType == MapPointType.Shop || pt.PointType == MapPointType.RestSite) && bestShopOrFire == null)
            {
                bestShopOrFire = pt;
            }
        }

        return bestElite ?? bestShopOrFire ?? firstDiverged;
    }

    private static (string Beat1, string Beat2) BuildRouteDebateLines(
        RunState run,
        PlannedActRoute botA,
        PlannedActRoute botB,
        MapPoint contestedOnA,
        Random rng)
    {
        Player? pA = (botA.Seat >= 0 && botA.Seat < run.Players.Count) ? run.Players[botA.Seat] : null;
        Player? pB = (botB.Seat >= 0 && botB.Seat < run.Players.Count) ? run.Players[botB.Seat] : null;

        int hpA = pA?.Creature?.CurrentHp ?? 50;
        int maxA = pA?.Creature?.MaxHp ?? 80;
        int goldA = pA?.Gold ?? 0;

        int hpB = pB?.Creature?.CurrentHp ?? 50;
        int maxB = pB?.Creature?.MaxHp ?? 80;
        float fracB = maxB > 0 ? (float)hpB / maxB : 1f;
        int goldB = pB?.Gold ?? 0;

        int contestedFloor = EstimateFloorNumber(run, run.Map, contestedOnA);

        // Scenario 1: Bot A wants an Elite line, Bot B objects (especially low HP or multiple elites before campfire)
        if (contestedOnA.PointType == MapPointType.Elite)
        {
            bool burning = IsBurningOrQuestElite(contestedOnA);
            string beat1;
            if (botA.ElitesBeforeFirstCampfire >= 2)
            {
                beat1 = rng.Next(2) == 0
                    ? $"{botA.ElitesBeforeFirstCampfire} elites before a campfire while i'm at {hpB} hp is crazy"
                    : $"{botA.ElitesBeforeFirstCampfire} elites before fire at {hpB}/{maxB} hp? hard pass";
            }
            else if (burning)
            {
                beat1 = fracB < 0.65f
                    ? $"burning elite on f{contestedFloor} at {hpB} hp is a throw"
                    : $"we don't need that burning elite on f{contestedFloor}";
            }
            else if (botB.FirstCampfire != null && fracB < 0.65f)
            {
                beat1 = $"at {hpB} hp, i'm taking the f{botB.FirstCampfireFloor} campfire over that elite";
            }
            else if (botB.FirstShop != null && goldB >= RichGoldThreshold)
            {
                beat1 = $"i've got {goldB}g, shop on f{botB.FirstShopFloor} over that f{contestedFloor} elite";
            }
            else
            {
                beat1 = $"skipping the f{contestedFloor} elite, we're at {hpB} hp";
            }

            string beat2;
            if (botA.FirstShop != null && botA.FirstShopFloor <= contestedFloor + 2)
            {
                beat2 = $"shop on f{botA.FirstShopFloor} fixes it, trust";
            }
            else if (botA.FirstCampfire != null && botA.FirstCampfireFloor <= contestedFloor + 2)
            {
                beat2 = $"campfire right after on f{botA.FirstCampfireFloor}, we live";
            }
            else if (string.Equals(botA.Personality, BotPersonality.Gremlin, StringComparison.Ordinal))
            {
                beat2 = rng.Next(2) == 0
                    ? "just don't low-roll, free relic"
                    : "hp is a resource, send it";
            }
            else if (string.Equals(botA.Personality, BotPersonality.Tryhard, StringComparison.Ordinal))
            {
                beat2 = $"need relics before the boss, f{contestedFloor} pays out";
            }
            else
            {
                beat2 = "we scale now or die to the boss, trust";
            }

            return (beat1, beat2);
        }

        // Scenario 2: Bot A wants a Campfire (safe), Bot B pushes Elites / Shops
        if (contestedOnA.PointType == MapPointType.RestSite)
        {
            string beat1;
            if (botB.TotalElites > botA.TotalElites && botB.FirstElite != null)
            {
                beat1 = $"{botB.TotalElites} elites on my line and you're dodging to f{contestedFloor} fire";
            }
            else if (botB.FirstShop != null && goldB >= RichGoldThreshold)
            {
                beat1 = $"sitting on {goldB}g, why are we camping f{contestedFloor} instead of f{botB.FirstShopFloor} shop";
            }
            else
            {
                beat1 = $"f{contestedFloor} campfire is way too passive here";
            }

            string beat2 = hpA < maxA * 0.60f
                ? $"i'm at {hpA}/{maxA} hp, not donating the run"
                : $"one bad draw and we're cooked, taking f{contestedFloor} fire";

            return (beat1, beat2);
        }

        // Scenario 3: Bot A wants a Shop, Bot B wants something else
        if (contestedOnA.PointType == MapPointType.Shop)
        {
            string beat1;
            if (botB.FirstElite != null && botB.TotalElites > botA.TotalElites)
            {
                beat1 = $"f{contestedFloor} shop over the f{botB.FirstEliteFloor} elite is soft";
            }
            else if (goldB < 110)
            {
                beat1 = $"i have {goldB}g, that f{contestedFloor} shop does nothing for me";
            }
            else
            {
                beat1 = $"skipping f{contestedFloor} shop, better nodes on my side";
            }

            string beat2 = goldA >= RichGoldThreshold
                ? $"i'm holding {goldA}g, one remove or potion pays for it"
                : $"shop on f{contestedFloor} lines up cleaner with the rest of the act";

            return (beat1, beat2);
        }

        // Scenario 4: General divergence (Unknown / Monster / left vs right branch)
        string aLabel = FormatShortRoom(contestedOnA.PointType);
        string bLabel = botB.NextFloorNode != null ? FormatShortRoom(botB.NextFloorNode.PointType) : "my line";
        int nextFloor = EstimateFloorNumber(run, run.Map, botB.Nodes[0]);
        string genBeat1 = botB.FirstCampfire != null && fracB < 0.60f
            ? $"my line hits fire on f{botB.FirstCampfireFloor}, i'm at {hpB} hp"
            : $"skipping f{contestedFloor} {aLabel}, taking {bLabel} on f{nextFloor}";
        string genBeat2 = botA.FirstShop != null
            ? $"my side sets up f{botA.FirstShopFloor} shop, trust"
            : botA.TotalElites > botB.TotalElites
                ? $"{botA.TotalElites} elites on this side, way higher ceiling"
                : "this line stays open all act, watch";
        return (genBeat1, genBeat2);
    }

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

    public static List<MapPoint> GetForwardChildren(ActMap map, MapPoint pt)
    {
        List<MapPoint> list = new List<MapPoint>(4);
        if (pt == null || pt.PointType == MapPointType.Boss) return list;

        if (pt.Children != null)
        {
            foreach (MapPoint c in pt.Children)
            {
                if (c != null && !c.coord.Equals(pt.coord))
                {
                    if (c.PointType == MapPointType.Boss || c.coord.row > pt.coord.row)
                    {
                        list.Add(c);
                    }
                }
            }
        }

        // Defensively connect last regular row to BossMapPoint if Children didn't include it
        if (list.Count == 0 && map?.BossMapPoint != null && !map.BossMapPoint.coord.Equals(pt.coord))
        {
            int rowCount = SafeGetRowCount(map);
            if (rowCount > 0 && pt.coord.row >= rowCount - 1)
            {
                list.Add(map.BossMapPoint);
            }
        }

        if (list.Count > 1)
        {
            list.Sort((a, b) =>
            {
                int rowCmp = a.coord.row.CompareTo(b.coord.row);
                return rowCmp != 0 ? rowCmp : a.coord.col.CompareTo(b.coord.col);
            });
        }
        return list;
    }

    private static int SafeGetRowCount(ActMap map)
    {
        try
        {
            return map.GetRowCount();
        }
        catch
        {
            return 15;
        }
    }

    private static int NodeOrderRow(ActMap map, MapPoint pt)
    {
        if (pt.PointType == MapPointType.Boss)
        {
            return Math.Max(pt.coord.row, SafeGetRowCount(map) + 1);
        }
        return pt.coord.row;
    }

    private static float ComputeDeterministicTie(ulong botPeerId, int actIdx, int floor, MapCoord c1, MapCoord? c2)
    {
        unchecked
        {
            ulong h = botPeerId * 0x9E3779B97F4A7C15UL;
            h ^= (ulong)(uint)((actIdx * 397) ^ (floor * 31)) * 0xBF58476D1CE4E5B9UL;
            h ^= (ulong)(uint)((c1.row << 16) ^ c1.col) * 0x94D049BB133111EBUL;
            if (c2.HasValue)
            {
                h ^= (ulong)(uint)((c2.Value.row << 16) ^ c2.Value.col) * 0xD6E8FEB86659FD93UL;
            }
            h += 0x9E3779B97F4A7C15UL;
            h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            h ^= h >> 31;
            return ((h & 0xFFFFUL) / 65535f) * 0.22f;
        }
    }
}
