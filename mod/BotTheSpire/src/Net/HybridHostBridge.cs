using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using BotTheSpire.Brain;
using BotTheSpire.Driver;
using BotTheSpire.Ui;

namespace BotTheSpire.Net;

/// <summary>
/// Bridges local virtual AI bot peers (NetIDs 9001..9003) into STS2's native multiplayer
/// <see cref="NetHostGameService"/> (SteamHost &amp; ENetHost) so 1-3 humans and 1-3 AI bots
/// can co-op seamlessly inside native Start/Load lobbies and active runs.
/// </summary>
public static partial class HybridHostBridge
{
    public const ulong BotNetIdMin = 9001UL;
    public const ulong BotNetIdMax = 9003UL;

    public static bool IsBotPeer(ulong peerId) => BotNameSyncHelper.IsBotPeer(peerId);

    public static int BotSlotIndex(ulong botPeerId) => BotNameSyncHelper.BotSlotIndex(botPeerId);

    public static NetHostGameService? ActiveHostService { get; internal set; }

#if !WORKSHOP_BUILD
    /// <summary>UDP port bound by the active ENet host launched via DevApi (null when Steam/Solo/stopped).</summary>
    public static int? ActiveENetPort { get; internal set; }

    private static readonly object _roundTripLock = new object();
    private static PacketWriter? _roundTripWriter;
    private static PacketReader? _roundTripReader;
    private static long _wireRoundTripErrors;

    /// <summary>Total bot-injected <see cref="INetMessage"/> wire round-trip failures observed this process.</summary>
    public static long WireRoundTripErrors => System.Threading.Interlocked.Read(ref _wireRoundTripErrors);
#endif

    public static event Action? SyncPlayerDataBroadcast;

    /// <summary>Notifies BubbleSyncProtocol to broadcast updated bot display names to mod clients.</summary>
    public static event Action<ulong, string>? BotNamesChanged;

    private static readonly object _namesLock = new object();
    private static readonly Dictionary<ulong, string> _botNames = new Dictionary<ulong, string>();
    private static readonly string?[] _pendingSoloLaunchNames = new string?[3];
    private static readonly object _archetypesLock = new object();
    private static readonly Dictionary<ulong, string> _botArchetypes = new Dictionary<ulong, string>();
    private static readonly object _personalitiesLock = new object();
    private static readonly Dictionary<ulong, string> _botPersonalities = new Dictionary<ulong, string>();
    private static readonly object _soulsLock = new object();
    private static readonly Dictionary<ulong, string> _botQuirks = new Dictionary<ulong, string>();
    private static readonly Dictionary<ulong, string> _botOceans = new Dictionary<ulong, string>();
    private static bool _installed;

    public static void SetBotArchetype(ulong botPeerId, string? archetype)
    {
        if (!IsBotPeer(botPeerId)) return;
        string clean = string.IsNullOrWhiteSpace(archetype) ? ArchetypeTilt.Auto : archetype.Trim();
        lock (_archetypesLock)
        {
            _botArchetypes[botPeerId] = clean;
        }
    }

    public static string GetBotArchetype(ulong botPeerId)
    {
        lock (_archetypesLock)
        {
            if (_botArchetypes.TryGetValue(botPeerId, out string? arch) && !string.IsNullOrWhiteSpace(arch))
            {
                return arch;
            }
        }
        return ArchetypeTilt.Auto;
    }

    internal static void RemoveBotArchetype(ulong botPeerId)
    {
        lock (_archetypesLock)
        {
            _botArchetypes.Remove(botPeerId);
        }
    }

    public static void SetBotPersonality(ulong botPeerId, string? personality)
    {
        if (!IsBotPeer(botPeerId)) return;
        string clean = BotPersonality.Normalize(personality);
        lock (_personalitiesLock)
        {
            _botPersonalities[botPeerId] = clean;
        }
    }

    public static string GetBotPersonality(ulong botPeerId)
    {
        lock (_personalitiesLock)
        {
            if (_botPersonalities.TryGetValue(botPeerId, out string? pers) && !string.IsNullOrWhiteSpace(pers))
            {
                return BotPersonality.Normalize(pers);
            }
        }
        int slotIdx = BotSlotIndex(botPeerId);
        string[]? configured = Entry.Config?.AiPersonalities;
        if (configured != null && slotIdx >= 0 && slotIdx < configured.Length)
        {
            return BotPersonality.Normalize(configured[slotIdx]);
        }
        return BotPersonality.Balanced;
    }

    public static void EnsureBotPersonalityForSlot(ulong botPeerId)
    {
        if (!IsBotPeer(botPeerId)) return;
        lock (_personalitiesLock)
        {
            if (_botPersonalities.TryGetValue(botPeerId, out string? existing) && !string.IsNullOrWhiteSpace(existing))
            {
                return;
            }
            int slotIdx = BotSlotIndex(botPeerId);
            string[]? configured = Entry.Config?.AiPersonalities;
            string raw = (configured != null && slotIdx >= 0 && slotIdx < configured.Length)
                ? configured[slotIdx]
                : BotPersonality.Balanced;
            _botPersonalities[botPeerId] = BotPersonality.Normalize(raw);
        }
    }

    internal static void RemoveBotPersonality(ulong botPeerId)
    {
        lock (_personalitiesLock)
        {
            _botPersonalities.Remove(botPeerId);
        }
    }

    public static void SetBotQuirk(ulong botPeerId, string? quirk)
    {
        if (!IsBotPeer(botPeerId)) return;
        string clean = BotSoul.SanitizeQuirk(quirk);
        if (string.IsNullOrEmpty(clean))
        {
            clean = BotSoul.PickDeterministicQuirk(Math.Max(0, BotSlotIndex(botPeerId)));
        }
        lock (_soulsLock)
        {
            _botQuirks[botPeerId] = clean;
        }
    }

    public static string GetBotQuirk(ulong botPeerId)
    {
        lock (_soulsLock)
        {
            if (_botQuirks.TryGetValue(botPeerId, out string? q) && !string.IsNullOrWhiteSpace(q))
            {
                return q;
            }
        }
        int slotIdx = BotSlotIndex(botPeerId);
        if (slotIdx >= 0 && Entry.Config != null)
        {
            return Entry.Config.GetSeatQuirk(slotIdx);
        }
        return BotSoul.PickDeterministicQuirk(Math.Max(0, slotIdx));
    }

    public static string RerollBotQuirk(ulong botPeerId)
    {
        string current = GetBotQuirk(botPeerId);
        List<string> used;
        lock (_soulsLock)
        {
            used = new List<string>(_botQuirks.Values);
        }
        string next = BotSoul.PickRandomQuirk(Random.Shared, excludeQuirk: current, avoidQuirks: used);
        if (IsBotPeer(botPeerId))
        {
            lock (_soulsLock)
            {
                _botQuirks[botPeerId] = next;
            }
        }
        return next;
    }

    public static void SetBotOcean(ulong botPeerId, string? ocean, string? fallbackPersonality = null)
    {
        if (!IsBotPeer(botPeerId)) return;
        string pers = !string.IsNullOrWhiteSpace(fallbackPersonality) ? fallbackPersonality : GetBotPersonality(botPeerId);
        string clean = BotSoul.NormalizeOcean(ocean, pers);
        lock (_soulsLock)
        {
            _botOceans[botPeerId] = clean;
        }
    }

    public static string GetBotOcean(ulong botPeerId)
    {
        string pers = GetBotPersonality(botPeerId);
        lock (_soulsLock)
        {
            if (_botOceans.TryGetValue(botPeerId, out string? o) && !string.IsNullOrWhiteSpace(o))
            {
                return BotSoul.NormalizeOcean(o, pers);
            }
        }
        int slotIdx = BotSlotIndex(botPeerId);
        if (slotIdx >= 0 && Entry.Config != null)
        {
            return Entry.Config.GetSeatOcean(slotIdx, pers);
        }
        return BotSoul.CanonicalOceanForPersonality(pers);
    }

