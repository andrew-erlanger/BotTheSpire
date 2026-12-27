using System;
using BotTheSpire.Brain;
using BotTheSpire.Driver;

namespace BotTheSpire.Ui;

public enum HpToneKind
{
    Dead = 0,
    Critical = 1,
    Low = 2,
    Ok = 3,
}

public enum PersonalityBadgeMode
{
    Full = 0,
    IconOnly = 1,
}

public readonly record struct SeatInfo(
    int Seat,
    bool IsAi,
    bool IsLocal,
    string Name,
    int Hp,
    int MaxHp,
    bool Alive);

/// <summary>
/// Pure-C# (zero Godot / MegaCrit) formatting, HP tone, viewport-safe badge sizing,
/// and chaos-aware personality effect copy for the redesigned in-run Squad tab.
/// </summary>
public static class SquadLiveMath
{
    public const float CriticalHpFrac = 0.15f;
    public const float LowHpFrac = 0.40f;
    /// <summary>
    /// Reference (1×) inner deck width below which personality badges collapse to icon-only.
    /// Never compares raw <c>CurrentUiScale() &gt;= 1.3f</c>, because <c>UiScaleMath</c>'s 100% 1080p
    /// default is <c>1.40f</c> (which scales <c>DeckWidth</c> proportionally alongside text).
    /// </summary>
    public const float IconOnlyRefWidthThresholdPx = 330f;

    public static string FormatScopeHeader(int humanCount, int botCount, bool isHybrid, bool isClient, bool isGameOver)
    {
        string botNoun = botCount == 1 ? "BOT" : "BOTS";
        if (isGameOver)
        {
            return $"THIS RUN · {botCount} AI {botNoun} · RUN OVER";
        }
        if (isClient)
        {
            return $"THIS RUN · {botCount} AI · HOST-CONTROLLED";
        }
        if (isHybrid && humanCount > 1)
        {
            return $"THIS RUN · {humanCount}H · {botCount} AI · LIVE";
        }
        return $"THIS RUN · {botCount} AI {botNoun} · LIVE";
    }

    public static string TruncateName(string? name, int maxChars = 10)
    {
        string clean = (name ?? "").Trim();
        if (maxChars <= 0) return "";
        if (clean.Length <= maxChars) return clean;
        return maxChars == 1 ? "…" : clean.Substring(0, maxChars - 1) + "…";
    }

    public static HpToneKind GetHpTone(int hp, int maxHp, bool alive)
    {
        if (!alive || hp <= 0) return HpToneKind.Dead;
        if (maxHp <= 0) return HpToneKind.Ok;
        float frac = (float)hp / maxHp;
        if (frac <= CriticalHpFrac + 1e-6f) return HpToneKind.Critical;
        if (frac <= LowHpFrac + 1e-6f) return HpToneKind.Low;
        return HpToneKind.Ok;
    }

    public static string FormatHpText(int hp, int maxHp, bool alive) => GetHpTone(hp, maxHp, alive) switch
    {
        HpToneKind.Dead => "💀 Down",
        HpToneKind.Critical => $"⚠ {hp}/{maxHp} HP",
        _ => $"❤ {hp}/{maxHp} HP",
    };

    public static string FormatActionSuffix(string? actionText, int maxChars = 34)
    {
        if (string.IsNullOrWhiteSpace(actionText)) return "";
        string clean = actionText.Trim();
        if (clean.Length > maxChars && maxChars > 1)
        {
            clean = clean.Substring(0, maxChars - 1) + "…";
        }
        return "· " + clean;
    }

    /// <summary>
    /// Selects full vs icon-only badge mode using reference (unscaled) inner width so
    /// 1080p default (1.40×), Steam Deck (1.19×), and 150% desktop (2.10×) all stay <see cref="PersonalityBadgeMode.Full"/>.
    /// </summary>
    public static PersonalityBadgeMode BadgeMode(float effectiveScale, float innerWidthPx)
    {
        float s = float.IsFinite(effectiveScale) && effectiveScale > 0.01f ? effectiveScale : 1.0f;
        float w = float.IsFinite(innerWidthPx) ? innerWidthPx : SquadPanelDeckMath.DeckWidthPx - 24f;
        float refInnerW = w / s;
        return refInnerW < IconOnlyRefWidthThresholdPx
            ? PersonalityBadgeMode.IconOnly
            : PersonalityBadgeMode.Full;
    }

    public static string FormatConfirm(int seat, string? name, string? personality)
    {
        string shortName = TruncateName(name, 10);
        string pLabel = BotPersonalityDisplay.FormatDisplayName(personality);
        return $"✓ S{seat} {shortName} → {pLabel} (this run)";
    }

    public static string FormatPersonalityEffect(string? personality, int effectiveChaos)
    {
        string norm = BotPersonalityDisplay.Normalize(personality);
        int chaos = BotSoul.NormalizePersonalityChaos(effectiveChaos);
        if (chaos == BotSoul.ChaosOff)
        {
            return norm switch
            {
                BotPersonalityDisplay.Tryhard => "Tryhard: sweaty EV callouts; ε=0% = still plays pure GM.",
                BotPersonalityDisplay.Stoic => "Stoic: terse 1–4 word callouts; ε=0% = still plays pure GM.",
                BotPersonalityDisplay.HypeMan => "Hype Man: clutch cheers only; ε=0% = still plays pure GM.",
                BotPersonalityDisplay.Clown => "Clown: max-theatrics doodles & quips; ε=0% = still plays pure GM.",
                BotPersonalityDisplay.Gremlin => "Gremlin: talks big; ε=0% = still plays pure GM.",
                _ => "Steady: balanced callouts; ε=0% = still plays pure GM.",
            };
        }

        return norm switch
        {
            BotPersonalityDisplay.Tryhard => "Tryhard: strict blunder radar & zero extra T offset.",
            BotPersonalityDisplay.Stoic => "Stoic: terse deadpan callouts, zero extra T offset.",
            BotPersonalityDisplay.HypeMan => "Hype Man: clutch cheers (+0.15 T offset when T>0, capped by ε).",
            BotPersonalityDisplay.Clown => "Clown: theatrical quips (+0.38 T offset when T>0, capped by ε).",
            BotPersonalityDisplay.Gremlin => "Gremlin: nudges attacks & elites within ΔP(win) ≤ ε.",
            _ => "Steady: balanced callouts and standard SpireNet pacing.",
        };
    }

    public static string FormatStanceOrderLabel(int stanceEnumValue) => stanceEnumValue switch
    {
        1 => "🛡 Safe",     // CombatStance.PlaySafe
        2 => "⚔ Aggro!",   // CombatStance.GoAggressive
        _ => "⚔ Stance",   // CombatStance.Balanced
    };

    public static string FormatPotionsOrderLabel(int potionPolicyEnumValue) => potionPolicyEnumValue switch
    {
        1 => "🧪 Save",    // PotionPolicy.SavePotions
        2 => "🧪 Use!",    // PotionPolicy.UsePotions
        _ => "🧪 Potions", // PotionPolicy.Auto
    };
}
