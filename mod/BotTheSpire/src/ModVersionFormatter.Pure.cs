using System;
using System.Text.Json;

namespace BotTheSpire;

/// <summary>
/// Parsed single-source version metadata embedded from <c>VERSION</c> / <c>BotTheSpire.json</c>
/// into <see cref="System.Reflection.AssemblyInformationalVersionAttribute"/>.
/// </summary>
public readonly record struct ModVersionInfo(
    string SemVer,
    string Display,
    string ShortSha,
    string FullBadge,
    string LogToken);

/// <summary>
/// Pure-C# parser and formatter for BotTheSpire's single-source version string
/// (e.g. <c>"0.3.0+4962cb8"</c> → <c>SemVer="0.3.0"</c>, <c>Display="v0.3.0"</c>,
/// <c>ShortSha="4962cb8"</c>, <c>FullBadge="v0.3.0 (4962cb8)"</c>, <c>LogToken="v0.3.0+4962cb8"</c>).
/// Zero Godot or MegaCrit dependencies — linked directly into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class ModVersionFormatter
{
    public const string DefaultFallbackVersion = "0.3.0";

    /// <summary>
    /// Parses an assembly informational version string (optionally containing a leading <c>v</c>
    /// and/or <c>+buildsha</c> metadata suffix) with a manifest/default fallback.
    /// </summary>
    public static ModVersionInfo Parse(string? informationalVersion, string? fallbackVersion = DefaultFallbackVersion)
    {
        string cleanFallback = NormalizeSemVer(fallbackVersion);
        if (string.IsNullOrEmpty(cleanFallback))
        {
            cleanFallback = DefaultFallbackVersion;
        }

        string raw = (informationalVersion ?? "").Trim();
        string rawSemVer = "";
        string rawMeta = "";

        if (raw.Length > 0)
        {
            int plus = raw.IndexOf('+');
            if (plus >= 0)
            {
                rawSemVer = raw.Substring(0, plus);
                rawMeta = raw.Substring(plus + 1);
            }
            else
            {
                rawSemVer = raw;
            }
        }

        string semVer = NormalizeSemVer(rawSemVer);
        if (string.IsNullOrEmpty(semVer))
        {
            semVer = cleanFallback;
        }

        string shortSha = NormalizeShortSha(rawMeta);
        string display = $"v{semVer}";
        string fullBadge = shortSha.Length > 0 ? $"{display} ({shortSha})" : display;
        string logToken = shortSha.Length > 0 ? $"{display}+{shortSha}" : display;

        return new ModVersionInfo(semVer, display, shortSha, fullBadge, logToken);
    }

    /// <summary>
    /// Safely extracts the <c>"version"</c> string from a <c>BotTheSpire.json</c> manifest payload.
    /// Returns <c>null</c> on missing, non-string, blank, or malformed JSON.
    /// </summary>
    public static string? TryParseManifestVersion(string? jsonText)
    {
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("version", out JsonElement prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                string cleaned = NormalizeSemVer(prop.GetString());
                return cleaned.Length > 0 ? cleaned : null;
            }
        }
        catch
        {
            // Malformed manifest falls back gracefully to default.
        }

        return null;
    }

    private static string NormalizeSemVer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        string s = raw.Trim();
        int space = s.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
        if (space >= 0)
        {
            s = s.Substring(0, space);
        }

        while (s.Length > 1 && (s[0] == 'v' || s[0] == 'V') && char.IsDigit(s[1]))
        {
            s = s.Substring(1);
        }

        int plus = s.IndexOf('+');
        if (plus >= 0)
        {
            s = s.Substring(0, plus);
        }

        return s.Trim();
    }

    private static string NormalizeShortSha(string? rawMeta)
    {
        if (string.IsNullOrWhiteSpace(rawMeta))
        {
            return "";
        }

        string s = rawMeta.Trim().TrimStart('+');
        int space = s.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
        if (space >= 0)
        {
            s = s.Substring(0, space);
        }

        if (s.Length > 7 && IsAllHex(s))
        {
            return s.Substring(0, 7);
        }

        return s;
    }

    private static bool IsAllHex(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool hex = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'f')
                || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return s.Length > 0;
    }
}
