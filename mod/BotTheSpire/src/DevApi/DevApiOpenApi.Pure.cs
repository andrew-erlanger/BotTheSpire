#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace BotTheSpire.DevApi;

/// <summary>
/// Generates a self-describing OpenAPI 3.1.0 JSON specification from the exact route table,
/// STS2 character/action verb/decision enums, and machine-readable conflict codes.
/// Zero external reflection/Swagger NuGet packages required.
/// </summary>
public static class DevApiOpenApi
{
    public static readonly string[] ActionVerbs =
    {
        "PlayCard", "EndTurn", "UndoEndTurn", "UsePotion", "DiscardPotion",
        "Travel", "SelectCard", "ConfirmSelection", "Cancel", "Skip",
        "ChooseOption", "PickOfferCard", "Proceed", "OpenChest",
        "ShopOpen", "ShopClose", "CrystalClick", "AdvanceDialogue",
    };

    public static readonly string[] ConflictErrorCodes =
    {
        DevApiErrorCodes.WrongRoom,
        DevApiErrorCodes.NotInRun,
        DevApiErrorCodes.RunInProgress,
        DevApiErrorCodes.NotInCombat,
        DevApiErrorCodes.ActionNotLegal,
        DevApiErrorCodes.AnimationBusy,
        DevApiErrorCodes.StaleFrame,
        DevApiErrorCodes.WidgetNotFound,
        DevApiErrorCodes.WidgetNotVisible,
        DevApiErrorCodes.WidgetDisabled,
        DevApiErrorCodes.WaitTimeout,
        DevApiErrorCodes.InvalidArgument,
        DevApiErrorCodes.ValidationFailed,
        DevApiErrorCodes.NotReady,
    };

    public static readonly string[] Characters =
    {
        "IRONCLAD", "SILENT", "DEFECT", "NECROBINDER", "REGENT", "FOOL",
    };

    public static readonly string[] Personalities =
    {
        "Balanced", "HypeMan", "Tryhard", "Gremlin", "Stoic", "Clown",
    };

    public static readonly string[] Hotkeys =
    {
        "F5", "F7", "F8", "F9", "Shift+F9", "T", "G", "H", "C",
    };

    public static string BuildSpecJson(string serverUrl, string modVersion, string sts2Version)
    {
        var spec = new Dictionary<string, object?>
        {
            ["openapi"] = "3.1.0",
            ["info"] = new Dictionary<string, object?>
            {
                ["title"] = "BotTheSpire Dev Remote-Control & Test Harness API",
                ["version"] = "1.0.0",
                ["description"] = "Loopback-only, frame-consistent HTTP+SSE control plane for reading and driving the live Slay the Spire 2 client (#if !WORKSHOP_BUILD).",
                ["x-mod-version"] = modVersion,
                ["x-sts2-version"] = sts2Version,
            },
            ["servers"] = new object[]
            {
                new Dictionary<string, object?> { ["url"] = serverUrl },
            },
            ["security"] = new object[]
            {
                new Dictionary<string, object?> { ["bearerAuth"] = Array.Empty<string>() },
            },
            ["paths"] = BuildPaths(),
            ["components"] = BuildComponents(),
        };
        return JsonSerializer.Serialize(spec, DevApiJson.IndentedOptions);
    }

