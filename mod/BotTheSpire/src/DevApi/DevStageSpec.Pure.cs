#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace BotTheSpire.DevApi;

public sealed class DevStageRoomJump
{
    public string Room { get; init; } = "";
    public int? ActIndex { get; init; }
    public string? EventId { get; init; }
    public string? EncounterId { get; init; }
    public bool? OpenShop { get; init; }
}

public sealed class DevStagePartyPatch
{
    public int? ActIndex { get; init; }
    public int? Gold { get; init; }
    public int? PlayerHp { get; init; }
    public int? PlayerMaxHp { get; init; }
    public Dictionary<int, int>? AllyHp { get; init; }
    public float? AllyHpPct { get; init; }
    public List<string>? AddPotions { get; init; }
    public List<string>? AddRelics { get; init; }

    public bool HasAnyChange =>
        ActIndex.HasValue
        || Gold.HasValue
        || PlayerHp.HasValue
        || PlayerMaxHp.HasValue
        || (AllyHp != null && AllyHp.Count > 0)
        || AllyHpPct.HasValue
        || (AddPotions != null && AddPotions.Count > 0)
        || (AddRelics != null && AddRelics.Count > 0);
}

public sealed class DevStageCombatPatch
{
    public int? PlayerHp { get; init; }
    public int? PlayerMaxHp { get; init; }
    public int? PlayerBlock { get; init; }
    public bool? ClearBlock { get; init; }
    public int? PlayerEnergy { get; init; }
    public Dictionary<int, int>? AllyHp { get; init; }
    public int? EnemyHp { get; init; }
    public Dictionary<int, int>? EnemyHpByIndex { get; init; }
    public int? EnemyIntentDamage { get; init; }
    public bool? ClearHand { get; init; }
    public List<string>? AddHandCards { get; init; }

    public bool HasAnyChange =>
        PlayerHp.HasValue
        || PlayerMaxHp.HasValue
        || PlayerBlock.HasValue
        || ClearBlock == true
        || PlayerEnergy.HasValue
        || (AllyHp != null && AllyHp.Count > 0)
        || EnemyHp.HasValue
        || (EnemyHpByIndex != null && EnemyHpByIndex.Count > 0)
        || EnemyIntentDamage.HasValue
        || ClearHand == true
        || (AddHandCards != null && AddHandCards.Count > 0);
}

public sealed class DevStageRequest
{
    public int TimeoutMs { get; init; } = 20_000;
    public string? ConfigJson { get; init; }
    public DevStageRoomJump? RoomJump { get; init; }
    public DevStagePartyPatch? PartyPatch { get; init; }
    public DevStageCombatPatch? CombatPatch { get; init; }
}

public sealed class DevStageParseResult
{
    public bool Ok { get; init; }
    public int HttpStatus { get; init; } = 200;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public DevStageRequest? Request { get; init; }
}

/// <summary>
/// Pure-C# strict parser and validator for <c>POST /v1/dev/stage</c> composable live-game
/// test staging requests. Zero Godot/STS2 runtime dependencies; linked into <c>BotTheSpire.Tests</c>.
/// </summary>
public static class DevStageSpec
{
    public static readonly string[] ValidRooms =
    {
        "rest", "shop", "treasure", "event", "monster", "elite", "boss",
    };

    private static readonly HashSet<string> ValidRoomSet = new HashSet<string>(ValidRooms, StringComparer.OrdinalIgnoreCase);

