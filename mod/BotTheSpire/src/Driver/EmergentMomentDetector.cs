using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Net;

namespace BotTheSpire.Driver;

/// <summary>
/// Categories of clip-worthy emergent STS2 moments detected in real time across human and bot seats.
/// </summary>
public enum EmergentMomentKind
{
    CloneArmy,
    CardStorm,
    AbsurdStrength,
    AbsurdBlock,
    AbsurdPoison,
    AbsurdFocus,
    AbsurdPlating,
    CheatingDeath,
    GreedyPotion,
    OnePunch,
}

/// <summary>
/// A detected emergent moment ready to be rendered into a teammate bot's speech bubble
/// (and synced to modded Steam/ENet friends via <see cref="BubbleSyncProtocol"/>).
/// </summary>
public readonly struct EmergentReaction
{
    public EmergentMomentKind Kind { get; init; }
    public int SpeakerSeat { get; init; }
    public int SubjectSeat { get; init; }
    public string Message { get; init; }
    public bool IsRoast { get; init; }
    public string LogSummary { get; init; }
}

/// <summary>
/// J6.3a — Real-time detector for wild / clip-worthy STS2 run moments across both human and AI seats:
///   1. Card Hoarding / Meme Deck (<c>CloneArmy</c>): &gt;= 6 copies of the same non-Strike/Defend card (re-triggers at 10+).
///   2. Infinite / Pop-Off Turn (<c>CardStorm</c>): &gt;= 14 cards played in a single combat turn by one player.
///   3. Absurd Stat Scaling: &gt;= 50 Strength, &gt;= 200 Block, &gt;= 100 Poison on an enemy, &gt;= 10 Focus, or &gt;= 50 Plating/Metallicize.
///   4. 1 HP Clutch Survival (<c>CheatingDeath</c>): surviving an enemy turn or ending combat at 1–3 HP.
///   5. Greedy Potion Hoarder (<c>GreedyPotion</c>): taking &gt;= 25 unblocked HP damage in a turn while holding a defensive potion.
///   6. Mega-Hit (<c>OnePunch</c>): single hit or single-turn damage spike &gt;= 150 dealt to an enemy.
///
/// Designed for zero per-frame reflection overhead (incremental <see cref="CombatHistory"/> cursor + deck-size
/// change gating) and strict per-run / per-combat cooldowns so moments never spam.
/// </summary>
public sealed class EmergentMomentDetector
{
    // Detection thresholds
    public const int CloneArmyTier1 = 6;
    public const int CloneArmyTier2 = 10;
    public const int CardStormThreshold = 14;
    public const int AbsurdStrengthThreshold = 50;
    public const int AbsurdBlockThreshold = 200;
    public const int AbsurdPoisonThreshold = 100;
    public const int AbsurdFocusThreshold = 10;
    public const int AbsurdPlatingThreshold = 50;
    public const int ClutchHpMax = 3;
    public const int GreedyPotionDamageThreshold = 25;
    public const int OnePunchDamageThreshold = 150;

    // Anti-spam global pacing between consecutive emergent reactions & lightweight poll throttling
    private const ulong GlobalCooldownMs = 8_000UL;
    private const ulong CombatPollIntervalMs = 350UL;
    private const ulong DeckPollIntervalMs = 600UL;

    private sealed class ShuffleBag
    {
        private readonly string[] _pool;
        private readonly List<int> _order;
        private int _cursor;
        private int _lastIndex = -1;

        public ShuffleBag(string[] pool)
        {
            _pool = pool;
            _order = new List<int>(pool.Length);
            for (int i = 0; i < pool.Length; i++) _order.Add(i);
            _cursor = pool.Length;
        }

        public string Next(Random rng)
        {
            if (_pool.Length == 0) return "";
            if (_pool.Length == 1) return _pool[0];
            if (_cursor >= _order.Count)
            {
                for (int i = _order.Count - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    (_order[i], _order[j]) = (_order[j], _order[i]);
                }
                if (_order[0] == _lastIndex)
                {
                    int swapIdx = rng.Next(1, _order.Count);
                    (_order[0], _order[swapIdx]) = (_order[swapIdx], _order[0]);
                }
                _cursor = 0;
            }
            int idx = _order[_cursor++];
            _lastIndex = idx;
            return _pool[idx];
        }
    }

    private readonly struct Candidate
    {
        public EmergentMomentKind Kind { get; init; }
        public int SubjectSeat { get; init; }
        public string SubjectName { get; init; }
        public int Value { get; init; }
        public string Detail { get; init; }
        public string Extra { get; init; }
        public int Priority { get; init; }
    }

    private readonly Config _cfg;
    private readonly Random _rng = new Random();
    private readonly Dictionary<string, ShuffleBag> _bags = new Dictionary<string, ShuffleBag>();

    // Per-run state
    private readonly Dictionary<(int Seat, string CardId), int> _cloneArmyTierFired = new Dictionary<(int, string), int>();
    private readonly Dictionary<int, int> _lastDeckCounts = new Dictionary<int, int>();
    private ulong _lastEmitMs;
    private ulong _lastCombatPollMs;
    private ulong _lastDeckPollMs;
    private bool _hasEmitted;
    private int _speakerCursor;

    // Per-combat state (cleared on combat end / room change / run reset)
    private int _historyCursor;
    private CombatSide _lastObservedSide = CombatSide.Player;
    private int _lastObservedRound = -1;
    private readonly Dictionary<int, int> _cardTurnRound = new Dictionary<int, int>();
    private readonly Dictionary<int, int> _cardsPlayedThisTurn = new Dictionary<int, int>();
    private int _dmgBucketRound = -1;
    private CombatSide _dmgBucketSide = CombatSide.Player;
    private readonly Dictionary<int, int> _playerUnblockedDmgThisTurn = new Dictionary<int, int>();
    private readonly Dictionary<uint, int> _enemyDmgThisTurn = new Dictionary<uint, int>();
    private readonly HashSet<int> _tookDamageThisCombat = new HashSet<int>();
    private readonly HashSet<int> _tookEnemyTurnDamage = new HashSet<int>();

    // Strict per-combat dedup guards
    private readonly HashSet<int> _cardStormFired = new HashSet<int>();
    private readonly HashSet<EmergentMomentKind> _absurdStatFired = new HashSet<EmergentMomentKind>();
    private readonly HashSet<int> _clutchSurvivalFired = new HashSet<int>();
    private readonly HashSet<int> _greedyPotionFired = new HashSet<int>();
    private bool _onePunchFired;

    public EmergentMomentDetector(Config cfg)
    {
        _cfg = cfg;
    }

    public bool IsEnabled => !Entry.IsSmokeTest && _cfg.SpeechBubbles && _cfg.TrashTalkLevel > 0 && _cfg.EmergentMomentsEnabled;

    /// <summary>Resets all per-run and per-combat tracking (call when a run ends or detaches).</summary>
    public void ResetRun()
    {
        _cloneArmyTierFired.Clear();
        _lastDeckCounts.Clear();
        _hasEmitted = false;
        _lastEmitMs = 0UL;
        _lastCombatPollMs = 0UL;
        _lastDeckPollMs = 0UL;
        ResetCombat();
    }

