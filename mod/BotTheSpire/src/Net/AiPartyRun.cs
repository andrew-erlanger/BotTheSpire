using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using BotTheSpire.Brain;
using BotTheSpire.Driver;

namespace BotTheSpire.Net;

public sealed class PendingRemoteChoice
{
    public int Seat;
    public Player Player = null!;
    public uint ChoiceId;
    public ulong EnqueuedMs;
    public BotSelectionPrompt? Prompt;
    public List<CardModel>? RawCandidates;
}

public sealed class AiSavedRunSummary
{
    public int Act;
    public int Floor;
    public int Ascension;
    public int SeatCount;
    public string LineupSummary = "";
    /// <summary>True when the saved run is <c>GameMode.Dread</c> (always false on v0.111.1).</summary>
    public bool IsDread;
}

/// <summary>
/// Owns an active AI Party run running inside the real 3D Godot STS2 client:
/// either Solo + 1-3 AI Teammates (<see cref="LocalAiHostNetService"/>) or Hybrid Multiplayer
/// with 1-3 Humans + 1-3 AI Bots over Steam/ENet (<see cref="NetHostGameService"/>).
/// </summary>
public sealed class AiPartyRun
{
    public static AiPartyRun? Current { get; private set; }
    public static string SavedRunPath => Path.Combine(Entry.DataDir, "saved_ai_run.json");

    public RunState Run { get; }
    public INetGameService Net { get; }
    public AiVirtualClient?[] Clients { get; }
    public List<PendingRemoteChoice> PendingChoices { get; } = new List<PendingRemoteChoice>();
    public int SeatCount => Run.Players.Count;

    public bool IsHybridMultiplayer => Net is NetHostGameService;
    public IReadOnlyList<int> AiSeats { get; }
    public IReadOnlyList<int> HumanSeats { get; }

    /// <summary>Seat index of the local Host player (Seat 0 in Solo+Bots and standard Host runs).</summary>
    public int LocalSeat { get; }

    /// <summary>True while "🤖 BRB — AI Take the Wheel" AFK Autopilot is driving the local Host seat.</summary>
    public bool IsLocalSeatAfkAutopilot { get; private set; }

    /// <summary>Latest AI action summary for the local seat while AFK Autopilot is driving it.</summary>
    public string LocalSeatLastActionText { get; set; } = "Human";

    /// <summary>Fired whenever <see cref="IsLocalSeatAfkAutopilot"/> transitions on or off (including reset on detach).</summary>
    public event Action<bool>? LocalSeatAfkAutopilotChanged;

    public bool IsAiSeat(int seat) => seat >= 0 && seat < Clients.Length && Clients[seat] != null;
    public bool IsHumanSeat(int seat) => seat >= 0 && seat < SeatCount && !IsAiSeat(seat);

    /// <summary>True if <paramref name="seat"/> is currently piloted by AI (permanent virtual bot OR local seat on AFK Autopilot).</summary>
    public bool IsSeatAiControlled(int seat) =>
        IsAiSeat(seat) || (IsLocalSeatAfkAutopilot && seat == LocalSeat && seat >= 0 && seat < SeatCount);

    /// <summary>True if <paramref name="seat"/> is currently piloted by an active human player (not AFK).</summary>
    public bool IsSeatHumanControlled(int seat) =>
        seat >= 0 && seat < SeatCount && !IsSeatAiControlled(seat);

    /// <summary>Returns all seats currently driven by AI (virtual bots + LocalSeat when AFK Autopilot is enabled).</summary>
    public List<int> GetControlledAiSeats()
    {
        List<int> list = new List<int>(AiSeats.Count + 1);
        if (IsLocalSeatAfkAutopilot && !IsAiSeat(LocalSeat) && LocalSeat >= 0 && LocalSeat < SeatCount)
        {
            list.Add(LocalSeat);
        }
        for (int i = 0; i < AiSeats.Count; i++)
        {
            list.Add(AiSeats[i]);
        }
        return list;
    }

    /// <summary>Returns all seats currently driven by live human players (excludes LocalSeat while AFK Autopilot is enabled).</summary>
    public List<int> GetControlledHumanSeats()
    {
        List<int> list = new List<int>(HumanSeats.Count);
        for (int i = 0; i < HumanSeats.Count; i++)
        {
            int hs = HumanSeats[i];
            if (!IsSeatAiControlled(hs))
            {
                list.Add(hs);
            }
        }
        return list;
    }

    /// <summary>Enables or disables AFK Autopilot for the local Host seat.</summary>
    public void SetLocalSeatAfkAutopilot(bool enabled)
    {
        if (_detached) enabled = false;
        if (IsLocalSeatAfkAutopilot == enabled) return;
        IsLocalSeatAfkAutopilot = enabled;
        LocalSeatLastActionText = enabled ? "🤖 AI Driving" : "Human";
        Log.Info($"[AFK] Local seat S{LocalSeat} AFK Autopilot -> {(enabled ? "ON" : "OFF")}");
        try
        {
            LocalSeatAfkAutopilotChanged?.Invoke(enabled);
        }
        catch (Exception e)
        {
            Log.Warn($"[AFK] LocalSeatAfkAutopilotChanged listener error: {e.Message}");
        }
    }