    public static DevStageParseResult Parse(string? bodyJson)
    {
        if (string.IsNullOrWhiteSpace(bodyJson))
        {
            return Bad(400, DevApiErrorCodes.InvalidArgument, "Request body must be a JSON object specifying at least one stage operation.");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(bodyJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Bad(400, DevApiErrorCodes.InvalidArgument, "Request body must be a JSON object.");
            }

            if (!TryReadBoundedInt(root, "timeout_ms", 1000, 60_000, out int? timeoutRaw, out string? tmErr))
                return Bad(400, DevApiErrorCodes.ValidationFailed, tmErr!);
            int timeoutMs = timeoutRaw ?? 20_000;

            string? configJson = null;
            if (root.TryGetProperty("config", out JsonElement cfgEl) && cfgEl.ValueKind != JsonValueKind.Null)
            {
                if (cfgEl.ValueKind != JsonValueKind.Object)
                    return Bad(400, DevApiErrorCodes.ValidationFailed, "Field 'config' must be a JSON object.");
                if (cfgEl.EnumerateObject().GetEnumerator().MoveNext())
                    configJson = cfgEl.GetRawText();
            }

            DevStageRoomJump? roomJump = null;
            if (root.TryGetProperty("room_jump", out JsonElement rjEl) && rjEl.ValueKind != JsonValueKind.Null)
            {
                if (!TryParseRoomJump(rjEl, out roomJump, out string? rjErr))
                    return Bad(400, DevApiErrorCodes.ValidationFailed, rjErr!);
            }

            DevStagePartyPatch? partyPatch = null;
            if (root.TryGetProperty("party_patch", out JsonElement ppEl) && ppEl.ValueKind != JsonValueKind.Null)
            {
                if (!TryParsePartyPatch(ppEl, out partyPatch, out string? ppErr))
                    return Bad(400, DevApiErrorCodes.ValidationFailed, ppErr!);
            }

            DevStageCombatPatch? combatPatch = null;
            if (root.TryGetProperty("combat_patch", out JsonElement cpEl) && cpEl.ValueKind != JsonValueKind.Null)
            {
                if (!TryParseCombatPatch(cpEl, out combatPatch, out string? cpErr))
                    return Bad(400, DevApiErrorCodes.ValidationFailed, cpErr!);
            }

            if (configJson == null && roomJump == null && partyPatch == null && combatPatch == null)
            {
                return Bad(
                    400,
                    DevApiErrorCodes.InvalidArgument,
                    "Specify at least one non-empty stage operation: config, room_jump, party_patch, or combat_patch.");
            }

            return new DevStageParseResult
            {
                Ok = true,
                Request = new DevStageRequest
                {
                    TimeoutMs = timeoutMs,
                    ConfigJson = configJson,
                    RoomJump = roomJump,
                    PartyPatch = partyPatch,
                    CombatPatch = combatPatch,
                },
            };
        }
        catch (JsonException ex)
        {
            return Bad(400, DevApiErrorCodes.InvalidArgument, $"Invalid JSON: {ex.Message}");
        }
    }

    private static bool TryParseRoomJump(JsonElement obj, out DevStageRoomJump? result, out string? error)
    {
        result = null;
        error = null;
        if (obj.ValueKind != JsonValueKind.Object)
        {
            error = "Field 'room_jump' must be a JSON object.";
            return false;
        }
        if (!obj.TryGetProperty("room", out JsonElement roomEl) || roomEl.ValueKind != JsonValueKind.String)
        {
            error = "Field 'room_jump.room' is required and must be a string.";
            return false;
        }
        string room = (roomEl.GetString() ?? "").Trim().ToLowerInvariant();
        if (!ValidRoomSet.Contains(room))
        {
            error = $"Invalid room_jump.room '{room}'. Valid: {string.Join(", ", ValidRooms)}.";
            return false;
        }
        if (!TryReadBoundedInt(obj, "act_index", 0, 10, out int? actIndex, out error)) return false;
        if (!TryReadOptionalUpperString(obj, "event_id", out string? eventId, out error)) return false;
        if (!TryReadOptionalUpperString(obj, "encounter_id", out string? encounterId, out error)) return false;
        if (!TryReadOptionalBool(obj, "open_shop", out bool? openShop, out error)) return false;

        result = new DevStageRoomJump
        {
            Room = room,
            ActIndex = actIndex,
            EventId = eventId,
            EncounterId = encounterId,
            OpenShop = openShop,
        };
        return true;
    }

