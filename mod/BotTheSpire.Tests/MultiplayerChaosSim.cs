using System;
using System.Collections.Generic;

namespace BotTheSpire.Net;

public enum ChaosChannel
{
    Actions = 0,
    Choices = 1,
    Sync = 2,
    Lobby = 3,
}

public enum ChaosMessageKind
{
    PlayCard,
    RequestEndTurn,
    BeginChoicePrompt,
    CompleteLocalChoice,
    RemoteChoiceSync,
    ToggleBrb,
    PeerDisconnect,
}

public readonly record struct ChaosEnvelope(
    long DeliverAtTick,
    long SeqId,
    ChaosChannel Channel,
    ChaosMessageKind Kind,
    int Seat,
    uint ChoiceId,
    int OptionCount,
    int MinSelect,
    int MaxSelect,
    bool FlagValue);

public sealed class ChaosSimOptions
{
    public int PeerCount { get; init; } = 4;
    public int BotSeatMask { get; init; } = 0b1100; // seats 2 & 3 virtual bots by default
    public int MaxTicks { get; init; } = 400;
    public int MaxLatencyTicks { get; init; } = 12;
    public bool InjectCrossChannelReorder { get; init; } = true;
    public bool InjectDuplicateChoices { get; init; } = true;
    public bool InjectMidSelectBrbToggle { get; init; } = true;
    public bool InjectMidTurnDisconnect { get; init; } = true;
    public bool EnforceAfkChoiceSync { get; init; } = true;
    public bool EnforceDisconnectCleanup { get; init; } = true;
    public bool EnforceSingleClaimGuard { get; init; } = true;
}

public sealed class ChaosSimResult
{
    public int Seed { get; init; }
    public bool TurnCompleted { get; init; }
    public bool DeadlockDetected { get; init; }
    public int FinalTick { get; init; }
    public int OrphanedReservedChoiceIds { get; init; }
    public int DoubleSyncCount { get; init; }
    public int PendingWaitersRemaining { get; init; }
    public int DisconnectedPeerLeaks { get; init; }
    public int InvalidSelectionRanges { get; init; }
    public int ChoicesReserved { get; init; }
    public int ChoicesSynced { get; init; }
    public int DuplicateCompletionsSuppressed { get; init; }
    public int BrbToggles { get; init; }
    public int PeersDisconnected { get; init; }
    public int CardsPlayed { get; init; }
    public ulong TraceHash { get; init; }

    public bool AllInvariantsPassed =>
        TurnCompleted
        && !DeadlockDetected
        && OrphanedReservedChoiceIds == 0
        && DoubleSyncCount == 0
        && PendingWaitersRemaining == 0
        && DisconnectedPeerLeaks == 0
        && InvalidSelectionRanges == 0;
}

/// <summary>
/// Lean, deterministic discrete-event multiplayer protocol chaos simulator (zero Godot/MegaCrit deps).
/// Exercises <see cref="LocalAfkChoiceSyncHelper"/> together with STS2-style reserved choice IDs,
/// WaitForRemoteChoice barriers, EndTurn readiness barriers, BRB toggles mid-LocalCardSelect
/// (Photon Cut / Spoils Map scenario), duplicate completions, and mid-turn peer disconnects.
/// </summary>
public sealed class ChaosNetBroker
{
    private sealed class PeerState
    {
        public int Seat;
        public bool IsLocalHost;
        public bool IsBotPeer;
        public bool Connected = true;
        public bool ReadyForEnemyTurn;
        public uint NextChoiceId = 1;
        public int InFlightActions;
    }

    private sealed class ChoiceSlot
    {
        public int Seat;
        public uint ChoiceId;
        public bool IsLocalCardSelect;
        public bool TrackedForAfk;
        public int OptionCount;
        public int EffMin;
        public int EffMax;
        public int CompletionFlag;
        public bool SyncSent;
        public int SyncCount;
        public bool ClearedByDisconnect;
    }

    private readonly ChaosSimOptions _opts;
    private readonly int _seed;
    private readonly Random _rng;
    private readonly List<ChaosEnvelope> _queue = new List<ChaosEnvelope>(64);
    private readonly PeerState[] _peers;
    private readonly Dictionary<(int Seat, uint ChoiceId), ChoiceSlot> _choices = new Dictionary<(int, uint), ChoiceSlot>();
    private readonly HashSet<(int Seat, uint ChoiceId)> _pendingWaiters = new HashSet<(int, uint)>();

