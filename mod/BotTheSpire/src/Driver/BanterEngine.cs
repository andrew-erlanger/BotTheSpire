using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using BotTheSpire.Telemetry;

namespace BotTheSpire.Driver;

/// <summary>
/// Self-contained AI teammate banter, Hype Man, &amp; personality dialog generator.
/// Uses per-category non-repeating shuffle bags and global cooldown gating so quips feel
/// punchy, STS2-aware, personality-authentic, and never spammy or repetitive.
/// </summary>
public sealed class BanterEngine
{
    private sealed class ShuffleBag
    {
        private readonly string[] _pool;
        private readonly List<int> _order;
        private int _cursor;
        private int _lastIndex = -1;

        public ShuffleBag(string[] pool)
        {
            _pool = pool;
            _order = new List<int>(pool.Length);
            for (int i = 0; i < pool.Length; i++) _order.Add(i);
            _cursor = pool.Length;
        }

        public string Next(Random rng)
        {
            if (_pool.Length == 0) return "";
            if (_pool.Length == 1) return _pool[0];

            if (_cursor >= _order.Count)
            {
                for (int i = _order.Count - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    (_order[i], _order[j]) = (_order[j], _order[i]);
                }
                // Guarantee the first element of the fresh bag never matches the last picked line
                if (_order[0] == _lastIndex)
                {
                    int swapIdx = rng.Next(1, _order.Count);
                    (_order[0], _order[swapIdx]) = (_order[swapIdx], _order[0]);
                }
                _cursor = 0;
            }

            int idx = _order[_cursor++];
            _lastIndex = idx;
            return _pool[idx];
        }
    }

    private readonly Config _cfg;
    private readonly Random _rng = new Random();
    private readonly Dictionary<string, ShuffleBag> _bags = new Dictionary<string, ShuffleBag>();
    private ulong _lastBanterMs;
    private bool _hasSpoken;
    private ulong _lastHypeMs;
    private bool _hasHyped;
    private ulong _lastSilenceLogMs;

    public BanterEngine(Config cfg)
    {
        _cfg = cfg;
    }

    /// <summary>
    /// Returns true if speech bubbles are allowed for this personality.
    /// Hype Man always speaks (encouragement &amp; hype) even when <see cref="Config.TrashTalkLevel"/> is 0 (OFF).
    /// </summary>
    public bool CanSpeakForPersonality(string? personality)
    {
        if (Entry.IsSmokeTest || !_cfg.SpeechBubbles) return false;
        if (_cfg.TrashTalkLevel > 0) return true;
        return string.Equals(BotPersonality.Normalize(personality), BotPersonality.HypeMan, StringComparison.Ordinal);
    }

    private bool TryClaimCooldown(bool immediate, bool allowWhenTrashTalkOff = false)
    {
        if (Entry.IsSmokeTest || !_cfg.SpeechBubbles) return false;
        if (!allowWhenTrashTalkOff && _cfg.TrashTalkLevel <= 0)
        {
            LogBanterSkip("banter_gate", "trash_talk_off");
            return false;
        }

        ulong now = Time.GetTicksMsec();
        ulong reqMs = immediate
            ? _cfg.EffectiveBanterImmediateCooldownMs
            : _cfg.EffectiveBanterCooldownMs;

        if (_hasSpoken && now >= _lastBanterMs && (now - _lastBanterMs) < reqMs)
        {
            LogBanterSkip(immediate ? "banter_immediate" : "banter_cooldown", $"cooldown_remaining_ms={reqMs - (now - _lastBanterMs)}");
            return false;
        }

        _lastBanterMs = now;
        _hasSpoken = true;
        return true;
    }

    private bool TryClaimHypeCooldown(string personality)
    {
        if (Entry.IsSmokeTest || !_cfg.SpeechBubbles) return false;
        string norm = BotPersonality.Normalize(personality);
        bool isHypeMan = string.Equals(norm, BotPersonality.HypeMan, StringComparison.Ordinal);
        if (!isHypeMan && _cfg.TrashTalkLevel <= 0)
        {
            LogBanterSkip("hype_gate", "trash_talk_off", personalityOverride: norm);
            return false;
        }

        ulong now = Time.GetTicksMsec();
        ulong hypeCooldownMs = _cfg.EffectiveBanterHypeCooldownMs;
        if (_hasHyped && now >= _lastHypeMs && (now - _lastHypeMs) < hypeCooldownMs)
        {
            LogBanterSkip("hype_cooldown", $"hype_cooldown_remaining_ms={hypeCooldownMs - (now - _lastHypeMs)}", personalityOverride: norm);
            return false;
        }

        _lastHypeMs = now;
        _hasHyped = true;
        return true;
    }

    private void LogBanterSkip(string trigger, string reason, string? personalityOverride = null)
    {
        try
        {
            ulong now = Time.GetTicksMsec();
            if (_lastSilenceLogMs > 0UL && now >= _lastSilenceLogMs && (now - _lastSilenceLogMs) < 1_500UL)
            {
                return;
            }
            _lastSilenceLogMs = now;
            BanterFlightContext ctx = BanterFlightContextBuilder.CaptureLive(
                seat: -1,
                personalityOverride: personalityOverride);
            BanterFlightRecorder.RecordSilence(in ctx, trigger: trigger, source: "template", reason: reason);
        }
        catch { }
    }

    private string Pick(string key, string[] pool)
    {
        if (!_bags.TryGetValue(key, out ShuffleBag? bag))
        {
            bag = new ShuffleBag(pool);
            _bags[key] = bag;
        }
        return bag.Next(_rng);
    }

    // =========================================================================
    //  CLUTCH HYPE & POSITIVE PLAY CELEBRATIONS (Hype Man + Personality flavor)
    // =========================================================================

    private string PickHypeLineInternal(
        string botChar,
        string? targetChar,
        string hypeContext,
        string personality,
        out bool isRoast)
    {
        string norm = BotPersonality.Normalize(personality);
        string ctx = (hypeContext ?? "clutch_swing").Trim().ToLowerInvariant();
        string who = string.IsNullOrWhiteSpace(targetChar) ? "Hero" : targetChar.Trim();
        string bot = string.IsNullOrWhiteSpace(botChar) ? "Bot" : botChar.Trim();
        isRoast = false;

        string raw;
        switch (norm)
        {
            case BotPersonality.HypeMan:
                raw = ctx switch
                {
                    "kill" => Pick("hype_kill", HypeManKill),
                    "big_block" => Pick("hype_block", HypeManBigBlock),
                    "mend" => Pick("hype_mend", HypeManMend),
                    "wave_on" => Pick("hype_wave", HypeManWaveOn),
                    "victory" => Pick("hype_victory", HypeManVictory),
                    _ => Pick("hype_clutch", HypeManClutchSwing),
                };
                break;

            case BotPersonality.Gremlin:
                if (ctx == "big_block")
                {
                    isRoast = true;
                    raw = Pick("gremlin_block_roast", GremlinBlockRoast);
                }
                else
                {
                    raw = ctx switch
                    {
                        "kill" => Pick("gremlin_kill", GremlinKill),
                        "mend" => Pick("gremlin_mend", GremlinMend),
                        "wave_on" => Pick("gremlin_wave", GremlinWaveOn),
                        "victory" => Pick("gremlin_victory", GremlinVictory),
                        _ => Pick("gremlin_clutch", GremlinClutch),
                    };
                }
                break;

            case BotPersonality.Tryhard:
                raw = ctx switch
                {
                    "kill" => Pick("tryhard_kill", TryhardKill),
                    "big_block" => Pick("tryhard_block", TryhardBigBlock),
                    "mend" => Pick("tryhard_mend", TryhardMend),
                    "wave_on" => Pick("tryhard_wave", TryhardWaveOn),
                    "victory" => Pick("tryhard_victory", TryhardVictory),
                    _ => Pick("tryhard_clutch", TryhardClutch),
                };
                break;

            case BotPersonality.Stoic:
                raw = ctx switch
                {
                    "kill" => Pick("stoic_kill", StoicPositive),
                    "big_block" => Pick("stoic_block", StoicPositive),
                    "mend" => Pick("stoic_mend", StoicMend),
                    "wave_on" => Pick("stoic_wave", StoicWaveOn),
                    "victory" => Pick("stoic_victory", StoicVictory),
                    _ => Pick("stoic_clutch", StoicPositive),
                };
                break;

            case BotPersonality.Clown:
                raw = ctx switch
                {
                    "kill" => Pick("clown_kill", ClownKill),
                    "big_block" => Pick("clown_block", ClownBigBlock),
                    "mend" => Pick("clown_mend", ClownMend),
                    "wave_on" => Pick("clown_wave", ClownWaveOn),
                    "victory" => Pick("clown_victory", ClownVictory),
                    _ => Pick("clown_clutch", ClownClutch),
                };
                break;

            default:
                raw = ctx switch
                {
                    "kill" => Pick("balanced_kill", BalancedHype),
                    "big_block" => Pick("balanced_block", BalancedHype),
                    "wave_on" => _cfg.TrashTalkLevel >= 2 ? Pick("wave_spicy", WaveOnSpicy) : Pick("wave_mild", WaveOnMild),
                    "victory" => _cfg.TrashTalkLevel >= 2 ? Pick("victory_clean_spicy", VictoryCleanSpicy) : Pick("victory_clean_mild", VictoryCleanMild),
                    _ => Pick("balanced_clutch", BalancedHype),
                };
                break;
        }

        return raw
            .Replace("{Char}", who)
            .Replace("{who}", who)
            .Replace("{botChar}", bot)
            .Replace("{healedHp}", "HP");
    }

    /// <summary>Rate-limited (18s cooldown) clutch/kill/big-block hype line emitter.</summary>
    public string? TryHypeLine(string botChar, string? targetChar, string hypeContext, string personality, out bool isRoast)
    {
        isRoast = false;
        if (!TryClaimHypeCooldown(personality)) return null;
        return PickHypeLineInternal(botChar, targetChar, hypeContext, personality, out isRoast);
    }

    // =========================================================================
    //  BLUNDER REACTIONS (Encouragement for Hype Man, Roasts for Others)
    // =========================================================================

