namespace BotTheSpire.Ui;

/// <summary>
/// Explicit front-door staging origin for Character Select and Multiplayer Host lobbies.
/// Guarantees vanilla Singleplayer and vanilla Multiplayer stay 100% pure untouched STS2
/// unless entered via <c>BotHubOverlay</c> (or resuming a saved Multiplayer run that
/// already contains AI bot peers).
/// </summary>
public enum LobbyEntryMode
{
    /// <summary>Vanilla Singleplayer or vanilla Multiplayer (no Bot the Spire front-door staging).</summary>
    None = 0,

    /// <summary>Entered via BotHub → New Solo + AI Squad.</summary>
    SoloWithBots = 1,

    /// <summary>Entered via BotHub → Host Friends + AI Bots.</summary>
    HostFriendsWithBots = 2,

    /// <summary>Entered via BotHub → Spire Dojo (Solo Run + Grandmaster AI Coach).</summary>
    SpireDojoSolo = 3,
}

/// <summary>
/// Pure-C# front-door visibility policy for <see cref="NativeLobbyBotPanel"/>.
/// Linked directly into <c>BotTheSpire.Tests.csproj</c> (zero Godot/MegaCrit dependencies).
/// </summary>
public static class LobbyEntryPolicy
{
    /// <summary>
    /// Returns <c>true</c> only when the full AI Squad customization panel (or saved-bots
    /// rejoin strip on Multiplayer Load) should be displayed.
    /// </summary>
    public static bool ShouldShowBotPanel(LobbyEntryMode mode, bool isMpLoadWithBots)
    {
        if (isMpLoadWithBots) return true;
        return mode == LobbyEntryMode.SoloWithBots
            || mode == LobbyEntryMode.HostFriendsWithBots;
    }

    /// <summary>
    /// Returns <c>true</c> only when Character Select was opened via Spire Dojo
    /// (<see cref="LobbyEntryMode.SpireDojoSolo"/>) and should display the sleek
    /// compact top-right Spire Dojo badge instead of the AI Squad panel.
    /// </summary>
    public static bool ShouldShowDojoBadge(LobbyEntryMode mode)
    {
        return mode == LobbyEntryMode.SpireDojoSolo;
    }
}
