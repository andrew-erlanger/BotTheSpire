using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Tutor;

namespace BotTheSpire.Driver;

public enum MapStrokeIntent
{
    None,
    RouteTrace,
    NodeVeto,
    NodeCallout,
    ArtisticDoodle,
    QuestionMarkHelp,
}

public sealed class MapStrokeClassification
{
    public MapStrokeIntent Intent { get; init; } = MapStrokeIntent.None;
    public MapPoint? TargetNode { get; init; }
    public MapPoint? ResolvedNextFloorNode { get; init; }
    public List<MapPoint> TracedPath { get; init; } = new List<MapPoint>();
    public Rect2 CombinedBounds { get; init; }
    public MapDoodleCoordinator.CompletedStroke? PrimaryStroke { get; init; }
    public bool IsInMargin { get; init; }
    public bool IsArrowCallout { get; init; }
    public bool IsVetoCross { get; init; }
    public bool IsDrawnTopDown { get; init; }
    public float EdgeAdherence { get; init; }
    public Rect2 MapNodeBounds { get; init; }
    public bool IsSusDoodle { get; init; }
}

/// <summary>
/// Map-Graph Tactical vs. Artistic Stroke Classifier.
/// Projects STS2's exact 2D <see cref="MapPoint"/> screen coordinates and <see cref="ActMap"/>
/// directed edges into <see cref="NMapDrawings"/> local space and classifies a debounced human
/// drawing burst (~650ms idle pause) cleanly into one of 4 intents:
///   1. <see cref="MapStrokeIntent.RouteTrace"/> — stroke(s) pass within node radius along &gt;= 2
///      connected upward nodes following valid map edges (&gt;= 62% edge adherence).
///   2. <see cref="MapStrokeIntent.NodeVeto"/> — 2-stroke 'X' or dense scribble centered directly
///      on a specific unvisited node.
///   3. <see cref="MapStrokeIntent.NodeCallout"/> — closed circle around 1 node or directional
///      arrow ending on 1 node.
///   4. <see cref="MapStrokeIntent.ArtisticDoodle"/> — off-graph strokes in empty margins or wild
///      cross-map strokes ignoring nodes — routed cleanly to SketchClassifier, NEVER misread as a map vote!
/// </summary>
public static class MapStrokeClassifier
{
    // Idle pause after pen-up before classifying a human stroke batch
    public const ulong IdleDebounceMs = 650UL;

    // Documented classification thresholds (in NMapDrawings local pixel coordinates)
    public const float MinNodeHitRadiusPx = 46f;
    public const float NodeHitRadiusScale = 1.20f;
    public const float EdgeCorridorRadiusPx = 48f;
    public const float MinRouteEdgeAdherence = 0.62f;
    public const float MaxRouteLengthRatio = 2.30f;
    public const float MinVetoCrossDotCos = 0.90f; // >= ~26 deg crossing angle
    public const float MinVetoScribbleLenDiagRatio = 2.55f;
    public const float MinVetoScribbleTurnRad = 9.2f;
    public const float MinArtisticInkPx = 75f;

    public readonly struct ProjectedNode
    {
        public MapPoint Point { get; init; }
        public Vector2 Center { get; init; }
        public float Radius { get; init; }
        public bool IsTravelable { get; init; }
        public bool IsVisited { get; init; }
        public bool IsCurrent { get; init; }
        public bool IsOnBotRoute { get; init; }
    }

    public sealed class MapGraphProjection
    {
        public readonly List<ProjectedNode> Nodes = new List<ProjectedNode>(80);
        public readonly Dictionary<MapCoord, int> IndexByCoord = new Dictionary<MapCoord, int>(80);
        public readonly List<List<int>> ForwardAdj = new List<List<int>>(80);
        public Rect2 NodeBounds;
        public bool HasBounds;
    }