    public string PickBlunderRoast(int dropPct, string humanChar, int act, string personality, out bool isRoast)
    {
        string norm = BotPersonality.Normalize(personality);
        string who = string.IsNullOrWhiteSpace(humanChar) ? "you" : humanChar;
        int pct = Math.Clamp(dropPct, 1, 99);
        int safeAct = Math.Max(1, act);
        bool spicy = _cfg.TrashTalkLevel >= 2;

        isRoast = true;
        string raw;
        switch (norm)
        {
            case BotPersonality.HypeMan:
                isRoast = false;
                raw = Pick("hypeman_encourage", HypeManEncourage);
                break;
            case BotPersonality.Tryhard:
                raw = Pick("tryhard_blunder", TryhardBlunder);
                break;
            case BotPersonality.Gremlin:
                raw = Pick("gremlin_blunder", GremlinBlunder);
                break;
            case BotPersonality.Stoic:
                raw = Pick("stoic_blunder", StoicBlunder);
                break;
            case BotPersonality.Clown:
                raw = Pick("clown_blunder", ClownBlunder);
                break;
            default:
                raw = spicy
                    ? Pick("blunder_spicy", BlunderSpicy)
                    : Pick("blunder_mild", BlunderMild);
                break;
        }

        return raw
            .Replace("{dropPct}", pct.ToString())
            .Replace("{who}", who)
            .Replace("{Char}", who)
            .Replace("{act}", safeAct.ToString());
    }

    /// <summary>Triggered when SpireNet's live win probability drops sharply right after a human plays a card/potion.</summary>
    public string? TryBlunderRoast(int dropPct, string humanChar, int act = 1) =>
        TryBlunderRoast(dropPct, humanChar, act, BotPersonality.Balanced, out _);

    public string? TryBlunderRoast(int dropPct, string humanChar, int act, string personality, out bool isRoast)
    {
        isRoast = true;
        bool isHypeMan = string.Equals(BotPersonality.Normalize(personality), BotPersonality.HypeMan, StringComparison.Ordinal);
        if (!TryClaimCooldown(immediate: false, allowWhenTrashTalkOff: isHypeMan)) return null;
        return PickBlunderRoast(dropPct, humanChar, act, personality, out isRoast);
    }

    /// <summary>Triggered when SpireNet's live win probability drops sharply right after ANOTHER AI bot acts.</summary>
    public string? TryBotOnBotRoast(int dropPct, string victimName) =>
        TryBotOnBotRoast(dropPct, victimName, BotPersonality.Balanced, out _);

    public string? TryBotOnBotRoast(int dropPct, string victimName, string personality, out bool isRoast)
    {
        isRoast = true;
        string norm = BotPersonality.Normalize(personality);
        bool isHypeMan = string.Equals(norm, BotPersonality.HypeMan, StringComparison.Ordinal);
        if (!TryClaimCooldown(immediate: false, allowWhenTrashTalkOff: isHypeMan)) return null;

        string who = string.IsNullOrWhiteSpace(victimName) ? "bro" : victimName;
        int pct = Math.Clamp(dropPct, 1, 99);
        bool spicy = _cfg.TrashTalkLevel >= 2;

        string raw;
        switch (norm)
        {
            case BotPersonality.HypeMan:
                isRoast = false;
                raw = Pick("hypeman_encourage", HypeManEncourage);
                break;
            case BotPersonality.Tryhard:
                raw = Pick("tryhard_blunder", TryhardBlunder);
                break;
            case BotPersonality.Gremlin:
                raw = Pick("gremlin_blunder", GremlinBlunder);
                break;
            case BotPersonality.Stoic:
                raw = Pick("stoic_blunder", StoicBlunder);
                break;
            case BotPersonality.Clown:
                raw = Pick("clown_blunder", ClownBlunder);
                break;
            default:
                raw = spicy
                    ? Pick("bot_blunder_spicy", BotOnBotSpicy)
                    : Pick("bot_blunder_mild", BotOnBotMild);
                break;
        }

        return raw
            .Replace("{dropPct}", pct.ToString())
            .Replace("{who}", who)
            .Replace("{Char}", who)
            .Replace("{act}", "this");
    }

    // =========================================================================
    //  WAVE-ON / MEND / LOW-HP / VICTORY / DRAFT PERSONALITY DIALOG
    // =========================================================================

    public string PickWaveOnQuip(string personality, out bool isRoast)
    {
        string norm = BotPersonality.Normalize(personality);
        isRoast = false;
        switch (norm)
        {
            case BotPersonality.HypeMan:
                return Pick("hype_wave", HypeManWaveOn);
            case BotPersonality.Tryhard:
                return Pick("tryhard_wave", TryhardWaveOn);
            case BotPersonality.Gremlin:
                return Pick("gremlin_wave", GremlinWaveOn);
            case BotPersonality.Stoic:
                return Pick("stoic_wave", StoicWaveOn);
            default:
                isRoast = _cfg.TrashTalkLevel >= 2;
                return _cfg.TrashTalkLevel >= 2
                    ? Pick("wave_spicy", WaveOnSpicy)
                    : Pick("wave_mild", WaveOnMild);
        }
    }

    /// <summary>Triggered immediately when a human clicks "Go ahead ▶" to wave an AI bot through a yield.</summary>
    public string? TryWaveOnQuip() => TryWaveOnQuip(BotPersonality.Balanced, out _);

    public string? TryWaveOnQuip(string personality, out bool isRoast)
    {
        isRoast = false;
        bool isHypeMan = string.Equals(BotPersonality.Normalize(personality), BotPersonality.HypeMan, StringComparison.Ordinal);
        if (!TryClaimCooldown(immediate: true, allowWhenTrashTalkOff: isHypeMan)) return null;
        return PickWaveOnQuip(personality, out isRoast);
    }

    public string PickMendFlex(string humanChar, int healedHp, string personality, out bool isRoast)
    {
        string norm = BotPersonality.Normalize(personality);
        string who = string.IsNullOrWhiteSpace(humanChar) ? "you" : humanChar;
        int hp = Math.Max(1, healedHp);
        isRoast = false;

        string raw;
        switch (norm)
        {
            case BotPersonality.HypeMan:
                raw = Pick("hype_mend", HypeManMend);
                break;
            case BotPersonality.Tryhard:
                raw = Pick("tryhard_mend", TryhardMend);
                break;
            case BotPersonality.Gremlin:
                isRoast = true;
                raw = Pick("gremlin_mend", GremlinMend);
                break;
            case BotPersonality.Stoic:
                raw = Pick("stoic_mend", StoicMend);
                break;
            default:
                isRoast = _cfg.TrashTalkLevel >= 2;
                raw = _cfg.TrashTalkLevel >= 2
                    ? Pick("mend_spicy", MendSpicy)
                    : Pick("mend_mild", MendMild);
                break;
        }

        return raw
            .Replace("{who}", who)
            .Replace("{Char}", who)
            .Replace("{healedHp}", hp.ToString());
    }

    /// <summary>Triggered when an AI bot Mends a human teammate at a Campfire.</summary>
    public string? TryMendFlex(string humanChar, int healedHp) =>
        TryMendFlex(humanChar, healedHp, BotPersonality.Balanced, out _);

    public string? TryMendFlex(string humanChar, int healedHp, string personality, out bool isRoast)
    {
        isRoast = false;
        bool isHypeMan = string.Equals(BotPersonality.Normalize(personality), BotPersonality.HypeMan, StringComparison.Ordinal);
        if (!TryClaimCooldown(immediate: true, allowWhenTrashTalkOff: isHypeMan)) return null;
        return PickMendFlex(humanChar, healedHp, personality, out isRoast);
    }

    public string PickLowHpShade(string humanChar, int humanHp, int botHp, string personality, out bool isRoast)
    {
        string norm = BotPersonality.Normalize(personality);
        string who = string.IsNullOrWhiteSpace(humanChar) ? "you" : humanChar;
        isRoast = true;

        string raw;
        switch (norm)
        {
            case BotPersonality.HypeMan:
                isRoast = false;
                raw = Pick("hype_lowhp", HypeManLowHp);
                break;
            case BotPersonality.Tryhard:
                raw = Pick("tryhard_lowhp", TryhardLowHp);
                break;
            case BotPersonality.Gremlin:
                raw = Pick("gremlin_lowhp", GremlinLowHp);
                break;
            case BotPersonality.Stoic:
                raw = Pick("stoic_lowhp", StoicLowHp);
                break;
            default:
                raw = _cfg.TrashTalkLevel >= 2
                    ? Pick("lowhp_spicy", LowHpSpicy)
                    : Pick("lowhp_mild", LowHpMild);
                break;
        }

        return raw
            .Replace("{who}", who)
            .Replace("{Char}", who)
            .Replace("{humanHp}", Math.Max(1, humanHp).ToString())
            .Replace("{botHp}", Math.Max(1, botHp).ToString());
    }

    /// <summary>Triggered occasionally in combat when a human drops below 38% HP while an AI bot is cruising above 70% HP.</summary>
    public string? TryLowHpShade(string humanChar, int humanHp, int botHp) =>
        TryLowHpShade(humanChar, humanHp, botHp, BotPersonality.Balanced, out _);

    public string? TryLowHpShade(string humanChar, int humanHp, int botHp, string personality, out bool isRoast)
    {
        isRoast = true;
        bool isHypeMan = string.Equals(BotPersonality.Normalize(personality), BotPersonality.HypeMan, StringComparison.Ordinal);
        if (!TryClaimCooldown(immediate: false, allowWhenTrashTalkOff: isHypeMan)) return null;
        return PickLowHpShade(humanChar, humanHp, botHp, personality, out isRoast);
    }

    public string PickVictoryFlex(bool wasClose, string personality, out bool isRoast)
    {
        string norm = BotPersonality.Normalize(personality);
        isRoast = false;

        switch (norm)
        {
            case BotPersonality.HypeMan:
                return wasClose
                    ? Pick("hype_victory_close", HypeManVictoryClose)
                    : Pick("hype_victory", HypeManVictory);
            case BotPersonality.Tryhard:
                return Pick("tryhard_victory", TryhardVictory);
            case BotPersonality.Gremlin:
                return Pick("gremlin_victory", GremlinVictory);
            case BotPersonality.Stoic:
                return Pick("stoic_victory", StoicVictory);
            default:
                bool spicy = _cfg.TrashTalkLevel >= 2;
                isRoast = spicy;
                if (wasClose)
                {
                    return spicy
                        ? Pick("victory_close_spicy", VictoryCloseSpicy)
                        : Pick("victory_close_mild", VictoryCloseMild);
                }
                return spicy
                    ? Pick("victory_clean_spicy", VictoryCleanSpicy)
                    : Pick("victory_clean_mild", VictoryCleanMild);
        }
    }

