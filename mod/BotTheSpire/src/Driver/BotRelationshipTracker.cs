using System;
using System.Collections.Generic;

namespace BotTheSpire.Driver;

/// <summary>
/// Coarse per-run social dynamic between two squad seats (<c>fromSeat -&gt; toSeat</c>).
/// Directly steers whether a teammate hypes/defends or relentlessly needles another seat.
/// </summary>
public enum RelationshipDynamic
{
    Rivalry = -1,
    Neutral = 0,
    Bromance = 1,
}

/// <summary>
/// J7.3 / J7.4 — Lightweight per-run directed relationship memory (<c>score[fromSeat, toSeat]</c>,
/// clamped to <c>[-5, +5]</c>, reset every run) across ALL squad seats (bot↔bot and bot↔human).
///
/// Positive affinity (+1 / +2):
///   - Campfire Mend cast on an ally (+2 receiver-&gt;healer, +1 healer-&gt;receiver)
///   - Ally-targeted buff/block card (+1) or ally-targeted potion (+2)
///   - Surviving a clutch combat together (+1 across surviving teammates)
///
/// Negative affinity (-1 / -2):
///   - Sharp SpireNet Δpwin blunder (-1 on &lt;=-7.5%, -2 on &lt;=-18%)
///   - Kill-steal overkill (&lt;5 HP enemy finished with &gt;=25 dmg hit after ally softened it: -2)
///   - Eating &gt;=25 unblocked damage while holding a defensive potion (-1)
///   - Contesting / clashing over the same Treasure Room relic (-1 / -2)
/// </summary>
public sealed class BotRelationshipTracker
{
    public const int MaxSeats = 4;
    public const int MinScore = -5;
    public const int MaxScore = 5;
    public const int BromanceThreshold = 2;
    public const int RivalryThreshold = -2;

    private readonly int[,] _score = new int[MaxSeats, MaxSeats];
    private readonly HashSet<int> _greedyPotionPenalizedThisCombat = new HashSet<int>();
    private readonly HashSet<(int, int)> _treasureClashRecordedThisRoom = new HashSet<(int, int)>();
    private bool _clutchWinRecordedThisCombat;

    /// <summary>Clears all directed scores and per-run/per-room/per-combat guards.</summary>
    public void ResetRun()
    {
        Array.Clear(_score, 0, _score.Length);
        _greedyPotionPenalizedThisCombat.Clear();
        _treasureClashRecordedThisRoom.Clear();
        _clutchWinRecordedThisCombat = false;
    }

    /// <summary>Resets per-combat dedup guards (call on combat end or room change).</summary>
    public void ResetCombat()
    {
        _greedyPotionPenalizedThisCombat.Clear();
        _clutchWinRecordedThisCombat = false;
    }

    /// <summary>Resets per-room and per-combat dedup guards (call on room transition).</summary>
    public void OnRoomChanged()
    {
        _treasureClashRecordedThisRoom.Clear();
        ResetCombat();
    }

    /// <summary>Returns the directed affinity score in <c>[-5, +5]</c> from <paramref name="fromSeat"/> toward <paramref name="toSeat"/>.</summary>
    public int GetScore(int fromSeat, int toSeat)
    {
        if (!IsValidPair(fromSeat, toSeat)) return 0;
        return _score[fromSeat, toSeat];
    }

    /// <summary>
    /// Classifies how <paramref name="fromSeat"/> feels about <paramref name="toSeat"/>:
    /// <see cref="RelationshipDynamic.Bromance"/> (&gt;= +2),
    /// <see cref="RelationshipDynamic.Rivalry"/> (&lt;= -2), or
    /// <see cref="RelationshipDynamic.Neutral"/> (-1..+1).
    /// </summary>
    public RelationshipDynamic GetDynamic(int fromSeat, int toSeat)
    {
        int s = GetScore(fromSeat, toSeat);
        if (s >= BromanceThreshold) return RelationshipDynamic.Bromance;
        if (s <= RivalryThreshold) return RelationshipDynamic.Rivalry;
        return RelationshipDynamic.Neutral;
    }

    /// <summary>Applies a clamped affinity adjustment to <c>score[fromSeat, toSeat]</c>.</summary>
    public int Adjust(int fromSeat, int toSeat, int delta, string? reason = null)
    {
        if (delta == 0 || !IsValidPair(fromSeat, toSeat)) return GetScore(fromSeat, toSeat);

        int prev = _score[fromSeat, toSeat];
        RelationshipDynamic prevDyn = Classify(prev);
        int next = Math.Clamp(prev + delta, MinScore, MaxScore);
        _score[fromSeat, toSeat] = next;

        if (next != prev)
        {
            RelationshipDynamic nextDyn = Classify(next);
            if (prevDyn != nextDyn)
            {
                Log.Info($"[Chemistry] Dynamic S{fromSeat}->S{toSeat}: {prevDyn} -> {nextDyn} (score={next:+#;-#;0}, reason={reason ?? "event"})");
            }
        }
        return next;
    }

    /// <summary>Records a Campfire Mend cast by <paramref name="healerSeat"/> onto <paramref name="targetSeat"/>.</summary>
    public void RecordMend(int healerSeat, int targetSeat)
    {
        if (!IsValidPair(healerSeat, targetSeat)) return;
        Adjust(targetSeat, healerSeat, +2, "mend");
        Adjust(healerSeat, targetSeat, +1, "mend_care");
    }

