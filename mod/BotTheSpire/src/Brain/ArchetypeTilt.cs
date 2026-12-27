using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using SpireHost.Driver;

namespace BotTheSpire.Brain;

/// <summary>
/// Inference-time Archetype / Playstyle Logit Tilting (zero retraining required!).
/// Reads STS2's real <c>vocab/catalog.json</c> + <c>vocab/vocab.json</c> once to score cards &amp; relics
/// against per-character archetypes (Block, Strength, Exhaust, Poison, Shiv, Frost, Lightning, Osty,
/// Doom, Forge, Arrows, etc.) and injects gentle logit biases (+0.9 to +1.6 nats) on Card Drafts,
/// Merchant Shops, Campfire Smiths, and Card Removals.
/// </summary>
public static class ArchetypeTilt
{
    public const string Auto = "Auto";
    public const float CoreCardBias = 1.65f;
    public const float SupportCardBias = 0.90f;
    public const float RelicBias = 1.25f;
    public const float UpgradeBias = 0.85f;
    public const float RemovalProtectBias = -0.95f;

    private sealed class CardProfile
    {
        public string TextLower = "";
        public string KeywordsLower = "";
        public string VarsLower = "";
        public bool GainsBlock;
        public bool IsBasic;
        public int EnergyCost;
        public int StarCost;
        public string CardType = "";
    }

    private static readonly object _initLock = new object();
    private static bool _loaded;
    private static readonly Dictionary<string, CardProfile> _profiles =
        new Dictionary<string, CardProfile>(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string[]> CharacterArchetypes =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["IRONCLAD"] = new[] { Auto, "Block", "Strength", "Exhaust", "Vulnerable" },
            ["SILENT"] = new[] { Auto, "Poison", "Shiv", "Discard", "Defense" },
            ["DEFECT"] = new[] { Auto, "Frost", "Lightning", "Dark", "0-Cost" },
            ["NECROBINDER"] = new[] { Auto, "Osty", "Doom", "Soul", "Defense" },
            ["REGENT"] = new[] { Auto, "Forge", "Stars", "Strength", "Defense" },
            ["FOOL"] = new[] { Auto, "Arrows", "Melody", "Defense" },
        };

    public static string[] GetArchetypesForCharacter(string? character)
    {
        string norm = Config.NormalizeChar(character);
        return CharacterArchetypes.TryGetValue(norm, out string[]? list) ? list : new[] { Auto };
    }