    private static bool TryParsePartyPatch(JsonElement obj, out DevStagePartyPatch? result, out string? error)
    {
        result = null;
        error = null;
        if (obj.ValueKind != JsonValueKind.Object)
        {
            error = "Field 'party_patch' must be a JSON object.";
            return false;
        }
        if (!TryReadBoundedInt(obj, "act_index", 0, 10, out int? actIndex, out error)) return false;
        if (!TryReadBoundedInt(obj, "gold", 0, 999_999, out int? gold, out error)) return false;
        if (!TryReadBoundedInt(obj, "player_hp", 1, 9999, out int? playerHp, out error)) return false;
        if (!TryReadBoundedInt(obj, "player_max_hp", 1, 9999, out int? playerMaxHp, out error)) return false;
        if (!TryReadAllyHp(obj, "party_patch.ally_hp", out Dictionary<int, int>? allyHp, out error)) return false;
        if (!TryReadBoundedFloat(obj, "ally_hp_pct", 0.05f, 1.0f, out float? allyHpPct, out error)) return false;
        if (!TryReadStringList(obj, "add_potions", out List<string>? addPotions, out error)) return false;
        if (!TryReadStringList(obj, "add_relics", out List<string>? addRelics, out error)) return false;

        var parsed = new DevStagePartyPatch
        {
            ActIndex = actIndex,
            Gold = gold,
            PlayerHp = playerHp,
            PlayerMaxHp = playerMaxHp,
            AllyHp = allyHp,
            AllyHpPct = allyHpPct,
            AddPotions = addPotions,
            AddRelics = addRelics,
        };
        if (!parsed.HasAnyChange)
        {
            error = "Field 'party_patch' must include at least one mutation field.";
            return false;
        }
        result = parsed;
        return true;
    }

    private static bool TryParseCombatPatch(JsonElement obj, out DevStageCombatPatch? result, out string? error)
    {
        result = null;
        error = null;
        if (obj.ValueKind != JsonValueKind.Object)
        {
            error = "Field 'combat_patch' must be a JSON object.";
            return false;
        }
        if (!TryReadBoundedInt(obj, "player_hp", 1, 9999, out int? playerHp, out error)) return false;
        if (!TryReadBoundedInt(obj, "player_max_hp", 1, 9999, out int? playerMaxHp, out error)) return false;
        if (!TryReadBoundedInt(obj, "player_block", 0, 9999, out int? playerBlock, out error)) return false;
        if (!TryReadOptionalBool(obj, "clear_block", out bool? clearBlock, out error)) return false;
        if (!TryReadBoundedInt(obj, "player_energy", 0, 99, out int? playerEnergy, out error)) return false;
        if (!TryReadAllyHp(obj, "combat_patch.ally_hp", out Dictionary<int, int>? allyHp, out error)) return false;
        if (!TryReadBoundedInt(obj, "enemy_hp", 0, 99_999, out int? enemyHp, out error)) return false;
        if (!TryReadIntMap(obj, "enemy_hp_by_index", 0, 31, 0, 99_999, out Dictionary<int, int>? enemyHpByIndex, out error)) return false;
        if (!TryReadBoundedInt(obj, "enemy_intent_damage", 0, 999, out int? enemyIntentDamage, out error)) return false;
        if (!TryReadOptionalBool(obj, "clear_hand", out bool? clearHand, out error)) return false;
        if (!TryReadStringList(obj, "add_hand_cards", out List<string>? addHandCards, out error)) return false;

        var parsed = new DevStageCombatPatch
        {
            PlayerHp = playerHp,
            PlayerMaxHp = playerMaxHp,
            PlayerBlock = playerBlock,
            ClearBlock = clearBlock,
            PlayerEnergy = playerEnergy,
            AllyHp = allyHp,
            EnemyHp = enemyHp,
            EnemyHpByIndex = enemyHpByIndex,
            EnemyIntentDamage = enemyIntentDamage,
            ClearHand = clearHand,
            AddHandCards = addHandCards,
        };
        if (!parsed.HasAnyChange)
        {
            error = "Field 'combat_patch' must include at least one mutation field.";
            return false;
        }
        result = parsed;
        return true;
    }