    /// <summary>Toggles AFK Autopilot for the local Host seat and returns the new state.</summary>
    public bool ToggleLocalSeatAfkAutopilot()
    {
        SetLocalSeatAfkAutopilot(!IsLocalSeatAfkAutopilot);
        return IsLocalSeatAfkAutopilot;
    }

    public string GetSeatArchetype(int seat)
    {
        if (!IsAiSeat(seat) || seat < 0 || seat >= Run.Players.Count)
        {
            return ArchetypeTilt.Auto;
        }
        string? charId = Run.Players[seat].Character?.Id.Entry;
        if (IsHybridMultiplayer)
        {
            return ArchetypeTilt.NormalizeArchetype(charId, HybridHostBridge.GetBotArchetype(Run.Players[seat].NetId));
        }
        int cfgIdx = seat - 1;
        string[]? configured = Entry.Config?.AiArchetypes;
        string raw = (configured != null && cfgIdx >= 0 && cfgIdx < configured.Length)
            ? configured[cfgIdx]
            : ArchetypeTilt.Auto;
        return ArchetypeTilt.NormalizeArchetype(charId, raw);
    }

    private readonly Dictionary<int, string> _seatPersonalityOverrides = new Dictionary<int, string>();

    public void SetSeatPersonalityOverride(int seat, string personality)
    {
        if (!IsAiSeat(seat) || seat < 0 || seat >= Run.Players.Count)
        {
            return;
        }
        _seatPersonalityOverrides[seat] = BotPersonality.Normalize(personality);
    }

    public bool TryGetSeatPersonalityOverride(int seat, out string personality) =>
        _seatPersonalityOverrides.TryGetValue(seat, out personality!);

    public void ClearSeatPersonalityOverrides() => _seatPersonalityOverrides.Clear();

    public void SyncSeatDynamics(int seat, bool resetMood = false)
    {
        if (!IsAiSeat(seat) || seat < 0 || seat >= Run.Players.Count) return;
        Brain.Dynamics.BotHumanDynamics.Shared.ConfigureSeat(seat, GetSeatSoul(seat), resetMood);
    }

    public void SyncAllSeatDynamics(bool resetMood = false)
    {
        for (int i = 0; i < AiSeats.Count; i++)
        {
            SyncSeatDynamics(AiSeats[i], resetMood);
        }
    }

    public string GetSeatPersonality(int seat)
    {
        bool isAi = IsAiSeat(seat) && seat >= 0 && seat < Run.Players.Count;
        bool hasOv = isAi && _seatPersonalityOverrides.TryGetValue(seat, out string? ov);
        string? bridgePers = (isAi && IsHybridMultiplayer)
            ? HybridHostBridge.GetBotPersonality(Run.Players[seat].NetId)
            : null;
        return SeatPersonalityResolver.Resolve(
            hasOverride: hasOv,
            overridePersonality: hasOv ? _seatPersonalityOverrides[seat] : null,
            isAiSeat: isAi,
            isHybrid: IsHybridMultiplayer,
            bridgePersonality: bridgePers,
            cfgPersonalities: Entry.Config?.AiPersonalities,
            seat: seat);
    }

    public string GetSeatQuirk(int seat)
    {
        if (!IsAiSeat(seat) || seat < 0 || seat >= Run.Players.Count)
        {
            return "";
        }
        if (IsHybridMultiplayer)
        {
            return HybridHostBridge.GetBotQuirk(Run.Players[seat].NetId);
        }
        int cfgIdx = seat - 1;
        return Entry.Config != null
            ? Entry.Config.GetSeatQuirk(cfgIdx)
            : BotSoul.PickDeterministicQuirk(Math.Max(0, cfgIdx));
    }

    public string GetSeatOcean(int seat)
    {
        string pers = GetSeatPersonality(seat);
        if (!IsAiSeat(seat) || seat < 0 || seat >= Run.Players.Count)
        {
            return BotSoul.CanonicalOceanForPersonality(pers);
        }
        if (_seatPersonalityOverrides.TryGetValue(seat, out string? ov))
        {
            return BotSoul.CanonicalOceanForPersonality(ov);
        }
        if (IsHybridMultiplayer)
        {
            return HybridHostBridge.GetBotOcean(Run.Players[seat].NetId);
        }
        int cfgIdx = seat - 1;
        return Entry.Config != null
            ? Entry.Config.GetSeatOcean(cfgIdx, pers)
            : BotSoul.CanonicalOceanForPersonality(pers);
    }

