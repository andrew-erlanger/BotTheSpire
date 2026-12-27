using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Persisted local metadata for a successfully uploaded BotTheSpire bug report
/// (stored under <c>&lt;DataDir&gt;/submitted_bug_reports.json</c>).
/// </summary>
public sealed class SubmittedBugReportRecord
{
    [JsonPropertyName("report_id")]
    public string ReportId { get; set; } = "";

    [JsonPropertyName("submitted_utc")]
    public string SubmittedUtc { get; set; } = "";

    [JsonPropertyName("mod_version")]
    public string ModVersion { get; set; } = "";

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";

    [JsonPropertyName("local_zip_path")]
    public string LocalZipPath { get; set; } = "";
}

/// <summary>Outcome of cleaning up staged, unsent bug-report zip files on modal cancel/close.</summary>
public readonly struct BugReportCleanupResult
{
    public int DeletedCount { get; init; }
    public IReadOnlyList<string> DeletedPaths { get; init; }
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) helper for persistent bug-report history
/// and safe staged-file cleanup when the player cancels <c>BugReportModal</c>.
/// 100% Steam Workshop-safe (pure managed <c>System.IO</c> and <c>System.Text.Json</c>).
/// </summary>
public static class BugReportHistoryHelper
{
    public const string HistoryFileName = "submitted_bug_reports.json";
    public const int DefaultMaxEntries = 15;
    public const int DefaultVisibleEntries = 5;
    public const int MaxSummaryChars = 60;

