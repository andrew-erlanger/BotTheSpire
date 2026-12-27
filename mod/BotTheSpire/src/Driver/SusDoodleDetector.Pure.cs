using System;
using System.Collections.Generic;
using BotTheSpire.PureCs;
using BotTheSpire.Tutor;

namespace BotTheSpire.Driver;

public readonly struct SusDoodleEvaluation
{
    public bool IsSusDoodle { get; init; }
    public bool IsGeometricMatch { get; init; }
    public bool IsCnnMatch { get; init; }
    public float GeometricScore { get; init; }
    public float CnnSusProb { get; init; }
    public string MatchedStyle { get; init; }
    public string RejectReason { get; init; }
}

public enum SusDoodleCoDoodleChoice
{
    MuseumFrame,
    TinyCrown,
    ArrowQuestion,
    CensorBar,
    TinyBowtie,
}

public readonly struct SusDoodleBeat
{
    public int BeatIndex { get; init; }
    public int Seat { get; init; }
    public string Personality { get; init; }
    public ulong DelayMs { get; init; }
    public string Line { get; init; }
    public bool IsRoast { get; init; }
    public bool TriggersCoDoodle { get; init; }
    public SusDoodleCoDoodleChoice CoDoodle { get; init; }
}

public sealed class SusDoodleReactionPlan
{
    public List<SusDoodleBeat> Beats { get; init; } = new List<SusDoodleBeat>(3);
    public SusDoodleCoDoodleChoice CoDoodle { get; init; }
    public int CoDoodleSeat { get; init; } = -1;
    public ulong CoDoodleDelayMs { get; init; }
}

public enum PenUpReEvalOutcome
{
    Wait,
    FireSusDoodle,
    FireHighConfSketch,
    CheckTactical,
    FireArtisticFallback,
}

public readonly struct PenUpReEvalDecision
{
    public PenUpReEvalOutcome Outcome { get; init; }
    public SusDoodleEvaluation SusEval { get; init; }
    public SketchPrediction CnnPred { get; init; }
    public ulong ElapsedSincePenUpMs { get; init; }
}

/// <summary>
/// Pure-C# rotation-invariant geometric + Sketch-CNN hybrid detector for classic map doodles
/// (<c>SusDoodle</c>), continuous pen-up re-evaluation policy, and 1–3 bot staggered pile-on planner.
/// Zero Godot/MegaCrit dependencies so xUnit exercises the exact runtime logic!
/// </summary>
public static class SusDoodleDetector
{
    public const string SusLabel = "sus_doodle";

    // Timing constants for continuous pen-up re-evaluation (human-like instant reaction!)
    public const ulong SusDoodlePenUpGuardMs = 380UL;
    public const ulong HighConfSketchPenUpGuardMs = 460UL;
    public const ulong TacticalDebounceMs = 650UL;
    public const ulong ArtisticFallbackCapMs = 2_800UL;
    public const ulong RecentClusterAbsorbWindowMs = 8_000UL;
    public const float HighConfSketchProbThreshold = 0.78f;
    public const float HighConfSketchMarginRatio = 2.50f;

    // Geometry thresholds (in local canvas pixels)
    private const float MinCombinedDiagPx = 65f;
    private const float MinTotalInkPx = 120f;
    private const float MinMainStrokeLenPx = 22f;

    private sealed class StrokeInfo
    {
        public (float X, float Y)[] Raw = Array.Empty<(float X, float Y)>();
        public (float X, float Y)[] Resampled = Array.Empty<(float X, float Y)>();
        public float MinX, MaxX, MinY, MaxY;
        public float Width, Height, Diag;
        public float PathLen;
        public float DirectDist;
        public float TotalAbsTurn;
        public float Cx, Cy;
        public float MajorX, MajorY;
        public float MinorX, MinorY;
        public float MajorSpan, MinorSpan;
        public float ObbAspect;
        public bool IsMinorDetail;
    }

    public static SusDoodleEvaluation Evaluate(
        IReadOnlyList<IReadOnlyList<(float X, float Y)>>? strokes,
        SketchPrediction? cnnPred = null)
    {
        float cnnSusProb = ExtractSusProb(cnnPred);

        if (strokes == null || strokes.Count == 0)
        {
            return Reject("empty", cnnSusProb);
        }

        // 1. Parse valid finite strokes
        List<StrokeInfo> all = new List<StrokeInfo>(strokes.Count);
        float gMinX = float.MaxValue, gMaxX = float.MinValue;
        float gMinY = float.MaxValue, gMaxY = float.MinValue;
        float totalInk = 0f;

        for (int i = 0; i < strokes.Count; i++)
        {
            StrokeInfo? info = Analyze(strokes[i]);
            if (info == null) continue;
            all.Add(info);
            totalInk += info.PathLen;
            if (info.MinX < gMinX) gMinX = info.MinX;
            if (info.MaxX > gMaxX) gMaxX = info.MaxX;
            if (info.MinY < gMinY) gMinY = info.MinY;
            if (info.MaxY > gMaxY) gMaxY = info.MaxY;
        }

        if (all.Count == 0) return Reject("no_valid_strokes", cnnSusProb);

        float combW = gMaxX - gMinX;
        float combH = gMaxY - gMinY;
        float combDiag = MathF.Sqrt(combW * combW + combH * combH);

        if (combDiag < MinCombinedDiagPx || totalInk < MinTotalInkPx)
        {
            return Reject("too_small", cnnSusProb);
        }

        // 2. Hard Negative Guardrails (ZERO false positives on normal map tactical strokes!)
        if (IsNegativeTacticalShape(strokes, all, combDiag, out string rejectReason))
        {
            return Reject(rejectReason, cnnSusProb);
        }

        // Separate main strokes from tiny optional detail strokes (e.g., glans collar or tip slit)
        List<StrokeInfo> main = new List<StrokeInfo>(all.Count);
        for (int i = 0; i < all.Count; i++)
        {
            bool isMinor = all.Count >= 2 && all[i].PathLen < MathF.Max(MinMainStrokeLenPx, totalInk * 0.085f)
                && all[i].Diag < combDiag * 0.28f;
            all[i].IsMinorDetail = isMinor;
            if (!isMinor)
            {
                main.Add(all[i]);
            }
        }
        if (main.Count == 0) main.AddRange(all);

        // 3. Pure Geometric Pattern Detectors (100% Rotation-Invariant!)
        float bestGeoScore = 0f;
        string bestStyle = "none";

        // Pattern A: 3+ main strokes -> 2 rounded base bulbs + elongated tubular shaft (3-stroke, 4-stroke walls, 5-stroke w/ tip)
        if (main.Count >= 3 && main.Count <= 6)
        {
            float s3 = ScoreThreeStrokeTwinBulbs(main, combDiag);
            if (s3 > bestGeoScore)
            {
                bestGeoScore = s3;
                bestStyle = "3_stroke_twin_bulbs";
            }
        }

        // Pattern B: 2 main strokes -> double-lobe / W / figure-8 base + elongated shaft arch
        if (main.Count == 2)
        {
            float s2 = ScoreTwoStrokeDoubleLobe(main[0], main[1], combDiag);
            if (s2 > bestGeoScore)
            {
                bestGeoScore = s2;
                bestStyle = "2_stroke_double_lobe";
            }
        }

        // Pattern C: 1 main stroke -> continuous outline silhouette (loop-arch-loop)
        if (main.Count == 1)
        {
            float s1 = ScoreContinuousOutline(main[0], combDiag);
            if (s1 > bestGeoScore)
            {
                bestGeoScore = s1;
                bestStyle = "1_stroke_outline";
            }
        }

        // Pattern D: Unified 2-stroke asymmetric silhouette (e.g. stroke 1 = left bulb + shaft, stroke 2 = right bulb)
        if (main.Count == 2)
        {
            float su = ScoreUnifiedMultiStrokeSilhouette(main, combDiag);
            if (su > bestGeoScore)
            {
                bestGeoScore = su;
                bestStyle = "2_stroke_silhouette";
            }
        }

        bool geoMatch = bestGeoScore >= 0.72f;

        // 4. Hybrid Fusion with Sketch-CNN (when provided)
        bool cnnHighMatch = false;
        bool cnnFusedMatch = false;
        if (cnnPred.HasValue && cnnPred.Value.IsValid && IsSusLabel(cnnPred.Value.Top1Label))
        {
            SketchPrediction p = cnnPred.Value;
            // Standalone high-confidence CNN match (already passed negative tactical guardrails above!)
            if (p.Top1Prob >= 0.62f && p.Top1Prob >= p.Top2Prob * 1.80f)
            {
                cnnHighMatch = true;
            }
            // Corroborated fusion: moderate CNN confidence + supporting geometry OR clear top2 margin
            else if (p.Top1Prob >= 0.42f
                && (bestGeoScore >= 0.40f || (p.Top1Prob >= 0.50f && p.Top1Prob >= p.Top2Prob * 1.50f)))
            {
                cnnFusedMatch = true;
            }
        }

        bool isSus = geoMatch || cnnHighMatch || cnnFusedMatch;
        string style = geoMatch
            ? bestStyle
            : (cnnHighMatch ? "cnn_high" : (cnnFusedMatch ? "cnn_geo_fused" : "none"));

        return new SusDoodleEvaluation
        {
            IsSusDoodle = isSus,
            IsGeometricMatch = geoMatch,
            IsCnnMatch = cnnHighMatch || cnnFusedMatch,
            GeometricScore = bestGeoScore,
            CnnSusProb = cnnSusProb,
            MatchedStyle = style,
            RejectReason = isSus ? "" : "below_threshold",
        };
    }