    public static string NormalizeArchetype(string? character, string? archetype)
    {
        if (string.IsNullOrWhiteSpace(archetype)) return Auto;
        string[] allowed = GetArchetypesForCharacter(character);
        foreach (string ok in allowed)
        {
            if (string.Equals(ok, archetype.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return ok;
            }
        }
        return Auto;
    }

    public static string NextArchetype(string? character, string? current)
    {
        string[] list = GetArchetypesForCharacter(character);
        string cur = NormalizeArchetype(character, current);
        int idx = Array.IndexOf(list, cur);
        return list[(idx + 1) % list.Length];
    }

    public static bool IsActive(string? archetype) =>
        !string.IsNullOrWhiteSpace(archetype) && !string.Equals(archetype, Auto, StringComparison.OrdinalIgnoreCase);

    public static void EnsureCatalogLoaded(string modDir)
    {
        if (_loaded || string.IsNullOrEmpty(modDir)) return;
        lock (_initLock)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string vocabPath = Path.Combine(modDir, "vocab", "vocab.json");
                string catalogPath = Path.Combine(modDir, "vocab", "catalog.json");
                if (!File.Exists(vocabPath) || !File.Exists(catalogPath)) return;

                Dictionary<string, string> idToName = new Dictionary<string, string>();
                using (JsonDocument vdoc = JsonDocument.Parse(File.ReadAllText(vocabPath)))
                {
                    if (vdoc.RootElement.TryGetProperty("categories", out JsonElement cats)
                        && cats.TryGetProperty("card", out JsonElement cardVoc))
                    {
                        JsonElement entriesEl = cardVoc;
                        if (cardVoc.ValueKind == JsonValueKind.Object && cardVoc.TryGetProperty("entries", out JsonElement inner))
                        {
                            entriesEl = inner;
                        }
                        if (entriesEl.ValueKind == JsonValueKind.Array)
                        {
                            int idx = 0;
                            foreach (JsonElement el in entriesEl.EnumerateArray())
                            {
                                string? name = el.GetString();
                                if (!string.IsNullOrEmpty(name)) idToName[idx.ToString()] = name;
                                idx++;
                            }
                        }
                        else if (entriesEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (JsonProperty prop in entriesEl.EnumerateObject())
                            {
                                if (prop.Value.ValueKind == JsonValueKind.Number)
                                {
                                    idToName[prop.Value.GetInt32().ToString()] = prop.Name;
                                }
                            }
                        }
                    }
                }

                using (JsonDocument cdoc = JsonDocument.Parse(File.ReadAllText(catalogPath)))
                {
                    if (cdoc.RootElement.TryGetProperty("categories", out JsonElement cats)
                        && cats.TryGetProperty("card", out JsonElement cardCat)
                        && cardCat.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty prop in cardCat.EnumerateObject())
                        {
                            if (!idToName.TryGetValue(prop.Name, out string? rawName)) continue;
                            if (prop.Value.ValueKind != JsonValueKind.Array || prop.Value.GetArrayLength() == 0) continue;
                            JsonElement lvl0 = prop.Value[0];

                            string text = lvl0.TryGetProperty("text", out JsonElement tEl) ? (tEl.GetString() ?? "") : "";
                            bool gainsBlk = lvl0.TryGetProperty("gains_block", out JsonElement bEl) && bEl.GetBoolean();
                            bool isBasic = lvl0.TryGetProperty("is_basic_strike_or_defend", out JsonElement bsEl) && bsEl.GetBoolean();
                            int eCost = lvl0.TryGetProperty("energy_cost", out JsonElement ecEl) ? ecEl.GetInt32() : 1;
                            int sCost = lvl0.TryGetProperty("star_cost", out JsonElement scEl) ? scEl.GetInt32() : -1;
                            string cType = lvl0.TryGetProperty("type", out JsonElement tyEl) ? (tyEl.GetString() ?? "") : "";

                            string kws = "";
                            if (lvl0.TryGetProperty("keywords", out JsonElement kwEl) && kwEl.ValueKind == JsonValueKind.Array)
                            {
                                List<string> kl = new List<string>();
                                foreach (JsonElement k in kwEl.EnumerateArray())
                                {
                                    string? ks = k.GetString();
                                    if (!string.IsNullOrEmpty(ks)) kl.Add(ks);
                                }
                                kws = string.Join(" ", kl);
                            }

                            string pvars = "";
                            if (lvl0.TryGetProperty("printed_vars", out JsonElement pvEl) && pvEl.ValueKind == JsonValueKind.Array)
                            {
                                List<string> pl = new List<string>();
                                foreach (JsonElement p in pvEl.EnumerateArray())
                                {
                                    string? ps = p.GetString();
                                    if (!string.IsNullOrEmpty(ps)) pl.Add(ps);
                                }
                                pvars = string.Join(" ", pl);
                            }

                            string key = StripPrefix(rawName);
                            _profiles[key] = new CardProfile
                            {
                                TextLower = text.ToLowerInvariant(),
                                KeywordsLower = kws.ToLowerInvariant(),
                                VarsLower = pvars.ToLowerInvariant(),
                                GainsBlock = gainsBlk,
                                IsBasic = isBasic,
                                EnergyCost = eCost,
                                StarCost = sCost,
                                CardType = cType,
                            };
                        }
                    }
                }
                Log.Info($"[ArchetypeTilt] Indexed {_profiles.Count} STS2 card profiles from catalog.json.");
            }
            catch (Exception e)
            {
                Log.Warn($"[ArchetypeTilt] Catalog load failed (will fall back to ID/title matching): {e.Message}");
            }
        }
    }

    private static string StripPrefix(string raw)
    {
        int dot = raw.IndexOf('.');
        return dot >= 0 && dot + 1 < raw.Length ? raw.Substring(dot + 1) : raw;
    }

    /// <summary>
    /// Thread-safe read-only lookup of pre-indexed English card metadata from <c>vocab/catalog.json</c>.
    /// Used by the Smart Human Yield Filter on background inference threads without touching live UI/LocString state.
    /// </summary>
    public static bool TryGetCardMetadata(
        CardModel? card,
        out string textLower,
        out string keywordsLower,
        out string varsLower,
        out bool gainsBlock,
        out bool isBasic)
    {
        textLower = "";
        keywordsLower = "";
        varsLower = "";
        gainsBlock = false;
        isBasic = false;
        if (card == null) return false;
        string id = card.Id.Entry.ToUpperInvariant();
        if (!_profiles.TryGetValue(id, out CardProfile? p) || p == null)
            return false;
        textLower = p.TextLower;
        keywordsLower = p.KeywordsLower;
        varsLower = p.VarsLower;
        gainsBlock = p.GainsBlock;
        isBasic = p.IsBasic;
        return true;
    }

    /// <summary>
    /// Scores how well <paramref name="card"/> fits <paramref name="archetype"/> in [0, 1].
    /// Returns 1.0 for core archetype payoffs/enablers, ~0.55 for solid support cards, and 0 otherwise.
    /// </summary>
    public static float ScoreCardMatch(CardModel? card, string? archetype)
    {
        if (card == null || !IsActive(archetype)) return 0f;
        string id = card.Id.Entry.ToUpperInvariant();
        _profiles.TryGetValue(id, out CardProfile? p);
        string text = p?.TextLower ?? "";
        string kws = p?.KeywordsLower ?? "";
        string vars = p?.VarsLower ?? "";
        bool gainsBlock = p?.GainsBlock ?? false;
        bool isBasic = p?.IsBasic ?? (id == "STRIKE" || id == "DEFEND" || id.StartsWith("STRIKE_") || id.StartsWith("DEFEND_"));
        if (isBasic) return 0f;

        string arch = archetype!.Trim().ToUpperInvariant();
        switch (arch)
        {
            case "BLOCK":
                if (id.Contains("BARRICADE") || id.Contains("ENTRENCH") || id.Contains("BODY_SLAM")
                    || id.Contains("JUGGERNAUT") || id.Contains("METALLICIZE") || id.Contains("IMPERVIOUS")
                    || id.Contains("SHIELD") || id.Contains("FORTRESS") || id.Contains("BULWARK")
                    || text.Contains("equal to your [gold]block[/gold]") || text.Contains("lose [gold]block[/gold]")
                    || text.Contains("double your [gold]block[/gold]") || text.Contains("whenever you gain [gold]block[/gold]"))
                    return 1.0f;
                if (gainsBlock || text.Contains("[gold]block[/gold]")) return 0.55f;
                return 0f;

            case "STRENGTH":
                if (id.Contains("DEMON_FORM") || id.Contains("LIMIT_BREAK") || id.Contains("INFLAME")
                    || id.Contains("SPOT_WEAKNESS") || id.Contains("HEAVY_BLADE") || id.Contains("RUPTURE")
                    || id.Contains("FLEX") || id.Contains("SWORD_BOOMERANG") || id.Contains("WHIRLWIND")
                    || id.Contains("PUMMEL") || id.Contains("TWIN_STRIKE") || text.Contains("[gold]strength[/gold]"))
                    return 1.0f;
                if (text.Contains("times") && (p?.CardType == "Attack" || card.Type == CardType.Attack))
                    return 0.55f;
                return 0f;

            case "EXHAUST":
                if (id.Contains("FEEL_NO_PAIN") || id.Contains("DARK_EMBRACE") || id.Contains("CORRUPTION")
                    || id.Contains("FIEND_FIRE") || id.Contains("SECOND_WIND") || id.Contains("TRUE_GRIT")
                    || id.Contains("BURNING_PACT") || id.Contains("EXHUME") || id.Contains("SENTINEL")
                    || text.Contains("[gold]exhaust[/gold]") || text.Contains("[gold]exhausted[/gold]")
                    || text.Contains("[gold]exhaust pile[/gold]"))
                    return 1.0f;
                if (kws.Contains("exhaust")) return 0.55f;
                return 0f;

            case "VULNERABLE":
                if (id.Contains("SHOCKWAVE") || id.Contains("UPPERCUT") || id.Contains("THUNDERCLAP")
                    || id.Contains("DROPKICK") || id.Contains("TERROR") || id.Contains("BASH")
                    || text.Contains("[gold]vulnerable[/gold]"))
                    return 1.0f;
                return 0f;

            case "POISON":
                if (id.Contains("POISON") || id.Contains("CATALYST") || id.Contains("NOXIOUS")
                    || id.Contains("FLASK") || id.Contains("CORPSE_EXPLOSION") || id.Contains("ENVENOM")
                    || id.Contains("CRIB") || text.Contains("[gold]poison[/gold]") || vars.Contains("poison"))
                    return 1.0f;
                return 0f;

            case "SHIV":
                if (id.Contains("SHIV") || id.Contains("ACCURACY") || id.Contains("INFINITE_BLADES")
                    || id.Contains("BLADE_DANCE") || id.Contains("CLOAK_AND_DAGGER") || id.Contains("FINISHER")
                    || id.Contains("STORM_OF_STEEL") || id.Contains("AFTER_IMAGE")
                    || text.Contains("shiv"))
                    return 1.0f;
                return 0f;

            case "DISCARD":
                if (id.Contains("ACROBATICS") || id.Contains("TACTICIAN") || id.Contains("REFLEX")
                    || id.Contains("GAMBLE") || id.Contains("PREPARED") || id.Contains("EVISCERATE")
                    || id.Contains("DAGGER_THROW") || id.Contains("TOOLS_OF_THE_TRADE") || id.Contains("CONCENTRATE")
                    || kws.Contains("sly") || text.Contains("discard"))
                    return 1.0f;
                return 0f;

            case "DEFENSE":
                if (id.Contains("FOOTWORK") || id.Contains("BLUR") || id.Contains("AFTER_IMAGE")
                    || id.Contains("WRAITH_FORM") || id.Contains("LEG_SWEEP") || id.Contains("MALAISE")
                    || id.Contains("PIERCING_WAIL") || text.Contains("[gold]dexterity[/gold]")
                    || text.Contains("[gold]weak[/gold]"))
                    return 1.0f;
                if (gainsBlock || text.Contains("[gold]block[/gold]") || kws.Contains("retain")) return 0.55f;
                return 0f;

            case "FROST":
                if (id.Contains("FROST") || id.Contains("GLACIER") || id.Contains("COOLHEADED")
                    || id.Contains("COLD_SNAP") || id.Contains("BLIZZARD") || id.Contains("CHILL")
                    || id.Contains("DEFRAGMENT") || id.Contains("BIASED_COGNITION") || id.Contains("CAPACITOR")
                    || text.Contains("[gold]frost[/gold]") || text.Contains("[gold]focus[/gold]"))
                    return 1.0f;
                if (text.Contains("[gold]orb slot[/gold]") || text.Contains("[gold]evoke[/gold]")) return 0.55f;
                return 0f;

            case "LIGHTNING":
                if (id.Contains("LIGHTNING") || id.Contains("ELECTRODYNAMICS") || id.Contains("TEMPEST")
                    || id.Contains("STATIC_DISCHARGE") || id.Contains("STORM") || id.Contains("THUNDER")
                    || id.Contains("DEFRAGMENT") || id.Contains("BIASED_COGNITION")
                    || text.Contains("[gold]lightning[/gold]") || text.Contains("[gold]focus[/gold]"))
                    return 1.0f;
                if (text.Contains("[gold]channel[/gold]") || text.Contains("[gold]evoke[/gold]")) return 0.50f;
                return 0f;

            case "DARK":
                if (id.Contains("DARK") || id.Contains("DOOM_AND_GLOOM") || id.Contains("RECURSION")
                    || id.Contains("LOOP") || id.Contains("MULTI_CAST") || id.Contains("DUALCAST")
                    || text.Contains("[gold]dark[/gold]"))
                    return 1.0f;
                if (text.Contains("[gold]evoke[/gold]") || text.Contains("[gold]focus[/gold]")) return 0.55f;
                return 0f;

            case "0-COST":
                if (id.Contains("CLAW") || id.Contains("ALL_FOR_ONE") || id.Contains("SCRAPE")
                    || id.Contains("REPROGRAM") || id.Contains("FTL") || id.Contains("GO_FOR_THE_EYES")
                    || id.Contains("BEAM_CELL") || id.Contains("STEAM_BARRIER") || id.Contains("HOLOGRAM")
                    || text.Contains("0 cost") || text.Contains("cost 0"))
                    return 1.0f;
                if (p != null && p.EnergyCost == 0 && !p.IsBasic) return 0.70f;
                return 0f;

            case "OSTY":
                if (id.Contains("OSTY") || id.Contains("SUMMON") || text.Contains("[gold]osty[/gold]")
                    || text.Contains("[gold]summon[/gold]") || vars.Contains("summon"))
                    return 1.0f;
                return 0f;

            case "DOOM":
                if (id.Contains("DOOM") || text.Contains("[gold]doom[/gold]") || vars.Contains("doom"))
                    return 1.0f;
                return 0f;

            case "SOUL":
                if (id.Contains("SOUL") || text.Contains("[gold]soul[/gold]") || kws.Contains("ethereal")
                    || text.Contains("[gold]ethereal[/gold]") || text.Contains("[gold]exhaust[/gold]"))
                    return 1.0f;
                return 0f;

            case "FORGE":
                if (id.Contains("FORGE") || id.Contains("SOVEREIGN") || text.Contains("[gold]forge[/gold]")
                    || text.Contains("[gold]sovereign blade[/gold]") || text.Contains("[gold]upgrade[/gold]"))
                    return 1.0f;
                return 0f;

            case "STARS":
                if (id.Contains("STAR") || (p != null && p.StarCost > 0) || text.Contains("star"))
                    return 1.0f;
                return 0f;

            case "ARROWS":
                if (id.Contains("ARROW") || id.Contains("SHOOT") || id.Contains("AIM") || id.Contains("IMPALE")
                    || text.Contains("[gold]shoot[/gold]") || text.Contains("[gold]arrow[/gold]")
                    || text.Contains("[gold]aim[/gold]") || text.Contains("[gold]impaled[/gold]"))
                    return 1.0f;
                return 0f;

            case "MELODY":
                if (id.Contains("MELODY") || id.Contains("JOY") || id.Contains("SADNESS") || id.Contains("STRETCH")
                    || text.Contains("[gold]melody[/gold]") || text.Contains("[gold]joy[/gold]")
                    || text.Contains("[gold]sadness[/gold]") || text.Contains("[gold]stretch[/gold]"))
                    return 1.0f;
                return 0f;

            default:
                return 0f;
        }
    }

    public static float ScoreRelicMatch(RelicModel? relic, string? archetype)
    {
        if (relic == null || !IsActive(archetype)) return 0f;
        string id = relic.Id.Entry.ToUpperInvariant();
        string desc = "";
        try { desc = (relic.Description?.GetFormattedText() ?? "").ToLowerInvariant(); } catch { }
        string arch = archetype!.Trim().ToUpperInvariant();

        return arch switch
        {
            "BLOCK" or "DEFENSE" => (desc.Contains("block") || desc.Contains("dexterity") || id.Contains("ANCHOR") || id.Contains("CALIPER") || id.Contains("HORN") || id.Contains("CAPTAIN") || id.Contains("ORICHALCUM")) ? 1.0f : 0f,
            "STRENGTH" => (desc.Contains("strength") || id.Contains("VAJRA") || id.Contains("GIRYA") || id.Contains("SHURIKEN") || id.Contains("RED_SKULL") || id.Contains("BRIMSTONE")) ? 1.0f : 0f,
            "EXHAUST" => (desc.Contains("exhaust") || id.Contains("DEAD_BRANCH") || id.Contains("CHARON")) ? 1.0f : 0f,
            "VULNERABLE" => (desc.Contains("vulnerable") || id.Contains("PAPER_PHROG") || id.Contains("BAG_OF_MARBLES")) ? 1.0f : 0f,
            "POISON" => (desc.Contains("poison") || id.Contains("SNECKO_SKULL") || id.Contains("SPECIMEN") || id.Contains("FUNNEL")) ? 1.0f : 0f,
            "SHIV" => (desc.Contains("shiv") || id.Contains("WRIST_BLADE") || id.Contains("SHURIKEN") || id.Contains("KUNAI") || id.Contains("ORNAMENTAL_FAN")) ? 1.0f : 0f,
            "DISCARD" => (desc.Contains("discard") || id.Contains("TOUGH_BANDAGES") || id.Contains("TINGSHA") || id.Contains("HOVERING_KITE")) ? 1.0f : 0f,
            "FROST" => (desc.Contains("frost") || desc.Contains("focus") || desc.Contains("orb") || id.Contains("FROZEN_CORE") || id.Contains("DATA_DISK") || id.Contains("INSERTER")) ? 1.0f : 0f,
            "LIGHTNING" => (desc.Contains("lightning") || desc.Contains("focus") || desc.Contains("orb") || id.Contains("CRACKED_CORE") || id.Contains("DATA_DISK") || id.Contains("CABLES")) ? 1.0f : 0f,
            "DARK" => (desc.Contains("dark") || desc.Contains("evoke") || desc.Contains("orb") || id.Contains("SYMBIOTIC") || id.Contains("CABLES")) ? 1.0f : 0f,
            "0-COST" => (desc.Contains("0") || id.Contains("SHURIKEN") || id.Contains("KUNAI") || id.Contains("ORNAMENTAL_FAN") || id.Contains("UNCEASING")) ? 1.0f : 0f,
            "OSTY" => (desc.Contains("osty") || desc.Contains("summon")) ? 1.0f : 0f,
            "DOOM" => desc.Contains("doom") ? 1.0f : 0f,
            "SOUL" => (desc.Contains("soul") || desc.Contains("ethereal") || desc.Contains("exhaust")) ? 1.0f : 0f,
            "FORGE" => (desc.Contains("forge") || desc.Contains("sovereign") || desc.Contains("upgrade")) ? 1.0f : 0f,
            "STARS" => desc.Contains("star") ? 1.0f : 0f,
            "ARROWS" => (desc.Contains("arrow") || desc.Contains("shoot") || desc.Contains("aim") || desc.Contains("impale")) ? 1.0f : 0f,
            "MELODY" => (desc.Contains("melody") || desc.Contains("joy") || desc.Contains("sadness")) ? 1.0f : 0f,
            _ => 0f,
        };
    }

    public static float[]? BuildCardRewardBiases(IReadOnlyList<LegalAction> actions, CardReward reward, string? archetype)
    {
        if (!IsActive(archetype) || actions.Count == 0) return null;
        float[] biases = new float[actions.Count];
        bool any = false;
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            if (a.Verb == Verb.PickOfferCard && a.Source.Index >= 0 && a.Source.Index < reward._cards.Count)
            {
                float s = ScoreCardMatch(reward._cards[a.Source.Index].Card, archetype);
                if (s > 0f)
                {
                    biases[i] = s >= 0.9f ? CoreCardBias : SupportCardBias;
                    any = true;
                }
            }
        }
        return any ? biases : null;
    }

    public static float[]? BuildShopBiases(IReadOnlyList<LegalAction> actions, string? archetype)
    {
        if (!IsActive(archetype) || actions.Count == 0) return null;
        float[] biases = new float[actions.Count];
        bool any = false;
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            if (a.Verb != Verb.ChooseOption) continue;
            if (a.Source.Object is MerchantCardEntry ce && ce.CreationResult != null)
            {
                float s = ScoreCardMatch(ce.CreationResult.Card, archetype);
                if (s > 0f)
                {
                    biases[i] = s >= 0.9f ? CoreCardBias : SupportCardBias;
                    any = true;
                }
            }
            else if (a.Source.Object is MerchantRelicEntry re && re.Model != null)
            {
                float s = ScoreRelicMatch(re.Model, archetype);
                if (s > 0f)
                {
                    biases[i] = RelicBias;
                    any = true;
                }
            }
        }
        return any ? biases : null;
    }

    public static float[]? BuildCardSelectBiases(IReadOnlyList<LegalAction> actions, string? promptKind, string? archetype)
    {
        if (!IsActive(archetype) || actions.Count == 0 || string.IsNullOrEmpty(promptKind)) return null;
        bool isUpgrade = promptKind.Contains("Upgrade", StringComparison.OrdinalIgnoreCase)
            || promptKind.Contains("ChooseACard", StringComparison.OrdinalIgnoreCase);
        bool isRemoval = promptKind.Contains("Removal", StringComparison.OrdinalIgnoreCase)
            || promptKind.Contains("Transform", StringComparison.OrdinalIgnoreCase);
        if (!isUpgrade && !isRemoval) return null;

        float[] biases = new float[actions.Count];
        bool any = false;
        for (int i = 0; i < actions.Count; i++)
        {
            if (actions[i].Source.Object is CardModel card)
            {
                float s = ScoreCardMatch(card, archetype);
                if (s > 0f)
                {
                    biases[i] = isUpgrade ? (s >= 0.9f ? UpgradeBias : UpgradeBias * 0.55f) : (RemovalProtectBias * s);
                    any = true;
                }
            }
        }
        return any ? biases : null;
    }
}
