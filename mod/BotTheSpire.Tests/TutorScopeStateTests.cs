using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class TutorScopeStateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultState_InheritsGlobalSetting(bool globalSetting)
    {
        var scope = new TutorScopeState();

        Assert.Null(scope.RunTutorOverride);
        Assert.False(scope.PendingDojoTutor);
        Assert.Equal(globalSetting, scope.IsEffectivelyEnabled(globalSetting));
    }

    [Fact]
    public void SpireDojoLaunch_ShadowsTutorTrueForThatRunOnly_GlobalStaysFalse()
    {
        bool globalTutor = false;
        var scope = new TutorScopeState();

        // 1. User clicks Spire Dojo "New Dojo Run" on Main Menu
        scope.StagePendingDojoTutor();
        Assert.True(scope.PendingDojoTutor);
        Assert.Null(scope.RunTutorOverride);
        Assert.False(globalTutor); // Global config NOT mutated!

        // 2. User embarks into run -> pending flag consumed into run-scoped override
        scope.OnRunStarted();
        Assert.False(scope.PendingDojoTutor);
        Assert.Equal(true, scope.RunTutorOverride);
        Assert.True(scope.IsEffectivelyEnabled(globalTutor));
        Assert.False(globalTutor);

        // 3. Run ends / returns to Main Menu -> shadow cleared, reverts to global false
        scope.OnRunEnded();
        Assert.Null(scope.RunTutorOverride);
        Assert.False(scope.IsEffectivelyEnabled(globalTutor));
    }

    [Fact]
    public void SpireDojoStaged_BackOutToMainMenuWithoutEmbarking_ClearsPendingFlag()
    {
        bool globalTutor = false;
        var scope = new TutorScopeState();

        scope.StagePendingDojoTutor();
        Assert.True(scope.PendingDojoTutor);

        // User clicks Back from Character Select to Main Menu without embarking
        scope.OnReturnedToMainMenu();
        Assert.False(scope.PendingDojoTutor);
        Assert.Null(scope.RunTutorOverride);

        // Subsequent normal run must NOT inherit Spire Dojo shadow
        scope.OnRunStarted();
        Assert.Null(scope.RunTutorOverride);
        Assert.False(scope.IsEffectivelyEnabled(globalTutor));
    }

    [Fact]
    public void MidRunToggle_ShadowsGlobalWithoutClobbering_AndClearsOnMainMenu()
    {
        bool globalTutor = false;
        var scope = new TutorScopeState();

        scope.OnRunStarted();
        Assert.False(scope.IsEffectivelyEnabled(globalTutor));

        // Flip mid-run toggle ON -> shadows global false
        scope.SetRunTutorOverride(true);
        Assert.Equal(true, scope.RunTutorOverride);
        Assert.True(scope.IsEffectivelyEnabled(globalTutor));
        Assert.False(globalTutor);

        // Flip mid-run toggle OFF -> shadows even if global were true
        scope.SetRunTutorOverride(false);
        Assert.Equal(false, scope.RunTutorOverride);
        Assert.False(scope.IsEffectivelyEnabled(globalTutorWhatIfMode: true));

        // Return to main menu clears override
        scope.OnReturnedToMainMenu();
        Assert.Null(scope.RunTutorOverride);
        Assert.False(scope.IsEffectivelyEnabled(globalTutor));
        Assert.True(scope.IsEffectivelyEnabled(globalTutorWhatIfMode: true));
    }

    [Fact]
    public void GlobalOptionsEditMidRun_ClearsActiveShadowAndTakesEffectImmediately()
    {
        bool globalTutor = false;
        var scope = new TutorScopeState();

        // Spire Dojo shadows Live Tutor ON while global is OFF
        scope.StagePendingDojoTutor();
        scope.OnRunStarted();
        Assert.True(scope.IsEffectivelyEnabled(globalTutor));

        // User opens Mod Options mid-run and explicitly turns global Live Tutor OFF (or toggles it)
        globalTutor = false;
        scope.OnGlobalSettingChanged();
        Assert.Null(scope.RunTutorOverride);
        Assert.False(scope.IsEffectivelyEnabled(globalTutor));

        // User toggles mid-run shadow OFF while global is ON, then edits Mod Options -> takes effect
        globalTutor = true;
        scope.SetRunTutorOverride(false);
        Assert.False(scope.IsEffectivelyEnabled(globalTutor));

        scope.OnGlobalSettingChanged();
        Assert.Null(scope.RunTutorOverride);
        Assert.True(scope.IsEffectivelyEnabled(globalTutor));
    }

    [Fact]
    public void StartingNewNormalRun_ClearsAnyStaleRunOverride()
    {
        var scope = new TutorScopeState();
        scope.SetRunTutorOverride(true);
        Assert.Equal(true, scope.RunTutorOverride);

        // Normal run start (no pending Spire Dojo flag) must clear stale override
        scope.OnRunStarted();
        Assert.Null(scope.RunTutorOverride);
        Assert.False(scope.IsEffectivelyEnabled(globalTutorWhatIfMode: false));
    }

    [Fact]
    public void SpireDojoSeedContinueMemory_RestoresTutorOverrideOnMatchingSoloSeed()
    {
        bool globalTutor = false;
        var scope = new TutorScopeState();

        // 1. Start Spire Dojo run -> records seed and activates RunTutorOverride
        scope.StagePendingDojoTutor();
        bool startedAsDojo = scope.OnRunStarted(runSeed: "4K9M8XP2", persistedDojoSeed: null, isSoloRun: true);
        Assert.True(startedAsDojo);
        Assert.Equal(true, scope.RunTutorOverride);
        Assert.Equal("4K9M8XP2", scope.ActiveDojoSeed);
        Assert.True(scope.IsEffectivelyEnabled(globalTutor));

        // 2. Save & Quit to Main Menu -> in-memory override clears, persisted seed remains on disk
        scope.OnReturnedToMainMenu();
        Assert.Null(scope.RunTutorOverride);
        Assert.Null(scope.ActiveDojoSeed);

        // 3. Continue from Main Menu -> matching seed (case-insensitive / trimmed) restores Spire Dojo tutor override!
        bool resumedAsDojo = scope.OnRunStarted(runSeed: " 4k9m8xp2 ", persistedDojoSeed: "4K9M8XP2", isSoloRun: true);
        Assert.True(resumedAsDojo);
        Assert.Equal(true, scope.RunTutorOverride);
        Assert.Equal("4k9m8xp2", scope.ActiveDojoSeed);
        Assert.True(scope.IsEffectivelyEnabled(globalTutor));
    }

    [Fact]
    public void SpireDojoSeedContinueMemory_DoesNotLeakToDifferentSeedOrCoopRun()
    {
        var scope = new TutorScopeState();

        // Different seed on normal 1P run -> must NOT inherit Spire Dojo override
        bool diffSeed = scope.OnRunStarted(runSeed: "OTHER999", persistedDojoSeed: "4K9M8XP2", isSoloRun: true);
        Assert.False(diffSeed);
        Assert.Null(scope.RunTutorOverride);
        Assert.Null(scope.ActiveDojoSeed);
        Assert.False(scope.IsEffectivelyEnabled(globalTutorWhatIfMode: false));

        // Even if a Co-op run somehow shared a seed, isSoloRun=false must NOT trigger Spire Dojo restore
        bool coopSameSeed = scope.OnRunStarted(runSeed: "4K9M8XP2", persistedDojoSeed: "4K9M8XP2", isSoloRun: false);
        Assert.False(coopSameSeed);
        Assert.Null(scope.RunTutorOverride);
        Assert.Null(scope.ActiveDojoSeed);

        // Blank/null seeds never match
        Assert.False(TutorScopeState.SeedsMatch(null, "4K9M8XP2"));
        Assert.False(TutorScopeState.SeedsMatch("   ", "   "));
        Assert.True(TutorScopeState.SeedsMatch("ABC123", " abc123 "));
    }

    [Theory]
    // Pure vanilla 1P run where Tutor was NEVER active -> slim Command Center bar stays visible (#135)
    [InlineData(true, false, false, false, true)]
    // Active Tutor run -> shown
    [InlineData(true, false, true, true, true)]
    [InlineData(true, false, true, false, true)]
    // User clicks Tutor OFF mid-run after Tutor was active -> STAYS VISIBLE so user can click it back ON!
    [InlineData(true, false, false, true, true)]
    // Co-op Squad Crest visible -> Solo Tutor pill stays hidden (Co-op crest owns the Tutor toggle)
    [InlineData(true, true, true, true, false)]
    [InlineData(true, true, false, true, false)]
    // Not in a run -> always hidden
    [InlineData(false, false, true, true, false)]
    [InlineData(false, false, false, true, false)]
    [InlineData(false, false, false, false, false)]
    public void SoloTutorPillVisibility_StaysDockedAfterTogglingOffMidRun(
        bool inRun,
        bool statusPillVisible,
        bool tutorEffectivelyEnabled,
        bool tutorWasActiveThisRun,
        bool expectedVisible)
    {
        Assert.Equal(
            expectedVisible,
            TutorBarVisibility.ShouldShowSoloTutorPill(
                inRun,
                statusPillVisible,
                tutorEffectivelyEnabled,
                tutorWasActiveThisRun));
    }

    [Fact]
    public void SoloTutorToggleLabel_AndStickyPerRunLatch_Lifecycle()
    {
        Assert.Equal("🎓 Tutor: ON", TutorBarVisibility.FormatSoloTutorToggleLabel(true));
        Assert.Equal("🎓 Tutor: OFF", TutorBarVisibility.FormatSoloTutorToggleLabel(false));

        var scope = new TutorScopeState();
        // Vanilla run -> latch stays false, while slim Solo Command Center bar stays visible (#135)
        scope.OnRunStarted();
        Assert.False(scope.WasTutorActiveInCurrentRun);
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true, statusPillVisible: false, tutorEffectivelyEnabled: false, tutorWasActiveThisRun: scope.WasTutorActiveInCurrentRun));

        // Spire Dojo run -> latch activates automatically; toggling OFF mid-run keeps pill visible!
        scope.StagePendingDojoTutor();
        scope.OnRunStarted(runSeed: "SEED001", persistedDojoSeed: null, isSoloRun: true);
        Assert.True(scope.WasTutorActiveInCurrentRun);
        Assert.True(scope.IsEffectivelyEnabled(false));

        scope.SetRunTutorOverride(false);
        Assert.False(scope.IsEffectivelyEnabled(false));
        Assert.True(scope.WasTutorActiveInCurrentRun);
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true, statusPillVisible: false, tutorEffectivelyEnabled: false, tutorWasActiveThisRun: scope.WasTutorActiveInCurrentRun));

        // Clicking back ON flips immediately back to active
        scope.SetRunTutorOverride(true);
        Assert.True(scope.IsEffectivelyEnabled(false));

        // Returning to Main Menu / starting a new vanilla run resets sticky latch cleanly
        scope.OnReturnedToMainMenu();
        Assert.False(scope.WasTutorActiveInCurrentRun);
        scope.OnRunStarted();
        Assert.False(scope.WasTutorActiveInCurrentRun);
    }

    [Fact]
    public void MainMenuGlobalToggle_ClearsStaleOverridesAndPendingDojo_AgreesWithNextContinueRun()
    {
        var scope = new TutorScopeState();

        // Simulate mid-run override OFF while global was ON, then returning to Main Menu
        scope.OnRunStarted(runSeed: "RUN777", persistedDojoSeed: null, isSoloRun: true);
        scope.SetRunTutorOverride(false);
        Assert.False(scope.IsEffectivelyEnabled(globalTutorWhatIfMode: true));

        // Return to Main Menu -> clears stale run override
        scope.OnReturnedToMainMenu();
        Assert.Null(scope.RunTutorOverride);
        Assert.True(scope.IsEffectivelyEnabled(globalTutorWhatIfMode: true));

        // Stage Spire Dojo then toggle Global Live Tutor explicitly -> clears pending Spire Dojo & agrees on Continue
        scope.StagePendingDojoTutor();
        scope.OnGlobalSettingChanged();
        Assert.False(scope.PendingDojoTutor);
        Assert.Null(scope.RunTutorOverride);
        Assert.Null(scope.ActiveDojoSeed);

        bool continuedAsDojo = scope.OnRunStarted(runSeed: "RUN777", persistedDojoSeed: null, isSoloRun: true);
        Assert.False(continuedAsDojo);
        Assert.False(scope.IsEffectivelyEnabled(globalTutorWhatIfMode: false));
        Assert.True(scope.IsEffectivelyEnabled(globalTutorWhatIfMode: true));
    }
}
