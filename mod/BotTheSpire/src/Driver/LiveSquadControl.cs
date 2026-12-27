using System;
using System.Collections.Generic;
using BotTheSpire.Brain;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.Net;
using BotTheSpire.Ui;

namespace BotTheSpire.Driver;

/// <summary>
/// Single authoritative writer for live in-run and global squad mutations:
///   - Quick Presets (<c>👑 GM</c>, <c>⚖ Balanced</c>, <c>🔥 Wild</c>) reset BOTH <c>T</c> and <c>ε</c>
///   - Independent <c>Bot Temperature (T)</c>, <c>Max Regret Cap (ε)</c>, &amp; Banter level (L1–L5, talk &amp; doodles only)
///   - Per-seat personality edits (Hybrid uses real <c>Player.NetId</c> + <c>SetBotOcean</c>; Solo+Bots uses run-local override)
///   - Immediate <see cref="BotHumanDynamics.Shared"/> <c>ConfigureSeat</c> + <see cref="AiSeatCoordinator.NotifyLiveConfigChanged"/>
///   - Explicit promotion of live lineup back to <c>Config.AiPersonalities</c> defaults
///   - Workshop-safe (zero QA symbols).
/// </summary>
public static class LiveSquadControl
{
    public static bool CanEdit =>
        AiPartyRun.Current is AiPartyRun p
        && !BubbleSyncProtocol.IsClientDisplayMode
        && !p.Run.IsGameOver;

    public static void SetSkillTier(Config cfg, string configPath, SquadSkillTier tier)
    {
        (float temp, int chaos) = SquadSkillMath.Values(tier);
        cfg.BotTemperature = temp;
        cfg.PersonalityChaos = chaos;
        cfg.Save(configPath);
        Entry.Coordinator?.NotifyLiveConfigChanged(abortPendingTelegraph: chaos == BotSoul.ChaosOff);
        Log.Info($"[LiveSquad] Preset -> {tier} (T={temp:0.00}, ε={SquadSkillMath.FormatRegretCapLabel(chaos)})");
        NotifyAll();
    }

    public static void SetTemperature(Config cfg, string configPath, float temp)
    {
        float norm = SquadSkillMath.NormalizeTemp(temp);
        cfg.BotTemperature = norm;
        cfg.Save(configPath);
        int effective = cfg.EffectivePersonalityChaos;
        Entry.Coordinator?.NotifyLiveConfigChanged(abortPendingTelegraph: effective == BotSoul.ChaosOff);
        Log.Info($"[LiveSquad] Temperature -> T={norm:0.00} (ε={SquadSkillMath.FormatRegretCapLabel(effective)})");
        NotifyAll();
    }

    public static void SetChaos(Config cfg, string configPath, int chaos)
    {
        int norm = BotSoul.NormalizePersonalityChaos(chaos);
        cfg.PersonalityChaos = norm;
        cfg.Save(configPath);
        int effective = cfg.EffectivePersonalityChaos;
        Entry.Coordinator?.NotifyLiveConfigChanged(abortPendingTelegraph: effective == BotSoul.ChaosOff);
        Log.Info($"[LiveSquad] Max Regret Cap -> ε={SquadSkillMath.FormatRegretCapLabel(norm)} (T={cfg.BotTemperature:0.00})");
        NotifyAll();
    }

    public static void SetBanter(Config cfg, string configPath, int level)
    {
        int clamped = BotInsanityDisplay.ClampLevel(level);
        cfg.BotInsanityLevel = clamped;
        cfg.Save(configPath);
        Log.Info($"[LiveSquad] Banter -> {BotInsanityDisplay.FormatBadge(clamped)}");
        NotifyAll();
    }