    public static bool IsSusLabel(string? label) =>
        !string.IsNullOrWhiteSpace(label)
        && string.Equals(label.Trim(), SusLabel, StringComparison.OrdinalIgnoreCase);

    public static bool IsHighConfidenceNonSusSketch(SketchPrediction pred)
    {
        if (!pred.IsValid) return false;
        string lbl = pred.Top1Label.Trim();
        if (string.Equals(lbl, "unknown", StringComparison.OrdinalIgnoreCase)) return false;
        if (IsSusLabel(lbl)) return false;
        return pred.Top1Prob >= HighConfSketchProbThreshold
            && pred.Top1Prob >= pred.Top2Prob * HighConfSketchMarginRatio;
    }

    // =========================================================================
    //  Negative Guardrails (ZERO False Positives on Tactical Map Gestures)
    // =========================================================================

    private static bool IsNegativeTacticalShape(
        IReadOnlyList<IReadOnlyList<(float X, float Y)>> rawStrokes,
        List<StrokeInfo> all,
        float combDiag,
        out string reason)
    {
        reason = "";

        // 1. Question Mark '?' (1-stroke or 2-stroke)
        if (rawStrokes.Count <= 2 && TutorQuestionMarkDetector.IsQuestionMark(rawStrokes))
        {
            reason = "question_mark";
            return true;
        }

        // 2. Single stroke: reject simple straight/curved route lines and simple circles/ovals
        if (all.Count == 1)
        {
            StrokeInfo s = all[0];
            // Straight or gently curved route trace (narrow minor span or low turning)
            if (s.MinorSpan < 26f || s.TotalAbsTurn < 4.4f)
            {
                reason = "single_line_or_route";
                return true;
            }
            if (s.ObbAspect > 4.2f)
            {
                reason = "skinny_line";
                return true;
            }
            // Simple closed circle or oval (uniform width, single-lobe turn ~2*pi)
            if (IsSimpleCircleOrOval(s))
            {
                reason = "simple_circle";
                return true;
            }
        }

        // 3. 2-stroke 'X' veto (two straight intersecting bars) OR 2-stroke straight route chain
        if (all.Count == 2)
        {
            bool straight0 = IsStraightStroke(all[0]);
            bool straight1 = IsStraightStroke(all[1]);
            if (straight0 && straight1)
            {
                reason = "two_straight_bars";
                return true;
            }
            // Two separate circles with NO shaft (both compact rounded shapes, neither elongated)
            if (IsBulbCandidate(all[0], combDiag * 1.4f) && IsBulbCandidate(all[1], combDiag * 1.4f)
                && all[0].ObbAspect <= 1.65f && all[1].ObbAspect <= 1.65f
                && all[0].PathLen < 1.35f * MathF.PI * MathF.Max(all[0].MajorSpan, 1f)
                && all[1].PathLen < 1.35f * MathF.PI * MathF.Max(all[1].MajorSpan, 1f))
            {
                reason = "two_circles_no_shaft";
                return true;
            }
        }

        // 4. All strokes straight lines (e.g., triangle, square/box frame, zigzag route, star)
        bool allStraight = true;
        for (int i = 0; i < all.Count; i++)
        {
            if (!IsStraightStroke(all[i]))
            {
                allStraight = false;
                break;
            }
        }
        if (allStraight)
        {
            reason = "all_straight_strokes";
            return true;
        }

        return false;
    }

    private static bool IsStraightStroke(StrokeInfo s)
    {
        if (s.DirectDist < 12f) return false;
        return s.PathLen <= 1.38f * s.DirectDist + 14f && s.TotalAbsTurn <= 2.2f;
    }

    private static bool IsSimpleCircleOrOval(StrokeInfo s)
    {
        float closedDist = Dist(s.Raw[0], s.Raw[s.Raw.Length - 1]);
        if (closedDist > MathF.Max(48f, 0.42f * s.Diag)) return false;
        if (s.ObbAspect > 1.85f) return false;
        if (s.TotalAbsTurn < 4.5f || s.TotalAbsTurn > 8.2f) return false;

        // Check radial distance variance from centroid (circles/ovals are convex with low radial variation,
        // whereas a 1-stroke penis outline has strong twin-bulb pinching!)
        // Normalize by PCA axes (an ellipse becomes a unit circle in normalized (u/a, v/b) space!)
        float halfU = MathF.Max(1f, s.MajorSpan * 0.5f);
        float halfV = MathF.Max(1f, s.MinorSpan * 0.5f);
        float sumR = 0f, sumR2 = 0f;
        int n = s.Resampled.Length;
        for (int i = 0; i < n; i++)
        {
            float dx = s.Resampled[i].X - s.Cx;
            float dy = s.Resampled[i].Y - s.Cy;
            float nu = (dx * s.MajorX + dy * s.MajorY) / halfU;
            float nv = (dx * s.MinorX + dy * s.MinorY) / halfV;
            float r = MathF.Sqrt(nu * nu + nv * nv);
            sumR += r;
            sumR2 += r * r;
        }
        float meanR = sumR / Math.Max(1, n);
        float varR = MathF.Max(0f, sumR2 / Math.Max(1, n) - meanR * meanR);
        float cv = MathF.Sqrt(varR) / MathF.Max(0.01f, meanR);
        return cv < 0.20f;
    }

    // =========================================================================
    //  Pattern A: Classic 3-Stroke (or 3–6 Stroke) Twin Bulbs + Tubular Shaft
    // =========================================================================

    private static bool IsBulbCandidate(StrokeInfo s, float combDiag)
    {
        if (s.Diag < 16f || s.Diag > combDiag * 0.68f) return false;
        if (s.ObbAspect > 2.35f) return false;
        // Must curve meaningfully (closed circle OR open 210°+ C-loop — NOT a straight bar!)
        bool curvedEnough = s.TotalAbsTurn >= 2.2f || (s.DirectDist > 1f && s.PathLen >= 1.75f * s.DirectDist);
        if (!curvedEnough) return false;
        if (s.MinorSpan < 11f) return false;
        return true;
    }

