using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using BotTheSpire.Ui;
#if !STS2_V0111
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Timeline.Epochs;
#endif

namespace BotTheSpire.Net;

/// <summary>
/// Dread Mode (<c>GameMode.Dread</c>, sts2 v0.114.0 / v0.115.0) support for AI bots.
///
/// Vanilla flow (decompiled): Main Menu → Multiplayer → Host → Dread →
/// <c>NMultiplayerHostSubmenu.StartHostAsync(GameMode.Dread)</c> → <c>NDreadScreen.InitializeMultiplayerAsHost(netService, 4)</c>,
/// a dedicated <c>NSubmenu</c> + <c>IStartRunLobbyListener</c> that owns its own <c>StartRunLobby(GameMode.Dread)</c>
/// (A10 locked, no seed / modifier / game-mode edits). Guests join through <c>NJoinFriendScreen</c> →
/// <c>NDreadScreen.InitializeMultiplayerAsClient</c>; the host kicks guests without <c>DreadEpoch</c>.
///
/// The bot plumbing (virtual peers 9001..9003, <see cref="AddBotToStartLobby"/>, <see cref="InjectBotMessage{T}"/>) is
/// lobby-agnostic, so this file only has to (1) bind <see cref="NativeLobbyBotPanel"/> to <c>NDreadScreen</c> exactly like
/// <c>NCharacterSelectScreen</c>, (2) publish <see cref="ActiveHostService"/> so BubbleSync can push bot names to modded
/// guests, and (3) route a Solo + AI Squad Dread embark through <see cref="AiPartyRun.LaunchNewRunAsync"/> with
/// <c>GameMode.Dread</c>. Embarking a hybrid Dread lobby stays 100% vanilla (<c>NDreadScreen.OnEmbarkPressed</c>), so Dread's
/// seed, A10 and empty modifier list are preserved untouched.
/// On v0.111.1 (no Dread Mode) every entry point compiles to a no-op.
/// </summary>
public static partial class HybridHostBridge
{
    /// <summary>True on sts2 builds that ship Dread Mode (v0.114.0+).</summary>
#if STS2_V0111
    public static bool BuildSupportsDread => false;
#else
    public static bool BuildSupportsDread => true;
#endif

    /// <summary>True when the local profile has revealed the Dread epoch (same gate as <c>NMultiplayerHostSubmenu.RefreshButtons</c>).</summary>
    public static bool IsDreadEpochRevealed()
    {
#if STS2_V0111
        return false;
#else
        try
        {
            return SaveManager.Instance != null && SaveManager.Instance.IsEpochRevealed<DreadEpoch>();
        }
        catch
        {
            return false;
        }
#endif
    }

    private static void InstallDreadPatches(Harmony harmony)
    {
#if STS2_V0111
        Log.Info("[HybridHostBridge] sts2 v0.111.1 has no Dread Mode — NDreadScreen patches skipped.");
#else
        PatchMethod(harmony, typeof(NDreadScreen), nameof(NDreadScreen.InitializeMultiplayerAsHost),
            postfix: nameof(DreadInitHostPostfix));
        PatchMethod(harmony, typeof(NDreadScreen), nameof(NDreadScreen.InitializeSingleplayer),
            postfix: nameof(DreadInitSingleplayerPostfix));
        PatchMethod(harmony, typeof(NDreadScreen), nameof(NDreadScreen.OnEmbarkPressed),
            prefix: nameof(DreadOnEmbarkPressedPrefix));
        PatchMethod(harmony, typeof(NDreadScreen), nameof(NDreadScreen.OnSubmenuClosed),
            postfix: nameof(CharSelectClosedPostfix));
        PatchMethod(harmony, typeof(NDreadScreen), nameof(NDreadScreen.CleanUpLobby),
            postfix: nameof(CharSelectCleanUpLobbyPostfix));
#endif
    }

    /// <summary>
    /// Opens STS2's native singleplayer <c>NDreadScreen</c> with the Solo + AI Squad panel bound and the configured
    /// squad pre-staged (or the squad carried over from a Standard ⇄ Dread switch). Returns false on v0.111.1,
    /// when Dread is still locked, mid-run, or when the main menu is not ready.
    /// </summary>
    public static bool OpenSoloDreadWithBotsLobby()
    {
#if STS2_V0111
        Log.Warn("[HybridHostBridge] OpenSoloDreadWithBotsLobby ignored: sts2 v0.111.1 has no Dread Mode.");
        return false;
#else
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm != null && rm.IsInProgress)
            {
                Log.Warn("[HybridHostBridge] OpenSoloDreadWithBotsLobby ignored: a run is already in progress.");
                return false;
            }
            if (!IsDreadEpochRevealed())
            {
                Log.Warn("[HybridHostBridge] OpenSoloDreadWithBotsLobby ignored: Dread epoch not revealed on this profile.");
                return false;
            }

