#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace BotTheSpire.Ui;

/// <summary>Pen colors offered by the dev-only <c>F8</c> debug screenshot annotator.</summary>
public enum DebugPenColor
{
    Red = 0,
    Yellow = 1,
    Cyan = 2,
}

/// <summary>Straight (non-premultiplied) 8-bit RGBA color.</summary>
public readonly record struct ShotRgba(byte R, byte G, byte B, byte A)
{
    public static ShotRgba FromPen(DebugPenColor pen) => pen switch
    {
        DebugPenColor.Yellow => new ShotRgba(0xFF, 0xD6, 0x00, 0xFF), // #FFD600
        DebugPenColor.Cyan => new ShotRgba(0x00, 0xE5, 0xFF, 0xFF),   // #00E5FF
        _ => new ShotRgba(0xFF, 0x17, 0x44, 0xFF),                    // #FF1744
    };
}

/// <summary>One freehand stroke, stored as normalized <c>(x01, y01)</c> canvas coordinates.</summary>
public sealed class AnnotationStroke
{
    private readonly List<(float X, float Y)> _points = new List<(float X, float Y)>(64);

    public AnnotationStroke(DebugPenColor pen)
    {
        Pen = pen;
    }

    public DebugPenColor Pen { get; }
    public ShotRgba Color => ShotRgba.FromPen(Pen);
    public IReadOnlyList<(float X, float Y)> Points => _points;

    internal void Add(float x01, float y01) => _points.Add((x01, y01));
}

/// <summary>
/// Undo / Clear stroke stack for the annotator. Points are clamped into <c>[0, 1]</c>, non-finite input is
/// dropped, and consecutive near-duplicate points (closer than <see cref="MinPointSpacing01"/>) are skipped
/// so a long drag at 120 Hz does not balloon the polyline.
/// </summary>
public sealed class AnnotationStrokeStack
{
    /// <summary>~0.6 px at 1920 px wide — below visible resolution, keeps polylines lean.</summary>
    public const float MinPointSpacing01 = 0.0003f;

    /// <summary>Hard safety cap across all strokes (a frantic minute of scribbling is ~10k points).</summary>
    public const int MaxTotalPoints = 200_000;

    private readonly List<AnnotationStroke> _strokes = new List<AnnotationStroke>();
    private AnnotationStroke? _active;
    private int _totalPoints;

    public IReadOnlyList<AnnotationStroke> Strokes => _strokes;
    public int Count => _strokes.Count;
    public int TotalPoints => _totalPoints;
    public bool IsDrawing => _active != null;
    public AnnotationStroke? Active => _active;

    /// <summary>Starts a new stroke (finishing any in-progress one first) and records its first point.</summary>
    public AnnotationStroke BeginStroke(DebugPenColor pen, float x01, float y01)
    {
        EndStroke();
        AnnotationStroke s = new AnnotationStroke(pen);
        _strokes.Add(s);
        _active = s;
        AddPoint(x01, y01);
        return s;
    }

    /// <summary>Appends a point to the active stroke. Returns <c>true</c> when the point was recorded.</summary>
    public bool AddPoint(float x01, float y01)
    {
        if (_active == null) return false;
        if (!float.IsFinite(x01) || !float.IsFinite(y01)) return false;
        if (_totalPoints >= MaxTotalPoints) return false;
        float x = Math.Clamp(x01, 0f, 1f);
        float y = Math.Clamp(y01, 0f, 1f);
        IReadOnlyList<(float X, float Y)> pts = _active.Points;
        if (pts.Count > 0)
        {
            (float px, float py) = pts[pts.Count - 1];
            float dx = x - px;
            float dy = y - py;
            if (dx * dx + dy * dy < MinPointSpacing01 * MinPointSpacing01) return false;
        }
        _active.Add(x, y);
        _totalPoints++;
        return true;
    }

    /// <summary>Finishes the active stroke. Strokes with zero recorded points are discarded.</summary>
    public void EndStroke()
    {
        if (_active != null && _active.Points.Count == 0)
        {
            _strokes.Remove(_active);
        }
        _active = null;
    }

    /// <summary>Removes the most recent stroke (including an in-progress one). Returns <c>false</c> when empty.</summary>
    public bool Undo()
    {
        _active = null;
        if (_strokes.Count == 0) return false;
        AnnotationStroke last = _strokes[_strokes.Count - 1];
        _strokes.RemoveAt(_strokes.Count - 1);
        _totalPoints -= last.Points.Count;
        return true;
    }

