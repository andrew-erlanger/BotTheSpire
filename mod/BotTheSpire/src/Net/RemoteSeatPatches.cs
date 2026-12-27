using System;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace BotTheSpire.Net;

/// <summary>
/// Minimal Harmony hooks strictly gated on <c>AiPartyRun.Current != null</c> (complete no-op in regular
/// solo and human multiplayer runs). Fulfills the 4 remote-client protocol duties on behalf of AI seats.
/// </summary>
public static class RemoteSeatPatches
{
    public static volatile bool IsChangingRooms;

    public static void Install(Harmony h)
    {
        // 1. Remote hook action enqueue (e.g. Tools of the Trade / start-of-turn hook choices for AI seats)
        PatchMethod(h, typeof(GenericHookGameAction), "SetChoiceContext",
            postfix: nameof(HookSetChoiceContextPostfix));

        // 2. Remote resume after a player choice completes
        PatchMethod(h, typeof(GameActionPlayerChoiceContext), nameof(GameActionPlayerChoiceContext.SignalPlayerChoiceEnded),
            prefix: nameof(GameActionChoiceEndedPrefix));
        PatchMethod(h, typeof(HookPlayerChoiceContext), nameof(HookPlayerChoiceContext.SignalPlayerChoiceEnded),
            prefix: nameof(HookChoiceEndedPrefix));

        // 3. Remote choice wait (PlayerChoiceSynchronizer.WaitForRemoteChoice -> queue for AiSeatCoordinator)
        //    + CardSelectCmd.From* prompt capture so AI seats encode real DecisionKind.CardSelect frames
        //      and send exact wire PlayerChoiceResult types (AttackPotion/Smith/Shop Removal/Discard/Exhaust).
        BotSelectionCapture.Install(h);
        PatchMethod(h, typeof(PlayerChoiceSynchronizer), "ReserveChoiceId",
            postfix: nameof(ReserveChoiceIdPostfix));
        PatchMethod(h, typeof(PlayerChoiceSynchronizer), "WaitForRemoteChoice",
            prefix: nameof(WaitForRemoteChoicePrefix));

        // 4. ReadyToBeginEnemyTurn relay when Seat 0 signals ready for enemy turn
        PatchMethod(h, typeof(ActionQueueSynchronizer), "RequestEnqueue",
            postfix: nameof(RequestEnqueuePostfix));

        // 5. Clean RunLobby reset when our AI party run exits so future solo/MP runs start fresh
        PatchMethod(h, typeof(RunManager), "CleanUp",
            postfix: nameof(RunManagerCleanUpPostfix));

        // 5b. Solo+Bots Give Up / Abandon fix (LocalAiHostNetService implements INetGameService directly,
        //     NOT NetHostGameService, so vanilla RunLobby.AbandonRun throws InvalidCastException!).
        PatchMethod(h, typeof(RunLobby), nameof(RunLobby.AbandonRun),
            prefix: nameof(RunLobbyAbandonRunPrefix));
        PatchMethod(h, typeof(RunManager), nameof(RunManager.Abandon),
            prefix: nameof(RunManagerAbandonPrefix));
        PatchMethod(h, typeof(NPauseMenu), nameof(NPauseMenu.Initialize),
            postfix: nameof(PauseMenuInitializePostfix));

        // 6. Remote post-combat card reward alternatives capture + clean room-exit reward & rest-site skip
        PatchMethod(h, typeof(CardRewardAlternative), nameof(CardRewardAlternative.Generate),
            postfix: nameof(CardRewardAlternativesPostfix));
        PatchMethod(h, typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.BeforeLeavingRoom),
            postfix: nameof(RewardsBeforeLeavingRoomPostfix));
        PatchMethod(h, typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.BeforeLocalRestSiteExited),
            postfix: nameof(RestSiteBeforeExitedPostfix));

        // 7. Guard & trace room transitions + v0.115.0 MerchantSynchronizer exit barrier!
        //    In STS2 v0.115.0, MerchantRoom.Exit awaits WaitForAllPlayersLeaving() until every seat sends
        //    ExitingMerchantRoomMessage; without relaying it for virtual AI peers, leaving a Shop hangs on FadeOut().
#if STS2_V0115
        PatchMethod(h, typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.BeforeLocalMerchantExited),
            postfix: nameof(MerchantBeforeExitedPostfix));
#endif
#if !STS2_V0111
        PatchMethod(h, typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.OnMerchantExited),
            prefix: nameof(OnMerchantExitedPrefix),
            finalizer: nameof(OnMerchantExitedFinalizer));
