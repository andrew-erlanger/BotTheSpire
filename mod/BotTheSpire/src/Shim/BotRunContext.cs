using System;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHost.Driver;

/// <summary>Minimal EpisodeCounters required by SpireHost.Obs.ObsEncoder.</summary>
public sealed class EpisodeCounters
{
    public long CombatsWon;
    public int ElitesWon;
    public int BossesWon;
    public int LastWonRoomType = -1;
    public int LastWonTotalFloor = -1;
}

/// <summary>Minimal RunContext required by SpireHost.Obs.ObsEncoder for standalone BotTheSpire.</summary>
public sealed class RunContext
{
    public RunContext(RunState run, EpisodeCounters counters)
    {
        Run = run;
        Counters = counters;
    }

    public RunState Run { get; }
    public RunManager RunManager => RunManager.Instance;
    public EpisodeCounters Counters { get; }
    public DrawPileKnowledge DrawKnowledge { get; } = new DrawPileKnowledge();

    public bool IntentPerformed(Creature enemy) => false;
    public bool IsPotionQueued(PotionModel potion) => potion.IsQueued;

    public DecisionKind SeatScreen(int seat)
    {
        try
        {
            if (seat < 0 || seat >= Run.Players.Count) return DecisionKind.None;
            if (CombatManager.Instance != null && CombatManager.Instance.IsInProgress) return DecisionKind.Combat;
            Player p = Run.Players[seat];
            RunManager? rm = RunManager.Instance;
            if (rm?.MapSelectionSynchronizer?.GetVote(p).HasValue == true) return DecisionKind.Map;
            return Run.CurrentRoom switch
            {
                RestSiteRoom => DecisionKind.Rest,
                MerchantRoom => DecisionKind.Shop,
                TreasureRoom => DecisionKind.Treasure,
                EventRoom => DecisionKind.Event,
                CombatRoom => DecisionKind.Reward,
                _ => DecisionKind.Map,
            };
        }
        catch
        {
            return DecisionKind.None;
        }
    }

    public int SeatStatusBits(int seat)
    {
        try
        {
            if (seat < 0 || seat >= Run.Players.Count) return 0;
            Player p = Run.Players[seat];
            RunManager? rm = RunManager.Instance;
            int bits = 0;
            if (rm?.MapSelectionSynchronizer?.GetVote(p).HasValue == true)
            {
                bits |= (int)SeatStatus.VotedMap | (int)SeatStatus.Proceeded;
            }
            if (rm?.EventSynchronizer?.GetPlayerVote(p).HasValue == true)
            {
                bits |= (int)SeatStatus.VotedSharedPage;
            }
            if ((Run.CurrentMapPointHistoryEntry?.GetEntry(p.NetId)?.RestSiteChoices?.Count ?? 0) > 0)
            {
                bits |= (int)SeatStatus.RestDone;
            }
            return bits;
        }
        catch
        {
            return 0;
        }
    }
}
