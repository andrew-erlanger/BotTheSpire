using System;
using System.IO;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Offline unit tests for #128 (Unified native Main Menu Continue + Abandon Run for Solo+Bots)
/// and #126 (Clear "Bug" titlebar button text).
/// </summary>
public sealed class MainMenuSingleplayerSlotTests
{
    [Fact]
    public void ResolveSlot_NoSaves_ShowsVanillaSingleplayerNew()
    {
        MainMenuSingleplayerSlotState st = MainMenuSingleplayerSlotHelper.ResolveSlot(
            hasVanillaSave: false,
            hasAiPartySave: false,
            aiAct: 2,
            aiFloor: 24,
            aiPartySize: 4);

        Assert.Equal(MainMenuSingleplayerSlotMode.SingleplayerNew, st.Mode);
        Assert.True(st.ShowSingleplayerButton);
        Assert.False(st.ShowContinueButton);
        Assert.False(st.ShowAbandonButton);
        Assert.False(st.InterceptContinueAndAbandon);
        Assert.Equal("", st.ContinueTooltip);
        Assert.Equal("", st.AbandonTooltip);
        Assert.Equal("", st.HoverHeaderTag);
    }

    [Fact]
    public void ResolveSlot_VanillaOnly_LeavesVanillaUntouched()
    {
        MainMenuSingleplayerSlotState st = MainMenuSingleplayerSlotHelper.ResolveSlot(
            hasVanillaSave: true,
            hasAiPartySave: false,
            aiAct: 1,
            aiFloor: 1,
            aiPartySize: 2);

        Assert.Equal(MainMenuSingleplayerSlotMode.VanillaContinue, st.Mode);
        Assert.False(st.ShowSingleplayerButton);
        Assert.True(st.ShowContinueButton);
        Assert.True(st.ShowAbandonButton);
        Assert.False(st.InterceptContinueAndAbandon);
    }

    [Fact]
    public void ResolveSlot_BothVanillaAndAiSaves_VanillaAlwaysWins()
    {
        MainMenuSingleplayerSlotState st = MainMenuSingleplayerSlotHelper.ResolveSlot(
            hasVanillaSave: true,
            hasAiPartySave: true,
            aiAct: 3,
            aiFloor: 42,
            aiPartySize: 4,
            aiAscension: 10,
            aiIsDread: true,
            aiLineup: "Ironclad · Silent · Defect · Necrobinder");

        Assert.Equal(MainMenuSingleplayerSlotMode.VanillaContinue, st.Mode);
        Assert.False(st.InterceptContinueAndAbandon);
        Assert.True(st.ShowContinueButton);
        Assert.True(st.ShowAbandonButton);
        Assert.False(st.ShowSingleplayerButton);
        Assert.Equal("", st.ContinueTooltip);
    }

    [Fact]
    public void ResolveSlot_AiOnly_UsesNativeContinueAndAbandonWithTooltipsAndModalCopy()
    {
        MainMenuSingleplayerSlotState st = MainMenuSingleplayerSlotHelper.ResolveSlot(
            hasVanillaSave: false,
            hasAiPartySave: true,
            aiAct: 1,
            aiFloor: 7,
            aiPartySize: 4,
            aiAscension: 0,
            aiIsDread: false,
            aiLineup: "Ironclad · Silent · Defect · Regent");

        Assert.Equal(MainMenuSingleplayerSlotMode.AiSquadContinue, st.Mode);
        Assert.False(st.ShowSingleplayerButton);
        Assert.True(st.ShowContinueButton);
        Assert.True(st.ShowAbandonButton);
        Assert.True(st.InterceptContinueAndAbandon);
        Assert.Contains("Continue AI Squad (4P · Act 1 · Floor 7)", st.ContinueTooltip);
        Assert.Contains("Ironclad · Silent · Defect · Regent", st.ContinueTooltip);
        Assert.Equal("Abandon AI Squad Run?", st.AbandonModalTitle);
        Assert.Equal("End your 4P AI Squad run (Act 1 · Floor 7)? This cannot be undone.", st.AbandonModalBody);
        Assert.DoesNotContain("Vanilla", st.AbandonModalBody);
        Assert.DoesNotContain("Dojo", st.AbandonModalBody);
        Assert.Equal("AI Squad (4P)", st.HoverHeaderTag);
    }

    [Fact]
    public void ResolveSlot_AiDreadAndAscension_ClampsBoundsCleanly()
    {
        MainMenuSingleplayerSlotState dread = MainMenuSingleplayerSlotHelper.ResolveSlot(
            hasVanillaSave: false,
            hasAiPartySave: true,
            aiAct: 0,
            aiFloor: -3,
            aiPartySize: 9,
            aiAscension: 4,
            aiIsDread: true);

        Assert.Contains("4P · Dread A10 · Act 1 · Floor 1", dread.ContinueTooltip);
        Assert.Equal("End your 4P AI Squad run (Act 1 · Floor 1)? This cannot be undone.", dread.AbandonModalBody);

        MainMenuSingleplayerSlotState asc = MainMenuSingleplayerSlotHelper.ResolveSlot(
            hasVanillaSave: false,
            hasAiPartySave: true,
            aiAct: 2,
            aiFloor: 20,
            aiPartySize: 1,
            aiAscension: 5);

        Assert.Contains("2P · A5 · Act 2 · Floor 20", asc.ContinueTooltip);
        Assert.Equal("AI Squad (2P)", asc.HoverHeaderTag);
    }

