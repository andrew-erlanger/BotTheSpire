using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) helpers for the branded BotTheSpire Bug Report modal,
/// unmistakable community-mod Crash Recovery / Safe Mode banner copy, RFC 7578 multipart payload encoding,
/// and cloud-ingest JSON response parsing.
/// 100% Steam Workshop-safe (zero <c>System.Net.Http</c>, zero sockets, zero <c>Process</c>, zero P/Invoke).
/// </summary>
public static class BugReportUploadHelper
{
    /// <summary>
    /// Compile-time default Cloud Run ingest endpoint URL for user-initiated bug report uploads.
    /// Overridable via <c>BotTheSpire.config.json</c> <c>bug_report_endpoint_url</c>.
    /// </summary>
    public const string DefaultUploadEndpointUrl = "https://bts-bug-report-ingest-tvjzumdvka-uc.a.run.app/v1/bug-report";

    public const int MaxUserMessageChars = 2000;
    public const int MaxUploadZipBytes = 10 * 1024 * 1024;
    public const double UploadTimeoutSec = 25.0;

    public const string ReportKindManual = "manual";
    public const string ReportKindCrashRecovery = "crash_recovery";
    public const string ReportKindSafeMode = "safe_mode";

    // ---- Unmistakable Community Mod Branding Constants (single source of truth) ----
    public const string BrandPillText = "BOT THE SPIRE · COMMUNITY MOD";
    public const string SafeModeBrandPillText = "BOT THE SPIRE · MOD SAFE MODE";

    public const string CrashRecoveryTitle = "BotTheSpire Mod — Last Session Crash Recovery";
    public const string SafeModeTitle = "BotTheSpire (Community Mod) paused itself after a startup error";

    public const string BugModalTitle = "Send a BotTheSpire Bug Report";
    public const string BugModalSubtitle = "This goes to the BotTheSpire mod developer — not Mega Crit / official Slay the Spire 2 support.";
    public const string BugModalInputLabel = "What happened? (optional — e.g., what you clicked or what looked wrong)";
    public const string BugModalInputPlaceholder = "Describe what happened right before the bug or crash...";
    public const string BugModalPrivacyNotice =
        "Includes: your note above + redacted BotTheSpire & Godot logs, flight-recorder timeline, and a screenshot. " +
        "Passwords, API keys, and file usernames are automatically stripped. Never sent automatically.";
    public const string SafeModePrivacyNotice =
        "Safe Mode: includes your note above + redacted BotTheSpire & Godot boot/crash logs (no screenshot). " +
        "Passwords, API keys, and file usernames are automatically stripped. Never sent automatically.";

    /// <summary>Resolves the upload endpoint URL, honoring a valid HTTP(S) config override if present.</summary>
    public static string ResolveEndpointUrl(string? configOverrideUrl)
    {
        if (!string.IsNullOrWhiteSpace(configOverrideUrl))
        {
            string trimmed = configOverrideUrl.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
                && (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(uri.Host))
            {
                return trimmed;
            }
        }
        return DefaultUploadEndpointUrl;
    }

