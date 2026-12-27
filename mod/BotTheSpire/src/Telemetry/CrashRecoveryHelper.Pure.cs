using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Persisted active-session breadcrumb stored at <c>&lt;DataDir&gt;/session.active.json</c>.
/// Created at boot, updated lazily on room/screen changes, and deleted on clean shutdown.
/// If present at the next boot, the previous session exited unexpectedly (dirty shutdown).
/// </summary>
public sealed class SessionSentinelInfo
{
    [JsonPropertyName("mod_version")]
    public string ModVersion { get; set; } = "";

    [JsonPropertyName("sts2_version")]
    public string Sts2Version { get; set; } = "";

    [JsonPropertyName("build_flavor")]
    public string BuildFlavor { get; set; } = "";

    [JsonPropertyName("started_utc")]
    public string StartedUtc { get; set; } = "";

    [JsonPropertyName("updated_utc")]
    public string UpdatedUtc { get; set; } = "";

    [JsonPropertyName("act")]
    public int Act { get; set; }

    [JsonPropertyName("floor")]
    public int Floor { get; set; }

    [JsonPropertyName("screen")]
    public string Screen { get; set; } = "Startup";

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });

    public static SessionSentinelInfo? TryParse(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<SessionSentinelInfo>(rawJson);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>Result of checking and freezing any prior dirty-shutdown session snapshot on boot.</summary>
public readonly struct DirtyShutdownDetectionResult
{
    public bool Detected { get; init; }
    public SessionSentinelInfo? PreviousSession { get; init; }
    public string FrozenDir { get; init; }
    public string FrozenTimestampUtc { get; init; }
    public string SummaryLine { get; init; }
    public string[] CopiedFiles { get; init; }
}

/// <summary>Crash recovery and Safe Mode metadata serialized into <c>env.json</c>.</summary>
public sealed class CrashRecoveryEnvMetadata
{
    [JsonPropertyName("dirty_shutdown_detected")]
    public bool DirtyShutdownDetected { get; set; }

    [JsonPropertyName("has_pending_recovery")]
    public bool HasPendingRecovery { get; set; }

    [JsonPropertyName("safe_mode")]
    public bool SafeMode { get; set; }

    [JsonPropertyName("boot_error_summary")]
    public string BootErrorSummary { get; set; } = "";

    [JsonPropertyName("frozen_crash_exists")]
    public bool FrozenCrashExists { get; set; }

    [JsonPropertyName("frozen_crash_timestamp_utc")]
    public string FrozenCrashTimestampUtc { get; set; } = "";

    [JsonPropertyName("frozen_crash_mod_version")]
    public string FrozenCrashModVersion { get; set; } = "";

    [JsonPropertyName("frozen_crash_sts2_version")]
    public string FrozenCrashSts2Version { get; set; } = "";

    [JsonPropertyName("frozen_crash_act")]
    public int FrozenCrashAct { get; set; }

    [JsonPropertyName("frozen_crash_floor")]
    public int FrozenCrashFloor { get; set; }

    [JsonPropertyName("frozen_crash_screen")]
    public string FrozenCrashScreen { get; set; } = "";
}

/// <summary>
/// Pure-C# (zero Godot/MegaCrit dependencies) helpers for dirty-shutdown detection,
/// frozen <c>last_crash/</c> snapshot preservation across multiple restarts, Godot log discovery,
/// unhandled-exception / boot-error report formatting, and Safe Mode banner text.
/// 100% Steam Workshop-safe (zero <c>Process</c>, zero sockets, zero P/Invoke, zero <c>unsafe</c>).
/// </summary>
public static class CrashRecoveryHelper
{
    public const string SessionSentinelFileName = "session.active.json";
    public const string LastCrashDirName = "last_crash";
    public const string LastCrashFileName = "last_crash.txt";
    public const string BootErrorFileName = "boot_error.txt";
    public const string FrozenPrevLogFileName = "BotTheSpire.prev.log";
    public const string FrozenSrePrevJsonlFileName = "BotTheSpire.sre.prev.jsonl";
    public const string FrozenGodotPrevLogFileName = "godot.prev.log";
    public const string GodotLogFileName = "godot.log";

    public const int CrashRecoveryBannerCanvasLayer = 121;
    public const int SafeModeBannerCanvasLayer = 123;
    public const int MaxCrashReportBytes = 128 * 1024;
    public const int MaxGodotLogTailBytes = 512 * 1024;
    public const int MaxFlightEventsInCrashReport = 30;
    public const int MaxSafeModeSummaryChars = 140;

    /// <summary>
    /// Resolves STS2's Godot <c>logs</c> directory from <paramref name="godotUserDataDir"/> (e.g.
    /// <c>OS.GetUserDataDir()</c>) with deterministic OS fallbacks for macOS, Windows, and Linux.
    /// </summary>
    public static string ResolveGodotLogsDir(
        string? godotUserDataDir = null,
        string? osPlatform = null,
        string? userProfile = null,
        string? appData = null,
        string? xdgDataHome = null,
        Func<string, bool>? dirExists = null)
    {
        Func<string, bool> exists = dirExists ?? Directory.Exists;
        var candidates = new List<string>(5);

        if (!string.IsNullOrWhiteSpace(godotUserDataDir))
        {
            string trimmed = godotUserDataDir.Trim().TrimEnd('/', '\\');
            if (trimmed.Length > 0)
            {
                string leaf = Path.GetFileName(trimmed);
                if (string.Equals(leaf, "logs", StringComparison.OrdinalIgnoreCase))
                {
                    AddUnique(candidates, trimmed);
                }
                else
                {
                    AddUnique(candidates, Path.Combine(trimmed, "logs"));
                    // Some Godot/Steam layouts nest user data under <root>/steam/<id>; probe parent roots too.
                    string? parent = Path.GetDirectoryName(trimmed);
                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        string parentLeaf = Path.GetFileName(parent.TrimEnd('/', '\\'));
                        if (string.Equals(parentLeaf, "steam", StringComparison.OrdinalIgnoreCase))
                        {
                            string? grandParent = Path.GetDirectoryName(parent);
                            if (!string.IsNullOrWhiteSpace(grandParent))
                            {
                                AddUnique(candidates, Path.Combine(grandParent, "logs"));
                            }
                        }
                        else if (string.Equals(parentLeaf, "SlayTheSpire2", StringComparison.OrdinalIgnoreCase))
                        {
                            AddUnique(candidates, Path.Combine(parent, "logs"));
                        }
                    }
                }
            }
        }

        string plat = NormalizeOsPlatform(osPlatform);
        string home = userProfile ?? SafeGetSpecialFolder(Environment.SpecialFolder.UserProfile);
        string roaming = appData ?? SafeGetSpecialFolder(Environment.SpecialFolder.ApplicationData);
        string xdg = xdgDataHome ?? SafeGetEnvVar("XDG_DATA_HOME");

        if (plat == "osx")
        {
            if (!string.IsNullOrWhiteSpace(home))
            {
                AddUnique(candidates, Path.Combine(home, "Library", "Application Support", "SlayTheSpire2", "logs"));
            }
        }
        else if (plat == "windows")
        {
            if (!string.IsNullOrWhiteSpace(roaming))
            {
                AddUnique(candidates, Path.Combine(roaming, "SlayTheSpire2", "logs"));
            }
            if (!string.IsNullOrWhiteSpace(home))
            {
                AddUnique(candidates, Path.Combine(home, "AppData", "Roaming", "SlayTheSpire2", "logs"));
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(xdg))
            {
                AddUnique(candidates, Path.Combine(xdg, "SlayTheSpire2", "logs"));
            }
            if (!string.IsNullOrWhiteSpace(home))
            {
                AddUnique(candidates, Path.Combine(home, ".local", "share", "SlayTheSpire2", "logs"));
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            try
            {
                if (exists(candidates[i]))
                {
                    return candidates[i];
                }
            }
            catch { }
        }

        return candidates.Count > 0 ? candidates[0] : "";
    }

    /// <summary>
    /// Finds the newest rotated <c>godot*.log</c> file in <paramref name="logsDir"/> (matching both
    /// STS2's <c>godotYYYY-MM-DDTHH.MM.SS.log</c> and <c>godot_*.log</c>), excluding active <c>godot.log</c>.
    /// </summary>
    public static string? FindLatestRotatedGodotLog(string? logsDir)
    {
        if (string.IsNullOrWhiteSpace(logsDir))
        {
            return null;
        }
        try
        {
            if (!Directory.Exists(logsDir))
            {
                return null;
            }
            var dirInfo = new DirectoryInfo(logsDir);
            FileInfo[] files = dirInfo.GetFiles("godot*.log");
            FileInfo? best = null;
            foreach (FileInfo fi in files)
            {
                if (string.Equals(fi.Name, GodotLogFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (best == null
                    || fi.LastWriteTimeUtc > best.LastWriteTimeUtc
                    || (fi.LastWriteTimeUtc == best.LastWriteTimeUtc
                        && string.CompareOrdinal(fi.Name, best.Name) > 0))
                {
                    best = fi;
                }
            }
            return best?.FullName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Checks <c>&lt;dataDir&gt;/session.active.json</c> BEFORE log rotation runs.
    /// If present, freezes the crashed session's sentinel, <c>BotTheSpire.log</c>,
    /// <c>BotTheSpire.sre.jsonl</c>, <c>last_crash.txt</c>, <c>boot_error.txt</c>, and latest
    /// prior Godot log into <c>&lt;dataDir&gt;/last_crash/</c>.
    /// On clean restarts (sentinel absent), <c>&lt;dataDir&gt;/last_crash/</c> is preserved untouched
    /// so restarting STS2 multiple times never wipes the frozen crash snapshot.
    /// </summary>
    public static DirtyShutdownDetectionResult DetectAndFreezePreviousSession(
        string dataDir,
        string? godotLogsDir,
        DateTime utcNow)
    {
        string frozenDir = string.IsNullOrWhiteSpace(dataDir) ? "" : Path.Combine(dataDir, LastCrashDirName);
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return new DirtyShutdownDetectionResult
            {
                Detected = false,
                FrozenDir = frozenDir,
                CopiedFiles = Array.Empty<string>(),
            };
        }

        string sentinelPath = Path.Combine(dataDir, SessionSentinelFileName);
        if (!File.Exists(sentinelPath))
        {
            return new DirtyShutdownDetectionResult
            {
                Detected = false,
                FrozenDir = frozenDir,
                CopiedFiles = Array.Empty<string>(),
            };
        }

        SessionSentinelInfo? prev = null;
        try
        {
            prev = SessionSentinelInfo.TryParse(ReadSharedText(sentinelPath));
        }
        catch { }

        string frozenTs = FlightRecorderBuffer.FormatUtc(utcNow);
        var copied = new List<string>(6);

        try
        {
            Directory.CreateDirectory(frozenDir);
            // Clear stale artifacts from an earlier unrelated crash so the new snapshot is coherent.
            string[] managedFrozenNames =
            {
                SessionSentinelFileName,
                FrozenPrevLogFileName,
                FrozenSrePrevJsonlFileName,
                LastCrashFileName,
                BootErrorFileName,
                FrozenGodotPrevLogFileName,
            };
            foreach (string name in managedFrozenNames)
            {
                try
                {
                    string existing = Path.Combine(frozenDir, name);
                    if (File.Exists(existing))
                    {
                        File.Delete(existing);
                    }
                }
                catch { }
            }

            if (TryCopyShared(sentinelPath, Path.Combine(frozenDir, SessionSentinelFileName)))
            {
                copied.Add(SessionSentinelFileName);
            }
            if (TryCopyShared(Path.Combine(dataDir, BugReportBundleBuilder.EntryLog), Path.Combine(frozenDir, FrozenPrevLogFileName)))
            {
                copied.Add(FrozenPrevLogFileName);
            }
            if (TryCopyShared(Path.Combine(dataDir, BugReportBundleBuilder.EntrySreJsonl), Path.Combine(frozenDir, FrozenSrePrevJsonlFileName)))
            {
                copied.Add(FrozenSrePrevJsonlFileName);
            }
            if (TryCopyShared(Path.Combine(dataDir, LastCrashFileName), Path.Combine(frozenDir, LastCrashFileName)))
            {
                copied.Add(LastCrashFileName);
            }
            if (TryCopyShared(Path.Combine(dataDir, BootErrorFileName), Path.Combine(frozenDir, BootErrorFileName)))
            {
                copied.Add(BootErrorFileName);
            }

            string? prevGodot = FindLatestRotatedGodotLog(godotLogsDir);
            if (string.IsNullOrEmpty(prevGodot) && !string.IsNullOrWhiteSpace(godotLogsDir))
            {
                string fallback = Path.Combine(godotLogsDir, GodotLogFileName);
                if (File.Exists(fallback))
                {
                    prevGodot = fallback;
                }
            }
            if (!string.IsNullOrEmpty(prevGodot)
                && TryCopyShared(prevGodot, Path.Combine(frozenDir, FrozenGodotPrevLogFileName)))
            {
                copied.Add(FrozenGodotPrevLogFileName);
            }
        }
        catch { }

        return new DirtyShutdownDetectionResult
        {
            Detected = true,
            PreviousSession = prev,
            FrozenDir = frozenDir,
            FrozenTimestampUtc = frozenTs,
            SummaryLine = FormatRecoveryBannerText(prev),
            CopiedFiles = copied.ToArray(),
        };
    }

    public static bool WriteSessionSentinelAtomic(string dataDir, SessionSentinelInfo info)
    {
        if (string.IsNullOrWhiteSpace(dataDir) || info == null)
        {
            return false;
        }
        string path = Path.Combine(dataDir, SessionSentinelFileName);
        return WriteTextAtomicSafe(path, info.ToJson());
    }

    public static bool DeleteSessionSentinel(string dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return false;
        }
        try
        {
            string path = Path.Combine(dataDir, SessionSentinelFileName);
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool WriteCrashReportFile(string dataDir, string fileName, string content)
    {
        if (string.IsNullOrWhiteSpace(dataDir) || string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }
        string path = Path.Combine(dataDir, fileName);
        return WriteTextAtomicSafe(path, BugReportRedactor.ScrubText(content ?? ""));
    }

    public static string FormatVersionTag(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "";
        }
        string trimmed = version.Trim();
        return trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? trimmed : $"v{trimmed}";
    }

    /// <summary>
    /// Formats the Main Menu dirty-shutdown recovery banner message:
    /// <c>⚠ Slay the Spire 2 exited unexpectedly last session (vX.Y.Z · A1 F4)</c>
    /// (omitting act/floor when the prior session crashed on the menu).
    /// </summary>
    public static string FormatRecoveryBannerText(SessionSentinelInfo? prev)
    {
        string ver = FormatVersionTag(prev?.ModVersion);
        bool hasRunPos = prev != null && prev.Act > 0 && prev.Floor > 0;
        if (ver.Length > 0 && hasRunPos)
        {
            return $"⚠ Slay the Spire 2 exited unexpectedly last session ({ver} · A{prev!.Act} F{prev.Floor})";
        }
        if (hasRunPos)
        {
            return $"⚠ Slay the Spire 2 exited unexpectedly last session (A{prev!.Act} F{prev.Floor})";
        }
        if (ver.Length > 0)
        {
            return $"⚠ Slay the Spire 2 exited unexpectedly last session ({ver})";
        }
        return "⚠ Slay the Spire 2 exited unexpectedly last session";
    }

    /// <summary>Formats a concise single-line exception summary safe for the Safe Mode banner.</summary>
    public static string FormatSafeModeSummary(Exception? ex)
    {
        if (ex == null)
        {
            return "Unknown initialization error";
        }
        string rawMsg = (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        string combined = string.IsNullOrEmpty(rawMsg)
            ? ex.GetType().Name
            : $"{ex.GetType().Name}: {rawMsg}";
        string scrubbed = BugReportRedactor.ScrubText(combined);
        if (scrubbed.Length <= MaxSafeModeSummaryChars)
        {
            return scrubbed;
        }
        return scrubbed.Substring(0, MaxSafeModeSummaryChars - 1).TrimEnd() + "…";
    }

    public static string FormatSafeModeBannerText(string? modVersion, string? sts2Version, string? shortSummary)
    {
        string mv = FormatVersionTag(modVersion);
        if (mv.Length == 0) mv = "v?";
        string sv = FormatVersionTag(sts2Version);
        if (sv.Length == 0) sv = "unknown";
        string summary = string.IsNullOrWhiteSpace(shortSummary)
            ? "Unknown initialization error"
            : shortSummary.Trim();
        return $"⚠ BotTheSpire Safe Mode — failed to initialize ({mv} on STS2 {sv}): {summary}";
    }

    public static string FormatUnhandledCrashReport(
        DateTime utcNow,
        string? modVersion,
        string? sts2Version,
        string? buildFlavor,
        string? source,
        bool isTerminating,
        Exception? exception,
        IReadOnlyList<BugReportEvent>? recentEvents)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("=== BotTheSpire Unhandled Exception Report ===");
        sb.Append("timestamp_utc: ").AppendLine(FlightRecorderBuffer.FormatUtc(utcNow));
        sb.Append("mod_version: ").AppendLine(modVersion ?? "unknown");
        sb.Append("sts2_version: ").AppendLine(sts2Version ?? "unknown");
        sb.Append("build_flavor: ").AppendLine(buildFlavor ?? "unknown");
        sb.Append("source: ").AppendLine(string.IsNullOrWhiteSpace(source) ? "AppDomain.UnhandledException" : source);
        sb.Append("is_terminating: ").AppendLine(isTerminating ? "true" : "false");
        sb.Append("os: ").AppendLine(RuntimeInformation.OSDescription);
        sb.Append("arch: ").AppendLine(RuntimeInformation.OSArchitecture.ToString());
        sb.AppendLine();
        sb.AppendLine("--- Exception ---");
        if (exception != null)
        {
            sb.Append("type: ").AppendLine(exception.GetType().FullName ?? exception.GetType().Name);
            sb.Append("message: ").AppendLine(exception.Message ?? "");
            sb.AppendLine(exception.ToString());
        }
        else
        {
            sb.AppendLine("(non-Exception object)");
        }

        sb.AppendLine();
        sb.AppendLine("--- Recent Flight Recorder Events ---");
        if (recentEvents == null || recentEvents.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            int start = Math.Max(0, recentEvents.Count - MaxFlightEventsInCrashReport);
            for (int i = start; i < recentEvents.Count; i++)
            {
                BugReportEvent ev = recentEvents[i];
                sb.Append('#').Append(ev.Seq)
                    .Append(' ').Append(ev.TimestampUtc ?? "")
                    .Append(" [").Append(ev.Kind ?? "event").Append("] ")
                    .Append("A").Append(ev.Act).Append('F').Append(ev.Floor)
                    .Append(' ').Append(ev.Room ?? "None")
                    .Append(": ").AppendLine(ev.Summary ?? "");
            }
        }

        return BugReportRedactor.ScrubText(sb.ToString());
    }

    public static string FormatBootErrorReport(
        DateTime utcNow,
        string? modVersion,
        string? sts2Version,
        string? buildFlavor,
        string? phase,
        Exception? exception)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("=== BotTheSpire Boot Error (Safe Mode Activated) ===");
        sb.Append("timestamp_utc: ").AppendLine(FlightRecorderBuffer.FormatUtc(utcNow));
        sb.Append("mod_version: ").AppendLine(modVersion ?? "unknown");
        sb.Append("sts2_version: ").AppendLine(sts2Version ?? "unknown");
        sb.Append("build_flavor: ").AppendLine(buildFlavor ?? "unknown");
        sb.Append("phase: ").AppendLine(string.IsNullOrWhiteSpace(phase) ? "Init" : phase);
        sb.Append("os: ").AppendLine(RuntimeInformation.OSDescription);
        sb.Append("arch: ").AppendLine(RuntimeInformation.OSArchitecture.ToString());
        sb.AppendLine();
        sb.AppendLine("--- Exception ---");
        if (exception != null)
        {
            sb.Append("type: ").AppendLine(exception.GetType().FullName ?? exception.GetType().Name);
            sb.Append("message: ").AppendLine(exception.Message ?? "");
            sb.AppendLine(exception.ToString());
            int innerIdx = 1;
            Exception? inner = exception.InnerException;
            while (inner != null && innerIdx <= 8)
            {
                sb.AppendLine();
                sb.Append("--- Inner Exception #").Append(innerIdx).AppendLine(" ---");
                sb.AppendLine(inner.ToString());
                inner = inner.InnerException;
                innerIdx++;
            }
        }
        else
        {
            sb.AppendLine("(unknown error)");
        }

        return BugReportRedactor.ScrubText(sb.ToString());
    }

    public static SessionSentinelInfo? TryLoadFrozenSession(string? dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return null;
        }
        try
        {
            string path = Path.Combine(dataDir, LastCrashDirName, SessionSentinelFileName);
            if (!File.Exists(path))
            {
                return null;
            }
            return SessionSentinelInfo.TryParse(ReadSharedText(path));
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeOsPlatform(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            string s = raw.Trim().ToLowerInvariant();
            if (s.Contains("win", StringComparison.Ordinal)) return "windows";
            if (s.Contains("mac", StringComparison.Ordinal) || s.Contains("osx", StringComparison.Ordinal) || s.Contains("darwin", StringComparison.Ordinal)) return "osx";
            return "linux";
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "windows";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "osx";
        return "linux";
    }

    private static void AddUnique(List<string> list, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }
        if (!list.Any(existing => string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(candidate);
        }
    }

    private static string SafeGetSpecialFolder(Environment.SpecialFolder folder)
    {
        try { return Environment.GetFolderPath(folder); } catch { return ""; }
    }

    private static string SafeGetEnvVar(string name)
    {
        try { return Environment.GetEnvironmentVariable(name) ?? ""; } catch { return ""; }
    }

    private static string ReadSharedText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    private static bool TryCopyShared(string sourcePath, string destPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                return false;
            }
            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            src.CopyTo(dst);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool WriteTextAtomicSafe(string path, string content)
    {
        string tmp = path + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            File.WriteAllText(tmp, content, utf8NoBom);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch { }
            try
            {
                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                File.WriteAllText(path, content, utf8NoBom);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
