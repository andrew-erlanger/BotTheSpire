using System;
using System.Collections.Generic;
using BotTheSpire.Driver;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Regression tests for BRB (AFK Autopilot) at Campfire (<c>RestSiteRoom</c>) covering EVERY failure mode:
/// - Human already used campfire (<c>opts.Count == 0</c> + <c>ProceedButton.IsEnabled</c>) -> marks acted &amp; clicks Proceed
/// - Human already used campfire AND opened the Map -> marks acted &amp; unblocks Map voting
/// - Dead / disconnected AI teammate -> never deadlocks Proceed
/// - Dispatch failure / cancelled Smith or Mend -> does NOT poison <c>_restActed</c>, retries with backoff, escape valve
/// - Normal untouched campfire (<c>opts = [Rest, Smith]</c>) -> picks option without premature <c>_restActed</c>, then proceeds
/// - SpireNet proposing Skip (<c>-1</c>) or disabled option while enabled options exist -> falls back to enabled option
/// - Truly zero enabled options (e.g. Coffee Dripper + maxed deck) -> force-enables &amp; clicks Proceed
/// - First-time user FTUE modal / hidden choices / open <c>NDeckUpgradeSelectScreen</c> / Mend targeting -> waits cleanly
/// </summary>
public class BrbRestSiteTests
{
    private static RestSiteAfkSnapshot BaseUntouchedCampfire() => new RestSiteAfkSnapshot
    {
        LocalAlive = true,
        LocalAlreadyMarkedActed = false,
        LocalRestInFlight = false,
        RoomUiReady = true,
        ChoicesVisible = true,
        TotalOptionCount = 2,
        EnabledOptionCount = 2,
        HasChosenOptionInSync = false,
        ProceedButtonEnabled = false,
        AllAliveAiBotsActed = true,
        HasPendingMendTarget = false,
        IsTargetSelectionOpen = false,
        HasBlockingOverlay = false,
        HasOpenModal = false,
        IsMapOpen = false,
        HasPendingRemoteChoices = false,
        HasCardSelectInFlight = false,
        CanAttemptProceed = true,
        IsRetryBackoffActive = false,
        ConsecutiveDispatchFailures = 0,
        ProceedEnableGraceElapsed = false,
    };

    [Fact]
    public void HumanAlreadyUsedCampfire_ProceedEnabled_MarksActedAndClicksProceedImmediately()
    {
        // Playtest bug #1: human clicked Rest/Smith BEFORE toggling BRB ON -> opts.Count == 0 & ProceedButton.IsEnabled == true!
        RestSiteAfkSnapshot snap = BaseUntouchedCampfire() with
        {
            TotalOptionCount = 0,
            EnabledOptionCount = 0,
            HasChosenOptionInSync = true,
            ProceedButtonEnabled = true,
        };

        RestSiteAfkDecision d = RestSiteAfkDecisionGate.Evaluate(snap);

        Assert.True(d.ShouldMarkLocalActed);
        Assert.Equal(RestSiteAfkAction.ClickProceed, d.Action);
    }

    [Fact]
    public void HumanAlreadyUsedCampfire_ProceedEnabledEvenWithoutSyncFlag_NeverDeadlocks()
    {
        // Even if GetChosenOptionIndex wasn't populated (e.g. after Save&Continue or version quirk),
        // opts.Count == 0 + ProceedButton.IsEnabled MUST still mark acted & click Proceed!
        RestSiteAfkSnapshot snap = BaseUntouchedCampfire() with
        {
            TotalOptionCount = 0,
            EnabledOptionCount = 0,
            HasChosenOptionInSync = false,
            ProceedButtonEnabled = true,
        };

        RestSiteAfkDecision d = RestSiteAfkDecisionGate.Evaluate(snap);

        Assert.True(d.ShouldMarkLocalActed);
        Assert.Equal(RestSiteAfkAction.ClickProceed, d.Action);
    }

