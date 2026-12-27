using System.Text.Json;
using BotTheSpire.Telemetry;
using Xunit;

namespace BotTheSpire.Tests;

[CollectionDefinition("BotSreTelemetry", DisableParallelization = true)]
public sealed class BotSreTelemetryCollection { }

[Collection("BotSreTelemetry")]
public sealed class BotSreTelemetryTests : IDisposable
{
    private readonly string _tempDir;

    public BotSreTelemetryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"bts_sre_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        BotSreTelemetry.Close();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Open_WritesValidJsonlAndRotatesPriorSessionToPrevFile()
    {
        BotSreTelemetry.Open(_tempDir);
        string firstSession = BotSreTelemetry.SessionId;
        BotSreTelemetry.RecordSessionStart("workshop", "0.115.0", "1.4.0", lowSpec: false, tutorEnabled: true, insanityLevel: 1);
        BotSreTelemetry.Close();

        string activePath = Path.Combine(_tempDir, "BotTheSpire.sre.jsonl");
        string prevPath = Path.Combine(_tempDir, "BotTheSpire.sre.prev.jsonl");
        Assert.True(File.Exists(activePath));
        Assert.False(File.Exists(prevPath));

        string firstContent = File.ReadAllText(activePath);
        Assert.Contains(firstSession, firstContent);

        // Re-open rotates previous active log to BotTheSpire.sre.prev.jsonl with a new session_id
        BotSreTelemetry.Open(_tempDir);
        string secondSession = BotSreTelemetry.SessionId;
        Assert.NotEqual(firstSession, secondSession);
        BotSreTelemetry.RecordModelLoad("spirenet", "ok", 142.567, "loaded 5 specialists");
        BotSreTelemetry.Close();

        Assert.True(File.Exists(prevPath));
        Assert.Equal(firstContent, File.ReadAllText(prevPath));

        string[] lines = File.ReadAllLines(activePath);
        Assert.Single(lines);
        using var doc = JsonDocument.Parse(lines[0]);
        var root = doc.RootElement;
        Assert.True(DateTime.TryParse(root.GetProperty("ts_utc").GetString(), out _));
        Assert.Equal(secondSession, root.GetProperty("session_id").GetString());
        Assert.Equal("model_load", root.GetProperty("ev").GetString());
        Assert.Equal(142.57, root.GetProperty("load_ms").GetDouble(), precision: 2);
    }

