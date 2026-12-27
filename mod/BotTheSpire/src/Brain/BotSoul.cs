using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace BotTheSpire.Brain;

/// <summary>
/// Canonical Big Five (OCEAN) + Spire Micro-Quirk soul profile for an AI teammate seat,
/// aligned 1:1 with <c>companion SpireGPT schema</c> and <c>PersonalityChaos</c> gameplay scaling.
/// </summary>
public readonly struct BotSoul
{
    public const int MaxQuirkWords = 8;

    public const int ChaosOff = 0;
    public const int ChaosSubtle = 1;
    public const int ChaosSpicy = 2;
    public const int ChaosFullGremlin = 3;

    public static readonly string[] OceanTraits = { "O", "C", "E", "A", "N" };
    public static readonly string[] OceanLevels = { "low", "med", "high" };

    // Exact 26 Spire Quirks matching companion SpireGPT schema (including the 4 gamer flaws)
    public static readonly string[] SpireQuirks =
    {
        "never skips a shop",
        "still mad at act 1 nob",
        "addicted to 0-cost cards",
        "convinced snecko is a trap",
        "hoards potions until act 3",
        "always greed-clicks elites",
        "refuses to remove strikes early",
        "draws ducks when bored on map",
        "trusts claw over actual math",
        "hates resting above 40 percent hp",
        "clicks every question mark room",
        "blames rng after every bad draw",
        "obsessed with tiny 15-card decks",
        "refuses to skip card rewards",
        "never trusts act 2 hallways",
        "always vetoes left-side map routes",
        "thinks block is optional in act 1",
        "hoards gold for hypothetical relics",
        "gets nervous below 50 percent hp",
        "always upgrades attacks before block",
        "worships frost orbs since floor 1",
        "secretly rooting for boss relic swaps",
        "3 am overcaffeinated combo believer",
        "pivots build for any shiny rare",
        "ride-or-die drama queen",
        "calls gg on floor 3",
    };

    // Deterministic default quirk indices for AI slots 0..2 when unset
    private static readonly int[] DefaultSlotQuirkIndices = { 1, 8, 22 };

    private static readonly Regex OceanPairRegex = new Regex(
        @"\b([OCEAN]):(low|med|medium|high)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string Personality { get; init; }
    public string Ocean { get; init; }
    public string Quirk { get; init; }

    public BotSoul(string personality, string ocean, string quirk)
    {
        Personality = string.IsNullOrWhiteSpace(personality) ? "Balanced" : personality.Trim();
        Ocean = NormalizeOcean(ocean, Personality);
        Quirk = SanitizeQuirk(quirk);
    }

    /// <summary>Canonical 5-token OCEAN profile for each built-in personality preset.</summary>
    public static string CanonicalOceanForPersonality(string? personality)
    {
        string low = (personality ?? "").Trim().ToLowerInvariant();
        return low switch
        {
            "hypeman" or "hype man" or "hype" => "O:high C:low E:high A:high N:med",
            "tryhard" or "try" => "O:low C:high E:med A:low N:high",
            "gremlin" or "chaos gremlin" or "grem" => "O:high C:low E:high A:low N:med",
            "stoic" => "O:low C:high E:low A:med N:low",
            "clown" or "jester" or "circus" => "O:high C:low E:high A:high N:low",
            "grandmaster" or "gm" => "O:high C:high E:low A:med N:low",
            _ => "O:med C:med E:med A:med N:low",
        };
    }

    /// <summary>Generates a randomized 5-token OCEAN string (<c>O/C/E/A/N</c> in <c>low/med/high</c>).</summary>
    public static string GenerateRandomOcean(Random rng)
    {
        if (rng == null) rng = Random.Shared;
        string[] parts = new string[OceanTraits.Length];
        for (int i = 0; i < OceanTraits.Length; i++)
        {
            parts[i] = $"{OceanTraits[i]}:{OceanLevels[rng.Next(OceanLevels.Length)]}";
        }
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Validates and canonicalizes a 5-token OCEAN string; falls back to the preset's canonical OCEAN if empty or invalid.
    /// </summary>
    public static string NormalizeOcean(string? ocean, string? fallbackPersonality = null)
    {
        if (string.IsNullOrWhiteSpace(ocean))
        {
            return CanonicalOceanForPersonality(fallbackPersonality);
        }

        var found = new Dictionary<string, string>(5, StringComparer.Ordinal);
        foreach (Match m in OceanPairRegex.Matches(ocean))
        {
            string trait = m.Groups[1].Value.ToUpperInvariant();
            string lvl = m.Groups[2].Value.ToLowerInvariant();
            if (lvl == "medium") lvl = "med";
            found[trait] = lvl;
        }

        if (found.Count < OceanTraits.Length)
        {
            return CanonicalOceanForPersonality(fallbackPersonality);
        }

        return $"O:{found["O"]} C:{found["C"]} E:{found["E"]} A:{found["A"]} N:{found["N"]}";
    }

    /// <summary>Returns a deterministic default Spire micro-quirk for an AI slot (0..2) when unset.</summary>
    public static string PickDeterministicQuirk(int slotIdx)
    {
        if (slotIdx >= 0 && slotIdx < DefaultSlotQuirkIndices.Length)
        {
            return SpireQuirks[DefaultSlotQuirkIndices[slotIdx] % SpireQuirks.Length];
        }
        int hash = Math.Abs((slotIdx * 7919) + 17);
        return SpireQuirks[hash % SpireQuirks.Length];
    }

    /// <summary>Samples a fresh Spire micro-quirk, avoiding the current quirk and any active teammate quirks when possible.</summary>
    public static string PickRandomQuirk(Random? rng = null, string? excludeQuirk = null, IReadOnlyCollection<string>? avoidQuirks = null)
    {
        rng ??= Random.Shared;
        var candidates = new List<string>(SpireQuirks.Length);
        for (int i = 0; i < SpireQuirks.Length; i++)
        {
            string q = SpireQuirks[i];
            if (!string.IsNullOrEmpty(excludeQuirk) && string.Equals(q, excludeQuirk, StringComparison.OrdinalIgnoreCase))
                continue;
            if (avoidQuirks != null && ContainsIgnoreCase(avoidQuirks, q))
                continue;
            candidates.Add(q);
        }

        if (candidates.Count == 0)
        {
            for (int i = 0; i < SpireQuirks.Length; i++)
            {
                string q = SpireQuirks[i];
                if (!string.IsNullOrEmpty(excludeQuirk) && string.Equals(q, excludeQuirk, StringComparison.OrdinalIgnoreCase))
                    continue;
                candidates.Add(q);
            }
        }

        if (candidates.Count == 0)
        {
            return SpireQuirks[0];
        }

        return candidates[rng.Next(candidates.Count)];
    }

    /// <summary>Trims a micro-quirk to at most 8 crisp words.</summary>
    public static string SanitizeQuirk(string? quirk, int maxWords = MaxQuirkWords)
    {
        if (string.IsNullOrWhiteSpace(quirk)) return "";
        string[] words = quirk.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "";
        int take = Math.Min(words.Length, Math.Max(1, maxWords));
        return string.Join(" ", words, 0, take).Trim();
    }

    public static int NormalizePersonalityChaos(int level) => Math.Clamp(level, ChaosOff, ChaosFullGremlin);

    public static int NextPersonalityChaos(int current) => (NormalizePersonalityChaos(current) + 1) % 4;

    /// <summary>
    /// Scales personality combat/map/rest biases by <see cref="Config.PersonalityChaos"/>:
    /// Off (0) = 0.0x (pure optimal), Subtle (1, Default) = 0.35x (tie-breaks only, Δpwin safe),
    /// Spicy (2) = 1.0x (standard flavor), Full Gremlin (3) = 1.8x (chaotic entertainment).
    /// </summary>
    public static float GetChaosBiasScale(int personalityChaos) => NormalizePersonalityChaos(personalityChaos) switch
    {
        ChaosOff => 0.0f,
        ChaosSubtle => 0.35f,
        ChaosSpicy => 1.0f,
        _ => 1.8f,
    };

    /// <summary>Scales per-personality sampling temperature offset cleanly with <see cref="Config.PersonalityChaos"/>.</summary>
    public static float GetChaosTemperatureScale(int personalityChaos) => NormalizePersonalityChaos(personalityChaos) switch
    {
        ChaosOff => 0.0f,
        ChaosSubtle => 0.35f,
        ChaosSpicy => 1.0f,
        _ => 1.4f,
    };

    public static string FormatPersonalityChaosLabel(int level) => NormalizePersonalityChaos(level) switch
    {
        ChaosOff => "0% (Argmax)",
        ChaosSubtle => "1.5%",
        ChaosSpicy => "5%",
        _ => "15% (30% spike)",
    };

    private static bool ContainsIgnoreCase(IReadOnlyCollection<string> list, string target)
    {
        foreach (string item in list)
        {
            if (string.Equals(item, target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
