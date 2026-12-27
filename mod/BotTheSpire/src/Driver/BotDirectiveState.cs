using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Brain;
using BotTheSpire.Driver.Agency;
using SpireHost.Driver;

namespace BotTheSpire.Driver;

public enum CombatStance
{
    Balanced = 0,
    PlaySafe = 1,
    GoAggressive = 2,
}

public enum PotionPolicy
{
    Auto = 0,
    SavePotions = 1,
    UsePotions = 2,
}

/// <summary>
/// Live user-issued tactical directives ("Talk Back to the AI") for the active run and combat.
/// Translates human quick commands (Focus Target, Play Safe / Go Aggressive, Save / Use Potions,
/// Manual Hold, Campfire Mend Me) into zero-retraining inference-time logit biases.
/// </summary>
public sealed class BotDirectiveState
{
    public const ulong ManualHoldDurationMs = 12000;
    public const float FocusTargetBias = 2.4f;
    public const float SavePotionsBias = -6.5f;
    public const float UsePotionsBias = 2.4f;
    public const float StanceCardBias = 1.1f;
    public const float MendMeBias = 4.5f;

    public CombatStance Stance { get; set; } = CombatStance.Balanced;
    public PotionPolicy Potions { get; set; } = PotionPolicy.Auto;
    public uint? FocusEnemyCombatId { get; set; }
    public string FocusEnemyName { get; set; } = "";
    public bool ManualHoldRequested { get; set; }
    public bool ManualHoldIsTelegraph { get; set; }
    public ulong ManualHoldStartedMs { get; set; }
    public ulong ManualHoldUntilMs { get; set; }
    public int RequestedMendHumanSeat { get; set; } = -1;
    public int Revision { get; private set; }

    // Per-seat Beat 3 negotiation opt-outs: true when a seat refused a directive (non-SafeMode).
    private const int MaxSeats = 4;
    private const int DirectiveKindCount = 9;
    private readonly bool[,] _seatOptOut = new bool[MaxSeats, DirectiveKindCount];

    public void Touch() => Revision++;

    public void SetSeatDirectiveOptOut(int seat, DirectiveKind kind, bool optedOut)
    {
        int k = (int)kind;
        if (seat < 0 || seat >= MaxSeats || k < 0 || k >= DirectiveKindCount) return;
        if (_seatOptOut[seat, k] != optedOut)
        {
            _seatOptOut[seat, k] = optedOut;
            Revision++;
        }
    }

    public bool IsSeatOptedOut(int seat, DirectiveKind kind)
    {
        int k = (int)kind;
        if (seat < 0 || seat >= MaxSeats || k < 0 || k >= DirectiveKindCount) return false;
        return _seatOptOut[seat, k];
    }

    public void ClearSeatOptOuts(DirectiveKind kind)
    {
        int k = (int)kind;
        if (k < 0 || k >= DirectiveKindCount) return;
        bool changed = false;
        for (int s = 0; s < MaxSeats; s++)
        {
            if (_seatOptOut[s, k])
            {
                _seatOptOut[s, k] = false;
                changed = true;
            }
        }
        if (changed) Revision++;
    }

    public void ClearAllSeatOptOuts()
    {
        Array.Clear(_seatOptOut, 0, _seatOptOut.Length);
    }

    public void RequestManualHold(ulong nowMs, ulong durationMs = 0UL, bool isTelegraph = false)
    {
        ManualHoldRequested = true;
        ManualHoldIsTelegraph = isTelegraph;
        ManualHoldStartedMs = nowMs;
        // User-issued manual hold is strictly indefinite (0 = never auto-expires on wall-clock time).
        // Only Beat 1 Telegraphs use a brief bounded counter-ping window.
        ManualHoldUntilMs = isTelegraph
            ? nowMs + (durationMs > 0UL ? durationMs : 1500UL)
            : 0UL;
        Revision++;
    }

    public bool ClearManualHold()
    {
        if (!ManualHoldRequested) return false;
        ManualHoldRequested = false;
        ManualHoldIsTelegraph = false;
        ManualHoldStartedMs = 0;
        ManualHoldUntilMs = 0;
        Revision++;
        return true;
    }