    public BotSoul GetSeatSoul(int seat)
    {
        string pers = GetSeatPersonality(seat);
        return new BotSoul(pers, GetSeatOcean(seat), GetSeatQuirk(seat));
    }

    /// <summary>When an AI seat chooses Mend at a campfire, store its intended ally target here for WaitForRemoteChoice.</summary>
    public readonly Dictionary<int, Player> PendingMendTarget = new Dictionary<int, Player>();

    /// <summary>When an AI seat selects a post-combat CardReward, track it so WaitForRemoteChoice answers with the exact offered cards.</summary>
    public readonly Dictionary<int, CardReward> ActiveCardReward = new Dictionary<int, CardReward>();

    /// <summary>Latest alternative buttons generated by CardRewardAlternative.Generate for remote seats.</summary>
    public readonly Dictionary<CardReward, IReadOnlyList<CardRewardAlternative>> CardRewardAlternatives = new Dictionary<CardReward, IReadOnlyList<CardRewardAlternative>>();

    private readonly Action _onSyncBroadcast;
    private bool _detached;

    private AiPartyRun(RunState run, INetGameService net, bool isHybrid)
    {
        Run = run;
        Net = net;
        Clients = new AiVirtualClient?[run.Players.Count];
        List<int> aiSeats = new List<int>(run.Players.Count);
        List<int> humanSeats = new List<int>(run.Players.Count);
        RunManager rm = RunManager.Instance;

        if (isHybrid)
        {
            for (int s = 0; s < run.Players.Count; s++)
            {
                if (HybridHostBridge.IsBotPeer(run.Players[s].NetId))
                {
                    Clients[s] = new AiVirtualClient(net, rm, run.Players[s], s);
                    aiSeats.Add(s);
                }
                else
                {
                    humanSeats.Add(s);
                }
            }
        }
        else
        {
            if (run.Players.Count > 0)
            {
                humanSeats.Add(0);
            }
            for (int s = 1; s < run.Players.Count; s++)
            {
                Clients[s] = new AiVirtualClient(net, rm, run.Players[s], s);
                aiSeats.Add(s);
            }
        }

        AiSeats = aiSeats;
        HumanSeats = humanSeats;

        int localSeat = 0;
        for (int s = 0; s < run.Players.Count; s++)
        {
            if (run.Players[s].NetId == net.NetId)
            {
                localSeat = s;
                break;
            }
        }
        LocalSeat = localSeat;

        _onSyncBroadcast = OnHostSyncBroadcast;
        if (net is LocalAiHostNetService localNet)
        {
            localNet.SyncPlayerDataBroadcast += _onSyncBroadcast;
        }
        else if (net is NetHostGameService)
        {
            HybridHostBridge.SyncPlayerDataBroadcast += _onSyncBroadcast;
        }
    }

    public static ulong NetIdOfSeat(int seat) => seat == 0 ? 1UL : 1000UL + (ulong)seat;

    public AiVirtualClient? Client(int seat) =>
        seat >= 0 && seat < Clients.Length ? Clients[seat] : null;

    public AiVirtualClient? ClientOf(ulong netId)
    {
        for (int i = 0; i < Clients.Length; i++)
        {
            if (Clients[i] != null && Clients[i]!.NetId == netId) return Clients[i];
        }
        return null;
    }

    public int SeatOf(Player player)
    {
        for (int i = 0; i < Run.Players.Count; i++)
        {
            if (ReferenceEquals(Run.Players[i], player) || Run.Players[i].NetId == player.NetId)
            {
                return i;
            }
        }
        return -1;
    }

    public string GetSeatDisplayName(int seat)
    {
        if (seat < 0 || seat >= Run.Players.Count) return $"Seat {seat}";
        Player p = Run.Players[seat];
        if (IsAiSeat(seat))
        {
            return HybridHostBridge.GetBotDisplayName(p.NetId);
        }
        return Config.FormatCharTitle(p.Character?.Id.Entry);
    }

    /// <summary>
    /// Attaches BotTheSpire to an already-created native STS2 multiplayer Host run (Steam/ENet)
    /// containing 1-3 AI bot peers alongside 1-3 real human players.
    /// Does NOT disable <see cref="CombatStateSynchronizer"/> so real remote human peers stay in sync.
    /// </summary>
    public static AiPartyRun? AttachToExistingHostRun(RunState run, INetGameService net)
    {
        if (run == null || net == null) return null;

        if (Current != null)
        {
            Current.Detach();
        }

        AiPartyRun party = new AiPartyRun(run, net, isHybrid: true);
        if (party.AiSeats.Count == 0)
        {
            party.Detach();
            return null;
        }

        Current = party;
        party.SyncAllSeatDynamics(resetMood: true);
        string roster = string.Join(", ", run.Players.Select((p, idx) =>
            $"S{idx}:{(party.IsAiSeat(idx) ? "[AI]" : "[Human]")}{Config.FormatCharTitle(p.Character?.Id.Entry)}({p.NetId})"));
        Log.Info($"[HybridMP] Attached AiPartyRun to native host run ({party.HumanSeats.Count} human + {party.AiSeats.Count} AI): {roster}");
        return party;
    }