#endif
        PatchMethod(h, typeof(RunManager), "EnterMapPointInternal",
            prefix: nameof(EnterMapPointPrefix),
            postfix: nameof(EnterMapPointPostfix));
        PatchMethod(h, typeof(MoveToMapCoordAction), "ExecuteAction",
            prefix: nameof(MoveToMapCoordPrefix),
            postfix: nameof(MoveToMapCoordPostfix));
    }

    private static void PatchMethod(Harmony h, Type targetType, string methodName, string? prefix = null, string? postfix = null, string? finalizer = null)
    {
        try
        {
            MethodInfo? m = AccessTools.Method(targetType, methodName);
            if (m == null)
            {
                Log.Warn($"RemoteSeatPatches: could not find {targetType.Name}.{methodName}");
                return;
            }
            HarmonyMethod? pre = prefix != null ? new HarmonyMethod(typeof(RemoteSeatPatches).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static)) : null;
            HarmonyMethod? post = postfix != null ? new HarmonyMethod(typeof(RemoteSeatPatches).GetMethod(postfix, BindingFlags.NonPublic | BindingFlags.Static)) : null;
            HarmonyMethod? fin = finalizer != null ? new HarmonyMethod(typeof(RemoteSeatPatches).GetMethod(finalizer, BindingFlags.NonPublic | BindingFlags.Static)) : null;
            h.Patch(m, prefix: pre, postfix: post, finalizer: fin);
            Log.Info($"Patched {targetType.Name}.{methodName}");
        }
        catch (Exception e)
        {
            Log.Warn($"Failed to patch {targetType.Name}.{methodName}: {e.Message}");
        }
    }

    private static void HookSetChoiceContextPostfix(GenericHookGameAction __instance)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        AiVirtualClient? client = party.ClientOf(__instance.OwnerId);
        if (client == null) return;
        uint hookId = __instance.HookId;
        GameActionType type = __instance.ActionType;
        Callable.From(() =>
        {
            if (AiPartyRun.Current != party) return;
            client.SendHookEnqueue(hookId, type);
        }).CallDeferred();
    }

    private static void GameActionChoiceEndedPrefix(GameActionPlayerChoiceContext __instance) =>
        PostResume(__instance.Action);

    private static void HookChoiceEndedPrefix(HookPlayerChoiceContext __instance) =>
        PostResume(__instance.GameAction);

    private static void PostResume(GameAction? action)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || action == null) return;
        AiVirtualClient? client = party.ClientOf(action.OwnerId);
        if (client == null || !action.Id.HasValue) return;
        uint actionId = action.Id.Value;
        Callable.From(() =>
        {
            if (AiPartyRun.Current != party) return;
            client.SendResume(actionId);
        }).CallDeferred();
    }

    private static void ReserveChoiceIdPostfix(Player player, uint __result)
    {
        if (AiPartyRun.Current?.IsLocalSeatAfkAutopilot != true) return;
        BotSelectionCapture.RecordReservedChoiceId(player, __result);
    }

    private static void WaitForRemoteChoicePrefix(Player player, uint choiceId)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        RunManager? rm = RunManager.Instance;
#if STS2_V0111
        if (party.Run.IsGameOver || rm?.IsGameOver == true) return;
#else
        if (party.Run.IsGameOver || rm?.IsGameOver == true || rm?.HasRunEnded == true) return;
