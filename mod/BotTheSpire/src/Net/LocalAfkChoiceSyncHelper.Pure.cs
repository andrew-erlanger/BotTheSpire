using System;

namespace BotTheSpire.Net;

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) guard helpers for local Seat 0 BRB/AFK
/// <c>ICardSelector</c> completion and multiplayer <c>PlayerChoiceSynchronizer.SyncLocalChoice</c> relay.
///
/// STS2's <c>CardSelectCmd.From*</c> methods call <c>PlayerChoiceSynchronizer.ReserveChoiceId(player)</c>
/// BEFORE invoking <c>CardSelectorStack.LocalSelector.GetSelectedCards(...)</c>, then branch directly
/// past <c>SyncLocalChoice</c>. Without relaying the reserved choice ID on completion, remote Steam/ENet
/// peers block forever in <c>WaitForRemoteChoice</c> and deadlock End Turn.
/// </summary>
public static class LocalAfkChoiceSyncHelper
{
    /// <summary>
    /// True iff a local AFK card-select prompt MUST invoke <c>PlayerChoiceSynchronizer.SyncLocalChoice</c>
    /// before completing the selector <c>TaskCompletionSource</c>.
    /// </summary>
    public static bool ShouldSyncLocalAfkChoice(
        bool hasReservedChoiceId,
        bool alreadySynced,
        bool isMultiplayerNetService) =>
        hasReservedChoiceId && !alreadySynced && isMultiplayerNetService;

    /// <summary>
    /// True iff <c>ReserveChoiceId</c> belongs to the local host seat while BRB/AFK Autopilot is active.
    /// </summary>
    public static bool ShouldTrackReservedChoiceForAfk(
        bool isLocalSeatAfkAutopilot,
        bool isLocalPlayer) =>
        isLocalSeatAfkAutopilot && isLocalPlayer;

    /// <summary>
    /// Clamps min/max card selection bounds safely so an out-of-range prompt never throws or stalls.
    /// </summary>
    public static (int EffMin, int EffMax) ComputeSafeSelectionRange(int optionCount, int minSelect, int maxSelect)
    {
        if (optionCount <= 0) return (0, 0);
        int effMin = Math.Clamp(minSelect, 0, optionCount);
        int effMax = Math.Clamp(maxSelect, effMin, optionCount);
        return (effMin, effMax);
    }

    /// <summary>
    /// Ensures a completion callback (<c>Finish</c>) runs at most once, even if both a normal path
    /// and a fault/timeout fallback fire concurrently.
    /// </summary>
    public static bool TryClaimCompletion(ref int completionFlag) =>
        System.Threading.Interlocked.Exchange(ref completionFlag, 1) == 0;
}
