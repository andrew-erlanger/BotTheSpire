using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using BotTheSpire.Driver;

namespace BotTheSpire.Net;

/// <summary>
/// Lightweight side-channel protocol multiplexed onto STS2's existing Steam/ENet transport so
/// modded PC friends in a Hybrid Multiplayer run receive real-time AI intent speech bubbles,
/// activity toasts, and synced AI teammate display names — while vanilla friends without the
/// mod NEVER receive any custom packets.
///
/// Wire format: <c>[0xFE, 'B', 'T', 'S', ...utf8 JSON...]</c>
/// Intercepted in Harmony prefixes on <see cref="NetHostGameService.OnPacketReceived"/> and
/// <see cref="NetClientGameService.OnPacketReceived"/> before <see cref="NetMessageBus"/> ever sees it.
/// </summary>
public static class BubbleSyncProtocol
{
    private const byte Magic0 = 0xFE;
    private const byte Magic1 = (byte)'B';
    private const byte Magic2 = (byte)'T';
    private const byte Magic3 = (byte)'S';

    private static readonly object Gate = new object();
    private static readonly HashSet<ulong> _modPeers = new HashSet<ulong>();
    private static NetClientGameService? _activeClient;
    private static bool _installed;

    /// <summary>True when this game instance is connected to a remote host as a <see cref="NetClientGameService"/>.</summary>
    public static bool IsClientDisplayMode { get; private set; }

    /// <summary>Fired on modded clients when the host broadcasts a teammate speech bubble: (seat, character, text, isHold, holdDurationSec, isRoast).</summary>
    public static Action<int, string, string, bool, double, bool>? OnRemoteBubble;

    /// <summary>Fired on modded clients when the host clears an active hold/yield request (or on disconnect).</summary>
    public static Action? OnRemoteClearHold;

    /// <summary>Fired on modded clients when the host broadcasts an AI teammate activity toast: (seat, character, text).</summary>
    public static Action<int, string, string>? OnRemoteToast;

    /// <summary>Fired on the Host when a modded PC friend clicks "Go ahead ▶" on a hold/yield bubble.</summary>
    public static Action? OnRemoteSkipYieldRequested;

    /// <summary>Fired on the Host when a modded PC friend clicks a quick-talk tactical directive button: (cmd, fromSeat).</summary>
    public static Action<string, int>? OnRemoteDirective;

    /// <summary>Fired on modded clients when the Host syncs live tactical directive state: (stance, potions, focusName, hold, mendSeat).</summary>
    public static Action<int, int, string, bool, int>? OnRemoteDirectiveState;

    /// <summary>Fired on the Host when a modded PC friend finishes handshake so live state snapshots can be sent to that peer.</summary>
    public static Action<ulong>? OnModPeerConnected;

    /// <summary>Fired on the Host when a modded PC friend sends a Talk Back banter reaction ("nice" | "bro" | "thanks" | "panic" | "carry"): (senderPeerId, kind).</summary>
    public static event Action<ulong, string>? OnRemoteBanterReply;