    /// <summary>Resets all per-combat cooldowns and history cursors (call when entering a new room or finishing combat).</summary>
    public void ResetCombat()
    {
        _historyCursor = 0;
        _lastObservedSide = CombatSide.Player;
        _lastObservedRound = -1;
        _cardTurnRound.Clear();
        _cardsPlayedThisTurn.Clear();
        _dmgBucketRound = -1;
        _dmgBucketSide = CombatSide.Player;
        _playerUnblockedDmgThisTurn.Clear();
        _enemyDmgThisTurn.Clear();
        _tookDamageThisCombat.Clear();
        _tookEnemyTurnDamage.Clear();
        _cardStormFired.Clear();
        _absurdStatFired.Clear();
        _clutchSurvivalFired.Clear();
        _greedyPotionFired.Clear();
        _onePunchFired = false;
    }

    /// <summary>
    /// Inspects all players' master decks for Card Hoarding / Meme Decks (&gt;= 6 copies of a non-Strike/Defend card,
    /// re-triggering at 10+). Only scans a player's deck when <paramref name="forceScan"/> is true or their deck count changed.
    /// </summary>
    public EmergentReaction? CheckDecks(
        AiPartyRun party,
        RunState run,
        ulong nowMs,
        int avoidSpeakerSeat = -1,
        bool forceScan = false)
    {
        if (!IsEnabled || party == null || run == null || run.IsGameOver) return null;
        if (!forceScan && _lastDeckPollMs > 0UL && nowMs >= _lastDeckPollMs && (nowMs - _lastDeckPollMs) < DeckPollIntervalMs)
        {
            return null;
        }
        _lastDeckPollMs = nowMs;

        try
        {
            IReadOnlyList<Player>? players = run.Players;
            if (players == null || players.Count == 0) return null;

            Candidate? best = null;
            for (int seat = 0; seat < players.Count; seat++)
            {
                Player? p = players[seat];
                IReadOnlyList<CardModel>? cards = p?.Deck?.Cards;
                if (p == null || cards == null) continue;

                int count = cards.Count;
                if (!forceScan && _lastDeckCounts.TryGetValue(seat, out int prevCount) && prevCount == count)
                {
                    continue;
                }
                _lastDeckCounts[seat] = count;

                if (count < CloneArmyTier1) continue;

                Dictionary<string, (int Count, string Title)> tally = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < count; i++)
                {
                    CardModel? c = cards[i];
                    if (c == null || IsExcludedFromCloneArmy(c)) continue;
                    string? rawId = c.Id?.Entry;
                    if (string.IsNullOrWhiteSpace(rawId)) continue;
                    string key = rawId.Trim().ToUpperInvariant();
                    string title = CleanCardTitle(c.Title, key);
                    if (tally.TryGetValue(key, out var cur))
                    {
                        tally[key] = (cur.Count + 1, string.IsNullOrEmpty(cur.Title) ? title : cur.Title);
                    }
                    else
                    {
                        tally[key] = (1, title);
                    }
                }

                foreach (var kv in tally)
                {
                    int copies = kv.Value.Count;
                    if (copies < CloneArmyTier1) continue;
                    int tier = copies >= CloneArmyTier2 ? CloneArmyTier2 : CloneArmyTier1;
                    var dedupKey = (seat, kv.Key);
                    int prevTier = _cloneArmyTierFired.TryGetValue(dedupKey, out int pt) ? pt : 0;
                    if (tier <= prevTier) continue;

                    // Record immediately so we never re-trigger this threshold for the same (seat, card)
                    _cloneArmyTierFired[dedupKey] = tier;

                    Candidate cand = new Candidate
                    {
                        Kind = EmergentMomentKind.CloneArmy,
                        SubjectSeat = seat,
                        SubjectName = ResolveSubjectName(party, run, seat),
                        Value = copies,
                        Detail = kv.Value.Title,
                        Extra = tier >= CloneArmyTier2 ? "10" : "6",
                        Priority = tier >= CloneArmyTier2 ? 95 : 80,
                    };
                    if (!best.HasValue || cand.Priority > best.Value.Priority || cand.Value > best.Value.Value)
                    {
                        best = cand;
                    }
                }
            }

            if (best.HasValue)
            {
                return TryBuildReaction(party, run, best.Value, nowMs, avoidSpeakerSeat);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Emergent] CheckDecks error: {e.Message}");
        }