    internal static void RemoveBotSoul(ulong botPeerId)
    {
        lock (_soulsLock)
        {
            _botQuirks.Remove(botPeerId);
            _botOceans.Remove(botPeerId);
        }
    }

    public static IReadOnlyDictionary<ulong, string> GetBotNamesSnapshot()
    {
        lock (_namesLock)
        {
            return new Dictionary<ulong, string>(_botNames);
        }
    }

    private static List<string> CollectUsedNamesLocked(ulong? excludePeerId = null)
    {
        List<string> used = new List<string>(_botNames.Count);
        foreach (KeyValuePair<ulong, string> kv in _botNames)
        {
            if (excludePeerId.HasValue && kv.Key == excludePeerId.Value) continue;
            if (!string.IsNullOrWhiteSpace(kv.Value))
            {
                used.Add(kv.Value);
            }
        }
        return used;
    }

    private static void NotifyBotNameChanged(ulong botPeerId, string finalName)
    {
        if (IsBotPeer(botPeerId))
        {
            try
            {
                BotNamesChanged?.Invoke(botPeerId, finalName);
            }
            catch (Exception e)
            {
                Log.Warn($"[HybridHostBridge] BotNamesChanged listener error: {e.Message}");
            }
            TryRefreshLiveNameplatesDeferred(botPeerId, finalName);
        }
    }

    /// <summary>
    /// Sets a custom display name for a bot peer (sanitized; if empty, picks a fresh random
    /// unused name from <see cref="BotNameGenerator"/>) and syncs it to modded clients.
    /// </summary>
    public static string SetBotCustomName(ulong botPeerId, string? rawName)
    {
        string finalName = BotNameGenerator.Sanitize(rawName);
        lock (_namesLock)
        {
            if (string.IsNullOrEmpty(finalName))
            {
                finalName = BotNameGenerator.PickRandom(CollectUsedNamesLocked(excludePeerId: botPeerId));
            }
            _botNames[botPeerId] = finalName;
        }
        NotifyBotNameChanged(botPeerId, finalName);
        return finalName;
    }

    /// <summary>
    /// Picks a fresh unused random name from <see cref="BotNameGenerator"/> (different from
    /// every current bot name, including this bot's previous name) and syncs it to modded clients.
    /// </summary>
    public static string RerollBotName(ulong botPeerId)
    {
        string nextName;
        lock (_namesLock)
        {
            nextName = BotNameGenerator.PickRandom(CollectUsedNamesLocked(excludePeerId: null));
            _botNames[botPeerId] = nextName;
        }
        NotifyBotNameChanged(botPeerId, nextName);
        return nextName;
    }

    /// <summary>
    /// Stores the display names shown on staged solo bot cards right before launching
    /// via <see cref="AiPartyRun.LaunchNewRunAsync"/> so rolled/auto-generated names
    /// in STS2's Singleplayer Character Select carry over verbatim into the run.
    /// </summary>
    internal static void SetPendingSoloLaunchNames(IReadOnlyList<string?> names)
    {
        lock (_namesLock)
        {
            for (int i = 0; i < _pendingSoloLaunchNames.Length; i++)
            {
                string? raw = i < names.Count ? names[i] : null;
                string clean = BotNameGenerator.Sanitize(raw);
                _pendingSoloLaunchNames[i] = string.IsNullOrEmpty(clean) ? null : clean;
            }
        }
    }

    internal static void ClearPendingSoloLaunchNames()
    {
        lock (_namesLock)
        {
            for (int i = 0; i < _pendingSoloLaunchNames.Length; i++)
            {
                _pendingSoloLaunchNames[i] = null;
            }
        }
    }

    /// <summary>
    /// Assigns a bot's display name from <see cref="Config.AiNames"/> at <paramref name="slotIdx"/>
    /// if configured, otherwise consumes any staged solo lobby display name or picks an unused
    /// random gamer tag from <see cref="BotNameGenerator"/>.
    /// When <paramref name="preserveExisting"/> is true, keeps any non-empty name already stored.
    /// </summary>
    public static string AssignBotNameForSlot(ulong botPeerId, int slotIdx, bool preserveExisting = false, Config? cfgOverride = null)
    {
        string finalName;
        bool changed = false;
        lock (_namesLock)
        {
            if (preserveExisting && _botNames.TryGetValue(botPeerId, out string? existing) && !string.IsNullOrEmpty(existing))
            {
                return existing;
            }

            Config? cfg = cfgOverride ?? Entry.Config;
            string configured = (cfg?.AiNames != null && slotIdx >= 0 && slotIdx < cfg.AiNames.Length)
                ? BotNameGenerator.Sanitize(cfg.AiNames[slotIdx])
                : "";

            string stagedSolo = "";
            if (!IsBotPeer(botPeerId) && slotIdx >= 0 && slotIdx < _pendingSoloLaunchNames.Length)
            {
                stagedSolo = _pendingSoloLaunchNames[slotIdx] ?? "";
                _pendingSoloLaunchNames[slotIdx] = null;
            }

            finalName = !string.IsNullOrEmpty(configured)
                ? configured
                : (!string.IsNullOrEmpty(stagedSolo)
                    ? stagedSolo
                    : BotNameGenerator.PickRandom(CollectUsedNamesLocked(excludePeerId: botPeerId)));
            _botNames[botPeerId] = finalName;
            changed = true;
        }
        if (changed)
        {
            NotifyBotNameChanged(botPeerId, finalName);
        }
        return finalName;
    }

    internal static void ClearSoloBotNames()
    {
        lock (_namesLock)
        {
            List<ulong>? toRemove = null;
            foreach (ulong key in _botNames.Keys)
            {
                if (!IsBotPeer(key))
                {
                    toRemove ??= new List<ulong>(3);
                    toRemove.Add(key);
                }
            }
            if (toRemove != null)
            {
                foreach (ulong key in toRemove)
                {
                    _botNames.Remove(key);
                }
            }
        }
    }

    internal static void RemoveBotLabel(ulong botPeerId)
    {
        lock (_namesLock)
        {
            _botNames.Remove(botPeerId);
        }
    }

    public static bool TryGetBotDisplayName(ulong peerId, out string name)
    {
        lock (_namesLock)
        {
            if (_botNames.TryGetValue(peerId, out string? label) && !string.IsNullOrEmpty(label))
            {
                name = label;
                return true;
            }
        }
        name = "";
        return false;
    }

    public static string GetBotDisplayName(ulong botPeerId)
    {
        if (TryGetBotDisplayName(botPeerId, out string label))
        {
            return label;
        }
        ulong idx = botPeerId >= BotNetIdMin && botPeerId <= BotNetIdMax
            ? (botPeerId - BotNetIdMin + 1UL)
            : (botPeerId > 1000UL && botPeerId <= 1010UL ? botPeerId - 1000UL : botPeerId);
        return $"Bot {idx}";
    }

    /// <summary>
    /// Clears cached remote virtual-bot names when a modded client disconnects from a host
    /// so stale names from a previous lobby never flash on a subsequent join.
    /// </summary>
    internal static void ClearRemoteBotNames()
    {
        lock (_namesLock)
        {
            List<ulong>? toRemove = null;
            foreach (ulong key in _botNames.Keys)
            {
                if (IsBotPeer(key))
                {
                    toRemove ??= new List<ulong>(3);
                    toRemove.Add(key);
                }
            }
            if (toRemove != null)
            {
                foreach (ulong key in toRemove)
                {
                    _botNames.Remove(key);
                }
            }
        }
    }

    /// <summary>
    /// Called on the Client side by BubbleSyncProtocol so <see cref="PlatformUtil.GetPlayerNameRaw"/>
    /// renders synced AI bot names on remote friends' PCs as well.
    /// </summary>
    public static void ApplyRemoteBotNames(IDictionary<ulong, string> names)
    {
        if (names == null) return;
        List<(ulong id, string name)> updated = new List<(ulong, string)>();
        lock (_namesLock)
        {
            foreach (KeyValuePair<ulong, string> kv in names)
            {
                if (!IsBotPeer(kv.Key)) continue;
                string clean = BotNameGenerator.Sanitize(kv.Value);
                if (!string.IsNullOrEmpty(clean))
                {
                    _botNames[kv.Key] = clean;
                    updated.Add((kv.Key, clean));
                }
            }
        }
        if (updated.Count > 0)
        {
            Log.Info($"[HybridHostBridge] Applied {updated.Count} synced remote bot name(s): {string.Join(", ", updated.Select(u => $"{u.id}={u.name}"))}");
        }
        foreach ((ulong id, string name) in updated)
        {
            TryRefreshLiveNameplatesDeferred(id, name);
        }
    }

