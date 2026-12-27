using System;
using System.Collections.Generic;
using System.IO;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Net;
using BotTheSpire.Tutor;
using SpireHost.Driver;
using SpireHost.Obs;
using SpireHost.Obs.Encoding;
using SpireHost.Obs.Schema;
using SpireHost.Obs.Vocab;

namespace BotTheSpire.Brain;

/// <summary>
/// Encodes live game states from any AI seat's perspective (seats 1..3) into exact SpireNet binary
/// <c>OBS</c> frames using SpireHost's fair-play <see cref="ObsEncoder"/>.
/// </summary>
public sealed class SeatFrameEncoder
{
    // Exact 27-table reset flags (16775963 = AutoSingle|MapInCombat|UpgradePreviews|TargetPreviews|Forecast|Calc|StructuredRefs|PublicV2,
    // without KnownDrawPositions or Calc6r6 extra Necrobinder tables that would push n_tables to 34).
    private const int BotResetFlags = 16775963;

    private readonly ObsEncoder _encoder;
    private readonly HookCache _hooks = new HookCache();
    private readonly EpisodeCounters _counters = new EpisodeCounters();
    private readonly Decision _decision = new Decision();
    private readonly CombatContext _combatCtx = new CombatContext();
    private readonly RestContext _restCtx = new RestContext();
    private readonly RewardContext _rewardCtx = new RewardContext();
    private readonly TreasureContext _treasureCtx = new TreasureContext();
    private readonly CardRewardContext _cardRewardCtx = new CardRewardContext();
    private readonly ShopContext _shopCtx = new ShopContext();
    private readonly CardSelectContext _cardSelectCtx = new CardSelectContext();
    private readonly BundleContext _bundleCtx = new BundleContext();
    private readonly EventContext _eventCtx = new EventContext();
    private readonly MapContext _mapCtx = new MapContext();

    private RunState? _lastRun;
    private RunContext? _ctx;
    private int _stepId;

    public bool IsAvailable { get; }

    private SeatFrameEncoder(ObsEncoder encoder)
    {
        _encoder = encoder;
        IsAvailable = true;
    }

    public static SeatFrameEncoder? TryCreate(string modDir)
    {
        try
        {
            string vocabDir = Path.Combine(modDir, "vocab");
            string vp = Path.Combine(vocabDir, "vocab.json");
            string cp = Path.Combine(vocabDir, "catalog.json");
            if (!File.Exists(vp) || !File.Exists(cp))
            {
                Log.Warn($"SeatFrameEncoder: vocab not found at {vocabDir} (falling back to HeuristicBrain).");
                return null;
            }
            VocabSet vocab = VocabSet.FromJson(CanonicalJson.ParseFile(vp));
            object? catalog = CanonicalJson.ParseFile(cp);
            int catHash = CanonicalJson.Hash(catalog);
            string locPath = Path.Combine(vocabDir, "fair-localization-eng.json");
            if (File.Exists(locPath)) LocText.LoadEnglishBaseline(locPath);

            Templates tpl = new Templates();
            ObsEncoder enc = new ObsEncoder(vocab, tpl)
            {
                CatalogHash = catHash,
                Options = EncoderOptions.FromResetFlags(BotResetFlags, 0, -1),
            };
            enc.Options.KnownDrawPositions = false;
            Log.Info($"SeatFrameEncoder ready (vocab=0x{unchecked((uint)vocab.Hash):X8}, catalog=0x{unchecked((uint)catHash):X8}, rf={BotResetFlags}).");
            return new SeatFrameEncoder(enc);
        }
        catch (Exception e)
        {
            Log.Error($"SeatFrameEncoder init failed: {e.GetType().Name}: {e.Message}");
            return null;
        }
    }

    private RunContext EnsureCtx(RunState run)
    {
        if (!ReferenceEquals(run, _lastRun) || _ctx == null)
        {
            _lastRun = run;
            _ctx = new RunContext(run, _counters);
            _stepId = 0;
        }
        return _ctx;
    }