    /// <summary>
    /// Builds a one-shot 2D projection of the current Act map into <paramref name="drawings"/> local space.
    /// Called ONLY when a debounced human stroke batch finishes (never per-frame!).
    /// </summary>
    public static MapGraphProjection? BuildGraphProjection(
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        IReadOnlyList<MapPoint> travelable,
        HashSet<MapCoord>? botRouteCoords = null)
    {
        if (run?.Map == null || mapScreen == null || drawings == null) return null;
        if (!GodotObject.IsInstanceValid(mapScreen) || !GodotObject.IsInstanceValid(drawings)) return null;

        MapGraphProjection proj = new MapGraphProjection();
        HashSet<MapCoord> travelSet = new HashSet<MapCoord>();
        for (int i = 0; i < travelable.Count; i++)
        {
            if (travelable[i] != null) travelSet.Add(travelable[i].coord);
        }

        HashSet<MapCoord> visitedSet = new HashSet<MapCoord>();
        if (run.VisitedMapCoords != null)
        {
            for (int i = 0; i < run.VisitedMapCoords.Count; i++)
            {
                visitedSet.Add(run.VisitedMapCoords[i]);
            }
        }
        MapCoord? curCoord = run.CurrentMapCoord;

        Transform2D drawInv;
        try
        {
            drawInv = drawings.GetGlobalTransform().Inverse();
        }
        catch
        {
            return null;
        }

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;

        void TryAddPoint(MapPoint? mp)
        {
            if (mp == null || proj.IndexByCoord.ContainsKey(mp.coord)) return;
            NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, mp);
            if (ui == null || !GodotObject.IsInstanceValid(ui)) return;

            try
            {
                Transform2D ptXf = ui.GetGlobalTransform();
                Vector2 localCenter = ui.PivotOffset.LengthSquared() > 0.01f ? ui.PivotOffset : ui.Size * 0.5f;
                Vector2 center = drawInv * (ptXf * localCenter);
                if (!float.IsFinite(center.X) || !float.IsFinite(center.Y)) return;

                float halfSpan = MathF.Max(ui.Size.X, ui.Size.Y) * 0.5f;
                if (halfSpan < 20f) halfSpan = 34f;
                Vector2 edgePt = drawInv * (ptXf * (localCenter + new Vector2(halfSpan, 0f)));
                float radius = mp.PointType == MapPointType.Boss
                    ? Math.Clamp(center.DistanceTo(edgePt), 48f, 115f)
                    : Math.Clamp(center.DistanceTo(edgePt), 26f, 62f);

                int idx = proj.Nodes.Count;
                proj.IndexByCoord[mp.coord] = idx;
                proj.Nodes.Add(new ProjectedNode
                {
                    Point = mp,
                    Center = center,
                    Radius = radius,
                    IsTravelable = travelSet.Contains(mp.coord),
                    IsVisited = visitedSet.Contains(mp.coord),
                    IsCurrent = curCoord.HasValue && curCoord.Value.Equals(mp.coord),
                    IsOnBotRoute = botRouteCoords != null && botRouteCoords.Contains(mp.coord),
                });
                proj.ForwardAdj.Add(new List<int>(4));

                if (center.X < minX) minX = center.X;
                if (center.Y < minY) minY = center.Y;
                if (center.X > maxX) maxX = center.X;
                if (center.Y > maxY) maxY = center.Y;
            }
            catch
            {
                // Defensively ignore any disposed or invalid UI node across STS2 versions
            }
        }

        try
        {
            foreach (MapPoint mp in run.Map.GetAllMapPoints())
            {
                TryAddPoint(mp);
            }
            TryAddPoint(run.Map.BossMapPoint);
            TryAddPoint(run.Map.SecondBossMapPoint);
            TryAddPoint(run.Map.StartingMapPoint);
        }
        catch (Exception e)
        {
            Log.Warn($"[MapStrokeClassifier] Graph projection scan error: {e.Message}");
        }

        if (proj.Nodes.Count == 0) return null;

        proj.HasBounds = minX < maxX && minY < maxY;
        proj.NodeBounds = proj.HasBounds
            ? new Rect2(minX, minY, maxX - minX, maxY - minY)
            : default;

        // Wire directed upward edges from ActMap
        for (int i = 0; i < proj.Nodes.Count; i++)
        {
            MapPoint pt = proj.Nodes[i].Point;
            List<MapPoint> children = MapRoutePlanner.GetForwardChildren(run.Map, pt);
            for (int j = 0; j < children.Count; j++)
            {
                if (proj.IndexByCoord.TryGetValue(children[j].coord, out int toIdx) && toIdx != i)
                {
                    proj.ForwardAdj[i].Add(toIdx);
                }
            }
        }

