using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;

namespace BotTheSpire.Net;

/// <summary>
/// Captured metadata for an active <see cref="CardSelectCmd"/> prompt belonging to an AI seat (1..N-1).
/// Mirrors SpireHost's SelectionPrompt + RemoteSelection so BotTheSpire can encode exact DecisionKind.CardSelect
/// frames and send the exact wire PlayerChoiceResult expected by every From* overload (AttackPotion/SkillPotion,
/// Smith upgrades, Shop card removal, Hand discard/exhaust/upgrade, Transform, Enchant, CombatPile).
/// </summary>
public sealed class BotSelectionPrompt
{
    public long Serial;
    public CardSelectEntry Entry;
    public CardSelectEntry InnerEntry;
    public CardSelectKind Kind;
    public Player Player = null!;
    public bool HasPrefs;
    public CardSelectorPrefs Prefs;
    public bool CanSkip;
    public CardPile? Pile;
    public PileType? PileType;
    public AbstractModel? SourceModel;
    public PlayerChoiceContext? ChoiceContext;
    public ChoiceContextKind ContextKind;
    public IReadOnlyList<CardModel>? GivenCards;
    public IReadOnlyList<IReadOnlyList<CardModel>>? GivenBundles;
    public bool IsBundle;
    public List<CardCreationResult>? GivenResults;
    public bool HasFilter;
    public Func<CardModel, bool>? Filter;
    public Func<CardModel, int>? SortingOrder;
    public EnchantmentModel? Enchantment;
    public int EnchantmentAmount;
    public Func<CardModel, CardTransformation>? CardToTransformation;
    public int ExpectMin;
    public int ExpectMax;
    public Task? Task;
    public bool Claimed;
    public bool HasReservedChoiceId;
    public uint ReservedChoiceId;
    public bool LocalChoiceSynced;

    internal CardSelectEntry AwaitingInner;
    internal CardSelectEntry AwaitingInner2;

    public bool IsOpen => Task == null || !Task.IsCompleted;

    public override string ToString() => $"#{Serial} {Entry}/{Kind}";
}

public struct BotSelectionRules
{
    public int EffMin;
    public int EffMax;
    public bool NeedConfirm;
    public bool Cancelable;
    public bool ZeroAllowed;
    public int ContextMin;
    public int ContextMax;
    public bool OnlyCancel;
    public bool SoftlockAvoided;
}

public static class BotSelectionCapture
{
    private static readonly SelectionCaptureTracker<BotSelectionPrompt> _tracker =
        new SelectionCaptureTracker<BotSelectionPrompt>();
    private static long _serial;
    private static Dictionary<Type, AbstractModel>? _modelsByType;

    public static void Clear()
    {
        _tracker.Clear();
    }

    /// <summary>Clears stale local-human selection prompts (e.g. room transition or game over).</summary>
    public static void ClearLocalPrompts()
    {
        _tracker.ClearLocal();
    }

    /// <summary>Prunes closed/stale local-human prompts when no matching STS2 selection UI is open.</summary>
    public static int PruneStaleLocalPrompts(Func<BotSelectionPrompt, bool> isPromptStillActive)
    {
        if (isPromptStillActive == null) return 0;
        return _tracker.PruneStaleLocal(p => p.IsOpen && isPromptStillActive(p));
    }

    /// <summary>
    /// Returns the newest still-open <see cref="CardSelectCmd"/> prompt belonging to the local human player
    /// (for Live Tutor Surface 8 &amp; Over-the-Shoulder Hover Whisper). Never touches AI seat prompts.
    /// </summary>
    public static BotSelectionPrompt? PeekActiveLocalPrompt(Player localPlayer)
    {
        if (localPlayer == null) return null;
        return _tracker.PeekLocal(
            p => p.IsOpen,
            p => ReferenceEquals(p.Player, localPlayer));
    }

