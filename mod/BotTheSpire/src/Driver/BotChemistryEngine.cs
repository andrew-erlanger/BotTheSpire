using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Net;

namespace BotTheSpire.Driver;

/// <summary>
/// A ready-to-display chemistry speech bubble routed through <c>AiSeatCoordinator.ShowAndBroadcastCallout</c>
/// (so both the local player and modded Steam/ENet co-op friends see every 2-beat exchange and clapback).
/// </summary>
public readonly struct ChemistryBubble
{
    public int SpeakerSeat { get; init; }
    public int TargetSeat { get; init; }
    public string Message { get; init; }
    public bool IsRoast { get; init; }
    public ulong DurationMs { get; init; }
    public string LogTag { get; init; }
    public string EventType { get; init; }
    public bool IsChainReply { get; init; }

    public string ResolveEventType()
    {
        if (!string.IsNullOrWhiteSpace(EventType)) return EventType;
        string tag = (LogTag ?? "").ToLowerInvariant();
        if (tag.Contains("clapback", StringComparison.Ordinal) || tag.Contains("_b2", StringComparison.Ordinal) || IsChainReply)
            return "CLAPBACK";
        if (tag.Contains("kill_steal", StringComparison.Ordinal) || tag.Contains("ks_", StringComparison.Ordinal))
            return "KILL_STEAL";
        if (tag.Contains("shop", StringComparison.Ordinal))
            return "SHOP_DRAMA";
        if (tag.Contains("campfire", StringComparison.Ordinal) || tag.Contains("rest", StringComparison.Ordinal) || tag.Contains("smith", StringComparison.Ordinal) || tag.Contains("mend", StringComparison.Ordinal))
            return "CAMPFIRE_PRESSURE";
        if (tag.Contains("one_hp", StringComparison.Ordinal) || tag.Contains("clutch", StringComparison.Ordinal))
            return "CLUTCH";
        return "BLUNDER";
    }
}

/// <summary>
/// J7.3 + J7.4 — Bot-to-Bot 2-Beat Clapbacks, Synced Deadpan Double-Takes, Cross-Room Backseating
/// Drama (Card Draft, Shop, Campfire, Treasure, Kill-Steal Tax, Pre-Boss Huddle), and Per-Run
/// Relationship-aware tone selection.
///
/// Anti-cringe &amp; anti-spam contract:
///   - Completely OFF when <c>TrashTalkLevel == 0</c>, <c>!SpeechBubbles</c>, or <c>Entry.IsSmokeTest</c>.
///   - Strict global cooldown (min 12s between chemistry triggers).
///   - Strict max-1 pending delayed beat queue; auto-cancelled on room change or combat end.
///   - Zero per-frame reflection; all STS2 reads wrapped in defensive guards.
/// </summary>
public sealed class BotChemistryEngine
{
    public const ulong GlobalCooldownMs = 12_000UL;
    public const int ClapbackMinDelayMs = 1600;
    public const int ClapbackMaxDelayMs = 2400;
    public const ulong DoubleTakeBeatDelayMs = 500UL;
    public const float CatastrophicBlunderThreshold = 0.18f;
    public const int ShopDramaMinGold = 140;
    public const double CampfireSmithLowHpFrac = 0.38;
    public const int KillStealMaxHpLeft = 5;
    public const int KillStealMinHitDmg = 25;
    public const int GreedyPotionMinDmg = 25;
    private const ulong CombatScanIntervalMs = 300UL;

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

    private readonly struct PendingBeat
    {
        public ulong ReadyAtMs { get; init; }
        public int SpeakerSeat { get; init; }
        public int TargetSeat { get; init; }
        public string Message { get; init; }
        public bool IsRoast { get; init; }
        public ulong DurationMs { get; init; }
        public AbstractRoom? RoomRef { get; init; }
        public bool RequiresInCombat { get; init; }
        public string LogTag { get; init; }
    }

    private readonly struct EnemySoftener
    {
        public int Seat { get; init; }
        public int TotalDmg { get; init; }
    }

    private readonly Config _cfg;
    private readonly BotRelationshipTracker _rel;
    private readonly Random _rng = new Random();
    private readonly Dictionary<string, ShuffleBag> _bags = new Dictionary<string, ShuffleBag>();

    // Strict pacing & max-1 pending beat queue
    private ulong _lastChemistryMs;
    private bool _hasTriggered;
    private PendingBeat? _pendingBeat;

    // Per-run dedup state
    private readonly HashSet<int> _bossHuddleActFired = new HashSet<int>();

    // Per-room state
    private readonly Dictionary<int, int> _treasureVotesThisRoom = new Dictionary<int, int>();
    private readonly Dictionary<int, int> _restHpSnap = new Dictionary<int, int>();
    private readonly HashSet<int> _humanMendTrackedThisRoom = new HashSet<int>();

    // Per-combat incremental CombatHistory state
    private int _historyCursor;
    private CombatHistory? _historyRef;
    private ulong _lastCombatScanMs;
    private int _dmgBucketRound = -1;
    private CombatSide _dmgBucketSide = CombatSide.Player;
    private readonly Dictionary<int, int> _playerUnblockedDmgThisTurn = new Dictionary<int, int>();
    private readonly Dictionary<uint, EnemySoftener> _enemySofteners = new Dictionary<uint, EnemySoftener>();
    private readonly HashSet<int> _tookCombatDmg = new HashSet<int>();
    private readonly HashSet<int> _oneHpDoubleTakeFired = new HashSet<int>();
    private CardPlay? _lastAllyBlockCardPlay;
    private bool _killStealFiredThisCombat;
    private bool _blunderDoubleTakeFiredThisCombat;

    public BotChemistryEngine(Config cfg, BotRelationshipTracker relationships)
    {
        _cfg = cfg;
        _rel = relationships;
    }

    public BotRelationshipTracker Relationships => _rel;

    /// <summary>Completely OFF when BotChemistryEnabled == false, TrashTalkLevel == 0, SpeechBubbles == false, or during smoke tests.</summary>
    public bool IsEnabled => !Entry.IsSmokeTest && _cfg.SpeechBubbles && _cfg.TrashTalkLevel > 0 && _cfg.BotChemistryEnabled;

    public bool HasPendingBeat => _pendingBeat.HasValue;
    public int PendingBeatSpeakerSeat => _pendingBeat.HasValue ? _pendingBeat.Value.SpeakerSeat : -1;

    /// <summary>Resets all per-run, per-room, and per-combat chemistry state.</summary>
    public void ResetRun()
    {
        _pendingBeat = null;
        _hasTriggered = false;
        _lastChemistryMs = 0UL;
        _bossHuddleActFired.Clear();
        _rel.ResetRun();
        OnRoomChanged();
    }

    /// <summary>Cancels any pending beat and clears per-room &amp; per-combat trackers.</summary>
    public void OnRoomChanged()
    {
        _pendingBeat = null;
        _treasureVotesThisRoom.Clear();
        _restHpSnap.Clear();
        _humanMendTrackedThisRoom.Clear();
        _rel.OnRoomChanged();
        ResetCombat();
    }

    /// <summary>Cancels combat-scoped pending clapbacks and resets per-combat history cursors.</summary>
    public void ResetCombat()
    {
        if (_pendingBeat.HasValue && _pendingBeat.Value.RequiresInCombat)
        {
            _pendingBeat = null;
        }
        _historyCursor = 0;
        _historyRef = null;
        _lastCombatScanMs = 0UL;
        _dmgBucketRound = -1;
        _dmgBucketSide = CombatSide.Player;
        _playerUnblockedDmgThisTurn.Clear();
        _enemySofteners.Clear();
        _tookCombatDmg.Clear();
        _oneHpDoubleTakeFired.Clear();
        _lastAllyBlockCardPlay = null;
        _killStealFiredThisCombat = false;
        _blunderDoubleTakeFiredThisCombat = false;
        _rel.ResetCombat();
    }

    // =========================================================================
    //  PENDING 2ND-BEAT POLLER (AUTO-CANCELS ON ROOM / COMBAT CHANGE)
    // =========================================================================

    /// <summary>
    /// Polls the single-slot pending beat queue. Returns a <see cref="ChemistryBubble"/> once its delay
    /// has elapsed, or automatically cancels it if the room changed, combat ended, or the speaker died.
    /// </summary>
    public ChemistryBubble? PollPendingBeat(
        AiPartyRun party,
        RunState run,
        ulong nowMs,
        bool inCombat,
        string statusBanner,
        int yieldSpeakerSeat)
    {
        if (!_pendingBeat.HasValue) return null;

        try
        {
            PendingBeat beat = _pendingBeat.Value;
            if (!IsEnabled || party == null || run == null || run.IsGameOver)
            {
                _pendingBeat = null;
                return null;
            }
            if (!ReferenceEquals(run.CurrentRoom, beat.RoomRef))
            {
                _pendingBeat = null;
                return null;
            }
            if (beat.RequiresInCombat && !inCombat)
            {
                _pendingBeat = null;
                return null;
            }
            if (nowMs < beat.ReadyAtMs)
            {
                return null;
            }

            // Never clobber an active hold/yield bubble on screen
            if (!string.IsNullOrEmpty(statusBanner))
            {
                if (beat.SpeakerSeat == yieldSpeakerSeat && (nowMs - beat.ReadyAtMs) < 2000UL)
                {
                    return null;
                }
                _pendingBeat = null;
                return null;
            }

            _pendingBeat = null;

            int seat = beat.SpeakerSeat;
            if (seat < 0 || seat >= run.Players.Count || !party.IsAiSeat(seat) || !run.Players[seat].Creature.IsAlive)
            {
                return null;
            }

            _lastChemistryMs = nowMs;
            _hasTriggered = true;

            return new ChemistryBubble
            {
                SpeakerSeat = seat,
                TargetSeat = beat.TargetSeat,
                Message = beat.Message,
                IsRoast = beat.IsRoast,
                DurationMs = beat.DurationMs,
                LogTag = beat.LogTag,
                EventType = "CLAPBACK",
                IsChainReply = true,
            };
        }
        catch (Exception e)
        {
            _pendingBeat = null;
            Log.Warn($"[Chemistry] PollPendingBeat error: {e.Message}");
            return null;
        }
    }

