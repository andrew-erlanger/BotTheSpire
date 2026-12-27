using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using BotTheSpire.Brain;
using SpireHost.Driver;

namespace BotTheSpire.Driver;

/// <summary>
/// Per-bot AI Personality model shaping:
///   1. Dedicated personality-flavored speech bubble dialog (including Hype Man clutch cheers
///      that fire even with Trash Talk OFF).
///   2. Blunder sensitivity thresholds &amp; clutch hype triggers.
///   3. Per-bot sampling temperature offset and Chaos Gremlin's subtle combat/map/event greed bias.
/// </summary>
public static class BotPersonality
{
    public const string Balanced = BotPersonalityDisplay.Balanced;
    public const string HypeMan = BotPersonalityDisplay.HypeMan;
    public const string Tryhard = BotPersonalityDisplay.Tryhard;
    public const string Gremlin = BotPersonalityDisplay.Gremlin;
    public const string Stoic = BotPersonalityDisplay.Stoic;
    public const string Clown = BotPersonalityDisplay.Clown;

    public static readonly string[] All = BotPersonalityDisplay.All;
    public static readonly string[] UiCycleOrder = BotPersonalityDisplay.UiCycleOrder;

    // Subtle Chaos Gremlin logit nudges — small enough that SpireNet still blocks guaranteed lethal.
    public const float GremlinAttackBias = 0.55f;
    public const float GremlinOffensivePotionBias = 0.55f;
    public const float GremlinEliteBias = 0.55f;
    public const float GremlinMonsterBias = 0.15f;
    public const float GremlinDefensivePenalty = -0.35f;
    public const float GremlinPassivityPenalty = -0.35f;
    public const float GremlinRestPenalty = -0.35f;
    public const float GremlinSmithBias = 0.45f;

    public static string Normalize(string? value) => BotPersonalityDisplay.Normalize(value);

    public static string Next(string? current) => BotPersonalityDisplay.Next(current);

    public static string NextForUi(string? current) => BotPersonalityDisplay.NextForUi(current);

    public static bool IsCustom(string? personality) => BotPersonalityDisplay.IsCustom(personality);

    public static string FormatDisplayName(string? personality) => BotPersonalityDisplay.FormatDisplayName(personality);

    public static string FormatShortBadge(string? personality) => BotPersonalityDisplay.FormatShortBadge(personality);

    public static string FormatIconOnly(string? personality) => BotPersonalityDisplay.FormatIconOnly(personality);

    public static string FormatTooltip(string? personality) => BotPersonalityDisplay.FormatTooltip(personality);

    public static Color AccentColor(string? personality)
    {
        (float r, float g, float b) = BotPersonalityDisplay.AccentRgb(personality);
        return new Color(r, g, b);
    }

    public static float TemperatureOffset(string? personality) => BotPersonalityDisplay.TemperatureOffset(personality);

    public static float EffectiveTemperature(float baseTemperature, string? personality, int personalityChaos = BotSoul.ChaosSubtle) =>
        BotPersonalityDisplay.EffectiveTemperature(baseTemperature, personality, personalityChaos);

    /// <summary>
    /// Minimum win-probability drop required before this personality reacts to a blunder.
    /// Hype Man only chimes in with encouragement on huge &gt;10% swings; Tryhard catches tight 3% / 4.5% slips.
    /// </summary>
    public static float BlunderThreshold(string? personality, int trashTalkLevel) => Normalize(personality) switch
    {
        HypeMan => 0.10f,
        Tryhard => trashTalkLevel >= 2 ? 0.030f : 0.045f,
        Gremlin => trashTalkLevel >= 2 ? 0.040f : 0.060f,
        Stoic => trashTalkLevel >= 2 ? 0.040f : 0.060f,
        Clown => trashTalkLevel >= 2 ? 0.035f : 0.055f,
        _ => trashTalkLevel >= 2 ? 0.040f : 0.060f,
    };

