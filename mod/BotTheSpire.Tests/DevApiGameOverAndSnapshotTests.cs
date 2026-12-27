using System;
using System.IO;
using System.Linq;
using BotTheSpire.DevApi;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class DevApiGameOverAndSnapshotTests
{
    [Theory]
    [InlineData("RestSite", "Campfire")]
    [InlineData("restsite", "Campfire")]
    [InlineData("RestSiteRoom", "Campfire")]
    [InlineData("Campfire", "Campfire")]
    [InlineData("rest", "Campfire")]
    [InlineData("Combat", "Combat")]
    [InlineData("CombatRoom", "Combat")]
    [InlineData("CardReward", "CardReward")]
    [InlineData("Shop", "Shop")]
    [InlineData("MerchantRoom", "Shop")]
    [InlineData("Event", "Event")]
    [InlineData("Map", "Map")]
    [InlineData("Relic", "Relic")]
    [InlineData("CardSelect", "CardSelect")]
    [InlineData("Bundle", "Bundle")]
    [InlineData("Reward", "Reward")]
    [InlineData("UnknownThing", "None")]
    [InlineData("", "None")]
    [InlineData(null, "None")]
    public void NormalizeDecisionSurfaceToken_MapsRestSiteAndVariantsCleanly(string? raw, string expected)
    {
        Assert.Equal(expected, DevLifecycleAndTelemetryHelper.NormalizeDecisionSurfaceToken(raw));
    }

    [Fact]
    public void SelectMeaningfulAnchorName_WalksPastGenericHitboxNodes()
    {
        Assert.True(DevLifecycleAndTelemetryHelper.IsGenericHitboxNodeName("HITBOX"));
        Assert.True(DevLifecycleAndTelemetryHelper.IsGenericHitboxNodeName("Hitbox"));
        Assert.True(DevLifecycleAndTelemetryHelper.IsGenericHitboxNodeName("  "));
        Assert.False(DevLifecycleAndTelemetryHelper.IsGenericHitboxNodeName("NCardHolder"));

        Assert.Equal(
            "NHandCardHolder",
            DevLifecycleAndTelemetryHelper.SelectMeaningfulAnchorName(
                new[] { "Hitbox", "NHandCardHolder", "Hand" },
                fallback: "HITBOX"));

        Assert.Equal(
            "NCreature",
            DevLifecycleAndTelemetryHelper.SelectMeaningfulAnchorName(
                new[] { "HITBOX", "hitbox", "NCreature" },
                fallback: "HITBOX"));

        Assert.Equal(
            "FallbackControl",
            DevLifecycleAndTelemetryHelper.SelectMeaningfulAnchorName(
                new[] { "Hitbox", "" },
                fallback: "FallbackControl"));
    }

    [Fact]
    public void ShouldExposeBossActChangeProceed_BlocksMapRewardsVictoryAndAlreadyTriggeredLoops()
    {
        // Clean post-boss combat room with unclicked proceed and fresh act index -> allowed.
        Assert.True(DevLifecycleAndTelemetryHelper.ShouldExposeBossActChangeProceed(
            isBossCombatRoom: true,
            isVictoryRoom: false,
            isMapOpen: false,
            isCombatInProgress: false,
            hasRewardsOverlay: false,
            currentActIndex: 2,
            lastTransitioningActIndex: -1,
            localPlayerReady: false));

        // Blocked on Map (fixes live-e2e-latest.json step 7 -> 8 loop).
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeBossActChangeProceed(
            isBossCombatRoom: true,
            isVictoryRoom: false,
            isMapOpen: true,
            isCombatInProgress: false,
            hasRewardsOverlay: false,
            currentActIndex: 2,
            lastTransitioningActIndex: -1,
            localPlayerReady: false));

        // Blocked when act transition was already attempted for this act index (godot.log line 904).
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeBossActChangeProceed(
            isBossCombatRoom: true,
            isVictoryRoom: false,
            isMapOpen: false,
            isCombatInProgress: false,
            hasRewardsOverlay: false,
            currentActIndex: 2,
            lastTransitioningActIndex: 2,
            localPlayerReady: false));

        // Blocked when local player already voted ready.
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeBossActChangeProceed(
            isBossCombatRoom: true,
            isVictoryRoom: false,
            isMapOpen: false,
            isCombatInProgress: false,
            hasRewardsOverlay: false,
            currentActIndex: 2,
            lastTransitioningActIndex: -1,
            localPlayerReady: true));

        // Blocked in Victory room, active Combat, Rewards overlay, or non-Boss room.
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeBossActChangeProceed(true, true, false, false, false, 2, -1, false));
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeBossActChangeProceed(true, false, false, true, false, 2, -1, false));
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeBossActChangeProceed(true, false, false, false, true, 2, -1, false));
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeBossActChangeProceed(false, false, false, false, false, 2, -1, false));
    }

    [Fact]
    public void ResolveAbandonStrategy_NeverHangsAndHandlesGameOverOverlay()
    {
        Assert.Equal(
            DevAbandonStrategy.NotInRun,
            DevLifecycleAndTelemetryHelper.ResolveAbandonStrategy(false, false, false, deleteSave: false));
        Assert.Equal(
            DevAbandonStrategy.NotInRun,
            DevLifecycleAndTelemetryHelper.ResolveAbandonStrategy(true, false, false, deleteSave: true));

        // On NGameOverScreen (even if rm.IsInProgress is false) or active/THE_ARCHITECT run,
        // always exit cleanly to Main Menu without calling hanging RunManager.Abandon().
        Assert.Equal(
            DevAbandonStrategy.DeleteSaveAndReturnToMainMenu,
            DevLifecycleAndTelemetryHelper.ResolveAbandonStrategy(true, rmIsInProgress: true, hasGameOverOverlay: true, deleteSave: true));
        Assert.Equal(
            DevAbandonStrategy.DeleteSaveAndReturnToMainMenu,
            DevLifecycleAndTelemetryHelper.ResolveAbandonStrategy(true, rmIsInProgress: false, hasGameOverOverlay: true, deleteSave: true));
        Assert.Equal(
            DevAbandonStrategy.ReturnToMainMenu,
            DevLifecycleAndTelemetryHelper.ResolveAbandonStrategy(true, rmIsInProgress: true, hasGameOverOverlay: false, deleteSave: false));
    }

    [Fact]
    public void ShouldResetRunBeforeLoadScenario_HandlesGameOverHasRunEndedAndForceAbandon()
    {
        // Clean Main Menu: nothing to reset.
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldResetRunBeforeLoadScenario(
            rmIsInProgress: false, isGameOver: false, hasRunEnded: false, hasGameOverOverlay: false, forceAbandon: false));

        // Normal active run without force_abandon: reuse run directly.
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldResetRunBeforeLoadScenario(
            rmIsInProgress: true, isGameOver: false, hasRunEnded: false, hasGameOverOverlay: false, forceAbandon: false));

        // Normal active run WITH force_abandon: cleanly exit first.
        Assert.True(DevLifecycleAndTelemetryHelper.ShouldResetRunBeforeLoadScenario(
            rmIsInProgress: true, isGameOver: false, hasRunEnded: false, hasGameOverOverlay: false, forceAbandon: true));

        // Ended / GameOver run still attached to RunManager: cleanly exit first (prevents 409 RUN_IN_PROGRESS).
        Assert.True(DevLifecycleAndTelemetryHelper.ShouldResetRunBeforeLoadScenario(
            rmIsInProgress: true, isGameOver: true, hasRunEnded: false, hasGameOverOverlay: false, forceAbandon: false));
        Assert.True(DevLifecycleAndTelemetryHelper.ShouldResetRunBeforeLoadScenario(
            rmIsInProgress: true, isGameOver: false, hasRunEnded: true, hasGameOverOverlay: false, forceAbandon: false));
        Assert.True(DevLifecycleAndTelemetryHelper.ShouldResetRunBeforeLoadScenario(
            rmIsInProgress: false, isGameOver: false, hasRunEnded: false, hasGameOverOverlay: true, forceAbandon: false));
    }

    [Fact]
    public void ArchitectFallbackProceed_WaitsGracePeriodAndSkipsWhenOptionsExist()
    {
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeArchitectFallbackProceed(
            isVictoryOrArchitectEvent: true, unlockedOptionCount: 1, hasRunEnded: false, elapsedEmptyMs: 10_000L));
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeArchitectFallbackProceed(
            isVictoryOrArchitectEvent: true, unlockedOptionCount: 0, hasRunEnded: true, elapsedEmptyMs: 10_000L));
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeArchitectFallbackProceed(
            isVictoryOrArchitectEvent: false, unlockedOptionCount: 0, hasRunEnded: false, elapsedEmptyMs: 10_000L));
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldExposeArchitectFallbackProceed(
            isVictoryOrArchitectEvent: true, unlockedOptionCount: 0, hasRunEnded: false, elapsedEmptyMs: 1_000L));
        Assert.True(DevLifecycleAndTelemetryHelper.ShouldExposeArchitectFallbackProceed(
            isVictoryOrArchitectEvent: true, unlockedOptionCount: 0, hasRunEnded: false, elapsedEmptyMs: 2_500L));
    }

    [Theory]
    [InlineData("close", true, "close")]
    [InlineData("dismiss", true, "close")]
    [InlineData("hide", false, "close")]
    [InlineData("open", false, "open")]
    [InlineData("show", true, "open")]
    [InlineData("toggle", true, "close")]
    [InlineData("toggle", false, "open")]
    [InlineData("click", true, "close")]
    [InlineData("click", false, "open")]
    [InlineData("bogus", true, null)]
    public void ResolveFilmRoomModalInvokeAction_HandlesAllModalVerbs(string action, bool isShowing, string? expected)
    {
        Assert.Equal(expected, DevLifecycleAndTelemetryHelper.ResolveFilmRoomModalInvokeAction(action, isShowing));
    }

    [Theory]
    [InlineData(null, "click")]
    [InlineData("", "click")]
    [InlineData("click", "click")]
    [InlineData("select", "select")]
    [InlineData("SELECT", "select")]
    [InlineData("close", null)]
    [InlineData("bogus", null)]
    public void ResolveFilmRoomTabInvokeAction_AcceptsClickAndSelectOnly(string? action, string? expected)
    {
        Assert.Equal(expected, DevLifecycleAndTelemetryHelper.ResolveFilmRoomTabInvokeAction(action));
    }

    [Fact]
    public void PopThenCleanUpLobby_PopsWithLiveLobbyFirst_AndCleansUpOnlyIfStillBound()
    {
        // Normal STS2 path: OnSubmenuClosed() sees live _lobby and clears it during Pop().
        var log = new System.Collections.Generic.List<string>();
        bool hasLobby = true;
        Exception? ex = DevLifecycleAndTelemetryHelper.PopThenCleanUpLobby(
            pop: () =>
            {
                Assert.True(hasLobby);
                log.Add("pop");
                hasLobby = false;
            },
            hasLobbyAfterPop: () => hasLobby,
            cleanUpIfStillBound: () => log.Add("cleanup"));
        Assert.Null(ex);
        Assert.Equal(new[] { "pop" }, log);

        // Residual lobby path: Pop() leaves _lobby bound -> fallback cleanup executes afterwards.
        log.Clear();
        hasLobby = true;
        ex = DevLifecycleAndTelemetryHelper.PopThenCleanUpLobby(
            pop: () => log.Add("pop"),
            hasLobbyAfterPop: () => hasLobby,
            cleanUpIfStillBound: () =>
            {
                log.Add("cleanup");
                hasLobby = false;
            });
        Assert.Null(ex);
        Assert.Equal(new[] { "pop", "cleanup" }, log);

        // Throwing Pop() path: error returned without crashing, fallback cleanup still runs if bound.
        log.Clear();
        hasLobby = true;
        var boom = new InvalidOperationException("boom");
        ex = DevLifecycleAndTelemetryHelper.PopThenCleanUpLobby(
            pop: () =>
            {
                log.Add("pop");
                throw boom;
            },
            hasLobbyAfterPop: () => hasLobby,
            cleanUpIfStillBound: () =>
            {
                log.Add("cleanup");
                hasLobby = false;
            });
        Assert.Same(boom, ex);
        Assert.Equal(new[] { "pop", "cleanup" }, log);
    }

    [Fact]
    public void ScenarioSpec_ParsesForceAbandonAndRejectsNonBoolean()
    {
        DevScenarioParseResult ok = DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"boss_1hp\",\"force_abandon\":true}");
        Assert.True(ok.Ok);
        Assert.Equal(true, ok.Request!.ForceAbandon);

        DevScenarioParseResult bad = DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"boss_1hp\",\"force_abandon\":\"yes\"}");
        Assert.False(bad.Ok);
        Assert.Equal(DevApiErrorCodes.ValidationFailed, bad.ErrorCode);

        string specJson = DevApiOpenApi.BuildSpecJson("http://127.0.0.1:47805", "0.2.2", "v0.115.0");
        Assert.Contains("\"force_abandon\"", specJson, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildEventOptionActionKey_AlignsWithAutopilotCanonicalKey()
    {
        // Regression for #64: NEventOptionButton must match TutorWhatIfController's EVENT:CHOOSEOPTION:{idx}:0.
        Assert.Equal("EVENT:CHOOSEOPTION:2:0", DevLifecycleAndTelemetryHelper.BuildEventOptionActionKey(2, isProceed: false));
        Assert.Equal("EVENT:CHOOSEOPTION:0:0", DevLifecycleAndTelemetryHelper.BuildEventOptionActionKey(0, isProceed: false));
        Assert.Equal("EVENT:CHOOSEOPTION:0:0", DevLifecycleAndTelemetryHelper.BuildEventOptionActionKey(-3, isProceed: false));
        Assert.Equal("EVENT:PROCEED:0:0", DevLifecycleAndTelemetryHelper.BuildEventOptionActionKey(0, isProceed: true));
        Assert.Equal("EVENT:PROCEED:1:0", DevLifecycleAndTelemetryHelper.BuildEventOptionActionKey(1, isProceed: true));
    }

    [Fact]
    public void BuildPotionAndShopPillActionKeys_MatchCanonicalControllerKeys()
    {
        // Regression for #71: potion model key when occupied, USEPOTION:IDX fallback when model cleared.
        Assert.Equal("USEPOTION:POT:MAZALETHS_GIFT", DevLifecycleAndTelemetryHelper.BuildPotionPillActionKey("mazaleths_gift", 0));
        Assert.Equal("USEPOTION:IDX:0", DevLifecycleAndTelemetryHelper.BuildPotionPillActionKey(null, 0));
        Assert.Equal("USEPOTION:IDX:2", DevLifecycleAndTelemetryHelper.BuildPotionPillActionKey("  ", 2));
        Assert.Equal("", DevLifecycleAndTelemetryHelper.BuildPotionPillActionKey(null, -1));

        // Regression for #72: shop item slot key + closed-rug open button key.
        Assert.Equal("SHOP:CHOOSEOPTION:5:0", DevLifecycleAndTelemetryHelper.BuildShopSlotActionKey(5));
        Assert.Equal("SHOP:CHOOSEOPTION:0:0", DevLifecycleAndTelemetryHelper.BuildShopSlotActionKey(0));
        Assert.Equal("", DevLifecycleAndTelemetryHelper.BuildShopSlotActionKey(-1));
        Assert.Equal("SHOP:OPEN_RUG", DevLifecycleAndTelemetryHelper.BuildShopOpenRugActionKey());
    }

    [Fact]
    public void ShouldAllowActionWhileExecutorBusy_BreaksChoicePromptDeadlockOnlyWhenNotChangingRooms()
    {
        // Regression: Colorless Potion / Discover opens NChooseACardSelectionScreen inside ActionExecutor.IsRunning.
        Assert.True(DevLifecycleAndTelemetryHelper.ShouldAllowActionWhileExecutorBusy(hasActiveChoicePrompt: true, isChangingRooms: false));
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldAllowActionWhileExecutorBusy(hasActiveChoicePrompt: false, isChangingRooms: false));
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldAllowActionWhileExecutorBusy(hasActiveChoicePrompt: true, isChangingRooms: true));
        Assert.False(DevLifecycleAndTelemetryHelper.ShouldAllowActionWhileExecutorBusy(hasActiveChoicePrompt: false, isChangingRooms: true));
    }

    [Fact]
    public void BuildEventShapeDiscriminator_DistinguishesDialogueLinesAndCatchesFrozenState()
    {
        // Regression for #64: Neow multi-line Ancient dialogue produces distinct tokens per line.
        string[] advanceOpts = { "|Advance Ancient Dialogue" };
        string neow0 = DevLifecycleAndTelemetryHelper.BuildEventShapeDiscriminator(
            "NEOW", isFinished: false, isAncientDialogueActive: true, 0, "...we.... share... ..the same... ..goal....", advanceOpts);
        string neow1 = DevLifecycleAndTelemetryHelper.BuildEventShapeDiscriminator(
            "NEOW", isFinished: false, isAncientDialogueActive: true, 1, "HE KILLED ALL THAT I LOVE!!", advanceOpts);
        string neow2 = DevLifecycleAndTelemetryHelper.BuildEventShapeDiscriminator(
            "NEOW", isFinished: false, isAncientDialogueActive: true, 2, "...my power..... is yours...", advanceOpts);
        Assert.NotEqual(neow0, neow1);
        Assert.NotEqual(neow1, neow2);
        Assert.NotEqual(neow0, neow2);

        // Frozen button that fails to advance dialogue repeats the exact same token (LAW1_ANTI_LOOP still triggers!).
        string neow1Repeat = DevLifecycleAndTelemetryHelper.BuildEventShapeDiscriminator(
            "NEOW", isFinished: false, isAncientDialogueActive: true, 1, "HE KILLED ALL THAT I LOVE!!", advanceOpts);
        Assert.Equal(neow1, neow1Repeat);

        // THE_ARCHITECT Continue -> Proceed produces distinct tokens even if line text were empty.
        string arch0 = DevLifecycleAndTelemetryHelper.BuildEventShapeDiscriminator(
            "THE_ARCHITECT", isFinished: false, isAncientDialogueActive: false, 0, "", new[] { "THE_ARCHITECT.dialogue.0|Continue" });
        string arch1 = DevLifecycleAndTelemetryHelper.BuildEventShapeDiscriminator(
            "THE_ARCHITECT", isFinished: false, isAncientDialogueActive: false, 1, "", new[] { "PROCEED|Proceed" });
        string arch0OptChanged = DevLifecycleAndTelemetryHelper.BuildEventShapeDiscriminator(
            "THE_ARCHITECT", isFinished: false, isAncientDialogueActive: false, 0, "", new[] { "PROCEED|Proceed" });
        Assert.NotEqual(arch0, arch1);
        Assert.NotEqual(arch0, arch0OptChanged);

        // Architect empty grace window expands once Proceed has already been clicked.
        Assert.Equal(2500L, DevLifecycleAndTelemetryHelper.ResolveArchitectEmptyGraceMs(proceedAlreadyClicked: false));
        Assert.Equal(8000L, DevLifecycleAndTelemetryHelper.ResolveArchitectEmptyGraceMs(proceedAlreadyClicked: true));
    }

    [Fact]
    public void BuildCombatShapeDiscriminator_DistinguishesMultiCopySlimedAndCatchesFrozenState()
    {
        // Regression for #73: playing identical Slimed copies consumes energy & exhausts cards.
        string beforeSlimed = DevLifecycleAndTelemetryHelper.BuildCombatShapeDiscriminator(
            energy: 3, handCount: 5, drawPileCount: 10, discardPileCount: 2, exhaustPileCount: 0);
        string afterFirstSlimed = DevLifecycleAndTelemetryHelper.BuildCombatShapeDiscriminator(
            energy: 2, handCount: 4, drawPileCount: 10, discardPileCount: 2, exhaustPileCount: 1);
        string afterSecondSlimed = DevLifecycleAndTelemetryHelper.BuildCombatShapeDiscriminator(
            energy: 1, handCount: 3, drawPileCount: 10, discardPileCount: 2, exhaustPileCount: 2);

        Assert.NotEqual(beforeSlimed, afterFirstSlimed);
        Assert.NotEqual(afterFirstSlimed, afterSecondSlimed);
        Assert.NotEqual(beforeSlimed, afterSecondSlimed);

        // Truly frozen combat state repeats the identical discriminator so LAW1_ANTI_LOOP still triggers!
        string frozenRepeat = DevLifecycleAndTelemetryHelper.BuildCombatShapeDiscriminator(
            energy: 2, handCount: 4, drawPileCount: 10, discardPileCount: 2, exhaustPileCount: 1);
        Assert.Equal(afterFirstSlimed, frozenRepeat);

        // Individual pile count changes (e.g. 0-cost Shiv / draw / discard) also produce distinct tokens.
        string drawDiff = DevLifecycleAndTelemetryHelper.BuildCombatShapeDiscriminator(
            energy: 3, handCount: 5, drawPileCount: 9, discardPileCount: 2, exhaustPileCount: 0);
        string discardDiff = DevLifecycleAndTelemetryHelper.BuildCombatShapeDiscriminator(
            energy: 3, handCount: 5, drawPileCount: 10, discardPileCount: 3, exhaustPileCount: 0);
        Assert.NotEqual(beforeSlimed, drawDiff);
        Assert.NotEqual(beforeSlimed, discardDiff);
    }

    [Fact]
    public void IsTreasureRelicUiReady_RequiresOpenCollectionWithAllHolders()
    {
        // Regression for #75: OpenChest() populates CurrentRelics before InitializeRelics() fills _holdersInUse.
        Assert.False(DevLifecycleAndTelemetryHelper.IsTreasureRelicUiReady(
            hasRoomNode: true, isRelicCollectionOpen: false, hasRelicCollection: true, currentRelicCount: 2, holderCount: 0));
        Assert.False(DevLifecycleAndTelemetryHelper.IsTreasureRelicUiReady(
            hasRoomNode: true, isRelicCollectionOpen: false, hasRelicCollection: true, currentRelicCount: 2, holderCount: 2));
        Assert.False(DevLifecycleAndTelemetryHelper.IsTreasureRelicUiReady(
            hasRoomNode: false, isRelicCollectionOpen: true, hasRelicCollection: true, currentRelicCount: 2, holderCount: 2));
        Assert.False(DevLifecycleAndTelemetryHelper.IsTreasureRelicUiReady(
            hasRoomNode: true, isRelicCollectionOpen: true, hasRelicCollection: false, currentRelicCount: 2, holderCount: 2));
        Assert.False(DevLifecycleAndTelemetryHelper.IsTreasureRelicUiReady(
            hasRoomNode: true, isRelicCollectionOpen: true, hasRelicCollection: true, currentRelicCount: 0, holderCount: 0));
        Assert.False(DevLifecycleAndTelemetryHelper.IsTreasureRelicUiReady(
            hasRoomNode: true, isRelicCollectionOpen: true, hasRelicCollection: true, currentRelicCount: 2, holderCount: 1));
        Assert.True(DevLifecycleAndTelemetryHelper.IsTreasureRelicUiReady(
            hasRoomNode: true, isRelicCollectionOpen: true, hasRelicCollection: true, currentRelicCount: 2, holderCount: 2));
        Assert.True(DevLifecycleAndTelemetryHelper.IsTreasureRelicUiReady(
            hasRoomNode: true, isRelicCollectionOpen: true, hasRelicCollection: true, currentRelicCount: 1, holderCount: 1));
    }

    [Fact]
    public void ResolveTreasureUiPhase_OpensChestEvenWhenCurrentRelicsPrepopulated()
    {
        // Regression for #82: TreasureRoom.EnterInternal calls BeginRelicPicking() before the chest is opened,
        // populating CurrentRelics while _isRelicCollectionOpen == false and _chestButton.IsEnabled == true.
        Assert.Equal(DevTreasureUiPhase.OpenChest, DevLifecycleAndTelemetryHelper.ResolveTreasureUiPhase(
            hasRoomNode: true,
            isRelicCollectionOpen: false,
            hasEnabledChestButton: true,
            hasRelicSync: true,
            hasRelicCollection: true,
            currentRelicCount: 1,
            holderCount: 0,
            hasEnabledProceedButton: false));

        // Async window after clicking chest (_chestButton disabled, collection not yet open / holders incomplete) preserves #75.
        Assert.Equal(DevTreasureUiPhase.WaitForRelicUi, DevLifecycleAndTelemetryHelper.ResolveTreasureUiPhase(
            hasRoomNode: true,
            isRelicCollectionOpen: false,
            hasEnabledChestButton: false,
            hasRelicSync: true,
            hasRelicCollection: true,
            currentRelicCount: 2,
            holderCount: 0,
            hasEnabledProceedButton: false));
        Assert.Equal(DevTreasureUiPhase.WaitForRelicUi, DevLifecycleAndTelemetryHelper.ResolveTreasureUiPhase(
            hasRoomNode: true,
            isRelicCollectionOpen: true,
            hasEnabledChestButton: false,
            hasRelicSync: true,
            hasRelicCollection: true,
            currentRelicCount: 2,
            holderCount: 1,
            hasEnabledProceedButton: false));

        // Collection open and all holders initialized -> VoteRelic.
        Assert.Equal(DevTreasureUiPhase.VoteRelic, DevLifecycleAndTelemetryHelper.ResolveTreasureUiPhase(
            hasRoomNode: true,
            isRelicCollectionOpen: true,
            hasEnabledChestButton: false,
            hasRelicSync: true,
            hasRelicCollection: true,
            currentRelicCount: 2,
            holderCount: 2,
            hasEnabledProceedButton: false));

        // After relic picked and collection closed -> Proceed.
        Assert.Equal(DevTreasureUiPhase.Proceed, DevLifecycleAndTelemetryHelper.ResolveTreasureUiPhase(
            hasRoomNode: true,
            isRelicCollectionOpen: false,
            hasEnabledChestButton: false,
            hasRelicSync: true,
            hasRelicCollection: true,
            currentRelicCount: 0,
            holderCount: 0,
            hasEnabledProceedButton: true));

        // Proceed stays suppressed while relic collection is still open.
        Assert.Equal(DevTreasureUiPhase.None, DevLifecycleAndTelemetryHelper.ResolveTreasureUiPhase(
            hasRoomNode: true,
            isRelicCollectionOpen: true,
            hasEnabledChestButton: false,
            hasRelicSync: true,
            hasRelicCollection: true,
            currentRelicCount: 0,
            holderCount: 0,
            hasEnabledProceedButton: true));

        // Headless fallback only when NTreasureRoom is absent.
        Assert.Equal(DevTreasureUiPhase.HeadlessOpenChest, DevLifecycleAndTelemetryHelper.ResolveTreasureUiPhase(
            hasRoomNode: false,
            isRelicCollectionOpen: false,
            hasEnabledChestButton: false,
            hasRelicSync: true,
            hasRelicCollection: false,
            currentRelicCount: 1,
            holderCount: 0,
            hasEnabledProceedButton: false));
    }

    [Theory]
    [InlineData(false, false, true, true)]   // real enemy (e.g. SEAPUNK)
    [InlineData(true, false, false, false)]  // player
    [InlineData(false, true, false, false)]  // player pet (e.g. Necrobinder OSTY)
    [InlineData(false, true, true, false)]   // explicit IsPet guard
    [InlineData(true, false, true, false)]   // defensive player guard
    [InlineData(false, false, false, false)] // non-enemy ally
    public void ShouldIncludeCombatEnemy_ExcludesPlayersAndPets(bool isPlayer, bool isPet, bool isEnemy, bool expected)
    {
        // Regression for #76: BuildCombatPayload & DevActionBridge must exclude friendly OSTY pets.
        Assert.Equal(expected, DevLifecycleAndTelemetryHelper.ShouldIncludeCombatEnemy(isPlayer, isPet, isEnemy));
    }

    [Theory]
    [InlineData(0, "RELIC:CHOOSEOPTION:0:0")]
    [InlineData(1, "RELIC:CHOOSEOPTION:1:0")]
    [InlineData(2, "RELIC:CHOOSEOPTION:2:0")]
    [InlineData(-3, "RELIC:CHOOSEOPTION:0:0")]
    public void BuildRelicChoiceActionKey_IsZeroBasedCanonicalKey(int idx, string expected)
    {
        Assert.Equal(expected, DevLifecycleAndTelemetryHelper.BuildRelicChoiceActionKey(idx));
    }

    [Fact]
    public void ResolveTreasureUiPhase_WaitsAfterLocalPlayerAlreadyVoted()
    {
        Assert.Equal(DevTreasureUiPhase.WaitForRelicUi, DevLifecycleAndTelemetryHelper.ResolveTreasureUiPhase(
            hasRoomNode: true,
            isRelicCollectionOpen: true,
            hasEnabledChestButton: false,
            hasRelicSync: true,
            hasRelicCollection: true,
            currentRelicCount: 4,
            holderCount: 4,
            hasEnabledProceedButton: false,
            localPlayerAlreadyVoted: true));
    }

    [Fact]
    public void RecordFlickerFrame_DoesNotPenalizeCleanHideOnOcclusionEntry_AndCatchesRealFlicker()
    {
        bool hasPrev = false, prevVis = false, prevOcc = false;
        long sampled = 0, visF = 0, hidF = 0, trans = 0, transOcc = 0, visOcc = 0;

        // Frame 1: unoccluded, pill visible (e.g. Map travel enabled).
        DevLifecycleAndTelemetryHelper.RecordFlickerFrame(
            visible: true, occluded: false,
            ref hasPrev, ref prevVis, ref prevOcc,
            ref sampled, ref visF, ref hidF, ref trans, ref transOcc, ref visOcc);
        // Frame 2: occlusion begins (SetTravelEnabled(false)) AND pill hides immediately -> clean!
        DevLifecycleAndTelemetryHelper.RecordFlickerFrame(
            visible: false, occluded: true,
            ref hasPrev, ref prevVis, ref prevOcc,
            ref sampled, ref visF, ref hidF, ref trans, ref transOcc, ref visOcc);
        Assert.Equal(0, transOcc);
        Assert.Equal(0, visOcc);

        // Frame 3: pill flashes visible while already occluded -> MUST count BOTH!
        DevLifecycleAndTelemetryHelper.RecordFlickerFrame(
            visible: true, occluded: true,
            ref hasPrev, ref prevVis, ref prevOcc,
            ref sampled, ref visF, ref hidF, ref trans, ref transOcc, ref visOcc);
        // Frame 4: pill hides again while already occluded -> MUST count transition!
        DevLifecycleAndTelemetryHelper.RecordFlickerFrame(
            visible: false, occluded: true,
            ref hasPrev, ref prevVis, ref prevOcc,
            ref sampled, ref visF, ref hidF, ref trans, ref transOcc, ref visOcc);
        Assert.Equal(2, transOcc);
        Assert.Equal(1, visOcc);
    }

    [Theory]
    [InlineData(false, 0, 2, true)]
    [InlineData(true, 1, 2, false)]
    [InlineData(false, 1, 2, true)]
    [InlineData(false, 2, 2, false)]
    [InlineData(false, 1, 0, true)]
    public void ShouldIncludeGridSelectCard_PreventsToggleOffAndOverMax(
        bool alreadySelected, int selectedCount, int maxSelect, bool expected)
    {
        Assert.Equal(expected, DevLifecycleAndTelemetryHelper.ShouldIncludeGridSelectCard(alreadySelected, selectedCount, maxSelect));
    }

    [Theory]
    [InlineData(true, false, true, true)]   // shared open event, local voted -> wait for teammates
    [InlineData(true, false, false, false)] // shared open event, local not voted -> allow voting
    [InlineData(true, true, true, false)]   // shared finished event -> allow Proceed
    [InlineData(false, false, true, false)] // non-shared event -> never wait for votes
    public void ShouldWaitForSharedEventVotes_OnlyWaitsWhenSharedOpenAndVoted(
        bool isShared, bool isFinished, bool localVoted, bool expected)
    {
        Assert.Equal(expected, DevLifecycleAndTelemetryHelper.ShouldWaitForSharedEventVotes(isShared, isFinished, localVoted));
    }

    [Theory]
    [InlineData(false, false, true, true)]  // Act 2+ opening map: cur=null, visited empty, StartingMapPoint exists
    [InlineData(true, false, true, true)]   // VisitedMapCoords empty -> NMapScreen marks _startingPointNode Travelable
    [InlineData(false, true, true, true)]   // cur=null with StartingMapPoint
    [InlineData(true, true, true, false)]   // Normal mid-act traversal: follow cur.Children
    [InlineData(false, false, false, false)]// No StartingMapPoint -> fall back to row 0 scan
    public void ShouldUseStartingMapPoint_MatchesNMapScreenRecalculateTravelability(
        bool hasCurrent, bool hasVisitedAny, bool hasStarting, bool expected)
    {
        Assert.Equal(expected, DevLifecycleAndTelemetryHelper.ShouldUseStartingMapPoint(hasCurrent, hasVisitedAny, hasStarting));
    }

    [Theory]
    [InlineData(3, false, true, 0, true)]   // Canceled Smith: STS2 sets lastChosenOptionIndex, leaves opts=3 & history=0 -> re-expose options
    [InlineData(3, false, false, 0, true)]  // Fresh campfire -> expose options
    [InlineData(0, false, true, 1, false)]  // Normal completed campfire -> wait for Proceed
    [InlineData(2, false, true, 1, false)]  // Confirmed choice in history -> already chose
    [InlineData(3, true, true, 0, false)]   // Proceed enabled -> do not re-expose options
    public void ShouldEnumerateRestSiteOptions_RecoversFromCanceledSmithWithoutDoubleChoosing(
        int optionCount, bool proceedEnabled, bool chosenInSync, int historyChoicesCount, bool expected)
    {
        Assert.Equal(expected, DevLifecycleAndTelemetryHelper.ShouldEnumerateRestSiteOptions(
            optionCount, proceedEnabled, chosenInSync, historyChoicesCount));
    }

    [Fact]
    public void DevLifecycleHelper_IsWorkshopExcludedAndGuarded()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? full = null;
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "mod", "BotTheSpire", "src", "DevApi", "DevLifecycleAndTelemetryHelper.Pure.cs");
            if (File.Exists(candidate))
            {
                full = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(full);
        string[] lines = File.ReadAllLines(full!);
        Assert.Equal("#if !WORKSHOP_BUILD", lines.First(l => !string.IsNullOrWhiteSpace(l)).Trim());
        Assert.Equal("#endif", lines.Last(l => !string.IsNullOrWhiteSpace(l)).Trim());
    }
}
