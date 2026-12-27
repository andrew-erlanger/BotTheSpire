using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using BotTheSpire.Telemetry;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class BugReportUploadAndBrandingTests
{
    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (File.Exists(Path.Combine(dir, "mod", "BotTheSpire", "src", "Ui", "BugReportModal.cs")))
            {
                return dir;
            }
            string? parent = Directory.GetParent(dir)?.FullName;
            if (parent == null) break;
            dir = parent;
        }
        throw new DirectoryNotFoundException($"Could not locate repo root from {AppContext.BaseDirectory}");
    }

    // ------------------------------------------------------------------
    //  1. Endpoint resolution & placeholder detection
    // ------------------------------------------------------------------

    [Fact]
    public void ResolveEndpointUrl_UsesOverrideWhenValidHttpsOrHttp_OtherwiseDefault()
    {
        Assert.Equal(BugReportUploadHelper.DefaultUploadEndpointUrl, BugReportUploadHelper.ResolveEndpointUrl(null));
        Assert.Equal(BugReportUploadHelper.DefaultUploadEndpointUrl, BugReportUploadHelper.ResolveEndpointUrl("   "));
        Assert.Equal(BugReportUploadHelper.DefaultUploadEndpointUrl, BugReportUploadHelper.ResolveEndpointUrl("ftp://evil.example/upload"));
        Assert.Equal(BugReportUploadHelper.DefaultUploadEndpointUrl, BugReportUploadHelper.ResolveEndpointUrl("not-a-url"));

        Assert.Equal(
            "https://ingest.example.com/v1/bug-report",
            BugReportUploadHelper.ResolveEndpointUrl("  https://ingest.example.com/v1/bug-report  "));
        Assert.Equal(
            "http://127.0.0.1:8080/v1/bug-report",
            BugReportUploadHelper.ResolveEndpointUrl("http://127.0.0.1:8080/v1/bug-report"));

        Assert.Equal("https://bts-bug-report-ingest-tvjzumdvka-uc.a.run.app/v1/bug-report", BugReportUploadHelper.DefaultUploadEndpointUrl);
        Assert.False(BugReportUploadHelper.IsPlaceholderEndpoint(BugReportUploadHelper.DefaultUploadEndpointUrl));
        Assert.True(BugReportUploadHelper.IsPlaceholderEndpoint("https://bts-bug-report-ingest.invalid/v1/bug-report"));
        Assert.True(BugReportUploadHelper.IsPlaceholderEndpoint("https://foo.invalid/v1/bug-report"));
        Assert.True(BugReportUploadHelper.IsPlaceholderEndpoint(""));
        Assert.False(BugReportUploadHelper.IsPlaceholderEndpoint("https://bts-ingest-abc.run.app/v1/bug-report"));
    }

    // ------------------------------------------------------------------
    //  2. SanitizeUserMessage — scrubbing & truncation
    // ------------------------------------------------------------------

    [Fact]
    public void SanitizeUserMessage_ScrubsSecretsAndPaths_AndTruncatesCleanly()
    {
        Assert.Equal("", BugReportUploadHelper.SanitizeUserMessage(null));
        Assert.Equal("", BugReportUploadHelper.SanitizeUserMessage("   \r\n\t  "));

        string dirty = "  Crashed clicking End Turn! Path /Users/andrew/secret/log.txt\r\nToken Bearer abc123DEF456 and sk-abcdefghijklmnop  ";
        string cleaned = BugReportUploadHelper.SanitizeUserMessage(dirty);
        Assert.DoesNotContain("andrew", cleaned);
        Assert.DoesNotContain("abc123DEF456", cleaned);
        Assert.DoesNotContain("sk-abcdefghijklmnop", cleaned);
        Assert.Contains("/Users/[REDACTED]/secret/log.txt", cleaned);
        Assert.Contains("Bearer [REDACTED]", cleaned);
        Assert.Contains("sk-[REDACTED]", cleaned);
        Assert.DoesNotContain("\r", cleaned);

        string longRaw = new string('A', 2500);
        string truncated = BugReportUploadHelper.SanitizeUserMessage(longRaw, maxChars: 2000);
        Assert.Equal(2000, truncated.Length);
    }

    // ------------------------------------------------------------------
    //  3. RFC 7578 Multipart Body Encoding
    // ------------------------------------------------------------------

    [Fact]
    public void BuildMultipartBody_ProducesValidRfc7578Payload_WithAllRequiredFields()
    {
        byte[] fakeZip = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0xFF, 0x00, 0xAA };
        string boundary = "----TestBoundary12345";

        byte[] body = BugReportUploadHelper.BuildMultipartBody(
            fakeZip,
            fileName: "../evil\"name/bug_report_20261219.zip",
            userMessage: "Clicked End Turn in /Users/alice/game with Bearer secret999",
            modVersion: "0.5.2",
            sts2Version: "v0.115.0",
            reportKind: "CRASH_RECOVERY",
            boundary: boundary);

        // Locate binary zip payload intact inside raw bytes
        Assert.True(IndexOfBytes(body, fakeZip) >= 0, "Multipart body must embed raw zip bytes intact");

        string text = Encoding.UTF8.GetString(body);
        Assert.Contains($"--{boundary}\r\nContent-Disposition: form-data; name=\"message\"\r\n\r\n", text);
        Assert.Contains("Clicked End Turn in /Users/[REDACTED]/game with Bearer [REDACTED]\r\n", text);
        Assert.DoesNotContain("alice", text);
        Assert.DoesNotContain("secret999", text);

        Assert.Contains($"name=\"mod_version\"\r\n\r\n0.5.2\r\n", text);
        Assert.Contains($"name=\"sts2_version\"\r\n\r\nv0.115.0\r\n", text);
        Assert.Contains($"name=\"report_kind\"\r\n\r\ncrash_recovery\r\n", text);
        Assert.Contains("Content-Disposition: form-data; name=\"file\"; filename=\"bug_report_20261219.zip\"\r\nContent-Type: application/zip\r\n\r\n", text);
        Assert.EndsWith($"\r\n--{boundary}--\r\n", text);
    }

    // ------------------------------------------------------------------
    //  4. Upload Response Parsing & Friendly HTTP Error Mapping
    // ------------------------------------------------------------------

    [Fact]
    public void TryParseUploadResponse_HandlesSuccessAndAllFailureModes()
    {
        Assert.True(BugReportUploadHelper.TryParseUploadResponse(
            201,
            """{"ok": true, "report_id": "BTS-7F9A2C"}""",
            out string id201,
            out string err201));
        Assert.Equal("BTS-7F9A2C", id201);
        Assert.Equal("", err201);

        Assert.True(BugReportUploadHelper.TryParseUploadResponse(
            200,
            """{"ok": true, "report_id": "BTS-112233"}""",
            out string id200,
            out _));
        Assert.Equal("BTS-112233", id200);

        Assert.False(BugReportUploadHelper.TryParseUploadResponse(
            200,
            """{"ok": false, "error": "bad zip"}""",
            out _,
            out string okFalseErr));
        Assert.Contains("bad zip", okFalseErr);

        Assert.Equal(10 * 1024 * 1024, BugReportUploadHelper.MaxUploadZipBytes);
        Assert.False(BugReportUploadHelper.TryParseUploadResponse(413, "", out _, out string err413));
        Assert.Contains("too large", err413, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("10 MB", err413, StringComparison.OrdinalIgnoreCase);

        Assert.False(BugReportUploadHelper.TryParseUploadResponse(429, "", out _, out string err429));
        Assert.Contains("Too many reports", err429, StringComparison.OrdinalIgnoreCase);

        Assert.False(BugReportUploadHelper.TryParseUploadResponse(503, "", out _, out string err503));
        Assert.Contains("503", err503);

        Assert.False(BugReportUploadHelper.TryParseUploadResponse(201, "{malformed json", out _, out string badJsonErr));
        Assert.Contains("Invalid JSON", badJsonErr);

        Assert.False(BugReportUploadHelper.TryParseUploadResponse(201, """{"ok": true}""", out _, out string missingIdErr));
        Assert.Contains("report_id", missingIdErr);

        Assert.False(BugReportUploadHelper.TryParseUploadResponse(0, "", out _, out string netErr));
        Assert.Contains("No network", netErr);

        Assert.False(BugReportUploadHelper.TryParseUploadResponse(400, """{"error":"Missing zip file"}""", out _, out string err400));
        Assert.Equal("Missing zip file", err400);

        Assert.Contains("timed out", BugReportUploadHelper.FormatGodotRequestResultError(13, 0, ""), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("resolve", BugReportUploadHelper.FormatGodotRequestResultError(3, 0, ""), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("too large", BugReportUploadHelper.FormatGodotRequestResultError(0, 413, ""), StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    //  5. BugReportBundleBuilder — user_message.txt inclusion/omission
    // ------------------------------------------------------------------

    [Fact]
    public void BundleBuilder_IncludesScrubbedUserMessageWhenNonEmpty_AndOmitsWhenBlank()
    {
        var withNote = new BugReportBundleInputs
        {
            EnvJson = """{"report_kind":"crash_recovery"}""",
            FlightRecorderJson = """{"events":[]}""",
            ConfigRawJson = "{}",
            UserMessage = "Freeze on shop screen! /Users/bob/Desktop/file Bearer topsecret123",
            ReportKind = "crash_recovery",
        };
        (byte[] zipWithNote, _, List<string> entriesWithNote) = BugReportBundleBuilder.BuildZipBytes(withNote);
        Assert.Contains(BugReportBundleBuilder.EntryUserMessage, entriesWithNote);
        using (var ms = new MemoryStream(zipWithNote))
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            ZipArchiveEntry? entry = zip.GetEntry(BugReportBundleBuilder.EntryUserMessage);
            Assert.NotNull(entry);
            using var sr = new StreamReader(entry!.Open(), Encoding.UTF8);
            string noteText = sr.ReadToEnd();
            Assert.Contains("Freeze on shop screen!", noteText);
            Assert.DoesNotContain("bob", noteText);
            Assert.DoesNotContain("topsecret123", noteText);
            Assert.Contains("/Users/[REDACTED]/Desktop/file", noteText);
            Assert.Contains("Bearer [REDACTED]", noteText);
        }

        var blankNote = new BugReportBundleInputs
        {
            EnvJson = "{}",
            FlightRecorderJson = "{}",
            ConfigRawJson = "{}",
            UserMessage = "   \n\t  ",
        };
        (byte[] zipBlank, _, List<string> entriesBlank) = BugReportBundleBuilder.BuildZipBytes(blankNote);
        Assert.DoesNotContain(BugReportBundleBuilder.EntryUserMessage, entriesBlank);
        using (var ms = new MemoryStream(zipBlank))
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            Assert.Null(zip.GetEntry(BugReportBundleBuilder.EntryUserMessage));
        }
    }

    // ------------------------------------------------------------------
    //  6. Unmistakable Community Mod Branding Invariants
    // ------------------------------------------------------------------

    [Fact]
    public void BrandingStrings_ExplicitlyIdentifyBotTheSpire_AndClarifyNotMegaCrit()
    {
        string recSub = BugReportUploadHelper.FormatRecoveryBannerSubtitle(
            new SessionSentinelInfo { ModVersion = "0.5.2", Act = 1, Floor = 4 });
        string recHeader = BugReportUploadHelper.FormatBannerBrandHeader(
            BugReportUploadHelper.BrandPillText,
            BugReportUploadHelper.CrashRecoveryTitle,
            recSub);

        Assert.Contains("BOT THE SPIRE", recHeader);
        Assert.Contains("COMMUNITY MOD", recHeader);
        Assert.Contains("BotTheSpire", recHeader);
        Assert.Contains("v0.5.2 · A1 F4", recSub);
        Assert.Contains("not Mega Crit", recSub, StringComparison.OrdinalIgnoreCase);

        string safeSub = BugReportUploadHelper.FormatSafeModeBannerSubtitle("MissingMethodException in /Users/alice/foo");
        string safeHeader = BugReportUploadHelper.FormatBannerBrandHeader(
            BugReportUploadHelper.SafeModeBrandPillText,
            BugReportUploadHelper.SafeModeTitle,
            safeSub);

        Assert.Contains("BOT THE SPIRE", safeHeader);
        Assert.Contains("MOD SAFE MODE", safeHeader);
        Assert.Contains("BotTheSpire", safeHeader);
        Assert.Contains("not Mega Crit", safeSub, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice", safeSub);

        Assert.Contains("BotTheSpire", BugReportUploadHelper.BugModalTitle);
        Assert.Contains("not Mega Crit", BugReportUploadHelper.BugModalSubtitle, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Never sent automatically", BugReportUploadHelper.BugModalPrivacyNotice);
        Assert.Contains("Never sent automatically", BugReportUploadHelper.SafeModePrivacyNotice);

        Assert.Equal(
            "Mod v0.5.2 (712e453) · STS2 v0.115.0 · Crash Recovery",
            BugReportUploadHelper.FormatBugModalVersionStamp("0.5.2", "712e453", "v0.115.0", "crash_recovery"));
        Assert.Equal(
            "Mod v0.5.2 · STS2 v0.115.0 · Safe Mode Boot Error",
            BugReportUploadHelper.FormatBugModalVersionStamp("v0.5.2", "", "v0.115.0", "safe_mode"));
    }

    [Fact]
    public void BugReportModal_And_SafeModeBanner_AreWorkshopSafeAndPureGodotSafe()
    {
        string root = FindRepoRoot();
        string modalSrc = File.ReadAllText(Path.Combine(root, "mod", "BotTheSpire", "src", "Ui", "BugReportModal.cs"));
        string helperSrc = File.ReadAllText(Path.Combine(root, "mod", "BotTheSpire", "src", "Telemetry", "BugReportUploadHelper.Pure.cs"));
        string trackerSrc = File.ReadAllText(Path.Combine(root, "mod", "BotTheSpire", "src", "Telemetry", "CrashSessionTracker.cs"));

        // Zero banned .NET networking / process APIs in code (ignoring XML doc comments)
        foreach (string src in new[] { modalSrc, helperSrc })
        {
            string codeOnly = StripSingleLineComments(src);
            Assert.DoesNotContain("System.Net.Http", codeOnly);
            Assert.DoesNotContain("System.Net.Sockets", codeOnly);
            Assert.DoesNotContain("WebClient", codeOnly);
            Assert.DoesNotContain("Process.Start", codeOnly);
        }

        // BugReportModal uses Godot.HttpRequest and NEVER touches MegaCrit.*
        Assert.Contains("HttpRequest", modalSrc);
        Assert.Contains("RequestRaw(", modalSrc);
        Assert.DoesNotContain("using MegaCrit.", modalSrc);

        // Safe Mode banner builder stays pure Godot and uses unmistakable branding
        Assert.Contains("BugReportUploadHelper.SafeModeBrandPillText", trackerSrc);
        Assert.Contains("BugReportUploadHelper.BrandPillText", trackerSrc);
        Assert.Contains("🐞 Report to BotTheSpire...", trackerSrc);
        Assert.Contains("🐞 Send / Export Mod Crash", trackerSrc);
        Assert.Contains("BugReportExporter.RevealButtonLabel", trackerSrc);

        // Workshop Rule 2 guard: RevealBugReportFolder / OpenExportFolder must use clipboard copy under WORKSHOP_BUILD.
        string rendererSrc = File.ReadAllText(Path.Combine(root, "mod", "BotTheSpire", "src", "Ui", "FumbleCardRenderer.cs"));
        string exporterText = File.ReadAllText(Path.Combine(root, "mod", "BotTheSpire", "src", "Telemetry", "BugReportExporter.cs"));
        Assert.Contains("#if WORKSHOP_BUILD", exporterText);
        Assert.Contains("DisplayServer.ClipboardSet(dir);", exporterText);
        Assert.Contains("public const string RevealButtonLabel = \"📂 Open Mod Logs\";", exporterText);
        Assert.Contains("#if WORKSHOP_BUILD", rendererSrc);
        Assert.Contains("DisplayServer.ClipboardSet(dir);", rendererSrc);

        // No Desktop litter on Cloud Send Report; Desktop copy on Save Local Only or upload failure fallback
        Assert.Contains("ExportLocalZip(note, copyToDesktop: false)", modalSrc);
        Assert.Contains("ExportLocalZip(note, copyToDesktop: true)", modalSrc);
        Assert.Contains("EnsureDesktopFallbackCopy()", modalSrc);

        // Retina screenshot downscale wired in BugReportExporter.EncodeImageToPng (via CaptureViewportRawImage split)
        string exporterSrc = File.ReadAllText(Path.Combine(root, "mod", "BotTheSpire", "src", "Telemetry", "BugReportExporter.cs"));
        Assert.Contains("CaptureViewportRawImage()", exporterSrc);
        Assert.Contains("EncodeImageToPng(", exporterSrc);
        Assert.Contains("ComputeDownscaledDimensions(", exporterSrc);
        Assert.Contains("Image.Interpolation.Bilinear", exporterSrc);

        // #132 UX v2: instant preparing state, explicit Cancel button registered as bug_report.cancel,
        // staged zip cleanup on cancel, and persistent submitted_bug_reports.json history section.
        Assert.Contains("Preparing bug report snapshot...", modalSrc);
        Assert.Contains("Task.Run(() => BugReportExporter.EncodeImageToPng(", modalSrc);
        Assert.Contains("bug_report.cancel", modalSrc);
        Assert.Contains("CleanupStagedFilesOnCancel(", modalSrc);
        Assert.Contains("BugReportHistoryHelper.AppendRecord(", modalSrc);
        Assert.Contains("Recent Submitted Reports", modalSrc);
        Assert.Contains("Copy ID", modalSrc);
    }

    // ------------------------------------------------------------------
    //  8. #132: Persistent Recent Reports History & Cancel Cleanup
    // ------------------------------------------------------------------

    [Fact]
    public void BugReportHistoryHelper_LoadHistory_HandlesMissingBlankAndCorruptJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bts-history-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string missingPath = Path.Combine(tempDir, BugReportHistoryHelper.HistoryFileName);
            Assert.Empty(BugReportHistoryHelper.LoadHistory(missingPath));
            Assert.Empty(BugReportHistoryHelper.LoadHistory(null));
            Assert.Empty(BugReportHistoryHelper.LoadHistory("   "));

            string blankPath = Path.Combine(tempDir, "blank.json");
            File.WriteAllText(blankPath, "   \n\t  ");
            Assert.Empty(BugReportHistoryHelper.LoadHistory(blankPath));

            string corruptPath = Path.Combine(tempDir, "corrupt.json");
            File.WriteAllText(corruptPath, "{not-valid-json");
            Assert.Empty(BugReportHistoryHelper.LoadHistory(corruptPath));

            string wrongShapePath = Path.Combine(tempDir, "wrong.json");
            File.WriteAllText(wrongShapePath, """{"report_id":"BTS-111111"}""");
            Assert.Empty(BugReportHistoryHelper.LoadHistory(wrongShapePath));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BugReportHistoryHelper_AppendRecord_NewestFirstDedupesCapsAt15AndScrubsPii()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bts-history-append-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string path = BugReportHistoryHelper.ResolveHistoryPath(tempDir);
            Assert.EndsWith("submitted_bug_reports.json", path);

            for (int i = 1; i <= 18; i++)
            {
                BugReportHistoryHelper.AppendRecord(path, new SubmittedBugReportRecord
                {
                    ReportId = $"BTS-{i:000000}",
                    SubmittedUtc = $"2026-12-{Math.Min(28, i):00}T12:00:00Z",
                    ModVersion = "0.8.5",
                    Summary = i == 18
                        ? "Crash at /Users/andrew/secret/run.json with Bearer topsecret999 and extra trailing text beyond sixty chars"
                        : $"Issue number {i}",
                    LocalZipPath = $"/tmp/bug_{i}.zip",
                });
            }

            List<SubmittedBugReportRecord> loaded = BugReportHistoryHelper.LoadHistory(path);
            Assert.Equal(15, loaded.Count);
            Assert.Equal("BTS-000018", loaded[0].ReportId);
            Assert.Equal("BTS-000004", loaded[14].ReportId);
            Assert.DoesNotContain("andrew", loaded[0].Summary);
            Assert.DoesNotContain("topsecret999", loaded[0].Summary);
            Assert.Contains("/Users/[REDACTED]/", loaded[0].Summary);
            Assert.True(loaded[0].Summary.Length <= BugReportHistoryHelper.MaxSummaryChars);
            Assert.EndsWith("…", loaded[0].Summary);

            // Re-appending an existing ReportId moves it to the front without duplicating
            BugReportHistoryHelper.AppendRecord(path, new SubmittedBugReportRecord
            {
                ReportId = "BTS-000010",
                SubmittedUtc = "2026-12-25T15:30:00Z",
                ModVersion = "0.8.5",
                Summary = "Resubmitted summary",
                LocalZipPath = "/tmp/bug_10.zip",
            });

            List<SubmittedBugReportRecord> deduped = BugReportHistoryHelper.LoadHistory(path);
            Assert.Equal(15, deduped.Count);
            Assert.Equal("BTS-000010", deduped[0].ReportId);
            Assert.Equal("Resubmitted summary", deduped[0].Summary);
            Assert.Equal(1, deduped.FindAll(r => r.ReportId == "BTS-000010").Count);

            // Zero leftover atomic temp file
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BugReportHistoryHelper_FormatHistoryLine_FormatsIdDateAndSummaryCleanly()
    {
        string withNote = BugReportHistoryHelper.FormatHistoryLine(new SubmittedBugReportRecord
        {
            ReportId = "BTS-7K3P9M",
            SubmittedUtc = "2026-12-25T18:45:00Z",
            Summary = "Freeze clicking End Turn",
        });
        Assert.Equal("BTS-7K3P9M · Dec 25 · \"Freeze clicking End Turn\"", withNote);

        string noNote = BugReportHistoryHelper.FormatHistoryLine(new SubmittedBugReportRecord
        {
            ReportId = "BTS-ABCDEF",
            SubmittedUtc = "2026-01-09T02:00:00Z",
            Summary = "   ",
        });
        Assert.Equal("BTS-ABCDEF · Jan 09 · (no note)", noNote);

        string badDate = BugReportHistoryHelper.FormatHistoryLine(new SubmittedBugReportRecord
        {
            ReportId = "BTS-999999",
            SubmittedUtc = "not-a-date",
            Summary = "Shop UI glitch",
        });
        Assert.Equal("BTS-999999 · \"Shop UI glitch\"", badDate);

        Assert.Equal("", BugReportHistoryHelper.FormatHistoryLine(null));
        Assert.Equal("", BugReportHistoryHelper.FormatHistoryLine(new SubmittedBugReportRecord { ReportId = " " }));
    }

    [Fact]
    public void CleanupStagedFilesOnCancel_DeletesUnsentFilesAndPreservesSavedOrSubmitted()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bts-cleanup-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string primary = Path.Combine(tempDir, "primary.zip");
            string desktop = Path.Combine(tempDir, "desktop.zip");
            File.WriteAllBytes(primary, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(desktop, new byte[] { 4, 5, 6 });

            // Explicitly saved locally -> PRESERVE both
            BugReportCleanupResult savedRes = BugReportHistoryHelper.CleanupStagedFilesOnCancel(
                primary, desktop, explicitlySavedLocally: true, uploadSucceeded: false);
            Assert.Equal(0, savedRes.DeletedCount);
            Assert.True(File.Exists(primary));
            Assert.True(File.Exists(desktop));

            // Upload succeeded -> PRESERVE both
            BugReportCleanupResult uploadedRes = BugReportHistoryHelper.CleanupStagedFilesOnCancel(
                primary, desktop, explicitlySavedLocally: false, uploadSucceeded: true);
            Assert.Equal(0, uploadedRes.DeletedCount);
            Assert.True(File.Exists(primary));
            Assert.True(File.Exists(desktop));

            // Cancelled before send succeeded and without Save Locally -> DELETE both (no orphan files!)
            BugReportCleanupResult cancelRes = BugReportHistoryHelper.CleanupStagedFilesOnCancel(
                primary, desktop, explicitlySavedLocally: false, uploadSucceeded: false);
            Assert.Equal(2, cancelRes.DeletedCount);
            Assert.False(File.Exists(primary));
            Assert.False(File.Exists(desktop));

            // Idempotent when files already deleted or null
            BugReportCleanupResult noopRes = BugReportHistoryHelper.CleanupStagedFilesOnCancel(
                primary, null, explicitlySavedLocally: false, uploadSucceeded: false);
            Assert.Equal(0, noopRes.DeletedCount);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ------------------------------------------------------------------
    //  7. v0.8.3: Retina Screenshot Downscale & copyToDesktop Behavior
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(3270, 2044, 1920, 1200)]
    [InlineData(3840, 2160, 1920, 1080)]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(1280, 720, 1280, 720)]
    [InlineData(0, 1080, 0, 1080)]
    [InlineData(1920, 0, 1920, 0)]
    public void ComputeDownscaledDimensions_DownscalesRetinaProportionally_Leaves1080pUnchanged(
        int inW,
        int inH,
        int expectedW,
        int expectedH)
    {
        (int w, int h) = BugReportExporter.ComputeDownscaledDimensions(inW, inH);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
    }

    [Fact]
    public void ResolveDesktopCopyPaths_RespectsCopyToDesktopFlagAndSupportsFallbackCopy()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "bts-desktop-copy-test-" + Guid.NewGuid().ToString("N"));
        string bugReportsDir = Path.Combine(tempRoot, "bug_reports");
        string fakeDesktopDir = Path.Combine(tempRoot, "Desktop");
        Directory.CreateDirectory(bugReportsDir);
        Directory.CreateDirectory(fakeDesktopDir);

        try
        {
            string primaryZip = Path.Combine(bugReportsDir, "bug_report_20261224_120000.zip");
            File.WriteAllBytes(primaryZip, new byte[] { 0x50, 0x4B, 0x03, 0x04 });

            // Send Report path: copyToDesktop: false -> ZERO Desktop file created
            (string desktopSkipped, string clipSkipped) = BugReportExporter.ResolveDesktopCopyPaths(
                primaryZip,
                copyToDesktop: false,
                desktopDir: fakeDesktopDir);
            Assert.Equal("", desktopSkipped);
            Assert.Equal(primaryZip, clipSkipped);
            Assert.Empty(Directory.GetFiles(fakeDesktopDir));

            // Save Zip Locally Only (or upload-failure fallback): copyToDesktop: true -> copies to Desktop
            (string desktopCopied, string clipCopied) = BugReportExporter.ResolveDesktopCopyPaths(
                primaryZip,
                copyToDesktop: true,
                desktopDir: fakeDesktopDir);
            string expectedDesktop = Path.Combine(fakeDesktopDir, "bug_report_20261224_120000.zip");
            Assert.Equal(expectedDesktop, desktopCopied);
            Assert.Equal(expectedDesktop, clipCopied);
            Assert.True(File.Exists(expectedDesktop));
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static string StripSingleLineComments(string src)
    {
        var sb = new StringBuilder(src.Length);
        using var sr = new StringReader(src);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (line.TrimStart().StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match) return i;
        }
        return -1;
    }
}
