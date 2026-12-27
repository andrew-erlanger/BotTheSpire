#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;
using BotTheSpire.Brain;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.Telemetry;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;

namespace BotTheSpire.DevApi;

public sealed class DevApiCallResult
{
    public bool Ok { get; init; }
    public int HttpStatus { get; init; } = 200;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public object? Payload { get; init; }
}

/// <summary>
/// Controls runtime config patches, per-seat personalities, AFK toggle, run launching
/// (Co-op AI, Hybrid Host, 1P Spire Dojo, Solo 1P, Standard/Dread), save-and-resume round-trips,
/// abandon/quit, and dev QA debug triggers on Godot's main thread.
/// </summary>
public static class DevSessionController
{
    public static DevApiCallResult ApplyConfigPatch(string bodyJson, ulong frameSeq)
    {
        DevConfigPatchParseResult parsed = DevConfigPatchHelper.Parse(bodyJson);
        if (!parsed.Ok)
        {
            return Err(
                parsed.ErrorCode == DevApiErrorCodes.ValidationFailed ? 409 : 400,
                parsed.ErrorCode ?? DevApiErrorCodes.InvalidArgument,
                parsed.ErrorMessage ?? "Invalid config patch.");
        }

        Config? cfg = Entry.Config;
        if (cfg == null)
        {
            return Err(409, DevApiErrorCodes.NotReady, "Config is not initialized yet.");
        }

        bool changedTutor = false;
        bool changedPlayMode = false;
        bool changedBadges = false;
        bool changedSurfaces = false;
        bool changedShinigami = false;
        bool changedUiScale = false;
        bool changedBrain = false;
        bool changedPartyDeck = false;
        bool changedVoice = false;

        foreach (var kv in parsed.Fields)
        {
            string k = kv.Key;
            JsonElement el = kv.Value;
            try
            {
                switch (k)
                {
                    case "tutor_what_if_mode":
                        cfg.TutorWhatIfMode = el.GetBoolean();
                        changedTutor = true;
                        break;
                    case "tutor_play_mode":
                    {
                        string s = el.GetString() ?? "Live";
                        TutorPlayMode next = s.Equals("Golf", StringComparison.OrdinalIgnoreCase)
                            ? TutorPlayMode.Golf
                            : (s.Equals("Live", StringComparison.OrdinalIgnoreCase)
                                ? TutorPlayMode.Live
                                : throw new ArgumentException($"Invalid tutor_play_mode '{s}'. Use Live or Golf."));
                        cfg.TutorPlayMode = next;
                        changedPlayMode = true;
                        break;
                    }
                    case "golf_mulligan_on_blunder":
                        cfg.GolfMulliganOnBlunder = el.GetBoolean();
                        changedPlayMode = true;
                        break;
                    case "tutor_blunder_threshold_pct":
                        cfg.TutorBlunderThresholdPct = Config.NormalizeTutorThresholdPct((float)el.GetDouble());
                        break;
                    case "show_tutor_move_badges":
                        cfg.ShowTutorMoveBadges = el.GetBoolean();
                        changedBadges = true;
                        break;
                    case "tutor_enabled_surfaces":
                        if (el.ValueKind != JsonValueKind.Array)
                            throw new ArgumentException("tutor_enabled_surfaces must be a string array.");
                        cfg.TutorEnabledSurfaces = el.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
                        changedSurfaces = true;
                        break;
                    case "shinigami_mode":
                        cfg.ShinigamiMode = el.GetBoolean();
                        changedShinigami = true;
                        break;
                    case "bot_temperature":
                        cfg.BotTemperature = Math.Clamp((float)el.GetDouble(), 0.0f, 2.0f);
                        break;
                    case "personality_chaos":
                        cfg.PersonalityChaos = BotSoul.NormalizePersonalityChaos(el.GetInt32());
                        break;
                    case "bot_insanity_level":
                        cfg.BotInsanityLevel = Config.NormalizeBotInsanityLevel(el.GetInt32());
                        break;
                    case "step_delay_ms":
                        cfg.StepDelayMs = Math.Clamp(el.GetInt32(), 150, 2000);
                        break;
                    case "brain_mode":
                        cfg.BrainMode = (el.GetString() ?? "purecs").Trim().ToLowerInvariant();
                        changedBrain = true;
                        break;
                    case "model_precision":
                        cfg.ModelPrecision = (el.GetString() ?? "fp16").Trim().ToLowerInvariant();
                        changedBrain = true;
                        break;
                    case "speech_bubbles":
                        cfg.SpeechBubbles = el.GetBoolean();
                        break;
                    case "enable_free_chat_box":
                        cfg.EnableFreeChatBox = el.GetBoolean();
                        if (!cfg.EnableFreeChatBox) Entry.Comms?.CloseAll();
                        break;
                    case "dialog_duration_scale":
                        cfg.DialogDurationScale = Math.Clamp((float)el.GetDouble(), 0.5f, 5.0f);
                        break;
                    case "trash_talk_level":
                        cfg.TrashTalkLevel = Math.Clamp(el.GetInt32(), 0, 2);
                        break;
                    case "roast_duration_sec":
                        cfg.RoastDurationSec = Math.Clamp(el.GetDouble(), 4.0, 30.0);
                        break;
                    case "hold_wait_seconds":
                        cfg.HoldWaitSeconds = Config.NormalizeHoldWaitSeconds(el.GetInt32());
                        break;
                    case "smart_human_yield":
                        cfg.SmartHumanYield = el.GetBoolean();
                        break;
                    case "follow_human_map_vote":
                        cfg.FollowHumanMapVote = el.GetBoolean();
                        break;
                    case "bot_map_drawing":
                        cfg.BotMapDrawing = el.GetBoolean();
                        break;
                    case "idle_map_doodling":
                        cfg.IdleMapDoodling = el.GetBoolean();
                        break;
                    case "sketch_wait_seconds":
                        cfg.SketchWaitSeconds = Config.NormalizeSketchWaitSeconds(el.GetInt32());
                        break;
                    case "show_map_color_legend":
                        cfg.ShowMapColorLegend = el.GetBoolean();
                        break;
                    case "show_squad_superlatives":
                        cfg.ShowSquadSuperlatives = el.GetBoolean();
                        break;
                    case "squad_panel_open_on_start":
                        cfg.SquadPanelOpenOnStart = el.GetBoolean();
                        break;
                    case "ui_scale_override":
                        cfg.UiScaleOverride = Config.NormalizeUiScaleOverride((float)el.GetDouble());
                        changedUiScale = true;
                        break;
                    case "party_size":
                        cfg.PartySize = Math.Clamp(el.GetInt32(), 2, 4);
                        changedPartyDeck = true;
                        break;
                    case "ascension":
                        cfg.Ascension = Math.Clamp(el.GetInt32(), 0, 10);
                        break;
                    case "human_character":
                        cfg.HumanCharacter = Config.NormalizeChar(el.GetString());
                        break;
                    case "ai_characters":
                        if (el.ValueKind != JsonValueKind.Array) throw new ArgumentException("ai_characters must be an array.");
                        cfg.EnsureSeatSoulArrays();
                        var chars = el.EnumerateArray().Select(x => Config.NormalizeChar(x.GetString())).ToArray();
                        for (int i = 0; i < Math.Min(3, chars.Length); i++) cfg.AiCharacters[i] = chars[i];
                        break;
                    case "ai_personalities":
                        if (el.ValueKind != JsonValueKind.Array) throw new ArgumentException("ai_personalities must be an array.");
                        var pers = el.EnumerateArray().Select(x => BotPersonality.Normalize(x.GetString())).ToArray();
                        for (int i = 0; i < Math.Min(3, pers.Length); i++) cfg.AiPersonalities[i] = pers[i];
                        break;
                    case "ai_archetypes":
                        if (el.ValueKind != JsonValueKind.Array) throw new ArgumentException("ai_archetypes must be an array.");
                        var archs = el.EnumerateArray().Select(x => x.GetString() ?? "Auto").ToArray();
                        for (int i = 0; i < Math.Min(3, archs.Length); i++)
                        {
                            cfg.AiArchetypes[i] = ArchetypeTilt.NormalizeArchetype(cfg.AiCharacters[i], archs[i]);
                        }
                        break;
                    case "low_spec_mode":
                        cfg.LowSpecMode = el.GetBoolean();
                        changedVoice = true;
                        break;
                }
            }
            catch (Exception ex)
            {
                return Err(400, DevApiErrorCodes.InvalidArgument, $"Invalid value for '{k}': {ex.Message}");
            }
        }

        if (changedTutor) TutorWhatIfController.OnGlobalTutorSettingChanged();
        if (changedSurfaces) Entry.TutorController?.OnSurfacePreferencesChanged();
        if (changedPlayMode) Entry.TutorController?.OnPlayModeChanged();
        if (changedBadges) Entry.TutorController?.OnShowMoveBadgesChanged();
        if (changedShinigami)
        {
            ShinigamiTelemetryHub.CaptureEnabled = cfg.ShinigamiMode;
            if (parsed.Persist && Entry.Shinigami != null) Entry.Shinigami.SetMode(cfg.ShinigamiMode, "DevApi/ConfigPatch");
            else Entry.Overlay?.NotifyShinigamiModeChanged();
        }
        if (changedUiScale) Sts2Theme.NotifyUiScaleChanged();
        if (changedBrain) Entry.Coordinator?.ReloadBrain();
        if (changedVoice) Entry.ReloadVoice();
        if (changedPartyDeck) { /* refreshed below */ }

        if (parsed.Persist && !string.IsNullOrEmpty(Entry.ConfigPath))
        {
            cfg.Save(Entry.ConfigPath);
        }

        Entry.Overlay?.RefreshFromExternalConfig();
        Entry.BotHub?.RefreshIfVisible();
        Entry.OptionsOverlay?.RefreshIfVisible();
        NativeLobbyBotPanel.Instance?.RefreshNow();

        return Ok(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["frame_seq"] = frameSeq,
            ["persisted"] = parsed.Persist,
            ["config"] = DevGameStateReader.BuildConfigPayload(),
        });
    }

    public static DevApiCallResult PatchSeat(int seat, string bodyJson, ulong frameSeq)
    {
        RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
        if (!inRun || run == null)
        {
            return Err(409, DevApiErrorCodes.NotInRun, "No active run.");
        }
        if (seat < 0 || seat >= run.Players.Count)
        {
            return Err(400, DevApiErrorCodes.InvalidArgument, $"Seat {seat} out of range [0, {run.Players.Count - 1}].");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyJson) ? "{}" : bodyJson);
        }
        catch (JsonException ex)
        {
            return Err(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Err(400, DevApiErrorCodes.InvalidArgument, "Request body must be a JSON object.");
            }
            bool persist = false;
            if (doc.RootElement.TryGetProperty("persist", out JsonElement pEl) && pEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                persist = pEl.GetBoolean();
            }

            AiPartyRun? party = AiPartyRun.Current;
            Player player = run.Players[seat];
            bool isAiSeat = party?.IsAiSeat(seat) == true || HybridHostBridge.IsBotPeer(player.NetId);
            if (!isAiSeat)
            {
                return Err(409, DevApiErrorCodes.ValidationFailed, $"Seat {seat} is a human seat; bot personality/archetype applies to AI seats.");
            }

            ulong netId = player.NetId;
            if (doc.RootElement.TryGetProperty("personality", out JsonElement persEl) && persEl.ValueKind == JsonValueKind.String)
            {
                string pers = BotPersonality.Normalize(persEl.GetString());
                HybridHostBridge.SetBotPersonality(netId, pers);
                if (Entry.Config != null && seat >= 1 && seat <= 3)
                {
                    Entry.Config.AiPersonalities[seat - 1] = pers;
                }
            }
            if (doc.RootElement.TryGetProperty("archetype", out JsonElement archEl) && archEl.ValueKind == JsonValueKind.String)
            {
                string arch = ArchetypeTilt.NormalizeArchetype(player.Character?.Id.Entry, archEl.GetString());
                HybridHostBridge.SetBotArchetype(netId, arch);
                if (Entry.Config != null && seat >= 1 && seat <= 3)
                {
                    Entry.Config.AiArchetypes[seat - 1] = arch;
                }
            }
            if (doc.RootElement.TryGetProperty("quirk", out JsonElement qEl) && qEl.ValueKind == JsonValueKind.String)
            {
                HybridHostBridge.SetBotQuirk(netId, qEl.GetString());
                if (Entry.Config != null && seat >= 1 && seat <= 3)
                {
                    Entry.Config.SeatQuirks[seat - 1] = HybridHostBridge.GetBotQuirk(netId);
                }
            }
            if (doc.RootElement.TryGetProperty("display_name", out JsonElement dnEl) && dnEl.ValueKind == JsonValueKind.String)
            {
                HybridHostBridge.SetBotCustomName(netId, dnEl.GetString());
            }

            if (persist && Entry.Config != null && !string.IsNullOrEmpty(Entry.ConfigPath))
            {
                Entry.Config.Save(Entry.ConfigPath);
            }
            Entry.Overlay?.RefreshFromExternalConfig();
        }

        return Ok(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["frame_seq"] = frameSeq,
            ["seat"] = DevGameStateReader.BuildSeatPayload(seat, frameSeq, includeCards: false),
        });
    }

    public static DevApiCallResult SetAfk(string bodyJson, ulong frameSeq)
    {
        RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
        if (!inRun || run == null || AiPartyRun.Current == null || Entry.Coordinator == null)
        {
            return Err(409, DevApiErrorCodes.NotInRun, "AFK autopilot requires an active Co-op AI Party run.");
        }

        bool? enabled = null;
        if (!string.IsNullOrWhiteSpace(bodyJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(bodyJson);
                if (doc.RootElement.TryGetProperty("enabled", out JsonElement en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    enabled = en.GetBoolean();
                }
            }
            catch (JsonException ex)
            {
                return Err(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
            }
        }

        if (enabled.HasValue) Entry.Coordinator.SetLocalSeatAfkAutopilot(enabled.Value);
        else Entry.Coordinator.ToggleLocalSeatAfkAutopilot();

        Entry.Overlay?.RefreshFromExternalConfig();
        return Ok(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["frame_seq"] = frameSeq,
            ["afk_autopilot"] = Entry.Coordinator.IsLocalSeatAfkAutopilot,
        });
    }

    public static async Task<DevApiCallResult> LaunchSessionAsync(
        string bodyJson,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        string mode = "coop_ai";
        string gameMode = "Standard";
        string? seed = null;
        int? ascension = null;
        string? humanChar = null;
        string[]? aiChars = null;
        string[]? aiPers = null;
        int? partySize = null;
        bool? tutorOverride = null;
        int enetPort = 33772;
        bool explicitEnetPort = false;
        bool autoReady = true;
        string waitFor = "in_run";
        bool explicitWaitFor = false;
        int timeoutMs = 20_000;

        if (!string.IsNullOrWhiteSpace(bodyJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(bodyJson);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("mode", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String)
                    mode = (mEl.GetString() ?? "coop_ai").Trim().ToLowerInvariant();
                if (root.TryGetProperty("game_mode", out JsonElement gmEl) && gmEl.ValueKind == JsonValueKind.String)
                    gameMode = (gmEl.GetString() ?? "Standard").Trim();
                if (root.TryGetProperty("seed", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String)
                    seed = sEl.GetString();
                if (root.TryGetProperty("ascension", out JsonElement aEl) && aEl.TryGetInt32(out int ascVal))
                    ascension = Math.Clamp(ascVal, 0, 10);
                if (root.TryGetProperty("human_character", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.String)
                    humanChar = Config.NormalizeChar(hEl.GetString());
                if (root.TryGetProperty("ai_characters", out JsonElement acEl) && acEl.ValueKind == JsonValueKind.Array)
                    aiChars = acEl.EnumerateArray().Select(x => Config.NormalizeChar(x.GetString())).ToArray();
                if (root.TryGetProperty("ai_personalities", out JsonElement apEl) && apEl.ValueKind == JsonValueKind.Array)
                    aiPers = apEl.EnumerateArray().Select(x => BotPersonality.Normalize(x.GetString())).ToArray();
                if (root.TryGetProperty("party_size", out JsonElement psEl) && psEl.TryGetInt32(out int psVal))
                    partySize = psVal;
                if (root.TryGetProperty("enet_port", out JsonElement epEl))
                {
                    if (!epEl.TryGetInt32(out int epVal) || epVal < 1024 || epVal > 65535)
                        return Err(400, DevApiErrorCodes.InvalidArgument, "'enet_port' must be an integer in [1024, 65535].");
                    enetPort = epVal;
                    explicitEnetPort = true;
                }
                if (root.TryGetProperty("auto_ready", out JsonElement arEl) && arEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    autoReady = arEl.GetBoolean();
                if (root.TryGetProperty("tutor_override", out JsonElement toEl) && toEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    tutorOverride = toEl.GetBoolean();
                if (root.TryGetProperty("wait_for", out JsonElement wEl) && wEl.ValueKind == JsonValueKind.String)
                {
                    waitFor = (wEl.GetString() ?? "in_run").Trim().ToLowerInvariant();
                    explicitWaitFor = true;
                }
                if (root.TryGetProperty("timeout_ms", out JsonElement tEl) && tEl.TryGetInt32(out int tVal))
                    timeoutMs = Math.Clamp(tVal, 1000, 60_000);
            }
            catch (JsonException ex)
            {
                return Err(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
            }
        }

        bool wantDread = gameMode.Equals("Dread", StringComparison.OrdinalIgnoreCase);
#if STS2_V0111
        if (wantDread)
        {
            return Err(409, DevApiErrorCodes.ValidationFailed, "GameMode.Dread does not exist on STS2 v0.111.1.");
        }
#endif

        DevApiCallResult startRes = await runOnMainAsync(async () =>
        {
            RunManager? rm = RunManager.Instance;
            if (rm == null || NGame.Instance == null)
            {
                return Err(409, DevApiErrorCodes.NotReady, "Game is not ready yet.");
            }
            if (rm.IsInProgress)
            {
                return Err(409, DevApiErrorCodes.RunInProgress, "A run is already in progress. Call POST /v1/session/abandon first.");
            }

            Config baseCfg = Entry.Config ?? Config.CreateDefault();
            int resolvedAsc = ascension ?? baseCfg.Ascension;
            string resolvedHuman = humanChar ?? baseCfg.HumanCharacter;
            string[] resolvedAiChars = aiChars ?? (baseCfg.AiCharacters?.ToArray() ?? new[] { "SILENT", "DEFECT", "NECROBINDER" });
            string[] resolvedAiPers = aiPers ?? (baseCfg.AiPersonalities?.ToArray() ?? new[] { BotPersonality.Balanced, BotPersonality.Balanced, BotPersonality.Balanced });

            // Build ephemeral launch Config so we do NOT mutate saved disk config
            Config launchCfg = new Config
            {
                PartySize = Math.Clamp(partySize ?? baseCfg.PartySize, 2, 4),
                HumanCharacter = Config.NormalizeChar(resolvedHuman),
                AiCharacters = PadThree(resolvedAiChars, new[] { "SILENT", "DEFECT", "NECROBINDER" }),
                AiPersonalities = PadThree(resolvedAiPers, new[] { BotPersonality.Balanced, BotPersonality.Balanced, BotPersonality.Balanced }),
                AiArchetypes = baseCfg.AiArchetypes?.ToArray() ?? new[] { "Auto", "Auto", "Auto" },
                SeatQuirks = baseCfg.SeatQuirks?.ToArray() ?? new[] { "", "", "" },
                SeatOceans = baseCfg.SeatOceans?.ToArray() ?? new[] { "", "", "" },
                AiNames = baseCfg.AiNames?.ToArray() ?? new[] { "", "", "" },
                Ascension = resolvedAsc,
            };

            Entry.BotHub?.Close();
            Entry.OptionsOverlay?.Close();

            int boundEnetPort = enetPort;
            string? err = mode switch
            {
                "coop_ai" => await AiPartyRun.LaunchNewRunAsync(launchCfg, seedOverride: seed, useDreadMode: wantDread),
                "dojo_1p" => await LaunchDojoAsync(resolvedHuman, resolvedAsc, seed),
                "solo_1p" => await LaunchPureSoloAsync(resolvedHuman, resolvedAsc, seed, wantDread),
                "hybrid_host" => await LaunchHybridHostAsync(launchCfg, enetPort, explicitEnetPort, autoReady, out boundEnetPort),
                _ => $"Unknown session mode '{mode}'. Supported: coop_ai, dojo_1p, solo_1p, hybrid_host.",
            };

            if (!string.IsNullOrEmpty(err))
            {
                return Err(409, DevApiErrorCodes.ValidationFailed, err);
            }
            var launchedPayload = new Dictionary<string, object?> { ["launched"] = true, ["mode"] = mode };
            if (mode == "hybrid_host")
            {
                launchedPayload["enet_port"] = boundEnetPort;
                launchedPayload["auto_ready"] = autoReady;
            }
            return Ok(launchedPayload);
        });

        if (startRes.Ok && tutorOverride.HasValue)
        {
            await runOnMainAsync(() =>
            {
                TutorWhatIfController.SetRunTutorOverride(tutorOverride.Value);
                return Task.FromResult(Ok(null));
            });
        }

        if (!startRes.Ok || waitFor == "none" || (mode == "hybrid_host" && !autoReady && !explicitWaitFor)) return startRes;

        long deadline = System.Environment.TickCount64 + timeoutMs;
        while (System.Environment.TickCount64 < deadline)
        {
            DevApiCallResult probe = await runOnMainAsync(() =>
            {
                RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
                bool ready = inRun && run?.CurrentRoom != null && !DevGameStateReader.IsRunChangingRooms(rm);
                if (!ready) return Task.FromResult(Err(409, DevApiErrorCodes.WaitTimeout, "Waiting for room entry..."));
                return Task.FromResult(Ok(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["mode"] = mode,
                    ["frame_seq"] = getFrameSeq(),
                    ["session"] = DevGameStateReader.BuildSessionPayload(getFrameSeq()),
                    ["run"] = DevGameStateReader.BuildRunPayload(getFrameSeq()),
                }));
            });
            if (probe.Ok) return probe;
            await Task.Delay(120);
        }

        return Err(409, DevApiErrorCodes.WaitTimeout, $"Timed out after {timeoutMs} ms waiting for launched session to enter first room.");
    }

    public static async Task<DevApiCallResult> SaveAndResumeAsync(
        string bodyJson,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        string target = "auto";
        int timeoutMs = 20_000;
        if (!string.IsNullOrWhiteSpace(bodyJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(bodyJson);
                if (doc.RootElement.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String)
                    target = (tEl.GetString() ?? "auto").Trim().ToLowerInvariant();
                if (doc.RootElement.TryGetProperty("timeout_ms", out JsonElement msEl) && msEl.TryGetInt32(out int msVal))
                    timeoutMs = Math.Clamp(msVal, 2000, 60_000);
            }
            catch (JsonException ex)
            {
                return Err(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
            }
        }

        Dictionary<string, object?>? beforeSnap = null;
        string resolvedTarget = target;

        DevApiCallResult prep = await runOnMainAsync(async () =>
        {
            RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
            if (inRun && run != null)
            {
                if (resolvedTarget == "auto")
                {
                    resolvedTarget = SpireDojoRun.IsActive ? "dojo_1p" : (AiPartyRun.Current != null ? "coop_ai" : "unsupported");
                }
                if (resolvedTarget is not ("coop_ai" or "dojo_1p"))
                {
                    return Err(409, DevApiErrorCodes.ValidationFailed, "Save-and-resume is supported for 'coop_ai' and 'dojo_1p' runs.");
                }
                beforeSnap = CaptureResumeSnapshot(run);
                if (NGame.Instance == null)
                {
                    return Err(409, DevApiErrorCodes.NotReady, "NGame.Instance is null.");
                }
                await NGame.Instance.ReturnToMainMenu();
                return Ok(beforeSnap);
            }

            // Already at Main Menu: resume existing save directly
            if (resolvedTarget == "auto")
            {
                if (SpireDojoRun.HasSavedDojoRun()) resolvedTarget = "dojo_1p";
                else if (AiPartyRun.HasSavedAiRun()) resolvedTarget = "coop_ai";
                else return Err(409, DevApiErrorCodes.NotInRun, "No active run or saved coop_ai/dojo_1p run found.");
            }
            return Ok(null);
        });

        if (!prep.Ok) return prep;

        // Wait until cleanly back on Main Menu (not IsInProgress)
        long deadline = System.Environment.TickCount64 + timeoutMs;
        while (System.Environment.TickCount64 < deadline)
        {
            DevApiCallResult menuReady = await runOnMainAsync(() =>
            {
                bool ready = (RunManager.Instance == null || !RunManager.Instance.IsInProgress) && NGame.Instance?.MainMenu != null;
                return Task.FromResult(ready ? Ok(null) : Err(409, DevApiErrorCodes.WaitTimeout, "Returning to menu..."));
            });
            if (menuReady.Ok) break;
            await Task.Delay(100);
        }

        // Small frame settle before ContinueSavedRunAsync
        await Task.Delay(150);

        DevApiCallResult resumeCall = await runOnMainAsync(async () =>
        {
            string? err = resolvedTarget == "dojo_1p"
                ? await SpireDojoRun.ContinueSavedRunAsync()
                : await AiPartyRun.ContinueSavedRunAsync();
            if (!string.IsNullOrEmpty(err))
            {
                return Err(409, DevApiErrorCodes.ValidationFailed, err);
            }
            return Ok(null);
        });
        if (!resumeCall.Ok) return resumeCall;

        while (System.Environment.TickCount64 < deadline)
        {
            DevApiCallResult resumedProbe = await runOnMainAsync(() =>
            {
                RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out _);
                if (!inRun || run?.CurrentRoom == null || DevGameStateReader.IsRunChangingRooms(rm))
                {
                    return Task.FromResult(Err(409, DevApiErrorCodes.WaitTimeout, "Loading resumed run..."));
                }
                Dictionary<string, object?> afterSnap = CaptureResumeSnapshot(run);
                Dictionary<string, object?>? idempotency = beforeSnap == null ? null : CompareResumeSnapshots(beforeSnap, afterSnap);
                return Task.FromResult(Ok(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["target"] = resolvedTarget,
                    ["frame_seq"] = getFrameSeq(),
                    ["before"] = beforeSnap,
                    ["after"] = afterSnap,
                    ["idempotency"] = idempotency,
                }));
            });
            if (resumedProbe.Ok) return resumedProbe;
            await Task.Delay(120);
        }

        return Err(409, DevApiErrorCodes.WaitTimeout, $"Timed out after {timeoutMs} ms waiting for resumed run to enter room.");
    }

    public static async Task<DevApiCallResult> AbandonSessionAsync(
        string bodyJson,
        Func<Func<Task<DevApiCallResult>>, Task<DevApiCallResult>> runOnMainAsync,
        Func<ulong> getFrameSeq)
    {
        bool deleteSave = false;
        int timeoutMs = 15_000;
        if (!string.IsNullOrWhiteSpace(bodyJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(bodyJson);
                if (doc.RootElement.TryGetProperty("delete_save", out JsonElement dEl) && dEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    deleteSave = dEl.GetBoolean();
                if (doc.RootElement.TryGetProperty("timeout_ms", out JsonElement tEl) && tEl.TryGetInt32(out int tVal))
                    timeoutMs = Math.Clamp(tVal, 1000, 60_000);
            }
            catch (JsonException ex)
            {
                return Err(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
            }
        }

        DevApiCallResult call = await runOnMainAsync(async () =>
        {
            RunManager? rm = RunManager.Instance;
            bool rmInProgress = rm != null && rm.IsInProgress;
            bool hasGameOverOverlay = HasGameOverOverlay();
            DevAbandonStrategy strategy = DevLifecycleAndTelemetryHelper.ResolveAbandonStrategy(
                hasRunManager: rm != null,
                rmIsInProgress: rmInProgress,
                hasGameOverOverlay: hasGameOverOverlay,
                deleteSave: deleteSave);

            if (strategy == DevAbandonStrategy.NotInRun)
            {
                return Err(409, DevApiErrorCodes.NotInRun, "No active run to abandon or quit.");
            }

            if (strategy == DevAbandonStrategy.DeleteSaveAndReturnToMainMenu)
            {
                if (rm != null)
                {
                    try { rm.ShouldSave = false; } catch { }
                }
                if (AiPartyRun.Current != null) AiPartyRun.DeleteSavedRun();
                if (SpireDojoRun.IsActive) SpireDojoRun.OnRunEndedOrAbandoned();
                try
                {
                    if (rm?.NetService?.Type == NetGameType.Host)
                        SaveManager.Instance?.DeleteCurrentMultiplayerRun();
                    else
                        SaveManager.Instance?.DeleteCurrentRun();
                }
                catch { }
            }

            if (NGame.Instance != null)
            {
                await NGame.Instance.ReturnToMainMenu();
            }
            else if (rm != null && rm.IsInProgress)
            {
                try { rm.CleanUp(graceful: true); } catch { }
            }
            else if (hasGameOverOverlay)
            {
                try { NOverlayStack.Instance?.Clear(); } catch { }
            }

            return Ok(null);
        });
        if (!call.Ok) return call;

        long deadline = System.Environment.TickCount64 + timeoutMs;
        while (System.Environment.TickCount64 < deadline)
        {
            DevApiCallResult probe = await runOnMainAsync(() =>
            {
                bool idle = (RunManager.Instance == null || !RunManager.Instance.IsInProgress)
                    && !HasGameOverOverlay();
                if (!idle) return Task.FromResult(Err(409, DevApiErrorCodes.WaitTimeout, "Returning to Main Menu..."));
                return Task.FromResult(Ok(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["deleted_save"] = deleteSave,
                    ["frame_seq"] = getFrameSeq(),
                    ["scene"] = "MainMenu",
                }));
            });
            if (probe.Ok) return probe;
            await Task.Delay(100);
        }

        return Err(409, DevApiErrorCodes.WaitTimeout, "Timed out waiting to return to Main Menu.");
    }

    private static bool HasGameOverOverlay()
    {
        try
        {
            return NOverlayStack.Instance?.Peek() is NGameOverScreen go && GodotObject.IsInstanceValid(go);
        }
        catch
        {
            return false;
        }
    }

    public static DevApiCallResult DebugTriggerScreen(string bodyJson, ulong frameSeq)
    {
        string screen = "";
        string reportKind = "";
        int cardIndex = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyJson) ? "{}" : bodyJson);
            if (doc.RootElement.TryGetProperty("screen", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String)
            {
                screen = (sEl.GetString() ?? "").Trim().ToLowerInvariant();
            }
            if (doc.RootElement.TryGetProperty("report_kind", out JsonElement rkEl) && rkEl.ValueKind == JsonValueKind.String)
            {
                reportKind = (rkEl.GetString() ?? "").Trim().ToLowerInvariant();
            }
            if (doc.RootElement.TryGetProperty("card_index", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Number && cEl.TryGetInt32(out int parsedIdx))
            {
                cardIndex = parsedIdx;
            }
        }
        catch (JsonException ex)
        {
            return Err(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
        }

        switch (screen)
        {
            case "tutor_hint":
                Entry.TutorController?.RequestActiveHint(fromHotkey: false);
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
            case "tutor_dismiss":
                Entry.TutorOverlay?.Hide();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
            case "comms_wheel":
                Entry.Comms?.OpenWheelForAudit();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
            case "comms_chat":
                Entry.Comms?.OpenChatForAudit();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
            case "film_room":
                Entry.OpenFilmRoomQuickPreview(toggleIfShowing: false);
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
            case "bot_hub":
                Entry.BotHub?.Open();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
            case "mod_options":
                Entry.OptionsOverlay?.Open();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
            case "settings_bts_tab":
                return OpenSettingsBtsTabForDevApi(frameSeq);
            case "crash_recovery_banner":
            {
                bool shown = BotTheSpire.Telemetry.CrashSessionTracker.ShowRecoveryBannerPreviewForDevApi();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["visible"] = shown, ["frame_seq"] = frameSeq });
            }
            case "crash_recovery_dismiss":
                BotTheSpire.Telemetry.CrashSessionTracker.HideRecoveryBanner();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["visible"] = false, ["frame_seq"] = frameSeq });
            case "safe_mode_banner":
            {
                bool shown = BotTheSpire.Telemetry.CrashSessionTracker.ShowSafeModeBannerPreviewForDevApi();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["visible"] = shown, ["frame_seq"] = frameSeq });
            }
            case "safe_mode_dismiss":
                BotTheSpire.Telemetry.CrashSessionTracker.HideSafeModeBanner();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["visible"] = false, ["frame_seq"] = frameSeq });
            case "bug_report_modal":
            {
                string kind = string.IsNullOrWhiteSpace(reportKind)
                    ? BotTheSpire.Telemetry.BugReportUploadHelper.ReportKindManual
                    : reportKind;
                string? previewCtx = kind == BotTheSpire.Telemetry.BugReportUploadHelper.ReportKindCrashRecovery
                    ? "Preview: STS2 exited unexpectedly last session (A1 F4)"
                    : (kind == BotTheSpire.Telemetry.BugReportUploadHelper.ReportKindSafeMode
                        ? "Preview: MissingMethodException during BotTheSpire startup"
                        : null);
                bool shown = Entry.BugReportModal?.OpenForDevApi(kind, previewCtx) ?? false;
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["report_kind"] = kind, ["visible"] = shown, ["frame_seq"] = frameSeq });
            }
            case "bug_report_modal_dismiss":
                Entry.BugReportModal?.Close();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["visible"] = false, ["frame_seq"] = frameSeq });
            case "main_menu":
                return OpenMenuScreenForDevApi("main_menu", frameSeq);
            case "sp_char_select":
                return OpenMenuScreenForDevApi("sp_char_select", frameSeq);
            case "sp_custom":
                return OpenMenuScreenForDevApi("sp_custom", frameSeq);
            case "mp_standard_host":
                return OpenMenuScreenForDevApi("mp_standard_host", frameSeq);
            case "mp_dread_host":
                return OpenMenuScreenForDevApi("mp_dread_host", frameSeq);
            case "mp_custom_host":
                return OpenMenuScreenForDevApi("mp_custom_host", frameSeq);
            case "open_map":
                if (MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance == null)
                    return Err(409, DevApiErrorCodes.NotInRun, "Map screen not available.");
                MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance.Open();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
            case "close_map":
                if (MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance == null)
                    return Err(409, DevApiErrorCodes.NotInRun, "Map screen not available.");
                MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance.Close();
                return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
            case "aim_card":
            {
                RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
                if (!inRun || run == null || CombatManager.Instance?.IsInProgress != true)
                    return Err(409, DevApiErrorCodes.NotInCombat, "aim_card requires an active combat.");
                Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
                var handCards = lp?.PlayerCombatState?.Hand?.Cards;
                var handNode = MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand.Instance;
                if (handCards == null || handNode == null || !GodotObject.IsInstanceValid(handNode))
                    return Err(409, DevApiErrorCodes.NotReady, "Player hand is not available.");
                if (cardIndex < 0 || cardIndex >= handCards.Count)
                    return Err(400, DevApiErrorCodes.InvalidArgument, $"card_index {cardIndex} out of range [0, {handCards.Count - 1}].");
                MegaCrit.Sts2.Core.Models.CardModel card = handCards[cardIndex];
                var holder = handNode.GetCardHolder(card) as MegaCrit.Sts2.Core.Nodes.Cards.Holders.NHandCardHolder;
                if (holder == null || !GodotObject.IsInstanceValid(holder))
                    return Err(409, DevApiErrorCodes.NotReady, $"No live hand holder for card '{card.Id.Entry}' at index {cardIndex}.");
                handNode.StartCardPlay(holder, startedViaShortcut: true);
                return Ok(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["screen"] = screen,
                    ["frame_seq"] = frameSeq,
                    ["card_index"] = cardIndex,
                    ["card_id"] = card.Id.Entry,
                    ["in_card_play"] = handNode.InCardPlay,
                });
            }
            case "cancel_card_play":
            {
                var handNode = MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand.Instance;
                if (handNode != null && GodotObject.IsInstanceValid(handNode))
                {
                    handNode.CancelAllCardPlay();
                }
                return Ok(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["screen"] = screen,
                    ["frame_seq"] = frameSeq,
                    ["in_card_play"] = handNode != null && GodotObject.IsInstanceValid(handNode) && handNode.InCardPlay,
                });
            }
            default:
                return Err(400, DevApiErrorCodes.InvalidArgument, $"Unsupported debug screen '{screen}'.");
        }
    }

    public static DevApiCallResult DebugMapDoodle(string bodyJson, ulong frameSeq)
    {
        RunState? run = DevGameStateReader.GetActiveRun(out _, out bool inRun, out _);
        if (!inRun || run == null || !DevGameStateReader.IsMapOpenNow())
        {
            return Err(409, DevApiErrorCodes.WrongRoom, "Map must be open in an active run to inject a map doodle.");
        }

        string kind = "route";
        int slotOffset = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyJson) ? "{}" : bodyJson);
            if (doc.RootElement.TryGetProperty("type", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String)
                kind = (tEl.GetString() ?? "route").Trim().ToLowerInvariant();
            if (doc.RootElement.TryGetProperty("slot_offset", out JsonElement sEl) && sEl.TryGetInt32(out int so))
                slotOffset = so;
        }
        catch (JsonException ex)
        {
            return Err(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
        }

        Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
        ulong netId = lp?.NetId ?? 1UL;
        string detail;
        bool ok = kind == "route"
            ? MapDoodleCoordinator.InjectHumanRouteTraceForQa(netId, out detail)
            : MapDoodleCoordinator.InjectHumanArtisticSketchForQa(netId, kind, slotOffset, out detail);

        if (!ok)
        {
            return Err(409, DevApiErrorCodes.ValidationFailed, detail);
        }
        return Ok(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["frame_seq"] = frameSeq,
            ["type"] = kind,
            ["detail"] = detail,
        });
    }

    private static DevApiCallResult OpenSettingsBtsTabForDevApi(ulong frameSeq)
    {
        try
        {
            Entry.BotHub?.Close();
            Entry.OptionsOverlay?.Close();
            Entry.Comms?.CloseAll();

            RunManager? rm = RunManager.Instance;
            bool inRun = rm != null && rm.IsInProgress;
            MegaCrit.Sts2.Core.Nodes.Screens.Settings.NSettingsScreen? settings = null;

            if (inRun)
            {
                var capStack = NRun.Instance?.GlobalUi?.SubmenuStack;
                if (capStack == null || !GodotObject.IsInstanceValid(capStack))
                {
                    return Err(409, DevApiErrorCodes.NotReady, "In-run SubmenuStack not ready.");
                }
                if (capStack.Stack?.Peek() is MegaCrit.Sts2.Core.Nodes.Screens.Settings.NSettingsScreen existingRunSettings
                    && GodotObject.IsInstanceValid(existingRunSettings))
                {
                    settings = existingRunSettings;
                }
                else
                {
                    settings = capStack.ShowScreen(MegaCrit.Sts2.Core.Nodes.Screens.CapstoneSubmenuType.Settings)
                        as MegaCrit.Sts2.Core.Nodes.Screens.Settings.NSettingsScreen;
                    if (settings != null && GodotObject.IsInstanceValid(settings))
                    {
                        settings.SetIsInRun(true);
                    }
                }
            }
            else
            {
                var menuStack = NGame.Instance?.MainMenu?.SubmenuStack;
                if (menuStack == null || !GodotObject.IsInstanceValid(menuStack))
                {
                    return Err(409, DevApiErrorCodes.NotReady, "Main Menu SubmenuStack not ready.");
                }
                if (menuStack.Peek() is MegaCrit.Sts2.Core.Nodes.Screens.Settings.NSettingsScreen existingMenuSettings
                    && GodotObject.IsInstanceValid(existingMenuSettings))
                {
                    settings = existingMenuSettings;
                }
                else
                {
                    settings = menuStack.GetSubmenuType<MegaCrit.Sts2.Core.Nodes.Screens.Settings.NSettingsScreen>();
                    menuStack.Push(settings);
                }
            }

            if (settings == null || !GodotObject.IsInstanceValid(settings))
            {
                return Err(409, DevApiErrorCodes.NotReady, "Could not open NSettingsScreen.");
            }

            NativeSettingsTabMount.EnsureMounted(settings);
            bool selected = NativeSettingsTabMount.SelectBtsTabForDevApi(settings);
            // Re-apply after OnSubmenuOpened / ResetTabs settles on the next frame.
            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(settings))
                {
                    NativeSettingsTabMount.SelectBtsTabForDevApi(settings);
                }
            }).CallDeferred();

            return Ok(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["screen"] = NativeSettingsTabLayout.DevTriggerScreenName,
                ["in_run"] = inRun,
                ["tab_selected"] = selected,
                ["tab_visible"] = NativeSettingsTabMount.IsTabVisibleForDevApi(),
                ["frame_seq"] = frameSeq,
            });
        }
        catch (Exception ex)
        {
            return Err(500, DevApiErrorCodes.InternalError, $"Failed to open settings_bts_tab: {ex.Message}");
        }
    }

    private static DevApiCallResult OpenMenuScreenForDevApi(string screen, ulong frameSeq)
    {
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm != null && rm.IsInProgress)
            {
                return Err(409, DevApiErrorCodes.RunInProgress, $"Cannot open menu screen '{screen}' while a run is in progress.");
            }
            NMainMenu? mm = NGame.Instance?.MainMenu;
            if (mm == null || !GodotObject.IsInstanceValid(mm) || mm.SubmenuStack == null)
            {
                return Err(409, DevApiErrorCodes.NotReady, "Main Menu / SubmenuStack not ready.");
            }

            Entry.BotHub?.Close();
            Entry.OptionsOverlay?.Close();
            Entry.Comms?.CloseAll();

            // Pop every open submenu BEFORE calling CleanUpLobby directly.
            // STS2's OnSubmenuClosed() dereferences _lobby.NetService.Type and calls CleanUpLobby itself;
            // pre-clearing _lobby beforehand caused NullReferenceException when switching lobbies or returning to Main Menu.
            var stack = mm.SubmenuStack;
            int popGuard = 0;
            while (stack.Peek() != null && popGuard++ < 16)
            {
                var top = stack.Peek();
                Exception? popEx = DevLifecycleAndTelemetryHelper.PopThenCleanUpLobby(
                    pop: () => stack.Pop(),
                    hasLobbyAfterPop: () => HasActiveLobby(top),
                    cleanUpIfStillBound: () => CleanUpLobbyIfPresent(top));
                if (popEx != null)
                {
                    Log.Warn($"[DevApi] SubmenuStack.Pop({top?.GetType().Name}) threw while switching to '{screen}': {popEx.Message}");
                }
                if (ReferenceEquals(stack.Peek(), top))
                {
                    Log.Warn($"[DevApi] SubmenuStack did not advance past {top?.GetType().Name}; aborting teardown loop.");
                    break;
                }
            }

            if (HybridHostBridge.ActiveHostService != null)
            {
                try { HybridHostBridge.ActiveHostService.Disconnect(NetError.Quit); } catch { }
                HybridHostBridge.ActiveHostService = null;
                HybridHostBridge.ActiveENetPort = null;
            }

            NativeLobbyBotPanel.ClearEntryMode();
            switch (screen)
            {
                case "main_menu":
                    break;

                case "sp_char_select":
                {
                    NCharacterSelectScreen cs = stack.GetSubmenuType<NCharacterSelectScreen>();
                    cs.InitializeSingleplayer();
                    stack.Push(cs);
                    break;
                }

                case "sp_custom":
                {
                    var cr = stack.GetSubmenuType<MegaCrit.Sts2.Core.Nodes.Screens.CustomRun.NCustomRunScreen>();
                    cr.InitializeSingleplayer();
                    stack.Push(cr);
                    break;
                }

                case "mp_standard_host":
                case "mp_dread_host":
                case "mp_custom_host":
                {
#if STS2_V0111
                    if (screen == "mp_dread_host")
                    {
                        return Err(409, DevApiErrorCodes.ValidationFailed, "GameMode.Dread does not exist on STS2 v0.111.1.");
                    }
#endif
                    NetHostGameService host = new NetHostGameService(PeerVersionInfo.LocalDefault());
                    int port = 33774;
                    NetErrorInfo? err = host.StartENetHost((ushort)port, 4);
                    if (err.HasValue)
                    {
                        port = 33775;
                        err = host.StartENetHost((ushort)port, 4);
                    }
                    if (err.HasValue)
                    {
                        try { host.Disconnect(NetError.Quit); } catch { }
                        return Err(409, DevApiErrorCodes.ValidationFailed, $"StartENetHost({port}) failed: {err.Value.GetReason()}");
                    }
                    HybridHostBridge.ActiveHostService = host;
                    HybridHostBridge.ActiveENetPort = port;

                    try
                    {
                        if (screen == "mp_standard_host")
                        {
                            NCharacterSelectScreen cs = stack.GetSubmenuType<NCharacterSelectScreen>();
                            cs.InitializeMultiplayerAsHost(host, 4);
                            stack.Push(cs);
                        }
                        else if (screen == "mp_custom_host")
                        {
                            var cr = stack.GetSubmenuType<MegaCrit.Sts2.Core.Nodes.Screens.CustomRun.NCustomRunScreen>();
                            cr.InitializeMultiplayerAsHost(host, 4);
                            stack.Push(cr);
                        }
#if !STS2_V0111
                        else if (screen == "mp_dread_host")
                        {
                            var dr = stack.GetSubmenuType<MegaCrit.Sts2.Core.Nodes.Screens.Dread.NDreadScreen>();
                            dr.InitializeMultiplayerAsHost(host, 4);
                            stack.Push(dr);
                        }
#endif
                    }
                    catch
                    {
                        try { host.Disconnect(NetError.Quit); } catch { }
                        if (ReferenceEquals(HybridHostBridge.ActiveHostService, host))
                        {
                            HybridHostBridge.ActiveHostService = null;
                            HybridHostBridge.ActiveENetPort = null;
                        }
                        throw;
                    }
                    break;
                }
            }

            return Ok(new Dictionary<string, object?> { ["ok"] = true, ["screen"] = screen, ["frame_seq"] = frameSeq });
        }
        catch (Exception ex)
        {
            return Err(409, DevApiErrorCodes.ValidationFailed, $"OpenMenuScreenForDevApi({screen}) failed: {ex.Message}");
        }
    }

    private static bool HasActiveLobby(object? screen)
    {
        if (screen is NCharacterSelectScreen cs && GodotObject.IsInstanceValid(cs)) return cs._lobby != null;
        if (screen is MegaCrit.Sts2.Core.Nodes.Screens.CustomRun.NCustomRunScreen cr && GodotObject.IsInstanceValid(cr)) return cr._lobby != null;
        if (screen is NMultiplayerLoadGameScreen ls && GodotObject.IsInstanceValid(ls)) return ls._runLobby != null;
#if !STS2_V0111
        if (screen is MegaCrit.Sts2.Core.Nodes.Screens.Dread.NDreadScreen dr && GodotObject.IsInstanceValid(dr)) return dr._lobby != null;
#endif
        return false;
    }

    private static void CleanUpLobbyIfPresent(object? screen)
    {
        if (screen is NCharacterSelectScreen cs && GodotObject.IsInstanceValid(cs) && cs._lobby != null)
        {
            cs.CleanUpLobby(disconnectSession: true);
        }
        else if (screen is MegaCrit.Sts2.Core.Nodes.Screens.CustomRun.NCustomRunScreen cr && GodotObject.IsInstanceValid(cr) && cr._lobby != null)
        {
            cr.CleanUpLobby(disconnectSession: true);
        }
        else if (screen is NMultiplayerLoadGameScreen ls && GodotObject.IsInstanceValid(ls) && ls._runLobby != null)
        {
            ls.CleanUpLobby(disconnectSession: true);
        }
#if !STS2_V0111
        else if (screen is MegaCrit.Sts2.Core.Nodes.Screens.Dread.NDreadScreen dr && GodotObject.IsInstanceValid(dr) && dr._lobby != null)
        {
            dr.CleanUpLobby(disconnectSession: true);
        }
#endif
    }

    private static async Task<string?> LaunchDojoAsync(string humanChar, int asc, string? seed)
    {
        CharacterModel? found = ModelDb.AllCharacters.FirstOrDefault(
            c => c.Id.Entry.Equals(Config.NormalizeChar(humanChar), StringComparison.OrdinalIgnoreCase));
        if (found == null) return $"Character not found: {humanChar}";
        return await SpireDojoRun.LaunchNewRunAsync(found, asc, seed);
    }

    private static async Task<string?> LaunchPureSoloAsync(string humanChar, int asc, string? seedOverride, bool useDreadMode)
    {
        try
        {
            RunManager rm = RunManager.Instance!;
            CharacterModel? found = ModelDb.AllCharacters.FirstOrDefault(
                c => c.Id.Entry.Equals(Config.NormalizeChar(humanChar), StringComparison.OrdinalIgnoreCase));
            if (found == null) return $"Character not found: {humanChar}";

            string seed = !string.IsNullOrWhiteSpace(seedOverride) ? seedOverride.Trim() : SeedHelper.GetRandomSeed();
            UnlockState unlock = SaveManager.Instance != null ? new UnlockState(SaveManager.Instance.Progress) : UnlockState.all;
            Rng actRng = new Rng(StringHelper.GetDeterministicHashCode(seed), "act_selection");
            List<ActModel> acts = ActModel.GetRandomList(actRng, new UnlockState(new[] { unlock }), isMultiplayer: false).ToList();
            Player player = Player.CreateForNewRun(found, unlock, 1UL);

#if STS2_V0111
            RunState run = RunState.CreateForNewRun(new[] { player }, acts.Select(a => a.ToMutable()).ToList(), Array.Empty<ModifierModel>(), GameMode.Standard, Math.Clamp(asc, 0, 10), seed);
#else
            GameMode gm = useDreadMode ? GameMode.Dread : GameMode.Standard;
            RunState run = RunState.CreateForNewRun(new[] { player }, acts.Select(a => a.ToMutable()).ToList(), Array.Empty<ModifierModel>(), gm, false, Math.Clamp(asc, 0, 10), seed);
#endif
            rm.SetUpNewSingleplayer(run, shouldSave: true, dailyTime: null);
            rm.GenerateRooms();
            await NGame.Instance!.StartRun(run);
            return null;
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    private static Task<string?> LaunchHybridHostAsync(
        Config launchCfg,
        int enetPort,
        bool explicitEnetPort,
        bool autoReady,
        out int boundPort)
    {
        boundPort = enetPort;
        try
        {
            var mm = NGame.Instance?.MainMenu;
            if (mm == null) return Task.FromResult<string?>("Main Menu not ready.");
            var stack = mm.SubmenuStack;
            NetHostGameService host = new NetHostGameService(PeerVersionInfo.LocalDefault());
            NetErrorInfo? err = host.StartENetHost((ushort)enetPort, 4);
            if (err.HasValue && !explicitEnetPort && enetPort == 33772)
            {
                boundPort = 33773;
                err = host.StartENetHost((ushort)boundPort, 4);
            }
            if (err.HasValue) return Task.FromResult<string?>($"StartENetHost({boundPort}) failed: {err.Value.GetReason()}");

            HybridHostBridge.ActiveHostService = host;
            HybridHostBridge.ActiveENetPort = boundPort;

            NativeLobbyBotPanel.SetEntryMode(LobbyEntryMode.HostFriendsWithBots);
            NCharacterSelectScreen screen = stack.GetSubmenuType<NCharacterSelectScreen>();
            screen.InitializeMultiplayerAsHost(host, 4);
            stack.Push(screen);

            int capturedPort = boundPort;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(600);
                    Callable.From(() =>
                    {
                        try
                        {
                            var lobby = screen._lobby;
                            if (lobby == null) return;
                            int aiNeeded = Math.Clamp(launchCfg.PartySize - 1, 1, 3);
                            for (int i = 0; i < aiNeeded; i++)
                            {
                                ulong? bid = HybridHostBridge.AllocateNextBotPeerId(lobby);
                                CharacterModel? ch = ModelDb.AllCharacters.FirstOrDefault(
                                    c => c.Id.Entry.Equals(launchCfg.AiCharacters[i], StringComparison.OrdinalIgnoreCase))
                                    ?? ModelDb.AllCharacters.First();
                                if (bid.HasValue)
                                {
                                    HybridHostBridge.AddBotToStartLobby(lobby, host, bid.Value, ch);
                                    HybridHostBridge.SetBotPersonality(bid.Value, launchCfg.AiPersonalities[i]);
                                }
                            }
                            if (autoReady)
                            {
                                lobby.SetReady(true);
                            }
                            else
                            {
                                Log.Info($"[DevApi] hybrid_host lobby ready on ENet port {capturedPort} with auto_ready=false; waiting for remote peer(s).");
                            }
                        }
                        catch (Exception innerEx)
                        {
                            Log.Warn($"[DevApi] hybrid_host deferred bot setup failed: {innerEx.Message}");
                        }
                    }).CallDeferred();
                }
                catch (Exception taskEx)
                {
                    Log.Warn($"[DevApi] hybrid_host background delay task failed: {taskEx.Message}");
                }
            });
            return Task.FromResult<string?>(null);
        }
        catch (Exception ex)
        {
            return Task.FromResult<string?>($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string[] PadThree(string[] src, string[] fallback)
    {
        var arr = new string[3];
        for (int i = 0; i < 3; i++)
        {
            arr[i] = (src != null && i < src.Length && !string.IsNullOrWhiteSpace(src[i])) ? src[i] : fallback[i];
        }
        return arr;
    }

    private static Dictionary<string, object?> CaptureResumeSnapshot(RunState run)
    {
        Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);
        string[] enemyIds = Array.Empty<string>();
        try
        {
            var cs = CombatManager.Instance?.IsInProgress == true ? CombatManager.Instance.DebugOnlyGetState() : null;
            if (cs?.Enemies != null)
            {
                enemyIds = cs.Enemies
                    .Select(e => e.Monster?.Id.Entry ?? e.Name ?? "")
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToArray();
            }
        }
        catch { }
        return new Dictionary<string, object?>
        {
            ["act"] = run.CurrentActIndex + 1,
            ["floor"] = run.TotalFloor,
            ["coord_row"] = run.CurrentMapCoord?.row,
            ["coord_col"] = run.CurrentMapCoord?.col,
            ["room"] = run.CurrentRoom?.GetType().Name ?? "None",
            ["seed"] = run.Rng?.StringSeed ?? "",
            ["gold"] = lp?.Gold ?? 0,
            ["deck_count"] = lp?.Deck?.Cards?.Count ?? 0,
            ["players_hp"] = run.Players.Select(p => p.Creature.CurrentHp).ToArray(),
            ["enemy_ids"] = enemyIds,
        };
    }

    private static Dictionary<string, object?> CompareResumeSnapshots(
        Dictionary<string, object?> before,
        Dictionary<string, object?> after)
    {
        bool Eq(string key) => Equals(before.TryGetValue(key, out var a) ? a : null, after.TryGetValue(key, out var b) ? b : null);
        bool hpMatch = ((int[])before["players_hp"]!).SequenceEqual((int[])after["players_hp"]!);
        bool enemyMatch = ((string[])before["enemy_ids"]!).SequenceEqual((string[])after["enemy_ids"]!, StringComparer.Ordinal);
        bool actM = Eq("act");
        bool floorM = Eq("floor");
        bool coordM = Eq("coord_row") && Eq("coord_col");
        bool roomM = Eq("room");
        bool seedM = Eq("seed");
        bool goldM = Eq("gold");
        bool deckM = Eq("deck_count");
        return new Dictionary<string, object?>
        {
            ["all_match"] = actM && floorM && coordM && roomM && seedM && goldM && deckM && hpMatch && enemyMatch,
            ["act_match"] = actM,
            ["floor_match"] = floorM,
            ["coord_match"] = coordM,
            ["room_match"] = roomM,
            ["seed_match"] = seedM,
            ["gold_match"] = goldM,
            ["deck_count_match"] = deckM,
            ["players_hp_match"] = hpMatch,
            ["enemy_ids_match"] = enemyMatch,
        };
    }

    private static DevApiCallResult Ok(object? payload) =>
        new DevApiCallResult { Ok = true, HttpStatus = 200, Payload = payload };

    private static DevApiCallResult Err(int status, string code, string msg) =>
        new DevApiCallResult { Ok = false, HttpStatus = status, ErrorCode = code, ErrorMessage = msg };
}
#endif