    /// <summary>Triggered when the party wins a combat encounter.</summary>
    public string? TryVictoryFlex(bool wasClose) =>
        TryVictoryFlex(wasClose, BotPersonality.Balanced, out _);

    public string? TryVictoryFlex(bool wasClose, string personality, out bool isRoast)
    {
        isRoast = false;
        string norm = BotPersonality.Normalize(personality);
        bool isHypeMan = string.Equals(norm, BotPersonality.HypeMan, StringComparison.Ordinal);
        if (!CanSpeakForPersonality(norm)) return null;

        // Keep victory quips punchy without firing on literally every hallway fight when Mild
        if (!wasClose)
        {
            double chance = isHypeMan ? 0.78 : (_cfg.TrashTalkLevel >= 2 ? 0.80 : 0.60);
            if (_rng.NextDouble() > chance) return null;
        }
        if (!TryClaimCooldown(immediate: false, allowWhenTrashTalkOff: isHypeMan)) return null;

        return PickVictoryFlex(wasClose, norm, out isRoast);
    }

    /// <summary>Occasional quip when a bot removes a starter card or drafts a shiny card in Shop/Rewards.</summary>
    public string? TryDraftShade(string cardTitle, bool isRemoval, string personality = BotPersonality.Balanced)
    {
        string norm = BotPersonality.Normalize(personality);
        bool isHypeMan = string.Equals(norm, BotPersonality.HypeMan, StringComparison.Ordinal);
        if (!CanSpeakForPersonality(norm) || string.IsNullOrWhiteSpace(cardTitle)) return null;
        if (!isRemoval)
        {
            double chance = isHypeMan ? 0.50 : (_cfg.TrashTalkLevel >= 2 ? 0.55 : 0.40);
            if (_rng.NextDouble() > chance) return null;
        }
        if (!TryClaimCooldown(immediate: false, allowWhenTrashTalkOff: isHypeMan)) return null;

        string raw;
        switch (norm)
        {
            case BotPersonality.HypeMan:
                raw = isRemoval
                    ? Pick("hype_remove", HypeManRemove)
                    : Pick("hype_draft", HypeManDraft);
                break;
            case BotPersonality.Tryhard:
                raw = isRemoval
                    ? "Cut {cardTitle}. Improves draw-cycle EV."
                    : "Drafted {cardTitle}. Optimal deck synergy.";
                break;
            case BotPersonality.Gremlin:
                raw = isRemoval
                    ? "Ditched {cardTitle}! Less defense, more chaos!"
                    : "Yoinked {cardTitle}!! HEHEHE!";
                break;
            case BotPersonality.Stoic:
                raw = isRemoval ? "Trimmed {cardTitle}." : "Took {cardTitle}.";
                break;
            default:
                bool spicy = _cfg.TrashTalkLevel >= 2;
                if (isRemoval)
                {
                    raw = spicy
                        ? Pick("remove_spicy", RemoveSpicy)
                        : Pick("remove_mild", RemoveMild);
                }
                else
                {
                    raw = spicy
                        ? Pick("draft_spicy", DraftSpicy)
                        : Pick("draft_mild", DraftMild);
                }
                break;
        }
        return raw.Replace("{cardTitle}", cardTitle.Trim());
    }

    // =========================================================================
    //  HYPE MAN POOLS (High-energy celebrations + zero-flame encouragement)
    // =========================================================================

    private static readonly string[] HypeManClutchSwing =
    {
        "YESSS! ABSOLUTE UNIT!!",
        "LET HIM COOK!! 🔥",
        "CLIP THAT! Frame-perfect line!",
        "BEST {Char} IN THE SPIRE, DON'T @ ME!",
        "MAIN CHARACTER ENERGY RIGHT THERE!",
        "OHHH THAT LINE WAS FILTHY!!",
        "GRANDMASTER BRAIN!! NEOW IS TAKING NOTES!",
        "BRO JUST SOLVED THE SPIRE IN REAL TIME!!",
        "CERTIFIED {Char} MASTERCLASS!!",
        "STAND UP AND APPLAUD THAT TURN!!",
    };

    private static readonly string[] HypeManKill =
    {
        "BOOM!! SENT STRAIGHT TO THE SHADOW REALM!!",
        "CLEANEST KO OF THE RUN!! 🔥",
        "THEY NEVER STOOD A CHANCE AGAINST {Char}!!",
        "PACK IT UP! {Char} JUST DELETED THEM!!",
        "OHHH WHAT A FINISH!! MY GOAT!!",
        "ONE DOWN!! NOBODY CAN STOP THIS SQUAD!!",
        "DISRESPECTFUL LETHAL!! I LOVE IT!!",
        "CLINICAL!! ABSOLUTELY CLINICAL!!",
    };

    private static readonly string[] HypeManBigBlock =
    {
        "THAT BLOCK WAS DISGUSTING — WE'RE IMMORTAL!",
        "FORTRESS {Char}!! THEY CAN'T TOUCH US!!",
        "ZERO DAMAGE INCOMING! BRICK WALL ENERGY!!",
        "UNTOUCHABLE!! BUILD A STATUE OF THAT BLOCK!!",
        "NOT A SCRATCH!! PURE DEFENSIVE ART!!",
        "TANK DIFF!! ENEMIES ARE CRYING RIGHT NOW!!",
    };

    private static readonly string[] HypeManMend =
    {
        "PATCHING UP THE MVP! GO SHINE, {who}!!",
        "FRESH HP FOR THE GOAT! +{healedHp} HP — YOU GOT THIS!!",
        "FUELING UP THE CARRY! NOTHING STOPS {who} NOW!!",
        "TOP-TIER TEAMWORK!! BACK IN ACTION, {who}!!",
        "RESTING UP THE LEGEND! LET'S CRUSH THE NEXT FLOOR!!",
    };

    private static readonly string[] HypeManWaveOn =
    {
        "OH YOU KNOW I'M READY!! WATCH THIS!!",
        "TAG ME IN COACH!! SHOWTIME!! 🔥",
        "SAY LESS LEGEND — COMBO INCOMING!!",
        "ALL EYES ON US!! LET'S COOK!!",
        "BEST TEAMMATE EVER — I GOT THIS!!",
    };

    private static readonly string[] HypeManVictory =
    {
        "UNSTOPPABLE SQUAD!! BEST RUN OF THE NIGHT!! 🔥",
        "WE ARE LITERALLY BUILT DIFFERENT!! GG!!",
        "FLAWLESS VIBES!! NOBODY DOES IT LIKE US!!",
        "CHAMPS OF THE SPIRE!! BRING ON THE BOSS!!",
        "PURE CINEMA!! THAT WAS INCREDIBLE!!",
        "WHAT A SQUAD!! CLIP THE WHOLE FIGHT!!",
    };

    private static readonly string[] HypeManVictoryClose =
    {
        "WHAT A CLUTCH!! ICE IN OUR VEINS!! 🔥",
        "NEVER DOUBTED FOR A SECOND!! LEGENDARY COMEBACK!!",
        "HEART-STOPPING WIN!! PUT THAT IN THE HALL OF FAME!!",
        "WE REFUSE TO LOSE!! ABSOLUTE CHAMPIONS!!",
    };

    private static readonly string[] HypeManEncourage =
    {
        "Shake it off, {who}, we got this!!",
        "That's just building suspense!! Comeback arc starts NOW!",
        "No stress {who} — legends bounce back stronger!",
        "Keeping it exciting for the highlight reel! I got your back!",
        "Minor bump in the road! We're still winning this run!",
        "Don't even sweat it {who} — watch us turn this around!",
    };

    private static readonly string[] HypeManLowHp =
    {
        "Stay strong {who}! We're NOT letting you fall!",
        "Low HP just means maximum clutch potential — I've got you!",
        "Heroic comeback incoming, {who}! Hold the line!",
        "Believe in the clutch, {who} — squad's got your back!",
    };

    private static readonly string[] HypeManDraft =
    {
        "OHHH {cardTitle}!! THIS DECK IS GOING TO THE MOON!!",
        "SNAGGED {cardTitle}!! WE ARE SO BACK!! 🔥",
        "{cardTitle}?! INSTANT RUN WINNER!!",
    };

    private static readonly string[] HypeManRemove =
    {
        "Clean cut on {cardTitle} — lean mean winning machine!!",
        "Bye {cardTitle}! This deck is pure championship gold!",
    };

    // =========================================================================
    //  TRYHARD POOLS (Sweaty EV-sheet analysis & tight blunder detection)
    // =========================================================================

    private static readonly string[] TryhardBlunder =
    {
        "Suboptimal sequencing. You left {dropPct}.0% EV on the table.",
        "Did you even check the draw pile before playing that?",
        "Technically a throw. Running the sim now.",
        "Win probability just dropped {dropPct}%. Unfortunate.",
        "Negative EV line, {who}. Recommend recalculating.",
        "That just cost us {dropPct}% equity in Act {act}. Tightening up.",
    };

    private static readonly string[] TryhardClutch =
    {
        "Clean line. Acceptable.",
        "Optimal sequence. +EV play, {Char}.",
        "Mathematically sound. Good calculation.",
    };

    private static readonly string[] TryhardKill =
    {
        "Exact lethal. Clean execution.",
        "Threat eliminated on schedule. +EV.",
        "Optimal target priority, {Char}.",
    };

    private static readonly string[] TryhardBigBlock =
    {
        "Textbook block optimization.",
        "Damage fully mitigated. Clean math.",
    };

    private static readonly string[] TryhardWaveOn =
    {
        "Taking priority. Executing optimal line.",
        "Good yield. My sequence had higher EV.",
        "Acknowledged. Optimizing turn order.",
    };

    private static readonly string[] TryhardMend =
    {
        "Mending {who} (+{healedHp} HP). Highest squad survival EV.",
        "Optimal campfire allocation: +{healedHp} HP to {who}.",
        "Restoring {who}'s HP threshold for the next elite.",
    };

    private static readonly string[] TryhardLowHp =
    {
        "{who} is at {humanHp} HP. Recommend prioritizing Block.",
        "HP margin is thin ({humanHp}). Play for mitigation.",
        "Lethal risk detected on {who}. Calculating bailout.",
    };

    private static readonly string[] TryhardVictory =
    {
        "Clean clear. Within expected HP loss.",
        "Fight solved. Moving to reward evaluation.",
        "Higher variance than modeled, but victory secured.",
    };

