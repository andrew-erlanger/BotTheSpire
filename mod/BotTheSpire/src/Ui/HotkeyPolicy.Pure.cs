using System;
using System.Collections.Generic;
using BotTheSpire.Tutor;

namespace BotTheSpire.Ui;

/// <summary>Single row inside the compact 2-column <c>HOTKEYS</c> legend in Options / Settings.</summary>
public readonly record struct HotkeyLegendEntry(string KeyLabel, string Description);

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) hotkey defaults, normalization, single-letter
/// input gating, Live/Golf mode toggle state machine, and Options legend rows (#145).
/// </summary>
public static class HotkeyPolicy
{
    public const string DefaultTutorHotkey = "T";
    public const string DefaultGolfHotkey = "G";
    public const string DefaultCommsHotkey = "C";
    public const string DefaultShinigamiHotkey = "";
    public const string DefaultHintHotkey = "H";
    public const string DefaultOptionsHotkey = "F5";
    public const string DefaultMapGuideHotkey = "Space";

    /// <summary>
    /// Normalizes a required configurable hotkey (Tutor / Golf): accepts <c>NONE</c>, a single ASCII
    /// letter <c>A</c>–<c>Z</c>, or <c>F1</c>–<c>F12</c>; invalid/blank values fall back to <paramref name="fallback"/>.
    /// </summary>
    public static string NormalizeHotkey(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string key = raw.Trim().ToUpperInvariant();
        if (key == "NONE") return "NONE";
        return IsSupportedKeyToken(key) ? key : fallback;
    }

