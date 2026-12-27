using System;

namespace BotTheSpire.Driver;

/// <summary>
/// Pure-C# contract governing user-issued Manual Hold ("Wait" / "Hold" / "Stop") vs. Beat 1 Telegraph
/// counter-ping windows (zero Godot/MegaCrit runtime dependencies).
///
/// Strict User Wait Contract:
///   - When the human tells bots to Wait, bots stay held INDEFINITELY with ZERO wall-clock auto-expiry
///     and ZERO premature release when the human plays cards or drinks potions.
///   - A user manual hold releases ONLY when:
///       1. The human explicitly says Go / Resume (handled directly via <c>ClearManualHold</c> / <c>SkipHumanYield</c>), OR
///       2. The human ends their own turn (<paramref name="anyHumanStillActing"/> becomes false, preventing combat deadlock), OR
///       3. Combat ends / run exits (<paramref name="inCombat"/> becomes false).
/// </summary>
public static class ManualHoldPolicy
{
    /// <summary>
    /// Evaluates whether an active hold should automatically release on the current combat tick.
    /// </summary>
    public static bool ShouldReleaseHoldOnTick(
        bool manualHoldRequested,
        bool isTelegraph,
        bool inCombat,
        bool anyHumanStillActing,
        bool humanActedSinceHold,
        ulong nowMs,
        ulong holdUntilMs)
    {
        if (!manualHoldRequested) return false;
        if (!inCombat || !anyHumanStillActing) return true;

        // User-issued manual hold: NEVER auto-expires on time and NEVER releases when the human plays cards!
        if (!isTelegraph) return false;

        // Brief ~1.5s Beat 1 Telegraph counter-ping window: expires on timeout or human action.
        bool expired = holdUntilMs > 0UL && nowMs >= holdUntilMs;
        return humanActedSinceHold || expired;
    }

    /// <summary>
    /// Returns true while AI bots are strictly forbidden from playing cards, drinking potions, or ending turn.
    /// </summary>
    public static bool ShouldBlockAllBotCombatActions(
        bool manualHoldRequested,
        bool isTelegraph,
        bool inCombat,
        bool anyHumanStillActing,
        bool humanActedSinceHold,
        ulong nowMs,
        ulong holdUntilMs)
    {
        if (!manualHoldRequested) return false;
        return !ShouldReleaseHoldOnTick(
            manualHoldRequested,
            isTelegraph,
            inCombat,
            anyHumanStillActing,
            humanActedSinceHold,
            nowMs,
            holdUntilMs);
    }

    /// <summary>
    /// Returns true when a typed chat message explicitly asks holding bots to resume playing.
    /// </summary>
    public static bool IsResumeChatCommand(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string lower = raw.Trim().ToLowerInvariant();
        return lower == "go"
            || lower == "resume"
            || lower == "unpause"
            || lower == "go ahead"
            || lower == "play"
            || lower == "continue"
            || lower == "ok go"
            || lower == "okay go"
            || lower == "your turn"
            || lower == "ready"
            || lower.StartsWith("go ", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true when a typed chat message asks bots to wait/hold.
    /// </summary>
    public static bool IsWaitChatCommand(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string lower = raw.Trim().ToLowerInvariant();
        return lower == "wait"
            || lower == "hold"
            || lower == "pause"
            || lower == "stop"
            || lower == "hold on"
            || lower == "wait up"
            || lower.StartsWith("wait ", StringComparison.Ordinal)
            || lower.StartsWith("hold ", StringComparison.Ordinal);
    }
}
