#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using BotTheSpire.Brain;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.PureCs.Telemetry;
using BotTheSpire.Telemetry;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using SpireHost.Driver;

namespace BotTheSpire.DevApi;

/// <summary>
/// Frame-consistent read-model builders executed exclusively on Godot's main render thread.
/// </summary>
public static class DevGameStateReader
{
    public static string GetBuildFlavor() => "standard";

    public static string GetSts2Version() =>
#if STS2_V0115
        "v0.115.0";
#elif STS2_V0111
        "v0.111.1";
#else
        "v0.114.0";
#endif

    internal static bool IsRunChangingRooms(RunManager? rm) =>
#if STS2_V0111
        RemoteSeatPatches.IsChangingRooms;
#else
        (rm?.IsChangingRooms ?? false) || RemoteSeatPatches.IsChangingRooms;
#endif

    public static string GetBuildSha() =>
        !string.IsNullOrEmpty(Entry.ModShortSha) ? Entry.ModShortSha : Entry.ModVersion;

    public static Player? ResolveLocalPlayer(RunState? run, out int localSeat)
    {
        localSeat = 0;
        if (run == null || run.Players.Count == 0) return null;

        AiPartyRun? party = AiPartyRun.Current;
        if (party != null && party.LocalSeat >= 0 && party.LocalSeat < run.Players.Count)
        {
            localSeat = party.LocalSeat;
            return run.Players[localSeat];
        }

        try
        {
            Player? me = LocalContext.GetMe(run);
            if (me != null)
            {
                for (int i = 0; i < run.Players.Count; i++)
                {
                    if (ReferenceEquals(run.Players[i], me) || run.Players[i].NetId == me.NetId)
                    {
                        localSeat = i;
                        return me;
                    }
                }
            }
        }
        catch { }

        return run.Players[0];
    }

    public static RunState? GetActiveRun(out RunManager? rm, out bool isInRun, out bool isGameOver)
    {
        rm = RunManager.Instance;
        RunState? run = (rm != null && rm.IsInProgress) ? rm.State : null;
        if (run == null)
        {
            isInRun = false;
            isGameOver = false;
            return null;
        }

        NGameOverScreen? gameOver = null;
        try { gameOver = NOverlayStack.Instance?.Peek() as NGameOverScreen; } catch { }
        bool hasGameOverOverlay = gameOver != null && GodotObject.IsInstanceValid(gameOver);
#if STS2_V0111
        isGameOver = run.IsGameOver || hasGameOverOverlay || (rm != null && rm.IsGameOver);
#else
        isGameOver = run.IsGameOver || hasGameOverOverlay || (rm != null && (rm.HasRunEnded || rm.IsGameOver));
#endif
        isInRun = !isGameOver;
        return run;
    }

    public static string GetRunModeString(RunState? run)
    {
        if (run == null) return "None";
        AiPartyRun? party = AiPartyRun.Current;
        if (party != null) return party.IsHybridMultiplayer ? "hybrid" : "coop_ai";
        if (SpireDojoRun.IsActive) return "dojo_1p";
        if (run.Players.Count > 1) return "coop_vanilla";
        return "solo_1p";
    }

    public static string ResolveSceneName(RunState? run, RunManager? rm, bool isGameOver)
    {
        if (run == null || rm == null || !rm.IsInProgress)
        {
            var mm = NGame.Instance?.MainMenu;
            if (mm != null && GodotObject.IsInstanceValid(mm) && mm.IsVisibleInTree())
            {
                object? sub = mm.SubmenuStack?.Peek();
                if (sub is NCharacterSelectScreen) return "CharacterSelect";
                if (sub is NMultiplayerLoadGameScreen) return "LoadGame";
                return sub != null ? sub.GetType().Name : "MainMenu";
            }
            return "Startup";
        }

        if (isGameOver) return "GameOver";

        IOverlayScreen? topOverlay = null;
        try
        {
            if (NOverlayStack.Instance != null && GodotObject.IsInstanceValid(NOverlayStack.Instance) && NOverlayStack.Instance.ScreenCount > 0)
            {
                topOverlay = NOverlayStack.Instance.Peek();
            }
        }
        catch { }

        if (topOverlay is NChooseARelicSelection) return "ChooseRelic";
        if (topOverlay is NCardRewardSelectionScreen) return "CardReward";
        if (topOverlay is NChooseABundleSelectionScreen) return "Bundle";
        if (topOverlay is NCardGridSelectionScreen) return "CardSelect";
        if (topOverlay is NCrystalSphereScreen) return "CrystalSphere";
        if (topOverlay is NRewardsScreen rs && !(rs._isTerminal && IsMapOpenNow())) return "Reward";

        Player? lp = ResolveLocalPlayer(run, out _);
        if (lp != null && BotSelectionCapture.PeekActiveLocalPrompt(lp) != null)
        {
            return "CardSelect";
        }

        if (IsMapOpenNow()) return "Map";

        if (CombatManager.Instance?.IsInProgress == true)
        {
            return "Combat";
        }

        return run.CurrentRoom switch
        {
            CombatRoom => "CombatPost",
            MerchantRoom => "Shop",
            RestSiteRoom => "RestSite",
            EventRoom => "Event",
            TreasureRoom => "Treasure",
            null => "RunTransition",
            _ => run.CurrentRoom.GetType().Name,
        };
    }

