#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace BotTheSpire.DevApi;

/// <summary>
/// Composable orthogonal live-game test staging endpoint (<c>POST /v1/dev/stage</c>).
/// Executes <c>config</c> -> <c>room_jump</c> -> <c>party_patch</c> -> <c>combat_patch</c>
/// deterministically in a single atomic call, reusing <see cref="DevSessionController"/> and
/// <see cref="DevScenarioLoader"/> primitives. Strictly <c>#if !WORKSHOP_BUILD</c>.
/// </summary>
public static class DevStageController
{
    public static async Task<DevApiCallResult> StageAsync(
        string bodyJson,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        DevStageParseResult parsed = DevStageSpec.Parse(bodyJson);
        if (!parsed.Ok || parsed.Request == null)
        {
            return Err(
                parsed.HttpStatus,
                parsed.ErrorCode ?? DevApiErrorCodes.InvalidArgument,
                parsed.ErrorMessage ?? "Invalid stage request.");
        }

        DevStageRequest req = parsed.Request;
        var applied = new List<string>(12);

        // 1. config (works outside or inside a run; persist defaults to false inside DevConfigPatchHelper)
        if (req.ConfigJson != null)
        {
            DevApiCallResult cfgRes = await runOnMainAsync(() =>
                Task.FromResult(DevSessionController.ApplyConfigPatch(req.ConfigJson, getFrameSeq()))).ConfigureAwait(false);
            if (!cfgRes.Ok) return cfgRes;
            applied.Add("config");
        }

        bool actSetByRoomJump = false;

        // 2. room_jump
        if (req.RoomJump != null)
        {
            DevStageRoomJump rj = req.RoomJump;
            (RoomType roomType, MapPointType pointType, bool isCombat) = ResolveRoomTypes(rj.Room);

            DevApiCallResult jumpRes = await runOnMainAsync(async () =>
            {
                RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
                if (!inRun || run == null || rm == null)
                {
                    return Err(409, DevApiErrorCodes.NotInRun, "room_jump requires an active run.");
                }

                // Resolve model BEFORE tearing down current room/screens so invalid IDs fail cleanly.
                AbstractModel? model = null;
                if (!string.IsNullOrEmpty(rj.EncounterId))
                {
                    EncounterModel? enc = ModelDb.AllEncounters?.FirstOrDefault(
                        e => string.Equals(e.Id.Entry, rj.EncounterId, StringComparison.OrdinalIgnoreCase));
                    if (enc == null)
                        return Err(400, DevApiErrorCodes.InvalidArgument, $"Unknown encounter_id '{rj.EncounterId}'.");
                    model = enc.ToMutable();
                }
                else if (!string.IsNullOrEmpty(rj.EventId))
                {
                    EventModel? ev = ModelDb.AllEvents?.FirstOrDefault(
                        e => string.Equals(e.Id.Entry, rj.EventId, StringComparison.OrdinalIgnoreCase));
                    if (ev == null)
                        return Err(400, DevApiErrorCodes.InvalidArgument, $"Unknown event_id '{rj.EventId}'.");
                    model = ev.ToMutable();
                }

                DevScenarioLoader.ResetSynchronizersForActJump(rm, run);

                if (rj.ActIndex.HasValue && run.Acts != null && run.Acts.Count > 0)
                {
                    int targetAct = Math.Clamp(rj.ActIndex.Value, 0, run.Acts.Count - 1);
                    actSetByRoomJump = true;
                    if (targetAct != run.CurrentActIndex)
                    {
                        rm.ClearScreens();
                        await rm.ExitCurrentRooms();
                        await rm.SetActInternal(targetAct);
                        applied.Add($"act_index={targetAct}");
                    }
                }

                if (model == null && roomType == RoomType.Boss && run.Acts != null && run.CurrentActIndex >= 0 && run.CurrentActIndex < run.Acts.Count)
                {
                    ActModel act = run.Acts[run.CurrentActIndex];
                    EncounterModel? bossEnc = act.BossEncounter ?? act.AllBossEncounters?.FirstOrDefault();
                    if (bossEnc != null) model = bossEnc.ToMutable();
                }

                rm.ClearScreens();
                if (roomType == RoomType.Boss && run.Map?.BossMapPoint != null)
                {
                    await rm.EnterMapCoordDebug(
                        run.Map.BossMapPoint.coord,
                        RoomType.Boss,
                        MapPointType.Boss,
                        model,
                        showTransition: false);
                }
                else
                {
                    await rm.EnterRoomDebug(roomType, pointType, model, showTransition: false);
                }

                applied.Add($"room_jump={rj.Room}");
                return Ok(null);
            }).ConfigureAwait(false);
            if (!jumpRes.Ok) return jumpRes;

            if (isCombat)
            {
                DevApiCallResult waited = await DevScenarioLoader.WaitForCombatReadyAsync(req.TimeoutMs, runOnMainAsync).ConfigureAwait(false);
                if (!waited.Ok) return waited;
            }
            else
            {
                await DevScenarioLoader.WaitForRoomIdleAsync(req.TimeoutMs, runOnMainAsync).ConfigureAwait(false);
            }

            if (rj.Room == "shop" && rj.OpenShop == true)
            {
                await runOnMainAsync(() =>
                {
                    NMerchantRoom? mr = NRun.Instance?.MerchantRoom;
                    if (mr != null && GodotObject.IsInstanceValid(mr))
                    {
                        mr.OpenInventory();
                        applied.Add("shop_open=true");
                    }
                    return Task.FromResult(Ok(null));
                }).ConfigureAwait(false);
            }
        }

        // 3. party_patch (works in any room)
        if (req.PartyPatch != null)
        {
            DevStagePartyPatch pp = req.PartyPatch;
            DevApiCallResult partyRes = await runOnMainAsync(async () =>
            {
                RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
                if (!inRun || run == null || rm == null)
                {
                    return Err(409, DevApiErrorCodes.NotInRun, "party_patch requires an active run.");
                }
                Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
                if (lp == null)
                {
                    return Err(409, DevApiErrorCodes.NotReady, "Local player unavailable.");
                }

                // Validate relic/potion IDs before applying mutations.
                List<RelicModel>? relicsToAdd = null;
                if (pp.AddRelics != null)
                {
                    relicsToAdd = new List<RelicModel>(pp.AddRelics.Count);
                    foreach (string id in pp.AddRelics)
                    {
                        RelicModel? model = ModelDb.AllRelics?.FirstOrDefault(r => string.Equals(r.Id.Entry, id, StringComparison.OrdinalIgnoreCase));
                        if (model == null)
                            return Err(400, DevApiErrorCodes.InvalidArgument, $"Unknown relic id '{id}'.");
                        relicsToAdd.Add(model);
                    }
                }
                List<PotionModel>? potionsToAdd = null;
                if (pp.AddPotions != null)
                {
                    potionsToAdd = new List<PotionModel>(pp.AddPotions.Count);
                    foreach (string id in pp.AddPotions)
                    {
                        PotionModel? model = ModelDb.AllPotions?.FirstOrDefault(p => string.Equals(p.Id.Entry, id, StringComparison.OrdinalIgnoreCase));
                        if (model == null)
                            return Err(400, DevApiErrorCodes.InvalidArgument, $"Unknown potion id '{id}'.");
                        potionsToAdd.Add(model);
                    }
                }

                if (pp.ActIndex.HasValue && !actSetByRoomJump && run.Acts != null && run.Acts.Count > 0)
                {
                    int targetAct = Math.Clamp(pp.ActIndex.Value, 0, run.Acts.Count - 1);
                    if (targetAct != run.CurrentActIndex)
                    {
                        DevScenarioLoader.ResetSynchronizersForActJump(rm, run);
                        rm.ClearScreens();
                        await rm.ExitCurrentRooms();
                        await rm.SetActInternal(targetAct);
                        applied.Add($"act_index={targetAct}");
                    }
                }

                if (pp.Gold.HasValue)
                {
                    await DevScenarioLoader.SetPlayerGoldAsync(lp, pp.Gold.Value);
                    applied.Add($"gold={lp.Gold}");
                }
                if (pp.PlayerMaxHp.HasValue)
                {
                    await CreatureCmd.SetMaxHp(lp.Creature, pp.PlayerMaxHp.Value);
                    applied.Add($"player_max_hp={lp.Creature.MaxHp}");
                }
                if (pp.PlayerHp.HasValue)
                {
                    int hp = Math.Clamp(pp.PlayerHp.Value, 1, Math.Max(1, lp.Creature.MaxHp));
                    await CreatureCmd.SetCurrentHp(lp.Creature, hp);
                    applied.Add($"player_hp={lp.Creature.CurrentHp}");
                }

                bool patchedHp = pp.PlayerHp.HasValue || pp.PlayerMaxHp.HasValue;
                if (pp.AllyHpPct.HasValue)
                {
                    for (int seat = 1; seat < run.Players.Count; seat++)
                    {
                        Player ally = run.Players[seat];
                        int target = Math.Clamp((int)MathF.Round(ally.Creature.MaxHp * pp.AllyHpPct.Value), 1, Math.Max(1, ally.Creature.MaxHp));
                        await CreatureCmd.SetCurrentHp(ally.Creature, target);
                        patchedHp = true;
                    }
                    applied.Add($"ally_hp_pct={pp.AllyHpPct.Value:0.##}");
                }
                if (pp.AllyHp != null)
                {
                    await ApplyAllyHpMapAsync(run, pp.AllyHp);
                    patchedHp = true;
                    applied.Add($"ally_hp(x{pp.AllyHp.Count})");
                }

                if (relicsToAdd != null)
                {
                    foreach (RelicModel r in relicsToAdd)
                    {
                        await RelicCmd.Obtain(r.ToMutable(), lp, -1);
                    }
                    applied.Add($"add_relics(x{relicsToAdd.Count})");
                }
                if (potionsToAdd != null)
                {
                    int procured = 0;
                    foreach (PotionModel p in potionsToAdd)
                    {
                        int emptySlot = FindEmptyPotionSlot(lp);
                        if (emptySlot < 0) break;
                        await PotionCmd.TryToProcure(p.ToMutable(), lp, emptySlot);
                        procured++;
                    }
                    applied.Add($"add_potions(x{procured})");
                }

                if (patchedHp && run.CurrentRoom is RestSiteRoom)
                {
                    Entry.TutorController?.InvalidateCacheForDevApi();
                }

                return Ok(null);
            }).ConfigureAwait(false);
            if (!partyRes.Ok) return partyRes;
        }

        // 4. combat_patch (requires active combat)
        if (req.CombatPatch != null)
        {
            DevStageCombatPatch cp = req.CombatPatch;
            // Wait until Battle Start finishes initializing player energy and opening hand before mutating.
            DevApiCallResult playReady = await DevScenarioLoader.WaitForCombatPlayPhaseAsync(req.TimeoutMs, runOnMainAsync).ConfigureAwait(false);
            if (!playReady.Ok) return playReady;

            DevApiCallResult combatRes = await runOnMainAsync(async () =>
            {
                RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
                CombatManager? cm = CombatManager.Instance;
                CombatState? cs = (inRun && cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
                if (!inRun || run == null || cs == null)
                {
                    return Err(409, DevApiErrorCodes.NotInCombat, "combat_patch requires an active combat.");
                }
                Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
                if (lp == null || lp.PlayerCombatState == null)
                {
                    return Err(409, DevApiErrorCodes.NotReady, "Local PlayerCombatState unavailable.");
                }

                List<CardModel>? cardsToAdd = null;
                if (cp.AddHandCards != null)
                {
                    cardsToAdd = new List<CardModel>(cp.AddHandCards.Count);
                    foreach (string id in cp.AddHandCards)
                    {
                        CardModel? model = ModelDb.AllCards?.FirstOrDefault(c => string.Equals(c.Id.Entry, id, StringComparison.OrdinalIgnoreCase));
                        if (model == null)
                            return Err(400, DevApiErrorCodes.InvalidArgument, $"Unknown card id '{id}'.");
                        cardsToAdd.Add(model);
                    }
                }

                if (cp.PlayerMaxHp.HasValue)
                {
                    await CreatureCmd.SetMaxHp(lp.Creature, cp.PlayerMaxHp.Value);
                    applied.Add($"combat.player_max_hp={lp.Creature.MaxHp}");
                }
                if (cp.PlayerHp.HasValue)
                {
                    int hp = Math.Clamp(cp.PlayerHp.Value, 1, Math.Max(1, lp.Creature.MaxHp));
                    await CreatureCmd.SetCurrentHp(lp.Creature, hp);
                    applied.Add($"combat.player_hp={lp.Creature.CurrentHp}");
                }
                if (cp.ClearBlock == true)
                {
                    await DevScenarioLoader.SetCreatureBlockAsync(lp.Creature, 0);
                    applied.Add("combat.clear_block=true");
                }
                if (cp.PlayerBlock.HasValue)
                {
                    await DevScenarioLoader.SetCreatureBlockAsync(lp.Creature, cp.PlayerBlock.Value);
                    applied.Add($"combat.player_block={lp.Creature.Block}");
                }
                if (cp.PlayerEnergy.HasValue)
                {
                    await PlayerCmd.SetEnergy(cp.PlayerEnergy.Value, lp);
                    applied.Add($"combat.player_energy={lp.PlayerCombatState.Energy}");
                }
                if (cp.AllyHp != null)
                {
                    await ApplyAllyHpMapAsync(run, cp.AllyHp);
                    applied.Add($"combat.ally_hp(x{cp.AllyHp.Count})");
                }

                List<Creature> livingEnemies = DevScenarioLoader.GetLivingEnemies(cs);
                if (cp.EnemyHp.HasValue)
                {
                    foreach (Creature enemy in livingEnemies)
                    {
                        await DevScenarioLoader.SetEnemyHpAsync(enemy, cp.EnemyHp.Value);
                    }
                    applied.Add($"combat.enemy_hp={cp.EnemyHp.Value}(x{livingEnemies.Count})");
                }
                if (cp.EnemyHpByIndex != null)
                {
                    foreach (var kv in cp.EnemyHpByIndex)
                    {
                        if (kv.Key >= 0 && kv.Key < livingEnemies.Count)
                        {
                            await DevScenarioLoader.SetEnemyHpAsync(livingEnemies[kv.Key], kv.Value);
                        }
                    }
                    applied.Add($"combat.enemy_hp_by_index(x{cp.EnemyHpByIndex.Count})");
                }
                if (cp.EnemyIntentDamage.HasValue)
                {
                    int dmg = cp.EnemyIntentDamage.Value;
                    List<Creature> targets = DevScenarioLoader.GetLivingEnemies(cs);
                    foreach (Creature enemy in targets)
                    {
                        if (enemy.Monster == null) continue;
                        if (dmg == 0)
                        {
                            enemy.Monster.SetMoveImmediate(
                                new MoveState("DEV_STAGE_PASS", _ => Task.CompletedTask, Array.Empty<AbstractIntent>()),
                                forceTransition: true);
                        }
                        else
                        {
                            int dmgCap = dmg;
                            var intent = new SingleAttackIntent(dmgCap);
                            enemy.Monster.SetMoveImmediate(
                                new MoveState(
                                    "DEV_STAGE_ATTACK",
                                    async victimList =>
                                    {
                                        await CreatureCmd.Damage(
                                            new ThrowingPlayerChoiceContext(),
                                            victimList,
                                            dmgCap,
                                            ValueProp.Move,
                                            enemy);
                                    },
                                    intent),
                                forceTransition: true);
                        }
                    }
                    applied.Add($"combat.enemy_intent_damage={dmg}(x{targets.Count})");
                }
                if (cp.ClearHand == true)
                {
                    List<CardModel> existingHand = lp.PlayerCombatState.Hand.Cards.ToList();
                    if (existingHand.Count > 0)
                    {
                        await CardPileCmd.RemoveFromCombat(existingHand, skipVisuals: true);
                    }
                    applied.Add($"combat.clear_hand=true(x{existingHand.Count})");
                }
                if (cardsToAdd != null)
                {
                    foreach (CardModel c in cardsToAdd)
                    {
                        // Create directly on CombatState (NOT RunState) so EndTurn FlushPlayerHand succeeds.
                        CardModel created = cs.CreateCard(c, lp);
                        await CardPileCmd.AddGeneratedCardToCombat(created, PileType.Hand, lp, CardPilePosition.Top);
                    }
                    applied.Add($"combat.add_hand_cards(x{cardsToAdd.Count})");
                }

                return Ok(null);
            }).ConfigureAwait(false);
            if (!combatRes.Ok) return combatRes;
        }

        // Build final composite response snapshot on main thread.
        return await runOnMainAsync(() =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
            CombatManager? cm = CombatManager.Instance;
            CombatState? cs = (inRun && cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;

            var partySummary = new List<Dictionary<string, object?>>();
            if (inRun && run != null)
            {
                for (int i = 0; i < run.Players.Count; i++)
                {
                    Player p = run.Players[i];
                    partySummary.Add(new Dictionary<string, object?>
                    {
                        ["seat"] = i,
                        ["character"] = p.Character?.Id.Entry ?? "",
                        ["hp"] = p.Creature.CurrentHp,
                        ["max_hp"] = p.Creature.MaxHp,
                        ["block"] = p.Creature.Block,
                        ["gold"] = p.Gold,
                        ["energy"] = p.PlayerCombatState?.Energy,
                        ["relic_count"] = p.Relics?.Count ?? 0,
                        ["potion_count"] = p.PotionSlots?.Count(s => s != null) ?? 0,
                    });
                }
            }

            var payload = new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["frame_seq"] = getFrameSeq(),
                ["applied"] = applied,
                ["scene"] = DevGameStateReader.ResolveSceneName(run, rm, isGameOver),
                ["room"] = run?.CurrentRoom?.GetType().Name ?? "None",
                ["act"] = run != null ? run.CurrentActIndex + 1 : 0,
                ["floor"] = run?.TotalFloor ?? 0,
                ["party"] = partySummary,
            };

            if (cs != null && run != null)
            {
                Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
                payload["combat"] = new Dictionary<string, object?>
                {
                    ["round"] = cs.RoundNumber,
                    ["player_hp"] = lp?.Creature.CurrentHp,
                    ["player_max_hp"] = lp?.Creature.MaxHp,
                    ["player_block"] = lp?.Creature.Block,
                    ["energy"] = lp?.PlayerCombatState?.Energy,
                    ["hand_count"] = lp?.PlayerCombatState?.Hand?.Cards?.Count ?? 0,
                    ["enemies"] = DevScenarioLoader.SummarizeEnemies(cs),
                };
            }

            return Task.FromResult(Ok(payload));
        }).ConfigureAwait(false);
    }

