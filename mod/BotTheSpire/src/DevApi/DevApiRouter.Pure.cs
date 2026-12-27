#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BotTheSpire.DevApi;

public enum DevApiRouteId
{
    NotFound = 0,
    MethodNotAllowed,
    RootIndex,
    OpenApi,
    Meta,
    Snapshot,
    Session,
    SessionLaunch,
    SessionSaveAndResume,
    SessionAbandon,
    ConfigGet,
    ConfigPatch,
    Run,
    Party,
    PartySeat,
    PartySeatPatch,
    PartyAfkPatch,
    Combat,
    Map,
    Screen,
    ActionsGet,
    ActionsExecute,
    Tutor,
    Shinigami,
    Telemetry,
    Net,
    UiWidgets,
    UiLayout,
    UiInvoke,
    UiHotkey,
    ViewportScreenshot,
    DebugTriggerScreen,
    DebugMapDoodle,
    DebugScenarios,
    DebugLoadScenario,
    DebugMutate,
    DevStage,
    DebugUiSnapshot,
    DebugTimeScale,
    DebugScreenshot,
    DebugBugReport,
    EventsSse,
    Wait,
}

public sealed class DevApiRouteMatch
{
    public DevApiRouteId Route { get; init; }
    public string NormalizedPath { get; init; } = "";
    public string Method { get; init; } = "GET";
    public int? SeatParam { get; init; }
    public string[]? AllowedMethods { get; init; }
}

/// <summary>
/// Pure-C# HTTP routing, Host/DNS-rebinding defense, Bearer authentication, ETag/If-Match
/// handling, and query parsing for the Dev Remote-Control HTTP API.
/// </summary>
public static class DevApiRouter
{
    public static bool IsLoopbackRemote(IPAddress? addr) =>
        addr != null && IPAddress.IsLoopback(addr);

