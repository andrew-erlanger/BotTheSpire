using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Net;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Exhaustive offline xUnit coverage for the unified Singleplayer / Multiplayer / Spire Dojo menu flow (#10):
/// - Main Menu de-duplication (no competing Solo/MP BotHub forks),
/// - Singleplayer routing (0 bots = pure vanilla; 1–3 bots = AiParty across Standard/Dread/Custom; Dojo = Standard 1P only),
/// - Multiplayer Host eligibility across Standard, Dread, and Custom (clients never own bots),
/// - Slot budget enforcement (humans + bots &lt;= 4, bots &lt;= 3),
/// - Custom seed resolution, subtitle formatting, and obstacle-aware sidebar placement on NCustomRunScreen.
/// </summary>
public sealed class UnifiedMenuFlowTests
{
    // ---------------------------------------------------------------------
    //  Main Menu cleanliness
    // ---------------------------------------------------------------------

    [Fact]
    public void MainMenu_ShowsCleanBtsDojo_AndHidesDuplicateHubLaunchers()
    {
        Assert.True(UnifiedMenuFlowHelper.ShouldShowMainMenuDojoButton());
        Assert.False(UnifiedMenuFlowHelper.ShouldShowDuplicateHubLaunchers());
        Assert.Equal("BTS Dojo", UnifiedMenuFlowHelper.MainMenuDojoLabel);
        Assert.DoesNotContain("Spire", UnifiedMenuFlowHelper.MainMenuDojoLabel);
        Assert.DoesNotContain("Bot the Spire", UnifiedMenuFlowHelper.MainMenuDojoLabel);
        Assert.All(UnifiedMenuFlowHelper.MainMenuDojoLabel, ch => Assert.True(char.IsAsciiLetter(ch) || ch == ' '));
    }

    [Theory]
    [InlineData(0)] // Initially at top (index 0) — moves down between Multiplayer and Timeline
    [InlineData(4)] // Already between Multiplayer and Timeline — stable no-op
    [InlineData(8)] // Newly appended at end — moves up between Multiplayer and Timeline
    public void MainMenu_DojoPlacement_WithContinue_SitsBetweenMultiplayerAndTimeline(int startIndex)
    {
        List<string> buttons = new() { "Continue", "Abandon", "Singleplayer", "Multiplayer", "Timeline", "Compendium", "Settings", "Quit" };
        buttons.Insert(startIndex, "BTS Dojo");

        int cur = buttons.IndexOf("BTS Dojo");
        int mp = buttons.IndexOf("Multiplayer");
        int tl = buttons.IndexOf("Timeline");
        int sp = buttons.IndexOf("Singleplayer");

        int target = UnifiedMenuFlowHelper.ComputeDojoButtonTargetIndex(cur, mp, tl, sp, buttons.Count);
        string item = buttons[cur];
        buttons.RemoveAt(cur);
        buttons.Insert(target, item);

        Assert.Equal(buttons.IndexOf("Multiplayer") + 1, buttons.IndexOf("BTS Dojo"));
        Assert.Equal(buttons.IndexOf("BTS Dojo") + 1, buttons.IndexOf("Timeline"));
        Assert.Equal(
            new[] { "Continue", "Abandon", "Singleplayer", "Multiplayer", "BTS Dojo", "Timeline", "Compendium", "Settings", "Quit" },
            buttons);

        // Idempotent when called a second time on the already-sorted list
        int cur2 = buttons.IndexOf("BTS Dojo");
        int target2 = UnifiedMenuFlowHelper.ComputeDojoButtonTargetIndex(
            cur2, buttons.IndexOf("Multiplayer"), buttons.IndexOf("Timeline"), buttons.IndexOf("Singleplayer"), buttons.Count);
        Assert.Equal(cur2, target2);
    }

    [Theory]
    [InlineData(0)] // Initially at top
    [InlineData(2)] // Already between Multiplayer and Timeline
    [InlineData(6)] // Appended at end
    public void MainMenu_DojoPlacement_WithoutContinue_SitsBetweenMultiplayerAndTimeline(int startIndex)
    {
        List<string> buttons = new() { "Singleplayer", "Multiplayer", "Timeline", "Compendium", "Settings", "Quit" };
        buttons.Insert(startIndex, "BTS Dojo");

        int cur = buttons.IndexOf("BTS Dojo");
        int target = UnifiedMenuFlowHelper.ComputeDojoButtonTargetIndex(
            cur, buttons.IndexOf("Multiplayer"), buttons.IndexOf("Timeline"), buttons.IndexOf("Singleplayer"), buttons.Count);
        string item = buttons[cur];
        buttons.RemoveAt(cur);
        buttons.Insert(target, item);

        Assert.Equal(
            new[] { "Singleplayer", "Multiplayer", "BTS Dojo", "Timeline", "Compendium", "Settings", "Quit" },
            buttons);
    }

    [Fact]
    public void MainMenu_DojoPlacement_FallbacksWhenAnchorsMissing()
    {
        // Missing Multiplayer -> place immediately before Timeline (from before or after)
        List<string> noMp = new() { "BTS Dojo", "Singleplayer", "Timeline", "Settings", "Quit" };
        int t1 = UnifiedMenuFlowHelper.ComputeDojoButtonTargetIndex(0, -1, noMp.IndexOf("Timeline"), noMp.IndexOf("Singleplayer"), noMp.Count);
        noMp.RemoveAt(0);
        noMp.Insert(t1, "BTS Dojo");
        Assert.Equal(new[] { "Singleplayer", "BTS Dojo", "Timeline", "Settings", "Quit" }, noMp);

        List<string> noMpEnd = new() { "Singleplayer", "Timeline", "Settings", "Quit", "BTS Dojo" };
        int t2 = UnifiedMenuFlowHelper.ComputeDojoButtonTargetIndex(4, -1, noMpEnd.IndexOf("Timeline"), noMpEnd.IndexOf("Singleplayer"), noMpEnd.Count);
        noMpEnd.RemoveAt(4);
        noMpEnd.Insert(t2, "BTS Dojo");
        Assert.Equal(new[] { "Singleplayer", "BTS Dojo", "Timeline", "Settings", "Quit" }, noMpEnd);

        // Missing Multiplayer & Timeline -> place immediately after Singleplayer
        List<string> onlySp = new() { "Singleplayer", "Settings", "Quit", "BTS Dojo" };
        int t3 = UnifiedMenuFlowHelper.ComputeDojoButtonTargetIndex(3, -1, -1, onlySp.IndexOf("Singleplayer"), onlySp.Count);
        onlySp.RemoveAt(3);
        onlySp.Insert(t3, "BTS Dojo");
        Assert.Equal(new[] { "Singleplayer", "BTS Dojo", "Settings", "Quit" }, onlySp);

        // Missing all anchors or tiny list -> safe 0 clamp
        Assert.Equal(0, UnifiedMenuFlowHelper.ComputeDojoButtonTargetIndex(2, -1, -1, -1, 4));
        Assert.Equal(0, UnifiedMenuFlowHelper.ComputeDojoButtonTargetIndex(0, 0, 0, 0, 1));
    }

    // ---------------------------------------------------------------------
    //  Multiplayer Host eligibility across Standard / Dread / Custom
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(UnifiedLobbyScreenKind.CharacterSelect, LobbyEntryMode.None)]
    [InlineData(UnifiedLobbyScreenKind.CharacterSelect, LobbyEntryMode.HostFriendsWithBots)]
    [InlineData(UnifiedLobbyScreenKind.Dread, LobbyEntryMode.None)]
    [InlineData(UnifiedLobbyScreenKind.Dread, LobbyEntryMode.HostFriendsWithBots)]
    [InlineData(UnifiedLobbyScreenKind.Custom, LobbyEntryMode.None)]
    [InlineData(UnifiedLobbyScreenKind.Custom, LobbyEntryMode.HostFriendsWithBots)]
    public void MultiplayerHost_ShowsInlineBotPanel_EvenFromVanillaMultiplayer(
        UnifiedLobbyScreenKind screen,
        LobbyEntryMode entry)
    {
        Assert.True(UnifiedMenuFlowHelper.IsMultiplayerHostModeSupported(screen));
        Assert.Equal(
            UnifiedPanelBinding.MultiplayerHost,
            UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(screen, UnifiedLobbyNetRole.Host, entry));
    }

    [Theory]
    [InlineData(UnifiedLobbyScreenKind.CharacterSelect, LobbyEntryMode.None)]
    [InlineData(UnifiedLobbyScreenKind.CharacterSelect, LobbyEntryMode.HostFriendsWithBots)]
    [InlineData(UnifiedLobbyScreenKind.Dread, LobbyEntryMode.None)]
    [InlineData(UnifiedLobbyScreenKind.Custom, LobbyEntryMode.None)]
    [InlineData(UnifiedLobbyScreenKind.Custom, LobbyEntryMode.SoloWithBots)]
    public void Clients_NeverShowOrOwnBotPanel(UnifiedLobbyScreenKind screen, LobbyEntryMode entry)
    {
        Assert.Equal(
            UnifiedPanelBinding.None,
            UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(screen, UnifiedLobbyNetRole.Client, entry, stagedSoloBotCount: 2));
    }

    // ---------------------------------------------------------------------
    //  Singleplayer drawer, expansion & launch routing
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(UnifiedLobbyScreenKind.CharacterSelect)]
    [InlineData(UnifiedLobbyScreenKind.Dread)]
    [InlineData(UnifiedLobbyScreenKind.Custom)]
    public void VanillaSingleplayer_StartsCompactWithZeroBots_AndLaunchesPureVanilla(UnifiedLobbyScreenKind screen)
    {
        Assert.Equal(
            UnifiedPanelBinding.SoloDrawer,
            UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(screen, UnifiedLobbyNetRole.Singleplayer, LobbyEntryMode.None, stagedSoloBotCount: 0));
        Assert.True(UnifiedMenuFlowHelper.ShouldRenderCompactSoloDrawer(LobbyEntryMode.None, stagedSoloBotCount: 0));
        Assert.Equal(
            SinglePlayerLaunchTarget.Vanilla,
            UnifiedMenuFlowHelper.ResolveSinglePlayerLaunch(LobbyEntryMode.None, screen, stagedSoloBotCount: 0));
    }

    [Theory]
    [InlineData(UnifiedLobbyScreenKind.CharacterSelect, 1)]
    [InlineData(UnifiedLobbyScreenKind.CharacterSelect, 3)]
    [InlineData(UnifiedLobbyScreenKind.Dread, 1)]
    [InlineData(UnifiedLobbyScreenKind.Dread, 2)]
    [InlineData(UnifiedLobbyScreenKind.Custom, 1)]
    [InlineData(UnifiedLobbyScreenKind.Custom, 3)]
    public void SingleplayerWithBots_ExpandsPanel_AndRoutesToAiParty(UnifiedLobbyScreenKind screen, int botCount)
    {
        Assert.Equal(
            UnifiedPanelBinding.SoloExpanded,
            UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(screen, UnifiedLobbyNetRole.Singleplayer, LobbyEntryMode.None, botCount));
        Assert.False(UnifiedMenuFlowHelper.ShouldRenderCompactSoloDrawer(LobbyEntryMode.None, botCount));
        Assert.Equal(
            SinglePlayerLaunchTarget.AiParty,
            UnifiedMenuFlowHelper.ResolveSinglePlayerLaunch(LobbyEntryMode.None, screen, botCount));
    }

    [Fact]
    public void ProgrammaticSoloWithBots_AlwaysStartsExpanded()
    {
        Assert.Equal(
            UnifiedPanelBinding.SoloExpanded,
            UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(UnifiedLobbyScreenKind.CharacterSelect, UnifiedLobbyNetRole.Singleplayer, LobbyEntryMode.SoloWithBots, 0));
        Assert.False(UnifiedMenuFlowHelper.ShouldRenderCompactSoloDrawer(LobbyEntryMode.SoloWithBots, 0));
    }

    [Fact]
    public void SpireDojo_ShowsBadgeOnlyOnStandardCharacterSelect_AndRoutesToSpireDojo()
    {
        Assert.Equal(
            UnifiedPanelBinding.DojoBadge,
            UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(UnifiedLobbyScreenKind.CharacterSelect, UnifiedLobbyNetRole.Singleplayer, LobbyEntryMode.SpireDojoSolo, 0));
        Assert.Equal(
            SinglePlayerLaunchTarget.SpireDojo,
            UnifiedMenuFlowHelper.ResolveSinglePlayerLaunch(LobbyEntryMode.SpireDojoSolo, UnifiedLobbyScreenKind.CharacterSelect, 0));

        // Never leak the Dojo badge onto Dread or Custom screens.
        Assert.Equal(
            UnifiedPanelBinding.None,
            UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(UnifiedLobbyScreenKind.Dread, UnifiedLobbyNetRole.Singleplayer, LobbyEntryMode.SpireDojoSolo, 0));
        Assert.Equal(
            UnifiedPanelBinding.None,
            UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(UnifiedLobbyScreenKind.Custom, UnifiedLobbyNetRole.Singleplayer, LobbyEntryMode.SpireDojoSolo, 0));
    }

    // ---------------------------------------------------------------------
    //  Slot budget invariant: humans + bots <= 4, bots <= 3
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(1, 4, 3)]
    [InlineData(2, 4, 2)]
    [InlineData(3, 4, 1)]
    [InlineData(4, 4, 0)]
    [InlineData(0, 4, 3)]
    [InlineData(1, 2, 1)]
    [InlineData(2, 2, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(1, 8, 3)]
    public void MaxBotsAllowed_EnforcesPartyAndBotCaps(int humans, int maxPlayers, int expected)
    {
        Assert.Equal(expected, UnifiedMenuFlowHelper.MaxBotsAllowed(humans, maxPlayers));
    }

    [Theory]
    [InlineData(1, 0, 4, false, true)]
    [InlineData(1, 2, 4, false, true)]
    [InlineData(1, 3, 4, false, false)]
    [InlineData(2, 1, 4, false, true)]
    [InlineData(2, 2, 4, false, false)]
    [InlineData(3, 0, 4, false, true)]
    [InlineData(3, 1, 4, false, false)]
    [InlineData(4, 0, 4, false, false)]
    [InlineData(1, 0, 4, true, false)] // locked while host is ready / embarking
    public void CanAddBotToLobby_ChecksBudgetAndLockState(int humans, int bots, int maxPlayers, bool locked, bool expected)
    {
        Assert.Equal(expected, UnifiedMenuFlowHelper.CanAddBotToLobby(humans, bots, maxPlayers, locked));
    }

    // ---------------------------------------------------------------------
    //  Seed, labels & subtitles
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("ABC123", "XYZ", "ABC123")]
    [InlineData("  MYSEED  ", null, "MYSEED")]
    [InlineData("", "LOBBY42", "LOBBY42")]
    [InlineData("   ", "  LOBBY99 ", "LOBBY99")]
    [InlineData(null, null, "")]
    public void ResolveEffectiveSeed_PrefersTextInputThenLobbySeed(string? input, string? lobby, string expected)
    {
        Assert.Equal(expected, UnifiedMenuFlowHelper.ResolveEffectiveSeed(input, lobby));
    }

    [Theory]
    [InlineData(0, "🤖 AI Teammates (0/3)")]
    [InlineData(2, "🤖 AI Teammates (2/3)")]
    [InlineData(9, "🤖 AI Teammates (3/3)")]
    [InlineData(-1, "🤖 AI Teammates (0/3)")]
    public void BuildCompactDrawerLabel_ClampsCount(int count, string expected)
    {
        Assert.Equal(expected, UnifiedMenuFlowHelper.BuildCompactDrawerLabel(count));
    }

    [Theory]
    [InlineData(true, 1, 1, 1, "Standard", "⚙ Custom · 1 mod · 1 Human · 1 AI Teammate")]
    [InlineData(true, 2, 2, 3, "Custom", "⚙ Custom · 3 mods · 2 Human · 2 AI Teammates")]
    [InlineData(false, 1, 2, 0, "Dread", "☠ Custom Dread · A10 · 0 mods · 1 Human · 2 AI Teammates")]
    [InlineData(true, 1, 1, 2, "Blitz", "⚙ Custom Blitz · 2 mods · 1 Human · 1 AI Teammate")]
    public void BuildCustomSubtitle_FormatsModeModsAndSeats(bool isMp, int humans, int bots, int mods, string mode, string expected)
    {
        Assert.Equal(expected, UnifiedMenuFlowHelper.BuildCustomSubtitle(isMp, humans, bots, mods, mode));
    }

    // ---------------------------------------------------------------------
    //  Obstacle-aware sidebar positioning (NCustomRunScreen modifiers column)
    // ---------------------------------------------------------------------

    private const float VpW = 1920f;
    private const float VpH = 1080f;

    [Fact]
    public void CustomPanelPosition_NoObstacles_StaysTopRight()
    {
        (float x, float y) = UnifiedMenuFlowHelper.ResolvePanelPositionAvoidingObstacles(
            332f, 280f, Array.Empty<LobbyUiRect>(), VpW, VpH, margin: 20f, gap: 10f, bottomReserve: 140f);
        Assert.Equal(VpW - 332f - 20f, x);
        Assert.Equal(20f, y);
    }

    [Fact]
    public void CustomPanelPosition_ShiftsLeftOfRightHandModifiersSidebar()
    {
        LobbyUiRect modifiersSidebar = new LobbyUiRect(1460f, 80f, 440f, 800f);
        (float x, float y) = UnifiedMenuFlowHelper.ResolvePanelPositionAvoidingObstacles(
            332f, 280f, new[] { modifiersSidebar }, VpW, VpH, margin: 20f, gap: 10f, bottomReserve: 140f);

        LobbyUiRect placed = new LobbyUiRect(x, y, 332f, 280f);
        Assert.Equal(modifiersSidebar.X - 332f - 10f, x);
        Assert.Equal(20f, y);
        Assert.Equal(0f, placed.OverlapArea(modifiersSidebar));
    }

    [Fact]
    public void CustomPanelPosition_RandomizedLayouts_ZeroOverlapWhenRoomExists()
    {
        Random rng = new Random(20261219);
        for (int trial = 0; trial < 300; trial++)
        {
            List<LobbyUiRect> obs = new List<LobbyUiRect>
            {
                // Right-hand modifiers sidebar + left-hand remote player list
                new LobbyUiRect(1500f, 60f, 400f, 820f),
                new LobbyUiRect(20f, 80f, 280f, 360f),
            };
            if (rng.Next(2) == 0)
            {
                obs.Add(new LobbyUiRect(500f + rng.Next(0, 200), 760f, 600f, 180f));
            }

            (float x, float y) = UnifiedMenuFlowHelper.ResolvePanelPositionAvoidingObstacles(
                332f, 260f, obs, VpW, VpH, margin: 20f, gap: 10f, bottomReserve: 140f);
            LobbyUiRect placed = new LobbyUiRect(x, y, 332f, 260f);

            Assert.True(x >= 19.5f && placed.Right <= VpW - 19.5f, $"trial {trial}: horizontal out of bounds x={x}");
            Assert.True(y >= 19.5f && placed.Bottom <= VpH - 139.5f, $"trial {trial}: vertical out of bounds y={y}");
            Assert.Equal(0f, obs.Sum(o => placed.OverlapArea(o)));
        }
    }
}
