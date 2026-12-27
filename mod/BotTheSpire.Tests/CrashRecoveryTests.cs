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

public sealed class CrashRecoveryTests : IDisposable
{
    private readonly string _tempDir;

    public CrashRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "bts-crash-recovery-tests-" + Guid.NewGuid().ToString("N"));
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
    //  1. Dirty-Shutdown Sentinel & Preserving last_crash/ Across Restarts
    // ------------------------------------------------------------------

    [Fact]
    public void Sentinel_CleanShutdown_DeletesFileAndNeverTriggersDirtyDetection()
    {
        string dataDir = Path.Combine(_tempDir, "data");
        Directory.CreateDirectory(dataDir);

        var info = new SessionSentinelInfo
        {
            ModVersion = "0.4.0",
            Sts2Version = "v0.115.0",
            BuildFlavor = "workshop",
            StartedUtc = "2026-12-19T12:00:00.000Z",
            UpdatedUtc = "2026-12-19T12:05:00.000Z",
            Act = 1,
            Floor = 4,
            Screen = "CombatRoom",
        };
        Assert.True(CrashRecoveryHelper.WriteSessionSentinelAtomic(dataDir, info));
        Assert.True(File.Exists(Path.Combine(dataDir, CrashRecoveryHelper.SessionSentinelFileName)));

        Assert.True(CrashRecoveryHelper.DeleteSessionSentinel(dataDir));
        Assert.False(File.Exists(Path.Combine(dataDir, CrashRecoveryHelper.SessionSentinelFileName)));

        DirtyShutdownDetectionResult result = CrashRecoveryHelper.DetectAndFreezePreviousSession(
            dataDir,
            godotLogsDir: null,
            utcNow: new DateTime(2026, 12, 19, 12, 10, 0, DateTimeKind.Utc));
        Assert.False(result.Detected);
        Assert.False(Directory.Exists(Path.Combine(dataDir, CrashRecoveryHelper.LastCrashDirName)));
    }

    [Fact]
    public void Sentinel_DirtyShutdown_FreezesSnapshotAndSurvivesMultipleCleanRestarts()
    {
        string dataDir = Path.Combine(_tempDir, "data");
        string godotLogsDir = Path.Combine(_tempDir, "godot_logs");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(godotLogsDir);

        // Simulate Session 1 crashing mid-combat
        CrashRecoveryHelper.WriteSessionSentinelAtomic(dataDir, new SessionSentinelInfo
        {
            ModVersion = "0.4.0",
            Sts2Version = "v0.115.0",
            BuildFlavor = "standard",
            StartedUtc = "2026-12-19T10:00:00.000Z",
            UpdatedUtc = "2026-12-19T10:12:34.000Z",
            Act = 1,
            Floor = 4,
            Screen = "CombatRoom",
        });
        File.WriteAllText(Path.Combine(dataDir, BugReportBundleBuilder.EntryLog), "[ERROR] crashed session log\n");
        File.WriteAllText(Path.Combine(dataDir, BugReportBundleBuilder.EntrySreJsonl), "{\"ev\":\"error\",\"msg\":\"boom\"}\n");
        File.WriteAllText(Path.Combine(dataDir, CrashRecoveryHelper.LastCrashFileName), "CRASH_REPORT_SESSION_1\n");
        string rotatedOld = Path.Combine(godotLogsDir, "godot2026-12-19T09.00.00.log");
        string rotatedCrash = Path.Combine(godotLogsDir, "godot2026-12-19T10.12.34.log");
        File.WriteAllText(rotatedOld, "OLD_GODOT_LOG\n");
        File.WriteAllText(rotatedCrash, "CRASH_GODOT_LOG\n");
        File.SetLastWriteTimeUtc(rotatedOld, new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(rotatedCrash, new DateTime(2026, 12, 19, 10, 12, 34, DateTimeKind.Utc));
        File.WriteAllText(Path.Combine(godotLogsDir, "godot.log"), "NEW_SESSION_STARTUP_LOG\n");

        // Boot #2 (immediately after crash, BEFORE Log.Open overwrites logs)
        DirtyShutdownDetectionResult boot2 = CrashRecoveryHelper.DetectAndFreezePreviousSession(
            dataDir,
            godotLogsDir,
            new DateTime(2026, 12, 19, 10, 13, 0, DateTimeKind.Utc));
        Assert.True(boot2.Detected);
        Assert.NotNull(boot2.PreviousSession);
        Assert.Equal("0.4.0", boot2.PreviousSession!.ModVersion);
        Assert.Equal(1, boot2.PreviousSession.Act);
        Assert.Equal(4, boot2.PreviousSession.Floor);
        Assert.Equal("⚠ Slay the Spire 2 exited unexpectedly last session (v0.4.0 · A1 F4)", boot2.SummaryLine);

        string frozenDir = Path.Combine(dataDir, CrashRecoveryHelper.LastCrashDirName);
        Assert.Equal("[ERROR] crashed session log\n", File.ReadAllText(Path.Combine(frozenDir, CrashRecoveryHelper.FrozenPrevLogFileName)));
        Assert.Equal("{\"ev\":\"error\",\"msg\":\"boom\"}\n", File.ReadAllText(Path.Combine(frozenDir, CrashRecoveryHelper.FrozenSrePrevJsonlFileName)));
        Assert.Equal("CRASH_REPORT_SESSION_1\n", File.ReadAllText(Path.Combine(frozenDir, CrashRecoveryHelper.LastCrashFileName)));
        Assert.Equal("CRASH_GODOT_LOG\n", File.ReadAllText(Path.Combine(frozenDir, CrashRecoveryHelper.FrozenGodotPrevLogFileName)));

        // Overwrite live logs (simulating Boot #2 Log.Open) and shut down Boot #2 cleanly
        File.WriteAllText(Path.Combine(dataDir, BugReportBundleBuilder.EntryLog), "[INFO] boot2 clean\n");
        File.WriteAllText(Path.Combine(dataDir, BugReportBundleBuilder.EntrySreJsonl), "{\"ev\":\"session_start\"}\n");
        CrashRecoveryHelper.DeleteSessionSentinel(dataDir);

        // Boot #3 (clean restart — user restarted twice before exporting!)
        DirtyShutdownDetectionResult boot3 = CrashRecoveryHelper.DetectAndFreezePreviousSession(
            dataDir,
            godotLogsDir,
            new DateTime(2026, 12, 19, 10, 20, 0, DateTimeKind.Utc));
        Assert.False(boot3.Detected);

        // Frozen last_crash/ MUST remain completely intact!
        Assert.Equal("[ERROR] crashed session log\n", File.ReadAllText(Path.Combine(frozenDir, CrashRecoveryHelper.FrozenPrevLogFileName)));
        Assert.Equal("CRASH_GODOT_LOG\n", File.ReadAllText(Path.Combine(frozenDir, CrashRecoveryHelper.FrozenGodotPrevLogFileName)));
        SessionSentinelInfo? loaded = CrashRecoveryHelper.TryLoadFrozenSession(dataDir);
        Assert.NotNull(loaded);
        Assert.Equal(4, loaded!.Floor);
    }

    [Fact]
    public void Sentinel_NewDirtyShutdown_ReplacesStaleLastCrashTxt()
    {
        string dataDir = Path.Combine(_tempDir, "data");
        string frozenDir = Path.Combine(dataDir, CrashRecoveryHelper.LastCrashDirName);
        Directory.CreateDirectory(frozenDir);

        // Old unrelated crash left last_crash/last_crash.txt behind
        File.WriteAllText(Path.Combine(frozenDir, CrashRecoveryHelper.LastCrashFileName), "STALE_OLD_CRASH");
        // New hard crash had sentinel + log only (no last_crash.txt)
        File.WriteAllText(Path.Combine(dataDir, CrashRecoveryHelper.SessionSentinelFileName), "{corrupt truncated json");
        File.WriteAllText(Path.Combine(dataDir, BugReportBundleBuilder.EntryLog), "[INFO] new hard crash\n");

        DirtyShutdownDetectionResult res = CrashRecoveryHelper.DetectAndFreezePreviousSession(
            dataDir,
            godotLogsDir: null,
            new DateTime(2026, 12, 19, 11, 0, 0, DateTimeKind.Utc));
        Assert.True(res.Detected);
        Assert.Null(res.PreviousSession);
        Assert.Equal("⚠ Slay the Spire 2 exited unexpectedly last session", res.SummaryLine);
        Assert.False(File.Exists(Path.Combine(frozenDir, CrashRecoveryHelper.LastCrashFileName)));
        Assert.Equal("[INFO] new hard crash\n", File.ReadAllText(Path.Combine(frozenDir, CrashRecoveryHelper.FrozenPrevLogFileName)));
    }

    // ------------------------------------------------------------------
    //  2. Godot Logs Directory & Rotated Log Discovery
    // ------------------------------------------------------------------

    [Fact]
    public void ResolveGodotLogsDir_PrefersGodotUserDirAndHandlesOsFallbacks()
    {
        string customLogs = Path.Combine(_tempDir, "custom_godot", "logs");
        string macLogs = Path.Combine("/Users/alice", "Library", "Application Support", "SlayTheSpire2", "logs");
        string winLogs = Path.Combine(@"C:\Users\bob\AppData\Roaming", "SlayTheSpire2", "logs");
        string linuxLogs = Path.Combine("/home/carol", ".local", "share", "SlayTheSpire2", "logs");

        Assert.Equal(
            customLogs,
            CrashRecoveryHelper.ResolveGodotLogsDir(
                Path.Combine(_tempDir, "custom_godot"),
                osPlatform: "osx",
                userProfile: "/Users/alice",
                dirExists: p => string.Equals(p, customLogs, StringComparison.Ordinal)));

        Assert.Equal(
            macLogs,
            CrashRecoveryHelper.ResolveGodotLogsDir(
                godotUserDataDir: null,
                osPlatform: "osx",
                userProfile: "/Users/alice",
                dirExists: p => string.Equals(p, macLogs, StringComparison.Ordinal)));

        Assert.Equal(
            winLogs,
            CrashRecoveryHelper.ResolveGodotLogsDir(
                godotUserDataDir: null,
                osPlatform: "windows",
                userProfile: @"C:\Users\bob",
                appData: @"C:\Users\bob\AppData\Roaming",
                dirExists: p => string.Equals(p, winLogs, StringComparison.OrdinalIgnoreCase)));

        Assert.Equal(
            linuxLogs,
            CrashRecoveryHelper.ResolveGodotLogsDir(
                godotUserDataDir: null,
                osPlatform: "linux",
                userProfile: "/home/carol",
                xdgDataHome: "",
                dirExists: p => string.Equals(p, linuxLogs, StringComparison.Ordinal)));
    }

    [Fact]
    public void FindLatestRotatedGodotLog_SupportsTimestampAndUnderscoreFormats_IgnoresActiveGodotLog()
    {
        string logsDir = Path.Combine(_tempDir, "logs");
        Directory.CreateDirectory(logsDir);

        string active = Path.Combine(logsDir, "godot.log");
        string older = Path.Combine(logsDir, "godot_2026-12-18_22.00.00.log");
        string newer = Path.Combine(logsDir, "godot2026-12-19T10.12.32.log");
        string decoy = Path.Combine(logsDir, "other.log");

        File.WriteAllText(active, "active");
        File.WriteAllText(older, "older");
        File.WriteAllText(newer, "newer");
        File.WriteAllText(decoy, "decoy");

        File.SetLastWriteTimeUtc(active, new DateTime(2026, 12, 19, 10, 30, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(older, new DateTime(2026, 12, 18, 22, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(newer, new DateTime(2026, 12, 19, 10, 12, 32, DateTimeKind.Utc));

        Assert.Equal(newer, CrashRecoveryHelper.FindLatestRotatedGodotLog(logsDir));
    }

    // ------------------------------------------------------------------
    //  3. Formatting, Redaction & Safe Mode Summary
    // ------------------------------------------------------------------

    [Fact]
    public void Formatters_RecoveryBanner_SafeMode_BootError_And_CrashReport_RedactPaths()
    {
        Assert.Equal(
            "⚠ Slay the Spire 2 exited unexpectedly last session (v0.4.0)",
            CrashRecoveryHelper.FormatRecoveryBannerText(new SessionSentinelInfo { ModVersion = "0.4.0", Act = 0, Floor = 0, Screen = "MainMenu" }));

        var inner = new MissingMethodException("Missing Foo in /Users/andrew/steam/sts2.dll");
        var outer = new InvalidOperationException("Bootstrap failed with token Bearer secret123", inner);

        string shortSummary = CrashRecoveryHelper.FormatSafeModeSummary(outer);
        Assert.DoesNotContain("secret123", shortSummary);
        Assert.Contains("InvalidOperationException:", shortSummary);
        Assert.True(shortSummary.Length <= CrashRecoveryHelper.MaxSafeModeSummaryChars);

        string safeBanner = CrashRecoveryHelper.FormatSafeModeBannerText("0.4.0", "v0.115.0", shortSummary);
        Assert.StartsWith("⚠ BotTheSpire Safe Mode — failed to initialize (v0.4.0 on STS2 v0.115.0):", safeBanner);

        string bootErr = CrashRecoveryHelper.FormatBootErrorReport(
            new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc),
            "0.4.0",
            "v0.115.0",
            "workshop",
            "Init",
            outer);
        Assert.Contains("=== BotTheSpire Boot Error (Safe Mode Activated) ===", bootErr);
        Assert.Contains("Inner Exception #1", bootErr);
        Assert.DoesNotContain("andrew", bootErr);
        Assert.DoesNotContain("secret123", bootErr);

        var events = Enumerable.Range(1, 35)
            .Select(i => new BugReportEvent
            {
                Seq = i,
                TimestampUtc = "2026-12-19T12:00:00.000Z",
                Kind = "action_executed",
                Act = 1,
                Floor = i % 10,
                Room = "CombatRoom",
                Summary = $"ev-{i} /Users/bob/file",
            })
            .ToArray();

        string crashTxt = CrashRecoveryHelper.FormatUnhandledCrashReport(
            new DateTime(2026, 12, 19, 12, 0, 1, DateTimeKind.Utc),
            "0.4.0",
            "v0.115.0",
            "standard",
            "AppDomain.UnhandledException",
            isTerminating: true,
            exception: outer,
            recentEvents: events);
        Assert.Contains("is_terminating: true", crashTxt);
        Assert.Contains("#35 ", crashTxt);
        Assert.Contains("#6 ", crashTxt);
        Assert.DoesNotContain("#5 ", crashTxt);
        Assert.DoesNotContain("/Users/bob", crashTxt);
        Assert.Contains("/Users/[REDACTED]", crashTxt);
    }

    // ------------------------------------------------------------------
    //  4. BugReportBundleBuilder Bundling Prior-Session, Frozen & Godot Logs
    // ------------------------------------------------------------------

    [Fact]
    public void BundleBuilder_BundlesCrashLogs_FrozenSnapshot_AndGodotLogs_CappedAndRedacted()
    {
        string dataDir = Path.Combine(_tempDir, "data");
        string frozenDir = Path.Combine(dataDir, CrashRecoveryHelper.LastCrashDirName);
        string godotLogsDir = Path.Combine(_tempDir, "godot_logs");
        Directory.CreateDirectory(frozenDir);
        Directory.CreateDirectory(godotLogsDir);

        // Oversized previous log (> 512 KB) to prove truncation cap
        var bigPrevSb = new StringBuilder(620 * 1024);
        for (int i = 0; i < 6_200; i++)
        {
            bigPrevSb.Append("[11:00:00.000] [ERROR] prev-line-").Append(i)
                .Append(" /Users/alice/pad=").Append('x', 60).Append('\n');
        }
        File.WriteAllText(Path.Combine(dataDir, BugReportBundleBuilder.EntryPrevLog), bigPrevSb.ToString(), Encoding.UTF8);

        // Oversized previous SRE JSONL (> 512 KB)
        var bigSrePrevSb = new StringBuilder(620 * 1024);
        for (int i = 0; i < 5_000; i++)
        {
            bigSrePrevSb.Append("{\"seq\":").Append(i).Append(",\"ev\":\"perf\",\"p\":\"C:\\\\Users\\\\alice\\\\x\",\"pad\":\"")
                .Append('q', 60).Append("\"}\n");
        }
        File.WriteAllText(Path.Combine(dataDir, BugReportBundleBuilder.EntrySrePrevJsonl), bigSrePrevSb.ToString(), Encoding.UTF8);

        // Frozen crash snapshot + boot_error.txt
        File.WriteAllText(Path.Combine(frozenDir, CrashRecoveryHelper.SessionSentinelFileName), "{\"mod_version\":\"0.4.0\",\"act\":2,\"floor\":19,\"note\":\"/Users/alice/x\"}");
        File.WriteAllText(Path.Combine(frozenDir, CrashRecoveryHelper.FrozenPrevLogFileName), "[ERROR] frozen-bot-log /Users/alice/a\n");
        File.WriteAllText(Path.Combine(frozenDir, CrashRecoveryHelper.FrozenSrePrevJsonlFileName), "{\"ev\":\"crash\",\"path\":\"/home/bob/b\"}\n");
        File.WriteAllText(Path.Combine(frozenDir, CrashRecoveryHelper.LastCrashFileName), "FROZEN_LAST_CRASH /Users/alice/c\n");
        File.WriteAllText(Path.Combine(frozenDir, CrashRecoveryHelper.FrozenGodotPrevLogFileName), "ERROR: frozen-godot /Users/alice/d\n");
        File.WriteAllText(Path.Combine(dataDir, CrashRecoveryHelper.BootErrorFileName), "BOOT_ERROR /Users/alice/e\n");

        // Active + rotated Godot logs
        File.WriteAllText(Path.Combine(godotLogsDir, "godot.log"), "Godot active /Users/alice/g1\n");
        string rotated = Path.Combine(godotLogsDir, "godot2026-12-19T10.12.32.log");
        File.WriteAllText(rotated, "ERROR: Godot crash /Users/alice/g2\n");

        var inputs = new BugReportBundleInputs
        {
            EnvJson = """{"crash_recovery":{"dirty_shutdown_detected":true,"safe_mode":false}}""",
            FlightRecorderJson = """{"events":[]}""",
            ConfigRawJson = "{}",
            DataDir = dataDir,
            GodotLogsDir = godotLogsDir,
        };

        (byte[] zipBytes, int count, List<string> entries) = BugReportBundleBuilder.BuildZipBytes(inputs);
        Assert.Equal(count, entries.Count);

        using var ms = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        string[] expected =
        {
            BugReportBundleBuilder.EntryPrevLog,
            BugReportBundleBuilder.EntrySrePrevJsonl,
            BugReportBundleBuilder.EntryLastCrash,
            BugReportBundleBuilder.EntryBootError,
            BugReportBundleBuilder.EntryLastCrashSession,
            BugReportBundleBuilder.EntryLastCrashPrevLog,
            BugReportBundleBuilder.EntryLastCrashSrePrevJsonl,
            BugReportBundleBuilder.EntryLastCrashTxt,
            BugReportBundleBuilder.EntryLastCrashGodotPrevLog,
            BugReportBundleBuilder.EntryGodotLog,
            BugReportBundleBuilder.EntryGodotPrevLog,
        };
        foreach (string name in expected)
        {
            Assert.NotNull(zip.GetEntry(name));
        }

        // Verify size caps and redaction
        string prevLogOut = ReadZipText(zip, BugReportBundleBuilder.EntryPrevLog);
        Assert.True(Encoding.UTF8.GetByteCount(prevLogOut) <= BugReportBundleBuilder.MaxLogTailBytes);
        Assert.Contains("prev-line-6199", prevLogOut);
        Assert.DoesNotContain("/Users/alice", prevLogOut);

        string srePrevOut = ReadZipText(zip, BugReportBundleBuilder.EntrySrePrevJsonl);
        Assert.True(Encoding.UTF8.GetByteCount(srePrevOut) <= BugReportBundleBuilder.MaxSreTailBytes);
        string[] sreLines = srePrevOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("\"seq\":4999", sreLines[^1]);
        foreach (string line in sreLines)
        {
            using var _ = JsonDocument.Parse(line);
        }

        // last_crash.txt falls back cleanly to frozen last_crash/last_crash.txt when root file absent
        Assert.Contains("FROZEN_LAST_CRASH /Users/[REDACTED]/c", ReadZipText(zip, BugReportBundleBuilder.EntryLastCrash));
        Assert.Contains("BOOT_ERROR /Users/[REDACTED]/e", ReadZipText(zip, BugReportBundleBuilder.EntryBootError));
        Assert.Contains("frozen-bot-log /Users/[REDACTED]/a", ReadZipText(zip, BugReportBundleBuilder.EntryLastCrashPrevLog));
        Assert.Contains("/home/[REDACTED]/b", ReadZipText(zip, BugReportBundleBuilder.EntryLastCrashSrePrevJsonl));
        Assert.Contains("frozen-godot /Users/[REDACTED]/d", ReadZipText(zip, BugReportBundleBuilder.EntryLastCrashGodotPrevLog));
        Assert.Contains("Godot active /Users/[REDACTED]/g1", ReadZipText(zip, BugReportBundleBuilder.EntryGodotLog));
        Assert.Contains("Godot crash /Users/[REDACTED]/g2", ReadZipText(zip, BugReportBundleBuilder.EntryGodotPrevLog));
        using (JsonDocument.Parse(ReadZipText(zip, BugReportBundleBuilder.EntryLastCrashSession))) { }
    }

    private static string ReadZipText(ZipArchive zip, string name)
    {
        ZipArchiveEntry entry = zip.GetEntry(name)!;
        using Stream s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