    private static bool IsLocalHumanPlayer(Player player)
    {
        try
        {
            if (LocalContext.IsMe(player)) return true;
        }
        catch { }
        RunState? rs = RunManager.Instance?.State;
        return rs != null && rs.Players.Count == 1 && ReferenceEquals(rs.Players[0], player);
    }

    /// <summary>
    /// Claims the active CardSelectCmd prompt for a remote AI player inside WaitForRemoteChoice.
    /// Checks AsyncLocal first (exact async flow), falling back to newest unclaimed open prompt for that player.
    /// </summary>
    public static BotSelectionPrompt? ClaimFor(Player player)
    {
        return _tracker.ClaimFor(
            p => p.IsOpen,
            p => p.Claimed,
            p => ReferenceEquals(p.Player, player),
            p => p.Claimed = true);
    }

    /// <summary>
    /// Records the <c>choiceId</c> reserved by <c>PlayerChoiceSynchronizer.ReserveChoiceId(player)</c>
    /// for Seat 0 while local BRB/AFK Autopilot is active, so <c>LocalAfkCardSelector</c> can relay
    /// <c>SyncLocalChoice</c> after STS2's <c>LocalSelector</c> branch skips it.
    /// </summary>
    public static void RecordReservedChoiceId(Player? player, uint choiceId)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || player == null) return;
        int localSeat = party.LocalSeat;
        bool isLocalPlayer = localSeat >= 0
            && localSeat < party.Run.Players.Count
            && ReferenceEquals(party.Run.Players[localSeat], player);
        if (!LocalAfkChoiceSyncHelper.ShouldTrackReservedChoiceForAfk(party.IsLocalSeatAfkAutopilot, isLocalPlayer))
        {
            return;
        }

        _tracker.TryUpdateOpen(
            cand => cand.IsOpen,
            cand => !cand.LocalChoiceSynced && !cand.HasReservedChoiceId && ReferenceEquals(cand.Player, player),
            cand =>
            {
                cand.HasReservedChoiceId = true;
                cand.ReservedChoiceId = choiceId;
            });
    }

    public static void Install(Harmony h)
    {
        Type ctx = typeof(PlayerChoiceContext);
        Type prefs = typeof(CardSelectorPrefs);
        Type player = typeof(Player);
        Type cards = typeof(IReadOnlyList<CardModel>);
        int patched = 0;

        void P(string method, string prefix, params Type[] sig)
        {
            try
            {
                MethodInfo? target = AccessTools.Method(typeof(CardSelectCmd), method, sig);
                if (target == null)
                {
                    string sigText = string.Join(", ", sig.Select(t => t.Name));
                    Log.Warn($"BotSelectionCapture target missing: {typeof(CardSelectCmd).FullName}.{method}({sigText})");
                    return;
                }
                h.Patch(target,
                    prefix: new HarmonyMethod(typeof(BotSelectionCapture).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static)),
                    postfix: new HarmonyMethod(typeof(BotSelectionCapture).GetMethod(nameof(Post), BindingFlags.NonPublic | BindingFlags.Static)),
                    finalizer: new HarmonyMethod(typeof(BotSelectionCapture).GetMethod(nameof(Final), BindingFlags.NonPublic | BindingFlags.Static)));
                patched++;
            }
            catch (Exception e)
            {
                Log.Warn($"BotSelectionCapture patch CardSelectCmd.{method} failed: {e.Message}");
            }
        }

        P(nameof(CardSelectCmd.FromChooseACardScreen), nameof(PreChooseACard), ctx, cards, player, typeof(bool));
#if STS2_V0111
        P(nameof(CardSelectCmd.FromChooseABundleScreen), nameof(PreChooseABundleV0111), player, typeof(IReadOnlyList<IReadOnlyList<CardModel>>));
#else
        P(nameof(CardSelectCmd.FromChooseABundleScreen), nameof(PreChooseABundle), player, typeof(IReadOnlyList<IReadOnlyList<CardModel>>), typeof(bool));