    private static Dictionary<string, object?> BuildPaths()
    {
        return new Dictionary<string, object?>
        {
            ["/v1/"] = PathItem("get", "Root HATEOAS capability index", JsonOk()),
            ["/v1/openapi.json"] = PathItem("get", "OpenAPI 3.1.0 schema discovery document", JsonOk()),
            ["/v1/meta"] = PathItem("get", "Build metadata, active scene/room, frame_seq, overlays, safe_mode/crash_recovery status, and perf metrics", JsonOk()),
            ["/v1/snapshot"] = PathItem(
                "get",
                "Atomic single-frame composite read across requested slices",
                JsonOk(),
                QueryParam("include", "Comma-separated slices: run,party,combat,actions,map,screen,tutor,shinigami,telemetry,ui.widgets,ui.layout")),
            ["/v1/session"] = PathItem("get", "Current menu/lobby/run session summary and saved run slots", JsonOk()),
            ["/v1/session/launch"] = PathItem(
                "post",
                "Launch Solo+Bots, 1P Spire Dojo, 1P Solo, Hybrid Host, or Dread run",
                JsonOk(),
                bodyRef: "#/components/schemas/SessionLaunchRequest"),
            ["/v1/session/save-and-resume"] = PathItem(
                "post",
                "Exit active run to Main Menu, resume isolated save, and report floor/encounter idempotency",
                JsonOk(),
                bodyRef: "#/components/schemas/SaveAndResumeRequest"),
            ["/v1/session/abandon"] = PathItem("post", "Cleanly abandon active run and return to Main Menu", JsonOk()),
            ["/v1/config"] = new Dictionary<string, object?>
            {
                ["get"] = Op("Read current runtime Config and derived effective settings", JsonOk()),
                ["patch"] = Op("Update runtime Config settings (supports persist=false) and trigger live reload callbacks", JsonOk(), bodyRef: "#/components/schemas/ConfigPatchRequest"),
            },
            ["/v1/run"] = PathItem("get", "Run metadata, act/floor/seed/ascension, gold, deck, relics, potions", JsonOk()),
            ["/v1/party"] = PathItem("get", "All seats HP/block/energy, personality, skill/temp, chaos, mood/Hawkes, seat colors, directives", JsonOk()),
            ["/v1/party/seats/{seat}"] = new Dictionary<string, object?>
            {
                ["get"] = Op("Single seat state", JsonOk(), PathParam("seat", "integer")),
                ["patch"] = Op("Update live AI seat personality/archetype/quirk", JsonOk(), "#/components/schemas/SeatPatchRequest", PathParam("seat", "integer")),
            },
            ["/v1/party/afk"] = PathItem("patch", "Toggle local seat BRB/AFK autopilot", JsonOk(), bodyRef: "#/components/schemas/AfkPatchRequest"),
            ["/v1/combat"] = PathItem("get", "Single-frame combat snapshot: hand, piles, enemies, intents, powers, orbs, stars", JsonOk()),
            ["/v1/net"] = PathItem("get", "Read multiplayer transport type, connection state, peer count, ENet port, desync oracle counter, pending choices, and wire round-trip errors", JsonOk()),
            ["/v1/map"] = PathItem("get", "Act map graph nodes, edges, current/visited/reachable coords, boss, seat votes", JsonOk()),
            ["/v1/screen"] = PathItem("get", "Active screen state (Shop inventory/is_open, Rewards, CardReward, RestSite, Event, CardSelect, Bundle, Treasure)", JsonOk()),
            ["/v1/actions"] = new Dictionary<string, object?>
            {
                ["get"] = Op("Enumerate exact live legal actions across all STS2 screens with optional Tutor probs", JsonOk()),
                ["post"] = Op("Alias for POST /v1/actions/execute", JsonOk(), bodyRef: "#/components/schemas/ExecuteActionRequest"),
            },
            ["/v1/actions/execute"] = PathItem(
                "post",
                "Execute any legal action across all STS2 screens by action_index or semantic selector",
                JsonOk(),
                bodyRef: "#/components/schemas/ExecuteActionRequest"),
            ["/v1/tutor"] = PathItem("get", "Live/Golf Tutor state, Run Accuracy, latest eval probs/verdict, Hover Whisper state", JsonOk()),
            ["/v1/shinigami"] = PathItem("get", "Latest Shinigami NeuralTelemetrySnapshot (51-bin regime, pwin, entropy, top entities)", JsonOk()),
            ["/v1/telemetry"] = PathItem("get", "BotSreTelemetry lock-free counters and frame perf snapshot", JsonOk()),
            ["/v1/ui/widgets"] = PathItem(
                "get",
                "List registered semantic widgets from DevWidgetRegistry",
                JsonOk(),
                QueryParam("visible", "Filter visible widgets only (true|false)"),
                QueryParam("prefix", "Filter widget IDs by prefix")),
            ["/v1/ui/layout"] = PathItem(
                "get",
                "Live bounding rects, font sizes, contrast, keepouts, and optional ?assert= geometry checks",
                JsonOk(),
                QueryParam("prefix", "Comma-separated ID prefixes"),
                QueryParam("assert", "Comma-separated rules: no_overlap,in_viewport,min_font,text_fit,wcag_aa,all"),
                QueryParam("fail_on_assert", "Return 422 VALIDATION_FAILED if any assertion fails")),
            ["/v1/ui/invoke"] = PathItem(
                "post",
                "Invoke semantic UI widget action (click, toggle, expand, collapse, open, close, open_popover, reroll_name, apply_preset, submit_chat)",
                JsonOk(),
                bodyRef: "#/components/schemas/UiInvokeRequest"),
            ["/v1/ui/hotkey"] = PathItem(
                "post",
                "Trigger a BotTheSpire hotkey (F5, F7, F8, F9, Shift+F9, T, G, H, C)",
                JsonOk(),
                bodyRef: "#/components/schemas/UiHotkeyRequest"),
            ["/v1/viewport/screenshot.png"] = PathItem(
                "get",
                "Capture live viewport PNG (main-thread RGBA8 copy, off-thread PNG encode, optional ?overlay=rects,keepouts)",
                new Dictionary<string, object?>
                {
                    ["200"] = new Dictionary<string, object?>
                    {
                        ["description"] = "PNG screenshot",
                        ["content"] = new Dictionary<string, object?>
                        {
                            ["image/png"] = new Dictionary<string, object?>(),
                        },
                    },
                },
                QueryParam("overlay", "Comma-separated overlays: rects,keepouts"),
                QueryParam("widgets", "Comma-separated widget ID prefixes to draw")),
            ["/v1/debug/trigger-screen"] = PathItem("post", "Safe dev preview triggers (film_room, bot_hub, mod_options, settings_bts_tab, tutor_hint, crash_recovery_banner, safe_mode_banner, bug_report_modal, bug_report_modal_dismiss, etc.)", JsonOk()),
            ["/v1/debug/map-doodle"] = PathItem("post", "Trigger synthetic map route trace or sketch on open NMapScreen", JsonOk()),
            ["/v1/debug/scenarios"] = PathItem("get", "List available named scenario jump fixtures with descriptions and preconditions", JsonOk()),
            ["/v1/debug/load-scenario"] = PathItem(
                "post",
                "Jump to or mutate a named E2E test scenario (combat_1hp_enemy, boss_1hp, loot_screen, campfire_injured_ally, shop_rich, combat_noop_defend, toggle_tutor_mid_screen)",
                JsonOk(),
                bodyRef: "#/components/schemas/ScenarioLoadRequest"),
            ["/v1/debug/mutate"] = PathItem(
                "post",
                "Lightweight atomic state mutator for property-based fuzzing (enemy_hp, player_hp, player_block, gold, energy)",
                JsonOk(),
                bodyRef: "#/components/schemas/DebugMutateRequest"),
            ["/v1/dev/stage"] = PathItem(
                "post",
                "Composable live-game test staging endpoint (config -> room_jump -> party_patch -> combat_patch)",
                JsonOk(),
                bodyRef: "#/components/schemas/DevStageRequest"),
            ["/v1/debug/ui-snapshot"] = PathItem(
                "get",
                "Live Godot scene-tree diagnostic snapshot for Zero-Token E2E SRE auditing (pills, flicker tracker, Tutor controller, Shinigami reticles, occluders, primary UI, perf)",
                JsonOk(),
                QueryParam("reset_flicker", "Set to 1/true to reset the 60 FPS flicker counters after reading")),
            ["/v1/debug/timescale"] = PathItem(
                "post",
                "Set Godot Engine.TimeScale clamped to [0.25, 8.0] (auto-resets to 1.0 on DevApiServer shutdown)",
                JsonOk()),
            ["/v1/debug/screenshot"] = PathItem(
                "post",
                "Capture viewport PNG to a safe relative path under dist/e2e-audit/ (rejects path traversal)",
                JsonOk()),
            ["/v1/debug/bug-report"] = PathItem(
                "post",
                "Export a redacted Workshop-safe SRE bug report zip via BugReportExporter and return its disk path and size",
                JsonOk()),
            ["/v1/events"] = PathItem(
                "get",
                "Server-Sent Events (text/event-stream) push stream: room_entered, turn_started, bot_acted, tutor_graded, screen_changed, banter, error",
                new Dictionary<string, object?>
                {
                    ["200"] = new Dictionary<string, object?>
                    {
                        ["description"] = "SSE event stream",
                        ["content"] = new Dictionary<string, object?>
                        {
                            ["text/event-stream"] = new Dictionary<string, object?>(),
                        },
                    },
                },
                QueryParam("topics", "Comma-separated topic filter"),
                QueryParam("since_seq", "Replay events after sequence number")),
            ["/v1/wait"] = PathItem(
                "post",
                "Non-blocking multi-frame wait barrier until scene, room, combat, executor_busy, or widget predicate holds",
                JsonOk(),
                bodyRef: "#/components/schemas/WaitRequest"),
        };
    }