    private static float ScoreThreeStrokeTwinBulbs(List<StrokeInfo> main, float combDiag)
    {
        float best = 0f;

        for (int i = 0; i < main.Count; i++)
        {
            if (!IsBulbCandidate(main[i], combDiag)) continue;
            for (int j = i + 1; j < main.Count; j++)
            {
                if (!IsBulbCandidate(main[j], combDiag)) continue;

                StrokeInfo b1 = main[i];
                StrokeInfo b2 = main[j];

                // Similar bulb sizes
                float span1 = MathF.Max(b1.MajorSpan, b1.MinorSpan);
                float span2 = MathF.Max(b2.MajorSpan, b2.MinorSpan);
                float sizeRatio = MathF.Min(span1, span2) / MathF.Max(1f, MathF.Max(span1, span2));
                if (sizeRatio < 0.38f) continue;

                float avgSpan = 0.5f * (span1 + span2);
                float avgR = 0.5f * avgSpan;

                // Side-by-side separation
                float bx = b2.Cx - b1.Cx;
                float by = b2.Cy - b1.Cy;
                float bulbDist = MathF.Sqrt(bx * bx + by * by);
                if (bulbDist < 0.50f * avgR || bulbDist > 3.25f * avgR) continue;

                float baseCx = 0.5f * (b1.Cx + b2.Cx);
                float baseCy = 0.5f * (b1.Cy + b2.Cy);
                float axisTx = bx / bulbDist;
                float axisTy = by / bulbDist;
                // Perpendicular shaft axis candidate
                float axisSx = -axisTy;
                float axisSy = axisTx;

                // Collect all remaining non-bulb main strokes as shaft strokes
                List<(float X, float Y)> shaftPts = new List<(float X, float Y)>(96);
                float shaftInk = 0f;
                float shaftTurn = 0f;
                int shaftCount = 0;
                float sumS = 0f;

                for (int k = 0; k < main.Count; k++)
                {
                    if (k == i || k == j) continue;
                    shaftCount++;
                    shaftInk += main[k].PathLen;
                    shaftTurn += main[k].TotalAbsTurn;
                    var pts = main[k].Resampled;
                    for (int p = 0; p < pts.Length; p++)
                    {
                        shaftPts.Add(pts[p]);
                        sumS += (pts[p].X - baseCx) * axisSx + (pts[p].Y - baseCy) * axisSy;
                    }
                }
                if (shaftCount == 0 || shaftPts.Count < 8) continue;

                // Orient shaft axis +S toward the shaft's centroid
                if (sumS < 0f)
                {
                    axisSx = -axisSx;
                    axisSy = -axisSy;
                }

                // Project shaft points into (s, t) coordinates centered at baseCenter
                float sMin = float.MaxValue, sMax = float.MinValue;
                float tMin = float.MaxValue, tMax = float.MinValue;
                float meanT = 0f;

                for (int p = 0; p < shaftPts.Count; p++)
                {
                    float dx = shaftPts[p].X - baseCx;
                    float dy = shaftPts[p].Y - baseCy;
                    float sv = dx * axisSx + dy * axisSy;
                    float tv = dx * axisTx + dy * axisTy;
                    if (sv < sMin) sMin = sv;
                    if (sv > sMax) sMax = sv;
                    if (tv < tMin) tMin = tv;
                    if (tv > tMax) tMax = tv;
                    meanT += tv;
                }
                meanT /= shaftPts.Count;

                float shaftLen = sMax - sMin;
                float shaftWidth = tMax - tMin;

                // 1. Shaft must be clearly elongated along +S and have real tubular width (not a stick!)
                if (shaftLen < 1.10f * avgSpan) continue;
                if (shaftWidth < MathF.Max(14f, 0.32f * avgSpan)) continue;
                float shaftAspect = shaftLen / MathF.Max(1f, shaftWidth);
                if (shaftAspect < 1.15f) continue;

                // 2. Shaft must root near the twin-bulb base and extend well past the bulbs
                if (sMin < -1.35f * avgR || sMin > 1.35f * avgR) continue;
                if (sMax < 1.75f * avgR) continue;

                // 3. Shaft must be roughly centered between the two bulbs
                if (MathF.Abs(meanT) > MathF.Max(avgR * 0.90f, bulbDist * 0.60f)) continue;

                // 4. Shaft must be narrower than the twin-bulb base (not a wide umbrella/mushroom cap!)
                float twinBaseWidth = bulbDist + avgSpan;
                if (shaftWidth > twinBaseWidth * 1.05f) continue;

                // 5. Tubular walls + rounded tip check (rejects smiley face mouth or single straight line!)
                if (!HasTubularShaftProfile(shaftPts, baseCx, baseCy, axisSx, axisSy, axisTx, axisTy, sMin, sMax, meanT, shaftWidth))
                {
                    continue;
                }

                // 6. Single-stroke shaft needs arch turn (unless 2+ shaft strokes form left wall + right wall)
                if (shaftCount == 1 && shaftTurn < 1.85f) continue;

                // Compute confidence score
                float score = 0.80f;
                if (shaftAspect >= 1.50f) score += 0.08f;
                if (twinBaseWidth / MathF.Max(1f, shaftWidth) >= 1.35f) score += 0.07f;
                if (sizeRatio >= 0.65f) score += 0.05f;
                if (score > best) best = MathF.Min(1f, score);
            }
        }

        return best;
    }

    private static bool HasTubularShaftProfile(
        List<(float X, float Y)> pts,
        float originX, float originY,
        float sx, float sy,
        float tx, float ty,
        float sMin, float sMax,
        float centerT,
        float shaftWidth)
    {
        float len = sMax - sMin;
        if (len < 20f || shaftWidth < 12f) return false;

        bool midLeft = false, midRight = false;
        float midMinT = float.MaxValue, midMaxT = float.MinValue;
        float tipMinT = float.MaxValue, tipMaxT = float.MinValue;
        bool tipCenterBridged = false;
        int midCount = 0;

        for (int i = 0; i < pts.Count; i++)
        {
            float dx = pts[i].X - originX;
            float dy = pts[i].Y - originY;
            float sNorm = ((dx * sx + dy * sy) - sMin) / len;
            float tRel = (dx * tx + dy * ty) - centerT;

            if (sNorm >= 0.25f && sNorm <= 0.78f)
            {
                midCount++;
                if (tRel < -0.14f * shaftWidth) midLeft = true;
                if (tRel > 0.14f * shaftWidth) midRight = true;
                if (tRel < midMinT) midMinT = tRel;
                if (tRel > midMaxT) midMaxT = tRel;
            }
            if (sNorm >= 0.76f)
            {
                if (tRel < tipMinT) tipMinT = tRel;
                if (tRel > tipMaxT) tipMaxT = tRel;
                if (MathF.Abs(tRel) <= 0.40f * shaftWidth) tipCenterBridged = true;
            }
        }

        if (!midLeft || !midRight || midCount < 4) return false;
        if (!tipCenterBridged) return false;

        float midW = midMaxT - midMinT;
        float tipW = tipMaxT >= tipMinT ? (tipMaxT - tipMinT) : 0f;
        // Reject mushroom-cap flare at the tip
        if (midW > 4f && tipW > midW * 1.40f + 8f) return false;

        return true;
    }

    // =========================================================================
    //  Pattern B: Classic 2-Stroke (Double-Lobe / W / ∞ Base + Elongated Shaft)
    // =========================================================================

    private static float ScoreTwoStrokeDoubleLobe(StrokeInfo s0, StrokeInfo s1, float combDiag)
    {
        float a = ScoreTwoStrokeOrdered(baseStroke: s0, shaftStroke: s1, combDiag);
        float b = ScoreTwoStrokeOrdered(baseStroke: s1, shaftStroke: s0, combDiag);
        return MathF.Max(a, b);
    }