#endif
        int seat = party.SeatOf(player);
        if (!party.IsAiSeat(seat)) return;
        BotSelectionPrompt? prompt = BotSelectionCapture.ClaimFor(player);
        List<CardModel>? raw = null;
        if (prompt != null)
        {
            try
            {
                raw = BotSelectionCapture.RebuildCandidates(prompt);
            }
            catch (Exception e)
            {
                Log.Warn($"Seat {seat} RebuildCandidates({prompt}) failed: {e.Message}");
                raw = null;
            }
        }
        party.PendingChoices.Add(new PendingRemoteChoice
        {
            Seat = seat,
            Player = player,
            ChoiceId = choiceId,
            EnqueuedMs = Time.GetTicksMsec(),
            Prompt = prompt,
            RawCandidates = raw,
        });
    }

    private static void RequestEnqueuePostfix(GameAction action)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        if (action is ReadyToBeginEnemyTurnAction && action.OwnerId == party.Net.NetId)
        {
            party.RelayReadyToBeginEnemyTurn();
        }
    }

    private static void RunManagerCleanUpPostfix(RunManager __instance)
    {
        IsChangingRooms = false;
        BotSelectionCapture.Clear();
        HybridHostBridge.ActiveHostService = null;
        Entry.Coordinator?.ClearLocalAfkAutopilot();
        SpireDojoRun.OnRunCleanup();
        Entry.TutorController?.OnRunCleanup();
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        bool wasHybrid = party.IsHybridMultiplayer;
        party.Detach();
        if (!wasHybrid)
        {
            try
            {
                __instance.RunLobby = null;
            }
            catch { }
        }
    }

    private static void PrepareSoloBotsPartyForAbandon()
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party != null && !party.IsHybridMultiplayer)
        {
            party.SetLocalSeatAfkAutopilot(false);
            party.PendingChoices.Clear();
            party.PendingMendTarget.Clear();
            party.ActiveCardReward.Clear();
            party.CardRewardAlternatives.Clear();
        }
        if (SoloBotsAbandonHelper.ShouldDeleteIsolatedAiSaveOnAbandon(isLocalAiHost: true, isHybridMultiplayer: party?.IsHybridMultiplayer == true))
        {
            AiPartyRun.DeleteSavedRun();
        }
    }

    private static bool RunLobbyAbandonRunPrefix(RunLobby __instance)
    {
        if (__instance._netService is not LocalAiHostNetService localNet)
        {
            return true; // Real multiplayer (Steam/ENet Host/Client) -> keep vanilla behavior untouched.
        }

        if (!SoloBotsAbandonHelper.ShouldBypassNetHostCastOnAbandon(isLocalAiHost: true, remoteHumanCount: 0))
        {
            return true;
        }

        Log.Info("[Abandon] Abandoning Solo+Bots run as local host (bypassing RunLobby NetHostGameService cast).");
        try
        {
            PrepareSoloBotsPartyForAbandon();
            __instance._lobbyListener?.RunAbandoned();
            localNet.Disconnect(NetError.QuitGameOver, now: false);
        }
        catch (Exception e)
        {
            Log.Error($"[Abandon] Solo+Bots abandon via RunLobby failed: {e}");
            try
            {
                RunManager? rm = RunManager.Instance;
                if (rm != null)
                {
                    TaskHelper.RunSafely(rm.AbandonInternal());
                }
            }
            catch { }
        }
        return false;
    }

    private static bool RunManagerAbandonPrefix(RunManager __instance)
    {
        if (__instance.NetService is not LocalAiHostNetService localNet || __instance.RunLobby != null)
        {
            return true;
        }

        Log.Info("[Abandon] Solo+Bots RunManager.Abandon called with null RunLobby — invoking AbandonInternal directly.");
        try
        {
            PrepareSoloBotsPartyForAbandon();
            TaskHelper.RunSafely(__instance.AbandonInternal());
            localNet.Disconnect(NetError.QuitGameOver, now: false);
        }
        catch (Exception e)
        {
            Log.Error($"[Abandon] Solo+Bots fallback abandon failed: {e}");
        }
        return false;
    }

    private static void PauseMenuInitializePostfix(NPauseMenu __instance, IRunState runState)
    {
        try
        {
            AiPartyRun? party = AiPartyRun.Current;
            RunManager? rm = RunManager.Instance;
            if (party == null || rm == null || __instance._giveUpButton == null)
            {
                return;
            }

            bool isLocalAiHost = rm.NetService is LocalAiHostNetService;
            bool isGameOver = runState?.IsGameOver == true;
#if !STS2_V0111
            isGameOver = isGameOver || rm.HasRunEnded;
#endif
            int remoteHumans = SoloBotsAbandonHelper.CountRemoteHumans(
                isLocalAiHost,
                party.IsHybridMultiplayer,
                party.HumanSeats.Count);

            if (SoloBotsAbandonHelper.ShouldEnableGiveUpInPauseMenu(
                    isLocalAiHost,
                    party.IsHybridMultiplayer,
                    remoteHumans,
                    rm.IsInProgress,
                    isGameOver))
            {
                __instance._giveUpButton.Visible = true;
                __instance._giveUpButton.Enable();
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Abandon] PauseMenuInitializePostfix error: {e.Message}");
        }
    }

    private static void CardRewardAlternativesPostfix(CardReward cardReward, IReadOnlyList<CardRewardAlternative> __result)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null || cardReward == null) return;
        int seat = party.SeatOf(cardReward.Player);
        if (!party.IsAiSeat(seat)) return;
        party.CardRewardAlternatives[cardReward] = __result;
    }

    private static void RewardsBeforeLeavingRoomPostfix(RewardsSetSynchronizer __instance)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        try
        {
            for (int seat = 0; seat < party.SeatCount; seat++)
            {
                AiVirtualClient? client = party.Client(seat);
                if (client == null || seat >= __instance._rewardStates.Count) continue;
                var stack = __instance._rewardStates[seat].rewardsStack;
                for (int guard = stack.Count; stack.Count > 0 && guard > 0; guard--)
                {
                    RewardsSet top = stack[stack.Count - 1].set;
                    client.Send(new RewardSetSkippedMessage { location = client.Location, setId = top.Id });
                }
            }
            party.ActiveCardReward.Clear();
            party.CardRewardAlternatives.Clear();
        }
        catch (Exception e)
        {
            Log.Warn($"RewardsBeforeLeavingRoomPostfix error: {e.Message}");
        }
    }

    private static void RestSiteBeforeExitedPostfix(RestSiteSynchronizer __instance)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        try
        {
            for (int seat = 0; seat < party.SeatCount; seat++)
            {
                AiVirtualClient? client = party.Client(seat);
                if (client == null) continue;
                if (__instance.GetOptionsForPlayer(client.Player).Count > 0)
                {
                    client.Send(new RestSiteSkippedMessage { Location = client.Location });
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"RestSiteBeforeExitedPostfix error: {e.Message}");
        }
    }