    private long _tick;
    private long _nextSeq;
    private bool _localAfk;
    private bool _turnCompleted;
    private int _doubleSyncCount;
    private int _invalidRanges;
    private int _choicesReserved;
    private int _choicesSynced;
    private int _duplicateSuppressed;
    private int _brbToggles;
    private int _peersDisconnected;
    private int _cardsPlayed;
    private ulong _traceHash = 14695981039346656037UL; // FNV-1a offset basis

    public ChaosNetBroker(int seed, ChaosSimOptions? options = null)
    {
        _seed = seed;
        _opts = options ?? new ChaosSimOptions();
        _rng = new Random(seed);
        int n = Math.Clamp(_opts.PeerCount, 2, 4);
        _peers = new PeerState[n];
        for (int i = 0; i < n; i++)
        {
            _peers[i] = new PeerState
            {
                Seat = i,
                IsLocalHost = i == 0,
                IsBotPeer = i > 0 && ((_opts.BotSeatMask & (1 << i)) != 0),
                Connected = true,
            };
        }
    }

    public static ChaosSimResult RunSeed(int seed, ChaosSimOptions? options = null)
    {
        var broker = new ChaosNetBroker(seed, options);
        broker.ScheduleChaosTurn();
        return broker.Drain();
    }

    private void Enqueue(ChaosChannel channel, ChaosMessageKind kind, int seat, uint choiceId = 0,
        int optionCount = 0, int minSelect = 0, int maxSelect = 0, bool flagValue = false, long extraDelay = 0)
    {
        int latency = _opts.InjectCrossChannelReorder
            ? 1 + _rng.Next(Math.Max(1, _opts.MaxLatencyTicks))
            : 1 + (int)channel;
        long deliverAt = _tick + latency + extraDelay;
        long seq = _nextSeq++;
        _queue.Add(new ChaosEnvelope(deliverAt, seq, channel, kind, seat, choiceId, optionCount, minSelect, maxSelect, flagValue));
    }

    private void ScheduleChaosTurn()
    {
        int n = _peers.Length;
        _localAfk = _rng.Next(2) == 1;

        // 1. Seed concurrent card plays from random seats across the Actions channel.
        int plays = 2 + _rng.Next(6);
        for (int i = 0; i < plays; i++)
        {
            int seat = _rng.Next(n);
            _peers[seat].InFlightActions++;
            Enqueue(ChaosChannel.Actions, ChaosMessageKind.PlayCard, seat);
        }

        // 2. Seed local host card-select prompts (Photon Cut / Spoils Map style) with optional edge bounds.
        bool forceLocalSelect = _opts.InjectMidSelectBrbToggle || _rng.Next(10) < 7;
        if (forceLocalSelect)
        {
            int optionCount = _rng.Next(6) == 0 ? 0 : 1 + _rng.Next(7);
            int minSelect = _rng.Next(5) == 0 ? -1 : _rng.Next(3);
            int maxSelect = _rng.Next(5) == 0 ? optionCount + 3 : minSelect + _rng.Next(3);
            Enqueue(ChaosChannel.Choices, ChaosMessageKind.BeginChoicePrompt, 0,
                optionCount: optionCount, minSelect: minSelect, maxSelect: maxSelect, extraDelay: 0);
        }

        // 3. Seed 0-2 remote peer card-select prompts.
        int remoteChoices = _rng.Next(3);
        for (int i = 0; i < remoteChoices; i++)
        {
            int rSeat = 1 + _rng.Next(n - 1);
            Enqueue(ChaosChannel.Choices, ChaosMessageKind.BeginChoicePrompt, rSeat,
                optionCount: 1 + _rng.Next(4), minSelect: 1, maxSelect: 1, extraDelay: _rng.Next(3));
        }

        // 4. BRB toggle(s) mid-turn / mid-LocalCardSelect.
        if (_opts.InjectMidSelectBrbToggle)
        {
            Enqueue(ChaosChannel.Lobby, ChaosMessageKind.ToggleBrb, 0, flagValue: !_localAfk, extraDelay: _rng.Next(4));
            if (_rng.Next(2) == 0)
            {
                Enqueue(ChaosChannel.Lobby, ChaosMessageKind.ToggleBrb, 0, flagValue: _localAfk, extraDelay: 3 + _rng.Next(6));
            }
        }

        // 5. Simultaneous EndTurn requests arriving out-of-order relative to Actions/Choices.
        for (int seat = 0; seat < n; seat++)
        {
            Enqueue(ChaosChannel.Sync, ChaosMessageKind.RequestEndTurn, seat, extraDelay: _rng.Next(5));
        }

        // 6. Optional mid-turn remote peer disconnect (never disconnects local host seat 0).
        if (_opts.InjectMidTurnDisconnect && n > 1 && _rng.Next(3) == 0)
        {
            int dropSeat = 1 + _rng.Next(n - 1);
            Enqueue(ChaosChannel.Lobby, ChaosMessageKind.PeerDisconnect, dropSeat, extraDelay: _rng.Next(8));
        }
    }