    private static float ScoreTwoStrokeOrdered(StrokeInfo baseStroke, StrokeInfo shaftStroke, float combDiag)
    {
        // Shaft must be an elongated rounded arch/capsule (NOT a single straight line!)
        if (shaftStroke.MinorSpan < 14f) return 0f;
        if (shaftStroke.ObbAspect < 1.28f) return 0f;
        if (shaftStroke.TotalAbsTurn < 1.95f) return 0f;

        // Shaft axis S = shaftStroke's major PCA axis, oriented AWAY from baseStroke
        float sx = shaftStroke.MajorX;
        float sy = shaftStroke.MajorY;
        float tx = shaftStroke.MinorX;
        float ty = shaftStroke.MinorY;

        float toBaseS = (baseStroke.Cx - shaftStroke.Cx) * sx + (baseStroke.Cy - shaftStroke.Cy) * sy;
        if (toBaseS > 0f)
        {
            sx = -sx;
            sy = -sy;
        }

        // Project shaftStroke into (s, t) relative to shaft centroid
        float shSMin = float.MaxValue, shSMax = float.MinValue;
        float shTMin = float.MaxValue, shTMax = float.MinValue;
        float shMeanT = 0f;
        var shPts = shaftStroke.Resampled;
        for (int i = 0; i < shPts.Length; i++)
        {
            float dx = shPts[i].X - shaftStroke.Cx;
            float dy = shPts[i].Y - shaftStroke.Cy;
            float sv = dx * sx + dy * sy;
            float tv = dx * tx + dy * ty;
            if (sv < shSMin) shSMin = sv;
            if (sv > shSMax) shSMax = sv;
            if (tv < shTMin) shTMin = tv;
            if (tv > shTMax) shTMax = tv;
            shMeanT += tv;
        }
        shMeanT /= Math.Max(1, shPts.Length);

        float shaftLen = shSMax - shSMin;
        float shaftWidth = shTMax - shTMin;
        if (shaftLen < 45f || shaftWidth < 14f) return 0f;

        // Verify tubular shaft profile (2 walls + rounded tip)
        List<(float X, float Y)> shList = new List<(float X, float Y)>(shPts);
        if (!HasTubularShaftProfile(shList, shaftStroke.Cx, shaftStroke.Cy, sx, sy, tx, ty, shSMin, shSMax, shMeanT, shaftWidth))
        {
            return 0f;
        }

        // Project baseStroke into the SAME (s, t) frame (relative to shaft base at s = shSMin, t = shMeanT)
        float bSMin = float.MaxValue, bSMax = float.MinValue;
        float bTMin = float.MaxValue, bTMax = float.MinValue;
        float bMeanS = 0f, bMeanT = 0f;
        var bPts = baseStroke.Resampled;

        // Track left/right/center S-extents to verify twin rounded lobes (rejecting T-shaped sword hilts & convex mushroom caps!)
        float leftMinS = float.MaxValue, leftMaxS = float.MinValue;
        float rightMinS = float.MaxValue, rightMaxS = float.MinValue;
        float centerMinS = float.MaxValue;
        int leftCnt = 0, rightCnt = 0;

        for (int i = 0; i < bPts.Length; i++)
        {
            float dx = bPts[i].X - shaftStroke.Cx;
            float dy = bPts[i].Y - shaftStroke.Cy;
            float sv = (dx * sx + dy * sy) - shSMin; // 0 = base of shaft, +shaftLen = tip of shaft
            float tv = (dx * tx + dy * ty) - shMeanT;
            if (sv < bSMin) bSMin = sv;
            if (sv > bSMax) bSMax = sv;
            if (tv < bTMin) bTMin = tv;
            if (tv > bTMax) bTMax = tv;
            bMeanS += sv;
            bMeanT += tv;
        }
        bMeanS /= Math.Max(1, bPts.Length);
        bMeanT /= Math.Max(1, bPts.Length);

        float bSpanS = bSMax - bSMin;
        float bSpanT = bTMax - bTMin;

        // 1. Base must sit near the base end of the shaft (not floating in the middle or at the tip)
        if (bMeanS < -0.60f * shaftLen || bMeanS > 0.35f * shaftLen) return 0f;
        if (bSMax > 0.62f * shaftLen) return 0f;

        // 2. Base must bulge clearly wider than the shaft on BOTH left and right sides!
        if (bSpanT < 1.25f * shaftWidth) return 0f;
        if (bTMin > -0.52f * shaftWidth || bTMax < 0.52f * shaftWidth) return 0f;
        if (MathF.Abs(bMeanT) > 0.45f * bSpanT) return 0f;

        // 3. Base must be chunky double-lobe (NOT a straight crossbar like a sword hilt!)
        if (bSpanS < MathF.Max(18f, 0.28f * bSpanT)) return 0f;
        if (bSpanS > 1.25f * bSpanT || bSpanS > 0.85f * shaftLen) return 0f;
        if (baseStroke.TotalAbsTurn < 3.10f) return 0f;
        if (baseStroke.PathLen < 1.50f * bSpanT) return 0f;

        // 4. Double-lobe cleavage check (cleanly rejects a single convex mushroom umbrella cap!)
        for (int i = 0; i < bPts.Length; i++)
        {
            float dx = bPts[i].X - shaftStroke.Cx;
            float dy = bPts[i].Y - shaftStroke.Cy;
            float sv = (dx * sx + dy * sy) - shSMin;
            float tv = (dx * tx + dy * ty) - shMeanT;
            if (tv < -0.15f * bSpanT)
            {
                leftCnt++;
                if (sv < leftMinS) leftMinS = sv;
                if (sv > leftMaxS) leftMaxS = sv;
            }
            else if (tv > 0.15f * bSpanT)
            {
                rightCnt++;
                if (sv < rightMinS) rightMinS = sv;
                if (sv > rightMaxS) rightMaxS = sv;
            }
            if (MathF.Abs(tv) <= 0.10f * bSpanT)
            {
                if (sv < centerMinS) centerMinS = sv;
            }
        }
        if (leftCnt < 3 || rightCnt < 3) return 0f;

        // Both outer lobes must be genuine chunky bulbs spanning >= 45% of bSpanS (cleanly rejects T-shaped sword crossguards!)
        if ((leftMaxS - leftMinS) < 0.45f * bSpanS || (rightMaxS - rightMinS) < 0.45f * bSpanS)
        {
            return 0f;
        }

        // A double-lobe W / figure-8 base has two outer lobes sticking out further in -S than the center!
        // If the center sticks out further than BOTH left & right lobes (e.g. a sword pommel/handle or convex mushroom dome), REJECT!
        float lobeFloor = MathF.Max(leftMinS, rightMinS);
        if (centerMinS != float.MaxValue && centerMinS < MathF.Min(leftMinS, rightMinS) - 0.04f * bSpanS)
        {
            return 0f;
        }
        bool hasCenterCleavage = centerMinS == float.MaxValue || (centerMinS > lobeFloor + 0.04f * bSpanS);
        bool hasDoubleLoopTurn = baseStroke.TotalAbsTurn >= 5.2f && (centerMinS == float.MaxValue || centerMinS >= MathF.Min(leftMinS, rightMinS) - 0.02f * bSpanS);
        if (!hasCenterCleavage && !hasDoubleLoopTurn) return 0f;

        float score = 0.80f;
        if (bSpanT / MathF.Max(1f, shaftWidth) >= 1.55f) score += 0.08f;
        if (hasCenterCleavage) score += 0.07f;
        if (shaftStroke.ObbAspect >= 1.65f) score += 0.05f;
        return MathF.Min(1f, score);
    }

    // =========================================================================
    //  Pattern C & D: 1-Stroke Continuous Outline & Unified Silhouette
    // =========================================================================

    private static float ScoreContinuousOutline(StrokeInfo s, float combDiag)
    {
        if (s.TotalAbsTurn < 5.0f || s.TotalAbsTurn > 14.5f) return 0f;
        List<(float X, float Y)> pts = new List<(float X, float Y)>(s.Resampled);
        return ScoreSilhouettePoints(pts, s.TotalAbsTurn, combDiag, isSingleStroke: true);
    }

    private static float ScoreUnifiedMultiStrokeSilhouette(List<StrokeInfo> main, float combDiag)
    {
        List<(float X, float Y)> pts = new List<(float X, float Y)>(160);
        float totalTurn = 0f;
        for (int i = 0; i < main.Count; i++)
        {
            pts.AddRange(main[i].Resampled);
            totalTurn += main[i].TotalAbsTurn;
        }
        if (totalTurn < 5.2f) return 0f;
        return ScoreSilhouettePoints(pts, totalTurn, combDiag, isSingleStroke: false);
    }