    [Fact]
    public void HumanAlreadyUsedCampfire_VfxAnimatingThenProceedEnables_TransitionsCleanly()
    {
        // During AfterSelectingOptionAsync's 0.8s VFX, opts.Count == 0, HasChosenOptionInSync == true, Proceed not yet enabled.
        RestSiteAfkSnapshot animating = BaseUntouchedCampfire() with
        {
            TotalOptionCount = 0,
            EnabledOptionCount = 0,
            HasChosenOptionInSync = true,
            ProceedButtonEnabled = false,
            ProceedEnableGraceElapsed = false,
        };

        RestSiteAfkDecision d1 = RestSiteAfkDecisionGate.Evaluate(animating);
        Assert.True(d1.ShouldMarkLocalActed);
        Assert.Equal(RestSiteAfkAction.MarkActedAndWait, d1.Action);

        // Once ProceedButton enables on next tick -> ClickProceed!
        RestSiteAfkSnapshot enabled = animating with
        {
            LocalAlreadyMarkedActed = true,
            ProceedButtonEnabled = true,
        };
        RestSiteAfkDecision d2 = RestSiteAfkDecisionGate.Evaluate(enabled);
        Assert.Equal(RestSiteAfkAction.ClickProceed, d2.Action);

        // If ProceedButton STILL didn't enable after grace timeout -> ForceEnableAndClickProceed!
        RestSiteAfkSnapshot timedOut = animating with
        {
            LocalAlreadyMarkedActed = true,
            ProceedButtonEnabled = false,
            ProceedEnableGraceElapsed = true,
        };
        RestSiteAfkDecision d3 = RestSiteAfkDecisionGate.Evaluate(timedOut);
        Assert.Equal(RestSiteAfkAction.ForceEnableAndClickProceed, d3.Action);
    }

    [Fact]
    public void HumanAlreadyUsedCampfireAndOpenedMap_MarksActedAndUnblocksMapVote()
    {
        RestSiteAfkSnapshot snap = BaseUntouchedCampfire() with
        {
            TotalOptionCount = 0,
            EnabledOptionCount = 0,
            HasChosenOptionInSync = true,
            ProceedButtonEnabled = true,
            IsMapOpen = true,
        };

        RestSiteAfkDecision d = RestSiteAfkDecisionGate.Evaluate(snap);
        Assert.True(d.ShouldMarkLocalActed);
        Assert.Equal(RestSiteAfkAction.MarkActedAndWait, d.Action);

        bool readyForMap = RestSiteAfkDecisionGate.IsLocalSeatRestCompletedForMapVote(
            localAlreadyMarkedActed: false,
            localAlive: true,
            totalOptionCount: 0,
            enabledOptionCount: 0,
            hasChosenOptionInSync: true,
            proceedButtonEnabled: false,
            mapOpen: true);
        Assert.True(readyForMap);
    }

    [Fact]
    public void DeadAiTeammate_DoesNotDeadlockProceed()
    {
        int[] aiSeats = { 1, 2, 3 };
        var acted = new HashSet<int> { 1, 3 }; // Seat 2 is dead and NOT in _restActed!
        var alive = new HashSet<int> { 1, 3 };

        bool allAliveActed = RestSiteAfkDecisionGate.AreAllAliveAiBotsActed(
            aiSeats,
            isAliveAndConnected: s => alive.Contains(s),
            isSeatActed: s => acted.Contains(s));

        Assert.True(allAliveActed);

        RestSiteAfkSnapshot snap = BaseUntouchedCampfire() with
        {
            LocalAlreadyMarkedActed = true,
            TotalOptionCount = 0,
            EnabledOptionCount = 0,
            ProceedButtonEnabled = true,
            AllAliveAiBotsActed = allAliveActed,
        };
        RestSiteAfkDecision d = RestSiteAfkDecisionGate.Evaluate(snap);
        Assert.Equal(RestSiteAfkAction.ClickProceed, d.Action);
    }

    [Fact]
    public void AliveAiTeammateNotYetActed_WaitsBeforeClickingProceed()
    {
        int[] aiSeats = { 1, 2 };
        var acted = new HashSet<int> { 1 };
        var alive = new HashSet<int> { 1, 2 };

        bool allAliveActed = RestSiteAfkDecisionGate.AreAllAliveAiBotsActed(
            aiSeats,
            isAliveAndConnected: s => alive.Contains(s),
            isSeatActed: s => acted.Contains(s));

        Assert.False(allAliveActed);

        RestSiteAfkSnapshot snap = BaseUntouchedCampfire() with
        {
            LocalAlreadyMarkedActed = true,
            TotalOptionCount = 0,
            EnabledOptionCount = 0,
            ProceedButtonEnabled = true,
            AllAliveAiBotsActed = allAliveActed,
        };
        RestSiteAfkDecision d = RestSiteAfkDecisionGate.Evaluate(snap);
        Assert.Equal(RestSiteAfkAction.Wait, d.Action);
    }

