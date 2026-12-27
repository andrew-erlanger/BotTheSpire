using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Platform;

namespace BotTheSpire.Net;

/// <summary>
/// In-process Host-type <see cref="INetGameService"/> adapted from MIT SpireHost's HeadlessHostNetService
/// for the real 3D Godot STS2 client. Zero sockets, zero Steam lobby — full real multiplayer rules.
/// </summary>
public sealed class LocalAiHostNetService : INetGameService
{
    private struct Handler
    {
        public object Original;
        public Action<INetMessage, ulong> Call;
    }

    private readonly Dictionary<Type, List<Handler>> _handlers = new Dictionary<Type, List<Handler>>();
    private readonly List<(INetMessage Message, ulong Sender)> _buffered = new List<(INetMessage, ulong)>();
    private bool _buffering;
    private bool _loading;

    public LocalAiHostNetService(ulong localNetId)
    {
        NetId = localNetId;
    }

    public ulong NetId { get; }
    public bool IsConnected => true;
    public bool IsGameLoading => _loading;
    public NetGameType Type => NetGameType.Host;
    public PlatformType Platform => PlatformType.None;

    public PeerVersionInfo LocalVersion { get; } = PeerVersionInfo.LocalDefault();

    public event Action<NetErrorInfo>? Disconnected
    {
        add { }
        remove { }
    }

    public event Action<INetMessage, ulong?>? Sent;
    public event Action? SyncPlayerDataBroadcast;

    public void SendMessage<T>(T message, ulong playerId) where T : INetMessage
    {
        Sent?.Invoke(message, playerId);
    }

    public void SendMessage<T>(T message) where T : INetMessage
    {
        if (typeof(T) == typeof(SyncPlayerDataMessage))
        {
            SyncPlayerDataBroadcast?.Invoke();
        }
        Sent?.Invoke(message, null);
    }

    public void RegisterMessageHandler<T>(MessageHandlerDelegate<T> handler) where T : INetMessage
    {
        if (typeof(T) == typeof(INetMessage))
        {
            throw new InvalidOperationException("RegisterMessageHandler requires a concrete INetMessage type.");
        }
        if (!_handlers.TryGetValue(typeof(T), out List<Handler>? list))
        {
            list = new List<Handler>(2);
            _handlers[typeof(T)] = list;
        }
        list.Add(new Handler { Original = handler, Call = (m, s) => handler((T)m, s) });
    }

    public void UnregisterMessageHandler<T>(MessageHandlerDelegate<T> handler) where T : INetMessage
    {
        if (typeof(T) == typeof(INetMessage)) return;
        if (_handlers.TryGetValue(typeof(T), out List<Handler>? list))
        {
            list.RemoveAll(h => (MessageHandlerDelegate<T>)h.Original == handler);
        }
    }

    public void Update() { }
    public void Disconnect(NetError reason, bool now = false) { }
    public ConnectionStats? GetStatsForPeer(ulong peerId) => null;
    public void SetGameLoading(bool isLoading) => _loading = isLoading;
    public string? GetRawLobbyIdentifier() => null;

    public void SetBufferMessages(bool bufferMessages)
    {
        if (_buffering == bufferMessages) return;
        _buffering = bufferMessages;
        if (bufferMessages) return;
        (INetMessage, ulong)[] pending = _buffered.ToArray();
        _buffered.Clear();
        foreach ((INetMessage message, ulong sender) in pending)
        {
            Deliver(message, sender);
        }
    }

    /// <summary>Inject a client -> host message from virtual AI peer <paramref name="senderId"/>.</summary>
    public void Receive<T>(T message, ulong senderId) where T : INetMessage
    {
        Deliver(message, senderId);
    }

    private void Deliver(INetMessage message, ulong senderId)
    {
        if (_buffering && message.ShouldBuffer)
        {
            _buffered.Add((message, senderId));
            return;
        }
        if (!_handlers.TryGetValue(message.GetType(), out List<Handler>? list) || list.Count == 0)
        {
            Log.Warn($"No handler registered for virtual-client message {message.GetType().Name} from {senderId}");
            return;
        }
        Handler[] snapshot = list.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                snapshot[i].Call(message, senderId);
            }
            catch (Exception e)
            {
                Log.Error($"Handler error for {message.GetType().Name} from peer {senderId}: {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