    [Fact]
    public void ResolveAfterAiAbandon_TransitionsCleanlyWithoutTouchingVanilla()
    {
        MainMenuSingleplayerSlotState afterNoVanilla = MainMenuSingleplayerSlotHelper.ResolveAfterAiAbandon(hasVanillaSave: false);
        Assert.Equal(MainMenuSingleplayerSlotMode.SingleplayerNew, afterNoVanilla.Mode);
        Assert.True(afterNoVanilla.ShowSingleplayerButton);
        Assert.False(afterNoVanilla.ShowContinueButton);
        Assert.False(afterNoVanilla.ShowAbandonButton);

        MainMenuSingleplayerSlotState afterWithVanilla = MainMenuSingleplayerSlotHelper.ResolveAfterAiAbandon(hasVanillaSave: true);
        Assert.Equal(MainMenuSingleplayerSlotMode.VanillaContinue, afterWithVanilla.Mode);
        Assert.False(afterWithVanilla.InterceptContinueAndAbandon);
        Assert.True(afterWithVanilla.ShowContinueButton);
    }

    [Theory]
    [InlineData("Dec 24", "AI Squad (4P)", "AI Squad (4P) · Dec 24")]
    [InlineData("", "AI Squad (3P)", "AI Squad (3P)")]
    [InlineData(null, "AI Squad (2P)", "AI Squad (2P)")]
    [InlineData("AI Squad (4P) · Dec 24", "AI Squad (4P)", "AI Squad (4P) · Dec 24")]
    [InlineData("Dec 24", "", "Dec 24")]
    public void FormatContinueRunInfoDateText_TagsWithoutDuplication(string? existing, string tag, string expected)
    {
        Assert.Equal(expected, MainMenuSingleplayerSlotHelper.FormatContinueRunInfoDateText(existing, tag));
    }

    [Theory]
    [InlineData(4, 1, 7, "End your 4P AI Squad run (Act 1 · Floor 7)? This cannot be undone.")]
    [InlineData(2, 3, 42, "End your 2P AI Squad run (Act 3 · Floor 42)? This cannot be undone.")]
    [InlineData(4, 0, 5, "End your AI Squad run? This cannot be undone.")]
    [InlineData(4, 2, 0, "End your AI Squad run? This cannot be undone.")]
    [InlineData(0, 0, 0, "End your AI Squad run? This cannot be undone.")]
    public void FormatAbandonModalBody_UsesCrispCopyWithUnknownFallback(int partySize, int act, int floor, string expected)
    {
        Assert.Equal(expected, MainMenuSingleplayerSlotHelper.FormatAbandonModalBody(partySize, act, floor));
    }

    [Fact]
    public void SourceWiring_MainMenuHooks_SoloHint_AndBugTitlebarLabel()
    {
        string repoRoot = FindRepoRoot();
        string bridge = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Net/HybridHostBridge.cs"));
        string lobby = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Ui/NativeLobbyBotPanel.cs"));
        string deck = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Ui/AiLobbyOverlay.Deck.cs"));
        string dev = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/DevApi/DevWidgetRegistry.cs"));

        Assert.Contains("nameof(NMainMenu.OnSubmenuStackChanged)", bridge);
        Assert.Contains("nameof(NMainMenu.OnContinueButtonPressed)", bridge);
        Assert.Contains("nameof(NMainMenu.OnAbandonRunButtonPressed)", bridge);
        Assert.Contains("nameof(NMainMenu.MainMenuButtonFocused)", bridge);
        Assert.Contains("MainMenuSingleplayerSlotController.ApplySlot", bridge);

        Assert.Contains("MainMenuSingleplayerSlotHelper.SoloDrawerSaveHintText", lobby);
        Assert.Equal("Add 1–3 AI teammates to play with a bot squad.", MainMenuSingleplayerSlotHelper.SoloDrawerSaveHintText);
        Assert.DoesNotContain("Vanilla", MainMenuSingleplayerSlotHelper.SoloDrawerSaveHintText);

        Assert.Contains("MakeTitlebarButton(\"Bug\", \"Report a BotTheSpire bug (captures unobstructed screenshot)\"", deck);
        Assert.DoesNotContain("MakeTitlebarButton(\"🐞\"", deck);
        Assert.Contains("\"deck.btn.bug\"", deck);

        Assert.Contains("\"menu.btn.continue\"", dev);
        Assert.Contains("\"menu.btn.abandon\"", dev);
        Assert.Contains("\"menu.btn.singleplayer\"", dev);
        Assert.Contains("\"menu.abandon_modal.confirm\"", dev);
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "mod", "BotTheSpire"))) return dir;
            DirectoryInfo? parent = Directory.GetParent(dir);
            if (parent == null) break;
            dir = parent.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate repo root from " + AppContext.BaseDirectory);
    }
}