    public static bool IsMapOpenNow()
    {
        try
        {
            return NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance) && NMapScreen.Instance.IsOpen;
        }
        catch
        {
            return false;
        }
    }

    public static List<string> CollectActiveOverlays()
    {
        var list = new List<string>(8);
        if (Entry.BotHub?.IsVisible == true) list.Add("BotHub");
        if (Entry.OptionsOverlay?.IsVisible == true) list.Add("ModOptions");
        if (Entry.TutorOverlay?.IsVisible == true) list.Add(Entry.TutorOverlay.IsHintMode ? "TutorHint" : "TutorCritique");
        if (Entry.TutorWhisper?.IsVisible == true) list.Add("TutorWhisper");
        if (Entry.TutorGolfOverlay?.IsVisible == true) list.Add("TutorGolf");
        if (Entry.Shinigami?.IsVisible == true) list.Add("Shinigami");
        if (Entry.Comms?.IsWheelOpen == true) list.Add("CommsWheel");
        if (Entry.Comms?.IsChatActive == true) list.Add("CommsChat");
        if (Entry.SuperlativesOverlay?.IsShowing == true) list.Add("FilmRoom");
        if (Entry.DebugShot?.IsOpen == true) list.Add("DebugScreenshot");
        if (CrashSessionTracker.IsRecoveryBannerVisible) list.Add("CrashRecoveryBanner");
        if (CrashSessionTracker.IsSafeModeBannerVisible) list.Add("SafeModeBanner");
        if (Entry.BugReportModal?.IsVisible == true) list.Add("BugReportModal");
        try
        {
            if (NOverlayStack.Instance != null && GodotObject.IsInstanceValid(NOverlayStack.Instance) && NOverlayStack.Instance.ScreenCount > 0)
            {
                IOverlayScreen? top = NOverlayStack.Instance.Peek();
                if (top != null) list.Add($"STS2:{top.GetType().Name}");
            }
        }
        catch { }
        return list;
    }

    public static Dictionary<string, object?> BuildIndexPayload(DevApiSessionInfo session, ulong frameSeq)
    {
        RunState? run = GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
        string scene = ResolveSceneName(run, rm, isGameOver);
        string room = run?.CurrentRoom?.GetType().Name ?? "None";
        string baseUrl = session.BaseUrl;

        return new Dictionary<string, object?>
        {
            ["name"] = "BotTheSpire Dev Remote API",
            ["api_version"] = "v1",
            ["mod_version"] = Entry.Version,
            ["sts2_version"] = GetSts2Version(),
            ["build_flavor"] = GetBuildFlavor(),
            ["build_sha"] = session.BuildSha,
            ["pid"] = session.Pid,
            ["port"] = session.Port,
            ["base_url"] = baseUrl,
            ["frame_seq"] = frameSeq,
            ["in_run"] = inRun,
            ["scene"] = scene,
            ["room"] = room,
            ["capabilities"] = new[]
            {
                "openapi", "snapshot", "etag", "sse", "wait",
                "combat", "map", "screen", "actions", "execute",
                "party", "config", "session", "ui_layout", "ui_invoke", "screenshot",
                "scenarios", "mutate"
            },
            ["links"] = new Dictionary<string, string>
            {
                ["self"] = $"{baseUrl}/v1/",
                ["openapi"] = $"{baseUrl}/v1/openapi.json",
                ["meta"] = $"{baseUrl}/v1/meta",
                ["snapshot"] = $"{baseUrl}/v1/snapshot",
                ["session"] = $"{baseUrl}/v1/session",
                ["config"] = $"{baseUrl}/v1/config",
                ["run"] = $"{baseUrl}/v1/run",
                ["party"] = $"{baseUrl}/v1/party",
                ["combat"] = $"{baseUrl}/v1/combat",
                ["map"] = $"{baseUrl}/v1/map",
                ["screen"] = $"{baseUrl}/v1/screen",
                ["actions"] = $"{baseUrl}/v1/actions",
                ["execute"] = $"{baseUrl}/v1/actions/execute",
                ["tutor"] = $"{baseUrl}/v1/tutor",
                ["shinigami"] = $"{baseUrl}/v1/shinigami",
                ["telemetry"] = $"{baseUrl}/v1/telemetry",
                ["net"] = $"{baseUrl}/v1/net",
                ["ui_widgets"] = $"{baseUrl}/v1/ui/widgets",
                ["ui_layout"] = $"{baseUrl}/v1/ui/layout",
                ["ui_invoke"] = $"{baseUrl}/v1/ui/invoke",
                ["ui_hotkey"] = $"{baseUrl}/v1/ui/hotkey",
                ["screenshot"] = $"{baseUrl}/v1/viewport/screenshot.png",
                ["debug_scenarios"] = $"{baseUrl}/v1/debug/scenarios",
                ["debug_load_scenario"] = $"{baseUrl}/v1/debug/load-scenario",
                ["debug_mutate"] = $"{baseUrl}/v1/debug/mutate",
                ["events"] = $"{baseUrl}/v1/events",
                ["wait"] = $"{baseUrl}/v1/wait",
            },
        };
    }

    public static Dictionary<string, object?> BuildMetaPayload(ulong frameSeq)
    {
        RunState? run = GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
        Vector2 vp = DevWidgetRegistry.GetViewportSize();
        var perf = Entry.GetDevPerfSnapshot();
        var brainDiag = Entry.Coordinator?.GetBrainDiagnostics();
        CrashRecoveryEnvMetadata cr = CrashSessionTracker.GetEnvMetadata();

        return new Dictionary<string, object?>
        {
            ["mod_version"] = Entry.Version,
            ["sts2_version"] = GetSts2Version(),
            ["build_flavor"] = GetBuildFlavor(),
            ["build_sha"] = GetBuildSha(),
            ["brain_engine"] = brainDiag?.Engine ?? "",
            ["active_model"] = brainDiag?.Model ?? "",
            ["pid"] = System.Environment.ProcessId,
            ["frame_seq"] = frameSeq,
            ["in_run"] = inRun,
            ["is_game_over"] = isGameOver,
            ["scene"] = ResolveSceneName(run, rm, isGameOver),
            ["room"] = run?.CurrentRoom?.GetType().Name ?? "None",
            ["run_mode"] = GetRunModeString(run),
            ["active_overlays"] = CollectActiveOverlays(),
            ["action_busy"] = rm != null && ((rm.ActionExecutor?.IsRunning ?? false) || (rm.ActionQueueSet != null && !rm.ActionQueueSet.IsEmpty)),
            ["safe_mode"] = cr.SafeMode,
            ["crash_recovery"] = new Dictionary<string, object?>
            {
                ["dirty_shutdown_detected"] = cr.DirtyShutdownDetected,
                ["has_pending_recovery"] = cr.HasPendingRecovery,
                ["recovery_banner_visible"] = CrashSessionTracker.IsRecoveryBannerVisible,
                ["safe_mode_banner_visible"] = CrashSessionTracker.IsSafeModeBannerVisible,
                ["boot_error_summary"] = cr.BootErrorSummary,
                ["frozen_crash_exists"] = cr.FrozenCrashExists,
                ["frozen_crash_timestamp_utc"] = cr.FrozenCrashTimestampUtc,
                ["frozen_crash_mod_version"] = cr.FrozenCrashModVersion,
                ["frozen_crash_sts2_version"] = cr.FrozenCrashSts2Version,
                ["frozen_crash_act"] = cr.FrozenCrashAct,
                ["frozen_crash_floor"] = cr.FrozenCrashFloor,
                ["frozen_crash_screen"] = cr.FrozenCrashScreen,
            },
            ["viewport"] = new Dictionary<string, object?>
            {
                ["width"] = MathF.Round(vp.X, 1),
                ["height"] = MathF.Round(vp.Y, 1),
                ["ui_scale"] = MathF.Round(Sts2Theme.GetEffectiveUiScale(vp, Entry.Config), 3),
            },
            ["perf"] = new Dictionary<string, object?>
            {
                ["fps"] = Math.Round(perf.Fps, 1),
                ["p95_frame_ms"] = Math.Round(perf.P95FrameMs, 2),
                ["max_frame_ms"] = Math.Round(perf.MaxFrameMs, 2),
                ["bot_tick_p95_ms"] = Math.Round(perf.BotTickP95Ms, 2),
                ["bot_tick_max_ms"] = Math.Round(perf.BotTickMaxMs, 2),
                ["gc_mb"] = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1),
                ["canvas_nodes"] = Entry.CountBotCanvasNodes(),
            },
        };
    }

    public static Dictionary<string, object?> BuildNetPayload(ulong frameSeq)
    {
        RunManager? rm = RunManager.Instance;
        INetGameService? net = (rm != null && rm.IsInProgress && rm.NetService != null)
            ? rm.NetService
            : ((INetGameService?)HybridHostBridge.ActiveHostService ?? rm?.NetService);

        string netType = net?.Type.ToString() ?? "None";
        bool isConnected = net?.IsConnected ?? false;
        int peerCount = 0;
        ulong? localNetId = null;
        int? enetPort = HybridHostBridge.ActiveENetPort;

        if (net != null)
        {
            if (isConnected)
            {
                try { localNetId = net.NetId; } catch { }
            }

            if (net is NetHostGameService host)
            {
                peerCount = host.ConnectedPeers?.Count ?? 0;
                if (host.NetHost is not ENetHost)
                {
                    enetPort = null;
                }
            }
            else if (net is LocalAiHostNetService)
            {
                peerCount = AiPartyRun.Current?.AiSeats.Count ?? 0;
                enetPort = null;
            }
            else if (net is NetClientGameService)
            {
                peerCount = isConnected ? 1 : 0;
                enetPort = null;
            }
            else
            {
                enetPort = null;
            }
        }
        else
        {
            enetPort = null;
        }

        int pendingChoices = AiPartyRun.Current?.PendingChoices.Count ?? 0;
        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["net_type"] = netType,
            ["is_connected"] = isConnected,
            ["peer_count"] = peerCount,
            ["enet_port"] = enetPort,
            ["local_net_id"] = localNetId,
            ["desync_count"] = Entry.DesyncCount,
            ["pending_choices_count"] = pendingChoices,
            ["wire_roundtrip_errors"] = HybridHostBridge.WireRoundTripErrors,
        };
    }

    public static Dictionary<string, object?> BuildSessionPayload(ulong frameSeq)
    {
        RunState? run = GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
        AiSavedRunSummary? aiSave = AiPartyRun.TryPeekSavedRun();
        DojoSavedRunSummary? dojoSave = SpireDojoRun.TryPeekSavedRun();
        var mm = NGame.Instance?.MainMenu;

        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["in_run"] = inRun,
            ["is_game_over"] = isGameOver,
            ["scene"] = ResolveSceneName(run, rm, isGameOver),
            ["room"] = run?.CurrentRoom?.GetType().Name ?? "None",
            ["mode"] = GetRunModeString(run),
            ["is_hybrid_multiplayer"] = AiPartyRun.Current?.IsHybridMultiplayer ?? false,
            ["is_dojo"] = SpireDojoRun.IsActive,
            ["is_afk_autopilot"] = AiPartyRun.Current?.IsLocalSeatAfkAutopilot ?? false,
            ["main_menu_visible"] = mm != null && GodotObject.IsInstanceValid(mm) && mm.IsVisibleInTree(),
            ["main_menu_slot_mode"] = MainMenuSingleplayerSlotController.ActiveSlotMode.ToString(),
            ["has_vanilla_save"] = SaveManager.Instance?.HasRunSave == true,
            ["lobby_entry_mode"] = NativeLobbyBotPanel.ActiveEntryMode.ToString(),
            ["has_saved_ai_run"] = aiSave != null,
            ["has_saved_dojo_run"] = dojoSave != null,
            ["saved_ai_summary"] = aiSave == null ? null : new Dictionary<string, object?>
            {
                ["act"] = aiSave.Act,
                ["floor"] = aiSave.Floor,
                ["ascension"] = aiSave.Ascension,
                ["seat_count"] = aiSave.SeatCount,
                ["lineup"] = aiSave.LineupSummary,
            },
            ["saved_dojo_summary"] = dojoSave == null ? null : new Dictionary<string, object?>
            {
                ["act"] = dojoSave.Act,
                ["floor"] = dojoSave.Floor,
                ["ascension"] = dojoSave.Ascension,
                ["character"] = dojoSave.CharacterEntry,
                ["character_title"] = dojoSave.CharacterTitle,
            },
        };
    }

    public static Dictionary<string, object?> BuildConfigPayload()
    {
        Config cfg = Entry.Config ?? Config.CreateDefault();
        return new Dictionary<string, object?>
        {
            ["party_size"] = cfg.PartySize,
            ["human_character"] = cfg.HumanCharacter,
            ["ai_characters"] = cfg.AiCharacters,
            ["ai_archetypes"] = cfg.AiArchetypes,
            ["ai_personalities"] = cfg.AiPersonalities,
            ["seat_quirks"] = cfg.SeatQuirks,
            ["seat_oceans"] = cfg.SeatOceans,
            ["ai_names"] = cfg.AiNames,
            ["ascension"] = cfg.Ascension,
            ["step_delay_ms"] = cfg.StepDelayMs,
            ["brain_mode"] = cfg.BrainMode,
            ["model_precision"] = cfg.ModelPrecision,
            ["bot_temperature"] = MathF.Round(cfg.BotTemperature, 3),
            ["personality_chaos"] = cfg.PersonalityChaos,
            ["speech_bubbles"] = cfg.SpeechBubbles,
            ["enable_free_chat_box"] = cfg.EnableFreeChatBox,
            ["bot_insanity_level"] = cfg.EffectiveBotInsanityLevel,
            ["dialog_duration_scale"] = MathF.Round(cfg.DialogDurationScale, 2),
            ["trash_talk_level"] = cfg.TrashTalkLevel,
            ["roast_duration_sec"] = Math.Round(cfg.RoastDurationSec, 1),
            ["hold_wait_seconds"] = cfg.HoldWaitSeconds,
            ["smart_human_yield"] = cfg.SmartHumanYield,
            ["follow_human_map_vote"] = cfg.FollowHumanMapVote,
            ["bot_map_drawing"] = cfg.BotMapDrawing,
            ["idle_map_doodling"] = cfg.IdleMapDoodling,
            ["sketch_wait_seconds"] = cfg.SketchWaitSeconds,
            ["show_map_color_legend"] = cfg.ShowMapColorLegend,
            ["show_squad_superlatives"] = cfg.ShowSquadSuperlatives,
            ["tutor_what_if_mode"] = cfg.TutorWhatIfMode,
            ["tutor_play_mode"] = cfg.TutorPlayMode.ToString(),
            ["golf_mulligan_on_blunder"] = cfg.GolfMulliganOnBlunder,
            ["tutor_blunder_threshold_pct"] = MathF.Round(cfg.TutorBlunderThresholdPct, 1),
            ["show_tutor_move_badges"] = cfg.ShowTutorMoveBadges,
            ["tutor_enabled_surfaces"] = cfg.TutorEnabledSurfaces,
            ["shinigami_mode"] = cfg.ShinigamiMode,
            ["squad_panel_open_on_start"] = cfg.SquadPanelOpenOnStart,
            ["ui_scale_override"] = MathF.Round(cfg.UiScaleOverride, 2),
            ["dev_api_enabled"] = cfg.DevApiEnabled,
            ["dev_api_port"] = cfg.DevApiPort,
        };
    }

    public static Dictionary<string, object?>? BuildRunPayload(ulong frameSeq)
    {
        RunState? run = GetActiveRun(out _, out _, out bool isGameOver);
        if (run == null) return null;

        Player? lp = ResolveLocalPlayer(run, out int localSeat);
        var mapCoord = run.CurrentMapCoord;
        string seed = "";
        ulong seedHash = 0UL;
        try
        {
            seed = run.Rng?.StringSeed ?? "";
            seedHash = run.Rng?.Seed ?? 0UL;
        }
        catch { }

        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["act"] = run.CurrentActIndex + 1,
            ["act_index"] = run.CurrentActIndex,
            ["act_id"] = run.Act?.Id.Entry ?? "",
            ["floor"] = run.TotalFloor,
            ["act_floor"] = run.ActFloor,
            ["ascension"] = run.AscensionLevel,
            ["seed"] = seed,
            ["seed_hash"] = seedHash,
            ["game_mode"] = run.GameMode.ToString(),
            ["mode"] = GetRunModeString(run),
            ["is_game_over"] = isGameOver,
            ["local_seat"] = localSeat,
            ["gold"] = lp?.Gold ?? 0,
            ["current_coord"] = mapCoord.HasValue
                ? new Dictionary<string, int> { ["row"] = mapCoord.Value.row, ["col"] = mapCoord.Value.col }
                : null,
            ["room"] = run.CurrentRoom?.GetType().Name ?? "None",
            ["deck"] = lp?.Deck?.Cards?.Select(SummarizeDeckCard).ToList() ?? new List<Dictionary<string, object?>>(),
            ["relics"] = lp?.Relics?.Select(r => new Dictionary<string, object?>
            {
                ["id"] = r.Id.Entry,
                ["title"] = SafeLoc(() => r.Title.GetFormattedText(), r.Id.Entry),
                ["counter"] = r.ShowCounter ? r.DisplayAmount : (int?)null,
            }).ToList() ?? new List<Dictionary<string, object?>>(),
            ["potions"] = SerializePotions(lp),
        };
    }

    public static Dictionary<string, object?>? BuildPartyPayload(ulong frameSeq)
    {
        RunState? run = GetActiveRun(out _, out _, out _);
        if (run == null) return null;

        var seats = new List<Dictionary<string, object?>>(run.Players.Count);
        for (int s = 0; s < run.Players.Count; s++)
        {
            Dictionary<string, object?>? dto = BuildSeatPayload(s, frameSeq, includeCards: false);
            if (dto != null) seats.Add(dto);
        }

        AiPartyRun? party = AiPartyRun.Current;
        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["seat_count"] = run.Players.Count,
            ["local_seat"] = party?.LocalSeat ?? 0,
            ["is_hybrid_multiplayer"] = party?.IsHybridMultiplayer ?? false,
            ["is_afk_autopilot"] = party?.IsLocalSeatAfkAutopilot ?? false,
            ["status_banner"] = Entry.Coordinator?.StatusBanner ?? "",
            ["seats"] = seats,
        };
    }

    public static Dictionary<string, object?>? BuildSeatPayload(int seat, ulong frameSeq, bool includeCards = true)
    {
        RunState? run = GetActiveRun(out _, out _, out _);
        if (run == null || seat < 0 || seat >= run.Players.Count) return null;

        Player p = run.Players[seat];
        AiPartyRun? party = AiPartyRun.Current;
        bool isAi = party != null ? party.IsAiSeat(seat) : HybridHostBridge.IsBotPeer(p.NetId);
        bool isLocal = party != null ? seat == party.LocalSeat : LocalContext.IsMe(p);
        bool isAiCtrl = party != null ? party.IsSeatAiControlled(seat) : isAi;
        bool isAfk = !isAi && isLocal && (party?.IsLocalSeatAfkAutopilot ?? false);

        string charEntry = p.Character?.Id.Entry ?? "IRONCLAD";
        string pers = party != null ? party.GetSeatPersonality(seat) : BotPersonality.Balanced;
        string arch = party != null ? party.GetSeatArchetype(seat) : ArchetypeTilt.Auto;
        string quirk = party != null ? party.GetSeatQuirk(seat) : "";
        string ocean = party != null ? party.GetSeatOcean(seat) : BotSoul.CanonicalOceanForPersonality(pers);
        string name = party != null ? party.GetSeatDisplayName(seat) : Config.FormatCharTitle(charEntry);

        string lastAction = isAfk
            ? (party?.LocalSeatLastActionText ?? "")
            : (party?.Client(seat)?.LastActionText ?? (isLocal ? "Human" : ""));

        string[] partyChars = SeatColors.PartyOf(run.Players);
        SeatRgb uiRgb = SeatColorPalette.ResolveUi(partyChars, seat);
        SeatRgb inkRgb = SeatColorPalette.ResolveInk(partyChars, seat);

        SeatHumanDynamics dyn = BotHumanDynamics.Shared.GetSeat(seat);
        float lambda = BotHumanDynamics.Shared.Hawkes.GetIntensity(seat);
        PlayerCombatState? pcs = p.PlayerCombatState;

        var d = new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["seat"] = seat,
            ["net_id"] = p.NetId,
            ["is_local"] = isLocal,
            ["is_ai"] = isAi,
            ["is_human"] = !isAi,
            ["is_ai_controlled"] = isAiCtrl,
            ["is_afk_autopilot"] = isAfk,
            ["character"] = charEntry,
            ["character_title"] = Config.FormatCharTitle(charEntry),
            ["display_name"] = name,
            ["archetype"] = arch,
            ["personality"] = pers,
            ["quirk"] = quirk,
            ["ocean"] = ocean,
            ["temperature"] = MathF.Round(Entry.Config?.BotTemperature ?? 0f, 3),
            ["chaos"] = Entry.Config?.PersonalityChaos ?? BotSoul.ChaosSubtle,
            ["color_ui"] = ToHexRgb(uiRgb),
            ["color_pen"] = ToHexRgb(inkRgb),
            ["hp"] = p.Creature.CurrentHp,
            ["max_hp"] = p.Creature.MaxHp,
            ["block"] = p.Creature.Block,
            ["gold"] = p.Gold,
            ["alive"] = p.Creature.IsAlive,
            ["energy"] = pcs?.Energy ?? p.MaxEnergy,
            ["max_energy"] = pcs?.MaxEnergy ?? p.MaxEnergy,
            ["stars"] = pcs?.Stars ?? 0,
            ["deck_count"] = p.Deck?.Cards?.Count ?? 0,
            ["last_action"] = lastAction,
            ["mood"] = new Dictionary<string, float>
            {
                ["tilt"] = MathF.Round(dyn.Mood.Tilt, 3),
                ["hubris"] = MathF.Round(dyn.Mood.Hubris, 3),
                ["focus"] = MathF.Round(dyn.Mood.Focus, 3),
                ["warmth"] = MathF.Round(dyn.Mood.Warmth, 3),
            },
            ["hawkes_intensity"] = MathF.Round(lambda, 4),
            ["relics"] = p.Relics.Select(r => r.Id.Entry).ToList(),
            ["potions"] = SerializePotions(p),
        };
        if (includeCards)
        {
            d["deck"] = p.Deck?.Cards?.Select(SummarizeDeckCard).ToList() ?? new List<Dictionary<string, object?>>();
        }
        return d;
    }

    public static Dictionary<string, object?>? BuildCombatPayload(ulong frameSeq)
    {
        RunState? run = GetActiveRun(out RunManager? rm, out _, out _);
        CombatManager? cm = CombatManager.Instance;
        if (run == null || cm == null || !cm.IsInProgress) return null;
        CombatState? cs = cm.DebugOnlyGetState();
        if (cs == null) return null;

        Player? lp = ResolveLocalPlayer(run, out int localSeat);
        if (lp == null) return null;

        PlayerCombatState? pcs = lp.PlayerCombatState;
        bool playPhase = rm?.ActionQueueSynchronizer?.CombatState == ActionSynchronizerCombatState.PlayPhase;
        bool actionBusy = rm != null && ((rm.ActionExecutor?.IsRunning ?? false) || (rm.ActionQueueSet != null && !rm.ActionQueueSet.IsEmpty));
        bool readyEnd = cm.IsPlayerReadyToEndTurn(lp);
        bool isLocalTurn = cs.CurrentSide == CombatSide.Player && lp.Creature.IsAlive && playPhase && !readyEnd;

        var handList = new List<Dictionary<string, object?>>();
        if (pcs?.Hand?.Cards != null)
        {
            var handCards = pcs.Hand.Cards;
            for (int i = 0; i < handCards.Count; i++)
            {
                handList.Add(SummarizeCombatCard(handCards[i], i, inHand: true));
            }
        }

        var enemiesList = new List<Dictionary<string, object?>>();
        int enemyIdx = 0;
        var allCreatures = cs.Creatures;
        for (int cIdx = 0; cIdx < allCreatures.Count; cIdx++)
        {
            Creature c = allCreatures[cIdx];
            if (!DevLifecycleAndTelemetryHelper.ShouldIncludeCombatEnemy(c.IsPlayer, c.IsPet, c.IsEnemy)) continue;
            var intentsList = new List<Dictionary<string, object?>>();
            IReadOnlyList<AbstractIntent>? rawIntents = c.Monster?.NextMove?.Intents;
            if (rawIntents != null)
            {
                for (int k = 0; k < rawIntents.Count; k++)
                {
                    AbstractIntent it = rawIntents[k];
                    int? dmg = null;
                    int hits = 0;
                    if (it is AttackIntent atk)
                    {
                        hits = atk.Repeats;
                        try
                        {
                            if (atk.DamageCalc != null) dmg = (int)atk.DamageCalc();
                        }
                        catch { }
                    }
                    intentsList.Add(new Dictionary<string, object?>
                    {
                        ["index"] = k,
                        ["type"] = it.IntentType.ToString(),
                        ["damage"] = dmg,
                        ["hits"] = hits,
                        ["card_count"] = it is StatusIntent st ? st.CardCount : (int?)null,
                        ["label"] = SafeLoc(() => it.IntentTitle.GetFormattedText(), it.IntentType.ToString()),
                    });
                }
            }

            enemiesList.Add(new Dictionary<string, object?>
            {
                ["enemy_index"] = enemyIdx++,
                ["creature_ordinal"] = cIdx,
                ["combat_id"] = c.CombatId,
                ["id"] = c.Monster?.Id.Entry ?? c.Name,
                ["name"] = string.IsNullOrEmpty(c.Name) ? (c.Monster?.Id.Entry ?? "Enemy") : c.Name,
                ["hp"] = c.CurrentHp,
                ["max_hp"] = c.MaxHp,
                ["block"] = c.Block,
                ["alive"] = c.IsAlive,
                ["powers"] = SerializePowers(c),
                ["intents"] = intentsList,
            });
        }

        var orbsList = new List<Dictionary<string, object?>>();
        if (pcs?.OrbQueue?.Orbs != null)
        {
            var orbs = pcs.OrbQueue.Orbs;
            for (int i = 0; i < orbs.Count; i++)
            {
                orbsList.Add(new Dictionary<string, object?>
                {
                    ["slot"] = i,
                    ["id"] = orbs[i].Id.Entry,
                    ["passive"] = (int)orbs[i].PassiveVal,
                    ["evoke"] = (int)orbs[i].EvokeVal,
                });
            }
        }

        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["round"] = cs.RoundNumber,
            ["side"] = cs.CurrentSide.ToString(),
            ["play_phase"] = playPhase,
            ["action_busy"] = actionBusy,
            ["local_seat"] = localSeat,
            ["ready_to_end_turn"] = readyEnd,
            ["is_local_turn"] = isLocalTurn,
            ["energy"] = pcs?.Energy ?? 0,
            ["max_energy"] = pcs?.MaxEnergy ?? 0,
            ["stars"] = pcs?.Stars ?? 0,
            ["orb_capacity"] = pcs?.OrbQueue?.Capacity ?? 0,
            ["orbs"] = orbsList,
            ["player_powers"] = SerializePowers(lp.Creature),
            ["hand"] = handList,
            ["draw_pile_count"] = pcs?.DrawPile?.Cards?.Count ?? 0,
            ["draw_pile"] = pcs?.DrawPile?.Cards?.Select((c, i) => SummarizeCombatCard(c, i, false)).ToList() ?? new List<Dictionary<string, object?>>(),
            ["discard_pile_count"] = pcs?.DiscardPile?.Cards?.Count ?? 0,
            ["discard_pile"] = pcs?.DiscardPile?.Cards?.Select((c, i) => SummarizeCombatCard(c, i, false)).ToList() ?? new List<Dictionary<string, object?>>(),
            ["exhaust_pile_count"] = pcs?.ExhaustPile?.Cards?.Count ?? 0,
            ["exhaust_pile"] = pcs?.ExhaustPile?.Cards?.Select((c, i) => SummarizeCombatCard(c, i, false)).ToList() ?? new List<Dictionary<string, object?>>(),
            ["enemies"] = enemiesList,
            ["potions"] = SerializePotions(lp),
        };
    }

    public static Dictionary<string, object?>? BuildMapPayload(ulong frameSeq)
    {
        RunState? run = GetActiveRun(out RunManager? rm, out _, out _);
        if (run?.Map == null) return null;

        var visited = new HashSet<MapCoord>();
        if (run.VisitedMapCoords != null)
        {
            foreach (MapCoord mc in run.VisitedMapCoords) visited.Add(mc);
        }

        List<MapPoint> reachable = GetTravelablePoints(run);
        var reachableSet = new HashSet<MapCoord>(reachable.Select(p => p.coord));

        var nodes = new List<Dictionary<string, object?>>();
        foreach (MapPoint pt in run.Map.GetAllMapPoints())
        {
            nodes.Add(new Dictionary<string, object?>
            {
                ["row"] = pt.coord.row,
                ["col"] = pt.coord.col,
                ["point_type"] = pt.PointType.ToString(),
                ["visited"] = visited.Contains(pt.coord),
                ["reachable"] = reachableSet.Contains(pt.coord),
                ["children"] = pt.Children?.Select(ch => new Dictionary<string, int>
                {
                    ["row"] = ch.coord.row,
                    ["col"] = ch.coord.col,
                }).ToList() ?? new List<Dictionary<string, int>>(),
            });
        }

        var votes = new List<Dictionary<string, object?>>();
        MapSelectionSynchronizer? msync = rm?.MapSelectionSynchronizer;
        if (msync != null)
        {
            for (int s = 0; s < run.Players.Count; s++)
            {
                MapVote? v = null;
                try { v = msync.GetVote(run.Players[s]); } catch { }
                votes.Add(new Dictionary<string, object?>
                {
                    ["seat"] = s,
                    ["voted"] = v.HasValue,
                    ["row"] = v?.coord.row,
                    ["col"] = v?.coord.col,
                });
            }
        }

        MapPoint? boss = run.Map.BossMapPoint;
        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["act"] = run.CurrentActIndex + 1,
            ["floor"] = run.TotalFloor,
            ["is_map_open"] = IsMapOpenNow(),
            ["is_travel_enabled"] = NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance) && NMapScreen.Instance.IsTravelEnabled,
            ["current_coord"] = run.CurrentMapCoord.HasValue
                ? new Dictionary<string, int> { ["row"] = run.CurrentMapCoord.Value.row, ["col"] = run.CurrentMapCoord.Value.col }
                : null,
            ["visited_coords"] = run.VisitedMapCoords?.Select(c => new Dictionary<string, int> { ["row"] = c.row, ["col"] = c.col }).ToList() ?? new List<Dictionary<string, int>>(),
            ["reachable_next"] = reachable.Select((p, idx) => new Dictionary<string, object?>
            {
                ["index"] = idx,
                ["row"] = p.coord.row,
                ["col"] = p.coord.col,
                ["point_type"] = p.PointType.ToString(),
            }).ToList(),
            ["boss"] = boss == null ? null : new Dictionary<string, object?>
            {
                ["row"] = boss.coord.row,
                ["col"] = boss.coord.col,
                ["point_type"] = boss.PointType.ToString(),
            },
            ["votes"] = votes,
            ["nodes"] = nodes,
        };
    }

    public static Dictionary<string, object?> BuildScreenPayload(ulong frameSeq)
    {
        RunState? run = GetActiveRun(out RunManager? rm, out _, out bool isGameOver);
        string scene = ResolveSceneName(run, rm, isGameOver);
        var res = new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["screen_type"] = scene,
            ["room"] = run?.CurrentRoom?.GetType().Name ?? "None",
        };

        if (run == null || rm == null) return res;
        Player? lp = ResolveLocalPlayer(run, out int localSeat);
        if (lp == null) return res;

        switch (scene)
        {
            case "ChooseRelic":
            {
                if (NOverlayStack.Instance?.Peek() is NChooseARelicSelection crs && GodotObject.IsInstanceValid(crs))
                {
                    IReadOnlyList<RelicModel> relics = crs._relics ?? Array.Empty<RelicModel>();
                    res["relics"] = relics.Select((r, idx) => new Dictionary<string, object?>
                    {
                        ["index"] = idx,
                        ["id"] = r.Id.Entry,
                        ["title"] = SafeLoc(() => r.Title.GetFormattedText(), r.Id.Entry),
                        ["rarity"] = r.Rarity.ToString(),
                    }).ToList();
                }
                break;
            }
            case "CardReward":
            {
                if (NOverlayStack.Instance?.Peek() is NCardRewardSelectionScreen cr && GodotObject.IsInstanceValid(cr))
                {
                    IReadOnlyList<CardCreationResult> opts = cr._options ?? Array.Empty<CardCreationResult>();
                    IReadOnlyList<CardRewardAlternative> alts = cr._extraOptions ?? Array.Empty<CardRewardAlternative>();
                    res["options"] = opts.Select((o, idx) => SummarizeDeckCardWithIdx(o.Card, idx)).ToList();
                    res["alternatives"] = alts.Select((a, idx) => new Dictionary<string, object?>
                    {
                        ["index"] = idx,
                        ["id"] = a.OptionId,
                        ["title"] = SafeLoc(() => a.Title.GetFormattedText(), a.OptionId),
                    }).ToList();
                }
                break;
            }
            case "Reward":
            {
                RewardsSetSynchronizer? rss = rm.RewardsSetSynchronizer;
                NRewardsScreen? rs = NOverlayStack.Instance?.Peek() as NRewardsScreen;
                RewardsSet? set = GetActiveRewardsSet(rss, localSeat);
                res["is_complete"] = rs != null && GodotObject.IsInstanceValid(rs) && rs.IsComplete;
                res["is_terminal"] = rs != null && GodotObject.IsInstanceValid(rs) && rs._isTerminal;
                res["proceed_enabled"] = rs != null && GodotObject.IsInstanceValid(rs) && rs._proceedButton != null && rs._proceedButton.IsEnabled;
                var items = new List<Dictionary<string, object?>>();
                if (set != null)
                {
                    for (int i = 0; i < set.Rewards.Count; i++)
                    {
                        Reward r = set.Rewards[i];
                        items.Add(new Dictionary<string, object?>
                        {
                            ["index"] = i,
                            ["kind"] = r.GetType().Name,
                            ["title"] = DescribeRewardSafe(r),
                            ["taken"] = r.SuccessfullySelected,
                            ["is_linked"] = r is LinkedRewardSet || r.ParentRewardSet != null,
                        });
                    }
                }
                res["items"] = items;
                break;
            }
            case "Bundle":
            {
                if (NOverlayStack.Instance?.Peek() is NChooseABundleSelectionScreen bs && GodotObject.IsInstanceValid(bs))
                {
                    IReadOnlyList<IReadOnlyList<CardModel>> bundles = bs._bundles ?? Array.Empty<IReadOnlyList<CardModel>>();
#if STS2_V0111
                    res["can_skip"] = false;
#else
                    res["can_skip"] = bs._canSkip;
#endif
                    res["preview_open"] = bs._bundlePreviewContainer != null && bs._bundlePreviewContainer.Visible;
                    res["bundles"] = bundles.Select((b, idx) => new Dictionary<string, object?>
                    {
                        ["index"] = idx,
                        ["cards"] = b.Select((c, ci) => SummarizeDeckCardWithIdx(c, ci)).ToList(),
                    }).ToList();
                }
                break;
            }
            case "CardSelect":
            {
                BotSelectionPrompt? prompt = BotSelectionCapture.PeekActiveLocalPrompt(lp);
                if (prompt != null)
                {
                    List<CardModel> raw = BotSelectionCapture.RebuildCandidates(prompt);
                    BotSelectionRules rules = BotSelectionCapture.ComputeRules(prompt, raw.Count);
                    res["kind"] = prompt.Kind.ToString();
                    res["prompt_serial"] = prompt.Serial;
                    res["min_select"] = rules.EffMin;
                    res["max_select"] = rules.EffMax;
                    res["need_confirm"] = rules.NeedConfirm;
                    res["cancelable"] = rules.Cancelable;
                    res["zero_allowed"] = rules.ZeroAllowed;
                    res["candidates"] = raw.Select((c, idx) => SummarizeDeckCardWithIdx(c, idx)).ToList();
                }
                else if (NOverlayStack.Instance?.Peek() is NCardGridSelectionScreen grid && GodotObject.IsInstanceValid(grid))
                {
                    IReadOnlyList<CardModel> raw = grid._cards ?? Array.Empty<CardModel>();
                    res["kind"] = grid.GetType().Name;
                    res["candidates"] = raw.Select((c, idx) => SummarizeDeckCardWithIdx(c, idx)).ToList();
                }
                break;
            }
            case "CrystalSphere":
            {
                if (NOverlayStack.Instance?.Peek() is NCrystalSphereScreen cs && GodotObject.IsInstanceValid(cs) && cs._entity != null)
                {
                    CrystalSphereMinigame game = cs._entity;
                    var hiddenCells = new List<Dictionary<string, int>>();
                    for (int y = 0; y < game.GridSize.Y; y++)
                    {
                        for (int x = 0; x < game.GridSize.X; x++)
                        {
                            CrystalSphereCell cell = game.cells[x, y];
                            if (cell != null && cell.IsHidden)
                            {
                                hiddenCells.Add(new Dictionary<string, int> { ["x"] = x, ["y"] = y });
                            }
                        }
                    }
                    res["divinations_left"] = game.DivinationCount;
                    res["is_finished"] = game.IsFinished;
                    res["tool"] = game.CrystalSphereTool.ToString();
                    res["width"] = game.GridSize.X;
                    res["height"] = game.GridSize.Y;
                    res["proceed_enabled"] = cs._proceedButton != null && GodotObject.IsInstanceValid(cs._proceedButton) && cs._proceedButton.IsEnabled;
                    res["hidden_cells"] = hiddenCells;
                }
                break;
            }
            case "Shop":
            {
                NMerchantRoom? nRoom = NRun.Instance?.MerchantRoom;
                bool isOpen = nRoom != null && GodotObject.IsInstanceValid(nRoom)
                    && nRoom.Inventory != null && GodotObject.IsInstanceValid(nRoom.Inventory)
                    && nRoom.Inventory.IsOpen;
                MerchantInventory? inv = GetLocalShopInventory(rm, lp, nRoom);
                res["is_open"] = isOpen;
                res["gold"] = lp.Gold;
                res["proceed_enabled"] = nRoom?.ProceedButton != null && GodotObject.IsInstanceValid(nRoom.ProceedButton) && nRoom.ProceedButton.IsEnabled;
                if (inv != null)
                {
                    var items = new List<Dictionary<string, object?>>();
                    int i = 0;
                    foreach (MerchantEntry e in inv.AllEntries)
                    {
                        items.Add(SerializeShopEntry(e, i++));
                    }
                    res["items"] = items;
                    res["removal_cost"] = inv.CardRemovalEntry?.Cost;
                    res["removal_stocked"] = inv.CardRemovalEntry?.IsStocked ?? false;
                }
                break;
            }
            case "RestSite":
            {
                RestSiteSynchronizer? rsync = rm.RestSiteSynchronizer;
                IReadOnlyList<RestSiteOption> opts = rsync?.GetLocalOptions() ?? Array.Empty<RestSiteOption>();
                NRestSiteRoom? rRoom = NRestSiteRoom.Instance;
                res["chosen_in_sync"] = rsync?.GetChosenOptionIndex(lp.NetId).HasValue ?? false;
                res["proceed_enabled"] = rRoom?.ProceedButton != null && GodotObject.IsInstanceValid(rRoom.ProceedButton) && rRoom.ProceedButton.IsEnabled;
                res["options"] = opts.Select((o, idx) => new Dictionary<string, object?>
                {
                    ["index"] = idx,
                    ["id"] = o.OptionId,
                    ["title"] = SafeLoc(() => o.Title.GetFormattedText(), o.OptionId),
                    ["enabled"] = o.IsEnabled,
                    ["is_mend"] = o is MendRestSiteOption,
                }).ToList();
                break;
            }
            case "Event":
            {
                EventSynchronizer? esync = rm.EventSynchronizer;
                EventModel? ev = null;
                try { ev = esync?.GetLocalEvent(); } catch { }
                NEventRoom? nEv = NRun.Instance?.EventRoom;
                bool ancientDlg = nEv != null && GodotObject.IsInstanceValid(nEv)
                    && nEv.Layout is NAncientEventLayout anc
                    && GodotObject.IsInstanceValid(anc)
                    && anc._dialogueHitbox is MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl hit
                    && GodotObject.IsInstanceValid(hit)
                    && hit.Visible && hit.IsEnabled;
                int dlgLineIdx = -1;
                string dlgText = "";
                if (ancientDlg && nEv?.Layout is NAncientEventLayout anc2)
                {
                    dlgLineIdx = anc2._currentDialogueLine;
                    if (anc2._dialogue != null && dlgLineIdx >= 0 && dlgLineIdx < anc2._dialogue.Count)
                        dlgText = SafeLoc(() => anc2._dialogue[dlgLineIdx]?.LineText?.GetFormattedText(), "");
                }
                else if (ev is MegaCrit.Sts2.Core.Models.Events.TheArchitect arch)
                {
                    dlgLineIdx = arch.CurrentLineIndex;
                    if (arch.Dialogue?.Lines != null && dlgLineIdx >= 0 && dlgLineIdx < arch.Dialogue.Lines.Count)
                        dlgText = SafeLoc(() => arch.Dialogue.Lines[dlgLineIdx]?.LineText?.GetFormattedText(), "");
                }
                res["id"] = ev?.Id.Entry ?? "";
                res["title"] = SafeLoc(() => ev?.Title.GetFormattedText(), ev?.Id.Entry ?? "");
                res["is_shared"] = ev?.IsShared ?? false;
                res["is_finished"] = ev?.IsFinished ?? false;
                bool localVoted = false;
                if (ev?.IsShared == true && esync != null)
                {
                    try { localVoted = esync.GetPlayerVote(lp).HasValue; } catch { }
                }
                res["local_voted"] = localVoted;
                res["ancient_dialogue_active"] = ancientDlg;
                res["dialogue_line_index"] = dlgLineIdx;
                res["dialogue_text"] = dlgText;
                IReadOnlyList<EventOption> opts = ev?.CurrentOptions ?? Array.Empty<EventOption>();
                res["options"] = opts.Select((o, idx) => new Dictionary<string, object?>
                {
                    ["index"] = idx,
                    ["title"] = SafeLoc(() => o.Title.GetFormattedText(), $"Option {idx}"),
                    ["enabled"] = !o.IsLocked,
                    ["locked"] = o.IsLocked,
                    ["is_proceed"] = o.IsProceed,
                }).ToList();
                break;
            }
            case "Treasure":
            {
                TreasureRoomRelicSynchronizer? tsync = rm.TreasureRoomRelicSynchronizer;
                NTreasureRoom? ntr = NRun.Instance?.TreasureRoom;
                IReadOnlyList<RelicModel>? relics = tsync?.CurrentRelics;
                bool validNtr = ntr != null && GodotObject.IsInstanceValid(ntr);
                bool relicsOpen = validNtr && ntr!._isRelicCollectionOpen;
                bool proceedEnabled = validNtr && ntr!.ProceedButton != null && GodotObject.IsInstanceValid(ntr.ProceedButton) && ntr.ProceedButton.IsEnabled;
                bool chestButtonDisabled = validNtr && ntr!._chestButton != null && GodotObject.IsInstanceValid(ntr._chestButton) && !ntr._chestButton.IsEnabled;
                res["relics_open"] = relicsOpen;
                res["chest_opened"] = validNtr
                    ? (relicsOpen || proceedEnabled || chestButtonDisabled)
                    : (relics != null && relics.Count > 0);
                res["proceed_enabled"] = proceedEnabled;
                res["relics"] = relics?.Select((r, idx) => new Dictionary<string, object?>
                {
                    ["index"] = idx,
                    ["id"] = r.Id.Entry,
                    ["title"] = SafeLoc(() => r.Title.GetFormattedText(), r.Id.Entry),
                }).ToList() ?? new List<Dictionary<string, object?>>();
                break;
            }
        }

        return res;
    }

    public static Dictionary<string, object?> BuildTutorPayload(ulong frameSeq)
    {
        Config? cfg = Entry.Config;
        TutorWhatIfController? ctrl = Entry.TutorController;
        TutorGolfSessionStats? stats = ctrl?.GolfStats;
        TutorGolfVerdict? lastV = stats?.LastVerdict;

        Dictionary<string, object?>? latestEval = null;
        if (ctrl != null && ctrl.TryGetCachedEvalForDevApi(
            out string surf, out ulong sig, out int seat, out int floor, out int round,
            out IReadOnlyList<LegalAction> acts, out float[]? probs, out _, out int topRow, out float topProb,
            out float calPwin, out float rawVal))
        {
            var topRanked = new List<Dictionary<string, object?>>(Math.Min(5, acts.Count));
            if (probs != null)
            {
                foreach (int r in Enumerable.Range(0, Math.Min(acts.Count, probs.Length))
                    .OrderByDescending(i => float.IsFinite(probs[i]) ? probs[i] : -1f)
                    .Take(5))
                {
                    topRanked.Add(new Dictionary<string, object?>
                    {
                        ["row"] = r,
                        ["verb"] = acts[r].Verb.ToString(),
                        ["label"] = acts[r].ToString(),
                        ["prob"] = MathF.Round(probs[r], 4),
                        ["is_top"] = r == topRow,
                    });
                }
            }
            latestEval = new Dictionary<string, object?>
            {
                ["surface"] = surf,
                ["board_sig"] = sig,
                ["seat"] = seat,
                ["floor"] = floor,
                ["round"] = round,
                ["action_count"] = acts.Count,
                ["top_row"] = topRow,
                ["top_prob"] = float.IsFinite(topProb) ? MathF.Round(topProb, 4) : 0f,
                ["calibrated_pwin"] = float.IsFinite(calPwin) ? MathF.Round(calPwin, 4) : (float?)null,
                ["raw_value"] = float.IsFinite(rawVal) ? MathF.Round(rawVal, 4) : (float?)null,
                ["top_actions"] = topRanked,
            };
        }

        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["effectively_enabled"] = TutorWhatIfController.IsTutorEffectivelyEnabled,
            ["global_enabled"] = cfg?.TutorWhatIfMode ?? false,
            ["play_mode"] = (cfg?.TutorPlayMode ?? TutorPlayMode.Live).ToString(),
            ["mulligan_on_blunder"] = cfg?.GolfMulliganOnBlunder ?? false,
            ["blunder_threshold_pct"] = cfg?.TutorBlunderThresholdPct ?? 5.0f,
            ["show_move_badges"] = cfg?.ShowTutorMoveBadges ?? true,
            ["enabled_surfaces"] = cfg?.TutorEnabledSurfaces ?? TutorSurfacePreferences.AllKeys(),
            ["enabled_surfaces_count"] = TutorSurfacePreferences.CountEnabled(cfg?.TutorEnabledSurfacesMask ?? TutorSurfacePreferences.AllMask),
            ["surfaces_modal_visible"] = Entry.TutorSurfacesModal?.IsVisible ?? false,
            ["critique_visible"] = Entry.TutorOverlay?.IsBlockingModalVisible == true && Entry.TutorOverlay?.IsHintMode != true,
            ["hint_visible"] = Entry.TutorOverlay?.IsHintMode ?? false,
            ["modal_header"] = Entry.TutorOverlay?.GetHeaderTextForQa() ?? "",
            ["modal_body"] = Entry.TutorOverlay?.GetBodyTextForQa() ?? "",
            ["whisper_visible"] = Entry.TutorWhisper?.IsVisible ?? false,
            ["whisper_tier"] = Entry.TutorWhisper?.ActiveTierForQa.ToString() ?? "None",
            ["whisper_surface"] = Entry.TutorWhisper?.ActiveSurfaceForQa ?? "",
            ["whisper_header"] = Entry.TutorWhisper?.HeaderTextForQa ?? "",
            ["whisper_body"] = Entry.TutorWhisper?.BodyTextForQa ?? "",
            ["golf_visible"] = Entry.TutorGolfOverlay?.IsVisible ?? false,
            ["golf_mistake_visible"] = Entry.TutorGolfOverlay?.IsMistakeCardVisible ?? false,
            ["golf_stats"] = stats == null ? null : new Dictionary<string, object?>
            {
                ["total_graded"] = stats.TotalGraded,
                ["accuracy_pct"] = MathF.Round(stats.AccuracyPct, 1),
                ["best"] = stats.BestCount,
                ["good"] = stats.GoodCount,
                ["inaccuracy"] = stats.InaccuracyCount,
                ["blunder"] = stats.BlunderCount,
                ["cumulative_delta_pwin_lost_pp"] = MathF.Round(stats.CumulativeDeltaPwinLostPp, 2),
                ["last_verdict"] = lastV == null ? null : new Dictionary<string, object?>
                {
                    ["grade"] = lastV.Grade.ToString(),
                    ["symbol"] = lastV.GradeSymbol,
                    ["surface"] = lastV.SurfaceName,
                    ["floor"] = lastV.Floor,
                    ["chosen_label"] = lastV.ChosenLabel,
                    ["chosen_pct"] = lastV.ChosenPct,
                    ["gm_label"] = lastV.GmLabel,
                    ["gm_pct"] = lastV.GmPct,
                    ["delta_pwin_pp"] = MathF.Round(lastV.DeltaPwinPp, 2),
                    ["move_accuracy_pct"] = MathF.Round(lastV.MoveAccuracyPct, 1),
                    ["why"] = lastV.WhyExplanation,
                },
            },
            ["latest_eval"] = latestEval,
        };
    }

    public static Dictionary<string, object?> BuildShinigamiPayload(ulong frameSeq)
    {
        NeuralTelemetrySnapshot? latest = ShinigamiTelemetryHub.Latest;
        NeuralTelemetrySnapshot? glass = ShinigamiTelemetryHub.LatestGlassBox;
        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["mode_enabled"] = Entry.Config?.ShinigamiMode ?? false,
            ["capture_enabled"] = ShinigamiTelemetryHub.CaptureEnabled,
            ["visible"] = Entry.Shinigami?.IsVisible ?? false,
            ["docked"] = Entry.Shinigami?.IsDocked ?? false,
            ["published_count"] = ShinigamiTelemetryHub.PublishedCount,
            ["card_status"] = Entry.Shinigami?.GetCardStatusTextForDevApi() ?? "",
            ["mind_line"] = Entry.Shinigami?.GetMindLineForDevApi() ?? "",
            ["latest"] = SerializeNeuralSnapshot(latest),
            ["latest_glass"] = SerializeNeuralSnapshot(glass),
        };
    }

    public static Dictionary<string, object?> BuildTelemetryPayload(ulong frameSeq)
    {
        SreTelemetrySnapshot sre = BotSreTelemetry.GetSnapshot();
        var recentBanter = BanterFlightRecorder.GetRecentUtterances();
        BotDirectiveState? dir = Entry.Coordinator?.Directives;
        var diag = Entry.Coordinator?.GetBrainDiagnostics();

        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["sre"] = new Dictionary<string, object?>
            {
                ["session_id"] = sre.SessionId,
                ["error_count"] = sre.ErrorCount,
                ["raw_tag_leaks_sanitized"] = sre.RawTagLeaksSanitized,
                ["pwin_jargon_scrubbed"] = sre.PwinJargonScrubbed,
                ["map_oob_strokes_clamped"] = sre.MapOobStrokesClamped,
                ["tutor_surfaces_evaluated"] = sre.TutorSurfacesEvaluated,
                ["tutor_whisper_shown_count"] = sre.TutorWhisperShownCount,
                ["autopilot_badges_shown_count"] = sre.AutopilotBadgesShownCount,
                ["autopilot_badges_cleared_count"] = sre.AutopilotBadgesClearedCount,
                ["voice_fallback_count"] = sre.VoiceFallbackCount,
                ["sketch_cnn_infer_count"] = sre.SketchCnnInferCount,
                ["sketch_cnn_max_ms"] = Math.Round(sre.SketchCnnMaxMs, 2),
                ["last_canvas_node_count"] = sre.LastCanvasNodeCount,
                ["solo_1p_perf_samples"] = sre.Solo1pPerfSamples,
            },
            ["brain"] = new Dictionary<string, object?>
            {
                ["name"] = Entry.Coordinator?.Brain.Name ?? "None",
                ["engine"] = diag?.Engine ?? "",
                ["model"] = diag?.Model ?? "",
                ["platt"] = diag?.Platt ?? "",
            },
            ["directives"] = dir == null ? null : new Dictionary<string, object?>
            {
                ["stance"] = dir.Stance.ToString(),
                ["potions"] = dir.Potions.ToString(),
                ["focus_enemy_combat_id"] = dir.FocusEnemyCombatId,
                ["focus_enemy_name"] = dir.FocusEnemyName,
                ["manual_hold_requested"] = dir.ManualHoldRequested,
                ["manual_hold_is_telegraph"] = dir.ManualHoldIsTelegraph,
                ["requested_mend_human_seat"] = dir.RequestedMendHumanSeat,
                ["revision"] = dir.Revision,
            },
            ["recent_banter"] = recentBanter.Select(u => new Dictionary<string, object?>
            {
                ["utterance_id"] = u.UtteranceId,
                ["seat"] = u.Seat,
                ["speaker"] = u.Speaker,
                ["character"] = u.Character,
                ["personality"] = u.Personality,
                ["trigger"] = u.Trigger,
                ["source"] = u.Source,
                ["text"] = u.FinalText,
                ["floor"] = u.Floor,
                ["round"] = u.Round,
            }).ToList(),
        };
    }

    public static Dictionary<string, object?> BuildSnapshotPayload(
        IReadOnlyCollection<string> include,
        ulong frameSeq,
        Func<object?> actionsProvider,
        string? layoutAssertQuery)
    {
        bool all = include == null || include.Count == 0;
        bool Want(string key) => all || include!.Contains(key);

        var snap = new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["timestamp_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };
        if (Want("meta")) snap["meta"] = BuildMetaPayload(frameSeq);
        if (Want("session")) snap["session"] = BuildSessionPayload(frameSeq);
        if (Want("run")) snap["run"] = BuildRunPayload(frameSeq);
        if (Want("party")) snap["party"] = BuildPartyPayload(frameSeq);
        if (Want("combat")) snap["combat"] = BuildCombatPayload(frameSeq);
        if (Want("map")) snap["map"] = BuildMapPayload(frameSeq);
        if (Want("screen")) snap["screen"] = BuildScreenPayload(frameSeq);
        if (Want("actions")) snap["actions"] = actionsProvider();
        if (Want("tutor")) snap["tutor"] = BuildTutorPayload(frameSeq);
        if (Want("shinigami")) snap["shinigami"] = BuildShinigamiPayload(frameSeq);
        if (Want("telemetry")) snap["telemetry"] = BuildTelemetryPayload(frameSeq);
        if (Want("config") && !all) snap["config"] = BuildConfigPayload();
        if (Want("ui.layout") && (!all || !string.IsNullOrWhiteSpace(layoutAssertQuery)))
        {
            snap["ui_layout"] = DevWidgetRegistry.BuildLayoutResponse(null, layoutAssertQuery, includeHidden: false, frameSeq);
        }
        if (Want("ui.widgets") && !all)
        {
            snap["ui_widgets"] = DevWidgetRegistry.BuildWidgetsResponse(null, includeHidden: false, frameSeq);
        }
        return snap;
    }

    private static Dictionary<string, object?>? SerializeNeuralSnapshot(NeuralTelemetrySnapshot? s)
    {
        if (s == null) return null;
        return new Dictionary<string, object?>
        {
            ["model"] = s.Model,
            ["source"] = s.Source.ToString(),
            ["seat"] = s.Seat,
            ["is_glass_box"] = s.IsGlassBox,
            ["num_layers"] = s.NumLayers,
            ["num_heads"] = s.NumHeads,
            ["num_tokens"] = s.NumTokens,
            ["valid_tokens"] = s.ValidTokens,
            ["pwin"] = float.IsFinite(s.Pwin) ? MathF.Round(s.Pwin, 4) : (float?)null,
            ["raw_value"] = float.IsFinite(s.Value) ? MathF.Round(s.Value, 4) : (float?)null,
            ["policy_entropy_bits"] = float.IsFinite(s.PolicyEntropyBits) ? MathF.Round(s.PolicyEntropyBits, 3) : (float?)null,
            ["expected_remaining_floors"] = float.IsFinite(s.AuxFloors) ? MathF.Round(s.AuxFloors, 2) : (float?)null,
            ["legal_actions"] = s.LegalActions,
            ["value_bins"] = s.ValueProbs.Length,
            ["value_probs"] = s.ValueProbs.Length > 0 ? s.ValueProbs.Select(v => MathF.Round(v, 4)).ToArray() : Array.Empty<float>(),
            ["top_entities"] = s.TopEntities.Select(e => new Dictionary<string, object?>
            {
                ["token_index"] = e.Token,
                ["kind"] = e.Slot.Kind.ToString(),
                ["table_idx"] = e.Slot.Table,
                ["row"] = e.Slot.Row,
                ["seat"] = e.Slot.Seat,
                ["pos"] = e.Slot.Pos,
                ["weight"] = MathF.Round(e.Weight, 4),
                ["raw_weight"] = MathF.Round(e.RawWeight, 4),
            }).ToList(),
        };
    }

    internal static RewardsSet? GetActiveRewardsSet(RewardsSetSynchronizer? rss, int seat)
    {
        if (rss == null || rss._rewardStates == null || seat < 0 || seat >= rss._rewardStates.Count) return null;
        var stack = rss._rewardStates[seat].rewardsStack;
        if (stack == null || stack.Count == 0) return null;
        RewardsSet set = stack[stack.Count - 1].set;
        return rss.IsRewardsSetCompleted(set) ? null : set;
    }

    internal static MerchantInventory? GetLocalShopInventory(RunManager rm, Player lp, NMerchantRoom? nRoom)
    {
        try
        {
            if (nRoom != null && GodotObject.IsInstanceValid(nRoom) && nRoom.Inventory != null && GodotObject.IsInstanceValid(nRoom.Inventory) && nRoom.Inventory.Inventory != null)
            {
                return nRoom.Inventory.Inventory;
            }
        }
        catch { }
#if !STS2_V0111
        try { return rm.MerchantSynchronizer?.GetInventoryFor(lp); } catch { }
#endif
        return null;
    }

    internal static List<MapPoint> GetTravelablePoints(RunState run)
    {
        var pts = new List<MapPoint>();
        if (run?.Map == null) return pts;
        MapPoint? cur = run.CurrentMapPoint;
        bool hasVisitedAny = run.VisitedMapCoords != null && run.VisitedMapCoords.Count > 0;
        if (DevLifecycleAndTelemetryHelper.ShouldUseStartingMapPoint(
            hasCurrentMapPoint: cur != null,
            hasVisitedAnyCoord: hasVisitedAny,
            hasStartingMapPoint: run.Map.StartingMapPoint != null))
        {
            pts.Add(run.Map.StartingMapPoint!);
        }
        else if (cur == null)
        {
            foreach (MapPoint p in run.Map.GetAllMapPoints())
            {
                if (p.coord.row == 0) pts.Add(p);
            }
        }
        else if (run.Map.SecondBossMapPoint != null
            && run.Map.BossMapPoint != null
            && cur.coord == run.Map.BossMapPoint.coord)
        {
            pts.Add(run.Map.SecondBossMapPoint);
        }
        else if (cur.Children != null)
        {
            foreach (MapPoint c in cur.Children) pts.Add(c);
        }
        pts.Sort((a, b) => a.coord.col != b.coord.col ? a.coord.col.CompareTo(b.coord.col) : a.coord.row.CompareTo(b.coord.row));
        return pts;
    }

    private static Dictionary<string, object?> SummarizeDeckCard(CardModel c) => SummarizeDeckCardWithIdx(c, -1);

    private static Dictionary<string, object?> SummarizeDeckCardWithIdx(CardModel c, int idx)
    {
        int cost = SafeCardEnergyCost(c, out bool costsX);
        var d = new Dictionary<string, object?>
        {
            ["id"] = c.Id.Entry,
            ["title"] = c.Title,
            ["type"] = c.Type.ToString(),
            ["rarity"] = c.Rarity.ToString(),
            ["cost"] = cost,
            ["costs_x"] = costsX,
            ["upgraded"] = c.IsUpgraded,
            ["upgrade_level"] = c.CurrentUpgradeLevel,
            ["enchantment"] = c.Enchantment?.Id.Entry,
        };
        if (idx >= 0) d["index"] = idx;
        return d;
    }

    private static Dictionary<string, object?> SummarizeCombatCard(CardModel c, int idx, bool inHand)
    {
        int cost = SafeCardEnergyCost(c, out bool costsX);
        bool playable = false;
        string? unplayableReason = null;
        if (inHand)
        {
            try
            {
                playable = c.CanPlay(out UnplayableReason reason, out AbstractModel? _);
                if (!playable && reason != UnplayableReason.None)
                {
                    unplayableReason = reason.ToString();
                }
            }
            catch { }
        }
        return new Dictionary<string, object?>
        {
            ["index"] = idx,
            ["id"] = c.Id.Entry,
            ["title"] = c.Title,
            ["type"] = c.Type.ToString(),
            ["rarity"] = c.Rarity.ToString(),
            ["cost"] = cost,
            ["costs_x"] = costsX,
            ["star_cost"] = c.HasStarCostX ? 0 : c.CurrentStarCost,
            ["has_star_x"] = c.HasStarCostX,
            ["playable"] = playable,
            ["unplayable_reason"] = unplayableReason,
            ["target_type"] = c.TargetType.ToString(),
            ["upgraded"] = c.IsUpgraded,
            ["upgrade_level"] = c.CurrentUpgradeLevel,
            ["enchantment"] = c.Enchantment?.Id.Entry,
        };
    }

    private static int SafeCardEnergyCost(CardModel card, out bool costsX)
    {
        costsX = false;
        try
        {
            if (card.EnergyCost != null)
            {
                costsX = card.EnergyCost.CostsX;
                return costsX ? 0 : card.EnergyCost.GetResolved();
            }
        }
        catch { }
        return card.CanonicalEnergyCost;
    }

    private static List<Dictionary<string, object?>> SerializePotions(Player? p)
    {
        var list = new List<Dictionary<string, object?>>();
        if (p?.PotionSlots == null) return list;
        for (int i = 0; i < p.PotionSlots.Count; i++)
        {
            PotionModel? pot = p.PotionSlots[i];
            if (pot == null)
            {
                list.Add(new Dictionary<string, object?> { ["slot"] = i, ["empty"] = true });
            }
            else
            {
                list.Add(new Dictionary<string, object?>
                {
                    ["slot"] = i,
                    ["empty"] = false,
                    ["id"] = pot.Id.Entry,
                    ["title"] = SafeLoc(() => pot.Title.GetFormattedText(), pot.Id.Entry),
                    ["usage"] = pot.Usage.ToString(),
                    ["target_type"] = pot.TargetType.ToString(),
                    ["is_queued"] = pot.IsQueued,
                });
            }
        }
        return list;
    }

    private static List<Dictionary<string, object?>> SerializePowers(Creature c)
    {
        var list = new List<Dictionary<string, object?>>();
        if (c.Powers == null) return list;
        foreach (PowerModel pw in c.Powers)
        {
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = pw.Id.Entry,
                ["title"] = SafeLoc(() => pw.Title.GetFormattedText(), pw.Id.Entry),
                ["amount"] = pw.Amount,
            });
        }
        return list;
    }

    private static Dictionary<string, object?> SerializeShopEntry(MerchantEntry e, int index)
    {
        string kind = "Unknown";
        string id = "";
        string title = $"Shop #{index}";
        bool onSale = false;

        if (e is MerchantCardEntry ce)
        {
            kind = "Card";
            CardModel? card = ce.CreationResult?.Card;
            id = card?.Id.Entry ?? "";
            title = card?.Title ?? "Card";
            onSale = ce.IsOnSale;
        }
        else if (e is MerchantRelicEntry re)
        {
            kind = "Relic";
            id = re.Model?.Id.Entry ?? "";
            title = re.Model != null ? SafeLoc(() => re.Model.Title.GetFormattedText(), id) : "Relic";
        }
        else if (e is MerchantPotionEntry pe)
        {
            kind = "Potion";
            id = pe.Model?.Id.Entry ?? "";
            title = pe.Model != null ? SafeLoc(() => pe.Model.Title.GetFormattedText(), id) : "Potion";
        }
        else if (e is MerchantCardRemovalEntry)
        {
            kind = "CardRemoval";
            id = "CARD_REMOVAL";
            title = "Card Removal";
        }
#if !STS2_V0111
        else if (e is BlitzMerchantEntry be)
        {
            kind = "Blitz";
            id = be.MerchantEntryType.ToString();
            title = SafeLoc(() => be.Title.GetFormattedText(), id);
        }
#endif

        return new Dictionary<string, object?>
        {
            ["index"] = index,
            ["kind"] = kind,
            ["id"] = id,
            ["title"] = title,
            ["cost"] = e.Cost,
            ["stocked"] = e.IsStocked,
            ["affordable"] = e.EnoughGold,
            ["on_sale"] = onSale,
        };
    }

    internal static string DescribeRewardSafe(Reward r) => r switch
    {
        GoldReward g => $"Gold ({g.Amount}g)",
        RelicReward rr when rr.Relic != null => $"Relic: {SafeLoc(() => rr.Relic.Title.GetFormattedText(), rr.Relic.Id.Entry)}",
        PotionReward pr when pr.Potion != null => $"Potion: {SafeLoc(() => pr.Potion.Title.GetFormattedText(), pr.Potion.Id.Entry)}",
        CardReward => "Card Reward",
        SpecialCardReward => "Special Card",
        CardRemovalReward => "Card Removal",
#if !STS2_V0111
        CardUpgradeReward => "Card Upgrade",
#endif
        _ => r.GetType().Name,
    };

    internal static string SafeLoc(Func<string?> getter, string fallback)
    {
        try
        {
            string? val = getter();
            return string.IsNullOrWhiteSpace(val) ? fallback : val;
        }
        catch
        {
            return fallback;
        }
    }

    private static string ToHexRgb(SeatRgb c)
    {
        int r = Math.Clamp((int)MathF.Round(c.Rf * 255f), 0, 255);
        int g = Math.Clamp((int)MathF.Round(c.Gf * 255f), 0, 255);
        int b = Math.Clamp((int)MathF.Round(c.Bf * 255f), 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }
}
#endif
