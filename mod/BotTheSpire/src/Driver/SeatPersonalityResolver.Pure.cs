using System;

namespace BotTheSpire.Driver;

/// <summary>
/// Pure-C# (zero Godot / MegaCrit) seat personality and real-<c>NetId</c> resolution helper shared by
/// <c>AiPartyRun</c>, <c>LiveSquadControl</c>, and offline <c>BotTheSpire.Tests</c>.
/// Guarantees Hybrid Multiplayer always addresses bots by their actual <c>Player.NetId</c> (never <c>9001 + slot</c>),
/// local/AFK seats stay <c>Balanced</c>, and mid-run Solo+Bots overrides shadow config defaults cleanly.
/// </summary>
public static class SeatPersonalityResolver
{
    public const int ConfigSlotCount = 3;

    public static string Resolve(
        bool hasOverride,
        string? overridePersonality,
        bool isAiSeat,
        bool isHybrid,
        string? bridgePersonality,
        string[]? cfgPersonalities,
        int seat)
    {
        if (!isAiSeat)
        {
            return BotPersonalityDisplay.Balanced;
        }
        if (hasOverride && !string.IsNullOrWhiteSpace(overridePersonality))
        {
            return BotPersonalityDisplay.Normalize(overridePersonality);
        }
        if (isHybrid)
        {
            return BotPersonalityDisplay.Normalize(bridgePersonality);
        }
        int cfgIdx = seat - 1;
        if (cfgPersonalities != null && cfgIdx >= 0 && cfgIdx < cfgPersonalities.Length)
        {
            return BotPersonalityDisplay.Normalize(cfgPersonalities[cfgIdx]);
        }
        return BotPersonalityDisplay.Balanced;
    }

    /// <summary>
    /// Returns the real <c>Player.NetId</c> for an AI seat, or <c>null</c> when invalid.
    /// Never synthesizes <c>9001 + slot</c>.
    /// </summary>
    public static ulong? ResolveRealNetId(bool isAiSeat, ulong? playerNetId)
    {
        if (!isAiSeat || !playerNetId.HasValue || playerNetId.Value == 0UL)
        {
            return null;
        }
        return playerNetId.Value;
    }

    /// <summary>
    /// Resolves which <c>Config.AiPersonalities[slot]</c> index a live AI seat maps to when promoting
    /// the current squad lineup back to defaults. Returns <c>-1</c> if out of range.
    /// </summary>
    public static int ResolveSlotIndexForPromote(bool isHybrid, int botSlotIndexFromNetId, int seat)
    {
        int idx = isHybrid ? botSlotIndexFromNetId : (seat - 1);
        return idx >= 0 && idx < ConfigSlotCount ? idx : -1;
    }
}