    private ChaosSimResult Drain()
    {
        while (_tick <= _opts.MaxTicks && !_turnCompleted)
        {
            if (_queue.Count > 0)
            {
                int bestIdx = 0;
                for (int i = 1; i < _queue.Count; i++)
                {
                    ChaosEnvelope a = _queue[i];
                    ChaosEnvelope b = _queue[bestIdx];
                    if (a.DeliverAtTick < b.DeliverAtTick || (a.DeliverAtTick == b.DeliverAtTick && a.SeqId < b.SeqId))
                    {
                        bestIdx = i;
                    }
                }
                ChaosEnvelope env = _queue[bestIdx];
                _queue.RemoveAt(bestIdx);
                _tick = Math.Max(_tick, env.DeliverAtTick);
                if (_tick > _opts.MaxTicks) break;
                Process(env);
                TryAdvanceEndTurnBarrier();
            }
            else
            {
                TryAdvanceEndTurnBarrier();
                break;
            }
        }

        int orphanedChoices = 0;
        foreach (ChoiceSlot slot in _choices.Values)
        {
            if (!slot.ClearedByDisconnect && !slot.SyncSent)
            {
                orphanedChoices++;
            }
        }

        int disconnectedLeaks = 0;
        foreach ((int seat, _) in _pendingWaiters)
        {
            if (!_peers[seat].Connected) disconnectedLeaks++;
        }

        return new ChaosSimResult
        {
            Seed = _seed,
            TurnCompleted = _turnCompleted,
            DeadlockDetected = !_turnCompleted,
            FinalTick = (int)Math.Min(_tick, _opts.MaxTicks),
            OrphanedReservedChoiceIds = orphanedChoices,
            DoubleSyncCount = _doubleSyncCount,
            PendingWaitersRemaining = _pendingWaiters.Count,
            DisconnectedPeerLeaks = disconnectedLeaks,
            InvalidSelectionRanges = _invalidRanges,
            ChoicesReserved = _choicesReserved,
            ChoicesSynced = _choicesSynced,
            DuplicateCompletionsSuppressed = _duplicateSuppressed,
            BrbToggles = _brbToggles,
            PeersDisconnected = _peersDisconnected,
            CardsPlayed = _cardsPlayed,
            TraceHash = _traceHash,
        };
    }