    /// <summary>
    /// Normalizes an optional hotkey (Shinigami Eyes): blank, <c>NONE</c>, <c>OFF</c>, or invalid
    /// values return <c>""</c> (unbound).
    /// </summary>
    public static string NormalizeOptionalHotkey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string key = raw.Trim().ToUpperInvariant();
        if (key is "NONE" or "OFF") return "";
        return IsSupportedKeyToken(key) ? key : "";
    }

    /// <summary>Returns <c>true</c> for single ASCII letters <c>A</c>–<c>Z</c> or <c>F1</c>–<c>F12</c>.</summary>
    public static bool IsSupportedKeyToken(string? upperTrimmed)
    {
        if (string.IsNullOrEmpty(upperTrimmed)) return false;
        if (upperTrimmed.Length == 1 && upperTrimmed[0] >= 'A' && upperTrimmed[0] <= 'Z')
        {
            return true;
        }
        if (upperTrimmed[0] == 'F' && upperTrimmed.Length is 2 or 3
            && int.TryParse(upperTrimmed.AsSpan(1), out int fNum)
            && fNum >= 1 && fNum <= 12)
        {
            return upperTrimmed == $"F{fNum}";
        }
        return false;
    }

    public static string NextTutorHotkey(string? cur) =>
        NormalizeHotkey(cur, DefaultTutorHotkey) switch
        {
            "T" => "F6",
            "F6" => "F4",
            "F4" => "NONE",
            _ => "T",
        };

    public static string NextGolfHotkey(string? cur) =>
        NormalizeHotkey(cur, DefaultGolfHotkey) switch
        {
            "G" => "F6",
            "F6" => "F4",
            "F4" => "NONE",
            _ => "G",
        };

    public static string FormatHotkeyLabel(string? raw, string fallback = DefaultTutorHotkey) =>
        NormalizeHotkey(raw, fallback) switch
        {
            "NONE" => "OFF",
            var k => k,
        };

    /// <summary>
    /// Shared state transition for both Live Tutor (<c>T</c>) and Golf Mode (<c>G</c>) hotkeys:
    /// <list type="bullet">
    ///   <item>When Tutor is OFF → turns ON in <paramref name="targetMode"/>.</item>
    ///   <item>When Tutor is ON in the other mode → switches to <paramref name="targetMode"/> (stays ON).</item>
    ///   <item>When Tutor is ON in <paramref name="targetMode"/> → turns OFF.</item>
    /// </list>
    /// </summary>
    public static (bool NextEnabled, TutorPlayMode NextMode) ResolveTutorModeHotkey(
        bool currentEnabled,
        TutorPlayMode currentMode,
        TutorPlayMode targetMode)
    {
        if (!currentEnabled || currentMode != targetMode)
        {
            return (true, targetMode);
        }
        return (false, currentMode);
    }

    /// <summary>Concise toast message for the Golf Mode hotkey (<c>G</c>).</summary>
    public static string FormatGolfToggleToast(bool nowOn, string? hotkeyLabel)
    {
        string hk = string.IsNullOrWhiteSpace(hotkeyLabel) || string.Equals(hotkeyLabel.Trim(), "NONE", StringComparison.OrdinalIgnoreCase)
            ? ""
            : $" ({hotkeyLabel.Trim().ToUpperInvariant()})";
        return nowOn ? $"⛳ Golf Mode: ON{hk}" : $"⛳ Golf Mode: OFF{hk}";
    }

    /// <summary>
    /// Strict guard for single-letter in-run hotkeys (<c>T</c>, <c>G</c>, <c>C</c>, <c>H</c>):
    /// never fires outside a run, in smoke tests, with any modifier held, while typing in any
    /// <c>LineEdit</c>/<c>TextEdit</c>/<c>CodeEdit</c>, while Squad Chat is active, or while a blocking modal is open.
    /// </summary>
    public static bool CanFireSingleLetterHotkey(
        bool inActiveRun,
        bool isSmokeTest,
        bool anyTextInputFocused,
        bool modifierHeld,
        bool chatActive,
        bool blockingModalOpen) =>
        inActiveRun
        && !isSmokeTest
        && !anyTextInputFocused
        && !modifierHeld
        && !chatActive
        && !blockingModalOpen;

    /// <summary>
    /// Builds the ordered keycap legend entries displayed in the shared <c>HOTKEYS</c> card
    /// (both <c>F5</c> Options and native <c>Settings → BotTheSpire</c>). Unbound optional hotkeys
    /// (such as default Shinigami Eyes) are cleanly omitted.
    /// </summary>
    public static IReadOnlyList<HotkeyLegendEntry> BuildLegendEntries(
        string? tutorHotkey,
        string? golfHotkey,
        string? shinigamiHotkey)
    {
        var entries = new List<HotkeyLegendEntry>(7);
        string t = NormalizeHotkey(tutorHotkey, DefaultTutorHotkey);
        string g = NormalizeHotkey(golfHotkey, DefaultGolfHotkey);
        string eyes = NormalizeOptionalHotkey(shinigamiHotkey);

        entries.Add(new HotkeyLegendEntry(t == "NONE" ? "—" : t, "Live Tutor (press again: off)"));
        entries.Add(new HotkeyLegendEntry(DefaultHintHotkey, "Explain / Hint"));
        entries.Add(new HotkeyLegendEntry(g == "NONE" ? "—" : g, "Golf Mode (press again: off)"));
        entries.Add(new HotkeyLegendEntry(DefaultCommsHotkey, "Squad Comms (Co-op)"));
        entries.Add(new HotkeyLegendEntry(DefaultOptionsHotkey, "BotTheSpire Options"));
        entries.Add(new HotkeyLegendEntry(DefaultMapGuideHotkey, "Map Route Guide"));
        if (eyes.Length > 0)
        {
            entries.Add(new HotkeyLegendEntry(eyes, "Shinigami Eyes"));
        }
        return entries;
    }

    /// <summary>
    /// Builds the full styled keycap cheat-sheet for the dedicated top-level <c>Hotkeys</c> tab
    /// shared by both <c>F5</c> Options and native <c>Settings → BotTheSpire</c>. Includes
    /// Shinigami Eyes explicitly whether bound or unbound.
    /// </summary>
    public static IReadOnlyList<HotkeyLegendEntry> BuildHotkeysTabEntries(
        string? tutorHotkey,
        string? golfHotkey,
        string? shinigamiHotkey)
    {
        var entries = new List<HotkeyLegendEntry>(7);
        string t = NormalizeHotkey(tutorHotkey, DefaultTutorHotkey);
        string g = NormalizeHotkey(golfHotkey, DefaultGolfHotkey);
        string eyes = NormalizeOptionalHotkey(shinigamiHotkey);

        entries.Add(new HotkeyLegendEntry(t == "NONE" ? "—" : t, "Live Tutor — pre-move GM % boxes & critiques"));
        entries.Add(new HotkeyLegendEntry(g == "NONE" ? "—" : g, "Golf Mode — blind play with post-move grades"));
        entries.Add(new HotkeyLegendEntry(DefaultHintHotkey, "Explain / Grandmaster Hint breakdown"));
        entries.Add(new HotkeyLegendEntry(DefaultCommsHotkey, "Squad Comms emoji & ping wheel (Co-op)"));
        entries.Add(new HotkeyLegendEntry(DefaultOptionsHotkey, "BotTheSpire Options menu"));
        entries.Add(new HotkeyLegendEntry(DefaultMapGuideHotkey, "Map Route Guide"));
        entries.Add(eyes.Length > 0
            ? new HotkeyLegendEntry(eyes, "Shinigami Eyes Neural HUD")
            : new HotkeyLegendEntry("—", "Shinigami Eyes — Unbound (set shinigami_toggle_hotkey in config)"));
        return entries;
    }

    /// <summary>
    /// Concise 1-line note displayed beneath the <c>Hotkeys</c> tab keycap table.
    /// </summary>
    public static string FormatTutorToggleOffNote(string? tutorHotkey, string? golfHotkey)
    {
        string t = NormalizeHotkey(tutorHotkey, DefaultTutorHotkey);
        string g = NormalizeHotkey(golfHotkey, DefaultGolfHotkey);
        if (t != "NONE" && g != "NONE")
        {
            return $"Press {t} or {g} again while active to turn Tutor off.";
        }
        if (t != "NONE") return $"Press {t} again while active to turn Tutor off.";
        if (g != "NONE") return $"Press {g} again while active to turn Tutor off.";
        return "Use the Control Deck Tutor tab to toggle Tutor on or off.";
    }

    /// <summary>
    /// Compact 1-line muted footer strip shown inside the expanded Command Center <c>Tutor</c>
    /// drawer (never widens any button; omits <c>C Comms</c> in 1P Solo).
    /// </summary>
    public static string FormatDeckTutorFooterStrip(
        string? tutorHotkey,
        string? golfHotkey,
        bool isCoop)
    {
        string t = NormalizeHotkey(tutorHotkey, DefaultTutorHotkey);
        string g = NormalizeHotkey(golfHotkey, DefaultGolfHotkey);
        var parts = new List<string>(5);
        if (t != "NONE") parts.Add($"[{t}] Live Tutor");
        if (g != "NONE") parts.Add($"[{g}] Golf");
        parts.Add($"[{DefaultHintHotkey}] Explain");
        if (isCoop) parts.Add($"[{DefaultCommsHotkey}] Comms");
        parts.Add($"[{DefaultOptionsHotkey}] Options");
        return "Keys: " + string.Join(" · ", parts);
    }

    /// <summary>Formats optional Shinigami hotkey suffix like <c>" (F7)"</c> or <c>""</c> when unbound.</summary>
    public static string FormatOptionalHotkeySuffix(string? raw, bool brackets = false)
    {
        string hk = NormalizeOptionalHotkey(raw);
        if (hk.Length == 0) return "";
        return brackets ? $" [{hk}]" : $" ({hk})";
    }
}