        return null;
    }

    /// <summary>
    /// Incrementally inspects combat history (cards played, enemy damage spikes, unblocked player damage) and live
    /// combat state (absurd stats, enemy-turn 1–3 HP survival). Designed to be called on combat step ticks, not per-frame.
    /// </summary>
    public EmergentReaction? ObserveCombat(
        AiPartyRun party,
        RunState run,
        CombatState cs,
        ulong nowMs,
        int avoidSpeakerSeat = -1)
    {
        if (!IsEnabled || party == null || run == null || cs == null || run.IsGameOver) return null;
        if (_lastCombatPollMs > 0UL && nowMs >= _lastCombatPollMs && (nowMs - _lastCombatPollMs) < CombatPollIntervalMs)
        {
            return null;
        }
        _lastCombatPollMs = nowMs;

        try
        {
            Candidate? best = null;

            // 1. Incrementally drain new CombatHistory entries (O(delta) amortized O(1))
            DrainHistoryEntries(party, run, cs, ref best);

            // 2. Check enemy-turn -> player-turn transition for 1–3 HP clutch survival
            CombatSide curSide = cs.CurrentSide;
            int curRound = cs.RoundNumber;
            bool returnedToPlayerTurn = curSide == CombatSide.Player
                && (_lastObservedSide == CombatSide.Enemy || (curRound > _lastObservedRound && _lastObservedRound > 0));

            if (curSide == CombatSide.Player && (returnedToPlayerTurn || _tookEnemyTurnDamage.Count > 0))
            {
                CheckClutchSurvival(party, run, isCombatEnd: false, ref best);
                _tookEnemyTurnDamage.Clear();
            }

            _lastObservedSide = curSide;
            _lastObservedRound = curRound;

            // 3. Check absurd stat scaling (Strength, Block, Poison, Focus, Plating/Metallicize)
            CheckAbsurdStats(party, run, cs, ref best);

            if (best.HasValue)
            {
                return TryBuildReaction(party, run, best.Value, nowMs, avoidSpeakerSeat);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Emergent] ObserveCombat error: {e.Message}");
        }

        return null;
    }

    /// <summary>
    /// Finalizes combat inspection right as combat finishes (catches lethal One-Punch blows, final-card storms,
    /// and 1–3 HP end-of-fight clutch survivals), then resets per-combat trackers.
    /// </summary>
    public EmergentReaction? OnCombatEnded(
        AiPartyRun party,
        RunState run,
        ulong nowMs,
        int avoidSpeakerSeat = -1)
    {
        EmergentReaction? reaction = null;
        try
        {
            if (IsEnabled && party != null && run != null && !run.IsGameOver)
            {
                Candidate? best = null;

                // Drain any tail history entries from the killing blow
                DrainHistoryEntries(party, run, cs: null, ref best);

                // Any player finishing the fight alive at 1–3 HP counts as Cheating Death!
                CheckClutchSurvival(party, run, isCombatEnd: true, ref best);

                if (best.HasValue)
                {
                    reaction = TryBuildReaction(party, run, best.Value, nowMs, avoidSpeakerSeat);
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Emergent] OnCombatEnded error: {e.Message}");
        }
        finally
        {
            ResetCombat();
        }
        return reaction;
    }

    // =========================================================================
    //  DETECTION PASSES
    // =========================================================================

    private void DrainHistoryEntries(AiPartyRun party, RunState run, CombatState? cs, ref Candidate? best)
    {
        CombatManager? cm = CombatManager.Instance;
        List<CombatHistoryEntry>? entries = cm?.History?._entries;
        if (entries == null) return;

        int total = entries.Count;
        if (total < _historyCursor)
        {
            // Fresh combat history list
            _historyCursor = 0;
        }
        if (_historyCursor >= total) return;

        IReadOnlyList<Player> players = run.Players;
        int playerCount = players.Count;

        // Track best peaks within this batch so multi-hit attacks & rapid bursts report the full total
        int bestOnePunchDmg = 0;
        int bestOnePunchDealer = -1;
        string bestOnePunchTarget = "the enemy";
        string bestOnePunchCard = "";

        int bestCardStormSeat = -1;
        int bestCardStormCount = 0;

        Dictionary<int, int>? greedyCandidates = null;

        for (int i = _historyCursor; i < total; i++)
        {
            CombatHistoryEntry? entry = entries[i];
            if (entry == null) continue;

            if (entry is CardPlayFinishedEntry cpf)
            {
                Player? pl = cpf.CardPlay?.Player;
                int seat = ResolveSeatOfPlayer(players, playerCount, pl);
                if (seat < 0) continue;

                int round = cpf.RoundNumber;
                if (!_cardTurnRound.TryGetValue(seat, out int prevR) || prevR != round)
                {
                    _cardTurnRound[seat] = round;
                    _cardsPlayedThisTurn[seat] = 0;
                }
                int played = _cardsPlayedThisTurn[seat] + 1;
                _cardsPlayedThisTurn[seat] = played;

                if (played >= CardStormThreshold && !_cardStormFired.Contains(seat) && played > bestCardStormCount)
                {
                    bestCardStormCount = played;
                    bestCardStormSeat = seat;
                }
            }
            else if (entry is DamageReceivedEntry dmg)
            {
                Creature? recv = dmg.Receiver;
                if (recv == null) continue;

                int round = dmg.RoundNumber;
                CombatSide side = dmg.CurrentSide;
                if (round != _dmgBucketRound || side != _dmgBucketSide)
                {
                    _dmgBucketRound = round;
                    _dmgBucketSide = side;
                    _playerUnblockedDmgThisTurn.Clear();
                    _enemyDmgThisTurn.Clear();
                }

                if (recv.IsPlayer)
                {
                    int unblocked = Math.Max(0, dmg.Result.UnblockedDamage);
                    if (unblocked <= 0) continue;

                    int seat = ResolveSeatOfCreature(players, playerCount, recv);
                    if (seat < 0) continue;

                    _tookDamageThisCombat.Add(seat);
                    if (side == CombatSide.Enemy)
                    {
                        _tookEnemyTurnDamage.Add(seat);
                    }

                    int turnDmg = (_playerUnblockedDmgThisTurn.TryGetValue(seat, out int prev) ? prev : 0) + unblocked;
                    _playerUnblockedDmgThisTurn[seat] = turnDmg;

                    if (turnDmg >= GreedyPotionDamageThreshold && !_greedyPotionFired.Contains(seat))
                    {
                        greedyCandidates ??= new Dictionary<int, int>(2);
                        greedyCandidates[seat] = turnDmg;
                    }
                }
                else
                {
                    // Enemy received damage — check single hit OR single-turn spike >= 150
                    int hitDmg = Math.Max(0, dmg.Result.TotalDamage) + Math.Max(0, dmg.Result.OverkillDamage);
                    if (hitDmg <= 0) continue;

                    uint enemyKey = recv.CombatId ?? unchecked((uint)recv.GetHashCode());
                    int turnDmg = (_enemyDmgThisTurn.TryGetValue(enemyKey, out int prev) ? prev : 0) + hitDmg;
                    _enemyDmgThisTurn[enemyKey] = turnDmg;

                    int peak = Math.Max(hitDmg, turnDmg);
                    if (!_onePunchFired && peak >= OnePunchDamageThreshold && peak > bestOnePunchDmg)
                    {
                        bestOnePunchDmg = peak;
                        bestOnePunchDealer = ResolveDealerSeat(players, playerCount, dmg.Dealer, dmg.CardSource);
                        bestOnePunchTarget = string.IsNullOrWhiteSpace(recv.Name) ? "that enemy" : recv.Name.Trim();
                        bestOnePunchCard = dmg.CardSource != null ? CleanCardTitle(dmg.CardSource.Title, dmg.CardSource.Id?.Entry ?? "") : "";
                    }
                }
            }
        }

        _historyCursor = total;

        if (bestOnePunchDmg >= OnePunchDamageThreshold && !_onePunchFired)
        {
            _onePunchFired = true;
            Promote(ref best, new Candidate
            {
                Kind = EmergentMomentKind.OnePunch,
                SubjectSeat = bestOnePunchDealer,
                SubjectName = bestOnePunchDealer >= 0 ? ResolveSubjectName(party, run, bestOnePunchDealer) : "the squad",
                Value = bestOnePunchDmg,
                Detail = bestOnePunchTarget,
                Extra = bestOnePunchCard,
                Priority = 92,
            });
        }

        if (bestCardStormSeat >= 0 && !_cardStormFired.Contains(bestCardStormSeat))
        {
            _cardStormFired.Add(bestCardStormSeat);
            Promote(ref best, new Candidate
            {
                Kind = EmergentMomentKind.CardStorm,
                SubjectSeat = bestCardStormSeat,
                SubjectName = ResolveSubjectName(party, run, bestCardStormSeat),
                Value = bestCardStormCount,
                Detail = "",
                Extra = "",
                Priority = 88,
            });
        }

        if (greedyCandidates != null)
        {
            foreach (var kv in greedyCandidates)
            {
                int seat = kv.Key;
                int dmgTaken = kv.Value;
                if (seat < 0 || seat >= playerCount || _greedyPotionFired.Contains(seat)) continue;
                Player p = players[seat];
                if (!p.Creature.IsAlive) continue;

                string? defPotion = FindHeldDefensivePotionName(p);
                if (string.IsNullOrEmpty(defPotion)) continue;

                _greedyPotionFired.Add(seat);
                Promote(ref best, new Candidate
                {
                    Kind = EmergentMomentKind.GreedyPotion,
                    SubjectSeat = seat,
                    SubjectName = ResolveSubjectName(party, run, seat),
                    Value = dmgTaken,
                    Detail = defPotion,
                    Extra = "",
                    Priority = 86,
                });
            }
        }
    }

    private void CheckClutchSurvival(AiPartyRun party, RunState run, bool isCombatEnd, ref Candidate? best)
    {
        IReadOnlyList<Player> players = run.Players;
        for (int seat = 0; seat < players.Count; seat++)
        {
            if (_clutchSurvivalFired.Contains(seat)) continue;
            Creature? cr = players[seat]?.Creature;
            if (cr == null || !cr.IsAlive) continue;
            int hp = cr.CurrentHp;
            if (hp <= 0 || hp > ClutchHpMax) continue;

            // After enemy turn: require combat damage taken (so entering a fight at 3 HP doesn't fire before getting hit).
            // On combat victory: finishing any fight alive at 1–3 HP is always a clutch survival!
            if (!isCombatEnd && !_tookEnemyTurnDamage.Contains(seat) && !_tookDamageThisCombat.Contains(seat))
            {
                continue;
            }

            _clutchSurvivalFired.Add(seat);
            Promote(ref best, new Candidate
            {
                Kind = EmergentMomentKind.CheatingDeath,
                SubjectSeat = seat,
                SubjectName = ResolveSubjectName(party, run, seat),
                Value = hp,
                Detail = isCombatEnd ? "fight" : "turn",
                Extra = "",
                Priority = hp == 1 ? 100 : 94,
            });
        }
    }

    private void CheckAbsurdStats(AiPartyRun party, RunState run, CombatState cs, ref Candidate? best)
    {
        IReadOnlyList<Player> players = run.Players;
        int playerCount = players.Count;

        for (int seat = 0; seat < playerCount; seat++)
        {
            Creature? cr = players[seat]?.Creature;
            if (cr == null || !cr.IsAlive) continue;

            // Block >= 200
            if (!_absurdStatFired.Contains(EmergentMomentKind.AbsurdBlock) && cr.Block >= AbsurdBlockThreshold)
            {
                _absurdStatFired.Add(EmergentMomentKind.AbsurdBlock);
                Promote(ref best, new Candidate
                {
                    Kind = EmergentMomentKind.AbsurdBlock,
                    SubjectSeat = seat,
                    SubjectName = ResolveSubjectName(party, run, seat),
                    Value = cr.Block,
                    Detail = "Block",
                    Extra = "",
                    Priority = 85,
                });
            }

            IReadOnlyList<PowerModel>? powers = cr.Powers;
            if (powers == null) continue;
            for (int i = 0; i < powers.Count; i++)
            {
                PowerModel? pw = powers[i];
                if (pw == null) continue;
                string? id = pw.Id?.Entry;
                if (string.IsNullOrEmpty(id)) continue;
                int amt = pw.Amount;
                if (amt <= 0) continue;

                if (!_absurdStatFired.Contains(EmergentMomentKind.AbsurdStrength)
                    && amt >= AbsurdStrengthThreshold
                    && IsStrengthPower(id))
                {
                    _absurdStatFired.Add(EmergentMomentKind.AbsurdStrength);
                    Promote(ref best, new Candidate
                    {
                        Kind = EmergentMomentKind.AbsurdStrength,
                        SubjectSeat = seat,
                        SubjectName = ResolveSubjectName(party, run, seat),
                        Value = amt,
                        Detail = "Strength",
                        Extra = "",
                        Priority = 87,
                    });
                }
                else if (!_absurdStatFired.Contains(EmergentMomentKind.AbsurdFocus)
                    && amt >= AbsurdFocusThreshold
                    && IsFocusPower(id))
                {
                    _absurdStatFired.Add(EmergentMomentKind.AbsurdFocus);
                    Promote(ref best, new Candidate
                    {
                        Kind = EmergentMomentKind.AbsurdFocus,
                        SubjectSeat = seat,
                        SubjectName = ResolveSubjectName(party, run, seat),
                        Value = amt,
                        Detail = "Focus",
                        Extra = "",
                        Priority = 84,
                    });
                }
                else if (!_absurdStatFired.Contains(EmergentMomentKind.AbsurdPlating)
                    && amt >= AbsurdPlatingThreshold
                    && IsPlatingOrMetallicizePower(id, out string statLabel))
                {
                    _absurdStatFired.Add(EmergentMomentKind.AbsurdPlating);
                    Promote(ref best, new Candidate
                    {
                        Kind = EmergentMomentKind.AbsurdPlating,
                        SubjectSeat = seat,
                        SubjectName = ResolveSubjectName(party, run, seat),
                        Value = amt,
                        Detail = statLabel,
                        Extra = "",
                        Priority = 83,
                    });
                }
            }
        }

        // Enemy Poison >= 100
        if (!_absurdStatFired.Contains(EmergentMomentKind.AbsurdPoison))
        {
            IReadOnlyList<Creature>? enemies = cs.Enemies;
            if (enemies != null)
            {
                for (int ei = 0; ei < enemies.Count; ei++)
                {
                    Creature? e = enemies[ei];
                    if (e == null || e.IsPlayer || !e.IsAlive) continue;
                    IReadOnlyList<PowerModel>? epowers = e.Powers;
                    if (epowers == null) continue;

                    for (int pi = 0; pi < epowers.Count; pi++)
                    {
                        PowerModel? pw = epowers[pi];
                        if (pw == null) continue;
                        string? id = pw.Id?.Entry;
                        if (string.IsNullOrEmpty(id)) continue;
                        int amt = pw.Amount;
                        if (amt >= AbsurdPoisonThreshold && IsPoisonPower(id))
                        {
                            _absurdStatFired.Add(EmergentMomentKind.AbsurdPoison);
                            int applierSeat = ResolveSeatOfCreature(players, playerCount, pw.Applier);
                            Promote(ref best, new Candidate
                            {
                                Kind = EmergentMomentKind.AbsurdPoison,
                                SubjectSeat = applierSeat,
                                SubjectName = applierSeat >= 0 ? ResolveSubjectName(party, run, applierSeat) : "the squad",
                                Value = amt,
                                Detail = string.IsNullOrWhiteSpace(e.Name) ? "that enemy" : e.Name.Trim(),
                                Extra = "Poison",
                                Priority = 86,
                            });
                            return;
                        }
                    }
                }
            }
        }
    }

    // =========================================================================
    //  SPEAKER SELECTION & PERSONALITY-FLAVORED DIALOG FORMATTING
    // =========================================================================

    private EmergentReaction? TryBuildReaction(
        AiPartyRun party,
        RunState run,
        Candidate cand,
        ulong nowMs,
        int avoidSpeakerSeat)
    {
        if (!IsEnabled) return null;

        // Global anti-spam pacing (8s between emergent bubbles)
        if (_hasEmitted && nowMs >= _lastEmitMs && (nowMs - _lastEmitMs) < GlobalCooldownMs)
        {
            return null;
        }

        int speakerSeat = PickSpeakerSeat(party, run, cand.SubjectSeat, avoidSpeakerSeat);
        if (speakerSeat < 0 || speakerSeat >= run.Players.Count) return null;

        string personality = party.GetSeatPersonality(speakerSeat);
        string message = FormatLine(cand, personality, _cfg.TrashTalkLevel, out bool isRoast);
        if (string.IsNullOrWhiteSpace(message)) return null;

        _hasEmitted = true;
        _lastEmitMs = nowMs;

        return new EmergentReaction
        {
            Kind = cand.Kind,
            SpeakerSeat = speakerSeat,
            SubjectSeat = cand.SubjectSeat,
            Message = message,
            IsRoast = isRoast,
            LogSummary = $"kind={cand.Kind} pers={personality} speaker=S{speakerSeat} subject=S{cand.SubjectSeat} val={cand.Value} detail='{cand.Detail}'",
        };
    }

    private int PickSpeakerSeat(AiPartyRun party, RunState run, int subjectSeat, int avoidSpeakerSeat)
    {
        IReadOnlyList<int> aiSeats = party.AiSeats;
        if (aiSeats.Count == 0) return -1;

        List<int> preferred = new List<int>(aiSeats.Count);
        List<int> fallback = new List<int>(aiSeats.Count);

        for (int i = 0; i < aiSeats.Count; i++)
        {
            int s = aiSeats[i];
            if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            if (s != subjectSeat && s != avoidSpeakerSeat)
            {
                preferred.Add(s);
            }
            else if (s != avoidSpeakerSeat)
            {
                fallback.Add(s);
            }
        }

        List<int> pool = preferred.Count > 0 ? preferred : fallback;
        if (pool.Count == 0)
        {
            // Last resort: any alive AI seat
            for (int i = 0; i < aiSeats.Count; i++)
            {
                int s = aiSeats[i];
                if (s >= 0 && s < run.Players.Count && run.Players[s].Creature.IsAlive)
                {
                    pool.Add(s);
                }
            }
        }
        if (pool.Count == 0) return -1;

        int chosen = pool[_speakerCursor % pool.Count];
        _speakerCursor = (_speakerCursor + 1) % 1024;
        return chosen;
    }

    private string Pick(string key, string[] pool)
    {
        if (!_bags.TryGetValue(key, out ShuffleBag? bag))
        {
            bag = new ShuffleBag(pool);
            _bags[key] = bag;
        }
        return bag.Next(_rng);
    }

    private string FormatLine(Candidate c, string personality, int banterLevel, out bool isRoast)
    {
        string norm = BotPersonality.Normalize(personality);
        bool spicy = banterLevel >= 2;
        isRoast = c.Kind == EmergentMomentKind.GreedyPotion
            || (c.Kind == EmergentMomentKind.AbsurdBlock && norm == BotPersonality.Gremlin)
            || (spicy && norm != BotPersonality.HypeMan && norm != BotPersonality.Stoic);

        string raw = SelectTemplate(c, norm, spicy);
        string who = string.IsNullOrWhiteSpace(c.SubjectName) ? "the squad" : c.SubjectName;
        string card = string.IsNullOrWhiteSpace(c.Detail) ? "that card" : c.Detail;
        string target = string.IsNullOrWhiteSpace(c.Detail) ? "that enemy" : c.Detail;
        string potion = string.IsNullOrWhiteSpace(c.Detail) ? "a defensive potion" : c.Detail;
        string stat = string.IsNullOrWhiteSpace(c.Detail) ? "Plating" : c.Detail;

        return raw
            .Replace("{who}", who)
            .Replace("{count}", c.Value.ToString())
            .Replace("{val}", c.Value.ToString())
            .Replace("{card}", card)
            .Replace("{target}", target)
            .Replace("{potion}", potion)
            .Replace("{stat}", stat);
    }

    private string SelectTemplate(Candidate c, string normPersonality, bool spicy)
    {
        bool isClone10 = c.Kind == EmergentMomentKind.CloneArmy && c.Value >= CloneArmyTier2;

        return normPersonality switch
        {
            BotPersonality.HypeMan => c.Kind switch
            {
                EmergentMomentKind.CloneArmy => isClone10
                    ? Pick("em_hype_clone10", HypeManClone10)
                    : Pick("em_hype_clone6", HypeManClone6),
                EmergentMomentKind.CardStorm => Pick("em_hype_storm", HypeManCardStorm),
                EmergentMomentKind.AbsurdStrength => Pick("em_hype_str", HypeManStrength),
                EmergentMomentKind.AbsurdBlock => Pick("em_hype_blk", HypeManBlock),
                EmergentMomentKind.AbsurdPoison => Pick("em_hype_psn", HypeManPoison),
                EmergentMomentKind.AbsurdFocus => Pick("em_hype_foc", HypeManFocus),
                EmergentMomentKind.AbsurdPlating => Pick("em_hype_plt", HypeManPlating),
                EmergentMomentKind.CheatingDeath => Pick("em_hype_clutch", HypeManCheatingDeath),
                EmergentMomentKind.GreedyPotion => Pick("em_hype_pot", HypeManGreedyPotion),
                _ => Pick("em_hype_hit", HypeManOnePunch),
            },

            BotPersonality.Tryhard => c.Kind switch
            {
                EmergentMomentKind.CloneArmy => isClone10
                    ? Pick("em_try_clone10", TryhardClone10)
                    : Pick("em_try_clone6", TryhardClone6),
                EmergentMomentKind.CardStorm => Pick("em_try_storm", TryhardCardStorm),
                EmergentMomentKind.AbsurdStrength => Pick("em_try_str", TryhardStrength),
                EmergentMomentKind.AbsurdBlock => Pick("em_try_blk", TryhardBlock),
                EmergentMomentKind.AbsurdPoison => Pick("em_try_psn", TryhardPoison),
                EmergentMomentKind.AbsurdFocus => Pick("em_try_foc", TryhardFocus),
                EmergentMomentKind.AbsurdPlating => Pick("em_try_plt", TryhardPlating),
                EmergentMomentKind.CheatingDeath => Pick("em_try_clutch", TryhardCheatingDeath),
                EmergentMomentKind.GreedyPotion => Pick("em_try_pot", TryhardGreedyPotion),
                _ => Pick("em_try_hit", TryhardOnePunch),
            },

            BotPersonality.Gremlin => c.Kind switch
            {
                EmergentMomentKind.CloneArmy => isClone10
                    ? Pick("em_grem_clone10", GremlinClone10)
                    : Pick("em_grem_clone6", GremlinClone6),
                EmergentMomentKind.CardStorm => Pick("em_grem_storm", GremlinCardStorm),
                EmergentMomentKind.AbsurdStrength => Pick("em_grem_str", GremlinStrength),
                EmergentMomentKind.AbsurdBlock => Pick("em_grem_blk", GremlinBlock),
                EmergentMomentKind.AbsurdPoison => Pick("em_grem_psn", GremlinPoison),
                EmergentMomentKind.AbsurdFocus => Pick("em_grem_foc", GremlinFocus),
                EmergentMomentKind.AbsurdPlating => Pick("em_grem_plt", GremlinPlating),
                EmergentMomentKind.CheatingDeath => Pick("em_grem_clutch", GremlinCheatingDeath),
                EmergentMomentKind.GreedyPotion => Pick("em_grem_pot", GremlinGreedyPotion),
                _ => Pick("em_grem_hit", GremlinOnePunch),
            },

            BotPersonality.Stoic => c.Kind switch
            {
                EmergentMomentKind.CloneArmy => isClone10
                    ? Pick("em_stoic_clone10", StoicClone10)
                    : Pick("em_stoic_clone6", StoicClone6),
                EmergentMomentKind.CardStorm => Pick("em_stoic_storm", StoicCardStorm),
                EmergentMomentKind.AbsurdStrength => Pick("em_stoic_str", StoicStrength),
                EmergentMomentKind.AbsurdBlock => Pick("em_stoic_blk", StoicBlock),
                EmergentMomentKind.AbsurdPoison => Pick("em_stoic_psn", StoicPoison),
                EmergentMomentKind.AbsurdFocus => Pick("em_stoic_foc", StoicFocus),
                EmergentMomentKind.AbsurdPlating => Pick("em_stoic_plt", StoicPlating),
                EmergentMomentKind.CheatingDeath => Pick("em_stoic_clutch", StoicCheatingDeath),
                EmergentMomentKind.GreedyPotion => Pick("em_stoic_pot", StoicGreedyPotion),
                _ => Pick("em_stoic_hit", StoicOnePunch),
            },

            _ => c.Kind switch
            {
                EmergentMomentKind.CloneArmy => isClone10
                    ? Pick("em_bal_clone10", BalancedClone10)
                    : Pick("em_bal_clone6", BalancedClone6),
                EmergentMomentKind.CardStorm => Pick("em_bal_storm", BalancedCardStorm),
                EmergentMomentKind.AbsurdStrength => Pick("em_bal_str", BalancedStrength),
                EmergentMomentKind.AbsurdBlock => Pick("em_bal_blk", BalancedBlock),
                EmergentMomentKind.AbsurdPoison => Pick("em_bal_psn", BalancedPoison),
                EmergentMomentKind.AbsurdFocus => Pick("em_bal_foc", BalancedFocus),
                EmergentMomentKind.AbsurdPlating => Pick("em_bal_plt", BalancedPlating),
                EmergentMomentKind.CheatingDeath => Pick("em_bal_clutch", BalancedCheatingDeath),
                EmergentMomentKind.GreedyPotion => spicy
                    ? Pick("em_bal_pot_spicy", BalancedGreedyPotionSpicy)
                    : Pick("em_bal_pot_mild", BalancedGreedyPotionMild),
                _ => Pick("em_bal_hit", BalancedOnePunch),
            },
        };
    }

    // =========================================================================
    //  SAFE STS2 STATE HELPERS (ZERO REFLECTION)
    // =========================================================================

    private static void Promote(ref Candidate? current, Candidate next)
    {
        if (!current.HasValue || next.Priority > current.Value.Priority)
        {
            current = next;
        }
    }

    private static bool IsExcludedFromCloneArmy(CardModel card)
    {
        CardType t = card.Type;
        if (t != CardType.Attack && t != CardType.Skill && t != CardType.Power)
        {
            return true;
        }
        string id = (card.Id?.Entry ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(id)) return true;
        if (id == "STRIKE" || id == "DEFEND"
            || id.StartsWith("STRIKE_", StringComparison.Ordinal)
            || id.StartsWith("DEFEND_", StringComparison.Ordinal))
        {
            return true;
        }
        if (card.Rarity == CardRarity.Basic && (id.Contains("STRIKE") || id.Contains("DEFEND")))
        {
            return true;
        }
        return false;
    }

    private static string CleanCardTitle(string? rawTitle, string fallbackId)
    {
        if (!string.IsNullOrWhiteSpace(rawTitle))
        {
            string trimmed = rawTitle.Trim();
            // Collapse upgrade suffixes ("Claw+" or "Searing Blow+4") so base card name reads cleanly
            int plus = trimmed.IndexOf('+');
            if (plus > 0)
            {
                trimmed = trimmed.Substring(0, plus).TrimEnd();
            }
            if (!string.IsNullOrEmpty(trimmed)) return trimmed;
        }
        return HumanizeId(fallbackId);
    }

    private static string HumanizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "Card";
        string[] parts = id.Trim().Split('_', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i].ToLowerInvariant();
            parts[i] = char.ToUpperInvariant(p[0]) + (p.Length > 1 ? p.Substring(1) : "");
        }
        return string.Join(" ", parts);
    }

    private static bool IsStrengthPower(string id) =>
        id.Equals("STRENGTH_POWER", StringComparison.OrdinalIgnoreCase)
        || id.Equals("STRENGTH", StringComparison.OrdinalIgnoreCase);

    private static bool IsPoisonPower(string id) =>
        id.Equals("POISON_POWER", StringComparison.OrdinalIgnoreCase)
        || id.Equals("POISON", StringComparison.OrdinalIgnoreCase);

    private static bool IsFocusPower(string id) =>
        id.Equals("FOCUS_POWER", StringComparison.OrdinalIgnoreCase)
        || id.Equals("FOCUS", StringComparison.OrdinalIgnoreCase);

    private static bool IsPlatingOrMetallicizePower(string id, out string label)
    {
        if (id.Equals("METALLICIZE_POWER", StringComparison.OrdinalIgnoreCase)
            || id.Equals("METALLICIZE", StringComparison.OrdinalIgnoreCase))
        {
            label = "Metallicize";
            return true;
        }
        if (id.Equals("PLATING_POWER", StringComparison.OrdinalIgnoreCase)
            || id.Equals("PLATING", StringComparison.OrdinalIgnoreCase)
            || id.Equals("PLATED_ARMOR_POWER", StringComparison.OrdinalIgnoreCase)
            || id.Equals("PLATED_ARMOR", StringComparison.OrdinalIgnoreCase))
        {
            label = "Plating";
            return true;
        }
        label = "";
        return false;
    }

    private static string? FindHeldDefensivePotionName(Player player)
    {
        IReadOnlyList<PotionModel?>? slots = player.PotionSlots;
        if (slots == null) return null;
        for (int i = 0; i < slots.Count; i++)
        {
            PotionModel? pot = slots[i];
            if (pot == null) continue;
            string? id = pot.Id?.Entry;
            if (!IsDefensivePotion(id)) continue;
            try
            {
                string? title = pot.Title?.GetFormattedText();
                if (!string.IsNullOrWhiteSpace(title)) return title.Trim();
            }
            catch { }
            return HumanizeId(id);
        }
        return null;
    }

    private static bool IsDefensivePotion(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string u = id.Trim().ToUpperInvariant();
        return u == "BLOCK_POTION"
            || u == "FAIRY_IN_A_BOTTLE"
            || u == "FRUIT_JUICE"
            || u == "GHOST_IN_A_JAR"
            || u == "BLOOD_POTION"
            || u == "REGEN_POTION"
            || u == "HEART_OF_IRON"
            || u == "FORTIFIER"
            || u == "SHIP_IN_A_BOTTLE"
            || u == "SHACKLING_POTION"
            || u == "WEAK_POTION"
            || u == "BEETLE_JUICE"
            || u == "DEXTERITY_POTION"
            || u == "AMBERGRIS"
            || u.Contains("BLOCKPOTION")
            || u.Contains("FAIRYINABOTTLE")
            || u.Contains("FRUITJUICE")
            || u.Contains("GHOSTINAJAR")
            || u.Contains("BLOODPOTION")
            || u.Contains("REGENPOTION");
    }

    private static int ResolveSeatOfPlayer(IReadOnlyList<Player> players, int count, Player? p)
    {
        if (p == null) return -1;
        for (int i = 0; i < count; i++)
        {
            if (ReferenceEquals(players[i], p) || players[i].NetId == p.NetId) return i;
        }
        return -1;
    }

    private static int ResolveSeatOfCreature(IReadOnlyList<Player> players, int count, Creature? c)
    {
        if (c == null) return -1;
        for (int i = 0; i < count; i++)
        {
            if (ReferenceEquals(players[i].Creature, c)) return i;
        }
        return -1;
    }

    private static int ResolveDealerSeat(IReadOnlyList<Player> players, int count, Creature? dealer, CardModel? cardSource)
    {
        int s = ResolveSeatOfCreature(players, count, dealer);
        if (s >= 0) return s;
        return ResolveSeatOfPlayer(players, count, cardSource?.Owner);
    }

    private static string ResolveSubjectName(AiPartyRun party, RunState run, int seat)
    {
        if (seat < 0 || seat >= run.Players.Count) return "the squad";
        return party.GetSeatDisplayName(seat);
    }

    // =========================================================================
    //  HYPE MAN POOLS (Loses their mind! Maximum clip-worthy energy)
    // =========================================================================

    private static readonly string[] HypeManClone6 =
    {
        "NO WAY!! {count} COPIES OF {card}?! COMMIT TO THE BIT, {who}!! 🔥",
        "CHAT CLIP THIS — {who} IS RUNNING {count}x {card}!! LEGENDARY!!",
        "{count} COPIES OF {card}?! WE ARE WITNESSING GREATNESS!! 🔥",
    };

    private static readonly string[] HypeManClone10 =
    {
        "{count} COPIES OF {card}?! THIS ISN'T A DECK, IT'S A LIFESTYLE!! 🔥",
        "HALL OF FAME MEME RUN!! {who} REALLY STACKED {count}x {card}!!",
        "UNREAL!! {count}x {card}!! NEOW IS LOSING THEIR MIND RIGHT NOW!! 🔥",
    };

    private static readonly string[] HypeManCardStorm =
    {
        "{count} CARDS IN ONE TURN?! {who} IS PLAYING SOLITAIRE IN THE SPIRE!! 🔥",
        "INFINITE ENGINE ONLINE!! {count} CARDS PLAYED — DON'T STOP NOW!!",
        "LET {who} COOK!! {count} CARDS IN A SINGLE TURN!! ABSOLUTE CINEMA!! 🔥",
    };

    private static readonly string[] HypeManStrength =
    {
        "+{val} STRENGTH?! {who} IS ABOUT TO PUNCH THROUGH THE MONITOR!! 🔥",
        "{val} STRENGTH!! EVERY ATTACK IS A NUCLEAR BOMB NOW!!",
        "SOMEBODY CALL THE SPIRE POLICE — {who} HAS {val} STRENGTH!! 🔥",
    };

    private static readonly string[] HypeManBlock =
    {
        "{val} BLOCK?! WE'RE LITERALLY IMMORTAL!! BUILD A STATUE!! 🔥",
        "{val} BLOCK ON {who}?! THEY COULD DROP A METEOR ON US AND DO ZERO!!",
        "FORTRESS MODE!! {val} BLOCK?! UNTOUCHABLE!! 🔥",
    };

    private static readonly string[] HypeManPoison =
    {
        "{val} POISON ON {target}?! CALL THE HAZMAT SQUAD!! 🔥",
        "{val} STACKS OF POISON!! {target} IS ALREADY MELTING INTO PUDDLES!!",
        "DISGUSTING!! {val} POISON ON {target}!! CLIP THAT!! 🔥",
    };

    private static readonly string[] HypeManFocus =
    {
        "+{val} FOCUS?! THOSE ORBS ARE RADIOACTIVE!! 🔥",
        "{val} FOCUS ON {who}?! LITERAL ORB GOD MODE ACTIVATED!!",
        "UNREAL!! +{val} FOCUS!! THE SPIRE NEVER STOOD A CHANCE!! 🔥",
    };

    private static readonly string[] HypeManPlating =
    {
        "{val} {stat}?! {who} JUST TURNED INTO A WALKING FORTRESS!! 🔥",
        "{val} {stat} EVERY TURN?! WE NEVER HAVE TO BLOCK AGAIN!!",
    };

    private static readonly string[] HypeManCheatingDeath =
    {
        "{val} HP!! {who} LITERALLY CHEATED DEATH!! ICE IN THEIR VEINS!! 🔥",
        "SURVIVED ON {val} HP?! MAIN CHARACTER PLOT ARMOR!!",
        "NOT EVEN CLOSE!! {who} CLUTCHED IT AT {val} HP!! HALL OF FAME!! 🔥",
    };

    private static readonly string[] HypeManGreedyPotion =
    {
        "{val} DAMAGE WITH {potion} IN YOUR POCKET?! BOLD STRATEGY {who}!! 🔥",
        "ATE {val} DAMAGE AND SAVED {potion} FOR STS3?! LEGENDARY GREED!!",
    };

    private static readonly string[] HypeManOnePunch =
    {
        "{val} DAMAGE?! ONE-PUNCH KO!! CALL AN AMBULANCE!! 🔥",
        "{val} DAMAGE INTO {target}?! SENT STRAIGHT TO THE SHADOW REALM!!",
        "OHHH!! {val} DAMAGE?! {who} JUST DELETED {target} FROM THE CODEBASE!! 🔥",
    };

    // =========================================================================
    //  TRYHARD POOLS (Analytical respect, EV math, dry precision)
    // =========================================================================

    private static readonly string[] TryhardClone6 =
    {
        "{count} copies of {card}. High-variance meme density, surprisingly coherent.",
        "Checking deck math: {who}'s {count}x {card} is statistically unhinged — yet viable.",
        "{count}x {card} detected. Respecting the commitment to a narrow synergy line.",
    };

    private static readonly string[] TryhardClone10 =
    {
        "{count}x {card}. At this point {who}'s draw pile is a deterministic monoculture.",
        "Mathematically, {count} copies of {card} breaks every deckbuilding heuristic. Impressive.",
    };

    private static readonly string[] TryhardCardStorm =
    {
        "{count} cards in a single turn. Energy-positive draw cycle confirmed.",
        "{count}-card turn from {who}. Textbook infinite-adjacent velocity.",
        "Logged {count} card plays this turn. Action economy completely shattered.",
    };

    private static readonly string[] TryhardStrength =
    {
        "+{val} Strength on {who}. Every 1-cost Attack now has boss-deleting EV.",
        "{val} Strength scaling achieved. Remaining fight duration approaches 1 turn.",
    };

    private static readonly string[] TryhardBlock =
    {
        "{val} Block on {who}. Effective HP has officially left the damage model.",
        "{val} Block. Even Act 3 multi-hits round cleanly down to zero.",
    };

    private static readonly string[] TryhardPoison =
    {
        "{val} Poison on {target}. Decay math says this encounter is already solved.",
        "{val} Poison stacks. Lethal is mathematically guaranteed next cycle.",
    };

    private static readonly string[] TryhardFocus =
    {
        "+{val} Focus on {who}. Orb throughput just broke every defensive benchmark.",
        "{val} Focus online. Passive orb value now out-scales the entire floor.",
    };

    private static readonly string[] TryhardPlating =
    {
        "{val} {stat} on {who}. Passive turn-end mitigation is completely absurd.",
        "{val} stacks of {stat}. Zero energy required for defense going forward.",
    };

    private static readonly string[] TryhardCheatingDeath =
    {
        "{who} survived at {val} HP. Lethal avoided by exact margin. Optimal.",
        "{val} HP remaining. Technically the only HP point that matters is the last one.",
    };

    private static readonly string[] TryhardGreedyPotion =
    {
        "Took {val} unblocked damage while holding {potion}. Questionable potion EV, {who}.",
        "{val} HP lost with {potion} still on the belt. Saving it for Act 5?",
    };

    private static readonly string[] TryhardOnePunch =
    {
        "{val} damage spike into {target}. Exceeds the encounter's entire HP budget.",
        "{val} damage. Clean overkill math — threat permanently removed.",
    };

    // =========================================================================
    //  CHAOS GREMLIN POOLS (Eggs them on! Pure greed, chaos, violence)
    // =========================================================================

    private static readonly string[] GremlinClone6 =
    {
        "{count} copies of {card}?! YESSS MORE!! DRAFT TEN MORE!! HEHEHE!",
        "ONLY {count}x {card}?! COWARD — FILL THE WHOLE DECK WITH {card}!!",
    };

    private static readonly string[] GremlinClone10 =
    {
        "{count} COPIES OF {card}!! TRUE GREMLIN ASCENSION!! NEVER STOP DRAFTING IT!!",
        "HAHAHA {count}x {card}!! DELETE EVERY OTHER CARD, ONLY {card} EXISTS NOW!!",
    };

    private static readonly string[] GremlinCardStorm =
    {
        "{count} CARDS IN ONE TURN?! DON'T END TURN!! KEEP CLICKING!! HAHAHA!!",
        "{count} CARDS PLAYED?! YESSS NEVER LET THE ENEMIES HAVE A TURN!!",
    };

    private static readonly string[] GremlinStrength =
    {
        "{val} STRENGTH!! YESSS PURE UNFILTERED VIOLENCE!! SMASH EVERYTHING!!",
        "+{val} STRENGTH ON {who}?! NO BLOCK ALLOWED, ONLY BONK!! HAHAHA!!",
    };

    private static readonly string[] GremlinBlock =
    {
        "{val} BLOCK?! BOOOORING — wait okay {val} is hilarious, now hit 'em harder!",
        "{val} Block?? Are we fighting a boss or hiding in a bunker, {who}?! MORE VIOLENCE!",
    };

    private static readonly string[] GremlinPoison =
    {
        "{val} POISON ON {target}!! HEHEHE WATCH 'EM TURN GREEN AND EXPLODE!!",
        "{val} STACKS OF POISON!! DOUBLE IT AGAIN!! NO MERCY!!",
    };

    private static readonly string[] GremlinFocus =
    {
        "+{val} FOCUS!! ZAP 'EM INTO DUST!! NO FROST, ONLY LIGHTNING!!",
        "{val} FOCUS?! CRANK THE ORBS TO MAXIMUM CHAOS, {who}!!",
    };

    private static readonly string[] GremlinPlating =
    {
        "{val} {stat}?! Okay fine, free armor means ALL ENERGY GOES TO ATTACKS!!",
        "{val} {stat}!! Now stop playing Block cards and SEND IT!!",
    };

    private static readonly string[] GremlinCheatingDeath =
    {
        "{val} HP?! NOT EVEN CLOSE!! HP IS JUST A RESOURCE, SPEND IT ALL!!",
        "ALIVE AT {val} HP?! HEHEHE LIVE DANGEROUSLY, {who}!!",
    };

    private static readonly string[] GremlinGreedyPotion =
    {
        "ATE {val} DAMAGE AND STILL REFUSED TO POP {potion}?! PURE GREED — I'M SO PROUD!!",
        "{val} DAMAGE TO THE FACE WITH {potion} IN POCKET?! MAXIMUM GREMLIN ENERGY!!",
    };

    private static readonly string[] GremlinOnePunch =
    {
        "{val} DAMAGE?! CRUNCH!! DO IT AGAIN!! BIGGER NUMBER NEXT TURN!!",
        "BOOM!! {val} DAMAGE TO {target}!! THAT'S WHAT I'M TALKING ABOUT!!",
    };

    // =========================================================================
    //  STOIC POOLS (Deadpan 2–4 word callouts)
    // =========================================================================

    private static readonly string[] StoicClone6 =
    {
        "{count}x {card}. Bold.",
        "{count} {card}. Committed.",
    };

    private static readonly string[] StoicClone10 =
    {
        "{count}x {card}. Unstoppable.",
        "Only {card}. Respect.",
    };

    private static readonly string[] StoicCardStorm =
    {
        "{count} cards. Relentless.",
        "Endless turn.",
    };

    private static readonly string[] StoicStrength =
    {
        "{val} Strength. Lethal.",
        "Overwhelming force.",
    };

    private static readonly string[] StoicBlock =
    {
        "{val} Block. Impenetrable.",
        "{val} Block. Fortress.",
    };

    private static readonly string[] StoicPoison =
    {
        "{val} Poison. Fatal.",
        "{val} Poison. Melted.",
    };

    private static readonly string[] StoicFocus =
    {
        "{val} Focus. Optimal.",
        "Orb mastery.",
    };

    private static readonly string[] StoicPlating =
    {
        "{val} {stat}. Unyielding.",
        "Iron wall.",
    };

    private static readonly string[] StoicCheatingDeath =
    {
        "{val} HP. Still standing.",
        "Not today.",
    };

    private static readonly string[] StoicGreedyPotion =
    {
        "{potion} unused. Bold.",
        "Still holding {potion}.",
    };

    private static readonly string[] StoicOnePunch =
    {
        "{val} damage. Obliterated.",
        "One punch.",
    };

    // =========================================================================
    //  BALANCED POOLS (Warm, witty, relatable co-op teammate reactions)
    // =========================================================================

    private static readonly string[] BalancedClone6 =
    {
        "{count} copies of {card}?! Commit to the bit!",
        "Wait, {who} really has {count} copies of {card}?! I love this run.",
        "{count}x {card} in the deck — honestly, respect the dedication!",
    };

    private static readonly string[] BalancedClone10 =
    {
        "{count} copies of {card}?! That's not a deck anymore, that's a clone army!",
        "{who} hit {count}x {card}!! At this point we're legally obligated to win!",
    };

    private static readonly string[] BalancedCardStorm =
    {
        "{count} cards in one turn?! Are the enemies even allowed to play?!",
        "{who} just played {count} cards in a single turn — what a pop-off!",
    };

    private static readonly string[] BalancedStrength =
    {
        "{val} Strength?! Every attack is a boss killer now!",
        "{who} hit {val} Strength — I almost feel bad for the enemies!",
    };

    private static readonly string[] BalancedBlock =
    {
        "{val} Block?? Are we fighting a boss or building a fortress?",
        "{val} Block on {who} — pretty sure nothing in the Spire gets through that!",
    };

    private static readonly string[] BalancedPoison =
    {
        "{val} Poison on {target}?! Yeah, they're not surviving next turn.",
        "{val} Poison stacks — {target} is officially on borrowed time!",
    };

    private static readonly string[] BalancedFocus =
    {
        "{val} Focus?! Those orbs are doing all the heavy lifting now!",
        "+{val} Focus on {who} — that orb setup is pure magic!",
    };

    private static readonly string[] BalancedPlating =
    {
        "{val} {stat}?! Free fortress every single turn — love to see it!",
        "{who} stacked {val} {stat} — we're basically invincible!",
    };

    private static readonly string[] BalancedCheatingDeath =
    {
        "{val} HP!! {who} just cheated death right in front of us!",
        "Surviving on {val} HP?! My heart just stopped — what a clutch!",
    };

    private static readonly string[] BalancedGreedyPotionMild =
    {
        "Oof, {val} damage while holding {potion} — saving it for the final boss?",
        "{who} just took {val} damage with {potion} still in pocket! Living dangerously!",
    };

    private static readonly string[] BalancedGreedyPotionSpicy =
    {
        "Bro really ate {val} unblocked damage with {potion} sitting right there?!",
        "{val} HP gone while hoarding {potion} — saving it for Slay the Spire 3, {who}?",
    };

    private static readonly string[] BalancedOnePunch =
    {
        "{val} damage in one turn?! One-punch deletion!",
        "{val} damage to {target}?! That didn't just kill them, it erased them!",
    };
}
