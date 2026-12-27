using System;

namespace BotTheSpire.Ui;

/// <summary>
/// Pure-C# (zero Godot/MegaCrit dependencies, directly unit-testable in <c>BotTheSpire.Tests</c>)
/// display formatter and palette helper for the always-visible in-run Bot Insanity / Chaos Mode
/// badge mounted on the top-right Squad Crest (<c>AiLobbyOverlay</c>).
/// </summary>
public static class BotInsanityDisplay
{
    public const int MinLevel = 1;
    public const int MaxLevel = 5;

    public static int ClampLevel(int level) => Math.Clamp(level, MinLevel, MaxLevel);

    public static int NextLevel(int level)
    {
        int clamped = ClampLevel(level);
        return clamped >= MaxLevel ? MinLevel : clamped + 1;
    }

    /// <summary>
    /// Returns the crisp color-coded HUD badge label for Banter level 1..5 (talk &amp; doodles only):
    ///   - L1 → <c>🧊 L1 Quiet</c>
    ///   - L2 → <c>🙂 L2 Chill</c>
    ///   - L3 → <c>💬 L3 Lively</c>
    ///   - L4 → <c>🌶 L4 Rowdy</c>
    ///   - L5 → <c>🔥 L5 2AM</c>
    /// </summary>
    public static string FormatBadge(int level) => ClampLevel(level) switch
    {
        1 => "🧊 L1 Quiet",
        2 => "🙂 L2 Chill",
        3 => "💬 L3 Lively",
        4 => "🌶 L4 Rowdy",
        _ => "🔥 L5 2AM",
    };

    /// <summary>Compact Banter badge used in the 364px Control Deck header row.</summary>
    public static string FormatCompactBadge(int level) => $"💬 Banter: L{ClampLevel(level)}";

    /// <summary>Returns a clear tooltip emphasizing Banter affects talk &amp; map doodles only.</summary>
    public static string FormatTooltip(int level) => ClampLevel(level) switch
    {
        1 => "Talk & map doodles only — never changes gameplay skill. (L1 Quiet: rare callouts, 1 responder max, 20s cooldowns, 0 idle doodles. Click to cycle L1→L5.)",
        2 => "Talk & map doodles only — never changes gameplay skill. (L2 Chill: occasional banter, 1 responder, 14s cooldowns, light map doodles. Click to cycle L1→L5.)",
        3 => "Talk & map doodles only — never changes gameplay skill. (L3 Lively: up to 2 bots pile on, 9-10s cooldowns, classic banter & doodles. Click to cycle L1→L5.)",
        4 => "Talk & map doodles only — never changes gameplay skill. (L4 Rowdy: up to 3 bots pile on in staggered chains, 5-6s cooldowns, active doodles. Click to cycle L1→L5.)",
        _ => "Talk & map doodles only — never changes gameplay skill. (L5 2AM: all 3 bots pile on blunders, sketches & chat in 1.4-2.0s chains + nonstop map doodles! Click to cycle L1→L5.)",
    };

    /// <summary>High-contrast foreground/border RGB tint in [0, 1] for each Insanity level (L1..L5).</summary>
    public static (float R, float G, float B) GetAccentRgb(int level) => ClampLevel(level) switch
    {
        1 => (0.56f, 0.80f, 0.84f), // Cool slate/teal
        2 => (0.55f, 0.76f, 0.96f), // Soft blue
        3 => (0.91f, 0.77f, 0.42f), // Warm brass
        4 => (0.96f, 0.62f, 0.28f), // Amber/orange
        _ => (0.98f, 0.42f, 0.36f), // Vibrant crimson/gold
    };

    /// <summary>Tinted dark obsidian background RGB in [0, 1] ensuring &gt;= 7:1 contrast against bright text.</summary>
    public static (float R, float G, float B) GetBgRgb(int level) => ClampLevel(level) switch
    {
        1 => (0.09f, 0.16f, 0.19f), // Cool slate dark
        2 => (0.09f, 0.14f, 0.22f), // Soft navy dark
        3 => (0.18f, 0.15f, 0.09f), // Warm brass dark
        4 => (0.24f, 0.13f, 0.07f), // Deep amber dark
        _ => (0.28f, 0.09f, 0.09f), // Deep crimson dark
    };
}