    private void Process(ChaosEnvelope env)
    {
        HashEvent(env);
        PeerState peer = _peers[env.Seat];

        switch (env.Kind)
        {
            case ChaosMessageKind.ToggleBrb:
            {
                _localAfk = env.FlagValue;
                _brbToggles++;
                return;
            }
            case ChaosMessageKind.PlayCard:
            {
                if (peer.InFlightActions > 0) peer.InFlightActions--;
                if (!peer.Connected) return;
                _cardsPlayed++;
                return;
            }
            case ChaosMessageKind.BeginChoicePrompt:
            {
                if (!peer.Connected) return;
                uint cid = peer.NextChoiceId++;
                _choicesReserved++;
                (int effMin, int effMax) = LocalAfkChoiceSyncHelper.ComputeSafeSelectionRange(
                    env.OptionCount, env.MinSelect, env.MaxSelect);
                int maxBound = Math.Max(0, env.OptionCount);
                if (effMin < 0 || effMax < effMin || effMax > maxBound)
                {
                    _invalidRanges++;
                }

                bool isLocal = peer.IsLocalHost;
                bool trackedAfk = LocalAfkChoiceSyncHelper.ShouldTrackReservedChoiceForAfk(_localAfk, isLocal);
                var slot = new ChoiceSlot
                {
                    Seat = peer.Seat,
                    ChoiceId = cid,
                    IsLocalCardSelect = isLocal,
                    TrackedForAfk = trackedAfk,
                    OptionCount = env.OptionCount,
                    EffMin = effMin,
                    EffMax = effMax,
                };
                _choices[(peer.Seat, cid)] = slot;
                _pendingWaiters.Add((peer.Seat, cid));

                if (isLocal)
                {
                    Enqueue(ChaosChannel.Choices, ChaosMessageKind.CompleteLocalChoice, peer.Seat, cid, extraDelay: 1);
                    if (_opts.InjectDuplicateChoices && _rng.Next(2) == 0)
                    {
                        Enqueue(ChaosChannel.Choices, ChaosMessageKind.CompleteLocalChoice, peer.Seat, cid, extraDelay: 2);
                    }
                }
                else
                {
                    Enqueue(ChaosChannel.Choices, ChaosMessageKind.RemoteChoiceSync, peer.Seat, cid, extraDelay: 1);
                    if (_opts.InjectDuplicateChoices && _rng.Next(2) == 0)
                    {
                        Enqueue(ChaosChannel.Choices, ChaosMessageKind.RemoteChoiceSync, peer.Seat, cid, extraDelay: 2);
                    }
                }
                return;
            }
            case ChaosMessageKind.CompleteLocalChoice:
            {
                if (!_choices.TryGetValue((peer.Seat, env.ChoiceId), out ChoiceSlot? slot)) return;
                if (slot.ClearedByDisconnect) return;

                if (_opts.EnforceSingleClaimGuard && !LocalAfkChoiceSyncHelper.TryClaimCompletion(ref slot.CompletionFlag))
                {
                    _duplicateSuppressed++;
                    return;
                }

                bool alreadySyncedSnapshot = _opts.EnforceSingleClaimGuard && slot.SyncSent;
                // In real STS2 multiplayer, ANY reserved local choice ID (whether AFK toggled ON/OFF
                // before, during, or after prompt creation) MUST sync to remote peers once.
                bool shouldSync = _opts.EnforceAfkChoiceSync
                    ? LocalAfkChoiceSyncHelper.ShouldSyncLocalAfkChoice(
                        hasReservedChoiceId: true,
                        alreadySynced: alreadySyncedSnapshot,
                        isMultiplayerNetService: true)
                    : !slot.TrackedForAfk && !alreadySyncedSnapshot; // pre-fix bug: AFK local select skipped SyncLocalChoice!

                if (shouldSync)
                {
                    EmitSync(slot);
                }
                return;
            }
            case ChaosMessageKind.RemoteChoiceSync:
            {
                if (!peer.Connected) return;
                if (!_choices.TryGetValue((peer.Seat, env.ChoiceId), out ChoiceSlot? slot)) return;
                if (slot.ClearedByDisconnect) return;

                if (_opts.EnforceSingleClaimGuard && !LocalAfkChoiceSyncHelper.TryClaimCompletion(ref slot.CompletionFlag))
                {
                    _duplicateSuppressed++;
                    return;
                }
                EmitSync(slot);
                return;
            }
            case ChaosMessageKind.RequestEndTurn:
            {
                if (!peer.Connected) return;
                peer.ReadyForEnemyTurn = true;
                return;
            }
            case ChaosMessageKind.PeerDisconnect:
            {
                if (peer.IsLocalHost || !peer.Connected) return;
                peer.Connected = false;
                peer.InFlightActions = 0;
                _peersDisconnected++;
                if (_opts.EnforceDisconnectCleanup)
                {
                    peer.ReadyForEnemyTurn = true;
                    foreach (ChoiceSlot slot in _choices.Values)
                    {
                        if (slot.Seat == peer.Seat && !slot.SyncSent)
                        {
                            slot.ClearedByDisconnect = true;
                            _pendingWaiters.Remove((slot.Seat, slot.ChoiceId));
                        }
                    }
                }
                return;
            }
        }
    }

    private void EmitSync(ChoiceSlot slot)
    {
        if (slot.SyncSent)
        {
            _doubleSyncCount++;
        }
        slot.SyncSent = true;
        slot.SyncCount++;
        _choicesSynced++;
        _pendingWaiters.Remove((slot.Seat, slot.ChoiceId));
    }

    private void TryAdvanceEndTurnBarrier()
    {
        if (_turnCompleted) return;
        if (_pendingWaiters.Count > 0) return;

        for (int i = 0; i < _peers.Length; i++)
        {
            PeerState p = _peers[i];
            if (p.InFlightActions > 0) return;
            if (_opts.EnforceDisconnectCleanup)
            {
                if (p.Connected && !p.ReadyForEnemyTurn) return;
            }
            else
            {
                // Pre-fix bug: disconnected peer keeps blocking the EndTurn readiness barrier forever.
                if (!p.ReadyForEnemyTurn) return;
            }
        }
        _turnCompleted = true;
    }

    private void HashEvent(ChaosEnvelope env)
    {
        unchecked
        {
            ulong h = _traceHash;
            h = (h ^ (ulong)env.DeliverAtTick) * 1099511628211UL;
            h = (h ^ (ulong)env.Kind) * 1099511628211UL;
            h = (h ^ (ulong)env.Seat) * 1099511628211UL;
            h = (h ^ env.ChoiceId) * 1099511628211UL;
            _traceHash = h;
        }
    }
}
