using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class DebugScreenshotAnnotatorTests
{
    private static readonly ShotRgba Red = ShotRgba.FromPen(DebugPenColor.Red);

    private static byte[] Solid(int w, int h, byte r, byte g, byte b, byte a)
    {
        byte[] buf = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            buf[i * 4] = r;
            buf[i * 4 + 1] = g;
            buf[i * 4 + 2] = b;
            buf[i * 4 + 3] = a;
        }
        return buf;
    }

    private static (byte R, byte G, byte B, byte A) Px(byte[] buf, int w, int x, int y)
    {
        int o = (y * w + x) * 4;
        return (buf[o], buf[o + 1], buf[o + 2], buf[o + 3]);
    }

    private static IReadOnlyList<AnnotationStroke> Strokes(params (DebugPenColor Pen, (float X, float Y)[] Pts)[] specs)
    {
        AnnotationStrokeStack stack = new AnnotationStrokeStack();
        foreach ((DebugPenColor pen, (float X, float Y)[] pts) in specs)
        {
            stack.BeginStroke(pen, pts[0].X, pts[0].Y);
            for (int i = 1; i < pts.Length; i++) stack.AddPoint(pts[i].X, pts[i].Y);
            stack.EndStroke();
        }
        return stack.Strokes;
    }

    // ------------------------------------------------------------------
    //  Pen colors
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(DebugPenColor.Red, 0xFF, 0x17, 0x44)]
    [InlineData(DebugPenColor.Yellow, 0xFF, 0xD6, 0x00)]
    [InlineData(DebugPenColor.Cyan, 0x00, 0xE5, 0xFF)]
    public void PenColors_MatchSpecHexAndAreOpaque(DebugPenColor pen, int r, int g, int b)
    {
        ShotRgba c = ShotRgba.FromPen(pen);
        Assert.Equal((byte)r, c.R);
        Assert.Equal((byte)g, c.G);
        Assert.Equal((byte)b, c.B);
        Assert.Equal((byte)255, c.A);
    }

    // ------------------------------------------------------------------
    //  Rasterizer
    // ------------------------------------------------------------------

    [Fact]
    public void SingleClickDot_PaintsSymmetricDiscWithExactRadiusAndAntialiasedRim()
    {
        const int w = 20, h = 20;
        byte[] buf = Solid(w, h, 0, 0, 0, 255);
        var strokes = Strokes((DebugPenColor.Red, new[] { (0.5f, 0.5f) })); // pixel-space centre (10, 10)

        int written = DebugScreenshotAnnotator.RasterizeStrokes(buf, w, h, strokes, radiusPx: 2f);
        Assert.True(written > 0);

        // Four pixels touching the centre are fully inside (dist 0.707 < r - 0.5).
        foreach ((int x, int y) in new[] { (9, 9), (10, 9), (9, 10), (10, 10) })
        {
            Assert.Equal((Red.R, Red.G, Red.B, (byte)255), Px(buf, w, x, y));
        }
        // Rim pixel (dist 1.58) is partially blended toward red.
        var rim = Px(buf, w, 11, 10);
        Assert.InRange(rim.R, (byte)1, (byte)254);
        Assert.Equal(Px(buf, w, 8, 10), rim); // symmetric
        Assert.Equal(Px(buf, w, 10, 8), Px(buf, w, 10, 11));
        // Outside r + 0.5 (dist 2.55) stays bit-for-bit untouched.
        foreach ((int x, int y) in new[] { (12, 10), (7, 10), (10, 12), (10, 7), (0, 0), (19, 19) })
        {
            Assert.Equal(((byte)0, (byte)0, (byte)0, (byte)255), Px(buf, w, x, y));
        }
    }

    [Fact]
    public void MultiSegmentPolyline_CoversEveryPixelAlongPathWithExactThickness()
    {
        const int w = 100, h = 40;
        byte[] buf = Solid(w, h, 0, 0, 0, 255);
        // L-shaped polyline: (10,10) → (90,10) → (90,30) in pixel space.
        var strokes = Strokes((DebugPenColor.Cyan, new[] { (0.1f, 0.25f), (0.9f, 0.25f), (0.9f, 0.75f) }));
        ShotRgba cyan = ShotRgba.FromPen(DebugPenColor.Cyan);

        DebugScreenshotAnnotator.RasterizeStrokes(buf, w, h, strokes, radiusPx: 1.5f);

        for (int x = 10; x <= 87; x++) // stop before the vertical leg's rim takes over
        {
            // Rows 9 and 10 have centres within 0.5 px of y=10 → fully covered.
            Assert.Equal((cyan.R, cyan.G, cyan.B, (byte)255), Px(buf, w, x, 9));
            Assert.Equal((cyan.R, cyan.G, cyan.B, (byte)255), Px(buf, w, x, 10));
            // Rows 8 and 11 sit exactly 1.5 px away → half-coverage rim.
            Assert.InRange(Px(buf, w, x, 8).B, (byte)100, (byte)155);
            Assert.InRange(Px(buf, w, x, 11).B, (byte)100, (byte)155);
            // Rows 7 / 12 are 2.5 px away → untouched.
            Assert.Equal(((byte)0, (byte)0, (byte)0, (byte)255), Px(buf, w, x, 7));
            Assert.Equal(((byte)0, (byte)0, (byte)0, (byte)255), Px(buf, w, x, 12));
        }
        for (int y = 10; y < 30; y++)
        {
            Assert.Equal((cyan.R, cyan.G, cyan.B, (byte)255), Px(buf, w, 89, y));
            Assert.Equal((cyan.R, cyan.G, cyan.B, (byte)255), Px(buf, w, 90, y));
            if (y >= 13)
            {
                Assert.Equal(((byte)0, (byte)0, (byte)0, (byte)255), Px(buf, w, 87, y));
                Assert.Equal(((byte)0, (byte)0, (byte)0, (byte)255), Px(buf, w, 92, y));
            }
        }
        // Inside the corner of the L stays clean.
        Assert.Equal(((byte)0, (byte)0, (byte)0, (byte)255), Px(buf, w, 50, 25));
    }

    [Fact]
    public void Polyline_DoublingBackOverItself_DoesNotDoubleDarkenRims()
    {
        const int w = 60, h = 20;
        byte[] once = Solid(w, h, 0, 0, 0, 255);
        byte[] twice = Solid(w, h, 0, 0, 0, 255);
        DebugScreenshotAnnotator.RasterizeStrokes(once, w, h,
            Strokes((DebugPenColor.Red, new[] { (0.1f, 0.5f), (0.9f, 0.5f) })), 2.2f);
        DebugScreenshotAnnotator.RasterizeStrokes(twice, w, h,
            Strokes((DebugPenColor.Red, new[] { (0.1f, 0.5f), (0.9f, 0.5f), (0.1f, 0.5f), (0.9f, 0.5f) })), 2.2f);
        Assert.Equal(once, twice);
    }

    [Fact]
    public void Strokes_AtCornersAndWithHugeRadius_ClipSafelyWithoutExceptions()
    {
        const int w = 8, h = 6;
        byte[] buf = Solid(w, h, 10, 20, 30, 255);
        var strokes = Strokes(
            (DebugPenColor.Red, new[] { (0f, 0f) }),
            (DebugPenColor.Red, new[] { (1f, 1f) }),
            (DebugPenColor.Red, new[] { (1f, 0f), (-5f, 9f) })); // clamped into [0,1] by the stack

        int written = DebugScreenshotAnnotator.RasterizeStrokes(buf, w, h, strokes, radiusPx: 1.5f);
        Assert.True(written > 0);
        Assert.Equal((Red.R, Red.G, Red.B, (byte)255), Px(buf, w, 0, 0));
        Assert.Equal((Red.R, Red.G, Red.B, (byte)255), Px(buf, w, w - 1, h - 1));

        byte[] big = Solid(4, 4, 0, 0, 0, 0);
        DebugScreenshotAnnotator.RasterizeStrokes(big, 4, 4, Strokes((DebugPenColor.Yellow, new[] { (0.5f, 0.5f) })), radiusPx: 50f);
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
                Assert.Equal(((byte)0xFF, (byte)0xD6, (byte)0x00, (byte)255), Px(big, 4, x, y));
    }

    [Fact]
    public void EmptyOrMalformedInput_LeavesBufferBitForBitUnchanged()
    {
        const int w = 16, h = 9;
        byte[] buf = Solid(w, h, 1, 2, 3, 4);
        byte[] before = (byte[])buf.Clone();

        Assert.Equal(0, DebugScreenshotAnnotator.RasterizeStrokes(buf, w, h, Array.Empty<AnnotationStroke>(), 2f));
        Assert.Equal(0, DebugScreenshotAnnotator.RasterizeStrokes(buf, w, h, new[] { new AnnotationStroke(DebugPenColor.Red) }, 2f));
        var real = Strokes((DebugPenColor.Red, new[] { (0.5f, 0.5f) }));
        Assert.Equal(0, DebugScreenshotAnnotator.RasterizeStrokes(buf, w + 1, h, real, 2f));   // size mismatch
        Assert.Equal(0, DebugScreenshotAnnotator.RasterizeStrokes(buf, 0, h, real, 2f));       // zero width
        Assert.Equal(0, DebugScreenshotAnnotator.RasterizeStrokes(buf, w, h, real, 0f));       // zero radius
        Assert.Equal(0, DebugScreenshotAnnotator.RasterizeStrokes(buf, w, h, real, float.NaN));
        Assert.Equal(0, DebugScreenshotAnnotator.RasterizeStrokes(null!, w, h, real, 2f));
        Assert.Equal(before, buf);
    }

    [Fact]
    public void MultiColorStrokes_EachKeepsItsOwnColorAndLaterStrokeWinsOnOverlap()
    {
        const int w = 40, h = 10;
        byte[] buf = Solid(w, h, 0, 0, 0, 255);
        var strokes = Strokes(
            (DebugPenColor.Red, new[] { (0.1f, 0.5f), (0.6f, 0.5f) }),
            (DebugPenColor.Yellow, new[] { (0.5f, 0.5f), (0.9f, 0.5f) }));
        DebugScreenshotAnnotator.RasterizeStrokes(buf, w, h, strokes, 2f);

        Assert.Equal((Red.R, Red.G, Red.B, (byte)255), Px(buf, w, 8, 5));
        Assert.Equal(((byte)0xFF, (byte)0xD6, (byte)0x00, (byte)255), Px(buf, w, 22, 5)); // overlap → yellow on top
        Assert.Equal(((byte)0xFF, (byte)0xD6, (byte)0x00, (byte)255), Px(buf, w, 33, 5));
    }

    [Fact]
    public void BlendPixel_StraightAlphaOverTransparentAndOpaque()
    {
        byte[] px = { 0, 0, 0, 0 };
        DebugScreenshotAnnotator.BlendPixel(px, 0, Red, 1f);
        Assert.Equal(new byte[] { Red.R, Red.G, Red.B, 255 }, px);

        byte[] half = { 0, 0, 0, 255 };
        DebugScreenshotAnnotator.BlendPixel(half, 0, new ShotRgba(200, 100, 50, 255), 0.5f);
        Assert.Equal(new byte[] { 100, 50, 25, 255 }, half);

        byte[] none = { 9, 9, 9, 9 };
        DebugScreenshotAnnotator.BlendPixel(none, 0, Red, 0f);
        Assert.Equal(new byte[] { 9, 9, 9, 9 }, none);
    }

    [Theory]
    [InlineData(4f, 1920f, 1920, 2f)]
    [InlineData(4f, 1920f, 3840, 4f)]   // HiDPI frame twice the canvas width
    [InlineData(6f, 1728f, 3456, 6f)]
    [InlineData(0.1f, 1920f, 1920, 0.5f)] // floor
    [InlineData(float.NaN, 1920f, 1920, 2f)] // falls back to base pen width
    [InlineData(4f, 0f, 3840, 2f)]      // unknown canvas → ratio 1
    public void ImageRadiusPx_ScalesPenWidthIntoImagePixels(float pen, float canvasW, int imageW, float expected)
    {
        Assert.Equal(expected, DebugScreenshotAnnotator.ImageRadiusPx(pen, canvasW, imageW), 3);
    }

    // ------------------------------------------------------------------
    //  Stroke stack (undo / clear)
    // ------------------------------------------------------------------

    [Fact]
    public void StrokeStack_UndoClearAndPointBookkeeping()
    {
        AnnotationStrokeStack s = new AnnotationStrokeStack();
        Assert.False(s.Undo());
        Assert.Equal(0, s.Clear());

        s.BeginStroke(DebugPenColor.Red, 0.1f, 0.1f);
        Assert.True(s.IsDrawing);
        Assert.True(s.AddPoint(0.2f, 0.2f));
        s.EndStroke();
        Assert.False(s.IsDrawing);
        Assert.False(s.AddPoint(0.3f, 0.3f)); // no active stroke

        s.BeginStroke(DebugPenColor.Cyan, 0.5f, 0.5f);
        s.BeginStroke(DebugPenColor.Yellow, 0.7f, 0.7f); // implicitly ends the cyan one
        s.AddPoint(0.8f, 0.8f);
        s.AddPoint(0.9f, 0.9f);
        s.EndStroke();

        Assert.Equal(3, s.Count);
        Assert.Equal(6, s.TotalPoints);
        Assert.Equal(new[] { DebugPenColor.Red, DebugPenColor.Cyan, DebugPenColor.Yellow }, s.Strokes.Select(x => x.Pen));

        Assert.True(s.Undo());
        Assert.Equal(2, s.Count);
        Assert.Equal(3, s.TotalPoints);
        Assert.Equal(DebugPenColor.Cyan, s.Strokes[^1].Pen);

        Assert.Equal(2, s.Clear());
        Assert.Equal(0, s.Count);
        Assert.Equal(0, s.TotalPoints);
    }

    [Fact]
    public void StrokeStack_UndoDuringDrag_RemovesInProgressStroke()
    {
        AnnotationStrokeStack s = new AnnotationStrokeStack();
        s.BeginStroke(DebugPenColor.Red, 0.1f, 0.1f);
        s.EndStroke();
        s.BeginStroke(DebugPenColor.Yellow, 0.4f, 0.4f);
        s.AddPoint(0.5f, 0.5f);
        Assert.True(s.Undo());
        Assert.False(s.IsDrawing);
        Assert.Single(s.Strokes);
        Assert.Equal(1, s.TotalPoints);
    }

    [Fact]
    public void StrokeStack_ClampsRejectsNonFiniteAndDedupesNearIdenticalPoints()
    {
        AnnotationStrokeStack s = new AnnotationStrokeStack();
        AnnotationStroke st = s.BeginStroke(DebugPenColor.Red, -0.5f, 2f);
        Assert.Equal((0f, 1f), st.Points[0]);
        Assert.False(s.AddPoint(float.NaN, 0.5f));
        Assert.False(s.AddPoint(0.5f, float.PositiveInfinity));
        Assert.False(s.AddPoint(0f, 1f));            // duplicate
        Assert.False(s.AddPoint(0.0001f, 0.9999f));  // below MinPointSpacing01
        Assert.True(s.AddPoint(0.01f, 0.99f));
        Assert.Equal(2, st.Points.Count);

        // A stroke that never records a point (non-finite start) is discarded on EndStroke.
        s.EndStroke();
        s.BeginStroke(DebugPenColor.Cyan, float.NaN, float.NaN);
        s.EndStroke();
        Assert.Single(s.Strokes);
    }

    // ------------------------------------------------------------------
    //  Files
    // ------------------------------------------------------------------

    [Fact]
    public void PlanFiles_UsesStampAndSuffixesCollisions()
    {
        DateTime t = new DateTime(2026, 12, 17, 14, 22, 33);
        Assert.Equal("20261217_142233", DebugScreenshotAnnotator.FormatStamp(t));

        string dir = Path.Combine("x", "debug_shots");
        DebugShotFileSet f = DebugScreenshotAnnotator.PlanFiles(dir, t, _ => false);
        Assert.Equal("shot_20261217_142233", f.BaseName);
        Assert.Equal(Path.Combine(dir, "shot_20261217_142233.png"), f.AnnotatedPath);
        Assert.Equal(Path.Combine(dir, "shot_20261217_142233_raw.png"), f.RawPath);
        Assert.Equal(Path.Combine(dir, "shot_20261217_142233.json"), f.JsonPath);
        Assert.Equal(Path.Combine(dir, "latest.png"), f.LatestPngPath);
        Assert.Equal(Path.Combine(dir, "latest.json"), f.LatestJsonPath);

        HashSet<string> taken = new HashSet<string>
        {
            Path.Combine(dir, "shot_20261217_142233.png"),
            Path.Combine(dir, "shot_20261217_142233_2.png"),
        };
        DebugShotFileSet g = DebugScreenshotAnnotator.PlanFiles(dir, t, taken.Contains);
        Assert.Equal("shot_20261217_142233_3", g.BaseName);
    }

    [Fact]
    public void WriteShot_WritesAllFilesAtomicallyAndRefreshesLatest()
    {
        string dir = Path.Combine(Path.GetTempPath(), "bts_debugshot_" + Guid.NewGuid().ToString("N"), "debug_shots");
        try
        {
            DateTime t = new DateTime(2026, 12, 17, 9, 5, 7);
            DebugShotFileSet clean = DebugScreenshotAnnotator.PlanFiles(dir, t);
            DebugScreenshotAnnotator.WriteShot(clean, new byte[] { 1, 2, 3 }, rawPng: null, json: "{\"a\":1}\n");
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(clean.AnnotatedPath));
            Assert.False(File.Exists(clean.RawPath)); // no strokes → no duplicate raw file
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(clean.LatestPngPath));
            Assert.Equal("{\"a\":1}\n", File.ReadAllText(clean.LatestJsonPath));

            DebugShotFileSet annotated = DebugScreenshotAnnotator.PlanFiles(dir, t); // same second → _2
            Assert.Equal("shot_20261217_090507_2", annotated.BaseName);
            DebugScreenshotAnnotator.WriteShot(annotated, new byte[] { 9, 9 }, rawPng: new byte[] { 7 }, json: "{}\n");
            Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(annotated.RawPath));
            Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(annotated.LatestPngPath)); // overwritten
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(clean.AnnotatedPath)); // earlier shot preserved
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            Assert.DoesNotContain(Directory.GetFiles(dir), f => Path.GetFileName(f).StartsWith(".", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true); } catch { }
        }
    }

    // ------------------------------------------------------------------
    //  Context JSON
    // ------------------------------------------------------------------

    [Fact]
    public void FormatContextJson_EmitsSnakeCaseKeysWithExactValues()
    {
        DebugShotContext ctx = new DebugShotContext
        {
            CapturedAt = new DateTimeOffset(2026, 12, 17, 14, 22, 33, TimeSpan.FromHours(-8)),
            File = "shot_20261217_142233.png",
            RawFile = "shot_20261217_142233_raw.png",
            ModVersion = "0.2.1",
            Sts2Version = "v0.115",
            InRun = true,
            Floor = 7,
            Act = 1,
            RoomType = "CombatRoom",
            PartySize = 4,
            TutorOn = true,
            TutorMode = "Golf",
            ShinigamiMode = false,
            BrainMode = "purecs",
            StrokeCount = 3,
            PointCount = 120,
            ViewportWidth = 1728,
            ViewportHeight = 1117,
            ImageWidth = 3456,
            ImageHeight = 2234,
        };
        string json = DebugScreenshotAnnotator.FormatContextJson(ctx);
        Assert.EndsWith("\n", json);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement r = doc.RootElement;

        Assert.Equal("2026-12-17T14:22:33-08:00", r.GetProperty("timestamp").GetString());
        Assert.Equal("2026-12-17T22:22:33Z", r.GetProperty("timestamp_utc").GetString());
        Assert.Equal("shot_20261217_142233.png", r.GetProperty("file").GetString());
        Assert.Equal("shot_20261217_142233_raw.png", r.GetProperty("raw_file").GetString());
        Assert.Equal("0.2.1", r.GetProperty("mod_version").GetString());
        Assert.Equal("v0.115", r.GetProperty("sts2_version").GetString());
        Assert.True(r.GetProperty("in_run").GetBoolean());
        Assert.Equal(7, r.GetProperty("floor").GetInt32());
        Assert.Equal(1, r.GetProperty("act").GetInt32());
        Assert.Equal("CombatRoom", r.GetProperty("room_type").GetString());
        Assert.Equal(4, r.GetProperty("party_size").GetInt32());
        Assert.True(r.GetProperty("tutor_on").GetBoolean());
        Assert.Equal("Golf", r.GetProperty("tutor_mode").GetString());
        Assert.False(r.GetProperty("shinigami_mode").GetBoolean());
        Assert.Equal("purecs", r.GetProperty("brain_mode").GetString());
        Assert.Equal(3, r.GetProperty("stroke_count").GetInt32());
        Assert.Equal(120, r.GetProperty("point_count").GetInt32());
        Assert.Equal(1728, r.GetProperty("viewport_width").GetInt32());
        Assert.Equal(1117, r.GetProperty("viewport_height").GetInt32());
        Assert.Equal(3456, r.GetProperty("image_width").GetInt32());
        Assert.Equal(2234, r.GetProperty("image_height").GetInt32());
        Assert.Equal(21, r.EnumerateObject().Count());
    }

    [Fact]
    public void FormatContextJson_OutOfRun_WritesExplicitNulls()
    {
        DebugShotContext ctx = new DebugShotContext
        {
            CapturedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            File = "shot_20260102_030405.png",
            BrainMode = "local",
            TutorMode = "Live",
        };
        using JsonDocument doc = JsonDocument.Parse(DebugScreenshotAnnotator.FormatContextJson(ctx));
        JsonElement r = doc.RootElement;
        Assert.Equal("2026-01-02T03:04:05+00:00", r.GetProperty("timestamp").GetString());
        Assert.False(r.GetProperty("in_run").GetBoolean());
        foreach (string k in new[] { "raw_file", "floor", "act", "room_type", "party_size" })
        {
            Assert.Equal(JsonValueKind.Null, r.GetProperty(k).ValueKind);
        }
        Assert.Equal(0, r.GetProperty("stroke_count").GetInt32());
    }

    [Fact]
    public void FormatSavedToast_PluralizesStrokeCount()
    {
        Assert.Equal("📸 Saved debug_shots/latest.png", DebugScreenshotAnnotator.FormatSavedToast(0));
        Assert.Equal("📸 Saved debug_shots/latest.png (1 stroke)", DebugScreenshotAnnotator.FormatSavedToast(1));
        Assert.Equal("📸 Saved debug_shots/latest.png (5 strokes)", DebugScreenshotAnnotator.FormatSavedToast(5));
    }
}