        return proj;
    }

    /// <summary>
    /// Classifies a completed human stroke batch after the ~650ms idle pause into one of
    /// <see cref="MapStrokeIntent.RouteTrace"/>, <see cref="MapStrokeIntent.NodeVeto"/>,
    /// <see cref="MapStrokeIntent.NodeCallout"/>, <see cref="MapStrokeIntent.ArtisticDoodle"/>,
    /// or <see cref="MapStrokeIntent.None"/>.
    /// </summary>
    public static MapStrokeClassification ClassifyBatch(
        RunState run,
        MapGraphProjection proj,
        IReadOnlyList<MapPoint> travelable,
        IReadOnlyList<MapDoodleCoordinator.CompletedStroke> batch,
        bool allowQuestionMarkHelp = false)
    {
        if (batch == null || batch.Count == 0 || proj == null || proj.Nodes.Count == 0)
        {
            return new MapStrokeClassification { Intent = MapStrokeIntent.None };
        }

        Rect2 combinedBounds = ComputeUnionBounds(batch, out float combinedLen, out MapDoodleCoordinator.CompletedStroke primaryStroke);
        Vector2 batchCenter = combinedBounds.GetCenter();
        bool isInMargin = proj.HasBounds && !proj.NodeBounds.Grow(44f).HasPoint(batchCenter);

        // 0. SusDoodle Guard: check rotation-invariant pure-C# phallic geometry BEFORE tactical intents
        //    so a doodle drawn right over map nodes is NEVER hijacked as NodeCallout, RouteTrace, or NodeVeto!
        if (TryDetectSusDoodleBatch(batch))
        {
            return new MapStrokeClassification
            {
                Intent = MapStrokeIntent.ArtisticDoodle,
                CombinedBounds = combinedBounds,
                PrimaryStroke = primaryStroke,
                IsInMargin = isInMargin,
                MapNodeBounds = proj.NodeBounds,
                IsSusDoodle = true,
            };
        }

        // 1. NodeVeto: 'X' (2 intersecting strokes) or dense scribble centered directly on a specific node
        if (TryDetectNodeVeto(proj, batch, out MapPoint? vetoedNode, out bool isCross))
        {
            return new MapStrokeClassification
            {
                Intent = MapStrokeIntent.NodeVeto,
                TargetNode = vetoedNode,
                CombinedBounds = combinedBounds,
                PrimaryStroke = primaryStroke,
                IsVetoCross = isCross,
                IsInMargin = isInMargin,
                MapNodeBounds = proj.NodeBounds,
            };
        }

        // 2. RouteTrace: stroke(s) pass within node radius along >= 2 connected upward (or top-down!) nodes on valid MapEdges
        if (TryDetectRouteTrace(run, proj, travelable, batch, out List<MapPoint> tracedPath, out MapPoint? nextFloor, out float adherence, out bool isDrawnTopDown))
        {
            return new MapStrokeClassification
            {
                Intent = MapStrokeIntent.RouteTrace,
                TargetNode = tracedPath[0],
                ResolvedNextFloorNode = nextFloor,
                TracedPath = tracedPath,
                CombinedBounds = combinedBounds,
                PrimaryStroke = primaryStroke,
                EdgeAdherence = adherence,
                IsDrawnTopDown = isDrawnTopDown,
                IsInMargin = isInMargin,
                MapNodeBounds = proj.NodeBounds,
            };
        }

        // 3. NodeCallout: closed circle around 1 node OR directional arrow ending on 1 node
        if (TryDetectNodeCallout(run, proj, travelable, batch, out MapPoint? calledNode, out MapPoint? calloutNextFloor, out bool isArrow))
        {
            return new MapStrokeClassification
            {
                Intent = MapStrokeIntent.NodeCallout,
                TargetNode = calledNode,
                ResolvedNextFloorNode = calloutNextFloor,
                CombinedBounds = combinedBounds,
                PrimaryStroke = primaryStroke,
                IsArrowCallout = isArrow,
                IsInMargin = isInMargin,
                MapNodeBounds = proj.NodeBounds,
            };
        }

        // 3.5. QuestionMarkHelp: handwritten '?' drawn anywhere on the map when Live Tutor is active ("I'm stuck, guide me!")
        if (allowQuestionMarkHelp && TryDetectQuestionMarkHelp(batch))
        {
            return new MapStrokeClassification
            {
                Intent = MapStrokeIntent.QuestionMarkHelp,
                CombinedBounds = combinedBounds,
                PrimaryStroke = primaryStroke,
                IsInMargin = isInMargin,
                MapNodeBounds = proj.NodeBounds,
            };
        }

        // 4. ArtisticDoodle: off-graph strokes in empty margins or wild strokes cutting across non-edge space
        if (combinedLen >= MinArtisticInkPx || (batch.Count >= 2 && combinedLen >= 55f))
        {
            return new MapStrokeClassification
            {
                Intent = MapStrokeIntent.ArtisticDoodle,
                CombinedBounds = combinedBounds,
                PrimaryStroke = primaryStroke,
                IsInMargin = isInMargin,
                MapNodeBounds = proj.NodeBounds,
            };
        }

        return new MapStrokeClassification
        {
            Intent = MapStrokeIntent.None,
            CombinedBounds = combinedBounds,
            PrimaryStroke = primaryStroke,
            MapNodeBounds = proj.NodeBounds,
        };
    }

    // =========================================================================
    //  Intent 2: NodeVeto ('X' or dense scribble centered on a node)
    // =========================================================================

    private static bool TryDetectNodeVeto(
        MapGraphProjection proj,
        IReadOnlyList<MapDoodleCoordinator.CompletedStroke> batch,
        out MapPoint? vetoedNode,
        out bool isCross)
    {
        vetoedNode = null;
        isCross = false;

        // A. 2-stroke 'X' centered over a node
        if (batch.Count >= 2)
        {
            float bestScore = float.MaxValue;
            MapPoint? bestNode = null;

            for (int i = 0; i < batch.Count; i++)
            {
                var s1 = batch[i];
                if (!IsStraightVetoBar(s1)) continue;

                for (int j = i + 1; j < batch.Count; j++)
                {
                    var s2 = batch[j];
                    if (!IsStraightVetoBar(s2)) continue;

                    // Crossing angle check (>= ~26 deg)
                    Vector2 d1 = (s1.End - s1.Start).Normalized();
                    Vector2 d2 = (s2.End - s2.Start).Normalized();
                    if (MathF.Abs(d1.Dot(d2)) > MinVetoCrossDotCos) continue;

                    // Verify the two bars actually intersect (checking resampled segments or endpoints)
                    if (!TryFindStrokeIntersection(s1, s2, out Vector2 xPt)) continue;

                    // Find the closest unvisited node centered on the 'X'
                    for (int n = 0; n < proj.Nodes.Count; n++)
                    {
                        ProjectedNode node = proj.Nodes[n];
                        if (node.IsVisited && !node.IsTravelable) continue;
                        if (node.IsCurrent) continue;

                        float maxDist = MathF.Max(node.Radius * 1.35f, 54f);
                        float dX = node.Center.DistanceTo(xPt);
                        if (dX > maxDist) continue;

                        // Both bars must stay reasonably centered around the node (not cross-map slashes)
                        float dC1 = node.Center.DistanceTo(s1.Centroid);
                        float dC2 = node.Center.DistanceTo(s2.Centroid);
                        if (dC1 > 98f || dC2 > 98f) continue;

                        // Slight preference for nodes currently on a bot's drawn route or travelable
                        float score = dX - (node.IsOnBotRoute ? 18f : 0f) - (node.IsTravelable ? 10f : 0f);
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestNode = node.Point;
                        }
                    }
                }
            }

            if (bestNode != null)
            {
                vetoedNode = bestNode;
                isCross = true;
                return true;
            }
        }

        // B. Dense scribble tightly centered over a single unvisited node
        for (int i = batch.Count - 1; i >= 0; i--)
        {
            var s = batch[i];
            if (s.Diag < 28f || s.Diag > 185f) continue;
            if (s.PathLength < MinVetoScribbleLenDiagRatio * s.Diag) continue;
            if (s.TotalAbsTurn < MinVetoScribbleTurnRad) continue;

            // Distinguish a tight scribble from a clean circle: a circle has PathLength / avgDiam ~ 3.14 and TotalAbsTurn ~ 6.28
            // Require either high TotalAbsTurn >= 10.5 or high length/diag ratio >= 3.0 with sharp reversals
            float avgDiam = 0.5f * (s.MajorSpan + s.MinorSpan);
            bool looksLikeCleanLoop = MapDoodleCoordinator.IsClosedLoopCandidate(s) && s.TotalAbsTurn < 10.2f;
            if (looksLikeCleanLoop) continue;
            if (avgDiam > 1f && s.TotalAbsTurn < 10.2f && s.PathLength / avgDiam < 3.4f) continue;

            int bestIdx = FindBestNodeForPoint(proj, s.Centroid, maxScale: 1.25f, minPx: 54f, allowVisited: false);
            if (bestIdx < 0) continue;

            ProjectedNode node = proj.Nodes[bestIdx];
            float tightRadius = node.Radius * 1.95f + 24f;
            int inside = 0;
            for (int k = 0; k < s.Resampled.Length; k++)
            {
                if (s.Resampled[k].DistanceTo(node.Center) <= tightRadius) inside++;
            }
            if ((float)inside / Math.Max(1, s.Resampled.Length) >= 0.72f)
            {
                vetoedNode = node.Point;
                isCross = false;
                return true;
            }
        }

        return false;
    }

    internal static bool IsStraightVetoBar(MapDoodleCoordinator.CompletedStroke s)
    {
        float direct = s.Start.DistanceTo(s.End);
        if (direct < 24f || direct > 235f) return false;
        if (s.PathLength > 1.48f * direct + 20f) return false;
        if (s.TotalAbsTurn > 2.8f) return false;
        return true;
    }

    // =========================================================================
    //  Intent 1: RouteTrace (>= 2 connected upward nodes along valid MapEdges)
    // =========================================================================

    private static bool TryDetectRouteTrace(
        RunState run,
        MapGraphProjection proj,
        IReadOnlyList<MapPoint> travelable,
        IReadOnlyList<MapDoodleCoordinator.CompletedStroke> batch,
        out List<MapPoint> tracedPath,
        out MapPoint? resolvedNextFloor,
        out float bestAdherence,
        out bool isDrawnTopDown)
    {
        tracedPath = new List<MapPoint>();
        resolvedNextFloor = null;
        bestAdherence = 0f;
        isDrawnTopDown = false;

        // Gather ordered sample points across the batch (handling both single continuous traces
        // and multi-stroke upward chained traces, excluding tiny arrowhead ticks at the end)
        List<Vector2> allPts = new List<Vector2>(96);
        float totalStrokeLen = 0f;
        for (int i = 0; i < batch.Count; i++)
        {
            var s = batch[i];
            totalStrokeLen += s.PathLength;
            for (int k = 0; k < s.Resampled.Length; k++)
            {
                allPts.Add(s.Resampled[k]);
            }
        }
        if (allPts.Count < 4) return false;

        // Collect all nodes grazed within node hit radius along the stroke(s), recording earliest sample index
        List<(int NodeIdx, int FirstSampleIdx)> hits = new List<(int, int)>(16);
        Dictionary<int, int> seenPos = new Dictionary<int, int>(16);

        for (int p = 0; p < allPts.Count; p++)
        {
            Vector2 pt = allPts[p];
            int nearestIdx = -1;
            float nearestDist = float.MaxValue;
            for (int n = 0; n < proj.Nodes.Count; n++)
            {
                ProjectedNode node = proj.Nodes[n];
                float r = MathF.Max(node.Radius * NodeHitRadiusScale, MinNodeHitRadiusPx);
                float d = pt.DistanceTo(node.Center);
                if (d <= r && d < nearestDist)
                {
                    nearestDist = d;
                    nearestIdx = n;
                }
            }
            if (nearestIdx >= 0 && !seenPos.ContainsKey(nearestIdx))
            {
                seenPos[nearestIdx] = p;
                hits.Add((nearestIdx, p));
            }
        }

        if (hits.Count < 2) return false;

        // Sort candidate hit nodes upward by map row (so even slight jitter or multi-stroke ordering resolves upward edges cleanly)
        hits.Sort((a, b) =>
        {
            MapPoint pa = proj.Nodes[a.NodeIdx].Point;
            MapPoint pb = proj.Nodes[b.NodeIdx].Point;
            int ra = pa.PointType == MapPointType.Boss ? 999 : pa.coord.row;
            int rb = pb.PointType == MapPointType.Boss ? 999 : pb.coord.row;
            int cmp = ra.CompareTo(rb);
            return cmp != 0 ? cmp : a.FirstSampleIdx.CompareTo(b.FirstSampleIdx);
        });

        // Longest valid connected upward chain over the hit nodes (also bridging 1 intermediate node if grazed)
        int m = hits.Count;
        int[] dpLen = new int[m];
        int[] dpPrev = new int[m];
        int[] dpBridge = new int[m]; // optional intermediate node index for 2-hop bridge
        for (int i = 0; i < m; i++)
        {
            dpLen[i] = 1;
            dpPrev[i] = -1;
            dpBridge[i] = -1;
        }

        for (int i = 0; i < m; i++)
        {
            int u = hits[i].NodeIdx;
            List<int> adjU = proj.ForwardAdj[u];
            for (int j = i + 1; j < m; j++)
            {
                int v = hits[j].NodeIdx;
                if (adjU.Contains(v))
                {
                    if (dpLen[i] + 1 > dpLen[j])
                    {
                        dpLen[j] = dpLen[i] + 1;
                        dpPrev[j] = i;
                        dpBridge[j] = -1;
                    }
                }
                else
                {
                    // Check 1-hop bridge u -> mid -> v ONLY if the stroke passed close to mid
                    int bridgeNode = -1;
                    for (int k = 0; k < adjU.Count; k++)
                    {
                        int mid = adjU[k];
                        if (proj.ForwardAdj[mid].Contains(v))
                        {
                            Vector2 midPos = proj.Nodes[mid].Center;
                            if (MinDistToPolyline(midPos, allPts) <= 56f)
                            {
                                bridgeNode = mid;
                                break;
                            }
                        }
                    }
                    if (bridgeNode >= 0 && dpLen[i] + 2 > dpLen[j])
                    {
                        dpLen[j] = dpLen[i] + 2;
                        dpPrev[j] = i;
                        dpBridge[j] = bridgeNode;
                    }
                }
            }
        }

        // Find best chain ending (prefer longest chain; tie-break by reachability from travelable nodes)
        int bestEnd = -1;
        int bestChainLen = 1;
        for (int i = 0; i < m; i++)
        {
            if (dpLen[i] > bestChainLen)
            {
                bestChainLen = dpLen[i];
                bestEnd = i;
            }
        }
        if (bestEnd < 0 || bestChainLen < 2) return false;

        // Reconstruct node indices along the upward connected chain
        List<int> chainIdx = new List<int>(bestChainLen);
        int cur = bestEnd;
        while (cur >= 0)
        {
            chainIdx.Add(hits[cur].NodeIdx);
            if (dpBridge[cur] >= 0) chainIdx.Add(dpBridge[cur]);
            cur = dpPrev[cur];
        }
        chainIdx.Reverse();
        if (chainIdx.Count < 2) return false;

        // Verify upward progression
        MapPoint firstPt = proj.Nodes[chainIdx[0]].Point;
        MapPoint lastPt = proj.Nodes[chainIdx[chainIdx.Count - 1]].Point;
        if (lastPt.PointType != MapPointType.Boss && lastPt.coord.row <= firstPt.coord.row)
        {
            return false;
        }

        // Anti-false-positive check 1: Edge adherence (>= 62% of stroke samples within EdgeCorridorRadiusPx of chain edges)
        float mapPathLen = 0f;
        for (int i = 1; i < chainIdx.Count; i++)
        {
            mapPathLen += proj.Nodes[chainIdx[i - 1]].Center.DistanceTo(proj.Nodes[chainIdx[i]].Center);
        }
        if (mapPathLen < 35f) return false;

        int onEdgeCount = 0;
        for (int p = 0; p < allPts.Count; p++)
        {
            Vector2 pt = allPts[p];
            float minD = float.MaxValue;
            for (int e = 1; e < chainIdx.Count; e++)
            {
                float d = PointToSegmentDistance(pt, proj.Nodes[chainIdx[e - 1]].Center, proj.Nodes[chainIdx[e]].Center);
                if (d < minD) minD = d;
            }
            if (minD <= EdgeCorridorRadiusPx) onEdgeCount++;
        }
        float adherence = (float)onEdgeCount / allPts.Count;
        if (adherence < MinRouteEdgeAdherence) return false;

        // Anti-false-positive check 2: Reject wild scribbles that happen to graze 2 nodes
        if (totalStrokeLen > MaxRouteLengthRatio * mapPathLen + 75f)
        {
            return false;
        }

        // Convert to MapPoint list (skipping CurrentMapPoint at index 0 if the user started drawing from their current node!)
        List<MapPoint> result = new List<MapPoint>(chainIdx.Count);
        for (int i = 0; i < chainIdx.Count; i++)
        {
            ProjectedNode pn = proj.Nodes[chainIdx[i]];
            if (i == 0 && pn.IsCurrent && chainIdx.Count >= 2) continue;
            result.Add(pn.Point);
        }
        if (result.Count == 0) return false;

        // Resolve the next travelable floor node implied by the human's traced route
        MapPoint? nextNode = null;
        for (int i = 0; i < result.Count; i++)
        {
            for (int t = 0; t < travelable.Count; t++)
            {
                if (travelable[t].coord.Equals(result[i].coord))
                {
                    nextNode = travelable[t];
                    break;
                }
            }
            if (nextNode != null) break;
        }
        if (nextNode == null)
        {
            nextNode = MapRoutePlanner.FindBestTravelableToReach(run, travelable, result[0].coord);
        }

        // If user traced only already-visited past nodes with no reachable next node, don't treat as active RouteTrace
        if (nextNode == null && proj.Nodes[chainIdx[chainIdx.Count - 1]].IsVisited)
        {
            return false;
        }

        tracedPath = result;
        resolvedNextFloor = nextNode;
        bestAdherence = adherence;
        if (seenPos.TryGetValue(chainIdx[0], out int lowSampleIdx)
            && seenPos.TryGetValue(chainIdx[chainIdx.Count - 1], out int highSampleIdx))
        {
            isDrawnTopDown = highSampleIdx < lowSampleIdx;
        }
        return true;
    }

    private static bool TryDetectSusDoodleBatch(IReadOnlyList<MapDoodleCoordinator.CompletedStroke> batch)
    {
        if (batch == null || batch.Count == 0) return false;
        var strokeList = new List<IReadOnlyList<(float X, float Y)>>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            Vector2[] src = (batch[i].Points != null && batch[i].Points.Length >= 2)
                ? batch[i].Points
                : batch[i].Resampled;
            if (src == null || src.Length < 2) continue;
            var pts = new (float X, float Y)[src.Length];
            for (int k = 0; k < src.Length; k++)
            {
                pts[k] = (src[k].X, src[k].Y);
            }
            strokeList.Add(pts);
        }
        if (strokeList.Count == 0) return false;
        return SusDoodleDetector.Evaluate(strokeList).IsSusDoodle;
    }

    private static bool TryDetectQuestionMarkHelp(IReadOnlyList<MapDoodleCoordinator.CompletedStroke> batch)
    {
        if (batch == null || batch.Count == 0 || batch.Count > 2) return false;

        var strokeList = new List<IReadOnlyList<(float X, float Y)>>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            Vector2[] src = (batch[i].Points != null && batch[i].Points.Length >= 2)
                ? batch[i].Points
                : batch[i].Resampled;
            if (src == null || src.Length == 0) return false;
            var pts = new (float X, float Y)[src.Length];
            for (int k = 0; k < src.Length; k++)
            {
                pts[k] = (src[k].X, src[k].Y);
            }
            strokeList.Add(pts);
        }

        return TutorQuestionMarkDetector.IsQuestionMark(strokeList);
    }

    // =========================================================================
    //  Intent 3: NodeCallout (Closed circle around 1 node OR arrow ending on 1 node)
    // =========================================================================

    private static bool TryDetectNodeCallout(
        RunState run,
        MapGraphProjection proj,
        IReadOnlyList<MapPoint> travelable,
        IReadOnlyList<MapDoodleCoordinator.CompletedStroke> batch,
        out MapPoint? targetNode,
        out MapPoint? resolvedNextFloor,
        out bool isArrow)
    {
        targetNode = null;
        resolvedNextFloor = null;
        isArrow = false;

        // A. Closed loop / circle around 1 unvisited node
        for (int i = batch.Count - 1; i >= 0; i--)
        {
            var loop = batch[i];
            if (!MapDoodleCoordinator.IsClosedLoopCandidate(loop)) continue;

            float avgRadius = 0.25f * (loop.MajorSpan + loop.MinorSpan);
            float maxDist = MathF.Max(60f, avgRadius * 0.72f + 24f);
            Rect2 padded = loop.Bounds.Grow(20f);

            int bestIdx = -1;
            float bestDist = float.MaxValue;
            int enclosedCount = 0;

            for (int n = 0; n < proj.Nodes.Count; n++)
            {
                ProjectedNode node = proj.Nodes[n];
                if (node.IsVisited && !node.IsTravelable) continue;
                if (node.IsCurrent) continue;

                float d = node.Center.DistanceTo(loop.Centroid);
                bool inside = d <= maxDist || padded.HasPoint(node.Center);
                if (!inside) continue;

                enclosedCount++;
                float score = d - (node.IsTravelable ? 12f : 0f);
                if (score < bestDist)
                {
                    bestDist = score;
                    bestIdx = n;
                }
            }

            // Must call out 1 node (not a giant oval enclosing half the act)
            if (bestIdx >= 0 && enclosedCount <= 2)
            {
                targetNode = proj.Nodes[bestIdx].Point;
                resolvedNextFloor = MapRoutePlanner.FindBestTravelableToReach(run, travelable, targetNode.coord);
                isArrow = false;
                return true;
            }
        }

        // B. 2-stroke directional arrow (shaft ending on 1 node + compact V arrowhead near tip)
        if (batch.Count >= 2)
        {
            for (int i = 0; i < batch.Count; i++)
            {
                var shaft = batch[i];
                float direct = shaft.Start.DistanceTo(shaft.End);
                if (direct < 42f || direct > 340f) continue;
                if (shaft.PathLength > 1.40f * direct + 16f) continue;

                int tipNodeIdx = FindBestNodeForPoint(proj, shaft.End, maxScale: 1.50f, minPx: 64f, allowVisited: false);
                if (tipNodeIdx < 0) continue;

                ProjectedNode target = proj.Nodes[tipNodeIdx];
                if (shaft.Start.DistanceTo(target.Center) < shaft.End.DistanceTo(target.Center) + 36f) continue;

                // Look for an accompanying compact V arrowhead stroke near shaft.End
                for (int j = 0; j < batch.Count; j++)
                {
                    if (j == i) continue;
                    var head = batch[j];
                    if (head.Diag < 14f || head.Diag > 105f) continue;
                    if (head.TotalAbsTurn < 0.85f) continue;
                    if (head.Centroid.DistanceTo(shaft.End) <= 54f || MinDistToStroke(shaft.End, head) <= 34f)
                    {
                        targetNode = target.Point;
                        resolvedNextFloor = MapRoutePlanner.FindBestTravelableToReach(run, travelable, targetNode.coord);
                        isArrow = true;
                        return true;
                    }
                }
            }
        }

        // C. 1-stroke directional arrow / pointer ending directly on 1 node (from off-node space)
        if (batch.Count == 1)
        {
            var s = batch[0];
            float direct = s.Start.DistanceTo(s.End);
            if (direct >= 50f && direct <= 280f)
            {
                int tipNodeIdx = FindBestNodeForPoint(proj, s.End, maxScale: 1.40f, minPx: 60f, allowVisited: false);
                if (tipNodeIdx >= 0)
                {
                    ProjectedNode target = proj.Nodes[tipNodeIdx];
                    float startDist = s.Start.DistanceTo(target.Center);
                    float endDist = s.End.DistanceTo(target.Center);
                    if (startDist >= endDist + 55f)
                    {
                        // Check if it has a sharp arrowhead hook in the final 30% OR is a crisp straight pointer aiming at target
                        bool hasTipHook = HasArrowheadHookAtEnd(s);
                        Vector2 aim = (s.End - s.Start).Normalized();
                        Vector2 toNode = (target.Center - s.Start).Normalized();
                        bool isCrispPointer = s.PathLength <= 1.25f * direct + 10f && aim.Dot(toNode) >= 0.90f;

                        if (hasTipHook || isCrispPointer)
                        {
                            targetNode = target.Point;
                            resolvedNextFloor = MapRoutePlanner.FindBestTravelableToReach(run, travelable, targetNode.coord);
                            isArrow = true;
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    // =========================================================================
    //  Pure 2D Geometry Helpers
    // =========================================================================

    private static Rect2 ComputeUnionBounds(
        IReadOnlyList<MapDoodleCoordinator.CompletedStroke> batch,
        out float combinedLen,
        out MapDoodleCoordinator.CompletedStroke primaryStroke)
    {
        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        combinedLen = 0f;
        primaryStroke = batch[0];
        float bestLen = -1f;

        for (int i = 0; i < batch.Count; i++)
        {
            var s = batch[i];
            combinedLen += s.PathLength;
            if (s.PathLength > bestLen)
            {
                bestLen = s.PathLength;
                primaryStroke = s;
            }
            Rect2 b = s.Bounds;
            if (b.Position.X < minX) minX = b.Position.X;
            if (b.Position.Y < minY) minY = b.Position.Y;
            if (b.End.X > maxX) maxX = b.End.X;
            if (b.End.Y > maxY) maxY = b.End.Y;
        }
        return new Rect2(minX, minY, MathF.Max(1f, maxX - minX), MathF.Max(1f, maxY - minY));
    }

    private static int FindBestNodeForPoint(
        MapGraphProjection proj,
        Vector2 pt,
        float maxScale,
        float minPx,
        bool allowVisited)
    {
        int bestIdx = -1;
        float bestScore = float.MaxValue;
        for (int n = 0; n < proj.Nodes.Count; n++)
        {
            ProjectedNode node = proj.Nodes[n];
            if (!allowVisited && node.IsVisited && !node.IsTravelable) continue;
            if (node.IsCurrent) continue;

            float maxD = MathF.Max(node.Radius * maxScale, minPx);
            float d = node.Center.DistanceTo(pt);
            if (d <= maxD)
            {
                float score = d - (node.IsTravelable ? 10f : 0f) - (node.IsOnBotRoute ? 8f : 0f);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = n;
                }
            }
        }
        return bestIdx;
    }

    private static bool HasArrowheadHookAtEnd(MapDoodleCoordinator.CompletedStroke s)
    {
        Vector2[] pts = s.Resampled;
        if (pts.Length < 6) return false;
        int startTail = (int)(pts.Length * 0.65f);
        float maxTurn = 0f;
        Vector2 prevDir = Vector2.Zero;
        bool hasPrev = false;
        for (int i = Math.Max(1, startTail); i < pts.Length; i++)
        {
            Vector2 seg = pts[i] - pts[i - 1];
            float len = seg.Length();
            if (len < 2f) continue;
            Vector2 dir = seg / len;
            if (hasPrev)
            {
                float turn = MathF.Acos(Math.Clamp(prevDir.Dot(dir), -1f, 1f));
                if (turn > maxTurn) maxTurn = turn;
            }
            prevDir = dir;
            hasPrev = true;
        }
        return maxTurn >= 1.15f;
    }

    internal static bool TryFindStrokeIntersection(
        MapDoodleCoordinator.CompletedStroke s1,
        MapDoodleCoordinator.CompletedStroke s2,
        out Vector2 intersection)
    {
        intersection = Vector2.Zero;
        // Fast check on endpoints first
        if (TrySegmentIntersect(s1.Start, s1.End, s2.Start, s2.End, out intersection))
        {
            return true;
        }
        // Fallback: check resampled segments in case of slight curvature
        Vector2[] a = s1.Resampled;
        Vector2[] b = s2.Resampled;
        for (int i = 1; i < a.Length; i++)
        {
            for (int j = 1; j < b.Length; j++)
            {
                if (TrySegmentIntersect(a[i - 1], a[i], b[j - 1], b[j], out intersection))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TrySegmentIntersect(Vector2 p1, Vector2 p2, Vector2 p3, Vector2 p4, out Vector2 hit)
    {
        hit = Vector2.Zero;
        Vector2 r = p2 - p1;
        Vector2 s = p4 - p3;
        float denom = r.X * s.Y - r.Y * s.X;
        if (MathF.Abs(denom) < 1e-4f) return false;

        Vector2 qp = p3 - p1;
        float t = (qp.X * s.Y - qp.Y * s.X) / denom;
        float u = (qp.X * r.Y - qp.Y * r.X) / denom;
        // Tiny 0.08 overhang tolerance for hand-drawn X's whose endpoints barely kiss
        if (t >= -0.08f && t <= 1.08f && u >= -0.08f && u <= 1.08f)
        {
            hit = p1 + r * Math.Clamp(t, 0f, 1f);
            return true;
        }
        return false;
    }

    private static float PointToSegmentDistance(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-4f) return p.DistanceTo(a);
        float t = Math.Clamp((p - a).Dot(ab) / lenSq, 0f, 1f);
        return p.DistanceTo(a + ab * t);
    }

    private static float MinDistToPolyline(Vector2 pt, IReadOnlyList<Vector2> poly)
    {
        float best = float.MaxValue;
        for (int i = 1; i < poly.Count; i++)
        {
            float d = PointToSegmentDistance(pt, poly[i - 1], poly[i]);
            if (d < best) best = d;
        }
        return best;
    }

    private static float MinDistToStroke(Vector2 pt, MapDoodleCoordinator.CompletedStroke s)
    {
        float best = float.MaxValue;
        Vector2[] pts = s.Resampled;
        for (int i = 0; i < pts.Length; i++)
        {
            float d = pt.DistanceTo(pts[i]);
            if (d < best) best = d;
        }
        return best;
    }
}
