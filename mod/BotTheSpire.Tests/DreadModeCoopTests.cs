using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Net;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Offline xUnit coverage for Dread Mode multiplayer-with-bots (<see cref="DreadModeLobbyHelper"/>):
/// panel routing for NDreadScreen host / solo / client lobbies, the A10 lock, the concrete-character guard that keeps
/// <c>StartRunLobby.BeginRunLocally</c> from throwing in Dread, solo Standard ⇄ Dread switch gating, and the
/// obstacle-aware panel placement that keeps the AI Squad panel off Dread's Info / chain / score / Embark controls.
/// </summary>
public sealed class DreadModeCoopTests
{
    private static readonly string[] AllChars = { "IRONCLAD", "SILENT", "REGENT", "NECROBINDER", "DEFECT" };

    // ---------------------------------------------------------------------
    //  Panel binding routing
    // ---------------------------------------------------------------------

    [Fact]
    public void DreadHost_FromHostFriendsWithBots_BindsMultiplayerPanel()
    {
        Assert.Equal(StartLobbyPanelBinding.MultiplayerHost,
            DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.Dread, StartLobbyNetRole.Host, LobbyEntryMode.HostFriendsWithBots));
    }

    [Theory]
    [InlineData(LobbyEntryMode.None)]
    [InlineData(LobbyEntryMode.SoloWithBots)]
    [InlineData(LobbyEntryMode.SpireDojoSolo)]
    public void DreadHost_FromAnyOtherEntry_StaysVanilla(LobbyEntryMode entry)
    {
        Assert.Equal(StartLobbyPanelBinding.None,
            DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.Dread, StartLobbyNetRole.Host, entry));
    }

    [Fact]
    public void DreadSolo_FromSoloWithBots_BindsSoloStaging()
    {
        Assert.Equal(StartLobbyPanelBinding.SoloStaging,
            DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.Dread, StartLobbyNetRole.Singleplayer, LobbyEntryMode.SoloWithBots));
    }

    [Fact]
    public void DreadSolo_VanillaEntry_StaysUntouched()
    {
        Assert.Equal(StartLobbyPanelBinding.None,
            DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.Dread, StartLobbyNetRole.Singleplayer, LobbyEntryMode.None));
    }

    [Fact]
    public void SpireDojo_NeverBindsOnDreadScreen_ButStillBindsOnCharacterSelect()
    {
        Assert.Equal(StartLobbyPanelBinding.None,
            DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.Dread, StartLobbyNetRole.Singleplayer, LobbyEntryMode.SpireDojoSolo));
        Assert.Equal(StartLobbyPanelBinding.SoloStaging,
            DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.CharacterSelect, StartLobbyNetRole.Singleplayer, LobbyEntryMode.SpireDojoSolo));
    }

    [Theory]
    [InlineData(StartLobbyScreenKind.Dread, LobbyEntryMode.HostFriendsWithBots)]
    [InlineData(StartLobbyScreenKind.Dread, LobbyEntryMode.SoloWithBots)]
    [InlineData(StartLobbyScreenKind.CharacterSelect, LobbyEntryMode.HostFriendsWithBots)]
    [InlineData(StartLobbyScreenKind.CharacterSelect, LobbyEntryMode.None)]
    public void Clients_NeverOwnTheBotPanel(StartLobbyScreenKind screen, LobbyEntryMode entry)
    {
        Assert.Equal(StartLobbyPanelBinding.None,
            DreadModeLobbyHelper.ResolvePanelBinding(screen, StartLobbyNetRole.Client, entry));
    }

    [Fact]
    public void Routing_MatchesCharacterSelectForEveryRoleAndEntry_ExceptDojoOnDread()
    {
        foreach (StartLobbyNetRole role in Enum.GetValues<StartLobbyNetRole>())
        {
            foreach (LobbyEntryMode entry in Enum.GetValues<LobbyEntryMode>())
            {
                StartLobbyPanelBinding cs = DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.CharacterSelect, role, entry);
                StartLobbyPanelBinding dread = DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.Dread, role, entry);
                if (role == StartLobbyNetRole.Singleplayer && entry == LobbyEntryMode.SpireDojoSolo)
                {
                    Assert.Equal(StartLobbyPanelBinding.SoloStaging, cs);
                    Assert.Equal(StartLobbyPanelBinding.None, dread);
                }
                else
                {
                    Assert.Equal(cs, dread);
                }
            }
        }
    }

    [Fact]
    public void Routing_IsConsistentWithLobbyEntryPolicy()
    {
        foreach (LobbyEntryMode entry in Enum.GetValues<LobbyEntryMode>())
        {
            bool panel = LobbyEntryPolicy.ShouldShowBotPanel(entry, isMpLoadWithBots: false);
            StartLobbyPanelBinding host = DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.Dread, StartLobbyNetRole.Host, entry);
            StartLobbyPanelBinding solo = DreadModeLobbyHelper.ResolvePanelBinding(StartLobbyScreenKind.Dread, StartLobbyNetRole.Singleplayer, entry);
            if (!panel)
            {
                Assert.Equal(StartLobbyPanelBinding.None, host);
                Assert.Equal(StartLobbyPanelBinding.None, solo);
            }
        }
    }

    // ---------------------------------------------------------------------
    //  Game mode / ascension
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("Dread", true)]
    [InlineData("dread", true)]
    [InlineData(" Dread ", true)]
    [InlineData("Standard", false)]
    [InlineData("Blitz", false)]
    [InlineData("Daily", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsDreadGameMode_MatchesEnumName(string? name, bool expected)
    {
        Assert.Equal(expected, DreadModeLobbyHelper.IsDreadGameMode(name));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(-5)]
    [InlineData(20)]
    public void Dread_AlwaysForcesAscension10(int requested)
    {
        Assert.Equal(10, DreadModeLobbyHelper.EffectiveAscension(dread: true, requested));
        Assert.Equal(DreadModeLobbyHelper.DreadAscension, DreadModeLobbyHelper.EffectiveAscension(dread: true, requested));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(7, 7)]
    [InlineData(10, 10)]
    [InlineData(-1, 0)]
    [InlineData(25, 10)]
    public void Standard_ClampsAscension0To10(int requested, int expected)
    {
        Assert.Equal(expected, DreadModeLobbyHelper.EffectiveAscension(dread: false, requested));
    }

    // ---------------------------------------------------------------------
    //  Concrete-character guard (Dread throws on Random / Rotating seats)
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("IRONCLAD", true)]
    [InlineData("SILENT", true)]
    [InlineData("necrobinder", true)]
    [InlineData("RANDOM_CHARACTER", false)]
    [InlineData("ROTATING_CHARACTER", false)]
    [InlineData("random_character", false)]
    [InlineData("NONE", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsConcreteCharacterEntry_RejectsPseudoCharacters(string? entry, bool expected)
    {
        Assert.Equal(expected, DreadModeLobbyHelper.IsConcreteCharacterEntry(entry));
    }

    [Fact]
    public void ResolveHuman_PrefersLobbyConcreteCharacter_OverRotatingButton()
    {
        // Dread's rotating button: selected = ROTATING_CHARACTER, lobby local player = concrete next-rotation char.
        Assert.Equal("REGENT", DreadModeLobbyHelper.ResolveHumanCharacterEntry("REGENT", "ROTATING_CHARACTER", "IRONCLAD"));
    }

    [Fact]
    public void ResolveHuman_FallsBackToSelectedThenConfig()
    {
        Assert.Equal("SILENT", DreadModeLobbyHelper.ResolveHumanCharacterEntry(null, "silent", "IRONCLAD"));
        Assert.Equal("DEFECT", DreadModeLobbyHelper.ResolveHumanCharacterEntry("RANDOM_CHARACTER", "ROTATING_CHARACTER", "defect"));
        Assert.Equal("IRONCLAD", DreadModeLobbyHelper.ResolveHumanCharacterEntry(null, null, ""));
        Assert.Equal("IRONCLAD", DreadModeLobbyHelper.ResolveHumanCharacterEntry(null, null, "ROTATING_CHARACTER"));
    }

    [Fact]
    public void PickBotCharacter_HonorsUnusedConfiguredPreference()
    {
        string? pick = DreadModeLobbyHelper.PickBotCharacter(AllChars, new[] { "IRONCLAD" }, new[] { "IRONCLAD", "DEFECT", "SILENT" });
        Assert.Equal("DEFECT", pick);
    }

    [Fact]
    public void PickBotCharacter_SkipsPseudoPreferences()
    {
        string? pick = DreadModeLobbyHelper.PickBotCharacter(AllChars, new[] { "IRONCLAD" }, new[] { "RANDOM_CHARACTER", "ROTATING_CHARACTER", "REGENT" });
        Assert.Equal("REGENT", pick);
    }

    [Fact]
    public void PickBotCharacter_FirstUnusedWhenNoPreferenceFits()
    {
        string? pick = DreadModeLobbyHelper.PickBotCharacter(AllChars, new[] { "IRONCLAD", "SILENT" }, new[] { "silent", "ironclad" });
        Assert.Equal("REGENT", pick);
    }

    [Fact]
    public void PickBotCharacter_DuplicatesAllowedWhenEverythingIsUsed()
    {
        string? pick = DreadModeLobbyHelper.PickBotCharacter(AllChars, AllChars, null);
        Assert.Equal("IRONCLAD", pick);
    }

    [Fact]
    public void PickBotCharacter_NeverReturnsPseudoCharacters()
    {
        string[] withPseudo = { "RANDOM_CHARACTER", "ROTATING_CHARACTER", "SILENT" };
        Assert.Equal("SILENT", DreadModeLobbyHelper.PickBotCharacter(withPseudo, null, null));
        Assert.Equal("SILENT", DreadModeLobbyHelper.PickBotCharacter(withPseudo, new[] { "SILENT" }, null));
        Assert.Null(DreadModeLobbyHelper.PickBotCharacter(new[] { "RANDOM_CHARACTER" }, null, null));
        Assert.Null(DreadModeLobbyHelper.PickBotCharacter(Array.Empty<string>(), null, null));
    }

    [Fact]
    public void PickBotCharacter_FillingAFourSeatDreadLobby_IsAlwaysConcrete()
    {
        // Host + 1 friend + 2 bots, bots picked sequentially like NativeLobbyBotPanel.OnAddBotPressed.
        List<string> lobby = new List<string> { "IRONCLAD", "SILENT" };
        for (int i = 0; i < 2; i++)
        {
            string? pick = DreadModeLobbyHelper.PickBotCharacter(AllChars, lobby, new[] { "SILENT", "DEFECT", "REGENT" });
            Assert.NotNull(pick);
            Assert.True(DreadModeLobbyHelper.IsConcreteCharacterEntry(pick));
            lobby.Add(pick!);
        }
        Assert.Equal(new[] { "IRONCLAD", "SILENT", "DEFECT", "REGENT" }, lobby);
    }

    // ---------------------------------------------------------------------
    //  Solo Standard ⇄ Dread switch
    // ---------------------------------------------------------------------

    [Fact]
    public void SoloSwitch_OfferedOnlyOnDreadBuildWithEpochInSoloWithBots()
    {
        Assert.True(DreadModeLobbyHelper.ShouldOfferSoloDreadSwitch(true, true, LobbyEntryMode.SoloWithBots, launching: false));
        Assert.False(DreadModeLobbyHelper.ShouldOfferSoloDreadSwitch(false, true, LobbyEntryMode.SoloWithBots, launching: false)); // v0.111.1
        Assert.False(DreadModeLobbyHelper.ShouldOfferSoloDreadSwitch(true, false, LobbyEntryMode.SoloWithBots, launching: false)); // locked
        Assert.False(DreadModeLobbyHelper.ShouldOfferSoloDreadSwitch(true, true, LobbyEntryMode.SoloWithBots, launching: true));
        Assert.False(DreadModeLobbyHelper.ShouldOfferSoloDreadSwitch(true, true, LobbyEntryMode.SpireDojoSolo, launching: false));
        Assert.False(DreadModeLobbyHelper.ShouldOfferSoloDreadSwitch(true, true, LobbyEntryMode.HostFriendsWithBots, launching: false));
        Assert.False(DreadModeLobbyHelper.ShouldOfferSoloDreadSwitch(true, true, LobbyEntryMode.None, launching: false));
    }

    [Fact]
    public void SoloSwitch_LabelShowsTargetMode()
    {
        Assert.Contains("Dread", DreadModeLobbyHelper.SoloModeSwitchLabel(currentlyDread: false));
        Assert.Contains("Standard", DreadModeLobbyHelper.SoloModeSwitchLabel(currentlyDread: true));
        Assert.Contains("A10", DreadModeLobbyHelper.SoloModeSwitchTooltip(currentlyDread: false));
        Assert.Contains("Standard", DreadModeLobbyHelper.SoloModeSwitchTooltip(currentlyDread: true));
    }

    [Theory]
    [InlineData(2, 1, "☠ DREAD · A10 · 2 Human · 1 AI Teammate")]
    [InlineData(1, 3, "☠ DREAD · A10 · 1 Human · 3 AI Teammates")]
    [InlineData(1, 0, "☠ DREAD · A10 · 1 Human · 0 AI Teammates")]
    [InlineData(-1, -2, "☠ DREAD · A10 · 0 Human · 0 AI Teammates")]
    public void DreadSubtitle_IsCrispAndClamped(int humans, int bots, string expected)
    {
        Assert.Equal(expected, DreadModeLobbyHelper.BuildDreadSubtitle(humans, bots));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void Panel_StepsAsideForDisclaimerOrChainAnimation(bool disclaimer, bool chain, bool hide)
    {
        Assert.Equal(hide, DreadModeLobbyHelper.ShouldHidePanelForDreadOverlay(disclaimer, chain));
    }

    // ---------------------------------------------------------------------
    //  Obstacle-aware panel placement (1920x1080, panel column at the right edge)
    // ---------------------------------------------------------------------

    private const float VpW = 1920f;
    private const float VpH = 1080f;
    private static readonly LobbyUiRect Panel = new LobbyUiRect(1568f, 20f, 332f, 300f);

    private static float Place(params LobbyUiRect[] obstacles) =>
        DreadModeLobbyHelper.ResolvePanelTopY(Panel, obstacles, VpW, VpH, margin: 20f, gap: 10f, bottomReserve: 140f);

    [Fact]
    public void Placement_NoObstacles_StaysTopRight()
    {
        Assert.Equal(20f, Place());
        Assert.Equal(20f, DreadModeLobbyHelper.ResolvePanelTopY(Panel, null, VpW, VpH, 20f, 10f, 140f));
    }

    [Fact]
    public void Placement_ObstacleInOtherColumn_IsIgnored()
    {
        // Remote player list on the left, Back button bottom-left.
        Assert.Equal(20f, Place(new LobbyUiRect(40f, 120f, 360f, 420f), new LobbyUiRect(20f, 960f, 200f, 90f)));
    }

    [Fact]
    public void Placement_SlidesBelowTopRightInfoButton()
    {
        LobbyUiRect info = new LobbyUiRect(1800f, 24f, 96f, 96f);
        float y = Place(info);
        Assert.Equal(info.Bottom + 10f, y);
        Assert.Equal(0f, Panel.WithY(y).OverlapArea(info));
    }

    [Fact]
    public void Placement_ClearsStackedInfoAndScoreBlocks()
    {
        LobbyUiRect info = new LobbyUiRect(1800f, 24f, 96f, 96f);
        LobbyUiRect score = new LobbyUiRect(1600f, 130f, 300f, 120f);
        float y = Place(info, score);
        Assert.Equal(score.Bottom + 10f, y);
        Assert.Equal(0f, Panel.WithY(y).OverlapArea(info));
        Assert.Equal(0f, Panel.WithY(y).OverlapArea(score));
    }

    [Fact]
    public void Placement_NeverPushesIntoEmbarkReserve_ChoosesLeastOverlap()
    {
        // A tall right-column block leaves no collision-free slot above the bottom reserve.
        LobbyUiRect tall = new LobbyUiRect(1600f, 0f, 300f, 800f);
        float y = Place(tall);
        Assert.True(y + Panel.H <= VpH, "panel must stay on screen");
        Assert.Equal(20f, y); // below the block would spill past the Embark reserve, so least-overlap keeps the top
    }

    [Fact]
    public void Placement_IgnoresFullScreenContainersAndEmptyOrOffscreenRects()
    {
        LobbyUiRect fullScreen = new LobbyUiRect(0f, 0f, VpW, VpH);
        LobbyUiRect empty = new LobbyUiRect(1700f, 30f, 0f, 0f);
        LobbyUiRect offscreen = new LobbyUiRect(2500f, 30f, 100f, 100f);
        LobbyUiRect nan = new LobbyUiRect(float.NaN, float.NaN, 50f, 50f);
        Assert.Equal(20f, Place(fullScreen, empty, offscreen, nan));
    }

    [Fact]
    public void Placement_IsOrderIndependent()
    {
        LobbyUiRect a = new LobbyUiRect(1800f, 24f, 96f, 96f);
        LobbyUiRect b = new LobbyUiRect(1600f, 130f, 300f, 120f);
        LobbyUiRect c = new LobbyUiRect(40f, 120f, 360f, 420f);
        Assert.Equal(Place(a, b, c), Place(c, b, a));
        Assert.Equal(Place(a, b, c), Place(b, a, c));
    }

    [Fact]
    public void Placement_RandomizedLayouts_NeverOverlapWhenAFreeSlotExists()
    {
        Random rng = new Random(20261217);
        for (int trial = 0; trial < 400; trial++)
        {
            int n = rng.Next(0, 5);
            List<LobbyUiRect> obs = new List<LobbyUiRect>(n);
            for (int i = 0; i < n; i++)
            {
                float w = 40f + (float)rng.NextDouble() * 260f;
                float h = 30f + (float)rng.NextDouble() * 160f;
                float x = 1300f + (float)rng.NextDouble() * 600f;
                float yy = (float)rng.NextDouble() * 500f;
                obs.Add(new LobbyUiRect(x, yy, w, h));
            }
            float y = DreadModeLobbyHelper.ResolvePanelTopY(Panel, obs, VpW, VpH, 20f, 10f, 140f);
            LobbyUiRect placed = Panel.WithY(y);
            float overlap = obs.Sum(o => placed.OverlapArea(o));

            // With every obstacle above y=690 a collision-free slot always exists inside the 940px budget.
            bool freeSlotExists = obs.All(o => o.Bottom + 10f + Panel.H <= VpH - 140f + 0.5f);
            if (freeSlotExists)
            {
                Assert.True(overlap <= 0f, $"trial {trial}: overlap {overlap} at y={y}");
                Assert.True(placed.Bottom <= VpH - 140f + 0.5f, $"trial {trial}: spilled into Embark reserve (y={y})");
            }
            Assert.True(y >= 20f, $"trial {trial}: above top margin (y={y})");
        }
    }

    [Fact]
    public void UiRect_OverlapMath()
    {
        LobbyUiRect a = new LobbyUiRect(0f, 0f, 10f, 10f);
        Assert.Equal(25f, a.OverlapArea(new LobbyUiRect(5f, 5f, 10f, 10f)));
        Assert.Equal(0f, a.OverlapArea(new LobbyUiRect(10f, 0f, 10f, 10f))); // touching edges do not overlap
        Assert.True(a.OverlapsColumn(9f, 20f));
        Assert.False(a.OverlapsColumn(10f, 20f));
        Assert.True(new LobbyUiRect(0f, 0f, 0.2f, 10f).IsEmpty);
    }
}
