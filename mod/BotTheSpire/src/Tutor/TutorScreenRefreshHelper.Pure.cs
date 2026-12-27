namespace BotTheSpire.Tutor;

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) refresh-timing helper ensuring mid-screen
/// Live Tutor toggles (OFF → ON, Golf → Live, Move Badges OFF → ON) trigger an immediate
/// re-evaluation and badge repaint on the very next frame even when <c>BoardSig</c> is unchanged.
/// </summary>
public static class TutorScreenRefreshHelper
{
    public const ulong DefaultPollIntervalMs = 160UL;

    /// <summary>
    /// True when a settings transition requires clearing poll throttling / stale suppression and
    /// immediately re-evaluating &amp; redrawing the currently open decision surface.
    /// </summary>
    public static bool ShouldForceImmediateRefresh(
        bool prevTutorEnabled,
        bool nextTutorEnabled,
        bool prevGolfMode,
        bool nextGolfMode,
        bool prevShowBadges,
        bool nextShowBadges)
    {
        if (!nextTutorEnabled) return false;
        // OFF -> ON
        if (!prevTutorEnabled) return true;
        // Golf -> Live
        if (prevGolfMode && !nextGolfMode) return true;
        // Move Badges OFF -> ON while in Live mode
        if (!nextGolfMode && !prevShowBadges && nextShowBadges) return true;
        return false;
    }

    /// <summary>
    /// True when <c>TutorWhatIfController.Tick()</c> should poll the active surface right now.
    /// </summary>
    public static bool ShouldAllowPoll(
        ulong lastPollMs,
        ulong nowMs,
        ulong intervalMs,
        bool forceImmediateRefresh)
    {
        if (forceImmediateRefresh || lastPollMs == 0UL) return true;
        if (nowMs < lastPollMs) return true; // clock reset / wrap guard
        return (nowMs - lastPollMs) >= intervalMs;
    }

    /// <summary>
    /// True when the controller must re-evaluate or repaint even though <c>BoardSig</c> did not change.
    /// </summary>
    public static bool ShouldResyncSameSig(
        bool forceImmediateRefresh,
        bool hasMatchingCachedEval,
        bool overlayShowingMatchingSnapshot)
    {
        if (forceImmediateRefresh) return true;
        return hasMatchingCachedEval && !overlayShowingMatchingSnapshot;
    }
}
