#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotTheSpire.DevApi;

public sealed class DevScenarioDescriptor
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("description")] public string Description { get; init; } = "";
    [JsonPropertyName("requires_in_run")] public bool RequiresInRun { get; init; }
    [JsonPropertyName("requires_combat")] public bool RequiresCombat { get; init; }
    [JsonPropertyName("auto_launches_run")] public bool AutoLaunchesRun { get; init; }
    [JsonPropertyName("accepts_params")] public IReadOnlyList<string> AcceptsParams { get; init; } = Array.Empty<string>();
}

public sealed class DevScenarioLoadRequest
{
    [JsonPropertyName("scenario")] public string Scenario { get; init; } = "";
    [JsonPropertyName("seed")] public string? Seed { get; init; }
    [JsonPropertyName("party_size")] public int? PartySize { get; init; }
    [JsonPropertyName("character")] public string? Character { get; init; }
    [JsonPropertyName("dread")] public bool? Dread { get; init; }
    [JsonPropertyName("enemy_hp")] public int? EnemyHp { get; init; }
    [JsonPropertyName("player_hp")] public int? PlayerHp { get; init; }
    [JsonPropertyName("gold")] public int? Gold { get; init; }
    [JsonPropertyName("open_shop")] public bool? OpenShop { get; init; }
    [JsonPropertyName("force_abandon")] public bool? ForceAbandon { get; init; }
    [JsonPropertyName("timeout_ms")] public int TimeoutMs { get; init; } = 20_000;
}

public sealed class DevScenarioParseResult
{
    public bool Ok { get; init; }
    public int HttpStatus { get; init; } = 200;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public DevScenarioLoadRequest? Request { get; init; }
}

public sealed class DevMutateRequest
{
    [JsonPropertyName("enemy_hp")] public int? EnemyHp { get; init; }
    [JsonPropertyName("player_hp")] public int? PlayerHp { get; init; }
    [JsonPropertyName("player_block")] public int? PlayerBlock { get; init; }
    [JsonPropertyName("gold")] public int? Gold { get; init; }
    [JsonPropertyName("energy")] public int? Energy { get; init; }
    [JsonPropertyName("seat")] public int? Seat { get; init; }
    [JsonPropertyName("target_enemy_index")] public int? TargetEnemyIndex { get; init; }
}

public sealed class DevMutateParseResult
{
    public bool Ok { get; init; }
    public int HttpStatus { get; init; } = 200;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public DevMutateRequest? Request { get; init; }
}

/// <summary>
/// Pure-C# catalog and strict request validation for Dev API scenario jumps
/// (<c>GET /v1/debug/scenarios</c>, <c>POST /v1/debug/load-scenario</c>) and atomic state
/// mutation (<c>POST /v1/debug/mutate</c>). Zero Godot/STS2 runtime dependencies.
/// </summary>
public static class DevScenarioCatalog
{
    public const string Combat1HpEnemy = "combat_1hp_enemy";
    public const string Boss1Hp = "boss_1hp";
    public const string LootScreen = "loot_screen";
    public const string CampfireInjuredAlly = "campfire_injured_ally";
    public const string ShopRich = "shop_rich";
    public const string CombatNoopDefend = "combat_noop_defend";
    public const string ToggleTutorMidScreen = "toggle_tutor_mid_screen";