    /// <summary>Removes every stroke. Returns how many were removed.</summary>
    public int Clear()
    {
        int n = _strokes.Count;
        _strokes.Clear();
        _active = null;
        _totalPoints = 0;
        return n;
    }
}

/// <summary>Game context captured alongside a debug screenshot (serialized to <c>shot_*.json</c> / <c>latest.json</c>).</summary>
public sealed class DebugShotContext
{
    public DateTimeOffset CapturedAt { get; set; }
    public string File { get; set; } = "";
    public string? RawFile { get; set; }
    public string ModVersion { get; set; } = "";
    public string Sts2Version { get; set; } = "";
    public bool InRun { get; set; }
    public int? Floor { get; set; }
    public int? Act { get; set; }
    public string? RoomType { get; set; }
    public int? PartySize { get; set; }
    public bool TutorOn { get; set; }
    public string TutorMode { get; set; } = "";
    public bool ShinigamiMode { get; set; }
    public string BrainMode { get; set; } = "";
    public int StrokeCount { get; set; }
    public int PointCount { get; set; }
    public int ViewportWidth { get; set; }
    public int ViewportHeight { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
}

/// <summary>File names produced by one save.</summary>
public readonly record struct DebugShotFileSet(
    string Directory,
    string BaseName,
    string AnnotatedPath,
    string RawPath,
    string JsonPath,
    string LatestPngPath,
    string LatestJsonPath);

/// <summary>
/// Pure-C# (zero Godot) core of the dev-only <c>F8</c> debug screenshot annotator: capsule-SDF thick polyline
/// rasterizer over a straight-RGBA8 byte buffer, file naming, atomic writes, and context JSON formatting.
/// </summary>
public static class DebugScreenshotAnnotator
{
    public const string ShotsDirName = "debug_shots";
    public const string LatestPngName = "latest.png";
    public const string LatestJsonName = "latest.json";

    /// <summary>On-screen pen width in canvas px at UI scale 1.0.</summary>
    public const float BasePenWidthPx = 4f;

    // ------------------------------------------------------------------
    //  Rasterizer
    // ------------------------------------------------------------------

    /// <summary>
    /// Converts an on-screen pen width (canvas px) into a stroke radius in image px. The captured frame is
    /// often a different resolution than the canvas (HiDPI / content scaling), so the stroke is scaled by
    /// <c>imageWidth / canvasWidth</c>. Never returns less than 0.5 px.
    /// </summary>
    public static float ImageRadiusPx(float penWidthCanvasPx, float canvasWidth, int imageWidth)
    {
        if (!float.IsFinite(penWidthCanvasPx) || penWidthCanvasPx <= 0f) penWidthCanvasPx = BasePenWidthPx;
        float ratio = (canvasWidth > 0f && float.IsFinite(canvasWidth) && imageWidth > 0) ? imageWidth / canvasWidth : 1f;
        return MathF.Max(0.5f, 0.5f * penWidthCanvasPx * ratio);
    }

    /// <summary>
    /// Composites <paramref name="strokes"/> onto <paramref name="rgba"/> (straight RGBA8, row-major,
    /// <c>width*height*4</c> bytes) in place. Each stroke is rasterized as the union of round-capped capsules
    /// along its polyline with a 1 px anti-aliased rim; per-stroke coverage is max-combined before blending so
    /// overlapping segments of the same stroke never double-darken their rims. A 1-point stroke is a dot.
    /// Out-of-bounds geometry is clipped; malformed buffers are ignored (no exceptions).
    /// Returns the number of pixels written.
    /// </summary>
    public static int RasterizeStrokes(byte[] rgba, int width, int height, IReadOnlyList<AnnotationStroke> strokes, float radiusPx)
    {
        if (rgba == null || strokes == null || width <= 0 || height <= 0) return 0;
        if ((long)width * height * 4 != rgba.LongLength) return 0;
        if (!float.IsFinite(radiusPx) || radiusPx <= 0f) return 0;

        int written = 0;
        Dictionary<int, float> coverage = new Dictionary<int, float>(1024);
        foreach (AnnotationStroke stroke in strokes)
        {
            if (stroke == null || stroke.Points.Count == 0) continue;
            coverage.Clear();
            IReadOnlyList<(float X, float Y)> pts = stroke.Points;
            if (pts.Count == 1)
            {
                (float x, float y) = ToPixel(pts[0], width, height);
                AccumulateCapsule(coverage, width, height, x, y, x, y, radiusPx);
            }
            else
            {
                for (int i = 1; i < pts.Count; i++)
                {
                    (float ax, float ay) = ToPixel(pts[i - 1], width, height);
                    (float bx, float by) = ToPixel(pts[i], width, height);
                    AccumulateCapsule(coverage, width, height, ax, ay, bx, by, radiusPx);
                }
            }
            ShotRgba c = stroke.Color;
            foreach (KeyValuePair<int, float> kv in coverage)
            {
                BlendPixel(rgba, kv.Key * 4, c, kv.Value);
                written++;
            }
        }
        return written;
    }