    /// <summary>
    /// Builds combat logit biases for any <see cref="Gremlin"/> seats present in <paramref name="actions"/>,
    /// scaled cleanly by <paramref name="personalityChaos"/>:
    ///   - 0 (Off): 0.0x bias (pure optimal SpireNet)
    ///   - 1 (Subtle, Default): 0.35x gentle tie-break bias (Δpwin safe, zero throws!)
    ///   - 2 (Spicy): 1.0x standard personality flavor
    ///   - 3 (Full Gremlin): 1.8x chaotic entertainment
    /// </summary>
    public static float[]? BuildCombatBiases(
        IReadOnlyList<LegalAction> actions,
        IReadOnlyDictionary<int, string>? seatPersonalities,
        int personalityChaos = BotSoul.ChaosSubtle)
    {
        float scale = BotSoul.GetChaosBiasScale(personalityChaos);
        if (scale <= 0f || actions.Count == 0 || seatPersonalities == null || seatPersonalities.Count == 0) return null;

        bool anyGremlin = false;
        foreach (KeyValuePair<int, string> kv in seatPersonalities)
        {
            if (string.Equals(Normalize(kv.Value), Gremlin, StringComparison.Ordinal))
            {
                anyGremlin = true;
                break;
            }
        }
        if (!anyGremlin) return null;

        float[] biases = new float[actions.Count];
        bool any = false;

        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            if (!seatPersonalities.TryGetValue(a.Seat, out string? pers)
                || !string.Equals(Normalize(pers), Gremlin, StringComparison.Ordinal))
            {
                continue;
            }

            float b = 0f;
            if (a.Verb == Verb.PlayCard && a.Source.Object is CardModel card)
            {
                if (card.Type == CardType.Attack)
                {
                    b += GremlinAttackBias;
                }
                else if (card.Type == CardType.Skill && ArchetypeTilt.ScoreCardMatch(card, "Block") > 0f)
                {
                    b += GremlinDefensivePenalty;
                }
            }
            else if (a.Verb == Verb.UsePotion)
            {
                // Favor offensive/enemy-targeted potions over defensive self-only holds
                bool targetsAlly = a.Target.Object is Creature cr && cr.IsPlayer;
                if (!targetsAlly)
                {
                    b += GremlinOffensivePotionBias;
                }
            }
            else if (a.Verb == Verb.EndTurn)
            {
                b += GremlinPassivityPenalty;
            }

            if (b != 0f)
            {
                biases[i] = b * scale;
                any = true;
            }
        }

