using System;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Pure-C# path shortening and confirmation-banner text formatters for the Workshop-safe
/// <c>🐞 Bug Report</c> export UX.
/// </summary>
public static class BugReportUxFormatter
{
    public const int ConfirmationBannerCanvasLayer = 124;
    public const ulong ConfirmationBannerDurationMs = 8_000UL;
    public const double ConfirmationBannerDurationSec = 8.0;

    /// <summary>
    /// Shortens an absolute filesystem path for display without exposing raw user home directories:
    /// macOS/Linux home prefix becomes <c>~/...</c>, Windows <c>%APPDATA%</c> becomes <c>%APPDATA%\...</c>,
    /// and Windows user profile becomes <c>~\...</c>. Boundary-safe so <c>/Users/al</c> never matches
    /// <c>/Users/alice</c>.
    /// </summary>
    public static string FormatReadablePath(
        string? fullPath,
        string? homeDir = null,
        string? appDataDir = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return "";
        }

        string trimmed = fullPath.Trim();
        bool isWindowsPath = IsWindowsAbsolutePath(trimmed);
        char displaySep = isWindowsPath && trimmed.Contains('\\') ? '\\' : '/';

        if (isWindowsPath)
        {
            if (TryReplacePrefix(trimmed, appDataDir, "%APPDATA%", displaySep, ignoreCase: true, out string appDataShort))
            {
                return appDataShort;
            }
            if (TryReplacePrefix(trimmed, homeDir, "~", displaySep, ignoreCase: true, out string winHomeShort))
            {
                return winHomeShort;
            }
            return trimmed;
        }

        if (TryReplacePrefix(trimmed, homeDir, "~", '/', ignoreCase: false, out string posixHomeShort))
        {
            return posixHomeShort;
        }

        return trimmed;
    }

    public static string FormatToastHeader(bool success, bool copiedToClipboard)
    {
        if (!success)
        {
            return "⚠ Bug Report Export Failed";
        }
        return copiedToClipboard
            ? "✅ Bug Report Saved (path copied to clipboard!)"
            : "✅ Bug Report Saved";
    }

    public static string FormatToastBody(
        string? primaryZipPath,
        string? desktopCopyPath,
        string? clipboardPath,
        string? homeDir = null,
        string? appDataDir = null)
    {
        string readablePrimary = FormatReadablePath(primaryZipPath, homeDir, appDataDir);
        string readableDesktop = FormatReadablePath(desktopCopyPath, homeDir, appDataDir);
        string readableClipboard = FormatReadablePath(clipboardPath, homeDir, appDataDir);

        bool hasDesktop = !string.IsNullOrEmpty(readableDesktop)
            && !string.Equals(readableDesktop, readablePrimary, StringComparison.Ordinal);

        if (hasDesktop)
        {
            bool clipboardIsDesktop = string.Equals(readableClipboard, readableDesktop, StringComparison.Ordinal);
            string first = clipboardIsDesktop ? readableDesktop : readablePrimary;
            string second = clipboardIsDesktop ? readablePrimary : readableDesktop;
            return $"{first}\nAlso saved: {second}";
        }

        if (!string.IsNullOrEmpty(readablePrimary))
        {
            return readablePrimary;
        }
        return readableClipboard;
    }

    public static string FormatPasteHint(bool isMacOs) =>
        isMacOs
            ? "Cmd+V in Finder (Cmd+Shift+G) or Discord #bug-reports"
            : "Ctrl+V in File Explorer or Discord #bug-reports";

    public static string FormatErrorBody(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return "Unknown error while writing bug report bundle.";
        }
        string clean = errorMessage.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > 180 ? clean.Substring(0, 177).TrimEnd() + "…" : clean;
    }

    private static bool IsWindowsAbsolutePath(string path) =>
        path.Length >= 3
        && char.IsLetter(path[0])
        && path[1] == ':'
        && (path[2] == '\\' || path[2] == '/');

    private static bool TryReplacePrefix(
        string path,
        string? rawPrefix,
        string token,
        char displaySep,
        bool ignoreCase,
        out string shortened)
    {
        shortened = path;
        if (string.IsNullOrWhiteSpace(rawPrefix))
        {
            return false;
        }

        string normPath = path.Replace('\\', '/');
        string normPrefix = rawPrefix.Trim().Replace('\\', '/').TrimEnd('/');
        if (normPrefix.Length == 0)
        {
            return false;
        }

        StringComparison cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!normPath.StartsWith(normPrefix, cmp))
        {
            return false;
        }

        if (normPath.Length == normPrefix.Length)
        {
            shortened = token;
            return true;
        }

        if (normPath[normPrefix.Length] != '/')
        {
            return false;
        }

        string remainder = path.Substring(normPrefix.Length).Replace('\\', displaySep).Replace('/', displaySep);
        if (!remainder.StartsWith(displaySep))
        {
            remainder = displaySep + remainder;
        }
        shortened = token + remainder;
        return true;
    }
}
