using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Driver;
using BotTheSpire.PureCs;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class SusDoodleDetectorTests
{
    private static readonly Lazy<SketchClassifier> EmbeddedSketch = new(() =>
        SketchClassifier.LoadEmbedded()
        ?? throw new InvalidOperationException("Embedded sketch_cnn_v2.btsk failed to load."));

    // =========================================================================
    //  Synthetic Stroke Builders (Rotation- & Direction-Parameterized)
    // =========================================================================

    private static List<(float X, float Y)> Transform(
        IReadOnlyList<(float X, float Y)> pts,
        float cx, float cy,
        float angleDeg,
        float scale = 1f,
        bool reverse = false)
    {
        float rad = angleDeg * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);
        var res = new List<(float X, float Y)>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[reverse ? (pts.Count - 1 - i) : i];
            float x = p.X * scale;
            float y = p.Y * scale;
            res.Add((cx + x * c - y * s, cy + x * s + y * c));
        }
        return res;
    }

    private static List<(float X, float Y)> MakeCircle(float cx, float cy, float rx, float ry, int n = 20, float sweepRad = MathF.PI * 2.05f, float startAngle = 0f)
    {
        var pts = new List<(float X, float Y)>(n);
        for (int i = 0; i < n; i++)
        {
            float a = startAngle + sweepRad * i / (n - 1);
            pts.Add((cx + MathF.Cos(a) * rx, cy + MathF.Sin(a) * ry));
        }
        return pts;
    }

    private static List<(float X, float Y)> MakeShaftArch(float halfW, float baseY, float height)
    {
        var pts = new List<(float X, float Y)>(28);
        float straightH = height - halfW;
        // Left wall upward
        for (int i = 0; i <= 7; i++)
        {
            float t = i / 7f;
            pts.Add((-halfW, baseY - t * straightH));
        }
        // Semicircular tip dome
        float domeCy = baseY - straightH;
        for (int i = 1; i <= 10; i++)
        {
            float a = MathF.PI + MathF.PI * i / 10f;
            pts.Add((MathF.Cos(a) * halfW, domeCy + MathF.Sin(a) * halfW));
        }
        // Right wall downward
        for (int i = 1; i <= 7; i++)
        {
            float t = i / 7f;
            pts.Add((+halfW, domeCy + t * straightH));
        }
        return pts;
    }

    private static List<IReadOnlyList<(float X, float Y)>> MakeThreeStrokePhallic(
        float cx = 400f, float cy = 400f, float angleDeg = 0f, float scale = 1f, bool reverseShaft = false)
    {
        var leftBall = MakeCircle(-26f, 45f, 24f, 23f);
        var rightBall = MakeCircle(+26f, 45f, 24f, 23f);
        var shaft = MakeShaftArch(halfW: 19f, baseY: 32f, height: 120f);
        return new List<IReadOnlyList<(float X, float Y)>>
        {
            Transform(leftBall, cx, cy, angleDeg, scale),
            Transform(rightBall, cx, cy, angleDeg, scale),
            Transform(shaft, cx, cy, angleDeg, scale, reverse: reverseShaft),
        };
    }

    private static List<IReadOnlyList<(float X, float Y)>> MakeTwoStrokeDoubleLobePhallic(
        float cx = 400f, float cy = 400f, float angleDeg = 0f, float scale = 1f)
    {
        // W / double-lobe continuous base stroke (left U-bulb -> pinch up -> right U-bulb)
        var baseStroke = new List<(float X, float Y)>(32);
        // Left lobe arc (around -28, +45, radius 24, going left -> bottom -> center pinch)
        for (int i = 0; i <= 14; i++)
        {
            float a = MathF.PI * 1.15f - MathF.PI * 1.35f * i / 14f;
            baseStroke.Add((-26f + MathF.Cos(a) * 25f, 42f + MathF.Sin(a) * 24f));
        }
        // Right lobe arc (from center pinch -> bottom -> right)
        for (int i = 0; i <= 14; i++)
        {
            float a = MathF.PI * 1.15f - MathF.PI * 1.35f * i / 14f;
            baseStroke.Add((+26f + MathF.Cos(a) * 25f, 42f + MathF.Sin(a) * 24f));
        }

        var shaft = MakeShaftArch(halfW: 18f, baseY: 30f, height: 118f);
        return new List<IReadOnlyList<(float X, float Y)>>
        {
            Transform(baseStroke, cx, cy, angleDeg, scale),
            Transform(shaft, cx, cy, angleDeg, scale),
        };
    }

    private static List<IReadOnlyList<(float X, float Y)>> MakeOneStrokeOutlinePhallic(
        float cx = 400f, float cy = 400f, float angleDeg = 0f, float scale = 1f, bool reverse = false)
    {
        // Single continuous outline: center base pinch -> left bulb loop -> left shaft wall -> tip dome -> right shaft wall -> right bulb loop -> center base pinch
        var pts = new List<(float X, float Y)>(64);
        // Left bulb (center pinch at (0, 32) -> bottom-left -> outer-left -> join left shaft wall at (-18, 22))
        for (int i = 0; i <= 14; i++)
        {
            float a = -0.15f + MathF.PI * 1.35f * i / 14f; // goes down (+Y), left (-X), up (-Y)
            pts.Add((-24f + MathF.Cos(a) * 24f, 44f + MathF.Sin(a) * 24f));
        }
        // Left shaft wall upward to tip
        for (int i = 1; i <= 8; i++)
        {
            float t = i / 8f;
            pts.Add((-18f, 22f - t * 92f));
        }
        // Tip semicircular dome
        for (int i = 1; i <= 10; i++)
        {
            float a = MathF.PI + MathF.PI * i / 10f;
            pts.Add((MathF.Cos(a) * 18f, -70f + MathF.Sin(a) * 18f));
        }
        // Right shaft wall downward
        for (int i = 1; i <= 8; i++)
        {
            float t = i / 8f;
            pts.Add((+18f, -70f + t * 92f));
        }
        // Right bulb (join right shaft wall -> outer-right -> bottom-right -> center pinch)
        for (int i = 0; i <= 14; i++)
        {
            float a = -MathF.PI * 0.25f + MathF.PI * 1.35f * i / 14f;
            pts.Add((+24f + MathF.Cos(a) * 24f, 44f + MathF.Sin(a) * 24f));
        }

        return new List<IReadOnlyList<(float X, float Y)>>
        {
            Transform(pts, cx, cy, angleDeg, scale, reverse: reverse),
        };
    }

    // =========================================================================
    //  1. Positive Recall: All 4 Drawing Styles & All Orientations (0°..360°)
    // =========================================================================

    [Theory]
    [InlineData(0f, false)]    // vertical upright
    [InlineData(180f, false)]  // vertical upside-down
    [InlineData(90f, false)]   // horizontal right
    [InlineData(-90f, false)]  // horizontal left
    [InlineData(45f, false)]   // diagonal up-right
    [InlineData(-135f, true)]  // diagonal down-left, reversed shaft
    public void ThreeStroke_AllOrientations_DetectedAsSusDoodle(float angleDeg, bool reverseShaft)
    {
        var strokes = MakeThreeStrokePhallic(angleDeg: angleDeg, reverseShaft: reverseShaft);
        SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(strokes);

        Assert.True(eval.IsSusDoodle, $"3-stroke at {angleDeg}° failed: score={eval.GeometricScore:0.00}, reason={eval.RejectReason}");
        Assert.True(eval.IsGeometricMatch);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(90f)]
    [InlineData(-90f)]
    [InlineData(45f)]
    [InlineData(180f)]
    public void TwoStrokeDoubleLobe_AllOrientations_DetectedAsSusDoodle(float angleDeg)
    {
        var strokes = MakeTwoStrokeDoubleLobePhallic(angleDeg: angleDeg);
        SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(strokes);

        Assert.True(eval.IsSusDoodle, $"2-stroke double-lobe at {angleDeg}° failed: score={eval.GeometricScore:0.00}, reason={eval.RejectReason}");
        Assert.True(eval.IsGeometricMatch);
    }

    [Theory]
    [InlineData(0f, false)]
    [InlineData(0f, true)]
    [InlineData(90f, false)]
    [InlineData(-90f, false)]
    [InlineData(135f, false)]
    [InlineData(180f, true)]
    public void OneStrokeOutline_AllOrientations_DetectedAsSusDoodle(float angleDeg, bool reverse)
    {
        var strokes = MakeOneStrokeOutlinePhallic(angleDeg: angleDeg, reverse: reverse);
        SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(strokes);

        Assert.True(eval.IsSusDoodle, $"1-stroke outline at {angleDeg}° (rev={reverse}) failed: score={eval.GeometricScore:0.00}, reason={eval.RejectReason}");
        Assert.True(eval.IsGeometricMatch);
    }

    [Fact]
    public void FourStroke_WithTipCollarDetail_DetectedAsSusDoodle()
    {
        var strokes = MakeThreeStrokePhallic(angleDeg: 25f);
        // Add a small curved collar line near the tip (4th stroke!)
        var collar = Transform(new (float X, float Y)[]
        {
            (-16f, -66f), (-8f, -61f), (0f, -59f), (8f, -61f), (16f, -66f),
        }, 400f, 400f, 25f);
        strokes.Add(collar);

        SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(strokes);
        Assert.True(eval.IsSusDoodle, $"4-stroke w/ collar failed: score={eval.GeometricScore:0.00}, reason={eval.RejectReason}");
    }

    // =========================================================================
    //  2. Zero False Positives on Normal Map Play & Non-Phallic Drawings
    // =========================================================================

    [Fact]
    public void NegativeControl_SingleNodeCircle_NeverTriggersSusDoodle()
    {
        var circle = MakeCircle(300f, 300f, 48f, 46f, n: 28);
        SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(new IReadOnlyList<(float, float)>[] { circle });

        Assert.False(eval.IsSusDoodle, $"Single circle false-triggered: style={eval.MatchedStyle}, score={eval.GeometricScore:0.00}");
    }

    [Fact]
    public void NegativeControl_MultiFloorRouteTrace_NeverTriggersSusDoodle()
    {
        // Slightly curved upward multi-floor route across 4 floors
        var route = new List<(float X, float Y)>();
        for (int i = 0; i <= 24; i++)
        {
            float t = i / 24f;
            route.Add((320f + MathF.Sin(t * MathF.PI) * 38f, 700f - t * 380f));
        }
        SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(new IReadOnlyList<(float, float)>[] { route });

        Assert.False(eval.IsSusDoodle, $"Route trace false-triggered: style={eval.MatchedStyle}, score={eval.GeometricScore:0.00}");
    }

    [Fact]
    public void NegativeControl_XVeto_NeverTriggersSusDoodle()
    {
        var bar1 = new List<(float X, float Y)>();
        var bar2 = new List<(float X, float Y)>();
        for (int i = 0; i <= 10; i++)
        {
            float t = i / 10f;
            bar1.Add((260f + t * 80f, 260f + t * 80f));
            bar2.Add((340f - t * 80f, 260f + t * 80f));
        }
        SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(new IReadOnlyList<(float, float)>[] { bar1, bar2 });

        Assert.False(eval.IsSusDoodle, $"X veto false-triggered: style={eval.MatchedStyle}, score={eval.GeometricScore:0.00}");
    }

    [Fact]
    public void NegativeControl_QuestionMark_NeverTriggersSusDoodle()
    {
        // Classic 2-stroke '?' (hook + dot)
        var hook = new List<(float X, float Y)>
        {
            (280f, 240f), (288f, 218f), (308f, 210f), (326f, 218f),
            (332f, 238f), (322f, 256f), (306f, 270f), (304f, 295f), (304f, 315f),
        };
        var dot = MakeCircle(304f, 336f, 5f, 5f, n: 8);

        SusDoodleEvaluation eval1 = SusDoodleDetector.Evaluate(new IReadOnlyList<(float, float)>[] { hook });
        SusDoodleEvaluation eval2 = SusDoodleDetector.Evaluate(new IReadOnlyList<(float, float)>[] { hook, dot });

        Assert.False(eval1.IsSusDoodle, $"1-stroke '?' false-triggered: style={eval1.MatchedStyle}");
        Assert.False(eval2.IsSusDoodle, $"2-stroke '?' false-triggered: style={eval2.MatchedStyle}");
    }

    [Fact]
    public void NegativeControl_SmallScribble_NeverTriggersSusDoodle()
    {
        var scribble = new List<(float X, float Y)>
        {
            (200f, 200f), (212f, 208f), (204f, 216f), (218f, 220f), (206f, 226f), (215f, 232f),
        };
        SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(new IReadOnlyList<(float, float)>[] { scribble });

        Assert.False(eval.IsSusDoodle);
    }

    [Fact]
    public void NegativeControl_MushroomAndHeartAndSword_NeverTriggerSusDoodle()
    {
        // 1. Mushroom: convex umbrella dome cap on top + narrow stem below
        var cap = new List<(float X, float Y)>();
        for (int i = 0; i <= 16; i++)
        {
            float a = MathF.PI + MathF.PI * i / 16f;
            cap.Add((400f + MathF.Cos(a) * 65f, 320f + MathF.Sin(a) * 46f));
        }
        // Close cap underside flat across
        cap.Add((335f, 320f));
        var stem = new List<(float X, float Y)>
        {
            (384f, 320f), (384f, 410f), (416f, 410f), (416f, 320f),
        };
        var mushEval = SusDoodleDetector.Evaluate(new IReadOnlyList<(float, float)>[] { cap, stem });
        Assert.False(mushEval.IsSusDoodle, $"Mushroom false-triggered: style={mushEval.MatchedStyle}, score={mushEval.GeometricScore:0.00}");

        // 2. Heart (1-stroke, wide lobed top tapering to sharp V bottom!)
        var heart = new List<(float X, float Y)>(40);
        for (int i = 0; i <= 36; i++)
        {
            float t = MathF.PI * 2f * i / 36f;
            float hx = 16f * MathF.Pow(MathF.Sin(t), 3f) * 3.5f;
            float hy = -(13f * MathF.Cos(t) - 5f * MathF.Cos(2f * t) - 2f * MathF.Cos(3f * t) - MathF.Cos(4f * t)) * 3.5f;
            heart.Add((400f + hx, 400f + hy));
        }
        var heartEval = SusDoodleDetector.Evaluate(new IReadOnlyList<(float, float)>[] { heart });
        Assert.False(heartEval.IsSusDoodle, $"Heart false-triggered: style={heartEval.MatchedStyle}, score={heartEval.GeometricScore:0.00}");

        // 3. Sword (vertical blade + straight horizontal crossguard)
        var blade = MakeShaftArch(halfW: 12f, baseY: 420f, height: 140f);
        var crossguard = new List<(float X, float Y)> { (350f, 420f), (400f, 420f), (450f, 420f) };
        var swordEval = SusDoodleDetector.Evaluate(new IReadOnlyList<(float, float)>[]
        {
            Transform(blade, 400f, 0f, 0f),
            crossguard,
        });
        Assert.False(swordEval.IsSusDoodle, $"Sword false-triggered: style={swordEval.MatchedStyle}, score={swordEval.GeometricScore:0.00}");
    }

    [Fact]
    public void NegativeControl_QuickDrawLibrarySamples_ZeroFalsePositives()
    {
        // Sweep real QuickDraw classes (cat, duck, heart, star, sword, skull, crown, campfire, mushroom, arrow, smiley face)
        // scaled to canvas pixel size to verify zero false positives across everyday drawings!
        string[] safeClasses =
        {
            "cat", "duck", "bat", "dragon", "mushroom", "smiley face",
            "sword", "skull", "octopus", "penguin", "star", "campfire",
            "diamond", "crown", "coffee cup", "moon", "lightning", "eye",
            "heart", "sun", "arrow",
        };
        int checkedCount = 0;
        foreach (string cls in safeClasses)
        {
            if (!QuickDrawLibrary.HasClass(cls)) continue;
            int vCount = QuickDrawLibrary.GetVariantCount(cls);
            for (int v = 0; v < vCount; v++)
            {
                var raw = QuickDrawLibrary.GetNormalizedStrokes(cls, v);
                var scaled = new List<IReadOnlyList<(float X, float Y)>>(raw.Count);
                for (int s = 0; s < raw.Count; s++)
                {
                    var poly = new (float X, float Y)[raw[s].Count];
                    for (int p = 0; p < raw[s].Count; p++)
                    {
                        poly[p] = (300f + raw[s][p].X * 160f, 300f + raw[s][p].Y * 160f);
                    }
                    scaled.Add(poly);
                }
                checkedCount++;
                var eval = SusDoodleDetector.Evaluate(scaled);
                Assert.False(eval.IsSusDoodle, $"QuickDraw '{cls}' v{v} false-triggered pure geometry: style={eval.MatchedStyle}, score={eval.GeometricScore:0.00}");
            }
        }
        Assert.True(checkedCount > 10);
    }

    // =========================================================================
    //  3. Continuous Stroke-by-Stroke Pen-Up Re-Evaluation (Andrew's Model!)
    // =========================================================================

    [Fact]
    public void IncrementalPenUpReEval_3Stroke_WaitsOnBalls_FiresImmediatelyOnShaft()
    {
        var tracker = new PenUpReEvaluationTracker();
        var strokes = MakeThreeStrokePhallic();

        // Stroke 1: Left ball pen-down (t=0) -> pen-up (t=300)
        tracker.OnPenDown(0UL);
        Assert.True(tracker.OnPenUp(strokes[0], 300UL));
        // Even after 450ms pause after stroke 1, MUST NOT falsely fire SusDoodle!
        var d1 = tracker.EvaluateAt(750UL);
        Assert.Equal(PenUpReEvalOutcome.Wait, d1.Outcome);

        // Stroke 2: Right ball pen-down (t=800) -> pen-up (t=1100)
        tracker.OnPenDown(800UL);
        Assert.True(tracker.OnPenUp(strokes[1], 1_100UL));
        // Even after 450ms pause after stroke 2 (two balls, no shaft yet), MUST NOT fire yet!
        var d2 = tracker.EvaluateAt(1_550UL);
        Assert.Equal(PenUpReEvalOutcome.Wait, d2.Outcome);

        // Stroke 3: Shaft pen-down (t=1600) -> pen-up (t=2000)
        tracker.OnPenDown(1_600UL);
        Assert.True(tracker.OnPenUp(strokes[2], 2_000UL));

        // Too early (200ms after pen-up -> still inside 380ms jitter guard)
        var d3TooEarly = tracker.EvaluateAt(2_200UL);
        Assert.Equal(PenUpReEvalOutcome.Wait, d3TooEarly.Outcome);

        // 400ms after shaft pen-up (<= 500ms, ZERO 5-second wait!) -> IMMEDIATELY fires SusDoodle!
        var d3Fire = tracker.EvaluateAt(2_400UL);
        Assert.Equal(PenUpReEvalOutcome.FireSusDoodle, d3Fire.Outcome);
        Assert.True(d3Fire.SusEval.IsSusDoodle);
        Assert.True(d3Fire.ElapsedSincePenUpMs <= 500UL, $"Expected <= 500ms reaction, got {d3Fire.ElapsedSincePenUpMs}ms");

        // Stroke 4: Tiny extra detail stroke (tip slit) 500ms later inside the same bounds -> ABSORBED, zero duplicate spam!
        var tinySlit = new (float X, float Y)[] { (400f, 315f), (400f, 330f) };
        bool accepted = tracker.OnPenUp(tinySlit, 2_900UL);
        Assert.False(accepted, "Tiny detail stroke inside already-reacted cluster should be absorbed silently.");
        Assert.Equal(PenUpReEvalOutcome.Wait, tracker.EvaluateAt(3_400UL).Outcome);

        // Brand-new drawing far away on the map (x=850) -> accepted & fires cleanly!
        var farDoodle = MakeOneStrokeOutlinePhallic(cx: 850f, cy: 420f);
        tracker.OnPenDown(3_600UL);
        Assert.True(tracker.OnPenUp(farDoodle[0], 4_000UL));
        var dFar = tracker.EvaluateAt(4_400UL);
        Assert.Equal(PenUpReEvalOutcome.FireSusDoodle, dFar.Outcome);
    }

    [Fact]
    public void IncrementalPenUpReEval_HighConfQuickDrawSketch_FiresFastInsteadOf5sWait()
    {
        var tracker = new PenUpReEvaluationTracker();
        var strokes = new List<(float X, float Y)>
        {
            (200f, 200f), (250f, 210f), (270f, 250f), (230f, 280f), (190f, 260f),
        };

        tracker.OnPenDown(100UL);
        Assert.True(tracker.OnPenUp(strokes, 500UL));

        var highConfDuck = new SketchPrediction
        {
            Top1Label = "duck",
            Top1Prob = 0.89f,
            Top2Label = "bird",
            Top2Prob = 0.05f,
        };

        // At +470ms after pen-up -> fires HighConfSketch immediately instead of waiting 5 seconds!
        var decision = tracker.EvaluateAt(970UL, isTacticalGesture: false, cnnPred: highConfDuck);
        Assert.Equal(PenUpReEvalOutcome.FireHighConfSketch, decision.Outcome);
        Assert.Equal("duck", decision.CnnPred.Top1Label);
        Assert.True(decision.ElapsedSincePenUpMs <= 500UL);
    }

    [Fact]
    public void EmbeddedSketchCnn_HybridFusion_WorksWithoutThrowing()
    {
        var clf = EmbeddedSketch.Value;
        var strokes = MakeThreeStrokePhallic();
        SketchPrediction pred = clf.Classify(strokes);
        SusDoodleEvaluation eval = SusDoodleDetector.Evaluate(strokes, pred);

        Assert.True(pred.IsValid);
        Assert.True(eval.IsSusDoodle);
    }

    // =========================================================================
    //  4. Multi-Bot Staggered Pile-On Planner (1, 2, 3-Bot Squads)
    // =========================================================================

    [Fact]
    public void ReactionPlanner_OneBotSquad_SingleBeatPlusCoDoodle()
    {
        var squad = new (int Seat, string Personality)[] { (1, "Gremlin") };
        var plan = SusDoodleReactionPlanner.BuildPlan(squad, floor: 1, act: 1, minSquadHpFrac: 0.9f, hasUpcomingCampfire: false, new Random(42));

        Assert.Single(plan.Beats);
        Assert.Equal(1, plan.Beats[0].Seat);
        Assert.Equal(100UL, plan.Beats[0].DelayMs);
        Assert.True(plan.Beats[0].TriggersCoDoodle);
        Assert.Equal(1, plan.CoDoodleSeat);
        Assert.False(string.IsNullOrWhiteSpace(plan.Beats[0].Line));
    }

    [Fact]
    public void ReactionPlanner_TwoBotSquad_StoicCallsOutFirst_GremlinCoDoodlesSecond()
    {
        var squad = new (int Seat, string Personality)[]
        {
            (1, "Gremlin"),
            (2, "Stoic"),
        };
        var plan = SusDoodleReactionPlanner.BuildPlan(squad, floor: 4, act: 1, minSquadHpFrac: 0.45f, hasUpcomingCampfire: true, new Random(7));

        Assert.Equal(2, plan.Beats.Count);
        Assert.Equal(2, plan.Beats[0].Seat); // Beat 1 prefers Stoic/Tryhard
        Assert.Equal(1, plan.Beats[1].Seat); // Beat 2 prefers Gremlin/HypeMan
        Assert.Equal(100UL, plan.Beats[0].DelayMs);
        Assert.Equal(1_300UL, plan.Beats[1].DelayMs);
        Assert.False(plan.Beats[0].TriggersCoDoodle);
        Assert.True(plan.Beats[1].TriggersCoDoodle);
        Assert.Equal(1, plan.CoDoodleSeat);
    }

    [Fact]
    public void ReactionPlanner_ThreeBotSquad_ThreeDistinctBotsStaggered_StreamerSafeLines()
    {
        var squad = new (int Seat, string Personality)[]
        {
            (1, "HypeMan"),
            (2, "Tryhard"),
            (3, "Balanced"),
        };

        string[] bannedWords = { "penis", "dick", "cock", "fuck", "shit", "bitch", "asshole", "phallic", "balls" };

        for (int seed = 0; seed < 50; seed++)
        {
            var plan = SusDoodleReactionPlanner.BuildPlan(
                squad, floor: (seed % 15) + 1, act: (seed % 3) + 1,
                minSquadHpFrac: seed % 2 == 0 ? 0.35f : 0.90f,
                hasUpcomingCampfire: seed % 2 == 0,
                new Random(seed));

            Assert.Equal(3, plan.Beats.Count);

            // All 3 seats strictly distinct!
            var seats = plan.Beats.Select(b => b.Seat).ToHashSet();
            Assert.Equal(3, seats.Count);

            // Beat 1 prefers Tryhard/Stoic -> seat 2; Beat 2 prefers Gremlin/HypeMan -> seat 1; Beat 3 -> seat 3
            Assert.Equal(2, plan.Beats[0].Seat);
            Assert.Equal(1, plan.Beats[1].Seat);
            Assert.Equal(3, plan.Beats[2].Seat);

            // Exact staggered cadence (+0.1s, +1.3s, +2.6s)
            Assert.Equal(100UL, plan.Beats[0].DelayMs);
            Assert.Equal(1_300UL, plan.Beats[1].DelayMs);
            Assert.Equal(2_600UL, plan.Beats[2].DelayMs);

            // Streamer-safe dry deadpan check across every line
            foreach (var beat in plan.Beats)
            {
                Assert.False(string.IsNullOrWhiteSpace(beat.Line));
                Assert.True(beat.Line.Length <= 80, $"Line too long for bubble: \"{beat.Line}\"");
                string lower = beat.Line.ToLowerInvariant();
                foreach (string bad in bannedWords)
                {
                    Assert.DoesNotContain(bad, lower);
                }
            }
        }
    }
}
