using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BotTheSpire.DevApi;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class DevRemoteApiTests
{
    private static int GetFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public void Activation_DefaultsOff_AndRespectsPrecedence()
    {
        var def = DevApiActivation.Resolve(false, 47805, null, null, Array.Empty<string>());
        Assert.False(def.Enabled);
        Assert.Equal(47805, def.Port);

        var cfg = DevApiActivation.Resolve(true, 48000, null, null, Array.Empty<string>());
        Assert.True(cfg.Enabled);
        Assert.Equal(48000, cfg.Port);
        Assert.Equal("config", cfg.Source);

        var cli = DevApiActivation.Resolve(false, 47805, null, null, new[] { "--foo", "--bts-dev-api", "--bts-dev-api-port=49100" });
        Assert.True(cli.Enabled);
        Assert.Equal(49100, cli.Port);
        Assert.Equal("cli", cli.Source);

        var envOverridesCli = DevApiActivation.Resolve(false, 47805, "0", "49200", new[] { "--bts-dev-api" });
        Assert.False(envOverridesCli.Enabled);
        Assert.Equal(49200, envOverridesCli.Port);

        var badPortFallback = DevApiActivation.Resolve(true, 80, "1", "99999", null);
        Assert.True(badPortFallback.Enabled);
        Assert.Equal(47805, badPortFallback.Port);
    }

    [Fact]
    public void SessionFile_WriteAtomicReadAndDeleteIfOwned_WorkCleanly()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "bts-devapi-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string path = DevApiSessionInfo.SessionPathFor(tmpDir);
            string tok = DevApiSessionInfo.GenerateToken();
            Assert.Equal(48, tok.Length);
            Assert.NotEqual(tok, DevApiSessionInfo.GenerateToken());

            var info = new DevApiSessionInfo
            {
                Port = 47805,
                Pid = 424242,
                BaseUrl = "http://127.0.0.1:47805",
                Token = tok,
                BuildSha = "abc1234",
                ModVersion = "0.2.2",
                Sts2Version = "v0.115.0",
                StartedAt = "2026-12-18T00:00:00Z",
                StartedUtc = "2026-12-18T00:00:00Z",
            };

            DevApiSessionInfo.WriteAtomic(path, info);
            DevApiSessionInfo? readBack = DevApiSessionInfo.TryRead(path);
            Assert.NotNull(readBack);
            Assert.Equal(47805, readBack!.Port);
            Assert.Equal(424242, readBack.Pid);
            Assert.Equal(tok, readBack.Token);

            // Non-owner PID must not delete
            Assert.False(DevApiSessionInfo.DeleteIfOwned(path, 999999));
            Assert.True(File.Exists(path));

            // Owner PID deletes cleanly
            Assert.True(DevApiSessionInfo.DeleteIfOwned(path, 424242));
            Assert.False(File.Exists(path));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Router_SecurityChecks_EnforceLoopbackHostAndBearerAuth()
    {
        Assert.True(DevApiRouter.IsLoopbackRemote(IPAddress.Loopback));
        Assert.True(DevApiRouter.IsLoopbackRemote(IPAddress.IPv6Loopback));
        Assert.False(DevApiRouter.IsLoopbackRemote(IPAddress.Parse("192.168.1.50")));
        Assert.False(DevApiRouter.IsLoopbackRemote(null));

        Assert.True(DevApiRouter.ValidateHostHeader("127.0.0.1:47805", 47805));
        Assert.True(DevApiRouter.ValidateHostHeader("localhost:47805", 47805));
        Assert.True(DevApiRouter.ValidateHostHeader("[::1]:47805", 47805));
        Assert.False(DevApiRouter.ValidateHostHeader("evil.example:47805", 47805));
        Assert.False(DevApiRouter.ValidateHostHeader("127.0.0.1:9999", 47805));
        Assert.False(DevApiRouter.ValidateHostHeader("", 47805));

        const string secret = "0123456789abcdef0123456789abcdef";
        Assert.True(DevApiRouter.ValidateBearerToken($"Bearer {secret}", null, secret, allowQueryToken: false));
        Assert.False(DevApiRouter.ValidateBearerToken(null, secret, secret, allowQueryToken: false));
        Assert.True(DevApiRouter.ValidateBearerToken(null, secret, secret, allowQueryToken: true));
        Assert.False(DevApiRouter.ValidateBearerToken("Bearer wrong", null, secret, allowQueryToken: false));
    }

    [Theory]
    [InlineData("GET", "/v1", DevApiRouteId.RootIndex)]
    [InlineData("GET", "/v1/", DevApiRouteId.RootIndex)]
    [InlineData("GET", "/v1/openapi.json", DevApiRouteId.OpenApi)]
    [InlineData("GET", "/v1/meta", DevApiRouteId.Meta)]
    [InlineData("GET", "/v1/snapshot?include=run,combat", DevApiRouteId.Snapshot)]
    [InlineData("GET", "/v1/run", DevApiRouteId.Run)]
    [InlineData("GET", "/v1/party", DevApiRouteId.Party)]
    [InlineData("GET", "/v1/party/seats/2", DevApiRouteId.PartySeat)]
    [InlineData("PATCH", "/v1/party/seats/2", DevApiRouteId.PartySeatPatch)]
    [InlineData("GET", "/v1/combat", DevApiRouteId.Combat)]
    [InlineData("GET", "/v1/map", DevApiRouteId.Map)]
    [InlineData("GET", "/v1/screen", DevApiRouteId.Screen)]
    [InlineData("GET", "/v1/actions", DevApiRouteId.ActionsGet)]
    [InlineData("POST", "/v1/actions/execute", DevApiRouteId.ActionsExecute)]
    [InlineData("POST", "/v1/ui/invoke", DevApiRouteId.UiInvoke)]
    [InlineData("POST", "/v1/ui/hotkey", DevApiRouteId.UiHotkey)]
    [InlineData("GET", "/v1/ui/layout?assert=no_overlap,in_viewport", DevApiRouteId.UiLayout)]
    [InlineData("GET", "/v1/viewport/screenshot.png?overlay=rects", DevApiRouteId.ViewportScreenshot)]
    [InlineData("GET", "/v1/events?types=room_entered,turn_started", DevApiRouteId.EventsSse)]
    [InlineData("POST", "/v1/wait", DevApiRouteId.Wait)]
    [InlineData("POST", "/v1/session/launch", DevApiRouteId.SessionLaunch)]
    [InlineData("POST", "/v1/session/save-and-resume", DevApiRouteId.SessionSaveAndResume)]
    [InlineData("POST", "/v1/session/abandon", DevApiRouteId.SessionAbandon)]
    [InlineData("GET", "/v1/debug/scenarios", DevApiRouteId.DebugScenarios)]
    [InlineData("POST", "/v1/debug/load-scenario", DevApiRouteId.DebugLoadScenario)]
    [InlineData("POST", "/v1/debug/mutate", DevApiRouteId.DebugMutate)]
    [InlineData("POST", "/v1/dev/stage", DevApiRouteId.DevStage)]
    public void Router_MatchesExpectedRoutes(string method, string url, DevApiRouteId expected)
    {
        DevApiRouteMatch m = DevApiRouter.Match(method, url);
        Assert.Equal(expected, m.Route);
    }

    [Fact]
    public void Router_ETagAndMethodChecks_WorkCorrectly()
    {
        DevApiRouteMatch methodErr = DevApiRouter.Match("DELETE", "/v1/config");
        Assert.Equal(DevApiRouteId.MethodNotAllowed, methodErr.Route);
        Assert.Contains("PATCH", methodErr.AllowedMethods!);

        DevApiRouteMatch badSeat = DevApiRouter.Match("GET", "/v1/party/seats/9");
        Assert.Equal(DevApiRouteId.NotFound, badSeat.Route);

        string jsonFrame10 = "{\"frame_seq\":10,\"gold\":99,\"timestamp_utc\":\"2026-12-18T00:00:01Z\"}";
        string jsonFrame99 = "{\"frame_seq\":99,\"gold\":99,\"timestamp_utc\":\"2026-12-18T00:00:09Z\"}";
        string jsonDiffGold = "{\"frame_seq\":99,\"gold\":50,\"timestamp_utc\":\"2026-12-18T00:00:09Z\"}";

        string e1 = DevApiRouter.ComputeJsonEtag(jsonFrame10, maskVolatileFrameFields: true);
        string e2 = DevApiRouter.ComputeJsonEtag(jsonFrame99, maskVolatileFrameFields: true);
        string e3 = DevApiRouter.ComputeJsonEtag(jsonDiffGold, maskVolatileFrameFields: true);

        Assert.Equal(e1, e2);
        Assert.NotEqual(e1, e3);
        Assert.True(DevApiRouter.ETagMatches($"W/{e1}", e2));
        Assert.True(DevApiRouter.IfMatchSatisfied(e1, e2));
        Assert.False(DevApiRouter.IfMatchSatisfied(e1, e3));
    }

    [Fact]
    public void OpenApi_GeneratesValid31SpecCoveringAllRoutesAndVerbs()
    {
        string specJson = DevApiOpenApi.BuildSpecJson("http://127.0.0.1:47805", "0.2.2", "v0.115.0");
        using JsonDocument doc = JsonDocument.Parse(specJson);
        JsonElement root = doc.RootElement;

        Assert.Equal("3.1.0", root.GetProperty("openapi").GetString());
        JsonElement paths = root.GetProperty("paths");
        string[] expectedPaths =
        {
            "/v1/", "/v1/openapi.json", "/v1/meta", "/v1/snapshot",
            "/v1/session", "/v1/session/launch", "/v1/session/save-and-resume", "/v1/session/abandon",
            "/v1/config", "/v1/run", "/v1/party", "/v1/party/seats/{seat}", "/v1/party/afk",
            "/v1/combat", "/v1/map", "/v1/screen", "/v1/actions", "/v1/actions/execute",
            "/v1/tutor", "/v1/shinigami", "/v1/telemetry",
            "/v1/ui/widgets", "/v1/ui/layout", "/v1/ui/invoke", "/v1/ui/hotkey",
            "/v1/viewport/screenshot.png", "/v1/debug/scenarios", "/v1/debug/load-scenario", "/v1/debug/mutate",
            "/v1/dev/stage",
            "/v1/events", "/v1/wait",
        };
        foreach (string p in expectedPaths)
        {
            Assert.True(paths.TryGetProperty(p, out _), $"OpenAPI spec missing path {p}");
        }

        JsonElement execVerbEnum = root.GetProperty("components")
            .GetProperty("schemas")
            .GetProperty("ExecuteActionRequest")
            .GetProperty("properties")
            .GetProperty("verb")
            .GetProperty("enum");
        var verbs = execVerbEnum.EnumerateArray().Select(v => v.GetString()).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("PlayCard", verbs);
        Assert.Contains("EndTurn", verbs);
        Assert.Contains("Travel", verbs);
        Assert.Contains("ChooseOption", verbs);
        Assert.Contains("Proceed", verbs);

        JsonElement scenarioEnum = root.GetProperty("components")
            .GetProperty("schemas")
            .GetProperty("ScenarioLoadRequest")
            .GetProperty("properties")
            .GetProperty("scenario")
            .GetProperty("enum");
        var scenarioIds = scenarioEnum.EnumerateArray().Select(v => v.GetString()).ToHashSet(StringComparer.Ordinal);
        foreach (string expectedId in DevScenarioCatalog.Ids)
        {
            Assert.Contains(expectedId, scenarioIds);
        }

        Assert.True(root.GetProperty("components").GetProperty("schemas").TryGetProperty("DebugMutateRequest", out _));
        Assert.True(root.GetProperty("components").GetProperty("schemas").TryGetProperty("DevStageRequest", out _));
    }

    [Fact]
    public void ScenarioCatalog_ContainsAllSevenNamedScenariosWithDescriptions()
    {
        string[] required =
        {
            "combat_1hp_enemy",
            "boss_1hp",
            "loot_screen",
            "campfire_injured_ally",
            "shop_rich",
            "combat_noop_defend",
            "toggle_tutor_mid_screen",
        };

        Assert.Equal(required.Length, DevScenarioCatalog.All.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DevScenarioDescriptor desc in DevScenarioCatalog.All)
        {
            Assert.True(seen.Add(desc.Id), $"Duplicate scenario id '{desc.Id}'");
            Assert.False(string.IsNullOrWhiteSpace(desc.Title));
            Assert.False(string.IsNullOrWhiteSpace(desc.Description));
        }
        foreach (string id in required)
        {
            Assert.NotNull(DevScenarioCatalog.Find(id));
            Assert.Contains(id, seen);
        }
        Assert.True(DevScenarioCatalog.Find("toggle_tutor_mid_screen")!.RequiresInRun);
        Assert.False(DevScenarioCatalog.Find("toggle_tutor_mid_screen")!.AutoLaunchesRun);
    }

    [Fact]
    public void ScenarioSpec_ValidatesLoadRequestsAndMutatePayloads()
    {
        DevScenarioParseResult valid = DevScenarioSpec.ParseLoadRequest(
            "{\"scenario\":\"SHOP_RICH\",\"seed\":\"ABC123\",\"party_size\":4,\"character\":\"silent\",\"dread\":false,\"enemy_hp\":1,\"player_hp\":12,\"gold\":500,\"open_shop\":true,\"timeout_ms\":15000}");
        Assert.True(valid.Ok);
        Assert.Equal("shop_rich", valid.Request!.Scenario);
        Assert.Equal("ABC123", valid.Request.Seed);
        Assert.Equal(4, valid.Request.PartySize);
        Assert.Equal("SILENT", valid.Request.Character);
        Assert.False(valid.Request.Dread);
        Assert.Equal(500, valid.Request.Gold);
        Assert.True(valid.Request.OpenShop);
        Assert.Equal(15000, valid.Request.TimeoutMs);

        Assert.False(DevScenarioSpec.ParseLoadRequest("").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("[]").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"unknown_xyz\"}").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"boss_1hp\",\"party_size\":5}").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"boss_1hp\",\"party_size\":0}").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"boss_1hp\",\"character\":\"UNKNOWN\"}").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"boss_1hp\",\"enemy_hp\":0}").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"boss_1hp\",\"player_hp\":0}").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"shop_rich\",\"gold\":-1}").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"shop_rich\",\"dread\":\"yes\"}").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{\"scenario\":\"shop_rich\",\"enemy_hp\":\"1\"}").Ok);
        Assert.False(DevScenarioSpec.ParseLoadRequest("{broken-json").Ok);

        DevMutateParseResult mutOk = DevScenarioSpec.ParseMutateRequest(
            "{\"enemy_hp\":1,\"player_hp\":40,\"player_block\":25,\"gold\":500,\"energy\":3,\"seat\":0,\"target_enemy_index\":0}");
        Assert.True(mutOk.Ok);
        Assert.Equal(1, mutOk.Request!.EnemyHp);
        Assert.Equal(40, mutOk.Request.PlayerHp);
        Assert.Equal(25, mutOk.Request.PlayerBlock);
        Assert.Equal(500, mutOk.Request.Gold);
        Assert.Equal(3, mutOk.Request.Energy);

        Assert.True(DevScenarioSpec.ParseMutateRequest("{\"enemy_hp\":0}").Ok);
        Assert.False(DevScenarioSpec.ParseMutateRequest("{}").Ok);
        Assert.False(DevScenarioSpec.ParseMutateRequest("{\"seat\":0}").Ok);
        Assert.False(DevScenarioSpec.ParseMutateRequest("{\"enemy_hp\":-5}").Ok);
        Assert.False(DevScenarioSpec.ParseMutateRequest("{\"player_hp\":0}").Ok);
        Assert.False(DevScenarioSpec.ParseMutateRequest("{\"player_block\":-1}").Ok);
        Assert.False(DevScenarioSpec.ParseMutateRequest("{\"gold\":-10}").Ok);
        Assert.False(DevScenarioSpec.ParseMutateRequest("{\"energy\":100}").Ok);
        Assert.False(DevScenarioSpec.ParseMutateRequest("{\"gold\":\"500\"}").Ok);

        Assert.Equal(DevApiRouteId.MethodNotAllowed, DevApiRouter.Match("POST", "/v1/debug/scenarios").Route);
        Assert.Equal(DevApiRouteId.MethodNotAllowed, DevApiRouter.Match("GET", "/v1/debug/load-scenario").Route);
        Assert.Equal(DevApiRouteId.MethodNotAllowed, DevApiRouter.Match("GET", "/v1/debug/mutate").Route);
    }

    [Fact]
    public void DebugUiSnapshotTimeScaleAndScreenshot_ValidateRoutesAndSafety()
    {
        Assert.Equal(DevApiRouteId.DebugUiSnapshot, DevApiRouter.Match("GET", "/v1/debug/ui-snapshot").Route);
        Assert.Equal(DevApiRouteId.DebugUiSnapshot, DevApiRouter.Match("GET", "/v1/debug/ui-snapshot?reset_flicker=1").Route);
        Assert.Equal(DevApiRouteId.MethodNotAllowed, DevApiRouter.Match("POST", "/v1/debug/ui-snapshot").Route);

        Assert.Equal(DevApiRouteId.DebugTimeScale, DevApiRouter.Match("POST", "/v1/debug/timescale").Route);
        Assert.Equal(DevApiRouteId.MethodNotAllowed, DevApiRouter.Match("GET", "/v1/debug/timescale").Route);

        Assert.Equal(DevApiRouteId.DebugScreenshot, DevApiRouter.Match("POST", "/v1/debug/screenshot").Route);
        Assert.Equal(DevApiRouteId.MethodNotAllowed, DevApiRouter.Match("GET", "/v1/debug/screenshot").Route);

        Assert.Equal(DevApiRouteId.DebugBugReport, DevApiRouter.Match("POST", "/v1/debug/bug-report").Route);
        Assert.Equal(DevApiRouteId.MethodNotAllowed, DevApiRouter.Match("GET", "/v1/debug/bug-report").Route);

        // Timescale clamping [0.25, 8.0]
        Assert.Equal(0.25, DevDebugControlSpec.ParseTimeScaleRequest("{\"scale\":0.01}").ClampedScale);
        Assert.Equal(4.0, DevDebugControlSpec.ParseTimeScaleRequest("{\"scale\":4.0}").ClampedScale);
        Assert.Equal(8.0, DevDebugControlSpec.ParseTimeScaleRequest("{\"scale\":99.0}").ClampedScale);
        Assert.False(DevDebugControlSpec.ParseTimeScaleRequest("{}").Ok);
        Assert.False(DevDebugControlSpec.ParseTimeScaleRequest("{\"scale\":\"fast\"}").Ok);

        // Screenshot path traversal defense
        string baseDir = Path.Combine(Path.GetTempPath(), "bts-audit-test");
        var ok = DevDebugControlSpec.ParseScreenshotRequest("{\"path\":\"fail_law4\"}", baseDir);
        Assert.True(ok.Ok);
        Assert.EndsWith("fail_law4.png", ok.FullPath, StringComparison.Ordinal);
        Assert.StartsWith(Path.GetFullPath(baseDir), ok.FullPath, StringComparison.Ordinal);

        Assert.False(DevDebugControlSpec.ParseScreenshotRequest("{\"path\":\"../escape.png\"}", baseDir).Ok);
        Assert.False(DevDebugControlSpec.ParseScreenshotRequest("{\"path\":\"sub/../../escape.png\"}", baseDir).Ok);
        Assert.False(DevDebugControlSpec.ParseScreenshotRequest("{\"path\":\"/etc/passwd\"}", baseDir).Ok);
        Assert.False(DevDebugControlSpec.ParseScreenshotRequest("{\"path\":\"\"}", baseDir).Ok);
        Assert.False(DevDebugControlSpec.ParseScreenshotRequest("{\"path\":\"C:\\\\evil.png\"}", baseDir).Ok);
    }

    [Fact]
    public void DevScenarioFiles_AreWorkshopExcludedAndGuarded()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? modRoot = null;
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "mod", "BotTheSpire", "BotTheSpire.csproj");
            if (File.Exists(candidate))
            {
                modRoot = Path.Combine(dir.FullName, "mod", "BotTheSpire");
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(modRoot);

        foreach (string rel in new[] { "src/DevApi/DevScenarioLoader.cs", "src/DevApi/DevScenarioSpec.Pure.cs" })
        {
            string full = Path.Combine(modRoot!, rel);
            Assert.True(File.Exists(full), $"Missing {full}");
            string[] lines = File.ReadAllLines(full);
            Assert.Equal("#if !WORKSHOP_BUILD", lines.First(l => !string.IsNullOrWhiteSpace(l)).Trim());
            Assert.Equal("#endif", lines.Last(l => !string.IsNullOrWhiteSpace(l)).Trim());
        }

        string csproj = File.ReadAllText(Path.Combine(modRoot!, "BotTheSpire.csproj"));
        Assert.Contains("Remove=\"src/DevApi/**/*.cs\" Condition=\"'$(WorkshopBuild)' == 'true'\"", csproj, StringComparison.Ordinal);
    }

    [Fact]
    public void LayoutAuditMath_DetectsOverlapOutOfViewportMinFontTextFitAndWcag()
    {
        var widgets = new[]
        {
            new DevWidgetSnapshot { Id = "deck.panel", Type = "panel", Visible = true, Group = "deck", Rect = new DevRect(1600, 120, 300, 220), MinFontPx = 14, MinWcagContrast = 8.2f },
            new DevWidgetSnapshot { Id = "hud.bubble.S1", Type = "bubble", Visible = true, Group = "bubble_0", Rect = new DevRect(1650, 150, 220, 90), MinFontPx = 9, TextClipViolations = 1, MinWcagContrast = 3.1f },
            new DevWidgetSnapshot { Id = "sts2.topbar", Type = "keepout", Visible = true, IsKeepout = true, Group = "keepout", Rect = new DevRect(0, 0, 1920, 70) },
            new DevWidgetSnapshot { Id = "sts2.topbar.potions", Type = "keepout", Visible = true, IsKeepout = true, Group = "keepout", Rect = new DevRect(300, 8, 220, 50) },
            new DevWidgetSnapshot { Id = "offscreen.badge", Type = "badge", Visible = true, Group = "badges", Rect = new DevRect(1900, 1050, 80, 40) },
        };

        HashSet<string> rules = DevLayoutAuditMath.ParseAssertionNames("all");
        DevLayoutAssertionsReport report = DevLayoutAuditMath.EvaluateAssertions(widgets, 1920f, 1080f, rules);

        Assert.False(report.OverallPass);
        // deck.panel vs hud.bubble.S1 overlaps; offscreen.badge out of viewport; bubble has small font, clip & low WCAG; keepouts don't clash with each other
        Assert.Contains(report.Results, r => r.Rule == "zero_overlap" && r.A == "deck.panel" && r.B == "hud.bubble.S1" && !r.Passed);
        Assert.Contains(report.Results, r => r.Rule == "in_viewport" && r.A == "offscreen.badge" && !r.Passed);
        Assert.Contains(report.Results, r => r.Rule == "min_font" && r.A == "hud.bubble.S1" && !r.Passed);
        Assert.Contains(report.Results, r => r.Rule == "text_fit" && r.A == "hud.bubble.S1" && !r.Passed);
        Assert.Contains(report.Results, r => r.Rule == "wcag_aa" && r.A == "hud.bubble.S1" && !r.Passed);
        Assert.DoesNotContain(report.Results, r => r.Rule == "zero_overlap" && r.A == "sts2.topbar" && r.B == "sts2.topbar.potions");
    }

    [Fact]
    public void ActionSelector_MatchesExplicitSemanticAndEnforcesStaleGuards()
    {
        var legal = new List<DevLegalActionDto>
        {
            new DevLegalActionDto
            {
                Index = 0, Verb = "PlayCard", Seat = 0, Label = "Play Strike -> Cultist",
                Source = new DevActionRefDto { Kind = "HandCard", Index = 0, Id = "STRIKE_IRONCLAD" },
                Target = new DevActionRefDto { Kind = "Enemy", Index = 1, Slot = 0, CombatId = 42, Name = "Cultist" },
            },
            new DevLegalActionDto
            {
                Index = 1, Verb = "PlayCard", Seat = 0, Label = "Play Defend",
                Source = new DevActionRefDto { Kind = "HandCard", Index = 2, Id = "DEFEND_IRONCLAD" },
            },
            new DevLegalActionDto
            {
                Index = 2, Verb = "EndTurn", Seat = 0, Label = "End Turn",
                Source = new DevActionRefDto { Kind = "None" },
            },
        };

        var byCard = DevActionSelector.Match(
            new DevExecuteActionRequest { Verb = "PlayCard", CardIndex = 0, TargetIndex = 0 },
            legal, currentFrameSeq: 500, currentShapeHash: "abc");
        Assert.True(byCard.Ok);
        Assert.Equal(0, byCard.MatchedIndex);

        var byId = DevActionSelector.Match(
            new DevExecuteActionRequest { Verb = "PlayCard", CardId = "DEFEND_IRONCLAD" },
            legal, currentFrameSeq: 500, currentShapeHash: "abc");
        Assert.True(byId.Ok);
        Assert.Equal(1, byId.MatchedIndex);

        var endTurn = DevActionSelector.Match(
            new DevExecuteActionRequest { Verb = "EndTurn" },
            legal, currentFrameSeq: 500, currentShapeHash: "abc");
        Assert.True(endTurn.Ok);
        Assert.Equal(2, endTurn.MatchedIndex);

        var staleFrame = DevActionSelector.Match(
            new DevExecuteActionRequest { ActionIndex = 0, ExpectedFrameSeq = 499 },
            legal, currentFrameSeq: 500, currentShapeHash: "abc");
        Assert.False(staleFrame.Ok);
        Assert.Equal(DevApiErrorCodes.StaleFrame, staleFrame.ErrorCode);

        var staleHash = DevActionSelector.Match(
            new DevExecuteActionRequest { ActionIndex = 0, ExpectedShapeHash = "deadbeef" },
            legal, currentFrameSeq: 500, currentShapeHash: "abc");
        Assert.False(staleHash.Ok);
        Assert.Equal(DevApiErrorCodes.StaleFrame, staleHash.ErrorCode);
    }

    [Fact]
    public void ConfigPatchHelper_ParsesAndValidatesBounds()
    {
        DevConfigPatchParseResult good = DevConfigPatchHelper.Parse(
            "{\"patch\":{\"tutor_what_if_mode\":true,\"TutorPlayMode\":\"Golf\",\"bot_temperature\":0.35,\"tutor_enabled_surfaces\":[\"combat\",\"card_rewards\"]},\"persist\":false}");
        Assert.True(good.Ok);
        Assert.False(good.Persist);
        Assert.True(good.Fields["tutor_what_if_mode"].GetBoolean());
        Assert.Equal("Golf", good.Fields["tutor_play_mode"].GetString());
        Assert.Equal(2, good.Fields["tutor_enabled_surfaces"].GetArrayLength());

        DevConfigPatchParseResult badSurfType = DevConfigPatchHelper.Parse("{\"tutor_enabled_surfaces\":\"combat\"}");
        Assert.False(badSurfType.Ok);
        Assert.Equal(DevApiErrorCodes.ValidationFailed, badSurfType.ErrorCode);

        DevConfigPatchParseResult badSurfElem = DevConfigPatchHelper.Parse("{\"tutor_enabled_surfaces\":[\"combat\",42]}");
        Assert.False(badSurfElem.Ok);
        Assert.Equal(DevApiErrorCodes.ValidationFailed, badSurfElem.ErrorCode);

        DevConfigPatchParseResult badAsc = DevConfigPatchHelper.Parse("{\"ascension\":99}");
        Assert.False(badAsc.Ok);
        Assert.Equal(DevApiErrorCodes.ValidationFailed, badAsc.ErrorCode);

        DevConfigPatchParseResult badKey = DevConfigPatchHelper.Parse("{\"does_not_exist\":1}");
        Assert.False(badKey.Ok);
        Assert.Equal(DevApiErrorCodes.ValidationFailed, badKey.ErrorCode);
    }

    [Fact]
    public async Task SseRingBuffer_PublishesReplaysAndWakesWaiters()
    {
        var ring = new DevSseRingBuffer(capacity: 8);
        ring.Publish("room_entered", 10, "{\"floor\":1}");
        ring.Publish("turn_started", 12, "{\"round\":1}");
        ring.Publish("bot_acted", 14, "{\"seat\":1}");

        var onlyTurn = ring.ReadSince(0, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "turn_started" });
        Assert.Single(onlyTurn);
        Assert.Equal(2, onlyTurn[0].Seq);

        Task<long> waitTask = ring.WaitForNextAsync(3, CancellationToken.None);
        Assert.False(waitTask.IsCompleted);
        ring.Publish("banter", 20, "{\"text\":\"hi\"}");
        long next = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(4, next);
    }

    [Fact]
    public void PngEncoder_DrawsOutlineAndProducesValidPngHeaderAndChunks()
    {
        int w = 32;
        int h = 24;
        byte[] rgba = new byte[w * h * 4];
        DevPngEncoder.DrawRectOutline(rgba, w, h, new DevRect(4, 3, 12, 10), 255, 120, 40, a: 255, thickness: 2);

        // Border pixel touched, interior pixel untouched
        int borderOff = (3 * w + 4) * 4;
        Assert.Equal(255, rgba[borderOff + 0]);
        Assert.Equal(120, rgba[borderOff + 1]);
        int insideOff = (8 * w + 10) * 4;
        Assert.Equal(0, rgba[insideOff + 0]);

        byte[] png = DevPngEncoder.EncodeRgba(rgba, w, h);
        Assert.True(png.Length > 40);
        // PNG magic header: 89 50 4E 47 0D 0A 1A 0A
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png.Take(8).ToArray());
        string ascii = Encoding.ASCII.GetString(png);
        Assert.Contains("IHDR", ascii);
        Assert.Contains("IDAT", ascii);
        Assert.Contains("IEND", ascii);
    }

    [Fact]
    public async Task LoopbackHttpListener_EnforcesAuthHostAndEtag()
    {
        if (!HttpListener.IsSupported) return;
        int port = GetFreeLoopbackPort();
        string token = DevApiSessionInfo.GenerateToken();
        using var hl = new HttpListener();
        hl.Prefixes.Add($"http://127.0.0.1:{port}/");
        hl.Start();

        using var cts = new CancellationTokenSource();
        Task serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await hl.GetContextAsync(); }
                catch { break; }

                if (!DevApiRouter.IsLoopbackRemote(ctx.Request.RemoteEndPoint?.Address)
                    || !DevApiRouter.ValidateHostHeader(ctx.Request.Headers["Host"], port))
                {
                    ctx.Response.StatusCode = 403;
                    ctx.Response.Close();
                    continue;
                }

                DevApiRouteMatch m = DevApiRouter.Match(ctx.Request.HttpMethod, ctx.Request.RawUrl ?? "/");
                if (!DevApiRouter.ValidateBearerToken(ctx.Request.Headers["Authorization"], null, token, false))
                {
                    ctx.Response.StatusCode = 401;
                    ctx.Response.Close();
                    continue;
                }

                if (m.Route == DevApiRouteId.MethodNotAllowed)
                {
                    ctx.Response.StatusCode = 405;
                    ctx.Response.Headers["Allow"] = string.Join(", ", m.AllowedMethods!);
                    ctx.Response.Close();
                    continue;
                }

                string body = "{\"ok\":true,\"frame_seq\":42}";
                string etag = DevApiRouter.ComputeJsonEtag(body, maskVolatileFrameFields: true);
                if (DevApiRouter.ETagMatches(ctx.Request.Headers["If-None-Match"], etag))
                {
                    ctx.Response.StatusCode = 304;
                    ctx.Response.Headers["ETag"] = etag;
                    ctx.Response.Close();
                    continue;
                }

                byte[] bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.Headers["ETag"] = etag;
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.OutputStream.Close();
            }
        });

        try
        {
            using var http = new HttpClient();
            string url = $"http://127.0.0.1:{port}/v1/meta";

            using (var unauth = await http.GetAsync(url))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
            }

            var req1 = new HttpRequestMessage(HttpMethod.Get, url);
            req1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            string etag;
            using (var r1 = await http.SendAsync(req1))
            {
                Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
                etag = r1.Headers.ETag!.ToString();
            }

            var req2 = new HttpRequestMessage(HttpMethod.Get, url);
            req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req2.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using (var r2 = await http.SendAsync(req2))
            {
                Assert.Equal(HttpStatusCode.NotModified, r2.StatusCode);
            }

            var reqMethod = new HttpRequestMessage(HttpMethod.Delete, $"http://127.0.0.1:{port}/v1/config");
            reqMethod.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using (var r3 = await http.SendAsync(reqMethod))
            {
                Assert.Equal(HttpStatusCode.MethodNotAllowed, r3.StatusCode);
            }
        }
        finally
        {
            cts.Cancel();
            hl.Stop();
            await serverTask;
        }
    }
}
