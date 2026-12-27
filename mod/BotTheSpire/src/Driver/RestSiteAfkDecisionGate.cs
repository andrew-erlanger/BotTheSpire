using System;
using System.Collections.Generic;

namespace BotTheSpire.Driver;

/// <summary>
/// Next action for local Seat 0 BRB (AFK Autopilot) while inside a <c>RestSiteRoom</c> (Campfire).
/// </summary>
public enum RestSiteAfkAction
{
    /// <summary>Do nothing on this tick and re-evaluate on the next tick.</summary>
    Wait = 0,

    /// <summary>Mark local seat as acted in <c>_restActed</c> without clicking Proceed yet (e.g., map already open or waiting for bots/VFX).</summary>
    MarkActedAndWait = 1,

    /// <summary>Choose and execute a campfire option (do NOT mark <c>_restActed</c> until execution is confirmed).</summary>
    ChooseOption = 2,

    /// <summary>Click the already-enabled <c>ProceedButton</c> on <c>NRestSiteRoom</c>.</summary>
    ClickProceed = 3,

    /// <summary>Enable <c>ProceedButton</c> (via <c>ShowProceedButton</c>) and proceed out of the campfire room.</summary>
    ForceEnableAndClickProceed = 4,
}

/// <summary>
/// Pure-C# snapshot of all campfire state relevant to local BRB Autopilot progression.
/// </summary>
public readonly struct RestSiteAfkSnapshot
{
    public bool LocalAlive { get; init; }
    public bool LocalAlreadyMarkedActed { get; init; }
    public bool LocalRestInFlight { get; init; }
    public bool RoomUiReady { get; init; }
    public bool ChoicesVisible { get; init; }
    public int TotalOptionCount { get; init; }
    public int EnabledOptionCount { get; init; }
    public bool HasChosenOptionInSync { get; init; }
    public bool ProceedButtonEnabled { get; init; }
    public bool AllAliveAiBotsActed { get; init; }
    public bool HasPendingMendTarget { get; init; }
    public bool IsTargetSelectionOpen { get; init; }
    public bool HasBlockingOverlay { get; init; }
    public bool HasOpenModal { get; init; }
    public bool IsMapOpen { get; init; }
    public bool HasPendingRemoteChoices { get; init; }
    public bool HasCardSelectInFlight { get; init; }
    public bool CanAttemptProceed { get; init; }
    public bool IsRetryBackoffActive { get; init; }
    public int ConsecutiveDispatchFailures { get; init; }
    public bool ProceedEnableGraceElapsed { get; init; }
}

/// <summary>
/// Deterministic decision returned by <see cref="RestSiteAfkDecisionGate.Evaluate"/>.
/// </summary>
public readonly struct RestSiteAfkDecision
{
    public RestSiteAfkAction Action { get; init; }
    public bool ShouldMarkLocalActed { get; init; }
    public string Reason { get; init; }
}

/// <summary>
/// Pure-C# state machine &amp; retry helper for local BRB (AFK Autopilot) at Campfire (<c>RestSiteRoom</c>).
/// Eliminates every campfire deadlock: already-acted human + ProceedButton enabled, open map after human acted,
/// dead AI teammates, premature <c>_restActed</c> poisoning on dispatch failure or toggle off/on,
/// FTUE/overlay interference, SpireNet skip/disabled option selection, and zero-enabled-option softlocks.
/// </summary>
public static class RestSiteAfkDecisionGate
{
    public const int MaxConsecutiveDispatchFailures = 5;
    public const ulong ProceedEnableGraceMs = 3500UL;

