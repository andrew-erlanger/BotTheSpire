using System.Text.Json.Serialization;
using BotTheSpire.Tutor;

namespace BotTheSpire;

/// <summary>
/// Pure-C# (zero Godot/MegaCrit) slice of <see cref="Config"/> holding the per-surface Live Tutor
/// toggle preferences (<c>tutor_enabled_surfaces</c>), split into its own partial so Tier 1 xUnit
/// tests the real JSON serialization, defaults, and legacy-upgrade behavior directly.
/// </summary>
public sealed partial class Config
{
    public const string TutorEnabledSurfacesJsonKey = "tutor_enabled_surfaces";

    private string[] _tutorEnabledSurfaces = TutorSurfacePreferences.AllKeys();
    private int _tutorEnabledSurfacesMask = TutorSurfacePreferences.AllMask;

    /// <summary>
    /// Canonical snake_case keys of enabled Tutor surfaces (default: all 8 ON).
    /// Legacy configs missing this property keep all 8 ON; JSON <c>null</c> resets safely to all 8 ON;
    /// an explicit empty array <c>[]</c> keeps all 8 OFF.
    /// </summary>
    [JsonPropertyName(TutorEnabledSurfacesJsonKey)]
    public string[] TutorEnabledSurfaces
    {
        get => _tutorEnabledSurfaces;
        set
        {
            int mask = value == null
                ? TutorSurfacePreferences.AllMask
                : TutorSurfacePreferences.KeysToMask(value);
            ApplyTutorSurfaceMask(mask);
        }
    }

    [JsonIgnore]
    public int TutorEnabledSurfacesMask => _tutorEnabledSurfacesMask;

    public bool IsTutorSurfaceEnabled(TutorSurfaceKind surface) =>
        TutorSurfacePreferences.IsEnabled(_tutorEnabledSurfacesMask, surface);

    public void SetTutorSurfaceEnabled(TutorSurfaceKind surface, bool enabled) =>
        ApplyTutorSurfaceMask(TutorSurfacePreferences.SetEnabled(_tutorEnabledSurfacesMask, surface, enabled));

    public void ToggleTutorSurface(TutorSurfaceKind surface) =>
        ApplyTutorSurfaceMask(TutorSurfacePreferences.Toggle(_tutorEnabledSurfacesMask, surface));

    public void SetAllTutorSurfaces(bool enabled) =>
        ApplyTutorSurfaceMask(TutorSurfacePreferences.SetAll(enabled));

    public void NormalizeTutorSurfaces()
    {
        int mask = _tutorEnabledSurfaces == null
            ? TutorSurfacePreferences.AllMask
            : TutorSurfacePreferences.KeysToMask(_tutorEnabledSurfaces);
        ApplyTutorSurfaceMask(mask);
    }

    private void ApplyTutorSurfaceMask(int mask)
    {
        _tutorEnabledSurfacesMask = TutorSurfacePreferences.NormalizeMask(mask);
        _tutorEnabledSurfaces = TutorSurfacePreferences.MaskToKeys(_tutorEnabledSurfacesMask);
    }

    /// <summary>Configurable Live Tutor hotkey (default <c>T</c>; cycles <c>T → F6 → F4 → NONE</c>) (#113, #145).</summary>
    [JsonPropertyName("tutor_toggle_hotkey")]
    public string TutorToggleHotkey { get; set; } = Ui.HotkeyPolicy.DefaultTutorHotkey;

    /// <summary>Configurable Golf Mode hotkey (default <c>G</c>; cycles <c>G → F6 → F4 → NONE</c>) (#145).</summary>
    [JsonPropertyName("golf_toggle_hotkey")]
    public string GolfToggleHotkey { get; set; } = Ui.HotkeyPolicy.DefaultGolfHotkey;

    /// <summary>Optional Shinigami Eyes hotkey (default <c>""</c> = unbound; power users may set e.g. <c>"F7"</c>) (#145).</summary>
    [JsonPropertyName("shinigami_toggle_hotkey")]
    public string ShinigamiToggleHotkey { get; set; } = Ui.HotkeyPolicy.DefaultShinigamiHotkey;

    public static string NormalizeTutorToggleHotkey(string? raw) =>
        Ui.HotkeyPolicy.NormalizeHotkey(raw, Ui.HotkeyPolicy.DefaultTutorHotkey);

    public static string NextTutorToggleHotkey(string? cur) =>
        Ui.HotkeyPolicy.NextTutorHotkey(cur);

    public static string FormatTutorToggleHotkeyLabel(string? raw) =>
        Ui.HotkeyPolicy.FormatHotkeyLabel(raw, Ui.HotkeyPolicy.DefaultTutorHotkey);

    public static string NormalizeGolfToggleHotkey(string? raw) =>
        Ui.HotkeyPolicy.NormalizeHotkey(raw, Ui.HotkeyPolicy.DefaultGolfHotkey);

    public static string NextGolfToggleHotkey(string? cur) =>
        Ui.HotkeyPolicy.NextGolfHotkey(cur);

    public static string FormatGolfToggleHotkeyLabel(string? raw) =>
        Ui.HotkeyPolicy.FormatHotkeyLabel(raw, Ui.HotkeyPolicy.DefaultGolfHotkey);
}