    /// <summary>
    /// Rejects non-loopback Host headers (blocks browser DNS-rebinding attacks).
    /// Allows <c>127.0.0.1:&lt;port&gt;</c>, <c>localhost:&lt;port&gt;</c>, <c>[::1]:&lt;port&gt;</c>
    /// (and bare host when <paramref name="boundPort"/> == 80).
    /// </summary>
    public static bool ValidateHostHeader(string? hostHeader, int boundPort)
    {
        if (string.IsNullOrWhiteSpace(hostHeader)) return false;
        string trimmed = hostHeader.Trim();

        string hostPart;
        int? portPart = null;
        if (trimmed.StartsWith("[", StringComparison.Ordinal))
        {
            int close = trimmed.IndexOf(']');
            if (close < 0) return false;
            hostPart = trimmed.Substring(0, close + 1);
            if (close + 1 < trimmed.Length)
            {
                if (trimmed[close + 1] != ':') return false;
                if (!int.TryParse(trimmed.Substring(close + 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p))
                    return false;
                portPart = p;
            }
        }
        else
        {
            int colon = trimmed.IndexOf(':');
            if (colon >= 0)
            {
                if (trimmed.IndexOf(':', colon + 1) >= 0) return false; // malformed IPv4/host
                hostPart = trimmed.Substring(0, colon);
                if (!int.TryParse(trimmed.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p))
                    return false;
                portPart = p;
            }
            else
            {
                hostPart = trimmed;
            }
        }

        bool validHost = string.Equals(hostPart, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(hostPart, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostPart, "[::1]", StringComparison.Ordinal);
        if (!validHost) return false;

        if (portPart.HasValue)
        {
            return portPart.Value == boundPort;
        }
        return boundPort == 80;
    }

    public static bool ValidateBearerToken(string? authHeader, string? queryToken, string expectedToken, bool allowQueryToken)
    {
        if (string.IsNullOrEmpty(expectedToken)) return false;
        string? candidate = null;
        if (!string.IsNullOrWhiteSpace(authHeader))
        {
            string h = authHeader.Trim();
            const string prefix = "Bearer ";
            if (h.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                candidate = h.Substring(prefix.Length).Trim();
            }
        }
        if (string.IsNullOrEmpty(candidate) && allowQueryToken && !string.IsNullOrWhiteSpace(queryToken))
        {
            candidate = queryToken.Trim();
        }
        if (string.IsNullOrEmpty(candidate)) return false;

        byte[] a = Encoding.UTF8.GetBytes(candidate);
        byte[] b = Encoding.UTF8.GetBytes(expectedToken);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static DevApiRouteMatch Match(string method, string rawPath)
    {
        string m = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant();
        string path = string.IsNullOrWhiteSpace(rawPath) ? "/" : rawPath.Trim();
        int qIdx = path.IndexOf('?');
        if (qIdx >= 0) path = path.Substring(0, qIdx);
        if (path.Length > 1 && path.EndsWith("/", StringComparison.Ordinal) && !string.Equals(path, "/v1/", StringComparison.Ordinal))
        {
            path = path.TrimEnd('/');
        }
        if (string.Equals(path, "/v1", StringComparison.Ordinal))
        {
            path = "/v1/";
        }

        // Exact static routes
        switch (path)
        {
            case "/v1/":
                return MethodMatch(m, path, DevApiRouteId.RootIndex, "GET");
            case "/v1/openapi.json":
                return MethodMatch(m, path, DevApiRouteId.OpenApi, "GET");
            case "/v1/meta":
                return MethodMatch(m, path, DevApiRouteId.Meta, "GET");
            case "/v1/snapshot":
                return MethodMatch(m, path, DevApiRouteId.Snapshot, "GET");
            case "/v1/session":
                return MethodMatch(m, path, DevApiRouteId.Session, "GET");
            case "/v1/session/launch":
                return MethodMatch(m, path, DevApiRouteId.SessionLaunch, "POST");
            case "/v1/session/save-and-resume":
                return MethodMatch(m, path, DevApiRouteId.SessionSaveAndResume, "POST");
            case "/v1/session/abandon":
                return MethodMatch(m, path, DevApiRouteId.SessionAbandon, "POST");
            case "/v1/config":
                return m switch
                {
                    "GET" => new DevApiRouteMatch { Route = DevApiRouteId.ConfigGet, NormalizedPath = path, Method = m },
                    "PATCH" or "POST" => new DevApiRouteMatch { Route = DevApiRouteId.ConfigPatch, NormalizedPath = path, Method = m },
                    _ => MethodNotAllowed(m, path, "GET", "PATCH", "POST"),
                };
            case "/v1/run":
                return MethodMatch(m, path, DevApiRouteId.Run, "GET");
            case "/v1/party":
                return MethodMatch(m, path, DevApiRouteId.Party, "GET");
            case "/v1/party/afk":
                return MethodMatch(m, path, DevApiRouteId.PartyAfkPatch, "PATCH", "POST");
            case "/v1/combat":
                return MethodMatch(m, path, DevApiRouteId.Combat, "GET");
            case "/v1/map":
                return MethodMatch(m, path, DevApiRouteId.Map, "GET");
            case "/v1/screen":
                return MethodMatch(m, path, DevApiRouteId.Screen, "GET");
            case "/v1/actions":
                return m switch
                {
                    "GET" => new DevApiRouteMatch { Route = DevApiRouteId.ActionsGet, NormalizedPath = path, Method = m },
                    "POST" => new DevApiRouteMatch { Route = DevApiRouteId.ActionsExecute, NormalizedPath = path, Method = m },
                    _ => MethodNotAllowed(m, path, "GET", "POST"),
                };
            case "/v1/actions/execute":
                return MethodMatch(m, path, DevApiRouteId.ActionsExecute, "POST");
            case "/v1/tutor":
                return MethodMatch(m, path, DevApiRouteId.Tutor, "GET");
            case "/v1/shinigami":
                return MethodMatch(m, path, DevApiRouteId.Shinigami, "GET");
            case "/v1/telemetry":
                return MethodMatch(m, path, DevApiRouteId.Telemetry, "GET");
            case "/v1/net":
                return MethodMatch(m, path, DevApiRouteId.Net, "GET");
            case "/v1/ui/widgets":
                return MethodMatch(m, path, DevApiRouteId.UiWidgets, "GET");
            case "/v1/ui/layout":
                return MethodMatch(m, path, DevApiRouteId.UiLayout, "GET");
            case "/v1/ui/invoke":
                return MethodMatch(m, path, DevApiRouteId.UiInvoke, "POST");
            case "/v1/ui/hotkey":
                return MethodMatch(m, path, DevApiRouteId.UiHotkey, "POST");
            case "/v1/viewport/screenshot.png":
                return MethodMatch(m, path, DevApiRouteId.ViewportScreenshot, "GET");
            case "/v1/debug/trigger-screen":
                return MethodMatch(m, path, DevApiRouteId.DebugTriggerScreen, "POST");
            case "/v1/debug/map-doodle":
                return MethodMatch(m, path, DevApiRouteId.DebugMapDoodle, "POST");
            case "/v1/debug/scenarios":
                return MethodMatch(m, path, DevApiRouteId.DebugScenarios, "GET");
            case "/v1/debug/load-scenario":
                return MethodMatch(m, path, DevApiRouteId.DebugLoadScenario, "POST");
            case "/v1/debug/mutate":
                return MethodMatch(m, path, DevApiRouteId.DebugMutate, "POST");
            case "/v1/dev/stage":
                return MethodMatch(m, path, DevApiRouteId.DevStage, "POST");
            case "/v1/debug/ui-snapshot":
                return MethodMatch(m, path, DevApiRouteId.DebugUiSnapshot, "GET");
            case "/v1/debug/timescale":
                return MethodMatch(m, path, DevApiRouteId.DebugTimeScale, "POST");
            case "/v1/debug/screenshot":
                return MethodMatch(m, path, DevApiRouteId.DebugScreenshot, "POST");
            case "/v1/debug/bug-report":
                return MethodMatch(m, path, DevApiRouteId.DebugBugReport, "POST");
            case "/v1/events":
                return MethodMatch(m, path, DevApiRouteId.EventsSse, "GET");
            case "/v1/wait":
                return MethodMatch(m, path, DevApiRouteId.Wait, "POST");
        }

        const string seatPrefix = "/v1/party/seats/";
        if (path.StartsWith(seatPrefix, StringComparison.Ordinal))
        {
            string rest = path.Substring(seatPrefix.Length);
            if (int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seat) && seat >= 0 && seat < 8)
            {
                return m switch
                {
                    "GET" => new DevApiRouteMatch { Route = DevApiRouteId.PartySeat, NormalizedPath = path, Method = m, SeatParam = seat },
                    "PATCH" or "POST" => new DevApiRouteMatch { Route = DevApiRouteId.PartySeatPatch, NormalizedPath = path, Method = m, SeatParam = seat },
                    _ => MethodNotAllowed(m, path, "GET", "PATCH", "POST"),
                };
            }
        }

        return new DevApiRouteMatch { Route = DevApiRouteId.NotFound, NormalizedPath = path, Method = m };
    }

    private static DevApiRouteMatch MethodMatch(string method, string path, DevApiRouteId id, params string[] allowed)
    {
        for (int i = 0; i < allowed.Length; i++)
        {
            if (string.Equals(method, allowed[i], StringComparison.Ordinal))
            {
                return new DevApiRouteMatch { Route = id, NormalizedPath = path, Method = method };
            }
        }
        return MethodNotAllowed(method, path, allowed);
    }

    private static DevApiRouteMatch MethodNotAllowed(string method, string path, params string[] allowed) =>
        new DevApiRouteMatch { Route = DevApiRouteId.MethodNotAllowed, NormalizedPath = path, Method = method, AllowedMethods = allowed };

    public static bool ETagMatches(string? ifNoneMatchHeader, string currentEtag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatchHeader) || string.IsNullOrWhiteSpace(currentEtag)) return false;
        string raw = ifNoneMatchHeader.Trim();
        if (string.Equals(raw, "*", StringComparison.Ordinal)) return true;

        string normCurrent = StripWeakPrefix(currentEtag);
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(StripWeakPrefix(part), normCurrent, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IfMatchSatisfied(string? ifMatchHeader, string currentEtag)
    {
        if (string.IsNullOrWhiteSpace(ifMatchHeader)) return true;
        return ETagMatches(ifMatchHeader, currentEtag);
    }

    private static string StripWeakPrefix(string tag)
    {
        string t = tag.Trim();
        if (t.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            t = t.Substring(2).Trim();
        }
        return t;
    }

    public static Dictionary<string, string> ParseQuery(string? rawUrl)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawUrl)) return map;
        int q = rawUrl.IndexOf('?');
        if (q < 0 || q + 1 >= rawUrl.Length) return map;
        string qs = rawUrl.Substring(q + 1);
        foreach (string pair in qs.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0)
            {
                string k = Uri.UnescapeDataString(pair.Replace('+', ' '));
                map[k] = "";
            }
            else
            {
                string k = Uri.UnescapeDataString(pair.Substring(0, eq).Replace('+', ' '));
                string v = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                map[k] = v;
            }
        }
        return map;
    }

    public static bool ParseBoolQuery(IReadOnlyDictionary<string, string> q, string key, bool defaultValue = false)
    {
        if (!q.TryGetValue(key, out string? v) || string.IsNullOrWhiteSpace(v)) return defaultValue;
        string s = v.Trim();
        if (string.Equals(s, "1", StringComparison.Ordinal) || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "yes", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(s, "0", StringComparison.Ordinal) || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "no", StringComparison.OrdinalIgnoreCase))
            return false;
        return defaultValue;
    }

    public static HashSet<string> ParseCsvQuery(IReadOnlyDictionary<string, string> q, string key)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!q.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw)) return set;
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0) set.Add(part);
        }
        return set;
    }

    private static readonly Regex VolatileFrameSeqRegex = new Regex("\"frame_seq\"\\s*:\\s*\\d+", RegexOptions.Compiled);
    private static readonly Regex VolatileTimestampRegex = new Regex("\"timestamp_utc\"\\s*:\\s*\"[^\"]*\"", RegexOptions.Compiled);

    /// <summary>
    /// Computes a deterministic weak ETag for a JSON response. When <paramref name="maskVolatileFrameFields"/>
    /// is true, per-frame <c>frame_seq</c> and <c>timestamp_utc</c> fields are normalized so polling
    /// returns <c>304 Not Modified</c> whenever underlying game/UI state has not changed.
    /// </summary>
    public static string ComputeJsonEtag(string json, bool maskVolatileFrameFields = true)
    {
        string normalized = json ?? "";
        if (maskVolatileFrameFields && normalized.Length > 0)
        {
            normalized = VolatileFrameSeqRegex.Replace(normalized, "\"frame_seq\":0");
            normalized = VolatileTimestampRegex.Replace(normalized, "\"timestamp_utc\":\"\"");
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"\"{Convert.ToHexString(hash, 0, 12).ToLowerInvariant()}\"";
    }
}