    public void SetFocus(uint? combatId, string? enemyName)
    {
        FocusEnemyCombatId = combatId;
        FocusEnemyName = combatId.HasValue ? (enemyName ?? "") : "";
        Revision++;
    }

    public bool ClearFocus()
    {
        if (!FocusEnemyCombatId.HasValue && string.IsNullOrEmpty(FocusEnemyName)) return false;
        FocusEnemyCombatId = null;
        FocusEnemyName = "";
        Revision++;
        return true;
    }

    public CombatStance CycleStance()
    {
        Stance = Stance switch
        {
            CombatStance.Balanced => CombatStance.PlaySafe,
            CombatStance.PlaySafe => CombatStance.GoAggressive,
            _ => CombatStance.Balanced,
        };
        Revision++;
        return Stance;
    }

    public PotionPolicy CyclePotions()
    {
        Potions = Potions switch
        {
            PotionPolicy.Auto => PotionPolicy.SavePotions,
            PotionPolicy.SavePotions => PotionPolicy.UsePotions,
            _ => PotionPolicy.Auto,
        };
        Revision++;
        return Potions;
    }

    public void SetMendRequest(int humanSeat)
    {
        RequestedMendHumanSeat = humanSeat;
        Revision++;
    }

    /// <summary>
    /// Clears the focus target if that enemy has died or combat is unavailable.
    /// Returns true if state changed.
    /// </summary>
    public bool PruneDeadFocusTarget(CombatState? combat)
    {
        if (!FocusEnemyCombatId.HasValue) return false;
        if (combat != null)
        {
            uint targetId = FocusEnemyCombatId.Value;
            foreach (Creature e in combat.Enemies)
            {
                if (!e.IsPlayer && e.IsAlive && e.CombatId.HasValue && e.CombatId.Value == targetId)
                {
                    return false;
                }
            }
        }
        FocusEnemyCombatId = null;
        FocusEnemyName = "";
        Revision++;
        return true;
    }

    /// <summary>
    /// Resets per-combat directives (focus target, manual hold) and returns one-fight UsePotions
    /// back to Auto so bots don't accidentally burn potions on the next hallway fight.
    /// Preserves CombatStance and SavePotions across fights.
    /// </summary>
    public bool ResetCombat()
    {
        bool changed = false;
        if (FocusEnemyCombatId.HasValue || !string.IsNullOrEmpty(FocusEnemyName))
        {
            FocusEnemyCombatId = null;
            FocusEnemyName = "";
            changed = true;
        }
        if (ManualHoldRequested)
        {
            ManualHoldRequested = false;
            ManualHoldIsTelegraph = false;
            ManualHoldStartedMs = 0;
            ManualHoldUntilMs = 0;
            changed = true;
        }
        if (Potions == PotionPolicy.UsePotions)
        {
            Potions = PotionPolicy.Auto;
            changed = true;
        }
        ClearSeatOptOuts(DirectiveKind.FocusTarget);
        ClearSeatOptOuts(DirectiveKind.UsePotions);
        if (changed) Revision++;
        return changed;
    }

    /// <summary>Clears room-scoped directives (e.g. Campfire Mend Me) when leaving a room.</summary>
    public bool ResetRoom()
    {
        ClearSeatOptOuts(DirectiveKind.MendMe);
        if (RequestedMendHumanSeat < 0) return false;
        RequestedMendHumanSeat = -1;
        Revision++;
        return true;
    }

    /// <summary>Clears all directives when a run ends or resets.</summary>
    public void ResetRun()
    {
        Stance = CombatStance.Balanced;
        Potions = PotionPolicy.Auto;
        FocusEnemyCombatId = null;
        FocusEnemyName = "";
        ManualHoldRequested = false;
        ManualHoldIsTelegraph = false;
        ManualHoldStartedMs = 0;
        ManualHoldUntilMs = 0;
        RequestedMendHumanSeat = -1;
        ClearAllSeatOptOuts();
        Revision++;
    }

