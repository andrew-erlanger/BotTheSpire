using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Workshop-safe pure-C# secret/path scrubber and config redactor for exported bug-report bundles.
/// Preserves gameplay settings while stripping <c>custom_voice_url</c>, auth tokens, URL credentials,
/// and local home-directory usernames.
/// </summary>
public static class BugReportRedactor
{
    private static readonly Regex UrlWithCredsRegex = new Regex(
        @"(?<scheme>https?|wss?)://(?<creds>[^/\s@""']+)@",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UrlQuerySecretRegex = new Regex(
        @"([?&](?:token|api_?key|key|secret|sig|signature|auth|password|pass|bearer|access_token)=)([^&\s""']+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BearerRegex = new Regex(
        @"\b(Bearer\s+)([A-Za-z0-9\-._~+/]+=*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SkTokenRegex = new Regex(
        @"\b(sk-[A-Za-z0-9\-_]{12,})\b",
        RegexOptions.Compiled);

    private static readonly Regex MacUsersPathRegex = new Regex(
        @"/Users/[^/\s""'<>\\]+",
        RegexOptions.Compiled);

    private static readonly Regex LinuxHomePathRegex = new Regex(
        @"/home/[^/\s""'<>\\]+",
        RegexOptions.Compiled);

    // Match single backslash (raw text) and JSON-escaped double backslash separately so JSON remains valid.
    private static readonly Regex WinUsersEscapedPathRegex = new Regex(
        @"([A-Za-z]:)\\\\Users\\\\[^""\\/\s<>]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WinUsersRawPathRegex = new Regex(
        @"([A-Za-z]:)\\Users\\[^""\\/\s<>]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WinUsersForwardPathRegex = new Regex(
        @"([A-Za-z]:)/Users/[^""\\/\s<>]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] SensitiveKeySubstrings =
    {
        "token",
        "secret",
        "password",
        "passwd",
        "api_key",
        "apikey",
        "auth",
        "bearer",
        "webhook",
        "credential",
    };

    /// <summary>
    /// Redacts sensitive URLs, tokens, and local paths in arbitrary text or JSONL lines.
    /// Designed to avoid introducing unescaped quotes or backslashes so JSONL remains parseable.
    /// </summary>
    public static string ScrubText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = text;
        s = UrlWithCredsRegex.Replace(s, "${scheme}://[REDACTED]@");
        s = UrlQuerySecretRegex.Replace(s, "${1}[REDACTED]");
        s = BearerRegex.Replace(s, "${1}[REDACTED]");
        s = SkTokenRegex.Replace(s, "sk-[REDACTED]");
        s = MacUsersPathRegex.Replace(s, "/Users/[REDACTED]");
        s = LinuxHomePathRegex.Replace(s, "/home/[REDACTED]");
        s = WinUsersEscapedPathRegex.Replace(s, @"${1}\\Users\\[REDACTED]");
        s = WinUsersRawPathRegex.Replace(s, @"${1}\Users\[REDACTED]");
        s = WinUsersForwardPathRegex.Replace(s, "${1}/Users/[REDACTED]");
        return s;
    }

    /// <summary>
    /// Parses <c>BotTheSpire.config.json</c> and returns a pretty-printed redacted JSON document.
    /// Preserves all gameplay settings; strips <c>custom_voice_url</c> (when non-empty), credential
    /// keys, URL credentials/tokens, and local filesystem paths.
    /// </summary>
    public static string RedactConfigJson(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return "{}";
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            using var ms = new MemoryStream(Math.Max(256, rawJson.Length));
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                WriteRedactedElement(writer, propertyName: null, doc.RootElement);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch
        {
            // Fallback for malformed config files: still scrub secrets/paths and wrap safely in JSON.
            using var ms = new MemoryStream(256);
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteBoolean("_parse_error", true);
                writer.WriteString("_raw_scrubbed", ScrubText(rawJson));
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private static bool IsSensitiveKey(string name)
    {
        string lower = name.ToLowerInvariant();
        for (int i = 0; i < SensitiveKeySubstrings.Length; i++)
        {
            if (lower.Contains(SensitiveKeySubstrings[i], StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static void WriteRedactedElement(Utf8JsonWriter w, string? propertyName, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (JsonProperty prop in el.EnumerateObject())
                {
                    w.WritePropertyName(prop.Name);
                    if (string.Equals(prop.Name, "custom_voice_url", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : "";
                        w.WriteStringValue(string.IsNullOrWhiteSpace(val) ? "" : "[REDACTED_URL]");
                    }
                    else if (IsSensitiveKey(prop.Name) && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string val = prop.Value.GetString() ?? "";
                        w.WriteStringValue(string.IsNullOrEmpty(val) ? "" : "[REDACTED]");
                    }
                    else
                    {
                        WriteRedactedElement(w, prop.Name, prop.Value);
                    }
                }
                w.WriteEndObject();
                break;

            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (JsonElement item in el.EnumerateArray())
                {
                    WriteRedactedElement(w, propertyName, item);
                }
                w.WriteEndArray();
                break;

            case JsonValueKind.String:
                w.WriteStringValue(ScrubText(el.GetString()));
                break;

            default:
                el.WriteTo(w);
                break;
        }
    }
}

/// <summary>Inputs assembled into a self-contained Workshop-safe bug-report zip archive.</summary>
public sealed class BugReportBundleInputs
{
    public string EnvJson { get; init; } = "{}";
    public string FlightRecorderJson { get; init; } = "{}";
    public string ConfigRawJson { get; init; } = "{}";
    public byte[]? ScreenshotPng { get; init; }
    public string? DataDir { get; init; }
    public string? LogPath { get; init; }
    public string? PrevLogPath { get; init; }
    public string? SreJsonlPath { get; init; }
    public string? SrePrevJsonlPath { get; init; }
    public string? BanterJsonlPath { get; init; }
    public string? LastCrashPath { get; init; }
    public string? BootErrorPath { get; init; }
    public string? LastCrashDir { get; init; }
    public string? GodotLogsDir { get; init; }
    public string? GodotLogPath { get; init; }
    public string? GodotPrevLogPath { get; init; }
    public string? SavedAiRunPath { get; init; }
    public string? SavedDojoRunPath { get; init; }
    public string? UserMessage { get; init; }
    public string? ReportKind { get; init; }
}

/// <summary>
/// Builds self-contained, bounded-size SRE bug-report <c>.zip</c> archives using only pure managed
/// <see cref="ZipArchive"/> and <see cref="FileStream"/> APIs (100% Steam Workshop-safe).
/// </summary>
public static class BugReportBundleBuilder
{
    public const string BugReportsDirName = "bug_reports";
    public const int MaxLogTailBytes = 512 * 1024;
    public const int MaxSreTailBytes = 512 * 1024;
    public const int MaxBanterTailBytes = 256 * 1024;
    public const int MaxGodotLogTailBytes = 512 * 1024;
    public const int MaxCrashReportBytes = 128 * 1024;

    public const string EntryEnvJson = "env.json";
    public const string EntryFlightRecorderJson = "flight_recorder.json";
    public const string EntryConfigRedactedJson = "config.redacted.json";
    public const string EntryScreenshotPng = "screenshot.png";
    public const string EntryLog = "BotTheSpire.log";
    public const string EntryPrevLog = "BotTheSpire.prev.log";
    public const string EntrySreJsonl = "BotTheSpire.sre.jsonl";
    public const string EntrySrePrevJsonl = "BotTheSpire.sre.prev.jsonl";
    public const string EntryBanterJsonl = "BotTheSpire.banter.jsonl";
    public const string EntryLastCrash = "last_crash.txt";
    public const string EntryBootError = "boot_error.txt";
    public const string EntryLastCrashSession = "last_crash/session.active.json";
    public const string EntryLastCrashPrevLog = "last_crash/BotTheSpire.prev.log";
    public const string EntryLastCrashSrePrevJsonl = "last_crash/BotTheSpire.sre.prev.jsonl";
    public const string EntryLastCrashTxt = "last_crash/last_crash.txt";
    public const string EntryLastCrashBootError = "last_crash/boot_error.txt";
    public const string EntryLastCrashGodotPrevLog = "last_crash/godot.prev.log";
    public const string EntryGodotLog = "godot.log";
    public const string EntryGodotPrevLog = "godot.prev.log";
    public const string EntrySavedAiRun = "saved_ai_run.json";
    public const string EntrySavedDojoRun = "saved_dojo_run.json";
    public const string EntryUserMessage = "user_message.txt";

    public static string PlanZipFileName(DateTime timestamp) =>
        $"bug_report_{timestamp.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}.zip";

    /// <summary>
    /// Reads up to the last <paramref name="maxBytes"/> bytes of <paramref name="path"/> safely with
    /// shared read/write access (so actively appended logs never fail). Drops a truncated leading partial
    /// line when <paramref name="dropPartialFirstLine"/> is true.
    /// </summary>
    public static byte[] ReadTailBytes(string path, int maxBytes, bool dropPartialFirstLine, bool isPlainTextLog = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || maxBytes <= 0)
        {
            return Array.Empty<byte>();
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long len = fs.Length;
        if (len <= 0) return Array.Empty<byte>();

        bool truncated = len > maxBytes;
        int toRead = (int)Math.Min(len, maxBytes);
        if (truncated)
        {
            fs.Seek(len - toRead, SeekOrigin.Begin);
        }

        byte[] raw = new byte[toRead];
        int total = 0;
        while (total < toRead)
        {
            int n = fs.Read(raw, total, toRead - total);
            if (n <= 0) break;
            total += n;
        }
        if (total <= 0) return Array.Empty<byte>();

        int offset = 0;
        if (truncated && dropPartialFirstLine)
        {
            int nl = Array.IndexOf(raw, (byte)'\n', 0, total);
            if (nl >= 0 && nl + 1 < total)
            {
                offset = nl + 1;
            }
        }

        string text = Encoding.UTF8.GetString(raw, offset, total - offset);
        string scrubbed = BugReportRedactor.ScrubText(text);
        byte[] finalBytes = Encoding.UTF8.GetBytes(scrubbed);
        if (truncated && isPlainTextLog)
        {
            long dropped = len - toRead + offset;
            string header = $"[... truncated earlier {dropped} bytes ...]\n";
            byte[] headerBytes = Encoding.UTF8.GetBytes(header);
            int budget = Math.Max(0, maxBytes - headerBytes.Length);
            if (finalBytes.Length > budget)
            {
                int skip = TrimToLineBoundary(finalBytes, finalBytes.Length - budget);
                dropped += skip;
                header = $"[... truncated earlier {dropped} bytes ...]\n";
                headerBytes = Encoding.UTF8.GetBytes(header);
                budget = Math.Max(0, maxBytes - headerBytes.Length);
                skip = TrimToLineBoundary(finalBytes, finalBytes.Length - Math.Min(budget, finalBytes.Length));
                int keep = finalBytes.Length - skip;
                byte[] combined = new byte[headerBytes.Length + keep];
                Buffer.BlockCopy(headerBytes, 0, combined, 0, headerBytes.Length);
                Buffer.BlockCopy(finalBytes, skip, combined, headerBytes.Length, keep);
                return combined;
            }
            byte[] outBytes = new byte[headerBytes.Length + finalBytes.Length];
            Buffer.BlockCopy(headerBytes, 0, outBytes, 0, headerBytes.Length);
            Buffer.BlockCopy(finalBytes, 0, outBytes, headerBytes.Length, finalBytes.Length);
            return outBytes;
        }
        if (finalBytes.Length > maxBytes)
        {
            int skip = TrimToLineBoundary(finalBytes, finalBytes.Length - maxBytes);
            byte[] trimmed = new byte[finalBytes.Length - skip];
            Buffer.BlockCopy(finalBytes, skip, trimmed, 0, trimmed.Length);
            return trimmed;
        }
        return finalBytes;
    }

    private static int TrimToLineBoundary(byte[] data, int minSkip)
    {
        if (minSkip <= 0) return 0;
        if (minSkip >= data.Length) return data.Length;
        int nl = Array.IndexOf(data, (byte)'\n', minSkip);
        return nl >= 0 && nl + 1 < data.Length ? nl + 1 : minSkip;
    }

    public static (byte[] ZipBytes, int EntryCount, List<string> Entries) BuildZipBytes(BugReportBundleInputs inputs)
    {
        string dataDir = inputs.DataDir ?? "";
        string lastCrashDir = inputs.LastCrashDir
            ?? (string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, CrashRecoveryHelper.LastCrashDirName));

        string logPath = inputs.LogPath ?? (string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, EntryLog));
        string prevLogPath = inputs.PrevLogPath ?? (string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, EntryPrevLog));
        string srePath = inputs.SreJsonlPath ?? (string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, EntrySreJsonl));
        string srePrevPath = inputs.SrePrevJsonlPath ?? (string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, EntrySrePrevJsonl));
        string banterPath = inputs.BanterJsonlPath ?? (string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, EntryBanterJsonl));

        string lastCrashPath = inputs.LastCrashPath ?? "";
        if (string.IsNullOrEmpty(lastCrashPath))
        {
            string direct = string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, EntryLastCrash);
            string frozen = string.IsNullOrEmpty(lastCrashDir) ? "" : Path.Combine(lastCrashDir, EntryLastCrash);
            lastCrashPath = (!string.IsNullOrEmpty(direct) && File.Exists(direct)) ? direct : frozen;
        }

        string bootErrorPath = inputs.BootErrorPath ?? "";
        if (string.IsNullOrEmpty(bootErrorPath))
        {
            string direct = string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, EntryBootError);
            string frozen = string.IsNullOrEmpty(lastCrashDir) ? "" : Path.Combine(lastCrashDir, EntryBootError);
            bootErrorPath = (!string.IsNullOrEmpty(direct) && File.Exists(direct)) ? direct : frozen;
        }

