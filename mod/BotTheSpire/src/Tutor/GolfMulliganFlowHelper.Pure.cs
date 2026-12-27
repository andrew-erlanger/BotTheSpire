namespace BotTheSpire.Tutor;

/// <summary>
/// Outcome when the player confirms <c>→ Play Anyway</c> on a paused Golf Mulligan modal.
/// </summary>
public enum GolfMulliganPlayAnywayOutcome
{
    CommitAndRecord = 0,
    AbortStaleNoPenalty = 1,
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) lifecycle and race-guard helpers for Golf Mode's
/// mid-air Blunder Mulligan flow across all decision surfaces.
/// </summary>
public static class GolfMulliganFlowHelper
{
    /// <summary>
    /// Decides whether clicking <c>→ Play Anyway</c> should commit and record the blunder verdict,
    /// or abort cleanly with zero scorecard penalty because a teammate action or screen transition
    /// invalidated the move while the modal was open.
    /// </summary>
    public static GolfMulliganPlayAnywayOutcome ResolvePlayAnywayOutcome(
        bool contextStillValid,
        bool canCommitMove) =>
        contextStillValid && canCommitMove
            ? GolfMulliganPlayAnywayOutcome.CommitAndRecord
            : GolfMulliganPlayAnywayOutcome.AbortStaleNoPenalty;

    /// <summary>
    /// True iff an open Golf Mulligan modal MUST be dismissed immediately (e.g. player switched
    /// Golf -> Live, turned Mulligan OFF, turned Tutor OFF, or exited the screen/turn).
    /// </summary>
    public static bool ShouldDismissOpenMulligan(
        bool tutorEnabled,
        bool isGolfMode,
        bool mulliganEnabled,
        bool contextStillValid) =>
        !tutorEnabled || !isGolfMode || !mulliganEnabled || !contextStillValid;

    /// <summary>
    /// True iff <c>↺ Take Back</c> on an Event intercepted at the synchronizer layer (<c>viaUiClick == false</c>)
    /// needs to restore the event room's cleared option buttons.
    /// </summary>
    public static bool ShouldRestoreEventOptionsOnTakeBack(
        bool viaUiClick,
        bool isSharedEvent,
        bool isEventFinished) =>
        !viaUiClick && !isSharedEvent && !isEventFinished;

    /// <summary>
    /// True iff <c>_bypassRestOptionIndex</c> must be cleared synchronously after calling
    /// <c>RestSiteSynchronizer.ChooseLocalOption</c> without going through the async button animation.
    /// </summary>
    public static bool ShouldClearRestBypassAfterDispatch(bool dispatchedViaAsyncButton) =>
        !dispatchedViaAsyncButton;

    /// <summary>
    /// True iff <c>_bypassShopEntry</c> must be cleared synchronously after attempting a bypassed purchase.
    /// </summary>
    public static bool ShouldClearShopBypassAfterDispatch(bool hasActiveSynchronizerTask) =>
        !hasActiveSynchronizerTask;

    /// <summary>
    /// Safely extracts the optional <c>button</c> argument from Harmony's name-agnostic <c>object[] __args</c>,
    /// avoiding parameter-name mismatch failures (<c>_</c> vs <c>inputEvent</c> vs <c>button</c>) across STS2 builds.
    /// </summary>
    public static T? ExtractFirstArg<T>(object[]? args) where T : class =>
        args != null && args.Length > 0 ? args[0] as T : null;
}
