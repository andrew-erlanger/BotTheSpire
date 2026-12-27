using System;

namespace BotTheSpire.Ui;

/// <summary>
/// Snapshot of the actually loaded/cataloged 1P Solo &amp; fallback neural models backing Dojo.
/// </summary>
public readonly record struct DojoExplainerModelSnapshot(
    int SoloSpecialistCount,
    string? ActiveSoloSpecialistModel,
    string? SoloUniversalModel,
    string? FallbackModel,
    string? EngineLabel,
    bool IsLoading,
    bool IsHeuristicFallback,
    bool IsRemoteServer = false);

/// <summary>
/// Pure-C# (zero-Godot) formatter for the Dojo <c>[?]</c> explainer model footer and diagnostics
/// SpireNet model badge. Linked directly into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class DojoExplainerModelFooterHelper
{
    private const string TacticalExplainerSuffix = " + deterministic tactical explanations.";

    /// <summary>
    /// Formats a truthful, human-readable Dojo <c>[?]</c> explainer footer from the live
    /// loaded/cataloged model snapshot (never hardcoding stale model or voice names).
    /// </summary>
    public static string FormatFooter(DojoExplainerModelSnapshot snapshot)
    {
        string prefix = snapshot.IsRemoteServer ? "Powered by " : "Powered 100% offline by ";

        if (snapshot.SoloSpecialistCount > 0)
        {
            string activeSolo = CleanModelLabel(snapshot.ActiveSoloSpecialistModel);
            string unit = snapshot.SoloSpecialistCount == 1
                ? "Solo Class Specialist"
                : "Solo Class Specialists";

            if (!string.IsNullOrEmpty(activeSolo))
            {
                return $"{prefix}{snapshot.SoloSpecialistCount} {unit} (active: {activeSolo}, auto-routed per character){TacticalExplainerSuffix}";
            }

            if (snapshot.SoloSpecialistCount == 1)
            {
                return $"{prefix}1 Solo Class Specialist{TacticalExplainerSuffix}";
            }

            return $"{prefix}{snapshot.SoloSpecialistCount} Solo Class Specialists (auto-routed per character){TacticalExplainerSuffix}";
        }

        string soloUniversal = CleanModelLabel(snapshot.SoloUniversalModel);
        if (!string.IsNullOrEmpty(soloUniversal) && !IsNonNeuralLabel(soloUniversal))
        {
            return $"{prefix}{soloUniversal}{TacticalExplainerSuffix}";
        }

        if (snapshot.IsLoading)
        {
            return "Loading offline SpireNet models + deterministic tactical explanations...";
        }

        string fallback = CleanModelLabel(snapshot.FallbackModel);
        if (!snapshot.IsHeuristicFallback && !string.IsNullOrEmpty(fallback) && !IsNonNeuralLabel(fallback))
        {
            return $"{prefix}{fallback} (fallback){TacticalExplainerSuffix}";
        }

        return $"Heuristic fallback (no local .btsm model found){TacticalExplainerSuffix}";
    }

    /// <summary>
    /// Formats the compact SpireNet badge in the BotTheSpire Hub diagnostics strip cleanly for
    /// Co-op (<c>SpireNet v869</c> when the model literally carries <c>869</c>), Solo Specialists,
    /// Solo Universal, and Heuristic fallback.
    /// </summary>
    public static string FormatSpireNetBadge(string? rawModel)
    {
        if (string.IsNullOrWhiteSpace(rawModel)) return "SpireNet (Heuristic)";
        if (rawModel.Contains("Heuristic", StringComparison.OrdinalIgnoreCase)) return "SpireNet (Heuristic)";
        if (rawModel.Contains("869", StringComparison.OrdinalIgnoreCase)) return "SpireNet v869";

        string cleaned = CleanModelLabel(rawModel);
        if (string.IsNullOrEmpty(cleaned)) return "SpireNet (Heuristic)";
        return cleaned.Length > 26 ? cleaned.Substring(0, 25).TrimEnd() + "…" : cleaned;
    }

    /// <summary>
    /// Strips <c>.btsm</c> extensions and trailing route/version parenthetical tags such as
    /// <c>(1P Solo)</c>, <c>(4P Co-op)</c>, or <c>(v869)</c> while keeping meaningful labels like
    /// <c>Local ONNX (FP16)</c> intact.
    /// </summary>
    public static string CleanModelLabel(string? rawModel)
    {
        if (string.IsNullOrWhiteSpace(rawModel)) return "";
        string s = rawModel.Trim();

        foreach (string tag in new[] { " (1P Solo)", " (2P Co-op)", " (3P Co-op)", " (4P Co-op)" })
        {
            if (s.EndsWith(tag, StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(0, s.Length - tag.Length).TrimEnd();
                break;
            }
        }

        if (s.EndsWith(".btsm", StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring(0, s.Length - 5).TrimEnd();
        }

        int lastOpen = s.LastIndexOf(" (v", StringComparison.OrdinalIgnoreCase);
        if (lastOpen > 0 && s.EndsWith(")", StringComparison.Ordinal))
        {
            s = s.Substring(0, lastOpen).TrimEnd();
        }

        return s;
    }

    private static bool IsNonNeuralLabel(string cleaned) =>
        cleaned.Contains("Heuristic", StringComparison.OrdinalIgnoreCase)
        || cleaned.Contains("No .btsm", StringComparison.OrdinalIgnoreCase)
        || cleaned.Contains("Standby", StringComparison.OrdinalIgnoreCase)
        || cleaned.Contains("Loading", StringComparison.OrdinalIgnoreCase);
}