    [Fact]
    public void NormalUntouchedCampfire_PicksOptionWithoutPrematureActedMark_ThenProceeds()
    {
        // Step 1: Fresh campfire with [Rest, Smith] -> ChooseOption, and ShouldMarkLocalActed MUST be false!
        RestSiteAfkSnapshot fresh = BaseUntouchedCampfire();
        RestSiteAfkDecision d1 = RestSiteAfkDecisionGate.Evaluate(fresh);
        Assert.Equal(RestSiteAfkAction.ChooseOption, d1.Action);
        Assert.False(d1.ShouldMarkLocalActed);

        // Step 2: While async inference / execution is in flight -> Wait
        RestSiteAfkDecision dInFlight = RestSiteAfkDecisionGate.Evaluate(fresh with { LocalRestInFlight = true });
        Assert.Equal(RestSiteAfkAction.Wait, dInFlight.Action);

        // Step 3: Option confirmed (opts 2 -> 0, hist 0 -> 1, proceed enabled) -> DidRestOptionTakeEffect == true
        Assert.True(RestSiteAfkDecisionGate.DidRestOptionTakeEffect(
            explicitDirectSuccess: false,
            optionsBefore: 2,
            optionsAfter: 0,
            historyChoicesBefore: 0,
            historyChoicesAfter: 1,
            hasChosenOptionInSync: true,
            proceedButtonEnabled: true,
            roomNoLongerActive: false));

        // Step 4: Now marked acted + ProceedButton enabled -> ClickProceed!
        RestSiteAfkDecision dProceed = RestSiteAfkDecisionGate.Evaluate(fresh with
        {
            LocalAlreadyMarkedActed = true,
            TotalOptionCount = 0,
            EnabledOptionCount = 0,
            HasChosenOptionInSync = true,
            ProceedButtonEnabled = true,
        });
        Assert.Equal(RestSiteAfkAction.ClickProceed, dProceed.Action);
    }

    [Fact]
    public void DispatchFailure_DoesNotPoisonRestActed_RetriesAfterBackoff_AndHasEscapeValve()
    {
        // Execution threw / returned false -> options unchanged, history unchanged, proceed disabled
        bool tookEffect = RestSiteAfkDecisionGate.DidRestOptionTakeEffect(
            explicitDirectSuccess: false,
            optionsBefore: 2,
            optionsAfter: 2,
            historyChoicesBefore: 0,
            historyChoicesAfter: 0,
            hasChosenOptionInSync: false,
            proceedButtonEnabled: false,
            roomNoLongerActive: false);
        Assert.False(tookEffect);

        // Backoff progression: 600ms -> 1000ms -> 1500ms
        Assert.Equal(600UL, RestSiteAfkDecisionGate.ComputeRetryBackoffMs(1));
        Assert.Equal(1000UL, RestSiteAfkDecisionGate.ComputeRetryBackoffMs(2));
        Assert.Equal(1500UL, RestSiteAfkDecisionGate.ComputeRetryBackoffMs(3));
        Assert.Equal(1500UL, RestSiteAfkDecisionGate.ComputeRetryBackoffMs(5));

        // During backoff -> Wait (do NOT mark acted!)
        RestSiteAfkDecision duringBackoff = RestSiteAfkDecisionGate.Evaluate(BaseUntouchedCampfire() with
        {
            LocalAlreadyMarkedActed = false,
            IsRetryBackoffActive = true,
            ConsecutiveDispatchFailures = 1,
        });
        Assert.Equal(RestSiteAfkAction.Wait, duringBackoff.Action);
        Assert.False(duringBackoff.ShouldMarkLocalActed);

        // After backoff expires -> retries ChooseOption cleanly!
        RestSiteAfkDecision retry = RestSiteAfkDecisionGate.Evaluate(BaseUntouchedCampfire() with
        {
            LocalAlreadyMarkedActed = false,
            IsRetryBackoffActive = false,
            ConsecutiveDispatchFailures = 1,
        });
        Assert.Equal(RestSiteAfkAction.ChooseOption, retry.Action);
        Assert.False(retry.ShouldMarkLocalActed);

        // After MaxConsecutiveDispatchFailures -> safety escape valve forces Proceed instead of spinning forever
        RestSiteAfkDecision escape = RestSiteAfkDecisionGate.Evaluate(BaseUntouchedCampfire() with
        {
            LocalAlreadyMarkedActed = false,
            IsRetryBackoffActive = false,
            ConsecutiveDispatchFailures = RestSiteAfkDecisionGate.MaxConsecutiveDispatchFailures,
            ProceedButtonEnabled = false,
        });
        Assert.True(escape.ShouldMarkLocalActed);
        Assert.Equal(RestSiteAfkAction.ForceEnableAndClickProceed, escape.Action);
    }