    private byte[] FinishEncode(RunState run)
    {
        _decision.Episode = EnsureCtx(run);
        _encoder.EncodeDecision(_decision, 1, ++_stepId, 0);
        return _encoder.Payload.ToArray();
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeCombat(RunState run, CombatState combat, Player player, int seat)
    {
        CombatManager cm = CombatManager.Instance;
        RunManager rm = RunManager.Instance;
        _combatCtx.State = combat;
        _combatCtx.Creatures.Clear();
        _combatCtx.Hittable.Clear();

        IReadOnlyList<Creature> allies = combat.Allies;
        IReadOnlyList<Creature> enemies = combat.Enemies;
        for (int i = 0; i < allies.Count; i++)
        {
            _combatCtx.Creatures.Add(allies[i]);
            _combatCtx.Hittable.Add(0);
        }
        _combatCtx.AllyCount = allies.Count;
        for (int i = 0; i < enemies.Count; i++)
        {
            _combatCtx.Creatures.Add(enemies[i]);
            _combatCtx.Hittable.Add(0);
        }

        _decision.Reset(DecisionKind.Combat, null, actingSeat: seat, context: _combatCtx);

        _hooks.Begin(combat);
        try
        {
            CombatSeatInfo? mySlot = null;
            for (int s = 0; s < run.Players.Count; s++)
            {
                Player p = run.Players[s];
                CombatSeatInfo slot = _combatCtx.SeatSlot(s, p);
                bool ended = cm.IsPlayerReadyToEndTurn(p);
                slot.ReadyToEndTurn = ended;
                slot.State = ended ? NotReady.ReadyToEndTurn : NotReady.Ready;
                if (s == seat) mySlot = slot;
            }
            if (mySlot == null || mySlot.ReadyToEndTurn || player.PlayerCombatState == null)
            {
                return (null, Array.Empty<LegalAction>());
            }

            // Enumerate legal cards for this AI seat
            Creature self = player.Creature;
            List<Creature> creatures = _combatCtx.Creatures;
            int allyCount = _combatCtx.AllyCount;
            IReadOnlyList<CardModel> hand = player.PlayerCombatState.Hand.Cards;
            for (int i = 0; i < hand.Count; i++)
            {
                CardModel card = hand[i];
                bool playable = _hooks.CanPlay(card, out UnplayableReason reason, out AbstractModel? preventer);
                mySlot.HandPlayable.Add(playable);
                mySlot.HandReason.Add(reason);
                mySlot.HandPreventer.Add(preventer);
                if (!playable) continue;

                GameRef src = GameRef.OfCard(card, i);
                switch (card.TargetType)
                {
                    case TargetType.AnyEnemy:
                        for (int c = allyCount; c < creatures.Count; c++)
                        {
                            Creature tgt = creatures[c];
                            if (tgt.IsAlive && card.IsValidTarget(tgt))
                                _decision.Add(Verb.PlayCard, seat, src, GameRef.OfCreature(tgt, c));
                        }
                        break;
                    case TargetType.AnyAlly:
                        for (int c = 0; c < allyCount; c++)
                        {
                            Creature tgt = creatures[c];
                            if (tgt.IsAlive && tgt.IsPlayer && !ReferenceEquals(tgt, self) && card.IsValidTarget(tgt))
                                _decision.Add(Verb.PlayCard, seat, src, GameRef.OfCreature(tgt, c));
                        }
                        break;
                    case TargetType.AnyPlayer:
                        for (int c = 0; c < allyCount; c++)
                        {
                            Creature tgt = creatures[c];
                            if (tgt.IsAlive && tgt.IsPlayer && card.IsValidTarget(tgt))
                                _decision.Add(Verb.PlayCard, seat, src, GameRef.OfCreature(tgt, c));
                        }
                        break;
                    default:
                        if (card.IsValidTarget(null))
                            _decision.Add(Verb.PlayCard, seat, src);
                        break;
                }
            }

            // Enumerate legal potions in combat (including ally-targeted Skill/Block/etc. potions!)
            IReadOnlyList<PotionModel?> slots = player.PotionSlots;
#if STS2_V0111
            bool beltOpen = player.CanUseOrRemovePotions;
#else
            bool beltOpen = player.CanUseOrRemovePotions && !rm.IsPotionUseLocked;
#endif
            if (beltOpen)
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    PotionModel? pot = slots[i];
                    if (pot == null || pot.IsQueued || !pot.PassesCustomUsabilityCheck) continue;
                    if (pot.Usage != PotionUsage.CombatOnly && pot.Usage != PotionUsage.AnyTime) continue;

                    GameRef psrc = GameRef.OfPotionSlot(player, i);
                    switch (pot.TargetType)
                    {
                        case TargetType.AnyEnemy:
                            for (int c = allyCount; c < creatures.Count; c++)
                                if (creatures[c].IsAlive && pot.IsValidTarget(creatures[c]))
                                    _decision.Add(Verb.UsePotion, seat, psrc, GameRef.OfCreature(creatures[c], c));
                            break;
                        case TargetType.AnyPlayer:
                            for (int c = 0; c < allyCount; c++)
                                if (creatures[c].IsAlive && creatures[c].IsPlayer && pot.IsValidTarget(creatures[c]))
                                    _decision.Add(Verb.UsePotion, seat, psrc, GameRef.OfCreature(creatures[c], c));
                            break;
                        case TargetType.AnyAlly:
                            for (int c = 0; c < allyCount; c++)
                                if (creatures[c].IsAlive && creatures[c].IsPlayer && !ReferenceEquals(creatures[c], self) && pot.IsValidTarget(creatures[c]))
                                    _decision.Add(Verb.UsePotion, seat, psrc, GameRef.OfCreature(creatures[c], c));
                            break;
                        default:
                            if (pot.IsValidTarget(self))
                                _decision.Add(Verb.UsePotion, seat, psrc, GameRef.OfCreature(self, -1));
                            else if (pot.IsValidTarget(null))
                                _decision.Add(Verb.UsePotion, seat, psrc);
                            break;
                    }
                }
            }

            _decision.Add(Verb.EndTurn, seat);
        }
        finally
        {
            _hooks.End();
        }