    private static float ScoreSilhouettePoints(
        List<(float X, float Y)> pts,
        float totalTurn,
        float combDiag,
        bool isSingleStroke)
    {
        if (pts.Count < 20) return 0f;

        ComputePca(pts, out float cx, out float cy, out float ux, out float uy, out float vx, out float vy);

        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;
        for (int i = 0; i < pts.Count; i++)
        {
            float dx = pts[i].X - cx;
            float dy = pts[i].Y - cy;
            float u = dx * ux + dy * uy;
            float v = dx * vx + dy * vy;
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        float uSpan = maxU - minU;
        float vSpan = maxV - minV;
        if (uSpan < 70f || vSpan < 34f) return 0f;
        float aspect = uSpan / MathF.Max(1f, vSpan);
        if (aspect < 1.08f || aspect > 3.85f) return 0f;

        // Test BOTH orientations along major axis (+U and -U) for 100% rotation invariance!
        float sPos = ScoreDirectedSilhouette(pts, cx, cy, ux, uy, vx, vy, minU, maxU, uSpan, vSpan, totalTurn, isSingleStroke);
        float sNeg = ScoreDirectedSilhouette(pts, cx, cy, -ux, -uy, -vx, -vy, -maxU, -minU, uSpan, vSpan, totalTurn, isSingleStroke);
        return MathF.Max(sPos, sNeg);
    }

    private static float ScoreDirectedSilhouette(
        List<(float X, float Y)> pts,
        float cx, float cy,
        float sx, float sy,
        float tx, float ty,
        float minS, float maxS,
        float sSpan, float tSpan,
        float totalTurn,
        bool isSingleStroke)
    {
        // Compute 10 axial bins from s=0 (base) to s=1 (tip)
        const int Bins = 10;
        float[] bMinT = new float[Bins];
        float[] bMaxT = new float[Bins];
        int[] bCnt = new int[Bins];
        for (int b = 0; b < Bins; b++)
        {
            bMinT[b] = float.MaxValue;
            bMaxT[b] = float.MinValue;
        }

        // First compute shaft centerline tCenter from bins 4..8 (s in 0.40..0.90)
        float shaftTSum = 0f;
        int shaftTCnt = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            float dx = pts[i].X - cx;
            float dy = pts[i].Y - cy;
            float sNorm = ((dx * sx + dy * sy) - minS) / sSpan;
            float tv = dx * tx + dy * ty;
            int bin = Math.Clamp((int)(sNorm * Bins), 0, Bins - 1);
            if (tv < bMinT[bin]) bMinT[bin] = tv;
            if (tv > bMaxT[bin]) bMaxT[bin] = tv;
            bCnt[bin]++;
            if (sNorm >= 0.42f && sNorm <= 0.86f)
            {
                shaftTSum += tv;
                shaftTCnt++;
            }
        }
        if (shaftTCnt < 6) return 0f;
        float tCenter = shaftTSum / shaftTCnt;

        // 1. Base zone (s in [0.00..0.38]) must be WIDE and bulge symmetrically on BOTH sides of shaft centerline
        float baseMinT = float.MaxValue, baseMaxT = float.MinValue;
        for (int b = 0; b <= 3; b++)
        {
            if (bCnt[b] == 0) continue;
            if (bMinT[b] < baseMinT) baseMinT = bMinT[b];
            if (bMaxT[b] > baseMaxT) baseMaxT = bMaxT[b];
        }
        if (baseMaxT <= baseMinT) return 0f;
        float baseWidth = baseMaxT - baseMinT;
        float baseLeftExt = tCenter - baseMinT;
        float baseRightExt = baseMaxT - tCenter;
        if (baseLeftExt < 0.34f * baseWidth || baseRightExt < 0.34f * baseWidth) return 0f;

        // 2. Shaft zone (s in [0.42..0.84]) must be distinctly NARROWER and PARALLEL-WALLED (not tapering to a point like a heart or bat wing!)
        List<float> shaftBinWidths = new List<float>(5);
        int populatedShaftBins = 0;
        float shaftUnionMinT = float.MaxValue, shaftUnionMaxT = float.MinValue;
        float maxMidShaftW = 0f;
        for (int b = 4; b <= 8; b++)
        {
            if (bCnt[b] >= 2 && bMaxT[b] > bMinT[b])
            {
                float w = bMaxT[b] - bMinT[b];
                shaftBinWidths.Add(w);
                populatedShaftBins++;
                if (b <= 7)
                {
                    if (bMinT[b] < shaftUnionMinT) shaftUnionMinT = bMinT[b];
                    if (bMaxT[b] > shaftUnionMaxT) shaftUnionMaxT = bMaxT[b];
                }
                if (b <= 6 && w > maxMidShaftW) maxMidShaftW = w;
            }
        }
        if (populatedShaftBins < 3 || shaftUnionMaxT <= shaftUnionMinT) return 0f;
        shaftBinWidths.Sort();
        float shaftWidth = shaftBinWidths[shaftBinWidths.Count / 2];
        if (shaftWidth < MathF.Max(14f, 0.14f * sSpan)) return 0f;

        // Critical base-to-shaft narrowing ratio (rejects circles, ovals, squares, and mid-wide shapes like bats!)
        float widthRatio = baseWidth / MathF.Max(1f, shaftWidth);
        if (widthRatio < 1.46f) return 0f;
        if (maxMidShaftW > 1f && baseWidth / maxMidShaftW < 1.30f) return 0f;

        // Base MUST bulge outward past BOTH the left wall AND the right wall of the shaft (rejects one-sided wings!)
        if (baseMinT > shaftUnionMinT - 0.18f * shaftWidth || baseMaxT < shaftUnionMaxT + 0.18f * shaftWidth) return 0f;

        // Parallel shaft walls check: upper shaft (bins 6..8) must NOT taper to a sharp point like a heart/teardrop/wing,
        // and must NOT flare wider than the mid shaft like a dumbbell!
        float midShaftW = bCnt[5] >= 2 ? (bMaxT[5] - bMinT[5]) : shaftWidth;
        float upperShaftW = bCnt[7] >= 2 ? (bMaxT[7] - bMinT[7]) : (bCnt[6] >= 2 ? (bMaxT[6] - bMinT[6]) : shaftWidth);
        if (upperShaftW < 0.55f * midShaftW) return 0f;
        if (upperShaftW > 1.45f * midShaftW + 8f) return 0f;
        if (bCnt[8] >= 2 && (bMaxT[8] - bMinT[8]) < 0.42f * shaftWidth) return 0f;

        // Verify shaft actually has two hollow parallel walls on opposite sides of tCenter
        bool hasLeftWall = false, hasRightWall = false;
        int midShaftTotalPts = 0, midShaftWallPts = 0;
        float leftBaseMinS = float.MaxValue, rightBaseMinS = float.MaxValue, centerBaseMinS = float.MaxValue;
        float tipCenterMaxS = float.MinValue, tipSideMaxS = float.MinValue;
        int baseLeftPts = 0, baseRightPts = 0;

        for (int i = 0; i < pts.Count; i++)
        {
            float dx = pts[i].X - cx;
            float dy = pts[i].Y - cy;
            float sNorm = ((dx * sx + dy * sy) - minS) / sSpan;
            float tRel = (dx * tx + dy * ty) - tCenter;

            if (sNorm >= 0.42f && sNorm <= 0.82f)
            {
                if (tRel < -0.18f * shaftWidth) hasLeftWall = true;
                if (tRel > 0.18f * shaftWidth) hasRightWall = true;
                if (sNorm >= 0.46f && sNorm <= 0.76f)
                {
                    midShaftTotalPts++;
                    if (MathF.Abs(tRel) >= 0.22f * shaftWidth) midShaftWallPts++;
                }
            }
            if (sNorm <= 0.42f)
            {
                if (tRel < -0.16f * baseWidth)
                {
                    baseLeftPts++;
                    if (sNorm < leftBaseMinS) leftBaseMinS = sNorm;
                }
                else if (tRel > 0.16f * baseWidth)
                {
                    baseRightPts++;
                    if (sNorm < rightBaseMinS) rightBaseMinS = sNorm;
                }
                if (MathF.Abs(tRel) <= 0.065f * baseWidth)
                {
                    if (sNorm < centerBaseMinS) centerBaseMinS = sNorm;
                }
            }
            if (sNorm >= 0.78f)
            {
                if (MathF.Abs(tRel) <= 0.35f * shaftWidth)
                {
                    if (sNorm > tipCenterMaxS) tipCenterMaxS = sNorm;
                }
                else if (MathF.Abs(tRel) <= 0.75f * shaftWidth)
                {
                    if (sNorm > tipSideMaxS) tipSideMaxS = sNorm;
                }
            }
        }

        if (!hasLeftWall || !hasRightWall) return 0f;
        if (baseLeftPts < 4 || baseRightPts < 4) return 0f;
        if (midShaftTotalPts >= 4 && (float)midShaftWallPts / midShaftTotalPts < 0.65f) return 0f;

        // 3. Rounded tip dome check: tip must actually reach near s=1.0 across the shaft centerline!
        if (tipCenterMaxS < 0.88f) return 0f;
        // Tip width shouldn't exceed 1.38x shaft width
        if (bCnt[9] >= 2 && (bMaxT[9] - bMinT[9]) > shaftWidth * 1.42f + 6f) return 0f;

        // 4. Twin-bulb base cleavage check (CRITICAL: cleanly separates penis base from mushroom umbrella cap!)
        // In a mushroom cap, the smooth convex dome reaches its lowest sNorm RIGHT AT THE CENTER (centerBaseMinS < left & right).
        // In a twin-bulb base, left & right bulbs dip lowest while the center strip is RECESSED (or open at the bottom!).
        float aspect = sSpan / MathF.Max(1f, tSpan);
        if (!isSingleStroke && aspect < 1.24f) return 0f;

        float lobeMinMax = MathF.Max(leftBaseMinS, rightBaseMinS);
        bool hasCenterCleavage = centerBaseMinS == float.MaxValue || (centerBaseMinS > lobeMinMax + 0.025f);
        if (!hasCenterCleavage) return 0f;

        // Reject heart-like top-cleavage where tip tapers sharply: already checked upperShaftW >= 0.52 * midShaftW,
        // plus ensure the shaft has meaningful length (bins 4..8 stay inside [0.75 * shaftWidth] of centerline)
        float score = 0.76f;
        if (widthRatio >= 1.72f) score += 0.09f;
        if (hasCenterCleavage) score += 0.08f;
        if (aspect >= 1.35f && aspect <= 2.95f) score += 0.07f;
        return MathF.Min(1f, score);
    }

    // =========================================================================
    //  Low-Level Geometry Helpers
    // =========================================================================

