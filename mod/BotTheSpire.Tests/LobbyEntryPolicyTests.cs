using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class LobbyEntryPolicyTests
{
    [Fact]
    public void VanillaSingleplayer_HidesBotPanelAndDojoBadge()
    {
        Assert.False(LobbyEntryPolicy.ShouldShowBotPanel(LobbyEntryMode.None, isMpLoadWithBots: false));
        Assert.False(LobbyEntryPolicy.ShouldShowDojoBadge(LobbyEntryMode.None));
    }

    [Fact]
    public void VanillaMultiplayerHost_HidesBotPanelAndDojoBadge()
    {
        Assert.False(LobbyEntryPolicy.ShouldShowBotPanel(LobbyEntryMode.None, isMpLoadWithBots: false));
        Assert.False(LobbyEntryPolicy.ShouldShowDojoBadge(LobbyEntryMode.None));
    }

    [Fact]
    public void SpireDojoSolo_ShowsBadgeOnlyAndHidesBotPanel()
    {
        Assert.False(LobbyEntryPolicy.ShouldShowBotPanel(LobbyEntryMode.SpireDojoSolo, isMpLoadWithBots: false));
        Assert.True(LobbyEntryPolicy.ShouldShowDojoBadge(LobbyEntryMode.SpireDojoSolo));
    }

    [Fact]
    public void BotHubSoloWithBots_ShowsBotPanelAndHidesDojoBadge()
    {
        Assert.True(LobbyEntryPolicy.ShouldShowBotPanel(LobbyEntryMode.SoloWithBots, isMpLoadWithBots: false));
        Assert.False(LobbyEntryPolicy.ShouldShowDojoBadge(LobbyEntryMode.SoloWithBots));
    }

    [Fact]
    public void BotHubHostFriendsWithBots_ShowsBotPanelAndHidesDojoBadge()
    {
        Assert.True(LobbyEntryPolicy.ShouldShowBotPanel(LobbyEntryMode.HostFriendsWithBots, isMpLoadWithBots: false));
        Assert.False(LobbyEntryPolicy.ShouldShowDojoBadge(LobbyEntryMode.HostFriendsWithBots));
    }

    [Theory]
    [InlineData(LobbyEntryMode.None)]
    [InlineData(LobbyEntryMode.SoloWithBots)]
    [InlineData(LobbyEntryMode.HostFriendsWithBots)]
    [InlineData(LobbyEntryMode.SpireDojoSolo)]
    public void MultiplayerLoadWithSavedBots_AlwaysShowsBotPanel(LobbyEntryMode mode)
    {
        Assert.True(LobbyEntryPolicy.ShouldShowBotPanel(mode, isMpLoadWithBots: true));
    }
}
