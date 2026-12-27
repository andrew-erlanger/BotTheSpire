using System;
using System.IO;
using System.Linq;
using BotTheSpire.DevApi;
using Xunit;

namespace BotTheSpire.Tests;

public class DevStageSpecTests
{
    [Fact]
    public void Parse_AcceptsFullComposableRequestWithDictAllyHp()
    {
        const string json = """
        {
          "timeout_ms": 25000,
          "config": { "tutor_play_mode": "Golf", "golf_mulligan_on_blunder": true },
          "room_jump": { "room": "shop", "act_index": 1, "open_shop": true },
          "party_patch": {
            "gold": 500,
            "player_hp": 50,
            "player_max_hp": 80,
            "ally_hp": { "1": 15, "2": 22 },
            "ally_hp_pct": 0.30,
            "add_potions": ["gamblers_brew"],
            "add_relics": ["burning_blood"]
          },
          "combat_patch": {
            "player_hp": 60,
            "player_max_hp": 80,
            "player_block": 20,
            "clear_block": false,
            "player_energy": 3,
            "ally_hp": [null, 18, 19],
            "enemy_hp": 40,
            "enemy_hp_by_index": { "0": 1 },
            "enemy_intent_damage": 0,
            "clear_hand": true,
            "add_hand_cards": ["defend_ironclad"]
          }
        }
        """;

        DevStageParseResult res = DevStageSpec.Parse(json);
        Assert.True(res.Ok, res.ErrorMessage);
        Assert.NotNull(res.Request);
        Assert.Equal(25_000, res.Request!.TimeoutMs);
        Assert.NotNull(res.Request.ConfigJson);
        Assert.Equal("shop", res.Request.RoomJump!.Room);
        Assert.Equal(1, res.Request.RoomJump.ActIndex);
        Assert.True(res.Request.RoomJump.OpenShop);
        Assert.Equal(500, res.Request.PartyPatch!.Gold);
        Assert.Equal(15, res.Request.PartyPatch.AllyHp![1]);
        Assert.Equal(22, res.Request.PartyPatch.AllyHp[2]);
        Assert.Equal(0.30f, res.Request.PartyPatch.AllyHpPct!.Value, 3);
        Assert.Equal(new[] { "GAMBLERS_BREW" }, res.Request.PartyPatch.AddPotions);
        Assert.Equal(new[] { "BURNING_BLOOD" }, res.Request.PartyPatch.AddRelics);
        Assert.Equal(18, res.Request.CombatPatch!.AllyHp![1]);
        Assert.Equal(19, res.Request.CombatPatch.AllyHp[2]);
        Assert.Equal(1, res.Request.CombatPatch.EnemyHpByIndex![0]);
        Assert.Equal(0, res.Request.CombatPatch.EnemyIntentDamage);
        Assert.True(res.Request.CombatPatch.ClearHand);
        Assert.Equal(new[] { "DEFEND_IRONCLAD" }, res.Request.CombatPatch.AddHandCards);
    }

    [Fact]
    public void Parse_SupportsClearHandAloneAndRejectsFalseOnlyCombatPatch()
    {
        DevStageParseResult ok = DevStageSpec.Parse("""{ "combat_patch": { "clear_hand": true } }""");
        Assert.True(ok.Ok, ok.ErrorMessage);
        Assert.True(ok.Request!.CombatPatch!.ClearHand);

        DevStageParseResult falseOnly = DevStageSpec.Parse("""{ "combat_patch": { "clear_hand": false } }""");
        Assert.False(falseOnly.Ok);
        Assert.Equal(400, falseOnly.HttpStatus);

        DevStageParseResult badType = DevStageSpec.Parse("""{ "combat_patch": { "clear_hand": "yes" } }""");
        Assert.False(badType.Ok);
        Assert.Equal(400, badType.HttpStatus);
    }

    [Fact]
    public void Parse_SupportsConfigOnlyAndRoomJumpNormalization()
    {
        DevStageParseResult cfgOnly = DevStageSpec.Parse("""{ "config": { "tutor_what_if_mode": true } }""");
        Assert.True(cfgOnly.Ok);
        Assert.NotNull(cfgOnly.Request!.ConfigJson);
        Assert.Null(cfgOnly.Request.RoomJump);

        DevStageParseResult jump = DevStageSpec.Parse("""{ "room_jump": { "room": "EVENT", "event_id": "neow" } }""");
        Assert.True(jump.Ok);
        Assert.Equal("event", jump.Request!.RoomJump!.Room);
        Assert.Equal("NEOW", jump.Request.RoomJump.EventId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{ "config": {} }""")]
    [InlineData("""{ "room_jump": { "room": "casino" } }""")]
    [InlineData("""{ "room_jump": {} }""")]
    [InlineData("""{ "party_patch": {} }""")]
    [InlineData("""{ "combat_patch": {} }""")]
    [InlineData("""{ "party_patch": { "ally_hp_pct": 0.01 } }""")]
    [InlineData("""{ "party_patch": { "ally_hp_pct": 1.5 } }""")]
    [InlineData("""{ "party_patch": { "ally_hp": { "9": 10 } } }""")]
    [InlineData("""{ "party_patch": { "ally_hp": [null, 0] } }""")]
    [InlineData("""{ "party_patch": { "add_potions": [""] } }""")]
    [InlineData("""{ "combat_patch": { "enemy_hp_by_index": { "-1": 5 } } }""")]
    [InlineData("""{ "combat_patch": { "enemy_intent_damage": -1 } }""")]
    [InlineData("""{ "timeout_ms": 100 }""")]
    public void Parse_RejectsInvalidRequests(string json)
    {
        DevStageParseResult res = DevStageSpec.Parse(json);
        Assert.False(res.Ok);
        Assert.Equal(400, res.HttpStatus);
        Assert.False(string.IsNullOrWhiteSpace(res.ErrorMessage));
    }

    [Fact]
    public void DevStageFiles_AreStrictlyWorkshopExcluded()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "mod", "BotTheSpire", "src", "DevApi", "DevStageSpec.Pure.cs")))
            {
                repoRoot = dir.FullName;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(repoRoot);
        foreach (string rel in new[]
        {
            Path.Combine("mod", "BotTheSpire", "src", "DevApi", "DevStageSpec.Pure.cs"),
            Path.Combine("mod", "BotTheSpire", "src", "DevApi", "DevStageController.cs"),
        })
        {
            string[] lines = File.ReadAllLines(Path.Combine(repoRoot!, rel));
            Assert.Equal("#if !WORKSHOP_BUILD", lines.First(l => !string.IsNullOrWhiteSpace(l)).Trim());
            Assert.Equal("#endif", lines.Last(l => !string.IsNullOrWhiteSpace(l)).Trim());
        }
    }
}
