using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.PureCs;
using BotTheSpire.PureCs.Tokenizer;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Regression tests for Phase 0 critical mod fixes (#118):
/// 1. ChoiceCommitHelper single-shot multiplayer choice commits.
/// 2. PureCsEngine.SelectMaskedAction strict seat + ban masking (zero silent fallbacks).
/// 3. MapSuggestionStateTracker close/reopen retention (#107).
/// 4. SelectionCaptureTracker Clear / ClaimFor IsOpen / Finalizer restoration.
/// 5. ConfigMigration v4 -&gt; v5 unifying default brain_mode to "purecs".
/// </summary>
public sealed class Phase0CriticalFixesTests
{
    private static int[] MakeActs(params int[] seats)
    {
        var acts = new int[seats.Length * 7];
        for (int i = 0; i < seats.Length; i++)
        {
            acts[i * 7 + Schema.ActSeat] = seats[i];
        }
        return acts;
    }

    // -------------------------------------------------------------------------
    // 1. Multiplayer Choice Double-Send (ChoiceCommitHelper)
    // -------------------------------------------------------------------------

    [Fact]
    public void ChoiceCommitHelper_PostCommitException_SendsExactlyOneChoice()
    {
        int sendCount = 0;
        int fallbackCount = 0;
        Exception? capturedPostErr = null;

        bool committed = ChoiceCommitHelper.CommitOnce(
            sendChoice: () => sendCount++,
            sendFallback: () => fallbackCount++,
            onPostCommit: () => throw new InvalidOperationException("card title format boom"),
            onSendError: _ => throw new Xunit.Sdk.XunitException("onSendError must not fire"),
            onPostCommitError: ex => capturedPostErr = ex);

        Assert.True(committed);
        Assert.Equal(1, sendCount);
        Assert.Equal(0, fallbackCount);
        Assert.IsType<InvalidOperationException>(capturedPostErr);
    }

    [Fact]
    public void ChoiceCommitHelper_SendFailureBeforeCommit_SendsFallbackOnce()
    {
        int sendCount = 0;
        int fallbackCount = 0;
        Exception? capturedSendErr = null;

        bool committed = ChoiceCommitHelper.CommitOnce(
            sendChoice: () =>
            {
                sendCount++;
                throw new InvalidOperationException("encode boom");
            },
            sendFallback: () => fallbackCount++,
            onPostCommit: () => throw new Xunit.Sdk.XunitException("onPostCommit must not fire"),
            onSendError: ex => capturedSendErr = ex,
            onPostCommitError: _ => throw new Xunit.Sdk.XunitException("onPostCommitError must not fire"));

        Assert.False(committed);
        Assert.Equal(1, sendCount);
        Assert.Equal(1, fallbackCount);
        Assert.IsType<InvalidOperationException>(capturedSendErr);
    }

    // -------------------------------------------------------------------------
    // 2. Strict Seat + Ban Action Masking (PureCsEngine.SelectMaskedAction)
    // -------------------------------------------------------------------------

    [Fact]
    public void SelectMaskedAction_AllRequestedSeatActionsBanned_ReturnsNoValidAction()
    {
        float[] logits = { 10f, 5f, 8f };
        int[] acts = MakeActs(0, 1, 1);

        ActionMaskSelection sel = PureCsEngine.SelectMaskedAction(
            logits, logits.Length, acts, hasActs: true, seat: 1, bannedRows: new[] { 1, 2 });

        Assert.False(sel.HasValidAction);
        Assert.Equal(-1, sel.ChosenRow);
        Assert.Equal(-1, sel.Top1Row);
        Assert.All(sel.Probs, p => Assert.Equal(0f, p));
    }

    [Fact]
    public void SelectMaskedAction_RequestedSeatAbsent_DoesNotStealOtherSeatAction()
    {
        float[] logits = { 10f, 5f };
        int[] acts = MakeActs(0, 2);

        ActionMaskSelection sel = PureCsEngine.SelectMaskedAction(
            logits, logits.Length, acts, hasActs: true, seat: 1, bannedRows: null);

        Assert.False(sel.HasValidAction);
        Assert.Equal(-1, sel.ChosenRow);
        Assert.Contains("seat 1", sel.Reason);
    }

    [Fact]
    public void SelectMaskedAction_AllLogitsNonFinite_ReturnsNoValidAction()
    {
        float[] logits = { float.NaN, float.PositiveInfinity, float.NegativeInfinity };
        int[] acts = MakeActs(1, 1, 1);

        ActionMaskSelection sel = PureCsEngine.SelectMaskedAction(
            logits, logits.Length, acts, hasActs: true, seat: 1, bannedRows: null);

        Assert.False(sel.HasValidAction);
        Assert.Equal(-1, sel.ChosenRow);
        Assert.All(sel.Probs, p => Assert.Equal(0f, p));
    }

    [Fact]
    public void SelectMaskedAction_HighestScoringBanned_PicksSecondBestWithinSeat()
    {
        float[] logits = { 99f, 10f, 7f, 2f };
        int[] acts = MakeActs(0, 1, 1, 1);

        ActionMaskSelection sel = PureCsEngine.SelectMaskedAction(
            logits, logits.Length, acts, hasActs: true, seat: 1, bannedRows: new[] { 1 });

        Assert.True(sel.HasValidAction);
        Assert.Equal(2, sel.ChosenRow);
        Assert.Equal(2, sel.Top1Row);
        Assert.Equal(3, sel.Top2Row);
        Assert.Equal(0f, sel.Probs[0]);
        Assert.Equal(0f, sel.Probs[1]);
        Assert.True(sel.Probs[2] > sel.Probs[3]);
    }

    [Fact]
    public void SelectMaskedAction_CombatSeat0AndJointMinusOne_SelectsValidActionsCleanly()
    {
        // Joint frame: 6 actions for human Seat 0 (5 cards + End Turn) + 3 actions for AI Seat 1
        float[] logits = { 0.4f, 0.2f, 0.1f, 0.3f, 2.1f, -1.0f, 3.5f, 0.5f, -0.5f };
        int[] acts = MakeActs(0, 0, 0, 0, 0, 0, 1, 1, 1);

        // Tutor query (seat = 0) must keep all 6 Seat 0 actions and ignore Seat 1's higher logit
        ActionMaskSelection seat0 = PureCsEngine.SelectMaskedAction(
            logits, logits.Length, acts, hasActs: true, seat: 0, bannedRows: null);
        Assert.True(seat0.HasValidAction);
        Assert.Equal(4, seat0.ChosenRow);
        Assert.Equal(4, seat0.Top1Row);
        Assert.Equal(0, seat0.Top2Row);
        Assert.True(seat0.Probs[4] > seat0.Probs[0]);
        Assert.Equal(0f, seat0.Probs[6]);
        Assert.Equal(0f, seat0.Probs[7]);
        Assert.Equal(0f, seat0.Probs[8]);

        // Joint coordinator query (seat = -1) must score across all seats
        ActionMaskSelection joint = PureCsEngine.SelectMaskedAction(
            logits, logits.Length, acts, hasActs: true, seat: -1, bannedRows: null);
        Assert.True(joint.HasValidAction);
        Assert.Equal(6, joint.ChosenRow);
        Assert.Equal(6, joint.Top1Row);
        Assert.Equal(4, joint.Top2Row);
    }

    [Fact]
    public void SelectMaskedAction_SingleValidAlternative_PicksItCleanly()
    {
        float[] logits = { 50f, 40f, -3f };
        int[] acts = MakeActs(0, 1, 1);

        ActionMaskSelection sel = PureCsEngine.SelectMaskedAction(
            logits, logits.Length, acts, hasActs: true, seat: 1, bannedRows: new[] { 1 });

        Assert.True(sel.HasValidAction);
        Assert.Equal(2, sel.ChosenRow);
        Assert.Equal(1f, sel.Probs[2], precision: 5);
        Assert.Equal(0f, sel.Probs[0]);
        Assert.Equal(0f, sel.Probs[1]);
    }

    // -------------------------------------------------------------------------
    // 3. Map Suggestion Retention Across Close/Reopen (#107)
    // -------------------------------------------------------------------------

    [Fact]
    public void MapSuggestionStateTracker_CloseDuringInferenceThenReopen_DeliversRetainedPlan()
    {
        var tracker = new MapSuggestionStateTracker();
        var floor1 = (0, 1);

        // Open map -> request inference
        Assert.Equal(MapSuggestionTickAction.StartRequest, tracker.Evaluate(floor1));
        tracker.MarkRequested(floor1);

        // Still in flight while open
        Assert.Equal(MapSuggestionTickAction.AwaitInFlight, tracker.Evaluate(floor1));

        // Player closes map; inference completes while closed -> retain resolved plan, do NOT mark rendered
        tracker.MarkResolved(floor1);
        Assert.Equal(MapSuggestionStateTracker.None, tracker.RenderedFloor);

        // Player reopens map on same floor -> must render retained plan (NOT suppressed!)
        Assert.Equal(MapSuggestionTickAction.RenderRetained, tracker.Evaluate(floor1));

        // Once actually rendered on the open map -> subsequent ticks do not re-render
        tracker.MarkRendered(floor1);
        Assert.Equal(MapSuggestionTickAction.AlreadyRendered, tracker.Evaluate(floor1));
    }

    [Fact]
    public void MapSuggestionStateTracker_NotRequestedWhenBrainOrSeatsMissing_RetriesNextTick()
    {
        var tracker = new MapSuggestionStateTracker();
        var floor2 = (0, 2);

        // Caller sees StartRequest, discovers brain == null / activeSeats == 0, and does NOT call MarkRequested.
        Assert.Equal(MapSuggestionTickAction.StartRequest, tracker.Evaluate(floor2));
        Assert.Equal(MapSuggestionTickAction.StartRequest, tracker.Evaluate(floor2));
    }

    // -------------------------------------------------------------------------
    // 4. SelectionCaptureTracker AsyncLocal Hygiene
    // -------------------------------------------------------------------------

    private sealed class FakePrompt
    {
        public string Owner = "";
        public bool IsOpen = true;
        public bool Claimed;
    }

    [Fact]
    public void SelectionCaptureTracker_Clear_ClearsActiveAsyncLocalSlotsAndOpenLists()
    {
        var tracker = new SelectionCaptureTracker<FakePrompt>();
        var ai = new FakePrompt { Owner = "ai" };
        var local = new FakePrompt { Owner = "local" };

        tracker.Push(ai, created: true, isLocal: false);
        tracker.RegisterOpen(ai, isLocal: false, p => p.IsOpen);
        tracker.Push(local, created: true, isLocal: true);
        tracker.RegisterOpen(local, isLocal: true, p => p.IsOpen);

        Assert.Same(ai, tracker.CurrentValue);
        Assert.Same(local, tracker.LocalCurrentValue);
        Assert.Equal(1, tracker.OpenCount);
        Assert.Equal(1, tracker.LocalOpenCount);

        tracker.Clear();

        Assert.Null(tracker.CurrentValue);
        Assert.Null(tracker.LocalCurrentValue);
        Assert.Equal(0, tracker.OpenCount);
        Assert.Equal(0, tracker.LocalOpenCount);
    }

    [Fact]
    public void SelectionCaptureTracker_ClaimFor_RejectsClosedActivePrompt()
    {
        var tracker = new SelectionCaptureTracker<FakePrompt>();
        var closed = new FakePrompt { Owner = "s1", IsOpen = false };
        var open = new FakePrompt { Owner = "s1", IsOpen = true };

        tracker.RegisterOpen(open, isLocal: false, p => p.IsOpen);
        tracker.Push(closed, created: false, isLocal: false);

        FakePrompt? claimed = tracker.ClaimFor(
            p => p.IsOpen,
            p => p.Claimed,
            p => p.Owner == "s1",
            p => p.Claimed = true);

        Assert.Same(open, claimed);
        Assert.False(closed.Claimed);
        Assert.True(open.Claimed);
    }

    [Fact]
    public void SelectionCaptureTracker_RestoreScopeOnException_RestoresPreviousAsyncLocal()
    {
        var tracker = new SelectionCaptureTracker<FakePrompt>();
        var outer = new FakePrompt { Owner = "outer" };
        var inner = new FakePrompt { Owner = "inner" };

        var outerScope = tracker.Push(outer, created: true, isLocal: false);
        var innerScope = tracker.Push(inner, created: true, isLocal: false);
        Assert.Same(inner, tracker.CurrentValue);

        // Simulate Harmony Finalizer running when patched method throws (skipping Post)
        tracker.RestoreScope(innerScope);
        Assert.Same(outer, tracker.CurrentValue);

        // Calling RestoreScope twice is idempotent
        tracker.RestoreScope(innerScope);
        Assert.Same(outer, tracker.CurrentValue);

        tracker.RestoreScope(outerScope);
        Assert.Null(tracker.CurrentValue);
    }

    // -------------------------------------------------------------------------
    // 5. ConfigMigration v4 -> v5 (Default brain_mode = "purecs")
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("local", "purecs")]
    [InlineData("", "purecs")]
    [InlineData("purecs", "purecs")]
    [InlineData("tcp", "tcp")]
    [InlineData("heuristic", "heuristic")]
    public void ConfigMigration_V4ToV5_MigratesLocalOnceAndPreservesExplicitOverrides(string inputMode, string expectedMode)
    {
        bool showBadges = true;
        TutorPlayMode playMode = TutorPlayMode.Live;
        bool mulligan = false;
        bool enableFreeChat = false;
        string brainMode = inputMode;

        bool migrated = ConfigMigration.Apply(
            existingVersion: 4,
            ref showBadges,
            ref playMode,
            ref mulligan,
            ref enableFreeChat,
            ref brainMode,
            out int newVersion);

        Assert.True(migrated);
        Assert.Equal(ConfigMigration.CurrentConfigVersion, newVersion);
        Assert.Equal(expectedMode, brainMode);
    }

    [Fact]
    public void ConfigMigration_V5RoundTrip_PreservesExplicitLocalOverride()
    {
        bool showBadges = true;
        TutorPlayMode playMode = TutorPlayMode.Live;
        bool mulligan = false;
        bool enableFreeChat = false;
        string brainMode = "local";

        bool migrated = ConfigMigration.Apply(
            existingVersion: ConfigMigration.CurrentConfigVersion,
            ref showBadges,
            ref playMode,
            ref mulligan,
            ref enableFreeChat,
            ref brainMode,
            out int newVersion);

        Assert.False(migrated);
        Assert.Equal(ConfigMigration.CurrentConfigVersion, newVersion);
        Assert.Equal("local", brainMode);
    }
}