    private static StrokeInfo? Analyze(IReadOnlyList<(float X, float Y)>? raw)
    {
        if (raw == null || raw.Count < 2) return null;

        List<(float X, float Y)> clean = new List<(float X, float Y)>(raw.Count);
        float minX = float.MaxValue, maxX = float.MinValue;
        float minY = float.MaxValue, maxY = float.MinValue;
        float pathLen = 0f;

        for (int i = 0; i < raw.Count; i++)
        {
            var p = raw[i];
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) continue;
            if (clean.Count > 0)
            {
                float d = Dist(clean[clean.Count - 1], p);
                if (d < 0.05f) continue;
                pathLen += d;
            }
            clean.Add(p);
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        if (clean.Count < 2 || pathLen < 4f) return null;

        var rawArr = clean.ToArray();
        int sampleCount = Math.Clamp((int)(pathLen / 8f) + 4, 12, 72);
        var resampled = ResampleUniform(rawArr, sampleCount);

        ComputePca(resampled, out float cx, out float cy, out float ux, out float uy, out float vx, out float vy);
        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;
        for (int i = 0; i < resampled.Length; i++)
        {
            float dx = resampled[i].X - cx;
            float dy = resampled[i].Y - cy;
            float u = dx * ux + dy * uy;
            float v = dx * vx + dy * vy;
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        float spanU = maxU - minU;
        float spanV = maxV - minV;
        float w = maxX - minX;
        float h = maxY - minY;

        return new StrokeInfo
        {
            Raw = rawArr,
            Resampled = resampled,
            MinX = minX,
            MaxX = maxX,
            MinY = minY,
            MaxY = maxY,
            Width = w,
            Height = h,
            Diag = MathF.Sqrt(w * w + h * h),
            PathLen = pathLen,
            DirectDist = Dist(rawArr[0], rawArr[rawArr.Length - 1]),
            TotalAbsTurn = ComputeTotalAbsTurn(resampled),
            Cx = cx,
            Cy = cy,
            MajorX = ux,
            MajorY = uy,
            MinorX = vx,
            MinorY = vy,
            MajorSpan = spanU,
            MinorSpan = spanV,
            ObbAspect = spanU / MathF.Max(1f, spanV),
        };
    }

    private static (float X, float Y)[] ResampleUniform((float X, float Y)[] pts, int count)
    {
        if (pts.Length <= 1 || count <= 1) return pts;
        float[] cum = new float[pts.Length];
        for (int i = 1; i < pts.Length; i++)
        {
            cum[i] = cum[i - 1] + Dist(pts[i - 1], pts[i]);
        }
        float total = cum[pts.Length - 1];
        if (total < 1e-3f) return pts;

        var outPts = new (float X, float Y)[count];
        outPts[0] = pts[0];
        outPts[count - 1] = pts[pts.Length - 1];
        int seg = 0;
        for (int k = 1; k < count - 1; k++)
        {
            float target = total * k / (count - 1);
            while (seg < pts.Length - 2 && cum[seg + 1] < target) seg++;
            float segLen = MathF.Max(1e-4f, cum[seg + 1] - cum[seg]);
            float t = Math.Clamp((target - cum[seg]) / segLen, 0f, 1f);
            outPts[k] = (
                pts[seg].X + (pts[seg + 1].X - pts[seg].X) * t,
                pts[seg].Y + (pts[seg + 1].Y - pts[seg].Y) * t);
        }
        return outPts;
    }

    private static void ComputePca(
        IReadOnlyList<(float X, float Y)> pts,
        out float cx, out float cy,
        out float ux, out float uy,
        out float vx, out float vy)
    {
        float sx = 0f, sy = 0f;
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            sx += pts[i].X;
            sy += pts[i].Y;
        }
        cx = sx / Math.Max(1, n);
        cy = sy / Math.Max(1, n);

        float cxx = 0f, cxy = 0f, cyy = 0f;
        for (int i = 0; i < n; i++)
        {
            float dx = pts[i].X - cx;
            float dy = pts[i].Y - cy;
            cxx += dx * dx;
            cxy += dx * dy;
            cyy += dy * dy;
        }
        float angle = 0.5f * MathF.Atan2(2f * cxy, cxx - cyy);
        ux = MathF.Cos(angle);
        uy = MathF.Sin(angle);
        vx = -uy;
        vy = ux;
    }

    private static float ComputeTotalAbsTurn((float X, float Y)[] pts)
    {
        if (pts.Length < 3) return 0f;
        float total = 0f;
        float prevDx = 0f, prevDy = 0f;
        bool hasPrev = false;
        for (int i = 1; i < pts.Length; i++)
        {
            float dx = pts[i].X - pts[i - 1].X;
            float dy = pts[i].Y - pts[i - 1].Y;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 1.5f) continue;
            dx /= len;
            dy /= len;
            if (hasPrev)
            {
                float dot = Math.Clamp(prevDx * dx + prevDy * dy, -1f, 1f);
                total += MathF.Acos(dot);
            }
            prevDx = dx;
            prevDy = dy;
            hasPrev = true;
        }
        return total;
    }

    private static float Dist((float X, float Y) a, (float X, float Y) b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static float ExtractSusProb(SketchPrediction? cnnPred)
    {
        if (!cnnPred.HasValue || !cnnPred.Value.IsValid) return 0f;
        if (IsSusLabel(cnnPred.Value.Top1Label)) return cnnPred.Value.Top1Prob;
        if (IsSusLabel(cnnPred.Value.Top2Label)) return cnnPred.Value.Top2Prob;
        return 0f;
    }

    private static SusDoodleEvaluation Reject(string reason, float cnnSusProb) => new SusDoodleEvaluation
    {
        IsSusDoodle = false,
        IsGeometricMatch = false,
        IsCnnMatch = false,
        GeometricScore = 0f,
        CnnSusProb = cnnSusProb,
        MatchedStyle = "none",
        RejectReason = reason,
    };
}

/// <summary>
/// Pure-C# continuous pen-up re-evaluation state machine modeling how a human watches a friend draw:
///   - Re-evaluates on EVERY pen-up after a tiny ~380ms jitter guard (zero 5-second blind wait!).
///   - Fires IMMEDIATELY on SusDoodle (~380ms) or high-confidence Sketch-CNN hits (~460ms).
///   - Stays quiet while strokes are still ambiguous/mid-drawing, seamlessly accumulating new strokes on pen-down.
///   - Tracks recently reacted spatial clusters so adding a tiny extra dot/detail stroke 0.5s later does NOT double-fire,
///     while a genuinely new sketch elsewhere on the map triggers cleanly.
/// </summary>
public sealed class PenUpReEvaluationTracker
{
    private readonly struct ReactedCluster
    {
        public float MinX { get; init; }
        public float MinY { get; init; }
        public float MaxX { get; init; }
        public float MaxY { get; init; }
        public ulong ReactedAtMs { get; init; }
        public bool IsSusDoodle { get; init; }
    }

    private readonly List<IReadOnlyList<(float X, float Y)>> _activeStrokes = new List<IReadOnlyList<(float X, float Y)>>(12);
    private readonly List<ReactedCluster> _reactedClusters = new List<ReactedCluster>(8);
    private bool _isActivelyDrawing;
    private ulong _lastPenUpMs;
    private int _revision;
    private int _lastEvaluatedRevision = -1;
    private bool _tacticalCheckedForRevision;

    public int ActiveStrokeCount => _activeStrokes.Count;
    public bool HasPending => _activeStrokes.Count > 0;

    public void Clear()
    {
        _activeStrokes.Clear();
        _reactedClusters.Clear();
        _isActivelyDrawing = false;
        _lastPenUpMs = 0;
        _revision = 0;
        _lastEvaluatedRevision = -1;
        _tacticalCheckedForRevision = false;
    }

    public void OnPenDown(ulong nowMs)
    {
        _isActivelyDrawing = true;
        if (_activeStrokes.Count > 0)
        {
            _lastPenUpMs = nowMs;
        }
    }

    /// <summary>
    /// Records a completed stroke on pen-up. Returns <c>false</c> if the stroke was silently absorbed
    /// as a tiny follow-up detail inside a recently-reacted cluster (preventing duplicate spam).
    /// </summary>
    public bool OnPenUp(IReadOnlyList<(float X, float Y)> stroke, ulong nowMs)
    {
        _isActivelyDrawing = false;
        if (stroke == null || stroke.Count < 2) return false;

        PruneReactedClusters(nowMs);
        ComputeBounds(stroke, out float minX, out float minY, out float maxX, out float maxY);

        if (ShouldAbsorbIntoReactedCluster(minX, minY, maxX, maxY, nowMs))
        {
            return false;
        }

        _activeStrokes.Add(stroke);
        _lastPenUpMs = nowMs;
        _revision++;
        _lastEvaluatedRevision = -1;
        _tacticalCheckedForRevision = false;
        return true;
    }