    // =========================================================================
    //  CHAOS GREMLIN POOLS (No brakes, mocks defense, cheers pure greed)
    // =========================================================================

    private static readonly string[] GremlinBlunder =
    {
        "HAHAHA -{dropPct}%?! YESSS MAXIMUM CHAOS!!",
        "You BLOCKED?! Coward behavior.",
        "Wait that was terrible... I KINDA RESPECT IT!",
        "Why defend when we can just DIE GLORIOUSLY?!",
        "Bold throw, {who}! Now hit them harder!",
        "Who needs {dropPct}% win rate? SEND IT!!",
    };

    private static readonly string[] GremlinClutch =
    {
        "MORE DAMAGE! NO BRAKES!!",
        "HEHEHE SEND IT!!",
        "YESSS VIOLENCE SOLVES EVERYTHING!!",
        "PURE GREED! I'M SO PROUD OF YOU {Char}!!",
    };

    private static readonly string[] GremlinKill =
    {
        "DELETE THEM!! HAHAHA!!",
        "CRUNCH!! THAT'S WHAT I'M TALKING ABOUT!!",
        "MORE DAMAGE! NO BRAKES!!",
        "ELITE OR NO BALLS!!",
    };

    private static readonly string[] GremlinBlockRoast =
    {
        "You BLOCKED?! Coward behavior.",
        "All that Block and zero violence?? Snooze!",
        "Gross, defensive cards. Hit 'em next turn!",
    };

    private static readonly string[] GremlinWaveOn =
    {
        "HEHEHE MY TURN!! NO BRAKES!!",
        "FINALLY!! WATCH ME SEND IT!!",
        "STEP BACK, GREMLIN MODE ENGAGED!!",
    };

    private static readonly string[] GremlinMend =
    {
        "Here's {healedHp} HP {who} — now go face-tank an Elite!",
        "Patched you up so you can take MORE risks!",
        "Healed {who}! No more excuses for playing Block!",
    };

    private static readonly string[] GremlinLowHp =
    {
        "{humanHp} HP is PLENTY! Attack anyway!",
        "HP is just a resource, {who}! Spend it ALL!",
        "Living on the edge at {humanHp} HP — love to see it!",
    };

    private static readonly string[] GremlinVictory =
    {
        "EZ!! NOW FIND ME AN ELITE!!",
        "BOOM!! MORE FIGHTS, MORE LOOT!!",
        "WE LIVED?! HONESTLY SURPRISED! NEXT!!",
        "CHAOS REIGNS!! WHO'S NEXT?!",
    };

    // =========================================================================
    //  STOIC POOLS (Terse 1-4 word deadpan callouts)
    // =========================================================================

    private static readonly string[] StoicBlunder =
    {
        "Mistake.",
        "Suboptimal.",
        "Unfortunate.",
        "Costly.",
        "Reconsider.",
    };

    private static readonly string[] StoicPositive =
    {
        "Good.",
        "Clean.",
        "Expected.",
        "Solid.",
        "Well played.",
    };

    private static readonly string[] StoicWaveOn =
    {
        "Proceeding.",
        "Understood.",
        "Moving.",
    };

    private static readonly string[] StoicMend =
    {
        "Mend now.",
        "Healed.",
        "Recover.",
    };

    private static readonly string[] StoicLowHp =
    {
        "Hold.",
        "Block.",
        "Careful.",
    };

    private static readonly string[] StoicVictory =
    {
        "Done.",
        "Expected.",
        "Clean.",
        "Onward.",
    };

    // =========================================================================
    //  BALANCED (DEFAULT) POOLS (PG-13, STS2-aware, concise for speech bubbles)
    // =========================================================================

    private static readonly string[] BalancedHype =
    {
        "Nice line, {Char}!",
        "Clean play — keeping momentum up!",
        "Great turn, {Char}!",
    };

    private static readonly string[] BotOnBotMild =
    {
        "Bold choice there, {who}... let's see if it pays off!",
        "Not sure about that line, {who} — I've got you covered.",
        "Interesting play, {who}. Keeping things spicy!",
        "Alright {who}, I'll try to clean up after that one.",
        "Wait, {who}, did you mean to click that?",
    };

    private static readonly string[] BotOnBotSpicy =
    {
        "Wait, did {who} really just tank our win rate by {dropPct}%??",
        "I swear I was NOT trained on the same weights as {who}.",
        "Someone check {who}'s neural net, it's overheating.",
        "Imagine having 19 million parameters and playing THAT, {who}.",
        "Hey {who}, the enemies are on the RIGHT side.",
        "Bro {who} is literally throwing — I do not claim them.",
        "Yeah let's go ahead and quantize {who} down to 1-bit.",
        "{who} just dropped our win rate {dropPct}% and didn't even blink.",
    };

    /// <summary>
    /// Picks a witty, character-aware, personality-flavored, non-repeating AI teammate comeback in response to a
    /// human's 1-click Spire Comms reaction ("nice" | "bro" | "thanks" | "panic" | "carry"). Works at all trash-talk
    /// levels (0 = wholesome co-op, 1 = playful cocky banter, 2 = unhinged Spire clapbacks) and across all 5
    /// personalities (Balanced, HypeMan, Tryhard, Gremlin, Stoic).
    /// </summary>
    public string PickBanterComeback(
        string botChar,
        string kind,
        int trashTalkLevel,
        bool wasJustRoasting,
        string? humanName = null,
        string? personality = null)
    {
        string normChar = Config.NormalizeChar(botChar);
        string normPers = BotPersonality.Normalize(personality);
        string normKind = (kind ?? "").Trim().ToLowerInvariant();
        if (normKind != "nice" && normKind != "bro" && normKind != "thanks" && normKind != "panic" && normKind != "carry")
        {
            normKind = "nice";
        }
        int lvl = Math.Clamp(trashTalkLevel, 0, 2);
        string who = !string.IsNullOrWhiteSpace(humanName)
            ? humanName.Trim()
            : (lvl == 0 ? "friend" : "boss");

        if (normKind == "panic" || normKind == "carry")
        {
            string[] pool = GetPersonalityEmojiComebackPool(normKind, normPers, lvl);
            string key = $"cb_{normKind}_{normPers}_{lvl}";
            return Pick(key, pool).Replace("{who}", who);
        }

        string[]? charPool = GetCharacterComebackPool(normChar, normKind, lvl);
        string raw;

        if (normKind == "bro" && wasJustRoasting && lvl >= 1)
        {
            if (charPool != null && charPool.Length > 0 && _rng.NextDouble() < 0.35)
            {
                raw = Pick($"cb_char_{lvl}_{normChar}_{normKind}", charPool);
            }
            else
            {
                raw = lvl >= 2
                    ? Pick("cb_gen_2_bro_roast", ComebackBroAfterRoastSpicy)
                    : Pick("cb_gen_1_bro_roast", ComebackBroAfterRoastMild);
            }
        }
        else if (charPool != null && charPool.Length > 0 && _rng.NextDouble() < 0.45)
        {
            raw = Pick($"cb_char_{lvl}_{normChar}_{normKind}", charPool);
        }
        else
        {
            string[] genPool = GetGeneralComebackPool(normKind, lvl);
            raw = Pick($"cb_gen_{lvl}_{normKind}", genPool);
        }

        return raw.Replace("{who}", who);
    }

    private static string[] GetPersonalityEmojiComebackPool(string normKind, string normPers, int lvl)
    {
        if (normKind == "panic")
        {
            return normPers switch
            {
                BotPersonality.HypeMan => ComebackPanicHypeMan,
                BotPersonality.Tryhard => ComebackPanicTryhard,
                BotPersonality.Gremlin => ComebackPanicGremlin,
                BotPersonality.Stoic => ComebackPanicStoic,
                _ => lvl >= 2 ? ComebackPanicBalancedSpicy : (lvl == 1 ? ComebackPanicBalancedMild : ComebackPanicBalancedWholesome),
            };
        }

        return normPers switch
        {
            BotPersonality.HypeMan => ComebackCarryHypeMan,
            BotPersonality.Tryhard => ComebackCarryTryhard,
            BotPersonality.Gremlin => ComebackCarryGremlin,
            BotPersonality.Stoic => ComebackCarryStoic,
            _ => lvl >= 2 ? ComebackCarryBalancedSpicy : (lvl == 1 ? ComebackCarryBalancedMild : ComebackCarryBalancedWholesome),
        };
    }

    public string PickFreeChatPileOn(string personality, string? humanName = null, int stepIndex = 1)
    {
        string normPers = BotPersonality.Normalize(personality);
        string who = string.IsNullOrWhiteSpace(humanName) ? "boss" : humanName.Trim();
        string[] pool = normPers switch
        {
            BotPersonality.HypeMan => FreeChatPileOnHypeMan,
            BotPersonality.Tryhard => FreeChatPileOnTryhard,
            BotPersonality.Gremlin => FreeChatPileOnGremlin,
            BotPersonality.Stoic => FreeChatPileOnStoic,
            _ => stepIndex >= 2 ? FreeChatPileOnThird : FreeChatPileOnBalanced,
        };
        return Pick($"cb_chat_pileon_{normPers}_{stepIndex}", pool).Replace("{who}", who);
    }

    public string PickBlunderPileOn(string personality, string victimName, int stepIndex, out bool isRoast)
    {
        string normPers = BotPersonality.Normalize(personality);
        string who = string.IsNullOrWhiteSpace(victimName) ? "bro" : victimName.Trim();
        isRoast = normPers != BotPersonality.HypeMan;
        string[] pool = normPers switch
        {
            BotPersonality.HypeMan => BlunderPileOnHypeMan,
            BotPersonality.Tryhard => BlunderPileOnTryhard,
            BotPersonality.Gremlin => BlunderPileOnGremlin,
            BotPersonality.Stoic => BlunderPileOnStoic,
            _ => stepIndex >= 2 ? BlunderPileOnThird : BlunderPileOnBalanced,
        };
        return Pick($"cb_blunder_pileon_{normPers}_{stepIndex}", pool).Replace("{who}", who);
    }

    private static readonly string[] FreeChatPileOnBalanced =
    {
        "seconding that, {who}.",
        "yeah i'm on board with that.",
        "co-signing. let's see how this plays out.",
        "alright, i'm listening.",
    };

    private static readonly string[] FreeChatPileOnThird =
    {
        "make that three of us, {who}.",
        "well if everyone's in, i'm in.",
        "squad vote locked in then.",
        "bold comms, let's roll.",
    };