    private static void TryRefreshLiveNameplatesDeferred(ulong botPeerId, string displayName)
    {
        try
        {
            Callable.From(() => TryRefreshLiveNameplatesOnMainThread(botPeerId, displayName)).CallDeferred();
        }
        catch { }
    }

    private static void TryRefreshLiveNameplatesOnMainThread(ulong botPeerId, string displayName)
    {
        try
        {
            // 1. Lobby screens (NCharacterSelectScreen / NCustomRunScreen / NDreadScreen / NMultiplayerLoadGameScreen)
            //    Note: NRemoteLobbyPlayerContainer and NRemoteLoadLobbyPlayerContainer nest player nodes inside `_container`!
            object? screen = NGame.Instance?.MainMenu?.SubmenuStack?.Peek();
            if (screen != null)
            {
                FieldInfo? containerField = AccessTools.Field(screen.GetType(), "_remotePlayerContainer");
                if (containerField?.GetValue(screen) is Node lobbyContainer && GodotObject.IsInstanceValid(lobbyContainer))
                {
                    RefreshNameplatesRecursive(lobbyContainer, botPeerId, displayName, depth: 0);
                }
            }

            // 2. Active in-run left-sidebar teammate portraits (NMultiplayerPlayerStateContainer -> NMultiplayerPlayerState)
            Node? mpContainer = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
            if (mpContainer != null && GodotObject.IsInstanceValid(mpContainer))
            {
                RefreshNameplatesRecursive(mpContainer, botPeerId, displayName, depth: 0);
            }
        }
        catch { }
    }

    private static void RefreshNameplatesRecursive(Node node, ulong botPeerId, string displayName, int depth)
    {
        if (depth > 4 || !GodotObject.IsInstanceValid(node)) return;

        ulong? resolvedPeerId = TryResolveNodePeerId(node);
        if (BotNameSyncHelper.ShouldRefreshNameplate(resolvedPeerId, botPeerId))
        {
            ApplyNameplateLabelText(node, displayName);
        }

        // Explicitly inspect STS2's private `_container` child slot if present on wrapper containers
        FieldInfo? innerField = AccessTools.Field(node.GetType(), "_container");
        if (innerField?.GetValue(node) is Node innerNode && GodotObject.IsInstanceValid(innerNode))
        {
            RefreshNameplatesRecursive(innerNode, botPeerId, displayName, depth + 1);
        }

        foreach (Node child in node.GetChildren())
        {
            if (!GodotObject.IsInstanceValid(child)) continue;
            if (ReferenceEquals(child, innerField?.GetValue(node))) continue;
            RefreshNameplatesRecursive(child, botPeerId, displayName, depth + 1);
        }
    }

    private static ulong? TryResolveNodePeerId(Node node)
    {
        Type ct = node.GetType();
        PropertyInfo? pidProp = AccessTools.Property(ct, "PlayerId");
        if (pidProp != null && pidProp.GetValue(node) is ulong propVal)
        {
            return propVal;
        }
        FieldInfo? pidField = AccessTools.Field(ct, "_playerId") ?? AccessTools.Field(ct, "playerId");
        if (pidField != null && pidField.GetValue(node) is ulong fieldVal)
        {
            return fieldVal;
        }
        // In-run NMultiplayerPlayerState exposes `Player` (MegaCrit.Sts2.Core.Entities.Players.Player) with `.NetId`
        PropertyInfo? playerProp = AccessTools.Property(ct, "Player");
        if (playerProp?.GetValue(node) is Player p)
        {
            return p.NetId;
        }
        return null;
    }

    private static void ApplyNameplateLabelText(Node node, string displayName)
    {
        FieldInfo? lblField = AccessTools.Field(node.GetType(), "_nameplateLabel");
        object? lbl = lblField?.GetValue(node);
        if (lbl == null) return;

        MethodInfo? setAuto = AccessTools.Method(lbl.GetType(), "SetTextAutoSize", new[] { typeof(string) });
        if (setAuto != null)
        {
            setAuto.Invoke(lbl, new object[] { displayName });
        }
        else if (lbl is Label gLabel)
        {
            gLabel.Text = displayName;
        }
        else if (lbl is RichTextLabel rtl)
        {
            rtl.Text = displayName;
        }
    }