public sealed class DevConfigPatchParseResult
{
    public bool Ok { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public bool Persist { get; init; }
    public Dictionary<string, JsonElement> Fields { get; } = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Pure-C# config patch parser &amp; validator supporting both <c>{ "patch": {...}, "persist": false }</c>
/// and direct top-level flat patches <c>{ "tutor_what_if_mode": true, "persist": false }</c>.
/// </summary>
public static class DevConfigPatchHelper
{
    public static readonly HashSet<string> KnownKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "party_size",
        "human_character",
        "ai_characters",
        "ai_archetypes",
        "ai_personalities",
        "ai_names",
        "ascension",
        "step_delay_ms",
        "brain_mode",
        "model_precision",
        "bot_temperature",
        "personality_chaos",
        "speech_bubbles",
        "enable_free_chat_box",
        "bot_insanity_level",
        "dialog_duration_scale",
        "trash_talk_level",
        "roast_duration_sec",
        "hold_wait_seconds",
        "smart_human_yield",
        "bot_chemistry_enabled",
        "emergent_moments_enabled",
        "show_activity_toasts",
        "low_spec_mode",
        "follow_human_map_vote",
        "bot_map_drawing",
        "idle_map_doodling",
        "sketch_wait_seconds",
        "show_map_color_legend",
        "show_squad_superlatives",
        "tutor_what_if_mode",
        "tutor_play_mode",
        "golf_mulligan_on_blunder",
        "tutor_blunder_threshold_pct",
        "show_tutor_move_badges",
        "tutor_enabled_surfaces",
        "shinigami_mode",
        "squad_panel_open_on_start",
        "ui_scale_override",
        "ui_scale",
    };

    public static DevConfigPatchParseResult Parse(string bodyJson)
    {
        if (string.IsNullOrWhiteSpace(bodyJson))
        {
            return new DevConfigPatchParseResult
            {
                Ok = false,
                ErrorCode = DevApiErrorCodes.InvalidArgument,
                ErrorMessage = "Request body must be a JSON object.",
            };
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(bodyJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new DevConfigPatchParseResult
                {
                    Ok = false,
                    ErrorCode = DevApiErrorCodes.InvalidArgument,
                    ErrorMessage = "Request body must be a JSON object.",
                };
            }

            bool persist = false;
            if (root.TryGetProperty("persist", out JsonElement persistEl))
            {
                if (persistEl.ValueKind == JsonValueKind.True) persist = true;
                else if (persistEl.ValueKind == JsonValueKind.False) persist = false;
                else
                {
                    return new DevConfigPatchParseResult
                    {
                        Ok = false,
                        ErrorCode = DevApiErrorCodes.ValidationFailed,
                        ErrorMessage = "'persist' must be a boolean.",
                    };
                }
            }

            JsonElement patchObj = root;
            if (root.TryGetProperty("patch", out JsonElement nested))
            {
                if (nested.ValueKind != JsonValueKind.Object)
                {
                    return new DevConfigPatchParseResult
                    {
                        Ok = false,
                        ErrorCode = DevApiErrorCodes.ValidationFailed,
                        ErrorMessage = "'patch' must be a JSON object.",
                    };
                }
                patchObj = nested;
            }

            var result = new DevConfigPatchParseResult { Ok = true, Persist = persist };
            foreach (JsonProperty prop in patchObj.EnumerateObject())
            {
                if (string.Equals(prop.Name, "persist", StringComparison.OrdinalIgnoreCase)) continue;
                string normKey = NormalizeSnakeKey(prop.Name);
                if (!KnownKeys.Contains(normKey))
                {
                    return new DevConfigPatchParseResult
                    {
                        Ok = false,
                        ErrorCode = DevApiErrorCodes.ValidationFailed,
                        ErrorMessage = $"Unknown or unsupported config field '{prop.Name}'.",
                    };
                }
                if (!ValidateFieldValue(normKey, prop.Value, out string? why))
                {
                    return new DevConfigPatchParseResult
                    {
                        Ok = false,
                        ErrorCode = DevApiErrorCodes.ValidationFailed,
                        ErrorMessage = why ?? $"Invalid value for '{prop.Name}'.",
                    };
                }
                result.Fields[normKey] = prop.Value.Clone();
            }

            if (result.Fields.Count == 0)
            {
                return new DevConfigPatchParseResult
                {
                    Ok = false,
                    ErrorCode = DevApiErrorCodes.InvalidArgument,
                    ErrorMessage = "No config fields specified to update.",
                };
            }

            return result;
        }
        catch (JsonException ex)
        {
            return new DevConfigPatchParseResult
            {
                Ok = false,
                ErrorCode = DevApiErrorCodes.InvalidArgument,
                ErrorMessage = $"Invalid JSON: {ex.Message}",
            };
        }
    }

    public static string NormalizeSnakeKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        if (key.Contains('_')) return key.ToLowerInvariant();
        var sb = new StringBuilder(key.Length + 6);
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (char.IsUpper(c))
            {
                if (i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static bool ValidateFieldValue(string key, JsonElement val, out string? reason)
    {
        reason = null;
        switch (key)
        {
            case "tutor_what_if_mode":
            case "golf_mulligan_on_blunder":
            case "show_tutor_move_badges":
            case "shinigami_mode":
            case "squad_panel_open_on_start":
            case "speech_bubbles":
            case "enable_free_chat_box":
            case "smart_human_yield":
            case "bot_chemistry_enabled":
            case "emergent_moments_enabled":
            case "show_activity_toasts":
            case "low_spec_mode":
            case "follow_human_map_vote":
            case "bot_map_drawing":
            case "idle_map_doodling":
            case "show_map_color_legend":
            case "show_squad_superlatives":
                if (val.ValueKind != JsonValueKind.True && val.ValueKind != JsonValueKind.False)
                {
                    reason = $"Field '{key}' requires a boolean.";
                    return false;
                }
                return true;

            case "party_size":
                if (!val.TryGetInt32(out int ps) || ps < 2 || ps > 4)
                {
                    reason = "Field 'party_size' must be an integer in [2, 4].";
                    return false;
                }
                return true;

            case "ascension":
                if (!val.TryGetInt32(out int asc) || asc < 0 || asc > 10)
                {
                    reason = "Field 'ascension' must be an integer in [0, 10].";
                    return false;
                }
                return true;

            case "bot_insanity_level":
                if (!val.TryGetInt32(out int ins) || ins < 1 || ins > 5)
                {
                    reason = "Field 'bot_insanity_level' must be an integer in [1, 5].";
                    return false;
                }
                return true;

            case "personality_chaos":
                if (!val.TryGetInt32(out int chaos) || chaos < 0 || chaos > 3)
                {
                    reason = "Field 'personality_chaos' must be an integer in [0, 3].";
                    return false;
                }
                return true;

            case "bot_temperature":
                if (!val.TryGetDouble(out double temp) || !double.IsFinite(temp) || temp < 0.0 || temp > 2.0)
                {
                    reason = "Field 'bot_temperature' must be a number in [0.0, 2.0].";
                    return false;
                }
                return true;

            case "ui_scale_override":
            case "ui_scale":
                if (!val.TryGetDouble(out double sc) || !double.IsFinite(sc) || sc < 0.0 || sc > 2.0)
                {
                    reason = $"Field '{key}' must be 0.0 (Auto) or a scale in [0.5, 2.0].";
                    return false;
                }
                return true;

            case "brain_mode":
                if (val.ValueKind != JsonValueKind.String)
                {
                    reason = "Field 'brain_mode' must be a string ('local'|'purecs'|'tcp'|'heuristic').";
                    return false;
                }
                string bm = (val.GetString() ?? "").Trim().ToLowerInvariant();
                if (bm != "local" && bm != "purecs" && bm != "tcp" && bm != "heuristic")
                {
                    reason = $"Invalid brain_mode '{bm}'. Expected 'local', 'purecs', 'tcp', or 'heuristic'.";
                    return false;
                }
                return true;

            case "tutor_play_mode":
                if (val.ValueKind != JsonValueKind.String)
                {
                    reason = "Field 'tutor_play_mode' must be 'Live' or 'Golf'.";
                    return false;
                }
                string pm = (val.GetString() ?? "").Trim();
                if (!string.Equals(pm, "Live", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(pm, "Golf", StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"Invalid tutor_play_mode '{pm}'. Expected 'Live' or 'Golf'.";
                    return false;
                }
                return true;

            case "ai_characters":
            case "ai_archetypes":
            case "ai_personalities":
            case "ai_names":
                if (val.ValueKind != JsonValueKind.Array)
                {
                    reason = $"Field '{key}' must be a JSON string array.";
                    return false;
                }
                return true;

            case "tutor_enabled_surfaces":
                if (val.ValueKind != JsonValueKind.Array)
                {
                    reason = "Field 'tutor_enabled_surfaces' must be a JSON string array.";
                    return false;
                }
                foreach (JsonElement item in val.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        reason = "Field 'tutor_enabled_surfaces' must contain only string keys.";
                        return false;
                    }
                }
                return true;

            default:
                return true;
        }
    }
}

public sealed class DevTimeScaleParseResult
{
    public bool Ok { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public double ClampedScale { get; init; } = 1.0;
}

public sealed class DevScreenshotPathResult
{
    public bool Ok { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string FullPath { get; init; } = "";
}

/// <summary>
/// Pure-C# validators for Dev API timescale clamping and traversal-safe screenshot saving.
/// </summary>
public static class DevDebugControlSpec
{
    public const double MinTimeScale = 0.25;
    public const double MaxTimeScale = 8.0;

    public static double ClampTimeScale(double raw) =>
        double.IsFinite(raw) ? Math.Clamp(raw, MinTimeScale, MaxTimeScale) : 1.0;

    public static DevTimeScaleParseResult ParseTimeScaleRequest(string? bodyJson)
    {
        if (string.IsNullOrWhiteSpace(bodyJson))
        {
            return new DevTimeScaleParseResult
            {
                Ok = false,
                ErrorCode = DevApiErrorCodes.InvalidArgument,
                ErrorMessage = "Request body must be a JSON object containing numeric 'scale'.",
            };
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(bodyJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("scale", out JsonElement scaleEl))
            {
                return new DevTimeScaleParseResult
                {
                    Ok = false,
                    ErrorCode = DevApiErrorCodes.InvalidArgument,
                    ErrorMessage = "Missing required numeric field 'scale'.",
                };
            }
            if (scaleEl.ValueKind != JsonValueKind.Number || !scaleEl.TryGetDouble(out double raw) || !double.IsFinite(raw))
            {
                return new DevTimeScaleParseResult
                {
                    Ok = false,
                    ErrorCode = DevApiErrorCodes.ValidationFailed,
                    ErrorMessage = "'scale' must be a finite number.",
                };
            }
            return new DevTimeScaleParseResult
            {
                Ok = true,
                ClampedScale = ClampTimeScale(raw),
            };
        }
        catch (JsonException ex)
        {
            return new DevTimeScaleParseResult
            {
                Ok = false,
                ErrorCode = DevApiErrorCodes.InvalidArgument,
                ErrorMessage = $"Invalid JSON: {ex.Message}",
            };
        }
    }

    public static DevScreenshotPathResult ParseScreenshotRequest(string? bodyJson, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            return new DevScreenshotPathResult
            {
                Ok = false,
                ErrorCode = DevApiErrorCodes.ValidationFailed,
                ErrorMessage = "Screenshot base directory is unavailable.",
            };
        }
        if (string.IsNullOrWhiteSpace(bodyJson))
        {
            return new DevScreenshotPathResult
            {
                Ok = false,
                ErrorCode = DevApiErrorCodes.InvalidArgument,
                ErrorMessage = "Request body must be a JSON object containing 'path'.",
            };
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(bodyJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("path", out JsonElement pathEl) || pathEl.ValueKind != JsonValueKind.String)
            {
                return new DevScreenshotPathResult
                {
                    Ok = false,
                    ErrorCode = DevApiErrorCodes.InvalidArgument,
                    ErrorMessage = "Missing required string field 'path'.",
                };
            }
            string raw = (pathEl.GetString() ?? "").Trim();
            if (string.IsNullOrEmpty(raw) || raw.IndexOf('\0') >= 0)
            {
                return new DevScreenshotPathResult
                {
                    Ok = false,
                    ErrorCode = DevApiErrorCodes.ValidationFailed,
                    ErrorMessage = "Invalid empty or NUL-containing screenshot path.",
                };
            }

            string normalizedRaw = raw.Replace('\\', '/');
            if (normalizedRaw.StartsWith("/", StringComparison.Ordinal)
                || normalizedRaw.Contains(":", StringComparison.Ordinal)
                || Path.IsPathRooted(raw))
            {
                return new DevScreenshotPathResult
                {
                    Ok = false,
                    ErrorCode = DevApiErrorCodes.ValidationFailed,
                    ErrorMessage = "Screenshot path must be relative to dist/e2e-audit/.",
                };
            }

            string[] segments = normalizedRaw.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                return new DevScreenshotPathResult
                {
                    Ok = false,
                    ErrorCode = DevApiErrorCodes.ValidationFailed,
                    ErrorMessage = "Screenshot path must include a filename.",
                };
            }
            foreach (string seg in segments)
            {
                if (seg == ".." || seg == ".")
                {
                    return new DevScreenshotPathResult
                    {
                        Ok = false,
                        ErrorCode = DevApiErrorCodes.ValidationFailed,
                        ErrorMessage = "Path traversal segments ('.' / '..') are forbidden.",
                    };
                }
            }

            string safeRel = string.Join(Path.DirectorySeparatorChar, segments);
            if (!safeRel.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                safeRel += ".png";
            }

            string fullBase = Path.GetFullPath(baseDir);
            string baseWithSep = fullBase.EndsWith(Path.DirectorySeparatorChar)
                ? fullBase
                : fullBase + Path.DirectorySeparatorChar;
            string fullDest = Path.GetFullPath(Path.Combine(fullBase, safeRel));
            if (!fullDest.StartsWith(baseWithSep, StringComparison.Ordinal))
            {
                return new DevScreenshotPathResult
                {
                    Ok = false,
                    ErrorCode = DevApiErrorCodes.ValidationFailed,
                    ErrorMessage = "Screenshot path escapes the allowed audit directory.",
                };
            }

            return new DevScreenshotPathResult { Ok = true, FullPath = fullDest };
        }
        catch (JsonException ex)
        {
            return new DevScreenshotPathResult
            {
                Ok = false,
                ErrorCode = DevApiErrorCodes.InvalidArgument,
                ErrorMessage = $"Invalid JSON: {ex.Message}",
            };
        }
    }
}
#endif
