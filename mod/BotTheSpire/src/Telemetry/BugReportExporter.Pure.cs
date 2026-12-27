using System;
using System.IO;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) helpers for <see cref="BugReportExporter"/>
/// so screenshot downscaling and Desktop copy/fallback behavior are directly unit-testable in xUnit.
/// </summary>
public static partial class BugReportExporter
{
    public const int MaxScreenshotWidth = 1920;

    /// <summary>
    /// Proportionally downscales dimensions wider than <paramref name="maxW"/> (default 1920)
    /// while leaving screenshots at or below <paramref name="maxW"/> unchanged.
    /// </summary>
    public static (int Width, int Height) ComputeDownscaledDimensions(int w, int h, int maxW = MaxScreenshotWidth)
    {
        if (w <= 0 || h <= 0 || maxW <= 0 || w <= maxW)
        {
            return (w, h);
        }
        int newW = maxW;
        int newH = Math.Max(1, (int)Math.Round((double)h * maxW / w));
        return (newW, newH);
    }

    /// <summary>
    /// Copies <paramref name="primaryZipPath"/> into <paramref name="targetDir"/> when it exists,
    /// returning the destination file path or <c>""</c> if skipped or copying fails.
    /// </summary>
    public static string TryCopyZipToDirectory(string? primaryZipPath, string? targetDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(primaryZipPath)
                || string.IsNullOrWhiteSpace(targetDir)
                || !File.Exists(primaryZipPath)
                || !Directory.Exists(targetDir))
            {
                return "";
            }
            string destPath = Path.Combine(targetDir, Path.GetFileName(primaryZipPath));
            File.Copy(primaryZipPath, destPath, overwrite: true);
            return destPath;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Resolves <c>(DesktopCopyPath, ClipboardPath)</c> according to <paramref name="copyToDesktop"/>:
    /// when <c>false</c>, skips Desktop copy completely and keeps <c>ClipboardPath == primaryZipPath</c>.
    /// </summary>
    public static (string DesktopCopyPath, string ClipboardPath) ResolveDesktopCopyPaths(
        string primaryZipPath,
        bool copyToDesktop,
        string? desktopDir)
    {
        string desktopCopyPath = copyToDesktop ? TryCopyZipToDirectory(primaryZipPath, desktopDir) : "";
        string clipboardPath = !string.IsNullOrEmpty(desktopCopyPath) ? desktopCopyPath : primaryZipPath;
        return (desktopCopyPath, clipboardPath);
    }
}