    /// <summary>
    /// Injects a client -&gt; host <see cref="INetMessage"/> originating from virtual AI peer
    /// <paramref name="botPeerId"/> into either <see cref="LocalAiHostNetService"/> (solo-with-bots)
    /// or STS2's native <see cref="NetHostGameService"/> (hybrid Steam/ENet multiplayer).
    /// </summary>
    public static void InjectBotMessage<T>(INetGameService net, T message, ulong botPeerId) where T : INetMessage
    {
#if !WORKSHOP_BUILD
        T dispatchMessage = ShouldRunWireRoundTrip()
            ? VerifyWireRoundTrip(message, botPeerId)
            : message;
#else
        T dispatchMessage = message;
#endif
        if (net is LocalAiHostNetService local)
        {
            local.Receive(dispatchMessage, botPeerId);
            return;
        }

        if (net is NetHostGameService host)
        {
            if (!host.IsConnected)
            {
                Log.Warn($"[HybridHostBridge] Skipping {typeof(T).Name} for bot {botPeerId}: host not connected.");
                return;
            }
            if (dispatchMessage.ShouldBroadcast)
            {
                host.BroadcastMessage(dispatchMessage, botPeerId, dispatchMessage.Mode.ToChannelId(), botPeerId);
            }
            host._messageBus.SendMessageToAllHandlers(dispatchMessage, botPeerId);
        }
    }

#if !WORKSHOP_BUILD
    private static bool ShouldRunWireRoundTrip()
    {
        string? env = System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_WIRE_ROUNDTRIP");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string v = env.Trim();
            if (string.Equals(v, "1", StringComparison.Ordinal) || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(v, "0", StringComparison.Ordinal) || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return BotTheSpire.DevApi.DevApiServer.IsListening
            || (Entry.Config?.DevApiEnabled ?? false)
            || string.Equals(System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_DEV_API"), "1", StringComparison.Ordinal);
    }

    private static T VerifyWireRoundTrip<T>(T message, ulong botPeerId) where T : INetMessage
    {
        int id = -1;
        try
        {
            lock (_roundTripLock)
            {
                PacketWriter writer = _roundTripWriter ??= new PacketWriter();
                PacketReader reader = _roundTripReader ??= new PacketReader();
                writer.Reset();

                id = MessageTypes.ToId(message);
                if (id < 0 || id > byte.MaxValue)
                {
                    RecordWireRoundTripError($"{typeof(T).Name} returned invalid MessageTypes id={id} (bot={botPeerId}).");
                    return message;
                }

                writer.WriteByte((byte)id);
                writer.WriteULong(botPeerId);
                message.Serialize(writer);
                int writtenBits = writer.BitPosition;
                int writtenBytes = writer.BytePosition;

                byte[] wireCopy = new byte[writtenBytes];
                Buffer.BlockCopy(writer.Buffer, 0, wireCopy, 0, writtenBytes);

                reader.Reset(wireCopy);
                byte readId = reader.ReadByte();
                if (readId != (byte)id)
                {
                    RecordWireRoundTripError($"{typeof(T).Name} id mismatch: wrote={id} read={readId} (bot={botPeerId}).");
                    return message;
                }
                if (!MessageTypes.TryGetMessageType(readId, out Type? msgType) || msgType == null)
                {
                    RecordWireRoundTripError($"{typeof(T).Name} id={readId} missing from MessageTypes (bot={botPeerId}).");
                    return message;
                }
                Type actualType = message.GetType();
                if (msgType != actualType)
                {
                    RecordWireRoundTripError($"{typeof(T).Name} type mismatch: actual={actualType.Name} decoded={msgType.Name} (bot={botPeerId}).");
                    return message;
                }
                ulong readSender = reader.ReadULong();
                if (readSender != botPeerId)
                {
                    RecordWireRoundTripError($"{typeof(T).Name} senderId mismatch: wrote={botPeerId} read={readSender}.");
                    return message;
                }

                object? decodedObj = Activator.CreateInstance(msgType);
                if (decodedObj is not INetMessage decoded)
                {
                    RecordWireRoundTripError($"{typeof(T).Name} Activator.CreateInstance({msgType.Name}) returned non-INetMessage.");
                    return message;
                }
                decoded.Deserialize(reader);
                if (reader.BitPosition != writtenBits)
                {
                    RecordWireRoundTripError($"{typeof(T).Name} bit-position mismatch: wrote={writtenBits} bits ({writtenBytes} bytes) read={reader.BitPosition} bits (bot={botPeerId}).");
                    return message;
                }
                if (decoded is T typedDecoded)
                {
                    return typedDecoded;
                }
                RecordWireRoundTripError($"{typeof(T).Name} decoded instance type {decoded.GetType().Name} is not assignable to {typeof(T).Name} (bot={botPeerId}).");
                return message;
            }
        }
        catch (Exception ex)
        {
            RecordWireRoundTripError($"{typeof(T).Name} (id={id}, bot={botPeerId}) threw {ex.GetType().Name}: {ex.Message}");
            return message;
        }
    }

    private static void RecordWireRoundTripError(string detail)
    {
        long total = System.Threading.Interlocked.Increment(ref _wireRoundTripErrors);
        Log.Error($"[MP-WIRE-ROUNDTRIP] (#{total}) {detail}");
    }
#endif

    public static void ClearBotPeersOnShutdown()
    {
        try
        {
            ActiveHostService?._connectedPeers.RemoveAll(p => IsBotPeer(p.peerId));
            ActiveHostService = null;
#if !WORKSHOP_BUILD
            ActiveENetPort = null;
#endif
        }
        catch { }
    }

    public static void Install(Harmony harmony)
    {
        if (_installed) return;
        _installed = true;

        // 1. Drop outbound packets addressed to virtual bot peers at the transport layer (SteamHost & ENetHost)
        PatchMethod(harmony, typeof(SteamHost), nameof(SteamHost.SendMessageToClient),
            prefix: nameof(SendMessageToClientPrefix));
        PatchMethod(harmony, typeof(ENetHost), nameof(ENetHost.SendMessageToClient),
            prefix: nameof(SendMessageToClientPrefix));

        // 2. Intercept bot peer disconnects cleanly without touching real Steam/ENet sockets
        PatchMethod(harmony, typeof(NetHostGameService), nameof(NetHostGameService.DisconnectClient),
            prefix: nameof(HostServiceDisconnectClientPrefix));
        PatchMethod(harmony, typeof(SteamHost), nameof(SteamHost.DisconnectClient),
            prefix: nameof(TransportDisconnectClientPrefix));
        PatchMethod(harmony, typeof(ENetHost), nameof(ENetHost.DisconnectClient),
            prefix: nameof(TransportDisconnectClientPrefix));

        // 3. Skip heartbeat/quality tracking for virtual local bots (prevents 200ms wasted heartbeats & false timeouts)
        PatchMethod(harmony, typeof(NetQualityTracker), nameof(NetQualityTracker.OnPeerConnected),
            prefix: nameof(QualityTrackerOnPeerConnectedPrefix));

        // 4. Render friendly "[AI] Silent" names on both Host and modded Client PCs
        PatchMethod(harmony, typeof(PlatformUtil), nameof(PlatformUtil.GetPlayerNameRaw),
            prefix: nameof(GetPlayerNameRawPrefix));

        // 5. Notify AI seats to reply with SyncPlayerDataMessage during native hybrid CombatStateSynchronizer syncs
        PatchMethod(harmony, typeof(CombatStateSynchronizer), nameof(CombatStateSynchronizer.StartSync),
            postfix: nameof(CombatStateStartSyncPostfix));

        // 6. Native Host Start Lobby & Solo Staging (NCharacterSelectScreen) lifecycle
        PatchMethod(harmony, typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.InitializeMultiplayerAsHost),
            postfix: nameof(CharSelectInitHostPostfix));
        PatchMethod(harmony, typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.InitializeSingleplayer),
            postfix: nameof(CharSelectInitSingleplayerPostfix));
        PatchMethod(harmony, typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.OnEmbarkPressed),
            prefix: nameof(CharSelectOnEmbarkPressedPrefix));
        PatchMethod(harmony, typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.OnSubmenuClosed),
            postfix: nameof(CharSelectClosedPostfix));
        PatchMethod(harmony, typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.CleanUpLobby),
            postfix: nameof(CharSelectCleanUpLobbyPostfix));

        // 6b. Dread Mode (NDreadScreen, v0.114.0+) Host lobby + Solo Staging lifecycle — HybridHostBridge.Dread.cs
        InstallDreadPatches(harmony);

        // 6c. Custom Mode (NCustomRunScreen, v0.111.1 / v0.114.0 / v0.115.0) Host lobby + Solo Staging lifecycle — HybridHostBridge.Custom.cs
        InstallCustomPatches(harmony);

        // 7. Native Host Load/Resume Lobby (NMultiplayerLoadGameScreen) lifecycle
        PatchMethod(harmony, typeof(NMultiplayerLoadGameScreen), nameof(NMultiplayerLoadGameScreen.InitializeAsHost),
            postfix: nameof(LoadScreenInitHostPostfix));
        PatchMethod(harmony, typeof(NMultiplayerLoadGameScreen), nameof(NMultiplayerLoadGameScreen.OnSubmenuClosed),
            postfix: nameof(LoadScreenClosedPostfix));
        PatchMethod(harmony, typeof(NMultiplayerLoadGameScreen), nameof(NMultiplayerLoadGameScreen.CleanUpLobby),
            postfix: nameof(LoadScreenCleanUpLobbyPostfix));

        // 8. Auto-attach AiPartyRun when any native Host run starts or loads with 1-3 AI bot peers
        PatchMethod(harmony, typeof(RunManager), nameof(RunManager.InitializeRunLobby),
            postfix: nameof(RunManagerInitLobbyPostfix));

        // 9. Mount native-integrated "BTS Dojo" button between Multiplayer and Timeline inside MainMenuTextButtons
        //    + unified single-slot Singleplayer Continue / Abandon Run for Solo+Bots (#128).
        PatchMethod(harmony, typeof(NMainMenu), nameof(NMainMenu._Ready),
            postfix: nameof(MainMenuReadyPostfix));
        PatchMethod(harmony, typeof(NMainMenu), nameof(NMainMenu.RefreshButtons),
            postfix: nameof(MainMenuRefreshButtonsPostfix));
        PatchMethod(harmony, typeof(NMainMenu), nameof(NMainMenu.OnSubmenuStackChanged),
            postfix: nameof(MainMenuSubmenuStackChangedPostfix));
        PatchMethod(harmony, typeof(NMainMenu), nameof(NMainMenu.OnContinueButtonPressed),
            prefix: nameof(MainMenuContinuePressedPrefix));
        PatchMethod(harmony, typeof(NMainMenu), nameof(NMainMenu.OnAbandonRunButtonPressed),
            prefix: nameof(MainMenuAbandonPressedPrefix));
        PatchMethod(harmony, typeof(NMainMenu), nameof(NMainMenu.MainMenuButtonFocused),
            postfix: nameof(MainMenuButtonFocusedPostfix));

        // 10. Mount native first-party "BotTheSpire" tab inside STS2's NSettingsScreen (Main Menu & in-run Pause Menu)
        PatchMethod(harmony, typeof(NSettingsScreen), nameof(NSettingsScreen._Ready),
            postfix: nameof(SettingsScreenReadyPostfix));
        PatchMethod(harmony, typeof(NSettingsScreen), nameof(NSettingsScreen.OnSubmenuOpened),
            postfix: nameof(SettingsScreenOpenedPostfix));
        PatchMethod(harmony, typeof(NSettingsScreen), nameof(NSettingsScreen.OnSettingsTabChanged),
            postfix: nameof(SettingsScreenTabChangedPostfix));
        PatchMethod(harmony, typeof(NSettingsScreen), nameof(NSettingsScreen.OnSubmenuClosed),
            postfix: nameof(SettingsScreenClosedPostfix));
        PatchMethod(harmony, typeof(NSettingsScreen), nameof(NSettingsScreen.OnSubmenuHidden),
            postfix: nameof(SettingsScreenClosedPostfix));

        // 11. Central Esc Pause/Back suppression across ALL blocking Sts2ModalShell modals:
        //     NTopBarPauseButton.OnRelease is the sole caller of NPauseMenu.Initialize, and
        //     NHotkeyManager._UnhandledInput dispatches mega_pause_and_back / mega_back / mega_cancel
        //     for both Pause and NBackButton (identical ABI across v0.111.1, v0.114.0, and v0.115.0).
        PatchMethod(harmony, typeof(MegaCrit.Sts2.Core.Nodes.TopBar.NTopBarPauseButton),
            nameof(MegaCrit.Sts2.Core.Nodes.TopBar.NTopBarPauseButton.OnRelease),
            prefix: nameof(TopBarPauseButtonOnReleasePrefix));
        PatchMethod(harmony, typeof(MegaCrit.Sts2.Core.Nodes.CommonUi.NHotkeyManager),
            nameof(MegaCrit.Sts2.Core.Nodes.CommonUi.NHotkeyManager._UnhandledInput),
            prefix: nameof(HotkeyManagerUnhandledInputPrefix));

        Log.Info("[HybridHostBridge] Installed native multiplayer hybrid host patches.");
    }

    // ---- Lobby Bot Management Helpers (called by NativeLobbyBotPanel & LoadScreen auto-rejoin) ----

    public static ulong? AllocateNextBotPeerId(StartRunLobby lobby)
    {
        for (ulong id = BotNetIdMin; id <= BotNetIdMax; id++)
        {
            bool used = false;
            for (int i = 0; i < lobby.Players.Count; i++)
            {
                if (lobby.Players[i].id == id)
                {
                    used = true;
                    break;
                }
            }
            if (!used) return id;
        }
        return null;
    }

    public static bool AddBotToStartLobby(StartRunLobby lobby, NetHostGameService host, ulong botPeerId, CharacterModel character)
    {
        if (!IsBotPeer(botPeerId) || lobby == null || host == null || !host.IsConnected)
        {
            return false;
        }
        if (lobby._isBeginningRun || lobby.Players.Count >= lobby._maxPlayers)
        {
            return false;
        }
        if (lobby.Players.Any(p => p.id == botPeerId))
        {
            return false;
        }

        try
        {
            // Assign custom or random fun gamer tag before HandshakeSucceeded/Join so UI cards immediately display it
            int slotIdx = BotSlotIndex(botPeerId);
            AssignBotNameForSlot(botPeerId, slotIdx, preserveExisting: false);
            string configuredPersonality = (Entry.Config?.AiPersonalities != null && slotIdx >= 0 && slotIdx < Entry.Config.AiPersonalities.Length)
                ? Entry.Config.AiPersonalities[slotIdx]
                : BotPersonality.Balanced;
            SetBotPersonality(botPeerId, configuredPersonality);
            if (Entry.Config != null && slotIdx >= 0)
            {
                SetBotQuirk(botPeerId, Entry.Config.GetSeatQuirk(slotIdx));
                SetBotOcean(botPeerId, Entry.Config.GetSeatOcean(slotIdx, configuredPersonality), configuredPersonality);
            }

            if (!host._connectedPeers.Any(p => p.peerId == botPeerId))
            {
                host.HandshakeSucceeded(botPeerId, host.LocalVersion);
            }

            ClientLobbyJoinRequestMessage joinMsg = new ClientLobbyJoinRequestMessage
            {
                unlockState = UnlockState.all.ToSerializable(),
#if STS2_V0111
                maxAscensionUnlocked = 10,
#else
                maxStandardAscension = 10,
                maxBlitzAscension = 10,
#endif
            };
            InjectBotMessage(host, joinMsg, botPeerId);

            if (!lobby.Players.Any(p => p.id == botPeerId))
            {
                Log.Warn($"[HybridHostBridge] Bot {botPeerId} failed to join StartRunLobby.");
                return false;
            }

            ChangeBotCharacterInStartLobby(lobby, host, botPeerId, character);
            InjectBotMessage(host, new LobbyPlayerSetReadyMessage { ready = true }, botPeerId);

            Log.Info($"[HybridHostBridge] Added AI bot {botPeerId} ({GetBotDisplayName(botPeerId)}) to native StartRunLobby ({lobby.Players.Count}/{lobby._maxPlayers}).");
            return true;
        }
        catch (Exception e)
        {
            Log.Error($"[HybridHostBridge] AddBotToStartLobby({botPeerId}) failed: {e}");
            try { host.DisconnectClient(botPeerId, NetError.InternalError); } catch { }
            return false;
        }
    }

    public static bool ChangeBotCharacterInStartLobby(StartRunLobby lobby, NetHostGameService host, ulong botPeerId, CharacterModel character)
    {
        if (!IsBotPeer(botPeerId) || lobby == null || host == null || !host.IsConnected || lobby._isBeginningRun)
        {
            return false;
        }
        if (!lobby.Players.Any(p => p.id == botPeerId))
        {
            return false;
        }
        try
        {
            // Preserve the bot's custom or random display name when cycling characters
            AssignBotNameForSlot(botPeerId, BotSlotIndex(botPeerId), preserveExisting: true);
            SetBotArchetype(botPeerId, ArchetypeTilt.NormalizeArchetype(character.Id.Entry, GetBotArchetype(botPeerId)));
            LobbyPlayerChangedCharacterMessage charMsg = new LobbyPlayerChangedCharacterMessage
            {
                character = character,
#if !STS2_V0111
                isRotatingDread = false,
#endif
            };
            InjectBotMessage(host, charMsg, botPeerId);
            return true;
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] ChangeBotCharacterInStartLobby({botPeerId}) failed: {e.Message}");
            return false;
        }
    }

    public static bool RemoveBotFromStartLobby(StartRunLobby lobby, NetHostGameService host, ulong botPeerId)
    {
        if (!IsBotPeer(botPeerId) || lobby == null || host == null)
        {
            return false;
        }
        if (lobby._isBeginningRun)
        {
            return false;
        }
        try
        {
            host.DisconnectClient(botPeerId, NetError.Quit);
            RemoveBotLabel(botPeerId);
            RemoveBotArchetype(botPeerId);
            RemoveBotPersonality(botPeerId);
            RemoveBotSoul(botPeerId);
            Log.Info($"[HybridHostBridge] Removed AI bot {botPeerId} from native StartRunLobby ({lobby.Players.Count}/{lobby._maxPlayers}).");
            return true;
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] RemoveBotFromStartLobby({botPeerId}) failed: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Opens STS2's native 3D <see cref="NCharacterSelectScreen"/> in Singleplayer mode with the
    /// player's last configured AI bot squad pre-staged and ready to embark.
    /// Safe to invoke from the Main Menu (e.g. a "Co-op with AI Bots" button) or while already
    /// viewing Singleplayer Character Select.
    /// </summary>
    public static bool OpenSoloWithBotsLobby()
    {
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm != null && rm.IsInProgress)
            {
                Log.Warn("[HybridHostBridge] OpenSoloWithBotsLobby ignored: a run is already in progress.");
                return false;
            }

            NMainMenu? mm = NGame.Instance?.MainMenu;
            if (mm == null || !GodotObject.IsInstanceValid(mm) || mm.SubmenuStack == null)
            {
                Log.Warn("[HybridHostBridge] OpenSoloWithBotsLobby ignored: MainMenu/SubmenuStack not ready.");
                return false;
            }

            NSubmenuStack stack = mm.SubmenuStack;
            if (stack.Peek() is NCharacterSelectScreen existing
                && GodotObject.IsInstanceValid(existing)
                && existing._lobby != null
                && existing._lobby.NetService.Type == NetGameType.Singleplayer)
            {
                NativeLobbyBotPanel.SetEntryMode(LobbyEntryMode.SoloWithBots);
                NativeLobbyBotPanel.EnsureAttached()?.StageSoloSquadFromConfig(existing);
                return true;
            }

            while (stack.Peek() != null)
            {
                stack.Pop();
            }

            NativeLobbyBotPanel.SetEntryMode(LobbyEntryMode.SoloWithBots);
            NativeLobbyBotPanel.RequestPrestageNextSoloLobby();
            NCharacterSelectScreen screen = stack.GetSubmenuType<NCharacterSelectScreen>();
            screen.InitializeSingleplayer();
            stack.Push(screen);

            Callable.From(() => TrySelectConfiguredHumanCharacter(screen)).CallDeferred();
            Log.Info("[HybridHostBridge] Opened native NCharacterSelectScreen with pre-staged AI squad.");
            return true;
        }
        catch (Exception e)
        {
            NativeLobbyBotPanel.ClearEntryMode();
            Log.Error($"[HybridHostBridge] OpenSoloWithBotsLobby failed: {e}");
            return false;
        }
    }

    /// <summary>
    /// Opens STS2's native 3D <see cref="NCharacterSelectScreen"/> in pure 1P Spire Dojo mode
    /// with 0 AI bots staged and ONLY the compact gold Spire Dojo badge shown.
    /// Embarking launches an isolated <see cref="SpireDojoRun"/> saved to <c>saved_dojo_run.json</c>
    /// without ever touching STS2's native Vanilla 1P save.
    /// </summary>
    public static bool OpenSoloDojoLobby()
    {
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm != null && rm.IsInProgress)
            {
                Log.Warn("[HybridHostBridge] OpenSoloDojoLobby ignored: a run is already in progress.");
                return false;
            }

            NMainMenu? mm = NGame.Instance?.MainMenu;
            if (mm == null || !GodotObject.IsInstanceValid(mm) || mm.SubmenuStack == null)
            {
                Log.Warn("[HybridHostBridge] OpenSoloDojoLobby ignored: MainMenu/SubmenuStack not ready.");
                return false;
            }

            NSubmenuStack stack = mm.SubmenuStack;
            if (stack.Peek() is NCharacterSelectScreen existing
                && GodotObject.IsInstanceValid(existing)
                && existing._lobby != null
                && existing._lobby.NetService.Type == NetGameType.Singleplayer)
            {
                NativeLobbyBotPanel.SetEntryMode(LobbyEntryMode.SpireDojoSolo);
                NativeLobbyBotPanel.EnsureAttached()?.ClearSoloStagedBotsForDojo(existing);
                return true;
            }

            while (stack.Peek() != null)
            {
                stack.Pop();
            }

            NativeLobbyBotPanel.SetEntryMode(LobbyEntryMode.SpireDojoSolo);
            NativeLobbyBotPanel.ClearPendingPrestageSoloLobby();
            NCharacterSelectScreen screen = stack.GetSubmenuType<NCharacterSelectScreen>();
            screen.InitializeSingleplayer();
            stack.Push(screen);

            Callable.From(() => TrySelectConfiguredHumanCharacter(screen)).CallDeferred();
            Log.Info("[HybridHostBridge] Opened native NCharacterSelectScreen for 1P Spire Dojo (badge-only, 0 bots staged, isolated saved_dojo_run.json).");
            return true;
        }
        catch (Exception e)
        {
            NativeLobbyBotPanel.ClearEntryMode();
            Log.Error($"[HybridHostBridge] OpenSoloDojoLobby failed: {e}");
            return false;
        }
    }

    /// <summary>
    /// Navigates cleanly from the Main Menu to STS2's native Multiplayer → Host submenu
    /// (works across v0.115.0, v0.114.0, and v0.111.1). If a saved multiplayer run blocks
    /// immediate hosting, stays cleanly on <see cref="NMultiplayerSubmenu"/> so the player
    /// can Load or Abandon their saved MP run.
    /// </summary>
    public static bool OpenMultiplayerHostMenu()
    {
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm != null && rm.IsInProgress)
            {
                Log.Warn("[HybridHostBridge] OpenMultiplayerHostMenu ignored: a run is already in progress.");
                return false;
            }

            NMainMenu? mm = NGame.Instance?.MainMenu;
            if (mm == null || !GodotObject.IsInstanceValid(mm) || mm.SubmenuStack == null)
            {
                Log.Warn("[HybridHostBridge] OpenMultiplayerHostMenu ignored: MainMenu/SubmenuStack not ready.");
                return false;
            }

            NSubmenuStack stack = mm.SubmenuStack;
            while (stack.Peek() != null)
            {
                stack.Pop();
            }

            NativeLobbyBotPanel.SetEntryMode(LobbyEntryMode.HostFriendsWithBots);
            NMultiplayerSubmenu mp = mm.OpenMultiplayerSubmenu();
            if (mp != null && GodotObject.IsInstanceValid(mp))
            {
                Callable.From(() =>
                {
                    try
                    {
                        if (!GodotObject.IsInstanceValid(mp)) return;
                        var hostBtn = mp._hostButton;
                        if (hostBtn != null && GodotObject.IsInstanceValid(hostBtn) && hostBtn.Visible && hostBtn.IsEnabled)
                        {
                            mp.OnHostPressed(hostBtn);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"[HybridHostBridge] Deferred OnHostPressed skipped: {ex.Message}");
                    }
                }).CallDeferred();
            }
            else
            {
                NativeLobbyBotPanel.ClearEntryMode();
            }

            Log.Info("[HybridHostBridge] Opened native Multiplayer -> Host menu (HostFriendsWithBots).");
            return true;
        }
        catch (Exception e)
        {
            NativeLobbyBotPanel.ClearEntryMode();
            Log.Error($"[HybridHostBridge] OpenMultiplayerHostMenu failed: {e}");
            return false;
        }
    }

    private static void TrySelectConfiguredHumanCharacter(NCharacterSelectScreen screen)
    {
        if (!GodotObject.IsInstanceValid(screen)) return;
        TrySelectConfiguredHumanCharacterIn(screen._charButtonContainer);
    }

    /// <summary>Selects the configured human character among the <see cref="NCharacterSelectButton"/> children of
    /// <paramref name="charButtonContainer"/> (shared by Character Select and Dread's <c>NDreadScreen</c>).</summary>
    internal static void TrySelectConfiguredHumanCharacterIn(Node? charButtonContainer)
    {
        try
        {
            if (charButtonContainer == null || !GodotObject.IsInstanceValid(charButtonContainer)) return;
            if (SaveManager.Instance != null && SaveManager.Instance.Progress.PendingCharacterUnlock != ModelId.none)
            {
                return;
            }
            string desired = Config.NormalizeChar(Entry.Config?.HumanCharacter);
            foreach (Node child in charButtonContainer.GetChildren())
            {
                if (child is not NCharacterSelectButton btn) continue;
                if (btn.IsLocked || !btn.Visible || btn.IsRandom || btn.Character == null) continue;
                if (string.Equals(btn.Character.Id.Entry, desired, StringComparison.OrdinalIgnoreCase))
                {
                    if (!btn.IsSelected)
                    {
                        btn.Select();
                    }
                    return;
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] TrySelectConfiguredHumanCharacter fallback: {e.Message}");
        }
    }

    // ---- Harmony Patches ----

    private static bool SendMessageToClientPrefix(ulong peerId)
    {
        return !IsBotPeer(peerId);
    }

    private static bool HostServiceDisconnectClientPrefix(NetHostGameService __instance, ulong peerId, NetError reason)
    {
        if (!IsBotPeer(peerId)) return true;
        try
        {
            __instance.OnPeerDisconnected(peerId, new NetErrorInfo(reason, selfInitiated: false));
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] HostServiceDisconnectClientPrefix({peerId}) error: {e.Message}");
        }
        return false;
    }

    private static bool TransportDisconnectClientPrefix(ulong peerId, NetError reason)
    {
        if (!IsBotPeer(peerId)) return true;
        try
        {
            ActiveHostService?.OnPeerDisconnected(peerId, new NetErrorInfo(reason, selfInitiated: false));
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] TransportDisconnectClientPrefix({peerId}) error: {e.Message}");
        }
        return false;
    }

    private static bool QualityTrackerOnPeerConnectedPrefix(ulong peerId)
    {
        return !IsBotPeer(peerId);
    }

    private static bool GetPlayerNameRawPrefix(ulong playerId, ref string __result)
    {
        if (IsBotPeer(playerId))
        {
            __result = GetBotDisplayName(playerId);
            return false;
        }
        if (AiPartyRun.Current != null && !AiPartyRun.Current.IsHybridMultiplayer
            && TryGetBotDisplayName(playerId, out string soloName))
        {
            __result = soloName;
            return false;
        }
        return true;
    }

    private static void CombatStateStartSyncPostfix(CombatStateSynchronizer __instance)
    {
        if (__instance == null || __instance.IsDisabled) return;
        if (__instance._netService is NetHostGameService)
        {
            try
            {
                SyncPlayerDataBroadcast?.Invoke();
            }
            catch (Exception e)
            {
                Log.Warn($"[HybridHostBridge] SyncPlayerDataBroadcast error: {e.Message}");
            }
        }
    }

    private static void CharSelectInitHostPostfix(NCharacterSelectScreen __instance, INetGameService gameService)
    {
        if (gameService is not NetHostGameService host || __instance._lobby == null)
        {
            return;
        }
        ActiveHostService = host;
        UnifiedPanelBinding binding = UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(
            UnifiedLobbyScreenKind.CharacterSelect,
            UnifiedLobbyNetRole.Host,
            NativeLobbyBotPanel.ActiveEntryMode);
        Log.Info($"[HybridHostBridge] Host entered NCharacterSelectScreen ({host.Platform}) — unified panel binding: {binding}.");
        if (binding != UnifiedPanelBinding.MultiplayerHost)
        {
            return;
        }
        try
        {
            NativeLobbyBotPanel.EnsureAttached()?.BindStartLobby(__instance, __instance._lobby, host);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] Failed to bind NativeLobbyBotPanel on StartRunLobby: {e.Message}");
        }
    }

    private static void CharSelectInitSingleplayerPostfix(NCharacterSelectScreen __instance)
    {
        if (__instance == null || __instance._lobby == null)
        {
            return;
        }
        if (__instance._lobby.NetService.Type != NetGameType.Singleplayer)
        {
            return;
        }
        UnifiedPanelBinding binding = UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(
            UnifiedLobbyScreenKind.CharacterSelect,
            UnifiedLobbyNetRole.Singleplayer,
            NativeLobbyBotPanel.ActiveEntryMode);
        Log.Info($"[HybridHostBridge] Entered Singleplayer NCharacterSelectScreen — binding AI Teammates ({binding}).");
        try
        {
            NativeLobbyBotPanel.EnsureAttached()?.BindSoloLobby(__instance, __instance._lobby);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] Failed to bind NativeLobbyBotPanel in Solo Staging mode: {e.Message}");
        }
    }

    private static bool CharSelectOnEmbarkPressedPrefix(NCharacterSelectScreen __instance)
    {
        if (__instance == null || __instance._lobby == null)
        {
            return true;
        }
        if (__instance._lobby.NetService.Type != NetGameType.Singleplayer)
        {
            return true;
        }
        NativeLobbyBotPanel? panel = NativeLobbyBotPanel.Instance;
        if (panel == null)
        {
            return true;
        }
        int stagedCount = panel.StagedSoloBotCountFor(__instance);
        SinglePlayerLaunchTarget target = UnifiedMenuFlowHelper.ResolveSinglePlayerLaunch(
            NativeLobbyBotPanel.ActiveEntryMode,
            UnifiedLobbyScreenKind.CharacterSelect,
            stagedCount);
        if (target == SinglePlayerLaunchTarget.Vanilla)
        {
            // Zero staged bots & not Spire Dojo -> 100% untouched vanilla Singleplayer!
            return true;
        }
        try
        {
            // Respect first-time tutorial FTUE modal before embarking
            if (SaveManager.Instance != null && !SaveManager.Instance.SeenFtue("accept_tutorials_ftue"))
            {
                return true;
            }
            if (__instance._selectedButton != null && __instance._selectedButton.IsLocked)
            {
                return true;
            }
            if (target == SinglePlayerLaunchTarget.SpireDojo)
            {
                panel.LaunchSpireDojoRun(__instance);
            }
            else
            {
                panel.LaunchStagedSoloRun(__instance);
            }
            return false;
        }
        catch (Exception e)
        {
            Log.Error($"[HybridHostBridge] CharSelectOnEmbarkPressedPrefix failed, falling back to vanilla: {e}");
            return true;
        }
    }

    private static void CharSelectClosedPostfix()
    {
        NativeLobbyBotPanel.Instance?.UnbindLobby();
        if (NativeLobbyBotPanel.ActiveEntryMode != LobbyEntryMode.HostFriendsWithBots)
        {
            NativeLobbyBotPanel.ClearEntryMode();
        }
    }

    private static void CharSelectCleanUpLobbyPostfix(bool disconnectSession)
    {
        NativeLobbyBotPanel.Instance?.UnbindLobby();
        if (NativeLobbyBotPanel.ActiveEntryMode != LobbyEntryMode.HostFriendsWithBots)
        {
            NativeLobbyBotPanel.ClearEntryMode();
        }
        if (disconnectSession)
        {
            ActiveHostService = null;
#if !WORKSHOP_BUILD
            ActiveENetPort = null;
#endif
        }
    }

    private static void LoadScreenInitHostPostfix(NMultiplayerLoadGameScreen __instance, INetGameService gameService, SerializableRun run)
    {
        if (gameService is not NetHostGameService host || __instance._runLobby == null || run?.Players == null)
        {
            return;
        }
        ActiveHostService = host;
        LoadRunLobby lobby = __instance._runLobby;

        List<SerializablePlayer> savedBots = run.Players.Where(p => IsBotPeer(p.NetId)).ToList();
        if (savedBots.Count == 0)
        {
            return;
        }

        Log.Info($"[HybridHostBridge] Host entered NMultiplayerLoadGameScreen with {savedBots.Count} saved AI bot(s) — scheduling auto-rejoin.");

        foreach (SerializablePlayer bot in savedBots)
        {
            AssignBotNameForSlot(bot.NetId, BotSlotIndex(bot.NetId), preserveExisting: true);
            EnsureBotPersonalityForSlot(bot.NetId);
        }

        // Defer BOTH join & ready by 1 frame so NMultiplayerLoadGameScreen.OnSubmenuOpened()
        // initializes _remotePlayerContainer BEFORE PlayerConnected/PlayerReadyChanged touch it.
        Callable.From(() =>
        {
            if (!GodotObject.IsInstanceValid(__instance) || !ReferenceEquals(__instance._runLobby, lobby) || !host.IsConnected)
            {
                return;
            }
            foreach (SerializablePlayer bot in savedBots)
            {
                try
                {
                    if (!host._connectedPeers.Any(p => p.peerId == bot.NetId))
                    {
                        host.HandshakeSucceeded(bot.NetId, host.LocalVersion);
                    }
                    if (!lobby.Players.Any(p => p.id == bot.NetId))
                    {
                        InjectBotMessage(host, default(ClientLoadJoinRequestMessage), bot.NetId);
                    }
                    InjectBotMessage(host, new LobbyPlayerSetReadyMessage { ready = true }, bot.NetId);
                    Log.Info($"[HybridHostBridge] Auto-rejoined & readied saved AI bot {bot.NetId} ({GetBotDisplayName(bot.NetId)}).");
                }
                catch (Exception e)
                {
                    Log.Error($"[HybridHostBridge] Failed to auto-rejoin saved bot {bot.NetId}: {e}");
                }
            }
            NativeLobbyBotPanel.Instance?.RefreshNow();
        }).CallDeferred();

        try
        {
            NativeLobbyBotPanel.EnsureAttached()?.BindLoadLobby(__instance, lobby, host);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] Failed to bind NativeLobbyBotPanel on LoadRunLobby: {e.Message}");
        }
    }

    private static void LoadScreenClosedPostfix()
    {
        NativeLobbyBotPanel.Instance?.UnbindLobby();
    }

    private static void LoadScreenCleanUpLobbyPostfix(bool disconnectSession)
    {
        NativeLobbyBotPanel.Instance?.UnbindLobby();
        if (disconnectSession)
        {
            ActiveHostService = null;
#if !WORKSHOP_BUILD
            ActiveENetPort = null;
#endif
        }
    }

    private static void RunManagerInitLobbyPostfix(INetGameService netService, RunState state)
    {
        if (netService is not NetHostGameService host || state == null)
        {
            return;
        }
        if (!state.Players.Any(p => IsBotPeer(p.NetId)))
        {
            return;
        }

        ActiveHostService = host;
        foreach (Player p in state.Players)
        {
            if (IsBotPeer(p.NetId))
            {
                AssignBotNameForSlot(p.NetId, BotSlotIndex(p.NetId), preserveExisting: true);
                EnsureBotPersonalityForSlot(p.NetId);
            }
        }
        BubbleSyncProtocol.BroadcastBotNames();

        if (DreadModeLobbyHelper.IsDreadGameMode(state.GameMode.ToString()))
        {
            Log.Info($"[HybridHostBridge] Hybrid host run is DREAD MODE (A{state.AscensionLevel}) — DreadRunModel Dominions active; AI seats use the standard decision stack.");
        }

        AiPartyRun.AttachToExistingHostRun(state, host);
    }

    private static void MainMenuReadyPostfix(NMainMenu __instance)
    {
        try
        {
            NativeLobbyBotPanel.ClearEntryMode();
            NativeMainMenuButton.EnsureMounted(__instance);
            MainMenuSingleplayerSlotController.ApplySlot(__instance, forceRefresh: true);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] MainMenuReadyPostfix error: {e.Message}");
        }
    }

    private static void MainMenuRefreshButtonsPostfix(NMainMenu __instance)
    {
        try
        {
            if (__instance?.SubmenuStack?.Peek() == null)
            {
                NativeLobbyBotPanel.ClearEntryMode();
            }
            NativeMainMenuButton.RefreshOnMainMenu(__instance);
            MainMenuSingleplayerSlotController.ApplySlot(__instance, forceRefresh: true);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] MainMenuRefreshButtonsPostfix error: {e.Message}");
        }
    }

    private static void MainMenuSubmenuStackChangedPostfix(NMainMenu __instance)
    {
        try
        {
            if (__instance?.SubmenuStack?.Peek() == null)
            {
                NativeLobbyBotPanel.ClearEntryMode();
                NativeMainMenuButton.RefreshOnMainMenu(__instance);
                MainMenuSingleplayerSlotController.ApplySlot(__instance, forceRefresh: true);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] MainMenuSubmenuStackChangedPostfix error: {e.Message}");
        }
    }

    private static bool MainMenuContinuePressedPrefix(NMainMenu __instance)
    {
        try
        {
            return !MainMenuSingleplayerSlotController.TryInterceptContinue(__instance);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] MainMenuContinuePressedPrefix error: {e.Message}");
            return true;
        }
    }

    private static bool MainMenuAbandonPressedPrefix(NMainMenu __instance)
    {
        try
        {
            return !MainMenuSingleplayerSlotController.TryInterceptAbandon(__instance);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] MainMenuAbandonPressedPrefix error: {e.Message}");
            return true;
        }
    }

    private static void MainMenuButtonFocusedPostfix(NMainMenu __instance, NMainMenuTextButton button)
    {
        try
        {
            MainMenuSingleplayerSlotController.RefreshAiRunInfoOnFocus(__instance, button);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] MainMenuButtonFocusedPostfix error: {e.Message}");
        }
    }

    private static void SettingsScreenReadyPostfix(NSettingsScreen __instance)
    {
        try
        {
            NativeSettingsTabMount.EnsureMounted(__instance);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] SettingsScreenReadyPostfix error: {e.Message}");
        }
    }

    private static void SettingsScreenOpenedPostfix(NSettingsScreen __instance)
    {
        try
        {
            NativeSettingsTabMount.OnSettingsOpened(__instance);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] SettingsScreenOpenedPostfix error: {e.Message}");
        }
    }

    private static void SettingsScreenTabChangedPostfix(NSettingsScreen __instance)
    {
        try
        {
            NativeSettingsTabMount.OnTabChanged(__instance);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] SettingsScreenTabChangedPostfix error: {e.Message}");
        }
    }

    private static void SettingsScreenClosedPostfix(NSettingsScreen __instance)
    {
        try
        {
            NativeSettingsTabMount.OnSettingsClosed(__instance);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] SettingsScreenClosedPostfix error: {e.Message}");
        }
    }

    private static bool TopBarPauseButtonOnReleasePrefix()
    {
        try
        {
            if (Sts2ModalShell.ShouldSuppressVanillaPause(Godot.Time.GetTicksMsec()))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] TopBarPauseButtonOnReleasePrefix error: {e.Message}");
        }
        return true;
    }

    private static bool HotkeyManagerUnhandledInputPrefix(
        MegaCrit.Sts2.Core.Nodes.CommonUi.NHotkeyManager __instance,
        Godot.InputEvent inputEvent)
    {
        try
        {
            if (inputEvent != null
                && Sts2ModalShell.ShouldSuppressVanillaPause(Godot.Time.GetTicksMsec())
                && (inputEvent.IsActionPressed(MegaCrit.Sts2.Core.ControllerInput.MegaInput.pauseAndBack)
                    || inputEvent.IsActionReleased(MegaCrit.Sts2.Core.ControllerInput.MegaInput.pauseAndBack)
                    || inputEvent.IsActionPressed(MegaCrit.Sts2.Core.ControllerInput.MegaInput.back)
                    || inputEvent.IsActionReleased(MegaCrit.Sts2.Core.ControllerInput.MegaInput.back)
                    || inputEvent.IsActionPressed(MegaCrit.Sts2.Core.ControllerInput.MegaInput.cancel)
                    || inputEvent.IsActionReleased(MegaCrit.Sts2.Core.ControllerInput.MegaInput.cancel)))
            {
                __instance?.GetViewport()?.SetInputAsHandled();
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] HotkeyManagerUnhandledInputPrefix error: {e.Message}");
        }
        return true;
    }

    // ---- Reflection Helper ----

    private static void PatchMethod(Harmony h, Type targetType, string methodName, string? prefix = null, string? postfix = null)
    {
        try
        {
            MethodInfo? m = AccessTools.Method(targetType, methodName);
            if (m == null)
            {
                Log.Warn($"[HybridHostBridge] Could not find {targetType.Name}.{methodName}");
                return;
            }
            HarmonyMethod? pre = prefix != null
                ? new HarmonyMethod(typeof(HybridHostBridge).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static))
                : null;
            HarmonyMethod? post = postfix != null
                ? new HarmonyMethod(typeof(HybridHostBridge).GetMethod(postfix, BindingFlags.NonPublic | BindingFlags.Static))
                : null;
            h.Patch(m, prefix: pre, postfix: post);
            Log.Info($"[HybridHostBridge] Patched {targetType.Name}.{methodName}");
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] Failed to patch {targetType.Name}.{methodName}: {e.Message}");
        }
    }
}
