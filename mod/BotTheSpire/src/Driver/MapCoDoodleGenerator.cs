using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;

namespace BotTheSpire.Driver;

public readonly struct BotStrokeSegment
{
    public List<Vector2> NetPoints { get; init; }
    public bool IsAtomic { get; init; }
    public ulong PostPauseMs { get; init; }
}

public enum CoDoodleKind
{
    MuseumFrame,
    TinyCrown,
    ArrowQuestion,
    MirroredEcho,
    CensorBar,
    TinyBowtie,
}

/// <summary>
/// Pure-geometry procedural pen-stroke generator for:
///   1. Personality-tuned full-Act route polylines (wobbly start circle + fluid Act-spanning sweeps + V arrowhead).
///   2. Contextual state marks (shaky '!' beside Burning/dangerous Elites, quick '$' beside rich Shops,
///      and rival 'X' over contested nodes).
///   3. Reactive Co-Doodling on human <see cref="MapStrokeIntent.ArtisticDoodle"/> strokes using ZERO canned clip-art:
///      museum frame, tiny 3-point crown, arrow + '?', and scuffed mirrored/warped mini-echo of the human's own polyline!
/// </summary>
public static class MapCoDoodleGenerator
{
    public readonly struct StrokeStyle
    {
        public float JitterPx { get; init; }
        public float BowScale { get; init; }
        public float CircleWobble { get; init; }
        public float CircleOvershoot { get; init; }
        public int EventsPerPacket { get; init; }
    }

    public static StrokeStyle GetStyleForPersonality(string? personality) => BotPersonality.Normalize(personality) switch
    {
        BotPersonality.Tryhard => new StrokeStyle
        {
            JitterPx = 0.85f,
            BowScale = 0.035f,
            CircleWobble = 0.025f,
            CircleOvershoot = 1.04f,
            EventsPerPacket = 4,
        },
        BotPersonality.Gremlin => new StrokeStyle
        {
            JitterPx = 3.10f,
            BowScale = 0.090f,
            CircleWobble = 0.075f,
            CircleOvershoot = 1.13f,
            EventsPerPacket = 5,
        },
        BotPersonality.Stoic => new StrokeStyle
        {
            JitterPx = 0.45f,
            BowScale = 0.018f,
            CircleWobble = 0.016f,
            CircleOvershoot = 1.02f,
            EventsPerPacket = 3,
        },
        BotPersonality.HypeMan => new StrokeStyle
        {
            JitterPx = 1.85f,
            BowScale = 0.072f,
            CircleWobble = 0.055f,
            CircleOvershoot = 1.11f,
            EventsPerPacket = 4,
        },
        _ => new StrokeStyle
        {
            JitterPx = 1.40f,
            BowScale = 0.052f,
            CircleWobble = 0.042f,
            CircleOvershoot = 1.07f,
            EventsPerPacket = 4,
        },
    };

    // =========================================================================
    //  1. Full-Act Route Polylines (Circle + Fluid Sweeps up to Boss)
    // =========================================================================

    public static List<BotStrokeSegment> BuildFullActRouteStrokes(
        NMapScreen mapScreen,
        NMapDrawings drawings,
        IReadOnlyList<MapPoint> route,
        int seat,
        ulong botPeerId,
        int actIdx,
        int floor,
        string? personality,
        int startCircleOverlapIdx,
        bool circleOnly,
        Random rng,
        out List<(MapCoord From, MapCoord To)> drawnEdges)
    {
        drawnEdges = new List<(MapCoord, MapCoord)>(Math.Max(0, route.Count - 1));
        List<BotStrokeSegment> strokes = new List<BotStrokeSegment>(6);
        if (route == null || route.Count == 0) return strokes;

        NMapPoint? node0Ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, route[0]);
        if (node0Ui == null || !GodotObject.IsInstanceValid(node0Ui)) return strokes;

        StrokeStyle style = GetStyleForPersonality(personality);
        List<Vector2> circlePts = BuildWobblyCircleNetPoints(
            node0Ui, drawings, seat, startCircleOverlapIdx, style, rng, out float node0DrawRadius);
        if (circlePts.Count < 4) return strokes;

        strokes.Add(new BotStrokeSegment
        {
            NetPoints = circlePts,
            IsAtomic = false,
            PostPauseMs = (!circleOnly && route.Count >= 2) ? 75UL : 0UL,
        });

        if (circleOnly || route.Count < 2)
        {
            return strokes;
        }