    public static bool SetSeatPersonality(int seat, string personality)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || BubbleSyncProtocol.IsClientDisplayMode || party.Run.IsGameOver)
        {
            return false;
        }
        if (!party.IsAiSeat(seat) || seat < 0 || seat >= party.Run.Players.Count)
        {
            return false;
        }

        string norm = BotPersonality.Normalize(personality);
        string ocean = BotSoul.CanonicalOceanForPersonality(norm);

        if (party.IsHybridMultiplayer)
        {
            ulong? realNetId = SeatPersonalityResolver.ResolveRealNetId(isAiSeat: true, party.Run.Players[seat].NetId);
            if (!realNetId.HasValue)
            {
                return false;
            }
            HybridHostBridge.SetBotPersonality(realNetId.Value, norm);
            HybridHostBridge.SetBotOcean(realNetId.Value, ocean, norm);
        }
        else
        {
            party.SetSeatPersonalityOverride(seat, norm);
        }

        BotHumanDynamics.Shared.ConfigureSeat(seat, new BotSoul(norm, ocean, party.GetSeatQuirk(seat)), resetMood: false);
        Entry.Coordinator?.NotifyLiveConfigChanged(abortPendingTelegraph: false);
        Log.Info($"[LiveSquad] S{seat} -> {norm} (hybrid={party.IsHybridMultiplayer})");
        NotifyAll();
        return true;
    }

    public static bool HasDirtyLineupOverrides(Config cfg, AiPartyRun? party)
    {
        if (party == null || party.AiSeats.Count == 0) return false;
        cfg.EnsureSeatSoulArrays();
        foreach (int seat in party.AiSeats)
        {
            if (seat < 0 || seat >= party.Run.Players.Count) continue;
            int botSlot = party.IsHybridMultiplayer ? HybridHostBridge.BotSlotIndex(party.Run.Players[seat].NetId) : -1;
            int slotIdx = SeatPersonalityResolver.ResolveSlotIndexForPromote(party.IsHybridMultiplayer, botSlot, seat);
            if (slotIdx < 0 || slotIdx >= cfg.AiPersonalities.Length) continue;
            string cur = BotPersonality.Normalize(party.GetSeatPersonality(seat));
            string def = BotPersonality.Normalize(cfg.AiPersonalities[slotIdx]);
            if (!string.Equals(cur, def, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public static string PromoteSquadToDefault(Config cfg, string configPath)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || BubbleSyncProtocol.IsClientDisplayMode) return "";
        cfg.EnsureSeatSoulArrays();
        List<string> saved = new List<string>(party.AiSeats.Count);
        foreach (int seat in party.AiSeats)
        {
            if (seat < 0 || seat >= party.Run.Players.Count) continue;
            int botSlot = party.IsHybridMultiplayer ? HybridHostBridge.BotSlotIndex(party.Run.Players[seat].NetId) : -1;
            int slotIdx = SeatPersonalityResolver.ResolveSlotIndexForPromote(party.IsHybridMultiplayer, botSlot, seat);
            if (slotIdx < 0 || slotIdx >= cfg.AiPersonalities.Length) continue;
            string p = BotPersonality.Normalize(party.GetSeatPersonality(seat));
            cfg.AiPersonalities[slotIdx] = p;
            cfg.SeatOceans[slotIdx] = BotSoul.CanonicalOceanForPersonality(p);
            saved.Add($"S{seat} {BotPersonalityDisplay.Normalize(p)}");
        }
        cfg.Save(configPath);
        string summary = string.Join(", ", saved);
        Log.Info($"[LiveSquad] Saved defaults: {summary}");
        NotifyAll();
        return summary;
    }

    public static string ApplyPreset(Config cfg, string configPath, Sts2Theme.SquadPreset preset)
    {
        int normChaos = BotSoul.NormalizePersonalityChaos(preset.Chaos);
        float normTemp = SquadSkillMath.NormalizeTemp(preset.Temperature);
        bool isGm = normTemp <= BotPersonalityDisplay.PureGmTempEpsilon && normChaos == BotSoul.ChaosOff;
        cfg.BotTemperature = isGm ? SquadSkillMath.PureGmTemp : normTemp;
        cfg.PersonalityChaos = normChaos;
        cfg.TrashTalkLevel = preset.TrashTalkLevel;
        cfg.EnsureSeatSoulArrays();
        for (int i = 0; i < 3 && i < preset.Personalities.Length; i++)
        {
            string p = BotPersonality.Normalize(preset.Personalities[i]);
            cfg.AiPersonalities[i] = p;
            cfg.SeatOceans[i] = BotSoul.CanonicalOceanForPersonality(p);
        }
        cfg.Save(configPath);

        string summary;
        AiPartyRun? party = AiPartyRun.Current;
        if (party != null && !BubbleSyncProtocol.IsClientDisplayMode && !party.Run.IsGameOver)
        {
            List<string> applied = new List<string>(party.AiSeats.Count);
            for (int k = 0; k < party.AiSeats.Count; k++)
            {
                int seat = party.AiSeats[k];
                if (seat < 0 || seat >= party.Run.Players.Count) continue;
                string p = k < preset.Personalities.Length
                    ? BotPersonality.Normalize(preset.Personalities[k])
                    : BotPersonality.Balanced;
                string ocean = BotSoul.CanonicalOceanForPersonality(p);
                if (party.IsHybridMultiplayer)
                {
                    ulong? realNetId = SeatPersonalityResolver.ResolveRealNetId(isAiSeat: true, party.Run.Players[seat].NetId);
                    if (realNetId.HasValue)
                    {
                        HybridHostBridge.SetBotPersonality(realNetId.Value, p);
                        HybridHostBridge.SetBotOcean(realNetId.Value, ocean, p);
                    }
                }
                else
                {
                    party.SetSeatPersonalityOverride(seat, p);
                }
                BotHumanDynamics.Shared.ConfigureSeat(seat, new BotSoul(p, ocean, party.GetSeatQuirk(seat)), resetMood: false);
                applied.Add($"S{seat} {p}");
            }
            Entry.Coordinator?.NotifyLiveConfigChanged(abortPendingTelegraph: isGm);
            summary = $"{preset.ShortLabel} → {string.Join(", ", applied)} (this run + defaults)";
        }
        else
        {
            summary = preset.FullLabel;
        }

        Log.Info($"[LiveSquad] Preset -> {summary}");
        NotifyAll();
        return summary;
    }

    public static void NotifyAll()
    {
        Entry.Overlay?.RefreshFromExternalConfig();
        Entry.OptionsOverlay?.RefreshIfVisible();
        Entry.BotHub?.RefreshIfVisible();
        NativeLobbyBotPanel.Instance?.RefreshNow();
    }
}