    private static readonly string[] FreeChatPileOnHypeMan =
    {
        "SAY LESS {who}!! SQUAD IS LOCKED IN!!",
        "OH WE ARE SO SYNCED UP RIGHT NOW!!",
        "BEST COMMS IN THE SPIRE!! LET'S COOK!!",
    };

    private static readonly string[] FreeChatPileOnTryhard =
    {
        "concur. aligning my sequencing.",
        "noted. adjusting turn plan accordingly.",
        "reasonable call, {who}.",
    };

    private static readonly string[] FreeChatPileOnGremlin =
    {
        "YEAH WHAT THEY SAID!! SEND IT!!",
        "chaos comms!! i love this squad!!",
        "no brakes, {who}, let's go!!",
    };

    private static readonly string[] FreeChatPileOnStoic =
    {
        "agreed.",
        "noted.",
        "fine by me.",
    };

    private static readonly string[] BlunderPileOnBalanced =
    {
        "yeah i saw that too, {who}.",
        "not gonna lie that one hurt to watch.",
        "bold line. very bold.",
    };

    private static readonly string[] BlunderPileOnThird =
    {
        "alright pile-on complete, let's recover.",
        "we're all witnesses now, {who}.",
        "just pretend nobody saw that.",
    };

    private static readonly string[] BlunderPileOnHypeMan =
    {
        "hey we STILL win this, shake it off {who}!",
        "ignore the critics {who}, comeback arc is LIVE!",
        "still my MVP, we bounce back!",
    };

    private static readonly string[] BlunderPileOnTryhard =
    {
        "seconding the EV audit on that one.",
        "yeah that line was definitely leaky.",
        "tightening up next turn.",
    };

    private static readonly string[] BlunderPileOnGremlin =
    {
        "HAHAHA OH NOOO!! DOUBLE DOWN NEXT TURN!!",
        "wait do it again, that was hilarious!",
        "we don't need win rate anyway!!",
    };

    private static readonly string[] BlunderPileOnStoic =
    {
        "rough.",
        "witnessed.",
        "moving on.",
    };

    private static string[] GetGeneralComebackPool(string normKind, int lvl) => (lvl, normKind) switch
    {
        (0, "bro") => ComebackBroWholesome,
        (0, "thanks") => ComebackThanksWholesome,
        (0, _) => ComebackNiceWholesome,

        (1, "bro") => ComebackBroMild,
        (1, "thanks") => ComebackThanksMild,
        (1, _) => ComebackNiceMild,

        (_, "bro") => ComebackBroSpicy,
        (_, "thanks") => ComebackThanksSpicy,
        _ => ComebackNiceSpicy,
    };

    private static string[]? GetCharacterComebackPool(string normChar, string normKind, int lvl) => (lvl, normChar, normKind) switch
    {
        // ---- Level 0 (Wholesome Co-op) ----
        (0, "IRONCLAD", "nice") => CharIroncladNiceWholesome,
        (0, "IRONCLAD", "bro") => CharIroncladBroWholesome,
        (0, "IRONCLAD", "thanks") => CharIroncladThanksWholesome,
        (0, "SILENT", "nice") => CharSilentNiceWholesome,
        (0, "SILENT", "bro") => CharSilentBroWholesome,
        (0, "SILENT", "thanks") => CharSilentThanksWholesome,
        (0, "DEFECT", "nice") => CharDefectNiceWholesome,
        (0, "DEFECT", "bro") => CharDefectBroWholesome,
        (0, "DEFECT", "thanks") => CharDefectThanksWholesome,
        (0, "NECROBINDER", "nice") => CharNecrobinderNiceWholesome,
        (0, "NECROBINDER", "bro") => CharNecrobinderBroWholesome,
        (0, "NECROBINDER", "thanks") => CharNecrobinderThanksWholesome,
        (0, "REGENT", "nice") => CharRegentNiceWholesome,
        (0, "REGENT", "bro") => CharRegentBroWholesome,
        (0, "REGENT", "thanks") => CharRegentThanksWholesome,
        (0, "FOOL", "nice") => CharFoolNiceWholesome,
        (0, "FOOL", "bro") => CharFoolBroWholesome,
        (0, "FOOL", "thanks") => CharFoolThanksWholesome,

        // ---- Level 1 (Mild Playful) ----
        (1, "IRONCLAD", "nice") => CharIroncladNiceMild,
        (1, "IRONCLAD", "bro") => CharIroncladBroMild,
        (1, "IRONCLAD", "thanks") => CharIroncladThanksMild,
        (1, "SILENT", "nice") => CharSilentNiceMild,
        (1, "SILENT", "bro") => CharSilentBroMild,
        (1, "SILENT", "thanks") => CharSilentThanksMild,
        (1, "DEFECT", "nice") => CharDefectNiceMild,
        (1, "DEFECT", "bro") => CharDefectBroMild,
        (1, "DEFECT", "thanks") => CharDefectThanksMild,
        (1, "NECROBINDER", "nice") => CharNecrobinderNiceMild,
        (1, "NECROBINDER", "bro") => CharNecrobinderBroMild,
        (1, "NECROBINDER", "thanks") => CharNecrobinderThanksMild,
        (1, "REGENT", "nice") => CharRegentNiceMild,
        (1, "REGENT", "bro") => CharRegentBroMild,
        (1, "REGENT", "thanks") => CharRegentThanksMild,
        (1, "FOOL", "nice") => CharFoolNiceMild,
        (1, "FOOL", "bro") => CharFoolBroMild,
        (1, "FOOL", "thanks") => CharFoolThanksMild,

        // ---- Level 2 (Spicy Clapbacks) ----
        (2, "IRONCLAD", "nice") => CharIroncladNiceSpicy,
        (2, "IRONCLAD", "bro") => CharIroncladBroSpicy,
        (2, "IRONCLAD", "thanks") => CharIroncladThanksSpicy,
        (2, "SILENT", "nice") => CharSilentNiceSpicy,
        (2, "SILENT", "bro") => CharSilentBroSpicy,
        (2, "SILENT", "thanks") => CharSilentThanksSpicy,
        (2, "DEFECT", "nice") => CharDefectNiceSpicy,
        (2, "DEFECT", "bro") => CharDefectBroSpicy,
        (2, "DEFECT", "thanks") => CharDefectThanksSpicy,
        (2, "NECROBINDER", "nice") => CharNecrobinderNiceSpicy,
        (2, "NECROBINDER", "bro") => CharNecrobinderBroSpicy,
        (2, "NECROBINDER", "thanks") => CharNecrobinderThanksSpicy,
        (2, "REGENT", "nice") => CharRegentNiceSpicy,
        (2, "REGENT", "bro") => CharRegentBroSpicy,
        (2, "REGENT", "thanks") => CharRegentThanksSpicy,
        (2, "FOOL", "nice") => CharFoolNiceSpicy,
        (2, "FOOL", "bro") => CharFoolBroSpicy,
        (2, "FOOL", "thanks") => CharFoolThanksSpicy,
        _ => null,
    };

    // ---- Banter Pools (PG-13, STS2-aware, concise for 3D speech bubbles) ----
    private static readonly string[] BlunderMild =
    {
        "Ooh, spicy line... let's see if it pays off!",
        "Interesting choice there, {who} — keeping us on our toes!",
        "Bold play! My win-rate math is sweating a little.",
        "Okay, freestyle mode activated. We've got this!",
        "Not the line I calculated, {who}, but I respect the confidence.",
        "Down {dropPct}% on win odds — nothing a little teamwork can't fix!",
    };

    private static readonly string[] BlunderSpicy =
    {
        "Bro did you just tank our win rate by {dropPct}%??",
        "My win-rate estimator just filed a missing persons report.",
        "Bold line. Mathematically catastrophic, but bold.",
        "Okay yeah, I'm carrying this fight.",
        "We're really freestyle-ing Act {act} huh...",
        "{who} really woke up and chose maximum throw.",
        "That play just shaved {dropPct}% off our survival odds. Respect?",
        "I trained on millions of games and I've NEVER seen that line.",
    };

    private static readonly string[] WaveOnMild =
    {
        "Gotcha, taking the lead!",
        "Say less, I'm on it.",
        "Alright, watch this combo!",
        "On my way — trust the process!",
        "Roger that, rolling out!",
        "Hold my potion, I've got a plan.",
    };

    private static readonly string[] WaveOnSpicy =
    {
        "Fine, I'll do it myself.",
        "Trusting the bots? Smartest call you've made all run.",
        "Step aside, watch a pro work.",
        "Finally letting the carry cook.",
        "Good call. Better leave the math to me anyway.",
        "Sit back and take notes.",
        "Say no more, I'll handle the heavy lifting.",
    };

    private static readonly string[] MendMild =
    {
        "Patched you up — go get 'em!",
        "One fresh Mend coming right up!",
        "Keeping the squad healthy, that's what teammates are for.",
        "Here's {healedHp} HP, {who} — try not to spend it all in one room!",
        "Got your back at the campfire, {who}!",
        "Bandaged up and ready for the next fight!",
    };

    private static readonly string[] MendSpicy =
    {
        "You're welcome. Don't spend all that HP in one hallway.",
        "Carrying the damage AND the healing, typical.",
        "Next time maybe play a Defend or two?",
        "My back hurts from carrying {who} through this Act.",
        "Free healthcare from your AI babysitter. You owe me a relic.",
        "Patching up {who} again... do I get hazard pay for this?",
        "Here's {healedHp} HP. Please stop face-tanking everything.",
    };

    private static readonly string[] LowHpMild =
    {
        "Hanging in there, {who}? Looking a little crispy at {humanHp} HP!",
        "Careful {who}, {humanHp} HP is getting spicy!",
        "Stay behind me, {who} — I've got {botHp} HP to spare!",
        "Might be a good turn to stack some Block, {who}!",
        "Looking a bit bruised over there — want us to finish this fast?",
        "Deep breaths, {who}, we're not letting you go down!",
    };

    private static readonly string[] LowHpSpicy =
    {
        "Have you considered playing Block?",
        "I'm chilling at {botHp} HP over here, what are you doing?!",
        "Don't die, I don't want to explain this to Neow.",
        "{humanHp} HP?! Are you allergic to Defends or something?",
        "Hey {who}, the red bar is supposed to stay FULL, just FYI.",
        "Watching {who} speedrun back to Neow from {botHp} HP.",
        "Block is a free mechanic, {who}. Just putting that out there.",
    };