    /// <summary>
    /// Builds per-action logit biases for combat inference (returns null when all directives are default/inactive).
    /// Positive biases apply to AI seat actions when <paramref name="aiSeats"/> is supplied so directives steer bots
    /// without spuriously triggering human-yield holds; SavePotions applies to all seats so bots also stop asking
    /// humans to throw potions.
    /// </summary>
    public float[]? BuildCombatActionBiases(
        IReadOnlyList<LegalAction> actions,
        RunState run,
        CombatState combat,
        IReadOnlyCollection<int>? aiSeats = null)
    {
        if (actions.Count == 0) return null;

        bool hasFocus = FocusEnemyCombatId.HasValue;
        bool hasStance = Stance != CombatStance.Balanced;
        bool hasPotionPolicy = Potions != PotionPolicy.Auto;
        if (!hasFocus && !hasStance && !hasPotionPolicy) return null;

        uint focusId = FocusEnemyCombatId ?? 0u;
        float[] biases = new float[actions.Count];
        bool any = false;

        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            bool isAiRow = aiSeats == null || ContainsSeat(aiSeats, a.Seat);
            float b = 0f;

            // Focus target: steer single-target attacks/skills/potions onto the chosen living enemy
            if (hasFocus && isAiRow
                && !IsSeatOptedOut(a.Seat, DirectiveKind.FocusTarget)
                && (a.Verb == Verb.PlayCard || a.Verb == Verb.UsePotion)
                && a.Target.Object is Creature cr
                && !cr.IsPlayer
                && cr.IsAlive
                && cr.CombatId.HasValue
                && cr.CombatId.Value == focusId)
            {
                b += FocusTargetBias;
            }

            // Potion policy
            if (a.Verb == Verb.UsePotion)
            {
                if (Potions == PotionPolicy.SavePotions && !IsSeatOptedOut(a.Seat, DirectiveKind.SavePotions))
                {
                    b += SavePotionsBias;
                }
                else if (Potions == PotionPolicy.UsePotions && isAiRow && !IsSeatOptedOut(a.Seat, DirectiveKind.UsePotions))
                {
                    b += UsePotionsBias;
                }
            }

            // Combat stance
            if (hasStance && isAiRow && a.Verb == Verb.PlayCard && a.Source.Object is CardModel card)
            {
                if (Stance == CombatStance.PlaySafe && !IsSeatOptedOut(a.Seat, DirectiveKind.PlaySafe))
                {
                    if (ArchetypeTilt.ScoreCardMatch(card, "Block") > 0f || card.Type == CardType.Skill)
                    {
                        b += StanceCardBias;
                    }
                }
                else if (Stance == CombatStance.GoAggressive && !IsSeatOptedOut(a.Seat, DirectiveKind.GoAggressive))
                {
                    if (card.Type == CardType.Attack)
                    {
                        b += StanceCardBias;
                    }
                }
            }

            if (b != 0f)
            {
                biases[i] = b;
                any = true;
            }
        }

        return any ? biases : null;
    }

    /// <summary>
    /// Builds per-action logit biases for Campfire RestSite choices.
    /// Strongly biases bots toward Mending the human seat that clicked "Mend Me!".
    /// </summary>
    public float[]? BuildRestActionBiases(
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<RestSiteOption> options)
    {
        if (RequestedMendHumanSeat < 0 || actions.Count == 0 || options.Count == 0) return null;

        float[] biases = new float[actions.Count];
        bool any = false;
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            if (a.Verb == Verb.ChooseOption
                && !IsSeatOptedOut(a.Seat, DirectiveKind.MendMe)
                && a.Source.Index >= 0
                && a.Source.Index < options.Count
                && options[a.Source.Index] is MendRestSiteOption
                && a.Aux == RequestedMendHumanSeat)
            {
                biases[i] += MendMeBias;
                any = true;
            }
        }
        return any ? biases : null;
    }

    private static bool ContainsSeat(IReadOnlyCollection<int> seats, int seat)
    {
        foreach (int s in seats)
        {
            if (s == seat) return true;
        }
        return false;
    }
}