    /// <summary>
    /// Launches a real 3D multiplayer STS2 run with Seat 0 = Human and Seats 1..N-1 = AI VirtualClients.
    /// Must be called on the Godot main thread (e.g. from the F5 lobby UI button or Dev API).
    /// <paramref name="dread"/> starts a <c>GameMode.Dread</c> run (v0.114.0+; A10 locked, <c>DreadRunModel</c> Dominions);
    /// it is ignored on v0.111.1, which has no Dread Mode. <paramref name="ascensionOverride"/> defaults to <c>cfg.Ascension</c>.
    /// </summary>
    public static Task<string?> LaunchNewRunAsync(Config cfg, bool dread, int? ascensionOverride = null)
        => LaunchNewRunAsync(cfg, seedOverride: null, useDreadMode: dread, ascensionOverride: ascensionOverride);

    /// <summary>
    /// Launches a real 3D multiplayer STS2 run with Seat 0 = Human and Seats 1..N-1 = AI VirtualClients.
    /// </summary>
    public static async Task<string?> LaunchNewRunAsync(
        Config cfg,
        string? seedOverride = null,
        bool useDreadMode = false,
        int? ascensionOverride = null,
        IReadOnlyList<ModifierModel>? modifiersOverride = null,
        bool isCustom = false,
        GameMode? gameModeOverride = null)
    {
        try
        {
#if STS2_V0111
            if (useDreadMode)
            {
                Log.Warn("[AiPartyRun] Dread Mode requested on v0.111.1 (no GameMode.Dread) — launching Standard.");
                useDreadMode = false;
            }
#endif
            RunManager rm = RunManager.Instance;
            if (rm == null || NGame.Instance == null)
            {
                return "Game not ready yet.";
            }
            if (rm.IsInProgress)
            {
                return "Finish or exit your current run to the Main Menu first.";
            }

            if (Current != null)
            {
                Current.Detach();
            }

            string[] lineup = cfg.BuildLineup();
            int seatCount = lineup.Length;
            CharacterModel[] chars = new CharacterModel[seatCount];
            for (int s = 0; s < seatCount; s++)
            {
                CharacterModel? found = ModelDb.AllCharacters.FirstOrDefault(
                    c => c.Id.Entry.Equals(lineup[s], StringComparison.OrdinalIgnoreCase));
                if (found == null)
                {
                    return $"Character not found in this STS2 build: {lineup[s]}";
                }
                chars[s] = found;
            }

            string seed = !string.IsNullOrWhiteSpace(seedOverride)
                ? seedOverride.Trim()
                : SeedHelper.GetRandomSeed();
            UnlockState unlock = SaveManager.Instance != null
                ? new UnlockState(SaveManager.Instance.Progress)
                : UnlockState.all;
            UnlockState[] unlocks = new UnlockState[seatCount];
            for (int s = 0; s < seatCount; s++) unlocks[s] = unlock;
            UnlockState lobbyUnlock = new UnlockState(unlocks);

            Rng actRng = new Rng(StringHelper.GetDeterministicHashCode(seed), "act_selection");
            List<ActModel> acts = ActModel.GetRandomList(actRng, lobbyUnlock, isMultiplayer: true).ToList();

            IReadOnlyList<ModifierModel> mods = (modifiersOverride != null && modifiersOverride.Count > 0)
                ? modifiersOverride.Where(m => m != null).ToList()
                : Array.Empty<ModifierModel>();
            bool effectiveCustom = isCustom || mods.Count > 0;
#if STS2_V0111
            GameMode mode = effectiveCustom ? GameMode.Custom : GameMode.Standard;
            bool effectiveDread = false;
            int asc = DreadModeLobbyHelper.EffectiveAscension(effectiveDread, ascensionOverride ?? cfg.Ascension);
#else
            GameMode mode = gameModeOverride.HasValue && gameModeOverride.Value != GameMode.None
                ? gameModeOverride.Value
                : (useDreadMode ? GameMode.Dread : GameMode.Standard);
            bool effectiveDread = useDreadMode || mode == GameMode.Dread;
            int asc = DreadModeLobbyHelper.EffectiveAscension(effectiveDread, ascensionOverride ?? cfg.Ascension);
#endif
            Player[] players = new Player[seatCount];
            for (int s = 0; s < seatCount; s++)
            {
                players[s] = Player.CreateForNewRun(chars[s], unlocks[s], NetIdOfSeat(s));
            }

#if STS2_V0111
            RunState run = RunState.CreateForNewRun(
                players,
                acts.Select(a => a.ToMutable()).ToList(),
                mods,
                mode,
                asc,
                seed);
#else
            // GameMode.Dread makes CreateForNewRun attach DreadRunModel (act Dominions + Ascender's Bane per act),
            // byte-identical to NDreadScreen.StartNewMultiplayerRun's NGame.StartNewMultiplayerRun(..., 10).
            RunState run = RunState.CreateForNewRun(
                players,
                acts.Select(a => a.ToMutable()).ToList(),
                mods,
                mode,
                effectiveCustom,
                asc,
                seed);
#endif

            LocalAiHostNetService net = new LocalAiHostNetService(players[0].NetId);
            net.SetBufferMessages(true);

            // All 4 players live in the same local process (same memory space), so disable redundant
            // network combat-state resync between rooms (prevents black-screen transition stalls & 262KB packet spikes).
            rm.SetUpTest(run, net, disableCombatStateSync: true, shouldSave: false);
            rm.GenerateRooms();

            HybridHostBridge.ClearSoloBotNames();
            for (int s = 1; s < seatCount; s++)
            {
                HybridHostBridge.AssignBotNameForSlot(players[s].NetId, s - 1, preserveExisting: false, cfgOverride: cfg);
            }

            AiPartyRun party = new AiPartyRun(run, net, isHybrid: false);
            Current = party;
            party.SyncAllSeatDynamics(resetMood: true);
            string modeTag = effectiveCustom
                ? $"CUSTOM({mode}, {mods.Count} mod{(mods.Count == 1 ? "" : "s")}) "
                : (effectiveDread ? "DREAD " : "");
            Log.Info($"Launching {seatCount}P AI Co-op {modeTag}run (A{asc}, seed={seed}): {string.Join(" + ", lineup)}");

            // Stop Main Menu BGM/loops cleanly before NRun starts its Act & Combat music
            try
            {
                NGame.Instance.AudioManager?.StopMusic();
                NGame.Instance.AudioManager?.StopAllLoops();
            }
            catch { }

            await NGame.Instance.StartRun(run);
            return null;
        }
        catch (Exception e)
        {
            Log.Error($"LaunchNewRunAsync failed: {e}");
            Current?.Detach();
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    // =========================================================================
    //  SAVE / RESUME — aligned 1-to-1 with vanilla STS2's checkpoint lifecycle
    // =========================================================================
    //
    // Vanilla (v0.111.1 / v0.114.0 / v0.115.0, decompiled) only ever calls SaveManager.SaveRun at:
    //   1. RunManager.EnterMapPointInternal(saveGame: true) — BEFORE RollRoomTypeFor / CreateRoom
    //      (ActModel.PullNextEncounter) / AppendToMapPointHistory  →  "pre-room" save.
    //   2. CombatManager (victory)  →  SaveRun(room) with room.MarkPreFinished()  →  resumes on rewards.
    //   3. EventRoom.OnEventStateChanged (ancient finished)  →  SaveRun(this) pre-finished.
    // Resume (NGame.LoadRun → RunManager.LoadIntoLatestMapCoord, saveGame: false) re-enters the last visited
    // coord and re-runs the roll + PullNextEncounter + AppendToMapPointHistory unless the room is pre-finished.
    // Save & Quit (NPauseMenu.CloseToMenu) does NOT save. BotTheSpire used to save AFTER room entry (from
    // AiSeatCoordinator's [RoomEntered] hook), so each resume re-appended history (+1 floor) and pulled the
    // next encounter. We now snapshot from a SaveManager.SaveRun prefix (installed by SpireDojoRun.Install)
    // at exactly vanilla's checkpoints, and never on room entry / quit.

    private static readonly object SaveWriteLock = new object();
    private static readonly Dictionary<string, long> LastCommittedSaveSeq = new Dictionary<string, long>(StringComparer.Ordinal);
    private static long _saveSeq;

    /// <summary>Monotonic ticket taken on the main thread when a snapshot is captured.</summary>
    internal static long NextSaveSeq() => System.Threading.Interlocked.Increment(ref _saveSeq);

    /// <summary>
    /// Atomically writes <paramref name="json"/> to <paramref name="path"/> unless a newer snapshot (or a delete)
    /// for the same path was already committed. Safe from thread-pool continuations.
    /// </summary>
    internal static bool CommitSaveFile(string path, string json, long seq)
    {
        lock (SaveWriteLock)
        {
            LastCommittedSaveSeq.TryGetValue(path, out long last);
            if (!SavedRunResumeState.ShouldCommitSnapshot(seq, last)) return false;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
            LastCommittedSaveSeq[path] = seq;
            return true;
        }
    }

    /// <summary>Deletes <paramref name="path"/> and drops any still-pending older async writes for it.</summary>
    internal static bool DeleteSaveFile(string path)
    {
        long seq = NextSaveSeq();
        lock (SaveWriteLock)
        {
            LastCommittedSaveSeq[path] = seq;
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    /// <summary>The floor vanilla's Continue card shows (<c>NContinueRunInfo</c>): visited coords + finished acts.</summary>
    internal static int DisplayFloorOf(SerializableRun sr) =>
        SavedRunResumeState.ComputeDisplayFloor(
            sr.MapPointHistory?.Select(l => l?.Count ?? 0).ToList(),
            sr.CurrentActIndex,
            sr.VisitedMapCoords?.Count ?? 0);

    /// <summary>
    /// Repairs a save written by pre-fix BotTheSpire (after room entry): trims the phantom current-act history
    /// entries vanilla's resume path will re-create and rewinds the act's encounter counters they consumed, so the
    /// resumed run lands on the true floor and re-pulls the original Monster/Elite/Boss encounter. No-op on every
    /// vanilla-shaped save, and idempotent (the repaired shape is vanilla-shaped).
    /// </summary>
    internal static SavedRunRepairPlan RepairLegacyPostEntrySave(SerializableRun save, string tag)
    {
        try
        {
            int act = save.CurrentActIndex;
            if (save.MapPointHistory == null || act < 0 || act >= save.MapPointHistory.Count) return default;
            var history = save.MapPointHistory[act];
            if (history == null || history.Count == 0) return default;

            List<SavedRoomCounterKind> kinds = history
                .Select(h => SavedRunResumeState.CounterKindForRoomType(
                    h?.Rooms != null && h.Rooms.Count > 0 ? h.Rooms[0].RoomType.ToString() : null))
                .ToList();
            SerializableRoomSet? rooms = save.Acts != null && act < save.Acts.Count ? save.Acts[act]?.SerializableRooms : null;
            SavedRunRepairPlan plan = SavedRunResumeState.PlanLegacyRepair(
                save.VisitedMapCoords?.Count ?? 0,
                kinds,
                save.PreFinishedRoom != null,
                rooms?.NormalEncountersVisited ?? 0,
                rooms?.EliteEncountersVisited ?? 0,
                rooms?.BossEncountersVisited ?? 0);
            if (plan.IsNoOp) return plan;

            int totalBefore = save.MapPointHistory.Sum(l => l?.Count ?? 0);
            history.RemoveRange(history.Count - plan.HistoryEntriesToTrim, plan.HistoryEntriesToTrim);
            if (rooms != null)
            {
                rooms.NormalEncountersVisited -= plan.NormalEncounterRewind;
                rooms.EliteEncountersVisited -= plan.EliteEncounterRewind;
                rooms.BossEncountersVisited -= plan.BossEncounterRewind;
            }
            Log.Warn($"[{tag}] Repaired legacy post-room-entry save: trimmed {plan.HistoryEntriesToTrim} phantom history entr(ies) " +
                     $"(TotalFloor {totalBefore} -> {save.MapPointHistory.Sum(l => l?.Count ?? 0)}, resumes on Floor {DisplayFloorOf(save)}), " +
                     $"rewound encounters normal -{plan.NormalEncounterRewind} elite -{plan.EliteEncounterRewind} boss -{plan.BossEncounterRewind}.");
            return plan;
        }
        catch (Exception e)
        {
            Log.Warn($"[{tag}] Legacy save repair skipped: {e.Message}");
            return default;
        }
    }

    /// <summary>
    /// Called from the <c>SaveManager.SaveRun</c> Harmony prefix, i.e. at vanilla's exact checkpoints
    /// (pre-room roll, post-combat-victory pre-finished room, finished ancient event).
    /// </summary>
    internal static void OnNativeSaveCheckpoint(AbstractRoom? preFinishedRoom)
    {
        AiPartyRun? party = Current;
        RunManager? rm = RunManager.Instance;
        if (party == null || party._detached || rm == null || !ReferenceEquals(rm.State, party.Run)) return;
        SaveCurrentRun(preFinishedRoom);
    }

    /// <summary>
    /// Snapshots the active AI Party run to BotTheSpire's isolated save file (never clobbers STS2's own
    /// human multiplayer save). Only call at a vanilla checkpoint (see <see cref="OnNativeSaveCheckpoint"/>):
    /// snapshotting after room entry makes every resume skip a floor.
    /// </summary>
    internal static void SaveCurrentRun(AbstractRoom? preFinishedRoom)
    {
        AiPartyRun? party = Current;
        RunManager? rm = RunManager.Instance;
        if (party == null || rm == null || !rm.IsInProgress || party.Run.IsGameOver) return;
        // Native hybrid Steam/ENet runs are already saved by STS2's built-in multiplayer host save.
        if (party.IsHybridMultiplayer) return;
        try
        {
            SerializableRun snap = rm.ToSave(preFinishedRoom);
            long seq = NextSaveSeq();
            int seats = party.SeatCount;
            int act = party.Run.CurrentActIndex + 1;
            int floor = DisplayFloorOf(snap);
            string kind = preFinishedRoom != null ? $"pre-finished {preFinishedRoom.GetType().Name}" : "pre-room";
            string path = SavedRunPath;
            _ = Task.Run(() =>
            {
                try
                {
                    string json = JsonSerializationUtility.ToJson(snap);
                    if (string.IsNullOrWhiteSpace(json)) return;
                    if (CommitSaveFile(path, json, seq))
                    {
                        Log.Info($"[Save] Saved {seats}P AI run (Act {act} Floor {floor}, {kind} checkpoint) -> saved_ai_run.json");
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"[Save] Async write failed: {ex.Message}");
                }
            });
        }
        catch (Exception e)
        {
            Log.Warn($"[Save] Failed to snapshot AI run: {e.Message}");
        }
    }

    public static void DeleteSavedRun()
    {
        try
        {
            if (DeleteSaveFile(SavedRunPath))
            {
                Log.Info("[Save] Cleared saved_ai_run.json");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Save] Failed to delete saved_ai_run.json: {e.Message}");
        }
    }

    public static bool HasSavedAiRun() => TryPeekSavedRun() != null;

    public static AiSavedRunSummary? TryPeekSavedRun()
    {
        try
        {
            ReadSaveResult<SerializableRun>? res = TryReadSavedRunResult();
            if (res == null || !res.Success || res.SaveData == null || res.SaveData.Players == null || res.SaveData.Players.Count < 2)
            {
                return null;
            }
            SerializableRun sr = res.SaveData;
            // Vanilla NContinueRunInfo formula (current-act visited coords + finished acts' history) — the true
            // map position, immune to the phantom history entries legacy post-entry saves accumulated.
            int floor = DisplayFloorOf(sr);
            string lineup = string.Join(" · ", sr.Players.Select(p => Config.FormatCharTitle(p.CharacterId?.Entry)));
            return new AiSavedRunSummary
            {
                Act = sr.CurrentActIndex + 1,
                Floor = Math.Max(1, floor),
                Ascension = sr.Ascension,
                SeatCount = sr.Players.Count,
                LineupSummary = lineup,
#if !STS2_V0111
                IsDread = DreadModeLobbyHelper.IsDreadGameMode(sr.GameMode.ToString()),
#endif
            };
        }
        catch
        {
            return null;
        }
    }

    internal static ReadSaveResult<SerializableRun>? TryReadSavedRunResult()
    {
        try
        {
            if (!File.Exists(SavedRunPath)) return null;
            string json = File.ReadAllText(SavedRunPath);
            ReadSaveResult<SerializableRun> res = JsonSerializationUtility.FromJson<SerializableRun>(json);
            if (!res.Success || res.SaveData == null || res.SaveData.Players == null || res.SaveData.Players.Count < 2)
            {
                return null;
            }
            return res;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Resumes a previously auto-saved AI Party run from <c>saved_ai_run.json</c> using STS2's native
    /// <see cref="RunState.FromSerializable"/> + <see cref="RunManager.InitializeSavedRun"/> + <see cref="NGame.LoadRun"/>.
    /// </summary>
    public static async Task<string?> ContinueSavedRunAsync()
    {
        bool fadedOut = false;
        try
        {
            RunManager rm = RunManager.Instance;
            if (rm == null || NGame.Instance == null)
            {
                return "Game not ready yet.";
            }
            if (rm.IsInProgress)
            {
                return "Exit your current run to the Main Menu first.";
            }
            if (Current != null)
            {
                Current.Detach();
            }
            if (!File.Exists(SavedRunPath))
            {
                return "No saved AI party run found.";
            }

            string json = File.ReadAllText(SavedRunPath);
            ReadSaveResult<SerializableRun> res = JsonSerializationUtility.FromJson<SerializableRun>(json);
            if (!res.Success || res.SaveData == null)
            {
                return $"Saved run file could not be read: {res.ErrorMessage}";
            }

            SerializableRun save = res.SaveData;
            RepairLegacyPostEntrySave(save, "Save");
            RunState run = RunState.FromSerializable(save);
            if (run.Players.Count < 2)
            {
                return "Saved run does not contain AI teammates.";
            }

            // NGame.LoadRun does NOT call Transition.FadeOut/FadeIn (verified in v0.111.1/v0.114.0/v0.115.0 IL).
            // Match vanilla NMainMenu.OnContinueButtonPressedAsync so modals & Main Menu fade cleanly out before run load.
            if (NGame.Instance.Transition != null && GodotObject.IsInstanceValid(NGame.Instance.Transition))
            {
                string? transitionPath = run.Players[0].Character?.CharacterSelectTransitionPath;
                if (!string.IsNullOrEmpty(transitionPath))
                    await NGame.Instance.Transition.FadeOut(0.8f, transitionPath);
                else
                    await NGame.Instance.Transition.FadeOut(0.8f);
                fadedOut = true;
            }

            LocalAiHostNetService net = new LocalAiHostNetService(run.Players[0].NetId);
            net.SetBufferMessages(true);

            rm.State = run;
            rm.InitializeShared(
                net,
                new MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput.PeerInputSynchronizer(net),
                shouldSave: false,
                dailyTime: save.DailyTime,
                startTime: save.StartTime,
                runTime: save.RunTime,
                winTime: save.WinTime,
                numReloads: save.NumReloads + 1);
            rm.InitializeRunLobby(
                net,
                run,
                run.Players.Select(p => new MegaCrit.Sts2.Core.Entities.Multiplayer.RunLobbyPlayer
                {
                    id = p.NetId,
                    isModded = true,
                }));
            if (rm.CombatStateSynchronizer != null)
            {
                rm.CombatStateSynchronizer.IsDisabled = true;
            }
            rm.InitializeSavedRun(save);

            HybridHostBridge.ClearSoloBotNames();
            for (int s = 1; s < run.Players.Count; s++)
            {
                HybridHostBridge.AssignBotNameForSlot(run.Players[s].NetId, s - 1, preserveExisting: false);
            }

            AiPartyRun party = new AiPartyRun(run, net, isHybrid: false);
            Current = party;
            party.SyncAllSeatDynamics(resetMood: true);
            Entry.NotifyRunResumed();
            Log.Info($"[Save] Resuming {run.Players.Count}P AI Co-op run (Act {run.CurrentActIndex + 1} Floor {DisplayFloorOf(save)}, " +
                     $"{(save.PreFinishedRoom != null ? "pre-finished room" : "pre-room")} checkpoint, history={run.TotalFloor}, A{run.AscensionLevel})!");

            try
            {
                NGame.Instance.AudioManager?.StopMusic();
                NGame.Instance.AudioManager?.StopAllLoops();
            }
            catch { }

            await NGame.Instance.LoadRun(run, save.PreFinishedRoom);
            if (fadedOut && NGame.Instance.Transition != null && GodotObject.IsInstanceValid(NGame.Instance.Transition))
            {
                BotTheSpire.Ui.BotHubOverlay.Instance?.Close();
                await NGame.Instance.Transition.FadeIn(0.8f, "res://materials/transitions/fade_transition_mat.tres");
                fadedOut = false;
            }
            return null;
        }
        catch (Exception e)
        {
            if (fadedOut && NGame.Instance?.Transition != null && GodotObject.IsInstanceValid(NGame.Instance.Transition))
            {
                try { await NGame.Instance.Transition.FadeIn(0.3f, "res://materials/transitions/fade_transition_mat.tres"); } catch { }
            }
            Log.Error($"ContinueSavedRunAsync failed: {e}");
            Current?.Detach();
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    private void OnHostSyncBroadcast()
    {
        if (_detached) return;
        for (int s = 0; s < Clients.Length; s++)
        {
            AiVirtualClient? client = Clients[s];
            if (client == null) continue;
            SerializablePlayer snapshot = client.Player.ToSerializable();
            Callable.From(() =>
            {
                if (_detached) return;
                client.SendPlayerData(snapshot);
            }).CallDeferred();
        }
    }

    public void RelayReadyToBeginEnemyTurn()
    {
        if (_detached) return;
        Callable.From(() =>
        {
            if (_detached || !CombatManager.Instance.IsInProgress) return;
            for (int s = 0; s < Clients.Length; s++)
            {
                AiVirtualClient? c = Clients[s];
                if (c != null)
                {
                    c.SendAction(new ReadyToBeginEnemyTurnAction(c.Player));
                }
            }
        }).CallDeferred();
    }

    public void Detach()
    {
        if (_detached) return;
        bool wasAfk = IsLocalSeatAfkAutopilot;
        IsLocalSeatAfkAutopilot = false;
        LocalSeatLastActionText = "Human";
        _detached = true;
        if (wasAfk)
        {
            try
            {
                LocalSeatAfkAutopilotChanged?.Invoke(false);
            }
            catch { }
        }
        LocalSeatAfkAutopilotChanged = null;
        if (Net is LocalAiHostNetService localNet)
        {
            localNet.SyncPlayerDataBroadcast -= _onSyncBroadcast;
            HybridHostBridge.ClearSoloBotNames();
        }
        else if (Net is NetHostGameService)
        {
            HybridHostBridge.SyncPlayerDataBroadcast -= _onSyncBroadcast;
        }
        PendingChoices.Clear();
        PendingMendTarget.Clear();
        ActiveCardReward.Clear();
        CardRewardAlternatives.Clear();
        try { BotTheSpire.Ui.OverlayHostStack.DetachFromRun(); } catch { }
        _seatPersonalityOverrides.Clear();
        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }
        Entry.Coordinator?.Superlatives.Reset();
        Log.Info("AiPartyRun detached cleanly.");
    }
}