            NMainMenu? mm = NGame.Instance?.MainMenu;
            if (mm == null || !GodotObject.IsInstanceValid(mm) || mm.SubmenuStack == null)
            {
                Log.Warn("[HybridHostBridge] OpenSoloDreadWithBotsLobby ignored: MainMenu/SubmenuStack not ready.");
                return false;
            }

            NSubmenuStack stack = mm.SubmenuStack;
            while (stack.Peek() != null)
            {
                stack.Pop();
            }

            NativeLobbyBotPanel.SetEntryMode(LobbyEntryMode.SoloWithBots);
            NativeLobbyBotPanel.RequestPrestageNextSoloLobby();
            NDreadScreen screen = stack.GetSubmenuType<NDreadScreen>();
            screen.InitializeSingleplayer();
            stack.Push(screen);

            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(screen)) TrySelectConfiguredHumanCharacterIn(screen._charButtonContainer);
            }).CallDeferred();
            Log.Info("[HybridHostBridge] Opened native NDreadScreen (Solo + AI Squad, A10 Dread).");
            return true;
        }
        catch (Exception e)
        {
            NativeLobbyBotPanel.ClearEntryMode();
            Log.Error($"[HybridHostBridge] OpenSoloDreadWithBotsLobby failed: {e}");
            return false;
        }
#endif
    }

#if !STS2_V0111
    private static UnifiedLobbyNetRole UnifiedRoleOf(INetGameService? net) => net?.Type switch
    {
        NetGameType.Host => UnifiedLobbyNetRole.Host,
        NetGameType.Client => UnifiedLobbyNetRole.Client,
        _ => UnifiedLobbyNetRole.Singleplayer,
    };

    private static void DreadInitHostPostfix(NDreadScreen __instance, INetGameService gameService)
    {
        if (gameService is not NetHostGameService host || __instance == null || __instance._lobby == null)
        {
            return;
        }
        // Publish the host service even for vanilla entries so BubbleSync / name sync behave like Character Select.
        ActiveHostService = host;

        UnifiedPanelBinding binding = UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(
            UnifiedLobbyScreenKind.Dread, UnifiedLobbyNetRole.Host, NativeLobbyBotPanel.ActiveEntryMode);
        Log.Info($"[HybridHostBridge] Host entered NDreadScreen ({host.Platform}, {DreadModeLobbyHelper.DreadLobbyTag} A{DreadModeLobbyHelper.DreadAscension}) — unified panel binding: {binding}.");
        if (binding != UnifiedPanelBinding.MultiplayerHost)
        {
            return;
        }
        try
        {
            NativeLobbyBotPanel.EnsureAttached()?.BindDreadStartLobby(__instance, __instance._lobby, host);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] Failed to bind NativeLobbyBotPanel on Dread StartRunLobby: {e.Message}");
        }
    }

    private static void DreadInitSingleplayerPostfix(NDreadScreen __instance)
    {
        if (__instance == null || __instance._lobby == null)
        {
            return;
        }
        UnifiedPanelBinding binding = UnifiedMenuFlowHelper.ResolveUnifiedPanelBinding(
            UnifiedLobbyScreenKind.Dread, UnifiedRoleOf(__instance._lobby.NetService), NativeLobbyBotPanel.ActiveEntryMode);
        if (binding != UnifiedPanelBinding.SoloDrawer && binding != UnifiedPanelBinding.SoloExpanded)
        {
            return;
        }
        Log.Info($"[HybridHostBridge] Entered Singleplayer NDreadScreen — binding AI Teammates ({binding}, Dread).");
        try
        {
            NativeLobbyBotPanel.EnsureAttached()?.BindDreadSoloLobby(__instance, __instance._lobby);
        }
        catch (Exception e)
        {
            Log.Warn($"[HybridHostBridge] Failed to bind NativeLobbyBotPanel on Dread Solo Staging: {e.Message}");
        }
    }

    private static bool DreadOnEmbarkPressedPrefix(NDreadScreen __instance)
    {
        if (__instance == null || __instance._lobby == null)
        {
            return true;
        }
        if (__instance._lobby.NetService.Type != NetGameType.Singleplayer)
        {
            // Hybrid host: vanilla embark (SetReady → BeginRunForAllPlayers) keeps Dread's seed/A10/no-modifiers intact.
            return true;
        }
        NativeLobbyBotPanel? panel = NativeLobbyBotPanel.Instance;
        if (panel == null || !panel.HasStagedSoloBotsFor(__instance))
        {
            // Zero staged bots → vanilla solo Dread (rotation streaks etc. untouched).
            return true;
        }
        try
        {
            if (__instance._selectedButton == null || __instance._selectedButton.IsLocked || __instance._doingChainAnimation)
            {
                return true;
            }
            panel.LaunchStagedDreadSoloRun(__instance);
            return false;
        }
        catch (Exception e)
        {
            Log.Error($"[HybridHostBridge] DreadOnEmbarkPressedPrefix failed, falling back to vanilla: {e}");
            return true;
        }
    }
#endif
}
