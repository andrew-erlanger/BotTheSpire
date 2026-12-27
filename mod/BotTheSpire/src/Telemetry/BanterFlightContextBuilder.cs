using System;
using System.Collections.Generic;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.Driver;
using BotTheSpire.Net;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Live STS2 runtime context extractor for <see cref="BanterFlightRecorder"/>.
/// Kept separate from <see cref="BanterFlightRecorder"/> so the flight recorder stays 100% Pure-C#
/// (linkable directly into <c>BotTheSpire.Tests</c>).
/// </summary>
public static class BanterFlightContextBuilder
{
    private static readonly PropertyInfo? RunRngProp = typeof(RunState).GetProperty("Rng");

    public static BanterFlightContext CaptureLive(
        int seat = -1,
        AiPartyRun? party = null,
        RunState? run = null,
        string? speakerOverride = null,
        string? characterOverride = null,
        string? personalityOverride = null,
        string? screenOverride = null)
    {
        try
        {
            AiPartyRun? liveParty = party ?? AiPartyRun.Current;
            RunState? liveRun = run ?? liveParty?.Run ?? (RunManager.Instance != null && RunManager.Instance.IsInProgress ? RunManager.Instance.State : null);

            string runSeed = ExtractRunSeed(liveRun);
            int act = liveRun != null ? Math.Max(1, liveRun.CurrentActIndex + 1) : 0;
            int floor = liveRun != null ? Math.Max(0, liveRun.TotalFloor) : 0;
            AbstractRoom? room = liveRun?.CurrentRoom;
            string roomName = room?.GetType().Name ?? "None";

            CombatState? cs = (CombatManager.Instance != null && CombatManager.Instance.IsInProgress)
                ? CombatManager.Instance.DebugOnlyGetState()
                : null;
            int round = cs?.RoundNumber ?? 0;
            string screen = !string.IsNullOrWhiteSpace(screenOverride)
                ? screenOverride!
                : ResolveScreenToken(liveRun, cs);

            Player? seatPlayer = (liveRun != null && seat >= 0 && seat < liveRun.Players.Count)
                ? liveRun.Players[seat]
                : (liveRun != null && liveRun.Players.Count > 0 ? liveRun.Players[0] : null);

            string character = !string.IsNullOrWhiteSpace(characterOverride)
                ? Config.FormatCharTitle(characterOverride)
                : (seatPlayer != null ? Config.FormatCharTitle(seatPlayer.Character?.Id.Entry) : "");

            string speaker = !string.IsNullOrWhiteSpace(speakerOverride)
                ? speakerOverride!
                : (liveParty != null && seat >= 0 && liveParty.IsAiSeat(seat)
                    ? liveParty.GetSeatDisplayName(seat)
                    : (seat >= 0 ? $"S{seat}/{character}" : character));

            string personality = !string.IsNullOrWhiteSpace(personalityOverride)
                ? personalityOverride!
                : (liveParty != null && seat >= 0 && liveParty.IsAiSeat(seat)
                    ? liveParty.GetSeatPersonality(seat)
                    : "");

            int insanity = Entry.Config?.EffectiveBotInsanityLevel ?? Config.BotInsanityDefault;

            int hp = seatPlayer?.Creature?.CurrentHp ?? 0;
            int maxHp = seatPlayer?.Creature?.MaxHp ?? 0;
            int gold = seatPlayer?.Gold ?? 0;
            int incomingDmg = (cs != null && seatPlayer != null) ? EstimateIncomingDamage(cs, seatPlayer) : 0;

            double hawkesIntensity = 0.0;
            string paretoTier = "Calm";
            if (seat >= 0 && seat < BotHumanDynamics.MaxSeats)
            {
                BotHumanDynamics dyn = BotHumanDynamics.Shared;
                hawkesIntensity = dyn.Hawkes.GetIntensity(seat);
                paretoTier = dyn.GetSeat(seat).LastImpulse.Tier.ToString();
            }

            return new BanterFlightContext
            {
                RunSeed = runSeed,
                Act = act,
                Floor = floor,
                Room = roomName,
                Round = round,
                Screen = screen,
                Seat = seat,
                Speaker = speaker,
                Character = character,
                Personality = personality,
                InsanityLevel = insanity,
                Hp = hp,
                MaxHp = maxHp,
                IncomingDmg = incomingDmg,
                Gold = gold,
                HawkesIntensity = hawkesIntensity,
                ParetoTier = paretoTier,
            };
        }
        catch
        {
            return new BanterFlightContext
            {
                Seat = seat,
                Speaker = speakerOverride ?? "",
                Character = characterOverride ?? "",
                Personality = personalityOverride ?? "",
                Screen = screenOverride ?? "UNKNOWN",
                InsanityLevel = Entry.Config?.EffectiveBotInsanityLevel ?? Config.BotInsanityDefault,
                ParetoTier = "Calm",
            };
        }
    }

    private static string ResolveScreenToken(RunState? run, CombatState? cs)
    {
        try
        {
            if (NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance) && NMapScreen.Instance.IsOpen)
            {
                return "MAP";
            }
        }
        catch { }

        if (cs != null) return "COMBAT";
        AbstractRoom? room = run?.CurrentRoom;
        if (room is RestSiteRoom) return "REST";
        if (room is MerchantRoom) return "SHOP";
        if (room is EventRoom) return "EVENT";
        if (room is TreasureRoom) return "TREASURE";
        if (room is CombatRoom) return "COMBAT";
        return room != null ? room.GetType().Name.ToUpperInvariant() : "MENU";
    }

    private static string ExtractRunSeed(RunState? run)
    {
        if (run == null) return "";
        try
        {
            object? rng = RunRngProp?.GetValue(run);
            if (rng != null)
            {
                PropertyInfo? seedProp = rng.GetType().GetProperty("StringSeed") ?? rng.GetType().GetProperty("Seed");
                object? val = seedProp?.GetValue(rng);
                if (val != null)
                {
                    string s = val.ToString() ?? "";
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
            }
        }
        catch { }
        return "";
    }

    private static int EstimateIncomingDamage(CombatState cs, Player player)
    {
        try
        {
            int total = 0;
            Creature[] targetArr = { player.Creature };
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature enemy = cs.Enemies[i];
                if (enemy == null || !enemy.IsAlive || enemy.Monster?.NextMove?.Intents == null) continue;
                IReadOnlyList<AbstractIntent> intents = enemy.Monster.NextMove.Intents;
                for (int k = 0; k < intents.Count; k++)
                {
                    if (intents[k] is AttackIntent atk)
                    {
                        try
                        {
                            int dmg = atk.GetTotalDamage(targetArr, enemy);
                            if (dmg > 0) total += dmg;
                        }
                        catch { }
                    }
                }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }
}