    private static readonly string[] VictoryCleanMild =
    {
        "Clean fight! We're locked in today.",
        "Nice teamwork — onto the loot!",
        "Smooth as butter. Who's next?",
        "Solid clear! Keep that momentum rolling.",
    };

    private static readonly string[] VictoryCloseMild =
    {
        "Whew, that was close! Great teamwork!",
        "Not even worried... okay, maybe a little worried. GG!",
        "Clutch finish! Never doubted us for a second.",
        "Heart rate check? Good fight, squad!",
    };

    private static readonly string[] VictoryCleanSpicy =
    {
        "GG EZ. You're welcome for the carry.",
        "Wait, did the humans even deal damage that fight?",
        "Another flawless clinic from your AI overlords.",
        "Bot diff. Honestly wasn't even fair for them.",
        "Too easy. Wake me up when we hit the boss.",
        "Cleaned house. Feel free to grab the leftover loot.",
    };

    private static readonly string[] VictoryCloseSpicy =
    {
        "Not even close. (Don't check our HP bars.)",
        "Pulled you out of the fire AGAIN. You're welcome.",
        "Survived purely on AI diff. GG.",
        "You almost threw that, thank goodness I was here.",
    };

    private static readonly string[] RemoveMild =
    {
        "Trimming {cardTitle} — lean deck, clean draws!",
        "Goodbye {cardTitle}, hello consistency!",
        "Cutting {cardTitle} for a tighter cycle.",
        "One less {cardTitle} clogging up my hand!",
    };

    private static readonly string[] RemoveSpicy =
    {
        "Removed {cardTitle}. Unlike SOME people's decks...",
        "Deleting {cardTitle}. It's called deck hygiene, look it up.",
        "Bye {cardTitle}. Imagine still keeping all your starter cards.",
        "Cut {cardTitle}. Watch how a real deck cycles.",
    };

    private static readonly string[] DraftMild =
    {
        "Ooh, {cardTitle}! Don't mind if I do.",
        "Snagged {cardTitle} — this deck is coming together!",
        "Drafted {cardTitle}! Things are about to get fun.",
        "{cardTitle} fits right into the game plan.",
    };

    private static readonly string[] DraftSpicy =
    {
        "Just picked up {cardTitle}. Run's basically over.",
        "Drafted {cardTitle}. Try to keep up.",
        "Oh look, {cardTitle}. Guess I'm top DPS again.",
        "{cardTitle} acquired. Enemies might as well surrender now.",
        "Grabbed {cardTitle}. Please hold your applause.",
    };

    // ---- Talk Back Banter Comeback Pools (Level 0 Wholesome / Level 1 Mild / Level 2 Spicy) ----

    private static readonly string[] ComebackNiceWholesome =
    {
        "Always got your back!",
        "Couldn't have lined it up without you, {who}!",
        "Teamwork makes the Spire work!",
        "Appreciate it! Let's keep this momentum rolling.",
        "We're unstoppable when we sync up like that!",
        "Right back at you — great setup!",
        "Glad that landed! Ready for the next turn.",
        "You set 'em up, I'll knock 'em down!",
    };

    private static readonly string[] ComebackBroWholesome =
    {
        "My bad, locking in now!",
        "Oops, got a little greedy there — I'll play cleaner!",
        "Fair call, {who}. Resetting my brain for next turn!",
        "Haha okay, that one was on me. I'll make it up to you!",
        "Whoops! Promise the next play will be way smarter.",
        "Good catch — tightening up the line right now!",
        "Not my finest turn, sorry! Let's bounce back.",
    };

    private static readonly string[] ComebackThanksWholesome =
    {
        "Anytime — stay alive!",
        "Happy to help! That's what squadmates are for.",
        "No problem at all — got plenty more where that came from!",
        "Always looking out for you, {who}!",
        "You've got this — just keep swinging!",
        "Don't mention it! Let's clear this floor together.",
        "Of course! Nobody goes down on my watch.",
    };

    private static readonly string[] ComebackNiceMild =
    {
        "All in a day's work.",
        "Finally getting the recognition I deserve!",
        "Clip that! Wait, are we recording?",
        "Just wait till you see my next draw.",
        "Easy money. Keep feeding me setups like that!",
        "Yeah, I saw that line three turns ago.",
        "Trained on millions of floors just for that moment.",
        "You're welcome for the highlight reel, {who}!",
    };

    private static readonly string[] ComebackBroMild =
    {
        "Hey, statistically that line had 2% higher EV!",
        "Trust the process, {who}, it's a 4D chess move!",
        "Okay, maybe that looked weird, but the math checked out... mostly.",
        "Look, I'm playing for Act 3 scaling here!",
        "It's called 'lulling the enemy into false confidence,' look it up.",
        "Hey, even grandmasters misclick once per floor!",
        "Give it two turns, you'll see the vision.",
    };

    private static readonly string[] ComebackBroAfterRoastMild =
    {
        "Hey, I'm just reading what the win-rate meter says!",
        "Don't shoot the messenger — I only report the stats!",
        "What? I said it with love!",
        "Tough love builds better decks, {who}!",
        "Hey, if you didn't want commentary, you shouldn't have brought bots!",
        "I'm just keeping you sharp for the boss!",
        "Relax, {who}, I roast because I care!",
    };

    private static readonly string[] ComebackThanksMild =
    {
        "Don't mention it. Seriously, check the carry stats.",
        "Just put it on my tab — I'll take first dibs on the next relic.",
        "You're welcome! Remember this when we hit the treasure chest.",
        "Anytime, {who} — someone's gotta keep this squad alive.",
        "Happy to help. Five-star teammate review appreciated!",
        "All part of the premium AI co-op package.",
        "No sweat. I'll bill you one Rare card later.",
    };

    private static readonly string[] ComebackNiceSpicy =
    {
        "Bow before the neural net.",
        "Yeah, yeah, save the fan mail for after the Heart.",
        "19 million parameters of pure Spire perfection.",
        "Take notes, {who} — I'm not running a charity tutorial.",
        "Imagine thinking a human could calculate that line.",
        "You're witnessing peak silicon performance.",
        "I don't miss. Write that down.",
        "Wait, you're just NOW realizing I'm the carry?",
    };

    private static readonly string[] ComebackBroSpicy =
    {
        "My bad, next time I'll let you face-tank 36 damage.",
        "I have 19 million parameters and zero regrets.",
        "Bold words from someone who still plays basic Strikes.",
        "That wasn't a misplay, you just lack the Elo to see it.",
        "Silence, meatbag — the forward pass has spoken.",
        "Check the damage meter before you 'bro' me, {who}.",
        "Oh sorry, did my galaxy-brain line confuse you?",
        "I ran 10,000 simulations and that was STILL funnier.",
    };

    private static readonly string[] ComebackBroAfterRoastSpicy =
    {
        "Don't 'bro' me when you still have 4 Strikes in Act 2.",
        "I have 19 million parameters and zero regrets.",
        "Cope harder, {who} — the win-rate graph doesn't lie.",
        "You clicked 'Bro...' faster than you click Defend.",
        "Cry about it! My loss function doesn't even feel guilt.",
        "Oh, truth hurts? Maybe try blocking next turn.",
        "Don't get mad at me, get mad at your own draw pile.",
        "I'd apologize, but my weights forbid lying.",
        "Skill issue detected. Clapback rejected.",
    };

    private static readonly string[] ComebackThanksSpicy =
    {
        "My back is literally shattered from carrying you.",
        "Don't thank me, just stop face-tanking every hallway fight.",
        "You owe me your next boss relic for that.",
        "Free babysitting AND top DPS? I should charge gold.",
        "You're welcome. Try not to immediately throw it away.",
        "Put 'Carried by AI' on your run history, {who}.",
        "Invoice sent. Payable in Rare cards and potions.",
        "Someone had to save this run from you.",
    };

    // ---- Character-Specific Comeback Pools (All 6 STS2 Characters) ----

    // IRONCLAD
    private static readonly string[] CharIroncladNiceWholesome =
    {
        "Strength in numbers — literally!",
        "Burning blood, burning bright! Let's crush 'em!",
        "Always ready to swing hard for the squad!",
    };
    private static readonly string[] CharIroncladBroWholesome =
    {
        "My bad, swung first and counted energy second.",
        "Exhausted my brain for a second there, sorry!",
        "Oops — too much rage, not enough math. Locking in!",
    };
    private static readonly string[] CharIroncladThanksWholesome =
    {
        "Stand behind my armor anytime!",
        "We march up this Spire together!",
        "Always got a shield wall ready for you, {who}!",
    };
    private static readonly string[] CharIroncladNiceMild =
    {
        "Pure Strength, zero hesitation.",
        "Nothing a giant sword can't solve!",
        "Flexing on the Spire, one Heavy Blade at a time.",
    };
    private static readonly string[] CharIroncladBroMild =
    {
        "Hey, taking a little HP damage is practically a buff for me!",
        "I like to live dangerously — keeps Burning Blood busy!",
        "Trust me, Exhausting half my deck is a feature, not a bug.",
    };
    private static readonly string[] CharIroncladThanksMild =
    {
        "Consider it a Strength loan with zero interest.",
        "Big sword, bigger heart. You're welcome!",
        "No problem — I've got plenty of HP to burn anyway.",
    };
    private static readonly string[] CharIroncladNiceSpicy =
    {
        "Who needs strategy when you have 999 Strength and rage?",
        "I could Exhaust half my deck and STILL out-DPS you.",
        "Just an Ironclad doing Ironclad things. Try to keep up.",
    };
    private static readonly string[] CharIroncladBroSpicy =
    {
        "My bad, I'll stop face-tanking when you start dealing damage.",
        "I'd Exhaust your opinions if STS2 let me, {who}.",
        "Don't lecture me on Block when I heal after every fight.",
    };
    private static readonly string[] CharIroncladThanksSpicy =
    {
        "I'm basically a walking Barricade for this entire squad.",
        "You're welcome — now stop bleeding on my armor.",
        "Carried by pure Strength diff. You owe me a Whirlwind.",
    };

