using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Net;

namespace BotTheSpire.Driver;

/// <summary>
/// Wire-friendly DTO for a single end-of-run Squad Superlative award plaque.
/// Shared between <see cref="SquadSuperlativesTracker"/>, <see cref="Ui.SquadSuperlativesOverlay"/>,
/// and <see cref="BubbleSyncProtocol"/> (<c>superlatives</c> op).
/// </summary>
public sealed class SuperlativeAward
{
    [JsonPropertyName("key")] public string CategoryKey { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("tagline")] public string Tagline { get; set; } = "";
    [JsonPropertyName("seat")] public int Seat { get; set; }
    [JsonPropertyName("name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("char")] public string CharacterId { get; set; } = "IRONCLAD";
    [JsonPropertyName("stat")] public string StatText { get; set; } = "";
    [JsonPropertyName("detail")] public string DetailText { get; set; } = "";
}

/// <summary>Wire-friendly DTO for a squad member badge in the awards card header strip.</summary>
public sealed class SquadMemberBadge
{
    [JsonPropertyName("seat")] public int Seat { get; set; }
    [JsonPropertyName("name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("char")] public string CharacterId { get; set; } = "IRONCLAD";
    [JsonPropertyName("ai")] public bool IsAi { get; set; }
    [JsonPropertyName("hp")] public int Hp { get; set; }
    [JsonPropertyName("max_hp")] public int MaxHp { get; set; }
    [JsonPropertyName("alive")] public bool Alive { get; set; }
}

/// <summary>Complete end-of-run Squad Superlatives payload (displayed locally &amp; synced to modded friends).</summary>
public sealed class SquadSuperlativesSummary
{
    [JsonPropertyName("victory")] public bool IsVictory { get; set; }
    [JsonPropertyName("act")] public int Act { get; set; }
    [JsonPropertyName("floor")] public int Floor { get; set; }
    [JsonPropertyName("ascension")] public int Ascension { get; set; }
    [JsonPropertyName("lineup")] public List<SquadMemberBadge> Lineup { get; set; } = new List<SquadMemberBadge>(4);
    [JsonPropertyName("awards")] public List<SuperlativeAward> Awards { get; set; } = new List<SuperlativeAward>(4);
}

/// <summary>
/// Zero-allocation lightweight per-seat run telemetry accumulator powering the
/// screenshot-ready end-of-run "Squad Superlatives" awards card across ALL seats
/// (both Human players AND AI teammates).
/// </summary>
public sealed class SquadSuperlativesTracker
{
    public const int MaxSeats = 4;
    private const float PositiveNoiseFloor = 0.002f;
    private const float BlunderNoiseFloor = 0.025f; // >= 2.5% win-chance drop counts as a throw

    private struct SeatAcc
    {
        public bool Active;
        public int Seat;
        public ulong NetId;
        public bool IsAi;
        public string DisplayName;
        public string CharacterId;

        // SpireNet live Δpwin telemetry
        public float PositivePwinSum;
        public float NetPwinSum;
        public int PwinSamples;
        public float BestSwing;
        public int BestSwingFloor;
        public string BestSwingMove;

        // Single biggest throw (most negative Δpwin)
        public float WorstDrop;
        public int WorstDropFloor;
        public string WorstDropMove;
        public int BlunderCount;

        // Guardian Angel telemetry
        public int Mends;
        public int AllyPotions;
        public int AllyCards;

        // Biggest Menace telemetry
        public int RoastsFired;
        public int PhallicDoodles;
        public int ScribbleDoodles;

        // Fallback & bonus fun stats
        public int CardsPlayed;
        public int TotalBlockGained;
        public int DamageBlocked;
        public int UnblockedDamageTaken;

        // Latest move receipt for attributing Δpwin swings/throws
        public string LastMoveDesc;
        public int LastMoveFloor;

        public int GuardianScore => Mends * 3 + AllyPotions * 2 + AllyCards;
        public int MenaceScore => RoastsFired * 2 + PhallicDoodles * 3 + ScribbleDoodles;
        public int ShieldScore => DamageBlocked * 2 + TotalBlockGained;
    }

    private readonly SeatAcc[] _seats = new SeatAcc[MaxSeats];
    private readonly bool[] _restMendRecorded = new bool[MaxSeats];
    private int _seatCount;
    private int _lastCombatHistoryIdx;
    private CombatHistory? _lastCombatHistoryRef;
    private CardPlay? _lastAllyBlockCardPlay;

    public bool HasActiveRun => _seatCount > 0;

    /// <summary>Resets all per-seat accumulators cleanly (called on run detach / return to menu).</summary>
    public void Reset()
    {
        Array.Clear(_seats, 0, _seats.Length);
        Array.Clear(_restMendRecorded, 0, _restMendRecorded.Length);
        _seatCount = 0;
        _lastCombatHistoryIdx = 0;
        _lastCombatHistoryRef = null;
        _lastAllyBlockCardPlay = null;
    }

    /// <summary>Initializes tracking for a newly attached run (both Solo+AI and Hybrid Multiplayer).</summary>
    public void BeginRun(AiPartyRun party)
    {
        Reset();
        if (party == null) return;
        RunState run = party.Run;
        int n = Math.Min(MaxSeats, run.Players.Count);
        _seatCount = n;
        for (int s = 0; s < n; s++)
        {
            Player p = run.Players[s];
            _seats[s] = new SeatAcc
            {
                Active = true,
                Seat = s,
                NetId = p.NetId,
                IsAi = party.IsAiSeat(s),
                DisplayName = ResolveSeatName(party, p, s),
                CharacterId = NormalizeCharId(p.Character?.Id.Entry),
                BestSwingMove = "",
                WorstDropMove = "",
                LastMoveDesc = "Turn Play",
            };
        }
    }

    /// <summary>Resets per-room history cursors when entering a new room.</summary>
    public void OnRoomChanged()
    {
        _lastCombatHistoryIdx = 0;
        _lastAllyBlockCardPlay = null;
        Array.Clear(_restMendRecorded, 0, _restMendRecorded.Length);
    }

    /// <summary>Records a live SpireNet Δpwin delta after a human or AI seat acts.</summary>
    public void RecordPwinDelta(AiPartyRun party, RunState run, int seat, float delta)
    {
        if (!EnsureSeat(party, run, seat)) return;
        if (float.IsNaN(delta) || float.IsInfinity(delta)) return;

        ref SeatAcc acc = ref _seats[seat];
        acc.PwinSamples++;
        acc.NetPwinSum += delta;

        int floor = Math.Max(1, run.TotalFloor);
        string moveDesc = !string.IsNullOrWhiteSpace(acc.LastMoveDesc) ? acc.LastMoveDesc : "Turn Play";

        if (delta >= PositiveNoiseFloor)
        {
            acc.PositivePwinSum += delta;
            if (delta > acc.BestSwing)
            {
                acc.BestSwing = delta;
                acc.BestSwingFloor = floor;
                acc.BestSwingMove = moveDesc;
            }
        }
        else if (-delta >= BlunderNoiseFloor)
        {
            float drop = -delta;
            acc.BlunderCount++;
            if (drop > acc.WorstDrop)
            {
                acc.WorstDrop = drop;
                acc.WorstDropFloor = floor;
                acc.WorstDropMove = moveDesc;
            }
        }
    }

    /// <summary>Records a card play dispatched by an AI seat (with ally-target buff/block detection).</summary>
    public void RecordCombatCard(AiPartyRun party, RunState run, int seat, CardModel? card, Creature? target)
    {
        if (!EnsureSeat(party, run, seat)) return;
        ref SeatAcc acc = ref _seats[seat];
        acc.CardsPlayed++;
        acc.LastMoveDesc = SanitizeMoveName(card?.Title, "Card Play");
        acc.LastMoveFloor = Math.Max(1, run.TotalFloor);

        Player actor = run.Players[seat];
        if (target != null && target.IsPlayer && !ReferenceEquals(target, actor.Creature))
        {
            acc.AllyCards++;
        }
    }

    /// <summary>Records a potion use dispatched by an AI seat (with ally-target detection).</summary>
    public void RecordPotionUse(AiPartyRun party, RunState run, int seat, PotionModel? potion, Creature? target)
    {
        if (!EnsureSeat(party, run, seat)) return;
        ref SeatAcc acc = ref _seats[seat];
        string potName = "Potion";
        try
        {
            if (potion?.Title != null)
            {
                potName = SanitizeMoveName(potion.Title.GetFormattedText(), "Potion");
            }
        }
        catch { }
        acc.LastMoveDesc = potName;
        acc.LastMoveFloor = Math.Max(1, run.TotalFloor);

        Player actor = run.Players[seat];
        if (target != null && target.IsPlayer && !ReferenceEquals(target, actor.Creature))
        {
            acc.AllyPotions++;
        }
    }

    /// <summary>Records a Campfire Mend cast on a teammate by an AI or Human seat.</summary>
    public void RecordCampfireMend(AiPartyRun party, RunState run, int seat)
    {
        if (!EnsureSeat(party, run, seat)) return;
        if (_restMendRecorded[seat]) return;
        _restMendRecorded[seat] = true;
        _seats[seat].Mends++;
    }

    /// <summary>Records a roast fired via BanterEngine / ShowRoast / MapDoodle reactions.</summary>
    public void RecordRoast(AiPartyRun party, RunState run, int seat)
    {
        if (!EnsureSeat(party, run, seat)) return;
        _seats[seat].RoastsFired++;
    }

    /// <summary>Records map doodle shenanigans drawn by a human player.</summary>
    public void RecordMapDoodle(AiPartyRun party, RunState run, ulong playerId, bool isPhallic)
    {
        int seat = FindSeatByNetId(run, playerId);
        if (!EnsureSeat(party, run, seat)) return;
        if (isPhallic)
        {
            _seats[seat].PhallicDoodles++;
        }
        else
        {
            _seats[seat].ScribbleDoodles++;
        }
    }

    /// <summary>
    /// Lightweight incremental scan of <see cref="CombatManager.Instance.History"/> (O(new entries),
    /// zero allocations). Tracks human card plays / ally buffs / ally potions AND all-seat block &amp;
    /// damage absorbed for fallback awards + exact human move receipts.
    /// </summary>
    public void SyncCombatHistory(AiPartyRun party, RunState run)
    {
        CombatManager? cm = CombatManager.Instance;
        if (cm == null || cm.History == null) return;
        List<CombatHistoryEntry>? entries = cm.History._entries;
        if (entries == null) return;

        int count = entries.Count;
        if (!ReferenceEquals(_lastCombatHistoryRef, cm.History) || count < _lastCombatHistoryIdx)
        {
            _lastCombatHistoryRef = cm.History;
            _lastCombatHistoryIdx = 0;
            _lastAllyBlockCardPlay = null;
        }
        if (count == _lastCombatHistoryIdx) return;

        int floor = Math.Max(1, run.TotalFloor);
        for (int i = _lastCombatHistoryIdx; i < count; i++)
        {
            CombatHistoryEntry entry = entries[i];
            switch (entry)
            {
                case CardPlayFinishedEntry cpf:
                {
                    CardPlay cp = cpf.CardPlay;
                    if (cp == null || !cp.IsFirstInSeries || cp.Player == null) break;
                    int s = FindSeatByPlayer(run, cp.Player);
                    if (!EnsureSeat(party, run, s)) break;

                    // AI card plays are already recorded in DispatchCombatMove; avoid double-counting.
                    if (!party.IsAiSeat(s))
                    {
                        ref SeatAcc acc = ref _seats[s];
                        acc.CardsPlayed++;
                        acc.LastMoveDesc = SanitizeMoveName(cp.Card?.Title, "Card Play");
                        acc.LastMoveFloor = floor;
                        if (cp.Target != null && cp.Target.IsPlayer && !ReferenceEquals(cp.Target, cp.Player.Creature))
                        {
                            acc.AllyCards++;
                        }
                    }
                    break;
                }
                case PotionUsedEntry pue:
                {
                    int s = FindSeatByCreature(run, pue.Actor);
                    if (!EnsureSeat(party, run, s)) break;
                    if (!party.IsAiSeat(s))
                    {
                        ref SeatAcc acc = ref _seats[s];
                        string potName = "Potion";
                        try
                        {
                            if (pue.Potion?.Title != null)
                            {
                                potName = SanitizeMoveName(pue.Potion.Title.GetFormattedText(), "Potion");
                            }
                        }
                        catch { }
                        acc.LastMoveDesc = potName;
                        acc.LastMoveFloor = floor;
                        if (pue.Target != null && pue.Target.IsPlayer && !ReferenceEquals(pue.Target, pue.Actor))
                        {
                            acc.AllyPotions++;
                        }
                    }
                    break;
                }
                case BlockGainedEntry bge:
                {
                    int recvSeat = FindSeatByCreature(run, bge.Receiver);
                    if (EnsureSeat(party, run, recvSeat) && bge.Amount > 0)
                    {
                        _seats[recvSeat].TotalBlockGained += bge.Amount;
                    }
                    // Also credit AoE / indirect ally block cards (e.g. party shield cards where Target == null)
                    CardPlay? cp = bge.CardPlay;
                    if (cp != null && cp.Player != null && bge.Amount > 0
                        && bge.Receiver != null && bge.Receiver.IsPlayer
                        && !ReferenceEquals(bge.Receiver, cp.Player.Creature)
                        && !ReferenceEquals(cp, _lastAllyBlockCardPlay)
                        && cp.Target == null)
                    {
                        _lastAllyBlockCardPlay = cp;
                        int giverSeat = FindSeatByPlayer(run, cp.Player);
                        if (EnsureSeat(party, run, giverSeat))
                        {
                            _seats[giverSeat].AllyCards++;
                        }
                    }
                    break;
                }
                case DamageReceivedEntry dre:
                {
                    int recvSeat = FindSeatByCreature(run, dre.Receiver);
                    if (EnsureSeat(party, run, recvSeat) && dre.Result != null)
                    {
                        if (dre.Result.BlockedDamage > 0)
                        {
                            _seats[recvSeat].DamageBlocked += dre.Result.BlockedDamage;
                        }
                        if (dre.Result.UnblockedDamage > 0)
                        {
                            _seats[recvSeat].UnblockedDamageTaken += dre.Result.UnblockedDamage;
                        }
                    }
                    break;
                }
            }
        }
        _lastCombatHistoryIdx = count;
    }

    /// <summary>Polls human campfire Mend selections inside a RestSiteRoom (zero Harmony hooks needed).</summary>
    public void PollHumanRestMends(AiPartyRun party, RunManager rm, RunState run)
    {
        RestSiteSynchronizer? sync = rm.RestSiteSynchronizer;
        if (sync == null) return;
        foreach (int hs in party.HumanSeats)
        {
            if (hs < 0 || hs >= MaxSeats || hs >= run.Players.Count || _restMendRecorded[hs]) continue;
            try
            {
                Player hp = run.Players[hs];
                int? chosenIdx = sync.GetChosenOptionIndex(hp.NetId);
                if (!chosenIdx.HasValue || chosenIdx.Value < 0) continue;
                IReadOnlyList<RestSiteOption>? opts = sync.GetOptionsForPlayer(hp);
                if (opts != null && chosenIdx.Value < opts.Count && opts[chosenIdx.Value] is MendRestSiteOption)
                {
                    RecordCampfireMend(party, run, hs);
                }
            }
            catch { }
        }
    }

    /// <summary>Computes the 4 screenshot-ready end-of-run superlatives from real accumulated telemetry.</summary>
    public SquadSuperlativesSummary BuildSummary(AiPartyRun party, RunState run, bool isVictory)
    {
        // Flush any remaining combat history entries from the final turn
        SyncCombatHistory(party, run);

        int n = Math.Min(MaxSeats, run.Players.Count);
        if (_seatCount == 0 && n > 0)
        {
            BeginRun(party);
        }

        // Refresh latest display names & lineup HP snapshot
        SquadSuperlativesSummary summary = new SquadSuperlativesSummary
        {
            IsVictory = isVictory,
            Act = run.CurrentActIndex + 1,
            Floor = Math.Max(1, run.TotalFloor),
            Ascension = run.AscensionLevel,
            Lineup = new List<SquadMemberBadge>(n),
            Awards = new List<SuperlativeAward>(4),
        };

        for (int s = 0; s < n; s++)
        {
            Player p = run.Players[s];
            EnsureSeat(party, run, s);
            string displayName = ResolveSeatName(party, p, s);
            string charId = NormalizeCharId(p.Character?.Id.Entry);
            _seats[s].DisplayName = displayName;
            _seats[s].CharacterId = charId;

            summary.Lineup.Add(new SquadMemberBadge
            {
                Seat = s,
                DisplayName = displayName,
                CharacterId = charId,
                IsAi = party.IsAiSeat(s),
                Hp = Math.Max(0, p.Creature.CurrentHp),
                MaxHp = Math.Max(1, p.Creature.MaxHp),
                Alive = p.Creature.IsAlive,
            });
        }

        if (n == 0)
        {
            return summary;
        }

        HashSet<string> usedFallbackKeys = new HashSet<string>(StringComparer.Ordinal);

        // Plaque 1: 👑 HARD CARRY (MVP) — cumulative +Δpwin contribution
        summary.Awards.Add(BuildHardCarryAward(n, usedFallbackKeys));

        // Plaque 2: 💀 CERTIFIED THROWER — single biggest negative Δpwin drop (or 🍀 UNBOTHERED if 0 blunders!)
        summary.Awards.Add(BuildBiggestThrowAward(n, run, usedFallbackKeys));

        // Plaque 3: 👼 GUARDIAN ANGEL — Mends + ally potions + ally buffs/block (or 🧱 HUMAN SHIELD fallback)
        summary.Awards.Add(BuildGuardianAngelAward(n, usedFallbackKeys));

        // Plaque 4: 🌶️ BIGGEST MENACE — Roasts fired + map doodle shenanigans (or ⚡ CARD ADDICT fallback)
        summary.Awards.Add(BuildBiggestMenaceAward(n, usedFallbackKeys));

        return summary;
    }

    private SuperlativeAward BuildHardCarryAward(int n, HashSet<string> usedFallbacks)
    {
        // Prefer highest net Δpwin if any seat finished net-positive; otherwise highest cumulative +Δpwin swings.
        int bestNetSeat = -1;
        float bestNet = 0.005f;
        int bestPosSeat = -1;
        float bestPos = 0.005f;

        for (int s = 0; s < n; s++)
        {
            if (!_seats[s].Active) continue;
            if (_seats[s].NetPwinSum > bestNet)
            {
                bestNet = _seats[s].NetPwinSum;
                bestNetSeat = s;
            }
            if (_seats[s].PositivePwinSum > bestPos)
            {
                bestPos = _seats[s].PositivePwinSum;
                bestPosSeat = s;
            }
        }

        if (bestNetSeat >= 0)
        {
            SeatAcc w = _seats[bestNetSeat];
            int netPct = Math.Max(1, (int)Math.Round(w.NetPwinSum * 100f));
            string detail = w.BestSwing >= 0.03f
                ? $"Peak play: Floor {w.BestSwingFloor} · {w.BestSwingMove} (+{(int)Math.Round(w.BestSwing * 100f)}%)"
                : $"{w.CardsPlayed} cards played · Backbone of the squad";
            return MakeAward("hard_carry", "👑 HARD CARRY (MVP)", "SpireNet MVP", w,
                $"+{netPct}% net win swing", detail);
        }

        if (bestPosSeat >= 0)
        {
            SeatAcc w = _seats[bestPosSeat];
            int posPct = Math.Max(1, (int)Math.Round(w.PositivePwinSum * 100f));
            string detail = w.BestSwing >= 0.03f
                ? $"Clutch turn: Floor {w.BestSwingFloor} · {w.BestSwingMove} (+{(int)Math.Round(w.BestSwing * 100f)}%)"
                : "Kept hope alive all run";
            return MakeAward("hard_carry", "👑 HARD CARRY (MVP)", "SpireNet MVP", w,
                $"+{posPct}% clutch win swings", detail);
        }

        // Fallback when SpireNet pwin wasn't active (e.g. Heuristic-only brain): Card Addict or Human Shield
        return BuildFallbackAward(n, usedFallbacks, preferShield: false);
    }

    private SuperlativeAward BuildBiggestThrowAward(int n, RunState run, HashSet<string> usedFallbacks)
    {
        int worstSeat = -1;
        float worstDrop = BlunderNoiseFloor;

        for (int s = 0; s < n; s++)
        {
            if (!_seats[s].Active) continue;
            if (_seats[s].WorstDrop >= worstDrop)
            {
                worstDrop = _seats[s].WorstDrop;
                worstSeat = s;
            }
        }

        if (worstSeat >= 0)
        {
            SeatAcc w = _seats[worstSeat];
            int dropPct = Math.Clamp((int)Math.Round(w.WorstDrop * 100f), 3, 99);
            string move = string.IsNullOrWhiteSpace(w.WorstDropMove) ? "Turn Play" : w.WorstDropMove;
            string receipt = $"Floor {w.WorstDropFloor} · {move} → -{dropPct}% win%";
            string detail = w.BlunderCount > 1
                ? $"{w.BlunderCount} total throws caught by SpireNet"
                : "Caught in 4K by SpireNet";
            return MakeAward("biggest_throw", "💀 CERTIFIED THROWER", "Receipts Attached", w, receipt, detail);
        }

        // Clean stomp / zero throws -> 🍀 UNBOTHERED!
        usedFallbacks.Add("unbothered");
        int cleanestSeat = PickCleanestSeat(n, run);
        SeatAcc clean = _seats[cleanestSeat];
        string cleanDetail = clean.UnblockedDamageTaken == 0
            ? "Zero HP damage taken · Untouchable"
            : $"Only {clean.UnblockedDamageTaken} HP lost all run";
        return MakeAward("unbothered", "🍀 UNBOTHERED", "Flawless Execution", clean,
            "Clean Run — 0 Blunders!", cleanDetail);
    }

    private SuperlativeAward BuildGuardianAngelAward(int n, HashSet<string> usedFallbacks)
    {
        int bestSeat = -1;
        int bestScore = 0;
        for (int s = 0; s < n; s++)
        {
            if (!_seats[s].Active) continue;
            int sc = _seats[s].GuardianScore;
            if (sc > bestScore)
            {
                bestScore = sc;
                bestSeat = s;
            }
        }

        if (bestSeat >= 0)
        {
            SeatAcc w = _seats[bestSeat];
            List<string> parts = new List<string>(3);
            if (w.Mends > 0) parts.Add(w.Mends == 1 ? "1 Mend" : $"{w.Mends} Mends");
            if (w.AllyPotions > 0) parts.Add(w.AllyPotions == 1 ? "1 Ally Potion" : $"{w.AllyPotions} Ally Potions");
            if (w.AllyCards > 0) parts.Add(w.AllyCards == 1 ? "1 Ally Buff" : $"{w.AllyCards} Ally Buffs");
            string stat = string.Join(" · ", parts);
            string detail = w.Mends > 0
                ? "Kept the squad off life support"
                : "True co-op team player";
            return MakeAward("guardian_angel", "👼 GUARDIAN ANGEL", "Squad Lifesaver", w, stat, detail);
        }

        return BuildFallbackAward(n, usedFallbacks, preferShield: true);
    }

    private SuperlativeAward BuildBiggestMenaceAward(int n, HashSet<string> usedFallbacks)
    {
        int bestSeat = -1;
        int bestScore = 0;
        for (int s = 0; s < n; s++)
        {
            if (!_seats[s].Active) continue;
            int sc = _seats[s].MenaceScore;
            if (sc > bestScore)
            {
                bestScore = sc;
                bestSeat = s;
            }
        }

        if (bestSeat >= 0)
        {
            SeatAcc w = _seats[bestSeat];
            int doodles = w.PhallicDoodles + w.ScribbleDoodles;
            List<string> parts = new List<string>(2);
            if (w.RoastsFired > 0)
            {
                parts.Add(w.RoastsFired == 1 ? "1 Roast Landed" : $"{w.RoastsFired} Roasts Landed");
            }
            if (doodles > 0)
            {
                parts.Add(w.PhallicDoodles > 0
                    ? (doodles == 1 ? "1 Masterpiece Doodle" : $"{doodles} Map Shenanigans")
                    : (doodles == 1 ? "1 Map Doodle" : $"{doodles} Map Doodles"));
            }
            string stat = string.Join(" · ", parts);
            string detail = w.PhallicDoodles > 0
                ? "Banned from holding the map marker"
                : (w.RoastsFired >= 4 ? "Zero chill in the squad chat" : "Certified banter instigator");
            return MakeAward("biggest_menace", "🌶️ BIGGEST MENACE", "Chaotic Energy", w, stat, detail);
        }

        return BuildFallbackAward(n, usedFallbacks, preferShield: false);
    }

    private SuperlativeAward BuildFallbackAward(int n, HashSet<string> usedFallbacks, bool preferShield)
    {
        if (preferShield && !usedFallbacks.Contains("human_shield"))
        {
            SuperlativeAward? shield = TryBuildHumanShield(n);
            if (shield != null)
            {
                usedFallbacks.Add("human_shield");
                return shield;
            }
        }

        if (!usedFallbacks.Contains("card_addict"))
        {
            SuperlativeAward? addict = TryBuildCardAddict(n);
            if (addict != null)
            {
                usedFallbacks.Add("card_addict");
                return addict;
            }
        }

        if (!usedFallbacks.Contains("human_shield"))
        {
            SuperlativeAward? shield = TryBuildHumanShield(n);
            if (shield != null)
            {
                usedFallbacks.Add("human_shield");
                return shield;
            }
        }

        // Ultimate zero-event fallback (e.g., instant Floor 1 abandon/defeat)
        SeatAcc fallback = _seats[0];
        if (!usedFallbacks.Contains("unbothered"))
        {
            usedFallbacks.Add("unbothered");
            return MakeAward("unbothered", "🍀 UNBOTHERED", "Pure Vibes", fallback,
                "Clean Run — 0 Blunders!", "Minimal chaos detected");
        }
        return MakeAward("card_addict", "⚡ SPEEDRUNNER", "No Time Wasted", fallback,
            $"{fallback.CardsPlayed} cards played", "In and out of the Spire");
    }

    private SuperlativeAward? TryBuildHumanShield(int n)
    {
        int bestSeat = -1;
        int bestScore = 0;
        for (int s = 0; s < n; s++)
        {
            if (!_seats[s].Active) continue;
            int sc = _seats[s].ShieldScore;
            if (sc > bestScore)
            {
                bestScore = sc;
                bestSeat = s;
            }
        }
        if (bestSeat < 0) return null;
        SeatAcc w = _seats[bestSeat];
        string stat = w.DamageBlocked > 0
            ? $"{w.DamageBlocked} dmg blocked · {w.TotalBlockGained} total block"
            : $"{w.TotalBlockGained} total block generated";
        return MakeAward("human_shield", "🧱 HUMAN SHIELD", "Unmovable Wall", w,
            stat, "Ate hits so the squad didn't have to");
    }

    private SuperlativeAward? TryBuildCardAddict(int n)
    {
        int bestSeat = -1;
        int bestCards = 0;
        for (int s = 0; s < n; s++)
        {
            if (!_seats[s].Active) continue;
            if (_seats[s].CardsPlayed > bestCards)
            {
                bestCards = _seats[s].CardsPlayed;
                bestSeat = s;
            }
        }
        if (bestSeat < 0) return null;
        SeatAcc w = _seats[bestSeat];
        return MakeAward("card_addict", "⚡ CARD ADDICT", "Zero Chill APM", w,
            $"{w.CardsPlayed} cards played", "Click first, read card text later");
    }

    private int PickCleanestSeat(int n, RunState run)
    {
        int bestSeat = 0;
        double bestScore = double.MinValue;
        for (int s = 0; s < n; s++)
        {
            if (!_seats[s].Active) continue;
            Player p = run.Players[s];
            double hpFrac = p.Creature.MaxHp > 0 ? (double)p.Creature.CurrentHp / p.Creature.MaxHp : 0.0;
            double score = (p.Creature.IsAlive ? 1000.0 : 0.0) + hpFrac * 100.0 - _seats[s].UnblockedDamageTaken;
            if (score > bestScore)
            {
                bestScore = score;
                bestSeat = s;
            }
        }
        return bestSeat;
    }

    private static SuperlativeAward MakeAward(
        string key,
        string title,
        string tagline,
        SeatAcc acc,
        string statText,
        string detailText) => new SuperlativeAward
    {
        CategoryKey = key,
        Title = title,
        Tagline = tagline,
        Seat = acc.Seat,
        DisplayName = string.IsNullOrWhiteSpace(acc.DisplayName)
            ? Config.FormatCharTitle(acc.CharacterId)
            : acc.DisplayName,
        CharacterId = NormalizeCharId(acc.CharacterId),
        StatText = statText,
        DetailText = detailText,
    };

    private bool EnsureSeat(AiPartyRun party, RunState run, int seat)
    {
        if (seat < 0 || seat >= MaxSeats || seat >= run.Players.Count) return false;
        if (!_seats[seat].Active)
        {
            Player p = run.Players[seat];
            _seats[seat] = new SeatAcc
            {
                Active = true,
                Seat = seat,
                NetId = p.NetId,
                IsAi = party.IsAiSeat(seat),
                DisplayName = ResolveSeatName(party, p, seat),
                CharacterId = NormalizeCharId(p.Character?.Id.Entry),
                BestSwingMove = "",
                WorstDropMove = "",
                LastMoveDesc = "Turn Play",
            };
            if (seat + 1 > _seatCount) _seatCount = seat + 1;
        }
        return true;
    }

    private static int FindSeatByPlayer(RunState run, Player player)
    {
        for (int i = 0; i < run.Players.Count && i < MaxSeats; i++)
        {
            if (ReferenceEquals(run.Players[i], player) || run.Players[i].NetId == player.NetId)
            {
                return i;
            }
        }
        return -1;
    }

    private static int FindSeatByCreature(RunState run, Creature? creature)
    {
        if (creature == null) return -1;
        for (int i = 0; i < run.Players.Count && i < MaxSeats; i++)
        {
            if (ReferenceEquals(run.Players[i].Creature, creature))
            {
                return i;
            }
        }
        return -1;
    }

    private static int FindSeatByNetId(RunState run, ulong netId)
    {
        for (int i = 0; i < run.Players.Count && i < MaxSeats; i++)
        {
            if (run.Players[i].NetId == netId)
            {
                return i;
            }
        }
        return -1;
    }

    private static string ResolveSeatName(AiPartyRun party, Player player, int seat)
    {
        string charTitle = Config.FormatCharTitle(player.Character?.Id.Entry);
        if (party.IsAiSeat(seat))
        {
            string botName = HybridHostBridge.GetBotDisplayName(player.NetId);
            return string.IsNullOrWhiteSpace(botName) ? charTitle : botName;
        }

        try
        {
            PlatformType plat = party.Net.Platform;
            if (plat != PlatformType.None && player.NetId != 0UL)
            {
                string? raw = PlatformUtil.GetPlayerName(plat, player.NetId);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    string trimmed = raw.Trim();
                    if (!ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                        && !string.Equals(trimmed, "Unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        return trimmed;
                    }
                }
            }
        }
        catch { }

        return party.HumanSeats.Count <= 1 ? "You" : $"{charTitle} (P{seat + 1})";
    }

    private static string NormalizeCharId(string? raw) => Config.NormalizeChar(raw);

    private static string SanitizeMoveName(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        return s.Length > 26 ? s.Substring(0, 25) + "…" : s;
    }
}