    private static readonly JsonSerializerOptions JsonWriteOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
    };

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static string ResolveHistoryPath(string? dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return HistoryFileName;
        }
        return Path.Combine(dataDir, HistoryFileName);
    }

    /// <summary>
    /// Collapses whitespace, scrubs secrets/paths/usernames via <see cref="BugReportRedactor.ScrubText"/>,
    /// and truncates to <paramref name="maxChars"/> characters.
    /// </summary>
    public static string SanitizeSummary(string? raw, int maxChars = MaxSummaryChars)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0)
        {
            return "";
        }

        string singleLine = CollapseWhitespace(raw);
        if (singleLine.Length == 0)
        {
            return "";
        }

        string scrubbed = CollapseWhitespace(BugReportRedactor.ScrubText(singleLine));
        if (scrubbed.Length <= maxChars)
        {
            return scrubbed;
        }
        if (maxChars == 1)
        {
            return "…";
        }
        return scrubbed.Substring(0, maxChars - 1).TrimEnd() + "…";
    }

    /// <summary>
    /// Loads persisted history newest-first. Returns an empty list on missing, blank, or corrupt JSON.
    /// </summary>
    public static List<SubmittedBugReportRecord> LoadHistory(string? path)
    {
        var results = new List<SubmittedBugReportRecord>();
        if (string.IsNullOrWhiteSpace(path))
        {
            return results;
        }

        try
        {
            if (!File.Exists(path))
            {
                return results;
            }
            string raw = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return results;
            }

            List<SubmittedBugReportRecord>? parsed = JsonSerializer.Deserialize<List<SubmittedBugReportRecord>>(raw);
            if (parsed == null)
            {
                return results;
            }

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < parsed.Count; i++)
            {
                SubmittedBugReportRecord? item = parsed[i];
                if (item == null || string.IsNullOrWhiteSpace(item.ReportId))
                {
                    continue;
                }
                string id = item.ReportId.Trim();
                if (!seenIds.Add(id))
                {
                    continue;
                }
                results.Add(new SubmittedBugReportRecord
                {
                    ReportId = id,
                    SubmittedUtc = (item.SubmittedUtc ?? "").Trim(),
                    ModVersion = (item.ModVersion ?? "").Trim(),
                    Summary = SanitizeSummary(item.Summary, MaxSummaryChars),
                    LocalZipPath = (item.LocalZipPath ?? "").Trim(),
                });
            }
        }
        catch
        {
            return new List<SubmittedBugReportRecord>();
        }

        return results;
    }

    /// <summary>
    /// Inserts <paramref name="record"/> at the front (newest-first), deduplicates by <c>ReportId</c>,
    /// caps total entries at <paramref name="maxEntries"/>, and writes atomically via temp-file swap.
    /// </summary>
    public static List<SubmittedBugReportRecord> AppendRecord(
        string? path,
        SubmittedBugReportRecord? record,
        int maxEntries = DefaultMaxEntries)
    {
        List<SubmittedBugReportRecord> list = LoadHistory(path);
        if (record == null || string.IsNullOrWhiteSpace(record.ReportId))
        {
            return list;
        }

        int cap = Math.Max(1, maxEntries);
        string id = record.ReportId.Trim();
        string utc = string.IsNullOrWhiteSpace(record.SubmittedUtc)
            ? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            : record.SubmittedUtc.Trim();

        var clean = new SubmittedBugReportRecord
        {
            ReportId = id,
            SubmittedUtc = utc,
            ModVersion = (record.ModVersion ?? "").Trim(),
            Summary = SanitizeSummary(record.Summary, MaxSummaryChars),
            LocalZipPath = (record.LocalZipPath ?? "").Trim(),
        };

        list.RemoveAll(r => string.Equals(r.ReportId, id, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, clean);
        if (list.Count > cap)
        {
            list.RemoveRange(cap, list.Count - cap);
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            WriteAtomicJsonSafe(path, list);
        }
        return list;
    }

    /// <summary>
    /// Formats one compact display line: <c>BTS-7K3P9M · Dec 25 · "Crashed on End Turn"</c>.
    /// Uses UTC date formatting so output is deterministic across timezones.
    /// </summary>
    public static string FormatHistoryLine(SubmittedBugReportRecord? record)
    {
        if (record == null || string.IsNullOrWhiteSpace(record.ReportId))
        {
            return "";
        }

        string id = record.ReportId.Trim();
        string datePart = "";
        if (!string.IsNullOrWhiteSpace(record.SubmittedUtc)
            && DateTimeOffset.TryParse(
                record.SubmittedUtc.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset dto))
        {
            datePart = dto.UtcDateTime.ToString("MMM dd", CultureInfo.InvariantCulture);
        }

        string summary = SanitizeSummary(record.Summary, MaxSummaryChars);
        string summaryPart = summary.Length > 0 ? $"\"{summary}\"" : "(no note)";

        return datePart.Length > 0
            ? $"{id} · {datePart} · {summaryPart}"
            : $"{id} · {summaryPart}";
    }

    /// <summary>
    /// Deletes staged bug-report zip files when the modal is cancelled or dismissed before an upload
    /// succeeds and without an explicit <c>Save Locally</c> action. Preserves saved/submitted backups.
    /// </summary>
    public static BugReportCleanupResult CleanupStagedFilesOnCancel(
        string? stagedPrimaryZipPath,
        string? stagedDesktopCopyPath,
        bool explicitlySavedLocally,
        bool uploadSucceeded)
    {
        if (explicitlySavedLocally || uploadSucceeded)
        {
            return new BugReportCleanupResult
            {
                DeletedCount = 0,
                DeletedPaths = Array.Empty<string>(),
            };
        }

        var deleted = new List<string>(2);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        TryDeleteOne(stagedPrimaryZipPath, seen, deleted);
        TryDeleteOne(stagedDesktopCopyPath, seen, deleted);

        return new BugReportCleanupResult
        {
            DeletedCount = deleted.Count,
            DeletedPaths = deleted,
        };
    }

    private static void TryDeleteOne(string? path, HashSet<string> seen, List<string> deleted)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        string trimmed = path.Trim();
        if (!seen.Add(trimmed))
        {
            return;
        }
        try
        {
            if (File.Exists(trimmed))
            {
                File.Delete(trimmed);
                deleted.Add(trimmed);
            }
        }
        catch
        {
            // Cleanup must never crash modal close.
        }
    }

    private static string CollapseWhitespace(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        bool prevSpace = true;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        if (sb.Length > 0 && sb[sb.Length - 1] == ' ')
        {
            sb.Length--;
        }
        return sb.ToString();
    }

    private static void WriteAtomicJsonSafe(string path, List<SubmittedBugReportRecord> records)
    {
        string tmp = path + ".tmp";
        string json = JsonSerializer.Serialize(records, JsonWriteOptions);
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch { }
        }
    }
}