    [Fact]
    public void ResolveOptionIndex_NeverSkipsFreshCampfireWhenEnabledOptionsExist()
    {
        // [Rest=enabled, Smith=enabled], SpireNet proposed Proceed (-1), heuristic fallback = 1 (Smith)
        int resolved = RestSiteAfkDecisionGate.ResolveOptionIndex(
            proposedIndex: -1,
            optionEnabledFlags: new[] { true, true },
            fallbackIndex: 1);
        Assert.Equal(1, resolved);

        // [Rest=disabled (Coffee Dripper), Smith=enabled], SpireNet proposed disabled 0, heuristic fallback = -1 -> picks first enabled (1)!
        int resolvedFirstEnabled = RestSiteAfkDecisionGate.ResolveOptionIndex(
            proposedIndex: 0,
            optionEnabledFlags: new[] { false, true },
            fallbackIndex: -1);
        Assert.Equal(1, resolvedFirstEnabled);

        // [Rest=disabled, Smith=disabled] -> truly no enabled options -> returns -1
        int noneEnabled = RestSiteAfkDecisionGate.ResolveOptionIndex(
            proposedIndex: 0,
            optionEnabledFlags: new[] { false, false },
            fallbackIndex: 1);
        Assert.Equal(-1, noneEnabled);
    }

    [Fact]
    public void ZeroEnabledOptions_MarksActedAndForceEnablesProceed()
    {
        // Coffee Dripper + no upgradeable cards -> TotalOptionCount=2, EnabledOptionCount=0, ProceedButton still disabled!
        RestSiteAfkSnapshot snap = BaseUntouchedCampfire() with
        {
            TotalOptionCount = 2,
            EnabledOptionCount = 0,
            ProceedButtonEnabled = false,
        };

        RestSiteAfkDecision d = RestSiteAfkDecisionGate.Evaluate(snap);
        Assert.True(d.ShouldMarkLocalActed);
        Assert.Equal(RestSiteAfkAction.ForceEnableAndClickProceed, d.Action);
    }

    [Fact]
    public void FtueModalOrHiddenChoicesOrBlockingOverlay_WaitsCleanlyWithoutDoubleDispatch()
    {
        // Open NRestSiteFtue modal -> Wait
        Assert.Equal(
            RestSiteAfkAction.Wait,
            RestSiteAfkDecisionGate.Evaluate(BaseUntouchedCampfire() with { HasOpenModal = true }).Action);

        // Choices hidden during NRestSiteRoom.ShowFtueIfNeeded Cmd.Wait -> Wait
        Assert.Equal(
            RestSiteAfkAction.Wait,
            RestSiteAfkDecisionGate.Evaluate(BaseUntouchedCampfire() with { ChoicesVisible = false }).Action);

        // Human already opened NDeckUpgradeSelectScreen (Smith) before toggling BRB ON -> Wait (handled by StepLocalAfkDeckUpgradeScreen)
        Assert.Equal(
            RestSiteAfkAction.Wait,
            RestSiteAfkDecisionGate.Evaluate(BaseUntouchedCampfire() with { HasBlockingOverlay = true }).Action);

        // Human already started Mend targeting before toggling BRB ON -> Wait (handled by TryCompleteLocalAfkMendTarget)
        Assert.Equal(
            RestSiteAfkAction.Wait,
            RestSiteAfkDecisionGate.Evaluate(BaseUntouchedCampfire() with { IsTargetSelectionOpen = true }).Action);

        // Frame-0 uninitialized room (opts.Count == 0, not acted, Proceed disabled) -> Wait without skipping campfire!
        RestSiteAfkDecision frame0 = RestSiteAfkDecisionGate.Evaluate(BaseUntouchedCampfire() with
        {
            TotalOptionCount = 0,
            EnabledOptionCount = 0,
            HasChosenOptionInSync = false,
            ProceedButtonEnabled = false,
        });
        Assert.Equal(RestSiteAfkAction.Wait, frame0.Action);
        Assert.False(frame0.ShouldMarkLocalActed);
    }

    [Fact]
    public void DeadLocalPlayer_MarksActedAndProceeds()
    {
        RestSiteAfkSnapshot snap = BaseUntouchedCampfire() with
        {
            LocalAlive = false,
            TotalOptionCount = 0,
            EnabledOptionCount = 0,
            ProceedButtonEnabled = false,
        };

        RestSiteAfkDecision d = RestSiteAfkDecisionGate.Evaluate(snap);
        Assert.True(d.ShouldMarkLocalActed);
        Assert.Equal(RestSiteAfkAction.ForceEnableAndClickProceed, d.Action);
    }
}