        if (_decision.Actions.Count == 0) return (null, Array.Empty<LegalAction>());
        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }

    /// <summary>
    /// Encodes a joint multi-seat combat frame with legal actions for ALL alive, un-ended seats (0..N-1),
    /// matching Exp 2 co-op training so SpireNet can decide cross-seat priority (e.g. wait for Seat 0's Bash
    /// before AI teammates attack, and let AI setup moves precede AI attacks).
    /// </summary>
    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeJointCombat(RunState run, CombatState combat)
    {
        CombatManager cm = CombatManager.Instance;
        RunManager rm = RunManager.Instance;
        _combatCtx.State = combat;
        _combatCtx.Creatures.Clear();
        _combatCtx.Hittable.Clear();

        IReadOnlyList<Creature> allies = combat.Allies;
        IReadOnlyList<Creature> enemies = combat.Enemies;
        for (int i = 0; i < allies.Count; i++)
        {
            _combatCtx.Creatures.Add(allies[i]);
            _combatCtx.Hittable.Add(0);
        }
        _combatCtx.AllyCount = allies.Count;
        for (int i = 0; i < enemies.Count; i++)
        {
            _combatCtx.Creatures.Add(enemies[i]);
            _combatCtx.Hittable.Add(0);
        }

        _decision.Reset(DecisionKind.Combat, null, actingSeat: -1, context: _combatCtx);

        _hooks.Begin(combat);
        try
        {
            List<Creature> creatures = _combatCtx.Creatures;
            int allyCount = _combatCtx.AllyCount;
            bool anyAiAction = false;

            for (int s = 0; s < run.Players.Count; s++)
            {
                Player p = run.Players[s];
                CombatSeatInfo slot = _combatCtx.SeatSlot(s, p);
                bool ended = !p.Creature.IsAlive || cm.IsPlayerReadyToEndTurn(p);
                slot.ReadyToEndTurn = ended;
                slot.State = ended ? NotReady.ReadyToEndTurn : NotReady.Ready;
                if (ended || p.PlayerCombatState == null) continue;

                Creature self = p.Creature;
                IReadOnlyList<CardModel> hand = p.PlayerCombatState.Hand.Cards;
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel card = hand[i];
                    bool playable = _hooks.CanPlay(card, out UnplayableReason reason, out AbstractModel? preventer);
                    slot.HandPlayable.Add(playable);
                    slot.HandReason.Add(reason);
                    slot.HandPreventer.Add(preventer);
                    if (!playable) continue;

                    GameRef src = GameRef.OfCard(card, i);
                    switch (card.TargetType)
                    {
                        case TargetType.AnyEnemy:
                            for (int c = allyCount; c < creatures.Count; c++)
                                if (creatures[c].IsAlive && card.IsValidTarget(creatures[c]))
                                    _decision.Add(Verb.PlayCard, s, src, GameRef.OfCreature(creatures[c], c));
                            break;
                        case TargetType.AnyAlly:
                            for (int c = 0; c < allyCount; c++)
                                if (creatures[c].IsAlive && creatures[c].IsPlayer && !ReferenceEquals(creatures[c], self) && card.IsValidTarget(creatures[c]))
                                    _decision.Add(Verb.PlayCard, s, src, GameRef.OfCreature(creatures[c], c));
                            break;
                        case TargetType.AnyPlayer:
                            for (int c = 0; c < allyCount; c++)
                                if (creatures[c].IsAlive && creatures[c].IsPlayer && card.IsValidTarget(creatures[c]))
                                    _decision.Add(Verb.PlayCard, s, src, GameRef.OfCreature(creatures[c], c));
                            break;
                        default:
                            if (card.IsValidTarget(null))
                                _decision.Add(Verb.PlayCard, s, src);
                            break;
                    }
                }

                IReadOnlyList<PotionModel?> slots = p.PotionSlots;
#if STS2_V0111
                bool beltOpen = p.CanUseOrRemovePotions;
#else
                bool beltOpen = p.CanUseOrRemovePotions && !rm.IsPotionUseLocked;
#endif
                if (beltOpen)
                {
                    for (int i = 0; i < slots.Count; i++)
                    {
                        PotionModel? pot = slots[i];
                        if (pot == null || pot.IsQueued || !pot.PassesCustomUsabilityCheck) continue;
                        if (pot.Usage != PotionUsage.CombatOnly && pot.Usage != PotionUsage.AnyTime) continue;

                        GameRef psrc = GameRef.OfPotionSlot(p, i);
                        switch (pot.TargetType)
                        {
                            case TargetType.AnyEnemy:
                                for (int c = allyCount; c < creatures.Count; c++)
                                    if (creatures[c].IsAlive && pot.IsValidTarget(creatures[c]))
                                        _decision.Add(Verb.UsePotion, s, psrc, GameRef.OfCreature(creatures[c], c));
                                break;
                            case TargetType.AnyPlayer:
                                for (int c = 0; c < allyCount; c++)
                                    if (creatures[c].IsAlive && creatures[c].IsPlayer && pot.IsValidTarget(creatures[c]))
                                        _decision.Add(Verb.UsePotion, s, psrc, GameRef.OfCreature(creatures[c], c));
                                break;
                            case TargetType.AnyAlly:
                                for (int c = 0; c < allyCount; c++)
                                    if (creatures[c].IsAlive && creatures[c].IsPlayer && !ReferenceEquals(creatures[c], self) && pot.IsValidTarget(creatures[c]))
                                        _decision.Add(Verb.UsePotion, s, psrc, GameRef.OfCreature(creatures[c], c));
                                break;
                            default:
                                if (pot.IsValidTarget(self))
                                    _decision.Add(Verb.UsePotion, s, psrc, GameRef.OfCreature(self, -1));
                                else if (pot.IsValidTarget(null))
                                    _decision.Add(Verb.UsePotion, s, psrc);
                                break;
                        }
                    }
                }

                _decision.Add(Verb.EndTurn, s);
                if (s >= 1) anyAiAction = true;
            }

            if (!anyAiAction || _decision.Actions.Count == 0)
            {
                return (null, Array.Empty<LegalAction>());
            }
        }
        finally
        {
            _hooks.End();
        }

        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }

    /// <summary>
    /// Encodes a post-combat Loot Screen (<c>NRewardsScreen</c>) as a native SpireNet <see cref="DecisionKind.Reward"/>
    /// frame along with the matching <see cref="RewardItemKind"/> classification list for sanity-checked Tutor badges.
    /// </summary>
    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions, List<RewardItemKind> ItemKinds) EncodeRewards(
        RunState run,
        Player player,
        int seat,
        RewardsSet? set,
        bool isTerminal,
        bool proceedEnabled)
    {
        var itemKinds = new List<RewardItemKind>(8);
        var actions = new List<LegalAction>(8);
        if (set != null)
        {
            _rewardCtx.Set = set;
            _rewardCtx.Terminal = isTerminal;
            _decision.Reset(DecisionKind.Reward, null, actingSeat: seat, context: _rewardCtx);

            List<Reward> rewards = set.Rewards;
            for (int i = 0; i < rewards.Count; i++)
            {
                Reward rw = rewards[i];
                if (rw == null || rw.SuccessfullySelected) continue;
                if (rw is LinkedRewardSet || rw.ParentRewardSet != null) continue;
                if (rw is PotionReward pr)
                {
                    if (pr.Potion == null || !player.HasOpenPotionSlots) continue;
                    try
                    {
                        if (!Hook.ShouldProcurePotion(run, player.Creature?.CombatState, pr.Potion, player)) continue;
                    }
                    catch { }
                }
#if !STS2_V0111
                else if (rw is CardUpgradeReward)
                {
                    bool anyUpgradable = false;
                    foreach (CardModel c in player.Deck.Cards)
                    {
                        if (c.IsUpgradable) { anyUpgradable = true; break; }
                    }
                    if (!anyUpgradable) continue;
                }
#endif
                else if (rw is CardRemovalReward)
                {
                    bool anyRemovable = false;
                    foreach (CardModel c in player.Deck.Cards)
                    {
                        if (c.IsRemovable) { anyRemovable = true; break; }
                    }
                    if (!anyRemovable) continue;
                }

                RewardItemKind kind = rw switch
                {
                    RelicReward => RewardItemKind.Relic,
                    GoldReward => RewardItemKind.Gold,
                    PotionReward => RewardItemKind.Potion,
                    CardReward => RewardItemKind.CardReward,
                    SpecialCardReward => RewardItemKind.SpecialCard,
#if !STS2_V0111
                    CardUpgradeReward => RewardItemKind.Upgrade,
#endif
                    CardRemovalReward => RewardItemKind.Removal,
                    _ => RewardItemKind.Other,
                };
                _decision.Add(Verb.ChooseOption, seat, GameRef.OfReward(rw, i));
                actions.Add(_decision.Actions[_decision.Actions.Count - 1]);
                itemKinds.Add(kind);
            }

            if (proceedEnabled)
            {
                _decision.Add(Verb.Proceed, seat);
                actions.Add(_decision.Actions[_decision.Actions.Count - 1]);
                itemKinds.Add(RewardItemKind.Proceed);
            }

            if (actions.Count == 0)
            {
                return (null, Array.Empty<LegalAction>(), itemKinds);
            }

            // Encode frame only when >= 2 actions are available (skip TCP/PureCs when trivial).
            byte[]? frame = null;
            if (actions.Count >= 2)
            {
                try
                {
                    frame = FinishEncode(run);
                }
                catch (Exception e)
                {
                    Log.Warn($"SeatFrameEncoder.EncodeRewards frame skipped (fallback active): {e.Message}");
                    frame = null;
                }
            }
            return (frame, actions, itemKinds);
        }

        if (proceedEnabled)
        {
            actions.Add(new LegalAction(Verb.Proceed, seat, GameRef.None, GameRef.None, 0));
            itemKinds.Add(RewardItemKind.Proceed);
        }
        return (null, actions, itemKinds);
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeRest(RunState run, Player player, int seat, IReadOnlyList<RestSiteOption> options)
    {
        int successes = run.CurrentMapPointHistoryEntry?.GetEntry(player.NetId)?.RestSiteChoices.Count ?? 0;
        _restCtx.Options = options;
        _restCtx.Successes = successes;
        _decision.Reset(DecisionKind.Rest, null, actingSeat: seat, context: _restCtx);

        for (int i = 0; i < options.Count; i++)
        {
            if (!options[i].IsEnabled) continue;
            if (options[i] is MendRestSiteOption)
            {
                // Expose one Mend action per alive teammate seat (Aux = targetSeat) so Exp 2's mend_target_gate scores them!
                for (int t = 0; t < run.Players.Count; t++)
                {
                    if (t == seat || !run.Players[t].Creature.IsAlive) continue;
                    _decision.Add(Verb.ChooseOption, seat, GameRef.OfRestOption(options[i], i), aux: t);
                }
            }
            else
            {
                _decision.Add(Verb.ChooseOption, seat, GameRef.OfRestOption(options[i], i));
            }
        }
        _decision.Add(Verb.Proceed, seat);

        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeTreasureRelics(
        RunState run,
        TreasureRoom? room,
        int seat,
        IReadOnlyList<RelicModel> relics,
        IReadOnlyList<int>? seatVotes = null)
    {
        _treasureCtx.Room = room!;
        _treasureCtx.Finished = false;
        _treasureCtx.SeatVotes.Clear();
        if (seatVotes != null)
        {
            for (int i = 0; i < seatVotes.Count; i++) _treasureCtx.SeatVotes.Add(seatVotes[i]);
        }
        _treasureCtx.Relics = relics;
        _decision.Reset(DecisionKind.Treasure, null, actingSeat: seat, subKind: (int)TreasurePhase.Relic, context: _treasureCtx);

        for (int i = 0; i < relics.Count; i++)
        {
            _decision.Add(Verb.ChooseOption, seat, GameRef.OfTreasureRelic(relics[i], i));
        }

        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeCardReward(
        RunState run,
        CardReward reward,
        int seat,
        IReadOnlyList<CardRewardAlternative> alternatives)
    {
        List<CardCreationResult> options = reward._cards;
        _cardRewardCtx.Reward = reward;
        _cardRewardCtx.Options = options;
        _cardRewardCtx.Alternatives = alternatives;
        _decision.Reset(DecisionKind.CardReward, null, actingSeat: seat, context: _cardRewardCtx);

        for (int i = 0; i < options.Count; i++)
        {
            _decision.Add(Verb.PickOfferCard, seat, GameRef.OfCard(options[i].Card, i));
        }
        for (int k = 0; k < alternatives.Count; k++)
        {
            _decision.Add(Verb.ChooseOption, seat, GameRef.OfCardRewardAlt(alternatives[k], k));
        }

        if (_decision.Actions.Count == 0) return (null, Array.Empty<LegalAction>());
        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeMap(RunState run, int seat, IReadOnlyList<MapPoint> travelable)
    {
        _mapCtx.Travelable.Clear();
        _mapCtx.Travelable.AddRange(travelable);
        _mapCtx.SeatVotes.Clear();
        RunManager rm = RunManager.Instance;
        for (int s = 0; s < run.Players.Count; s++)
        {
            MapVote? v = rm.MapSelectionSynchronizer.GetVote(run.Players[s]);
            _mapCtx.SeatVotes.Add(v.HasValue ? run.Map.GetPoint(v.Value.coord) : null);
        }
        _decision.Reset(DecisionKind.Map, null, actingSeat: seat, context: _mapCtx);
        for (int i = 0; i < travelable.Count; i++)
        {
            _decision.Add(Verb.Travel, seat, GameRef.OfMapPoint(travelable[i]));
        }

        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }

    public static bool IsShopEntryPurchasable(MerchantEntry e, Player player, RunState run)
    {
        if (!e.IsStocked || !e.EnoughGold) return false;
        switch (e)
        {
            case MerchantPotionEntry pe:
                return pe.Model != null && player.HasOpenPotionSlots
                    && Hook.ShouldProcurePotion(run, player.Creature.CombatState, pe.Model, player);
            case MerchantCardRemovalEntry:
                foreach (CardModel c in player.Deck.Cards)
                {
                    if (c.IsRemovable) return true;
                }
                return false;
            default:
                return true;
        }
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeShop(
        RunState run,
        Player player,
        int seat,
        MerchantInventory inventory)
    {
        _shopCtx.Inventory = inventory;
        _shopCtx.FakeMerchant = false;
        _decision.Reset(DecisionKind.Shop, null, actingSeat: seat, context: _shopCtx);

        List<MerchantEntry> entries = new List<MerchantEntry>(inventory.AllEntries);
        for (int i = 0; i < entries.Count; i++)
        {
            MerchantEntry e = entries[i];
            if (IsShopEntryPurchasable(e, player, run))
            {
                _decision.Add(Verb.ChooseOption, seat, GameRef.OfShopEntry(e, i));
            }
        }
        _decision.Add(Verb.Proceed, seat);

        // If nothing is purchasable (only Proceed), caller can skip TCP entirely!
        if (_decision.Actions.Count <= 1)
        {
            return (null, new List<LegalAction>(_decision.Actions));
        }
        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeEvent(
        RunState run,
        Player player,
        int seat,
        EventModel ev,
        EventSynchronizer? esync = null)
    {
        if (ev == null) return (null, Array.Empty<LegalAction>());

        _eventCtx.BeginPage(ev);
        _eventCtx.SeatVotes.Clear();
        if (ev.IsShared && esync != null)
        {
            for (int s = 0; s < run.Players.Count; s++)
            {
                uint? vote = esync.GetPlayerVote(run.Players[s]);
                _eventCtx.SeatVotes.Add(vote.HasValue ? (int)vote.Value : -1);
            }
        }

        _decision.Reset(DecisionKind.Event, null, actingSeat: seat, context: _eventCtx);

        if (ev.IsFinished)
        {
            _eventCtx.AddSynthesizedProceed();
            _decision.Add(Verb.Proceed, seat);
        }
        else
        {
            IReadOnlyList<EventOption> opts = ev.CurrentOptions ?? Array.Empty<EventOption>();
            for (int i = 0; i < opts.Count; i++)
            {
                EventOption opt = opts[i];
                if (opt == null) continue;
                bool willKill = false;
                try { willKill = opt.WillKillPlayer != null && opt.WillKillPlayer(player); } catch { }
                EventOptionInfo info = _eventCtx.AddOption(opt, i, willKill);
                if (!opt.IsLocked)
                {
                    info.Legal = true;
                    _decision.Add(Verb.ChooseOption, seat, GameRef.OfEventOption(opt, i));
                }
            }
        }

        if (_decision.Actions.Count <= 1)
        {
            return (null, new List<LegalAction>(_decision.Actions));
        }
        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }

    private static bool MergesCardSelectCandidates(BotSelectionPrompt p) =>
        p.Kind is CardSelectKind.CombatPile or CardSelectKind.DeckUpgrade or CardSelectKind.DeckTransform
            or CardSelectKind.DeckEnchant or CardSelectKind.DeckRemoval or CardSelectKind.DeckGeneric;

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeCardSelect(
        RunState run,
        BotSelectionPrompt prompt,
        int seat,
        IReadOnlyList<CardModel> raw,
        IReadOnlyList<CardModel> pickedSoFar,
        out List<CardModel> options,
        out List<List<CardModel>>? members,
        out BotSelectionRules rules)
    {
        RunContext ctx = EnsureCtx(run);
        int n = raw.Count;
        List<int>? counts = null;
        members = null;

        if (n == 0)
        {
            options = new List<CardModel>();
        }
        else if (MergesCardSelectCandidates(prompt))
        {
            bool unpowered = prompt.HasPrefs && prompt.Prefs.UnpoweredPreviews;
            PileType pile = prompt.PileType ?? PileType.None;
            List<CardModel> reps = new List<CardModel>(n);
            List<int> sizes = new List<int>(n);
            _encoder.CanonicalClasses(ctx, raw, pile, seat, unpowered, reps, sizes);
            int k = reps.Count;
            if (k > 0 && sizes.Count == k)
            {
                int[] classOf = new int[n];
                Array.Fill(classOf, -1);
                int[] assigned = new int[k];
                for (int j = 0; j < k; j++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (ReferenceEquals(raw[i], reps[j]))
                        {
                            classOf[i] = j;
                            assigned[j] = 1;
                            break;
                        }
                    }
                }
                if (k < n)
                {
                    string[] repKeys = new string[k];
                    for (int j = 0; j < k; j++) repKeys[j] = $"{reps[j].Id.Entry}:{reps[j].CurrentUpgradeLevel}:{reps[j].Enchantment?.Id.Entry}";
                    var pair = new List<CardModel>(2);
                    var pClasses = new List<CardModel>(2);
                    var pCounts = new List<int>(2);
                    for (int i = 0; i < n; i++)
                    {
                        if (classOf[i] >= 0) continue;
                        string key = $"{raw[i].Id.Entry}:{raw[i].CurrentUpgradeLevel}:{raw[i].Enchantment?.Id.Entry}";
                        int found = -1;
                        for (int pass = 0; pass < 2 && found < 0; pass++)
                        {
                            for (int j = 0; j < k; j++)
                            {
                                if (assigned[j] >= sizes[j] || (repKeys[j] == key) != (pass == 0)) continue;
                                pair.Clear();
                                pair.Add(reps[j]);
                                pair.Add(raw[i]);
                                pClasses.Clear();
                                pCounts.Clear();
                                _encoder.CanonicalClasses(ctx, pair, pile, seat, unpowered, pClasses, pCounts);
                                if (pClasses.Count == 1 && pCounts.Count == 1 && pCounts[0] == 2)
                                {
                                    found = j;
                                    break;
                                }
                            }
                        }
                        if (found < 0)
                        {
                            for (int j = 0; j < k; j++)
                            {
                                if (assigned[j] < sizes[j]) { found = j; break; }
                            }
                        }
                        if (found >= 0)
                        {
                            classOf[i] = found;
                            assigned[found]++;
                        }
                    }
                }
                members = new List<List<CardModel>>(k);
                for (int j = 0; j < k; j++) members.Add(new List<CardModel>(Math.Max(1, sizes[j])));
                for (int i = 0; i < n; i++)
                {
                    int c = classOf[i] >= 0 ? classOf[i] : 0;
                    members[c].Add(raw[i]);
                }
                options = new List<CardModel>(k);
                bool anyMerged = false;
                for (int j = 0; j < k; j++)
                {
                    options.Add(members[j].Count > 0 ? members[j][0] : reps[j]);
                    anyMerged |= sizes[j] > 1;
                }
                counts = anyMerged ? sizes : null;
            }
            else
            {
                options = new List<CardModel>(raw);
            }
        }
        else
        {
            options = new List<CardModel>(raw);
            if ((prompt.Kind == CardSelectKind.SimpleGrid || prompt.Kind == CardSelectKind.SimpleGridRewards)
                && prompt.HasPrefs && prompt.Prefs.Comparison != null && n > 1)
            {
                options.Sort(prompt.Prefs.Comparison);
                _cardSelectCtx.SortedByComparison = true;
            }
            else
            {
                _cardSelectCtx.SortedByComparison = false;
            }
        }

        rules = BotSelectionCapture.ComputeRules(prompt, n);
        _cardSelectCtx.Kind = prompt.Kind;
        _cardSelectCtx.Player = prompt.Player;
        _cardSelectCtx.Options = options;
        _cardSelectCtx.OptionCounts = counts;
        _cardSelectCtx.MinSelect = rules.ContextMin;
        _cardSelectCtx.MaxSelect = rules.ContextMax;
        _cardSelectCtx.Cancelable = rules.Cancelable;
        _cardSelectCtx.CanSkip = rules.ZeroAllowed;
        _cardSelectCtx.RequireManualConfirmation = rules.NeedConfirm;
        _cardSelectCtx.Prefs = prompt.HasPrefs ? prompt.Prefs : null;
        _cardSelectCtx.SourceModel = prompt.SourceModel;
        _cardSelectCtx.Pile = prompt.PileType;
        _cardSelectCtx.Entry = prompt.Entry;
        _cardSelectCtx.ContextKind = prompt.ContextKind;
        _cardSelectCtx.RawMin = prompt.ExpectMin;
        _cardSelectCtx.RawMax = prompt.ExpectMax;
        _cardSelectCtx.InstanceCount = n;
        _cardSelectCtx.Merged = counts != null;
        _cardSelectCtx.OptionPicked = new int[options.Count];
        _cardSelectCtx.Enchantment = prompt.Enchantment;
        _cardSelectCtx.EnchantmentAmount = prompt.EnchantmentAmount;
        _cardSelectCtx.CardToTransformation = prompt.CardToTransformation;
        if (prompt.HasPrefs && prompt.Prefs.Prompt != null)
        {
            _cardSelectCtx.PromptTable = prompt.Prefs.Prompt.LocTable ?? "";
            _cardSelectCtx.PromptKey = prompt.Prefs.Prompt.LocEntryKey ?? "";
        }
        else if (prompt.Kind == CardSelectKind.ChooseACard)
        {
            _cardSelectCtx.PromptTable = "gameplay_ui";
            _cardSelectCtx.PromptKey = "CHOOSE_CARD_HEADER";
        }
        else if (prompt.Kind == CardSelectKind.HandUpgrade)
        {
            _cardSelectCtx.PromptTable = "gameplay_ui";
            _cardSelectCtx.PromptKey = "CHOOSE_CARD_UPGRADE_HEADER";
        }
        else
        {
            _cardSelectCtx.PromptTable = "";
            _cardSelectCtx.PromptKey = "";
        }

        _cardSelectCtx.Picked.Clear();
        _cardSelectCtx.PickedOrdinals.Clear();
        for (int i = 0; i < pickedSoFar.Count; i++)
        {
            int ord = -1;
            if (members == null)
            {
                for (int j = 0; j < options.Count; j++)
                {
                    if (ReferenceEquals(options[j], pickedSoFar[i])) { ord = j; break; }
                }
            }
            else
            {
                for (int j = 0; j < members.Count && ord < 0; j++)
                {
                    for (int m = 0; m < members[j].Count; m++)
                    {
                        if (ReferenceEquals(members[j][m], pickedSoFar[i])) { ord = j; break; }
                    }
                }
            }
            if (ord >= 0)
            {
                _cardSelectCtx.Picked.Add(pickedSoFar[i]);
                _cardSelectCtx.PickedOrdinals.Add(ord);
                _cardSelectCtx.OptionPicked[ord]++;
            }
        }

        CombatManager cm = CombatManager.Instance;
        bool inCombat = cm != null && cm.IsInProgress;
        _cardSelectCtx.InCombat = inCombat;
        if (inCombat)
        {
            CombatState? st = cm!.DebugOnlyGetState();
            PlayerCombatState? pcs = prompt.Player.PlayerCombatState;
            _cardSelectCtx.DuringEnemyTurn = st != null && st.CurrentSide != CombatSide.Player;
            _cardSelectCtx.OutsidePlayPhase = _cardSelectCtx.DuringEnemyTurn || pcs == null || pcs.Phase != PlayerTurnPhase.Play;
        }
        else
        {
            _cardSelectCtx.DuringEnemyTurn = false;
            _cardSelectCtx.OutsidePlayPhase = false;
        }

        int pickedCount = _cardSelectCtx.Picked.Count;
        _decision.Reset(DecisionKind.CardSelect, null, actingSeat: seat, subKind: (int)_cardSelectCtx.Kind, context: _cardSelectCtx);
        if (pickedCount < rules.EffMax)
        {
            for (int i = 0; i < options.Count; i++)
            {
                int size = counts != null ? counts[i] : 1;
                if (_cardSelectCtx.OptionPicked[i] < size)
                {
                    _decision.Add(Verb.SelectCard, seat, GameRef.OfCard(options[i], i));
                }
            }
        }
        if (pickedCount == 0)
        {
            if (rules.ZeroAllowed) _decision.Add(Verb.Skip, seat);
        }
        else if (pickedCount >= rules.EffMin && rules.NeedConfirm)
        {
            _decision.Add(Verb.ConfirmSelection, seat);
        }
        if (rules.Cancelable)
        {
            _decision.Add(Verb.Cancel, seat);
        }

        if (_decision.Actions.Count == 0)
        {
            return (null, Array.Empty<LegalAction>());
        }
        if (_decision.Actions.Count == 1)
        {
            // Single legal action — caller can apply immediately without a TCP round-trip!
            return (null, new List<LegalAction>(_decision.Actions));
        }

        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }

    /// <summary>
    /// Encodes a native SpireNet <see cref="DecisionKind.Bundle"/> frame (Neow / Event "Choose 1 of N Card Packs")
    /// matching SpireHost's <c>BundleFrame.Build</c> / <c>RoomDecisions.Bundle</c> byte-for-byte.
    /// </summary>
    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeBundle(
        RunState run,
        Player player,
        int seat,
        IReadOnlyList<IReadOnlyList<CardModel>> bundles,
        bool canSkip)
    {
        if (bundles == null || bundles.Count == 0)
        {
            return (null, Array.Empty<LegalAction>());
        }

        _bundleCtx.Player = player;
        _bundleCtx.Bundles = bundles;
        _bundleCtx.CanSkip = canSkip;
        _decision.Reset(DecisionKind.Bundle, null, actingSeat: seat, context: _bundleCtx);

        for (int i = 0; i < bundles.Count; i++)
        {
            _decision.Add(Verb.ChooseOption, seat, GameRef.OfBundle(bundles[i], i));
        }
        if (canSkip)
        {
            _decision.Add(Verb.Skip, seat);
        }

        if (_decision.Actions.Count == 0)
        {
            return (null, Array.Empty<LegalAction>());
        }
        if (_decision.Actions.Count == 1)
        {
            return (null, new List<LegalAction>(_decision.Actions));
        }

        byte[] frame = FinishEncode(run);
        return (frame, new List<LegalAction>(_decision.Actions));
    }
}