        // Resolve screen centers for all valid nodes along the full-Act path
        List<(MapPoint Point, NMapPoint Ui, Vector2 Center)> resolved = new List<(MapPoint, NMapPoint, Vector2)>(route.Count);
        for (int i = 0; i < route.Count; i++)
        {
            NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, route[i]);
            if (ui == null || !GodotObject.IsInstanceValid(ui)) break;
            Vector2 center = MapDoodleCoordinator.GetNodeCenterInDrawings(ui, drawings);
            if (!float.IsFinite(center.X) || !float.IsFinite(center.Y)) break;
            resolved.Add((route[i], ui, center));
        }

        if (resolved.Count < 2) return strokes;

        // Sketch full-Act route in natural 4-edge continuous pen sweeps with personality jitter/wobble,
        // finishing with a crisp V arrowhead at the top node (Boss or highest resolved node).
        const int edgesPerSweep = 4;
        int totalEdges = resolved.Count - 1;
        Vector2 lastTipPos = Vector2.Zero;
        Vector2 lastTipDir = new Vector2(0f, -1f);
        bool hasTip = false;

        int edgeIdx = 0;
        while (edgeIdx < totalEdges)
        {
            int chunkEnd = Math.Min(totalEdges, edgeIdx + edgesPerSweep);
            List<Vector2> sweepNet = new List<Vector2>((chunkEnd - edgeIdx) * 4 + 2);
            Vector2 prevLocal = Vector2.Zero;

            for (int e = edgeIdx; e < chunkEnd; e++)
            {
                var from = resolved[e];
                var to = resolved[e + 1];
                Vector2 delta = to.Center - from.Center;
                float dist = delta.Length();
                if (!float.IsFinite(dist) || dist < 18f) continue;

                Vector2 dir = delta / dist;
                Vector2 perp = new Vector2(-dir.Y, dir.X);
                ulong seed = BuildSeed(botPeerId, actIdx, floor, from.Point.coord, to.Point.coord);

                float startTrim = e == edgeIdx
                    ? (e == 0 ? Math.Clamp(node0DrawRadius * 0.82f, 26f, 34f) : 14f)
                    : 0f;
                float endTrim = (e == totalEdges - 1)
                    ? ComputeNodeEndTrim(to.Ui, to.Point, drawings)
                    : (e == chunkEnd - 1 ? 14f : 0f);

                float sTrim = MathF.Min(startTrim, dist * 0.30f);
                float eTrim = MathF.Min(endTrim, dist * 0.30f);
                Vector2 p0 = e == edgeIdx ? (from.Center + dir * sTrim) : prevLocal;
                Vector2 p1 = to.Center - dir * eTrim;
                float segLen = p0.DistanceTo(p1);
                if (!float.IsFinite(segLen) || segLen < 12f) continue;

                // Organic curve + personality-tuned wobble
                float bowSign = (seed & 1UL) == 0UL ? 1f : -1f;
                float bowMag = Math.Clamp(segLen * (style.BowScale * (0.75f + 0.55f * HashUnit(seed, 2UL))), 1.5f, 12.0f);
                Vector2 ctrl = (p0 + p1) * 0.5f + perp * (bowSign * bowMag);

                int subSamples = totalEdges <= 3 ? 4 : 3;
                int startSample = e == edgeIdx ? 0 : 1;
                Vector2 prevSamplePt = p0;
                for (int s = startSample; s <= subSamples; s++)
                {
                    float t = (float)s / subSamples;
                    float omt = 1f - t;
                    Vector2 pt = (omt * omt) * p0 + (2f * omt * t) * ctrl + (t * t) * p1;
                    if (s > 0 && s < subSamples)
                    {
                        float jPerp = (HashUnit(seed, 10UL + (ulong)s) * 2f - 1f) * style.JitterPx;
                        float jAlong = (HashUnit(seed, 20UL + (ulong)s) * 2f - 1f) * (style.JitterPx * 0.55f);
                        pt += perp * jPerp + dir * jAlong;
                    }
                    else if (s == subSamples && e < chunkEnd - 1)
                    {
                        // Slight organic offset around intermediate node centers so the path flows naturally
                        float nodeSkirt = (HashUnit(seed, 31UL) * 2f - 1f) * MathF.Min(8f, style.JitterPx * 3.0f + 3f);
                        pt += perp * nodeSkirt;
                    }
                    sweepNet.Add(ToClampedNetPosition(drawings, pt));
                    if (s == subSamples)
                    {
                        Vector2 tipVec = pt - prevSamplePt;
                        lastTipPos = pt;
                        lastTipDir = tipVec.LengthSquared() > 1f ? tipVec.Normalized() : dir;
                        hasTip = true;
                    }
                    prevSamplePt = pt;
                }

                prevLocal = prevSamplePt;
                drawnEdges.Add((from.Point.coord, to.Point.coord));
            }

            if (sweepNet.Count >= 2)
            {
                bool hasMoreSweeps = chunkEnd < totalEdges;
                strokes.Add(new BotStrokeSegment
                {
                    NetPoints = sweepNet,
                    IsAtomic = false,
                    PostPauseMs = hasMoreSweeps ? 60UL : 0UL,
                });
            }

            edgeIdx = chunkEnd;
        }

        // Add crisp V-shaped arrowhead at the top of the full-Act route
        if (hasTip)
        {
            ulong tipSeed = BuildSeed(botPeerId, actIdx, floor, resolved[resolved.Count - 1].Point.coord, resolved[0].Point.coord);
            float barbLen = 17f;
            float aL = (29f + (HashUnit(tipSeed, 40UL) * 4f - 2f)) * (MathF.PI / 180f);
            float aR = (29f + (HashUnit(tipSeed, 41UL) * 4f - 2f)) * (MathF.PI / 180f);
            Vector2 leftBarb = lastTipPos - RotateVec(lastTipDir, +aL) * barbLen;
            Vector2 rightBarb = lastTipPos - RotateVec(lastTipDir, -aR) * barbLen;

            strokes.Add(new BotStrokeSegment
            {
                NetPoints = new List<Vector2>(3)
                {
                    ToClampedNetPosition(drawings, leftBarb),
                    ToClampedNetPosition(drawings, lastTipPos),
                    ToClampedNetPosition(drawings, rightBarb),
                },
                IsAtomic = true,
                PostPauseMs = 0UL,
            });
        }

        return strokes;
    }

    // =========================================================================
    //  2. Contextual State Marks ('X', Shaky '!', Quick '$')
    // =========================================================================

    /// <summary>
    /// Scribbles a crisp hand-drawn 'X' (2 intersecting strokes) directly over a contested node.
    /// </summary>
    public static List<BotStrokeSegment> BuildNodeXStrokes(
        NMapScreen mapScreen,
        NMapDrawings drawings,
        MapPoint node,
        string? personality,
        ulong seed)
    {
        List<BotStrokeSegment> strokes = new List<BotStrokeSegment>(2);
        NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, node);
        if (ui == null || !GodotObject.IsInstanceValid(ui)) return strokes;

        Vector2 center = MapDoodleCoordinator.GetNodeCenterInDrawings(ui, drawings);
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y)) return strokes;

        StrokeStyle style = GetStyleForPersonality(personality);
        float half = 25f + HashUnit(seed, 1UL) * 6f;
        float tilt = (HashUnit(seed, 2UL) * 2f - 1f) * 0.14f;

        Vector2 d1 = RotateVec(new Vector2(1f, 1f).Normalized(), tilt);
        Vector2 d2 = RotateVec(new Vector2(-1f, 1f).Normalized(), -tilt);

        strokes.Add(BuildJitteredLine(drawings, center - d1 * half, center + d1 * half, 4, style.JitterPx + 0.8f, seed ^ 0x11UL, postPauseMs: 55UL));
        strokes.Add(BuildJitteredLine(drawings, center - d2 * half, center + d2 * half, 4, style.JitterPx + 0.8f, seed ^ 0x22UL, postPauseMs: 0UL));
        return strokes;
    }

    /// <summary>
    /// Draws a shaky procedural '!' beside a Burning/dangerous Elite when squad avg HP &lt; 55%.
    /// </summary>
    public static List<BotStrokeSegment> BuildExclamationMarkStrokes(
        NMapScreen mapScreen,
        NMapDrawings drawings,
        MapPoint node,
        ulong seed,
        Rect2? parchmentSafeLocal = null)
    {
        List<BotStrokeSegment> strokes = new List<BotStrokeSegment>(2);
        NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, node);
        if (ui == null || !GodotObject.IsInstanceValid(ui)) return strokes;

        Vector2 center = MapDoodleCoordinator.GetNodeCenterInDrawings(ui, drawings);
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y)) return strokes;

        float side = 1f;
        if (parchmentSafeLocal.HasValue && center.X + 46f > parchmentSafeLocal.Value.End.X)
        {
            side = -1f;
        }
        Vector2 origin = ClampLocalCenter(center + new Vector2(side * 36f, -6f), 14f, 24f, parchmentSafeLocal);
        // Shaky vertical stem (top to bottom) with visible tremor
        List<Vector2> stem = new List<Vector2>(5);
        for (int i = 0; i < 5; i++)
        {
            float t = i / 4f;
            float tremorX = ((i % 2 == 0) ? 1f : -1f) * (1.8f + HashUnit(seed, (ulong)i + 5UL) * 1.4f);
            Vector2 pt = origin + new Vector2(tremorX, -18f + t * 24f);
            stem.Add(ToClampedNetPosition(drawings, pt, parchmentSafeLocal));
        }
        strokes.Add(new BotStrokeSegment { NetPoints = stem, IsAtomic = false, PostPauseMs = 45UL });

        // Crisp dot beneath the stem
        Vector2 dotBase = origin + new Vector2(0f, 14f);
        strokes.Add(new BotStrokeSegment
        {
            NetPoints = new List<Vector2>(3)
            {
                ToClampedNetPosition(drawings, dotBase + new Vector2(-2.2f, -1.2f), parchmentSafeLocal),
                ToClampedNetPosition(drawings, dotBase + new Vector2(2.2f, 0.5f), parchmentSafeLocal),
                ToClampedNetPosition(drawings, dotBase + new Vector2(-0.5f, 2.5f), parchmentSafeLocal),
            },
            IsAtomic = true,
            PostPauseMs = 0UL,
        });
        return strokes;
    }

    /// <summary>
    /// Draws a quick procedural '$' beside an upcoming Shop when someone has &gt;= 280g.
    /// </summary>
    public static List<BotStrokeSegment> BuildDollarSignStrokes(
        NMapScreen mapScreen,
        NMapDrawings drawings,
        MapPoint node,
        ulong seed,
        Rect2? parchmentSafeLocal = null)
    {
        List<BotStrokeSegment> strokes = new List<BotStrokeSegment>(2);
        NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, node);
        if (ui == null || !GodotObject.IsInstanceValid(ui)) return strokes;

        Vector2 center = MapDoodleCoordinator.GetNodeCenterInDrawings(ui, drawings);
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y)) return strokes;

        float side = 1f;
        if (parchmentSafeLocal.HasValue && center.X + 52f > parchmentSafeLocal.Value.End.X)
        {
            side = -1f;
        }
        Vector2 origin = ClampLocalCenter(center + new Vector2(side * 38f, -4f), 14f, 24f, parchmentSafeLocal);
        // Quick hand-sketched 'S' curve (9 points)
        Vector2[] sOffsets =
        {
            new Vector2(8f, -12f),
            new Vector2(1f, -16f),
            new Vector2(-7f, -12f),
            new Vector2(-7f, -4f),
            new Vector2(0f, 0f),
            new Vector2(8f, 4f),
            new Vector2(8f, 12f),
            new Vector2(0f, 16f),
            new Vector2(-9f, 12f),
        };
        List<Vector2> sNet = new List<Vector2>(sOffsets.Length);
        for (int i = 0; i < sOffsets.Length; i++)
        {
            Vector2 jit = new Vector2(
                (HashUnit(seed, (ulong)i + 10UL) * 2f - 1f) * 1.3f,
                (HashUnit(seed, (ulong)i + 30UL) * 2f - 1f) * 1.3f);
            sNet.Add(ToClampedNetPosition(drawings, origin + sOffsets[i] + jit, parchmentSafeLocal));
        }
        strokes.Add(new BotStrokeSegment { NetPoints = sNet, IsAtomic = false, PostPauseMs = 45UL });

        // Single vertical slash right through the 'S'
        strokes.Add(BuildJitteredLine(
            drawings,
            origin + new Vector2(0.5f, -21f),
            origin + new Vector2(-0.5f, 21f),
            3,
            1.1f,
            seed ^ 0x55UL,
            postPauseMs: 0UL,
            parchmentSafeLocal));
        return strokes;
    }

    /// <summary>
    /// Draws a subtle, minimal pointer arrow (short shaft + small V arrowhead) nudging toward
    /// <paramref name="node"/> for <see cref="MapChoreographyMode.SilentLockIn"/> floors without
    /// cluttering the map with full-Act spaghetti lines.
    /// </summary>
    public static List<BotStrokeSegment> BuildMinimalNodeArrowStrokes(
        NMapScreen mapScreen,
        NMapDrawings drawings,
        MapPoint node,
        string? personality,
        ulong seed,
        Rect2? parchmentSafeLocal = null)
    {
        List<BotStrokeSegment> strokes = new List<BotStrokeSegment>(2);
        NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, node);
        if (ui == null || !GodotObject.IsInstanceValid(ui)) return strokes;

        Vector2 center = MapDoodleCoordinator.GetNodeCenterInDrawings(ui, drawings);
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y)) return strokes;

        StrokeStyle style = GetStyleForPersonality(personality);
        float side = (seed & 1UL) == 0UL ? -1f : 1f;
        if (parchmentSafeLocal.HasValue)
        {
            if (side < 0f && center.X - 78f < parchmentSafeLocal.Value.Position.X) side = 1f;
            else if (side > 0f && center.X + 78f > parchmentSafeLocal.Value.End.X) side = -1f;
        }

        float yTilt = (HashUnit(seed, 3UL) * 2f - 1f) * 14f;
        Vector2 tail = ClampLocalCenter(center + new Vector2(side * 66f, 20f + yTilt), 8f, 8f, parchmentSafeLocal);
        Vector2 tip = ClampLocalCenter(center + new Vector2(side * 30f, 6f + yTilt * 0.25f), 8f, 8f, parchmentSafeLocal);
        Vector2 delta = tip - tail;
        float len = delta.Length();
        if (!float.IsFinite(len) || len < 14f) return strokes;

        Vector2 dir = delta / len;
        strokes.Add(BuildJitteredLine(drawings, tail, tip, 4, style.JitterPx * 0.75f, seed ^ 0x71UL, postPauseMs: 35UL, parchmentSafeLocal));

        float barbLen = 11f;
        float barbAngle = 32f * (MathF.PI / 180f);
        Vector2 leftBarb = tip - RotateVec(dir, +barbAngle) * barbLen;
        Vector2 rightBarb = tip - RotateVec(dir, -barbAngle) * barbLen;
        strokes.Add(new BotStrokeSegment
        {
            NetPoints = new List<Vector2>(3)
            {
                ToClampedNetPosition(drawings, leftBarb, parchmentSafeLocal),
                ToClampedNetPosition(drawings, tip, parchmentSafeLocal),
                ToClampedNetPosition(drawings, rightBarb, parchmentSafeLocal),
            },
            IsAtomic = true,
            PostPauseMs = 0UL,
        });
        return strokes;
    }

    // =========================================================================
    //  3. Reactive Co-Doodling on Human ArtisticDoodle (Pure Stroke Geometry!)
    // =========================================================================

    /// <summary>
    /// Generates a pure-geometry reactive co-doodle positioned directly around or beside a human's
    /// <see cref="MapStrokeIntent.ArtisticDoodle"/> bounding box (or echoing their own polyline),
    /// strictly clamped inside <paramref name="parchmentSafeLocal"/> so zero strokes cross off the parchment!
    /// </summary>
    public static List<BotStrokeSegment> BuildReactiveCoDoodle(
        NMapDrawings drawings,
        MapStrokeClassification art,
        string? personality,
        ulong seed,
        out CoDoodleKind chosenKind,
        Rect2? parchmentSafeLocal = null,
        Rect2? overrideArtBounds = null)
    {
        Rect2 b = overrideArtBounds ?? art.CombinedBounds;
        string normPers = BotPersonality.Normalize(personality);
        bool hasGoodEchoPolyline = art.PrimaryStroke != null && art.PrimaryStroke.Resampled.Length >= 6;

        // Pick mode based on personality + geometry so every co-doodle feels organic & varied
        int roll = (int)(MixHash(seed ^ 0xA1B2C3D4UL) % 4UL);
        if (string.Equals(normPers, BotPersonality.HypeMan, StringComparison.Ordinal))
        {
            chosenKind = roll switch
            {
                0 => CoDoodleKind.TinyCrown,
                1 => CoDoodleKind.MuseumFrame,
                2 => hasGoodEchoPolyline ? CoDoodleKind.MirroredEcho : CoDoodleKind.TinyCrown,
                _ => CoDoodleKind.MuseumFrame,
            };
        }
        else // Gremlin / Balanced (loves scuffed echoes, arrow + '?', and chaotic frames/crowns)
        {
            chosenKind = roll switch
            {
                0 => hasGoodEchoPolyline ? CoDoodleKind.MirroredEcho : CoDoodleKind.ArrowQuestion,
                1 => CoDoodleKind.ArrowQuestion,
                2 => CoDoodleKind.TinyCrown,
                _ => CoDoodleKind.MuseumFrame,
            };
        }

        // Decide inward side inside the parchment scroll so drawings near the right/left scroll edge stay 100% on paper!
        float sideDir = ChooseInwardParchmentSide(b, art.MapNodeBounds, parchmentSafeLocal, neededWidth: 96f);

        return chosenKind switch
        {
            CoDoodleKind.MuseumFrame => BuildMuseumFrameStrokes(drawings, b, seed, parchmentSafeLocal),
            CoDoodleKind.TinyCrown => BuildTinyCrownStrokes(drawings, b, seed, parchmentSafeLocal),
            CoDoodleKind.ArrowQuestion => BuildArrowQuestionStrokes(drawings, b, sideDir, seed, parchmentSafeLocal),
            CoDoodleKind.MirroredEcho => BuildMirroredEchoStrokes(drawings, b, art.PrimaryStroke!, sideDir, seed, parchmentSafeLocal),
            _ => new List<BotStrokeSegment>(),
        };
    }

    /// <summary>
    /// Renders a specific geometric co-doodle kind (<c>MuseumFrame</c>, <c>TinyCrown</c>, <c>ArrowQuestion</c>,
    /// <c>CensorBar</c>, <c>TinyBowtie</c>) around <paramref name="bounds"/>.
    /// </summary>
    public static List<BotStrokeSegment> BuildSpecificCoDoodle(
        NMapDrawings drawings,
        CoDoodleKind kind,
        Rect2 bounds,
        Rect2 mapNodeBounds,
        ulong seed,
        Rect2? parchmentSafeLocal = null)
    {
        float sideDir = ChooseInwardParchmentSide(bounds, mapNodeBounds, parchmentSafeLocal, neededWidth: 96f);
        return kind switch
        {
            CoDoodleKind.MuseumFrame => BuildMuseumFrameStrokes(drawings, bounds, seed, parchmentSafeLocal),
            CoDoodleKind.TinyCrown => BuildTinyCrownStrokes(drawings, bounds, seed, parchmentSafeLocal),
            CoDoodleKind.ArrowQuestion => BuildArrowQuestionStrokes(drawings, bounds, sideDir, seed, parchmentSafeLocal),
            CoDoodleKind.CensorBar => BuildCensorBarStrokes(drawings, bounds, seed, parchmentSafeLocal),
            CoDoodleKind.TinyBowtie => BuildTinyBowtieStrokes(drawings, bounds, seed, parchmentSafeLocal),
            _ => new List<BotStrokeSegment>(),
        };
    }

    public static CoDoodleKind ToCoDoodleKind(SusDoodleCoDoodleChoice choice) => choice switch
    {
        SusDoodleCoDoodleChoice.MuseumFrame => CoDoodleKind.MuseumFrame,
        SusDoodleCoDoodleChoice.TinyCrown => CoDoodleKind.TinyCrown,
        SusDoodleCoDoodleChoice.ArrowQuestion => CoDoodleKind.ArrowQuestion,
        SusDoodleCoDoodleChoice.CensorBar => CoDoodleKind.CensorBar,
        SusDoodleCoDoodleChoice.TinyBowtie => CoDoodleKind.TinyBowtie,
        _ => CoDoodleKind.MuseumFrame,
    };

    private static List<BotStrokeSegment> BuildMuseumFrameStrokes(
        NMapDrawings drawings,
        Rect2 bounds,
        ulong seed,
        Rect2? parchmentSafeLocal)
    {
        float pad = Math.Clamp(MathF.Max(bounds.Size.X, bounds.Size.Y) * 0.14f, 14f, 26f);
        float maxW = MathF.Min(bounds.Size.X + pad * 2f, 320f);
        float maxH = MathF.Min(bounds.Size.Y + pad * 2f, 280f);
        Vector2 c = bounds.GetCenter();
        float x0 = c.X - maxW * 0.5f;
        float x1 = c.X + maxW * 0.5f;
        float y0 = c.Y - maxH * 0.5f;
        float y1 = c.Y + maxH * 0.5f;

        if (parchmentSafeLocal.HasValue)
        {
            Rect2 safe = parchmentSafeLocal.Value;
            x0 = Math.Clamp(x0, safe.Position.X + 4f, safe.End.X - 4f);
            x1 = Math.Clamp(x1, safe.Position.X + 4f, safe.End.X - 4f);
            y0 = Math.Clamp(y0, safe.Position.Y + 4f, safe.End.Y - 4f);
            y1 = Math.Clamp(y1, safe.Position.Y + 4f, safe.End.Y - 4f);
            if (x1 - x0 < 24f || y1 - y0 < 24f)
            {
                return BuildTinyCrownStrokes(drawings, bounds, seed, parchmentSafeLocal);
            }
        }

        Vector2 tl = new Vector2(x0, y0);
        Vector2 tr = new Vector2(x1, y0);
        Vector2 br = new Vector2(x1, y1);
        Vector2 bl = new Vector2(x0, y1);

        // 4 slightly hand-sketched frame edges with natural corner overshoot (clamped inside parchment)
        return new List<BotStrokeSegment>(4)
        {
            BuildJitteredLine(drawings, tl + new Vector2(-4f, 0f), tr + new Vector2(5f, 1f), 5, 1.8f, seed ^ 0x101UL, 35UL, parchmentSafeLocal),
            BuildJitteredLine(drawings, tr + new Vector2(0f, -3f), br + new Vector2(-1f, 4f), 5, 1.8f, seed ^ 0x202UL, 35UL, parchmentSafeLocal),
            BuildJitteredLine(drawings, br + new Vector2(4f, 0f), bl + new Vector2(-5f, -1f), 5, 1.8f, seed ^ 0x303UL, 35UL, parchmentSafeLocal),
            BuildJitteredLine(drawings, bl + new Vector2(0f, 4f), tl + new Vector2(1f, -4f), 5, 1.8f, seed ^ 0x404UL, 0UL, parchmentSafeLocal),
        };
    }

    private static List<BotStrokeSegment> BuildTinyCrownStrokes(
        NMapDrawings drawings,
        Rect2 bounds,
        ulong seed,
        Rect2? parchmentSafeLocal)
    {
        float w = Math.Clamp(bounds.Size.X * 0.45f, 34f, 70f);
        float h = w * 0.52f;
        float cx = bounds.Position.X + bounds.Size.X * 0.5f;
        float baseY = bounds.Position.Y - 10f;

        if (parchmentSafeLocal.HasValue)
        {
            Rect2 safe = parchmentSafeLocal.Value;
            cx = Math.Clamp(cx, safe.Position.X + w * 0.56f, safe.End.X - w * 0.56f);
            if (baseY - h * 1.15f < safe.Position.Y + 4f)
            {
                // Human drew near the top edge: tuck the crown slightly lower or inside the upper safe band
                baseY = MathF.Min(safe.End.Y - 4f, safe.Position.Y + h * 1.18f + 4f);
            }
            else if (baseY > safe.End.Y - 4f)
            {
                baseY = safe.End.Y - 4f;
            }
        }

        // 3-point crown contour: baseL -> peakL -> valleyL -> peakMid -> valleyR -> peakR -> baseR -> baseL
        Vector2[] verts =
        {
            new Vector2(cx - w * 0.44f, baseY),
            new Vector2(cx - w * 0.52f, baseY - h * 0.85f),
            new Vector2(cx - w * 0.22f, baseY - h * 0.36f),
            new Vector2(cx, baseY - h * 1.10f),
            new Vector2(cx + w * 0.22f, baseY - h * 0.36f),
            new Vector2(cx + w * 0.52f, baseY - h * 0.85f),
            new Vector2(cx + w * 0.44f, baseY),
            new Vector2(cx - w * 0.44f, baseY),
        };

        List<Vector2> netPts = new List<Vector2>(verts.Length);
        for (int i = 0; i < verts.Length; i++)
        {
            Vector2 jit = new Vector2(
                (HashUnit(seed, (ulong)i + 7UL) * 2f - 1f) * 1.6f,
                (HashUnit(seed, (ulong)i + 23UL) * 2f - 1f) * 1.6f);
            netPts.Add(ToClampedNetPosition(drawings, verts[i] + jit, parchmentSafeLocal));
        }

        return new List<BotStrokeSegment>(1)
        {
            new BotStrokeSegment { NetPoints = netPts, IsAtomic = false, PostPauseMs = 0UL },
        };
    }

    /// <summary>
    /// Draws a bold hand-sketched censor bar (box outline + dense zig-zag scribble fill) right across
    /// the middle of <paramref name="bounds"/>, strictly clamped inside <paramref name="parchmentSafeLocal"/>.
    /// </summary>
    private static List<BotStrokeSegment> BuildCensorBarStrokes(
        NMapDrawings drawings,
        Rect2 bounds,
        ulong seed,
        Rect2? parchmentSafeLocal)
    {
        float barW = Math.Clamp(MathF.Max(bounds.Size.X, bounds.Size.Y) * 0.85f, 76f, 180f);
        float barH = Math.Clamp(barW * 0.24f, 22f, 36f);
        Vector2 c = ClampLocalCenter(bounds.GetCenter(), barW * 0.52f + 4f, barH * 0.55f + 4f, parchmentSafeLocal);

        float x0 = c.X - barW * 0.5f;
        float x1 = c.X + barW * 0.5f;
        float y0 = c.Y - barH * 0.5f;
        float y1 = c.Y + barH * 0.5f;

        // Stroke 1: crisp hand-drawn censor box outline
        Vector2[] boxVerts =
        {
            new Vector2(x0, y0),
            new Vector2(x1, y0),
            new Vector2(x1, y1),
            new Vector2(x0, y1),
            new Vector2(x0, y0),
        };
        List<Vector2> boxNet = new List<Vector2>(boxVerts.Length);
        for (int i = 0; i < boxVerts.Length; i++)
        {
            Vector2 jit = new Vector2(
                (HashUnit(seed, (ulong)i + 3UL) * 2f - 1f) * 1.4f,
                (HashUnit(seed, (ulong)i + 13UL) * 2f - 1f) * 1.4f);
            boxNet.Add(ToClampedNetPosition(drawings, boxVerts[i] + jit, parchmentSafeLocal));
        }

        // Stroke 2: dense zig-zag redaction scribble filling the bar
        const int zigs = 9;
        List<Vector2> fillNet = new List<Vector2>(zigs + 1);
        for (int i = 0; i <= zigs; i++)
        {
            float t = (float)i / zigs;
            float x = x0 + 4f + t * MathF.Max(8f, barW - 8f);
            float y = (i % 2 == 0) ? (y0 + 3f) : (y1 - 3f);
            fillNet.Add(ToClampedNetPosition(drawings, new Vector2(x, y), parchmentSafeLocal));
        }

        return new List<BotStrokeSegment>(2)
        {
            new BotStrokeSegment { NetPoints = boxNet, IsAtomic = false, PostPauseMs = 40UL },
            new BotStrokeSegment { NetPoints = fillNet, IsAtomic = false, PostPauseMs = 0UL },
        };
    }

    /// <summary>
    /// Draws a classy little hand-sketched bowtie tucked right onto the collar/base of
    /// <paramref name="bounds"/>, strictly clamped inside <paramref name="parchmentSafeLocal"/>.
    /// </summary>
    private static List<BotStrokeSegment> BuildTinyBowtieStrokes(
        NMapDrawings drawings,
        Rect2 bounds,
        ulong seed,
        Rect2? parchmentSafeLocal)
    {
        float halfW = Math.Clamp(MathF.Min(bounds.Size.X, bounds.Size.Y) * 0.34f, 22f, 40f);
        float halfH = halfW * 0.52f;
        Vector2 c = bounds.GetCenter() + new Vector2(0f, bounds.Size.Y * 0.12f);
        c = ClampLocalCenter(c, halfW + 6f, halfH + 6f, parchmentSafeLocal);

        // Stroke 1: continuous figure-8 bowtie contour (center -> topL -> botL -> center -> topR -> botR -> center)
        Vector2[] bowVerts =
        {
            c,
            c + new Vector2(-halfW, -halfH),
            c + new Vector2(-halfW, +halfH),
            c,
            c + new Vector2(+halfW, -halfH),
            c + new Vector2(+halfW, +halfH),
            c,
        };
        List<Vector2> bowNet = new List<Vector2>(bowVerts.Length);
        for (int i = 0; i < bowVerts.Length; i++)
        {
            Vector2 jit = new Vector2(
                (HashUnit(seed, (ulong)i + 17UL) * 2f - 1f) * 1.5f,
                (HashUnit(seed, (ulong)i + 37UL) * 2f - 1f) * 1.5f);
            bowNet.Add(ToClampedNetPosition(drawings, bowVerts[i] + jit, parchmentSafeLocal));
        }

        // Stroke 2: tiny center knot loop
        float kr = MathF.Max(4.5f, halfH * 0.34f);
        List<Vector2> knotNet = new List<Vector2>(6);
        for (int i = 0; i < 6; i++)
        {
            float a = (float)i / 5f * MathF.PI * 2f;
            Vector2 pt = c + new Vector2(MathF.Cos(a) * kr, MathF.Sin(a) * kr);
            knotNet.Add(ToClampedNetPosition(drawings, pt, parchmentSafeLocal));
        }

        return new List<BotStrokeSegment>(2)
        {
            new BotStrokeSegment { NetPoints = bowNet, IsAtomic = false, PostPauseMs = 35UL },
            new BotStrokeSegment { NetPoints = knotNet, IsAtomic = true, PostPauseMs = 0UL },
        };
    }

    private static List<BotStrokeSegment> BuildArrowQuestionStrokes(
        NMapDrawings drawings,
        Rect2 bounds,
        float sideDir,
        ulong seed,
        Rect2? parchmentSafeLocal)
    {
        List<BotStrokeSegment> strokes = new List<BotStrokeSegment>(4);
        Vector2 c = bounds.GetCenter();
        float halfW = bounds.Size.X * 0.5f;

        // Place arrow + '?' on the inward side (left/right, or above/below if horizontal space is tight)
        Vector2 tip;
        Vector2 tail;
        Vector2 ctrl;
        Vector2 qCenter;

        bool canFitHorizontal = true;
        if (parchmentSafeLocal.HasValue)
        {
            Rect2 safe = parchmentSafeLocal.Value;
            float spaceRight = safe.End.X - bounds.End.X;
            float spaceLeft = bounds.Position.X - safe.Position.X;
            if (sideDir > 0f && spaceRight < 88f && spaceLeft > spaceRight) sideDir = -1f;
            else if (sideDir < 0f && spaceLeft < 88f && spaceRight > spaceLeft) sideDir = 1f;
            float avail = sideDir > 0f ? spaceRight : spaceLeft;
            if (avail < 72f) canFitHorizontal = false;
        }

        if (canFitHorizontal)
        {
            tip = new Vector2(c.X + sideDir * (halfW + 12f), c.Y - 4f);
            tail = tip + new Vector2(sideDir * 48f, -12f);
            ctrl = (tail + tip) * 0.5f + new Vector2(0f, -10f);
            qCenter = tail + new Vector2(sideDir * 20f, -4f);
        }
        else
        {
            // Place arrow + '?' vertically above or below pointing inward toward the doodle
            float vDir = -1f;
            if (parchmentSafeLocal.HasValue)
            {
                Rect2 safe = parchmentSafeLocal.Value;
                float spaceAbove = bounds.Position.Y - safe.Position.Y;
                float spaceBelow = safe.End.Y - bounds.End.Y;
                vDir = spaceAbove >= spaceBelow ? -1f : 1f;
            }
            float clampedCx = parchmentSafeLocal.HasValue
                ? Math.Clamp(c.X, parchmentSafeLocal.Value.Position.X + 26f, parchmentSafeLocal.Value.End.X - 26f)
                : c.X;
            tip = new Vector2(clampedCx, (vDir < 0f ? bounds.Position.Y : bounds.End.Y) + vDir * 10f);
            tail = tip + new Vector2(8f, vDir * 44f);
            ctrl = (tail + tip) * 0.5f + new Vector2(10f, 0f);
            qCenter = tail + new Vector2(0f, vDir * 22f);
        }

        if (parchmentSafeLocal.HasValue)
        {
            Rect2 safe = parchmentSafeLocal.Value;
            tip = ClampLocalCenter(tip, 10f, 10f, safe);
            tail = ClampLocalCenter(tail, 16f, 16f, safe);
            ctrl = ClampLocalCenter(ctrl, 12f, 12f, safe);
            qCenter = ClampLocalCenter(qCenter, 14f, 22f, safe);
        }

        List<Vector2> shaftNet = new List<Vector2>(5);
        Vector2 prevLocal = tail;
        for (int i = 0; i <= 4; i++)
        {
            float t = i / 4f;
            float omt = 1f - t;
            Vector2 pt = (omt * omt) * tail + (2f * omt * t) * ctrl + (t * t) * tip;
            shaftNet.Add(ToClampedNetPosition(drawings, pt, parchmentSafeLocal));
            if (i == 3) prevLocal = pt;
        }
        strokes.Add(new BotStrokeSegment { NetPoints = shaftNet, IsAtomic = false, PostPauseMs = 20UL });

        Vector2 tipDir = (tip - prevLocal).LengthSquared() > 1f ? (tip - prevLocal).Normalized() : new Vector2(-sideDir, 0f);
        float barb = 14f;
        strokes.Add(new BotStrokeSegment
        {
            NetPoints = new List<Vector2>(3)
            {
                ToClampedNetPosition(drawings, tip - RotateVec(tipDir, +0.52f) * barb, parchmentSafeLocal),
                ToClampedNetPosition(drawings, tip, parchmentSafeLocal),
                ToClampedNetPosition(drawings, tip - RotateVec(tipDir, -0.52f) * barb, parchmentSafeLocal),
            },
            IsAtomic = true,
            PostPauseMs = 55UL,
        });

        // Procedural '?' behind the arrow tail
        Vector2[] qHook =
        {
            new Vector2(-7f, -12f),
            new Vector2(-1f, -18f),
            new Vector2(7f, -15f),
            new Vector2(8f, -7f),
            new Vector2(1f, -1f),
            new Vector2(0f, 6f),
        };
        List<Vector2> qNet = new List<Vector2>(qHook.Length);
        for (int i = 0; i < qHook.Length; i++)
        {
            Vector2 jit = new Vector2(
                (HashUnit(seed, (ulong)i + 50UL) * 2f - 1f) * 1.2f,
                (HashUnit(seed, (ulong)i + 60UL) * 2f - 1f) * 1.2f);
            qNet.Add(ToClampedNetPosition(drawings, qCenter + qHook[i] + jit, parchmentSafeLocal));
        }
        strokes.Add(new BotStrokeSegment { NetPoints = qNet, IsAtomic = false, PostPauseMs = 35UL });

        Vector2 qDot = qCenter + new Vector2(0f, 14f);
        strokes.Add(new BotStrokeSegment
        {
            NetPoints = new List<Vector2>(3)
            {
                ToClampedNetPosition(drawings, qDot + new Vector2(-2f, -1f), parchmentSafeLocal),
                ToClampedNetPosition(drawings, qDot + new Vector2(2f, 0.5f), parchmentSafeLocal),
                ToClampedNetPosition(drawings, qDot + new Vector2(0f, 2.5f), parchmentSafeLocal),
            },
            IsAtomic = true,
            PostPauseMs = 0UL,
        });

        return strokes;
    }

    private static List<BotStrokeSegment> BuildMirroredEchoStrokes(
        NMapDrawings drawings,
        Rect2 bounds,
        MapDoodleCoordinator.CompletedStroke source,
        float sideDir,
        ulong seed,
        Rect2? parchmentSafeLocal)
    {
        Vector2[] src = source.Resampled;
        int n = src.Length;
        if (n < 4) return new List<BotStrokeSegment>();

        // Downsample/stride to 16..24 crisp points so network emission stays snappy
        int targetPts = Math.Clamp(n, 8, 22);
        float srcSpan = MathF.Max(1f, MathF.Max(source.Bounds.Size.X, source.Bounds.Size.Y));
        float desiredSpan = Math.Clamp(srcSpan * 0.55f, 44f, 96f);
        float scale = desiredSpan / srcSpan;
        float halfSpan = desiredSpan * 0.55f;

        Vector2 srcCenter = source.Centroid;
        Vector2 echoCenter = bounds.GetCenter() + new Vector2(sideDir * (bounds.Size.X * 0.5f + halfSpan + 22f), 6f);

        if (parchmentSafeLocal.HasValue)
        {
            Rect2 safe = parchmentSafeLocal.Value;
            float spaceRight = safe.End.X - bounds.End.X;
            float spaceLeft = bounds.Position.X - safe.Position.X;
            float needed = desiredSpan + 24f;
            if (sideDir > 0f && spaceRight < needed && spaceLeft > spaceRight)
            {
                sideDir = -1f;
                echoCenter = bounds.GetCenter() + new Vector2(-1f * (bounds.Size.X * 0.5f + halfSpan + 22f), 6f);
            }
            else if (sideDir < 0f && spaceLeft < needed && spaceRight > spaceLeft)
            {
                sideDir = 1f;
                echoCenter = bounds.GetCenter() + new Vector2(1f * (bounds.Size.X * 0.5f + halfSpan + 22f), 6f);
            }
            else if (spaceRight < needed && spaceLeft < needed)
            {
                // Place above or below inside parchment if human drew wide across the paper
                float spaceAbove = bounds.Position.Y - safe.Position.Y;
                float spaceBelow = safe.End.Y - bounds.End.Y;
                float vDir = spaceAbove >= spaceBelow ? -1f : 1f;
                echoCenter = new Vector2(
                    bounds.GetCenter().X,
                    (vDir < 0f ? bounds.Position.Y : bounds.End.Y) + vDir * (halfSpan + 16f));
            }
            echoCenter = ClampLocalCenter(echoCenter, halfSpan + 6f, halfSpan + 6f, safe);
        }

        float warpPhase = HashUnit(seed, 80UL) * MathF.PI * 2f;
        float tilt = (HashUnit(seed, 81UL) * 2f - 1f) * 0.22f;

        List<Vector2> echoNet = new List<Vector2>(targetPts);
        for (int i = 0; i < targetPts; i++)
        {
            float fi = (float)i / Math.Max(1, targetPts - 1) * (n - 1);
            int idx0 = (int)fi;
            int idx1 = Math.Min(n - 1, idx0 + 1);
            Vector2 p = src[idx0].Lerp(src[idx1], fi - idx0);

            Vector2 rel = (p - srcCenter) * scale;
            // Horizontal mirror + slight scuffed sinusoidal warp + deterministic Gremlin wobble
            rel.X = -rel.X;
            rel = RotateVec(rel, tilt);
            float t = (float)i / Math.Max(1, targetPts - 1);
            rel.X += MathF.Sin(t * MathF.PI * 3f + warpPhase) * 3.8f;
            rel.Y += MathF.Cos(t * MathF.PI * 2f + warpPhase) * 3.2f;
            rel.X += (HashUnit(seed, (ulong)i + 100UL) * 2f - 1f) * 2.2f;
            rel.Y += (HashUnit(seed, (ulong)i + 140UL) * 2f - 1f) * 2.2f;

            echoNet.Add(ToClampedNetPosition(drawings, echoCenter + rel, parchmentSafeLocal));
        }

        return new List<BotStrokeSegment>(1)
        {
            new BotStrokeSegment { NetPoints = echoNet, IsAtomic = false, PostPauseMs = 0UL },
        };
    }

    // =========================================================================
    //  Shared Procedural Helpers
    // =========================================================================

    public static float ChooseInwardParchmentSide(
        Rect2 artBounds,
        Rect2 mapBounds,
        Rect2? parchmentSafeLocal,
        float neededWidth)
    {
        if (parchmentSafeLocal.HasValue && parchmentSafeLocal.Value.Size.X > 40f)
        {
            Rect2 safe = parchmentSafeLocal.Value;
            float spaceRight = safe.End.X - artBounds.End.X;
            float spaceLeft = artBounds.Position.X - safe.Position.X;

            // If right edge doesn't fit, always go inward left!
            if (spaceRight < neededWidth && spaceLeft >= spaceRight) return -1f;
            // If left edge doesn't fit, always go inward right!
            if (spaceLeft < neededWidth && spaceRight >= spaceLeft) return 1f;
            // If both fit, prefer the side with more parchment breathing room (especially away from right scroll edge)
            if (MathF.Abs(spaceLeft - spaceRight) > 35f)
            {
                return spaceRight >= spaceLeft ? 1f : -1f;
            }
        }

        if (mapBounds.Size.X <= 1f) return -1f;
        float artCx = artBounds.GetCenter().X;
        float mapCx = mapBounds.GetCenter().X;
        if (artCx >= mapBounds.End.X - 30f) return -1f;
        if (artCx <= mapBounds.Position.X + 30f) return 1f;
        return artCx >= mapCx ? -1f : 1f;
    }

    public static Vector2 ClampLocalCenter(Vector2 center, float halfW, float halfH, Rect2? parchmentSafeLocal)
    {
        if (!parchmentSafeLocal.HasValue) return center;
        Rect2 safe = parchmentSafeLocal.Value;
        float minX = safe.Position.X + halfW;
        float maxX = safe.End.X - halfW;
        float minY = safe.Position.Y + halfH;
        float maxY = safe.End.Y - halfH;
        float cx = minX <= maxX ? Math.Clamp(center.X, minX, maxX) : safe.GetCenter().X;
        float cy = minY <= maxY ? Math.Clamp(center.Y, minY, maxY) : safe.GetCenter().Y;
        return new Vector2(cx, cy);
    }

    public static Vector2 ClampLocalPoint(Vector2 localPos, Rect2? parchmentSafeLocal)
    {
        if (!parchmentSafeLocal.HasValue) return localPos;
        Rect2 safe = parchmentSafeLocal.Value;
        return new Vector2(
            Math.Clamp(localPos.X, safe.Position.X, safe.End.X),
            Math.Clamp(localPos.Y, safe.Position.Y, safe.End.Y));
    }

    private static BotStrokeSegment BuildJitteredLine(
        NMapDrawings drawings,
        Vector2 start,
        Vector2 end,
        int samples,
        float jitterPx,
        ulong seed,
        ulong postPauseMs,
        Rect2? parchmentSafeLocal = null)
    {
        int count = Math.Max(2, samples);
        Vector2 delta = end - start;
        float len = delta.Length();
        Vector2 perp = len > 1f ? new Vector2(-delta.Y / len, delta.X / len) : new Vector2(0f, 1f);

        List<Vector2> pts = new List<Vector2>(count);
        for (int i = 0; i < count; i++)
        {
            float t = (float)i / (count - 1);
            Vector2 p = start.Lerp(end, t);
            if (i > 0 && i < count - 1)
            {
                float off = (HashUnit(seed, (ulong)i + 3UL) * 2f - 1f) * jitterPx;
                p += perp * off;
            }
            pts.Add(ToClampedNetPosition(drawings, p, parchmentSafeLocal));
        }

        return new BotStrokeSegment
        {
            NetPoints = pts,
            IsAtomic = count <= 4,
            PostPauseMs = postPauseMs,
        };
    }

    private static List<Vector2> BuildWobblyCircleNetPoints(
        NMapPoint node,
        NMapDrawings drawings,
        int seat,
        int overlapIdx,
        StrokeStyle style,
        Random rng,
        out float drawRadius)
    {
        Transform2D ptXf = node.GetGlobalTransform();
        Transform2D drawInv = drawings.GetGlobalTransform().Inverse();
        Vector2 localCenter = node.PivotOffset.LengthSquared() > 0.01f ? node.PivotOffset : node.Size * 0.5f;
        Vector2 centerInDrawings = drawInv * (ptXf * localCenter);

        float baseRadius = MathF.Max(node.Size.X, node.Size.Y) * 0.56f;
        if (baseRadius < 26f) baseRadius = 40f;
        baseRadius = Math.Clamp(baseRadius, 34f, 80f);

        Vector2 edgeInDrawings = drawInv * (ptXf * (localCenter + new Vector2(baseRadius, 0f)));
        drawRadius = Math.Clamp(centerInDrawings.DistanceTo(edgeInDrawings), 30f, 92f);
        drawRadius += overlapIdx * 8.5f;

        const int pointCount = 14;
        List<Vector2> netPoints = new List<Vector2>(pointCount);
        float startAngle = -MathF.PI * 0.5f + seat * 1.15f + overlapIdx * 2.1f;
        float totalSweep = MathF.PI * 2.0f * style.CircleOvershoot;
        float phaseA = (float)(rng.NextDouble() * Math.PI * 2.0);
        float phaseB = (float)(rng.NextDouble() * Math.PI * 2.0);
        float aspectX = 1.0f + (float)(rng.NextDouble() * 0.12 - 0.06);
        float aspectY = 1.0f + (float)(rng.NextDouble() * 0.12 - 0.06);

        for (int i = 0; i < pointCount; i++)
        {
            float t = (float)i / (pointCount - 1);
            float theta = startAngle + t * totalSweep;
            float wobble = 1.0f
                + style.CircleWobble * MathF.Sin(theta * 2f + phaseA)
                + (style.CircleWobble * 0.65f) * MathF.Cos(theta * 3f + phaseB);
            float rx = drawRadius * aspectX * wobble;
            float ry = drawRadius * aspectY * wobble;

            Vector2 localPos = centerInDrawings + new Vector2(MathF.Cos(theta) * rx, MathF.Sin(theta) * ry);
            netPoints.Add(ToClampedNetPosition(drawings, localPos));
        }
        return netPoints;
    }

    private static float ComputeNodeEndTrim(NMapPoint node, MapPoint mp, NMapDrawings drawings)
    {
        if (mp.PointType == MapPointType.Boss)
        {
            Transform2D ptXf = node.GetGlobalTransform();
            Transform2D drawInv = drawings.GetGlobalTransform().Inverse();
            Vector2 localCenter = node.PivotOffset.LengthSquared() > 0.01f ? node.PivotOffset : node.Size * 0.5f;
            Vector2 centerInDrawings = drawInv * (ptXf * localCenter);
            float halfSpan = MathF.Max(node.Size.X, node.Size.Y) * 0.45f;
            if (halfSpan < 30f) halfSpan = 42f;
            Vector2 edgeInDrawings = drawInv * (ptXf * (localCenter + new Vector2(halfSpan, 0f)));
            return Math.Clamp(centerInDrawings.DistanceTo(edgeInDrawings), 32f, 56f);
        }
        return 30f;
    }

    public static Vector2 ToClampedNetPosition(NMapDrawings drawings, Vector2 localPos)
    {
        return ToClampedNetPosition(drawings, localPos, null);
    }

    public static Vector2 ToClampedNetPosition(NMapDrawings drawings, Vector2 localPos, Rect2? parchmentSafeLocal)
    {
        if (parchmentSafeLocal.HasValue)
        {
            localPos = ClampLocalPoint(localPos, parchmentSafeLocal);
        }
        Vector2 netPos = drawings.ToNetPosition(localPos);
        netPos.X = Math.Clamp(netPos.X, -2.95f, 2.95f);
        netPos.Y = Math.Clamp(netPos.Y, -1.95f, 1.95f);
        return netPos;
    }

    private static Vector2 RotateVec(Vector2 v, float radians)
    {
        float c = MathF.Cos(radians);
        float s = MathF.Sin(radians);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    private static ulong BuildSeed(ulong botPeerId, int actIdx, int floor, MapCoord from, MapCoord to)
    {
        unchecked
        {
            ulong h = botPeerId * 0x9E3779B97F4A7C15UL;
            h ^= (ulong)(uint)((actIdx * 397) ^ (floor * 31)) * 0xBF58476D1CE4E5B9UL;
            h ^= (ulong)(uint)((from.row << 16) ^ from.col) * 0x94D049BB133111EBUL;
            h ^= (ulong)(uint)((to.row << 16) ^ to.col) * 0xD6E8FEB86659FD93UL;
            return MixHash(h);
        }
    }

    private static ulong MixHash(ulong seed)
    {
        unchecked
        {
            seed += 0x9E3779B97F4A7C15UL;
            seed = (seed ^ (seed >> 30)) * 0xBF58476D1CE4E5B9UL;
            seed = (seed ^ (seed >> 27)) * 0x94D049BB133111EBUL;
            return seed ^ (seed >> 31);
        }
    }

    private static float HashUnit(ulong seed, ulong salt)
    {
        ulong h = MixHash(seed ^ (salt * 0x9E3779B97F4A7C15UL));
        return (h & 0xFFFFUL) / 65535f;
    }
}