        return any ? biases : null;
    }

    public static float[]? BuildSingleSeatCombatBiases(
        IReadOnlyList<LegalAction> actions,
        int seat,
        string? personality,
        int personalityChaos = BotSoul.ChaosSubtle)
    {
        if (BotSoul.GetChaosBiasScale(personalityChaos) <= 0f
            || actions.Count == 0
            || !string.Equals(Normalize(personality), Gremlin, StringComparison.Ordinal))
        {
            return null;
        }
        Dictionary<int, string> map = new Dictionary<int, string>(1) { [seat] = Gremlin };
        return BuildCombatBiases(actions, map, personalityChaos);
    }

    /// <summary>
    /// Builds map-pathing logit biases for <see cref="Gremlin"/> scaled by <paramref name="personalityChaos"/>.
    /// </summary>
    public static float[]? BuildMapBiases(
        IReadOnlyList<LegalAction> actions,
        string? personality,
        int personalityChaos = BotSoul.ChaosSubtle)
    {
        float scale = BotSoul.GetChaosBiasScale(personalityChaos);
        if (scale <= 0f || actions.Count == 0 || !string.Equals(Normalize(personality), Gremlin, StringComparison.Ordinal))
        {
            return null;
        }

        float[] biases = new float[actions.Count];
        bool any = false;
        for (int i = 0; i < actions.Count; i++)
        {
            if (actions[i].Source.Object is not MapPoint mp) continue;
            float b = mp.PointType switch
            {
                MapPointType.Elite => GremlinEliteBias,
                MapPointType.Monster => GremlinMonsterBias,
                MapPointType.RestSite => GremlinRestPenalty,
                _ => 0f,
            };
            if (b != 0f)
            {
                biases[i] = b * scale;
                any = true;
            }
        }
        return any ? biases : null;
    }

    /// <summary>
    /// Builds campfire logit biases for <see cref="Gremlin"/> scaled by <paramref name="personalityChaos"/>.
    /// </summary>
    public static float[]? BuildRestBiases(
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<RestSiteOption> options,
        string? personality,
        int personalityChaos = BotSoul.ChaosSubtle)
    {
        float scale = BotSoul.GetChaosBiasScale(personalityChaos);
        if (scale <= 0f || actions.Count == 0 || options.Count == 0
            || !string.Equals(Normalize(personality), Gremlin, StringComparison.Ordinal))
        {
            return null;
        }

        float[] biases = new float[actions.Count];
        bool any = false;
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            if (a.Verb != Verb.ChooseOption || a.Source.Index < 0 || a.Source.Index >= options.Count) continue;
            RestSiteOption opt = options[a.Source.Index];
            string id = opt.OptionId ?? "";
            float b = 0f;
            if (id.Contains("SMITH", StringComparison.OrdinalIgnoreCase)
                || id.Contains("DIG", StringComparison.OrdinalIgnoreCase)
                || id.Contains("LIFT", StringComparison.OrdinalIgnoreCase))
            {
                b = GremlinSmithBias;
            }
            else if (id.Contains("HEAL", StringComparison.OrdinalIgnoreCase)
                || id.Contains("REST", StringComparison.OrdinalIgnoreCase))
            {
                b = GremlinRestPenalty;
            }
            if (b != 0f)
            {
                biases[i] = b * scale;
                any = true;
            }
        }
        return any ? biases : null;
    }

    /// <summary>
    /// Subtle Chaos Gremlin event preference: when healthy (&gt;45% HP) and multiple unlocked options exist,
    /// Gremlin leans into the bolder/riskier non-leave option instead of always taking the conservative exit.
    /// </summary>
    public static int ChooseGremlinEventOption(Player player, IReadOnlyList<EventOption> options, int fallbackIndex)
    {
        if (options.Count <= 1) return fallbackIndex;
        double hpFrac = player.Creature.MaxHp > 0
            ? (double)player.Creature.CurrentHp / player.Creature.MaxHp
            : 1.0;
        if (hpFrac <= 0.45) return fallbackIndex;

        List<int> unlocked = new List<int>(options.Count);
        for (int i = 0; i < options.Count; i++)
        {
            if (!options[i].IsLocked) unlocked.Add(i);
        }
        if (unlocked.Count <= 1) return fallbackIndex;

        // In STS2 events, the last option is frequently the passive "Leave / Skip" escape hatch;
        // Gremlin eagerly commits to one of the active earlier choices (preferring index 0 or 1).
        for (int i = 0; i < unlocked.Count - 1; i++)
        {
            int idx = unlocked[i];
            if (idx != fallbackIndex)
            {
                return idx;
            }
        }
        return unlocked[0];
    }

    /// <summary>Combines two optional action-bias arrays of equal length without mutating either input.</summary>
    public static float[]? MergeBiases(float[]? a, float[]? b)
    {
        if (a == null) return b;
        if (b == null) return a;
        int len = Math.Min(a.Length, b.Length);
        float[] merged = new float[Math.Max(a.Length, b.Length)];
        for (int i = 0; i < a.Length; i++) merged[i] += a[i];
        for (int i = 0; i < len; i++) merged[i] += b[i];
        if (b.Length > len)
        {
            for (int i = len; i < b.Length; i++) merged[i] += b[i];
        }
        return merged;
    }
}