    // =========================================================================
    //  1. RELATIONSHIP MEMORY HOOKS (ALWAYS ACTIVE, ZERO ALLOCATION)
    // =========================================================================

    /// <summary>Records SpireNet Δpwin blunders into per-run relationship memory.</summary>
    public void RecordPwinDelta(RunState run, int actingSeat, float pwinDelta)
    {
        try
        {
            if (run == null || actingSeat < 0 || actingSeat >= run.Players.Count) return;
            _rel.RecordBlunder(actingSeat, pwinDelta, run.Players.Count);
        }
        catch { }
    }

    /// <summary>Records an AI bot playing a buff/block card or potion targeting a teammate.</summary>
    public void RecordAllyCombatSupport(RunState run, int actorSeat, Creature? target, bool isPotion)
    {
        try
        {
            if (run == null || target == null || !target.IsPlayer) return;
            int targetSeat = ResolveSeatOfCreature(run.Players, target);
            if (targetSeat >= 0 && targetSeat != actorSeat)
            {
                _rel.RecordAllySupport(actorSeat, targetSeat, isPotion);
            }
        }
        catch { }
    }

    /// <summary>
    /// Chooses the best AI roaster for a blunder, biasing toward bots with a <see cref="RelationshipDynamic.Rivalry"/>
    /// against <paramref name="victimSeat"/> and letting <see cref="RelationshipDynamic.Bromance"/> allies hold back on mild slips.
    /// </summary>
    public int ChooseRelationshipAwareRoaster(
        AiPartyRun party,
        RunState run,
        int victimSeat,
        float drop,
        int preferredSeat,
        Func<string, bool> canSpeakForPers)
    {
        try
        {
            List<int> rivals = new List<int>(3);
            List<int> neutrals = new List<int>(3);
            List<int> bromance = new List<int>(3);

            foreach (int s in party.AiSeats)
            {
                if (s == victimSeat || s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
                string sp = party.GetSeatPersonality(s);
                if (!canSpeakForPers(sp)) continue;
                if (drop < BotPersonality.BlunderThreshold(sp, _cfg.TrashTalkLevel)) continue;

                RelationshipDynamic dyn = _rel.GetDynamic(s, victimSeat);
                if (dyn == RelationshipDynamic.Rivalry) rivals.Add(s);
                else if (dyn == RelationshipDynamic.Bromance) bromance.Add(s);
                else neutrals.Add(s);
            }

            if (rivals.Count > 0)
            {
                return _rel.PickMostOpinionatedSpeaker(rivals, victimSeat, preferRival: true);
            }
            if (neutrals.Count > 0)
            {
                if (preferredSeat >= 0 && neutrals.Contains(preferredSeat)) return preferredSeat;
                return neutrals[0];
            }
            if (bromance.Count > 0 && drop >= 0.11f)
            {
                return bromance[0];
            }
        }
        catch { }
        return -1;
    }

    // =========================================================================
    //  2. SYNCED DEADPAN DOUBLE-TAKE (CATASTROPHIC BLUNDER & 1 HP SURVIVAL)
    // =========================================================================

    /// <summary>
    /// On catastrophic blunders (<c>dpwin &lt;= -0.18</c>), fires a tight 2-bot deadpan double-take:
    /// Bot A: <c>"..."</c> -> 0.5s later Bot B: <c>"bro"</c> / <c>"interesting."</c> (relationship-aware).
    /// </summary>
    public ChemistryBubble? TryCatastrophicBlunderDoubleTake(
        AiPartyRun party,
        RunState run,
        int victimSeat,
        float pwinDelta,
        ulong nowMs)
    {
        if (!IsEnabled || party == null || run == null || run.IsGameOver) return null;
        if (pwinDelta > -CatastrophicBlunderThreshold || _blunderDoubleTakeFiredThisCombat) return null;
        if (!CanStartExchange(nowMs)) return null;

        try
        {
            if (!TryPickDoubleTakePair(party, run, victimSeat, out int botA, out int botB))
            {
                return null;
            }

            _blunderDoubleTakeFiredThisCombat = true;
            ClaimCooldown(nowMs);

            string beat1 = Pick("dt_lead", DeadpanLead);
            string beat2;
            bool beat2IsRoast = true;

            if (botB == victimSeat)
            {
                beat2 = Pick("dt_victim_blunder", DeadpanVictimBlunder);
                beat2IsRoast = false;
            }
            else
            {
                RelationshipDynamic dyn = _rel.GetDynamic(botB, victimSeat);
                string persB = party.GetSeatPersonality(botB);
                if (dyn == RelationshipDynamic.Bromance || persB == BotPersonality.HypeMan)
                {
                    beat2 = Pick("dt_blunder_bro", DeadpanBlunderBromance);
                    beat2IsRoast = false;
                }
                else if (persB == BotPersonality.Stoic)
                {
                    beat2 = Pick("dt_blunder_stoic", DeadpanBlunderStoic);
                }
                else
                {
                    beat2 = Pick("dt_blunder_dry", DeadpanBlunderDry);
                }
            }

            QueuePendingBeat(
                readyAtMs: nowMs + DoubleTakeBeatDelayMs,
                speakerSeat: botB,
                message: beat2,
                isRoast: beat2IsRoast,
                durationMs: 4400UL,
                roomRef: run.CurrentRoom,
                requiresInCombat: true,
                logTag: $"double_take_blunder_b2(S{botB} on S{victimSeat}, dpwin={pwinDelta * 100f:0.0}%)");

            return new ChemistryBubble
            {
                SpeakerSeat = botA,
                Message = beat1,
                IsRoast = false,
                DurationMs = 3600UL,
                LogTag = $"double_take_blunder_b1(S{botA} -> S{botB}, dpwin={pwinDelta * 100f:0.0}%)",
            };
        }
        catch (Exception e)
        {
            Log.Warn($"[Chemistry] TryCatastrophicBlunderDoubleTake error: {e.Message}");
            return null;
        }
    }

    // =========================================================================
    //  3. DELAYED BOT-ON-BOT BLUNDER CLAPBACKS (1.6 - 2.4s)
    // =========================================================================

    /// <summary>
    /// Called immediately after Bot B roasts Bot A in combat. Optionally queues a natural
    /// 1.6–2.4s delayed personality- &amp; relationship-aware clapback from Bot A.
    /// </summary>
    public void TryQueueBotBlunderClapback(
        AiPartyRun party,
        RunState run,
        int roasterSeat,
        int victimSeat,
        int dropPct,
        ulong nowMs)
    {
        if (!IsEnabled || _pendingBeat.HasValue || party == null || run == null || run.IsGameOver) return;
        if (_cfg.EffectiveBotInsanityLevel <= 1) return;
        if (victimSeat < 0 || victimSeat >= run.Players.Count || victimSeat == roasterSeat) return;
        if (!party.IsAiSeat(victimSeat) || !run.Players[victimSeat].Creature.IsAlive) return;

        try
        {
            int insanity = _cfg.EffectiveBotInsanityLevel;
            RelationshipDynamic dyn = _rel.GetDynamic(victimSeat, roasterSeat);
            double chance = insanity >= 5
                ? 0.98
                : (insanity >= 4
                    ? 0.92
                    : (dyn == RelationshipDynamic.Rivalry
                        ? 0.90
                        : (_cfg.TrashTalkLevel >= 2 ? 0.80 : 0.65)));
            if (_rng.NextDouble() > chance) return;

            string victimPers = party.GetSeatPersonality(victimSeat);
            string line = BuildCombatClapbackLine(run, roasterSeat, victimSeat, victimPers, dyn, out bool isRoast);
            if (string.IsNullOrWhiteSpace(line)) return;

            // Anchor chemistry cooldown so another chemistry trigger doesn't immediately stack on this exchange
            ClaimCooldown(nowMs);
            ulong delayMs = NextClapbackDelayMs();
            QueuePendingBeat(
                readyAtMs: nowMs + delayMs,
                speakerSeat: victimSeat,
                message: line,
                isRoast: isRoast,
                durationMs: 4800UL,
                roomRef: run.CurrentRoom,
                requiresInCombat: true,
                logTag: $"clapback_blunder(S{victimSeat}[{victimPers},{dyn}] -> S{roasterSeat}, -pwin={dropPct}%, +{delayMs}ms)",
                targetSeat: roasterSeat);
        }
        catch (Exception e)
        {
            Log.Warn($"[Chemistry] TryQueueBotBlunderClapback error: {e.Message}");
        }
    }

    // =========================================================================
    //  4. COMBAT OBSERVER (KILL-STEAL TAX, 1 HP DOUBLE-TAKE, ALLY SUPPORT)
    // =========================================================================

    /// <summary>
    /// Incrementally scans <see cref="CombatManager.Instance.History"/> (zero reflection, throttled 300ms)
    /// to update relationship memory (ally buffs/potions, greedy potions, kill-steals) and emit
    /// Kill-Steal Tax or 1 HP Synced Deadpan Double-Takes.
    /// </summary>
    public ChemistryBubble? ObserveCombat(
        AiPartyRun party,
        RunState run,
        CombatState cs,
        ulong nowMs,
        bool allowEmit)
    {
        if (party == null || run == null || cs == null || run.IsGameOver) return null;
        if (_lastCombatScanMs > 0UL && nowMs >= _lastCombatScanMs && (nowMs - _lastCombatScanMs) < CombatScanIntervalMs)
        {
            return null;
        }
        _lastCombatScanMs = nowMs;

        try
        {
            ChemistryBubble? killSteal = DrainCombatHistory(party, run, nowMs, allowEmit, inCombat: true);
            if (killSteal.HasValue) return killSteal;

            if (allowEmit && IsEnabled && cs.CurrentSide == CombatSide.Player)
            {
                ChemistryBubble? oneHp = TryCheckOneHpDoubleTake(party, run, nowMs, isCombatEnd: false);
                if (oneHp.HasValue) return oneHp;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Chemistry] ObserveCombat error: {e.Message}");
        }
        return null;
    }

    /// <summary>
    /// Finalizes combat chemistry on victory: drains tail history, credits clutch-fight bromance,
    /// checks 1 HP combat-end double-take, and cancels any stale combat-only pending clapbacks.
    /// </summary>
    public ChemistryBubble? OnCombatEnded(
        AiPartyRun party,
        RunState run,
        bool wasClose,
        ulong nowMs,
        bool allowEmit)
    {
        ChemistryBubble? emitted = null;
        try
        {
            if (party != null && run != null && !run.IsGameOver)
            {
                emitted = DrainCombatHistory(party, run, nowMs, allowEmit, inCombat: false);

                if (wasClose)
                {
                    List<int> aliveSeats = new List<int>(run.Players.Count);
                    for (int s = 0; s < run.Players.Count; s++)
                    {
                        if (run.Players[s].Creature.IsAlive) aliveSeats.Add(s);
                    }
                    _rel.RecordClutchFightTogether(aliveSeats);
                }

                if (!emitted.HasValue && allowEmit && IsEnabled)
                {
                    emitted = TryCheckOneHpDoubleTake(party, run, nowMs, isCombatEnd: true);
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Chemistry] OnCombatEnded error: {e.Message}");
        }
        finally
        {
            // Cancel any pending clapback tied strictly to active combat; preserve a brand-new combat-end Beat 2 (RequiresInCombat=false)
            ResetCombat();
        }
        return emitted;
    }

    private ChemistryBubble? DrainCombatHistory(
        AiPartyRun party,
        RunState run,
        ulong nowMs,
        bool allowEmit,
        bool inCombat)
    {
        CombatManager? cm = CombatManager.Instance;
        CombatHistory? history = cm?.History;
        List<CombatHistoryEntry>? entries = history?._entries;
        if (history == null || entries == null) return null;

        int total = entries.Count;
        if (!ReferenceEquals(_historyRef, history) || total < _historyCursor)
        {
            _historyRef = history;
            _historyCursor = 0;
            _lastAllyBlockCardPlay = null;
        }
        if (_historyCursor >= total) return null;

        IReadOnlyList<Player> players = run.Players;
        int playerCount = players.Count;

        int ksKiller = -1;
        int ksSoftener = -1;
        int ksHpLeft = 0;
        int ksRawHit = 0;

        for (int i = _historyCursor; i < total; i++)
        {
            CombatHistoryEntry? entry = entries[i];
            if (entry == null) continue;

            if (entry is CardPlayFinishedEntry cpf)
            {
                CardPlay? cp = cpf.CardPlay;
                if (cp == null || !cp.IsFirstInSeries || cp.Player == null) continue;
                int actorSeat = ResolveSeatOfPlayer(players, cp.Player);
                if (actorSeat < 0 || party.IsAiSeat(actorSeat)) continue; // AI ally plays already recorded on dispatch
                if (cp.Target != null && cp.Target.IsPlayer && !ReferenceEquals(cp.Target, cp.Player.Creature))
                {
                    int targetSeat = ResolveSeatOfCreature(players, cp.Target);
                    if (targetSeat >= 0 && targetSeat != actorSeat)
                    {
                        _rel.RecordAllySupport(actorSeat, targetSeat, isPotion: false);
                    }
                }
            }
            else if (entry is PotionUsedEntry pue)
            {
                int actorSeat = ResolveSeatOfCreature(players, pue.Actor);
                if (actorSeat < 0 || party.IsAiSeat(actorSeat)) continue; // AI potions already recorded on dispatch
                if (pue.Target != null && pue.Target.IsPlayer && !ReferenceEquals(pue.Target, pue.Actor))
                {
                    int targetSeat = ResolveSeatOfCreature(players, pue.Target);
                    if (targetSeat >= 0 && targetSeat != actorSeat)
                    {
                        _rel.RecordAllySupport(actorSeat, targetSeat, isPotion: true);
                    }
                }
            }
            else if (entry is BlockGainedEntry bge)
            {
                // Credit AoE / untargeted party-shield cards to giver->receiver relationship
                CardPlay? cp = bge.CardPlay;
                if (cp != null && cp.Player != null && bge.Amount > 0
                    && bge.Receiver != null && bge.Receiver.IsPlayer
                    && !ReferenceEquals(bge.Receiver, cp.Player.Creature)
                    && cp.Target == null
                    && !ReferenceEquals(cp, _lastAllyBlockCardPlay))
                {
                    _lastAllyBlockCardPlay = cp;
                    int giver = ResolveSeatOfPlayer(players, cp.Player);
                    int recv = ResolveSeatOfCreature(players, bge.Receiver);
                    if (giver >= 0 && recv >= 0 && giver != recv)
                    {
                        _rel.RecordAllySupport(giver, recv, isPotion: false);
                    }
                }
            }
            else if (entry is DamageReceivedEntry dmg)
            {
                Creature? recv = dmg.Receiver;
                if (recv == null || dmg.Result == null) continue;

                int round = dmg.RoundNumber;
                CombatSide side = dmg.CurrentSide;
                if (round != _dmgBucketRound || side != _dmgBucketSide)
                {
                    _dmgBucketRound = round;
                    _dmgBucketSide = side;
                    _playerUnblockedDmgThisTurn.Clear();
                }

                if (recv.IsPlayer)
                {
                    int unblocked = Math.Max(0, dmg.Result.UnblockedDamage);
                    if (unblocked <= 0) continue;
                    int seat = ResolveSeatOfCreature(players, recv);
                    if (seat < 0) continue;

                    _tookCombatDmg.Add(seat);
                    int turnDmg = (_playerUnblockedDmgThisTurn.TryGetValue(seat, out int prev) ? prev : 0) + unblocked;
                    _playerUnblockedDmgThisTurn[seat] = turnDmg;

                    if (turnDmg >= GreedyPotionMinDmg && HasHeldDefensivePotion(players[seat]))
                    {
                        _rel.RecordGreedyPotionDamage(seat, playerCount);
                    }
                }
                else
                {
                    int dealerSeat = ResolveDealerSeat(players, dmg.Dealer, dmg.CardSource);
                    if (dealerSeat < 0) continue;

                    int unblocked = Math.Max(0, dmg.Result.UnblockedDamage);
                    int overkill = Math.Max(0, dmg.Result.OverkillDamage);
                    int rawHit = Math.Max(0, dmg.Result.TotalDamage) + overkill;
                    if (rawHit <= 0) continue;

                    uint enemyKey = recv.CombatId ?? unchecked((uint)recv.GetHashCode());
                    bool isLethalHit = overkill > 0 || (!recv.IsAlive && unblocked > 0);

                    if (isLethalHit)
                    {
                        if (_enemySofteners.TryGetValue(enemyKey, out EnemySoftener soft)
                            && soft.Seat >= 0
                            && soft.Seat != dealerSeat
                            && soft.TotalDmg >= 6
                            && party.IsAiSeat(dealerSeat)
                            && unblocked > 0
                            && unblocked < KillStealMaxHpLeft
                            && rawHit >= KillStealMinHitDmg)
                        {
                            _rel.RecordKillSteal(dealerSeat, soft.Seat);
                            if (ksKiller < 0)
                            {
                                ksKiller = dealerSeat;
                                ksSoftener = soft.Seat;
                                ksHpLeft = unblocked;
                                ksRawHit = rawHit;
                            }
                        }
                        _enemySofteners.Remove(enemyKey);
                    }
                    else if (unblocked > 0)
                    {
                        int prevDmg = (_enemySofteners.TryGetValue(enemyKey, out EnemySoftener prevSoft) && prevSoft.Seat == dealerSeat)
                            ? prevSoft.TotalDmg
                            : 0;
                        _enemySofteners[enemyKey] = new EnemySoftener
                        {
                            Seat = dealerSeat,
                            TotalDmg = prevDmg + unblocked,
                        };
                    }
                }
            }
        }

        _historyCursor = total;

        if (ksKiller >= 0 && allowEmit && IsEnabled && !_killStealFiredThisCombat && CanStartExchange(nowMs))
        {
            return BuildKillStealTax(party, run, ksKiller, ksSoftener, ksHpLeft, ksRawHit, nowMs, inCombat);
        }

        return null;
    }

    private ChemistryBubble? BuildKillStealTax(
        AiPartyRun party,
        RunState run,
        int killerSeat,
        int softenerSeat,
        int hpLeft,
        int rawHit,
        ulong nowMs,
        bool inCombat)
    {
        int commenterSeat = (softenerSeat >= 0 && softenerSeat < run.Players.Count
            && party.IsAiSeat(softenerSeat) && run.Players[softenerSeat].Creature.IsAlive)
            ? softenerSeat
            : PickOtherAliveAiSeat(party, run, killerSeat, preferRival: true);
        if (commenterSeat < 0 || commenterSeat == killerSeat) return null;

        _killStealFiredThisCombat = true;
        ClaimCooldown(nowMs);

        string commenterPers = party.GetSeatPersonality(commenterSeat);
        RelationshipDynamic dyn = _rel.GetDynamic(commenterSeat, killerSeat);
        bool isRoast = dyn != RelationshipDynamic.Bromance && commenterPers != BotPersonality.HypeMan;

        string raw = commenterPers switch
        {
            BotPersonality.Stoic => Pick("ks_stoic", KillStealStoic),
            BotPersonality.HypeMan => Pick("ks_hype", KillStealHype),
            _ when dyn == RelationshipDynamic.Bromance => Pick("ks_bro", KillStealBromance),
            _ => Pick("ks_dry", KillStealDry),
        };
        string line = raw
            .Replace("{hp}", hpLeft.ToString())
            .Replace("{dmg}", rawHit.ToString());

        // Optional 2-beat clapback from the kill-stealer
        if (party.IsAiSeat(killerSeat) && run.Players[killerSeat].Creature.IsAlive && _rng.NextDouble() <= 0.72)
        {
            string killerPers = party.GetSeatPersonality(killerSeat);
            string reply = (killerPers == BotPersonality.Stoic
                ? Pick("ks_rep_stoic", KillStealReplyStoic)
                : Pick("ks_rep_dry", KillStealReplyDry))
                .Replace("{hp}", hpLeft.ToString());
            ulong delayMs = NextClapbackDelayMs();
            QueuePendingBeat(
                readyAtMs: nowMs + delayMs,
                speakerSeat: killerSeat,
                message: reply,
                isRoast: false,
                durationMs: 4400UL,
                roomRef: run.CurrentRoom,
                requiresInCombat: inCombat,
                logTag: $"kill_steal_clapback(S{killerSeat} -> S{commenterSeat}, +{delayMs}ms)");
        }

        return new ChemistryBubble
        {
            SpeakerSeat = commenterSeat,
            Message = line,
            IsRoast = isRoast,
            DurationMs = 4600UL,
            LogTag = $"kill_steal_tax(S{commenterSeat} -> S{killerSeat}, hpLeft={hpLeft}, dmg={rawHit})",
        };
    }

    private ChemistryBubble? TryCheckOneHpDoubleTake(AiPartyRun party, RunState run, ulong nowMs, bool isCombatEnd)
    {
        if (!CanStartExchange(nowMs)) return null;

        int clutchSeat = -1;
        for (int s = 0; s < run.Players.Count; s++)
        {
            if (_oneHpDoubleTakeFired.Contains(s)) continue;
            Creature cr = run.Players[s].Creature;
            if (!cr.IsAlive || cr.CurrentHp != 1) continue;
            if (!isCombatEnd && !_tookCombatDmg.Contains(s)) continue;
            clutchSeat = s;
            break;
        }
        if (clutchSeat < 0) return null;
        if (!TryPickDoubleTakePair(party, run, clutchSeat, out int botA, out int botB)) return null;

        _oneHpDoubleTakeFired.Add(clutchSeat);
        ClaimCooldown(nowMs);

        string beat1 = Pick("dt_lead", DeadpanLead);
        string beat2 = botB == clutchSeat
            ? Pick("dt_1hp_self", DeadpanOneHpSelf)
            : Pick("dt_1hp_ally", DeadpanOneHpAlly);

        QueuePendingBeat(
            readyAtMs: nowMs + DoubleTakeBeatDelayMs,
            speakerSeat: botB,
            message: beat2,
            isRoast: false,
            durationMs: 4400UL,
            roomRef: run.CurrentRoom,
            requiresInCombat: !isCombatEnd,
            logTag: $"double_take_1hp_b2(S{botB} on S{clutchSeat})");

        return new ChemistryBubble
        {
            SpeakerSeat = botA,
            Message = beat1,
            IsRoast = false,
            DurationMs = 3600UL,
            LogTag = $"double_take_1hp_b1(S{botA} -> S{botB}, 1hp=S{clutchSeat})",
        };
    }

    // =========================================================================
    //  5. CROSS-ROOM BACKSEATING: CARD DRAFT, SHOP, CAMPFIRE, TREASURE, PRE-BOSS
    // =========================================================================

    /// <summary>
    /// Triggered when an AI bot drafts a Rare/spicy card or skips a Rare card reward.
    /// Another AI bot briefly comments on that exact card, with an optional 2-beat defense.
    /// </summary>
    public ChemistryBubble? OnBotCardDrafted(
        AiPartyRun party,
        RunState run,
        int drafterSeat,
        CardModel? pickedCard,
        IReadOnlyList<CardCreationResult>? offeredCards,
        ulong nowMs)
    {
        if (!IsEnabled || party == null || run == null || run.IsGameOver) return null;
        if (!CanStartExchange(nowMs)) return null;

        try
        {
            bool skippedRare = false;
            string? rareSkippedTitle = null;
            bool isRarePick = pickedCard != null && pickedCard.Rarity == CardRarity.Rare;
            bool isSpicyUncommon = pickedCard != null
                && pickedCard.Rarity == CardRarity.Uncommon
                && (pickedCard.Type == CardType.Power || pickedCard.Type == CardType.Attack);

            if (pickedCard == null && offeredCards != null)
            {
                for (int i = 0; i < offeredCards.Count; i++)
                {
                    CardModel c = offeredCards[i].Card;
                    if (c != null && c.Rarity == CardRarity.Rare)
                    {
                        skippedRare = true;
                        rareSkippedTitle = CleanCardTitle(c.Title, c.Id?.Entry ?? "");
                        break;
                    }
                }
            }

            double triggerChance;
            if (isRarePick) triggerChance = 0.85;
            else if (skippedRare) triggerChance = 0.72;
            else if (isSpicyUncommon) triggerChance = _cfg.TrashTalkLevel >= 2 ? 0.40 : 0.25;
            else return null;

            if (_rng.NextDouble() > triggerChance) return null;

            int commenterSeat = PickOtherAliveAiSeat(party, run, drafterSeat, preferRival: skippedRare);
            if (commenterSeat < 0) return null;

            int floor = Math.Max(1, run.TotalFloor);
            string cardName = skippedRare
                ? (rareSkippedTitle ?? "that rare")
                : CleanCardTitle(pickedCard!.Title, pickedCard.Id?.Entry ?? "");
            string cardLower = cardName.ToLowerInvariant();
            string commenterPers = party.GetSeatPersonality(commenterSeat);
            RelationshipDynamic dyn = _rel.GetDynamic(commenterSeat, drafterSeat);

            string raw;
            bool isRoast;
            if (skippedRare)
            {
                isRoast = dyn != RelationshipDynamic.Bromance && commenterPers != BotPersonality.HypeMan;
                raw = commenterPers == BotPersonality.Stoic
                    ? Pick("draft_skip_stoic", DraftSkipRareStoic)
                    : Pick("draft_skip_dry", DraftSkipRareDry);
            }
            else if (dyn == RelationshipDynamic.Bromance || commenterPers == BotPersonality.HypeMan)
            {
                isRoast = false;
                raw = isRarePick
                    ? Pick("draft_rare_bro", DraftRareBromance)
                    : Pick("draft_pick_bro", DraftPickBromance);
            }
            else if (commenterPers == BotPersonality.Stoic)
            {
                isRoast = false;
                raw = Pick("draft_stoic", DraftStoic);
            }
            else if (dyn == RelationshipDynamic.Rivalry || commenterPers == BotPersonality.Tryhard || commenterPers == BotPersonality.Gremlin)
            {
                isRoast = true;
                raw = isRarePick
                    ? Pick("draft_rare_needle", DraftRareNeedle)
                    : Pick("draft_pick_needle", DraftPickNeedle);
            }
            else
            {
                isRoast = false;
                raw = isRarePick
                    ? Pick("draft_rare_neutral", DraftRareNeutral)
                    : Pick("draft_pick_neutral", DraftPickNeutral);
            }

            string line = raw
                .Replace("{card}", cardLower)
                .Replace("{Card}", cardName)
                .Replace("{floor}", floor.ToString());

            ClaimCooldown(nowMs);

            // Optional 2-beat defense from the drafter
            if (party.IsAiSeat(drafterSeat) && run.Players[drafterSeat].Creature.IsAlive
                && (isRoast || isRarePick) && _rng.NextDouble() <= 0.62)
            {
                string drafterPers = party.GetSeatPersonality(drafterSeat);
                string reply = PickDraftDefense(drafterPers, skippedRare, run.CurrentActIndex + 1);
                ulong delayMs = NextClapbackDelayMs();
                QueuePendingBeat(
                    readyAtMs: nowMs + delayMs,
                    speakerSeat: drafterSeat,
                    message: reply,
                    isRoast: false,
                    durationMs: 4400UL,
                    roomRef: run.CurrentRoom,
                    requiresInCombat: false,
                    logTag: $"draft_defense(S{drafterSeat} -> S{commenterSeat}, card='{cardName}', +{delayMs}ms)");
            }

            return new ChemistryBubble
            {
                SpeakerSeat = commenterSeat,
                Message = line,
                IsRoast = isRoast,
                DurationMs = 4800UL,
                LogTag = $"draft_backseat(S{commenterSeat} -> S{drafterSeat}, card='{cardName}', skipRare={skippedRare})",
            };
        }
        catch (Exception e)
        {
            Log.Warn($"[Chemistry] OnBotCardDrafted error: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Triggered when an AI bot drops &gt;= 140g on a single shop item/relic/card/removal.
    /// Another bot reacts with the real gold number + optional 2-beat defense.
    /// </summary>
    public ChemistryBubble? OnBotShopPurchase(
        AiPartyRun party,
        RunState run,
        int buyerSeat,
        string itemName,
        int goldSpent,
        int goldAfter,
        ulong nowMs)
    {
        if (!IsEnabled || party == null || run == null || run.IsGameOver) return null;
        if (goldSpent < ShopDramaMinGold) return null;
        if (!CanStartExchange(nowMs)) return null;

        try
        {
            int commenterSeat = PickOtherAliveAiSeat(party, run, buyerSeat, preferRival: true);
            if (commenterSeat < 0) return null;

            string cleanItem = CleanShopItemName(itemName);
            string commenterPers = party.GetSeatPersonality(commenterSeat);
            RelationshipDynamic dyn = _rel.GetDynamic(commenterSeat, buyerSeat);

            bool isRoast;
            string raw;
            if (dyn == RelationshipDynamic.Bromance || commenterPers == BotPersonality.HypeMan)
            {
                isRoast = false;
                raw = Pick("shop_bro", ShopBromance);
            }
            else if (commenterPers == BotPersonality.Stoic)
            {
                isRoast = false;
                raw = Pick("shop_stoic", ShopStoic);
            }
            else
            {
                isRoast = true;
                raw = Pick("shop_dry", ShopNeedle);
            }

            string line = raw
                .Replace("{gold}", goldSpent.ToString())
                .Replace("{item}", cleanItem);

            ClaimCooldown(nowMs);

            if (party.IsAiSeat(buyerSeat) && run.Players[buyerSeat].Creature.IsAlive && _rng.NextDouble() <= 0.65)
            {
                string buyerPers = party.GetSeatPersonality(buyerSeat);
                string reply = PickShopDefense(buyerPers, Math.Max(0, goldAfter));
                ulong delayMs = NextClapbackDelayMs();
                QueuePendingBeat(
                    readyAtMs: nowMs + delayMs,
                    speakerSeat: buyerSeat,
                    message: reply,
                    isRoast: false,
                    durationMs: 4400UL,
                    roomRef: run.CurrentRoom,
                    requiresInCombat: false,
                    logTag: $"shop_clapback(S{buyerSeat} -> S{commenterSeat}, {goldSpent}g, +{delayMs}ms)");
            }

            return new ChemistryBubble
            {
                SpeakerSeat = commenterSeat,
                Message = line,
                IsRoast = isRoast,
                DurationMs = 4800UL,
                LogTag = $"shop_drama(S{commenterSeat} -> S{buyerSeat}, {goldSpent}g '{cleanItem}')",
            };
        }
        catch (Exception e)
        {
            Log.Warn($"[Chemistry] OnBotShopPurchase error: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Lightweight RestSiteRoom observer that credits human campfire Mends into per-run
    /// relationship memory (zero Harmony hooks, zero reflection).
    /// </summary>
    public void ObserveRestSite(AiPartyRun party, RunManager rm, RunState run)
    {
        if (party == null || rm == null || run == null) return;

        try
        {
            IReadOnlyList<Player> players = run.Players;
            if (_restHpSnap.Count == 0)
            {
                for (int s = 0; s < players.Count; s++)
                {
                    _restHpSnap[s] = players[s].Creature.CurrentHp;
                }
            }

            RestSiteSynchronizer? sync = rm.RestSiteSynchronizer;
            if (sync == null) return;

            foreach (int hs in party.HumanSeats)
            {
                if (hs < 0 || hs >= players.Count || _humanMendTrackedThisRoom.Contains(hs)) continue;
                Player hp = players[hs];
                int? chosenIdx = sync.GetChosenOptionIndex(hp.NetId);
                if (!chosenIdx.HasValue || chosenIdx.Value < 0) continue;

                IReadOnlyList<RestSiteOption>? opts = sync.GetOptionsForPlayer(hp);
                if (opts == null || chosenIdx.Value >= opts.Count || opts[chosenIdx.Value] is not MendRestSiteOption) continue;

                // Find which ally's HP jumped (or lowest-HP hurt ally if heal hasn't applied yet)
                int healedSeat = -1;
                int bestGain = 0;
                for (int s = 0; s < players.Count; s++)
                {
                    if (s == hs) continue;
                    int prev = _restHpSnap.TryGetValue(s, out int p) ? p : players[s].Creature.CurrentHp;
                    int gain = players[s].Creature.CurrentHp - prev;
                    if (gain > bestGain)
                    {
                        bestGain = gain;
                        healedSeat = s;
                    }
                }
                if (healedSeat < 0)
                {
                    double lowestFrac = 0.99;
                    for (int s = 0; s < players.Count; s++)
                    {
                        if (s == hs) continue;
                        Creature cr = players[s].Creature;
                        if (!cr.IsAlive || cr.MaxHp <= 0) continue;
                        double f = (double)cr.CurrentHp / cr.MaxHp;
                        if (f < lowestFrac)
                        {
                            lowestFrac = f;
                            healedSeat = s;
                        }
                    }
                }
                if (healedSeat >= 0)
                {
                    _humanMendTrackedThisRoom.Add(hs);
                    _rel.RecordMend(hs, healedSeat);
                }
            }

            for (int s = 0; s < players.Count; s++)
            {
                _restHpSnap[s] = players[s].Creature.CurrentHp;
            }
        }
        catch { }
    }

    /// <summary>
    /// Triggered when an AI bot acts at a Campfire: records Mends in relationship memory,
    /// and fires Campfire Peer Pressure when a bot at &lt;= 38% HP chooses Smith instead of Rest/Mend.
    /// </summary>
    public ChemistryBubble? OnBotCampfireChoice(
        AiPartyRun party,
        RunState run,
        int actorSeat,
        RestSiteOption option,
        Player? mendTarget,
        ulong nowMs)
    {
        if (party == null || run == null || run.IsGameOver) return null;

        try
        {
            if (mendTarget != null)
            {
                int targetSeat = party.SeatOf(mendTarget);
                if (targetSeat >= 0 && targetSeat != actorSeat)
                {
                    _rel.RecordMend(actorSeat, targetSeat);
                }
                return null;
            }

            if (!IsEnabled || option == null || !CanStartExchange(nowMs)) return null;
            if (actorSeat < 0 || actorSeat >= run.Players.Count) return null;

            string optId = option.OptionId ?? "";
            if (!optId.Contains("SMITH", StringComparison.OrdinalIgnoreCase)) return null;

            Creature cr = run.Players[actorSeat].Creature;
            if (!cr.IsAlive || cr.MaxHp <= 0) return null;
            double hpFrac = (double)cr.CurrentHp / cr.MaxHp;
            if (hpFrac > CampfireSmithLowHpFrac) return null;

            int commenterSeat = PickOtherAliveAiSeat(party, run, actorSeat, preferRival: true);
            if (commenterSeat < 0) return null;

            string commenterPers = party.GetSeatPersonality(commenterSeat);
            RelationshipDynamic dyn = _rel.GetDynamic(commenterSeat, actorSeat);

            bool isRoast;
            string raw;
            if (dyn == RelationshipDynamic.Bromance || commenterPers == BotPersonality.HypeMan)
            {
                isRoast = false;
                raw = Pick("camp_bro", CampfireSmithBromance);
            }
            else if (commenterPers == BotPersonality.Stoic)
            {
                isRoast = false;
                raw = Pick("camp_stoic", CampfireSmithStoic);
            }
            else
            {
                isRoast = true;
                raw = Pick("camp_dry", CampfireSmithNeedle);
            }

            string line = raw
                .Replace("{hp}", cr.CurrentHp.ToString())
                .Replace("{maxHp}", cr.MaxHp.ToString());

            ClaimCooldown(nowMs);

            if (party.IsAiSeat(actorSeat) && _rng.NextDouble() <= 0.85)
            {
                string actorPers = party.GetSeatPersonality(actorSeat);
                string reply = PickCampfireDefense(actorPers);
                ulong delayMs = NextClapbackDelayMs();
                QueuePendingBeat(
                    readyAtMs: nowMs + delayMs,
                    speakerSeat: actorSeat,
                    message: reply,
                    isRoast: false,
                    durationMs: 4600UL,
                    roomRef: run.CurrentRoom,
                    requiresInCombat: false,
                    logTag: $"campfire_clapback(S{actorSeat} -> S{commenterSeat}, hp={cr.CurrentHp}, +{delayMs}ms)");
            }

            return new ChemistryBubble
            {
                SpeakerSeat = commenterSeat,
                Message = line,
                IsRoast = isRoast,
                DurationMs = 4800UL,
                LogTag = $"campfire_smith_shade(S{commenterSeat} -> S{actorSeat}, hp={cr.CurrentHp}/{cr.MaxHp})",
            };
        }
        catch (Exception e)
        {
            Log.Warn($"[Chemistry] OnBotCampfireChoice error: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Triggered when an AI bot votes on a Treasure Room relic. Detects both direct same-relic
    /// vote clashes and petty commentary when another bot snags a relic first.
    /// </summary>
    public ChemistryBubble? OnBotTreasureRelicVote(
        AiPartyRun party,
        RunState run,
        int voterSeat,
        int relicIndex,
        IReadOnlyList<RelicModel> relics,
        ulong nowMs)
    {
        if (party == null || run == null || relics == null || run.IsGameOver) return null;
        if (relicIndex < 0 || relicIndex >= relics.Count) return null;

        try
        {
            // Check for direct clash (another seat voted for the exact same relic index)
            int clashSeat = -1;
            int prevAiSeat = -1;
            int prevAiRelicIdx = -1;
            foreach (var kv in _treasureVotesThisRoom)
            {
                if (kv.Key == voterSeat) continue;
                if (kv.Value == relicIndex)
                {
                    clashSeat = kv.Key;
                    break;
                }
                if (party.IsAiSeat(kv.Key) && prevAiSeat < 0)
                {
                    prevAiSeat = kv.Key;
                    prevAiRelicIdx = kv.Value;
                }
            }

            _treasureVotesThisRoom[voterSeat] = relicIndex;

            if (clashSeat >= 0)
            {
                _rel.RecordTreasureClash(voterSeat, clashSeat, penalty: -2);
            }

            if (!IsEnabled || !CanStartExchange(nowMs)) return null;

            if (clashSeat >= 0)
            {
                int speakerSeat = party.IsAiSeat(clashSeat) && run.Players[clashSeat].Creature.IsAlive
                    ? clashSeat
                    : voterSeat;
                int otherSeat = speakerSeat == voterSeat ? clashSeat : voterSeat;
                string relicName = CleanRelicTitle(relics[relicIndex]);

                string spPers = party.GetSeatPersonality(speakerSeat);
                string raw = spPers == BotPersonality.Stoic
                    ? Pick("tr_clash_stoic", TreasureClashStoic)
                    : Pick("tr_clash_dry", TreasureClashDry);
                string line = raw.Replace("{relic}", relicName.ToLowerInvariant());

                ClaimCooldown(nowMs);

                if (party.IsAiSeat(otherSeat) && run.Players[otherSeat].Creature.IsAlive && _rng.NextDouble() <= 0.78)
                {
                    string reply = Pick("tr_clash_reply", TreasureClashReply);
                    ulong delayMs = NextClapbackDelayMs();
                    QueuePendingBeat(
                        readyAtMs: nowMs + delayMs,
                        speakerSeat: otherSeat,
                        message: reply,
                        isRoast: false,
                        durationMs: 4400UL,
                        roomRef: run.CurrentRoom,
                        requiresInCombat: false,
                        logTag: $"treasure_clash_clapback(S{otherSeat} -> S{speakerSeat}, +{delayMs}ms)");
                }

                return new ChemistryBubble
                {
                    SpeakerSeat = speakerSeat,
                    Message = line,
                    IsRoast = true,
                    DurationMs = 4600UL,
                    LogTag = $"treasure_clash(S{speakerSeat} vs S{otherSeat}, relic='{relicName}')",
                };
            }

            // Soft petty reaction when sequential voting steered Bot B away from Bot A's pick
            if (prevAiSeat >= 0 && prevAiRelicIdx >= 0 && prevAiRelicIdx < relics.Count
                && party.IsAiSeat(voterSeat) && run.Players[voterSeat].Creature.IsAlive)
            {
                RelationshipDynamic dyn = _rel.GetDynamic(voterSeat, prevAiSeat);
                string voterPers = party.GetSeatPersonality(voterSeat);
                double chance = dyn == RelationshipDynamic.Rivalry
                    ? 0.65
                    : (voterPers == BotPersonality.Gremlin || voterPers == BotPersonality.Tryhard ? 0.45 : 0.28);
                if (_rng.NextDouble() > chance) return null;

                if (dyn == RelationshipDynamic.Rivalry || voterPers == BotPersonality.Gremlin)
                {
                    _rel.RecordTreasureClash(voterSeat, prevAiSeat, penalty: -1);
                }

                string takenRelic = CleanRelicTitle(relics[prevAiRelicIdx]).ToLowerInvariant();
                string raw = dyn == RelationshipDynamic.Bromance
                    ? Pick("tr_eye_bro", TreasureEyeBromance)
                    : (voterPers == BotPersonality.Stoic
                        ? Pick("tr_eye_stoic", TreasureEyeStoic)
                        : Pick("tr_eye_dry", TreasureEyeDry));
                string line = raw.Replace("{relic}", takenRelic);

                ClaimCooldown(nowMs);

                if (run.Players[prevAiSeat].Creature.IsAlive && _rng.NextDouble() <= 0.65)
                {
                    string reply = Pick("tr_eye_reply", TreasureEyeReply);
                    ulong delayMs = NextClapbackDelayMs();
                    QueuePendingBeat(
                        readyAtMs: nowMs + delayMs,
                        speakerSeat: prevAiSeat,
                        message: reply,
                        isRoast: false,
                        durationMs: 4200UL,
                        roomRef: run.CurrentRoom,
                        requiresInCombat: false,
                        logTag: $"treasure_eye_clapback(S{prevAiSeat} -> S{voterSeat}, +{delayMs}ms)");
                }

                return new ChemistryBubble
                {
                    SpeakerSeat = voterSeat,
                    Message = line,
                    IsRoast = dyn != RelationshipDynamic.Bromance,
                    DurationMs = 4600UL,
                    LogTag = $"treasure_eye(S{voterSeat} -> S{prevAiSeat}, relic='{takenRelic}')",
                };
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Chemistry] OnBotTreasureRelicVote error: {e.Message}");
        }
        return null;
    }

    /// <summary>
    /// Fires ONCE upon entering each Act Boss (<see cref="RoomType.Boss"/>): a crisp 2-beat
    /// squad huddle referencing real state (someone hoarding 3+ full potions, lowest HP ally, or lock-in).
    /// </summary>
    public ChemistryBubble? TryPreBossHuddle(AiPartyRun party, RunState run, ulong nowMs)
    {
        if (!IsEnabled || party == null || run == null || run.IsGameOver) return null;
        if (run.CurrentRoom == null || run.CurrentRoom.RoomType != RoomType.Boss) return null;

        int actIdx = run.CurrentActIndex;
        if (_bossHuddleActFired.Contains(actIdx)) return null;
        if (_pendingBeat.HasValue) return null;

        try
        {
            List<int> aliveAi = GetAliveAiSeats(party, run);
            if (aliveAi.Count == 0) return null;

            _bossHuddleActFired.Add(actIdx);

            // Inspect real squad state: potion hoarder first, then low HP ally, else clean lock-in
            int potHoarderSeat = -1;
            int maxPots = 0;
            int lowHpSeat = -1;
            double lowestHpFrac = 0.58;

            for (int s = 0; s < run.Players.Count; s++)
            {
                Player p = run.Players[s];
                if (!p.Creature.IsAlive) continue;

                int pots = CountHeldPotions(p, out int slots);
                bool isFullBelt = (pots >= 3) || (slots >= 2 && pots >= slots && pots >= 2);
                if (isFullBelt && pots > maxPots)
                {
                    maxPots = pots;
                    potHoarderSeat = s;
                }

                if (p.Creature.MaxHp > 0)
                {
                    double frac = (double)p.Creature.CurrentHp / p.Creature.MaxHp;
                    if (frac < lowestHpFrac)
                    {
                        lowestHpFrac = frac;
                        lowHpSeat = s;
                    }
                }
            }

            int actNum = actIdx + 1;
            int floor = Math.Max(1, run.TotalFloor);
            int subjectSeat = potHoarderSeat >= 0 ? potHoarderSeat : lowHpSeat;
            int speakerA = PickOtherAliveAiSeat(party, run, subjectSeat, preferRival: potHoarderSeat >= 0);
            if (speakerA < 0) speakerA = aliveAi[0];

            int speakerB = -1;
            if (subjectSeat >= 0 && subjectSeat != speakerA && party.IsAiSeat(subjectSeat) && run.Players[subjectSeat].Creature.IsAlive)
            {
                speakerB = subjectSeat;
            }
            else
            {
                speakerB = PickOtherAliveAiSeat(party, run, speakerA, preferRival: false);
            }

            string beat1;
            string? beat2 = null;

            if (potHoarderSeat >= 0)
            {
                string who = ResolveSeatShortName(party, run, potHoarderSeat);
                beat1 = Pick("boss_pots_b1", BossHuddlePotionsB1)
                    .Replace("{who}", who)
                    .Replace("{pots}", maxPots.ToString())
                    .Replace("{act}", actNum.ToString());
                if (speakerB >= 0)
                {
                    beat2 = speakerB == potHoarderSeat
                        ? Pick("boss_pots_b2_self", BossHuddlePotionsB2Self)
                        : Pick("boss_pots_b2_other", BossHuddlePotionsB2Other);
                }
            }
            else if (lowHpSeat >= 0)
            {
                Player lp = run.Players[lowHpSeat];
                string who = ResolveSeatShortName(party, run, lowHpSeat);
                beat1 = Pick("boss_lowhp_b1", BossHuddleLowHpB1)
                    .Replace("{who}", who)
                    .Replace("{hp}", lp.Creature.CurrentHp.ToString())
                    .Replace("{maxHp}", lp.Creature.MaxHp.ToString())
                    .Replace("{act}", actNum.ToString());
                if (speakerB >= 0)
                {
                    beat2 = speakerB == lowHpSeat
                        ? Pick("boss_lowhp_b2_self", BossHuddleLowHpB2Self)
                        : Pick("boss_lowhp_b2_other", BossHuddleLowHpB2Other);
                }
            }
            else
            {
                beat1 = Pick("boss_clean_b1", BossHuddleCleanB1)
                    .Replace("{act}", actNum.ToString())
                    .Replace("{floor}", floor.ToString());
                if (speakerB >= 0)
                {
                    beat2 = Pick("boss_clean_b2", BossHuddleCleanB2);
                }
            }

            ClaimCooldown(nowMs);

            if (speakerB >= 0 && !string.IsNullOrWhiteSpace(beat2))
            {
                ulong delayMs = NextClapbackDelayMs();
                QueuePendingBeat(
                    readyAtMs: nowMs + delayMs,
                    speakerSeat: speakerB,
                    message: beat2,
                    isRoast: false,
                    durationMs: 4600UL,
                    roomRef: run.CurrentRoom,
                    requiresInCombat: false,
                    logTag: $"pre_boss_huddle_b2(S{speakerB}, act={actNum}, +{delayMs}ms)");
            }

            return new ChemistryBubble
            {
                SpeakerSeat = speakerA,
                Message = beat1,
                IsRoast = false,
                DurationMs = 5000UL,
                LogTag = $"pre_boss_huddle_b1(S{speakerA}, act={actNum}, pots={maxPots}, lowHpSeat={lowHpSeat})",
            };
        }
        catch (Exception e)
        {
            Log.Warn($"[Chemistry] TryPreBossHuddle error: {e.Message}");
            return null;
        }
    }

    // =========================================================================
    //  INTERNAL HELPERS & DIALOG BUILDERS
    // =========================================================================

    private bool CanStartExchange(ulong nowMs)
    {
        if (!IsEnabled || _pendingBeat.HasValue) return false;
        ulong cooldownMs = _cfg.EffectiveChemistryCooldownMs;
        if (_hasTriggered && nowMs >= _lastChemistryMs && (nowMs - _lastChemistryMs) < cooldownMs)
        {
            return false;
        }
        return true;
    }

    private void ClaimCooldown(ulong nowMs)
    {
        _lastChemistryMs = nowMs;
        _hasTriggered = true;
    }

    private ulong NextClapbackDelayMs() => (ulong)_rng.Next(ClapbackMinDelayMs, ClapbackMaxDelayMs + 1);

    private void QueuePendingBeat(
        ulong readyAtMs,
        int speakerSeat,
        string message,
        bool isRoast,
        ulong durationMs,
        AbstractRoom? roomRef,
        bool requiresInCombat,
        string logTag,
        int targetSeat = -1)
    {
        if (string.IsNullOrWhiteSpace(message) || _cfg.EffectiveBotInsanityLevel <= 1) return;
        _pendingBeat = new PendingBeat
        {
            ReadyAtMs = readyAtMs,
            SpeakerSeat = speakerSeat,
            TargetSeat = targetSeat,
            Message = message,
            IsRoast = isRoast,
            DurationMs = durationMs,
            RoomRef = roomRef,
            RequiresInCombat = requiresInCombat,
            LogTag = logTag,
        };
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

    private string BuildCombatClapbackLine(
        RunState run,
        int roasterSeat,
        int victimSeat,
        string victimPers,
        RelationshipDynamic dyn,
        out bool isRoast)
    {
        string norm = BotPersonality.Normalize(victimPers);
        isRoast = dyn == RelationshipDynamic.Rivalry || norm == BotPersonality.Gremlin;

        // Real-state Gremlin clapback: call out the roaster's actual unremoved Strikes in Act 2+!
        int act = run.CurrentActIndex + 1;
        if ((norm == BotPersonality.Gremlin || dyn == RelationshipDynamic.Rivalry)
            && act >= 2
            && roasterSeat >= 0 && roasterSeat < run.Players.Count)
        {
            int strikes = CountStarterStrikes(run.Players[roasterSeat]);
            if (strikes >= 3 && _rng.NextDouble() <= 0.55)
            {
                isRoast = true;
                return $"you still have {strikes} strikes in act {act}";
            }
        }

        if (dyn == RelationshipDynamic.Bromance && norm != BotPersonality.Gremlin && norm != BotPersonality.Stoic)
        {
            isRoast = false;
            return Pick("cb_bro", ClapbackBromance);
        }

        return norm switch
        {
            BotPersonality.Tryhard => Pick("cb_tryhard", ClapbackTryhard),
            BotPersonality.Gremlin => Pick("cb_gremlin", ClapbackGremlin),
            BotPersonality.Stoic => Pick("cb_stoic", ClapbackStoic),
            BotPersonality.HypeMan => Pick("cb_hype", ClapbackHypeMan),
            _ => dyn == RelationshipDynamic.Rivalry
                ? Pick("cb_bal_rival", ClapbackBalancedRival)
                : Pick("cb_bal", ClapbackBalanced),
        };
    }

    private string PickDraftDefense(string drafterPers, bool skippedRare, int act)
    {
        string norm = BotPersonality.Normalize(drafterPers);
        if (norm == BotPersonality.Stoic) return Pick("dd_stoic", DraftDefenseStoic);
        if (skippedRare) return Pick("dd_skip", DraftDefenseSkip);
        return norm switch
        {
            BotPersonality.Tryhard => Pick("dd_tryhard", DraftDefenseTryhard),
            BotPersonality.Gremlin => Pick("dd_gremlin", DraftDefenseGremlin),
            BotPersonality.HypeMan => Pick("dd_hype", DraftDefenseHype),
            _ => Pick("dd_bal", DraftDefenseBalanced).Replace("{nextAct}", Math.Min(4, act + 1).ToString()),
        };
    }

    private string PickShopDefense(string buyerPers, int goldAfter)
    {
        string norm = BotPersonality.Normalize(buyerPers);
        if (norm == BotPersonality.Stoic) return Pick("sd_stoic", ShopDefenseStoic);
        if (goldAfter >= 80 && _rng.NextDouble() <= 0.35)
        {
            return $"still got {goldAfter}g relax";
        }
        return Pick("sd_dry", ShopDefenseDry);
    }

    private string PickCampfireDefense(string actorPers)
    {
        string norm = BotPersonality.Normalize(actorPers);
        if (norm == BotPersonality.Stoic) return Pick("cd_stoic", CampfireDefenseStoic);
        if (norm == BotPersonality.Tryhard) return Pick("cd_try", CampfireDefenseTryhard);
        if (norm == BotPersonality.HypeMan) return Pick("cd_hype", CampfireDefenseHype);
        return Pick("cd_dry", CampfireDefenseDry);
    }

    private List<int> GetAliveAiSeats(AiPartyRun party, RunState run)
    {
        List<int> list = new List<int>(party.AiSeats.Count);
        foreach (int s in party.AiSeats)
        {
            if (s >= 0 && s < run.Players.Count && run.Players[s].Creature.IsAlive)
            {
                list.Add(s);
            }
        }
        return list;
    }

    private int PickOtherAliveAiSeat(AiPartyRun party, RunState run, int excludeSeat, bool preferRival)
    {
        List<int> candidates = new List<int>(party.AiSeats.Count);
        foreach (int s in party.AiSeats)
        {
            if (s == excludeSeat || s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            candidates.Add(s);
        }
        if (candidates.Count == 0) return -1;
        if (candidates.Count == 1) return candidates[0];

        if (excludeSeat >= 0)
        {
            int opinionated = _rel.PickMostOpinionatedSpeaker(candidates, excludeSeat, preferRival);
            if (opinionated >= 0 && _rel.GetScore(opinionated, excludeSeat) != 0)
            {
                return opinionated;
            }
        }
        return candidates[_rng.Next(candidates.Count)];
    }

    private bool TryPickDoubleTakePair(AiPartyRun party, RunState run, int subjectSeat, out int botA, out int botB)
    {
        botA = -1;
        botB = -1;
        List<int> observers = new List<int>(3);
        List<int> allAliveAi = new List<int>(3);
        foreach (int s in party.AiSeats)
        {
            if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            allAliveAi.Add(s);
            if (s != subjectSeat) observers.Add(s);
        }
        if (allAliveAi.Count < 2) return false;

        if (observers.Count >= 2)
        {
            // Prefer Stoic or Balanced for the "..." deadpan opener, and a rival/opinionated bot for the punchline
            int idxA = 0;
            for (int i = 0; i < observers.Count; i++)
            {
                if (party.GetSeatPersonality(observers[i]) == BotPersonality.Stoic)
                {
                    idxA = i;
                    break;
                }
            }
            botA = observers[idxA];
            List<int> rem = new List<int>(observers.Count - 1);
            for (int i = 0; i < observers.Count; i++)
            {
                if (i != idxA) rem.Add(observers[i]);
            }
            botB = subjectSeat >= 0
                ? _rel.PickMostOpinionatedSpeaker(rem, subjectSeat, preferRival: true)
                : rem[0];
            if (botB < 0) botB = rem[0];
            return botA >= 0 && botB >= 0 && botA != botB;
        }

        // Exactly 2 AI bots and 1 of them is the subject: observer says "...", subject answers deadpan!
        if (observers.Count == 1 && subjectSeat >= 0 && allAliveAi.Contains(subjectSeat))
        {
            botA = observers[0];
            botB = subjectSeat;
            return true;
        }
        return false;
    }

    private static int CountStarterStrikes(Player player)
    {
        IReadOnlyList<CardModel>? cards = player?.Deck?.Cards;
        if (cards == null) return 0;
        int count = 0;
        for (int i = 0; i < cards.Count; i++)
        {
            CardModel? c = cards[i];
            if (c == null) continue;
            string id = (c.Id?.Entry ?? "").Trim().ToUpperInvariant();
            if (id == "STRIKE" || id.StartsWith("STRIKE_", StringComparison.Ordinal))
            {
                count++;
            }
        }
        return count;
    }

    private static int CountHeldPotions(Player player, out int slotCount)
    {
        slotCount = 0;
        IReadOnlyList<PotionModel?>? slots = player?.PotionSlots;
        if (slots == null) return 0;
        slotCount = slots.Count;
        int count = 0;
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i] != null) count++;
        }
        return count;
    }

    private static bool HasHeldDefensivePotion(Player player)
    {
        IReadOnlyList<PotionModel?>? slots = player?.PotionSlots;
        if (slots == null) return false;
        for (int i = 0; i < slots.Count; i++)
        {
            string? id = slots[i]?.Id?.Entry;
            if (string.IsNullOrWhiteSpace(id)) continue;
            string u = id.Trim().ToUpperInvariant();
            if (u == "BLOCK_POTION" || u == "FAIRY_IN_A_BOTTLE" || u == "FRUIT_JUICE"
                || u == "GHOST_IN_A_JAR" || u == "BLOOD_POTION" || u == "REGEN_POTION"
                || u == "HEART_OF_IRON" || u == "FORTIFIER" || u == "SHIP_IN_A_BOTTLE"
                || u == "SHACKLING_POTION" || u == "WEAK_POTION" || u == "DEXTERITY_POTION"
                || u.Contains("BLOCKPOTION") || u.Contains("FAIRYINABOTTLE") || u.Contains("GHOSTINAJAR"))
            {
                return true;
            }
        }
        return false;
    }

    private static string ResolveSeatShortName(AiPartyRun party, RunState run, int seat)
    {
        if (seat < 0 || seat >= run.Players.Count) return "someone";
        if (party.IsAiSeat(seat))
        {
            string name = party.GetSeatDisplayName(seat);
            if (!string.IsNullOrWhiteSpace(name)) return name.Trim().ToLowerInvariant();
        }
        return Config.FormatCharTitle(run.Players[seat].Character?.Id.Entry).ToLowerInvariant();
    }

    private static string CleanCardTitle(string? rawTitle, string fallbackId)
    {
        if (!string.IsNullOrWhiteSpace(rawTitle))
        {
            string t = rawTitle.Trim();
            int plus = t.IndexOf('+');
            if (plus > 0) t = t.Substring(0, plus).TrimEnd();
            if (!string.IsNullOrEmpty(t)) return t;
        }
        return string.IsNullOrWhiteSpace(fallbackId)
            ? "that card"
            : fallbackId.Trim().Replace('_', ' ').ToLowerInvariant();
    }

    private static string CleanShopItemName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "that";
        string t = raw.Trim();
        // Strip trailing "(180g)" or "(Archetype)" annotations from TcpBrain.DescribeShopEntry
        int paren = t.IndexOf('(');
        if (paren > 0) t = t.Substring(0, paren).TrimEnd();
        if (t.Equals("Card Removal", StringComparison.OrdinalIgnoreCase)) return "a removal";
        return t.Length > 24 ? t.Substring(0, 24).TrimEnd().ToLowerInvariant() : t.ToLowerInvariant();
    }

    private static string CleanRelicTitle(RelicModel relic)
    {
        try
        {
            string? title = relic.Title?.GetFormattedText();
            if (!string.IsNullOrWhiteSpace(title)) return title.Trim();
        }
        catch { }
        return (relic.Id?.Entry ?? "that relic").Replace('_', ' ');
    }

    private static int ResolveSeatOfPlayer(IReadOnlyList<Player> players, Player? p)
    {
        if (p == null) return -1;
        for (int i = 0; i < players.Count; i++)
        {
            if (ReferenceEquals(players[i], p) || players[i].NetId == p.NetId) return i;
        }
        return -1;
    }

    private static int ResolveSeatOfCreature(IReadOnlyList<Player> players, Creature? c)
    {
        if (c == null) return -1;
        for (int i = 0; i < players.Count; i++)
        {
            if (ReferenceEquals(players[i].Creature, c)) return i;
        }
        return -1;
    }

    private static int ResolveDealerSeat(IReadOnlyList<Player> players, Creature? dealer, CardModel? cardSource)
    {
        if (dealer != null && dealer.IsPlayer)
        {
            int s = ResolveSeatOfCreature(players, dealer);
            if (s >= 0) return s;
        }
        if (cardSource?.Owner != null)
        {
            return ResolveSeatOfPlayer(players, cardSource.Owner);
        }
        return -1;
    }

    // =========================================================================
    //  DRY, SHARP, UNDERSTATED DISCORD-FRIEND DIALOG POOLS (ZERO SLANG)
    // =========================================================================

    private static readonly string[] DeadpanLead =
    {
        "...",
        "...",
        "hm.",
    };

    private static readonly string[] DeadpanBlunderDry =
    {
        "bro",
        "interesting.",
        "bold choice.",
        "well.",
        "we're doing that huh",
    };

    private static readonly string[] DeadpanBlunderStoic =
    {
        "unfortunate.",
        "noted.",
        "rough.",
    };

    private static readonly string[] DeadpanBlunderBromance =
    {
        "we're fine.",
        "recoverable.",
        "it happens.",
    };

    private static readonly string[] DeadpanVictimBlunder =
    {
        "meant to do that",
        "calculated.",
        "don't look at the math",
    };

    private static readonly string[] DeadpanOneHpAlly =
    {
        "we take those",
        "1 hp is plenty",
        "not even close",
        "all part of the plan",
    };

    private static readonly string[] DeadpanOneHpSelf =
    {
        "calculated.",
        "hp is a resource",
        "never in doubt",
    };

    // Delayed combat blunder clapbacks (personality & relationship aware)
    private static readonly string[] ClapbackTryhard =
    {
        "i had lethal next turn relax",
        "check the draw pile first",
        "still +ev over the fight",
        "playing around next turn's draw",
        "it's fine i did the math",
    };

    private static readonly string[] ClapbackGremlin =
    {
        "worked out didn't it",
        "blocking is optional anyway",
        "at least i click cards",
        "my deck my rules",
        "play faster then",
    };

    private static readonly string[] ClapbackStoic =
    {
        "calculated.",
        "fine.",
        "intentional.",
        "still alive.",
    };

    private static readonly string[] ClapbackHypeMan =
    {
        "trust the process",
        "watch next turn though",
        "setting up the comeback",
        "we're still winning this",
    };

    private static readonly string[] ClapbackBalanced =
    {
        "relax i saw the line",
        "not even my worst turn",
        "we have plenty of hp",
        "it'll work out",
    };

    private static readonly string[] ClapbackBalancedRival =
    {
        "you're one to talk",
        "focus on your own hand",
        "worry about your own deck",
        "quiet backseat",
    };

    private static readonly string[] ClapbackBromance =
    {
        "yeah fair, my bad",
        "ok that one was rough",
        "my fault, fixing it next turn",
    };

    // Card Draft backseating
    private static readonly string[] DraftRareNeedle =
    {
        "{card} on f{floor} is illegal",
        "greedy {card} pick",
        "{card} on f{floor} ok",
        "taking {card} here is bold",
    };

    private static readonly string[] DraftRareNeutral =
    {
        "{card} on f{floor} is spicy",
        "bold pick",
        "{card} here is interesting",
        "alright {card} angle",
    };

    private static readonly string[] DraftRareBromance =
    {
        "{card} is huge here",
        "clean {card} pick",
        "{card} on f{floor} actually wins",
    };

    private static readonly string[] DraftPickNeedle =
    {
        "{card} in this deck?",
        "bold pick",
        "really clicking {card} on f{floor}",
    };

    private static readonly string[] DraftPickNeutral =
    {
        "solid {card}",
        "decent {card} pick",
        "respect the {card}",
    };

    private static readonly string[] DraftPickBromance =
    {
        "clean {card}",
        "{card} fits nicely",
        "good pickup",
    };

    private static readonly string[] DraftStoic =
    {
        "{card}. bold.",
        "noted.",
        "greedy.",
        "clean.",
    };

    private static readonly string[] DraftSkipRareDry =
    {
        "skipping {card} on f{floor} is brave",
        "passing {card} ok",
        "disciplined {card} skip",
    };

    private static readonly string[] DraftSkipRareStoic =
    {
        "skipped {card}. fair.",
        "disciplined.",
    };

    private static readonly string[] DraftDefenseTryhard =
    {
        "high upside later",
        "it's the right pick here",
        "scales better than skipping",
    };

    private static readonly string[] DraftDefenseGremlin =
    {
        "shiny card, i click it",
        "always take the greed",
        "zero regrets",
    };

    private static readonly string[] DraftDefenseStoic =
    {
        "trust.",
        "it fits.",
        "worth it.",
    };

    private static readonly string[] DraftDefenseHype =
    {
        "trust the vision",
        "wait till this pops off",
    };

    private static readonly string[] DraftDefenseBalanced =
    {
        "you'll see in act {nextAct}",
        "let me build in peace",
        "trust the plan",
    };

    private static readonly string[] DraftDefenseSkip =
    {
        "brick in this deck",
        "keeping the deck thin",
        "didn't need it",
    };

    // Shop Spending drama (>= 140g)
    private static readonly string[] ShopNeedle =
    {
        "{gold}g on {item} is wild",
        "{gold}g gone just like that",
        "dropping {gold}g on {item} ok",
        "rip the economy ({gold}g)",
    };

    private static readonly string[] ShopBromance =
    {
        "actually clean buy",
        "{gold}g well spent",
        "big {item} pickup",
    };

    private static readonly string[] ShopStoic =
    {
        "{gold}g.",
        "pricey.",
        "clean buy.",
    };

    private static readonly string[] ShopDefenseDry =
    {
        "worth every gold",
        "can't spend it dead",
        "don't pocket watch",
        "it's an investment",
    };

    private static readonly string[] ShopDefenseStoic =
    {
        "worth it.",
        "needed it.",
    };

    // Campfire Peer Pressure (Smith at <= 38% HP)
    private static readonly string[] CampfireSmithNeedle =
    {
        "smithing at {hp} hp is brave",
        "{hp} hp and clicking smith ok",
        "rest button was right there ({hp} hp)",
        "smithing on {hp}/{maxHp} hp is bold",
    };

    private static readonly string[] CampfireSmithBromance =
    {
        "bold smith at {hp} hp, i'll cover",
        "respect the {hp} hp smith",
    };

    private static readonly string[] CampfireSmithStoic =
    {
        "{hp} hp. bold.",
        "greedy smith.",
    };

    private static readonly string[] CampfireDefenseDry =
    {
        "block cards are for cowards",
        "rest is for act 3",
        "hp is a resource",
        "just don't get hit",
    };

    private static readonly string[] CampfireDefenseTryhard =
    {
        "upgrade saves more hp long term",
        "killing faster is block",
    };

    private static readonly string[] CampfireDefenseHype =
    {
        "trust the upgrade",
        "we're fine, watch this",
    };

    private static readonly string[] CampfireDefenseStoic =
    {
        "fine.",
        "worth it.",
    };

    // Kill-Steal Tax (< 5 HP left finished with >= 25 dmg)
    private static readonly string[] KillStealDry =
    {
        "nice assist",
        "{dmg} dmg on a {hp} hp enemy ok",
        "that was my kill btw",
        "taxing that {hp} hp kill",
    };

    private static readonly string[] KillStealBromance =
    {
        "clean finish",
        "all yours",
    };

    private static readonly string[] KillStealHype =
    {
        "clean finish, we take it",
        "teamwork",
    };

    private static readonly string[] KillStealStoic =
    {
        "my kill.",
        "overkill.",
    };

    private static readonly string[] KillStealReplyDry =
    {
        "my kill",
        "you left it at {hp} hp",
        "secured it",
        "click faster next time",
    };

    private static readonly string[] KillStealReplyStoic =
    {
        "secured.",
        "dead now.",
    };

    // Treasure Relic Rivalry
    private static readonly string[] TreasureClashDry =
    {
        "i clicked {relic} first",
        "hands off {relic}",
        "rolling me for {relic} is crazy",
    };

    private static readonly string[] TreasureClashStoic =
    {
        "my {relic}.",
        "contested.",
    };

    private static readonly string[] TreasureClashReply =
    {
        "highest roll wins",
        "better on me anyway",
        "relax it's 50/50",
    };

    private static readonly string[] TreasureEyeDry =
    {
        "was eyeing {relic} btw",
        "nice {relic} yoink",
        "fine, take {relic}",
    };

    private static readonly string[] TreasureEyeBromance =
    {
        "{relic} is huge for you",
        "all yours on {relic}",
    };

    private static readonly string[] TreasureEyeStoic =
    {
        "wanted {relic}.",
        "fair.",
    };

    private static readonly string[] TreasureEyeReply =
    {
        "too slow",
        "fits my deck better",
        "finders keepers",
    };

    // Pre-Boss Huddle (Act Boss RoomType.Boss)
    private static readonly string[] BossHuddlePotionsB1 =
    {
        "act {act} boss. {who} has {pots} full potions btw",
        "boss time, {who} still holding {pots} potions",
        "{who} sitting on {pots} potions for act {act} boss",
    };

    private static readonly string[] BossHuddlePotionsB2Self =
    {
        "saving them for act 4",
        "popping them turn 1 relax",
        "emergency stash",
    };

    private static readonly string[] BossHuddlePotionsB2Other =
    {
        "better use at least one",
        "they're not leaving the belt",
    };

    private static readonly string[] BossHuddleLowHpB1 =
    {
        "act {act} boss and {who} is at {hp}/{maxHp} hp",
        "protect {who} ({hp} hp) this fight",
        "boss time, {who} is on {hp} hp",
    };

    private static readonly string[] BossHuddleLowHpB2Self =
    {
        "i'll be fine probably",
        "just don't miss lethal",
        "all the hp i need",
    };

    private static readonly string[] BossHuddleLowHpB2Other =
    {
        "block turn 1",
        "we got this",
    };

    private static readonly string[] BossHuddleCleanB1 =
    {
        "act {act} boss. lock in.",
        "f{floor} boss, no throws",
        "act {act} boss time",
    };

    private static readonly string[] BossHuddleCleanB2 =
    {
        "say less",
        "easy clear",
        "famous last words",
    };
}