    public static RestSiteAfkDecision Evaluate(in RestSiteAfkSnapshot s)
    {
        if (s.LocalRestInFlight)
        {
            return new RestSiteAfkDecision
            {
                Action = RestSiteAfkAction.Wait,
                ShouldMarkLocalActed = false,
                Reason = "rest_in_flight",
            };
        }

        bool alreadyCompletedBeforeBrr = !s.LocalAlive
            || (s.TotalOptionCount == 0 && (s.ProceedButtonEnabled || s.HasChosenOptionInSync || s.IsMapOpen))
            || (s.TotalOptionCount > 0 && s.EnabledOptionCount == 0);

        bool shouldMarkActed = false;

        // If map is already open (e.g., human used campfire AND clicked Proceed before toggling BRB ON),
        // mark acted immediately so IsLocalSeatReadyForMapVote unblocks on this exact tick.
        if (s.IsMapOpen)
        {
            if (!s.LocalAlreadyMarkedActed && alreadyCompletedBeforeBrr)
            {
                return new RestSiteAfkDecision
                {
                    Action = RestSiteAfkAction.MarkActedAndWait,
                    ShouldMarkLocalActed = true,
                    Reason = "human_already_opened_map",
                };
            }
            return new RestSiteAfkDecision
            {
                Action = RestSiteAfkAction.Wait,
                ShouldMarkLocalActed = false,
                Reason = "map_already_open",
            };
        }

        // Never dispatch a new campfire option or click Proceed underneath an open modal (e.g. NRestSiteFtue),
        // blocking overlay (e.g. NDeckUpgradeSelectScreen), Mend target selection, or in-flight card selection.
        if (s.HasOpenModal
            || s.HasBlockingOverlay
            || s.IsTargetSelectionOpen
            || s.HasPendingMendTarget
            || s.HasPendingRemoteChoices
            || s.HasCardSelectInFlight)
        {
            return new RestSiteAfkDecision
            {
                Action = RestSiteAfkAction.Wait,
                ShouldMarkLocalActed = false,
                Reason = "blocked_by_ui_or_choice",
            };
        }

        // Phase 1: Determine whether Seat 0 still needs to pick a campfire option.
        if (!s.LocalAlreadyMarkedActed)
        {
            if (alreadyCompletedBeforeBrr)
            {
                // Human already used campfire (or is dead, or no enabled options exist) ->
                // mark acted and fall straight through to Phase 2 (Proceed) on the SAME tick!
                shouldMarkActed = true;
            }
            else if (!s.RoomUiReady || s.TotalOptionCount == 0)
            {
                // Frame-0 room/options still initializing — wait cleanly without skipping campfire.
                return new RestSiteAfkDecision
                {
                    Action = RestSiteAfkAction.Wait,
                    ShouldMarkLocalActed = false,
                    Reason = "waiting_for_room_or_options",
                };
            }
            else if (!s.ChoicesVisible && !s.ProceedButtonEnabled)
            {
                // NRestSiteRoom.ShowFtueIfNeeded hides _choicesContainer briefly before popping NRestSiteFtue.
                return new RestSiteAfkDecision
                {
                    Action = RestSiteAfkAction.Wait,
                    ShouldMarkLocalActed = false,
                    Reason = "waiting_for_choices_visible",
                };
            }
            else if (s.ConsecutiveDispatchFailures >= MaxConsecutiveDispatchFailures)
            {
                // Escape valve: never spin forever if an unexpected STS2 UI state refuses option selection.
                shouldMarkActed = true;
            }
            else if (s.IsRetryBackoffActive)
            {
                return new RestSiteAfkDecision
                {
                    Action = RestSiteAfkAction.Wait,
                    ShouldMarkLocalActed = false,
                    Reason = "retry_backoff",
                };
            }
            else
            {
                // Normal untouched campfire: dispatch option, but do NOT mark _restActed until confirmed!
                return new RestSiteAfkDecision
                {
                    Action = RestSiteAfkAction.ChooseOption,
                    ShouldMarkLocalActed = false,
                    Reason = "choose_campfire_option",
                };
            }
        }

        // Phase 2: Seat 0 is done with campfire — wait for alive AI teammates, then click Proceed.
        if (!s.AllAliveAiBotsActed)
        {
            return new RestSiteAfkDecision
            {
                Action = shouldMarkActed ? RestSiteAfkAction.MarkActedAndWait : RestSiteAfkAction.Wait,
                ShouldMarkLocalActed = shouldMarkActed,
                Reason = "waiting_for_alive_ai_bots",
            };
        }

        if (!s.RoomUiReady)
        {
            return new RestSiteAfkDecision
            {
                Action = shouldMarkActed ? RestSiteAfkAction.MarkActedAndWait : RestSiteAfkAction.Wait,
                ShouldMarkLocalActed = shouldMarkActed,
                Reason = "room_ui_not_ready_for_proceed",
            };
        }

        if (!s.CanAttemptProceed)
        {
            return new RestSiteAfkDecision
            {
                Action = shouldMarkActed ? RestSiteAfkAction.MarkActedAndWait : RestSiteAfkAction.Wait,
                ShouldMarkLocalActed = shouldMarkActed,
                Reason = "proceed_cooldown",
            };
        }

        if (s.ProceedButtonEnabled)
        {
            return new RestSiteAfkDecision
            {
                Action = RestSiteAfkAction.ClickProceed,
                ShouldMarkLocalActed = shouldMarkActed,
                Reason = shouldMarkActed ? "already_acted_click_proceed" : "click_proceed",
            };
        }

        // ProceedButton is still disabled even though local seat is done.
        // Force-enable & proceed when STS2 would never call ShowProceedButton (dead local player,
        // zero enabled options e.g. Coffee Dripper + maxed deck, repeated dispatch failure escape valve,
        // or VFX grace period elapsed after choosing an option).
        bool mustForceEnableProceed = !s.LocalAlive
            || (s.TotalOptionCount > 0 && s.EnabledOptionCount == 0)
            || s.ConsecutiveDispatchFailures >= MaxConsecutiveDispatchFailures
            || s.ProceedEnableGraceElapsed;

        if (mustForceEnableProceed)
        {
            return new RestSiteAfkDecision
            {
                Action = RestSiteAfkAction.ForceEnableAndClickProceed,
                ShouldMarkLocalActed = shouldMarkActed,
                Reason = "force_enable_proceed",
            };
        }

        return new RestSiteAfkDecision
        {
            Action = shouldMarkActed ? RestSiteAfkAction.MarkActedAndWait : RestSiteAfkAction.Wait,
            ShouldMarkLocalActed = shouldMarkActed,
            Reason = "waiting_for_proceed_enable",
        };
    }

