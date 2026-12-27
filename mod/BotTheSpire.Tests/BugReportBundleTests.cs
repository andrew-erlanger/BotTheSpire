using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using BotTheSpire.Telemetry;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class BugReportBundleTests : IDisposable
{
    private readonly string _tempDir;

    public BugReportBundleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "bts-bugreport-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    // ------------------------------------------------------------------
    //  1. Ring Buffer Capacity, Wrap-Around & Ordering
    // ------------------------------------------------------------------

    [Fact]
    public void RingBuffer_CapsAt256_WrapsAround_PreservesOldestToNewestOrder()
    {
        var buf = new FlightRecorderBuffer();
        Assert.Equal(256, buf.Capacity);

        for (int i = 1; i <= 300; i++)
        {
            buf.Record(
                BugReportEventKinds.ActionExecuted,
                $"act-{i}",
                act: 1,
                floor: i % 17,
                room: "CombatRoom",
                seat: i % 4,
                uptimeMs: i * 100L);
        }

        Assert.Equal(256, buf.EventCount);
        BugReportEvent[] snap = buf.GetEventsSnapshot();
        Assert.Equal(256, snap.Length);
        Assert.Equal(45L, snap[0].Seq);
        Assert.Equal("act-45", snap[0].Summary);
        Assert.Equal(300L, snap[255].Seq);
        Assert.Equal("act-300", snap[255].Summary);

        for (int i = 1; i < snap.Length; i++)
        {
            Assert.Equal(snap[i - 1].Seq + 1, snap[i].Seq);
        }
    }

    [Fact]
    public void RingBuffer_DedicatedExceptionAndDeadlockRings_SurviveNoisyEvents()
    {
        var buf = new FlightRecorderBuffer();
        buf.RecordException("frame_tick", "NullReferenceException", "boom", site: "Foo.Bar", stackTrace: "at Foo.Bar()");
        buf.RecordDeadlockAlert(new BugReportDeadlockAlert
        {
            StalledMs = 17_500,
            Reason = "all_players_ready_stuck",
            Act = 2,
            Floor = 21,
            Room = "CombatRoom",
            Round = 4,
            Phase = "NotPlayPhase",
            Screen = "Combat",
            ProgressSignature = "sig-1",
            DiagnosticSnapshot = "ready=[S0,S1]",
        });

        for (int i = 0; i < 320; i++)
        {
            buf.Record(BugReportEventKinds.PerfSpike, $"tick={20 + i}ms", act: 2, floor: 21, room: "CombatRoom");
        }

        Assert.Equal(256, buf.EventCount);
        Assert.Equal(1, buf.ExceptionCount);
        Assert.Equal(1, buf.DeadlockCount);

        string json = buf.BuildJson(BugReportRedactor.ScrubText);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal(256, doc.RootElement.GetProperty("event_count").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("exception_count").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("deadlock_alert_count").GetInt32());
        Assert.Equal("NullReferenceException", doc.RootElement.GetProperty("exceptions")[0].GetProperty("exception_type").GetString());
        Assert.Equal("all_players_ready_stuck", doc.RootElement.GetProperty("deadlock_alerts")[0].GetProperty("reason").GetString());
    }

    [Fact]
    public void RingBuffer_TruncatesOversizedStringsAndScrubsOnJsonBuild()
    {
        var buf = new FlightRecorderBuffer(capacity: 8);
        string huge = new string('x', 500) + "/Users/alice/secret";
        buf.Record(BugReportEventKinds.ChoicePrompt, huge, detail: new string('d', 2000));
        buf.Record(BugReportEventKinds.TutorEval, "Path=/Users/bob/Library/Application Support/BotTheSpire");

        BugReportEvent[] snap = buf.GetEventsSnapshot();
        Assert.Equal(FlightRecorderBuffer.MaxSummaryChars, snap[0].Summary.Length);
        Assert.Equal(FlightRecorderBuffer.MaxDetailChars, snap[0].Detail.Length);

        string json = buf.BuildJson(BugReportRedactor.ScrubText);
        Assert.DoesNotContain("/Users/bob", json);
        Assert.Contains("/Users/[REDACTED]", json);
    }

    // ------------------------------------------------------------------
    //  2. Deadlock Watchdog State Machine
    // ------------------------------------------------------------------

    private static DeadlockProbeState MakeProbe(
        long nowMs,
        bool inRun = true,
        bool inCombat = true,
        bool allReady = false,
        bool pendingChoice = false,
        bool execRunning = false,
        bool queueNonEmpty = false,
        string sig = "A1F1|R1|hp=80",
        string diag = "diag") => new DeadlockProbeState
    {
        NowMs = nowMs,
        InActiveRun = inRun,
        InCombat = inCombat,
        AllPlayersReadyOrEndTurnPressed = allReady,
        HasPendingPlayerChoice = pendingChoice,
        ActionExecutorRunning = execRunning,
        ActionQueueNonEmpty = queueNonEmpty,
        Act = 1,
        Floor = 1,
        Room = "CombatRoom",
        Round = 1,
        Phase = allReady ? "NotPlayPhase" : "PlayPhase",
        Screen = "Combat",
        ProgressSignature = sig,
        DiagnosticSnapshot = diag,
    };

    [Fact]
    public void Watchdog_NormalHumanThinking_NeverAlerts()
    {
        var wd = new BugReportDeadlockWatchdog(stallThresholdMs: 15_000, repeatCooldownMs: 30_000);
        for (long t = 0; t <= 120_000; t += 1_000)
        {
            Assert.Null(wd.Observe(MakeProbe(t, allReady: false, pendingChoice: false, execRunning: false, queueNonEmpty: false)));
        }
        Assert.False(wd.IsSuspectStalled);
    }

    [Fact]
    public void Watchdog_AllPlayersReadyStalledOver15s_AlertsOnceThenRespectsCooldown()
    {
        var wd = new BugReportDeadlockWatchdog(stallThresholdMs: 15_000, repeatCooldownMs: 30_000);

        Assert.Null(wd.Observe(MakeProbe(1_000, allReady: true)));
        Assert.Null(wd.Observe(MakeProbe(15_999, allReady: true)));

        BugReportDeadlockAlert? alert = wd.Observe(MakeProbe(16_000, allReady: true, diag: "ready=[S0,S1]"));
        Assert.NotNull(alert);
        Assert.Equal("all_players_ready_stuck", alert!.Value.Reason);
        Assert.Equal(15_000L, alert.Value.StalledMs);
        Assert.Equal("ready=[S0,S1]", alert.Value.DiagnosticSnapshot);
        Assert.True(wd.IsSuspectStalled);

        // Cooldown suppresses spam before 30s
        Assert.Null(wd.Observe(MakeProbe(30_000, allReady: true)));
        Assert.Null(wd.Observe(MakeProbe(45_999, allReady: true)));

        // Re-alerts after 30s cooldown if still stuck
        BugReportDeadlockAlert? alert2 = wd.Observe(MakeProbe(46_000, allReady: true));
        Assert.NotNull(alert2);
        Assert.Equal(45_000L, alert2!.Value.StalledMs);
    }

    [Fact]
    public void Watchdog_ProgressSignatureChange_ResetsTimer()
    {
        var wd = new BugReportDeadlockWatchdog(stallThresholdMs: 15_000, repeatCooldownMs: 30_000);

        Assert.Null(wd.Observe(MakeProbe(0, allReady: true, sig: "A1F1|R1|hp=80")));
        Assert.Null(wd.Observe(MakeProbe(10_000, allReady: true, sig: "A1F1|R1|hp=80")));

        // Progress occurs at 12s (round advanced!)
        Assert.Null(wd.Observe(MakeProbe(12_000, allReady: true, sig: "A1F1|R2|hp=72")));
        // At 20s overall (only 8s since progress) -> MUST NOT alert
        Assert.Null(wd.Observe(MakeProbe(20_000, allReady: true, sig: "A1F1|R2|hp=72")));
        Assert.Null(wd.Observe(MakeProbe(26_999, allReady: true, sig: "A1F1|R2|hp=72")));

        // At 27s (15s since progress) -> alerts cleanly
        BugReportDeadlockAlert? alert = wd.Observe(MakeProbe(27_000, allReady: true, sig: "A1F1|R2|hp=72"));
        Assert.NotNull(alert);
        Assert.Equal(15_000L, alert!.Value.StalledMs);
    }

    [Fact]
    public void Watchdog_PendingPlayerChoiceAndLeaveRun_TransitionsCleanly()
    {
        var wd = new BugReportDeadlockWatchdog(stallThresholdMs: 15_000);

        Assert.Null(wd.Observe(MakeProbe(0, pendingChoice: true)));
        BugReportDeadlockAlert? alert = wd.Observe(MakeProbe(16_000, pendingChoice: true));
        Assert.NotNull(alert);
        Assert.Equal("pending_player_choice_stalled", alert!.Value.Reason);

        // Exiting the run resets watchdog completely
        Assert.Null(wd.Observe(MakeProbe(17_000, inRun: false, pendingChoice: false)));
        Assert.False(wd.IsSuspectStalled);
        Assert.Equal(0L, wd.CurrentStalledMs);
    }

    [Fact]
    public void Watchdog_NonMonotonicClock_ResetsSafelyWithoutNegativeStall()
    {
        var wd = new BugReportDeadlockWatchdog(stallThresholdMs: 15_000);
        Assert.Null(wd.Observe(MakeProbe(50_000, queueNonEmpty: true)));
        Assert.Null(wd.Observe(MakeProbe(10_000, queueNonEmpty: true)));
        Assert.Null(wd.Observe(MakeProbe(24_999, queueNonEmpty: true)));
        BugReportDeadlockAlert? alert = wd.Observe(MakeProbe(25_000, queueNonEmpty: true));
        Assert.NotNull(alert);
        Assert.Equal("action_queue_stalled", alert!.Value.Reason);
        Assert.Equal(15_000L, alert.Value.StalledMs);
    }

    // ------------------------------------------------------------------
    //  3. Config Redaction & Path/Secret Scrubbing
    // ------------------------------------------------------------------

    [Fact]
    public void ConfigRedactor_RedactsSecretsUrlsAndPaths_PreservesGameplaySettings()
    {
        string raw = """
        {
          "party_size": 4,
          "human_character": "IRONCLAD",
          "ai_characters": ["SILENT", "DEFECT", "NECROBINDER"],
          "ascension": 10,
          "brain_mode": "purecs",
          "tutor_what_if_mode": true,
          "tutor_play_mode": "Golf",
          "bot_insanity_level": 4,
          "personality_chaos": 2,
          "custom_voice_url": "https://alice:hunter2@llm.example.com/v1/chat?api_key=abc123&mode=fast",
          "custom_voice_model": "llama3.2:3b",
          "api_token": "sk-1234567890abcdefghij",
          "webhook_url": "https://hooks.example.com/xyz?token=supersecret",
          "note": "Saved at /Users/andrew/Library/Application Support/BotTheSpire/log.txt and /home/bob/run and C:\\Users\\carol\\AppData\\BotTheSpire\\cfg.json with Bearer my.jwt.token"
        }
        """;

        string redacted = BugReportRedactor.RedactConfigJson(raw);
        using JsonDocument doc = JsonDocument.Parse(redacted);
        JsonElement root = doc.RootElement;

        // Gameplay settings preserved intact
        Assert.Equal(4, root.GetProperty("party_size").GetInt32());
        Assert.Equal("IRONCLAD", root.GetProperty("human_character").GetString());
        Assert.Equal(10, root.GetProperty("ascension").GetInt32());
        Assert.Equal("purecs", root.GetProperty("brain_mode").GetString());
        Assert.True(root.GetProperty("tutor_what_if_mode").GetBoolean());
        Assert.Equal("Golf", root.GetProperty("tutor_play_mode").GetString());
        Assert.Equal(4, root.GetProperty("bot_insanity_level").GetInt32());
        Assert.Equal(2, root.GetProperty("personality_chaos").GetInt32());

        // Secrets & URLs scrubbed
        Assert.Equal("[REDACTED_URL]", root.GetProperty("custom_voice_url").GetString());
        Assert.Equal("[REDACTED]", root.GetProperty("api_token").GetString());
        Assert.Equal("[REDACTED]", root.GetProperty("webhook_url").GetString());
        Assert.DoesNotContain("hunter2", redacted);
        Assert.DoesNotContain("abc123", redacted);
        Assert.DoesNotContain("supersecret", redacted);
        Assert.DoesNotContain("sk-1234567890", redacted);
        Assert.DoesNotContain("my.jwt.token", redacted);

        // Local usernames scrubbed while preserving filenames
        string note = root.GetProperty("note").GetString()!;
        Assert.DoesNotContain("andrew", note, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bob", note, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("carol", note, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/Users/[REDACTED]/Library/Application Support/BotTheSpire/log.txt", note);
        Assert.Contains("/home/[REDACTED]/run", note);
        Assert.Contains(@"C:\Users\[REDACTED]\AppData\BotTheSpire\cfg.json", note);
    }

    [Fact]
    public void ConfigRedactor_KeepsEmptyCustomVoiceUrlEmpty_HandlesMalformedJson()
    {
        string emptyUrl = BugReportRedactor.RedactConfigJson("""{"custom_voice_url": "", "party_size": 2}""");
        using (JsonDocument doc = JsonDocument.Parse(emptyUrl))
        {
            Assert.Equal("", doc.RootElement.GetProperty("custom_voice_url").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("party_size").GetInt32());
        }

        string broken = BugReportRedactor.RedactConfigJson("NOT JSON Bearer secret999 /Users/alice/foo");
        using (JsonDocument doc = JsonDocument.Parse(broken))
        {
            Assert.True(doc.RootElement.GetProperty("_parse_error").GetBoolean());
            string raw = doc.RootElement.GetProperty("_raw_scrubbed").GetString()!;
            Assert.DoesNotContain("secret999", raw);
            Assert.DoesNotContain("alice", raw);
        }
    }

    // ------------------------------------------------------------------
    //  4. Full Zip Assembly, Log Tail Truncation & Round-Trip Unzip
    // ------------------------------------------------------------------

    [Fact]
    public void BundleBuilder_WritesValidZip_TruncatesLargeLogs_PreservesValidJsonl_RoundTrips()
    {
        string logPath = Path.Combine(_tempDir, BugReportBundleBuilder.EntryLog);
        string srePath = Path.Combine(_tempDir, BugReportBundleBuilder.EntrySreJsonl);
        string banterPath = Path.Combine(_tempDir, BugReportBundleBuilder.EntryBanterJsonl);
        string aiSavePath = Path.Combine(_tempDir, BugReportBundleBuilder.EntrySavedAiRun);
        string dojoSavePath = Path.Combine(_tempDir, BugReportBundleBuilder.EntrySavedDojoRun);

        // Generate > 600 KB log file (exceeds 512 KB cap)
        var logSb = new StringBuilder(650 * 1024);
        for (int i = 0; i < 6_500; i++)
        {
            logSb.Append("[12:00:00.000] [BotTheSpire] [INFO] line-").Append(i)
                .Append(" path=/Users/andrew/test pad=")
                .Append('a', 60)
                .Append('\n');
        }
        File.WriteAllText(logPath, logSb.ToString(), Encoding.UTF8);

        // Generate > 600 KB SRE JSONL file (exceeds 512 KB cap)
        var sreSb = new StringBuilder(650 * 1024);
        for (int i = 0; i < 5_000; i++)
        {
            sreSb.Append("{\"seq\":").Append(i)
                .Append(",\"ev\":\"perf_sample\",\"path\":\"C:\\\\Users\\\\andrew\\\\sts2\",\"pad\":\"")
                .Append('p', 60)
                .Append("\"}\n");
        }
        File.WriteAllText(srePath, sreSb.ToString(), Encoding.UTF8);

        // Generate > 300 KB banter JSONL file (exceeds 256 KB cap)
        var banterSb = new StringBuilder(320 * 1024);
        for (int i = 0; i < 2_500; i++)
        {
            banterSb.Append("{\"seq\":").Append(i)
                .Append(",\"ev\":\"utterance\",\"text\":\"")
                .Append('b', 80)
                .Append("\"}\n");
        }
        File.WriteAllText(banterPath, banterSb.ToString(), Encoding.UTF8);

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        File.WriteAllText(aiSavePath, """{"seed":"SEEDAI1","floor":5}""", utf8NoBom);
        File.WriteAllText(dojoSavePath, """{"seed":"SEEDDJ2","floor":3}""", utf8NoBom);

        byte[] fakePng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
        var inputs = new BugReportBundleInputs
        {
            EnvJson = """{"sts2_version":"v0.115.0","mod_version":"0.2.2","seed":"SEEDAI1","floor":5,"active_mode":"Co-op","note":"/Users/andrew/x"}""",
            FlightRecorderJson = """{"schema_version":1,"event_count":0,"exception_count":0,"deadlock_alert_count":0,"events":[],"exceptions":[],"deadlock_alerts":[]}""",
            ConfigRawJson = """{"party_size":4,"custom_voice_url":"https://user:pw@host/v1","ascension":3}""",
            ScreenshotPng = fakePng,
            DataDir = _tempDir,
        };

        string zipName = BugReportBundleBuilder.PlanZipFileName(new DateTime(2026, 12, 18, 23, 59, 58));
        Assert.Equal("bug_report_20261218_235958.zip", zipName);
        string zipPath = Path.Combine(_tempDir, "bug_reports", zipName);

        (int entryCount, long sizeBytes, List<string> entries) = BugReportBundleBuilder.WriteZipFile(zipPath, inputs);

        Assert.Equal(9, entryCount);
        Assert.True(sizeBytes > 0);
        Assert.True(File.Exists(zipPath));
        Assert.False(File.Exists(zipPath + ".tmp"));

        using ZipArchive zip = ZipFile.OpenRead(zipPath);
        string[] actualNames = zip.Entries.Select(e => e.FullName).ToArray();
        Assert.Contains(BugReportBundleBuilder.EntryEnvJson, actualNames);
        Assert.Contains(BugReportBundleBuilder.EntryFlightRecorderJson, actualNames);
        Assert.Contains(BugReportBundleBuilder.EntryConfigRedactedJson, actualNames);
        Assert.Contains(BugReportBundleBuilder.EntryScreenshotPng, actualNames);
        Assert.Contains(BugReportBundleBuilder.EntryLog, actualNames);
        Assert.Contains(BugReportBundleBuilder.EntrySreJsonl, actualNames);
        Assert.Contains(BugReportBundleBuilder.EntryBanterJsonl, actualNames);
        Assert.Contains(BugReportBundleBuilder.EntrySavedAiRun, actualNames);
        Assert.Contains(BugReportBundleBuilder.EntrySavedDojoRun, actualNames);

        // env.json scrubbed & valid
        string envOut = ReadZipText(zip, BugReportBundleBuilder.EntryEnvJson);
        Assert.DoesNotContain("/Users/andrew", envOut);
        using (JsonDocument.Parse(envOut)) { }

        // config.redacted.json scrubbed & valid
        string cfgOut = ReadZipText(zip, BugReportBundleBuilder.EntryConfigRedactedJson);
        Assert.DoesNotContain("pw@host", cfgOut);
        using (JsonDocument cfgDoc = JsonDocument.Parse(cfgOut))
        {
            Assert.Equal("[REDACTED_URL]", cfgDoc.RootElement.GetProperty("custom_voice_url").GetString());
            Assert.Equal(3, cfgDoc.RootElement.GetProperty("ascension").GetInt32());
        }

        // screenshot bytes preserved identically
        Assert.Equal(fakePng, ReadZipBytes(zip, BugReportBundleBuilder.EntryScreenshotPng));

        // BotTheSpire.log truncated cleanly & contains newest line, scrubbed username
        string logOut = ReadZipText(zip, BugReportBundleBuilder.EntryLog);
        Assert.True(Encoding.UTF8.GetByteCount(logOut) <= BugReportBundleBuilder.MaxLogTailBytes);
        Assert.StartsWith("[... truncated earlier", logOut);
        Assert.Contains("line-6499", logOut);
        Assert.DoesNotContain("/Users/andrew", logOut);

        // BotTheSpire.sre.jsonl truncated <= 512 KB, every single line is valid JSON, newest line present
        string sreOut = ReadZipText(zip, BugReportBundleBuilder.EntrySreJsonl);
        Assert.True(Encoding.UTF8.GetByteCount(sreOut) <= BugReportBundleBuilder.MaxSreTailBytes);
        string[] sreLines = sreOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(sreLines.Length > 100);
        Assert.Contains("\"seq\":4999", sreLines[^1]);
        Assert.DoesNotContain("andrew", sreOut);
        foreach (string line in sreLines)
        {
            using var _ = JsonDocument.Parse(line);
        }

        // BotTheSpire.banter.jsonl truncated <= 256 KB, every single line valid JSON, newest line present
        string banterOut = ReadZipText(zip, BugReportBundleBuilder.EntryBanterJsonl);
        Assert.True(Encoding.UTF8.GetByteCount(banterOut) <= BugReportBundleBuilder.MaxBanterTailBytes);
        string[] banterLines = banterOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("\"seq\":2499", banterLines[^1]);
        foreach (string line in banterLines)
        {
            using var _ = JsonDocument.Parse(line);
        }

        // Saved runs round-trip byte-for-byte
        Assert.Equal("""{"seed":"SEEDAI1","floor":5}""", ReadZipText(zip, BugReportBundleBuilder.EntrySavedAiRun));
        Assert.Equal("""{"seed":"SEEDDJ2","floor":3}""", ReadZipText(zip, BugReportBundleBuilder.EntrySavedDojoRun));
    }

    [Fact]
    public void BundleBuilder_OmitsMissingOptionalArtifactsCleanly()
    {
        var inputs = new BugReportBundleInputs
        {
            EnvJson = """{"sts2_version":"v0.114.0"}""",
            FlightRecorderJson = """{"events":[]}""",
            ConfigRawJson = "",
            ScreenshotPng = null,
            DataDir = Path.Combine(_tempDir, "nonexistent"),
        };

        (byte[] bytes, int count, List<string> entries) = BugReportBundleBuilder.BuildZipBytes(inputs);
        Assert.Equal(3, count);
        Assert.Equal(new[] { "env.json", "flight_recorder.json", "config.redacted.json" }, entries);

        using var ms = new MemoryStream(bytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.Equal(3, zip.Entries.Count);
        Assert.Equal("{}", ReadZipText(zip, "config.redacted.json"));
    }

    private static string ReadZipText(ZipArchive zip, string name) =>
        Encoding.UTF8.GetString(ReadZipBytes(zip, name));

    private static byte[] ReadZipBytes(ZipArchive zip, string name)
    {
        ZipArchiveEntry entry = zip.GetEntry(name)!;
        using Stream s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