    private static Dictionary<string, object?> BuildComponents()
    {
        return new Dictionary<string, object?>
        {
            ["securitySchemes"] = new Dictionary<string, object?>
            {
                ["bearerAuth"] = new Dictionary<string, object?>
                {
                    ["type"] = "http",
                    ["scheme"] = "bearer",
                },
            },
            ["schemas"] = new Dictionary<string, object?>
            {
                ["ErrorEnvelope"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["error"] = new Dictionary<string, object?>
                        {
                            ["type"] = "object",
                            ["properties"] = new Dictionary<string, object?>
                            {
                                ["code"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = ConflictErrorCodes },
                                ["http_status"] = new Dictionary<string, object?> { ["type"] = "integer" },
                                ["message"] = new Dictionary<string, object?> { ["type"] = "string" },
                                ["frame_seq"] = new Dictionary<string, object?> { ["type"] = "integer" },
                                ["retryable"] = new Dictionary<string, object?> { ["type"] = "boolean" },
                                ["hint"] = new Dictionary<string, object?> { ["type"] = "string" },
                            },
                        },
                    },
                },
                ["ExecuteActionRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["action_index"] = new Dictionary<string, object?> { ["type"] = "integer" },
                        ["verb"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = ActionVerbs },
                        ["card_index"] = new Dictionary<string, object?> { ["type"] = "integer" },
                        ["card_id"] = new Dictionary<string, object?> { ["type"] = "string" },
                        ["target_index"] = new Dictionary<string, object?> { ["type"] = "integer" },
                        ["target_combat_id"] = new Dictionary<string, object?> { ["type"] = "integer" },
                        ["slot"] = new Dictionary<string, object?> { ["type"] = "integer" },
                        ["row"] = new Dictionary<string, object?> { ["type"] = "integer" },
                        ["col"] = new Dictionary<string, object?> { ["type"] = "integer" },
                        ["index"] = new Dictionary<string, object?> { ["type"] = "integer" },
                        ["id"] = new Dictionary<string, object?> { ["type"] = "string" },
                        ["expected_frame_seq"] = new Dictionary<string, object?> { ["type"] = "integer" },
                        ["expected_shape_hash"] = new Dictionary<string, object?> { ["type"] = "string" },
                        ["bypass_tutor"] = new Dictionary<string, object?> { ["type"] = "boolean", ["default"] = true },
                    },
                },
                ["UiInvokeRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["required"] = new[] { "id" },
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["id"] = new Dictionary<string, object?> { ["type"] = "string" },
                        ["action"] = new Dictionary<string, object?> { ["type"] = "string", ["default"] = "click" },
                        ["args"] = new Dictionary<string, object?> { ["type"] = "object" },
                    },
                },
                ["UiHotkeyRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["required"] = new[] { "key" },
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["key"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = Hotkeys },
                    },
                },
                ["ConfigPatchRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["persist"] = new Dictionary<string, object?> { ["type"] = "boolean", ["default"] = false },
                        ["patch"] = new Dictionary<string, object?> { ["type"] = "object" },
                    },
                },
                ["SeatPatchRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["personality"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = Personalities },
                        ["archetype"] = new Dictionary<string, object?> { ["type"] = "string" },
                        ["quirk"] = new Dictionary<string, object?> { ["type"] = "string" },
                    },
                },
                ["AfkPatchRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["enabled"] = new Dictionary<string, object?> { ["type"] = "boolean" },
                    },
                },
                ["SessionLaunchRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["mode"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new[] { "coop_ai", "dojo_1p", "solo_1p", "hybrid_host" } },
                        ["game_mode"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new[] { "Standard", "Dread" } },
                        ["seed"] = new Dictionary<string, object?> { ["type"] = "string" },
                        ["ascension"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 10 },
                        ["human_character"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = Characters },
                        ["ai_characters"] = new Dictionary<string, object?> { ["type"] = "array", ["items"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = Characters } },
                        ["ai_personalities"] = new Dictionary<string, object?> { ["type"] = "array", ["items"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = Personalities } },
                        ["party_size"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 4 },
                        ["enet_port"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1024, ["maximum"] = 65535, ["default"] = 33772 },
                        ["auto_ready"] = new Dictionary<string, object?> { ["type"] = "boolean", ["default"] = true },
                        ["tutor_override"] = new Dictionary<string, object?> { ["type"] = "boolean" },
                        ["wait_for"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new[] { "in_run", "none" } },
                        ["timeout_ms"] = new Dictionary<string, object?> { ["type"] = "integer" },
                    },
                },
                ["SaveAndResumeRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["target"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new[] { "auto", "coop_ai", "dojo_1p" } },
                        ["timeout_ms"] = new Dictionary<string, object?> { ["type"] = "integer" },
                    },
                },
                ["WaitRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["until"] = new Dictionary<string, object?> { ["type"] = "object" },
                        ["timeout_ms"] = new Dictionary<string, object?> { ["type"] = "integer", ["default"] = 15000 },
                    },
                },
                ["ScenarioLoadRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["required"] = new[] { "scenario" },
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["scenario"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = DevScenarioCatalog.Ids },
                        ["seed"] = new Dictionary<string, object?> { ["type"] = "string" },
                        ["party_size"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 4 },
                        ["character"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = Characters },
                        ["dread"] = new Dictionary<string, object?> { ["type"] = "boolean" },
                        ["enemy_hp"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 99999 },
                        ["player_hp"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 9999 },
                        ["gold"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 999999 },
                        ["open_shop"] = new Dictionary<string, object?> { ["type"] = "boolean" },
                        ["force_abandon"] = new Dictionary<string, object?> { ["type"] = "boolean" },
                        ["timeout_ms"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1000, ["maximum"] = 60000 },
                    },
                },
                ["DebugMutateRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["enemy_hp"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 99999 },
                        ["player_hp"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 9999 },
                        ["player_block"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 9999 },
                        ["gold"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 999999 },
                        ["energy"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 99 },
                        ["seat"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 7 },
                        ["target_enemy_index"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 31 },
                    },
                },
                ["DevStageRequest"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["timeout_ms"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1000, ["maximum"] = 60000 },
                        ["config"] = new Dictionary<string, object?> { ["type"] = "object" },
                        ["room_jump"] = new Dictionary<string, object?>
                        {
                            ["type"] = "object",
                            ["required"] = new[] { "room" },
                            ["properties"] = new Dictionary<string, object?>
                            {
                                ["room"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = DevStageSpec.ValidRooms },
                                ["act_index"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 10 },
                                ["event_id"] = new Dictionary<string, object?> { ["type"] = "string" },
                                ["encounter_id"] = new Dictionary<string, object?> { ["type"] = "string" },
                                ["open_shop"] = new Dictionary<string, object?> { ["type"] = "boolean" },
                            },
                        },
                        ["party_patch"] = new Dictionary<string, object?> { ["type"] = "object" },
                        ["combat_patch"] = new Dictionary<string, object?> { ["type"] = "object" },
                    },
                },
            },
        };
    }

    private static Dictionary<string, object?> PathItem(
        string method,
        string summary,
        Dictionary<string, object?> responses,
        params Dictionary<string, object?>[] parameters)
    {
        return new Dictionary<string, object?>
        {
            [method] = Op(summary, responses, parameters),
        };
    }

    private static Dictionary<string, object?> PathItem(
        string method,
        string summary,
        Dictionary<string, object?> responses,
        string bodyRef)
    {
        return new Dictionary<string, object?>
        {
            [method] = Op(summary, responses, bodyRef: bodyRef),
        };
    }

    private static Dictionary<string, object?> Op(
        string summary,
        Dictionary<string, object?> responses,
        params Dictionary<string, object?>[] parameters)
    {
        return Op(summary, responses, bodyRef: null, parameters);
    }

    private static Dictionary<string, object?> Op(
        string summary,
        Dictionary<string, object?> responses,
        string? bodyRef,
        params Dictionary<string, object?>[] parameters)
    {
        var resp = new Dictionary<string, object?>(responses);
        if (!resp.ContainsKey("409"))
        {
            resp["409"] = new Dictionary<string, object?>
            {
                ["description"] = "Conflict (WRONG_ROOM, ACTION_NOT_LEGAL, ANIMATION_BUSY, STALE_FRAME, etc.)",
                ["content"] = new Dictionary<string, object?>
                {
                    ["application/json"] = new Dictionary<string, object?>
                    {
                        ["schema"] = new Dictionary<string, object?> { ["$ref"] = "#/components/schemas/ErrorEnvelope" },
                    },
                },
            };
        }
        var d = new Dictionary<string, object?>
        {
            ["summary"] = summary,
            ["responses"] = resp,
        };
        if (parameters.Length > 0)
        {
            d["parameters"] = parameters;
        }
        if (!string.IsNullOrEmpty(bodyRef))
        {
            d["requestBody"] = new Dictionary<string, object?>
            {
                ["required"] = false,
                ["content"] = new Dictionary<string, object?>
                {
                    ["application/json"] = new Dictionary<string, object?>
                    {
                        ["schema"] = new Dictionary<string, object?> { ["$ref"] = bodyRef },
                    },
                },
            };
        }
        return d;
    }

    private static Dictionary<string, object?> JsonOk() => new Dictionary<string, object?>
    {
        ["200"] = new Dictionary<string, object?>
        {
            ["description"] = "OK",
            ["content"] = new Dictionary<string, object?>
            {
                ["application/json"] = new Dictionary<string, object?>(),
            },
        },
    };

    private static Dictionary<string, object?> QueryParam(string name, string description) =>
        new Dictionary<string, object?>
        {
            ["name"] = name,
            ["in"] = "query",
            ["required"] = false,
            ["description"] = description,
            ["schema"] = new Dictionary<string, object?> { ["type"] = "string" },
        };

    private static Dictionary<string, object?> PathParam(string name, string type) =>
        new Dictionary<string, object?>
        {
            ["name"] = name,
            ["in"] = "path",
            ["required"] = true,
            ["schema"] = new Dictionary<string, object?> { ["type"] = type },
        };
}
#endif
