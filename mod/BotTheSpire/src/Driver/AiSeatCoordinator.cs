using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using BotTheSpire.Brain;
using BotTheSpire.Driver.Agency;
using BotTheSpire.FilmRoom;
using BotTheSpire.Net;
using BotTheSpire.Telemetry;
using BotTheSpire.Ui;
using BotTheSpire.Voice;
using SpireHost.Driver;

namespace BotTheSpire.Driver;

/// <summary>
/// Frame-paced Godot coordinator that drives all AI seats inside an active
/// <see cref="AiPartyRun"/> (both Solo + AI and Hybrid Multiplayer with 1-3 humans + 1-3 AI)
/// across Combat, Map Votes, Campfires (Rest/Smith/Mend), Events, Shops,
/// Treasure Chests & Relics, Boss Next-Act Votes, and Remote Choices.
/// </summary>
public sealed class AiSeatCoordinator
{
    private readonly Config _cfg;
    private readonly BanterEngine _banter;
    private readonly EmergentMomentDetector _emergent;
    private readonly BotChemistryEngine _chemistry;
    private IBotBrain _brain;
    private ulong _lastStepMs;
    private int _roundRobinCursor;

    // Cross-seat human yield tracking ("Wait for Bash!" / teammate card requests) + non-blocking async TCP inference
    private const ulong SmokeTestYieldMaxMs = 7000;
    private ulong _yieldBoardSig;
    private ulong _yieldStartedMs;
    private ulong _skippedYieldSig;
    private bool _hasActiveRemoteHold;
    private bool _mendPleaShown;
    private bool _runEndLogged;
    private AiPartyRun? _trackedParty;

    private ulong EffectiveHumanYieldMaxMs() => Entry.IsSmokeTest
        ? SmokeTestYieldMaxMs
        : (_cfg.HoldWaitSeconds <= 0 ? 0UL : (ulong)_cfg.HoldWaitSeconds * 1000UL);

    // Teammate banter / trash-talk / clutch-hype tracking (same-turn pwin delta, enemy kills, big block, low-HP shade, combat end, wave-on)
    private readonly struct HumanTurnSnap
    {
        public int Hand { get; init; }
        public int Energy { get; init; }
        public int Potions { get; init; }
        public int DiscardExhaust { get; init; }
        public int Block { get; init; }
    }
    private readonly Dictionary<int, HumanTurnSnap> _humanSnap = new Dictionary<int, HumanTurnSnap>();
    private int _lastPwinRound = -1;
    private float _prevCombatPwin = -1f;
    private int _prevAliveEnemyCount = -1;
    private int _lastActingAiSeat = -1;
    private int _lastActingAiRound = -1;
    private int _lastShadeRound = -1;
    private int _lastYieldSpeakerSeat = -1;
    private bool _wasInCombat;
    private bool _combatWasClose;

    // Talk Back Banter Replies: last speaking bot + per-peer cooldown + non-blocking delayed comeback queue
    private const ulong HumanBanterCooldownMs = 4000UL;
    private const ulong RecentBanterWindowMs = 25_000UL;
    private readonly struct PendingBanterComeback
    {
        public ulong ReadyAtMs { get; init; }
        public int Seat { get; init; }
        public string Message { get; init; }
        public bool IsRoast { get; init; }
        public ulong DurationMs { get; init; }
        public string Kind { get; init; }
    }
    private readonly Random _banterRng = new Random();
    private readonly Dictionary<ulong, ulong> _lastHumanBanterReplyMs = new Dictionary<ulong, ulong>();
    private readonly List<PendingBanterComeback> _pendingComebacks = new List<PendingBanterComeback>(4);
    private int _lastBanterBotSeat = -1;
    private ulong _lastBanterBotMs;
    private bool _lastBanterWasRoast;

    // 6-message rolling squad chat ring buffer + BotInsanity-scaled max-chain guardrail (1..5) for SpireGPT BANTER / CANVAS_CHAT
    private const int RecentSquadChatCapacity = 6;
    private const ulong BanterChainResetWindowMs = 14_000UL;
    private readonly object _chatHistoryLock = new object();
    private readonly Queue<string> _recentSquadChat = new Queue<string>(RecentSquadChatCapacity);
    private int _banterChainCount;
    private ulong _banterChainLastMs;

    private sealed class PendingVoicePileOn
    {
        public ulong ReadyAtMs;
        public AbstractRoom? RoomRef;
        public int SpeakerSeat;
        public int TargetSeat;
        public string EventType = "CLAPBACK";
        public string EventDetail = "";
        public string FallbackLine = "";
        public string SubjectName = "";
        public bool IsChatPileOn;
        public bool IsRoast;
        public ulong DurationMs = 4400UL;
        public float? PwinPct;
        public float? DeltaPwinPp;
        public int StepIndex = 1;
        public List<int> RemainingSeats = new List<int>(2);
        public ulong NextDelayMs = 1_800UL;
    }

    private readonly List<PendingVoicePileOn> _pendingVoicePileOns = new List<PendingVoicePileOn>(6);

    public void RecordSquadChat(string speakerLabel, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string cleanSpeaker = string.IsNullOrWhiteSpace(speakerLabel) ? "Bot" : speakerLabel.Trim();
        string cleanMsg = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (cleanMsg.Length > 72) cleanMsg = cleanMsg.Substring(0, 69).TrimEnd() + "…";
        string entry = $"{cleanSpeaker}: {cleanMsg}";
        lock (_chatHistoryLock)
        {
            while (_recentSquadChat.Count >= RecentSquadChatCapacity)
            {
                _recentSquadChat.Dequeue();
            }
            _recentSquadChat.Enqueue(entry);
        }
    }

    public string[] GetRecentSquadChatSnapshot()
    {
        lock (_chatHistoryLock)
        {
            return _recentSquadChat.Count > 0 ? _recentSquadChat.ToArray() : Array.Empty<string>();
        }
    }

    private void ClearSquadChatHistory()
    {
        lock (_chatHistoryLock)
        {
            _recentSquadChat.Clear();
        }
        _banterChainCount = 0;
        _banterChainLastMs = 0UL;
        _pendingVoicePileOns.Clear();
    }

    private void ResetBanterChain()
    {
        _banterChainCount = 0;
        _banterChainLastMs = 0UL;
    }

    public string GetSeatPersonality(int seat)
    {
        if (AiPartyRun.Current is AiPartyRun party)
        {
            return party.GetSeatPersonality(seat);
        }
        int cfgIdx = seat - 1;
        if (_cfg.AiPersonalities != null && cfgIdx >= 0 && cfgIdx < _cfg.AiPersonalities.Length)
        {
            return BotPersonality.Normalize(_cfg.AiPersonalities[cfgIdx]);
        }
        return BotPersonality.Balanced;
    }

    private Dictionary<int, string> SnapshotSeatPersonalities(AiPartyRun party)
    {
        List<int> controlled = party.GetControlledAiSeats();
        Dictionary<int, string> map = new Dictionary<int, string>(controlled.Count);
        foreach (int s in controlled)
        {
            map[s] = party.IsAiSeat(s) ? party.GetSeatPersonality(s) : BotPersonality.Balanced;
        }
        return map;
    }

    // Cached async inference state so Godot's 60 FPS main thread NEVER blocks on TCP I/O!
    private ulong _inflightSig;
    private bool _inflightAllowYield;
    private int _inflightDirectiveRev;
    private int _inflightAfkGen;
    private int _inflightLiveConfigRev;
    private Task<JointCombatChoice?>? _inflightTask;
    public int LiveConfigRevision { get; private set; }

    /// <summary>
    /// Invalidates cached async inference and yield state whenever Bot Temperature (T), Max Regret Cap (ε), or per-seat
    /// personality changes live mid-run. When <paramref name="abortPendingTelegraph"/> is true
    /// (e.g. switching to Pure GM), silently cancels any uncommitted 1.5s telegraph so a previously
    /// queued Gremlin/Clown move cannot fire after Pure GM was selected.
    /// </summary>
    public void NotifyLiveConfigChanged(bool abortPendingTelegraph = false)
    {
        LiveConfigRevision++;
        _inflightTask = null;
        _inflightSig = 0;
        _cachedYieldSig = 0;
        if (abortPendingTelegraph && _agencyTelegraphPending)
        {
            _agencyTelegraphPending = false;
            _agencyTelegraphBoardSig = 0;
            _agencyTelegraphUntilMs = 0;
            if (Directives.ManualHoldRequested && Directives.ManualHoldIsTelegraph)
            {
                Directives.ClearManualHold();
                StatusBanner = "";
            }
        }
    }
    private ulong _cachedYieldSig;
    private JointCombatChoice _cachedYieldChoice;

    // J6.4 "BRB — AI Take the Wheel" (Local Seat 0 AFK Autopilot) state
    private int _afkGeneration;
    private IDisposable? _localCardSelectorScope;
    private bool _localRewardInFlight;
    private bool _localCardRewardInFlight;
    private bool _localRestInFlight;
    private ulong _localRestRetryAfterMs;
    private int _localRestConsecutiveFailures;
    private ulong _localRestActedAtMs;
    private ulong _lastUpgradeSelectMs;
    private bool _localChestOpening;
    private bool _localEventInFlight;
    private ulong _lastLocalProceedMs;
    private ulong _localEventLastActMs;
    private ulong _lastFtueDismissMs;
    private Player? _pendingLocalMendTarget;
    private ulong _telegraphedCombatSig;
    private ulong _telegraphedCombatExecMs;
    private JointCombatChoice _telegraphedCombatChoice;

    // Human-Like Models Phase 1: Beat 1 Telegraph vs. Silent Crime counter-ping window
    private bool _agencyTelegraphPending;
    private ulong _agencyTelegraphBoardSig;
    private ulong _agencyTelegraphUntilMs;
    private JointCombatChoice _agencyTelegraphChoice;
    private readonly Random _agencyRng = new Random();

    public BotDirectiveState Directives { get; } = new BotDirectiveState();
    public ActionEpisodeBuffer ActionEpisodes { get; } = new ActionEpisodeBuffer();
    public NegotiationGate Negotiations { get; } = new NegotiationGate();
    public SquadSuperlativesTracker Superlatives { get; } = new SquadSuperlativesTracker();
    public BotRelationshipTracker Relationships { get; } = new BotRelationshipTracker();
    public string StatusBanner { get; private set; } = "";
    public AiSpeechBubbleOverlay? Bubbles { get; set; }
    public SquadSuperlativesOverlay? SuperlativesOverlay { get; set; }
    public AutopilotProbOverlay? AutopilotProbOverlay { get; set; }
    public Action<int, string, string>? OnActivity { get; set; }

    /// <summary>True while AFK Autopilot is actively driving the local Host seat.</summary>
    public bool IsLocalSeatAfkAutopilot => AiPartyRun.Current?.IsLocalSeatAfkAutopilot == true;

    /// <summary>Toggles AFK Autopilot for the local Host seat and returns the new active state.</summary>
    public bool ToggleLocalSeatAfkAutopilot()
    {
        SetLocalSeatAfkAutopilot(!IsLocalSeatAfkAutopilot);
        return IsLocalSeatAfkAutopilot;
    }

    /// <summary>
    /// Hands the local Host seat (Seat 0) over to the AI brain or immediately reclaims human control.
    /// Safe in BOTH Solo+Bots and Hybrid Steam/ENet Multiplayer runs.
    /// </summary>
    public void SetLocalSeatAfkAutopilot(bool enabled)
    {
        if (BubbleSyncProtocol.IsClientDisplayMode)
        {
            DisposeLocalCardSelector();
            return;
        }

        AiPartyRun? party = AiPartyRun.Current;
        RunManager? rm = RunManager.Instance;
        if (party == null || rm == null || !rm.IsInProgress || party.Run.IsGameOver)
        {
            DisposeLocalCardSelector();
            if (party != null && party.IsLocalSeatAfkAutopilot)
            {
                party.SetLocalSeatAfkAutopilot(false);
            }
            return;
        }

        if (party.IsLocalSeatAfkAutopilot == enabled) return;

        int localSeat = party.LocalSeat;
        if (localSeat < 0 || localSeat >= party.Run.Players.Count || party.IsAiSeat(localSeat))
        {
            return;
        }

        // Bump generation immediately so any in-flight async Seat 0 decision is discarded cleanly!
        _afkGeneration++;
        _inflightTask = null;
        _inflightSig = 0;
        _cachedYieldSig = 0;
        _telegraphedCombatSig = 0;
        _shopInFlight.Remove(localSeat);
        _treasureVoteInFlight.Remove(localSeat);
        _mapVoteInFlight.Remove(localSeat);
        _localCardRewardInFlight = false;
        _localRestInFlight = false;
        _localRestRetryAfterMs = 0;
        _localRestConsecutiveFailures = 0;
        _localRestActedAtMs = 0;
        _lastUpgradeSelectMs = 0;
        _localEventInFlight = false;
        _pendingLocalMendTarget = null;
        AutopilotProbOverlay?.Clear();

        Player localPlayer = party.Run.Players[localSeat];
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        if (enabled)
        {
            party.SetLocalSeatAfkAutopilot(true);
            InstallLocalCardSelector(party, rm, localSeat);

            // Cancel any in-progress local card drag/hover cleanly if toggling mid-combat
            try { NPlayerHand.Instance?.CancelAllCardPlay(); } catch { }

            // If no other live humans remain, release any pending hold/yield immediately
            if (party.GetControlledHumanSeats().Count == 0)
            {
                bool clearedHold = Directives.ClearManualHold();
                StatusBanner = "";
                ClearHoldState(party);
                if (clearedHold) BroadcastDirectivesIfHybrid(party);
            }

            // Pop hilarious in-character 3D announcement (+ Act 2+ starter-deck roast!) over Seat 0
            int actNum = party.Run.CurrentActIndex + 1;
            string line = _banter.PickAfkEngageLine(localPlayer, actNum, out bool isDeckRoast);
            ulong durMs = isDeckRoast ? Math.Max(7000UL, _cfg.EffectiveRoastDurationMs) : 4500UL;
            ShowAfkSeatBubble(party, localPlayer, localSeat, charEntry, line, durMs, isRoast: isDeckRoast);
            EmitActivity(party, localSeat, charEntry, line);
            Log.Info($"[AFK] Engaged AFK Autopilot on S{localSeat} ({charEntry}, act={actNum}, deckRoast={isDeckRoast}): {line}");
        }
        else
        {
            party.SetLocalSeatAfkAutopilot(false);
            DisposeLocalCardSelector();
            _localRewardInFlight = false;
            _localEventLastActMs = 0;
            UpdateHumanSnaps(party.Run, party);

            string backLine = _banter.PickAfkReturnLine();
            ShowAfkSeatBubble(party, localPlayer, localSeat, charEntry, backLine, 4800UL, isRoast: false);
            EmitActivity(party, localSeat, charEntry, backLine);
            Log.Info($"[AFK] Reclaimed human control on S{localSeat} ({charEntry}): {backLine}");
        }
    }

    private void ShowAfkSeatBubble(
        AiPartyRun party,
        Player localPlayer,
        int localSeat,
        string charEntry,
        string message,
        ulong durationMs,
        bool isRoast)
    {
        if (string.IsNullOrEmpty(message) || Entry.IsSmokeTest) return;
        Bubbles?.ShowCallout(localPlayer, localSeat, message, durationMs, isRoast);
        if (party.IsHybridMultiplayer)
        {
            BubbleSyncProtocol.BroadcastBubble(
                localSeat,
                charEntry,
                message,
                isHold: false,
                holdDurationSec: durationMs / 1000.0,
                isRoast: isRoast);
        }
    }

    private void InstallLocalCardSelector(AiPartyRun party, RunManager rm, int localSeat)
    {
        DisposeLocalCardSelector();
        try
        {
            LocalAfkCardSelector selector = new LocalAfkCardSelector(this, party, localSeat);
#if STS2_V0111
            _localCardSelectorScope = CardSelectCmd.UseSelector(selector, localOnly: true);
#else
            _localCardSelectorScope = rm.CardSelectorStack?.UseLocalSelector(selector);
#endif
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] Failed to install LocalAfkCardSelector: {e.Message}");
        }
    }

    private void DisposeLocalCardSelector()
    {
        IDisposable? scope = _localCardSelectorScope;
        _localCardSelectorScope = null;
        if (scope != null)
        {
            try { scope.Dispose(); } catch { }
        }
    }

    /// <summary>Silently clears local AFK Autopilot &amp; selector scope on run cleanup/detach.</summary>
    public void ClearLocalAfkAutopilot()
    {
        _afkGeneration++;
        DisposeLocalCardSelector();
        _localRewardInFlight = false;
        _localCardRewardInFlight = false;
        _localRestInFlight = false;
        _localRestRetryAfterMs = 0;
        _localRestConsecutiveFailures = 0;
        _localRestActedAtMs = 0;
        _lastUpgradeSelectMs = 0;
        _localChestOpening = false;
        _localEventInFlight = false;
        _lastLocalProceedMs = 0;
        _pendingLocalMendTarget = null;
        _inflightTask = null;
        _inflightSig = 0;
        _cachedYieldSig = 0;
        _telegraphedCombatSig = 0;
        AutopilotProbOverlay?.Clear();
    }

    /// <summary>
    /// STS2 <see cref="MegaCrit.Sts2.Core.TestSupport.ICardSelector"/> installed as the local selector
    /// ONLY while AFK Autopilot is active. Intercepts all 15 <see cref="CardSelectCmd"/> overloads for
    /// Seat 0 without opening blocking UI screens, scores picks off-thread via SpireNet, and explicitly
    /// invokes <see cref="PlayerChoiceSynchronizer.SyncLocalChoice"/> for any reserved multiplayer choice ID
    /// (STS2's <c>LocalSelector</c> branch skips <c>SyncLocalChoice</c> in IL, which otherwise deadlocks
    /// remote Steam/ENet peers waiting on <c>WaitForRemoteChoice</c>).
    /// </summary>
    private sealed class LocalAfkCardSelector : MegaCrit.Sts2.Core.TestSupport.ICardSelector
    {
        private sealed class CompletionBox
        {
            public int Done;
        }

        private readonly AiSeatCoordinator _coord;
        private readonly AiPartyRun _party;
        private readonly int _seat;

        public LocalAfkCardSelector(AiSeatCoordinator coord, AiPartyRun party, int seat)
        {
            _coord = coord;
            _party = party;
            _seat = seat;
        }

        private void SyncLocalChoiceIfNeeded(
            Player localPlayer,
            BotSelectionPrompt? prompt,
            IReadOnlyList<CardModel> raw,
            IReadOnlyList<CardModel> sanitized)
        {
            if (prompt == null) return;
            RunManager? rm = RunManager.Instance;
            bool isMp = rm?.NetService != null && rm.NetService.Type != NetGameType.Singleplayer;
            if (!LocalAfkChoiceSyncHelper.ShouldSyncLocalAfkChoice(prompt.HasReservedChoiceId, prompt.LocalChoiceSynced, isMp))
            {
                return;
            }
            prompt.LocalChoiceSynced = true;
            try
            {
                PlayerChoiceResult wireResult = BotSelectionCapture.EncodeAnswer(prompt, raw, sanitized);
                rm!.PlayerChoiceSynchronizer.SyncLocalChoice(localPlayer, prompt.ReservedChoiceId, wireResult);
                Log.Info($"[AFK] S{_seat} synced local choiceId={prompt.ReservedChoiceId} ({prompt.Kind}) to multiplayer peers");
            }
            catch (Exception e)
            {
                Log.Warn($"[AFK] S{_seat} SyncLocalChoice failed (choiceId={prompt.ReservedChoiceId}, kind={prompt.Kind}): {e.Message}");
            }
        }

        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            List<CardModel> optList = options != null ? new List<CardModel>(options) : new List<CardModel>();
            Player localPlayer = _party.Run.Players[_seat];
            BotSelectionPrompt? prompt = BotSelectionCapture.ClaimFor(localPlayer);
            if (optList.Count == 0)
            {
                SyncLocalChoiceIfNeeded(localPlayer, prompt, optList, Array.Empty<CardModel>());
                return Task.FromResult<IEnumerable<CardModel>>(Array.Empty<CardModel>());
            }

            var (effMin, effMax) = LocalAfkChoiceSyncHelper.ComputeSafeSelectionRange(optList.Count, minSelect, maxSelect);
            List<CardModel> raw;
            if (prompt != null)
            {
                try
                {
                    raw = BotSelectionCapture.RebuildCandidates(prompt);
                    if (raw.Count == 0) raw = new List<CardModel>(optList);
                }
                catch
                {
                    raw = new List<CardModel>(optList);
                }
            }
            else
            {
                raw = new List<CardModel>(optList);
            }

            if (prompt != null && _coord._brain is TcpBrain tcp)
            {
                TaskCompletionSource<IEnumerable<CardModel>> tcs = new TaskCompletionSource<IEnumerable<CardModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
                _coord._cardSelectInFlight++;
                CompletionBox done = new CompletionBox();
                StepLocalCardSelectAsync(tcp, localPlayer, prompt, raw, optList, effMin, effMax, new List<CardModel>(4), stepGuard: 0, done, tcs);
                return tcs.Task;
            }

            List<CardModel> fallback = SanitizeSelection(PickHeuristicLocalCards(prompt, optList, effMin, effMax), optList, effMin, effMax);
            SyncLocalChoiceIfNeeded(localPlayer, prompt, raw, fallback);
            string names = fallback.Count > 0 ? string.Join(", ", fallback.Select(c => c.Title)) : "none";
            _party.LocalSeatLastActionText = $"[AFK] Picked {names}";
            Log.Info($"[AFK] S{_seat} LocalCardSelect (fallback) -> {names}");
            return Task.FromResult<IEnumerable<CardModel>>(fallback);
        }

        public CardRewardSelection GetSelectedCardReward(
            IReadOnlyList<CardCreationResult> options,
            IReadOnlyList<CardRewardAlternative> alternatives)
        {
            try
            {
                if (options == null || options.Count == 0)
                {
                    return alternatives != null && alternatives.Count > 0
                        ? new CardRewardSelection { alternative = alternatives[0] }
                        : default;
                }
                CardModel best = options[0].Card;
                int bestScore = int.MinValue;
                for (int i = 0; i < options.Count; i++)
                {
                    CardModel c = options[i].Card;
                    int score = c.Rarity switch
                    {
                        CardRarity.Rare => 30,
                        CardRarity.Uncommon => 20,
                        CardRarity.Common => 10,
                        _ => 5,
                    };
                    if (score > bestScore) { bestScore = score; best = c; }
                }
                return new CardRewardSelection { card = best };
            }
            catch
            {
                return options != null && options.Count > 0 ? new CardRewardSelection { card = options[0].Card } : default;
            }
        }

        private void StepLocalCardSelectAsync(
            TcpBrain tcp,
            Player localPlayer,
            BotSelectionPrompt prompt,
            List<CardModel> raw,
            List<CardModel> validOptions,
            int effMin,
            int effMax,
            List<CardModel> picked,
            int stepGuard,
            CompletionBox done,
            TaskCompletionSource<IEnumerable<CardModel>> tcs)
        {
            void Finish(List<CardModel> finalPicked, string tag)
            {
                if (!LocalAfkChoiceSyncHelper.TryClaimCompletion(ref done.Done)) return;
                _coord._cardSelectInFlight = Math.Max(0, _coord._cardSelectInFlight - 1);
                List<CardModel> sanitized = SanitizeSelection(finalPicked, validOptions, effMin, effMax);
                // Sync strictly BEFORE completing tcs so remote peers receive PlayerChoiceMessage
                // before STS2 sends ResumeActionAfterPlayerChoice!
                SyncLocalChoiceIfNeeded(localPlayer, prompt, raw, sanitized);
                string names = sanitized.Count > 0 ? string.Join(", ", sanitized.Select(c => c.Title)) : tag;
                _party.LocalSeatLastActionText = $"[AFK] {prompt.Kind}: {names}";
                Log.Info($"[AFK] S{_seat} LocalCardSelect ({prompt.Kind}) -> {names} ({tag})");
                if (prompt.Kind is CardSelectKind.DeckUpgrade or CardSelectKind.DeckRemoval or CardSelectKind.DeckEnchant && sanitized.Count > 0)
                {
                    string verb = prompt.Kind switch
                    {
                        CardSelectKind.DeckUpgrade => "upgraded",
                        CardSelectKind.DeckRemoval => "removed",
                        CardSelectKind.DeckEnchant => "enchanted",
                        _ => "picked",
                    };
                    _coord.EmitActivity(_party, _seat, localPlayer.Character.Id.Entry, $"[AFK] {verb} {names}");
                }
                tcs.TrySetResult(sanitized);
            }

            try
            {
                if (AiPartyRun.Current != _party || stepGuard > raw.Count + 6)
                {
                    Finish(PickHeuristicLocalCards(prompt, validOptions, effMin, effMax), "fallback");
                    return;
                }

                var (frame, actions) = tcp.EncodeCardSelectOnMainThread(
                    _party.Run, prompt, _seat, raw, picked,
                    out List<CardModel> encOptions, out List<List<CardModel>>? members, out BotSelectionRules rules);

                void ApplyChosen(LegalAction? act, string via)
                {
                    try
                    {
                        if (!act.HasValue)
                        {
                            Finish(PickHeuristicLocalCards(prompt, validOptions, effMin, effMax), "fallback");
                            return;
                        }
                        LegalAction a = act.Value;
                        if (a.Verb == Verb.Skip || a.Verb == Verb.Cancel)
                        {
                            Finish(new List<CardModel>(), a.Verb.ToString());
                            return;
                        }
                        if (a.Verb == Verb.ConfirmSelection)
                        {
                            Finish(picked, via);
                            return;
                        }
                        if (a.Verb == Verb.SelectCard)
                        {
                            CardModel? chosen = null;
                            int ord = a.Source.Index;
                            if (members != null && ord >= 0 && ord < members.Count)
                            {
                                foreach (CardModel cand in members[ord])
                                {
                                    if (!picked.Contains(cand) && validOptions.Contains(cand)) { chosen = cand; break; }
                                }
                            }
                            else if (a.Source.Object is CardModel cm && !picked.Contains(cm) && validOptions.Contains(cm))
                            {
                                chosen = cm;
                            }
                            else if (ord >= 0 && ord < encOptions.Count && !picked.Contains(encOptions[ord]) && validOptions.Contains(encOptions[ord]))
                            {
                                chosen = encOptions[ord];
                            }

                            if (chosen == null)
                            {
                                Finish(PickHeuristicLocalCards(prompt, validOptions, effMin, effMax), "fallback");
                                return;
                            }
                            picked.Add(chosen);
                            if (picked.Count >= effMax || picked.Count >= rules.EffMax)
                            {
                                Finish(picked, via);
                                return;
                            }
                            Callable.From(() => StepLocalCardSelectAsync(tcp, localPlayer, prompt, raw, validOptions, effMin, effMax, picked, stepGuard + 1, done, tcs)).CallDeferred();
                            return;
                        }
                        Finish(PickHeuristicLocalCards(prompt, validOptions, effMin, effMax), "fallback");
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"[AFK] S{_seat} LocalCardSelect ApplyChosen error (falling back): {ex.Message}");
                        Finish(PickHeuristicLocalCards(prompt, validOptions, effMin, effMax), "fallback-error");
                    }
                }

                if (actions.Count == 0)
                {
                    Finish(PickHeuristicLocalCards(prompt, validOptions, effMin, effMax), "fallback");
                    return;
                }
                if (frame == null && actions.Count == 1)
                {
                    ApplyChosen(actions[0], "auto-single");
                    return;
                }
                if (frame == null)
                {
                    Finish(PickHeuristicLocalCards(prompt, validOptions, effMin, effMax), "fallback");
                    return;
                }

                string ch = localPlayer.Character.Id.Entry;
                string promptKind = prompt.ToString();
                _ = Task.Run(() =>
                {
                    LegalAction? chosen = null;
                    try
                    {
                        chosen = tcp.ResolveCardSelectOffThread(frame, actions, ch, _seat, promptKind, ArchetypeTilt.Auto, BotPersonality.Balanced);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"[AFK] S{_seat} LocalCardSelect off-thread resolve error (falling back): {ex.Message}");
                    }
                    Callable.From(() => ApplyChosen(chosen, "SpireNet")).CallDeferred();
                });
            }
            catch (Exception ex)
            {
                Log.Warn($"[AFK] S{_seat} LocalCardSelect encode error (falling back): {ex.Message}");
                Finish(PickHeuristicLocalCards(prompt, validOptions, effMin, effMax), "fallback-error");
            }
        }

        private static List<CardModel> SanitizeSelection(List<CardModel> picked, List<CardModel> validOptions, int effMin, int effMax)
        {
            List<CardModel> res = new List<CardModel>(effMax);
            for (int i = 0; i < picked.Count && res.Count < effMax; i++)
            {
                if (validOptions.Contains(picked[i]) && !res.Contains(picked[i]))
                {
                    res.Add(picked[i]);
                }
            }
            for (int i = 0; i < validOptions.Count && res.Count < effMin; i++)
            {
                if (!res.Contains(validOptions[i]))
                {
                    res.Add(validOptions[i]);
                }
            }
            return res;
        }

        private static List<CardModel> PickHeuristicLocalCards(BotSelectionPrompt? prompt, List<CardModel> validOptions, int effMin, int effMax)
        {
            int want = effMin > 0 ? effMin : (effMax > 0 && prompt?.Kind is CardSelectKind.ChooseACard or CardSelectKind.DeckUpgrade or CardSelectKind.HandUpgrade ? 1 : 0);
            if (want <= 0) return new List<CardModel>();

            bool preferTrash = prompt?.Kind is CardSelectKind.DeckRemoval or CardSelectKind.DeckTransform or CardSelectKind.HandDiscard;
            IEnumerable<CardModel> ordered = preferTrash
                ? validOptions.OrderBy(c => c.Type == CardType.Curse ? 0 : c.Type == CardType.Status ? 1 : c.Rarity == CardRarity.Basic ? 2 : 3)
                : validOptions.OrderByDescending(c => c.Rarity == CardRarity.Rare ? 3 : c.Rarity == CardRarity.Uncommon ? 2 : c.Rarity == CardRarity.Common ? 1 : 0);
            return ordered.Take(Math.Min(want, effMax)).ToList();
        }
    }

    /// <summary>Immediately releases the current human-yield or manual-hold pause when the host or a modded friend clicks "Go ahead ▶".</summary>
    public void SkipHumanYield()
    {
        AiPartyRun? party = AiPartyRun.Current;
        int speakerSeat = _lastYieldSpeakerSeat;
        bool clearedManual = Directives.ClearManualHold();
        _skippedYieldSig = _yieldBoardSig;
        _cachedYieldSig = 0;
        _inflightTask = null;
        _inflightSig = 0;
        StatusBanner = "";
        ClearHoldState(party);
        if (clearedManual)
        {
            BroadcastDirectivesIfHybrid(party);
        }

        if (party != null)
        {
            if (speakerSeat < 0 || !party.IsAiSeat(speakerSeat) || speakerSeat >= party.Run.Players.Count || !party.Run.Players[speakerSeat].Creature.IsAlive)
            {
                speakerSeat = FirstAliveAiSeat(party, party.Run);
            }
            if (speakerSeat >= 0 && CanEmitForSeat(party, speakerSeat))
            {
                string pers = party.GetSeatPersonality(speakerSeat);
                string? line = _banter.TryWaveOnQuip(pers, out bool isRoast);
                EmitBanter(party, speakerSeat, line, isRoast: isRoast);
            }
        }
    }

    public void SendDirectiveSnapshotToPeer(ulong peerId)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || !party.IsHybridMultiplayer) return;
        BroadcastDirectivesIfHybrid(party, onlyPeerId: peerId);
    }

    private void BroadcastDirectivesIfHybrid(AiPartyRun? party, ulong? onlyPeerId = null)
    {
        if (party == null || !party.IsHybridMultiplayer) return;
        BubbleSyncProtocol.BroadcastDirectiveState(
            (int)Directives.Stance,
            (int)Directives.Potions,
            Directives.FocusEnemyName,
            Directives.ManualHoldRequested && !Directives.ManualHoldIsTelegraph,
            Directives.RequestedMendHumanSeat,
            onlyPeerId);
    }

    private void ShowDirectiveAck(AiPartyRun party, string line)
    {
        if (string.IsNullOrEmpty(line) || Entry.IsSmokeTest) return;
        RunState run = party.Run;
        int spSeat = -1;
        if (Directives.ManualHoldRequested)
        {
            // Avoid overwriting the active hold bubble on _lastYieldSpeakerSeat if another AI seat can ack
            foreach (int s in party.AiSeats)
            {
                if (s != _lastYieldSpeakerSeat && s >= 0 && s < run.Players.Count && run.Players[s].Creature.IsAlive)
                {
                    spSeat = s;
                    break;
                }
            }
            if (spSeat < 0)
            {
                int fallback = FirstAliveAiSeat(party, run);
                if (fallback >= 0 && fallback < run.Players.Count)
                {
                    EmitActivity(party, fallback, run.Players[fallback].Character.Id.Entry, line);
                }
                return;
            }
        }
        else
        {
            spSeat = FirstAliveAiSeat(party, run);
        }

        if (spSeat < 0 || spSeat >= run.Players.Count) return;
        ShowAndBroadcastCallout(party, run.Players[spSeat], spSeat, line, 3600, mirrorToActivityIfBubblesOff: true);
    }

    public void ApplyRemoteDirective(string cmd, int fromSeat)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return;
        string trimmed = cmd.Trim();
        string lower = trimmed.ToLowerInvariant();
        if (lower.StartsWith("focus_id:", StringComparison.Ordinal))
        {
            if (uint.TryParse(trimmed.Substring("focus_id:".Length).Trim(), out uint cid))
            {
                ApplyFocusEnemyById(cid, fromSeat, toggleIfSame: true);
            }
            return;
        }
        if (lower.StartsWith("focus_name:", StringComparison.Ordinal))
        {
            ApplyFocusEnemyByName(trimmed.Substring("focus_name:".Length).Trim(), fromSeat);
            return;
        }
        if (lower.StartsWith("arch:", StringComparison.Ordinal))
        {
            ApplyArchetypeHint(trimmed.Substring("arch:".Length).Trim(), fromSeat);
            return;
        }
        switch (lower)
        {
            case "wait":
                ApplyWaitCommand(fromSeat, toggleIfAlreadyHeld: true);
                break;
            case "wait:hold":
                ApplyWaitCommand(fromSeat, toggleIfAlreadyHeld: false);
                break;
            case "focus":
                ApplyFocusNextEnemy(fromSeat);
                break;
            case "focus_clear":
                ApplyClearFocus(fromSeat);
                break;
            case "stance":
                ApplyCycleStance(fromSeat);
                break;
            case "stance:safe":
                ApplySetStance(CombatStance.PlaySafe, fromSeat);
                break;
            case "stance:aggro":
                ApplySetStance(CombatStance.GoAggressive, fromSeat);
                break;
            case "stance:balanced":
                ApplySetStance(CombatStance.Balanced, fromSeat);
                break;
            case "potions":
                ApplyCyclePotions(fromSeat);
                break;
            case "potions:save":
                ApplySetPotions(PotionPolicy.SavePotions, fromSeat);
                break;
            case "potions:use":
                ApplySetPotions(PotionPolicy.UsePotions, fromSeat);
                break;
            case "potions:auto":
                ApplySetPotions(PotionPolicy.Auto, fromSeat);
                break;
            case "mend":
                ApplyMendMe(fromSeat);
                break;
        }
    }

    public void ApplyFocusEnemyById(uint combatId, int fromSeat, bool toggleIfSame = true)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
        if (cs == null) return;

        if (toggleIfSame && Directives.FocusEnemyCombatId is uint cur && cur == combatId)
        {
            ApplyClearFocus(fromSeat);
            return;
        }

        foreach (Creature e in cs.Enemies)
        {
            if (!e.IsPlayer && e.IsAlive && e.CombatId is uint cid && cid == combatId)
            {
                bool anyComplied = EvaluateDirectiveNegotiation(party, DirectiveKind.FocusTarget, fromSeat, e.Name, out string replyLine, out int replySeat);
                if (anyComplied)
                {
                    Directives.SetFocus(cid, e.Name);
                    _inflightTask = null;
                    _inflightSig = 0;
                    BroadcastDirectivesIfHybrid(party);
                }
                EmitNegotiationBubble(party, replySeat, !string.IsNullOrEmpty(replyLine) ? replyLine : $"Locked on — focusing {e.Name}!");
                Log.Info($"[Directives] Seat {fromSeat} direct-focused '{e.Name}' (id={cid}, complied={anyComplied}).");
                return;
            }
        }
    }

    public bool ApplyFocusEnemyByName(string query, int fromSeat)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || string.IsNullOrWhiteSpace(query)) return false;
        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
        if (cs == null) return false;

        string q = query.Trim();
        string qLower = q.ToLowerInvariant();
        List<Creature> living = new List<Creature>(cs.Enemies.Count);
        foreach (Creature e in cs.Enemies)
        {
            if (!e.IsPlayer && e.IsAlive && e.CombatId.HasValue)
            {
                living.Add(e);
            }
        }
        if (living.Count == 0) return false;

        Creature? match = null;
        if (qLower is "left" or "front" or "first" or "1")
        {
            match = living[0];
        }
        else if (qLower is "right" or "back" or "last")
        {
            match = living[living.Count - 1];
        }
        else if (qLower is "lowest" or "weakest" or "low")
        {
            match = living.OrderBy(e => e.CurrentHp + e.Block).First();
        }
        else if (qLower is "highest" or "strongest" or "big" or "boss")
        {
            match = living.OrderByDescending(e => e.CurrentHp + e.Block).First();
        }
        else
        {
            foreach (Creature e in living)
            {
                string name = e.Name ?? "";
                if (name.Equals(q, StringComparison.OrdinalIgnoreCase))
                {
                    match = e;
                    break;
                }
                if (match == null && name.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    match = e;
                }
            }
        }
        if (match == null || !match.CombatId.HasValue) return false;

        bool anyComplied = EvaluateDirectiveNegotiation(party, DirectiveKind.FocusTarget, fromSeat, match.Name, out string replyLine, out int replySeat);
        if (anyComplied)
        {
            Directives.SetFocus(match.CombatId, match.Name);
            _inflightTask = null;
            _inflightSig = 0;
            BroadcastDirectivesIfHybrid(party);
        }
        EmitNegotiationBubble(party, replySeat, !string.IsNullOrEmpty(replyLine) ? replyLine : $"Copy that — focusing {match.Name}!");
        Log.Info($"[Directives] Seat {fromSeat} chat-focused '{match.Name}' (id={match.CombatId}, complied={anyComplied}).");
        return true;
    }

    public void ApplyClearFocus(int fromSeat)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        Directives.ClearSeatOptOuts(DirectiveKind.FocusTarget);
        if (Directives.ClearFocus())
        {
            ShowDirectiveAck(party, "Focus cleared — free targeting.");
            _inflightTask = null;
            _inflightSig = 0;
            BroadcastDirectivesIfHybrid(party);
            Log.Info($"[Directives] Seat {fromSeat} cleared focus.");
        }
        else
        {
            ShowDirectiveAck(party, "Already on free targeting.");
        }
    }

    public void ApplySetStance(CombatStance stance, int fromSeat)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        if (stance == CombatStance.Balanced)
        {
            Directives.ClearSeatOptOuts(DirectiveKind.PlaySafe);
            Directives.ClearSeatOptOuts(DirectiveKind.GoAggressive);
            Directives.Stance = CombatStance.Balanced;
            Directives.Touch();
            ShowDirectiveAck(party, "Back to balanced play.");
            _inflightTask = null;
            _inflightSig = 0;
            BroadcastDirectivesIfHybrid(party);
            Log.Info($"[Directives] Seat {fromSeat} stance set -> {stance}.");
            return;
        }

        DirectiveKind kind = stance == CombatStance.PlaySafe ? DirectiveKind.PlaySafe : DirectiveKind.GoAggressive;
        bool anyComplied = EvaluateDirectiveNegotiation(party, kind, fromSeat, "", out string replyLine, out int replySeat);
        if (anyComplied)
        {
            Directives.Stance = stance;
            Directives.Touch();
            _inflightTask = null;
            _inflightSig = 0;
            BroadcastDirectivesIfHybrid(party);
        }
        string fallbackAck = stance == CombatStance.PlaySafe
            ? "Playing it safe — stacking Block!"
            : "Full aggro! Going for the kill!";
        EmitNegotiationBubble(party, replySeat, !string.IsNullOrEmpty(replyLine) ? replyLine : fallbackAck);
        Log.Info($"[Directives] Seat {fromSeat} stance set -> {stance} (complied={anyComplied}).");
    }

    public void ApplySetPotions(PotionPolicy policy, int fromSeat)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        if (policy == PotionPolicy.Auto)
        {
            Directives.ClearSeatOptOuts(DirectiveKind.UsePotions);
            Directives.ClearSeatOptOuts(DirectiveKind.SavePotions);
            Directives.Potions = PotionPolicy.Auto;
            Directives.Touch();
            ShowDirectiveAck(party, "Potions back on auto.");
            _inflightTask = null;
            _inflightSig = 0;
            BroadcastDirectivesIfHybrid(party);
            Log.Info($"[Directives] Seat {fromSeat} potions set -> {policy}.");
            return;
        }

        DirectiveKind kind = policy == PotionPolicy.SavePotions ? DirectiveKind.SavePotions : DirectiveKind.UsePotions;
        bool anyComplied = EvaluateDirectiveNegotiation(party, kind, fromSeat, "", out string replyLine, out int replySeat);
        if (anyComplied)
        {
            Directives.Potions = policy;
            Directives.Touch();
            _inflightTask = null;
            _inflightSig = 0;
            BroadcastDirectivesIfHybrid(party);
        }
        string fallbackAck = policy == PotionPolicy.SavePotions
            ? "Saving our potions!"
            : "Popping potions this fight!";
        EmitNegotiationBubble(party, replySeat, !string.IsNullOrEmpty(replyLine) ? replyLine : fallbackAck);
        Log.Info($"[Directives] Seat {fromSeat} potions set -> {policy} (complied={anyComplied}).");
    }

    /// <summary>
    /// Beat 1 Telegraph Counter-Ping: aborts a bot's active 1.5s pre-commit telegraph when the human
    /// pushes back ("no", "stop", "wait") before execution.
    /// </summary>
    public bool TryAbortActiveTelegraph(int fromSeat)
    {
        if (!_agencyTelegraphPending) return false;
        AiPartyRun? party = AiPartyRun.Current;
        int seat = _agencyTelegraphChoice.ActingSeat;
        _agencyTelegraphPending = false;
        _agencyTelegraphBoardSig = 0;
        _agencyTelegraphUntilMs = 0;
        if (Directives.ManualHoldRequested && Directives.ManualHoldIsTelegraph)
        {
            Directives.ClearManualHold();
            StatusBanner = "";
        }
        _inflightTask = null;
        _inflightSig = 0;
        if (party != null && seat >= 0 && seat < party.Run.Players.Count)
        {
            string pers = party.GetSeatPersonality(seat);
            string line = string.Equals(pers, BotPersonality.Stoic, StringComparison.OrdinalIgnoreCase)
                ? "Holding off."
                : "Fine, backing off.";
            ShowAndBroadcastCallout(party, party.Run.Players[seat], seat, line, 3600,
                meta: new BanterSpeechMeta { Trigger = "agency_abort", Source = "template" });
            BroadcastDirectivesIfHybrid(party);
        }
        Log.Info($"[Agency/Beat1] Seat {fromSeat} counter-pinged and aborted S{seat}'s telegraphed impulse.");
        return true;
    }

    /// <summary>
    /// Beat 2 Accountable Interrogation: matches natural-language player questions ("why did you block",
    /// "why didn't you attack", "wtf", "bro why", "?") or a direct "?" ping against the seat's 8-slot
    /// episodic action-reason ring buffer and emits a deadpan, grounded causal defense in its 3D bubble.
    /// </summary>
    public bool HandleInterrogationQuery(ulong senderPeerId, string queryText, int forcedTargetSeat = -1)
    {
        if (Entry.IsSmokeTest || string.IsNullOrWhiteSpace(queryText)) return false;
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || party.Run.IsGameOver) return false;
        RunState run = party.Run;

        int humanSeat = party.HumanSeats.Count > 0 ? party.HumanSeats[0] : 0;
        for (int i = 0; i < run.Players.Count; i++)
        {
            if (run.Players[i].NetId == senderPeerId) { humanSeat = i; break; }
        }
        string humanChar = humanSeat >= 0 && humanSeat < run.Players.Count
            ? (run.Players[humanSeat].Character?.Id.Entry ?? "IRONCLAD")
            : "IRONCLAD";
        string humanName = humanSeat >= 0 && humanSeat < run.Players.Count
            ? ResolveHumanDisplayName(party, run.Players[humanSeat], Config.FormatCharTitle(humanChar))
            : "boss";

        ulong nowMs = Time.GetTicksMsec();
        int targetSeat = forcedTargetSeat;
        if (targetSeat < 0 || !party.IsAiSeat(targetSeat))
        {
            targetSeat = ResolveMentionedAiSeat(party, run, queryText);
        }

        ActionEpisode? found;
        int matchedSeat = targetSeat;
        if (targetSeat >= 0 && targetSeat < run.Players.Count && party.IsAiSeat(targetSeat))
        {
            found = ActionEpisodes.RetrieveMostRelevantEpisode(targetSeat, queryText, nowMs);
        }
        else
        {
            List<int> aliveAi = new List<int>(party.AiSeats.Count);
            foreach (int s in party.AiSeats)
            {
                if (s >= 0 && s < run.Players.Count && run.Players[s].Creature.IsAlive)
                {
                    aliveAi.Add(s);
                }
            }
            found = ActionEpisodes.RetrieveMostRelevantAcrossSeats(aliveAi, queryText, nowMs, out matchedSeat);
        }

        if (!found.HasValue || matchedSeat < 0 || matchedSeat >= run.Players.Count)
        {
            return false;
        }

        ActionEpisode ep = found.Value;
        BotSoul soul = party.GetSeatSoul(matchedSeat);
        string defenseLine = ActionEpisodeBuffer.BuildGroundedDefenseReply(ep, soul.Personality, soul.Quirk);
        string epPromptCtx = ActionEpisodeBuffer.FormatEpisodePromptContext(ep);

        string trimmedQuery = queryText.Trim();
        if (trimmedQuery.Length > 72) trimmedQuery = trimmedQuery.Substring(0, 69) + "...";
        EmitActivity(party, humanSeat, humanChar, $"💬 “{trimmedQuery}”");
        RecordSquadChat(humanName, trimmedQuery);
        FilmRoomTracker.Instance.RecordChatLine(humanName, isHuman: true, trimmedQuery);

        Player speaker = run.Players[matchedSeat];
        string botLabel = Config.FormatCharTitle(speaker.Character?.Id.Entry);
        ShowAndBroadcastCallout(party, speaker, matchedSeat, defenseLine, 5400, mirrorToActivityIfBubblesOff: true,
            meta: new BanterSpeechMeta { Trigger = "interrogate", Source = "agency_interrogate", Prompt = epPromptCtx });
        RecordSquadChat(botLabel, defenseLine);
        FilmRoomTracker.Instance.RecordChatLine(botLabel, isHuman: false, defenseLine);
        Log.Info($"[Agency/Beat2] Interrogation '{trimmedQuery}' -> S{matchedSeat} ({epPromptCtx}) => \"{defenseLine}\"");
        return true;
    }

    private int ResolveMentionedAiSeat(AiPartyRun party, RunState run, string queryText)
    {
        if (string.IsNullOrWhiteSpace(queryText)) return -1;
        string lower = queryText.ToLowerInvariant();
        foreach (int s in party.AiSeats)
        {
            if (s < 0 || s >= run.Players.Count) continue;
            string charEntry = run.Players[s].Character?.Id.Entry ?? "";
            string charTitle = Config.FormatCharTitle(charEntry).ToLowerInvariant();
            if (!string.IsNullOrEmpty(charTitle) && lower.Contains(charTitle, StringComparison.Ordinal))
            {
                return s;
            }
            string customName = party.GetSeatDisplayName(s);
            if (!string.IsNullOrWhiteSpace(customName) && lower.Contains(customName.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            {
                return s;
            }
        }
        return -1;
    }

    private bool EvaluateDirectiveNegotiation(
        AiPartyRun party,
        DirectiveKind kind,
        int fromSeat,
        string? targetContext,
        out string primaryReply,
        out int primarySeat)
    {
        primaryReply = "";
        primarySeat = -1;
        RunState run = party.Run;

        bool forceComply = Entry.IsSmokeTest || kind is DirectiveKind.ManualHold or DirectiveKind.BalancedStance;

        int humanSeat = (fromSeat >= 0 && fromSeat < run.Players.Count && party.IsHumanSeat(fromSeat))
            ? fromSeat
            : (party.HumanSeats.Count > 0 ? party.HumanSeats[0] : 0);

        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
        float baseUrgency = ComputeLiveUrgency(run, cs, humanSeat);
        ulong nowMs = Time.GetTicksMsec();
        int chaos = _cfg.EffectivePersonalityChaos;
        bool safeMode = chaos <= BotSoul.ChaosSubtle;

        int humanHp = (humanSeat >= 0 && humanSeat < run.Players.Count) ? run.Players[humanSeat].Creature.CurrentHp : 0;
        int humanMaxHp = (humanSeat >= 0 && humanSeat < run.Players.Count) ? run.Players[humanSeat].Creature.MaxHp : 0;

        bool anyComplied = false;
        int bestPriority = -1;

        foreach (int aiSeat in party.AiSeats)
        {
            if (aiSeat < 0 || aiSeat >= run.Players.Count) continue;
            Player aiPlayer = run.Players[aiSeat];
            if (!aiPlayer.Creature.IsAlive) continue;

            BotSoul soul = party.GetSeatSoul(aiSeat);
            float seatUrgency = baseUrgency;
            if (cs != null && aiPlayer.Creature.MaxHp > 0)
            {
                int inc = EstimateIncomingDamageToSeat(cs, aiPlayer);
                float aiHpFrac = (float)aiPlayer.Creature.CurrentHp / aiPlayer.Creature.MaxHp;
                if (inc >= aiPlayer.Creature.CurrentHp + aiPlayer.Creature.Block)
                {
                    seatUrgency = MathF.Max(seatUrgency, 0.95f);
                }
                else if (aiHpFrac < 0.30f)
                {
                    seatUrgency = MathF.Max(seatUrgency, 0.78f);
                }
            }

            NegotiationRequest req = new NegotiationRequest
            {
                SeatIndex = aiSeat,
                DirectiveKind = kind,
                BotName = Config.FormatCharTitle(aiPlayer.Character?.Id.Entry),
                Personality = soul.Personality,
                OceanTag = soul.Ocean,
                Quirk = soul.Quirk,
                RelationshipScore = Relationships.GetScore(aiSeat, humanSeat),
                MoodTilt = 0f,
                Urgency = seatUrgency,
                ChaosLevel = chaos,
                SafeMode = safeMode,
                ForceComply = forceComply,
                BotHp = aiPlayer.Creature.CurrentHp,
                BotMaxHp = aiPlayer.Creature.MaxHp,
                HumanHp = humanHp,
                HumanMaxHp = humanMaxHp,
                TargetContext = targetContext ?? "",
                NowMs = nowMs,
            };

            NegotiationDecision decision = Negotiations.Evaluate(in req, _agencyRng);
            Directives.SetSeatDirectiveOptOut(aiSeat, kind, !decision.ApplyMechanicalDirective);
            if (decision.ApplyMechanicalDirective)
            {
                anyComplied = true;
            }

            // Surface the most expressive response (Refuse > CounterMend > GrumbledComply > Comply)
            int priority = decision.Outcome switch
            {
                NegotiationOutcome.Refuse => 4,
                NegotiationOutcome.CounterMend => 3,
                NegotiationOutcome.GrumbledComply => 2,
                _ => 1,
            };
            if (priority > bestPriority)
            {
                bestPriority = priority;
                primaryReply = decision.ReplyLine;
                primarySeat = aiSeat;
                _lastNegotiationPromptCtx = decision.PromptContext;
            }

            Log.Info($"[Agency/Beat3] S{aiSeat} ({decision.PromptContext}) => \"{decision.ReplyLine}\"");
        }

        return forceComply || anyComplied;
    }

    private string _lastNegotiationPromptCtx = "";

    private void EmitNegotiationBubble(AiPartyRun party, int speakerSeat, string line)
    {
        if (string.IsNullOrEmpty(line) || Entry.IsSmokeTest) return;
        RunState run = party.Run;
        if (speakerSeat >= 0 && speakerSeat < run.Players.Count && run.Players[speakerSeat].Creature.IsAlive)
        {
            ShowAndBroadcastCallout(party, run.Players[speakerSeat], speakerSeat, line, 4200, mirrorToActivityIfBubblesOff: true,
                meta: new BanterSpeechMeta { Trigger = "negotiate", Source = "agency_negotiate", Prompt = _lastNegotiationPromptCtx });
        }
        else
        {
            ShowDirectiveAck(party, line);
        }
    }

    private static float ComputeLiveUrgency(RunState run, CombatState? cs, int humanSeat)
    {
        float urgency = 0.15f;
        if (humanSeat >= 0 && humanSeat < run.Players.Count)
        {
            Creature hc = run.Players[humanSeat].Creature;
            if (hc.IsAlive && hc.MaxHp > 0)
            {
                float frac = (float)hc.CurrentHp / hc.MaxHp;
                if (frac <= 0.25f) urgency = MathF.Max(urgency, 0.90f);
                else if (frac <= 0.40f) urgency = MathF.Max(urgency, 0.60f);

                if (cs != null)
                {
                    int inc = EstimateIncomingDamageToSeat(cs, run.Players[humanSeat]);
                    if (inc >= hc.CurrentHp + hc.Block)
                    {
                        urgency = MathF.Max(urgency, 0.98f);
                    }
                    else if (inc >= hc.MaxHp * 0.35f)
                    {
                        urgency = MathF.Max(urgency, 0.72f);
                    }
                }
            }
        }
        if (run.CurrentRoom is CombatRoom cr && cr.RoomType == RoomType.Boss)
        {
            urgency = MathF.Max(urgency, 0.75f);
        }
        return Math.Clamp(urgency, 0f, 1f);
    }

    private static int EstimateIncomingDamageToSeat(CombatState cs, Player player)
    {
        int total = 0;
        Creature[] targetArr = { player.Creature };
        for (int i = 0; i < cs.Enemies.Count; i++)
        {
            Creature e = cs.Enemies[i];
            if (!e.IsAlive || e.Monster?.NextMove?.Intents == null) continue;
            IReadOnlyList<AbstractIntent> intents = e.Monster.NextMove.Intents;
            for (int k = 0; k < intents.Count; k++)
            {
                if (intents[k] is AttackIntent atk)
                {
                    try
                    {
                        int dmg = atk.GetTotalDamage(targetArr, e);
                        if (dmg > 0) total += dmg;
                    }
                    catch { }
                }
            }
        }
        return total;
    }

    /// <summary>
    /// Tilts matching AI teammate(s) toward a requested archetype hint (e.g. "Frost", "Poison", "0-Cost", "Block", "Strength").
    /// Returns true if at least one AI seat matched and updated its archetype tilt.
    /// </summary>
    public bool ApplyArchetypeHint(string archetypeHint, int fromSeat)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || string.IsNullOrWhiteSpace(archetypeHint)) return false;
        RunState run = party.Run;

        int ackSeat = -1;
        string ackArch = "";
        int updated = 0;

        foreach (int s in party.AiSeats)
        {
            if (s < 0 || s >= run.Players.Count) continue;
            Player p = run.Players[s];
            string ch = p.Character?.Id.Entry ?? "";
            string normalized = ArchetypeTilt.NormalizeArchetype(ch, archetypeHint);
            if (!ArchetypeTilt.IsActive(normalized))
            {
                // Allow "Block" <-> "Defense" aliasing across characters
                if (archetypeHint.Equals("Block", StringComparison.OrdinalIgnoreCase))
                {
                    normalized = ArchetypeTilt.NormalizeArchetype(ch, "Defense");
                }
                else if (archetypeHint.Equals("Defense", StringComparison.OrdinalIgnoreCase))
                {
                    normalized = ArchetypeTilt.NormalizeArchetype(ch, "Block");
                }
            }
            if (!ArchetypeTilt.IsActive(normalized)) continue;

            if (party.IsHybridMultiplayer)
            {
                HybridHostBridge.SetBotArchetype(p.NetId, normalized);
            }
            else
            {
                int cfgIdx = s - 1;
                if (_cfg.AiArchetypes != null && cfgIdx >= 0 && cfgIdx < _cfg.AiArchetypes.Length)
                {
                    _cfg.AiArchetypes[cfgIdx] = normalized;
                    _cfg.Save(Entry.ConfigPath);
                }
            }
            if (ackSeat < 0)
            {
                ackSeat = s;
                ackArch = normalized;
            }
            updated++;
        }

        if (updated == 0 || ackSeat < 0 || ackSeat >= run.Players.Count) return false;
        ShowAndBroadcastCallout(party, run.Players[ackSeat], ackSeat, $"Copy that — leaning my build toward {ackArch}!", 4200);
        Log.Info($"[Directives] Seat {fromSeat} archetype hint '{archetypeHint}' -> applied '{ackArch}' to {updated} bot(s).");
        return true;
    }

    /// <summary>
    /// Handles an Enter-to-Chat message from the human player:
    /// Routes tactical commands into <c>DIRECTIVE</c> mode (low temperature, sharp <c>[CMD:...]</c>)
    /// and conversational chat into <c>FREE_CHAT</c> mode (Insanity-scaled conversational temperature,
    /// generous 4500ms CPU timeout, immediate <c>"..."</c> typing bubble above the responding bot).
    /// NEVER produces silent dead air on direct player chat: if SpireGPT is warming up, disabled, timed out,
    /// or returns <c>[SILENT]</c>/empty text, guarantees a snappy, non-cringe in-character fallback reply!
    /// </summary>
    public void HandleFreeChatMessage(
        ulong senderPeerId,
        string text,
        Func<bool>? regexFallback = null,
        bool isInterrogationWithoutEpisode = false)
    {
        if (Entry.IsSmokeTest || string.IsNullOrWhiteSpace(text)) return;
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || party.Run.IsGameOver) return;
        RunState run = party.Run;

        int humanSeat = party.HumanSeats.Count > 0 ? party.HumanSeats[0] : 0;
        for (int i = 0; i < run.Players.Count; i++)
        {
            if (run.Players[i].NetId == senderPeerId) { humanSeat = i; break; }
        }
        string humanChar = humanSeat >= 0 && humanSeat < run.Players.Count
            ? (run.Players[humanSeat].Character?.Id.Entry ?? "IRONCLAD")
            : "IRONCLAD";
        string humanName = humanSeat >= 0 && humanSeat < run.Players.Count
            ? ResolveHumanDisplayName(party, run.Players[humanSeat], Config.FormatCharTitle(humanChar))
            : "boss";

        string trimmed = text.Trim();
        if (trimmed.Length > 72) trimmed = trimmed.Substring(0, 69) + "...";
        string[] priorRecentChat = GetRecentSquadChatSnapshot();
        EmitActivity(party, humanSeat, humanChar, $"💬 “{trimmed}”");
        RecordSquadChat(humanName, trimmed);
        FilmRoomTracker.Instance.RecordChatLine(humanName, isHuman: true, trimmed);
        ResetBanterChain();
        _pendingVoicePileOns.Clear();

        int spSeat = ResolveMentionedAiSeat(party, run, trimmed);
        if (spSeat < 0 || spSeat >= run.Players.Count || !run.Players[spSeat].Creature.IsAlive)
        {
            spSeat = FirstAliveAiSeat(party, run);
        }
        if (spSeat < 0 || spSeat >= run.Players.Count) return;

        int replySeed = _banterRng.Next(0, 10000);
        FreeChatRouteDecision route = FreeChatRouting.Route(text, _cfg.EffectiveBotInsanityLevel);
        ISpireVoice? voice = Entry.Voice;
        if (voice != null && voice.IsNeuralLoaded)
        {
            BotSoul soul = party.GetSeatSoul(spSeat);
            string rel = Relationships.GetDynamic(spSeat, humanSeat).ToString();
            string speakerChar = Config.FormatCharTitle(run.Players[spSeat].Character?.Id.Entry);
            string screen = ResolveCurrentScreenToken(run);
            int roundNum = (CombatManager.Instance != null && CombatManager.Instance.IsInProgress)
                ? (CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 1)
                : 0;

            string[] validEnemies = CollectLivingEnemyNames();
            string[] validArchetypes = CollectPartyArchetypes(party, run, spSeat);
            string stateSummary = BuildCompactSeatStateSummary(run, spSeat);
            string canvasEv = MapDoodleCoordinator.LatestCanvasEvent;

            // Show subtle "..." typing indicator immediately while off-thread neural generation runs
            Bubbles?.ShowTypingIndicator(run.Players[spSeat], spSeat, (ulong)(route.TimeoutMs + 250));

            SpireVoiceRequest req = new SpireVoiceRequest
            {
                Mode = route.Mode,
                SpeakerSeat = spSeat,
                Personality = soul.Personality,
                OceanTag = soul.Ocean,
                Quirk = soul.Quirk,
                RelationDynamic = rel,
                StateSummary = stateSummary,
                CanvasEvent = canvasEv,
                RecentChat = text.Trim(),
                RecentSquadChat = priorRecentChat,
                Act = Math.Max(1, run.CurrentActIndex + 1),
                Floor = Math.Max(1, run.TotalFloor + 1),
                Screen = screen,
                RoundNumber = roundNum,
                Character = speakerChar,
                ValidEnemies = validEnemies,
                ValidArchetypes = validArchetypes,
                MaxTokens = route.MaxTokens,
                Temperature = route.Temperature,
                TimeoutMs = route.TimeoutMs,
            };

            int spSeatCap = spSeat;
            int humanSeatCap = humanSeat;
            string persCap = soul.Personality;
            string humanNameCap = humanName;
            string trimmedCap = trimmed;
            string modeCap = route.Mode;
            bool isDirectiveCap = route.IsDirective;
            bool noEpCap = isInterrogationWithoutEpisode;
            int seedCap = replySeed;

            _ = Task.Run(async () =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                SpireVoiceReply reply = SpireVoiceReply.SilentFallback;
                try
                {
                    reply = await voice.GenerateAsync(req).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    Log.Warn($"[FreeChat] {modeCap} GenerateAsync error: {e.Message}");
                }
                sw.Stop();
                long elapsedMs = (long)Math.Round(reply.LatencyMs > 0.5 ? reply.LatencyMs : sw.Elapsed.TotalMilliseconds);

                Callable.From(() =>
                {
                    try
                    {
                        AiPartyRun? liveParty = AiPartyRun.Current;
                        if (liveParty == null || !ReferenceEquals(liveParty, party) || liveParty.Run.IsGameOver)
                        {
                            Bubbles?.ClearTypingIndicator(spSeatCap);
                            return;
                        }

                        bool allowPwin = BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled;

                        if (reply.IsFromNeural)
                        {
                            int replySeat = spSeatCap;
                            string sanitizedNeural = (!reply.IsSilent && !string.IsNullOrWhiteSpace(reply.Text))
                                ? SpireGptTextSanitizer.SanitizeBubbleText(reply.Text, allowPwinJargon: allowPwin, out _, out _)
                                : "";
                            bool hasUsableNeuralText = !string.IsNullOrWhiteSpace(sanitizedNeural);

                            bool executedAnyCmd = false;
                            if (isDirectiveCap && reply.HasDirectives)
                            {
                                executedAnyCmd = ExecuteVoiceDirectives(
                                    liveParty,
                                    reply.DirectiveCommands,
                                    humanSeatCap,
                                    ref replySeat,
                                    suppressDefaultAcks: hasUsableNeuralText);
                            }

                            if (replySeat < 0 || replySeat >= liveParty.Run.Players.Count || !liveParty.Run.Players[replySeat].Creature.IsAlive)
                                replySeat = FirstAliveAiSeat(liveParty, liveParty.Run);

                            if (replySeat != spSeatCap)
                                Bubbles?.ClearTypingIndicator(spSeatCap);

                            string replyPers = (replySeat >= 0 && replySeat < liveParty.Run.Players.Count)
                                ? liveParty.GetSeatPersonality(replySeat)
                                : persCap;

                            if (hasUsableNeuralText)
                            {
                                if (replySeat >= 0 && replySeat < liveParty.Run.Players.Count)
                                {
                                    ShowAndBroadcastCallout(liveParty, liveParty.Run.Players[replySeat], replySeat, sanitizedNeural, 4400, mirrorToActivityIfBubblesOff: true,
                                        meta: new BanterSpeechMeta
                                        {
                                            Trigger = "free_chat",
                                            Source = reply.Source,
                                            Prompt = reply.Prompt,
                                            RawOutput = reply.RawOutput,
                                            LatencyMs = elapsedMs,
                                        });
                                    Log.Info($"[FreeChat] S{replySeat} ({replyPers}) mode={modeCap} source=neural ms={elapsedMs} user=\"{trimmedCap}\" -> \"{sanitizedNeural}\"");
                                    QueueFreeChatPileOn(liveParty, liveParty.Run, replySeat, humanSeatCap, humanNameCap, trimmedCap);
                                }
                                return;
                            }

                            if (executedAnyCmd)
                            {
                                // Directive execution already emitted its own visible ack bubble!
                                Bubbles?.ClearTypingIndicator(spSeatCap);
                                Log.Info($"[FreeChat] S{replySeat} ({replyPers}) mode={modeCap} source=neural ms={elapsedMs} user=\"{trimmedCap}\" -> \"[CMD:{string.Join(",", reply.DirectiveCommands)}]\"");
                                return;
                            }

                            // Neural returned [SILENT] or scrubbed-empty on direct player chat — NEVER dead air!
                            if (replySeat >= 0 && replySeat < liveParty.Run.Players.Count)
                            {
                                string guaranteedReply = AiCommsReplyFallback.ResolveVisibleChatReply(
                                    neuralReplyText: null,
                                    neuralIsSilent: true,
                                    userMessage: trimmedCap,
                                    personality: replyPers,
                                    humanName: humanNameCap,
                                    allowPwinJargon: allowPwin,
                                    isInterrogationWithoutEpisode: noEpCap,
                                    seed: seedCap);
                                ShowAndBroadcastCallout(liveParty, liveParty.Run.Players[replySeat], replySeat, guaranteedReply, 4200, mirrorToActivityIfBubblesOff: true,
                                    meta: new BanterSpeechMeta
                                    {
                                        Trigger = "free_chat",
                                        Source = "fallback",
                                        Prompt = reply.Prompt,
                                        RawOutput = reply.RawOutput,
                                        LatencyMs = elapsedMs,
                                    });
                                Log.Info($"[FreeChat] S{replySeat} ({replyPers}) mode={modeCap} source=fallback ms={elapsedMs} user=\"{trimmedCap}\" -> \"{guaranteedReply}\"");
                                QueueFreeChatPileOn(liveParty, liveParty.Run, replySeat, humanSeatCap, humanNameCap, trimmedCap);
                            }
                            return;
                        }

                        // Fallback when neural backend failed or timed out
                        if (regexFallback != null && regexFallback())
                        {
                            Bubbles?.ClearTypingIndicator(spSeatCap);
                            Log.Info($"[FreeChat] S{spSeatCap} ({persCap}) mode={modeCap} source=fallback ms={elapsedMs} user=\"{trimmedCap}\" -> \"[regex_directive]\"");
                            QueueFreeChatPileOn(liveParty, liveParty.Run, spSeatCap, humanSeatCap, humanNameCap, trimmedCap);
                            return;
                        }

                        int fbSeat = (spSeatCap >= 0 && spSeatCap < liveParty.Run.Players.Count && liveParty.Run.Players[spSeatCap].Creature.IsAlive)
                            ? spSeatCap
                            : FirstAliveAiSeat(liveParty, liveParty.Run);
                        if (fbSeat != spSeatCap)
                            Bubbles?.ClearTypingIndicator(spSeatCap);
                        if (fbSeat >= 0 && fbSeat < liveParty.Run.Players.Count)
                        {
                            string fbPers = liveParty.GetSeatPersonality(fbSeat);
                            string ack = AiCommsReplyFallback.BuildDeterministicReply(
                                trimmedCap, fbPers, humanNameCap, isInterrogationWithoutEpisode: noEpCap, seed: seedCap);
                            ShowAndBroadcastCallout(liveParty, liveParty.Run.Players[fbSeat], fbSeat, ack, 4200, mirrorToActivityIfBubblesOff: true,
                                meta: new BanterSpeechMeta
                                {
                                    Trigger = "free_chat",
                                    Source = "fallback",
                                    Prompt = reply.Prompt,
                                    RawOutput = reply.RawOutput,
                                    LatencyMs = elapsedMs,
                                });
                            Log.Info($"[FreeChat] S{fbSeat} ({fbPers}) mode={modeCap} source=fallback ms={elapsedMs} user=\"{trimmedCap}\" -> \"{ack}\"");
                            QueueFreeChatPileOn(liveParty, liveParty.Run, fbSeat, humanSeatCap, humanNameCap, trimmedCap);
                        }
                    }
                    catch (Exception ex)
                    {
                        Bubbles?.ClearTypingIndicator(spSeatCap);
                        Log.Warn($"[FreeChat] {modeCap} main-thread apply error: {ex.Message}");
                    }
                }).CallDeferred();
            });
            return;
        }

        string offlinePers = party.GetSeatPersonality(spSeat);
        if (regexFallback != null && regexFallback())
        {
            Log.Info($"[FreeChat] S{spSeat} ({offlinePers}) mode={route.Mode} source=fallback ms=0 user=\"{trimmed}\" -> \"[regex_directive]\"");
            QueueFreeChatPileOn(party, run, spSeat, humanSeat, humanName, trimmed);
            return;
        }

        string fallbackAck = AiCommsReplyFallback.BuildDeterministicReply(
            trimmed, offlinePers, humanName, isInterrogationWithoutEpisode: isInterrogationWithoutEpisode, seed: replySeed);
        ShowAndBroadcastCallout(party, run.Players[spSeat], spSeat, fallbackAck, 4200, mirrorToActivityIfBubblesOff: true,
            meta: new BanterSpeechMeta { Trigger = "free_chat", Source = "fallback" });
        Log.Info($"[FreeChat] S{spSeat} ({offlinePers}) mode={route.Mode} source=fallback ms=0 user=\"{trimmed}\" -> \"{fallbackAck}\"");
        QueueFreeChatPileOn(party, run, spSeat, humanSeat, humanName, trimmed);
    }

    private bool ExecuteVoiceDirectives(
        AiPartyRun party,
        string[] commands,
        int fromSeat,
        ref int preferredSpeakerSeat,
        bool suppressDefaultAcks)
    {
        if (commands == null || commands.Length == 0) return false;
        RunState run = party.Run;
        int targetSeatFilter = -1;
        bool executedAny = false;

        for (int i = 0; i < commands.Length; i++)
        {
            string raw = (commands[i] ?? "").Trim();
            if (string.IsNullOrEmpty(raw)) continue;

            string verb;
            string arg = "";
            int eqIdx = raw.IndexOf('=');
            if (eqIdx > 0)
            {
                verb = raw.Substring(0, eqIdx).Trim().ToUpperInvariant();
                arg = raw.Substring(eqIdx + 1).Trim();
            }
            else
            {
                verb = raw.ToUpperInvariant();
            }

            switch (verb)
            {
                case "NONE":
                    break;
                case "SEAT":
                    int resolved = ResolveVoiceTargetSeat(party, run, arg);
                    if (resolved >= 0)
                    {
                        targetSeatFilter = resolved;
                        preferredSpeakerSeat = resolved;
                    }
                    break;
                case "WAIT":
                    ApplyWaitCommand(fromSeat, toggleIfAlreadyHeld: false);
                    executedAny = true;
                    break;
                case "GO":
                    if (Directives.ManualHoldRequested)
                    {
                        SkipHumanYield();
                        executedAny = true;
                    }
                    break;
                case "FOCUS":
                    if (!string.IsNullOrWhiteSpace(arg))
                    {
                        if (ApplyFocusEnemyByNameInternal(arg, fromSeat, suppressDefaultAcks))
                        {
                            executedAny = true;
                        }
                    }
                    break;
                case "CLEAR_FOCUS":
                    if (Directives.ClearFocus())
                    {
                        if (!suppressDefaultAcks) ShowDirectiveAck(party, "Focus cleared — free targeting.");
                        _inflightTask = null;
                        _inflightSig = 0;
                        BroadcastDirectivesIfHybrid(party);
                        executedAny = true;
                    }
                    break;
                case "STANCE":
                {
                    CombatStance? parsedStance = arg.Trim().ToLowerInvariant() switch
                    {
                        "safe" or "playsafe" or "defensive" => CombatStance.PlaySafe,
                        "aggressive" or "goaggressive" or "aggro" => CombatStance.GoAggressive,
                        "balanced" => CombatStance.Balanced,
                        _ => null,
                    };
                    if (parsedStance.HasValue)
                    {
                        Directives.Stance = parsedStance.Value;
                        Directives.Touch();
                        if (!suppressDefaultAcks)
                        {
                            string ack = parsedStance.Value switch
                            {
                                CombatStance.PlaySafe => "Playing it safe — stacking Block!",
                                CombatStance.GoAggressive => "Full aggro! Going for the kill!",
                                _ => "Back to balanced play.",
                            };
                            ShowDirectiveAck(party, ack);
                        }
                        _inflightTask = null;
                        _inflightSig = 0;
                        BroadcastDirectivesIfHybrid(party);
                        Log.Info($"[SpireVoice] [CMD:STANCE={parsedStance.Value}] applied.");
                        executedAny = true;
                    }
                    break;
                }
                case "SAVE_POTIONS":
                    Directives.Potions = PotionPolicy.SavePotions;
                    Directives.Touch();
                    if (!suppressDefaultAcks) ShowDirectiveAck(party, "Saving our potions!");
                    _inflightTask = null;
                    _inflightSig = 0;
                    BroadcastDirectivesIfHybrid(party);
                    Log.Info("[SpireVoice] [CMD:SAVE_POTIONS] applied.");
                    executedAny = true;
                    break;
                case "USE_POTIONS":
                    Directives.Potions = PotionPolicy.UsePotions;
                    Directives.Touch();
                    if (!suppressDefaultAcks) ShowDirectiveAck(party, "Popping potions this fight!");
                    _inflightTask = null;
                    _inflightSig = 0;
                    BroadcastDirectivesIfHybrid(party);
                    Log.Info("[SpireVoice] [CMD:USE_POTIONS] applied.");
                    executedAny = true;
                    break;
                case "AUTO_POTIONS":
                    Directives.Potions = PotionPolicy.Auto;
                    Directives.Touch();
                    if (!suppressDefaultAcks) ShowDirectiveAck(party, "Potions back on auto.");
                    _inflightTask = null;
                    _inflightSig = 0;
                    BroadcastDirectivesIfHybrid(party);
                    Log.Info("[SpireVoice] [CMD:AUTO_POTIONS] applied.");
                    executedAny = true;
                    break;
                case "MEND_ME":
                    Directives.SetMendRequest(fromSeat);
                    if (!suppressDefaultAcks) ShowDirectiveAck(party, "On it — I'll Mend you at the campfire!");
                    _inflightTask = null;
                    _inflightSig = 0;
                    BroadcastDirectivesIfHybrid(party);
                    Log.Info($"[SpireVoice] [CMD:MEND_ME] applied for Seat {fromSeat}.");
                    executedAny = true;
                    break;
                case "TILT":
                    if (!string.IsNullOrWhiteSpace(arg))
                    {
                        if (ApplyArchetypeHintForSeat(arg, fromSeat, targetSeatFilter, suppressDefaultAcks, out int tiltedSeat))
                        {
                            if (tiltedSeat >= 0) preferredSpeakerSeat = tiltedSeat;
                            executedAny = true;
                        }
                    }
                    break;
            }
        }

        if (executedAny)
        {
            AiLobbyOverlay.Instance?.RefreshDirectiveChromeNow();
        }
        return executedAny;
    }

    private bool ApplyFocusEnemyByNameInternal(string query, int fromSeat, bool suppressAck)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || string.IsNullOrWhiteSpace(query)) return false;
        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
        if (cs == null) return false;

        string q = query.Trim();
        string qLower = q.ToLowerInvariant();
        List<Creature> living = new List<Creature>(cs.Enemies.Count);
        foreach (Creature e in cs.Enemies)
        {
            if (!e.IsPlayer && e.IsAlive && e.CombatId.HasValue)
            {
                living.Add(e);
            }
        }
        if (living.Count == 0) return false;

        Creature? match = null;
        if (qLower is "left" or "front" or "first" or "1")
        {
            match = living[0];
        }
        else if (qLower is "right" or "back" or "last")
        {
            match = living[living.Count - 1];
        }
        else if (qLower is "lowest" or "weakest" or "low")
        {
            match = living.OrderBy(e => e.CurrentHp + e.Block).First();
        }
        else if (qLower is "highest" or "strongest" or "big" or "boss")
        {
            match = living.OrderByDescending(e => e.CurrentHp + e.Block).First();
        }
        else
        {
            foreach (Creature e in living)
            {
                string name = e.Name ?? "";
                if (name.Equals(q, StringComparison.OrdinalIgnoreCase))
                {
                    match = e;
                    break;
                }
                if (match == null && name.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    match = e;
                }
            }
        }
        if (match == null || !match.CombatId.HasValue) return false;

        Directives.SetFocus(match.CombatId, match.Name);
        if (!suppressAck) ShowDirectiveAck(party, $"Copy that — focusing {match.Name}!");
        _inflightTask = null;
        _inflightSig = 0;
        BroadcastDirectivesIfHybrid(party);
        Log.Info($"[SpireVoice] [CMD:FOCUS={match.Name}] applied (id={match.CombatId}).");
        return true;
    }

    private bool ApplyArchetypeHintForSeat(string archetypeHint, int fromSeat, int onlySeat, bool suppressAck, out int ackSeat)
    {
        ackSeat = -1;
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || string.IsNullOrWhiteSpace(archetypeHint)) return false;
        RunState run = party.Run;

        string ackArch = "";
        int updated = 0;
        foreach (int s in party.AiSeats)
        {
            if (onlySeat >= 0 && s != onlySeat) continue;
            if (s < 0 || s >= run.Players.Count) continue;
            Player p = run.Players[s];
            string ch = p.Character?.Id.Entry ?? "";
            string normalized = ArchetypeTilt.NormalizeArchetype(ch, archetypeHint);
            if (!ArchetypeTilt.IsActive(normalized))
            {
                if (archetypeHint.Equals("Block", StringComparison.OrdinalIgnoreCase))
                    normalized = ArchetypeTilt.NormalizeArchetype(ch, "Defense");
                else if (archetypeHint.Equals("Defense", StringComparison.OrdinalIgnoreCase))
                    normalized = ArchetypeTilt.NormalizeArchetype(ch, "Block");
            }
            if (!ArchetypeTilt.IsActive(normalized)) continue;

            if (party.IsHybridMultiplayer)
            {
                HybridHostBridge.SetBotArchetype(p.NetId, normalized);
            }
            else
            {
                int cfgIdx = s - 1;
                if (_cfg.AiArchetypes != null && cfgIdx >= 0 && cfgIdx < _cfg.AiArchetypes.Length)
                {
                    _cfg.AiArchetypes[cfgIdx] = normalized;
                    _cfg.Save(Entry.ConfigPath);
                }
            }
            if (ackSeat < 0)
            {
                ackSeat = s;
                ackArch = normalized;
            }
            updated++;
        }

        if (updated == 0 || ackSeat < 0 || ackSeat >= run.Players.Count) return false;
        if (!suppressAck)
        {
            ShowAndBroadcastCallout(party, run.Players[ackSeat], ackSeat, $"Copy that — leaning my build toward {ackArch}!", 4200);
        }
        Log.Info($"[SpireVoice] [CMD:TILT={ackArch}] applied to {updated} bot(s).");
        return true;
    }

    private static int ResolveVoiceTargetSeat(AiPartyRun party, RunState run, string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return -1;
        string t = target.Trim().ToLowerInvariant();
        if (t == "all") return -1;
        if (t.Length == 2 && t[0] == 's' && char.IsDigit(t[1]))
        {
            int s = t[1] - '0';
            if (party.IsAiSeat(s) && s >= 0 && s < run.Players.Count) return s;
        }
        foreach (int s in party.AiSeats)
        {
            if (s < 0 || s >= run.Players.Count) continue;
            string ch = (run.Players[s].Character?.Id.Entry ?? "").ToLowerInvariant();
            string disp = party.GetSeatDisplayName(s).ToLowerInvariant();
            if (ch == t || ch.Contains(t, StringComparison.Ordinal) || disp.Contains(t, StringComparison.Ordinal))
            {
                return s;
            }
        }
        return -1;
    }

    private static string ResolveCurrentScreenToken(RunState run)
    {
        if (CombatManager.Instance != null && CombatManager.Instance.IsInProgress) return "COMBAT";
        if (NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance) && NMapScreen.Instance.IsOpen) return "MAP";
        return run.CurrentRoom switch
        {
            RestSiteRoom => "REST",
            MerchantRoom => "SHOP",
            EventRoom => "EVENT",
            TreasureRoom => "TREASURE",
            _ => "COMBAT",
        };
    }

    private static string[] CollectLivingEnemyNames()
    {
        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
        if (cs == null) return Array.Empty<string>();
        var list = new List<string>(3);
        foreach (Creature e in cs.Enemies)
        {
            if (!e.IsPlayer && e.IsAlive && !string.IsNullOrWhiteSpace(e.Name))
            {
                string nm = e.Name.Trim();
                if (!list.Contains(nm)) list.Add(nm);
                if (list.Count >= 3) break;
            }
        }
        return list.ToArray();
    }

    private static string[] CollectPartyArchetypes(AiPartyRun party, RunState run, int speakerSeat)
    {
        var list = new List<string>(5);
        if (speakerSeat >= 0 && speakerSeat < run.Players.Count)
        {
            string? ch = run.Players[speakerSeat].Character?.Id.Entry;
            foreach (string a in ArchetypeTilt.GetArchetypesForCharacter(ch))
            {
                if (!string.Equals(a, ArchetypeTilt.Auto, StringComparison.OrdinalIgnoreCase) && !list.Contains(a))
                    list.Add(a);
            }
        }
        if (list.Count == 0)
        {
            foreach (int s in party.AiSeats)
            {
                if (s < 0 || s >= run.Players.Count) continue;
                string? ch = run.Players[s].Character?.Id.Entry;
                foreach (string a in ArchetypeTilt.GetArchetypesForCharacter(ch))
                {
                    if (!string.Equals(a, ArchetypeTilt.Auto, StringComparison.OrdinalIgnoreCase) && !list.Contains(a))
                        list.Add(a);
                    if (list.Count >= 5) break;
                }
                if (list.Count >= 5) break;
            }
        }
        return list.ToArray();
    }

    private static string BuildCompactSeatStateSummary(RunState run, int seat)
    {
        if (seat < 0 || seat >= run.Players.Count) return "";
        Player p = run.Players[seat];
        string hp = $"{p.Creature.CurrentHp}/{Math.Max(1, p.Creature.MaxHp)}HP";
        if (CombatManager.Instance != null && CombatManager.Instance.IsInProgress)
        {
            int blk = p.Creature.Block;
            int en = p.PlayerCombatState?.Energy ?? 0;
            string blkStr = blk > 0 ? $" {blk}Blk" : "";
            return $"{hp}{blkStr} {en}E";
        }
        return $"{hp} {p.Gold}g";
    }

    public void ApplyWaitCommand(int fromSeat, bool toggleIfAlreadyHeld = true)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        if (CombatManager.Instance == null || !CombatManager.Instance.IsInProgress) return;

        if (Directives.ManualHoldRequested && !Directives.ManualHoldIsTelegraph)
        {
            if (toggleIfAlreadyHeld)
            {
                SkipHumanYield();
                return;
            }
            ShowDirectiveAck(party, "Still holding for you — click ▶ Go! or type 'go' when ready.");
            return;
        }

        // Cancel any in-progress Beat 1 Telegraph or mid-flight decision immediately
        _agencyTelegraphPending = false;
        _agencyTelegraphBoardSig = 0;
        _agencyTelegraphUntilMs = 0;
        _telegraphedCombatSig = 0;
        _inflightTask = null;
        _inflightSig = 0;
        _cachedYieldSig = 0;

        RunState run = party.Run;
        ulong now = Time.GetTicksMsec();
        Directives.RequestManualHold(now, durationMs: 0UL, isTelegraph: false);
        UpdateHumanSnaps(run, party);

        int spSeat = FirstAliveAiSeat(party, run);
        _lastYieldSpeakerSeat = spSeat;
        const string holdMsg = "Holding for you! Click ▶ Go! or end your turn when ready.";
        if (spSeat >= 0 && spSeat < run.Players.Count)
        {
            Player spPlayer = run.Players[spSeat];
            Bubbles?.ShowRequest(spPlayer, spSeat, holdMsg, now, holdMaxMs: 0UL);
            if (party.IsHybridMultiplayer)
            {
                _hasActiveRemoteHold = true;
                BubbleSyncProtocol.BroadcastBubble(
                    spSeat,
                    spPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    holdMsg,
                    isHold: true,
                    holdDurationSec: 0.0);
            }
        }
        StatusBanner = "⏸ Bots waiting for you — click ▶ Go! or type 'go' when ready";
        BroadcastDirectivesIfHybrid(party);
        Log.Info($"[Directives] Seat {fromSeat} engaged indefinite manual hold (no auto-timeout).");
    }

    public void ApplyFocusNextEnemy(int fromSeat)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
        if (cs == null) return;

        List<Creature> living = new List<Creature>();
        foreach (Creature e in cs.Enemies)
        {
            if (!e.IsPlayer && e.IsAlive && e.CombatId.HasValue)
            {
                living.Add(e);
            }
        }

        int curIdx = -1;
        if (Directives.FocusEnemyCombatId is uint curId)
        {
            for (int i = 0; i < living.Count; i++)
            {
                if (living[i].CombatId is uint cid && cid == curId)
                {
                    curIdx = i;
                    break;
                }
            }
        }

        if (living.Count == 0 || curIdx == living.Count - 1)
        {
            Directives.ClearFocus();
            ShowDirectiveAck(party, "Focus cleared — free targeting.");
        }
        else
        {
            Creature next = living[curIdx + 1];
            Directives.SetFocus(next.CombatId, next.Name);
            ShowDirectiveAck(party, $"Copy that — focusing {next.Name}!");
        }

        _inflightTask = null;
        _inflightSig = 0;
        BroadcastDirectivesIfHybrid(party);
        Log.Info($"[Directives] Seat {fromSeat} focus -> '{Directives.FocusEnemyName}' (id={Directives.FocusEnemyCombatId}).");
    }

    public void ApplyCycleStance(int fromSeat)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;

        CombatStance next = Directives.CycleStance();
        string ack = next switch
        {
            CombatStance.PlaySafe => "Playing it safe — stacking Block!",
            CombatStance.GoAggressive => "Full aggro! Going for the kill!",
            _ => "Back to balanced play.",
        };
        ShowDirectiveAck(party, ack);
        _inflightTask = null;
        _inflightSig = 0;
        BroadcastDirectivesIfHybrid(party);
        Log.Info($"[Directives] Seat {fromSeat} stance -> {next}.");
    }

    public void ApplyCyclePotions(int fromSeat)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;

        PotionPolicy next = Directives.CyclePotions();
        string ack = next switch
        {
            PotionPolicy.SavePotions => "Saving our potions!",
            PotionPolicy.UsePotions => "Popping potions this fight!",
            _ => "Potions back on auto.",
        };
        ShowDirectiveAck(party, ack);
        _inflightTask = null;
        _inflightSig = 0;
        BroadcastDirectivesIfHybrid(party);
        Log.Info($"[Directives] Seat {fromSeat} potions -> {next}.");
    }

    public void ApplyMendMe(int fromSeat)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        RunState run = party.Run;

        int targetSeat = (fromSeat >= 0 && fromSeat < run.Players.Count && party.IsHumanSeat(fromSeat))
            ? fromSeat
            : (party.HumanSeats.Count > 0 ? party.HumanSeats[0] : 0);
        bool anyComplied = EvaluateDirectiveNegotiation(party, DirectiveKind.MendMe, targetSeat, "you", out string replyLine, out int replySeat);
        if (anyComplied)
        {
            Directives.SetMendRequest(targetSeat);
            BroadcastDirectivesIfHybrid(party);
        }
        EmitNegotiationBubble(party, replySeat, !string.IsNullOrEmpty(replyLine) ? replyLine : "Got you! I'll Mend you at the campfire.");
        Log.Info($"[Directives] Seat {targetSeat} requested campfire Mend (complied={anyComplied}).");
    }

    private bool CanEmitForSeat(AiPartyRun party, int seat)
    {
        if (Entry.IsSmokeTest || !_cfg.SpeechBubbles || !string.IsNullOrEmpty(StatusBanner))
        {
            return false;
        }
        return _banter.CanSpeakForPersonality(party.GetSeatPersonality(seat));
    }

    private void EmitBanter(
        AiPartyRun party,
        int speakerSeat,
        string? line,
        double durationSec = -1.0,
        bool isRoast = true)
    {
        if (string.IsNullOrEmpty(line) || !_cfg.SpeechBubbles || Entry.IsSmokeTest || !string.IsNullOrEmpty(StatusBanner))
        {
            return;
        }
        RunState run = party.Run;
        if (speakerSeat < 0 || speakerSeat >= run.Players.Count || !party.IsAiSeat(speakerSeat))
        {
            speakerSeat = FirstAliveAiSeat(party, run);
        }
        if (speakerSeat < 0 || speakerSeat >= run.Players.Count) return;

        Player speaker = run.Players[speakerSeat];
        ulong durMs;
        if (durationSec > 0.0)
        {
            durMs = (ulong)Math.Max(1500, Math.Round(durationSec * 1000.0));
        }
        else if (isRoast)
        {
            durMs = _cfg.EffectiveRoastDurationMs;
        }
        else
        {
            durMs = 4500UL; // scaled by Config.DialogDurationScale in ShowCallout / ShowRemoteBubble
        }
        ShowAndBroadcastCallout(party, speaker, speakerSeat, line, durMs, isRoast: isRoast);
    }

    private void TryEmitNeuralBanterOrFallback(
        AiPartyRun party,
        int speakerSeat,
        int targetSeat,
        string eventType,
        string eventDetail,
        string fallbackLine,
        bool isRoast,
        ulong durationMs,
        float? pwinPct = null,
        float? deltaPwinPp = null,
        string[]? emergentTags = null,
        bool isChainReply = false,
        Action? onSpoken = null,
        Action<bool>? onDone = null)
    {
        if (!_cfg.SpeechBubbles || Entry.IsSmokeTest || !string.IsNullOrEmpty(StatusBanner))
        {
            return;
        }
        RunState run = party.Run;
        if (speakerSeat < 0 || speakerSeat >= run.Players.Count || !party.IsAiSeat(speakerSeat) || !run.Players[speakerSeat].Creature.IsAlive)
        {
            return;
        }

        ulong nowMs = Time.GetTicksMsec();
        if (_banterChainLastMs > 0UL && nowMs >= _banterChainLastMs && (nowMs - _banterChainLastMs) >= BanterChainResetWindowMs)
        {
            _banterChainCount = 0;
        }

        // Dynamic max-chain guardrail scaled by BotInsanityLevel (1 / 2 / 3 / 4 / 5)
        int maxChainDepth = _cfg.MaxVoiceChainDepth;
        if (isChainReply && _banterChainCount >= maxChainDepth)
        {
            Log.Info($"[SpireVoice] Banter chain capped at {maxChainDepth} turns (insanity={_cfg.EffectiveBotInsanityLevel}) — suppressing S{speakerSeat} {eventType}.");
            BanterFlightContext capCtx = BanterFlightContextBuilder.CaptureLive(speakerSeat, party, run);
            BanterFlightRecorder.RecordSilence(in capCtx, trigger: eventType, source: "template", reason: $"banter_chain_cap_{maxChainDepth}");
            return;
        }

        ISpireVoice? voice = Entry.Voice;
        if (voice != null && voice.IsNeuralLoaded)
        {
            BotSoul soul = party.GetSeatSoul(speakerSeat);
            string relStr = targetSeat >= 0 && targetSeat < run.Players.Count
                ? $"{Relationships.GetDynamic(speakerSeat, targetSeat)}->{party.GetSeatDisplayName(targetSeat)}"
                : "Neutral";
            string speakerChar = Config.FormatCharTitle(run.Players[speakerSeat].Character?.Id.Entry);
            string screen = ResolveCurrentScreenToken(run);
            int roundNum = (CombatManager.Instance != null && CombatManager.Instance.IsInProgress)
                ? (CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 1)
                : 0;
            string stateSummary = BuildCompactSeatStateSummary(run, speakerSeat);
            string[] recentChat = GetRecentSquadChatSnapshot();

            SpireVoiceRequest req = new SpireVoiceRequest
            {
                Mode = "BANTER",
                SpeakerSeat = speakerSeat,
                Personality = soul.Personality,
                OceanTag = soul.Ocean,
                Quirk = soul.Quirk,
                RelationDynamic = relStr,
                StateSummary = stateSummary,
                EventType = eventType,
                EventDetail = eventDetail,
                PwinPct = pwinPct,
                DeltaPwinPp = deltaPwinPp,
                EmergentTags = emergentTags,
                RecentSquadChat = recentChat,
                Act = Math.Max(1, run.CurrentActIndex + 1),
                Floor = Math.Max(1, run.TotalFloor + 1),
                Screen = screen,
                RoundNumber = roundNum,
                Character = speakerChar,
                MaxTokens = 48,
                Temperature = isChainReply ? 0.70f : 0.65f,
                TimeoutMs = 1800,
            };

            AbstractRoom? roomCap = run.CurrentRoom;
            int seatCap = speakerSeat;
            string fbCap = fallbackLine;

            _ = Task.Run(async () =>
            {
                SpireVoiceReply reply = SpireVoiceReply.SilentFallback;
                try
                {
                    reply = await voice.GenerateAsync(req).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    Log.Warn($"[SpireVoice] BANTER GenerateAsync error: {e.Message}");
                }

                Callable.From(() =>
                {
                    try
                    {
                        AiPartyRun? liveParty = AiPartyRun.Current;
                        if (liveParty == null || !ReferenceEquals(liveParty, party) || liveParty.Run.IsGameOver) return;
                        if (!ReferenceEquals(liveParty.Run.CurrentRoom, roomCap)) return;
                        if (!_cfg.SpeechBubbles || !string.IsNullOrEmpty(StatusBanner)) return;
                        if (seatCap < 0 || seatCap >= liveParty.Run.Players.Count || !liveParty.Run.Players[seatCap].Creature.IsAlive) return;

                        ulong curMs = Time.GetTicksMsec();
                        if (_banterChainLastMs > 0UL && curMs >= _banterChainLastMs && (curMs - _banterChainLastMs) >= BanterChainResetWindowMs)
                        {
                            _banterChainCount = 0;
                        }
                        int liveMaxChain = _cfg.MaxVoiceChainDepth;
                        if (isChainReply && _banterChainCount >= liveMaxChain) return;

                        if (reply.IsFromNeural)
                        {
                            if (reply.IsSilent || string.IsNullOrWhiteSpace(reply.Text))
                            {
                                Log.Info($"[SpireVoice] BANTER S{seatCap} chose [SILENT] ({eventType}, {reply.Source}).");
                                onDone?.Invoke(false);
                                return;
                            }
                            _banterChainCount = isChainReply ? (_banterChainCount + 1) : 1;
                            _banterChainLastMs = curMs;
                            Log.Info($"[SpireVoice] BANTER ({reply.Source}, {reply.LatencyMs:0}ms, {eventType}, chain={_banterChainCount}/{liveMaxChain}): S{seatCap} -> \"{reply.Text}\"");
                            ShowAndBroadcastCallout(liveParty, liveParty.Run.Players[seatCap], seatCap, reply.Text, durationMs, isRoast: isRoast,
                                meta: new BanterSpeechMeta
                                {
                                    Trigger = eventType,
                                    Source = reply.Source,
                                    Prompt = reply.Prompt,
                                    RawOutput = reply.RawOutput,
                                    LatencyMs = reply.LatencyMs,
                                });
                            onSpoken?.Invoke();
                            onDone?.Invoke(true);
                            return;
                        }

                        if (!string.IsNullOrWhiteSpace(fbCap))
                        {
                            _banterChainCount = isChainReply ? (_banterChainCount + 1) : 1;
                            _banterChainLastMs = curMs;
                            ShowAndBroadcastCallout(liveParty, liveParty.Run.Players[seatCap], seatCap, fbCap, durationMs, isRoast: isRoast,
                                meta: new BanterSpeechMeta
                                {
                                    Trigger = eventType,
                                    Source = "fallback",
                                    Prompt = reply.Prompt,
                                    RawOutput = reply.RawOutput,
                                    LatencyMs = reply.LatencyMs,
                                });
                            onSpoken?.Invoke();
                            onDone?.Invoke(true);
                        }
                        else
                        {
                            onDone?.Invoke(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"[SpireVoice] BANTER main-thread emit error: {ex.Message}");
                    }
                }).CallDeferred();
            });
            return;
        }

        if (!string.IsNullOrWhiteSpace(fallbackLine))
        {
            _banterChainCount = isChainReply ? (_banterChainCount + 1) : 1;
            _banterChainLastMs = nowMs;
            ShowAndBroadcastCallout(party, run.Players[speakerSeat], speakerSeat, fallbackLine, durationMs, isRoast: isRoast,
                meta: new BanterSpeechMeta { Trigger = eventType, Source = "template" });
            onSpoken?.Invoke();
            onDone?.Invoke(true);
        }
        else
        {
            onDone?.Invoke(false);
        }
    }

    private bool TryEmitEmergentReaction(AiPartyRun party, EmergentReaction? reaction)
    {
        if (!reaction.HasValue) return false;
        EmergentReaction r = reaction.Value;
        if (string.IsNullOrEmpty(r.Message) || !_cfg.SpeechBubbles || !_cfg.EmergentMomentsEnabled || _cfg.TrashTalkLevel <= 0 || Entry.IsSmokeTest || !string.IsNullOrEmpty(StatusBanner))
        {
            return false;
        }
        Log.Info($"[Emergent] {r.LogSummary}: {r.Message}");
        ulong durMs = r.IsRoast ? _cfg.EffectiveRoastDurationMs : 4600UL;
        string evType = r.Kind == EmergentMomentKind.CloneArmy ? "CLONE_ARMY" : "CLUTCH";
        TryEmitNeuralBanterOrFallback(
            party,
            speakerSeat: r.SpeakerSeat,
            targetSeat: r.SubjectSeat,
            eventType: evType,
            eventDetail: r.LogSummary,
            fallbackLine: r.Message,
            isRoast: r.IsRoast,
            durationMs: durMs,
            emergentTags: new[] { r.Kind.ToString() });
        return true;
    }

    private bool TryEmitChemistryBubble(AiPartyRun party, ChemistryBubble? bubble)
    {
        if (!bubble.HasValue) return false;
        ChemistryBubble b = bubble.Value;
        if (string.IsNullOrEmpty(b.Message) || !_cfg.SpeechBubbles || !_cfg.BotChemistryEnabled || _cfg.TrashTalkLevel <= 0 || Entry.IsSmokeTest || !string.IsNullOrEmpty(StatusBanner))
        {
            return false;
        }
        RunState run = party.Run;
        if (b.SpeakerSeat < 0 || b.SpeakerSeat >= run.Players.Count || !party.IsAiSeat(b.SpeakerSeat) || !run.Players[b.SpeakerSeat].Creature.IsAlive)
        {
            return false;
        }
        ulong durMs = b.IsRoast
            ? _cfg.EffectiveRoastDurationMs
            : (b.DurationMs > 0UL ? b.DurationMs : 4600UL);
        Log.Info($"[Chemistry] {b.LogTag}: {b.Message}");
        TryEmitNeuralBanterOrFallback(
            party,
            speakerSeat: b.SpeakerSeat,
            targetSeat: b.TargetSeat,
            eventType: b.ResolveEventType(),
            eventDetail: b.LogTag,
            fallbackLine: b.Message,
            isRoast: b.IsRoast,
            durationMs: durMs,
            isChainReply: b.IsChainReply);
        return true;
    }

    private void ProcessPendingChemistry(AiPartyRun party, RunState run, ulong now)
    {
        if (!_chemistry.HasPendingBeat) return;
        bool inCombat = CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
        ChemistryBubble? ready = _chemistry.PollPendingBeat(party, run, now, inCombat, StatusBanner, _lastYieldSpeakerSeat);
        TryEmitChemistryBubble(party, ready);
    }

    private List<int> CollectDistinctOtherAliveAiSeats(AiPartyRun party, RunState run, int excludeSeatA, int excludeSeatB = -1, int excludeSeatC = -1)
    {
        List<int> list = new List<int>(3);
        foreach (int s in party.AiSeats)
        {
            if (s == excludeSeatA || s == excludeSeatB || s == excludeSeatC) continue;
            if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
            if (!list.Contains(s)) list.Add(s);
        }
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = _banterRng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        return list;
    }

    /// <summary>
    /// Scales Enter-to-Chat into a 2–3 bot Discord group chat:
    ///   - Insanity &gt;= 3: queues Bot B (+1.6s, BANTER mode seeing RecentSquadChat with human msg + Bot A reply)
    ///   - Insanity == 4: 65% chance Bot C (+1.8s after Bot B)
    ///   - Insanity &gt;= 5: ALWAYS queues Bot C (+1.8s after Bot B) for all 3 bots!
    /// Never double-speaks the same seat; auto-cancels on room change or new chat.
    /// </summary>
    private void QueueFreeChatPileOn(
        AiPartyRun party,
        RunState run,
        int firstResponderSeat,
        int humanSeat,
        string humanName,
        string humanText)
    {
        if (Entry.IsSmokeTest || !_cfg.SpeechBubbles || run.IsGameOver) return;
        int insanity = _cfg.EffectiveBotInsanityLevel;
        if (insanity < 3) return;

        List<int> others = CollectDistinctOtherAliveAiSeats(party, run, firstResponderSeat);
        if (others.Count == 0) return;

        int botBSeat = others[0];
        List<int> rem = new List<int>(1);
        if (others.Count >= 2 && (insanity >= 5 || (insanity == 4 && _banterRng.NextDouble() < 0.65)))
        {
            rem.Add(others[1]);
        }

        string persB = party.GetSeatPersonality(botBSeat);
        string fallbackB = _banter.PickFreeChatPileOn(persB, humanName, stepIndex: 1);
        string firstName = firstResponderSeat >= 0 ? party.GetSeatDisplayName(firstResponderSeat) : "teammate";
        ulong delayMs = insanity >= 5 ? 1_550UL : 1_600UL;

        _pendingVoicePileOns.Add(new PendingVoicePileOn
        {
            ReadyAtMs = Time.GetTicksMsec() + delayMs,
            RoomRef = run.CurrentRoom,
            SpeakerSeat = botBSeat,
            TargetSeat = humanSeat,
            EventType = "CLAPBACK",
            EventDetail = $"{humanName} chatted \"{humanText}\"; {firstName} (S{firstResponderSeat}) replied — chime in",
            FallbackLine = fallbackB,
            SubjectName = humanName,
            IsChatPileOn = true,
            IsRoast = false,
            DurationMs = 4400UL,
            StepIndex = 1,
            RemainingSeats = rem,
            NextDelayMs = 1_800UL,
        });
    }

    private void QueueBlunderPileOn(
        AiPartyRun party,
        RunState run,
        int firstSpeakerSeat,
        int victimSeat,
        string victimName,
        int dropPct,
        float curPwin,
        float delta,
        int excludeExtraSeat = -1,
        ulong? initialDelayOverrideMs = null)
    {
        if (Entry.IsSmokeTest || !_cfg.SpeechBubbles || run.IsGameOver) return;
        if (_cfg.TrashTalkLevel <= 0) return;
        int insanity = _cfg.EffectiveBotInsanityLevel;
        if (insanity < 3) return;

        List<int> others = CollectDistinctOtherAliveAiSeats(party, run, firstSpeakerSeat, victimSeat, excludeExtraSeat);
        if (others.Count == 0) return;

        int botBSeat = others[0];
        List<int> rem = new List<int>(1);
        if (excludeExtraSeat < 0 && others.Count >= 2 && (insanity >= 5 || (insanity == 4 && _banterRng.NextDouble() < 0.70)))
        {
            rem.Add(others[1]);
        }

        string persB = party.GetSeatPersonality(botBSeat);
        string fallbackB = _banter.PickBlunderPileOn(persB, victimName, stepIndex: 1, out bool isRoastB);
        ulong delayMs = initialDelayOverrideMs ?? (insanity >= 5 ? 1_450UL : 1_550UL);

        _pendingVoicePileOns.Add(new PendingVoicePileOn
        {
            ReadyAtMs = Time.GetTicksMsec() + delayMs,
            RoomRef = run.CurrentRoom,
            SpeakerSeat = botBSeat,
            TargetSeat = victimSeat,
            EventType = "CLAPBACK",
            EventDetail = $"{victimName} blundered (-{dropPct}pp) and S{firstSpeakerSeat} reacted — pile on",
            FallbackLine = fallbackB,
            SubjectName = victimName,
            IsChatPileOn = false,
            IsRoast = isRoastB,
            DurationMs = isRoastB ? _cfg.EffectiveRoastDurationMs : 4400UL,
            PwinPct = curPwin * 100f,
            DeltaPwinPp = delta * 100f,
            StepIndex = 1,
            RemainingSeats = rem,
            NextDelayMs = insanity >= 5 ? 1_650UL : 1_750UL,
        });
    }

    private void ProcessPendingVoicePileOns(AiPartyRun party, RunState run, ulong now)
    {
        if (_pendingVoicePileOns.Count == 0) return;

        for (int i = _pendingVoicePileOns.Count - 1; i >= 0; i--)
        {
            PendingVoicePileOn item = _pendingVoicePileOns[i];
            if (run.IsGameOver || !ReferenceEquals(run.CurrentRoom, item.RoomRef))
            {
                _pendingVoicePileOns.RemoveAt(i);
                continue;
            }
            if (now < item.ReadyAtMs) continue;

            // Avoid clobbering an active hold/yield bubble on screen
            if (!string.IsNullOrEmpty(StatusBanner))
            {
                if ((now - item.ReadyAtMs) < 2500UL) continue;
                _pendingVoicePileOns.RemoveAt(i);
                continue;
            }

            _pendingVoicePileOns.RemoveAt(i);

            if (!_cfg.SpeechBubbles || Entry.IsSmokeTest) continue;
            if (item.SpeakerSeat < 0 || item.SpeakerSeat >= run.Players.Count
                || !party.IsAiSeat(item.SpeakerSeat) || !run.Players[item.SpeakerSeat].Creature.IsAlive)
            {
                continue;
            }

            PendingVoicePileOn itemCap = item;
            string speakerName = party.GetSeatDisplayName(item.SpeakerSeat);
            TryEmitNeuralBanterOrFallback(
                party,
                speakerSeat: item.SpeakerSeat,
                targetSeat: item.TargetSeat,
                eventType: item.EventType,
                eventDetail: item.EventDetail,
                fallbackLine: item.FallbackLine,
                isRoast: item.IsRoast,
                durationMs: item.DurationMs,
                pwinPct: item.PwinPct,
                deltaPwinPp: item.DeltaPwinPp,
                isChainReply: true,
                onDone: spoke =>
                {
                    if (itemCap.RemainingSeats.Count == 0) return;
                    AiPartyRun? liveParty = AiPartyRun.Current;
                    if (liveParty == null || !ReferenceEquals(liveParty, party) || liveParty.Run.IsGameOver) return;
                    if (!ReferenceEquals(liveParty.Run.CurrentRoom, itemCap.RoomRef)) return;

                    int nextSeat = itemCap.RemainingSeats[0];
                    if (nextSeat == itemCap.SpeakerSeat) return;
                    if (nextSeat < 0 || nextSeat >= liveParty.Run.Players.Count || !liveParty.Run.Players[nextSeat].Creature.IsAlive) return;

                    // At Level 5 or when Bot B actually spoke, advance to Bot C!
                    if (!spoke && _cfg.EffectiveBotInsanityLevel < 5) return;

                    string nextPers = liveParty.GetSeatPersonality(nextSeat);
                    bool nextIsRoast = itemCap.IsRoast;
                    string nextFallback = itemCap.IsChatPileOn
                        ? _banter.PickFreeChatPileOn(nextPers, itemCap.SubjectName, stepIndex: itemCap.StepIndex + 1)
                        : _banter.PickBlunderPileOn(nextPers, itemCap.SubjectName, stepIndex: itemCap.StepIndex + 1, out nextIsRoast);
                    string nextDetail = spoke
                        ? $"{speakerName} (S{itemCap.SpeakerSeat}) chimed in — add the 3rd teammate reaction"
                        : itemCap.EventDetail;
                    ulong delayMs = spoke ? itemCap.NextDelayMs : 900UL;

                    _pendingVoicePileOns.Add(new PendingVoicePileOn
                    {
                        ReadyAtMs = Time.GetTicksMsec() + delayMs,
                        RoomRef = itemCap.RoomRef,
                        SpeakerSeat = nextSeat,
                        TargetSeat = itemCap.TargetSeat,
                        EventType = itemCap.EventType,
                        EventDetail = nextDetail,
                        FallbackLine = nextFallback,
                        SubjectName = itemCap.SubjectName,
                        IsChatPileOn = itemCap.IsChatPileOn,
                        IsRoast = itemCap.IsChatPileOn ? false : nextIsRoast,
                        DurationMs = (!itemCap.IsChatPileOn && nextIsRoast) ? _cfg.EffectiveRoastDurationMs : 4400UL,
                        PwinPct = itemCap.PwinPct,
                        DeltaPwinPp = itemCap.DeltaPwinPp,
                        StepIndex = itemCap.StepIndex + 1,
                        RemainingSeats = new List<int>(0),
                        NextDelayMs = itemCap.NextDelayMs,
                    });
                });
        }
    }

    private void ResetCombatBanterState()
    {
        _humanSnap.Clear();
        _lastPwinRound = -1;
        _prevCombatPwin = -1f;
        _prevAliveEnemyCount = -1;
        _lastShadeRound = -1;
        _lastYieldSpeakerSeat = -1;
    }

    private static int CountAliveEnemies(CombatState cs)
    {
        int count = 0;
        foreach (Creature e in cs.Enemies)
        {
            if (!e.IsPlayer && e.IsAlive) count++;
        }
        return count;
    }

    private static HumanTurnSnap CaptureHumanSnap(Player p)
    {
        PlayerCombatState? pcs = p.PlayerCombatState;
        int potions = 0;
        foreach (PotionModel? pot in p.PotionSlots)
        {
            if (pot != null) potions++;
        }
        int discardExhaust = (pcs?.DiscardPile?.Cards.Count ?? 0) + (pcs?.ExhaustPile?.Cards.Count ?? 0);
        return new HumanTurnSnap
        {
            Hand = pcs?.Hand.Cards.Count ?? 0,
            Energy = pcs?.Energy ?? 0,
            Potions = potions,
            DiscardExhaust = discardExhaust,
            Block = p.Creature.Block,
        };
    }

    private void UpdateHumanSnaps(RunState run, AiPartyRun party)
    {
        _humanSnap.Clear();
        foreach (int hs in party.GetControlledHumanSeats())
        {
            if (hs >= 0 && hs < run.Players.Count)
            {
                _humanSnap[hs] = CaptureHumanSnap(run.Players[hs]);
            }
        }
    }

    private bool HasAnyHumanActedSinceSnap(RunState run, AiPartyRun party)
    {
        foreach (int hs in party.GetControlledHumanSeats())
        {
            if (hs < 0 || hs >= run.Players.Count) continue;
            HumanTurnSnap cur = CaptureHumanSnap(run.Players[hs]);
            if (_humanSnap.TryGetValue(hs, out HumanTurnSnap prev))
            {
                if (cur.Energy < prev.Energy
                    || cur.Potions < prev.Potions
                    || cur.Hand < prev.Hand
                    || cur.DiscardExhaust > prev.DiscardExhaust)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static int FindAliveAiSeatWithPersonality(AiPartyRun party, RunState run, string personality, int preferredSeat = -1)
    {
        if (preferredSeat >= 0 && preferredSeat < run.Players.Count
            && party.IsAiSeat(preferredSeat)
            && run.Players[preferredSeat].Creature.IsAlive
            && string.Equals(party.GetSeatPersonality(preferredSeat), personality, StringComparison.Ordinal))
        {
            return preferredSeat;
        }
        foreach (int s in party.AiSeats)
        {
            if (s >= 0 && s < run.Players.Count
                && run.Players[s].Creature.IsAlive
                && string.Equals(party.GetSeatPersonality(s), personality, StringComparison.Ordinal))
            {
                return s;
            }
        }
        return -1;
    }

    private bool EvaluateBlunderRoast(
        AiPartyRun party,
        RunState run,
        CombatState cs,
        float curPwin,
        int preferredSpeakerSeat,
        bool allowEmit)
    {
        if (curPwin < 0f) return false;

        int curAliveEnemies = CountAliveEnemies(cs);
        if (cs.RoundNumber != _lastPwinRound || _prevCombatPwin < 0f)
        {
            _lastPwinRound = cs.RoundNumber;
            _prevCombatPwin = curPwin;
            _prevAliveEnemyCount = curAliveEnemies;
            UpdateHumanSnaps(run, party);
            FilmRoomTracker.Instance.RecordPwinSample(run, seatIndex: -1, curPwin * 100f, "Combat", deltaPp: 0f);
            return false;
        }

        int actedHumanSeat = -1;
        int humanBlockGain = 0;
        foreach (int hs in party.GetControlledHumanSeats())
        {
            if (hs < 0 || hs >= run.Players.Count) continue;
            HumanTurnSnap cur = CaptureHumanSnap(run.Players[hs]);
            if (_humanSnap.TryGetValue(hs, out HumanTurnSnap prev))
            {
                int blkDelta = Math.Max(0, cur.Block - prev.Block);
                if (cur.Energy < prev.Energy
                    || cur.Potions < prev.Potions
                    || cur.Hand < prev.Hand
                    || cur.DiscardExhaust > prev.DiscardExhaust
                    || blkDelta > 0)
                {
                    actedHumanSeat = hs;
                    humanBlockGain = blkDelta;
                    break;
                }
            }
        }

        bool enemyKilled = _prevAliveEnemyCount > 0 && curAliveEnemies < _prevAliveEnemyCount;
        float delta = curPwin - _prevCombatPwin;
        float drop = -delta;
        _prevCombatPwin = curPwin;
        _prevAliveEnemyCount = curAliveEnemies;
        UpdateHumanSnaps(run, party);

        Superlatives.SyncCombatHistory(party, run);
        int deltaSeat = actedHumanSeat >= 0
            ? actedHumanSeat
            : (_lastActingAiRound == cs.RoundNumber ? _lastActingAiSeat : -1);
        Superlatives.RecordPwinDelta(party, run, deltaSeat, delta);
        _chemistry.RecordPwinDelta(run, deltaSeat, delta);
        string filmMoveLabel = (deltaSeat >= 0 && party.IsAiSeat(deltaSeat))
            ? (party.Client(deltaSeat)?.LastActionText ?? "Turn Play")
            : "Turn Play";
        FilmRoomTracker.Instance.RecordCoopCombatSwing(
            party, run, deltaSeat, (curPwin - delta) * 100f, curPwin * 100f, delta * 100f, filmMoveLabel, "Combat");

        if (!allowEmit || Entry.IsSmokeTest || !_cfg.SpeechBubbles || !string.IsNullOrEmpty(StatusBanner))
        {
            return false;
        }

        // 0. Synced deadpan 2-bot double-take on catastrophic blunders (dpwin <= -0.18)
        if (drop >= BotChemistryEngine.CatastrophicBlunderThreshold && deltaSeat >= 0)
        {
            ChemistryBubble? dt = _chemistry.TryCatastrophicBlunderDoubleTake(party, run, deltaSeat, delta, Time.GetTicksMsec());
            if (TryEmitChemistryBubble(party, dt))
            {
                if (dt.HasValue && _cfg.EffectiveBotInsanityLevel >= 4)
                {
                    int dtDropPct = Math.Clamp((int)Math.Round(drop * 100f), 18, 99);
                    string subjName = deltaSeat < run.Players.Count
                        ? (party.IsAiSeat(deltaSeat) ? party.GetSeatDisplayName(deltaSeat) : Config.FormatCharTitle(run.Players[deltaSeat].Character.Id.Entry))
                        : "squad";
                    QueueBlunderPileOn(
                        party, run, dt.Value.SpeakerSeat, deltaSeat, subjName, dtDropPct, curPwin, delta,
                        excludeExtraSeat: _chemistry.PendingBeatSpeakerSeat, initialDelayOverrideMs: 2_100UL);
                }
                return true;
            }
        }

        // 1. Clutch Hype / Kill / Big Block celebrations (Hype Man fires even with TrashTalkLevel == 0!)
        string? hypeCtx = null;
        if (enemyKilled)
        {
            hypeCtx = "kill";
        }
        else if (actedHumanSeat >= 0 && delta >= 0.035f)
        {
            hypeCtx = "clutch_swing";
        }
        else if (actedHumanSeat >= 0 && humanBlockGain >= 18)
        {
            hypeCtx = "big_block";
        }

        if (hypeCtx != null)
        {
            int hypeSeat = FindAliveAiSeatWithPersonality(party, run, BotPersonality.HypeMan, preferredSpeakerSeat);
            if (hypeSeat < 0)
            {
                // Gremlin cheers kills & big swings (and roasts big blocks when Trash Talk is on)
                if (hypeCtx == "kill" || (hypeCtx == "clutch_swing" && delta >= 0.05f) || (hypeCtx == "big_block" && _cfg.TrashTalkLevel > 0))
                {
                    hypeSeat = FindAliveAiSeatWithPersonality(party, run, BotPersonality.Gremlin, preferredSpeakerSeat);
                }
            }
            if (hypeSeat < 0 && _cfg.TrashTalkLevel > 0
                && (hypeCtx == "kill" || (hypeCtx == "clutch_swing" && delta >= 0.06f))
                && preferredSpeakerSeat >= 0 && preferredSpeakerSeat < run.Players.Count
                && party.IsAiSeat(preferredSpeakerSeat) && run.Players[preferredSpeakerSeat].Creature.IsAlive)
            {
                string prefPers = party.GetSeatPersonality(preferredSpeakerSeat);
                if (prefPers == BotPersonality.Tryhard || prefPers == BotPersonality.Stoic)
                {
                    hypeSeat = preferredSpeakerSeat;
                }
            }

            if (hypeSeat >= 0)
            {
                string speakerPers = party.GetSeatPersonality(hypeSeat);
                string botChar = Config.FormatCharTitle(run.Players[hypeSeat].Character.Id.Entry);
                string targetChar = actedHumanSeat >= 0
                    ? Config.FormatCharTitle(run.Players[actedHumanSeat].Character.Id.Entry)
                    : (_lastActingAiSeat >= 0 && _lastActingAiSeat < run.Players.Count
                        ? party.GetSeatDisplayName(_lastActingAiSeat)
                        : "squad");
                string? hypeLine = _banter.TryHypeLine(botChar, targetChar, hypeCtx, speakerPers, out bool hypeIsRoast);
                if (!string.IsNullOrEmpty(hypeLine))
                {
                    Log.Info($"[Banter] Clutch hype ({speakerPers} S{hypeSeat}, ctx={hypeCtx}, dpwin={delta * 100f:+0.0;-0.0}%): {hypeLine}");
                    int targetSeat = actedHumanSeat >= 0 ? actedHumanSeat : _lastActingAiSeat;
                    TryEmitNeuralBanterOrFallback(
                        party,
                        speakerSeat: hypeSeat,
                        targetSeat: targetSeat,
                        eventType: "CLUTCH",
                        eventDetail: $"{targetChar} {hypeCtx} (pwin={curPwin * 100f:0.0}%, {delta * 100f:+0.0;-0.0}pp)",
                        fallbackLine: hypeLine,
                        isRoast: hypeIsRoast,
                        durationMs: hypeIsRoast ? _cfg.EffectiveRoastDurationMs : 4500UL,
                        pwinPct: curPwin * 100f,
                        deltaPwinPp: delta * 100f);
                    return true;
                }
            }
        }

        // 2. Personality-aware blunder reaction (Tryhard catches 3%/4.5% drops; HypeMan encourages on >10% drops!)
        if (drop > 0f)
        {
            if (actedHumanSeat >= 0)
            {
                int speakerSeat = _chemistry.ChooseRelationshipAwareRoaster(
                    party, run, actedHumanSeat, drop, preferredSpeakerSeat, _banter.CanSpeakForPersonality);
                string speakerPers = speakerSeat >= 0 ? party.GetSeatPersonality(speakerSeat) : BotPersonality.Balanced;

                if (speakerSeat < 0 && preferredSpeakerSeat >= 0 && preferredSpeakerSeat < run.Players.Count
                    && party.IsAiSeat(preferredSpeakerSeat) && run.Players[preferredSpeakerSeat].Creature.IsAlive)
                {
                    string prefPers = party.GetSeatPersonality(preferredSpeakerSeat);
                    if (_banter.CanSpeakForPersonality(prefPers)
                        && drop >= BotPersonality.BlunderThreshold(prefPers, _cfg.TrashTalkLevel))
                    {
                        speakerSeat = preferredSpeakerSeat;
                        speakerPers = prefPers;
                    }
                }

                if (speakerSeat < 0)
                {
                    foreach (int s in party.AiSeats)
                    {
                        if (s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
                        string sp = party.GetSeatPersonality(s);
                        if (_banter.CanSpeakForPersonality(sp)
                            && drop >= BotPersonality.BlunderThreshold(sp, _cfg.TrashTalkLevel))
                        {
                            speakerSeat = s;
                            speakerPers = sp;
                            break;
                        }
                    }
                }

                if (speakerSeat >= 0)
                {
                    int dropPct = Math.Clamp((int)Math.Round(drop * 100f), 3, 99);
                    string humanChar = Config.FormatCharTitle(run.Players[actedHumanSeat].Character.Id.Entry);
                    int act = run.CurrentActIndex + 1;
                    string? line = _banter.TryBlunderRoast(dropPct, humanChar, act, speakerPers, out bool isRoast);
                    if (!string.IsNullOrEmpty(line))
                    {
                        Log.Info($"[Banter] Human blunder ({speakerPers} S{speakerSeat} -> S{actedHumanSeat} {humanChar}, -pwin={dropPct}%): {line}");
                        int spCap = speakerSeat;
                        int humCap = actedHumanSeat;
                        string humCharCap = humanChar;
                        int dropCap = dropPct;
                        float pwinCap = curPwin;
                        float deltaCap = delta;
                        TryEmitNeuralBanterOrFallback(
                            party,
                            speakerSeat: speakerSeat,
                            targetSeat: actedHumanSeat,
                            eventType: "BLUNDER",
                            eventDetail: $"{humanChar} blundered (-{dropPct}pp)",
                            fallbackLine: line,
                            isRoast: isRoast,
                            durationMs: isRoast ? _cfg.EffectiveRoastDurationMs : 4500UL,
                            pwinPct: curPwin * 100f,
                            deltaPwinPp: delta * 100f,
                            onSpoken: () => QueueBlunderPileOn(party, run, spCap, humCap, humCharCap, dropCap, pwinCap, deltaCap));
                        return true;
                    }
                }
            }
            else if (_lastActingAiRound == cs.RoundNumber && _lastActingAiSeat >= 0 && party.IsAiSeat(_lastActingAiSeat))
            {
                // Pick a DIFFERENT alive AI bot whose blunder threshold is triggered (biased toward Rivalry!)
                int victimSeat = _lastActingAiSeat;
                int roasterSeat = _chemistry.ChooseRelationshipAwareRoaster(
                    party, run, victimSeat, drop, preferredSeat: -1, _banter.CanSpeakForPersonality);
                string roasterPers = roasterSeat >= 0 ? party.GetSeatPersonality(roasterSeat) : BotPersonality.Balanced;
                if (roasterSeat < 0)
                {
                    foreach (int s in party.AiSeats)
                    {
                        if (s == victimSeat || s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive) continue;
                        string sp = party.GetSeatPersonality(s);
                        if (_banter.CanSpeakForPersonality(sp)
                            && drop >= BotPersonality.BlunderThreshold(sp, _cfg.TrashTalkLevel))
                        {
                            roasterSeat = s;
                            roasterPers = sp;
                            break;
                        }
                    }
                }
                if (roasterSeat >= 0)
                {
                    int dropPct = Math.Clamp((int)Math.Round(drop * 100f), 3, 99);
                    string victimName = HybridHostBridge.IsBotPeer(run.Players[victimSeat].NetId)
                        ? HybridHostBridge.GetBotDisplayName(run.Players[victimSeat].NetId)
                        : Config.FormatCharTitle(run.Players[victimSeat].Character.Id.Entry);
                    string? line = _banter.TryBotOnBotRoast(dropPct, victimName, roasterPers, out bool isRoast);
                    if (!string.IsNullOrEmpty(line))
                    {
                        Log.Info($"[Banter] Bot-on-bot ({roasterPers} S{roasterSeat} -> S{victimSeat} {victimName}, -pwin={dropPct}%): {line}");
                        int roasterCap = roasterSeat;
                        int victimCap = victimSeat;
                        int dropCap = dropPct;
                        string victimNameCap = victimName;
                        float pwinCap = curPwin;
                        float deltaCap = delta;
                        TryEmitNeuralBanterOrFallback(
                            party,
                            speakerSeat: roasterSeat,
                            targetSeat: victimSeat,
                            eventType: "BLUNDER",
                            eventDetail: $"{victimName} blundered (-{dropPct}pp)",
                            fallbackLine: line,
                            isRoast: isRoast,
                            durationMs: isRoast ? _cfg.EffectiveRoastDurationMs : 4500UL,
                            pwinPct: curPwin * 100f,
                            deltaPwinPp: delta * 100f,
                            onSpoken: () =>
                            {
                                _chemistry.TryQueueBotBlunderClapback(party, run, roasterCap, victimCap, dropCap, Time.GetTicksMsec());
                                if (_cfg.EffectiveBotInsanityLevel >= 4)
                                {
                                    QueueBlunderPileOn(
                                        party, run, roasterCap, victimCap, victimNameCap, dropCap, pwinCap, deltaCap,
                                        excludeExtraSeat: victimCap,
                                        initialDelayOverrideMs: _chemistry.HasPendingBeat ? 3_600UL : 1_650UL);
                                }
                            });
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private void TryEmitLowHpShade(AiPartyRun party, RunState run, CombatState cs)
    {
        if (cs.RoundNumber <= _lastShadeRound) return;
        _lastShadeRound = cs.RoundNumber;
        if (Entry.IsSmokeTest || !_cfg.SpeechBubbles || !string.IsNullOrEmpty(StatusBanner)) return;

        int lowHumanSeat = -1;
        double lowFrac = 0.38;
        foreach (int hs in party.GetControlledHumanSeats())
        {
            if (hs < 0 || hs >= run.Players.Count) continue;
            Player hp = run.Players[hs];
            if (!hp.Creature.IsAlive || hp.Creature.MaxHp <= 0) continue;
            double f = (double)hp.Creature.CurrentHp / hp.Creature.MaxHp;
            if (f < lowFrac)
            {
                lowFrac = f;
                lowHumanSeat = hs;
            }
        }
        if (lowHumanSeat < 0) return;

        int healthyAiSeat = -1;
        double bestAiFrac = 0.70;
        foreach (int s in party.AiSeats)
        {
            if (s < 0 || s >= run.Players.Count) continue;
            if (!CanEmitForSeat(party, s)) continue;
            Player ap = run.Players[s];
            if (!ap.Creature.IsAlive || ap.Creature.MaxHp <= 0) continue;
            double f = (double)ap.Creature.CurrentHp / ap.Creature.MaxHp;
            if (f > bestAiFrac)
            {
                bestAiFrac = f;
                healthyAiSeat = s;
            }
        }
        if (healthyAiSeat < 0) return;

        Player lowHuman = run.Players[lowHumanSeat];
        Player healthyBot = run.Players[healthyAiSeat];
        string humanChar = Config.FormatCharTitle(lowHuman.Character.Id.Entry);
        string pers = party.GetSeatPersonality(healthyAiSeat);
        string? line = _banter.TryLowHpShade(humanChar, lowHuman.Creature.CurrentHp, healthyBot.Creature.CurrentHp, pers, out bool isRoast);
        EmitBanter(party, healthyAiSeat, line, isRoast: isRoast);
    }

    private void ClearHoldState(AiPartyRun? party)
    {
        Bubbles?.ClearHoldRequests();
        if (_hasActiveRemoteHold)
        {
            _hasActiveRemoteHold = false;
            if (party?.IsHybridMultiplayer == true || AiPartyRun.Current?.IsHybridMultiplayer == true)
            {
                BubbleSyncProtocol.BroadcastClearHold();
            }
        }
    }

    private void EmitActivity(AiPartyRun party, int seat, string character, string text, bool recordInFlightRecorder = true)
    {
        if (recordInFlightRecorder && party.IsAiSeat(seat) && !string.IsNullOrWhiteSpace(text) && !Entry.IsSmokeTest)
        {
            BanterFlightContext ctx = BanterFlightContextBuilder.CaptureLive(seat, party, party.Run, characterOverride: character);
            BanterFlightRecorder.RecordUtterance(in ctx, trigger: "activity_banter", source: "template", finalText: text);
        }
        OnActivity?.Invoke(seat, character, text);
        if (party.IsHybridMultiplayer)
        {
            BubbleSyncProtocol.BroadcastToast(seat, character, text);
        }
    }

    private void ShowAndBroadcastCallout(
        AiPartyRun party,
        Player speaker,
        int seat,
        string message,
        ulong durationMs = 4500,
        bool isRoast = false,
        bool mirrorToActivityIfBubblesOff = false,
        BanterSpeechMeta? meta = null)
    {
        if (party.IsAiSeat(seat))
        {
            _lastBanterBotSeat = seat;
            _lastBanterBotMs = Time.GetTicksMsec();
            _lastBanterWasRoast = isRoast;
        }
        if (!Entry.IsSmokeTest && !string.IsNullOrWhiteSpace(message))
        {
            string safeForLog = SpireGptTextSanitizer.SanitizeBubbleText(
                message,
                allowPwinJargon: BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled,
                out _,
                out _);
            if (!string.IsNullOrWhiteSpace(safeForLog))
            {
                BanterFlightContext ctx = BanterFlightContextBuilder.CaptureLive(
                    seat: seat,
                    party: party,
                    run: party.Run,
                    speakerOverride: party.IsAiSeat(seat) ? party.GetSeatDisplayName(seat) : null,
                    characterOverride: speaker.Character?.Id.Entry);
                string trig = !string.IsNullOrWhiteSpace(meta?.Trigger) ? meta!.Value.Trigger : (isRoast ? "roast" : "callout");
                string src = !string.IsNullOrWhiteSpace(meta?.Source) ? meta!.Value.Source : "template";
                BanterFlightRecorder.RecordUtterance(
                    in ctx,
                    trigger: trig,
                    source: src,
                    finalText: safeForLog,
                    prompt: meta?.Prompt,
                    rawOutput: meta?.RawOutput,
                    latencyMs: meta?.LatencyMs ?? 0.0);
            }
        }
        RecordSquadChat($"S{seat}/{party.GetSeatDisplayName(seat)}", message);
        if (isRoast) Superlatives.RecordRoast(party, party.Run, seat);
        Bubbles?.ShowCallout(speaker, seat, message, durationMs, isRoast, recordInFlightRecorder: false);
        if (mirrorToActivityIfBubblesOff && !_cfg.SpeechBubbles)
        {
            EmitActivity(party, seat, speaker.Character?.Id.Entry ?? "IRONCLAD", message, recordInFlightRecorder: false);
        }
        if (party.IsHybridMultiplayer)
        {
            BubbleSyncProtocol.BroadcastBubble(
                seat,
                speaker.Character?.Id.Entry ?? "IRONCLAD",
                message,
                isHold: false,
                holdDurationSec: durationMs / 1000.0,
                isRoast: isRoast);
        }
    }

    /// <summary>
    /// Handles a 1-click Spire Comms banter reaction ("nice" | "bro" | "thanks" | "panic" | "carry") from either the Host
    /// or a modded Steam/ENet client: rate-limits per peer (bypassed for direct typed chat), broadcasts a reaction toast,
    /// and enqueues a character- &amp; personality-aware AI teammate comeback in a 3D speech bubble.
    /// </summary>
    public void HandleHumanBanterReply(ulong senderPeerId, string kind, bool bypassCooldown = false)
    {
        if (Entry.IsSmokeTest || string.IsNullOrWhiteSpace(kind)) return;
        string? normKind = BubbleSyncProtocol.NormalizeBanterKind(kind);
        if (normKind == null) return;

        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        RunState run = party.Run;
        if (run.IsGameOver) return;

        ulong now = Time.GetTicksMsec();
        ulong cooldownMs = bypassCooldown ? 250UL : HumanBanterCooldownMs;
        if (_lastHumanBanterReplyMs.TryGetValue(senderPeerId, out ulong lastMs)
            && now >= lastMs && (now - lastMs) < cooldownMs)
        {
            return;
        }
        _lastHumanBanterReplyMs[senderPeerId] = now;

        // Resolve human sender seat + display name
        int humanSeat = -1;
        if (senderPeerId != 0UL)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                if (run.Players[i].NetId == senderPeerId)
                {
                    humanSeat = i;
                    break;
                }
            }
        }
        if (humanSeat < 0 || humanSeat >= run.Players.Count)
        {
            humanSeat = party.HumanSeats.Count > 0 ? party.HumanSeats[0] : 0;
        }
        if (humanSeat < 0 || humanSeat >= run.Players.Count) return;

        Player humanPlayer = run.Players[humanSeat];
        string humanCharEntry = humanPlayer.Character?.Id.Entry ?? "IRONCLAD";
        string humanCharTitle = Config.FormatCharTitle(humanCharEntry);
        string humanDisplayName = ResolveHumanDisplayName(party, humanPlayer, humanCharTitle);

        string reactionText = normKind switch
        {
            "bro" => "🤡 Bro...",
            "thanks" => "🙏 Ty!",
            "panic" => "💀 Cooked",
            "carry" => "👑 Carry Me",
            _ => "🔥 Cook!",
        };
        EmitActivity(party, humanSeat, humanCharEntry, reactionText);

        // Pick best alive AI teammate (prefer last speaking bot within 25s; else random alive AI)
        List<int> aliveAi = new List<int>(party.AiSeats.Count);
        foreach (int s in party.AiSeats)
        {
            if (s >= 0 && s < run.Players.Count && run.Players[s].Creature.IsAlive)
            {
                aliveAi.Add(s);
            }
        }
        if (aliveAi.Count == 0) return;

        bool recentSpeakerAlive = _lastBanterBotSeat >= 0
            && aliveAi.Contains(_lastBanterBotSeat)
            && now >= _lastBanterBotMs
            && (now - _lastBanterBotMs) <= RecentBanterWindowMs;

        int responderSeat;
        if (recentSpeakerAlive && (string.IsNullOrEmpty(StatusBanner) || _lastBanterBotSeat != _lastYieldSpeakerSeat || aliveAi.Count == 1))
        {
            responderSeat = _lastBanterBotSeat;
        }
        else
        {
            List<int> pool = aliveAi;
            if (!string.IsNullOrEmpty(StatusBanner) && aliveAi.Count > 1)
            {
                List<int> nonHolding = new List<int>(aliveAi.Count);
                foreach (int s in aliveAi)
                {
                    if (s != _lastYieldSpeakerSeat) nonHolding.Add(s);
                }
                if (nonHolding.Count > 0) pool = nonHolding;
            }
            responderSeat = pool[_banterRng.Next(pool.Count)];
        }

        bool wasJustRoasting = recentSpeakerAlive && responderSeat == _lastBanterBotSeat && _lastBanterWasRoast;
        string botChar = run.Players[responderSeat].Character?.Id.Entry ?? "IRONCLAD";
        string responderPers = party.GetSeatPersonality(responderSeat);
        string comeback = _banter.PickBanterComeback(
            botChar,
            normKind,
            _cfg.TrashTalkLevel,
            wasJustRoasting,
            humanDisplayName,
            responderPers);
        if (string.IsNullOrWhiteSpace(comeback)) return;

        bool isRoast = (normKind == "bro" && _cfg.TrashTalkLevel >= 1)
            || (normKind == "carry" && _cfg.TrashTalkLevel >= 2 && responderPers == BotPersonality.Balanced)
            || (normKind == "panic" && _cfg.TrashTalkLevel >= 2 && responderPers == BotPersonality.Gremlin);
        ulong durationMs = isRoast
            ? _cfg.EffectiveRoastDurationMs
            : 4800UL; // scaled by Config.DialogDurationScale in ShowCallout / ShowRemoteBubble
        ulong delayMs = bypassCooldown
            ? (ulong)_banterRng.Next(250, 551)
            : (ulong)_banterRng.Next(900, 1401);

        while (_pendingComebacks.Count >= 4)
        {
            _pendingComebacks.RemoveAt(0);
        }
        _pendingComebacks.Add(new PendingBanterComeback
        {
            ReadyAtMs = now + delayMs,
            Seat = responderSeat,
            Message = comeback,
            IsRoast = isRoast,
            DurationMs = durationMs,
            Kind = normKind,
        });
        Log.Info($"[Banter] Human S{humanSeat} ({humanDisplayName}) reacted '{reactionText}' -> queued S{responderSeat} ({botChar}) comeback in {delayMs}ms (roast={isRoast}).");
    }

    private void ProcessPendingComebacks(AiPartyRun party, ulong now)
    {
        if (_pendingComebacks.Count == 0) return;
        RunState run = party.Run;

        for (int i = _pendingComebacks.Count - 1; i >= 0; i--)
        {
            PendingBanterComeback item = _pendingComebacks[i];
            if (now < item.ReadyAtMs) continue;

            // Avoid clobbering an active hold countdown bubble on the exact same seat for up to 3.5s
            if (!string.IsNullOrEmpty(StatusBanner)
                && item.Seat == _lastYieldSpeakerSeat
                && (now - item.ReadyAtMs) < 3500UL)
            {
                continue;
            }

            _pendingComebacks.RemoveAt(i);

            int seat = item.Seat;
            if (seat < 0 || seat >= run.Players.Count || !party.IsAiSeat(seat) || !run.Players[seat].Creature.IsAlive)
            {
                seat = FirstAliveAiSeat(party, run);
            }
            if (seat < 0 || seat >= run.Players.Count || !run.Players[seat].Creature.IsAlive) continue;

            Player speaker = run.Players[seat];
            string botChar = speaker.Character?.Id.Entry ?? "IRONCLAD";
            ShowAndBroadcastCallout(party, speaker, seat, item.Message, item.DurationMs, isRoast: item.IsRoast);
            if (!_cfg.SpeechBubbles)
            {
                OnActivity?.Invoke(seat, botChar, item.Message);
            }
            Log.Info($"[Banter] Comeback (S{seat} {botChar}, kind={item.Kind}, roast={item.IsRoast}): {item.Message}");
        }
    }

    private static string ResolveHumanDisplayName(AiPartyRun party, Player humanPlayer, string fallbackCharTitle)
    {
        try
        {
            PlatformType plat = party.Net.Platform;
            if (plat != PlatformType.None && humanPlayer.NetId != 0UL)
            {
                string? raw = PlatformUtil.GetPlayerName(plat, humanPlayer.NetId);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    string trimmed = raw.Trim();
                    if (!ulong.TryParse(trimmed, out _)
                        && !string.Equals(trimmed, "Unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        return trimmed;
                    }
                }
            }
        }
        catch { }
        return fallbackCharTitle;
    }

    // Per-room dedup guards so AI seats don't spam repeated messages on the same room
    private AbstractRoom? _lastRoom;
    private readonly HashSet<int> _restActed = new HashSet<int>();
    private readonly HashSet<int> _chestOpened = new HashSet<int>();
    private readonly HashSet<int> _treasureVoteInFlight = new HashSet<int>();
    private readonly HashSet<int> _shopDone = new HashSet<int>();
    private readonly HashSet<int> _shopInFlight = new HashSet<int>();
    private readonly Dictionary<int, int> _shopBuyCount = new Dictionary<int, int>();
    private int _cardSelectInFlight;
    private readonly HashSet<int> _eventActed = new HashSet<int>();
    private readonly NonSharedEventPageTracker _nonSharedEventPages = new NonSharedEventPageTracker();
    private readonly HashSet<int> _nextActVoted = new HashSet<int>();
    private readonly HashSet<int> _mapVoteInFlight = new HashSet<int>();
    private bool _mapTieBreakAnnounced;
    private readonly HashSet<(int Seat, int SetId, int Idx)> _rewardTaken = new HashSet<(int, int, int)>();
    private readonly HashSet<(int Seat, int SetId)> _rewardSetSkipped = new HashSet<(int, int)>();
    private int _lastEventPage = -1;
#if !STS2_V0111
    private int _lastTreasureRound = -1;
#endif

    public AiSeatCoordinator(Config cfg)
    {
        _cfg = cfg;
        _banter = new BanterEngine(cfg);
        _emergent = new EmergentMomentDetector(cfg);
        _chemistry = new BotChemistryEngine(cfg, Relationships);
        _brain = CreateBrain(cfg);
    }

    public IBotBrain Brain => _brain;

    public (string Engine, string Model, string Platt) GetBrainDiagnostics()
    {
        IBotBrain b = _brain;
        if (b is TcpBrain tcp)
        {
            return (tcp.Name, tcp.ActiveModelSummary, tcp.PlattCalibrationSummary);
        }
        return (b.Name, "Built-in Heuristic (no neural weights)", "N/A (Heuristic)");
    }

    public BotTheSpire.Ui.DojoExplainerModelSnapshot GetDojoExplainerModelSnapshot()
    {
        IBotBrain b = _brain;
        if (b is TcpBrain tcp)
        {
            return tcp.GetDojoModelSnapshot();
        }
        return new BotTheSpire.Ui.DojoExplainerModelSnapshot(
            SoloSpecialistCount: 0,
            ActiveSoloSpecialistModel: null,
            SoloUniversalModel: null,
            FallbackModel: null,
            EngineLabel: b.Name,
            IsLoading: false,
            IsHeuristicFallback: true);
    }

    public void ReloadBrain()
    {
        if (_brain is IDisposable disp)
        {
            try { disp.Dispose(); } catch { }
        }
        _brain = CreateBrain(_cfg);
    }

    /// <summary>
    /// Ensures a neural <see cref="TcpBrain"/> (Pure-C# SIMD or optional remote TCP) is awake for Live Tutor,
    /// even in pure 1P Solo runs (<c>AiPartyRun.Current == null</c>) or Multiplayer Client sessions.
    /// </summary>
    public TcpBrain? EnsureBrainAwakeForTutor()
    {
        if (_brain is TcpBrain existingTcp)
        {
            return existingTcp;
        }

        string mode = (_cfg.BrainMode ?? "purecs").Trim().ToLowerInvariant();
        if (mode != "heuristic")
        {
            ReloadBrain();
            return _brain as TcpBrain;
        }
        return null;
    }

    public void Shutdown()
    {
        DisposeLocalCardSelector();
        if (_brain is IDisposable disp)
        {
            try { disp.Dispose(); } catch { }
        }
    }

    private IBotBrain CreateBrain(Config cfg)
    {
        if (BubbleSyncProtocol.IsClientDisplayMode && !BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled)
        {
            return new HeuristicBrain();
        }

        string mode = (cfg.BrainMode ?? "purecs").Trim().ToLowerInvariant();
#if WORKSHOP_BUILD
        if (mode != "heuristic")
        {
            if (PureCsNeuralBackend.HasAssets(Entry.ModDir))
            {
                return new TcpBrain(cfg, Entry.ModDir, new PureCsNeuralBackend(Entry.ModDir, cfg.EffectiveLocalThreads));
            }
            Log.Warn("[PureCs] No .btsm models found in Workshop build — falling back to Heuristic.");
            BotSreTelemetry.RecordModelLoad("spirenet", "missing", 0.0, "no_btsm_assets_workshop_heuristic_fallback");
        }
        else
        {
            BotSreTelemetry.RecordModelLoad("spirenet", "fallback", 0.0, "brain_mode_heuristic");
        }
        return new HeuristicBrain();
#else
        if (mode == "purecs" || mode == "local")
        {
            if (PureCsNeuralBackend.HasAssets(Entry.ModDir))
            {
                return new TcpBrain(cfg, Entry.ModDir, new PureCsNeuralBackend(Entry.ModDir, cfg.EffectiveLocalThreads));
            }
            Log.Warn("[PureCs] No .btsm models found — falling back to Heuristic.");
            BotSreTelemetry.RecordModelLoad("spirenet", "missing", 0.0, "no_btsm_assets_purecs_heuristic_fallback");
            return new HeuristicBrain();
        }

        if (mode == "tcp")
        {
            return new TcpBrain(cfg, Entry.ModDir);
        }
        BotSreTelemetry.RecordModelLoad("spirenet", "fallback", 0.0, "brain_mode_heuristic");
        return new HeuristicBrain();
#endif
    }

    public void Tick()
    {
        if (BubbleSyncProtocol.IsClientDisplayMode)
        {
            return;
        }

        AiPartyRun? party = AiPartyRun.Current;
        if (party == null)
        {
            DisposeLocalCardSelector();
            return;
        }

        RunManager? rm = RunManager.Instance;
        if (rm == null || !rm.IsInProgress)
        {
            DisposeLocalCardSelector();
            _pendingLocalMendTarget = null;
            _localRewardInFlight = false;
            _localCardRewardInFlight = false;
            _localRestInFlight = false;
            _localRestRetryAfterMs = 0;
            _localRestConsecutiveFailures = 0;
            _localRestActedAtMs = 0;
            _lastUpgradeSelectMs = 0;
            _localChestOpening = false;
            _localEventInFlight = false;
            _lastLocalProceedMs = 0;
            _telegraphedCombatSig = 0;
            _agencyTelegraphPending = false;
            _agencyTelegraphBoardSig = 0;
            _agencyTelegraphUntilMs = 0;
            AutopilotProbOverlay?.Clear();
            Directives.ResetRun();
            ActionEpisodes.ResetRun();
            Negotiations.ResetRun();
            Superlatives.Reset();
            SuperlativesOverlay?.Hide();
            _trackedParty = null;
            _emergent.ResetRun();
            _chemistry.ResetRun();
            ClearSquadChatHistory();
            _pendingComebacks.Clear();
            _lastHumanBanterReplyMs.Clear();
            _lastBanterBotSeat = -1;
            _lastBanterWasRoast = false;
            ClearHoldState(party);
            party.Detach();
            return;
        }

        RunState run = party.Run;
        if (!ReferenceEquals(_trackedParty, party))
        {
            _trackedParty = party;
            _runEndLogged = false;
            _agencyTelegraphPending = false;
            _agencyTelegraphBoardSig = 0;
            _agencyTelegraphUntilMs = 0;
            ActionEpisodes.ResetRun();
            Negotiations.ResetRun();
            _chemistry.ResetRun();
            ClearSquadChatHistory();
            Superlatives.BeginRun(party);
            SuperlativesOverlay?.Hide();
            FilmRoomTracker.Instance.EnsureCoopSeatsRegistered(run, party);
        }

        NGameOverScreen? gameOverScreen = NOverlayStack.Instance?.Peek() as NGameOverScreen;
        bool hasGameOverOverlay = gameOverScreen != null && GodotObject.IsInstanceValid(gameOverScreen);
#if STS2_V0111
        bool hasRunEnded = hasGameOverOverlay || rm.IsGameOver;
#else
        bool hasRunEnded = hasGameOverOverlay || rm.HasRunEnded || rm.IsGameOver;
#endif
        if (hasRunEnded || run.IsGameOver)
        {
            if (party.IsLocalSeatAfkAutopilot)
            {
                party.SetLocalSeatAfkAutopilot(false);
            }
            DisposeLocalCardSelector();
            _pendingLocalMendTarget = null;
            _inflightTask = null;
            _inflightSig = 0;
            _cachedYieldSig = 0;
            _telegraphedCombatSig = 0;
            _agencyTelegraphPending = false;
            _agencyTelegraphBoardSig = 0;
            _agencyTelegraphUntilMs = 0;
            _pendingComebacks.Clear();
            _pendingVoicePileOns.Clear();
            _chemistry.ResetRun();
            party.PendingChoices.Clear();
            party.PendingMendTarget.Clear();
            party.ActiveCardReward.Clear();
            party.CardRewardAlternatives.Clear();
            StatusBanner = "";
            ClearHoldState(party);
            AutopilotProbOverlay?.Clear();
            if (hasRunEnded && !_runEndLogged)
            {
                _runEndLogged = true;
                bool isVictory = gameOverScreen?._history != null
                    ? gameOverScreen._history.Win
                    : run.Players.Any(p => p.Creature.IsAlive);
                Log.Info($"[RunEnded] floor={run.TotalFloor} act={run.CurrentActIndex + 1} outcome={(isVictory ? "Victory" : "Defeat")}");
                Entry.NotifyRunEnded(run, isVictory);
                if (!party.IsHybridMultiplayer)
                {
                    AiPartyRun.DeleteSavedRun();
                }
                if (!Entry.IsSmokeTest)
                {
                    SquadSuperlativesSummary summary = Superlatives.BuildSummary(party, run, isVictory);
                    if (_cfg.ShowSquadSuperlatives)
                    {
                        SuperlativesOverlay?.Show(summary);
                    }
                    if (party.IsHybridMultiplayer)
                    {
                        BubbleSyncProtocol.BroadcastSuperlatives(summary);
                    }
                }
            }
            return;
        }
        _runEndLogged = false;
        if (NRun.Instance == null || run.CurrentRoom == null || RemoteSeatPatches.IsChangingRooms) return;

        // Track room changes to reset per-room guards
        if (!ReferenceEquals(run.CurrentRoom, _lastRoom))
        {
            _lastRoom = run.CurrentRoom;
            Log.Info($"[RoomEntered] floor={run.TotalFloor} act={run.CurrentActIndex + 1} room={run.CurrentRoom.GetType().Name}");
            // NOTE: never save here — by now EnterMapPointInternal has appended MapPointHistory and pulled the
            // encounter, so resuming such a snapshot skips a floor. AiPartyRun saves at vanilla's SaveManager.SaveRun
            // checkpoints instead (see AiPartyRun.OnNativeSaveCheckpoint).
            _restActed.Clear();
            _chestOpened.Clear();
            _treasureVoteInFlight.Clear();
            _shopDone.Clear();
            _shopInFlight.Clear();
            _shopBuyCount.Clear();
            _eventActed.Clear();
            _nonSharedEventPages.Clear();
            BotSelectionCapture.ClearLocalPrompts();
            _nextActVoted.Clear();
            _mapVoteInFlight.Clear();
            _mapTieBreakAnnounced = false;
            _rewardTaken.Clear();
            _rewardSetSkipped.Clear();
            _localRewardInFlight = false;
            _localCardRewardInFlight = false;
            _localRestInFlight = false;
            _localRestRetryAfterMs = 0;
            _localRestConsecutiveFailures = 0;
            _localRestActedAtMs = 0;
            _lastUpgradeSelectMs = 0;
            _localChestOpening = false;
            _localEventInFlight = false;
            _lastLocalProceedMs = 0;
            _localEventLastActMs = 0;
            _pendingLocalMendTarget = null;
            _telegraphedCombatSig = 0;
            _agencyTelegraphPending = false;
            _agencyTelegraphBoardSig = 0;
            _agencyTelegraphUntilMs = 0;
            AutopilotProbOverlay?.Clear();
            party.ActiveCardReward.Clear();
            _mendPleaShown = false;
            _wasInCombat = false;
            _combatWasClose = false;
            ResetCombatBanterState();
            Negotiations.ResetCombat();
            Superlatives.OnRoomChanged();
            _emergent.ResetCombat();
            _chemistry.OnRoomChanged();
            bool dirReset = Directives.ResetCombat() | Directives.ResetRoom();
            if (dirReset)
            {
                BroadcastDirectivesIfHybrid(party);
            }
            ClearHoldState(party);
            Bubbles?.ClearAll();
            _pendingVoicePileOns.Clear();
            ulong roomEnteredMs = Time.GetTicksMsec();
            bool deckEm = TryEmitEmergentReaction(party, _emergent.CheckDecks(party, run, roomEnteredMs, forceScan: true));
            if (!deckEm)
            {
                TryEmitChemistryBubble(party, _chemistry.TryPreBossHuddle(party, run, roomEnteredMs));
            }
            _lastEventPage = -1;
#if !STS2_V0111
            _lastTreasureRound = -1;
#endif
        }

        // 0. Fire any ready delayed Talk Back banter comebacks, 2-beat bot chemistry clapbacks & staggered multi-bot pile-ons (non-blocking)
        ulong now = Time.GetTicksMsec();
        ProcessPendingComebacks(party, now);
        ProcessPendingChemistry(party, run, now);
        ProcessPendingVoicePileOns(party, run, now);

        // 1. Always answer pending remote choices immediately (unblocks Mend target / card select / etc.)
        if (ProcessPendingRemoteChoices(party))
        {
            return;
        }

        if (now < _lastStepMs || now - _lastStepMs < (ulong)Math.Max(150, _cfg.EffectiveStepDelayMs))
        {
            return;
        }

        // 2. Combat phase
        if (CombatManager.Instance != null && CombatManager.Instance.IsInProgress)
        {
            _wasInCombat = true;
            if (!_combatWasClose)
            {
                for (int i = 0; i < run.Players.Count; i++)
                {
                    var cr = run.Players[i].Creature;
                    if (!cr.IsAlive || (cr.MaxHp > 0 && (double)cr.CurrentHp / cr.MaxHp < 0.30))
                    {
                        _combatWasClose = true;
                        break;
                    }
                }
            }
            CombatState? emCs = CombatManager.Instance.DebugOnlyGetState();
            if (emCs != null)
            {
                bool allowBubble = string.IsNullOrEmpty(StatusBanner);
                bool chemFired = TryEmitChemistryBubble(party, _chemistry.ObserveCombat(party, run, emCs, now, allowEmit: allowBubble));
                if (!chemFired && allowBubble)
                {
                    TryEmitEmergentReaction(party, _emergent.ObserveCombat(party, run, emCs, now, _lastYieldSpeakerSeat));
                }
            }
            if (StepCombat(party, rm, run, now))
            {
                _lastStepMs = now;
            }
            return;
        }
        StatusBanner = "";
        _yieldBoardSig = 0;
        _cachedYieldSig = 0;
        _inflightTask = null;
        _inflightSig = 0;
        _telegraphedCombatSig = 0;
        ClearHoldState(party);

        if (_wasInCombat)
        {
            AutopilotProbOverlay?.Clear();
            bool wasClose = _combatWasClose;
            _wasInCombat = false;
            _combatWasClose = false;
            Superlatives.SyncCombatHistory(party, run);
            ResetCombatBanterState();
            _agencyTelegraphPending = false;
            _agencyTelegraphBoardSig = 0;
            _agencyTelegraphUntilMs = 0;
            Negotiations.ResetCombat();
            if (Directives.ResetCombat())
            {
                BroadcastDirectivesIfHybrid(party);
            }
            bool chemEnded = TryEmitChemistryBubble(party, _chemistry.OnCombatEnded(party, run, wasClose, now, allowEmit: string.IsNullOrEmpty(StatusBanner)));
            bool emergentEnded = false;
            if (chemEnded)
            {
                _emergent.ResetCombat();
            }
            else
            {
                emergentEnded = TryEmitEmergentReaction(party, _emergent.OnCombatEnded(party, run, now));
            }
            if (!chemEnded && !emergentEnded && !run.IsGameOver && run.CurrentRoom is CombatRoom && !Entry.IsSmokeTest && _cfg.SpeechBubbles && string.IsNullOrEmpty(StatusBanner))
            {
                int survivor = FindAliveAiSeatWithPersonality(party, run, BotPersonality.HypeMan);
                if (survivor < 0)
                {
                    foreach (int s in party.AiSeats)
                    {
                        if (s >= 0 && s < run.Players.Count && run.Players[s].Creature.IsAlive && CanEmitForSeat(party, s))
                        {
                            survivor = s;
                            break;
                        }
                    }
                }
                if (survivor >= 0)
                {
                    string pers = party.GetSeatPersonality(survivor);
                    string? line = _banter.TryVictoryFlex(wasClose, pers, out bool isRoast);
                    EmitBanter(party, survivor, line, isRoast: isRoast);
                }
            }
        }

        // 3. Out-of-combat room phases + map voting (+ meme-deck check after rewards/shops/events)
        TryEmitEmergentReaction(party, _emergent.CheckDecks(party, run, now));
        if (StepRoomAndVotes(party, rm, run))
        {
            _lastStepMs = now;
        }
    }

    private bool ProcessPendingRemoteChoices(AiPartyRun party)
    {
        if (party.PendingChoices.Count == 0) return false;
        PendingRemoteChoice pc = party.PendingChoices[0];
        party.PendingChoices.RemoveAt(0);

        if (!party.IsAiSeat(pc.Seat)) return true;
        AiVirtualClient? client = party.Client(pc.Seat);
        if (client == null) return true;

        bool choiceSent = false;
        try
        {
            // Case A: Pending Mend target selection
            if (party.PendingMendTarget.TryGetValue(pc.Seat, out Player? mendTarget))
            {
                party.PendingMendTarget.Remove(pc.Seat);
                client.SendChoice(pc.ChoiceId, PlayerChoiceResult.FromPlayerId(mendTarget.NetId));
                choiceSent = true;
                Log.Info($"Seat {pc.Seat} answered Mend choice #{pc.ChoiceId} -> NetId {mendTarget.NetId}");
                return true;
            }

            // Case B: Active Post-Combat Card Reward drafting (scored off-thread by SpireNet 6-char specialist!)
            if (party.ActiveCardReward.TryGetValue(pc.Seat, out CardReward? activeCr) && !activeCr.SuccessfullySelected)
            {
                IReadOnlyList<CardRewardAlternative> alts =
                    party.CardRewardAlternatives.TryGetValue(activeCr, out IReadOnlyList<CardRewardAlternative>? savedAlts)
                        ? savedAlts
                        : Array.Empty<CardRewardAlternative>();

                string seatArch = party.GetSeatArchetype(pc.Seat);
                string seatPers = party.GetSeatPersonality(pc.Seat);
                if (_brain is TcpBrain tcp)
                {
                    var (frame, actions) = tcp.EncodeCardRewardOnMainThread(party.Run, activeCr, pc.Seat, alts);
                    if (frame != null && actions.Count > 0)
                    {
                        string ch = pc.Player.Character.Id.Entry;
                        int seat = pc.Seat;
                        uint choiceId = pc.ChoiceId;
                        Player pl = pc.Player;
                        _ = Task.Run(() =>
                        {
                            var res = tcp.ResolveCardRewardOffThread(frame, actions, ch, seat, activeCr, alts, seatArch, seatPers);
                            Callable.From(() =>
                            {
                                if (AiPartyRun.Current != party || party.Run.IsGameOver) return;
                                var (choiceIdx, desc) = res ?? (_brain is TcpBrain tcpFb
                                    ? tcpFb.ChooseCardReward(party.Run, pl, seat, activeCr, alts, seatArch)
                                    : _brain.ChooseCardReward(party.Run, pl, seat, activeCr, alts));
                                bool isSkipOrCard = choiceIdx < activeCr._cards.Count ||
                                    (choiceIdx - activeCr._cards.Count >= 0 &&
                                     choiceIdx - activeCr._cards.Count < alts.Count &&
                                     alts[choiceIdx - activeCr._cards.Count].OptionId.Contains("SKIP", StringComparison.OrdinalIgnoreCase));
                                // Snapshot BEFORE SendChoice: SendChoice synchronously resumes CardReward.OnSelect,
                                // which mutates activeCr._cards via RemoveAll and shifts remaining indices!
                                CardModel? draftedCard = choiceIdx >= 0 && choiceIdx < activeCr._cards.Count
                                    ? activeCr._cards[choiceIdx].Card
                                    : null;
                                List<CardCreationResult> offeredCards = new List<CardCreationResult>(activeCr._cards);
                                if (isSkipOrCard) party.ActiveCardReward.Remove(seat);
                                client.SendChoice(choiceId, PlayerChoiceResult.FromIndex(choiceIdx));
                                client.LastActionText = desc;
                                Log.Info($"Seat {seat} answered CardReward choice #{choiceId} -> idx={choiceIdx} ({desc})");
                                bool draftChem = isSkipOrCard && TryEmitChemistryBubble(
                                    party,
                                    _chemistry.OnBotCardDrafted(party, party.Run, seat, draftedCard, offeredCards, Time.GetTicksMsec()));
                                if (!draftChem && draftedCard != null && CanEmitForSeat(party, seat))
                                {
                                    bool isRoast = !string.Equals(seatPers, BotPersonality.HypeMan, StringComparison.Ordinal);
                                    EmitBanter(party, seat, _banter.TryDraftShade(draftedCard.Title, isRemoval: false, seatPers), isRoast: isRoast);
                                }
                            }).CallDeferred();
                        });
                        return true;
                    }
                }

                var (choiceIdxSync, descSync) = _brain is TcpBrain tcpSync
                    ? tcpSync.ChooseCardReward(party.Run, pc.Player, pc.Seat, activeCr, alts, seatArch)
                    : _brain.ChooseCardReward(party.Run, pc.Player, pc.Seat, activeCr, alts);
                bool isSkipOrCardSync = choiceIdxSync < activeCr._cards.Count ||
                    (choiceIdxSync - activeCr._cards.Count >= 0 &&
                     choiceIdxSync - activeCr._cards.Count < alts.Count &&
                     alts[choiceIdxSync - activeCr._cards.Count].OptionId.Contains("SKIP", StringComparison.OrdinalIgnoreCase));
                // Snapshot BEFORE SendChoice (same synchronous _cards.RemoveAll mutation hazard as async path).
                CardModel? draftedCardSync = choiceIdxSync >= 0 && choiceIdxSync < activeCr._cards.Count
                    ? activeCr._cards[choiceIdxSync].Card
                    : null;
                List<CardCreationResult> offeredCardsSync = new List<CardCreationResult>(activeCr._cards);
                if (isSkipOrCardSync)
                {
                    party.ActiveCardReward.Remove(pc.Seat);
                }
                client.SendChoice(pc.ChoiceId, PlayerChoiceResult.FromIndex(choiceIdxSync));
                choiceSent = true;
                client.LastActionText = descSync;
                Log.Info($"Seat {pc.Seat} answered CardReward choice #{pc.ChoiceId} -> idx={choiceIdxSync} ({descSync})");
                bool draftChemSync = isSkipOrCardSync && TryEmitChemistryBubble(
                    party,
                    _chemistry.OnBotCardDrafted(party, party.Run, pc.Seat, draftedCardSync, offeredCardsSync, Time.GetTicksMsec()));
                if (!draftChemSync && draftedCardSync != null && CanEmitForSeat(party, pc.Seat))
                {
                    bool isRoast = !string.Equals(seatPers, BotPersonality.HypeMan, StringComparison.Ordinal);
                    EmitBanter(party, pc.Seat, _banter.TryDraftShade(draftedCardSync.Title, isRemoval: false, seatPers), isRoast: isRoast);
                }
                return true;
            }

            // Case C: Captured CardSelectCmd.From* prompt (Attack/Skill Potions, Smith upgrades, Shop card removal,
            //         Hand discard/exhaust/upgrade, Transform, Enchant, CombatPile) — scored off-thread by SpireNet!
            if (pc.Prompt != null)
            {
                List<CardModel> raw = pc.RawCandidates ?? BotSelectionCapture.RebuildCandidates(pc.Prompt);
                BotSelectionRules rules = BotSelectionCapture.ComputeRules(pc.Prompt, raw.Count);
                if (raw.Count == 0 || rules.OnlyCancel)
                {
                    client.SendChoice(pc.ChoiceId, BotSelectionCapture.EncodeAnswer(pc.Prompt, raw, Array.Empty<CardModel>()));
                    choiceSent = true;
                    Log.Info($"Seat {pc.Seat} answered CardSelect ({pc.Prompt.Kind}) #{pc.ChoiceId} -> empty/cancel");
                    return true;
                }
                _cardSelectInFlight++;
                StepRemoteCardSelectAsync(party, client, pc, raw, new List<CardModel>(4), stepGuard: 0);
                return true;
            }

            // Case D: Uncaptured combat hand card selection fallback
            PlayerCombatState? pcs = pc.Player.PlayerCombatState;
            if (CombatManager.Instance != null && CombatManager.Instance.IsInProgress && pcs != null && pcs.Hand.Cards.Count > 0)
            {
                CardModel pick = pcs.Hand.Cards[0];
                client.SendChoice(pc.ChoiceId, PlayerChoiceResult.FromMutableCombatCards(new List<CardModel> { pick }));
                choiceSent = true;
                client.LastActionText = $"Selected {pick.Title}";
                Log.Info($"Seat {pc.Seat} answered fallback combat choice #{pc.ChoiceId} -> {pick.Title}");
                return true;
            }

            // Case E: Uncaptured out-of-combat deck / reward index choice fallback
            if (pc.Player.Deck.Cards.Count > 0)
            {
                CardModel pick = pc.Player.Deck.Cards.FirstOrDefault(c => c.IsUpgradable) ?? pc.Player.Deck.Cards[0];
                client.SendChoice(pc.ChoiceId, PlayerChoiceResult.FromMutableDeckCards(new List<CardModel> { pick }));
                choiceSent = true;
                client.LastActionText = $"Picked {pick.Title}";
                Log.Info($"Seat {pc.Seat} answered fallback deck choice #{pc.ChoiceId} -> {pick.Title}");
                return true;
            }

            // Fallback: index 0
            client.SendChoice(pc.ChoiceId, PlayerChoiceResult.FromIndex(0));
            choiceSent = true;
            Log.Info($"Seat {pc.Seat} answered fallback index-0 choice #{pc.ChoiceId}");
        }
        catch (Exception e)
        {
            Log.Warn($"Seat {pc.Seat} remote choice #{pc.ChoiceId} error: {e.Message}");
            if (!choiceSent)
            {
                try { client.SendChoice(pc.ChoiceId, PlayerChoiceResult.FromIndex(0)); } catch { }
            }
        }
        return true;
    }

    private void StepRemoteCardSelectAsync(
        AiPartyRun party,
        AiVirtualClient client,
        PendingRemoteChoice pc,
        List<CardModel> raw,
        List<CardModel> picked,
        int stepGuard)
    {
        BotSelectionPrompt prompt = pc.Prompt!;
        void Finish(List<CardModel> finalPicked, string tag)
        {
            _cardSelectInFlight = Math.Max(0, _cardSelectInFlight - 1);
            if (AiPartyRun.Current != party) return;
            ChoiceCommitHelper.CommitOnce(
                sendChoice: () =>
                {
                    PlayerChoiceResult res = BotSelectionCapture.EncodeAnswer(prompt, raw, finalPicked);
                    client.SendChoice(pc.ChoiceId, res);
                },
                sendFallback: () => client.SendChoice(pc.ChoiceId, PlayerChoiceResult.FromIndex(0)),
                onPostCommit: () =>
                {
                    string names = finalPicked.Count > 0 ? string.Join(", ", finalPicked.Select(c => c.Title)) : tag;
                    client.LastActionText = $"[AI] {prompt.Kind}: {names}";
                    Log.Info($"Seat {pc.Seat} answered [CardSelect] ({prompt.Kind}) #{pc.ChoiceId} -> {names} ({tag})");
                    if (prompt.Kind is CardSelectKind.DeckUpgrade or CardSelectKind.DeckRemoval or CardSelectKind.DeckEnchant)
                    {
                        string verb = prompt.Kind switch
                        {
                            CardSelectKind.DeckUpgrade => "upgraded",
                            CardSelectKind.DeckRemoval => "removed",
                            CardSelectKind.DeckEnchant => "enchanted",
                            _ => "picked",
                        };
                        EmitActivity(party, pc.Seat, pc.Player.Character.Id.Entry, $"{verb} {names}");
                        if (prompt.Kind == CardSelectKind.DeckRemoval && finalPicked.Count > 0 && CanEmitForSeat(party, pc.Seat))
                        {
                            string remPers = party.GetSeatPersonality(pc.Seat);
                            bool isRoast = !string.Equals(remPers, BotPersonality.HypeMan, StringComparison.Ordinal);
                            EmitBanter(party, pc.Seat, _banter.TryDraftShade(finalPicked[0].Title, isRemoval: true, remPers), isRoast: isRoast);
                        }
                    }
                },
                onSendError: e => Log.Warn($"Seat {pc.Seat} CardSelect encode/send failed ({prompt}): {e.Message}"),
                onPostCommitError: e => Log.Warn($"Seat {pc.Seat} CardSelect post-send presentation failed ({prompt}): {e.Message}"));
        }

        void FallbackFinish()
        {
            BotSelectionRules r = BotSelectionCapture.ComputeRules(prompt, raw.Count);
            var fb = new List<CardModel>(picked);
            for (int i = 0; i < raw.Count && fb.Count < r.EffMin; i++)
            {
                if (!fb.Contains(raw[i])) fb.Add(raw[i]);
            }
            Finish(fb, "fallback");
        }

        if (AiPartyRun.Current != party || stepGuard > raw.Count + 6)
        {
            FallbackFinish();
            return;
        }

        if (_brain is not TcpBrain tcp)
        {
            FallbackFinish();
            return;
        }

        var (frame, actions) = tcp.EncodeCardSelectOnMainThread(
            party.Run, prompt, pc.Seat, raw, picked,
            out List<CardModel> options, out List<List<CardModel>>? members, out BotSelectionRules rules);

        void ApplyChosen(LegalAction? act, string via)
        {
            if (AiPartyRun.Current != party)
            {
                _cardSelectInFlight = Math.Max(0, _cardSelectInFlight - 1);
                return;
            }
            if (!act.HasValue)
            {
                FallbackFinish();
                return;
            }
            LegalAction a = act.Value;
            if (a.Verb == Verb.Skip || a.Verb == Verb.Cancel)
            {
                Finish(new List<CardModel>(), a.Verb.ToString());
                return;
            }
            if (a.Verb == Verb.ConfirmSelection)
            {
                Finish(picked, via);
                return;
            }
            if (a.Verb == Verb.SelectCard)
            {
                CardModel? chosen = null;
                int ord = a.Source.Index;
                if (members != null && ord >= 0 && ord < members.Count)
                {
                    foreach (CardModel cand in members[ord])
                    {
                        if (!picked.Contains(cand)) { chosen = cand; break; }
                    }
                }
                else if (a.Source.Object is CardModel cm && !picked.Contains(cm))
                {
                    chosen = cm;
                }
                else if (ord >= 0 && ord < options.Count && !picked.Contains(options[ord]))
                {
                    chosen = options[ord];
                }

                if (chosen == null)
                {
                    FallbackFinish();
                    return;
                }
                picked.Add(chosen);
                if (picked.Count >= rules.EffMax && !rules.NeedConfirm)
                {
                    Finish(picked, via);
                    return;
                }
                if (picked.Count >= rules.EffMax)
                {
                    // Reached EffMax; confirm cleanly (mirrors SpireHost)
                    Finish(picked, via);
                    return;
                }
                // Multi-pick prompt: schedule next SpireNet decision on next deferred main-thread tick
                Callable.From(() => StepRemoteCardSelectAsync(party, client, pc, raw, picked, stepGuard + 1)).CallDeferred();
                return;
            }
            FallbackFinish();
        }

        if (actions.Count == 0)
        {
            FallbackFinish();
            return;
        }
        if (frame == null && actions.Count == 1)
        {
            ApplyChosen(actions[0], "auto-single");
            return;
        }
        if (frame == null)
        {
            FallbackFinish();
            return;
        }

        string ch = pc.Player.Character.Id.Entry;
        int seat = pc.Seat;
        string promptKind = prompt.ToString();
        string seatArch = party.GetSeatArchetype(seat);
        string seatPers = party.GetSeatPersonality(seat);
        _ = Task.Run(() =>
        {
            LegalAction? chosen = tcp.ResolveCardSelectOffThread(frame, actions, ch, seat, promptKind, seatArch, seatPers);
            Callable.From(() => ApplyChosen(chosen, "SpireNet")).CallDeferred();
        });
    }

    private static ulong ComputeCombatBoardSig(RunState run, CombatState cs)
    {
        CombatManager? cm = CombatManager.Instance;
        ulong h = (ulong)cs.RoundNumber * 1315423911UL;
        for (int s = 0; s < run.Players.Count; s++)
        {
            Player p = run.Players[s];
            int handCnt = p.PlayerCombatState?.Hand.Cards.Count ?? 0;
            int energy = p.PlayerCombatState?.Energy ?? 0;
            int flags = (p.Creature.IsAlive ? 1 : 0) | ((cm != null && cm.IsPlayerReadyToEndTurn(p)) ? 2 : 0);
            h = (h * 1099511628211UL) ^ (ulong)(p.Creature.CurrentHp * 31 + p.Creature.Block * 7 + handCnt * 13 + energy * 3 + flags * 97);
        }
        foreach (var e in cs.Enemies)
        {
            h = (h * 1099511628211UL) ^ (ulong)(e.CurrentHp * 17 + e.Block * 5 + e.Powers.Count * 11);
        }
        return h == 0 ? 1UL : h;
    }

    private static int FirstAliveAiSeat(AiPartyRun party, RunState run)
    {
        foreach (int s in party.AiSeats)
        {
            if (s >= 0 && s < run.Players.Count && run.Players[s].Creature.IsAlive) return s;
        }
        return party.AiSeats.Count > 0 ? party.AiSeats[0] : -1;
    }

    private static ulong GetLocalNetId(RunManager rm)
    {
        try
        {
            return rm.NetService?.NetId ?? 0UL;
        }
        catch
        {
            return 0UL;
        }
    }

    private static string FormatWaitingTarget(RunManager rm, RunState run, AiPartyRun party, int targetSeat)
    {
        if (party.HumanSeats.Count <= 1 || targetSeat < 0 || targetSeat >= run.Players.Count)
        {
            return "YOU";
        }
        ulong localNetId = GetLocalNetId(rm);
        Player target = run.Players[targetSeat];
        if (target.NetId == localNetId) return "YOU";
        return Config.FormatCharTitle(target.Character.Id.Entry);
    }

    private void AdvanceRoundRobinAfter(AiPartyRun party, int seat)
    {
        List<int> aiSeats = party.GetControlledAiSeats();
        if (aiSeats.Count == 0) return;
        for (int i = 0; i < aiSeats.Count; i++)
        {
            if (aiSeats[i] == seat)
            {
                _roundRobinCursor = (i + 1) % aiSeats.Count;
                return;
            }
        }
        _roundRobinCursor = (_roundRobinCursor + 1) % aiSeats.Count;
    }

    private bool StepCombat(AiPartyRun party, RunManager rm, RunState run, ulong now)
    {
        CombatManager cm = CombatManager.Instance;
        CombatState? cs = cm.DebugOnlyGetState();
        if (cs == null || cs.CurrentSide != CombatSide.Player) { StatusBanner = ""; _telegraphedCombatSig = 0; AutopilotProbOverlay?.Clear(); return false; }
        if (rm.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase) return false;
        if (rm.ActionExecutor.IsRunning || !rm.ActionQueueSet.IsEmpty) return false;

        List<int> activeAiSeats = party.GetControlledAiSeats();
        List<int> activeHumanSeats = party.GetControlledHumanSeats();

        // Check whether any AI-controlled seat (including Seat 0 when AFK Autopilot is active) still has actions
        bool anyAiActive = false;
        foreach (int s in activeAiSeats)
        {
            if (s < 0 || s >= run.Players.Count) continue;
            Player p = run.Players[s];
            if (p.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(p))
            {
                anyAiActive = true;
                break;
            }
        }
        if (!anyAiActive) { StatusBanner = ""; _yieldBoardSig = 0; ClearHoldState(party); return false; }

        // Auto-clear focus target as soon as that enemy dies
        if (Directives.PruneDeadFocusTarget(cs))
        {
            _inflightTask = null;
            _inflightSig = 0;
            BroadcastDirectivesIfHybrid(party);
        }

        bool humanStillActing = false;
        foreach (int hs in activeHumanSeats)
        {
            if (hs >= 0 && hs < run.Players.Count)
            {
                Player hp = run.Players[hs];
                if (hp.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(hp))
                {
                    humanStillActing = true;
                    break;
                }
            }
        }

        // User-issued manual hold ("⏸ Wait!") or Beat 1 Telegraph 1.5s counter-ping window.
        // User manual hold NEVER auto-expires on time and NEVER releases when the human plays cards;
        // it releases ONLY on explicit ▶ Go / Resume, when the human ends their turn, or when combat ends.
        if (Directives.ManualHoldRequested)
        {
            bool humanActed = HasAnyHumanActedSinceSnap(run, party);
            bool isTelegraph = Directives.ManualHoldIsTelegraph;
            bool shouldRelease = ManualHoldPolicy.ShouldReleaseHoldOnTick(
                manualHoldRequested: true,
                isTelegraph: isTelegraph,
                inCombat: true,
                anyHumanStillActing: humanStillActing,
                humanActedSinceHold: humanActed,
                nowMs: now,
                holdUntilMs: Directives.ManualHoldUntilMs);
            if (shouldRelease)
            {
                Directives.ClearManualHold();
                StatusBanner = "";
                ClearHoldState(party);
                BroadcastDirectivesIfHybrid(party);
                UpdateHumanSnaps(run, party);
                if (isTelegraph && humanActed)
                {
                    _agencyTelegraphPending = false;
                    _agencyTelegraphBoardSig = 0;
                    _agencyTelegraphUntilMs = 0;
                }
            }
            else
            {
                if (isTelegraph)
                {
                    double remSec = Directives.ManualHoldUntilMs > now
                        ? Math.Max(0.1, (Directives.ManualHoldUntilMs - now) / 1000.0)
                        : 0.1;
                    StatusBanner = $"⚡ Telegraphing move ({remSec:0.0}s) — type 'no' or click Wait to abort";
                }
                else
                {
                    StatusBanner = "⏸ Bots waiting for you — click ▶ Go! or type 'go' when ready";
                }
                return false;
            }
        }

        // Cross-seat priority scheduling: yield when ANY live human seat has a higher-priority setup move (e.g. Bash!)
        // Respects Config.HoldWaitSeconds (10s / 16s / 25s / 0 = Until ▶ Go), capped at 7s during smoke tests.
        ulong boardSig = ComputeCombatBoardSig(run, cs);
        if (boardSig != _yieldBoardSig)
        {
            _yieldBoardSig = boardSig;
            _yieldStartedMs = now;
            _cachedYieldSig = 0;
            _inflightTask = null;
            _inflightSig = 0;
            _telegraphedCombatSig = 0;
            _agencyTelegraphPending = false;
            _agencyTelegraphBoardSig = 0;
            _agencyTelegraphUntilMs = 0;
            ClearHoldState(party);
        }

        // Beat 1 Telegraph completion: if the 1.5s counter-ping window elapsed without human abort, commit the move!
        if (_agencyTelegraphPending && _agencyTelegraphBoardSig == boardSig && now >= _agencyTelegraphUntilMs)
        {
            JointCombatChoice ajc = _agencyTelegraphChoice;
            _agencyTelegraphPending = false;
            _agencyTelegraphBoardSig = 0;
            _agencyTelegraphUntilMs = 0;
            if (party.IsAiSeat(ajc.ActingSeat) && ajc.ActingSeat >= 0 && ajc.ActingSeat < run.Players.Count)
            {
                Player aPlayer = run.Players[ajc.ActingSeat];
                if (aPlayer.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(aPlayer))
                {
                    StatusBanner = "";
                    _cachedYieldSig = 0;
                    ClearHoldState(party);
                    DispatchCombatMove(party, rm, run, ajc.ActingSeat, cs, ajc.Move, wasSilentCrime: false);
                    AdvanceRoundRobinAfter(party, ajc.ActingSeat);
                    return true;
                }
            }
        }
        ulong waitedMs = now >= _yieldStartedMs ? now - _yieldStartedMs : 0UL;
        ulong yieldMaxMs = EffectiveHumanYieldMaxMs();
        bool indefiniteHold = yieldMaxMs == 0UL;
        bool allowYield = humanStillActing && (indefiniteHold || waitedMs < yieldMaxMs) && boardSig != _skippedYieldSig;

        // If Seat 0 AFK already telegraphed its probability badges on this exact boardSig, dispatch after the brief watchable beat!
        if (_telegraphedCombatSig == boardSig && party.IsLocalSeatAfkAutopilot)
        {
            if (now < _telegraphedCombatExecMs)
            {
                return false;
            }
            JointCombatChoice tjc = _telegraphedCombatChoice;
            _telegraphedCombatSig = 0;
            if (party.IsSeatAiControlled(tjc.ActingSeat) && tjc.ActingSeat >= 0 && tjc.ActingSeat < run.Players.Count)
            {
                Player tPlayer = run.Players[tjc.ActingSeat];
                if (tPlayer.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(tPlayer))
                {
                    StatusBanner = "";
                    _cachedYieldSig = 0;
                    ClearHoldState(party);
                    float tPwin = tjc.Pwin ?? (_brain is TcpBrain tbT ? tbT.LastPwin : -1f);
                    bool roastedT = EvaluateBlunderRoast(party, run, cs, tPwin, tjc.ActingSeat, allowEmit: true);
                    if (!roastedT) TryEmitLowHpShade(party, run, cs);
                    DispatchCombatMove(party, rm, run, tjc.ActingSeat, cs, tjc.Move);
                    AdvanceRoundRobinAfter(party, tjc.ActingSeat);
                    return true;
                }
            }
        }

        // Fast path: if we already know we are yielding on this exact boardSig, update banner/timer in ~0.001ms (ZERO TCP!)
        if (allowYield && _cachedYieldSig == boardSig && _cachedYieldChoice.YieldToHuman)
        {
            string who = FormatWaitingTarget(rm, run, party, _cachedYieldChoice.ActingSeat);
            StatusBanner = indefiniteHold
                ? $"⏳ Waiting for {who}: {_cachedYieldChoice.YieldHint} (click ▶ Go)"
                : $"⏳ Waiting for {who}: {_cachedYieldChoice.YieldHint} ({Math.Max(0.1, (yieldMaxMs - waitedMs) / 1000.0):0.0}s)";
            return false;
        }

        JointCombatChoice? joint = null;
        if (_brain is TcpBrain tcp)
        {
            // Non-blocking background TCP inference: NEVER freeze Godot's main render thread!
            int dirRev = Directives.Revision;
            int afkGen = _afkGeneration;
            int liveCfgRev = LiveConfigRevision;
            if (_inflightTask != null
                && _inflightSig == boardSig
                && _inflightAllowYield == allowYield
                && _inflightDirectiveRev == dirRev
                && _inflightAfkGen == afkGen
                && _inflightLiveConfigRev == liveCfgRev)
            {
                if (!_inflightTask.IsCompleted)
                {
                    return false; // still computing off-thread (~30ms) — render smoothly at 60 FPS!
                }
                joint = _inflightTask.IsCompletedSuccessfully ? _inflightTask.Result : null;
                _inflightTask = null;
                _inflightSig = 0;
            }
            else
            {
                var (frame, actions) = tcp.EncodeJointCombatOnMainThread(run, cs);
                if (frame != null && actions.Count > 0)
                {
                    float[]? combatBiases = Directives.BuildCombatActionBiases(actions, run, cs, activeAiSeats);
                    _inflightSig = boardSig;
                    _inflightAllowYield = allowYield;
                    _inflightDirectiveRev = dirRev;
                    _inflightAfkGen = afkGen;
                    _inflightLiveConfigRev = liveCfgRev;
                    HashSet<int> aiSeatsSnap = new HashSet<int>(activeAiSeats);
                    Dictionary<int, string> seatPersSnap = SnapshotSeatPersonalities(party);
                    bool wantAfkProbs = party.IsLocalSeatAfkAutopilot && !Entry.IsSmokeTest;
                    _inflightTask = Task.Run(() => tcp.ResolveJointCombatOffThread(frame, actions, run, allowYield, aiSeatsSnap, combatBiases, seatPersSnap, captureProbs: wantAfkProbs));
                    return false; // kicked off off-thread; next frame picks it up cleanly!
                }
            }
        }
        else
        {
            joint = _brain.ChooseJointCombatMove(run, cs, allowYield);
        }

        if (joint.HasValue)
        {
            JointCombatChoice jc = joint.Value;
            float curPwin = jc.Pwin ?? (_brain is TcpBrain tb ? tb.LastPwin : -1f);
            if (jc.YieldToHuman && allowYield && party.IsSeatHumanControlled(jc.ActingSeat))
            {
                EvaluateBlunderRoast(party, run, cs, curPwin, preferredSpeakerSeat: -1, allowEmit: false);
                _cachedYieldSig = boardSig;
                _cachedYieldChoice = jc;
                double remSec = indefiniteHold ? 0.0 : Math.Max(0.1, (yieldMaxMs - waitedMs) / 1000.0);
                string who = FormatWaitingTarget(rm, run, party, jc.ActingSeat);
                StatusBanner = indefiniteHold
                    ? $"⏳ Waiting for {who}: {jc.YieldHint} (click ▶ Go)"
                    : $"⏳ Waiting for {who}: {jc.YieldHint} ({remSec:0.0}s)";
                int spSeat = party.IsAiSeat(jc.RequestSpeakerSeat) && jc.RequestSpeakerSeat < run.Players.Count
                    ? jc.RequestSpeakerSeat
                    : FirstAliveAiSeat(party, run);
                _lastYieldSpeakerSeat = spSeat;
                if (spSeat >= 0 && spSeat < run.Players.Count && !string.IsNullOrEmpty(jc.RequestSpeech))
                {
                    Player spPlayer = run.Players[spSeat];
                    Bubbles?.ShowRequest(spPlayer, spSeat, jc.RequestSpeech, _yieldStartedMs, yieldMaxMs);
                    if (party.IsHybridMultiplayer)
                    {
                        _hasActiveRemoteHold = true;
                        BubbleSyncProtocol.BroadcastBubble(
                            spSeat,
                            spPlayer.Character.Id.Entry,
                            jc.RequestSpeech,
                            isHold: true,
                            holdDurationSec: indefiniteHold ? 0.0 : Math.Max(0.5, remSec));
                    }
                }
                return false;
            }
            if (party.IsSeatAiControlled(jc.ActingSeat) && jc.ActingSeat >= 0 && jc.ActingSeat < run.Players.Count)
            {
                Player jPlayer = run.Players[jc.ActingSeat];
                if (jPlayer.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(jPlayer))
                {
                    if (party.IsLocalSeatAfkAutopilot && jc.Actions != null && jc.ActionProbs != null)
                    {
                        int localSeat = party.LocalSeat;
                        if (jc.ProbsSeat == null || jc.ProbsSeat.Value == localSeat)
                        {
                            AutopilotProbOverlay?.UpdateDecision(
                                AutopilotDecisionSurface.Combat,
                                run,
                                jc.Actions,
                                jc.ActionProbs,
                                seatFilter: localSeat);
                        }
                        if (jc.ActingSeat == localSeat && !Entry.IsSmokeTest)
                        {
                            _telegraphedCombatSig = boardSig;
                            _telegraphedCombatExecMs = now + 380UL;
                            _telegraphedCombatChoice = jc;
                            return false;
                        }
                    }

                    StatusBanner = "";
                    _cachedYieldSig = 0;
                    ClearHoldState(party);

                    // Human-Like Models Phase 1 — Beat 1: Telegraph vs. Silent Crime on high-impulse AI moves
                    bool wasSilentCrime = false;
                    if (party.IsAiSeat(jc.ActingSeat)
                        && !Entry.IsSmokeTest
                        && humanStillActing
                        && TryEvaluateBeat1Telegraph(party, run, cs, jc.ActingSeat, jc.Move, out TelegraphDecision td))
                    {
                        if (td.Kind == TelegraphDecisionKind.Telegraph && !string.IsNullOrEmpty(td.TelegraphLine))
                        {
                            _agencyTelegraphPending = true;
                            _agencyTelegraphBoardSig = boardSig;
                            _agencyTelegraphUntilMs = now + td.CounterPingWindowMs;
                            _agencyTelegraphChoice = jc;
                            Directives.RequestManualHold(now, td.CounterPingWindowMs, isTelegraph: true);
                            UpdateHumanSnaps(run, party);
                            ShowAndBroadcastCallout(party, jPlayer, jc.ActingSeat, td.TelegraphLine, 2600,
                                meta: new BanterSpeechMeta { Trigger = "telegraph", Source = "template" });
                            Log.Info($"[Agency/Beat1] S{jc.ActingSeat} telegraphed '{td.TelegraphLine}' ({td.CounterPingWindowMs}ms window, p={td.TelegraphProbability:F2}).");
                            return false;
                        }
                        wasSilentCrime = td.MarkSilentCrime;
                    }

                    bool roasted = EvaluateBlunderRoast(party, run, cs, curPwin, jc.ActingSeat, allowEmit: true);
                    if (!roasted)
                    {
                        TryEmitLowHpShade(party, run, cs);
                    }
                    DispatchCombatMove(party, rm, run, jc.ActingSeat, cs, jc.Move, wasSilentCrime: wasSilentCrime);
                    AdvanceRoundRobinAfter(party, jc.ActingSeat);
                    return true;
                }
            }
        }

        // Fallback: per-seat round-robin across AI-controlled seats ONLY (never an active human seat!)
        StatusBanner = "";
        ClearHoldState(party);
        TryEmitLowHpShade(party, run, cs);
        int aiCount = activeAiSeats.Count;
        if (aiCount > 0)
        {
            int startIdx = ((_roundRobinCursor % aiCount) + aiCount) % aiCount;
            for (int tries = 0; tries < aiCount; tries++)
            {
                int idx = (startIdx + tries) % aiCount;
                int seat = activeAiSeats[idx];
                if (seat < 0 || seat >= run.Players.Count) continue;
                Player p = run.Players[seat];
                if (!p.Creature.IsAlive) continue;
                if (cm.IsPlayerReadyToEndTurn(p)) continue;

                CombatMove move = _brain.ChooseCombatMove(run, cs, p, seat);
                DispatchCombatMove(party, rm, run, seat, cs, move);
                _roundRobinCursor = (idx + 1) % aiCount;
                return true;
            }
        }
        return false;
    }

    private void DispatchCombatMove(
        AiPartyRun party,
        RunManager rm,
        RunState run,
        int seat,
        CombatState cs,
        CombatMove move,
        bool wasSilentCrime = false)
    {
        if (seat < 0 || seat >= run.Players.Count) return;
        // Hard invariant: NEVER dispatch an AI bot card/potion/end-turn while a user Manual Hold is active!
        if (Directives.ManualHoldRequested && !Directives.ManualHoldIsTelegraph && party.IsAiSeat(seat))
        {
            Log.Info($"[Directives] Blocked combat move {move.Kind} for S{seat} while user ManualHold is active.");
            return;
        }
        Player player = run.Players[seat];
        bool isLocalAfk = !party.IsAiSeat(seat) && party.IsLocalSeatAfkAutopilot && seat == party.LocalSeat;
        AiVirtualClient? client = isLocalAfk ? null : party.Client(seat);
        if (!isLocalAfk && client == null) return;

        if (party.IsAiSeat(seat) && !isLocalAfk)
        {
            RecordCombatEpisode(party, run, cs, player, seat, move, wasSilentCrime);
        }

        if (move.Kind == CombatMoveKind.PlayCard || move.Kind == CombatMoveKind.UsePotion)
        {
            if (party.IsAiSeat(seat))
            {
                _lastActingAiSeat = seat;
                _lastActingAiRound = cs.RoundNumber;
            }
        }
        int targetHumanSeat = -1;
        if (move.Target != null)
        {
            foreach (int hs in party.GetControlledHumanSeats())
            {
                if (hs >= 0 && hs < run.Players.Count && ReferenceEquals(move.Target, run.Players[hs].Creature))
                {
                    targetHumanSeat = hs;
                    break;
                }
            }
        }
        string targetLabel = targetHumanSeat >= 0 && party.HumanSeats.Count > 1
            ? Config.FormatCharTitle(run.Players[targetHumanSeat].Character.Id.Entry)
            : "you";

        if (move.Kind == CombatMoveKind.PlayCard && move.Card != null)
        {
            Superlatives.RecordCombatCard(party, run, seat, move.Card, move.Target);
            _chemistry.RecordAllyCombatSupport(run, seat, move.Target, isPotion: false);
            PlayCardAction act = new PlayCardAction(move.Card, move.Target);
            if (isLocalAfk)
            {
                rm.ActionQueueSynchronizer.RequestEnqueue(act);
                party.LocalSeatLastActionText = $"[AFK] {move.Description}";
            }
            else
            {
                client!.SendAction(act);
                client.LastActionText = move.Description;
            }
            if (targetHumanSeat >= 0 && !isLocalAfk)
            {
                ShowAndBroadcastCallout(party, player, seat, $"Playing {move.Card.Title} on {targetLabel}!", 4000,
                    meta: new BanterSpeechMeta { Trigger = "combat_card", Source = "template" });
            }
            return;
        }
        if (move.Kind == CombatMoveKind.UsePotion && move.Potion != null)
        {
            Creature? target = move.Target;
            if (target == null && move.Potion.IsValidTarget(player.Creature))
            {
                target = player.Creature;
            }
            Superlatives.RecordPotionUse(party, run, seat, move.Potion, target);
            _chemistry.RecordAllyCombatSupport(run, seat, target, isPotion: true);
            if (isLocalAfk)
            {
                rm.ActionQueueSynchronizer.RequestEnqueue(new UsePotionAction(move.Potion, target, isCombatInProgress: true));
                party.LocalSeatLastActionText = $"[AFK] {move.Description}";
            }
            else
            {
                client!.SendPotionUse(move.Potion, target, isCombatInProgress: true);
                client.LastActionText = move.Description;
            }
            if (targetHumanSeat >= 0 && !isLocalAfk)
            {
                ShowAndBroadcastCallout(party, player, seat, $"Catch! Using {move.Potion.Title.GetFormattedText()} on {targetLabel}!", 4200,
                    meta: new BanterSpeechMeta { Trigger = "combat_potion", Source = "template" });
            }
            return;
        }
        EndPlayerTurnAction endAct = new EndPlayerTurnAction(player, cs.RoundNumber);
        if (isLocalAfk)
        {
            rm.ActionQueueSynchronizer.RequestEnqueue(endAct);
            party.LocalSeatLastActionText = "[AFK] Ended Turn";
            AutopilotProbOverlay?.Clear();
        }
        else
        {
            client!.SendAction(endAct);
            client.LastActionText = "Ended Turn";
        }
    }

    private bool StepRoomAndVotes(AiPartyRun party, RunManager rm, RunState run)
    {
        if (rm.ActionExecutor.IsRunning) return false;

        int localSeat = party.LocalSeat;
        bool localAfk = party.IsLocalSeatAfkAutopilot && localSeat >= 0 && localSeat < run.Players.Count && !party.IsAiSeat(localSeat);
        Player? localPlayer = localAfk ? run.Players[localSeat] : null;

        // Auto-dismiss blocking FTUE modals (combat_reward_ftue, relic_ftue, merchant_ftue, etc.) while AFK Autopilot is active
        if (localAfk && TryDismissLocalAfkFtueModal(localSeat))
        {
            return true;
        }

        // Advance finished Crystal Sphere minigame overlay if present under AFK Autopilot
        if (localAfk
            && NOverlayStack.Instance != null
            && GodotObject.IsInstanceValid(NOverlayStack.Instance)
            && NOverlayStack.Instance.Peek() is NCrystalSphereScreen crystal
            && GodotObject.IsInstanceValid(crystal)
            && crystal._proceedButton != null
            && GodotObject.IsInstanceValid(crystal._proceedButton)
            && crystal._proceedButton.IsEnabled
            && CanAttemptLocalProceed(Time.GetTicksMsec()))
        {
            _lastLocalProceedMs = Time.GetTicksMsec();
            try
            {
                crystal._proceedButton.ForceClick();
                party.LocalSeatLastActionText = "[AFK] Proceeding";
                Log.Info($"[AFK] S{localSeat} clicked Proceed on NCrystalSphereScreen");
                return true;
            }
            catch (Exception e)
            {
                Log.Warn($"[AFK] S{localSeat} NCrystalSphereScreen Proceed error: {e.Message}");
            }
        }

        // 0. Post-Combat & Room Rewards Looting (Gold, Relics, Potions, SpireNet Card Drafting!)
        RewardsSetSynchronizer? rss = rm.RewardsSetSynchronizer;
        if (localAfk && StepLocalAfkCardRewardScreen(party, rm, run, localSeat, localPlayer!, rss))
        {
            return true;
        }
        if (localAfk && StepLocalAfkDeckUpgradeScreen(party, run, localSeat))
        {
            return true;
        }
        if (rss != null && rss._rewardStates != null)
        {
            foreach (int s in party.AiSeats)
            {
                if (s < 0 || s >= rss._rewardStates.Count) continue;
                AiVirtualClient? client = party.Client(s);
                if (client == null) continue;
                var stack = rss._rewardStates[s].rewardsStack;
                if (stack == null || stack.Count == 0) continue;

                RewardsSet set = stack[stack.Count - 1].set;
                if (rss.IsRewardsSetCompleted(set)) continue;

                bool tookOne = false;
                for (int i = 0; i < set.Rewards.Count; i++)
                {
                    Reward r = set.Rewards[i];
                    if (r.SuccessfullySelected) continue;
                    if (r is LinkedRewardSet || r.ParentRewardSet != null) continue;
                    if (!IsRewardEffectiveForBot(r, client.Player)) continue;
                    if (!_rewardTaken.Add((s, set.Id, i))) continue;

                    if (r is CardReward cr)
                    {
                        party.ActiveCardReward[s] = cr;
                    }
                    client.Send(new RewardSelectedMessage
                    {
                        location = client.Location,
                        setId = set.Id,
                        rewardIndex = i,
                    });
                    client.LastActionText = DescribeReward(r);
                    Log.Info($"Seat {s} took reward #{i} (set {set.Id}): {client.LastActionText}");
                    tookOne = true;
                    break;
                }
                if (tookOne) return true;

                // Non-terminal reward sets (e.g. event/chest sets) should be skipped once looted so room exit never stalls
                if (!(set.Room is CombatRoom) && _rewardSetSkipped.Add((s, set.Id)))
                {
                    client.Send(new RewardSetSkippedMessage
                    {
                        location = client.Location,
                        setId = set.Id,
                    });
                    return true;
                }
            }

            if (localAfk && StepLocalAfkRewards(party, rm, run, localSeat, localPlayer!, rss))
            {
                return true;
            }
        }

        // A. Campfire (RestSiteRoom)
        if (run.CurrentRoom is RestSiteRoom)
        {
            // Complete pending local AFK Mend target selection if NTargetManager is awaiting a click
            // (covers both BRB-initiated Mend and human-initiated Mend before toggling BRB ON!)
            if (localAfk && (_pendingLocalMendTarget != null || IsTargetSelectionOpen()) && TryCompleteLocalAfkMendTarget(party, run, localSeat))
            {
                return true;
            }

            // If an AI teammate is hurt (<55% HP) while ANY active human teammate is healthy (>=70% HP), let them ask for a Mend!
            if (!_mendPleaShown && run.Players.Count > 1)
            {
                _mendPleaShown = true;
                bool anyHealthyHuman = false;
                foreach (int hs in party.GetControlledHumanSeats())
                {
                    if (hs < 0 || hs >= run.Players.Count) continue;
                    Player hp = run.Players[hs];
                    double humanFrac = hp.Creature.MaxHp > 0 ? (double)hp.Creature.CurrentHp / hp.Creature.MaxHp : 1.0;
                    if (hp.Creature.IsAlive && humanFrac >= 0.70)
                    {
                        anyHealthyHuman = true;
                        break;
                    }
                }
                if (anyHealthyHuman)
                {
                    int lowSeat = -1;
                    double lowFrac = 0.55;
                    foreach (int s in party.AiSeats)
                    {
                        if (s < 0 || s >= run.Players.Count) continue;
                        Player ap = run.Players[s];
                        if (!ap.Creature.IsAlive || ap.Creature.MaxHp <= 0) continue;
                        double f = (double)ap.Creature.CurrentHp / ap.Creature.MaxHp;
                        if (f < lowFrac) { lowFrac = f; lowSeat = s; }
                    }
                    if (lowSeat >= 0)
                    {
                        Player hurt = run.Players[lowSeat];
                        ShowAndBroadcastCallout(
                            party,
                            hurt,
                            lowSeat,
                            $"I'm down to {hurt.Creature.CurrentHp}/{hurt.Creature.MaxHp} HP... could someone Mend me?",
                            6500,
                            meta: new BanterSpeechMeta { Trigger = "low_hp", Source = "template" });
                    }
                }
            }

            RestSiteSynchronizer sync = rm.RestSiteSynchronizer;
            Superlatives.PollHumanRestMends(party, rm, run);
            _chemistry.ObserveRestSite(party, rm, run);
            foreach (int s in party.AiSeats)
            {
                if (_restActed.Contains(s)) continue;
                AiVirtualClient? client = party.Client(s);
                if (client == null || !client.Player.Creature.IsAlive) { _restActed.Add(s); continue; }

                IReadOnlyList<RestSiteOption> opts = sync.GetOptionsForPlayer(client.Player);
                if (opts == null || opts.Count == 0) { _restActed.Add(s); continue; }

                _restActed.Add(s);
                if (_brain is TcpBrain tcpRest)
                {
                    var (rFrame, rActions) = tcpRest.EncodeRestOnMainThread(run, client.Player, s, opts);
                    if (rFrame != null && rActions.Count > 0)
                    {
                        float[]? restBiases = Directives.BuildRestActionBiases(rActions, opts);
                        int seatCapture = s;
                        Player plCapture = client.Player;
                        string chCapture = plCapture.Character.Id.Entry;
                        string persCapture = party.GetSeatPersonality(s);
                        AiVirtualClient clCapture = client;
                        _ = Task.Run(() =>
                        {
                            RestMove? mvOpt = tcpRest.ResolveRestOffThread(rFrame, rActions, run, chCapture, seatCapture, opts, restBiases, persCapture);
                            Callable.From(() =>
                            {
                                if (AiPartyRun.Current != party || party.Run.IsGameOver) return;
                                RestMove mv = mvOpt
                                    ?? TryBuildDirectiveMendMove(run, plCapture, opts)
                                    ?? _brain.ChooseRestMove(run, plCapture, seatCapture, opts);
                                DispatchRestMove(party, clCapture, seatCapture, opts, mv);
                            }).CallDeferred();
                        });
                        return true;
                    }
                }
                {
                    RestMove mv = TryBuildDirectiveMendMove(run, client.Player, opts)
                        ?? _brain.ChooseRestMove(run, client.Player, s, opts);
                    DispatchRestMove(party, client, s, opts, mv);
                    return true;
                }
            }

            if (localAfk && StepLocalAfkRestSite(party, rm, run, localSeat, localPlayer!, sync))
            {
                return true;
            }
        }

        // A2. Merchant Room — AI teammates browse their own Shop inventory & buy SpireNet-scored items!
#if !STS2_V0111
        if (run.CurrentRoom is MerchantRoom && party.PendingChoices.Count == 0 && _cardSelectInFlight == 0)
        {
            MerchantSynchronizer msync = rm.MerchantSynchronizer;
            foreach (int s in party.AiSeats)
            {
                if (_shopDone.Contains(s) || _shopInFlight.Contains(s)) continue;
                AiVirtualClient? client = party.Client(s);
                if (client == null || !client.Player.Creature.IsAlive) { _shopDone.Add(s); continue; }

                int buys = _shopBuyCount.TryGetValue(s, out int bc) ? bc : 0;
                if (buys >= 12) { _shopDone.Add(s); continue; }

                // Respect LordsParasol auto-purchase task if running
                bool parasolBusy = false;
                foreach (RelicModel rel in client.Player.Relics)
                {
                    if (rel is LordsParasol lp && lp.LastPurchaseEverythingTask is Task pt && !pt.IsCompleted)
                    {
                        parasolBusy = true;
                        break;
                    }
                }
                if (parasolBusy) continue;

                MerchantInventory? inv = null;
                try { inv = msync.GetInventoryFor(client.Player); } catch { }
                if (inv == null || inv._purchaseInFlight) continue;

                if (_brain is not TcpBrain tcpShop)
                {
                    _shopDone.Add(s);
                    continue;
                }

                var (sFrame, sActions) = tcpShop.EncodeShopOnMainThread(run, client.Player, s, inv);
                if (sFrame == null || sActions.Count <= 1)
                {
                    _shopDone.Add(s);
                    continue;
                }

                _shopInFlight.Add(s);
                int seatCap = s;
                AiVirtualClient clCap = client;
                string chCap = client.Player.Character.Id.Entry;
                string archCap = party.GetSeatArchetype(s);
                string persCap = party.GetSeatPersonality(s);
                AbstractRoom roomCap = run.CurrentRoom;
                _ = Task.Run(() =>
                {
                    var (entry, desc) = tcpShop.ResolveShopOffThread(sFrame, sActions, chCap, seatCap, archCap, persCap);
                    Callable.From(() =>
                    {
                        _shopInFlight.Remove(seatCap);
                        if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                        if (entry != null && entry.IsStocked && entry.EnoughGold && entry.Id.HasValue)
                        {
                            int goldBefore = clCap.Player.Gold;
                            _shopBuyCount[seatCap] = (_shopBuyCount.TryGetValue(seatCap, out int curB) ? curB : 0) + 1;
                            clCap.Send(new MerchantEntryPurchasedMessage
                            {
                                Location = clCap.Location,
                                id = entry.Id.Value,
                            });
                            clCap.LastActionText = $"[Shop] {desc}";
                            int goldAfter = Math.Max(0, goldBefore - entry.Cost);
                            Log.Info($"Seat {seatCap} [Shop] purchased {desc} (gold {goldBefore}g -> ~{goldAfter}g)");
                            EmitActivity(party, seatCap, chCap, $"bought {desc}");
                            TryEmitChemistryBubble(
                                party,
                                _chemistry.OnBotShopPurchase(party, party.Run, seatCap, desc, entry.Cost, goldAfter, Time.GetTicksMsec()));
                        }
                        else
                        {
                            _shopDone.Add(seatCap);
                            Log.Info($"Seat {seatCap} [Shop] done shopping (gold={clCap.Player.Gold}g)");
                        }
                    }).CallDeferred();
                });
                return true;
            }

            if (localAfk && StepLocalAfkShop(party, rm, run, localSeat, localPlayer!, msync))
            {
                return true;
            }
        }
#else
        if (localAfk && run.CurrentRoom is MerchantRoom && party.PendingChoices.Count == 0 && _cardSelectInFlight == 0)
        {
            _shopDone.Add(localSeat);
            if (!IsMapOpenNow() && !HasBlockingOverlay() && TryClickMerchantProceed(party, rm, localSeat))
            {
                return true;
            }
        }
#endif

        // B. Treasure Room (Chest gold + Relic vote)
        if (run.CurrentRoom is TreasureRoom troom)
        {
            TreasureRoomRelicSynchronizer tsync = rm.TreasureRoomRelicSynchronizer;
            foreach (int s in party.AiSeats)
            {
                if (!_chestOpened.Contains(s))
                {
                    AiVirtualClient? client = party.Client(s);
                    _chestOpened.Add(s);
                    if (client != null)
                    {
                        client.Send(new TreasureChestOpenedMessage { Location = client.Location });
                        client.LastActionText = "Opened Chest";
                        return true;
                    }
                }
            }

            if (localAfk && !_chestOpened.Contains(localSeat))
            {
                _chestOpened.Add(localSeat);
                try
                {
                    NTreasureRoom? ntr = NRun.Instance?.TreasureRoom;
                    if (ntr != null && GodotObject.IsInstanceValid(ntr))
                    {
                        _localChestOpening = true;
                        Task openTask = ntr.OpenChest();
                        _ = ObserveLocalChestTask(openTask);
                    }
                    else
                    {
                        _localChestOpening = true;
                        Task openTask = rm.OneOffSynchronizer.DoLocalTreasureRoomRewards();
                        _ = ObserveLocalChestTask(openTask);
                    }
                    party.LocalSeatLastActionText = "[AFK] Opened Chest";
                    Log.Info($"[AFK] S{localSeat} opened treasure chest");
                }
                catch (Exception e)
                {
                    _localChestOpening = false;
                    Log.Warn($"[AFK] S{localSeat} OpenChest error: {e.Message}");
                }
                return true;
            }

            IReadOnlyList<RelicModel>? relics = tsync.CurrentRelics;
            if (relics != null && relics.Count > 0)
            {
#if !STS2_V0111
                int round = tsync._currentRound;
                if (round != _lastTreasureRound)
                {
                    _lastTreasureRound = round;
                    _treasureVoteInFlight.Clear();
                }
#endif
                // Wait until ALL active human players vote so AI bots never steal a live human's chosen relic!
                bool allHumansVoted = true;
                List<int> taken = new List<int>();
                foreach (int hs in party.GetControlledHumanSeats())
                {
                    if (hs < 0 || hs >= run.Players.Count) continue;
                    var hv = tsync.GetPlayerVote(run.Players[hs]);
                    if (!hv.voteReceived)
                    {
                        allHumansVoted = false;
                        break;
                    }
                    if (hv.index.HasValue) taken.Add(hv.index.Value);
                }
                if (allHumansVoted)
                {
                    List<int> controlledAi = party.GetControlledAiSeats();
                    foreach (int s in controlledAi)
                    {
                        if (s < 0 || s >= run.Players.Count) continue;
                        var v = tsync.GetPlayerVote(run.Players[s]);
                        if (v.voteReceived && v.index.HasValue) taken.Add(v.index.Value);
                    }
                    foreach (int s in controlledAi)
                    {
                        if (s < 0 || s >= run.Players.Count) continue;
                        if (tsync.GetPlayerVote(run.Players[s]).voteReceived || _treasureVoteInFlight.Contains(s)) continue;
                        bool isLocal = !party.IsAiSeat(s) && localAfk && s == localSeat;
                        AiVirtualClient? client = isLocal ? null : party.Client(s);
                        if (!isLocal && client == null) continue;
                        Player pl = run.Players[s];
                        _treasureVoteInFlight.Add(s);

                        if (_brain is TcpBrain tcpTr)
                        {
                            var (trFrame, trActions) = tcpTr.EncodeTreasureRelicOnMainThread(run, troom, s, relics);
                            if (trFrame != null && trActions.Count > 0)
                            {
                                int seatCap = s;
                                bool isLocalCap = isLocal;
                                int afkGenCap = _afkGeneration;
                                AiVirtualClient? clCap = client;
                                Player plCap = pl;
                                string chCap = pl.Character.Id.Entry;
                                string persCap = isLocal ? BotPersonality.Balanced : party.GetSeatPersonality(s);
                                List<int> takenCap = new List<int>(taken);
                                List<RelicModel> relicsCap = new List<RelicModel>(relics);
#if !STS2_V0111
                                int roundCap = round;
#endif
                                _ = Task.Run(() =>
                                {
                                    int? pickOpt = tcpTr.ResolveTreasureRelicOffThread(trFrame, trActions, chCap, seatCap, takenCap, persCap);
                                    Callable.From(() =>
                                    {
                                        if (AiPartyRun.Current != party || party.Run.IsGameOver) return;
                                        if (isLocalCap && (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot)) return;
                                        if (tsync.GetPlayerVote(plCap).voteReceived) return;
                                        if (relicsCap.Count == 0) return;
                                        int pick = pickOpt ?? _brain.ChooseTreasureRelic(run, plCap, seatCap, relicsCap, takenCap);
                                        if (pick < 0 || pick >= relicsCap.Count) pick = 0;
                                        // Snapshot title BEFORE SendAction/PickRelicLocally (last vote synchronously clears CurrentRelics!)
                                        string relicTitle = relicsCap[pick].Title?.ToString() ?? "Relic";
                                        if (isLocalCap)
                                        {
                                            tsync.PickRelicLocally(pick);
                                            party.LocalSeatLastActionText = $"[AFK] Relic: {relicTitle}";
                                            Log.Info($"[AFK] S{seatCap} picked treasure relic #{pick} ({relicTitle})");
                                        }
                                        else
                                        {
#if STS2_V0111
                                            clCap!.SendAction(new PickRelicAction(plCap, pick));
#else
                                            clCap!.SendAction(new PickRelicAction(plCap, pick, roundCap));
#endif
                                            clCap.LastActionText = $"Relic: {relicTitle}";
                                            TryEmitChemistryBubble(
                                                party,
                                                _chemistry.OnBotTreasureRelicVote(party, party.Run, seatCap, pick, relicsCap, Time.GetTicksMsec()));
                                        }
                                    }).CallDeferred();
                                });
                                return true;
                            }
                        }

                        List<RelicModel> relicsSnap = new List<RelicModel>(relics);
                        if (relicsSnap.Count == 0) return false;
                        int pickSync = _brain.ChooseTreasureRelic(run, pl, s, relicsSnap, taken);
                        if (pickSync < 0 || pickSync >= relicsSnap.Count) pickSync = 0;
                        string syncRelicTitle = relicsSnap[pickSync].Title?.ToString() ?? "Relic";
                        if (isLocal)
                        {
                            tsync.PickRelicLocally(pickSync);
                            party.LocalSeatLastActionText = $"[AFK] Relic: {syncRelicTitle}";
                            Log.Info($"[AFK] S{s} picked treasure relic #{pickSync} ({syncRelicTitle})");
                        }
                        else
                        {
#if STS2_V0111
                            client!.SendAction(new PickRelicAction(pl, pickSync));
#else
                            client!.SendAction(new PickRelicAction(pl, pickSync, round));
#endif
                            client.LastActionText = $"Relic: {syncRelicTitle}";
                            TryEmitChemistryBubble(
                                party,
                                _chemistry.OnBotTreasureRelicVote(party, party.Run, s, pickSync, relicsSnap, Time.GetTicksMsec()));
                        }
                        return true;
                    }
                }
            }
            else if (localAfk
                && _chestOpened.Contains(localSeat)
                && !_localChestOpening
                && !IsMapOpenNow()
                && !HasBlockingOverlay()
                && party.PendingChoices.Count == 0
                && _cardSelectInFlight == 0)
            {
                NTreasureRoom? ntr = NRun.Instance?.TreasureRoom;
                bool validNtr = ntr != null && GodotObject.IsInstanceValid(ntr);
                bool relicsOpen = validNtr && ntr!._isRelicCollectionOpen;
                NProceedButton? trProc = validNtr ? ntr!.ProceedButton : null;
                bool proceedReady = validNtr
                    ? (trProc != null && GodotObject.IsInstanceValid(trProc) && trProc.IsEnabled && !trProc.IsSkip)
                    : true;
                ulong nowTr = Time.GetTicksMsec();
                if (!relicsOpen && proceedReady && CanAttemptLocalProceed(nowTr))
                {
                    _lastLocalProceedMs = nowTr;
                    try
                    {
                        if (trProc != null && GodotObject.IsInstanceValid(trProc) && trProc.IsEnabled)
                        {
                            trProc.ForceClick();
                        }
                        else
                        {
                            rm.ProceedFromTerminalRewardsScreen();
                        }
                        party.LocalSeatLastActionText = "[AFK] Proceeding";
                        Log.Info($"[AFK] S{localSeat} clicked Proceed on TreasureRoom");
                    }
                    catch (Exception e)
                    {
                        Log.Warn($"[AFK] S{localSeat} TreasureRoom Proceed error: {e.Message}");
                    }
                    return true;
                }
            }
        }

        // C. Events (Shared votes & individual choices)
        if (run.CurrentRoom is EventRoom)
        {
            // Advance Ancient/Neow dialogue click-through lines before options appear under AFK Autopilot
            if (localAfk && TryAdvanceAncientDialogue(localSeat))
            {
                return true;
            }

            // Handle FakeMerchant custom event proceed cleanly under AFK Autopilot
            if (localAfk && TryStepFakeMerchantEvent(party, rm, localSeat))
            {
                return true;
            }

            EventSynchronizer esync = rm.EventSynchronizer;
            EventModel? ev = esync.GetLocalEvent();
            if (ev != null && !ev.IsFinished)
            {
                if (ev.IsShared)
                {
                    int page = (int)esync._pageIndex;
                    if (page != _lastEventPage)
                    {
                        _lastEventPage = page;
                        _eventActed.Clear();
                        _nonSharedEventPages.Clear();
                    }
                    // Follow active human vote first; if AFK with no active humans, let Seat 0 vote via AI brain!
                    uint? anchorVote = null;
                    List<int> activeHumans = party.GetControlledHumanSeats();
                    ulong localNetId = GetLocalNetId(rm);
                    foreach (int hs in activeHumans)
                    {
                        if (hs < 0 || hs >= run.Players.Count) continue;
                        if (run.Players[hs].NetId == localNetId)
                        {
                            anchorVote = esync.GetPlayerVote(run.Players[hs]);
                            break;
                        }
                    }
                    if (!anchorVote.HasValue)
                    {
                        foreach (int hs in activeHumans)
                        {
                            if (hs < 0 || hs >= run.Players.Count) continue;
                            uint? v = esync.GetPlayerVote(run.Players[hs]);
                            if (v.HasValue) { anchorVote = v; break; }
                        }
                    }

                    // Wait while any CardSelect / overlay / event option task is resolving (e.g. MORPHIC_GROVE DeckTransform!)
                    bool sharedPendingTasks = esync._pendingOptionTasks != null
                        && esync._pendingOptionTasks.Any(t => t != null && !t.IsCompleted);
                    bool sharedEventBusy = sharedPendingTasks
                        || HasBlockingOverlay()
                        || party.PendingChoices.Count > 0
                        || _cardSelectInFlight > 0
                        || (rm.ActionExecutor != null && rm.ActionExecutor.IsRunning)
                        || (ev.CurrentOptions != null && ev.CurrentOptions.Count == 0);

                    // Local AFK Seat 0 votes on shared event (follows active human if present, else picks via SpireNet AI)
                    if (!sharedEventBusy && localAfk && !_localEventInFlight && !ev.IsFinished
                        && !esync.GetPlayerVote(localPlayer!).HasValue && ev.CurrentOptions != null && ev.CurrentOptions.Count > 0)
                    {
                        if (anchorVote.HasValue)
                        {
                            int pick = Math.Clamp((int)anchorVote.Value, 0, ev.CurrentOptions.Count - 1);
                            esync.ChooseLocalOption(pick);
                            party.LocalSeatLastActionText = $"[AFK] Event Vote #{pick + 1}";
                            Log.Info($"[AFK] S{localSeat} shared event vote (following human) -> option #{pick}");
                            return true;
                        }
                        else if (activeHumans.Count == 0)
                        {
                            if (TryDispatchLocalAfkEventWithProbs(party, run, localSeat, localPlayer!, ev, esync, isShared: true))
                            {
                                return true;
                            }
                            int pick = Math.Clamp(_brain.ChooseEventOption(run, localPlayer!, localSeat, ev.CurrentOptions), 0, ev.CurrentOptions.Count - 1);
                            esync.ChooseLocalOption(pick);
                            party.LocalSeatLastActionText = $"[AFK] Event Vote #{pick + 1}";
                            Log.Info($"[AFK] S{localSeat} shared event vote -> option #{pick}");
                            return true;
                        }
                    }

                    if (!anchorVote.HasValue && localAfk)
                    {
                        anchorVote = esync.GetPlayerVote(localPlayer!);
                    }

                    if (anchorVote.HasValue && !ev.IsFinished)
                    {
                        foreach (int s in party.AiSeats)
                        {
                            if (s < 0 || s >= run.Players.Count) continue;
                            if (esync.GetPlayerVote(run.Players[s]).HasValue) continue;
                            AiVirtualClient? client = party.Client(s);
                            if (client == null) continue;
                            EventModel? pev = esync.GetEventForPlayer(client.Player);
                            if (pev == null || pev.IsFinished || pev.CurrentOptions == null
                                || (int)anchorVote.Value >= pev.CurrentOptions.Count)
                            {
                                continue;
                            }
                            // Follow human (or AFK Seat 0) on shared events so party moves smoothly
                            client.Send(new VotedForSharedEventOptionMessage
                            {
                                optionIndex = anchorVote.Value,
                                pageIndex = esync._pageIndex,
                                location = client.Location,
                            });
                            client.LastActionText = $"Event Vote #{anchorVote.Value + 1}";
                            return true;
                        }
                    }
                }
                else
                {
                    bool anyPendingOptionTask = esync._pendingOptionTasks != null
                        && esync._pendingOptionTasks.Any(t => t != null && !t.IsCompleted);
                    foreach (int s in party.AiSeats)
                    {
                        AiVirtualClient? client = party.Client(s);
                        if (client == null) continue;
                        EventModel? pev = esync.GetEventForPlayer(client.Player);
                        if (pev == null || pev.IsFinished || pev.CurrentOptions == null || pev.CurrentOptions.Count == 0)
                        {
                            _eventActed.Add(s);
                            _nonSharedEventPages.ClearSeat(s);
                            continue;
                        }
                        var optionKeys = new string?[pev.CurrentOptions.Count];
                        for (int oi = 0; oi < pev.CurrentOptions.Count; oi++)
                        {
                            EventOption? opt = pev.CurrentOptions[oi];
                            if (opt == null) continue;
                            string title = "";
                            try { title = opt.Title?.GetFormattedText() ?? ""; } catch { }
                            optionKeys[oi] = $"{opt.TextKey}|{title}|{(opt.IsProceed ? 1 : 0)}|{(opt.IsLocked ? 1 : 0)}";
                        }
                        ulong pageSig = NonSharedEventPageTracker.ComputePageSignature(pev.CurrentOptions.Count, optionKeys);
                        if (_eventActed.Contains(s))
                        {
                            // Non-shared multi-page events (e.g. Neow SealedDeck Page 0 -> Specialized Page 1)
                            // advance via SetEventState without bumping esync._pageIndex. Re-open the seat once
                            // its option signature changes and no previous option task is still executing (#103).
                            if (!anyPendingOptionTask && _nonSharedEventPages.ShouldReopenSeat(s, pageSig))
                            {
                                _eventActed.Remove(s);
                                Log.Info($"[Event] S{s} non-shared event transitioned to new page (sig={pageSig:X8}); re-enabling AI seat.");
                            }
                            else
                            {
                                continue;
                            }
                        }
                        int pick = _brain.ChooseEventOption(run, client.Player, s, pev.CurrentOptions);
                        if (_cfg.EffectivePersonalityChaos >= BotSoul.ChaosSpicy
                            && string.Equals(party.GetSeatPersonality(s), BotPersonality.Gremlin, StringComparison.Ordinal))
                        {
                            pick = BotPersonality.ChooseGremlinEventOption(client.Player, pev.CurrentOptions, pick);
                        }
                        _eventActed.Add(s);
                        _nonSharedEventPages.MarkAnswered(s, pageSig);
                        client.Send(new OptionIndexChosenMessage
                        {
                            type = OptionIndexType.Event,
                            optionIndex = (uint)pick,
                            location = client.Location,
                        });
                        client.LastActionText = $"Event Option #{pick + 1}";
                        return true;
                    }

                    if (localAfk && !_localEventInFlight && ev.CurrentOptions != null && ev.CurrentOptions.Count > 0 && !HasBlockingOverlay())
                    {
                        ulong nowEv = Time.GetTicksMsec();
                        bool pendingTasks = esync._pendingOptionTasks != null && esync._pendingOptionTasks.Any(t => t != null && !t.IsCompleted);
                        if (!pendingTasks && nowEv >= _localEventLastActMs + 600UL)
                        {
                            if (TryDispatchLocalAfkEventWithProbs(party, run, localSeat, localPlayer!, ev, esync, isShared: false))
                            {
                                _localEventLastActMs = nowEv;
                                return true;
                            }
                            _localEventLastActMs = nowEv;
                            int pick = Math.Clamp(_brain.ChooseEventOption(run, localPlayer!, localSeat, ev.CurrentOptions), 0, ev.CurrentOptions.Count - 1);
                            bool isProc = ev.CurrentOptions[pick] != null && ev.CurrentOptions[pick].IsProceed;
                            esync.ChooseLocalOption(pick);
                            if (isProc)
                            {
                                party.LocalSeatLastActionText = "[AFK] Proceeding";
                                Log.Info($"[AFK] S{localSeat} clicked Proceed on EventRoom");
                            }
                            else
                            {
                                party.LocalSeatLastActionText = $"[AFK] Event Option #{pick + 1}";
                                Log.Info($"[AFK] S{localSeat} individual event -> option #{pick}");
                            }
                            return true;
                        }
                    }
                }
            }
            else if (localAfk && ev != null && ev.IsFinished && !IsMapOpenNow() && !HasBlockingOverlay())
            {
                bool pendingTasks = esync._pendingOptionTasks != null && esync._pendingOptionTasks.Any(t => t != null && !t.IsCompleted);
                ulong nowEv = Time.GetTicksMsec();
                if (!pendingTasks && CanAttemptLocalProceed(nowEv))
                {
                    _lastLocalProceedMs = nowEv;
                    AutopilotProbOverlay?.Clear();
                    try
                    {
                        NEventOptionButton? procBtn = FindVisibleEventProceedButton();
                        if (procBtn != null)
                        {
                            procBtn.ForceClick();
                        }
                        else if (NEventRoom.Instance != null && GodotObject.IsInstanceValid(NEventRoom.Instance))
                        {
                            _ = NEventRoom.Proceed();
                        }
                        else
                        {
                            ProceedLocalRoom(rm);
                        }
                        party.LocalSeatLastActionText = "[AFK] Proceeding";
                        Log.Info($"[AFK] S{localSeat} clicked Proceed on EventRoom");
                    }
                    catch (Exception e)
                    {
                        Log.Warn($"[AFK] S{localSeat} EventRoom Proceed error: {e.Message}");
                    }
                    return true;
                }
            }
        }

        // D. Boss Act-Change Vote (when a human clicks Proceed after Act Boss, or AFK Seat 0 finishes an Act Boss).
        //    CRITICAL: NEVER use actSync.IsWaitingForOtherPlayers() — STS2 returns true whenever ANY other player's
        //    _readyPlayers[i] is false (i.e. on EVERY floor of the run!). Only check _readyPlayers.Any(r => r),
        //    or post-combat Act Boss completion under AFK, and NEVER in a Victory room!
        ActChangeSynchronizer actSync = rm.ActChangeSynchronizer;
        bool inVictoryRoom = run.CurrentRoom?.IsVictoryRoom == true;
        bool anyActChangeReady = !inVictoryRoom
            && actSync != null
            && actSync._readyPlayers != null
            && actSync._readyPlayers.Any(r => r);
        bool afkBossPostCombatReady = !inVictoryRoom
            && localAfk
            && actSync != null
            && run.CurrentRoom is CombatRoom { RoomType: RoomType.Boss }
            && !(CombatManager.Instance?.IsInProgress ?? false)
            && !IsMapOpenNow()
            && !_localRewardInFlight
            && !_localCardRewardInFlight
            && party.PendingChoices.Count == 0
            && _cardSelectInFlight == 0
            && !HasUnlootedEffectiveLocalRewards(rss, localSeat, localPlayer!)
            && !HasAnyBotUnlootedEffectiveRewards(party, rss);
        if (actSync != null && (anyActChangeReady || afkBossPostCombatReady))
        {
            foreach (int s in party.AiSeats)
            {
                if (_nextActVoted.Contains(s)) continue;
                AiVirtualClient? client = party.Client(s);
                if (client == null) continue;
                _nextActVoted.Add(s);
                client.SendAction(new VoteToMoveToNextActAction(client.Player, run.CurrentActIndex));
                client.LastActionText = "Ready for Next Act";
                return true;
            }
            if (localAfk
                && !_nextActVoted.Contains(localSeat)
                && !_localRewardInFlight
                && !_localCardRewardInFlight
                && !HasUnlootedEffectiveLocalRewards(rss, localSeat, localPlayer!))
            {
                _nextActVoted.Add(localSeat);
                actSync.SetLocalPlayerReady();
                party.LocalSeatLastActionText = "[AFK] Ready for Next Act";
                Log.Info($"[AFK] S{localSeat} clicked Proceed on BossActChange");
                return true;
            }
        }

        // E. Map Voting — wait for all connected active humans to vote (while bots circle their preferences!),
        //    then follow unanimous humans OR act as SpireNet tie-breaker if multiple humans split!
        //    When AFK with 0 active humans (Solo+Bots), Seat 0 picks the SpireNet-optimal map node and bots follow!
        MapSelectionSynchronizer mapSync = rm.MapSelectionSynchronizer;
        ulong localHostNetId = GetLocalNetId(rm);
        NetHostGameService? netHost = party.Net as NetHostGameService;

        int connectedHumanCount = 0;
        List<(int Seat, MapVote Vote)> humanVotes = new List<(int, MapVote)>(party.HumanSeats.Count);
        foreach (int hs in party.GetControlledHumanSeats())
        {
            if (hs < 0 || hs >= run.Players.Count) continue;
            Player hp = run.Players[hs];
            bool isConnected = hp.NetId == localHostNetId
                || netHost == null
                || netHost._connectedPeers.Any(p => p.peerId == hp.NetId);
            if (!isConnected) continue;

            connectedHumanCount++;
            MapVote? v = mapSync.GetVote(hp);
            if (v.HasValue)
            {
                humanVotes.Add((hs, v.Value));
            }
        }

        // Solo+Bots AFK (no active humans left): Seat 0 casts a SpireNet-chosen local map vote once room is done!
        if (localAfk && connectedHumanCount == 0)
        {
            MapVote? localVote = mapSync.GetVote(localPlayer!);
            if (!localVote.HasValue)
            {
                if (!_mapVoteInFlight.Contains(localSeat) && IsLocalSeatReadyForMapVote(party, rm, run, localSeat, localPlayer!))
                {
                    List<MapPoint> candidates = GetTravelablePoints(run);
                    if (candidates.Count > 0)
                    {
                        int mapGen = mapSync.MapGenerationCount;
                        if (_brain is TcpBrain tcpMap)
                        {
                            var (mFrame, mActions) = tcpMap.EncodeMapOnMainThread(run, localSeat, candidates);
                            if (mFrame != null && mActions.Count > 0)
                            {
                                _mapVoteInFlight.Add(localSeat);
                                int seatCap = localSeat;
                                int afkGenCap = _afkGeneration;
                                string chCap = localPlayer!.Character.Id.Entry;
                                AbstractRoom? roomCap = run.CurrentRoom;
                                List<MapPoint> candCap = new List<MapPoint>(candidates);
                                int genCap = mapGen;
                                _ = Task.Run(async () =>
                                {
                                    var (pickOpt, mapProbs) = tcpMap.ResolveMapWithProbsOffThread(mFrame, mActions, chCap, seatCap, BotPersonality.Balanced);
                                    if (mapProbs != null && !Entry.IsSmokeTest)
                                    {
                                        Callable.From(() =>
                                        {
                                            if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                                            if (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot) return;
                                            AutopilotProbOverlay?.UpdateDecision(AutopilotDecisionSurface.Map, run, mActions, mapProbs);
                                        }).CallDeferred();
                                        await Task.Delay(420);
                                    }
                                    Callable.From(() =>
                                    {
                                        _mapVoteInFlight.Remove(seatCap);
                                        if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                                        if (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot) return;
                                        if (mapSync.GetVote(localPlayer!).HasValue) return;
                                        MapPoint? chosen = pickOpt ?? _brain.ChooseMapNode(run, localPlayer!, seatCap, candCap, null);
                                        MapCoord tc = chosen != null ? chosen.coord : candCap[0].coord;
                                        AutopilotProbOverlay?.Clear();
                                        CastLocalAfkMapVote(party, rm, run, seatCap, tc, genCap);
                                    }).CallDeferred();
                                });
                                return true;
                            }
                        }

                        MapPoint? chosenSync = _brain.ChooseMapNode(run, localPlayer!, localSeat, candidates, null);
                        MapCoord targetSync = chosenSync != null ? chosenSync.coord : candidates[0].coord;
                        CastLocalAfkMapVote(party, rm, run, localSeat, targetSync, mapGen);
                        return true;
                    }
                }
                return false;
            }
            humanVotes.Add((localSeat, localVote.Value));
        }

        // Wait until at least one anchor vote exists — and in multi-human runs, wait until ALL connected active humans
        // have voted so bots (and AFK Seat 0) never prematurely override a friend's vote!
        if (humanVotes.Count > 0 && humanVotes.Count >= connectedHumanCount)
        {
            List<MapVote> distinctVotes = new List<MapVote>(humanVotes.Count);
            for (int i = 0; i < humanVotes.Count; i++)
            {
                MapVote hv = humanVotes[i].Vote;
                bool seen = false;
                for (int j = 0; j < distinctVotes.Count; j++)
                {
                    if (distinctVotes[j].coord.Equals(hv.coord)) { seen = true; break; }
                }
                if (!seen) distinctVotes.Add(hv);
            }

            bool isSplitHumanVote = distinctVotes.Count >= 2;
            int mapGenCount = distinctVotes[0].mapGenerationCount;

            List<MapPoint> splitCandidates = new List<MapPoint>(distinctVotes.Count);
            if (isSplitHumanVote)
            {
                for (int i = 0; i < distinctVotes.Count; i++)
                {
                    MapPoint? pt = run.Map.GetPoint(distinctVotes[i].coord);
                    if (pt != null) splitCandidates.Add(pt);
                }
            }

            MapPoint? unanimousPt = !isSplitHumanVote ? run.Map.GetPoint(distinctVotes[0].coord) : null;

            foreach (int s in party.GetControlledAiSeats())
            {
                if (s < 0 || s >= run.Players.Count) continue;
                Player p = run.Players[s];
                if (mapSync.GetVote(p).HasValue || _mapVoteInFlight.Contains(s)) continue;
                bool isLocal = !party.IsAiSeat(s) && localAfk && s == localSeat;
                AiVirtualClient? client = isLocal ? null : party.Client(s);
                if (!isLocal && client == null) continue;

                // 1. Unanimous human(s) + FollowHumanMapVote -> follow immediately (solo-with-bots & unanimous co-op)
                if (!isSplitHumanVote && _cfg.FollowHumanMapVote)
                {
                    MapCoord targetCoord = distinctVotes[0].coord;
                    if (isLocal)
                    {
                        CastLocalAfkMapVote(party, rm, run, s, targetCoord, mapGenCount);
                    }
                    else
                    {
                        CastBotMapVote(party, run, s, client!, targetCoord, mapGenCount);
                    }
                    return true;
                }

                // 2. Split human votes (tie-breaker!) OR independent bot voting (!FollowHumanMapVote)
                List<MapPoint> candidates = (isSplitHumanVote && _cfg.FollowHumanMapVote && splitCandidates.Count >= 2)
                    ? splitCandidates
                    : GetTravelablePoints(run);

                if (candidates.Count == 0)
                {
                    if (isLocal)
                    {
                        CastLocalAfkMapVote(party, rm, run, s, distinctVotes[0].coord, mapGenCount);
                    }
                    else
                    {
                        CastBotMapVote(party, run, s, client!, distinctVotes[0].coord, mapGenCount);
                    }
                    return true;
                }

                // Respect human map-drawing RouteTrace / NodeCallout / NodeVeto tactical signals
                if (MapDoodleCoordinator.TryGetHumanDrawnNextFloor(run, candidates, out MapPoint? drawnTarget) && drawnTarget != null)
                {
                    if (isLocal)
                    {
                        CastLocalAfkMapVote(party, rm, run, s, drawnTarget.coord, mapGenCount);
                    }
                    else
                    {
                        CastBotMapVote(party, run, s, client!, drawnTarget.coord, mapGenCount);
                    }
                    if (isSplitHumanVote && _cfg.FollowHumanMapVote)
                    {
                        AnnounceMapTieBreaker(party, p, s, drawnTarget);
                    }
                    return true;
                }
                List<MapPoint> unvetoed = new List<MapPoint>(candidates.Count);
                for (int ci = 0; ci < candidates.Count; ci++)
                {
                    if (!MapDoodleCoordinator.IsCoordVetoedByHuman(candidates[ci].coord))
                    {
                        unvetoed.Add(candidates[ci]);
                    }
                }
                if (unvetoed.Count > 0 && unvetoed.Count < candidates.Count)
                {
                    candidates = unvetoed;
                }

                MapPoint? humanHint = !isSplitHumanVote ? unanimousPt : null;
                if (_brain is TcpBrain tcpMap)
                {
                    var (mFrame, mActions) = tcpMap.EncodeMapOnMainThread(run, s, candidates);
                    if (mFrame != null && mActions.Count > 0)
                    {
                        _mapVoteInFlight.Add(s);
                        int seatCap = s;
                        bool isLocalCap = isLocal;
                        int afkGenCap = _afkGeneration;
                        AiVirtualClient? clCap = client;
                        Player plCap = p;
                        string chCap = p.Character.Id.Entry;
                        string persCap = isLocal ? BotPersonality.Balanced : party.GetSeatPersonality(s);
                        AbstractRoom? roomCap = run.CurrentRoom;
                        List<MapPoint> candCap = new List<MapPoint>(candidates);
                        bool tieBreakCap = isSplitHumanVote && _cfg.FollowHumanMapVote;
                        int genCap = mapGenCount;
                        MapPoint? hintCap = humanHint;
                        _ = Task.Run(async () =>
                        {
                            MapPoint? pickOpt;
                            float[]? mapProbs = null;
                            if (isLocalCap)
                            {
                                var resM = tcpMap.ResolveMapWithProbsOffThread(mFrame, mActions, chCap, seatCap, persCap);
                                pickOpt = resM.Pick;
                                mapProbs = resM.ActionProbs;
                                if (mapProbs != null && !Entry.IsSmokeTest)
                                {
                                    Callable.From(() =>
                                    {
                                        if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                                        if (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot) return;
                                        AutopilotProbOverlay?.UpdateDecision(AutopilotDecisionSurface.Map, run, mActions, mapProbs);
                                    }).CallDeferred();
                                    await Task.Delay(420);
                                }
                            }
                            else
                            {
                                pickOpt = tcpMap.ResolveMapOffThread(mFrame, mActions, chCap, seatCap, persCap);
                            }
                            Callable.From(() =>
                            {
                                _mapVoteInFlight.Remove(seatCap);
                                if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                                if (isLocalCap && (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot)) return;
                                if (mapSync.GetVote(plCap).HasValue) return;
                                MapPoint? chosen = pickOpt ?? _brain.ChooseMapNode(run, plCap, seatCap, candCap, hintCap);
                                MapCoord tc = chosen != null ? chosen.coord : candCap[0].coord;
                                if (isLocalCap)
                                {
                                    AutopilotProbOverlay?.Clear();
                                    CastLocalAfkMapVote(party, rm, run, seatCap, tc, genCap);
                                }
                                else
                                {
                                    CastBotMapVote(party, run, seatCap, clCap!, tc, genCap);
                                }
                                if (tieBreakCap && chosen != null)
                                {
                                    AnnounceMapTieBreaker(party, plCap, seatCap, chosen);
                                }
                            }).CallDeferred();
                        });
                        return true;
                    }
                }

                MapPoint? chosenSync = _brain.ChooseMapNode(run, p, s, candidates, humanHint);
                MapCoord targetSync = chosenSync != null ? chosenSync.coord : candidates[0].coord;
                if (isLocal)
                {
                    CastLocalAfkMapVote(party, rm, run, s, targetSync, mapGenCount);
                }
                else
                {
                    CastBotMapVote(party, run, s, client!, targetSync, mapGenCount);
                }
                if (isSplitHumanVote && _cfg.FollowHumanMapVote && chosenSync != null)
                {
                    AnnounceMapTieBreaker(party, p, s, chosenSync);
                }
                return true;
            }
        }

        return false;
    }

    // ---- J6.4 Local Seat 0 AFK Autopilot Out-of-Combat Helpers ----

    private static bool IsMapOpenNow() =>
        NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance) && NMapScreen.Instance.IsOpen;

    private static bool HasBlockingOverlay(bool allowCompletedRewardsScreen = false)
    {
        NOverlayStack? stack = NOverlayStack.Instance;
        if (stack == null || !GodotObject.IsInstanceValid(stack) || stack.ScreenCount <= 0)
        {
            return false;
        }
        // In STS2, clicking Proceed on a terminal NRewardsScreen opens NMapScreen (a Capstone) while leaving
        // NRewardsScreen underneath on NOverlayStack until BeforeLeavingRoom! Never treat a completed or
        // already-proceeded terminal NRewardsScreen as blocking map voting.
        if (allowCompletedRewardsScreen
            && stack.ScreenCount == 1
            && stack.Peek() is NRewardsScreen rs
            && GodotObject.IsInstanceValid(rs)
            && rs._isTerminal
            && (rs.IsComplete || IsMapOpenNow()))
        {
            return false;
        }
        return true;
    }

    private static bool IsTargetSelectionOpen() =>
        NTargetManager.Instance != null && GodotObject.IsInstanceValid(NTargetManager.Instance) && NTargetManager.Instance.IsInSelection;

    private static bool HasOpenModal()
    {
        if (NModalContainer.Instance == null || !GodotObject.IsInstanceValid(NModalContainer.Instance)) return false;
        object? modal = NModalContainer.Instance.OpenModal;
        if (modal == null) return false;
        if (modal is Node node)
        {
            return GodotObject.IsInstanceValid(node) && !node.IsQueuedForDeletion();
        }
        return true;
    }

    private bool CanAttemptLocalProceed(ulong nowMs) =>
        _lastLocalProceedMs == 0UL || nowMs >= _lastLocalProceedMs + 900UL;

    private bool TryDismissLocalAfkFtueModal(int localSeat)
    {
        try
        {
            if (NModalContainer.Instance == null || !GodotObject.IsInstanceValid(NModalContainer.Instance)) return false;
            if (NModalContainer.Instance.OpenModal is not NFtue ftue || !GodotObject.IsInstanceValid(ftue) || ftue.IsQueuedForDeletion())
            {
                return false;
            }
            ulong now = Time.GetTicksMsec();
            if (now < _lastFtueDismissMs + 450UL)
            {
                // Still inside dismissal cooldown while FTUE closes — block underlying room clicks cleanly!
                return true;
            }
            NButton? btn = ftue switch
            {
                NCombatRulesFtue f => f._nextButton,
                NShuffleFtue f => f._confirmButton,
                NCannotPlayCardFtue f => f._confirmButton,
                NObtainPotionFtue f => f._confirmButton,
                NMerchantFtue f => f._confirmButton,
                NRestSiteFtue f => f._confirmButton,
                NRelicRewardFtue f => f._confirmButton,
                NCombatRewardFtue f => f._confirmButton,
                NPowerCardFtue f => f._confirmButton,
                NMapSelectFtue f => f._confirmButton,
                NCanPlayCardsFtue f => f._confirmButton,
                NAcceptTutorialsFtue f => f._verticalPopup?.YesButton,
                _ => ftue.GetNodeOrNull<NButton>("%FtueConfirmButton"),
            };
            if (btn != null && GodotObject.IsInstanceValid(btn))
            {
                if (!btn.IsVisibleInTree() || !btn.IsEnabled)
                {
                    // FTUE modal is fading in / animating — wait cleanly instead of acting behind the modal!
                    return true;
                }
                _lastFtueDismissMs = now;
                btn.ForceClick();
                Log.Info($"[AFK] S{localSeat} dismissed FTUE modal {ftue.GetType().Name}");
                return true;
            }
            // Fallback for FTUE subclasses without a standard confirm button (e.g., NAscensionMultiplayerFtue)
            _lastFtueDismissMs = now;
            ftue.CloseFtue();
            Log.Info($"[AFK] S{localSeat} closed FTUE modal {ftue.GetType().Name} via CloseFtue()");
            return true;
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] S{localSeat} TryDismissLocalAfkFtueModal error: {e.Message}");
            return false;
        }
    }

    private bool TryAdvanceAncientDialogue(int localSeat)
    {
        ulong now = Time.GetTicksMsec();
        if (now < _localEventLastActMs + 450UL) return false;
        try
        {
            NEventRoom? evRoom = NRun.Instance?.EventRoom;
            if (evRoom != null
                && GodotObject.IsInstanceValid(evRoom)
                && evRoom.Layout is NAncientEventLayout anc
                && GodotObject.IsInstanceValid(anc)
                && anc._dialogueHitbox is NClickableControl hit
                && GodotObject.IsInstanceValid(hit)
                && hit.Visible
                && hit.IsEnabled)
            {
                _localEventLastActMs = now;
                hit.EmitSignal(NClickableControl.SignalName.Released, hit);
                Log.Info($"[AFK] S{localSeat} advanced Ancient dialogue");
                return true;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] S{localSeat} TryAdvanceAncientDialogue error: {e.Message}");
        }
        return false;
    }

    private bool TryStepFakeMerchantEvent(AiPartyRun party, RunManager rm, int localSeat)
    {
        try
        {
            NEventRoom? evRoom = NRun.Instance?.EventRoom;
            if (evRoom == null || !GodotObject.IsInstanceValid(evRoom)) return false;
            if (evRoom.CustomEventNode is not NFakeMerchant fake || !GodotObject.IsInstanceValid(fake)) return false;
            if (IsMapOpenNow() || HasBlockingOverlay()) return false;

            ulong now = Time.GetTicksMsec();
            NMerchantInventory? inv = fake.Inventory;
            if (inv != null && GodotObject.IsInstanceValid(inv) && inv.IsOpen)
            {
                if (inv._backButton != null && GodotObject.IsInstanceValid(inv._backButton) && inv._backButton.IsEnabled && CanAttemptLocalProceed(now))
                {
                    _lastLocalProceedMs = now;
                    inv._backButton.ForceClick();
                    Log.Info($"[AFK] S{localSeat} closed NFakeMerchant inventory");
                    return true;
                }
                return false;
            }
            if (fake._proceedButton != null && GodotObject.IsInstanceValid(fake._proceedButton) && fake._proceedButton.IsEnabled && CanAttemptLocalProceed(now))
            {
                _lastLocalProceedMs = now;
                fake._proceedButton.ForceClick();
                party.LocalSeatLastActionText = "[AFK] Proceeding";
                Log.Info($"[AFK] S{localSeat} clicked Proceed on NFakeMerchant");
                return true;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] S{localSeat} TryStepFakeMerchantEvent error: {e.Message}");
        }
        return false;
    }

    private static NEventOptionButton? FindVisibleEventProceedButton()
    {
        NEventRoom? evRoom = NRun.Instance?.EventRoom;
        if (evRoom == null || !GodotObject.IsInstanceValid(evRoom) || evRoom.Layout == null || !GodotObject.IsInstanceValid(evRoom.Layout))
        {
            return null;
        }
        IEnumerable<NEventOptionButton>? btns = evRoom.Layout.OptionButtons;
        if (btns == null) return null;
        foreach (NEventOptionButton b in btns)
        {
            if (b != null && GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && b.IsVisibleInTree() && b.IsEnabled && b.Option != null && b.Option.IsProceed)
            {
                return b;
            }
        }
        return null;
    }

    private bool TryDispatchLocalAfkEventWithProbs(
        AiPartyRun party,
        RunState run,
        int localSeat,
        Player localPlayer,
        EventModel ev,
        EventSynchronizer esync,
        bool isShared)
    {
        if (_brain is not TcpBrain tcpEv) return false;
        var (eFrame, eActions) = tcpEv.EncodeEventOnMainThread(run, localPlayer, localSeat, ev, esync);
        if (eFrame == null || eActions.Count <= 1) return false;

        _localEventInFlight = true;
        int afkGenCap = _afkGeneration;
        string chCap = localPlayer.Character.Id.Entry;
        AbstractRoom? roomCap = run.CurrentRoom;
        IReadOnlyList<EventOption> optsCap = ev.CurrentOptions ?? Array.Empty<EventOption>();
        _ = Task.Run(async () =>
        {
            var (optIdxOpt, evProbs) = tcpEv.ResolveEventWithProbsOffThread(eFrame, eActions, chCap, localSeat, BotPersonality.Balanced);
            if (evProbs != null && !Entry.IsSmokeTest)
            {
                Callable.From(() =>
                {
                    if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                    if (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot) return;
                    AutopilotProbOverlay?.UpdateDecision(AutopilotDecisionSurface.Event, run, eActions, evProbs, eventOptions: optsCap);
                }).CallDeferred();
                await Task.Delay(420);
            }
            Callable.From(() =>
            {
                _localEventInFlight = false;
                if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                if (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot) return;
                if (HasBlockingOverlay() || party.PendingChoices.Count > 0 || _cardSelectInFlight > 0) return;
                if (esync._pendingOptionTasks != null && esync._pendingOptionTasks.Any(t => t != null && !t.IsCompleted)) return;
                EventModel? curEv = esync.GetLocalEvent();
                if (curEv == null || curEv.IsFinished || curEv.CurrentOptions == null || curEv.CurrentOptions.Count == 0) return;
                if (isShared && esync.GetPlayerVote(localPlayer).HasValue) return;

                int pick = optIdxOpt.HasValue
                    ? Math.Clamp(optIdxOpt.Value, 0, curEv.CurrentOptions.Count - 1)
                    : Math.Clamp(_brain.ChooseEventOption(run, localPlayer, localSeat, curEv.CurrentOptions), 0, curEv.CurrentOptions.Count - 1);
                if (curEv.CurrentOptions[pick] != null && curEv.CurrentOptions[pick].IsLocked)
                {
                    pick = Math.Clamp(_brain.ChooseEventOption(run, localPlayer, localSeat, curEv.CurrentOptions), 0, curEv.CurrentOptions.Count - 1);
                }
                bool isProc = curEv.CurrentOptions[pick] != null && curEv.CurrentOptions[pick].IsProceed;
                AutopilotProbOverlay?.Clear();
                esync.ChooseLocalOption(pick);
                if (isProc)
                {
                    party.LocalSeatLastActionText = "[AFK] Proceeding";
                    Log.Info($"[AFK] S{localSeat} clicked Proceed on EventRoom");
                }
                else
                {
                    party.LocalSeatLastActionText = isShared ? $"[AFK] Event Vote #{pick + 1}" : $"[AFK] Event Option #{pick + 1}";
                    Log.Info($"[AFK] S{localSeat} {(isShared ? "shared" : "individual")} event (SpireNet) -> option #{pick}");
                }
            }).CallDeferred();
        });
        return true;
    }

    private async Task ObserveLocalChestTask(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] Local treasure chest task error: {e.Message}");
        }
        finally
        {
            Callable.From(() => _localChestOpening = false).CallDeferred();
        }
    }

    private bool TryClickMerchantProceed(AiPartyRun party, RunManager rm, int localSeat)
    {
        ulong now = Time.GetTicksMsec();
        NMerchantRoom? mroom = NRun.Instance?.MerchantRoom;
        bool validRoom = mroom != null && GodotObject.IsInstanceValid(mroom);
        if (validRoom && mroom!.Inventory != null && GodotObject.IsInstanceValid(mroom.Inventory) && mroom.Inventory.IsOpen)
        {
            NBackButton? back = mroom.Inventory._backButton;
            if (back != null && GodotObject.IsInstanceValid(back) && back.IsEnabled && CanAttemptLocalProceed(now))
            {
                _lastLocalProceedMs = now;
                try
                {
                    back.ForceClick();
                    Log.Info($"[AFK] S{localSeat} closed MerchantRoom inventory");
                }
                catch (Exception e)
                {
                    Log.Warn($"[AFK] S{localSeat} MerchantRoom close inventory error: {e.Message}");
                }
                return true;
            }
            return false;
        }

        if (!CanAttemptLocalProceed(now)) return false;
        _lastLocalProceedMs = now;
        AutopilotProbOverlay?.Clear();
        try
        {
            if (validRoom && mroom!.ProceedButton != null && GodotObject.IsInstanceValid(mroom.ProceedButton) && mroom.ProceedButton.IsEnabled)
            {
                mroom.ProceedButton.ForceClick();
            }
            else
            {
                ProceedLocalRoom(rm);
            }
            party.LocalSeatLastActionText = "[AFK] Proceeding";
            Log.Info($"[AFK] S{localSeat} clicked Proceed on MerchantRoom");
            return true;
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] S{localSeat} MerchantRoom Proceed error: {e.Message}");
            return false;
        }
    }

    private bool HasUnlootedEffectiveLocalRewards(RewardsSetSynchronizer? rss, int localSeat, Player localPlayer)
    {
        if (rss == null || rss._rewardStates == null || localSeat < 0 || localSeat >= rss._rewardStates.Count) return false;
        var stack = rss._rewardStates[localSeat].rewardsStack;
        if (stack == null || stack.Count == 0) return false;
        RewardsSet set = stack[stack.Count - 1].set;
        if (rss.IsRewardsSetCompleted(set)) return false;
        for (int i = 0; i < set.Rewards.Count; i++)
        {
            Reward r = set.Rewards[i];
            if (r.SuccessfullySelected) continue;
            if (r is LinkedRewardSet || r.ParentRewardSet != null) continue;
            if (!IsRewardEffectiveForBot(r, localPlayer)) continue;
            if (_rewardTaken.Contains((localSeat, set.Id, i))) continue;
            return true;
        }
        return false;
    }

    private bool HasAnyBotUnlootedEffectiveRewards(AiPartyRun party, RewardsSetSynchronizer? rss)
    {
        if (rss == null || rss._rewardStates == null) return false;
        foreach (int s in party.AiSeats)
        {
            if (s < 0 || s >= rss._rewardStates.Count) continue;
            AiVirtualClient? client = party.Client(s);
            if (client == null) continue;
            var stack = rss._rewardStates[s].rewardsStack;
            if (stack == null || stack.Count == 0) continue;
            RewardsSet set = stack[stack.Count - 1].set;
            if (rss.IsRewardsSetCompleted(set)) continue;
            for (int i = 0; i < set.Rewards.Count; i++)
            {
                Reward r = set.Rewards[i];
                if (r.SuccessfullySelected) continue;
                if (r is LinkedRewardSet || r.ParentRewardSet != null) continue;
                if (!IsRewardEffectiveForBot(r, client.Player)) continue;
                if (_rewardTaken.Contains((s, set.Id, i))) continue;
                return true;
            }
        }
        return false;
    }

    private static void ProceedLocalRoom(RunManager rm)
    {
#if STS2_V0111
        rm.ProceedFromTerminalRewardsScreen();
#else
        rm.Proceed();
#endif
    }

    private static void ProceedLocalRestSite(RunManager rm)
    {
#if STS2_V0111
        if (NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance))
        {
            NMapScreen.Instance.SetTravelEnabled(true);
            NMapScreen.Instance.Open();
        }
#else
        rm.Proceed();
#endif
    }

    /// <summary>
    /// Handles an already-open <see cref="NDeckUpgradeSelectScreen"/> if the human clicked Smith (or another upgrade
    /// selector) BEFORE turning BRB ON, so <see cref="LocalAfkCardSelector"/> was not yet installed when the screen opened.
    /// Picks the highest-rarity upgradeable card and clicks Confirm so the campfire/event never stalls.
    /// </summary>
    private bool StepLocalAfkDeckUpgradeScreen(AiPartyRun party, RunState run, int localSeat)
    {
        if (NOverlayStack.Instance == null || !GodotObject.IsInstanceValid(NOverlayStack.Instance)) return false;
        if (NOverlayStack.Instance.Peek() is not NDeckUpgradeSelectScreen upg || !GodotObject.IsInstanceValid(upg) || upg.IsQueuedForDeletion())
        {
            return false;
        }

        ulong now = Time.GetTicksMsec();
        if (now < _lastUpgradeSelectMs + 350UL) return true;

        try
        {
            if (upg._upgradeSinglePreviewContainer != null
                && GodotObject.IsInstanceValid(upg._upgradeSinglePreviewContainer)
                && upg._upgradeSinglePreviewContainer.Visible
                && upg._singlePreviewConfirmButton != null
                && GodotObject.IsInstanceValid(upg._singlePreviewConfirmButton)
                && upg._singlePreviewConfirmButton.IsEnabled)
            {
                _lastUpgradeSelectMs = now;
                upg._singlePreviewConfirmButton.ForceClick();
                party.LocalSeatLastActionText = "[AFK] Confirmed Upgrade";
                Log.Info($"[AFK] S{localSeat} confirmed upgrade on NDeckUpgradeSelectScreen");
                return true;
            }

            if (upg._upgradeMultiPreviewContainer != null
                && GodotObject.IsInstanceValid(upg._upgradeMultiPreviewContainer)
                && upg._upgradeMultiPreviewContainer.Visible
                && upg._multiPreviewConfirmButton != null
                && GodotObject.IsInstanceValid(upg._multiPreviewConfirmButton)
                && upg._multiPreviewConfirmButton.IsEnabled)
            {
                _lastUpgradeSelectMs = now;
                upg._multiPreviewConfirmButton.ForceClick();
                party.LocalSeatLastActionText = "[AFK] Confirmed Upgrades";
                Log.Info($"[AFK] S{localSeat} confirmed multi-upgrade on NDeckUpgradeSelectScreen");
                return true;
            }

            IReadOnlyList<CardModel>? cards = upg._cards;
            if (cards != null && cards.Count > 0)
            {
                CardModel? best = null;
                int bestScore = int.MinValue;
                HashSet<CardModel>? alreadySelected = upg._selectedCards;
                for (int i = 0; i < cards.Count; i++)
                {
                    CardModel c = cards[i];
                    if (c == null) continue;
                    if (alreadySelected != null && alreadySelected.Contains(c)) continue;
                    int score = c.Rarity switch
                    {
                        CardRarity.Rare => 30,
                        CardRarity.Uncommon => 20,
                        CardRarity.Common => 10,
                        _ => 5,
                    };
                    if (score > bestScore) { bestScore = score; best = c; }
                }
                if (best != null)
                {
                    _lastUpgradeSelectMs = now;
                    upg.OnCardClicked(best);
                    party.LocalSeatLastActionText = $"[AFK] Smith: {best.Title}";
                    Log.Info($"[AFK] S{localSeat} selected {best.Title} on open NDeckUpgradeSelectScreen");
                    return true;
                }
            }

            if (upg._closeButton != null && GodotObject.IsInstanceValid(upg._closeButton) && upg._closeButton.IsEnabled)
            {
                _lastUpgradeSelectMs = now;
                upg._closeButton.ForceClick();
                Log.Info($"[AFK] S{localSeat} closed empty NDeckUpgradeSelectScreen");
                return true;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] S{localSeat} StepLocalAfkDeckUpgradeScreen error: {e.Message}");
        }
        return true;
    }

    private static void CastLocalAfkMapVote(AiPartyRun party, RunManager rm, RunState run, int seat, MapCoord targetCoord, int mapGenerationCount)
    {
#if STS2_V0111
        MapLocation source = new MapLocation(run.CurrentMapCoord, run.CurrentActIndex);
        MapVote vote = new MapVote
        {
            coord = targetCoord,
            mapGenerationCount = mapGenerationCount,
        };
        rm.ActionQueueSynchronizer.RequestEnqueue(new VoteForMapCoordAction(run.Players[seat], source, vote));
#else
        rm.MapSelectionSynchronizer.OnLocalPlayerVotedFor(targetCoord);
#endif
        party.LocalSeatLastActionText = $"[AFK] Map -> ({targetCoord.row},{targetCoord.col})";
        Log.Info($"[AFK] S{seat} cast local map vote -> ({targetCoord.row},{targetCoord.col})");
    }

    private bool StepLocalAfkCardRewardScreen(AiPartyRun party, RunManager rm, RunState run, int localSeat, Player localPlayer, RewardsSetSynchronizer? rss)
    {
        if (NOverlayStack.Instance == null || !GodotObject.IsInstanceValid(NOverlayStack.Instance)) return false;
        if (NOverlayStack.Instance.Peek() is not NCardRewardSelectionScreen screen || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }
        if (screen._completionSource == null || screen._completionSource.Task.IsCompleted) return false;
        if (_localCardRewardInFlight) return true;

        IReadOnlyList<CardCreationResult> options = screen._options ?? Array.Empty<CardCreationResult>();
        IReadOnlyList<CardRewardAlternative> alts = screen._extraOptions ?? Array.Empty<CardRewardAlternative>();

        // Locate backing CardReward so TcpBrain can encode the exact SpireNet CardReward frame
        CardReward? backingReward = null;
        if (party.ActiveCardReward.TryGetValue(localSeat, out CardReward? activeCr) && !activeCr.SuccessfullySelected)
        {
            backingReward = activeCr;
        }
        if (backingReward == null && rss != null && rss._rewardStates != null && localSeat < rss._rewardStates.Count)
        {
            var stack = rss._rewardStates[localSeat].rewardsStack;
            if (stack != null && stack.Count > 0)
            {
                RewardsSet set = stack[stack.Count - 1].set;
                for (int i = 0; i < set.Rewards.Count; i++)
                {
                    if (set.Rewards[i] is CardReward cr && (ReferenceEquals(cr._currentlyShownScreen, screen) || !cr.SuccessfullySelected))
                    {
                        backingReward = cr;
                        break;
                    }
                }
            }
        }

        void ApplyChoiceOnMainThread(int choiceIdx, string desc)
        {
            _localCardRewardInFlight = false;
            if (AiPartyRun.Current != party || !party.IsLocalSeatAfkAutopilot) return;
            if (!GodotObject.IsInstanceValid(screen) || screen._completionSource == null || screen._completionSource.Task.IsCompleted) return;
            try
            {
                if (choiceIdx >= 0 && choiceIdx < options.Count)
                {
                    CardModel picked = options[choiceIdx].Card;
                    NCardHolder? holder = screen.GetCardHolder(picked);
                    if (holder != null)
                    {
                        party.ActiveCardReward.Remove(localSeat);
                        screen.SelectCard(holder);
                        party.LocalSeatLastActionText = $"[AFK] Draft {picked.Title}";
                        Log.Info($"[AFK] S{localSeat} drafted card reward: {picked.Title} ({desc})");
                        EmitActivity(party, localSeat, localPlayer.Character.Id.Entry, $"[AFK] drafted {picked.Title}");
                        return;
                    }
                }
                int altIdx = choiceIdx - options.Count;
                if (alts.Count > 0)
                {
                    altIdx = Math.Clamp(altIdx, 0, alts.Count - 1);
                    if (alts[altIdx].OptionId.Contains("SKIP", StringComparison.OrdinalIgnoreCase))
                    {
                        party.ActiveCardReward.Remove(localSeat);
                    }
                    screen.OnAlternateRewardSelected(altIdx);
                    party.LocalSeatLastActionText = $"[AFK] {alts[altIdx].OptionId}";
                    Log.Info($"[AFK] S{localSeat} selected card reward alt #{altIdx} ({alts[altIdx].OptionId})");
                    return;
                }
                if (options.Count > 0)
                {
                    CardModel fallbackPicked = options[0].Card;
                    NCardHolder? fallbackHolder = screen.GetCardHolder(fallbackPicked);
                    if (fallbackHolder != null)
                    {
                        party.ActiveCardReward.Remove(localSeat);
                        screen.SelectCard(fallbackHolder);
                        party.LocalSeatLastActionText = $"[AFK] Draft {fallbackPicked.Title}";
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn($"[AFK] S{localSeat} NCardRewardSelectionScreen select error: {e.Message}");
            }
        }

        if (_brain is TcpBrain tcp && backingReward != null)
        {
            var (frame, actions) = tcp.EncodeCardRewardOnMainThread(run, backingReward, localSeat, alts);
            if (frame != null && actions.Count > 0)
            {
                _localCardRewardInFlight = true;
                int afkGenCap = _afkGeneration;
                string chCap = localPlayer.Character.Id.Entry;
                CardReward crCap = backingReward;
                AbstractRoom? roomCap = run.CurrentRoom;
                _ = Task.Run(async () =>
                {
                    var (res, crProbs) = tcp.ResolveCardRewardWithProbsOffThread(frame, actions, chCap, localSeat, crCap, alts, ArchetypeTilt.Auto, BotPersonality.Balanced);
                    if (crProbs != null && !Entry.IsSmokeTest)
                    {
                        Callable.From(() =>
                        {
                            if (_afkGeneration != afkGenCap || AiPartyRun.Current != party || !party.IsLocalSeatAfkAutopilot) return;
                            if (!GodotObject.IsInstanceValid(screen) || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                            AutopilotProbOverlay?.UpdateDecision(AutopilotDecisionSurface.CardReward, run, actions, crProbs);
                        }).CallDeferred();
                        await Task.Delay(420);
                    }
                    Callable.From(() =>
                    {
                        if (_afkGeneration != afkGenCap || AiPartyRun.Current != party || !party.IsLocalSeatAfkAutopilot)
                        {
                            _localCardRewardInFlight = false;
                            return;
                        }
                        AutopilotProbOverlay?.Clear();
                        var (idx, desc) = res ?? _brain.ChooseCardReward(run, localPlayer, localSeat, crCap, alts);
                        ApplyChoiceOnMainThread(idx, desc);
                    }).CallDeferred();
                });
                return true;
            }
        }

        if (backingReward != null)
        {
            var (idxSync, descSync) = _brain.ChooseCardReward(run, localPlayer, localSeat, backingReward, alts);
            ApplyChoiceOnMainThread(idxSync, descSync);
            return true;
        }

        // Heuristic fallback when no backing CardReward object was found
        int bestIdx = 0;
        int bestScore = int.MinValue;
        for (int i = 0; i < options.Count; i++)
        {
            int sc = options[i].Card.Rarity switch
            {
                CardRarity.Rare => 30,
                CardRarity.Uncommon => 20,
                CardRarity.Common => 10,
                _ => 5,
            };
            if (sc > bestScore) { bestScore = sc; bestIdx = i; }
        }
        ApplyChoiceOnMainThread(options.Count > 0 ? bestIdx : 0, "heuristic");
        return true;
    }

    private bool StepLocalAfkRewards(AiPartyRun party, RunManager rm, RunState run, int localSeat, Player localPlayer, RewardsSetSynchronizer rss)
    {
        if (_localRewardInFlight) return true;

        NRewardsScreen? rewardsScreen = (NOverlayStack.Instance != null && GodotObject.IsInstanceValid(NOverlayStack.Instance)
            && NOverlayStack.Instance.Peek() is NRewardsScreen rs && GodotObject.IsInstanceValid(rs))
            ? rs
            : null;

        // 1. Loot any remaining effective local rewards while the backend RewardsSet is still active on rewardsStack.
        //    CRITICAL: Do NOT return early if rewardsStack is empty or IsRewardsSetCompleted(set) is true!
        //    Once the last reward (e.g. CardReward) is claimed, STS2 pops rewardsStack & marks the set completed
        //    while keeping terminal NRewardsScreen on NOverlayStack waiting for _proceedButton to be clicked!
        RewardsSet? activeSet = null;
        if (localSeat >= 0 && localSeat < rss._rewardStates.Count)
        {
            var stack = rss._rewardStates[localSeat].rewardsStack;
            if (stack != null && stack.Count > 0)
            {
                RewardsSet topSet = stack[stack.Count - 1].set;
                if (!rss.IsRewardsSetCompleted(topSet))
                {
                    activeSet = topSet;
                }
            }
        }

        if (activeSet != null)
        {
            for (int i = 0; i < activeSet.Rewards.Count; i++)
            {
                Reward r = activeSet.Rewards[i];
                if (r.SuccessfullySelected) continue;
                if (r is LinkedRewardSet || r.ParentRewardSet != null) continue;
                if (!IsRewardEffectiveForBot(r, localPlayer)) continue;
                if (!_rewardTaken.Add((localSeat, activeSet.Id, i))) continue;

                if (r is CardReward cr)
                {
                    party.ActiveCardReward[localSeat] = cr;
                }
                party.LocalSeatLastActionText = $"[AFK] {DescribeReward(r)}";
                Log.Info($"[AFK] S{localSeat} taking local reward #{i} (set {activeSet.Id}): {DescribeReward(r)}");

                // Prefer clicking the real NRewardButton if NRewardsScreen is open so UI buttons & VFX clean up natively
                if (rewardsScreen != null && rewardsScreen._rewardButtons != null)
                {
                    NRewardButton? matchBtn = null;
                    foreach (NRewardButton btn in rewardsScreen._rewardButtons)
                    {
                        if (btn != null && GodotObject.IsInstanceValid(btn) && ReferenceEquals(btn.Reward, r))
                        {
                            matchBtn = btn;
                            break;
                        }
                    }
                    if (matchBtn != null && matchBtn.IsEnabled)
                    {
                        try
                        {
                            matchBtn.ForceClick();
                            return true;
                        }
                        catch (Exception e)
                        {
                            Log.Warn($"[AFK] S{localSeat} NRewardButton.ForceClick error: {e.Message}");
                        }
                    }
                }

                _localRewardInFlight = true;
                try
                {
                    Task t = rss.SelectLocalReward(r);
                    _ = ObserveLocalRewardTask(t);
                }
                catch (Exception e)
                {
                    _localRewardInFlight = false;
                    Log.Warn($"[AFK] S{localSeat} SelectLocalReward error: {e.Message}");
                }
                return true;
            }
        }

        // 2. All effective local rewards taken -> click Proceed on NRewardsScreen once bots are also done looting!
        if (party.PendingChoices.Count > 0 || _cardSelectInFlight > 0 || HasAnyBotUnlootedEffectiveRewards(party, rss))
        {
            return false;
        }

        if (rewardsScreen != null && !rewardsScreen._disableProceedForever)
        {
            // Terminal NRewardsScreen stays on NOverlayStack behind NMapScreen once Proceed opens the map;
            // do NOT re-click Proceed when the map is already open — yield to Map Voting!
            if (rewardsScreen._isTerminal && IsMapOpenNow())
            {
                return false;
            }

            NProceedButton? procBtn = rewardsScreen._proceedButton;
            if (procBtn != null && GodotObject.IsInstanceValid(procBtn))
            {
                if (!procBtn.IsEnabled && (rewardsScreen.IsComplete || activeSet == null))
                {
                    try { rewardsScreen.TryEnableProceedButton(); } catch { }
                }

                ulong now = Time.GetTicksMsec();
                if (procBtn.IsEnabled && CanAttemptLocalProceed(now))
                {
                    _lastLocalProceedMs = now;
                    AutopilotProbOverlay?.Clear();
                    string roomTag = rewardsScreen._isTerminal
                        ? (run.CurrentRoom?.RoomType == RoomType.Boss ? "NRewardsScreen (Boss)" : "NRewardsScreen")
                        : "NRewardsScreen (NonTerminal)";
                    try
                    {
                        procBtn.ForceClick();
                        party.LocalSeatLastActionText = "[AFK] Proceeding";
                        Log.Info($"[AFK] S{localSeat} clicked Proceed on {roomTag}");
                        return true;
                    }
                    catch (Exception e)
                    {
                        Log.Warn($"[AFK] S{localSeat} NRewardsScreen._proceedButton.ForceClick error: {e.Message}");
                        try
                        {
                            rewardsScreen.OnProceedButtonPressed(procBtn);
                            party.LocalSeatLastActionText = "[AFK] Proceeding";
                            Log.Info($"[AFK] S{localSeat} clicked Proceed on {roomTag}");
                            return true;
                        }
                        catch (Exception e2)
                        {
                            Log.Warn($"[AFK] S{localSeat} NRewardsScreen.OnProceedButtonPressed error: {e2.Message}");
                        }
                    }
                }
            }
        }
        else if (activeSet != null && !(activeSet.Room is CombatRoom) && _rewardSetSkipped.Add((localSeat, activeSet.Id)))
        {
            try
            {
                rss.SkipLocalRewardsSet();
                return true;
            }
            catch { }
        }
        return false;
    }

    private async Task ObserveLocalRewardTask(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] Local reward task error: {e.Message}");
        }
        finally
        {
            Callable.From(() => _localRewardInFlight = false).CallDeferred();
        }
    }

    private bool TryCompleteLocalAfkMendTarget(AiPartyRun party, RunState run, int localSeat)
    {
        NTargetManager? tm = NTargetManager.Instance;
        NRestSiteRoom? nrr = NRestSiteRoom.Instance;
        if (tm == null || !GodotObject.IsInstanceValid(tm) || !tm.IsInSelection) return false;
        if (nrr == null || !GodotObject.IsInstanceValid(nrr)) return false;

        Player? target = _pendingLocalMendTarget;
        if (target == null || !target.Creature.IsAlive)
        {
            // Human clicked Mend before turning BRB ON (or original target died) — pick the most injured alive ally!
            Player? localPlayer = localSeat >= 0 && localSeat < run.Players.Count ? run.Players[localSeat] : null;
            double lowestFrac = double.MaxValue;
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player p = run.Players[i];
                if (ReferenceEquals(p, localPlayer) || !p.Creature.IsAlive) continue;
                double frac = p.Creature.MaxHp > 0 ? (double)p.Creature.CurrentHp / p.Creature.MaxHp : 1.0;
                if (frac < lowestFrac)
                {
                    lowestFrac = frac;
                    target = p;
                }
            }
            if (target == null)
            {
                _pendingLocalMendTarget = null;
                try { tm.CancelTargeting(); } catch { }
                Log.Info($"[AFK] S{localSeat} cancelled Mend targeting (no alive ally target)");
                return true;
            }
        }

        try
        {
            NRestSiteCharacter? targetNode = nrr.GetCharacterForPlayer(target);
            if (targetNode != null && GodotObject.IsInstanceValid(targetNode))
            {
                _pendingLocalMendTarget = null;
                tm.OnNodeHovered(targetNode);
                tm.FinishTargeting(cancel: false);
                Log.Info($"[AFK] Completed local Mend targeting -> {target.Character.Id.Entry}");
                return true;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] TryCompleteLocalAfkMendTarget error: {e.Message}");
            _pendingLocalMendTarget = null;
            try { tm.CancelTargeting(); } catch { }
        }
        return false;
    }

    private bool StepLocalAfkRestSite(AiPartyRun party, RunManager rm, RunState run, int localSeat, Player localPlayer, RestSiteSynchronizer sync)
    {
        if (_localRestInFlight) return true;

        ulong now = Time.GetTicksMsec();
        IReadOnlyList<RestSiteOption>? opts = null;
        try { opts = sync.GetOptionsForPlayer(localPlayer); } catch { }
        int totalOptCount = opts?.Count ?? 0;
        int enabledOptCount = 0;
        if (opts != null)
        {
            for (int i = 0; i < opts.Count; i++)
            {
                if (opts[i] != null && opts[i].IsEnabled) enabledOptCount++;
            }
        }

        bool hasChosenInSync = false;
        try { hasChosenInSync = sync.GetChosenOptionIndex(localPlayer.NetId).HasValue; } catch { }

        NRestSiteRoom? restRoomUi = NRestSiteRoom.Instance;
        bool roomUiReady = restRoomUi != null && GodotObject.IsInstanceValid(restRoomUi);
        bool proceedBtnEnabled = roomUiReady
            && restRoomUi!.ProceedButton != null
            && GodotObject.IsInstanceValid(restRoomUi.ProceedButton)
            && restRoomUi.ProceedButton.IsEnabled;
        bool choicesVisible = !roomUiReady
            || restRoomUi!._choicesContainer == null
            || !GodotObject.IsInstanceValid(restRoomUi._choicesContainer)
            || restRoomUi._choicesContainer.Visible;

        // Mark dead/disconnected AI teammates acted so they NEVER deadlock Proceed!
        foreach (int s in party.AiSeats)
        {
            if (_restActed.Contains(s)) continue;
            AiVirtualClient? cl = party.Client(s);
            if (cl == null || s < 0 || s >= run.Players.Count || !run.Players[s].Creature.IsAlive)
            {
                _restActed.Add(s);
            }
        }
        bool allAliveAiBotsActed = RestSiteAfkDecisionGate.AreAllAliveAiBotsActed(
            party.AiSeats,
            isAliveAndConnected: s => s >= 0 && s < run.Players.Count && run.Players[s].Creature.IsAlive && party.Client(s) != null,
            isSeatActed: s => _restActed.Contains(s));

        bool proceedGraceElapsed = _localRestActedAtMs > 0UL
            && now >= _localRestActedAtMs + RestSiteAfkDecisionGate.ProceedEnableGraceMs;

        RestSiteAfkSnapshot snap = new RestSiteAfkSnapshot
        {
            LocalAlive = localPlayer.Creature.IsAlive,
            LocalAlreadyMarkedActed = _restActed.Contains(localSeat),
            LocalRestInFlight = _localRestInFlight,
            RoomUiReady = roomUiReady,
            ChoicesVisible = choicesVisible,
            TotalOptionCount = totalOptCount,
            EnabledOptionCount = enabledOptCount,
            HasChosenOptionInSync = hasChosenInSync,
            ProceedButtonEnabled = proceedBtnEnabled,
            AllAliveAiBotsActed = allAliveAiBotsActed,
            HasPendingMendTarget = _pendingLocalMendTarget != null,
            IsTargetSelectionOpen = IsTargetSelectionOpen(),
            HasBlockingOverlay = HasBlockingOverlay(),
            HasOpenModal = HasOpenModal(),
            IsMapOpen = IsMapOpenNow(),
            HasPendingRemoteChoices = party.PendingChoices.Count > 0,
            HasCardSelectInFlight = _cardSelectInFlight > 0,
            CanAttemptProceed = CanAttemptLocalProceed(now),
            IsRetryBackoffActive = _localRestRetryAfterMs > 0UL && now < _localRestRetryAfterMs,
            ConsecutiveDispatchFailures = _localRestConsecutiveFailures,
            ProceedEnableGraceElapsed = proceedGraceElapsed,
        };

        RestSiteAfkDecision decision = RestSiteAfkDecisionGate.Evaluate(snap);
        if (decision.ShouldMarkLocalActed)
        {
            if (_restActed.Add(localSeat))
            {
                _localRestActedAtMs = now;
                Log.Info($"[AFK] S{localSeat} marked RestSite acted ({decision.Reason}; opts={totalOptCount}, enabled={enabledOptCount}, proceedEnabled={proceedBtnEnabled}, chosenInSync={hasChosenInSync})");
            }
        }

        switch (decision.Action)
        {
            case RestSiteAfkAction.Wait:
            case RestSiteAfkAction.MarkActedAndWait:
                return false;

            case RestSiteAfkAction.ChooseOption:
            {
                IReadOnlyList<RestSiteOption> liveOpts = opts!;
                if (_brain is TcpBrain tcpRest)
                {
                    var (rFrame, rActions) = tcpRest.EncodeRestOnMainThread(run, localPlayer, localSeat, liveOpts);
                    if (rFrame != null && rActions.Count > 0)
                    {
                        _localRestInFlight = true;
                        float[]? restBiases = Directives.BuildRestActionBiases(rActions, liveOpts);
                        int afkGenCap = _afkGeneration;
                        string chCap = localPlayer.Character.Id.Entry;
                        AbstractRoom? roomCap = run.CurrentRoom;
                        _ = Task.Run(async () =>
                        {
                            var (mvOpt, restProbs) = tcpRest.ResolveRestWithProbsOffThread(rFrame, rActions, run, chCap, localSeat, liveOpts, restBiases, BotPersonality.Balanced);
                            if (restProbs != null && !Entry.IsSmokeTest)
                            {
                                Callable.From(() =>
                                {
                                    if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                                    if (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot) return;
                                    AutopilotProbOverlay?.UpdateDecision(AutopilotDecisionSurface.Campfire, run, rActions, restProbs, restOptions: liveOpts);
                                }).CallDeferred();
                                await Task.Delay(420);
                            }
                            Callable.From(() =>
                            {
                                _localRestInFlight = false;
                                if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                                if (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot) return;
                                AutopilotProbOverlay?.Clear();
                                RestMove mv = mvOpt
                                    ?? TryBuildDirectiveMendMove(run, localPlayer, liveOpts)
                                    ?? _brain.ChooseRestMove(run, localPlayer, localSeat, liveOpts);
                                DispatchLocalAfkRestMove(party, run, sync, localSeat, localPlayer, liveOpts, mv);
                            }).CallDeferred();
                        });
                        return true;
                    }
                }

                RestMove mvSync = TryBuildDirectiveMendMove(run, localPlayer, liveOpts)
                    ?? _brain.ChooseRestMove(run, localPlayer, localSeat, liveOpts);
                DispatchLocalAfkRestMove(party, run, sync, localSeat, localPlayer, liveOpts, mvSync);
                return true;
            }

            case RestSiteAfkAction.ClickProceed:
            case RestSiteAfkAction.ForceEnableAndClickProceed:
            {
                _lastLocalProceedMs = now;
                AutopilotProbOverlay?.Clear();
                if (decision.Action == RestSiteAfkAction.ForceEnableAndClickProceed && roomUiReady && !proceedBtnEnabled)
                {
                    try
                    {
                        restRoomUi!.ShowProceedButton();
                        proceedBtnEnabled = restRoomUi.ProceedButton != null
                            && GodotObject.IsInstanceValid(restRoomUi.ProceedButton)
                            && restRoomUi.ProceedButton.IsEnabled;
                    }
                    catch (Exception e)
                    {
                        Log.Warn($"[AFK] S{localSeat} RestSiteRoom.ShowProceedButton error: {e.Message}");
                    }
                }
                try
                {
                    if (roomUiReady
                        && restRoomUi!.ProceedButton != null
                        && GodotObject.IsInstanceValid(restRoomUi.ProceedButton)
                        && restRoomUi.ProceedButton.IsEnabled)
                    {
                        restRoomUi.ProceedButton.ForceClick();
                    }
                    else
                    {
                        ProceedLocalRestSite(rm);
                    }
                    party.LocalSeatLastActionText = "[AFK] Proceeding";
                    Log.Info($"[AFK] S{localSeat} clicked Proceed on RestSiteRoom ({decision.Reason})");
                }
                catch (Exception e)
                {
                    Log.Warn($"[AFK] S{localSeat} RestSiteRoom.ProceedButton.ForceClick error: {e.Message}");
                    try
                    {
                        ProceedLocalRestSite(rm);
                        party.LocalSeatLastActionText = "[AFK] Proceeding";
                        Log.Info($"[AFK] S{localSeat} proceeded on RestSiteRoom via fallback");
                    }
                    catch (Exception e2)
                    {
                        Log.Warn($"[AFK] S{localSeat} ProceedLocalRestSite fallback error: {e2.Message}");
                    }
                }
                return true;
            }

            default:
                return false;
        }
    }

    private void DispatchLocalAfkRestMove(
        AiPartyRun party,
        RunState run,
        RestSiteSynchronizer sync,
        int localSeat,
        Player localPlayer,
        IReadOnlyList<RestSiteOption> opts,
        RestMove mv)
    {
        bool[] enabledFlags = new bool[opts.Count];
        for (int i = 0; i < opts.Count; i++)
        {
            enabledFlags[i] = opts[i] != null && opts[i].IsEnabled;
        }

        int fallbackIdx = -1;
        if (mv.OptionIndex < 0 || mv.OptionIndex >= opts.Count || !enabledFlags[mv.OptionIndex])
        {
            try
            {
                RestMove heur = new HeuristicBrain().ChooseRestMove(run, localPlayer, localSeat, opts);
                fallbackIdx = heur.OptionIndex;
            }
            catch { }
        }

        int resolvedIdx = RestSiteAfkDecisionGate.ResolveOptionIndex(mv.OptionIndex, enabledFlags, fallbackIdx);
        if (resolvedIdx < 0 || resolvedIdx >= opts.Count)
        {
            // Zero enabled campfire options exist -> mark acted so Proceed enables & advances cleanly.
            _restActed.Add(localSeat);
            _localRestActedAtMs = Time.GetTicksMsec();
            party.LocalSeatLastActionText = "[AFK] No Campfire Options";
            Log.Info($"[AFK] S{localSeat} no enabled campfire options — marking acted & proceeding");
            return;
        }

        RestSiteOption opt = opts[resolvedIdx];
        Player? mendTarget = (resolvedIdx == mv.OptionIndex) ? mv.MendTarget : null;
        string desc = (resolvedIdx == mv.OptionIndex && !string.IsNullOrEmpty(mv.Description))
            ? mv.Description
            : $"[AI] {opt.OptionId}";

        if (opt is MendRestSiteOption && (mendTarget == null || !mendTarget.Creature.IsAlive))
        {
            double lowFrac = double.MaxValue;
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player p = run.Players[i];
                if (ReferenceEquals(p, localPlayer) || !p.Creature.IsAlive) continue;
                double f = p.Creature.MaxHp > 0 ? (double)p.Creature.CurrentHp / p.Creature.MaxHp : 1.0;
                if (f < lowFrac) { lowFrac = f; mendTarget = p; }
            }
        }

        if (mendTarget != null)
        {
            _pendingLocalMendTarget = mendTarget;
        }
        party.LocalSeatLastActionText = $"[AFK] {desc}";
        if (resolvedIdx != mv.OptionIndex)
        {
            Log.Info($"[AFK] S{localSeat} campfire -> {desc} (resolved from proposed idx={mv.OptionIndex} to enabled idx={resolvedIdx})");
        }
        else
        {
            Log.Info($"[AFK] S{localSeat} campfire -> {desc}");
        }
        _ = ExecuteLocalAfkRestOptionAsync(party, run, sync, localSeat, localPlayer, opt, resolvedIdx, run.CurrentRoom);
    }

    private static NRestSiteButton? FindRestSiteButton(NRestSiteRoom room, RestSiteOption opt)
    {
        try
        {
            NRestSiteButton? direct = room.GetButtonForOption(opt);
            if (direct != null && GodotObject.IsInstanceValid(direct)) return direct;
        }
        catch { }

        try
        {
            if (room._choicesContainer != null && GodotObject.IsInstanceValid(room._choicesContainer))
            {
                foreach (Node child in room._choicesContainer.GetChildren())
                {
                    if (child is NRestSiteButton btn && GodotObject.IsInstanceValid(btn) && btn.Option != null)
                    {
                        if (btn.Option == opt || string.Equals(btn.Option.OptionId, opt.OptionId, StringComparison.Ordinal))
                        {
                            return btn;
                        }
                    }
                }
            }
        }
        catch { }

        return null;
    }

    private async Task ExecuteLocalAfkRestOptionAsync(
        AiPartyRun party,
        RunState run,
        RestSiteSynchronizer sync,
        int localSeat,
        Player localPlayer,
        RestSiteOption opt,
        int optIdx,
        AbstractRoom? roomCap)
    {
        _localRestInFlight = true;
        int optsBefore = 0;
        int histBefore = 0;
        try { optsBefore = sync.GetOptionsForPlayer(localPlayer)?.Count ?? 0; } catch { }
        try { histBefore = run.CurrentMapPointHistoryEntry?.GetEntry(localPlayer.NetId)?.RestSiteChoices.Count ?? 0; } catch { }

        bool explicitDirectSuccess = false;
        try
        {
            // Prefer NRestSiteButton.SelectOption(opt) (the exact real-player path across v0.111/v0.114/v0.115)
            // so STS2 runs AfterSelectingOption(opt) -> ShowProceedButton() -> enables ProceedButton!
            NRestSiteRoom? room = NRestSiteRoom.Instance;
            NRestSiteButton? btn = (room != null && GodotObject.IsInstanceValid(room))
                ? FindRestSiteButton(room, opt)
                : null;

            if (btn != null && GodotObject.IsInstanceValid(btn) && !btn._isUnclickable)
            {
                await btn.SelectOption(opt);
            }
            else
            {
                int liveIdx = optIdx;
                try
                {
                    IReadOnlyList<RestSiteOption>? live = sync.GetOptionsForPlayer(localPlayer);
                    if (live != null)
                    {
                        int found = -1;
                        for (int i = 0; i < live.Count; i++)
                        {
                            if (live[i] == opt) { found = i; break; }
                        }
                        if (found < 0)
                        {
                            for (int i = 0; i < live.Count; i++)
                            {
                                if (live[i] != null && live[i].IsEnabled && string.Equals(live[i].OptionId, opt.OptionId, StringComparison.Ordinal))
                                {
                                    found = i;
                                    break;
                                }
                            }
                        }
                        if (found >= 0) liveIdx = found;
                    }
                }
                catch { }

                explicitDirectSuccess = await sync.ChooseLocalOption(liveIdx);
                if (explicitDirectSuccess && NRestSiteRoom.Instance != null && GodotObject.IsInstanceValid(NRestSiteRoom.Instance))
                {
                    NRestSiteRoom.Instance.AfterSelectingOption(opt);
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] S{localSeat} ExecuteLocalAfkRestOptionAsync ({opt.OptionId}) error: {e.Message}");
        }
        finally
        {
            Callable.From(() =>
            {
                _localRestInFlight = false;
                if (AiPartyRun.Current != party) return;

                bool roomNoLongerActive = !ReferenceEquals(party.Run.CurrentRoom, roomCap);
                int optsAfter = 0;
                int histAfter = histBefore;
                bool hasChosenInSync = false;
                bool proceedEnabled = false;
                if (!roomNoLongerActive)
                {
                    try { optsAfter = sync.GetOptionsForPlayer(localPlayer)?.Count ?? 0; } catch { }
                    try { histAfter = run.CurrentMapPointHistoryEntry?.GetEntry(localPlayer.NetId)?.RestSiteChoices.Count ?? histBefore; } catch { }
                    try { hasChosenInSync = sync.GetChosenOptionIndex(localPlayer.NetId).HasValue; } catch { }
                    NRestSiteRoom? curUi = NRestSiteRoom.Instance;
                    proceedEnabled = curUi != null
                        && GodotObject.IsInstanceValid(curUi)
                        && curUi.ProceedButton != null
                        && GodotObject.IsInstanceValid(curUi.ProceedButton)
                        && curUi.ProceedButton.IsEnabled;
                }

                bool tookEffect = RestSiteAfkDecisionGate.DidRestOptionTakeEffect(
                    explicitDirectSuccess: explicitDirectSuccess,
                    optionsBefore: optsBefore,
                    optionsAfter: optsAfter,
                    historyChoicesBefore: histBefore,
                    historyChoicesAfter: histAfter,
                    hasChosenOptionInSync: hasChosenInSync,
                    proceedButtonEnabled: proceedEnabled,
                    roomNoLongerActive: roomNoLongerActive);

                if (tookEffect)
                {
                    _restActed.Add(localSeat);
                    _localRestConsecutiveFailures = 0;
                    _localRestRetryAfterMs = 0;
                    _localRestActedAtMs = Time.GetTicksMsec();
                    Log.Info($"[AFK] S{localSeat} campfire option '{opt.OptionId}' confirmed (opts {optsBefore}->{optsAfter}, hist {histBefore}->{histAfter}, proceed={proceedEnabled})");
                }
                else
                {
                    // NEVER poison _restActed on failed/cancelled dispatch — retry cleanly after short backoff!
                    _pendingLocalMendTarget = null;
                    _localRestConsecutiveFailures++;
                    ulong backoffMs = RestSiteAfkDecisionGate.ComputeRetryBackoffMs(_localRestConsecutiveFailures);
                    _localRestRetryAfterMs = Time.GetTicksMsec() + backoffMs;
                    Log.Warn($"[AFK] S{localSeat} campfire option '{opt.OptionId}' did not take effect (attempt #{_localRestConsecutiveFailures}, opts={optsAfter}, proceed={proceedEnabled}) — retrying in {backoffMs}ms");
                }
            }).CallDeferred();
        }
    }

#if !STS2_V0111
    private bool StepLocalAfkShop(AiPartyRun party, RunManager rm, RunState run, int localSeat, Player localPlayer, MerchantSynchronizer msync)
    {
        if (!_shopDone.Contains(localSeat) && !_shopInFlight.Contains(localSeat))
        {
            if (!localPlayer.Creature.IsAlive)
            {
                _shopDone.Add(localSeat);
                return false;
            }

            int buys = _shopBuyCount.TryGetValue(localSeat, out int bc) ? bc : 0;
            if (buys >= 12)
            {
                _shopDone.Add(localSeat);
                return false;
            }

            foreach (RelicModel rel in localPlayer.Relics)
            {
                if (rel is LordsParasol lp && lp.LastPurchaseEverythingTask is Task pt && !pt.IsCompleted)
                {
                    return false;
                }
            }

            MerchantInventory? inv = null;
            try { inv = msync.GetInventoryFor(localPlayer); } catch { }
            if (inv == null || inv._purchaseInFlight) return false;

            if (_brain is not TcpBrain tcpShop)
            {
                _shopDone.Add(localSeat);
                return false;
            }

            var (sFrame, sActions) = tcpShop.EncodeShopOnMainThread(run, localPlayer, localSeat, inv);
            if (sFrame == null || sActions.Count <= 1)
            {
                _shopDone.Add(localSeat);
                return false;
            }

            _shopInFlight.Add(localSeat);
            int afkGenCap = _afkGeneration;
            string chCap = localPlayer.Character.Id.Entry;
            AbstractRoom? roomCap = run.CurrentRoom;
            _ = Task.Run(async () =>
            {
                var (entry, desc, shopProbs) = tcpShop.ResolveShopWithProbsOffThread(sFrame, sActions, chCap, localSeat, ArchetypeTilt.Auto, BotPersonality.Balanced);
                if (shopProbs != null && !Entry.IsSmokeTest)
                {
                    Callable.From(() =>
                    {
                        if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap)) return;
                        if (_afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot) return;
                        AutopilotProbOverlay?.UpdateDecision(AutopilotDecisionSurface.Shop, run, sActions, shopProbs);
                    }).CallDeferred();
                    await Task.Delay(420);
                }
                Callable.From(() =>
                {
                    if (AiPartyRun.Current != party || !ReferenceEquals(party.Run.CurrentRoom, roomCap) || _afkGeneration != afkGenCap || !party.IsLocalSeatAfkAutopilot)
                    {
                        _shopInFlight.Remove(localSeat);
                        return;
                    }
                    AutopilotProbOverlay?.Clear();
                    if (entry != null && entry.IsStocked && entry.EnoughGold && entry.Id.HasValue)
                    {
                        int goldBefore = localPlayer.Gold;
                        _shopBuyCount[localSeat] = (_shopBuyCount.TryGetValue(localSeat, out int curB) ? curB : 0) + 1;
                        party.LocalSeatLastActionText = $"[AFK Shop] {desc}";
                        Log.Info($"[AFK] S{localSeat} [Shop] purchasing {desc} (gold {goldBefore}g -> ~{Math.Max(0, goldBefore - entry.Cost)}g)");
                        EmitActivity(party, localSeat, chCap, $"[AFK] bought {desc}");
                        try
                        {
                            Task pTask = msync.PurchaseLocalEntry(entry);
                            _ = ObserveLocalShopPurchaseTask(pTask, localSeat);
                        }
                        catch (Exception e)
                        {
                            _shopInFlight.Remove(localSeat);
                            Log.Warn($"[AFK] S{localSeat} PurchaseLocalEntry error: {e.Message}");
                        }
                    }
                    else
                    {
                        _shopInFlight.Remove(localSeat);
                        _shopDone.Add(localSeat);
                        Log.Info($"[AFK] S{localSeat} [Shop] done shopping (gold={localPlayer.Gold}g)");
                    }
                }).CallDeferred();
            });
            return true;
        }

        // All AI seats (including Seat 0) done shopping -> close rug if open & click Proceed cleanly
        bool allShopDone = _shopDone.Contains(localSeat) && !_shopInFlight.Contains(localSeat);
        if (allShopDone)
        {
            foreach (int s in party.AiSeats)
            {
                if (!_shopDone.Contains(s) || _shopInFlight.Contains(s))
                {
                    allShopDone = false;
                    break;
                }
            }
        }
        if (allShopDone && !IsMapOpenNow() && !HasBlockingOverlay() && party.PendingChoices.Count == 0 && _cardSelectInFlight == 0)
        {
            if (TryClickMerchantProceed(party, rm, localSeat))
            {
                return true;
            }
        }
        return false;
    }

    private async Task ObserveLocalShopPurchaseTask(Task task, int seat)
    {
        try
        {
            await task;
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] Local shop purchase task error: {e.Message}");
        }
        finally
        {
            Callable.From(() => _shopInFlight.Remove(seat)).CallDeferred();
        }
    }
#endif

    private bool IsLocalSeatReadyForMapVote(AiPartyRun party, RunManager rm, RunState run, int localSeat, Player localPlayer)
    {
        if (_localRewardInFlight || _localCardRewardInFlight || _localRestInFlight || _localChestOpening || _localEventInFlight || _pendingLocalMendTarget != null) return false;
        if (party.PendingChoices.Count > 0 || _cardSelectInFlight > 0) return false;
        if (IsTargetSelectionOpen() || HasBlockingOverlay(allowCompletedRewardsScreen: true)) return false;
        if (HasUnlootedEffectiveLocalRewards(rm.RewardsSetSynchronizer, localSeat, localPlayer)) return false;

        if (run.CurrentRoom is RestSiteRoom)
        {
            IReadOnlyList<RestSiteOption>? restOpts = null;
            bool chosenInSync = false;
            try { restOpts = rm.RestSiteSynchronizer?.GetOptionsForPlayer(localPlayer); } catch { }
            try { chosenInSync = rm.RestSiteSynchronizer?.GetChosenOptionIndex(localPlayer.NetId).HasValue == true; } catch { }
            int totalOpts = restOpts?.Count ?? 0;
            int enabledOpts = 0;
            if (restOpts != null)
            {
                for (int i = 0; i < restOpts.Count; i++)
                {
                    if (restOpts[i] != null && restOpts[i].IsEnabled) enabledOpts++;
                }
            }
            bool proceedEnabled = NRestSiteRoom.Instance != null
                && GodotObject.IsInstanceValid(NRestSiteRoom.Instance)
                && NRestSiteRoom.Instance.ProceedButton != null
                && GodotObject.IsInstanceValid(NRestSiteRoom.Instance.ProceedButton)
                && NRestSiteRoom.Instance.ProceedButton.IsEnabled;
            bool restDone = RestSiteAfkDecisionGate.IsLocalSeatRestCompletedForMapVote(
                localAlreadyMarkedActed: _restActed.Contains(localSeat),
                localAlive: localPlayer.Creature.IsAlive,
                totalOptionCount: totalOpts,
                enabledOptionCount: enabledOpts,
                hasChosenOptionInSync: chosenInSync,
                proceedButtonEnabled: proceedEnabled,
                mapOpen: IsMapOpenNow());
            if (!restDone) return false;
            _restActed.Add(localSeat);
        }
        if (run.CurrentRoom is MerchantRoom && (!_shopDone.Contains(localSeat) || _shopInFlight.Contains(localSeat))) return false;
        if (run.CurrentRoom is TreasureRoom)
        {
            if (!_chestOpened.Contains(localSeat)) return false;
            var relics = rm.TreasureRoomRelicSynchronizer?.CurrentRelics;
            if (relics != null && relics.Count > 0) return false;
            NTreasureRoom? ntr = NRun.Instance?.TreasureRoom;
            if (ntr != null && GodotObject.IsInstanceValid(ntr) && ntr._isRelicCollectionOpen) return false;
        }
        if (run.CurrentRoom is EventRoom)
        {
            EventModel? ev = rm.EventSynchronizer?.GetLocalEvent();
            if (ev != null && !ev.IsFinished) return false;
        }
        // Only cast map vote once NMapScreen is actually open (after clicking Proceed) so badges anchor onto real NMapPoints!
        if (!IsMapOpenNow()) return false;
        return true;
    }

    private static void CastBotMapVote(AiPartyRun party, RunState run, int seat, AiVirtualClient client, MapCoord targetCoord, int mapGenerationCount)
    {
        MapLocation source = new MapLocation(run.CurrentMapCoord, run.CurrentActIndex);
        MapVote vote = new MapVote
        {
            coord = targetCoord,
            mapGenerationCount = mapGenerationCount,
        };
        client.SendAction(new VoteForMapCoordAction(client.Player, source, vote));
        client.LastActionText = $"Map -> ({targetCoord.row},{targetCoord.col})";
        MapDoodleCoordinator.NotifyBotMapVote(party, run, seat, client, targetCoord);
    }

    private void AnnounceMapTieBreaker(AiPartyRun party, Player speaker, int seat, MapPoint chosen)
    {
        if (_mapTieBreakAnnounced) return;
        _mapTieBreakAnnounced = true;
        string roomLabel = MapDoodleCoordinator.FormatRoomType(chosen.PointType);
        string line = $"Tie-breaker! Going with the {roomLabel}.";
        List<MapPoint> lookahead = MapDoodleCoordinator.PlanLookaheadRoute(party.Run, speaker, speaker.NetId, chosen);
        string routeNote = lookahead.Count > 1 ? $" [route: {MapDoodleCoordinator.FormatRouteSummary(lookahead)}]" : "";
        Log.Info($"[MapTieBreak] Seat {seat} ({speaker.Character.Id.Entry}) -> {roomLabel} ({chosen.coord.row},{chosen.coord.col}){routeNote}");
        EmitActivity(party, seat, speaker.Character.Id.Entry, line);
        ShowAndBroadcastCallout(party, speaker, seat, line, 4800);
    }

    private RestMove? TryBuildDirectiveMendMove(RunState run, Player botPlayer, IReadOnlyList<RestSiteOption> opts)
    {
        int reqSeat = Directives.RequestedMendHumanSeat;
        if (reqSeat < 0 || reqSeat >= run.Players.Count) return null;
        for (int s = 0; s < run.Players.Count; s++)
        {
            if (ReferenceEquals(run.Players[s], botPlayer))
            {
                if (Directives.IsSeatOptedOut(s, DirectiveKind.MendMe)) return null;
                break;
            }
        }
        Player target = run.Players[reqSeat];
        if (!target.Creature.IsAlive || ReferenceEquals(target, botPlayer)) return null;
        for (int i = 0; i < opts.Count; i++)
        {
            if (opts[i].IsEnabled && opts[i] is MendRestSiteOption)
            {
                return new RestMove
                {
                    OptionIndex = i,
                    MendTarget = target,
                    Description = $"[AI] Mend -> Seat {reqSeat} ({target.Character.Id.Entry})",
                };
            }
        }
        return null;
    }

    private void DispatchRestMove(AiPartyRun party, AiVirtualClient client, int seat, IReadOnlyList<RestSiteOption> opts, RestMove mv)
    {
        if (mv.OptionIndex >= 0 && mv.OptionIndex < opts.Count)
        {
            if (mv.MendTarget != null)
            {
                Superlatives.RecordCampfireMend(party, party.Run, seat);
                party.PendingMendTarget[seat] = mv.MendTarget;
                int mendHumanSeat = -1;
                foreach (int hs in party.HumanSeats)
                {
                    if (hs >= 0 && hs < party.Run.Players.Count && ReferenceEquals(mv.MendTarget, party.Run.Players[hs]))
                    {
                        mendHumanSeat = hs;
                        break;
                    }
                }
                if (mendHumanSeat >= 0)
                {
                    string humanChar = Config.FormatCharTitle(mv.MendTarget.Character.Id.Entry);
                    int estHeal = Math.Max(1, (int)Math.Round(mv.MendTarget.Creature.MaxHp * 0.30));
                    int missingHp = Math.Max(0, mv.MendTarget.Creature.MaxHp - mv.MendTarget.Creature.CurrentHp);
                    int healedHp = missingHp > 0 ? Math.Min(estHeal, missingHp) : estHeal;
                    string seatPers = party.GetSeatPersonality(seat);
                    bool mendIsRoast = false;
                    string? banter = CanEmitForSeat(party, seat)
                        ? _banter.TryMendFlex(humanChar, healedHp, seatPers, out mendIsRoast)
                        : null;
                    if (!string.IsNullOrEmpty(banter))
                    {
                        EmitBanter(party, seat, banter, isRoast: mendIsRoast);
                    }
                    else
                    {
                        string targetLabel = party.HumanSeats.Count > 1 ? humanChar : "you";
                        ShowAndBroadcastCallout(party, client.Player, seat, $"Got your back — Mending {targetLabel}!", 4800,
                            meta: new BanterSpeechMeta { Trigger = "campfire_mend", Source = "template" });
                    }
                }
            }
            // Snapshot chosen option BEFORE client.Send(msg): Dig/Lift/Rest synchronously mutates opts!
            RestSiteOption chosenOpt = opts[mv.OptionIndex];
            RecordRestEpisode(party, party.Run, client.Player, seat, chosenOpt, mv.MendTarget);
            OptionIndexChosenMessage msg = new OptionIndexChosenMessage
            {
                type = OptionIndexType.RestSite,
                optionIndex = (uint)mv.OptionIndex,
                location = client.Location,
            };
            client.Send(msg);
            client.LastActionText = mv.Description;
            Log.Info($"Seat {seat} campfire -> {mv.Description}");
            TryEmitChemistryBubble(
                party,
                _chemistry.OnBotCampfireChoice(party, party.Run, seat, chosenOpt, mv.MendTarget, Time.GetTicksMsec()));
        }
        else
        {
            client.Send(new RestSiteSkippedMessage { Location = client.Location });
            client.LastActionText = "Skipped Campfire";
        }
    }

    private bool TryEvaluateBeat1Telegraph(
        AiPartyRun party,
        RunState run,
        CombatState cs,
        int seat,
        CombatMove move,
        out TelegraphDecision decision)
    {
        decision = default;
        if (seat < 0 || seat >= run.Players.Count) return false;
        Player player = run.Players[seat];
        int hp = player.Creature.CurrentHp;
        int maxHp = player.Creature.MaxHp;
        int incDmg = EstimateIncomingDamageToSeat(cs, player);

        bool isImpulse = false;
        float impulseMag = 0f;
        string summary = "";

        if (move.Kind == CombatMoveKind.UsePotion && move.Potion != null)
        {
            isImpulse = true;
            impulseMag = 0.65f;
            summary = move.Potion.Title.GetFormattedText();
        }
        else if (move.Kind == CombatMoveKind.PlayCard && move.Card != null)
        {
            bool isBlock = ArchetypeTilt.ScoreCardMatch(move.Card, "Block") > 0f;
            bool isAttack = move.Card.Type == CardType.Attack;
            bool lowHp = maxHp > 0 && hp * 100 <= maxHp * 45;
            if (isAttack && lowHp && incDmg >= Math.Max(8, hp / 2))
            {
                // Risky aggressive play under heavy incoming damage
                isImpulse = true;
                impulseMag = 0.75f;
                summary = move.Card.Title;
            }
            else if (isBlock && lowHp && incDmg >= 12)
            {
                isImpulse = true;
                impulseMag = 0.45f;
                summary = move.Card.Title;
            }
        }

        if (!isImpulse) return false;

        BotSoul soul = party.GetSeatSoul(seat);
        float tilt = (maxHp > 0 && hp * 100 <= maxHp * 35) ? 0.45f : 0f;
        TelegraphEvaluationInput input = new TelegraphEvaluationInput
        {
            Personality = soul.Personality,
            OceanTag = soul.Ocean,
            MoodTilt = tilt,
            IsImpulsePlay = true,
            ImpulseMagnitude = impulseMag,
            ActionSummary = summary,
            Hp = hp,
            MaxHp = maxHp,
        };
        decision = TelegraphPolicy.Evaluate(in input, _agencyRng);
        return decision.Kind != TelegraphDecisionKind.NormalPlay;
    }

    private void RecordCombatEpisode(
        AiPartyRun party,
        RunState run,
        CombatState cs,
        Player player,
        int seat,
        CombatMove move,
        bool wasSilentCrime)
    {
        int hp = player.Creature.CurrentHp;
        int maxHp = player.Creature.MaxHp;
        int incDmg = EstimateIncomingDamageToSeat(cs, player);
        bool lowHp = maxHp > 0 && hp * 100 <= maxHp * 45;
        BotSoul soul = party.GetSeatSoul(seat);
        string botName = party.GetSeatDisplayName(seat);

        string played;
        string skipped = "";
        ActionCauseCode cause = ActionCauseCode.OptimalPlay;

        PlayerCombatState? pcs = player.PlayerCombatState;
        IReadOnlyList<CardModel>? hand = pcs?.Hand?.Cards;

        if (move.Kind == CombatMoveKind.UsePotion && move.Potion != null)
        {
            string potTitle = move.Potion.Title.GetFormattedText();
            played = move.Target != null && !string.IsNullOrEmpty(move.Target.Name)
                ? $"{potTitle} ({move.Target.Name})"
                : potTitle;
            bool targetsAlly = move.Target != null && move.Target.IsPlayer && !ReferenceEquals(move.Target, player.Creature);
            cause = targetsAlly
                ? ActionCauseCode.TeamSynergy
                : (lowHp || incDmg >= Math.Max(10, hp / 2))
                    ? ActionCauseCode.SelfPreservation
                    : ActionCauseCode.HubrisSpike;
            skipped = "Save Potion";
        }
        else if (move.Kind == CombatMoveKind.PlayCard && move.Card != null)
        {
            string cardTitle = move.Card.Title;
            bool isBlock = ArchetypeTilt.ScoreCardMatch(move.Card, "Block") > 0f;
            bool isAttack = move.Card.Type == CardType.Attack;
            bool targetsAlly = move.Target != null && move.Target.IsPlayer && !ReferenceEquals(move.Target, player.Creature);

            played = move.Target != null && !move.Target.IsPlayer && !string.IsNullOrEmpty(move.Target.Name)
                ? $"{cardTitle} ({move.Target.Name})"
                : cardTitle;

            if (targetsAlly)
            {
                cause = ActionCauseCode.TeamSynergy;
            }
            else if (MatchesSeatQuirkCard(soul.Quirk, move.Card))
            {
                cause = ActionCauseCode.QuirkObsession;
            }
            else if (isBlock && (lowHp || incDmg >= Math.Max(10, hp / 3)))
            {
                cause = ActionCauseCode.SelfPreservation;
                skipped = FindAlternativeCardTitle(hand, move.Card, wantAttack: true);
            }
            else if (isAttack)
            {
                bool targetNearLethal = move.Target != null && !move.Target.IsPlayer && move.Target.CurrentHp <= 18;
                if (targetNearLethal)
                {
                    cause = ActionCauseCode.LethalChase;
                }
                else if (lowHp && incDmg >= Math.Max(10, hp / 2))
                {
                    cause = ActionCauseCode.HubrisSpike;
                    skipped = FindAlternativeCardTitle(hand, move.Card, wantAttack: false);
                }
                else if (string.Equals(soul.Personality, BotPersonality.Gremlin, StringComparison.OrdinalIgnoreCase) && incDmg > 0)
                {
                    cause = ActionCauseCode.HubrisSpike;
                    skipped = FindAlternativeCardTitle(hand, move.Card, wantAttack: false);
                }
            }
        }
        else
        {
            // EndTurn: only record if notable (still holding a potion under incoming damage or unspent energy)
            string? heldPot = FindFirstPotionTitle(player);
            int unspentEnergy = pcs?.Energy ?? 0;
            if (heldPot != null && incDmg >= Math.Max(10, hp / 3))
            {
                played = "End Turn";
                skipped = heldPot;
                cause = ActionCauseCode.PotionHoard;
            }
            else if (unspentEnergy > 0 && hand != null && hand.Count > 0)
            {
                played = "End Turn";
                skipped = hand[0].Title;
                cause = lowHp ? ActionCauseCode.SelfPreservation : ActionCauseCode.OptimalPlay;
            }
            else
            {
                return;
            }
        }

        ActionEpisodes.Record(new ActionEpisode
        {
            Act = Math.Max(1, run.CurrentActIndex + 1),
            Floor = Math.Max(1, run.TotalFloor + 1),
            Turn = Math.Max(1, cs.RoundNumber),
            SeatIndex = seat,
            BotName = botName,
            PlayedSummary = played,
            SkippedAlternative = skipped,
            CauseCode = cause,
            Hp = hp,
            MaxHp = maxHp,
            IncomingDmg = incDmg,
            DeltaPwinPp = 0f,
            WasSilentCrime = wasSilentCrime,
            TimestampMs = Time.GetTicksMsec(),
            Screen = "COMBAT",
        });
    }

    private void RecordRestEpisode(
        AiPartyRun party,
        RunState run,
        Player player,
        int seat,
        RestSiteOption chosenOpt,
        Player? mendTarget)
    {
        int hp = player.Creature.CurrentHp;
        int maxHp = player.Creature.MaxHp;
        string optId = chosenOpt.OptionId ?? "";
        string botName = party.GetSeatDisplayName(seat);

        string played;
        string skipped = "";
        ActionCauseCode cause = ActionCauseCode.OptimalPlay;

        if (mendTarget != null)
        {
            string targetName = Config.FormatCharTitle(mendTarget.Character?.Id.Entry);
            played = $"Mend ({targetName})";
            skipped = "Rest";
            cause = ActionCauseCode.TeamSynergy;
        }
        else if (optId.Contains("SMITH", StringComparison.OrdinalIgnoreCase))
        {
            played = "Smith";
            skipped = "Rest";
            cause = (maxHp > 0 && hp * 100 <= maxHp * 45) ? ActionCauseCode.HubrisSpike : ActionCauseCode.OptimalPlay;
        }
        else if (optId.Contains("HEAL", StringComparison.OrdinalIgnoreCase) || optId.Contains("REST", StringComparison.OrdinalIgnoreCase))
        {
            played = "Rest";
            skipped = "Smith";
            cause = (maxHp > 0 && hp * 100 <= maxHp * 60) ? ActionCauseCode.SelfPreservation : ActionCauseCode.OptimalPlay;
        }
        else
        {
            played = string.IsNullOrWhiteSpace(optId) ? "Campfire" : optId;
        }

        ActionEpisodes.Record(new ActionEpisode
        {
            Act = Math.Max(1, run.CurrentActIndex + 1),
            Floor = Math.Max(1, run.TotalFloor + 1),
            Turn = 0,
            SeatIndex = seat,
            BotName = botName,
            PlayedSummary = played,
            SkippedAlternative = skipped,
            CauseCode = cause,
            Hp = hp,
            MaxHp = maxHp,
            IncomingDmg = 0,
            DeltaPwinPp = 0f,
            WasSilentCrime = false,
            TimestampMs = Time.GetTicksMsec(),
            Screen = "REST",
        });
    }

    private static bool MatchesSeatQuirkCard(string? quirk, CardModel card)
    {
        if (string.IsNullOrWhiteSpace(quirk)) return false;
        string q = quirk.ToLowerInvariant();
        string title = (card.Title ?? "").ToLowerInvariant();
        if (q.Contains("claw", StringComparison.Ordinal) && title.Contains("claw", StringComparison.Ordinal)) return true;
        if (q.Contains("frost", StringComparison.Ordinal) && (title.Contains("frost", StringComparison.Ordinal) || title.Contains("glacier", StringComparison.Ordinal) || title.Contains("coolheaded", StringComparison.Ordinal))) return true;
        if (q.Contains("0-cost", StringComparison.Ordinal) && card.EnergyCost != null && card.EnergyCost.GetResolved() == 0) return true;
        return false;
    }

    private static string FindAlternativeCardTitle(IReadOnlyList<CardModel>? hand, CardModel playedCard, bool wantAttack)
    {
        if (hand == null) return "";
        for (int i = 0; i < hand.Count; i++)
        {
            CardModel c = hand[i];
            if (ReferenceEquals(c, playedCard)) continue;
            if (wantAttack && c.Type == CardType.Attack) return c.Title;
            if (!wantAttack && (ArchetypeTilt.ScoreCardMatch(c, "Block") > 0f || c.Type == CardType.Skill)) return c.Title;
        }
        return "";
    }

    private static string? FindFirstPotionTitle(Player player)
    {
        foreach (PotionModel? pot in player.PotionSlots)
        {
            if (pot != null) return pot.Title.GetFormattedText();
        }
        return null;
    }

    private static bool IsRewardEffectiveForBot(Reward r, Player player)
    {
        if (r is PotionReward)
        {
            return player.HasOpenPotionSlots;
        }
#if !STS2_V0111
        if (r is CardUpgradeReward)
        {
            return player.Deck.Cards.Any(c => c.IsUpgradable);
        }
#endif
        if (r is CardRemovalReward)
        {
            return player.Deck.Cards.Any(c => c.IsRemovable);
        }
        return r is GoldReward || r is RelicReward || r is CardReward || r is SpecialCardReward;
    }

    private static string DescribeReward(Reward r) => r switch
    {
        GoldReward g => $"Looted {g.Amount}g",
        RelicReward rr when rr.Relic != null => $"Relic: {rr.Relic.Title.GetFormattedText()}",
        PotionReward pr when pr.Potion != null => $"Potion: {pr.Potion.Title.GetFormattedText()}",
        CardReward => "Opening Card Reward",
        SpecialCardReward => "Looted Special Card",
        _ => "Looted Reward",
    };

    private static List<MapPoint> GetTravelablePoints(RunState run)
    {
        List<MapPoint> pts = new List<MapPoint>();
        if (run?.Map == null) return pts;
        MapPoint? cur = run.CurrentMapPoint;
        bool hasVisitedAny = run.VisitedMapCoords != null && run.VisitedMapCoords.Count > 0;
        if (run.Map.StartingMapPoint != null && (cur == null || !hasVisitedAny))
        {
            pts.Add(run.Map.StartingMapPoint);
            return pts;
        }
        if (cur == null)
        {
            foreach (MapPoint p in run.Map.GetAllMapPoints())
            {
                if (p.coord.row == 0) pts.Add(p);
            }
        }
        else if (cur.Children != null)
        {
            foreach (MapPoint c in cur.Children) pts.Add(c);
        }
        return pts;
    }
}
