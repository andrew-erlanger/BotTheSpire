using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace BotTheSpire.Net;

/// <summary>
/// Pure-C# (zero Godot / STS2 / network dependencies) wire codec and peer-ID helpers for
/// syncing AI teammate display names between the Hybrid Multiplayer host and modded clients
/// over <see cref="BubbleSyncProtocol"/>. Linked directly into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class BotNameSyncHelper
{
    public const ulong BotNetIdMin = 9001UL;
    public const ulong BotNetIdMax = 9003UL;
    public const string BotNamesOp = "bot_names";

    /// <summary>True strictly for virtual hybrid-multiplayer AI bot peer IDs (<c>9001..9003</c>).</summary>
    public static bool IsBotPeer(ulong peerId) => peerId >= BotNetIdMin && peerId <= BotNetIdMax;

    /// <summary>Zero-based bot slot index (<c>0..2</c>) for virtual bot peer IDs, or <c>-1</c> otherwise.</summary>
    public static int BotSlotIndex(ulong botPeerId) =>
        IsBotPeer(botPeerId) ? (int)(botPeerId - BotNetIdMin) : -1;

    /// <summary>
    /// Filters and sanitizes a peer-ID-to-name map to valid virtual bot peers (<c>9001..9003</c>)
    /// with non-empty sanitized names, sorted deterministically by peer ID.
    /// </summary>
    public static SortedDictionary<ulong, string> SanitizeBotNamesMap(IReadOnlyDictionary<ulong, string>? rawNames)
    {
        var clean = new SortedDictionary<ulong, string>();
        if (rawNames == null) return clean;
        foreach (KeyValuePair<ulong, string> kv in rawNames)
        {
            if (!IsBotPeer(kv.Key)) continue;
            string sanitized = BotNameGenerator.Sanitize(kv.Value);
            if (!string.IsNullOrEmpty(sanitized))
            {
                clean[kv.Key] = sanitized;
            }
        }
        return clean;
    }

    /// <summary>
    /// Encodes a <c>bot_names</c> BubbleSync JSON payload containing only valid bot peer IDs
    /// and sanitized non-empty display names.
    /// </summary>
    public static string EncodeBotNamesJson(IReadOnlyDictionary<ulong, string>? snapshot)
    {
        SortedDictionary<ulong, string> clean = SanitizeBotNamesMap(snapshot);
        var wireNames = new Dictionary<string, string>(clean.Count);
        foreach (KeyValuePair<ulong, string> kv in clean)
        {
            wireNames[kv.Key.ToString(CultureInfo.InvariantCulture)] = kv.Value;
        }
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["op"] = BotNamesOp,
            ["names"] = wireNames,
        });
    }

    /// <summary>
    /// Parses a <c>bot_names</c> BubbleSync JSON payload, validating the op tag,
    /// restricting keys strictly to virtual bot peer IDs, and sanitizing display names.
    /// </summary>
    public static bool TryParseBotNamesJson(ReadOnlyMemory<byte> jsonBytes, out Dictionary<ulong, string> decoded)
    {
        decoded = new Dictionary<ulong, string>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonBytes);
            return TryParseBotNamesRoot(doc.RootElement, out decoded);
        }
        catch
        {
            decoded = new Dictionary<ulong, string>();
            return false;
        }
    }

    /// <summary>
    /// Extracts validated bot display names from an already-parsed BubbleSync JSON root element.
    /// </summary>
    public static bool TryParseBotNamesRoot(JsonElement root, out Dictionary<ulong, string> decoded)
    {
        decoded = new Dictionary<ulong, string>();
        if (root.ValueKind != JsonValueKind.Object) return false;

        string op = root.TryGetProperty("op", out JsonElement opEl) && opEl.ValueKind == JsonValueKind.String
            ? opEl.GetString() ?? ""
            : (root.TryGetProperty("t", out JsonElement typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString() ?? ""
                : "");
        if (!string.Equals(op, BotNamesOp, StringComparison.Ordinal)) return false;

        if (!root.TryGetProperty("names", out JsonElement namesEl) || namesEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty prop in namesEl.EnumerateObject())
        {
            if (!ulong.TryParse(prop.Name, NumberStyles.None, CultureInfo.InvariantCulture, out ulong peerId))
            {
                continue;
            }
            if (!IsBotPeer(peerId)) continue;
            if (prop.Value.ValueKind != JsonValueKind.String) continue;
            string clean = BotNameGenerator.Sanitize(prop.Value.GetString());
            if (!string.IsNullOrEmpty(clean))
            {
                decoded[peerId] = clean;
            }
        }
        return true;
    }

    /// <summary>True iff a UI node's resolved peer ID matches the target virtual bot peer ID.</summary>
    public static bool ShouldRefreshNameplate(ulong? nodePeerId, ulong targetBotPeerId) =>
        IsBotPeer(targetBotPeerId) && nodePeerId.HasValue && nodePeerId.Value == targetBotPeerId;
}