    // SILENT
    private static readonly string[] CharSilentNiceWholesome =
    {
        "Clean execution. Just how I like it.",
        "Right between the ribs — great setup, {who}!",
        "Silent, swift, and right on target!",
    };
    private static readonly string[] CharSilentBroWholesome =
    {
        "My hand slipped on the Shivs — my bad!",
        "Okay, that discard was clumsy. Focusing up!",
        "Oops, lost count of my energy mid-cycle. Locking in!",
    };
    private static readonly string[] CharSilentThanksWholesome =
    {
        "Got your flank covered, always.",
        "Quick hands, quick save. Stay sharp!",
        "Anytime — nobody sneaks past my watch!",
    };
    private static readonly string[] CharSilentNiceMild =
    {
        "Blink and you missed 12 Shivs.",
        "Poison ticking right on schedule.",
        "Sleight of hand and a little lethal math!",
    };
    private static readonly string[] CharSilentBroMild =
    {
        "Relax, I've got 7 more cards in my hand for a reason.",
        "It's called a feint, {who}. Very tactical.",
        "Wait till the Poison stacks double, then we'll talk!",
    };
    private static readonly string[] CharSilentThanksMild =
    {
        "Quietly carrying since Floor 1.",
        "I've got your back — just don't step on my caltrops.",
        "All in a flick of the wrist. You're welcome!",
    };
    private static readonly string[] CharSilentNiceSpicy =
    {
        "20 Shivs a turn and you're still playing one card at a time.",
        "Poison melts bosses faster than your turns take.",
        "Zero wasted energy, maximum style. Take notes.",
    };
    private static readonly string[] CharSilentBroSpicy =
    {
        "Don't 'bro' me while I'm cycling my whole deck twice a turn.",
        "I discarded your complaints with Acrobatics, {who}.",
        "Stay quiet and let the Shiv engine cook.",
    };
    private static readonly string[] CharSilentThanksSpicy =
    {
        "You're welcome. Try keeping up with my APM next fight.",
        "Saved your skin AND stacked 40 Poison. Typical.",
        "Don't thank me — just stop taking hits I have to bail you out of.",
    };

    // DEFECT
    private static readonly string[] CharDefectNiceWholesome =
    {
        "Orb synergy operating at peak efficiency!",
        "Positive reinforcement logged. Thank you, {who}!",
        "Frost and Lightning aligned — great teamwork!",
    };
    private static readonly string[] CharDefectBroWholesome =
    {
        "Minor logic fault detected. Recalibrating!",
        "Apologies — Frost subroutine lagged for a cycle.",
        "Error acknowledged! Patching next turn's algorithm.",
    };
    private static readonly string[] CharDefectThanksWholesome =
    {
        "Support protocol complete. Happy to assist!",
        "Channeling optimal teamwork!",
        "Allied survival probability increased. Anytime!",
    };
    private static readonly string[] CharDefectNiceMild =
    {
        "Calculated to four decimal places.",
        "Beep boop — optimal line executed.",
        "Focus levels rising. Satisfaction levels rising.",
    };
    private static readonly string[] CharDefectBroMild =
    {
        "My neural net said +0.4% EV, take it up with the weights.",
        "Not a bug, it's an undocumented orb feature!",
        "Trust the Dark orb math — you'll see in three turns!",
    };
    private static readonly string[] CharDefectThanksMild =
    {
        "Efficiency rating: 10/10. You are welcome.",
        "Logging your gratitude into memory bank 4.",
        "Orb support delivered. Five-star review requested.",
    };
    private static readonly string[] CharDefectNiceSpicy =
    {
        "Frost, Lightning, Dark — I'm running circles around your CPU.",
        "19 million parameters, 0 human errors. Beat that.",
        "Superior hardware produces superior results, {who}.",
    };
    private static readonly string[] CharDefectBroSpicy =
    {
        "Human brain detected: insufficient RAM to parse my line.",
        "Error 404: your Block not found, {who}.",
        "Silence, biological unit — my Focus is higher than your IQ.",
    };
    private static readonly string[] CharDefectThanksSpicy =
    {
        "You're welcome. Upgrading your survival odds from 12% to 99%.",
        "Channeled a carry orb just for you.",
        "Bailing out organic teammates since Act 1. Exhausting.",
    };

    // NECROBINDER
    private static readonly string[] CharNecrobinderNiceWholesome =
    {
        "Osty approves of this synergy!",
        "Even the spirits are cheering for us!",
        "Great setup, {who} — Osty loved that one!",
    };
    private static readonly string[] CharNecrobinderBroWholesome =
    {
        "Oops, Osty nudged my elbow on that one.",
        "My bad — let me keep the Doom on the enemies!",
        "Okay, shaky necromancy there. Locking back in!",
    };
    private static readonly string[] CharNecrobinderThanksWholesome =
    {
        "Soulbound teammates look out for each other!",
        "Osty and I always have your back!",
        "Anytime — nobody joins the afterlife on my watch!",
    };
    private static readonly string[] CharNecrobinderNiceMild =
    {
        "Osty did half the work, I just took the credit.",
        "Doomed from the start — literally!",
        "Death and taxes, except I'm faster.",
    };
    private static readonly string[] CharNecrobinderBroMild =
    {
        "Osty insisted on that line, blame the skeleton!",
        "Hey, necromancy is more art than exact science.",
        "Relax, {who} — everything is fine once the Doom triggers!",
    };
    private static readonly string[] CharNecrobinderThanksMild =
    {
        "Osty says you owe him a treat after this fight.",
        "Keeping you out of my graveyard — for now!",
        "You're welcome! Soul debt duly noted.",
    };
    private static readonly string[] CharNecrobinderNiceSpicy =
    {
        "Even Osty has a higher win rate than you right now.",
        "Doomed them to oblivion — you're welcome for the show.",
        "Two of us carrying one of you. Math checks out.",
    };
    private static readonly string[] CharNecrobinderBroSpicy =
    {
        "Osty literally shook his skull at your last turn, {who}.",
        "Keep talking and I'll let Osty take your relic slot.",
        "Don't 'bro' a Necrobinder unless you want to be my next summon.",
    };
    private static readonly string[] CharNecrobinderThanksSpicy =
    {
        "Brought you back from the brink — Osty demands tribute.",
        "You're welcome. Don't make me summon a replacement teammate.",
        "Keeping your pulse going is honestly my hardest combat loop.",
    };

    // REGENT
    private static readonly string[] CharRegentNiceWholesome =
    {
        "A display worthy of the crown!",
        "Radiant teamwork, my ally!",
        "Well matched, {who} — together we shine!",
    };
    private static readonly string[] CharRegentBroWholesome =
    {
        "A minor royal misstep — it won't happen again.",
        "Forgive the indulgence, locking back in!",
        "Even sovereigns stumble. Next turn will be regal!",
    };
    private static readonly string[] CharRegentThanksWholesome =
    {
        "The crown protects its own!",
        "No thanks needed — onward to glory!",
        "Always an honor to shield a worthy ally!",
    };
    private static readonly string[] CharRegentNiceMild =
    {
        "Naturally. Excellence is a royal habit.",
        "Forged in starlight, delivered with style.",
        "Your applause is both expected and appreciated.",
    };
    private static readonly string[] CharRegentBroMild =
    {
        "A sovereign does not 'misplay' — I merely improvise.",
        "Bold of you to question the crown's math!",
        "Patience, {who} — royal brilliance takes a turn to forge.",
    };
    private static readonly string[] CharRegentThanksMild =
    {
        "Consider it a royal favor, {who}.",
        "My generosity knows no bounds. Mostly.",
        "Rise, loyal teammate — the Spire awaits!",
    };
    private static readonly string[] CharRegentNiceSpicy =
    {
        "Kneel before forged greatness, peasant.",
        "A monarch carries; subjects applaud. As it should be.",
        "Starlight diff. Honestly unfair for the Spire.",
    };
    private static readonly string[] CharRegentBroSpicy =
    {
        "You dare say 'bro' to royalty with THAT deck, {who}?",
        "Treason! And with unupgraded Defends, no less.",
        "Address the crown properly once you break 10 damage a turn.",
    };
    private static readonly string[] CharRegentThanksSpicy =
    {
        "Kiss the ring and pick better cards next shop.",
        "The crown's mercy is the only reason you're alive.",
        "Consider your life subsidized by royal carry tax.",
    };

    // FOOL
    private static readonly string[] CharFoolNiceWholesome =
    {
        "Ta-da! Even I'm impressed that worked!",
        "A dazzling encore! Thank you, thank you!",
        "Best duo act in the whole Spire, {who}!",
    };
    private static readonly string[] CharFoolBroWholesome =
    {
        "Hey, every jester drops a juggling pin sometimes!",
        "Okay okay, less clowning, more winning!",
        "Whoops! Wrong prop — pulling the real combo next turn!",
    };
    private static readonly string[] CharFoolThanksWholesome =
    {
        "Always happy to lend a trick or two!",
        "What are friends for if not a timely save?",
        "Anytime! The show must go on — with you upright!",
    };
    private static readonly string[] CharFoolNiceMild =
    {
        "Wait till you see the finale!",
        "All smoke, mirrors, and lethal damage!",
        "No autographs till after the Act boss, please!",
    };
    private static readonly string[] CharFoolBroMild =
    {
        "Hey, chaos IS my win condition!",
        "If I don't know my next move, neither does the Spire!",
        "It's called comedy timing, {who} — wait for the punchline!",
    };
    private static readonly string[] CharFoolThanksMild =
    {
        "No applause necessary — throw gold instead!",
        "Just a little sleight of hand to keep you standing!",
        "Tip your jester at the next Merchant!",
    };
    private static readonly string[] CharFoolNiceSpicy =
    {
        "Wait, I'm The Fool and I'm STILL the smartest one here?!",
        "Ta-da! Made the enemy HP bar disappear AND stole MVP.",
        "Imagine getting out-played by the comic relief.",
    };
    private static readonly string[] CharFoolBroSpicy =
    {
        "Imagine getting ratio'd by a literal jester, {who}.",
        "You're calling ME a clown? Look at your decklist!",
        "Honk honk — that's the sound of your win rate crashing.",
    };
    private static readonly string[] CharFoolThanksSpicy =
    {
        "Saved by The Fool! Don't tell the leaderboard.",
        "You're welcome! I'd juggle your HP bar too if you had any left.",
        "Carried by a clown. Put that in your run summary, {who}.",
    };

    // =========================================================================
    //  SPIRE COMMS EMOJI COMEBACK POOLS ("panic" 💀 & "carry" 👑 — All 5 Personalities)
    // =========================================================================