    public static readonly IReadOnlyList<DevScenarioDescriptor> All = new[]
    {
        new DevScenarioDescriptor
        {
            Id = Combat1HpEnemy,
            Title = "1-HP Combat Enemy",
            Description = "Sets all living combat enemies to 1 HP (or enemy_hp) so a single strike finishes combat and transitions to the Loot Screen.",
            RequiresInRun = false,
            RequiresCombat = false,
            AutoLaunchesRun = true,
            AcceptsParams = new[] { "seed", "party_size", "character", "dread", "enemy_hp", "player_hp", "gold", "force_abandon", "timeout_ms" },
        },
        new DevScenarioDescriptor
        {
            Id = Boss1Hp,
            Title = "1-HP Final Boss",
            Description = "Jumps into a final-act Boss encounter (or adjusts the active boss combat) with boss HP set to 1 (or enemy_hp) so 1 hit triggers Victory -> End-Game Recap / Film Room.",
            RequiresInRun = false,
            RequiresCombat = false,
            AutoLaunchesRun = true,
            AcceptsParams = new[] { "seed", "party_size", "character", "dread", "enemy_hp", "player_hp", "gold", "force_abandon", "timeout_ms" },
        },
        new DevScenarioDescriptor
        {
            Id = LootScreen,
            Title = "Post-Combat Loot Screen",
            Description = "Opens a live NRewardsScreen with Gold + Potion + Relic + Card Reward ready for Tutor badge and looting verification.",
            RequiresInRun = false,
            RequiresCombat = false,
            AutoLaunchesRun = true,
            AcceptsParams = new[] { "seed", "party_size", "character", "dread", "gold", "force_abandon", "timeout_ms" },
        },
        new DevScenarioDescriptor
        {
            Id = CampfireInjuredAlly,
            Title = "Campfire With Injured Ally",
            Description = "Enters a RestSiteRoom and sets a teammate's HP low (default 12; or local player in 1P solo) to test Co-op Mend vs Smith Tutor parity.",
            RequiresInRun = false,
            RequiresCombat = false,
            AutoLaunchesRun = true,
            AcceptsParams = new[] { "seed", "party_size", "character", "dread", "player_hp", "force_abandon", "timeout_ms" },
        },
        new DevScenarioDescriptor
        {
            Id = ShopRich,
            Title = "Rich Merchant Room",
            Description = "Enters a MerchantRoom and grants 500 gold (or gold) to test closed-shop -> open-shop Tutor box re-anchoring and purchases.",
            RequiresInRun = false,
            RequiresCombat = false,
            AutoLaunchesRun = true,
            AcceptsParams = new[] { "seed", "party_size", "character", "dread", "gold", "open_shop", "force_abandon", "timeout_ms" },
        },
        new DevScenarioDescriptor
        {
            Id = CombatNoopDefend,
            Title = "Combat No-Op Defend Grace",
            Description = "Enters combat if needed, grants player Block >= incoming enemy attack damage, guarantees >=1 energy, and ensures a Defend card is in hand to test Golf No-Op Defend End-Turn grace.",
            RequiresInRun = false,
            RequiresCombat = false,
            AutoLaunchesRun = true,
            AcceptsParams = new[] { "seed", "party_size", "character", "dread", "enemy_hp", "player_hp", "force_abandon", "timeout_ms" },
        },
        new DevScenarioDescriptor
        {
            Id = ToggleTutorMidScreen,
            Title = "Toggle Tutor Mid-Screen",
            Description = "Captures active screen badge count, toggles Live Tutor OFF -> ON in place without leaving the current screen (Rewards/CardReward/Relic/Shop/Campfire/Combat), and reports refresh counts.",
            RequiresInRun = true,
            RequiresCombat = false,
            AutoLaunchesRun = false,
            AcceptsParams = new[] { "timeout_ms" },
        },
    };

    public static readonly string[] Ids = All.Select(d => d.Id).ToArray();

    private static readonly Dictionary<string, DevScenarioDescriptor> ById =
        All.ToDictionary(d => d.Id, d => d, StringComparer.OrdinalIgnoreCase);

    public static DevScenarioDescriptor? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return ById.TryGetValue(id.Trim(), out DevScenarioDescriptor? d) ? d : null;
    }
}

public static class DevScenarioSpec
{
    public const int DefaultInjuredHp = 12;
    public const int DefaultRichGold = 500;
    public const int DefaultEnemyHp = 1;
    public const int DefaultMinNoopBlock = 20;

    private static readonly HashSet<string> ValidCharacters = new HashSet<string>(
        DevApiOpenApi.Characters,
        StringComparer.OrdinalIgnoreCase);