    private static (RoomType RoomType, MapPointType PointType, bool IsCombat) ResolveRoomTypes(string room) =>
        room switch
        {
            "rest" => (RoomType.RestSite, MapPointType.RestSite, false),
            "shop" => (RoomType.Shop, MapPointType.Shop, false),
            "treasure" => (RoomType.Treasure, MapPointType.Treasure, false),
            "event" => (RoomType.Event, MapPointType.Unknown, false),
            "monster" => (RoomType.Monster, MapPointType.Monster, true),
            "elite" => (RoomType.Elite, MapPointType.Elite, true),
            "boss" => (RoomType.Boss, MapPointType.Boss, true),
            _ => (RoomType.Monster, MapPointType.Monster, true),
        };

    private static async Task ApplyAllyHpMapAsync(RunState run, Dictionary<int, int> hpBySeat)
    {
        foreach (var kv in hpBySeat)
        {
            if (kv.Key < 0 || kv.Key >= run.Players.Count) continue;
            Player p = run.Players[kv.Key];
            int clamped = Math.Clamp(kv.Value, 1, Math.Max(1, p.Creature.MaxHp));
            await CreatureCmd.SetCurrentHp(p.Creature, clamped);
        }
    }

    private static int FindEmptyPotionSlot(Player player)
    {
        if (player.PotionSlots == null) return -1;
        for (int i = 0; i < player.PotionSlots.Count; i++)
        {
            if (player.PotionSlots[i] == null) return i;
        }
        return -1;
    }

    private static DevApiCallResult Ok(object? payload) =>
        new DevApiCallResult { Ok = true, HttpStatus = 200, Payload = payload };

    private static DevApiCallResult Err(int status, string code, string msg) =>
        new DevApiCallResult { Ok = false, HttpStatus = status, ErrorCode = code, ErrorMessage = msg };
}
#endif