    private static bool TryReadAllyHp(JsonElement obj, string fieldLabel, out Dictionary<int, int>? map, out string? error)
    {
        map = null;
        error = null;
        if (!obj.TryGetProperty("ally_hp", out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            return true;

        if (el.ValueKind == JsonValueKind.Object)
        {
            return TryReadIntMapElement(el, fieldLabel, 0, 7, 1, 9999, out map, out error);
        }
        if (el.ValueKind == JsonValueKind.Array)
        {
            var dict = new Dictionary<int, int>();
            int seat = 0;
            foreach (JsonElement item in el.EnumerateArray())
            {
                if (seat > 7)
                {
                    error = $"Field '{fieldLabel}' array length exceeds max 8 seats.";
                    return false;
                }
                if (item.ValueKind != JsonValueKind.Null)
                {
                    if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int hp) || hp < 1 || hp > 9999)
                    {
                        error = $"Field '{fieldLabel}[{seat}]' must be null or an integer in [1, 9999].";
                        return false;
                    }
                    dict[seat] = hp;
                }
                seat++;
            }
            if (dict.Count > 0) map = dict;
            return true;
        }

        error = $"Field '{fieldLabel}' must be an object (seat->hp) or array ([null, 18, ...]).";
        return false;
    }

    private static bool TryReadIntMap(JsonElement obj, string propName, int minKey, int maxKey, int minVal, int maxVal, out Dictionary<int, int>? map, out string? error)
    {
        map = null;
        error = null;
        if (!obj.TryGetProperty(propName, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.Object)
        {
            error = $"Field '{propName}' must be a JSON object.";
            return false;
        }
        return TryReadIntMapElement(el, propName, minKey, maxKey, minVal, maxVal, out map, out error);
    }

    private static bool TryReadIntMapElement(JsonElement el, string label, int minKey, int maxKey, int minVal, int maxVal, out Dictionary<int, int>? map, out string? error)
    {
        map = null;
        error = null;
        var dict = new Dictionary<int, int>();
        foreach (JsonProperty p in el.EnumerateObject())
        {
            if (!int.TryParse(p.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) || k < minKey || k > maxKey)
            {
                error = $"Field '{label}' key '{p.Name}' must be an integer in [{minKey}, {maxKey}].";
                return false;
            }
            if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out int v) || v < minVal || v > maxVal)
            {
                error = $"Field '{label}[\"{p.Name}\"]' must be an integer in [{minVal}, {maxVal}].";
                return false;
            }
            dict[k] = v;
        }
        if (dict.Count > 0) map = dict;
        return true;
    }

    private static bool TryReadStringList(JsonElement obj, string propName, out List<string>? list, out string? error)
    {
        list = null;
        error = null;
        if (!obj.TryGetProperty(propName, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.Array)
        {
            error = $"Field '{propName}' must be a JSON array of non-empty strings.";
            return false;
        }
        var items = new List<string>();
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = $"Field '{propName}' entries must be strings.";
                return false;
            }
            string s = (item.GetString() ?? "").Trim().ToUpperInvariant();
            if (s.Length == 0)
            {
                error = $"Field '{propName}' entries must be non-empty.";
                return false;
            }
            items.Add(s);
        }
        if (items.Count > 0) list = items;
        return true;
    }

    private static bool TryReadOptionalUpperString(JsonElement obj, string propName, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(propName, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"Field '{propName}' must be a string.";
            return false;
        }
        string s = (el.GetString() ?? "").Trim().ToUpperInvariant();
        if (s.Length > 0) value = s;
        return true;
    }

    private static bool TryReadOptionalBool(JsonElement obj, string propName, out bool? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(propName, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"Field '{propName}' must be a boolean.";
            return false;
        }
        value = el.GetBoolean();
        return true;
    }

    private static bool TryReadBoundedInt(JsonElement obj, string propName, int min, int max, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(propName, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            return true;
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

    private static bool TryReadBoundedFloat(JsonElement obj, string propName, float min, float max, out float? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(propName, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out double raw) || !double.IsFinite(raw))
        {
            error = $"Field '{propName}' must be a finite number in [{min}, {max}].";
            return false;
        }
        if (raw < min - 1e-6 || raw > max + 1e-6)
        {
            error = $"Field '{propName}'={raw.ToString(CultureInfo.InvariantCulture)} out of range [{min}, {max}].";
            return false;
        }
        value = (float)Math.Clamp(raw, min, max);
        return true;
    }

    private static DevStageParseResult Bad(int status, string code, string msg) =>
        new DevStageParseResult { Ok = false, HttpStatus = status, ErrorCode = code, ErrorMessage = msg };
}
#endif