    [Fact]
    public void All12EventTypes_SerializeValidJsonWithExpectedFields()
    {
        BotSreTelemetry.Open(_tempDir);
        string sessionId = BotSreTelemetry.SessionId;

        BotSreTelemetry.RecordSessionStart("standard", "0.115.0", "1.4.0", lowSpec: true, tutorEnabled: true, insanityLevel: 2);
        BotSreTelemetry.RecordModelLoad("spiregpt", "ok", 312.345, new string('x', 300));
        BotSreTelemetry.RecordPerfSample("coop_4p", 4, 2, 19, "CombatRoom", 59.987, 16.666, 2.3456, 5.4321, 412.789, 128);
        BotSreTelemetry.RecordTutorEval("CardReward", cacheHit: false, 4.1234, "blunder", "shown");
        BotSreTelemetry.RecordTutorWhisper("Combat", "Blunder", visible: true);
        BotSreTelemetry.RecordAutopilotBadges("Combat", visible: true, badgeCount: 3, afkActive: true);
        BotSreTelemetry.RecordSketchCnn(2.4567, "duck", 0.91234f, "human_sketch");
        BotSreTelemetry.RecordMapStrokeBounds("bot_route", totalPts: 40, oobClampedPts: 3);
        BotSreTelemetry.RecordVoiceGen("spiregpt", "BANTER", 180.555, isSilent: false, isFallback: false, sanitizedTags: 2, jargonScrubbed: true);
        BotSreTelemetry.RecordBubbleRender("callout", sanitizedTags: 1, pwinScrubbed: true);
        BotSreTelemetry.RecordLifecycle("run_start", 4, new[] { "IRONCLAD", "SILENT", "DEFECT", "REGENT" }, 380.123, 64);
        BotSreTelemetry.RecordError("voice", "TimeoutException", new string('e', 400));

        BotSreTelemetry.Close();

        string activePath = Path.Combine(_tempDir, "BotTheSpire.sre.jsonl");
        string[] lines = File.ReadAllLines(activePath);
        Assert.Equal(12, lines.Length);

        var expectedEvents = new[]
        {
            "session_start", "model_load", "perf_sample", "tutor_eval",
            "tutor_whisper", "autopilot_badges", "sketch_cnn", "map_stroke_bounds",
            "voice_gen", "bubble_render", "lifecycle", "error",
        };

        for (int i = 0; i < expectedEvents.Length; i++)
        {
            using var doc = JsonDocument.Parse(lines[i]);
            var root = doc.RootElement;
            Assert.Equal(sessionId, root.GetProperty("session_id").GetString());
            Assert.Equal(expectedEvents[i], root.GetProperty("ev").GetString());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("ts_utc").GetString()));
        }

        // Verify key payload fields & truncation invariants
        using (var d = JsonDocument.Parse(lines[1]))
            Assert.Equal(200, d.RootElement.GetProperty("detail").GetString()!.Length);

        using (var d = JsonDocument.Parse(lines[2]))
        {
            Assert.Equal("coop_4p", d.RootElement.GetProperty("mode").GetString());
            Assert.Equal(4, d.RootElement.GetProperty("party_size").GetInt32());
            Assert.Equal(128, d.RootElement.GetProperty("canvas_nodes").GetInt32());
        }

        using (var d = JsonDocument.Parse(lines[10]))
        {
            var classes = d.RootElement.GetProperty("classes");
            Assert.Equal(JsonValueKind.Array, classes.ValueKind);
            Assert.Equal(4, classes.GetArrayLength());
            Assert.Equal("IRONCLAD", classes[0].GetString());
        }

        using (var d = JsonDocument.Parse(lines[11]))
            Assert.Equal(280, d.RootElement.GetProperty("message").GetString()!.Length);
    }

    [Fact]
    public void NonFiniteNumbers_AreSanitizedToValidJson()
    {
        BotSreTelemetry.Open(_tempDir);
        BotSreTelemetry.RecordSketchCnn(double.NaN, "star", float.PositiveInfinity, "human_sketch");
        BotSreTelemetry.RecordPerfSample("solo_1p", 1, 1, 1, "Combat", double.PositiveInfinity, double.NegativeInfinity, double.NaN, double.NaN, double.NaN, 0);
        BotSreTelemetry.Close();

        string[] lines = File.ReadAllLines(Path.Combine(_tempDir, "BotTheSpire.sre.jsonl"));
        Assert.Equal(2, lines.Length);
        foreach (string line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        }
    }

    [Fact]
    public void GetSnapshot_TracksAndResetsAllCountersAccurately()
    {
        BotSreTelemetry.Open(_tempDir);

        var initial = BotSreTelemetry.GetSnapshot();
        Assert.Equal(0, initial.ErrorCount);
        Assert.Equal(0, initial.RawTagLeaksSanitized);
        Assert.Equal(0, initial.PwinJargonScrubbed);
        Assert.Equal(0, initial.MapOobStrokesClamped);
        Assert.Equal(0, initial.TutorSurfacesEvaluated);
        Assert.Equal(0, initial.TutorWhisperShownCount);
        Assert.Equal(0, initial.AutopilotBadgesShownCount);
        Assert.Equal(0, initial.AutopilotBadgesClearedCount);
        Assert.Equal(0, initial.VoiceFallbackCount);
        Assert.Equal(0, initial.SketchCnnInferCount);
        Assert.Equal(0.0, initial.SketchCnnMaxMs);
        Assert.Equal(0, initial.LastCanvasNodeCount);

        BotSreTelemetry.RecordError("brain", "IOException", "disk full");
        BotSreTelemetry.RecordError("ui", "Exception", "oops");
        BotSreTelemetry.RecordTutorEval("Combat", false, 1.2, "ok", "shown");
        BotSreTelemetry.RecordTutorWhisper("Combat", "GmPick", visible: true);
        BotSreTelemetry.RecordTutorWhisper("Combat", "None", visible: false);
        BotSreTelemetry.RecordAutopilotBadges("Combat", visible: true, badgeCount: 4, afkActive: true);
        BotSreTelemetry.RecordAutopilotBadges("Combat", visible: false, badgeCount: 0, afkActive: false);
        BotSreTelemetry.RecordSketchCnn(1.5, "duck", 0.8f, "human_sketch");
        BotSreTelemetry.RecordSketchCnn(4.25, "star", 0.9f, "human_sketch");
        BotSreTelemetry.RecordSketchCnn(2.1, "cat", 0.7f, "human_sketch");
        BotSreTelemetry.RecordMapStrokeBounds("bot_route", 20, 5);
        BotSreTelemetry.RecordVoiceGen("banter_fallback", "BANTER", 12.0, false, isFallback: true, sanitizedTags: 2, jargonScrubbed: true);
        BotSreTelemetry.RecordBubbleRender("callout", sanitizedTags: 3, pwinScrubbed: true);
        BotSreTelemetry.RecordPerfSample("solo_1p", 1, 1, 5, "Map", 60, 16, 1, 2, 200, 77);

        var snap = BotSreTelemetry.GetSnapshot();
        Assert.Equal(2, snap.ErrorCount);
        Assert.Equal(5, snap.RawTagLeaksSanitized);
        Assert.Equal(2, snap.PwinJargonScrubbed);
        Assert.Equal(5, snap.MapOobStrokesClamped);
        Assert.Equal(1, snap.TutorSurfacesEvaluated);
        Assert.Equal(1, snap.TutorWhisperShownCount);
        Assert.Equal(1, snap.AutopilotBadgesShownCount);
        Assert.Equal(1, snap.AutopilotBadgesClearedCount);
        Assert.Equal(1, snap.VoiceFallbackCount);
        Assert.Equal(3, snap.SketchCnnInferCount);
        Assert.Equal(4.25, snap.SketchCnnMaxMs, precision: 3);
        Assert.Equal(77, snap.LastCanvasNodeCount);

        BotSreTelemetry.ResetCountersForTest();
        var afterReset = BotSreTelemetry.GetSnapshot();
        Assert.Equal(0, afterReset.ErrorCount);
        Assert.Equal(0, afterReset.RawTagLeaksSanitized);
        Assert.Equal(0, afterReset.SketchCnnInferCount);
        Assert.Equal(0.0, afterReset.SketchCnnMaxMs);
        Assert.Equal(0, afterReset.LastCanvasNodeCount);
    }

    [Fact]
    public void InvalidOrUnwritablePath_NeverThrows()
    {
        // Create a regular file and attempt to open telemetry treating that file as a directory
        string blockerFile = Path.Combine(_tempDir, "not_a_dir");
        File.WriteAllText(blockerFile, "blocker");

        var ex1 = Record.Exception(() => BotSreTelemetry.Open(Path.Combine(blockerFile, "sub")));
        var ex2 = Record.Exception(() => BotSreTelemetry.Open("\0invalid"));
        var ex3 = Record.Exception(() => BotSreTelemetry.RecordError("test", "TestEx", "no-op when closed"));
        var ex4 = Record.Exception(() => BotSreTelemetry.RecordPerfSample("solo", 1, 1, 1, "None", 60, 16, 1, 2, 100, 0));

        Assert.Null(ex1);
        Assert.Null(ex2);
        Assert.Null(ex3);
        Assert.Null(ex4);
    }
}