    /// <summary>Whitelists and normalizes supported Talk Back / Spire Comms banter reaction kinds.</summary>
    public static string? NormalizeBanterKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return null;
        return kind.Trim().ToLowerInvariant() switch
        {
            "nice" => "nice",
            "bro" => "bro",
            "thanks" => "thanks",
            "panic" => "panic",
            "carry" => "carry",
            _ => null,
        };
    }

    /// <summary>Fired on modded clients when the Host broadcasts end-of-run Squad Superlatives awards.</summary>
    public static Action<SquadSuperlativesSummary>? OnRemoteSuperlatives;

    public static void Install(Harmony harmony)
    {
        if (_installed) return;
        _installed = true;

        PatchMethod(harmony, typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived),
            prefix: nameof(HostOnPacketReceivedPrefix));
        PatchMethod(harmony, typeof(NetHostGameService), nameof(NetHostGameService.OnPeerDisconnected),
            postfix: nameof(HostOnPeerDisconnectedPostfix));
        PatchMethod(harmony, typeof(NetHostGameService), nameof(NetHostGameService.OnDisconnected),
            postfix: nameof(HostOnDisconnectedPostfix));

        PatchMethod(harmony, typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived),
            prefix: nameof(ClientOnPacketReceivedPrefix));
        PatchMethod(harmony, typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded),
            postfix: nameof(ClientHandshakeSucceededPostfix));
        PatchMethod(harmony, typeof(NetClientGameService), nameof(NetClientGameService.OnDisconnectedFromHost),
            postfix: nameof(ClientOnDisconnectedFromHostPostfix));

        HybridHostBridge.BotNamesChanged += OnBotNamesChanged;
    }

    private static void OnBotNamesChanged(ulong _, string __)
    {
        BroadcastBotNames();
    }

    private static void PatchMethod(Harmony h, Type targetType, string methodName, string? prefix = null, string? postfix = null)
    {
        try
        {
            MethodInfo? m = AccessTools.Method(targetType, methodName);
            if (m == null)
            {
                Log.Warn($"[BubbleSync] Could not find {targetType.Name}.{methodName}");
                return;
            }
            HarmonyMethod? pre = prefix != null
                ? new HarmonyMethod(typeof(BubbleSyncProtocol).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static))
                : null;
            HarmonyMethod? post = postfix != null
                ? new HarmonyMethod(typeof(BubbleSyncProtocol).GetMethod(postfix, BindingFlags.NonPublic | BindingFlags.Static))
                : null;
            h.Patch(m, prefix: pre, postfix: post);
            Log.Info($"[BubbleSync] Patched {targetType.Name}.{methodName}");
        }
        catch (Exception e)
        {
            Log.Warn($"[BubbleSync] Failed to patch {targetType.Name}.{methodName}: {e.Message}");
        }
    }

    private static bool IsBtsPacket(byte[]? packetBytes) =>
        packetBytes != null
        && packetBytes.Length >= 5
        && packetBytes[0] == Magic0
        && packetBytes[1] == Magic1
        && packetBytes[2] == Magic2
        && packetBytes[3] == Magic3;

    private static byte[] EncodePacket(object payload)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] pkt = new byte[4 + json.Length];
        pkt[0] = Magic0;
        pkt[1] = Magic1;
        pkt[2] = Magic2;
        pkt[3] = Magic3;
        Buffer.BlockCopy(json, 0, pkt, 4, json.Length);
        return pkt;
    }

    private static bool HostOnPacketReceivedPrefix(
        NetHostGameService __instance,
        ulong senderId,
        byte[] packetBytes,
        NetTransferMode mode,
        int channel)
    {
        if (!IsBtsPacket(packetBytes)) return true;

        try
        {
            ReadOnlyMemory<byte> slice = new ReadOnlyMemory<byte>(packetBytes, 4, packetBytes.Length - 4);
            using JsonDocument doc = JsonDocument.Parse(slice);
            JsonElement root = doc.RootElement;
            string op = root.TryGetProperty("op", out JsonElement opEl)
                ? opEl.GetString() ?? ""
                : (root.TryGetProperty("t", out JsonElement typeEl) ? typeEl.GetString() ?? "" : "");

            switch (op)
            {
                case "hello":
                {
                    if (!HybridHostBridge.IsBotPeer(senderId))
                    {
                        lock (Gate)
                        {
                            _modPeers.Add(senderId);
                        }
                        int ver = root.TryGetProperty("v", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Number
                            ? vEl.GetInt32()
                            : 1;
                        Log.Info($"[BubbleSync] Modded peer {senderId} registered (v={ver}).");
                        BroadcastBotNamesInternal(__instance, onlyPeerId: senderId);
                        ulong peerCap = senderId;
                        Callable.From(() => OnModPeerConnected?.Invoke(peerCap)).CallDeferred();
                    }
                    break;
                }
                case "skip_yield":
                {
                    Log.Info($"[BubbleSync] Peer {senderId} requested skip_yield.");
                    Callable.From(() => OnRemoteSkipYieldRequested?.Invoke()).CallDeferred();
                    break;
                }
                case "directive":
                {
                    string cmd = root.TryGetProperty("cmd", out JsonElement cmdEl) ? cmdEl.GetString() ?? "" : "";
                    int seat = root.TryGetProperty("seat", out JsonElement seatEl) && seatEl.ValueKind == JsonValueKind.Number
                        ? seatEl.GetInt32()
                        : -1;
                    if (!string.IsNullOrEmpty(cmd))
                    {
                        ulong senderCap = senderId;
                        Log.Info($"[BubbleSync] Peer {senderId} sent directive '{cmd}' (seat={seat}).");
                        Callable.From(() =>
                        {
                            int resolvedSeat = seat;
                            if (resolvedSeat < 0 && AiPartyRun.Current != null)
                            {
                                var players = AiPartyRun.Current.Run.Players;
                                for (int i = 0; i < players.Count; i++)
                                {
                                    if (players[i].NetId == senderCap) { resolvedSeat = i; break; }
                                }
                            }
                            OnRemoteDirective?.Invoke(cmd, resolvedSeat);
                        }).CallDeferred();
                    }
                    break;
                }
                case "banter_reply":
                {
                    string rawKind = root.TryGetProperty("kind", out JsonElement kindEl) ? kindEl.GetString() ?? "" : "";
                    string? normKind = NormalizeBanterKind(rawKind);
                    if (normKind != null)
                    {
                        ulong senderCap = senderId;
                        string kindCap = normKind;
                        Log.Info($"[BubbleSync] Peer {senderId} sent banter_reply '{normKind}'.");
                        Callable.From(() => OnRemoteBanterReply?.Invoke(senderCap, kindCap)).CallDeferred();
                    }
                    break;
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[BubbleSync] Host packet parse error from peer {senderId}: {e.Message}");
        }

        return false;
    }

    private static void HostOnPeerDisconnectedPostfix(ulong peerId)
    {
        lock (Gate)
        {
            _modPeers.Remove(peerId);
        }
    }

    private static void HostOnDisconnectedPostfix()
    {
        lock (Gate)
        {
            _modPeers.Clear();
        }
    }

    private static bool ClientOnPacketReceivedPrefix(
        NetClientGameService __instance,
        ulong senderId,
        byte[] packetBytes,
        NetTransferMode mode,
        int channel)
    {
        if (!IsBtsPacket(packetBytes)) return true;

        try
        {
            ReadOnlyMemory<byte> slice = new ReadOnlyMemory<byte>(packetBytes, 4, packetBytes.Length - 4);
            using JsonDocument doc = JsonDocument.Parse(slice);
            JsonElement root = doc.RootElement;
            string op = root.TryGetProperty("op", out JsonElement opEl)
                ? opEl.GetString() ?? ""
                : (root.TryGetProperty("t", out JsonElement typeEl) ? typeEl.GetString() ?? "" : "");

            switch (op)
            {
                case "bot_names":
                {
                    if (BotNameSyncHelper.TryParseBotNamesRoot(root, out Dictionary<ulong, string> map))
                    {
                        HybridHostBridge.ApplyRemoteBotNames(map);
                    }
                    break;
                }
                case "bubble":
                {
                    int seat = root.TryGetProperty("seat", out JsonElement sEl) ? sEl.GetInt32() : 1;
                    string ch = root.TryGetProperty("character", out JsonElement cEl) ? cEl.GetString() ?? "" : "";
                    string text = root.TryGetProperty("text", out JsonElement tEl) ? tEl.GetString() ?? "" : "";
                    bool isHold = root.TryGetProperty("hold", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.True;
                    bool isRoast = root.TryGetProperty("roast", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.True;
                    double dur = root.TryGetProperty("dur", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number
                        ? dEl.GetDouble()
                        : (isHold ? 7.0 : (isRoast ? 6.8 : 4.5));
                    Callable.From(() => OnRemoteBubble?.Invoke(seat, ch, text, isHold, dur, isRoast)).CallDeferred();
                    break;
                }
                case "clear_hold":
                {
                    Callable.From(() => OnRemoteClearHold?.Invoke()).CallDeferred();
                    break;
                }
                case "toast":
                {
                    int seat = root.TryGetProperty("seat", out JsonElement sEl) ? sEl.GetInt32() : 1;
                    string ch = root.TryGetProperty("character", out JsonElement cEl) ? cEl.GetString() ?? "" : "";
                    string text = root.TryGetProperty("text", out JsonElement tEl) ? tEl.GetString() ?? "" : "";
                    Callable.From(() => OnRemoteToast?.Invoke(seat, ch, text)).CallDeferred();
                    break;
                }
                case "directive_state":
                {
                    int stance = root.TryGetProperty("stance", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Number
                        ? stEl.GetInt32()
                        : 0;
                    int potions = root.TryGetProperty("potions", out JsonElement poEl) && poEl.ValueKind == JsonValueKind.Number
                        ? poEl.GetInt32()
                        : 0;
                    string focus = root.TryGetProperty("focus", out JsonElement fEl) ? fEl.GetString() ?? "" : "";
                    bool hold = root.TryGetProperty("hold", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.True;
                    int mendSeat = root.TryGetProperty("mend_seat", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.Number
                        ? mEl.GetInt32()
                        : -1;
                    Callable.From(() => OnRemoteDirectiveState?.Invoke(stance, potions, focus, hold, mendSeat)).CallDeferred();
                    break;
                }
                case "superlatives":
                {
                    if (root.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object)
                    {
                        SquadSuperlativesSummary? summary = JsonSerializer.Deserialize<SquadSuperlativesSummary>(dataEl.GetRawText());
                        if (summary != null)
                        {
                            SquadSuperlativesSummary captured = summary;
                            Callable.From(() => OnRemoteSuperlatives?.Invoke(captured)).CallDeferred();
                        }
                    }
                    break;
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[BubbleSync] Client packet parse error: {e.Message}");
        }

        return false;
    }

    private static void ClientHandshakeSucceededPostfix(
        NetClientGameService __instance,
        ulong peerId,
        PeerVersionInfo versionInfo)
    {
        try
        {
            _activeClient = __instance;
            IsClientDisplayMode = true;
            byte[] pkt = EncodePacket(new { op = "hello", v = 1 });
            __instance.NetClient?.SendMessageToHost(
                pkt,
                pkt.Length,
                NetTransferMode.Reliable,
                NetTransferMode.Reliable.ToChannelId());
            Log.Info($"[BubbleSync] Connected to host {peerId} in Client Display Mode; sent hello.");
        }
        catch (Exception e)
        {
            Log.Warn($"[BubbleSync] Failed to send hello to host: {e.Message}");
        }
    }

    private static void ClientOnDisconnectedFromHostPostfix()
    {
        _activeClient = null;
        IsClientDisplayMode = false;
        HybridHostBridge.ClearRemoteBotNames();
        Callable.From(() =>
        {
            OnRemoteClearHold?.Invoke();
            OnRemoteDirectiveState?.Invoke(0, 0, "", false, -1);
        }).CallDeferred();
        Log.Info("[BubbleSync] Disconnected from host; exited Client Display Mode.");
    }

    /// <summary>Broadcasts an AI speech bubble from the Host to all modded human peers.</summary>
    public static void BroadcastBubble(int seat, string character, string text, bool isHold, double holdDurationSec, bool isRoast = false)
    {
        if (string.IsNullOrEmpty(text)) return;
        byte[] pkt = isRoast
            ? EncodePacket(new
            {
                op = "bubble",
                seat,
                character,
                text,
                hold = isHold,
                dur = holdDurationSec,
                roast = true,
            })
            : EncodePacket(new
            {
                op = "bubble",
                seat,
                character,
                text,
                hold = isHold,
                dur = holdDurationSec,
            });
        SendToModPeers(hostOverride: null, pkt, onlyPeerId: null);
    }

    /// <summary>Broadcasts a hold-clear signal from the Host to all modded human peers.</summary>
    public static void BroadcastClearHold()
    {
        byte[] pkt = EncodePacket(new { op = "clear_hold" });
        SendToModPeers(hostOverride: null, pkt, onlyPeerId: null);
    }

    /// <summary>Broadcasts an AI teammate activity toast from the Host to all modded human peers.</summary>
    public static void BroadcastToast(int seat, string character, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        byte[] pkt = EncodePacket(new
        {
            op = "toast",
            seat,
            character,
            text,
        });
        SendToModPeers(hostOverride: null, pkt, onlyPeerId: null);
    }

    /// <summary>Sends the current bot peerId -> display name snapshot to modded peer(s).</summary>
    public static void BroadcastBotNames(ulong? onlyPeerId = null)
    {
        BroadcastBotNamesInternal(hostOverride: null, onlyPeerId);
    }

    private static void BroadcastBotNamesInternal(NetHostGameService? hostOverride, ulong? onlyPeerId)
    {
        IReadOnlyDictionary<ulong, string> snap = HybridHostBridge.GetBotNamesSnapshot();
        byte[] json = System.Text.Encoding.UTF8.GetBytes(BotNameSyncHelper.EncodeBotNamesJson(snap));
        byte[] pkt = new byte[4 + json.Length];
        pkt[0] = Magic0;
        pkt[1] = Magic1;
        pkt[2] = Magic2;
        pkt[3] = Magic3;
        Buffer.BlockCopy(json, 0, pkt, 4, json.Length);
        SendToModPeers(hostOverride, pkt, onlyPeerId);
    }

    /// <summary>Broadcasts live tactical directive state from the Host to modded peer(s).</summary>
    public static void BroadcastDirectiveState(
        int stance,
        int potions,
        string focusName,
        bool hold,
        int mendSeat = -1,
        ulong? onlyPeerId = null)
    {
        byte[] pkt = EncodePacket(new
        {
            op = "directive_state",
            stance,
            potions,
            focus = focusName ?? "",
            hold,
            mend_seat = mendSeat,
        });
        SendToModPeers(hostOverride: null, pkt, onlyPeerId);
    }

    /// <summary>Broadcasts end-of-run Squad Superlatives awards from the Host to all modded human peers.</summary>
    public static void BroadcastSuperlatives(SquadSuperlativesSummary summary)
    {
        if (summary == null) return;
        byte[] pkt = EncodePacket(new
        {
            op = "superlatives",
            data = summary,
        });
        SendToModPeers(hostOverride: null, pkt, onlyPeerId: null);
    }

    /// <summary>Sends a quick-talk tactical directive from a modded Client to the Host.</summary>
    public static void SendDirectiveToHost(string cmd, int localSeat)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return;
        NetClientGameService? client = _activeClient;
        if (client == null || !client.IsConnected || client.NetClient == null) return;
        try
        {
            byte[] pkt = EncodePacket(new
            {
                op = "directive",
                cmd,
                seat = localSeat,
            });
            client.NetClient.SendMessageToHost(
                pkt,
                pkt.Length,
                NetTransferMode.Reliable,
                NetTransferMode.Reliable.ToChannelId());
        }
        catch (Exception e)
        {
            Log.Warn($"[BubbleSync] SendDirectiveToHost({cmd}) failed: {e.Message}");
        }
    }

    /// <summary>Sends a 1-click Talk Back / Spire Comms banter reaction ("nice" | "bro" | "thanks" | "panic" | "carry") from a modded Client to the Host.</summary>
    public static void SendBanterReplyToHost(string kind)
    {
        string? norm = NormalizeBanterKind(kind);
        if (norm == null) return;

        NetClientGameService? client = _activeClient;
        if (client == null || !client.IsConnected || client.NetClient == null) return;
        try
        {
            byte[] pkt = EncodePacket(new
            {
                t = "banter_reply",
                op = "banter_reply",
                kind = norm,
            });
            client.NetClient.SendMessageToHost(
                pkt,
                pkt.Length,
                NetTransferMode.Reliable,
                NetTransferMode.Reliable.ToChannelId());
        }
        catch (Exception e)
        {
            Log.Warn($"[BubbleSync] SendBanterReplyToHost({norm}) failed: {e.Message}");
        }
    }

    /// <summary>Sends a skip-yield signal from a modded Client to the Host when the friend clicks "Go ahead ▶".</summary>
    public static void SendSkipYieldToHost()
    {
        NetClientGameService? client = _activeClient;
        if (client == null || !client.IsConnected || client.NetClient == null) return;
        try
        {
            byte[] pkt = EncodePacket(new { op = "skip_yield" });
            client.NetClient.SendMessageToHost(
                pkt,
                pkt.Length,
                NetTransferMode.Reliable,
                NetTransferMode.Reliable.ToChannelId());
        }
        catch (Exception e)
        {
            Log.Warn($"[BubbleSync] SendSkipYieldToHost failed: {e.Message}");
        }
    }

    private static void SendToModPeers(NetHostGameService? hostOverride, byte[] pkt, ulong? onlyPeerId)
    {
        NetHostGameService? host = hostOverride ?? HybridHostBridge.ActiveHostService;
        if (host == null || !host.IsConnected || host.NetHost == null) return;

        List<ulong>? targets = null;
        lock (Gate)
        {
            if (_modPeers.Count == 0) return;
            if (onlyPeerId.HasValue)
            {
                if (_modPeers.Contains(onlyPeerId.Value) && !HybridHostBridge.IsBotPeer(onlyPeerId.Value))
                {
                    targets = new List<ulong>(1) { onlyPeerId.Value };
                }
            }
            else
            {
                targets = new List<ulong>(_modPeers.Count);
                foreach (ulong peerId in _modPeers)
                {
                    if (!HybridHostBridge.IsBotPeer(peerId))
                    {
                        targets.Add(peerId);
                    }
                }
            }
        }

        if (targets == null || targets.Count == 0) return;
        int channel = NetTransferMode.Reliable.ToChannelId();
        foreach (ulong peerId in targets)
        {
            try
            {
                host.NetHost.SendMessageToClient(peerId, pkt, pkt.Length, NetTransferMode.Reliable, channel);
            }
            catch (Exception e)
            {
                Log.Warn($"[BubbleSync] SendToModPeers failed for peer {peerId}: {e.Message}");
            }
        }
    }
}