#endif
        P(nameof(CardSelectCmd.FromSimpleGridForRewards), nameof(PreSimpleGridForRewards), ctx, typeof(List<CardCreationResult>), player, prefs);
        P(nameof(CardSelectCmd.FromSimpleGrid), nameof(PreSimpleGrid), ctx, cards, player, prefs);
        P(nameof(CardSelectCmd.FromCombatPile), nameof(PreCombatPile), ctx, typeof(CardPile), player, prefs);
        P(nameof(CardSelectCmd.FromCombatPile), nameof(PreCombatPileFiltered), ctx, typeof(CardPile), player, prefs, typeof(Func<CardModel, bool>));
        P(nameof(CardSelectCmd.FromDeckForUpgrade), nameof(PreDeckForUpgrade), player, prefs);
        P(nameof(CardSelectCmd.FromDeckForTransformation), nameof(PreDeckForTransformation), player, prefs, typeof(Func<CardModel, CardTransformation>));
        P(nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantment), player, typeof(EnchantmentModel), typeof(int), prefs);
        P(nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantmentFiltered), player, typeof(EnchantmentModel), typeof(int), typeof(Func<CardModel, bool>), prefs);
        P(nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantmentCards), cards, typeof(EnchantmentModel), typeof(int), prefs);
        // FromDeckGeneric before FromDeckForRemoval so inner call isn't inlined unpatched
        P(nameof(CardSelectCmd.FromDeckGeneric), nameof(PreDeckGeneric), player, prefs, typeof(Func<CardModel, bool>), typeof(Func<CardModel, int>));
        P(nameof(CardSelectCmd.FromDeckForRemoval), nameof(PreDeckForRemoval), player, prefs, typeof(Func<CardModel, bool>));
        P(nameof(CardSelectCmd.FromHand), nameof(PreHand), ctx, player, prefs, typeof(Func<CardModel, bool>), typeof(AbstractModel));
        P(nameof(CardSelectCmd.FromHandForDiscard), nameof(PreHandForDiscard), ctx, player, prefs, typeof(Func<CardModel, bool>), typeof(AbstractModel));
        P(nameof(CardSelectCmd.FromHandForUpgrade), nameof(PreHandForUpgrade), ctx, player, typeof(AbstractModel));

        Log.Info($"BotSelectionCapture installed {patched}/16 CardSelectCmd.From* hooks for AI seats");
    }

    private static BotSelectionPrompt? Enter(CardSelectEntry entry, Player? player, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? scope)
    {
        scope = null;
        AiPartyRun? party = AiPartyRun.Current;
        bool isAiSeat = party != null && player != null && party.IsSeatAiControlled(party.SeatOf(player));
        bool isLocalHuman = !isAiSeat
            && !Entry.IsSmokeTest
            && player != null
            && (party == null || !party.IsLocalSeatAfkAutopilot)
            && IsLocalHumanPlayer(player);

        if (!isAiSeat && !isLocalHuman) return null;

        BotSelectionPrompt? previous = _tracker.GetActive(isLocalHuman);
        BotSelectionPrompt prompt;
        bool created;
        if (previous != null && previous.Task == null
            && (previous.AwaitingInner == entry || previous.AwaitingInner2 == entry)
            && (player == null || ReferenceEquals(previous.Player, player)))
        {
            prompt = previous;
            prompt.AwaitingInner = CardSelectEntry.None;
            prompt.AwaitingInner2 = CardSelectEntry.None;
            created = false;
        }
        else
        {
            if (player == null) return null;
            prompt = new BotSelectionPrompt { Serial = ++_serial, Entry = entry, Player = player };
            created = true;
        }
        prompt.InnerEntry = entry;
        scope = _tracker.Push(prompt, created, isLocalHuman);
        return prompt;
    }

    private static void Post(object __result, SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        if (__state == null) return;
        if (__state.Created && __state.Prompt != null)
        {
            __state.Prompt.Task = __result as Task;
            if (__state.Prompt.IsOpen && !__state.Prompt.Claimed)
            {
                _tracker.RegisterOpen(__state.Prompt, __state.IsLocal, p => p.IsOpen);
            }
        }
        _tracker.RestoreScope(__state);
    }

    private static Exception? Final(SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state, Exception? __exception)
    {
        _tracker.RestoreScope(__state);
        return __exception;
    }

    private static void SetContext(BotSelectionPrompt p, PlayerChoiceContext? context, AbstractModel? explicitSource)
    {
        p.ChoiceContext = context;
        p.ContextKind = KindOf(context, p.Player);
        AbstractModel? source = explicitSource ?? context?.LastInvolvedModel;
        if (source == null)
        {
            source = context switch
            {
                HookPlayerChoiceContext hook => hook.Source,
                BranchingPlayerChoiceContext branching => branching.Source,
                _ => null,
            };
        }
        if (source != null) p.SourceModel = source;
    }

    private static ChoiceContextKind KindOf(PlayerChoiceContext? context, Player? chooser)
    {
        for (int depth = 0; depth < 8; depth++)
        {
            switch (context)
            {
                case null:
                    return ChoiceContextKind.None;
                case GameActionPlayerChoiceContext:
                    return ChoiceContextKind.GameAction;
                case HookPlayerChoiceContext:
                    return ChoiceContextKind.Hook;
                case BlockingPlayerChoiceContext:
                    return ChoiceContextKind.Blocking;
                case BranchingPlayerChoiceContext branching:
                {
                    PlayerChoiceContext original = branching._originalContext;
                    if (branching._createdContext != null) return ChoiceContextKind.Hook;
#if STS2_V0111
                    if (!original.OwnerId.HasValue || chooser == null || chooser.NetId == original.OwnerId)
#else
                    if (!original.OwnerId.HasValue || !original.GameActionType.HasValue || chooser == null || chooser.NetId == original.OwnerId)
#endif
                    {
                        context = original;
                        continue;
                    }
                    return ChoiceContextKind.Hook;
                }
                default:
                    return ChoiceContextKind.Other;
            }
        }
        return ChoiceContextKind.Other;
    }

    private static void SetPrefs(BotSelectionPrompt p, CardSelectorPrefs prefs)
    {
        p.HasPrefs = true;
        p.Prefs = prefs;
        p.ExpectMin = prefs.MinSelect;
        p.ExpectMax = prefs.MaxSelect;
    }

    private static Dictionary<Type, AbstractModel> ModelsByType()
    {
        if (_modelsByType != null) return _modelsByType;
        var map = new Dictionary<Type, AbstractModel>();
        foreach (AbstractModel m in ModelDb.All)
        {
            if (m is RelicModel or EventModel or CardModel or PowerModel or PotionModel)
            {
                map.TryAdd(m.GetType(), m);
            }
        }
        _modelsByType = map;
        return map;
    }

    private static AbstractModel? InferDeckSourceModel(Player? player, AbstractModel? hint = null)
    {
        if (hint != null) return hint;
        try
        {
            var models = ModelsByType();
            StackFrame[] frames = new StackTrace(false).GetFrames();
            for (int i = 0; i < frames.Length; i++)
            {
                Type? t = frames[i].GetMethod()?.DeclaringType;
                if (t == null) continue;
                while (t.DeclaringType != null) t = t.DeclaringType;
                if (t == typeof(BotSelectionCapture) || t == typeof(CardSelectCmd)) continue;
                if (typeof(RestSiteOption).IsAssignableFrom(t) || typeof(MerchantEntry).IsAssignableFrom(t) || typeof(Reward).IsAssignableFrom(t))
                    return null;
                if (models.TryGetValue(t, out AbstractModel? found)) return found;
            }
            if (player?.RunState?.CurrentRoom is EventRoom)
            {
                return RunManager.Instance?.EventSynchronizer?.GetEventForPlayer(player);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"BotSelectionCapture.InferDeckSourceModel failed: {e.Message}");
        }
        return null;
    }

    // ---- Harmony prefixes (parameter names match CardSelectCmd exactly) ----

    private static void PreChooseACard(PlayerChoiceContext context, IReadOnlyList<CardModel> cards, Player player, bool canSkip, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.ChooseACardScreen, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.ChooseACard;
        p.CanSkip = canSkip;
        p.GivenCards = cards;
        p.ExpectMin = 0;
        p.ExpectMax = 1;
        SetContext(p, context, null);
    }

    private static void PreChooseABundleV0111(Player player, IReadOnlyList<IReadOnlyList<CardModel>> bundles, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state) =>
        PreChooseABundle(player, bundles, canSkip: false, out __state);

    private static void PreChooseABundle(Player player, IReadOnlyList<IReadOnlyList<CardModel>> bundles, bool canSkip, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        // Local human NChooseABundleSelectionScreen is detected directly on NOverlayStack as native
        // DecisionKind.Bundle (just like NChooseARelicSelection / NCardRewardSelectionScreen) so it never
        // collides with CardSelectKind.ChooseACard. Still capture for AI seats so virtual peers pick bundles.
        AiPartyRun? party = AiPartyRun.Current;
        bool isAiSeat = party != null && player != null && party.IsSeatAiControlled(party.SeatOf(player));
        if (!isAiSeat)
        {
            __state = null;
            return;
        }
        BotSelectionPrompt? p = Enter(CardSelectEntry.ChooseACardScreen, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.ChooseACard;
        p.IsBundle = true;
        p.CanSkip = canSkip;
        p.GivenBundles = bundles;
        var reps = new List<CardModel>(bundles?.Count ?? 0);
        if (bundles != null)
        {
            for (int i = 0; i < bundles.Count; i++)
            {
                IReadOnlyList<CardModel>? b = bundles[i];
                if (b != null && b.Count > 0) reps.Add(b[0]);
            }
        }
        p.GivenCards = reps;
        p.ExpectMin = 0;
        p.ExpectMax = 1;
        p.SourceModel = InferDeckSourceModel(player);
    }

    private static void PreSimpleGridForRewards(PlayerChoiceContext context, List<CardCreationResult> cards, Player player, CardSelectorPrefs prefs, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.SimpleGridForRewards, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.SimpleGridRewards;
        p.GivenResults = cards;
        SetPrefs(p, prefs);
        SetContext(p, context, null);
    }

    private static void PreSimpleGrid(PlayerChoiceContext context, IReadOnlyList<CardModel> cardsIn, Player player, CardSelectorPrefs prefs, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.SimpleGrid, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.SimpleGrid;
        p.GivenCards = cardsIn;
        SetPrefs(p, prefs);
        SetContext(p, context, null);
    }

    private static void PreCombatPile(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.CombatPile, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.CombatPile;
        p.Pile = pile;
        p.PileType = pile?.Type;
        SetPrefs(p, prefs);
        SetContext(p, context, null);
        p.AwaitingInner = CardSelectEntry.CombatPileFiltered;
    }

    private static void PreCombatPileFiltered(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.CombatPileFiltered, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.CombatPile;
        p.Pile = pile;
        p.PileType = pile?.Type;
        p.HasFilter = filter != null && p.Entry == CardSelectEntry.CombatPileFiltered;
        p.Filter = p.HasFilter ? filter : null;
        SetPrefs(p, prefs);
        SetContext(p, context, null);
    }

    private static void PreDeckForUpgrade(Player player, CardSelectorPrefs prefs, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.DeckForUpgrade, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.DeckUpgrade;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        SetPrefs(p, prefs);
        p.SourceModel ??= InferDeckSourceModel(player);
    }

    private static void PreDeckForTransformation(Player player, CardSelectorPrefs prefs, Func<CardModel, CardTransformation>? cardToTransformation, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.DeckForTransformation, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.DeckTransform;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.CardToTransformation = cardToTransformation;
        SetPrefs(p, prefs);
        p.SourceModel ??= InferDeckSourceModel(player, cardToTransformation?.Target as AbstractModel);
    }

    private static void PreDeckForEnchantment(Player player, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.DeckForEnchantment, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.DeckEnchant;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.Enchantment = enchantment;
        p.EnchantmentAmount = amount;
        SetPrefs(p, prefs);
        p.SourceModel ??= InferDeckSourceModel(player) ?? enchantment;
        p.AwaitingInner = CardSelectEntry.DeckForEnchantmentFiltered;
    }

    private static void PreDeckForEnchantmentFiltered(Player player, EnchantmentModel enchantment, int amount, Func<CardModel?, bool>? additionalFilter, CardSelectorPrefs prefs, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.DeckForEnchantmentFiltered, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.DeckEnchant;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.Enchantment = enchantment;
        p.EnchantmentAmount = amount;
        p.HasFilter = additionalFilter != null;
        SetPrefs(p, prefs);
        p.SourceModel ??= InferDeckSourceModel(player) ?? enchantment;
        p.AwaitingInner = CardSelectEntry.DeckForEnchantmentCards;
    }

    private static void PreDeckForEnchantmentCards(IReadOnlyList<CardModel> cards, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        Player? owner = cards != null && cards.Count > 0 ? cards[0].Owner : null;
        BotSelectionPrompt? p = Enter(CardSelectEntry.DeckForEnchantmentCards, owner, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.DeckEnchant;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.Enchantment = enchantment;
        p.EnchantmentAmount = amount;
        p.GivenCards = cards;
        SetPrefs(p, prefs);
        p.SourceModel ??= InferDeckSourceModel(owner) ?? enchantment;
    }

    private static void PreDeckForRemoval(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.DeckForRemoval, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.DeckRemoval;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.HasFilter = filter != null;
        SetPrefs(p, prefs);
        p.SourceModel ??= InferDeckSourceModel(player);
        p.AwaitingInner = CardSelectEntry.DeckGeneric;
    }

    private static void PreDeckGeneric(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, Func<CardModel, int>? sortingOrder, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.DeckGeneric, player, out __state);
        if (p == null) return;
        if (p.Entry == CardSelectEntry.DeckGeneric)
        {
            p.Kind = CardSelectKind.DeckGeneric;
            p.HasFilter = filter != null;
        }
        p.Filter = filter;
        p.SortingOrder = sortingOrder;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        SetPrefs(p, prefs);
        p.SourceModel ??= InferDeckSourceModel(player);
    }

    private static void PreHand(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.Hand, player, out __state);
        if (p == null) return;
        if (p.Entry == CardSelectEntry.Hand) p.Kind = CardSelectKind.Hand;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
        p.HasFilter = filter != null;
        p.Filter = filter;
        SetPrefs(p, prefs);
        SetContext(p, context, source);
    }

    private static void PreHandForDiscard(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.HandForDiscard, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.HandDiscard;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
        p.HasFilter = filter != null;
        p.Filter = filter;
        SetPrefs(p, prefs);
        SetContext(p, context, source);
        p.AwaitingInner = CardSelectEntry.Hand;
    }

    private static void PreHandForUpgrade(PlayerChoiceContext context, Player player, AbstractModel source, out SelectionCaptureTracker<BotSelectionPrompt>.CaptureScope? __state)
    {
        BotSelectionPrompt? p = Enter(CardSelectEntry.HandForUpgrade, player, out __state);
        if (p == null) return;
        p.Kind = CardSelectKind.HandUpgrade;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
        p.ExpectMin = 1;
        p.ExpectMax = 1;
        SetContext(p, context, source);
    }

    // ---- Candidate reconstruction, rules, and wire PlayerChoiceResult encoding (exact SpireHost parity) ----

    public static List<CardModel> RebuildCandidates(BotSelectionPrompt p)
    {
        Player player = p.Player;
        switch (p.InnerEntry)
        {
            case CardSelectEntry.ChooseACardScreen:
                return p.GivenCards != null ? new List<CardModel>(p.GivenCards) : new List<CardModel>();
            case CardSelectEntry.SimpleGridForRewards:
                return p.GivenResults != null ? p.GivenResults.Select(c => c.Card).ToList() : new List<CardModel>();
            case CardSelectEntry.SimpleGrid:
                return p.GivenCards != null ? p.GivenCards.ToList() : new List<CardModel>();
            case CardSelectEntry.CombatPileFiltered:
            {
                if (p.Pile == null) return new List<CardModel>();
                Func<CardModel, bool>? filter = p.Filter;
                IEnumerable<CardModel> enumerable = filter == null ? p.Pile.Cards : p.Pile.Cards.Where(filter).ToList();
                if (p.Pile.Type == MegaCrit.Sts2.Core.Entities.Cards.PileType.Draw)
                {
                    enumerable = enumerable.OrderBy(x => x.Rarity).ThenBy(x => x);
                }
                return enumerable.ToList();
            }
            case CardSelectEntry.DeckForUpgrade:
                return MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck.GetPile(player).Cards.Where(c => c.IsUpgradable).ToList();
            case CardSelectEntry.DeckForTransformation:
                return MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck.GetPile(player).Cards.Where(c => c.Type != CardType.Quest && c.IsTransformable).ToList();
            case CardSelectEntry.DeckForEnchantmentCards:
            {
                IReadOnlyList<CardModel>? cards = p.GivenCards;
                if (cards == null || cards.Count == 0) return new List<CardModel>();
                Player owner = cards[0].Owner;
                var indexMap = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck.GetPile(owner).Cards
                    .Select((card, idx) => new { card, idx })
                    .ToDictionary(x => x.card, x => x.idx);
                return cards.OrderBy(c => indexMap.TryGetValue(c, out int idx) ? idx : int.MaxValue).ToList();
            }
            case CardSelectEntry.DeckGeneric:
            {
                var source = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck.GetPile(player).Cards.ToList();
                var list = p.Filter == null ? source : source.Where(p.Filter).ToList();
                if (p.SortingOrder != null) list = list.OrderBy(p.SortingOrder).ToList();
                return list;
            }
            case CardSelectEntry.Hand:
                return MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand.GetPile(player).Cards
                    .Where(p.Filter ?? (_ => true)).ToList();
            case CardSelectEntry.HandForUpgrade:
                return MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand.GetPile(player).Cards
                    .Where(c => c.IsUpgradable).ToList();
            default:
                return new List<CardModel>();
        }
    }

    public static bool IsDeckKind(CardSelectKind kind) =>
        kind is CardSelectKind.DeckUpgrade or CardSelectKind.DeckTransform or CardSelectKind.DeckEnchant
            or CardSelectKind.DeckRemoval or CardSelectKind.DeckGeneric;

    public static BotSelectionRules ComputeRules(BotSelectionPrompt p, int n)
    {
        bool manual;
        int lo;
        int hi;
        int prefMin = p.HasPrefs ? Math.Max(0, p.Prefs.MinSelect) : 0;
        int prefMax = p.HasPrefs ? p.Prefs.MaxSelect : 0;
        switch (p.Kind)
        {
            case CardSelectKind.ChooseACard:
            case CardSelectKind.HandUpgrade:
                lo = 1; hi = 1; manual = false;
                break;
            case CardSelectKind.CombatPile:
                lo = Math.Min(prefMin, n);
                hi = Math.Min(prefMax, n);
                manual = p.Prefs.RequireManualConfirmation;
                break;
            case CardSelectKind.DeckUpgrade:
                lo = prefMax; hi = prefMax;
                manual = p.Prefs.RequireManualConfirmation;
                break;
            case CardSelectKind.DeckEnchant:
            case CardSelectKind.DeckTransform:
            case CardSelectKind.DeckRemoval:
            case CardSelectKind.DeckGeneric:
                lo = prefMin;
                hi = prefMin != prefMax ? Math.Min(prefMax, n) : prefMax;
                if (p.Kind == CardSelectKind.DeckEnchant && lo < 1) lo = 1;
                manual = p.Prefs.RequireManualConfirmation;
                break;
            default:
                lo = prefMin;
                hi = Math.Min(prefMax, n);
                manual = p.HasPrefs && p.Prefs.RequireManualConfirmation;
                break;
        }
        BotSelectionRules r = default;
        r.Cancelable = p.HasPrefs && p.Prefs.Cancelable && IsDeckKind(p.Kind);
        bool completable = lo <= hi && hi <= n;
        if (!completable)
        {
            if (r.Cancelable)
            {
                r.OnlyCancel = true;
                lo = 1; hi = 0;
            }
            else
            {
                r.SoftlockAvoided = true;
                hi = Math.Min(Math.Max(prefMax, 1), n);
                lo = hi;
            }
        }
        r.EffMin = lo;
        r.EffMax = hi;
        bool fixedCount = p.Kind is CardSelectKind.ChooseACard or CardSelectKind.HandUpgrade;
        r.NeedConfirm = !fixedCount && (manual || lo != hi);
        r.ZeroAllowed = (lo == 0 || (p.Kind == CardSelectKind.ChooseACard && p.CanSkip)) && !r.Cancelable;
        r.ContextMin = Math.Max(0, Math.Min(lo, hi));
        r.ContextMax = Math.Max(0, hi);
        if (p.Kind == CardSelectKind.ChooseACard && p.CanSkip) r.ContextMin = 0;
        return r;
    }

    public static PlayerChoiceResult EncodeAnswer(BotSelectionPrompt p, IReadOnlyList<CardModel> raw, IReadOnlyList<CardModel> picked)
    {
        switch (p.InnerEntry)
        {
            case CardSelectEntry.ChooseACardScreen:
                return PlayerChoiceResult.FromIndex(picked.Count == 0 ? -1 : IndexIn(raw, picked[0]));
            case CardSelectEntry.SimpleGridForRewards:
            case CardSelectEntry.SimpleGrid:
            {
                var indexes = new List<int>(picked.Count);
                for (int i = 0; i < picked.Count; i++)
                {
                    int idx = IndexIn(raw, picked[i]);
                    if (idx >= 0) indexes.Add(idx);
                }
                return PlayerChoiceResult.FromIndexes(indexes);
            }
            case CardSelectEntry.CombatPileFiltered:
            case CardSelectEntry.Hand:
                return PlayerChoiceResult.FromMutableCombatCards(picked);
            case CardSelectEntry.HandForUpgrade:
                return PlayerChoiceResult.FromMutableCombatCard(picked.Count == 0 ? null : picked[0]);
            case CardSelectEntry.DeckForUpgrade:
            case CardSelectEntry.DeckForTransformation:
            case CardSelectEntry.DeckForEnchantmentCards:
            case CardSelectEntry.DeckGeneric:
                return PlayerChoiceResult.FromMutableDeckCards(picked);
            default:
                return PlayerChoiceResult.FromIndex(0);
        }
    }

    private static int IndexIn(IReadOnlyList<CardModel> raw, CardModel card)
    {
        for (int i = 0; i < raw.Count; i++)
        {
            if (ReferenceEquals(raw[i], card)) return i;
        }
        return raw.Count > 0 ? 0 : -1;
    }
}