    /// <summary>Normalized point → continuous pixel coordinate (pixel <c>i</c> spans <c>[i, i+1)</c>).</summary>
    public static (float X, float Y) ToPixel((float X, float Y) p01, int width, int height) =>
        (Math.Clamp(p01.X, 0f, 1f) * width, Math.Clamp(p01.Y, 0f, 1f) * height);

    private static void AccumulateCapsule(Dictionary<int, float> coverage, int width, int height,
        float ax, float ay, float bx, float by, float radius)
    {
        float pad = radius + 1f;
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ax, bx) - pad));
        int x1 = Math.Min(width - 1, (int)MathF.Ceiling(MathF.Max(ax, bx) + pad));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ay, by) - pad));
        int y1 = Math.Min(height - 1, (int)MathF.Ceiling(MathF.Max(ay, by) + pad));
        if (x0 > x1 || y0 > y1) return;

        float dx = bx - ax;
        float dy = by - ay;
        float len2 = dx * dx + dy * dy;
        for (int y = y0; y <= y1; y++)
        {
            float py = y + 0.5f;
            for (int x = x0; x <= x1; x++)
            {
                float px = x + 0.5f;
                float t = len2 > 1e-12f ? Math.Clamp(((px - ax) * dx + (py - ay) * dy) / len2, 0f, 1f) : 0f;
                float qx = ax + t * dx - px;
                float qy = ay + t * dy - py;
                float dist = MathF.Sqrt(qx * qx + qy * qy);
                float cov = Math.Clamp(radius + 0.5f - dist, 0f, 1f);
                if (cov <= 0f) continue;
                int idx = y * width + x;
                if (!coverage.TryGetValue(idx, out float prev) || cov > prev)
                {
                    coverage[idx] = cov;
                }
            }
        }
    }

    /// <summary>Straight-alpha "source over" of <paramref name="c"/> at <paramref name="coverage"/> onto one pixel.</summary>
    public static void BlendPixel(byte[] rgba, int offset, ShotRgba c, float coverage)
    {
        float a = Math.Clamp(coverage, 0f, 1f) * (c.A / 255f);
        if (a <= 0f) return;
        if (a >= 1f)
        {
            rgba[offset] = c.R;
            rgba[offset + 1] = c.G;
            rgba[offset + 2] = c.B;
            rgba[offset + 3] = 255;
            return;
        }
        float inv = 1f - a;
        rgba[offset] = ToByte(c.R * a + rgba[offset] * inv);
        rgba[offset + 1] = ToByte(c.G * a + rgba[offset + 1] * inv);
        rgba[offset + 2] = ToByte(c.B * a + rgba[offset + 2] * inv);
        rgba[offset + 3] = ToByte(255f * a + rgba[offset + 3] * inv);
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v), 0, 255);

    // ------------------------------------------------------------------
    //  Files
    // ------------------------------------------------------------------

    /// <summary><c>yyyyMMdd_HHmmss</c> (invariant culture).</summary>
    public static string FormatStamp(DateTime local) =>
        local.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

    /// <summary>
    /// Plans the output file set for a capture at <paramref name="local"/>. If <c>shot_&lt;stamp&gt;.png</c>
    /// already exists (two saves within one second), appends <c>_2</c>, <c>_3</c>, … so nothing is overwritten.
    /// </summary>
    public static DebugShotFileSet PlanFiles(string shotsDir, DateTime local, Func<string, bool>? exists = null)
    {
        exists ??= System.IO.File.Exists;
        string stamp = FormatStamp(local);
        string baseName = $"shot_{stamp}";
        for (int n = 2; n < 1000 && exists(Path.Combine(shotsDir, baseName + ".png")); n++)
        {
            baseName = $"shot_{stamp}_{n}";
        }
        return new DebugShotFileSet(
            shotsDir,
            baseName,
            Path.Combine(shotsDir, baseName + ".png"),
            Path.Combine(shotsDir, baseName + "_raw.png"),
            Path.Combine(shotsDir, baseName + ".json"),
            Path.Combine(shotsDir, LatestPngName),
            Path.Combine(shotsDir, LatestJsonName));
    }

    /// <summary>Writes <paramref name="bytes"/> to a sibling temp file, then atomically renames over <paramref name="path"/>.</summary>
    public static void WriteAtomic(string path, byte[] bytes)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            System.IO.File.WriteAllBytes(tmp, bytes);
            System.IO.File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { }
        }
    }

    /// <summary>
    /// Writes the annotated PNG, optional raw PNG (only when <paramref name="rawPng"/> is non-null), the
    /// per-shot JSON, and refreshes <c>latest.png</c> / <c>latest.json</c> — each atomically.
    /// </summary>
    public static void WriteShot(DebugShotFileSet files, byte[] annotatedPng, byte[]? rawPng, string json)
    {
        byte[] jsonBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
        WriteAtomic(files.AnnotatedPath, annotatedPng);
        if (rawPng != null) WriteAtomic(files.RawPath, rawPng);
        WriteAtomic(files.JsonPath, jsonBytes);
        WriteAtomic(files.LatestPngPath, annotatedPng);
        WriteAtomic(files.LatestJsonPath, jsonBytes);
    }

    // ------------------------------------------------------------------
    //  Context JSON
    // ------------------------------------------------------------------

    /// <summary>Indented snake_case JSON for <paramref name="ctx"/> (stable key order, nulls written explicitly).</summary>
    public static string FormatContextJson(DebugShotContext ctx)
    {
        if (ctx == null) throw new ArgumentNullException(nameof(ctx));
        using MemoryStream ms = new MemoryStream(512);
        using (Utf8JsonWriter w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("timestamp", ctx.CapturedAt.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture));
            w.WriteString("timestamp_utc", ctx.CapturedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
            w.WriteString("file", ctx.File);
            WriteNullableString(w, "raw_file", ctx.RawFile);
            w.WriteString("mod_version", ctx.ModVersion);
            w.WriteString("sts2_version", ctx.Sts2Version);
            w.WriteBoolean("in_run", ctx.InRun);
            WriteNullableInt(w, "floor", ctx.Floor);
            WriteNullableInt(w, "act", ctx.Act);
            WriteNullableString(w, "room_type", ctx.RoomType);
            WriteNullableInt(w, "party_size", ctx.PartySize);
            w.WriteBoolean("tutor_on", ctx.TutorOn);
            w.WriteString("tutor_mode", ctx.TutorMode);
            w.WriteBoolean("shinigami_mode", ctx.ShinigamiMode);
            w.WriteString("brain_mode", ctx.BrainMode);
            w.WriteNumber("stroke_count", ctx.StrokeCount);
            w.WriteNumber("point_count", ctx.PointCount);
            w.WriteNumber("viewport_width", ctx.ViewportWidth);
            w.WriteNumber("viewport_height", ctx.ViewportHeight);
            w.WriteNumber("image_width", ctx.ImageWidth);
            w.WriteNumber("image_height", ctx.ImageHeight);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()) + "\n";
    }

    private static void WriteNullableString(Utf8JsonWriter w, string name, string? value)
    {
        if (value == null) w.WriteNull(name);
        else w.WriteString(name, value);
    }

    private static void WriteNullableInt(Utf8JsonWriter w, string name, int? value)
    {
        if (value.HasValue) w.WriteNumber(name, value.Value);
        else w.WriteNull(name);
    }

    /// <summary>Toast / log text after a successful save.</summary>
    public static string FormatSavedToast(int strokeCount) =>
        strokeCount > 0
            ? $"📸 Saved debug_shots/latest.png ({strokeCount} stroke{(strokeCount == 1 ? "" : "s")})"
            : "📸 Saved debug_shots/latest.png";
}
#endif
