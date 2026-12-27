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
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;
using BotTheSpire.Tutor;

namespace BotTheSpire.DevApi;

/// <summary>
/// Scenario teleport / fixture injector (<c>GET /v1/debug/scenarios</c>,
/// <c>POST /v1/debug/load-scenario</c>) and lightweight atomic state mutator
/// (<c>POST /v1/debug/mutate</c>) built on STS2's real <see cref="RunManager"/>,
/// <see cref="CombatState"/>, <see cref="NRewardsScreen"/>, <see cref="NRestSiteRoom"/>,
/// and <see cref="NMerchantRoom"/> APIs. Strictly <c>#if !WORKSHOP_BUILD</c>.
/// </summary>
public static class DevScenarioLoader
{
    public static Dictionary<string, object?> BuildCatalogPayload(ulong frameSeq)
    {
        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["count"] = DevScenarioCatalog.All.Count,
            ["scenarios"] = DevScenarioCatalog.All,
        };
    }

    public static async Task<DevApiCallResult> LoadScenarioAsync(
        string bodyJson,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        DevScenarioParseResult parsed = DevScenarioSpec.ParseLoadRequest(bodyJson);
        if (!parsed.Ok || parsed.Request == null)
        {
            return Err(parsed.HttpStatus, parsed.ErrorCode ?? DevApiErrorCodes.InvalidArgument, parsed.ErrorMessage ?? "Invalid scenario request.");
        }

        DevScenarioLoadRequest req = parsed.Request;
        DevScenarioDescriptor desc = DevScenarioCatalog.Find(req.Scenario)!;

        // 1. In-place helper scenario does not auto-launch a run.
        if (string.Equals(req.Scenario, DevScenarioCatalog.ToggleTutorMidScreen, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteToggleTutorMidScreenAsync(runOnMainAsync, getFrameSeq).ConfigureAwait(false);
        }

        // 2. Cleanly exit any GameOver / ended / force_abandon run before auto-launching.
        bool autoLaunched = false;
        bool resetExistingRun = false;
        DevApiCallResult runProbe = await runOnMainAsync(() =>
        {
            DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
            bool rmInProgress = rm != null && rm.IsInProgress;
            bool hasGameOverOverlay = false;
            try
            {
                hasGameOverOverlay = NOverlayStack.Instance?.Peek() is NGameOverScreen go && GodotObject.IsInstanceValid(go);
            }
            catch { }
#if STS2_V0111
            bool hasRunEnded = rm != null && rm.IsGameOver;
#else
            bool hasRunEnded = rm != null && (rm.HasRunEnded || rm.IsGameOver);
#endif
            return Task.FromResult(Ok(new Dictionary<string, object?>
            {
                ["in_run"] = inRun,
                ["rm_in_progress"] = rmInProgress,
                ["is_game_over"] = isGameOver,
                ["has_run_ended"] = hasRunEnded,
                ["has_game_over_overlay"] = hasGameOverOverlay,
            }));
        }).ConfigureAwait(false);

        bool ReadProbeBool(string key) =>
            runProbe.Ok
            && runProbe.Payload is Dictionary<string, object?> d
            && d.TryGetValue(key, out object? v)
            && v is bool b
            && b;

        bool currentlyInRun = ReadProbeBool("in_run");
        bool shouldReset = desc.AutoLaunchesRun && DevLifecycleAndTelemetryHelper.ShouldResetRunBeforeLoadScenario(
            rmIsInProgress: ReadProbeBool("rm_in_progress"),
            isGameOver: ReadProbeBool("is_game_over"),
            hasRunEnded: ReadProbeBool("has_run_ended"),
            hasGameOverOverlay: ReadProbeBool("has_game_over_overlay"),
            forceAbandon: req.ForceAbandon == true);

        if (shouldReset)
        {
            DevApiCallResult abandoned = await DevSessionController.AbandonSessionAsync(
                DevApiJson.Serialize(new Dictionary<string, object?>
                {
                    ["delete_save"] = true,
                    ["timeout_ms"] = req.TimeoutMs,
                }),
                runOnMainAsync,
                getFrameSeq).ConfigureAwait(false);
            if (!abandoned.Ok)
            {
                return abandoned;
            }
            resetExistingRun = true;
            currentlyInRun = false;
            await Task.Delay(150).ConfigureAwait(false);
        }

        if (!currentlyInRun && desc.AutoLaunchesRun)
        {
            int partySize = req.PartySize ?? 2;
            string mode = partySize <= 1 ? "solo_1p" : "coop_ai";
            var launchBody = new Dictionary<string, object?>
            {
                ["mode"] = mode,
                ["game_mode"] = req.Dread == true ? "Dread" : "Standard",
                ["wait_for"] = "in_run",
                ["timeout_ms"] = req.TimeoutMs,
            };
            if (!string.IsNullOrEmpty(req.Seed)) launchBody["seed"] = req.Seed;
            if (!string.IsNullOrEmpty(req.Character)) launchBody["human_character"] = req.Character;
            if (partySize >= 2) launchBody["party_size"] = partySize;

            DevApiCallResult launched = await DevSessionController.LaunchSessionAsync(
                DevApiJson.Serialize(launchBody),
                runOnMainAsync,
                getFrameSeq).ConfigureAwait(false);
            if (!launched.Ok)
            {
                return launched;
            }
            autoLaunched = true;
            await Task.Delay(250).ConfigureAwait(false);
        }

        DevApiCallResult scenarioRes = req.Scenario switch
        {
            DevScenarioCatalog.Combat1HpEnemy => await LoadCombat1HpEnemyAsync(req, runOnMainAsync, getFrameSeq).ConfigureAwait(false),
            DevScenarioCatalog.Boss1Hp => await LoadBoss1HpAsync(req, runOnMainAsync, getFrameSeq).ConfigureAwait(false),
            DevScenarioCatalog.LootScreen => await LoadLootScreenAsync(req, runOnMainAsync, getFrameSeq).ConfigureAwait(false),
            DevScenarioCatalog.CampfireInjuredAlly => await LoadCampfireInjuredAllyAsync(req, runOnMainAsync, getFrameSeq).ConfigureAwait(false),
            DevScenarioCatalog.ShopRich => await LoadShopRichAsync(req, runOnMainAsync, getFrameSeq).ConfigureAwait(false),
            DevScenarioCatalog.CombatNoopDefend => await LoadCombatNoopDefendAsync(req, runOnMainAsync, getFrameSeq).ConfigureAwait(false),
            _ => Err(400, DevApiErrorCodes.InvalidArgument, $"Unhandled scenario '{req.Scenario}'."),
        };

        if (scenarioRes.Ok && scenarioRes.Payload is Dictionary<string, object?> dict)
        {
            dict["auto_launched_run"] = autoLaunched;
            dict["reset_existing_run"] = resetExistingRun;
            dict["scenario"] = req.Scenario;
            dict["frame_seq"] = getFrameSeq();
        }
        return scenarioRes;
    }

    public static async Task<DevApiCallResult> MutateAsync(
        string bodyJson,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        DevMutateParseResult parsed = DevScenarioSpec.ParseMutateRequest(bodyJson);
        if (!parsed.Ok || parsed.Request == null)
        {
            return Err(parsed.HttpStatus, parsed.ErrorCode ?? DevApiErrorCodes.InvalidArgument, parsed.ErrorMessage ?? "Invalid mutate request.");
        }

        DevMutateRequest req = parsed.Request;
        return await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
            if (!inRun || run == null)
            {
                return Err(409, DevApiErrorCodes.NotInRun, "State mutation requires an active run.");
            }

            Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out int localSeat);
            int targetSeat = req.Seat ?? localSeat;
            if (targetSeat < 0 || targetSeat >= run.Players.Count)
            {
                return Err(400, DevApiErrorCodes.InvalidArgument, $"Seat {targetSeat} out of range [0, {run.Players.Count - 1}].");
            }
            Player targetPlayer = run.Players[targetSeat];

            bool needCombat = req.EnemyHp.HasValue || req.PlayerBlock.HasValue || req.Energy.HasValue;
            CombatManager? cm = CombatManager.Instance;
            CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
            if (needCombat && cs == null)
            {
                return Err(409, DevApiErrorCodes.NotInCombat, "Mutating enemy_hp, player_block, or energy requires an active combat.");
            }

            var applied = new List<string>(5);

            if (req.PlayerHp.HasValue)
            {
                int hp = Math.Clamp(req.PlayerHp.Value, 1, Math.Max(1, targetPlayer.Creature.MaxHp));
                await CreatureCmd.SetCurrentHp(targetPlayer.Creature, hp);
                applied.Add($"player_hp={hp}");
            }

            if (req.Gold.HasValue)
            {
                await SetPlayerGoldAsync(targetPlayer, req.Gold.Value);
                applied.Add($"gold={targetPlayer.Gold}");
            }

            if (req.PlayerBlock.HasValue && cs != null)
            {
                await SetCreatureBlockAsync(targetPlayer.Creature, req.PlayerBlock.Value);
                applied.Add($"player_block={targetPlayer.Creature.Block}");
            }

            if (req.Energy.HasValue && cs != null && targetPlayer.PlayerCombatState != null)
            {
                await PlayerCmd.SetEnergy(req.Energy.Value, targetPlayer);
                applied.Add($"energy={targetPlayer.PlayerCombatState.Energy}");
            }

            if (req.EnemyHp.HasValue && cs != null)
            {
                List<Creature> enemies = GetLivingEnemies(cs);
                if (req.TargetEnemyIndex.HasValue)
                {
                    if (req.TargetEnemyIndex.Value < 0 || req.TargetEnemyIndex.Value >= enemies.Count)
                    {
                        return Err(400, DevApiErrorCodes.InvalidArgument, $"target_enemy_index {req.TargetEnemyIndex.Value} out of range [0, {Math.Max(0, enemies.Count - 1)}].");
                    }
                    enemies = new List<Creature> { enemies[req.TargetEnemyIndex.Value] };
                }
                int count = 0;
                foreach (Creature enemy in enemies)
                {
                    await SetEnemyHpAsync(enemy, req.EnemyHp.Value);
                    count++;
                }
                applied.Add($"enemy_hp={req.EnemyHp.Value}(x{count})");
            }

            return Ok(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["frame_seq"] = getFrameSeq(),
                ["applied"] = applied,
                ["player"] = new Dictionary<string, object?>
                {
                    ["seat"] = targetSeat,
                    ["hp"] = targetPlayer.Creature.CurrentHp,
                    ["max_hp"] = targetPlayer.Creature.MaxHp,
                    ["block"] = targetPlayer.Creature.Block,
                    ["gold"] = targetPlayer.Gold,
                    ["energy"] = targetPlayer.PlayerCombatState?.Energy,
                },
                ["enemies"] = cs == null ? null : SummarizeEnemies(cs),
            });
        }).ConfigureAwait(false);
    }

    private static async Task<DevApiCallResult> LoadCombat1HpEnemyAsync(
        DevScenarioLoadRequest req,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        DevApiCallResult entered = await EnsureCombatRoomAsync(RoomType.Monster, MapPointType.Monster, model: null, req.TimeoutMs, runOnMainAsync).ConfigureAwait(false);
        if (!entered.Ok) return entered;

        int targetEnemyHp = req.EnemyHp ?? DevScenarioSpec.DefaultEnemyHp;
        return await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
            CombatState? cs = CombatManager.Instance?.IsInProgress == true ? CombatManager.Instance.DebugOnlyGetState() : null;
            if (!inRun || run == null || cs == null)
            {
                return Err(409, DevApiErrorCodes.NotInCombat, "Combat state unavailable after entering monster room.");
            }
            Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
            if (lp != null && req.PlayerHp.HasValue)
            {
                int hp = Math.Clamp(req.PlayerHp.Value, 1, Math.Max(1, lp.Creature.MaxHp));
                await CreatureCmd.SetCurrentHp(lp.Creature, hp);
            }
            if (lp != null && req.Gold.HasValue)
            {
                await SetPlayerGoldAsync(lp, req.Gold.Value);
            }

            List<Creature> enemies = GetLivingEnemies(cs);
            foreach (Creature enemy in enemies)
            {
                await SetEnemyHpAsync(enemy, targetEnemyHp);
            }

            return Ok(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["room"] = run.CurrentRoom?.GetType().Name ?? "None",
                ["enemy_hp"] = targetEnemyHp,
                ["enemies"] = SummarizeEnemies(cs),
                ["player_hp"] = lp?.Creature.CurrentHp,
            });
        }).ConfigureAwait(false);
    }

    private static async Task<DevApiCallResult> LoadBoss1HpAsync(
        DevScenarioLoadRequest req,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        DevApiCallResult prep = await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
            if (!inRun || run == null || rm == null)
            {
                return Err(409, DevApiErrorCodes.NotInRun, "No active run.");
            }

            ResetSynchronizersForActJump(rm, run);

            bool alreadyInFinalBoss = run.CurrentRoom is CombatRoom cr
                && cr.RoomType == RoomType.Boss
                && run.Acts != null
                && run.CurrentActIndex >= Math.Max(0, run.Acts.Count - 1)
                && CombatManager.Instance?.IsInProgress == true;
            if (alreadyInFinalBoss)
            {
                if (run.Map?.BossMapPoint != null && !ReferenceEquals(run.CurrentMapPoint, run.Map.BossMapPoint))
                {
                    try { run.AddVisitedMapCoord(run.Map.BossMapPoint.coord); } catch { }
                }
                return Ok(new Dictionary<string, object?> { ["entered"] = false });
            }

            EncounterModel? bossEnc = null;
            if (run.Acts != null && run.Acts.Count > 0)
            {
                int finalIdx = run.Acts.Count - 1;
                if (run.CurrentActIndex != finalIdx || run.Map?.BossMapPoint == null)
                {
                    rm.ClearScreens();
                    await rm.ExitCurrentRooms();
                    await rm.SetActInternal(finalIdx);
                }
                ActModel finalAct = run.Acts[finalIdx];
                bossEnc = finalAct.BossEncounter ?? finalAct.AllBossEncounters?.FirstOrDefault();
            }

            EncounterModel? mutableBoss = bossEnc != null ? bossEnc.ToMutable() : null;
            if (run.Map?.BossMapPoint != null)
            {
                await rm.EnterMapCoordDebug(
                    run.Map.BossMapPoint.coord,
                    RoomType.Boss,
                    MapPointType.Boss,
                    mutableBoss,
                    showTransition: false);
            }
            else
            {
                await rm.EnterRoomDebug(
                    RoomType.Boss,
                    MapPointType.Boss,
                    mutableBoss,
                    showTransition: false);
            }
            return Ok(new Dictionary<string, object?>
            {
                ["entered"] = true,
                ["boss_encounter"] = bossEnc?.Id.Entry ?? "",
            });
        }).ConfigureAwait(false);
        if (!prep.Ok) return prep;

        DevApiCallResult waited = await WaitForCombatReadyAsync(req.TimeoutMs, runOnMainAsync).ConfigureAwait(false);
        if (!waited.Ok) return waited;

        int targetEnemyHp = req.EnemyHp ?? DevScenarioSpec.DefaultEnemyHp;
        return await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
            CombatState? cs = CombatManager.Instance?.IsInProgress == true ? CombatManager.Instance.DebugOnlyGetState() : null;
            if (!inRun || run == null || cs == null)
            {
                return Err(409, DevApiErrorCodes.NotInCombat, "Boss combat state unavailable.");
            }
            Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
            if (lp != null && req.PlayerHp.HasValue)
            {
                int hp = Math.Clamp(req.PlayerHp.Value, 1, Math.Max(1, lp.Creature.MaxHp));
                await CreatureCmd.SetCurrentHp(lp.Creature, hp);
            }
            if (lp != null && req.Gold.HasValue)
            {
                await SetPlayerGoldAsync(lp, req.Gold.Value);
            }

            List<Creature> enemies = GetLivingEnemies(cs);
            foreach (Creature enemy in enemies)
            {
                await SetEnemyHpAsync(enemy, targetEnemyHp);
            }

            string encId = (run.CurrentRoom as CombatRoom)?.Encounter?.Id.Entry ?? "";
            return Ok(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["room"] = run.CurrentRoom?.GetType().Name ?? "None",
                ["act"] = run.CurrentActIndex + 1,
                ["is_final_act"] = run.Acts != null && run.CurrentActIndex >= Math.Max(0, run.Acts.Count - 1),
                ["boss_encounter"] = encId,
                ["enemy_hp"] = targetEnemyHp,
                ["enemies"] = SummarizeEnemies(cs),
                ["player_hp"] = lp?.Creature.CurrentHp,
            });
        }).ConfigureAwait(false);
    }

    private static async Task<DevApiCallResult> LoadLootScreenAsync(
        DevScenarioLoadRequest req,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        // Exit combat cleanly into a neutral non-combat room so ActionExecutor is unpaused
        // and NRewardsScreen owns the top of NOverlayStack cleanly.
        DevApiCallResult roomRes = await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
            if (!inRun || run == null || rm == null)
            {
                return Err(409, DevApiErrorCodes.NotInRun, "No active run.");
            }
            await rm.EnterRoomDebug(RoomType.Treasure, MapPointType.Treasure, model: null, showTransition: false);
            return Ok(null);
        }).ConfigureAwait(false);
        if (!roomRes.Ok) return roomRes;

        await WaitForRoomIdleAsync(req.TimeoutMs, runOnMainAsync).ConfigureAwait(false);

        return await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
            if (!inRun || run == null || rm == null)
            {
                return Err(409, DevApiErrorCodes.NotInRun, "Run ended while preparing loot_screen.");
            }
            Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out int localSeat);
            if (lp == null)
            {
                return Err(409, DevApiErrorCodes.NotReady, "Local player unavailable.");
            }

            if (req.Gold.HasValue)
            {
                await SetPlayerGoldAsync(lp, req.Gold.Value);
            }

            var rewards = new List<Reward>(4);
            var kinds = new List<string>(4);
            try { rewards.Add(new GoldReward(75, lp, wasGoldStolenBack: false)); kinds.Add("GoldReward"); } catch { }
            try { rewards.Add(new PotionReward(lp)); kinds.Add("PotionReward"); } catch { }
            try { rewards.Add(new RelicReward(lp)); kinds.Add("RelicReward"); } catch { }
            try
            {
                CardCreationOptions opts = CardCreationOptions.ForRoom(lp, RoomType.Monster);
#if STS2_V0111
                rewards.Add(new CardReward(opts, 3, lp, rm.PlayerChoiceSynchronizer));
#else
                rewards.Add(new CardReward(opts, 3, lp, rm.PlayerChoiceSynchronizer, rm.CardSelectorStack));
#endif
                kinds.Add("CardReward");
            }
            catch { }

            if (rewards.Count == 0)
            {
                return Err(409, DevApiErrorCodes.ValidationFailed, "Failed to construct any rewards for NRewardsScreen.");
            }

            await RewardsCmd.OfferCustom(lp, rewards);
            bool overlayShown = NOverlayStack.Instance?.Peek() is NRewardsScreen rs && GodotObject.IsInstanceValid(rs);
            return Ok(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["seat"] = localSeat,
                ["rewards_count"] = rewards.Count,
                ["reward_kinds"] = kinds,
                ["rewards_screen_visible"] = overlayShown,
            });
        }).ConfigureAwait(false);
    }

    private static async Task<DevApiCallResult> LoadCampfireInjuredAllyAsync(
        DevScenarioLoadRequest req,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        DevApiCallResult enter = await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
            if (!inRun || run == null || rm == null)
            {
                return Err(409, DevApiErrorCodes.NotInRun, "No active run.");
            }
            if (run.CurrentRoom is not RestSiteRoom)
            {
                await rm.EnterRoomDebug(RoomType.RestSite, MapPointType.RestSite, model: null, showTransition: false);
            }
            return Ok(null);
        }).ConfigureAwait(false);
        if (!enter.Ok) return enter;

        await WaitForRoomIdleAsync(req.TimeoutMs, runOnMainAsync).ConfigureAwait(false);

        return await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
            if (!inRun || run == null || run.CurrentRoom is not RestSiteRoom restRoom)
            {
                return Err(409, DevApiErrorCodes.WrongRoom, "Failed to enter RestSiteRoom.");
            }
            Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out int localSeat);
            int targetSeat = localSeat;
            Player? targetPlayer = lp;
            if (run.Players.Count > 1)
            {
                for (int i = 0; i < run.Players.Count; i++)
                {
                    if (i != localSeat && run.Players[i].Creature.IsAlive)
                    {
                        targetSeat = i;
                        targetPlayer = run.Players[i];
                        break;
                    }
                }
            }
            if (targetPlayer == null)
            {
                return Err(409, DevApiErrorCodes.NotReady, "No eligible player found for campfire_injured_ally.");
            }

            int desiredHp = req.PlayerHp ?? DevScenarioSpec.DefaultInjuredHp;
            int clampedHp = Math.Clamp(desiredHp, 1, Math.Max(1, targetPlayer.Creature.MaxHp - 1));
            await CreatureCmd.SetCurrentHp(targetPlayer.Creature, clampedHp);

            string[] options = restRoom.Options?.Select(o => o.OptionId).ToArray() ?? Array.Empty<string>();
            return Ok(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["room"] = "RestSiteRoom",
                ["is_coop"] = run.Players.Count > 1,
                ["injured_seat"] = targetSeat,
                ["injured_hp"] = targetPlayer.Creature.CurrentHp,
                ["injured_max_hp"] = targetPlayer.Creature.MaxHp,
                ["options"] = options,
            });
        }).ConfigureAwait(false);
    }

    private static async Task<DevApiCallResult> LoadShopRichAsync(
        DevScenarioLoadRequest req,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        DevApiCallResult enter = await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
            if (!inRun || run == null || rm == null)
            {
                return Err(409, DevApiErrorCodes.NotInRun, "No active run.");
            }
            if (run.CurrentRoom is not MerchantRoom)
            {
                await rm.EnterRoomDebug(RoomType.Shop, MapPointType.Shop, model: null, showTransition: false);
            }
            return Ok(null);
        }).ConfigureAwait(false);
        if (!enter.Ok) return enter;

        await WaitForRoomIdleAsync(req.TimeoutMs, runOnMainAsync).ConfigureAwait(false);

        return await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
            if (!inRun || run == null || run.CurrentRoom is not MerchantRoom)
            {
                return Err(409, DevApiErrorCodes.WrongRoom, "Failed to enter MerchantRoom.");
            }
            Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out int localSeat);
            if (lp == null)
            {
                return Err(409, DevApiErrorCodes.NotReady, "Local player unavailable.");
            }

            int desiredGold = req.Gold ?? DevScenarioSpec.DefaultRichGold;
            await SetPlayerGoldAsync(lp, desiredGold);

            bool shopOpen = false;
            NMerchantRoom? mr = NRun.Instance?.MerchantRoom;
            if (mr != null && GodotObject.IsInstanceValid(mr))
            {
                if (req.OpenShop == true)
                {
                    mr.OpenInventory();
                }
                else if (req.OpenShop == false
                    && mr.Inventory != null
                    && GodotObject.IsInstanceValid(mr.Inventory)
                    && mr.Inventory.IsOpen
                    && mr.Inventory._backButton != null
                    && GodotObject.IsInstanceValid(mr.Inventory._backButton)
                    && mr.Inventory._backButton.IsEnabled)
                {
                    mr.Inventory._backButton.ForceClick();
                }
                shopOpen = mr.Inventory != null && GodotObject.IsInstanceValid(mr.Inventory) && mr.Inventory.IsOpen;
            }

            return Ok(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["room"] = "MerchantRoom",
                ["seat"] = localSeat,
                ["gold"] = lp.Gold,
                ["shop_open"] = shopOpen,
            });
        }).ConfigureAwait(false);
    }

    private static async Task<DevApiCallResult> LoadCombatNoopDefendAsync(
        DevScenarioLoadRequest req,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        DevApiCallResult entered = await EnsureCombatRoomAsync(RoomType.Monster, MapPointType.Monster, model: null, req.TimeoutMs, runOnMainAsync).ConfigureAwait(false);
        if (!entered.Ok) return entered;

        return await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
            CombatState? cs = CombatManager.Instance?.IsInProgress == true ? CombatManager.Instance.DebugOnlyGetState() : null;
            if (!inRun || run == null || cs == null)
            {
                return Err(409, DevApiErrorCodes.NotInCombat, "Combat state unavailable.");
            }
            Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out int localSeat);
            if (lp == null || lp.PlayerCombatState == null)
            {
                return Err(409, DevApiErrorCodes.NotReady, "Local PlayerCombatState unavailable.");
            }

            if (req.PlayerHp.HasValue)
            {
                int hp = Math.Clamp(req.PlayerHp.Value, 1, Math.Max(1, lp.Creature.MaxHp));
                await CreatureCmd.SetCurrentHp(lp.Creature, hp);
            }
            if (req.EnemyHp.HasValue)
            {
                foreach (Creature enemy in GetLivingEnemies(cs))
                {
                    await SetEnemyHpAsync(enemy, req.EnemyHp.Value);
                }
            }

            int incoming = ComputeIncomingAttackDamage(cs);
            int targetBlock = Math.Max(incoming, DevScenarioSpec.DefaultMinNoopBlock);
            await SetCreatureBlockAsync(lp.Creature, targetBlock);

            if (lp.PlayerCombatState.Energy < 1)
            {
                await PlayerCmd.SetEnergy(1, lp);
            }

            string defendSource = "missing";
            CardModel? handDefend = lp.PlayerCombatState.Hand.Cards.FirstOrDefault(c => c.Tags != null && c.Tags.Contains(CardTag.Defend));
            if (handDefend != null)
            {
                defendSource = "hand";
            }
            else
            {
                CardModel? pileDefend = FindDefendCardInPiles(lp.PlayerCombatState);
                if (pileDefend != null)
                {
                    await CardPileCmd.Add(pileDefend, PileType.Hand, CardPilePosition.Top, clonedBy: null, skipVisuals: true);
                    defendSource = "moved_from_pile";
                }
                else
                {
                    CardModel? canonical = lp.Character?.CardPool?.AllCards?.FirstOrDefault(c => c.Tags != null && c.Tags.Contains(CardTag.Defend))
                        ?? ModelDb.AllCards?.FirstOrDefault(c => c.Tags != null && c.Tags.Contains(CardTag.Defend));
                    if (canonical != null)
                    {
                        CardModel created = cs.CreateCard(canonical, lp);
                        await CardPileCmd.AddGeneratedCardToCombat(created, PileType.Hand, lp, CardPilePosition.Top);
                        defendSource = "generated";
                    }
                }
            }

            return Ok(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["seat"] = localSeat,
                ["incoming_damage"] = incoming,
                ["player_block"] = lp.Creature.Block,
                ["energy"] = lp.PlayerCombatState.Energy,
                ["defend_source"] = defendSource,
                ["defend_in_hand"] = defendSource != "missing",
            });
        }).ConfigureAwait(false);
    }

    private static async Task<DevApiCallResult> ExecuteToggleTutorMidScreenAsync(
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        DevApiCallResult beforeRes = await runOnMainAsync(() =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
            if (!inRun || run == null)
            {
                return Task.FromResult(Err(409, DevApiErrorCodes.NotInRun, "toggle_tutor_mid_screen requires an active run on Rewards/CardReward/Relic/Shop/Campfire/Combat."));
            }
            Config? cfg = Entry.Config;
            if (cfg == null)
            {
                return Task.FromResult(Err(409, DevApiErrorCodes.NotReady, "Config is not initialized."));
            }

            int beforeCount = Entry.AutopilotProbOverlay?.GetVisibleBadgesForDevApi().Count ?? 0;
            string scene = DevGameStateReader.ResolveSceneName(run, rm, isGameOver);
            string room = run.CurrentRoom?.GetType().Name ?? "None";
            bool prevEnabled = cfg.TutorWhatIfMode;

            // Step 1: Turn Live Tutor OFF in place (no config disk write).
            cfg.TutorWhatIfMode = false;
            TutorWhatIfController.OnGlobalTutorSettingChanged();
            Entry.Overlay?.RefreshFromExternalConfig();

            return Task.FromResult(Ok(new Dictionary<string, object?>
            {
                ["scene"] = scene,
                ["room"] = room,
                ["prev_enabled"] = prevEnabled,
                ["before_badges"] = beforeCount,
            }));
        }).ConfigureAwait(false);
        if (!beforeRes.Ok) return beforeRes;

        await Task.Delay(120).ConfigureAwait(false);

        DevApiCallResult offRes = await runOnMainAsync(() =>
        {
            Config? cfg = Entry.Config;
            if (cfg == null) return Task.FromResult(Err(409, DevApiErrorCodes.NotReady, "Config is not initialized."));
            int offCount = Entry.AutopilotProbOverlay?.GetVisibleBadgesForDevApi().Count ?? 0;

            // Step 2: Turn Live Tutor back ON in place.
            cfg.TutorWhatIfMode = true;
            TutorWhatIfController.OnGlobalTutorSettingChanged();
            Entry.Overlay?.RefreshFromExternalConfig();

            return Task.FromResult(Ok(new Dictionary<string, object?> { ["off_badges"] = offCount }));
        }).ConfigureAwait(false);
        if (!offRes.Ok) return offRes;

        await Task.Delay(350).ConfigureAwait(false);

        return await runOnMainAsync(() =>
        {
            var beforeDict = (Dictionary<string, object?>)beforeRes.Payload!;
            var offDict = (Dictionary<string, object?>)offRes.Payload!;
            int beforeBadges = (int)beforeDict["before_badges"]!;
            int offBadges = (int)offDict["off_badges"]!;
            int afterBadges = Entry.AutopilotProbOverlay?.GetVisibleBadgesForDevApi().Count ?? 0;
            bool effEnabled = TutorWhatIfController.IsTutorEffectivelyEnabled;

            return Task.FromResult(Ok(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["scenario"] = DevScenarioCatalog.ToggleTutorMidScreen,
                ["frame_seq"] = getFrameSeq(),
                ["scene"] = beforeDict["scene"],
                ["room"] = beforeDict["room"],
                ["prev_enabled"] = beforeDict["prev_enabled"],
                ["tutor_enabled"] = effEnabled,
                ["before_badges"] = beforeBadges,
                ["off_badges"] = offBadges,
                ["after_badges"] = afterBadges,
                ["refreshed"] = effEnabled && afterBadges > 0,
            }));
        }).ConfigureAwait(false);
    }

    private static async Task<DevApiCallResult> EnsureCombatRoomAsync(
        RoomType roomType,
        MapPointType pointType,
        AbstractModel? model,
        int timeoutMs,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync)
    {
        DevApiCallResult enter = await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
            if (!inRun || run == null || rm == null)
            {
                return Err(409, DevApiErrorCodes.NotInRun, "No active run.");
            }
            if (CombatManager.Instance?.IsInProgress != true)
            {
                await rm.EnterRoomDebug(roomType, pointType, model, showTransition: false);
            }
            return Ok(null);
        }).ConfigureAwait(false);
        if (!enter.Ok) return enter;

        return await WaitForCombatReadyAsync(timeoutMs, runOnMainAsync).ConfigureAwait(false);
    }

    internal static void ResetSynchronizersForActJump(RunManager rm, RunState run)
    {
        if (rm.ActChangeSynchronizer is { } actSync)
        {
            actSync._lastTransitioningActIndex = -1;
            if (actSync._readyPlayers != null)
            {
                for (int i = 0; i < actSync._readyPlayers.Count; i++)
                {
                    actSync._readyPlayers[i] = false;
                }
            }
        }

        // Finish any dangling event (e.g. NEOW on Floor 0) before jumping rooms/acts
        // so EventSynchronizer never warns or holds a stale event.
        if (rm.EventSynchronizer != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                try
                {
                    EventModel? ev = rm.EventSynchronizer.GetEventForPlayer(run.Players[i]);
                    if (ev != null && !ev.IsFinished)
                    {
                        ev.ClearCurrentOptions();
                        ev.IsFinished = true;
                    }
                }
                catch { }
            }
        }
    }

    internal static async Task<DevApiCallResult> WaitForCombatReadyAsync(
        int timeoutMs,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync)
    {
        long deadline = System.Environment.TickCount64 + timeoutMs;
        while (System.Environment.TickCount64 < deadline)
        {
            DevApiCallResult probe = await runOnMainAsync(() =>
            {
                RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
                CombatManager? cm = CombatManager.Instance;
                CombatState? cs = (inRun && cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
                bool changing = DevGameStateReader.IsRunChangingRooms(rm);
                bool ready = cs != null && !changing && GetLivingEnemies(cs).Count > 0;
                return Task.FromResult(ready ? Ok(null) : Err(409, DevApiErrorCodes.WaitTimeout, "Waiting for combat enemies..."));
            }).ConfigureAwait(false);
            if (probe.Ok) return probe;
            await Task.Delay(100).ConfigureAwait(false);
        }
        return Err(409, DevApiErrorCodes.WaitTimeout, $"Timed out after {timeoutMs} ms waiting for combat room.");
    }

    internal static async Task<DevApiCallResult> WaitForCombatPlayPhaseAsync(
        int timeoutMs,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync)
    {
        long deadline = System.Environment.TickCount64 + timeoutMs;
        bool waited = false;
        while (System.Environment.TickCount64 < deadline)
        {
            DevApiCallResult probe = await runOnMainAsync(() =>
            {
                RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
                CombatManager? cm = CombatManager.Instance;
                CombatState? cs = (inRun && cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
                if (!inRun || run == null || cs == null)
                {
                    return Task.FromResult(Err(409, DevApiErrorCodes.NotInCombat, "combat_patch requires an active combat."));
                }
                bool changing = DevGameStateReader.IsRunChangingRooms(rm);
                bool playPhase = rm?.ActionQueueSynchronizer?.CombatState == ActionSynchronizerCombatState.PlayPhase;
                bool ready = !changing && GetLivingEnemies(cs).Count > 0 && playPhase;
                return Task.FromResult(ready ? Ok(null) : Err(409, DevApiErrorCodes.WaitTimeout, "Waiting for combat PlayPhase..."));
            }).ConfigureAwait(false);
            if (probe.Ok)
            {
                if (waited)
                {
                    // Brief settle after Battle Start enters PlayPhase so energy refill & hand draw complete.
                    await Task.Delay(150).ConfigureAwait(false);
                }
                return probe;
            }
            if (probe.ErrorCode == DevApiErrorCodes.NotInCombat)
            {
                return probe;
            }
            waited = true;
            await Task.Delay(80).ConfigureAwait(false);
        }
        return Err(409, DevApiErrorCodes.WaitTimeout, $"Timed out after {timeoutMs} ms waiting for combat PlayPhase.");
    }

    internal static async Task WaitForRoomIdleAsync(
        int timeoutMs,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync)
    {
        long deadline = System.Environment.TickCount64 + Math.Min(timeoutMs, 10_000);
        while (System.Environment.TickCount64 < deadline)
        {
            DevApiCallResult probe = await runOnMainAsync(() =>
            {
                DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
                bool idle = inRun && !DevGameStateReader.IsRunChangingRooms(rm);
                return Task.FromResult(idle ? Ok(null) : Err(409, DevApiErrorCodes.WaitTimeout, "Transitioning..."));
            }).ConfigureAwait(false);
            if (probe.Ok) return;
            await Task.Delay(80).ConfigureAwait(false);
        }
    }

    internal static async Task SetPlayerGoldAsync(Player player, int targetGold)
    {
        int clamped = Math.Clamp(targetGold, 0, 999999);
        int delta = clamped - player.Gold;
        if (delta > 0)
        {
            await PlayerCmd.GainGold(delta, player, wasStolenBack: false);
        }
        else if (delta < 0)
        {
            await PlayerCmd.LoseGold(-delta, player, GoldLossType.Lost);
        }
    }

    internal static async Task SetEnemyHpAsync(Creature enemy, int targetHp)
    {
        if (targetHp <= 0)
        {
            await CreatureCmd.Kill(enemy, force: true);
            return;
        }
        if (targetHp > enemy.MaxHp)
        {
            enemy.SetMaxHpInternal(targetHp);
        }
        await CreatureCmd.SetCurrentHp(enemy, targetHp);
    }

    internal static async Task SetCreatureBlockAsync(Creature creature, int targetBlock)
    {
        int clamped = Math.Clamp(targetBlock, 0, 9999);
        int delta = clamped - creature.Block;
        if (delta > 0)
        {
            await CreatureCmd.GainBlock(creature, delta, ValueProp.Move, cardPlay: null, fast: true);
        }
        else if (delta < 0)
        {
            creature.LoseBlockInternal(-delta);
        }
    }

    internal static List<Creature> GetLivingEnemies(CombatState cs)
    {
        var list = new List<Creature>();
        foreach (Creature c in cs.Creatures)
        {
            if (DevLifecycleAndTelemetryHelper.ShouldIncludeCombatEnemy(c.IsPlayer, c.IsPet, c.IsEnemy) && c.IsAlive)
                list.Add(c);
        }
        return list;
    }

    internal static List<Dictionary<string, object?>> SummarizeEnemies(CombatState cs)
    {
        var list = new List<Dictionary<string, object?>>();
        int idx = 0;
        foreach (Creature c in cs.Creatures)
        {
            if (!DevLifecycleAndTelemetryHelper.ShouldIncludeCombatEnemy(c.IsPlayer, c.IsPet, c.IsEnemy)) continue;
            list.Add(new Dictionary<string, object?>
            {
                ["enemy_index"] = idx++,
                ["id"] = c.Monster?.Id.Entry ?? c.Name,
                ["hp"] = c.CurrentHp,
                ["max_hp"] = c.MaxHp,
                ["block"] = c.Block,
                ["alive"] = c.IsAlive,
            });
        }
        return list;
    }

    private static int ComputeIncomingAttackDamage(CombatState cs)
    {
        int total = 0;
        foreach (Creature c in cs.Creatures)
        {
            if (!DevLifecycleAndTelemetryHelper.ShouldIncludeCombatEnemy(c.IsPlayer, c.IsPet, c.IsEnemy) || !c.IsAlive) continue;
            IReadOnlyList<AbstractIntent>? intents = c.Monster?.NextMove?.Intents;
            if (intents == null) continue;
            foreach (AbstractIntent it in intents)
            {
                if (it is AttackIntent atk)
                {
                    int hits = Math.Max(1, atk.Repeats);
                    int dmg = 0;
                    try
                    {
                        if (atk.DamageCalc != null) dmg = Math.Max(0, (int)atk.DamageCalc());
                    }
                    catch { }
                    total += dmg * hits;
                }
            }
        }
        return total;
    }

    private static CardModel? FindDefendCardInPiles(PlayerCombatState pcs)
    {
        CardModel? draw = pcs.DrawPile?.Cards?.FirstOrDefault(c => c.Tags != null && c.Tags.Contains(CardTag.Defend));
        if (draw != null) return draw;
        return pcs.DiscardPile?.Cards?.FirstOrDefault(c => c.Tags != null && c.Tags.Contains(CardTag.Defend));
    }

    private static DevApiCallResult Ok(object? payload) =>
        new DevApiCallResult { Ok = true, HttpStatus = 200, Payload = payload };

    private static DevApiCallResult Err(int status, string code, string msg) =>
        new DevApiCallResult { Ok = false, HttpStatus = status, ErrorCode = code, ErrorMessage = msg };
}
#endif
