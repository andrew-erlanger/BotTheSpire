using System.Text.Json.Serialization;
using BotTheSpire.Ui;

namespace BotTheSpire;

/// <summary>
/// Pure-C# (zero Godot/MegaCrit) slice of <see cref="Config"/> holding the in-run Tabbed Control Deck
/// preferences (startup expanded state + dragged position), split into its own partial so Tier 1 xUnit
/// can compile and JSON round-trip the real property declarations (keys, defaults, legacy-file behaviour)
/// without linking the full Config.
/// </summary>
public sealed partial class Config
{
    public const string SquadPanelOpenOnStartJsonKey = "squad_panel_open_on_start";
    public const string SquadPanelPosXJsonKey = "squad_panel_pos_x";
    public const string SquadPanelPosYJsonKey = "squad_panel_pos_y";
    public const bool DefaultSquadPanelOpenOnStart = true;

    private float? _squadPanelPosX;
    private float? _squadPanelPosY;

    /// <summary>
    /// When <c>true</c> (default), the in-run Tabbed Control Deck starts expanded at the beginning of every
    /// run (on <c>Squad</c> in Co-op, <c>Tutor</c> in 1P Solo / Spire Dojo) so new players discover it;
    /// <c>false</c> starts it collapsed to the slim titlebar ribbon. Legacy config files missing the key
    /// keep this default.
    /// </summary>
    [JsonPropertyName(SquadPanelOpenOnStartJsonKey)]
    public bool SquadPanelOpenOnStart { get; set; } = DefaultSquadPanelOpenOnStart;

    /// <summary>
    /// Dragged deck anchor, normalized <c>[0..1]</c> over the horizontal free travel range
    /// (<see cref="SquadPanelDeckMath.ToNormalized"/>). <c>null</c> (default) = top-right home anchor.
    /// Non-finite values are dropped to <c>null</c> so the config JSON always serializes.
    /// </summary>
    [JsonPropertyName(SquadPanelPosXJsonKey)]
    public float? SquadPanelPosX
    {
        get => _squadPanelPosX;
        set => _squadPanelPosX = SquadPanelDeckMath.SanitizeNormalized(value);
    }

    /// <summary>Vertical counterpart of <see cref="SquadPanelPosX"/> (normalized against the collapsed ribbon height).</summary>
    [JsonPropertyName(SquadPanelPosYJsonKey)]
    public float? SquadPanelPosY
    {
        get => _squadPanelPosY;
        set => _squadPanelPosY = SquadPanelDeckMath.SanitizeNormalized(value);
    }

    /// <summary><c>true</c> when the player has dragged the deck away from its home anchor.</summary>
    [JsonIgnore]
    public bool HasCustomSquadPanelPosition => _squadPanelPosX.HasValue && _squadPanelPosY.HasValue;

    /// <summary>F5 → Map &amp; HUD → <c>Reset Panel Position</c>: back to the top-right home anchor.</summary>
    public void ResetSquadPanelPosition()
    {
        _squadPanelPosX = null;
        _squadPanelPosY = null;
    }
}