    /// <summary>
    /// Returns true once every alive, connected AI teammate has acted at the campfire.
    /// Dead or disconnected AI bots are skipped so they never deadlock BRB Proceed.
    /// </summary>
    public static bool AreAllAliveAiBotsActed(
        IReadOnlyList<int> aiSeats,
        Func<int, bool> isAliveAndConnected,
        Func<int, bool> isSeatActed)
    {
        if (aiSeats == null || aiSeats.Count == 0) return true;
        for (int i = 0; i < aiSeats.Count; i++)
        {
            int seat = aiSeats[i];
            if (!isAliveAndConnected(seat)) continue;
            if (!isSeatActed(seat)) return false;
        }
        return true;
    }

    /// <summary>
    /// Resolves a valid, enabled campfire option index. Never returns -1 ("skip") while any enabled
    /// campfire option exists, preventing SpireNet's <c>Verb.Proceed</c> or a disabled option from
    /// leaving a fresh campfire stuck with a disabled ProceedButton.
    /// </summary>
    public static int ResolveOptionIndex(int proposedIndex, IReadOnlyList<bool> optionEnabledFlags, int fallbackIndex = -1)
    {
        if (optionEnabledFlags == null || optionEnabledFlags.Count == 0) return -1;

        if (proposedIndex >= 0 && proposedIndex < optionEnabledFlags.Count && optionEnabledFlags[proposedIndex])
        {
            return proposedIndex;
        }

        if (fallbackIndex >= 0 && fallbackIndex < optionEnabledFlags.Count && optionEnabledFlags[fallbackIndex])
        {
            return fallbackIndex;
        }

        for (int i = 0; i < optionEnabledFlags.Count; i++)
        {
            if (optionEnabledFlags[i]) return i;
        }

        return -1;
    }

    /// <summary>
    /// Computes the retry delay after a failed campfire dispatch attempt (600ms -> 1000ms -> 1500ms).
    /// </summary>
    public static ulong ComputeRetryBackoffMs(int consecutiveFailures) => consecutiveFailures switch
    {
        <= 1 => 600UL,
        2 => 1000UL,
        _ => 1500UL,
    };

    /// <summary>
    /// Verifies whether a dispatched campfire option actually took effect in STS2 state.
    /// Needed because <c>NRestSiteButton.SelectOption(opt)</c> returns a void <c>Task</c> and can silently
    /// fail or cancel without enabling <c>ProceedButton</c>.
    /// </summary>
    public static bool DidRestOptionTakeEffect(
        bool explicitDirectSuccess,
        int optionsBefore,
        int optionsAfter,
        int historyChoicesBefore,
        int historyChoicesAfter,
        bool hasChosenOptionInSync,
        bool proceedButtonEnabled,
        bool roomNoLongerActive)
    {
        if (explicitDirectSuccess || roomNoLongerActive || proceedButtonEnabled) return true;
        if (historyChoicesAfter > historyChoicesBefore) return true;
        if (optionsBefore > 0 && optionsAfter < optionsBefore) return true;
        if (hasChosenOptionInSync && optionsAfter == 0) return true;
        return false;
    }

    /// <summary>
    /// Single source of truth for whether local Seat 0 has completed <c>RestSiteRoom</c> and is allowed
    /// to cast a Map vote under BRB Autopilot.
    /// </summary>
    public static bool IsLocalSeatRestCompletedForMapVote(
        bool localAlreadyMarkedActed,
        bool localAlive,
        int totalOptionCount,
        int enabledOptionCount,
        bool hasChosenOptionInSync,
        bool proceedButtonEnabled,
        bool mapOpen)
    {
        if (localAlreadyMarkedActed || !localAlive) return true;
        if (totalOptionCount == 0 && (proceedButtonEnabled || hasChosenOptionInSync || mapOpen)) return true;
        if (totalOptionCount > 0 && enabledOptionCount == 0) return true;
        return false;
    }
}