    public PenUpReEvalDecision EvaluateAt(
        ulong nowMs,
        bool isTacticalGesture = false,
        SketchPrediction? cnnPred = null,
        ulong configuredFallbackMs = 5_000UL)
    {
        if (_isActivelyDrawing || _activeStrokes.Count == 0 || nowMs < _lastPenUpMs)
        {
            return new PenUpReEvalDecision { Outcome = PenUpReEvalOutcome.Wait };
        }

        ulong elapsed = nowMs - _lastPenUpMs;
        if (elapsed < SusDoodleDetector.SusDoodlePenUpGuardMs)
        {
            return new PenUpReEvalDecision { Outcome = PenUpReEvalOutcome.Wait, ElapsedSincePenUpMs = elapsed };
        }

        // Re-evaluate SusDoodle immediately at >= 380ms on every new pen-up revision!
        if (_lastEvaluatedRevision != _revision)
        {
            SusDoodleEvaluation sus = SusDoodleDetector.Evaluate(_activeStrokes, cnnPred);
            if (sus.IsSusDoodle)
            {
                RecordReactedActiveCluster(nowMs, isSusDoodle: true);
                _activeStrokes.Clear();
                _lastEvaluatedRevision = _revision;
                return new PenUpReEvalDecision
                {
                    Outcome = PenUpReEvalOutcome.FireSusDoodle,
                    SusEval = sus,
                    CnnPred = cnnPred ?? default,
                    ElapsedSincePenUpMs = elapsed,
                };
            }

            // Wait until 460ms before fast-tracking non-sus high-confidence Sketch-CNN recognition
            if (elapsed >= SusDoodleDetector.HighConfSketchPenUpGuardMs)
            {
                _lastEvaluatedRevision = _revision;
                if (!isTacticalGesture && cnnPred.HasValue && SusDoodleDetector.IsHighConfidenceNonSusSketch(cnnPred.Value))
                {
                    RecordReactedActiveCluster(nowMs, isSusDoodle: false);
                    _activeStrokes.Clear();
                    return new PenUpReEvalDecision
                    {
                        Outcome = PenUpReEvalOutcome.FireHighConfSketch,
                        SusEval = sus,
                        CnnPred = cnnPred.Value,
                        ElapsedSincePenUpMs = elapsed,
                    };
                }
            }
        }

        // Tactical check at 650ms (routes, node callouts, X vetos, '?' help)
        if (!_tacticalCheckedForRevision && elapsed >= SusDoodleDetector.TacticalDebounceMs)
        {
            _tacticalCheckedForRevision = true;
            if (isTacticalGesture)
            {
                _activeStrokes.Clear();
                return new PenUpReEvalDecision
                {
                    Outcome = PenUpReEvalOutcome.CheckTactical,
                    ElapsedSincePenUpMs = elapsed,
                };
            }
        }

        // Idle fallback timeout for ambiguous / low-confidence artistic sketches (snappily capped!)
        ulong fallbackMs = Math.Min(Math.Max(configuredFallbackMs, 1_000UL), SusDoodleDetector.ArtisticFallbackCapMs);
        if (elapsed >= fallbackMs)
        {
            RecordReactedActiveCluster(nowMs, isSusDoodle: false);
            _activeStrokes.Clear();
            return new PenUpReEvalDecision
            {
                Outcome = PenUpReEvalOutcome.FireArtisticFallback,
                CnnPred = cnnPred ?? default,
                ElapsedSincePenUpMs = elapsed,
            };
        }

        return new PenUpReEvalDecision { Outcome = PenUpReEvalOutcome.Wait, ElapsedSincePenUpMs = elapsed };
    }

    private void RecordReactedActiveCluster(ulong nowMs, bool isSusDoodle)
    {
        if (_activeStrokes.Count == 0) return;
        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        for (int i = 0; i < _activeStrokes.Count; i++)
        {
            ComputeBounds(_activeStrokes[i], out float x0, out float y0, out float x1, out float y1);
            if (x0 < minX) minX = x0;
            if (y0 < minY) minY = y0;
            if (x1 > maxX) maxX = x1;
            if (y1 > maxY) maxY = y1;
        }
        if (_reactedClusters.Count >= 8) _reactedClusters.RemoveAt(0);
        _reactedClusters.Add(new ReactedCluster
        {
            MinX = minX,
            MinY = minY,
            MaxX = maxX,
            MaxY = maxY,
            ReactedAtMs = nowMs,
            IsSusDoodle = isSusDoodle,
        });
    }

    private void PruneReactedClusters(ulong nowMs)
    {
        for (int i = _reactedClusters.Count - 1; i >= 0; i--)
        {
            if (nowMs < _reactedClusters[i].ReactedAtMs
                || nowMs - _reactedClusters[i].ReactedAtMs > SusDoodleDetector.RecentClusterAbsorbWindowMs)
            {
                _reactedClusters.RemoveAt(i);
            }
        }
    }

    private bool ShouldAbsorbIntoReactedCluster(float minX, float minY, float maxX, float maxY, ulong nowMs)
    {
        float w = maxX - minX;
        float h = maxY - minY;
        float diag = MathF.Sqrt(w * w + h * h);
        // Only absorb compact detail strokes (e.g., extra dot/slit/collar) landing right inside an already-reacted cluster
        if (diag > 68f) return false;

        for (int i = _reactedClusters.Count - 1; i >= 0; i--)
        {
            ReactedCluster c = _reactedClusters[i];
            if (nowMs < c.ReactedAtMs || nowMs - c.ReactedAtMs > SusDoodleDetector.RecentClusterAbsorbWindowMs) continue;
            const float pad = 38f;
            if (minX >= c.MinX - pad && maxX <= c.MaxX + pad && minY >= c.MinY - pad && maxY <= c.MaxY + pad)
            {
                return true;
            }
        }
        return false;
    }

    private static void ComputeBounds(IReadOnlyList<(float X, float Y)> pts, out float minX, out float minY, out float maxX, out float maxY)
    {
        minX = float.MaxValue;
        minY = float.MaxValue;
        maxX = float.MinValue;
        maxY = float.MinValue;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
    }
}

/// <summary>
/// Pure-C# multi-bot staggered pile-on &amp; reactive co-doodle planner for <c>SusDoodle</c>.
/// Guarantees 1–3 distinct bots (Beat 1 Stoic/Tryhard deadpan callout at +0.1s,
/// Beat 2 Gremlin/HypeMan pile-on + co-doodle at +1.3s, Beat 3 closer at +2.6s),
/// with 100% streamer-safe, dry, non-cringe Discord-friend humor.
/// </summary>
public static class SusDoodleReactionPlanner
{
    public const ulong Beat1DelayMs = 100UL;
    public const ulong Beat2DelayMs = 1_300UL;
    public const ulong Beat3DelayMs = 2_600UL;
    public const ulong Beat2CoDoodleLeadMs = 250UL;

    private static int _lastBeat1Idx = -1;
    private static int _lastBeat3Idx = -1;

    public static SusDoodleReactionPlan BuildPlan(
        IReadOnlyList<(int Seat, string Personality)> aliveAiSeats,
        int floor,
        int act,
        float minSquadHpFrac,
        bool hasUpcomingCampfire,
        Random rng)
    {
        var plan = new SusDoodleReactionPlan();
        if (aliveAiSeats == null || aliveAiSeats.Count == 0)
        {
            return plan;
        }

        // Deduplicate alive seats while preserving personality
        var pool = new List<(int Seat, string Personality)>(aliveAiSeats.Count);
        var seen = new HashSet<int>();
        for (int i = 0; i < aliveAiSeats.Count; i++)
        {
            if (seen.Add(aliveAiSeats[i].Seat))
            {
                pool.Add((aliveAiSeats[i].Seat, NormalizePersonality(aliveAiSeats[i].Personality)));
            }
        }
        if (pool.Count == 0) return plan;

        int safeFloor = Math.Max(1, floor);
        int safeAct = Math.Max(1, act);

        // Pick Beat 1 speaker: prefer Stoic or Tryhard, else Balanced, else any alive bot
        var beat1Speaker = TakePreferredSeat(pool, rng, "Stoic", "Tryhard", "Balanced");

        // Pick Beat 2 speaker (if >= 2 bots): prefer Clown, Gremlin, or HypeMan, else Balanced, else any remaining bot
        (int Seat, string Personality)? beat2Speaker = pool.Count > 0
            ? TakePreferredSeat(pool, rng, "Clown", "Gremlin", "HypeMan", "Balanced")
            : null;

        // Pick Beat 3 speaker (if >= 3 bots): any remaining distinct bot
        (int Seat, string Personality)? beat3Speaker = pool.Count > 0
            ? TakePreferredSeat(pool, rng)
            : null;

        // Pick a hilarious reactive co-doodle kind tailored to the co-doodler's personality
        string coDoodlerPers = beat2Speaker.HasValue ? beat2Speaker.Value.Personality : beat1Speaker.Personality;
        SusDoodleCoDoodleChoice coDoodle = PickCoDoodleChoice(coDoodlerPers, rng);
        bool singleBotSquad = !beat2Speaker.HasValue;

        string beat1Line = PickBeat1Line(beat1Speaker.Personality, safeFloor, safeAct, minSquadHpFrac, rng);
        plan.Beats.Add(new SusDoodleBeat
        {
            BeatIndex = 0,
            Seat = beat1Speaker.Seat,
            Personality = beat1Speaker.Personality,
            DelayMs = Beat1DelayMs,
            Line = beat1Line,
            IsRoast = true,
            TriggersCoDoodle = singleBotSquad,
            CoDoodle = coDoodle,
        });

        int coSeat = beat1Speaker.Seat;
        ulong coDelay = Beat1DelayMs + 100UL;

        if (beat2Speaker.HasValue)
        {
            string beat2Line = PickBeat2CoDoodleLine(coDoodle, beat2Speaker.Value.Personality, safeAct, rng);
            plan.Beats.Add(new SusDoodleBeat
            {
                BeatIndex = 1,
                Seat = beat2Speaker.Value.Seat,
                Personality = beat2Speaker.Value.Personality,
                DelayMs = Beat2DelayMs,
                Line = beat2Line,
                IsRoast = true,
                TriggersCoDoodle = true,
                CoDoodle = coDoodle,
            });
            coSeat = beat2Speaker.Value.Seat;
            coDelay = Beat2DelayMs - Beat2CoDoodleLeadMs;
        }

        if (beat3Speaker.HasValue)
        {
            string beat3Line = PickBeat3CloserLine(beat3Speaker.Value.Personality, hasUpcomingCampfire, rng);
            plan.Beats.Add(new SusDoodleBeat
            {
                BeatIndex = 2,
                Seat = beat3Speaker.Value.Seat,
                Personality = beat3Speaker.Value.Personality,
                DelayMs = Beat3DelayMs,
                Line = beat3Line,
                IsRoast = false,
                TriggersCoDoodle = false,
                CoDoodle = coDoodle,
            });
        }

        return new SusDoodleReactionPlan
        {
            Beats = plan.Beats,
            CoDoodle = coDoodle,
            CoDoodleSeat = coSeat,
            CoDoodleDelayMs = coDelay,
        };
    }