    /// <summary>Records an ally-targeted buff/block card (+1) or potion (+2) played in combat.</summary>
    public void RecordAllySupport(int giverSeat, int targetSeat, bool isPotion)
    {
        if (!IsValidPair(giverSeat, targetSeat)) return;
        Adjust(targetSeat, giverSeat, isPotion ? +2 : +1, isPotion ? "ally_potion" : "ally_buff");
        if (isPotion)
        {
            Adjust(giverSeat, targetSeat, +1, "ally_potion_care");
        }
    }

    /// <summary>Records surviving a close/clutch combat together (+1 between all living teammates).</summary>
    public void RecordClutchFightTogether(IReadOnlyList<int> aliveSeats)
    {
        if (_clutchWinRecordedThisCombat || aliveSeats == null || aliveSeats.Count < 2) return;
        _clutchWinRecordedThisCombat = true;

        for (int i = 0; i < aliveSeats.Count; i++)
        {
            int a = aliveSeats[i];
            for (int j = 0; j < aliveSeats.Count; j++)
            {
                if (i == j) continue;
                int b = aliveSeats[j];
                Adjust(a, b, +1, "clutch_win");
            }
        }
    }

    /// <summary>Records a SpireNet Δpwin blunder (-1 for &lt;=-7.5%, -2 for &lt;=-18%) observed by teammates.</summary>
    public void RecordBlunder(int blunderSeat, float pwinDelta, int seatCount)
    {
        if (blunderSeat < 0 || blunderSeat >= MaxSeats) return;
        if (float.IsNaN(pwinDelta) || float.IsInfinity(pwinDelta) || pwinDelta > -0.075f) return;

        int penalty = pwinDelta <= -0.18f ? -2 : -1;
        int n = Math.Min(MaxSeats, Math.Max(0, seatCount));
        for (int s = 0; s < n; s++)
        {
            if (s == blunderSeat) continue;
            Adjust(s, blunderSeat, penalty, penalty <= -2 ? "catastrophic_blunder" : "blunder");
        }
    }

    /// <summary>Records a teammate stealing a low-HP kill with massive overkill (-2 from softened-by seat).</summary>
    public void RecordKillSteal(int killerSeat, int softenerSeat)
    {
        if (!IsValidPair(softenerSeat, killerSeat)) return;
        Adjust(softenerSeat, killerSeat, -2, "kill_steal");
    }

    /// <summary>Records a seat eating heavy unblocked damage while holding a defensive potion (-1 from watching allies).</summary>
    public void RecordGreedyPotionDamage(int victimSeat, int seatCount)
    {
        if (victimSeat < 0 || victimSeat >= MaxSeats) return;
        if (!_greedyPotionPenalizedThisCombat.Add(victimSeat)) return;

        int n = Math.Min(MaxSeats, Math.Max(0, seatCount));
        for (int s = 0; s < n; s++)
        {
            if (s == victimSeat) continue;
            Adjust(s, victimSeat, -1, "greedy_potion");
        }
    }

    /// <summary>Records two seats clashing over or eyeing the same Treasure Room relic.</summary>
    public void RecordTreasureClash(int seatA, int seatB, int penalty = -1)
    {
        if (!IsValidPair(seatA, seatB)) return;
        int lo = Math.Min(seatA, seatB);
        int hi = Math.Max(seatA, seatB);
        if (!_treasureClashRecordedThisRoom.Add((lo, hi))) return;

        int p = Math.Clamp(penalty, -2, -1);
        Adjust(seatA, seatB, p, "treasure_clash");
        Adjust(seatB, seatA, p, "treasure_clash");
    }

    /// <summary>
    /// Picks the teammate from <paramref name="candidateSeats"/> with the strongest affinity bias
    /// toward <paramref name="subjectSeat"/> (lowest score if <paramref name="preferRival"/> is true,
    /// highest score if false). Returns -1 if no distinct candidate exists.
    /// </summary>
    public int PickMostOpinionatedSpeaker(IReadOnlyList<int> candidateSeats, int subjectSeat, bool preferRival)
    {
        if (candidateSeats == null || candidateSeats.Count == 0) return -1;

        int bestSeat = -1;
        int bestMetric = int.MinValue;
        for (int i = 0; i < candidateSeats.Count; i++)
        {
            int s = candidateSeats[i];
            if (!IsValidPair(s, subjectSeat)) continue;
            int sc = _score[s, subjectSeat];
            int metric = preferRival ? -sc : sc;
            if (metric > bestMetric)
            {
                bestMetric = metric;
                bestSeat = s;
            }
        }
        return bestSeat;
    }

    private static bool IsValidPair(int a, int b) =>
        a >= 0 && a < MaxSeats && b >= 0 && b < MaxSeats && a != b;

    private static RelationshipDynamic Classify(int score)
    {
        if (score >= BromanceThreshold) return RelationshipDynamic.Bromance;
        if (score <= RivalryThreshold) return RelationshipDynamic.Rivalry;
        return RelationshipDynamic.Neutral;
    }
}
