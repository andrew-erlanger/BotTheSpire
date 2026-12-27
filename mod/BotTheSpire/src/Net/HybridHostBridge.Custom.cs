using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using BotTheSpire.Ui;

namespace BotTheSpire.Net;

/// <summary>
/// Custom Mode (<see cref="NCustomRunScreen"/>) hooks across STS2 v0.111.1, v0.114.0, and v0.115.0.
/// Enables inline AI teammates inside both Multiplayer Host Custom lobbies (modifiers + seed + friends + bots)
/// and Singleplayer Custom runs (0 bots = pure vanilla; 1–3 bots = <see cref="AiPartyRun"/> with modifiers &amp; seed preserved).
/// </summary>
public static partial class HybridHostBridge
{
    private static void InstallCustomPatches(Harmony harmony)
    {
        PatchMethod(harmony, typeof(NCustomRunScreen), nameof(NCustomRunScreen.InitializeMultiplayerAsHost),
            postfix: nameof(CustomInitHostPostfix));
        PatchMethod(harmony, typeof(NCustomRunScreen), nameof(NCustomRunScreen.InitializeSingleplayer),
            postfix: nameof(CustomInitSingleplayerPostfix));
        PatchMethod(harmony, typeof(NCustomRunScreen), nameof(NCustomRunScreen.OnEmbarkPressed),
            prefix: nameof(CustomOnEmbarkPressedPrefix));
        PatchMethod(harmony, typeof(NCustomRunScreen), nameof(NCustomRunScreen.OnSubmenuClosed),
            postfix: nameof(CharSelectClosedPostfix));
        PatchMethod(harmony, typeof(NCustomRunScreen), nameof(NCustomRunScreen.CleanUpLobby),
            postfix: nameof(CharSelectCleanUpLobbyPostfix));
    }

    private static void CustomInitHostPostfix(NCustomRunScreen __instance, INetGameService gameService)
    {
        if (gameService is not NetHostGameService host || __instance == null || __instance._lobby == null)
        {
            return;
        }
        ActiveHostService = host;

        UnifiedPanelBinding binding = UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(
            UnifiedLobbyScreenKind.Custom,
            UnifiedLobbyNetRole.Host,
            NativeLobbyBotPanel.ActiveEntryMode);
        Log.Info($"[HybridHostBridge] Host entered NCustomRunScreen ({host.Platform}) — unified panel binding: {binding}.");
        if (binding != UnifiedPanelBinding.MultiplayerHost)
        {
            return;
        }
        try
        {
            NativeLobbyBotPanel.EnsureAttached()?.BindCustomStartLobby(__instance, __instance._lobby, host);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] Failed to bind NativeLobbyBotPanel on Custom StartRunLobby: {e.Message}");
        }
    }

    private static void CustomInitSingleplayerPostfix(NCustomRunScreen __instance)
    {
        if (__instance == null || __instance._lobby == null)
        {
            return;
        }
        UnifiedLobbyNetRole role = __instance._lobby.NetService.Type switch
        {
            NetGameType.Host => UnifiedLobbyNetRole.Host,
            NetGameType.Client => UnifiedLobbyNetRole.Client,
            _ => UnifiedLobbyNetRole.Singleplayer,
        };
        UnifiedPanelBinding binding = UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(
            UnifiedLobbyScreenKind.Custom,
            role,
            NativeLobbyBotPanel.ActiveEntryMode);
        if (binding != UnifiedPanelBinding.SoloDrawer && binding != UnifiedPanelBinding.SoloExpanded)
        {
            return;
        }
        Log.Info($"[HybridHostBridge] Entered Singleplayer NCustomRunScreen — binding AI Teammates ({binding}).");
        try
        {
            NativeLobbyBotPanel.EnsureAttached()?.BindCustomSoloLobby(__instance, __instance._lobby);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] Failed to bind NativeLobbyBotPanel on Custom Solo Staging: {e.Message}");
        }
    }

    private static bool CustomOnEmbarkPressedPrefix(NCustomRunScreen __instance)
    {
        if (__instance == null || __instance._lobby == null)
        {
            return true;
        }
        if (__instance._lobby.NetService.Type != NetGameType.Singleplayer)
        {
            // Hybrid Custom Host: native embark keeps seed, modifiers, and GameMode synced to all real peers.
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
            UnifiedLobbyScreenKind.Custom,
            stagedCount);
        if (target != SinglePlayerLaunchTarget.AiParty)
        {
            // 0 staged bots -> pure untouched vanilla Custom Singleplayer.
            return true;
        }
        try
        {
            if (__instance._selectedButton != null && __instance._selectedButton.IsLocked)
            {
                return true;
            }
            panel.LaunchStagedCustomSoloRun(__instance);
            return false;
        }
        catch (Exception e)
        {
            Log.Error($"[HybridHostBridge] CustomOnEmbarkPressedPrefix failed, falling back to vanilla: {e}");
            return true;
        }
    }
}