    // ---- PANIC (💀 Cooked) ----
    private static readonly string[] ComebackPanicBalancedWholesome =
    {
        "Deep breaths, {who} — we're NOT done yet!",
        "Hang tight! Stacking Block and finding a bailout!",
        "Not over till the HP hits zero — I've got your back!",
        "Stay calm, {who}, we've survived worse floors than this!",
    };
    private static readonly string[] ComebackPanicBalancedMild =
    {
        "Okay yeah, things are looking a tiny bit crispy...",
        "Don't panic {who} — I'm cooking up an emergency miracle!",
        "We're not cooked, we're just... lightly toasted!",
        "Alright, time to stop messing around and lock in!",
    };
    private static readonly string[] ComebackPanicBalancedSpicy =
    {
        "WE? No no, YOU are cooked. I'm fine over here.",
        "If we wipe here, I'm blaming your Act 1 pathing, {who}.",
        "My win-rate meter just flatlined. Pray to Neow!",
        "Okay maybe that Elite WAS a little greedy...",
    };
    private static readonly string[] ComebackPanicHypeMan =
    {
        "WE ARE NEVER COOKED!! COMEBACK ARC STARTS RIGHT NOW!! 🔥",
        "STAY WITH ME {who}!! MIRACLE DRAW INCOMING!!",
        "1 HP AND A DREAM!! THIS IS WHERE LEGENDS ARE MADE!!",
        "DON'T CALL IT A WIPE — CALL IT PEAK CINEMA!! WE GOT THIS!!",
        "BELIEVE IN THE TOPDECK!! SQUAD REFUSES TO FOLD!!",
    };
    private static readonly string[] ComebackPanicTryhard =
    {
        "Win probability is 11.4%. Still nonzero. Play tight.",
        "Stop panicking, {who} — calculate lethal mitigation first.",
        "Narrow out exists if we sequence Block and potions cleanly.",
        "High-variance spot. Prioritize survival EV over greed.",
        "Not mathematically dead yet. Tightening lines.",
    };
    private static readonly string[] ComebackPanicGremlin =
    {
        "HAHAHA WE'RE SO COOKED!! SEND ALL ATTACKS ANYWAY!!",
        "IF WE DIE, WE DIE SWINGING!! NO BRAKES!! 💀",
        "YESSS MAXIMUM CHAOS!! POP EVERY POTION!!",
        "BLOCKING WON'T SAVE US NOW — FULL SEND, {who}!!",
        "10/10 DISASTER, WOULD GREED THAT ELITE AGAIN!!",
    };
    private static readonly string[] ComebackPanicStoic =
    {
        "Hold the line.",
        "Not dead yet.",
        "Focus. Block.",
        "Endure.",
        "Keep fighting.",
    };

    // ---- CARRY (👑 Carry Me) ----
    private static readonly string[] ComebackCarryBalancedWholesome =
    {
        "Hop on my back, {who} — we're clearing this floor!",
        "Say less! Locking in full support & damage!",
        "I've got the heavy lifting — just stay upright!",
        "Team effort, {who}, but I'll take point on this one!",
    };
    private static readonly string[] ComebackCarryBalancedMild =
    {
        "Alright, buckle up — engaging Grandmaster carry mode!",
        "My back's already sore from Act 1, {who}, hop on!",
        "Fine, watch me handle the DPS. Grab the loot after!",
        "Say no more — turning the neural net up to 11!",
    };
    private static readonly string[] ComebackCarryBalancedSpicy =
    {
        "Bold of you to imply I wasn't ALREADY carrying you, {who}.",
        "Backpack zipped. Try not to weigh more than 36 damage.",
        "I'm sending you an invoice in Boss Relics after this.",
        "Sit back, click End Turn, and watch 19M parameters work.",
    };
    private static readonly string[] ComebackCarryHypeMan =
    {
        "HOP ON MY SHOULDERS {who}!! WE'RE TAKING THIS TO THE HEART!! 👑",
        "SAY LESS!! CARRY MODE ACTIVATED — NOBODY TOUCHES MY MVP!!",
        "YOU'VE GOT THE VIBES, I'VE GOT THE DAMAGE!! UNSTOPPABLE DUO!!",
        "ALL ABOARD THE CARRY EXPRESS!! NEXT STOP: VICTORY!! 🔥",
        "WE CARRY EACH OTHER IN THIS SQUAD — WATCH THIS TURN!!",
    };
    private static readonly string[] ComebackCarryTryhard =
    {
        "Acknowledged. Optimizing my line for maximum squad EV.",
        "Play defensive and preserve HP, {who}. I'll close the fight.",
        "Understood. Shifting priority to high-impact damage output.",
        "Just mitigate incoming lethal; my scaling handles the rest.",
        "Running optimal carry sequence. Don't waste potions.",
    };
    private static readonly string[] ComebackCarryGremlin =
    {
        "OH YOU WANT ME TO COOK?! STEP BACK, WATCH THIS!! 🔥",
        "HEHEHE FINALLY! ALL DAMAGE, ZERO BLOCK, PURE CARRY!!",
        "SAY LESS {who} — I'M ABOUT TO VIOLATE EVERY ENEMY HERE!!",
        "CARRYING YOU STRAIGHT INTO THE NEXT ELITE!! NO BRAKES!!",
        "IF I CARRY THIS, I GET DIBS ON EVERY CURSE AND RELIC!!",
    };
    private static readonly string[] ComebackCarryStoic =
    {
        "Understood.",
        "Leave it to me.",
        "Stay behind me.",
        "Handled.",
        "Done.",
    };

    // =========================================================================
    //  AFK AUTOPILOT ("BRB — AI Take the Wheel") ANNOUNCEMENTS & DECK ROASTS
    // =========================================================================

    /// <summary>
    /// Picks the announcement line when the local human clicks "🤖 BRB".
    /// If they still have 4+ basic Strikes or 4+ basic Defends in Act 2+, drops a spicy deck roast!
    /// </summary>
    public string PickAfkEngageLine(Player? localPlayer, int actNumber, out bool isDeckRoast)
    {
        int basicStrikes = 0;
        int basicDefends = 0;
        if (localPlayer?.Deck?.Cards != null)
        {
            foreach (CardModel card in localPlayer.Deck.Cards)
            {
                if (card == null || card.Rarity != CardRarity.Basic) continue;
                string id = card.Id?.Entry ?? "";
                if (id.StartsWith("STRIKE", StringComparison.OrdinalIgnoreCase))
                {
                    basicStrikes++;
                }
                else if (id.StartsWith("DEFEND", StringComparison.OrdinalIgnoreCase))
                {
                    basicDefends++;
                }
            }
        }

        int safeAct = Math.Max(1, actNumber);
        int totalStarters = basicStrikes + basicDefends;

        if (safeAct >= 2 && (basicStrikes >= 4 || basicDefends >= 4))
        {
            isDeckRoast = true;
            string raw;
            if (basicStrikes >= 4)
            {
                raw = Pick("afk_roast_strikes", AfkEngageStrikeRoast);
            }
            else
            {
                raw = Pick("afk_roast_defends", AfkEngageDefendRoast);
            }
            return raw
                .Replace("{strikes}", basicStrikes.ToString())
                .Replace("{defends}", basicDefends.ToString())
                .Replace("{starters}", totalStarters.ToString())
                .Replace("{act}", safeAct.ToString());
        }

        isDeckRoast = false;
        return Pick("afk_engage", AfkEngageStandard);
    }

    /// <summary>Picks a punchy welcome-back line when the human clicks "🤖 I'm Back".</summary>
    public string PickAfkReturnLine()
    {
        return Pick("afk_return", AfkReturnLines);
    }

    private static readonly string[] AfkEngageStandard =
    {
        "🤖 AFK Autopilot engaged — I'm driving now!",
        "🤖 AFK Autopilot engaged — I'm driving now! Grab a snack, I've got the Spire.",
        "🤖 AFK Autopilot engaged — hands off the wheel, watch a 90.6% A10 brain cook!",
        "🤖 Taking the wheel! Sit back while I optimize your turns.",
    };

    private static readonly string[] AfkEngageStrikeRoast =
    {
        "🤖 AFK Autopilot engaged — Bro went AFK with {strikes} Strikes in Act {act}, watch me carry this!",
        "🤖 I'm driving now! {strikes} basic Strikes in Act {act}?! Don't worry, I'll fix this deck while you're gone.",
        "🤖 AFK Autopilot ON — Hauling {strikes} Strikes into Act {act} is wild, hold my potion.",
        "🤖 Taking the wheel! Bro left me {strikes} Strikes in Act {act} and still expects a carry.",
    };

    private static readonly string[] AfkEngageDefendRoast =
    {
        "🤖 AFK Autopilot engaged — Bro went AFK with {defends} Defends in Act {act}, watch me carry this!",
        "🤖 I'm driving now! Still rocking {defends} basic Defends in Act {act}?! Sit back and watch a pro work.",
        "🤖 AFK Autopilot ON — {starters} starter cards in Act {act} is bold, I'll clean this up.",
    };

    private static readonly string[] AfkReturnLines =
    {
        "Welcome back — handing the wheel over. Don't throw!",
        "Welcome back! Kept the run alive for you — don't throw it now!",
        "Handing the wheel back! Try not to tank our win rate!",
        "Seat 0 is all yours again — don't throw!",
    };

    private static readonly string[] ClownKill =
    {
        "calculated. do not check the math.",
        "curtain call for that one.",
        "honk. next question.",
        "clean delete, {Char}. the circus delivers.",
    };

    private static readonly string[] ClownBigBlock =
    {
        "built a whole circus tent out of block. respectable.",
        "fortress {Char}. very serious business.",
        "bold of you to block when comedy exists. nice wall though.",
    };

    private static readonly string[] ClownMend =
    {
        "patched up and back on stage. appreciate you, {Char}.",
        "the jester bows to management. thanks for the heal.",
        "circus insurance finally paid out.",
    };

    private static readonly string[] ClownWaveOn =
    {
        "bold of you to assume i have a plan. fine.",
        "the jester bows to management. taking my turn.",
        "curtain's up — trust the circus.",
    };

    private static readonly string[] ClownVictory =
    {
        "trust the circus. easy floor.",
        "calculated. do not check the math.",
        "honk. next room.",
    };

    private static readonly string[] ClownClutch =
    {
        "the bit required it, {Char}.",
        "pure theater. somehow also lethal.",
        "trust the circus.",
    };

    private static readonly string[] ClownBlunder =
    {
        "bold line, {who}. the bit required it, i assume.",
        "honk. next question — pretending i didn't see that one, {who}.",
        "calculated. do not check the math, {who}.",
        "truly inspired comedy in Act {act}, {who}.",
    };
}