    public static SusDoodleCoDoodleChoice PickCoDoodleChoice(string personality, Random rng)
    {
        string p = NormalizePersonality(personality);
        SusDoodleCoDoodleChoice[] choices = p switch
        {
            "Gremlin" or "Clown" => new[]
            {
                SusDoodleCoDoodleChoice.TinyCrown,
                SusDoodleCoDoodleChoice.MuseumFrame,
                SusDoodleCoDoodleChoice.TinyBowtie,
                SusDoodleCoDoodleChoice.ArrowQuestion,
            },
            "HypeMan" => new[]
            {
                SusDoodleCoDoodleChoice.MuseumFrame,
                SusDoodleCoDoodleChoice.TinyCrown,
                SusDoodleCoDoodleChoice.TinyBowtie,
            },
            "Tryhard" or "Stoic" => new[]
            {
                SusDoodleCoDoodleChoice.CensorBar,
                SusDoodleCoDoodleChoice.ArrowQuestion,
                SusDoodleCoDoodleChoice.MuseumFrame,
            },
            _ => new[]
            {
                SusDoodleCoDoodleChoice.MuseumFrame,
                SusDoodleCoDoodleChoice.TinyCrown,
                SusDoodleCoDoodleChoice.CensorBar,
                SusDoodleCoDoodleChoice.TinyBowtie,
                SusDoodleCoDoodleChoice.ArrowQuestion,
            },
        };
        return choices[rng.Next(choices.Length)];
    }

    public static string PickBeat1Line(string personality, int floor, int act, float minSquadHpFrac, Random rng)
    {
        string p = NormalizePersonality(personality);
        var pool = new List<string>(8)
        {
            $"floor {floor} and we're already doing this.",
            "incredible tactical diagram.",
            "not the route i would've pitched.",
            "every single run. without fail.",
            "zero hesitation. straight to the classics.",
        };

        if (minSquadHpFrac < 0.70f || floor >= 3)
        {
            pool.Add($"we are literally dying on floor {floor} and you're drawing that.");
        }

        if (p == "Stoic")
        {
            pool.Add("unbelievable.");
            pool.Add($"act {act}. this is the plan.");
        }
        else if (p == "Tryhard")
        {
            pool.Add("bold pathing theory. completely useless, but bold.");
            pool.Add($"this is why we never beat act {act}.");
        }
        else if (p == "Gremlin")
        {
            pool.Add($"didn't even wait for floor {floor + 1}. respect.");
        }
        else if (p == "Clown")
        {
            pool.Add("trust the circus. masterpiece.");
            pool.Add("honk. next question.");
        }

        int idx = rng.Next(pool.Count);
        if (idx == _lastBeat1Idx && pool.Count > 1)
        {
            idx = (idx + 1) % pool.Count;
        }
        _lastBeat1Idx = idx;
        return pool[idx];
    }

    public static string PickBeat2CoDoodleLine(SusDoodleCoDoodleChoice coDoodle, string personality, int act, Random rng)
    {
        string[] lines = coDoodle switch
        {
            SusDoodleCoDoodleChoice.MuseumFrame => new[]
            {
                "framed it. it's canon now.",
                "put it in a frame. do not erase.",
                "museum piece. best play of the act.",
            },
            SusDoodleCoDoodleChoice.TinyCrown => new[]
            {
                "putting a crown on it, don't care.",
                "crowned it. peak map strategy.",
                "gave it a crown. squad morale +100.",
            },
            SusDoodleCoDoodleChoice.CensorBar => new[]
            {
                "censored it for the vod.",
                "putting a censor bar on that, we're live.",
                "had to censor it. you're welcome.",
            },
            SusDoodleCoDoodleChoice.TinyBowtie => new[]
            {
                "gave it a bowtie. much classier.",
                "added a bowtie. dressed for the boss now.",
                "fixed it. formal attire required on this map.",
            },
            _ => new[] // ArrowQuestion
            {
                act >= 2 ? "honestly? better proportions than last act." : "honestly? solid line work.",
                "pointing at it so nobody misses this masterpiece.",
                "genuinely bold drafting choices here.",
            },
        };
        return lines[rng.Next(lines.Length)];
    }

    public static string PickBeat3CloserLine(string personality, bool hasUpcomingCampfire, Random rng)
    {
        string p = NormalizePersonality(personality);
        var pool = new List<string>(6)
        {
            hasUpcomingCampfire ? "can we please click the campfire now." : "can we please click a node now.",
            "i'm muting the map.",
            "alright we've all seen it. pick a floor.",
            "we are never leaving this map screen.",
            "revoking pen privileges after this fight.",
        };
        if (p == "Stoic")
        {
            pool.Add("enough art. climb.");
        }
        else if (p == "Tryhard")
        {
            pool.Add("two artists, zero map progress.");
        }

        int idx = rng.Next(pool.Count);
        if (idx == _lastBeat3Idx && pool.Count > 1)
        {
            idx = (idx + 1) % pool.Count;
        }
        _lastBeat3Idx = idx;
        return pool[idx];
    }

    private static (int Seat, string Personality) TakePreferredSeat(
        List<(int Seat, string Personality)> pool,
        Random rng,
        params string[] preferredOrder)
    {
        // Check first tier (e.g. Stoic or Tryhard as a tie group if 2+ preferences given)
        if (preferredOrder.Length >= 2)
        {
            var topTier = new List<int>(pool.Count);
            for (int i = 0; i < pool.Count; i++)
            {
                if (string.Equals(pool[i].Personality, preferredOrder[0], StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pool[i].Personality, preferredOrder[1], StringComparison.OrdinalIgnoreCase))
                {
                    topTier.Add(i);
                }
            }
            if (topTier.Count > 0)
            {
                int pick = topTier[rng.Next(topTier.Count)];
                var chosen = pool[pick];
                pool.RemoveAt(pick);
                return chosen;
            }
        }

        // Remaining fallback tiers in order
        for (int p = 0; p < preferredOrder.Length; p++)
        {
            var matches = new List<int>(pool.Count);
            for (int i = 0; i < pool.Count; i++)
            {
                if (string.Equals(pool[i].Personality, preferredOrder[p], StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(i);
                }
            }
            if (matches.Count > 0)
            {
                int pick = matches[rng.Next(matches.Count)];
                var chosen = pool[pick];
                pool.RemoveAt(pick);
                return chosen;
            }
        }

        int any = rng.Next(pool.Count);
        var fallback = pool[any];
        pool.RemoveAt(any);
        return fallback;
    }

    private static string NormalizePersonality(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return "Balanced";
        return p.Trim().ToLowerInvariant() switch
        {
            "stoic" => "Stoic",
            "tryhard" => "Tryhard",
            "gremlin" => "Gremlin",
            "hypeman" or "hype_man" or "hype man" => "HypeMan",
            "clown" or "jester" or "circus" => "Clown",
            _ => "Balanced",
        };
    }
}
