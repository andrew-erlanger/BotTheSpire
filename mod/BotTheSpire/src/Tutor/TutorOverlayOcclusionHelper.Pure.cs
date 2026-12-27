namespace BotTheSpire.Tutor;

/// <summary>
/// Pure-C# surface enum mirroring <c>AutopilotDecisionSurface</c> / <c>EvalSurface</c>
/// so <see cref="TutorOverlayOcclusionHelper"/> has zero Godot/STS2 runtime dependencies and
/// serves as the single source of truth shared by <c>TutorWhatIfController</c> and
/// <c>AutopilotProbOverlay</c>.
/// </summary>
public enum TutorOverlaySurfaceKind : byte
{
    None = 0,
    Combat = 1,
    CardReward = 2,
    Shop = 3,
    Campfire = 4,
    Event = 5,
    Map = 6,
    Relic = 7,
    CardSelect = 8,
    Bundle = 9,
    Reward = 10,
}

/// <summary>
/// Main-thread snapshot of STS2's live screen and occlusion state.
/// </summary>
public readonly struct TutorOverlayOcclusionSnapshot
{
    public bool IsInCombat { get; init; }
    public bool IsMapOpen { get; init; }
    public bool IsMapTravelEnabled { get; init; }
    public bool IsMapTraveling { get; init; }
    /// <summary>
    /// True when <c>NCapstoneContainer.Instance.InUse</c> is true (Deck view, Draw/Discard/Exhaust
    /// card piles, Pause menu, Settings, Compendium, expanded multiplayer player state, etc.).
    /// </summary>
    public bool IsCapstoneOpen { get; init; }
    /// <summary>
    /// True when <c>NGame.Instance.InspectCardScreen</c> or <c>NGame.Instance.InspectRelicScreen</c>
    /// is visible in the scene tree.
    /// </summary>
    public bool IsInspectOverlayOpen { get; init; }
    /// <summary>True when <c>NOverlayStack.Instance.Peek() != null</c>.</summary>
    public bool HasBlockingOverlay { get; init; }
    public bool IsHandInCardSelection { get; init; }
    public bool IsCardRewardTop { get; init; }
    public bool IsBundleTop { get; init; }
    public bool IsCardSelectTop { get; init; }
    public bool IsChooseRelicTop { get; init; }
    public bool IsRewardsTop { get; init; }
    public bool IsTerminalRewardsTop { get; init; }
    public bool IsTreasureRelicCollectionOpen { get; init; }
}

/// <summary>
/// Single source of truth for Tutor / Autopilot move-badge occlusion across STS2 screens.
///
/// <para>Root cause fixed: when opening the Map during Combat (<c>NMapScreen.IsOpen == true</c>,
/// <c>IsTravelEnabled == false</c>), <c>AutopilotProbOverlay.IsSurfaceStillLive(Combat)</c> hid
/// the pills on frame A, while <c>TutorWhatIfController.TryPrecomputeActiveSurface()</c> only
/// checked <c>NOverlayStack.Peek()</c> and re-published cached Combat pills every 160 ms on frame B,
/// causing visible ping-pong flicker. Sharing this helper across BOTH controller (precompute,
/// badge sync, hover whisper) and overlay (update, per-frame liveness) guarantees they can never
/// disagree.</para>
/// </summary>
public static class TutorOverlayOcclusionHelper
{
    /// <summary>
    /// True when a full-screen peek/modal view (Map, Deck/Piles/Pause/Settings capstone, or
    /// card/relic inspect modal) is currently open.
    /// </summary>
    public static bool IsPeekOccluded(in TutorOverlayOcclusionSnapshot state)
    {
        return state.IsMapOpen
            || state.IsCapstoneOpen
            || state.IsInspectOverlayOpen;
    }

    /// <summary>
    /// True on the exact transition frame where a Map / Capstone / Inspect peek closes,
    /// so cached Tutor pills can reappear immediately without waiting for the 160 ms poll timer.
    /// </summary>
    public static bool ShouldForceRefreshOnPeekClose(bool prevPeekOccluded, bool nowPeekOccluded)
    {
        return prevPeekOccluded && !nowPeekOccluded;
    }

    /// <summary>
    /// True when the Map screen is open for actual travel selection rather than passive peeking
    /// (e.g., peeking at the Map during Combat, Shop, Campfire, Event, or unfinished Rewards).
    /// </summary>
    public static bool IsMapActiveForNavigation(in TutorOverlayOcclusionSnapshot state)
    {
        return state.IsMapOpen
            && state.IsMapTravelEnabled
            && !state.IsMapTraveling
            && !state.IsCapstoneOpen
            && !state.IsInspectOverlayOpen
            && !state.IsInCombat;
    }

    /// <summary>
    /// True when the controller must immediately suppress Tutor badges and skip surface polling
    /// (while keeping <c>_cached</c> warm) because a Capstone/Inspect modal or passive Map peek
    /// is covering the active decision surface.
    /// </summary>
    public static bool ShouldSuppressForPassiveMapOrModal(in TutorOverlayOcclusionSnapshot state)
    {
        if (state.IsCapstoneOpen || state.IsInspectOverlayOpen) return true;
        return state.IsMapOpen && !IsMapActiveForNavigation(state);
    }

    /// <summary>
    /// True when a non-overlay room surface (Combat, Shop, Campfire, Event, Treasure chest)
    /// is covered by a Map, Capstone, Inspect, or OverlayStack screen.
    /// </summary>
    public static bool IsNonOverlaySurfaceOccluded(in TutorOverlayOcclusionSnapshot state)
    {
        return state.IsMapOpen
            || state.IsCapstoneOpen
            || state.IsInspectOverlayOpen
            || state.HasBlockingOverlay;
    }

    /// <summary>
    /// True when <paramref name="surface"/> is currently unobstructed and eligible for BOTH
    /// Tutor badge publication (<c>TutorWhatIfController</c>) and overlay display
    /// (<c>AutopilotProbOverlay</c>).
    /// </summary>
    public static bool IsSurfaceVisibleAndUnoccluded(
        TutorOverlaySurfaceKind surface,
        in TutorOverlayOcclusionSnapshot state)
    {
        switch (surface)
        {
            case TutorOverlaySurfaceKind.Combat:
                return state.IsInCombat
                    && !state.IsHandInCardSelection
                    && !IsNonOverlaySurfaceOccluded(state);

            case TutorOverlaySurfaceKind.Map:
                return IsMapActiveForNavigation(state);

            case TutorOverlaySurfaceKind.Shop:
            case TutorOverlaySurfaceKind.Campfire:
            case TutorOverlaySurfaceKind.Event:
                return !IsNonOverlaySurfaceOccluded(state);

            case TutorOverlaySurfaceKind.CardReward:
                return state.IsCardRewardTop
                    && !IsPeekOccluded(state);

            case TutorOverlaySurfaceKind.Bundle:
                return state.IsBundleTop
                    && !IsPeekOccluded(state);

            case TutorOverlaySurfaceKind.CardSelect:
                if (IsPeekOccluded(state)) return false;
                if (state.IsCardSelectTop) return true;
                return state.IsHandInCardSelection && !state.HasBlockingOverlay;

            case TutorOverlaySurfaceKind.Relic:
                if (IsPeekOccluded(state)) return false;
                if (state.IsChooseRelicTop) return true;
                return !state.HasBlockingOverlay && state.IsTreasureRelicCollectionOpen;

            case TutorOverlaySurfaceKind.Reward:
                return state.IsRewardsTop
                    && !IsPeekOccluded(state);

            default:
                return false;
        }
    }
}