#if STS2_V0115
    private static void MerchantBeforeExitedPostfix(MerchantSynchronizer __instance)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party == null) return;
        try
        {
            for (int seat = 0; seat < party.SeatCount; seat++)
            {
                AiVirtualClient? client = party.Client(seat);
                if (client == null) continue;
                client.Send(new ExitingMerchantRoomMessage { Location = client.Location });
            }
            Log.Info($"[Transition] Relayed ExitingMerchantRoomMessage for {party.AiSeats.Count} AI seat(s)");
        }
        catch (Exception e)
        {
            Log.Warn($"MerchantBeforeExitedPostfix error: {e.Message}");
        }
    }
#endif

#if !STS2_V0111
    private static void OnMerchantExitedPrefix(MerchantSynchronizer __instance)
    {
        if (AiPartyRun.Current == null) return;
        Log.Info($"[Transition] OnMerchantExited BEGIN (inventories={__instance._inventories?.Count ?? -1})");
    }

    private static Exception? OnMerchantExitedFinalizer(MerchantSynchronizer __instance, Exception? __exception)
    {
        if (AiPartyRun.Current == null) return __exception;
        if (__exception != null)
        {
            Log.Error($"[Transition] OnMerchantExited THREW (swallowed to prevent black-screen freeze!): {__exception}");
            try { __instance._inventories?.Clear(); } catch { }
            return null;
        }
        Log.Info("[Transition] OnMerchantExited OK");
        return null;
    }
#endif

    private static void MoveToMapCoordPrefix()
    {
        if (AiPartyRun.Current == null) return;
        Log.Info("[Transition] MoveToMapCoordAction.ExecuteAction BEGIN");
    }

    private static void MoveToMapCoordPostfix(Task __result)
    {
        if (AiPartyRun.Current == null || __result == null) return;
        _ = ObserveTransitionTask("MoveToMapCoordAction.ExecuteAction", __result);
    }

    private static void EnterMapPointPrefix()
    {
        if (AiPartyRun.Current == null) return;
        IsChangingRooms = true;
        Log.Info("[Transition] RunManager.EnterMapPointInternal BEGIN");
    }

    private static void EnterMapPointPostfix(Task __result)
    {
        if (AiPartyRun.Current == null || __result == null) return;
        _ = ObserveTransitionTask("RunManager.EnterMapPointInternal", __result, clearChangingRooms: true);
    }

    private static async Task ObserveTransitionTask(string label, Task task, bool clearChangingRooms = false)
    {
        try
        {
            await task;
            Log.Info($"[Transition] {label} COMPLETED");
        }
        catch (Exception e)
        {
            Log.Error($"[Transition] {label} FAULTED: {e}");
            // Safety recovery: never leave the player stuck on a black FadeOut screen!
            try { _ = RunManager.Instance?.FadeIn(false); } catch { }
        }
        finally
        {
            if (clearChangingRooms) IsChangingRooms = false;
        }
    }
}