    /// <summary>Returns <c>true</c> when the endpoint is blank or still uses an RFC 2606 <c>.invalid</c> placeholder host.</summary>
    public static bool IsPlaceholderEndpoint(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return true;
        }
        return uri.Host.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "invalid", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Normalizes a bug-report origin tag to <c>manual</c>, <c>crash_recovery</c>, or <c>safe_mode</c>.</summary>
    public static string NormalizeReportKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ReportKindManual;
        }
        string clean = raw.Trim().ToLowerInvariant();
        return clean switch
        {
            ReportKindCrashRecovery => ReportKindCrashRecovery,
            "crash" => ReportKindCrashRecovery,
            ReportKindSafeMode => ReportKindSafeMode,
            "safemode" => ReportKindSafeMode,
            _ => ReportKindManual,
        };
    }

    /// <summary>Human-readable label for the report origin chip and modal version stamp.</summary>
    public static string FormatReportKindLabel(string? reportKind) =>
        NormalizeReportKind(reportKind) switch
        {
            ReportKindCrashRecovery => "Crash Recovery",
            ReportKindSafeMode => "Safe Mode Boot Error",
            _ => "Manual Report",
        };

    /// <summary>
    /// Normalizes newlines, scrubs secrets/tokens/local usernames via <see cref="BugReportRedactor.ScrubText"/>,
    /// and truncates cleanly to <paramref name="maxChars"/> characters.
    /// </summary>
    public static string SanitizeUserMessage(string? raw, int maxChars = MaxUserMessageChars)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0)
        {
            return "";
        }
        string normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        int preScrubLimit = Math.Max(maxChars * 4, 16_000);
        if (normalized.Length > preScrubLimit)
        {
            normalized = normalized.Substring(0, preScrubLimit);
        }
        string scrubbed = BugReportRedactor.ScrubText(normalized).Trim();
        if (scrubbed.Length <= maxChars)
        {
            return scrubbed;
        }
        return scrubbed.Substring(0, maxChars).TrimEnd();
    }

    /// <summary>Generates a unique RFC 7578 multipart boundary token containing only safe ASCII characters.</summary>
    public static string GenerateMultipartBoundary() =>
        $"----BotTheSpireBoundary{Guid.NewGuid():N}";

    /// <summary>
    /// Deterministically encodes a <c>multipart/form-data</c> request body containing
    /// <c>message</c>, <c>mod_version</c>, <c>sts2_version</c>, <c>report_kind</c>, and binary <c>file</c> zip bytes.
    /// Uses zero external HTTP/MIME libraries (100% Steam Workshop-safe with <c>Godot.HttpRequest.RequestRaw</c>).
    /// </summary>
    public static byte[] BuildMultipartBody(
        byte[] zipBytes,
        string? fileName,
        string? userMessage,
        string? modVersion,
        string? sts2Version,
        string? reportKind,
        string boundary)
    {
        if (zipBytes == null)
        {
            throw new ArgumentNullException(nameof(zipBytes));
        }

        string safeBoundary = SanitizeHeaderToken(boundary, fallback: "----BotTheSpireBoundary");
        string safeFileName = SanitizeFileName(fileName);
        string cleanMessage = SanitizeUserMessage(userMessage, MaxUserMessageChars);
        string cleanModVer = SanitizeFieldValue(modVersion, fallback: "0.0.0", maxLen: 64);
        string cleanSts2Ver = SanitizeFieldValue(sts2Version, fallback: "unknown", maxLen: 64);
        string cleanKind = NormalizeReportKind(reportKind);

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var ms = new MemoryStream(zipBytes.Length + 1024);

        WriteTextField(ms, utf8, safeBoundary, "message", cleanMessage);
        WriteTextField(ms, utf8, safeBoundary, "mod_version", cleanModVer);
        WriteTextField(ms, utf8, safeBoundary, "sts2_version", cleanSts2Ver);
        WriteTextField(ms, utf8, safeBoundary, "report_kind", cleanKind);

        string fileHeader =
            $"--{safeBoundary}\r\n" +
            $"Content-Disposition: form-data; name=\"file\"; filename=\"{safeFileName}\"\r\n" +
            "Content-Type: application/zip\r\n\r\n";
        WriteUtf8(ms, utf8, fileHeader);
        if (zipBytes.Length > 0)
        {
            ms.Write(zipBytes, 0, zipBytes.Length);
        }
        WriteUtf8(ms, utf8, $"\r\n--{safeBoundary}--\r\n");

        return ms.ToArray();
    }

    /// <summary>
    /// Parses the HTTP status code and JSON body returned by the BotTheSpire bug-report ingest service.
    /// Expects HTTP 200/201 with JSON <c>{"ok": true, "report_id": "BTS-XXXXXX"}</c> on success.
    /// </summary>
    public static bool TryParseUploadResponse(
        int httpCode,
        string? responseBody,
        out string reportId,
        out string error)
    {
        reportId = "";
        error = "";

        if (httpCode == 200 || httpCode == 201)
        {
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                error = "Empty response from report server";
                return false;
            }
            try
            {
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "Unexpected server response format";
                    return false;
                }
                if (doc.RootElement.TryGetProperty("ok", out JsonElement okEl)
                    && okEl.ValueKind == JsonValueKind.False)
                {
                    string serverErr = TryReadJsonString(doc.RootElement, "error");
                    error = string.IsNullOrWhiteSpace(serverErr)
                        ? "Server rejected the bug report"
                        : TruncateSingleLine(serverErr, 140);
                    return false;
                }
                string id = TryReadJsonString(doc.RootElement, "report_id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    error = "Server response missing report_id";
                    return false;
                }
                reportId = id.Trim();
                return true;
            }
            catch
            {
                error = "Invalid JSON response from report server";
                return false;
            }
        }

        if (httpCode == 0)
        {
            error = "No network connection or request timed out";
            return false;
        }
        if (httpCode == 413)
        {
            error = "Report zip was too large (max 10 MB)";
            return false;
        }
        if (httpCode == 429)
        {
            error = "Too many reports sent recently — please wait a minute";
            return false;
        }
        if (httpCode >= 500)
        {
            error = $"Report server temporarily unavailable (HTTP {httpCode})";
            return false;
        }

        // 4xx fallback: surface JSON "error" message when available
        string detail = TryExtractJsonError(responseBody);
        error = !string.IsNullOrWhiteSpace(detail)
            ? TruncateSingleLine(detail, 140)
            : $"Upload rejected (HTTP {httpCode})";
        return false;
    }

    /// <summary>
    /// Formats a friendly failure reason from a Godot <c>HttpRequest.Result</c> integer code,
    /// HTTP status code, and optional response body (keeps pure logic testable without Godot runtime).
    /// </summary>
    public static string FormatGodotRequestResultError(int requestResult, int httpCode, string? responseBody)
    {
        if (requestResult == 0)
        {
            TryParseUploadResponse(httpCode, responseBody, out _, out string parsedErr);
            return string.IsNullOrWhiteSpace(parsedErr) ? $"HTTP {httpCode}" : parsedErr;
        }
        return requestResult switch
        {
            2 => "Could not connect to report server",
            3 => "Could not resolve report server (check internet connection)",
            4 => "Network connection error",
            5 => "Secure TLS handshake failed",
            6 => "No response from report server",
            7 => "Server response exceeded size limit",
            12 => "Too many redirects",
            13 => "Upload timed out",
            _ => $"Network error (code {requestResult})",
        };
    }

    /// <summary>
    /// Formats the Crash Recovery banner subtitle clarifying this popup comes from the
    /// BotTheSpire community mod (NOT Mega Crit).
    /// </summary>
    public static string FormatRecoveryBannerSubtitle(SessionSentinelInfo? prev)
    {
        string ver = CrashRecoveryHelper.FormatVersionTag(prev?.ModVersion);
        bool hasRunPos = prev != null && prev.Act > 0 && prev.Floor > 0;
        string context = (ver.Length > 0 && hasRunPos)
            ? $" ({ver} · A{prev!.Act} F{prev.Floor})"
            : (hasRunPos
                ? $" (A{prev!.Act} F{prev.Floor})"
                : (ver.Length > 0 ? $" ({ver})" : ""));
        return $"STS2 exited unexpectedly last run{context}. This popup is from the BotTheSpire mod (not Mega Crit).";
    }

    /// <summary>
    /// Formats the Safe Mode banner subtitle clarifying vanilla STS2 still runs normally and
    /// the error belongs to the BotTheSpire community mod (NOT Mega Crit).
    /// </summary>
    public static string FormatSafeModeBannerSubtitle(string? shortSummary)
    {
        string clean = string.IsNullOrWhiteSpace(shortSummary)
            ? "Unknown initialization error"
            : BugReportRedactor.ScrubText(shortSummary.Replace('\r', ' ').Replace('\n', ' ').Trim());
        if (clean.Length > CrashRecoveryHelper.MaxSafeModeSummaryChars)
        {
            clean = clean.Substring(0, CrashRecoveryHelper.MaxSafeModeSummaryChars - 1).TrimEnd() + "…";
        }
        return $"Vanilla Slay the Spire 2 can still run normally — this is a BotTheSpire mod error, not Mega Crit. ({clean})";
    }

    /// <summary>Formats the version/context stamp shown beneath the modal title.</summary>
    public static string FormatBugModalVersionStamp(
        string? modVersion,
        string? shortSha,
        string? sts2Version,
        string? reportKind)
    {
        string mv = CrashRecoveryHelper.FormatVersionTag(modVersion);
        if (mv.Length == 0) mv = "v0.0.0";
        string sha = (shortSha ?? "").Trim();
        string modPart = sha.Length > 0 ? $"Mod {mv} ({sha})" : $"Mod {mv}";
        string sv = CrashRecoveryHelper.FormatVersionTag(sts2Version);
        if (sv.Length == 0) sv = "unknown";
        string kindLabel = FormatReportKindLabel(reportKind);
        return $"{modPart} · STS2 {sv} · {kindLabel}";
    }

    /// <summary>
    /// Combines pill badge, title, and subtitle into a canonical brand header summary asserting
    /// unmistakable <c>BotTheSpire</c> ownership and <c>not Mega Crit</c> clarification.
    /// </summary>
    public static string FormatBannerBrandHeader(string? pillText, string? title, string? subtitle)
    {
        string pill = string.IsNullOrWhiteSpace(pillText) ? BrandPillText : pillText.Trim();
        string t = string.IsNullOrWhiteSpace(title) ? CrashRecoveryTitle : title.Trim();
        string sub = string.IsNullOrWhiteSpace(subtitle)
            ? "This popup is from the BotTheSpire mod (not Mega Crit)."
            : subtitle.Trim();
        return $"[{pill}] {t} — {sub}";
    }

    private static void WriteTextField(Stream ms, Encoding utf8, string boundary, string fieldName, string value)
    {
        string header =
            $"--{boundary}\r\n" +
            $"Content-Disposition: form-data; name=\"{fieldName}\"\r\n\r\n";
        WriteUtf8(ms, utf8, header);
        if (value.Length > 0)
        {
            WriteUtf8(ms, utf8, value);
        }
        WriteUtf8(ms, utf8, "\r\n");
    }

    private static void WriteUtf8(Stream ms, Encoding utf8, string text)
    {
        byte[] bytes = utf8.GetBytes(text);
        ms.Write(bytes, 0, bytes.Length);
    }

    private static string SanitizeHeaderToken(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }
        string clean = raw.Replace("\r", "").Replace("\n", "").Replace("\"", "").Trim();
        return clean.Length > 0 ? clean : fallback;
    }

    private static string SanitizeFileName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "bug_report.zip";
        }
        string leaf = Path.GetFileName(raw.Trim());
        var sb = new StringBuilder(leaf.Length);
        for (int i = 0; i < leaf.Length; i++)
        {
            char c = leaf[i];
            if (char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }
        string result = sb.ToString().Trim('.');
        if (result.Length == 0) return "bug_report.zip";
        if (!result.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) result += ".zip";
        return result;
    }

    private static string SanitizeFieldValue(string? raw, string fallback, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }
        string clean = BugReportRedactor.ScrubText(raw.Replace('\r', ' ').Replace('\n', ' ').Trim());
        if (clean.Length == 0) return fallback;
        return clean.Length > maxLen ? clean.Substring(0, maxLen) : clean;
    }

    private static string TryReadJsonString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out JsonElement el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() ?? "";
        }
        return "";
    }

    private static string TryExtractJsonError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "";
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return TryReadJsonString(doc.RootElement, "error");
            }
        }
        catch { }
        return "";
    }

    private static string TruncateSingleLine(string raw, int maxLen)
    {
        string clean = BugReportRedactor.ScrubText(raw.Replace('\r', ' ').Replace('\n', ' ').Trim());
        return clean.Length > maxLen ? clean.Substring(0, maxLen - 1).TrimEnd() + "…" : clean;
    }
}