        string godotLogsDir = inputs.GodotLogsDir ?? "";
        string godotLogPath = inputs.GodotLogPath
            ?? (string.IsNullOrEmpty(godotLogsDir) ? "" : Path.Combine(godotLogsDir, CrashRecoveryHelper.GodotLogFileName));
        string godotPrevLogPath = inputs.GodotPrevLogPath
            ?? (string.IsNullOrEmpty(godotLogsDir) ? "" : (CrashRecoveryHelper.FindLatestRotatedGodotLog(godotLogsDir) ?? ""));

        string aiSavePath = inputs.SavedAiRunPath ?? (string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, EntrySavedAiRun));
        string dojoSavePath = inputs.SavedDojoRunPath ?? (string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, EntrySavedDojoRun));

        var entries = new List<string>(21);
        using var ms = new MemoryStream(16 * 1024);
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteUtf8Entry(zip, EntryEnvJson, BugReportRedactor.ScrubText(inputs.EnvJson ?? "{}"), entries);
            WriteUtf8Entry(zip, EntryFlightRecorderJson, inputs.FlightRecorderJson ?? "{}", entries);
            WriteUtf8Entry(zip, EntryConfigRedactedJson, BugReportRedactor.RedactConfigJson(inputs.ConfigRawJson), entries);

            string cleanUserMessage = BugReportUploadHelper.SanitizeUserMessage(inputs.UserMessage);
            if (!string.IsNullOrEmpty(cleanUserMessage))
            {
                WriteUtf8Entry(zip, EntryUserMessage, cleanUserMessage, entries);
            }

            if (inputs.ScreenshotPng != null && inputs.ScreenshotPng.Length > 0)
            {
                WriteBytesEntry(zip, EntryScreenshotPng, inputs.ScreenshotPng, entries);
            }

            TryWriteTailEntry(zip, EntryLog, logPath, MaxLogTailBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);
            TryWriteTailEntry(zip, EntryPrevLog, prevLogPath, MaxLogTailBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);
            TryWriteTailEntry(zip, EntrySreJsonl, srePath, MaxSreTailBytes, dropPartialFirstLine: true, isPlainTextLog: false, entries);
            TryWriteTailEntry(zip, EntrySrePrevJsonl, srePrevPath, MaxSreTailBytes, dropPartialFirstLine: true, isPlainTextLog: false, entries);
            TryWriteTailEntry(zip, EntryBanterJsonl, banterPath, MaxBanterTailBytes, dropPartialFirstLine: true, isPlainTextLog: false, entries);

            TryWriteTailEntry(zip, EntryLastCrash, lastCrashPath, MaxCrashReportBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);
            TryWriteTailEntry(zip, EntryBootError, bootErrorPath, MaxCrashReportBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);

            if (!string.IsNullOrEmpty(lastCrashDir))
            {
                TryWriteTailEntry(zip, EntryLastCrashSession, Path.Combine(lastCrashDir, CrashRecoveryHelper.SessionSentinelFileName), MaxCrashReportBytes, dropPartialFirstLine: false, isPlainTextLog: false, entries);
                TryWriteTailEntry(zip, EntryLastCrashPrevLog, Path.Combine(lastCrashDir, CrashRecoveryHelper.FrozenPrevLogFileName), MaxLogTailBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);
                TryWriteTailEntry(zip, EntryLastCrashSrePrevJsonl, Path.Combine(lastCrashDir, CrashRecoveryHelper.FrozenSrePrevJsonlFileName), MaxSreTailBytes, dropPartialFirstLine: true, isPlainTextLog: false, entries);
                TryWriteTailEntry(zip, EntryLastCrashTxt, Path.Combine(lastCrashDir, CrashRecoveryHelper.LastCrashFileName), MaxCrashReportBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);
                TryWriteTailEntry(zip, EntryLastCrashBootError, Path.Combine(lastCrashDir, CrashRecoveryHelper.BootErrorFileName), MaxCrashReportBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);
                TryWriteTailEntry(zip, EntryLastCrashGodotPrevLog, Path.Combine(lastCrashDir, CrashRecoveryHelper.FrozenGodotPrevLogFileName), MaxGodotLogTailBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);
            }

            TryWriteTailEntry(zip, EntryGodotLog, godotLogPath, MaxGodotLogTailBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);
            TryWriteTailEntry(zip, EntryGodotPrevLog, godotPrevLogPath, MaxGodotLogTailBytes, dropPartialFirstLine: true, isPlainTextLog: true, entries);

            TryWriteRawFileEntry(zip, EntrySavedAiRun, aiSavePath, entries);
            TryWriteRawFileEntry(zip, EntrySavedDojoRun, dojoSavePath, entries);
        }

        return (ms.ToArray(), entries.Count, entries);
    }

    public static (int EntryCount, long SizeBytes, List<string> Entries) WriteZipFile(
        string outputPath,
        BugReportBundleInputs inputs)
    {
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        (byte[] zipBytes, int entryCount, List<string> entries) = BuildZipBytes(inputs);
        string tmpPath = outputPath + ".tmp";
        try
        {
            File.WriteAllBytes(tmpPath, zipBytes);
            File.Move(tmpPath, outputPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch { }
        }
        return (entryCount, zipBytes.LongLength, entries);
    }

    private static void WriteUtf8Entry(ZipArchive zip, string entryName, string content, List<string> entries)
    {
        WriteBytesEntry(zip, entryName, Encoding.UTF8.GetBytes(content), entries);
    }

    private static void WriteBytesEntry(ZipArchive zip, string entryName, byte[] data, List<string> entries)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        stream.Write(data, 0, data.Length);
        entries.Add(entryName);
    }

    private static void TryWriteTailEntry(
        ZipArchive zip,
        string entryName,
        string path,
        int maxBytes,
        bool dropPartialFirstLine,
        bool isPlainTextLog,
        List<string> entries)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            byte[] tail = ReadTailBytes(path, maxBytes, dropPartialFirstLine, isPlainTextLog);
            if (tail.Length > 0)
            {
                WriteBytesEntry(zip, entryName, tail, entries);
            }
        }
        catch { }
    }

    private static void TryWriteRawFileEntry(ZipArchive zip, string entryName, string path, List<string> entries)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var buf = new MemoryStream();
            fs.CopyTo(buf);
            if (buf.Length > 0)
            {
                WriteBytesEntry(zip, entryName, buf.ToArray(), entries);
            }
        }
        catch { }
    }
}
