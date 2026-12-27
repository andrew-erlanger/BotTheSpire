using System;
using System.Collections.Generic;
using System.Text;

namespace BotTheSpire.Net;

/// <summary>
/// Curated Slay-the-Spire &amp; co-op gamer-tag generator and sanitizer for AI teammates.
/// Ensures unique names within a squad and strips BBCode brackets/control characters safely.
/// </summary>
public static class BotNameGenerator
{
    public const int MaxNameLength = 20;

    private static readonly object _rngLock = new object();
    private static readonly Random _rng = new Random();

    private static readonly string[] _pool =
    {
        "ClawEnjoyer",
        "BlockGoblin",
        "NeowFan42",
        "SneckoVictim",
        "ZeroBlockAndy",
        "ShivLord",
        "BrimstoneGreg",
        "WaffleHoarder",
        "OstyWhisperer",
        "CultistCaw",
        "TimeEaterHater",
        "DefragDaddy",
        "PoisonGremlin",
        "BarricadeBob",
        "GremlinNobbed",
        "SpireBot9000",
        "PotionHoarder",
        "StrikeRemover",
        "BashFirstPls",
        "ElitesOnly",
        "DeckBloat99",
        "RelicGoblin",
        "OrbJuggler",
        "RestSiteMend",
        "LethalMissed",
        "RngBlessed",
        "TopDeckKing",
        "CurseMagnet",
        "BronzeAutomaton",
        "SlimeBossFan",
        "IroncladChad",
        "SilentMain",
        "DefectMain",
        "NeowEnjoyer",
        "CawCaw",
        "LizardTailer",
        "SneckoEyeEnjoyer",
        "DeadBranchBot",
        "FlexEnjoyer",
        "CalipersCarl",
        "FrostbiteFrank",
        "ShurikenSam",
        "KunaiKen",
        "CatalystCarl",
        "DoomBringer",
        "SovereignSam",
        "StarGazer",
        "MelodyMaker",
        "ArrowSlinger",
        "LagavulinNap",
        "HeartBreaker",
        "FairyInABottle",
        "DemonFormDan",
        "EchoFormEddy",
        "WraithFormWalt",
        "ApparitionAl",
        "ApotheosisAce",
        "PanachePete",
        "MeteorStriker",
        "ReaperRick",
        "NoxiousNed",
        "JuggernautJoe",
        "CorruptionCam",
        "WhirlwindWill",
        "GrandFinaleGus",
        "CreativeAI",
        "BiasedCogBen",
        "MummifiedMax",
    };

    public static IReadOnlyList<string> Pool => _pool;

    /// <summary>
    /// Picks a random gamer tag from the curated pool, avoiding any names in <paramref name="exclude"/>.
    /// </summary>
    public static string PickRandom(ICollection<string>? exclude = null)
    {
        HashSet<string>? blocked = null;
        if (exclude != null && exclude.Count > 0)
        {
            blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in exclude)
            {
                string cleaned = Sanitize(raw);
                if (!string.IsNullOrEmpty(cleaned))
                {
                    blocked.Add(cleaned);
                }
            }
        }

        List<string> candidates = new List<string>(_pool.Length);
        for (int i = 0; i < _pool.Length; i++)
        {
            string name = _pool[i];
            if (blocked == null || !blocked.Contains(name))
            {
                candidates.Add(name);
            }
        }

        if (candidates.Count == 0)
        {
            candidates.AddRange(_pool);
        }

        lock (_rngLock)
        {
            return candidates[_rng.Next(candidates.Count)];
        }
    }

    /// <summary>
    /// Trims whitespace, strips BBCode brackets ('[' and ']') and control characters,
    /// and caps at <see cref="MaxNameLength"/> (20) characters. Returns empty string if nothing remains.
    /// </summary>
    public static string Sanitize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        StringBuilder sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '[' || c == ']' || char.IsControl(c)) continue;
            sb.Append(c);
        }

        string cleaned = sb.ToString().Trim();
        if (cleaned.Length > MaxNameLength)
        {
            cleaned = cleaned.Substring(0, MaxNameLength).TrimEnd();
        }
        return cleaned;
    }
}