    public static DevScenarioParseResult ParseLoadRequest(string? bodyJson)
    {
        if (string.IsNullOrWhiteSpace(bodyJson))
        {
            return BadLoad(400, DevApiErrorCodes.InvalidArgument, "Request body must be a JSON object containing 'scenario'.");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(bodyJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return BadLoad(400, DevApiErrorCodes.InvalidArgument, "Request body must be a JSON object.");
            }

            if (!root.TryGetProperty("scenario", out JsonElement scEl) || scEl.ValueKind != JsonValueKind.String)
            {
                return BadLoad(400, DevApiErrorCodes.InvalidArgument, "Field 'scenario' is required and must be a string.");
            }
            string rawScenario = (scEl.GetString() ?? "").Trim();
            DevScenarioDescriptor? desc = DevScenarioCatalog.Find(rawScenario);
            if (desc == null)
            {
                return BadLoad(
                    400,
                    DevApiErrorCodes.InvalidArgument,
                    $"Unknown scenario '{rawScenario}'. Known scenarios: {string.Join(", ", DevScenarioCatalog.Ids)}.");
            }

            string? seed = null;
            if (root.TryGetProperty("seed", out JsonElement seedEl) && seedEl.ValueKind != JsonValueKind.Null)
            {
                if (seedEl.ValueKind != JsonValueKind.String)
                    return BadLoad(400, DevApiErrorCodes.ValidationFailed, "Field 'seed' must be a string.");
                string s = (seedEl.GetString() ?? "").Trim();
                seed = s.Length > 0 ? s : null;
            }

            int? partySize = null;
            if (TryReadBoundedInt(root, "party_size", 1, 4, out int? ps, out string? psErr))
                partySize = ps;
            else
                return BadLoad(400, DevApiErrorCodes.ValidationFailed, psErr!);

            string? character = null;
            if (root.TryGetProperty("character", out JsonElement chEl) && chEl.ValueKind != JsonValueKind.Null)
            {
                if (chEl.ValueKind != JsonValueKind.String)
                    return BadLoad(400, DevApiErrorCodes.ValidationFailed, "Field 'character' must be a string.");
                string ch = (chEl.GetString() ?? "").Trim().ToUpperInvariant();
                if (!ValidCharacters.Contains(ch))
                    return BadLoad(400, DevApiErrorCodes.ValidationFailed, $"Invalid character '{ch}'. Valid: {string.Join(", ", DevApiOpenApi.Characters)}.");
                character = ch;
            }

            bool? dread = null;
            if (root.TryGetProperty("dread", out JsonElement dEl) && dEl.ValueKind != JsonValueKind.Null)
            {
                if (dEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return BadLoad(400, DevApiErrorCodes.ValidationFailed, "Field 'dread' must be a boolean.");
                dread = dEl.GetBoolean();
            }

            int? enemyHp = null;
            if (TryReadBoundedInt(root, "enemy_hp", 1, 99999, out int? eh, out string? ehErr))
                enemyHp = eh;
            else
                return BadLoad(400, DevApiErrorCodes.ValidationFailed, ehErr!);

            int? playerHp = null;
            if (TryReadBoundedInt(root, "player_hp", 1, 9999, out int? ph, out string? phErr))
                playerHp = ph;
            else
                return BadLoad(400, DevApiErrorCodes.ValidationFailed, phErr!);

            int? gold = null;
            if (TryReadBoundedInt(root, "gold", 0, 999999, out int? g, out string? gErr))
                gold = g;
            else
                return BadLoad(400, DevApiErrorCodes.ValidationFailed, gErr!);

            bool? openShop = null;
            if (root.TryGetProperty("open_shop", out JsonElement osEl) && osEl.ValueKind != JsonValueKind.Null)
            {
                if (osEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return BadLoad(400, DevApiErrorCodes.ValidationFailed, "Field 'open_shop' must be a boolean.");
                openShop = osEl.GetBoolean();
            }

            bool? forceAbandon = null;
            if (root.TryGetProperty("force_abandon", out JsonElement faEl) && faEl.ValueKind != JsonValueKind.Null)
            {
                if (faEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return BadLoad(400, DevApiErrorCodes.ValidationFailed, "Field 'force_abandon' must be a boolean.");
                forceAbandon = faEl.GetBoolean();
            }

            int timeoutMs = 20_000;
            if (TryReadBoundedInt(root, "timeout_ms", 1000, 60_000, out int? tm, out string? tmErr))
            {
                if (tm.HasValue) timeoutMs = tm.Value;
            }
            else
            {
                return BadLoad(400, DevApiErrorCodes.ValidationFailed, tmErr!);
            }

            return new DevScenarioParseResult
            {
                Ok = true,
                Request = new DevScenarioLoadRequest
                {
                    Scenario = desc.Id,
                    Seed = seed,
                    PartySize = partySize,
                    Character = character,
                    Dread = dread,
                    EnemyHp = enemyHp,
                    PlayerHp = playerHp,
                    Gold = gold,
                    OpenShop = openShop,
                    ForceAbandon = forceAbandon,
                    TimeoutMs = timeoutMs,
                },
            };
        }
        catch (JsonException ex)
        {
            return BadLoad(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
        }
    }

    public static DevMutateParseResult ParseMutateRequest(string? bodyJson)
    {
        if (string.IsNullOrWhiteSpace(bodyJson))
        {
            return BadMutate(400, DevApiErrorCodes.InvalidArgument, "Request body must be a JSON object with at least one mutation field.");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(bodyJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return BadMutate(400, DevApiErrorCodes.InvalidArgument, "Request body must be a JSON object.");
            }

            if (!TryReadBoundedInt(root, "enemy_hp", 0, 99999, out int? enemyHp, out string? ehErr))
                return BadMutate(400, DevApiErrorCodes.ValidationFailed, ehErr!);
            if (!TryReadBoundedInt(root, "player_hp", 1, 9999, out int? playerHp, out string? phErr))
                return BadMutate(400, DevApiErrorCodes.ValidationFailed, phErr!);
            if (!TryReadBoundedInt(root, "player_block", 0, 9999, out int? playerBlock, out string? pbErr))
                return BadMutate(400, DevApiErrorCodes.ValidationFailed, pbErr!);
            if (!TryReadBoundedInt(root, "gold", 0, 999999, out int? gold, out string? gErr))
                return BadMutate(400, DevApiErrorCodes.ValidationFailed, gErr!);
            if (!TryReadBoundedInt(root, "energy", 0, 99, out int? energy, out string? eErr))
                return BadMutate(400, DevApiErrorCodes.ValidationFailed, eErr!);
            if (!TryReadBoundedInt(root, "seat", 0, 7, out int? seat, out string? sErr))
                return BadMutate(400, DevApiErrorCodes.ValidationFailed, sErr!);
            if (!TryReadBoundedInt(root, "target_enemy_index", 0, 31, out int? targetEnemyIdx, out string? teErr))
                return BadMutate(400, DevApiErrorCodes.ValidationFailed, teErr!);

            bool anyMutation = enemyHp.HasValue
                || playerHp.HasValue
                || playerBlock.HasValue
                || gold.HasValue
                || energy.HasValue;
            if (!anyMutation)
            {
                return BadMutate(
                    400,
                    DevApiErrorCodes.InvalidArgument,
                    "Specify at least one mutation field: enemy_hp, player_hp, player_block, gold, or energy.");
            }

            return new DevMutateParseResult
            {
                Ok = true,
                Request = new DevMutateRequest
                {
                    EnemyHp = enemyHp,
                    PlayerHp = playerHp,
                    PlayerBlock = playerBlock,
                    Gold = gold,
                    Energy = energy,
                    Seat = seat,
                    TargetEnemyIndex = targetEnemyIdx,
                },
            };
        }
        catch (JsonException ex)
        {
            return BadMutate(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
        }
    }

    private static bool TryReadBoundedInt(
        JsonElement root,
        string propName,
        int min,
        int max,
        out int? value,
        out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(propName, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int parsed))
        {
            error = $"Field '{propName}' must be an integer in [{min}, {max}].";
            return false;
        }
        if (parsed < min || parsed > max)
        {
            error = $"Field '{propName}'={parsed} out of range [{min}, {max}].";
            return false;
        }
        value = parsed;
        return true;
    }

    private static DevScenarioParseResult BadLoad(int status, string code, string msg) =>
        new DevScenarioParseResult { Ok = false, HttpStatus = status, ErrorCode = code, ErrorMessage = msg };

    private static DevMutateParseResult BadMutate(int status, string code, string msg) =>
        new DevMutateParseResult { Ok = false, HttpStatus = status, ErrorCode = code, ErrorMessage = msg };
}
#endif
