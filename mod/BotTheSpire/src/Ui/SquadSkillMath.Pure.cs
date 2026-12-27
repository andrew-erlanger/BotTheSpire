using System;
using BotTheSpire.Brain;
using BotTheSpire.Driver;

namespace BotTheSpire.Ui;

/// <summary>Quick preset matching a specific <c>(BotTemperature, MaxRegretCap)</c> pair.</summary>
public enum SquadSkillTier
{
    PureGm = 0,
    Balanced = 1,
    Wild = 2,
    Custom = 3,
}

/// <summary>
/// Zero-Godot pure-C# math for the transparent <c>Bot Temperature (T)</c> and <c>Max Regret Cap (ε)</c>
/// controls and quick presets across F5 Options, Control Deck, Lobby, and legacy modal.
/// <list type="bullet">
///   <item><b>👑 GM</b> resets <c>T = 0.00, ε = 0%</c> (<see cref="BotSoul.ChaosOff"/>).</item>
///   <item><b>⚖ Balanced</b> resets <c>T = 0.35, ε = 1.5%</c> (<see cref="BotSoul.ChaosSubtle"/>).</item>
///   <item><b>🔥 Wild</b> resets <c>T = 0.70, ε = 5%</c> (<see cref="BotSoul.ChaosSpicy"/>).</item>
///   <item>Any other <c>(T, ε)</c> combination resolves explicitly to <see cref="SquadSkillTier.Custom"/>.</item>
/// </list>
/// </summary>
public static class SquadSkillMath
{
    public const float PureGmTemp = 0.00f;
    public const float BalancedTemp = 0.35f;
    public const float WildTemp = 0.70f;
    public const float MinTemp = 0.00f;
    public const float MaxTemp = 1.20f;
    public const float TempStep = 0.05f;
    public const float PresetMatchTol = 0.01f;
    public const float NudgeHpFrac = 0.15f;

    public const string BotTemperaturePlainEnglish =
        "How often bots pick varied/creative lines among allowed moves (0.00 = always #1 pick; higher = more variety).";

    public const string MaxRegretCapPlainEnglish =
        "Hard safety cap: the most win-rate % a bot is ever allowed to risk on a single move (0% = never deviate from optimal).";

    public static readonly float[] TemperaturePresets = { 0.00f, 0.35f, 0.70f, 1.00f };
    public static readonly (float Value, string Label)[] TempScaleTicks =
    {
        (0.00f, "0.00 Argmax"),
        (0.35f, "0.35"),
        (0.70f, "0.70"),
        (1.20f, "1.20 Wild"),
    };
    public static readonly int[] RegretCapLevels =
    {
        BotSoul.ChaosOff,
        BotSoul.ChaosSubtle,
        BotSoul.ChaosSpicy,
        BotSoul.ChaosFullGremlin,
    };

    public static float NormalizeTemp(float temp)
    {
        if (!float.IsFinite(temp)) return MinTemp;
        float clamped = Math.Clamp(temp, MinTemp, MaxTemp);
        float quantized = MathF.Round(clamped / TempStep) * TempStep;
        return Math.Clamp(MathF.Round(quantized, 2), MinTemp, MaxTemp);
    }

    public static float TempScaleFraction(float temp) =>
        MaxTemp > MinTemp ? Math.Clamp((NormalizeTemp(temp) - MinTemp) / (MaxTemp - MinTemp), 0.0f, 1.0f) : 0.0f;

    public static float StepTemp(float temp, float delta) =>
        NormalizeTemp(NormalizeTemp(temp) + delta);

    public static string FormatTempPillText(float temp, int chaosLevel)
    {
        float t = NormalizeTemp(temp);
        int normChaos = BotSoul.NormalizePersonalityChaos(chaosLevel);
        return normChaos == BotSoul.ChaosOff
            ? $"T = {t:0.00} (ignored at ε=0%)"
            : $"T = {t:0.00}";
    }

    public static SquadSkillTier Resolve(float temp, int chaos)
    {
        float t = NormalizeTemp(temp);
        int normChaos = BotSoul.NormalizePersonalityChaos(chaos);
        if (t <= BotPersonalityDisplay.PureGmTempEpsilon && normChaos == BotSoul.ChaosOff)
        {
            return SquadSkillTier.PureGm;
        }
        if (MathF.Abs(t - BalancedTemp) < PresetMatchTol && normChaos == BotSoul.ChaosSubtle)
        {
            return SquadSkillTier.Balanced;
        }
        if (MathF.Abs(t - WildTemp) < PresetMatchTol && normChaos == BotSoul.ChaosSpicy)
        {
            return SquadSkillTier.Wild;
        }
        return SquadSkillTier.Custom;
    }

    public static (float Temp, int Chaos) Values(SquadSkillTier tier) => tier switch
    {
        SquadSkillTier.PureGm => (PureGmTemp, BotSoul.ChaosOff),
        SquadSkillTier.Balanced => (BalancedTemp, BotSoul.ChaosSubtle),
        SquadSkillTier.Wild => (WildTemp, BotSoul.ChaosSpicy),
        _ => (BalancedTemp, BotSoul.ChaosSubtle),
    };

    public static SquadSkillTier NextTier(SquadSkillTier current) => current switch
    {
        SquadSkillTier.PureGm => SquadSkillTier.Balanced,
        SquadSkillTier.Balanced => SquadSkillTier.Wild,
        _ => SquadSkillTier.PureGm,
    };

    public static string FormatSegmentLabel(SquadSkillTier tier) => tier switch
    {
        SquadSkillTier.PureGm => "👑 GM",
        SquadSkillTier.Balanced => "⚖ Balanced",
        SquadSkillTier.Wild => "🔥 Wild",
        _ => "🎛 Custom",
    };

    public static string FormatRegretCapLabel(int chaosLevel) => BotSoul.NormalizePersonalityChaos(chaosLevel) switch
    {
        BotSoul.ChaosOff => "0% (Argmax)",
        BotSoul.ChaosSubtle => "1.5%",
        BotSoul.ChaosSpicy => "5%",
        _ => "15% (30% spike)",
    };

    public static string FormatRegretCapShort(int chaosLevel) => BotSoul.NormalizePersonalityChaos(chaosLevel) switch
    {
        BotSoul.ChaosOff => "0%",
        BotSoul.ChaosSubtle => "1.5%",
        BotSoul.ChaosSpicy => "5%",
        _ => "15%",
    };

    public static string FormatRegretCapTooltip(int chaosLevel) => BotSoul.NormalizePersonalityChaos(chaosLevel) switch
    {
        BotSoul.ChaosOff => "ε = 0.0 pp — Pure optimal argmax always (ΔP(win) ≤ 0%). T has no effect; disables role bias, Gremlin event overrides, and directive refusals.",
        BotSoul.ChaosSubtle => "ε = 1.5 pp — Subtle regret cap (ΔP(win) ≤ 1.5% per combat move, even on mood spikes). Safe Mode active; never refuses urgent orders.",
        BotSoul.ChaosSpicy => "ε = 5.0 pp — Relaxed regret cap (ΔP(win) ≤ 5.0% per combat move). Allows Gremlin event greed and occasional directive pushback.",
        _ => "ε = 15.0 pp base / 30.0 pp mood tail-spike — High combat regret cap. Still filters out zero-effect / suicidal actions.",
    };

    public static string FormatCustomBadge(float temp, int chaosLevel) =>
        $"🎛 Custom (T={NormalizeTemp(temp):0.00}, ε={FormatRegretCapShort(chaosLevel)})";

    public static string FormatFormulaLine(float temp, int chaosLevel)
    {
        int normChaos = BotSoul.NormalizePersonalityChaos(chaosLevel);
        float t = NormalizeTemp(temp);
        if (normChaos == BotSoul.ChaosOff)
        {
            return "π(a) = argmax z_a  (ε = 0% locks pure optimal argmax; T has no effect)";
        }
        if (t <= BotPersonalityDisplay.PureGmTempEpsilon)
        {
            return "π(a) = argmax(z_a + role_bias)  s.t.  ΔP(win) ≤ ε  (deterministic role tilt)";
        }
        return "π(a) ∝ exp((z_a + role_bias) / T)  s.t.  ΔP(win) ≤ ε  (ΔP ≈ 0.045·(0.5+2p(1-p))·(z_max-z_a))";
    }

    public static string FormatFormulaTooltip() =>
        "Exact SafeRegret decision policy (combat):\n" +
        "• z_a = raw SpireNet policy logit for legal action a (z_max = best logit).\n" +
        "• role_bias = personality logit tilt scaled by ε (Gremlin attacks/elites; 0 for Steady/Tryhard/Stoic).\n" +
        "• T = Bot Temperature (effective T = clamp(T + offset(role)·scale(ε), 0.0, 1.5) when T > 0 & ε > 0%).\n" +
        "• ε = Max Regret Cap on ΔP(win) per move: 0% | 1.5% | 5% | 15% (30% on mood tail-spike).\n" +
        "• Sensitivity proxy: ΔP ≈ 0.045·(0.5 + 2p(1-p))·(z_max - z_a), p = clamp(P(win), 0.05, 0.95).";

    public static string FormatShortLabel(float temp, int chaos) => Resolve(temp, chaos) switch
    {
        SquadSkillTier.PureGm => "GM",
        SquadSkillTier.Balanced => "Balanced",
        SquadSkillTier.Wild => "Wild",
        _ => $"T={NormalizeTemp(temp):0.00} ε={FormatRegretCapShort(chaos)}",
    };

    public static string FormatConsequenceLine(SquadSkillTier tier, int effectiveChaos, float temp, bool isHeuristic = false)
    {
        if (isHeuristic)
        {
            return "Heuristic brain active — T & ε ignored.";
        }
        int normChaos = BotSoul.NormalizePersonalityChaos(effectiveChaos);
        float t = NormalizeTemp(temp);
        return tier switch
        {
            SquadSkillTier.PureGm => "👑 GM (T=0.00, ε=0%) · π(a) = argmax z_a — Roles & Banter talk only.",
            SquadSkillTier.Balanced => "⚖ Balanced (T=0.35, ε=1.5%) · ΔP(win) ≤ 1.5% per combat move.",
            SquadSkillTier.Wild => "🔥 Wild (T=0.70, ε=5%) · ΔP(win) ≤ 5% per combat move (may push back).",
            _ when normChaos == BotSoul.ChaosOff =>
                $"{FormatCustomBadge(t, normChaos)} · ΔP(win) ≤ 0% (argmax locked; T ignored).",
            _ when t <= BotPersonalityDisplay.PureGmTempEpsilon =>
                $"{FormatCustomBadge(0.0f, normChaos)} · ΔP(win) ≤ {FormatRegretCapShort(normChaos)} (det. tilt).",
            _ =>
                $"{FormatCustomBadge(t, normChaos)} · ΔP(win) ≤ {FormatRegretCapShort(normChaos)}.",
        };
    }

    public static string FormatTooltip(SquadSkillTier tier) => tier switch
    {
        SquadSkillTier.PureGm => "Resets T = 0.00, ε = 0% — SpireNet's exact argmax move every time (ΔP(win) ≤ 0%). Roles & Banter affect talk/doodles only. Applies next move.",
        SquadSkillTier.Balanced => "Resets T = 0.35, ε = 1.5% — Softmax variety capped at ΔP(win) ≤ 1.5% per combat move. Applies next move.",
        SquadSkillTier.Wild => "Resets T = 0.70, ε = 5% — Spicy off-meta lines capped at ΔP(win) ≤ 5% per combat move. Bots may push back on squad orders. Applies next move.",
        _ => "Custom (T, ε) set in F5 › Bots & Skill. Click any preset to reset both.",
    };

    public static bool ShouldShowLowHpNudge(
        int hp,
        int maxHp,
        SquadSkillTier tier,
        bool inCombat,
        bool dismissedThisCombat,
        bool isReadOnly = false,
        int effectiveChaos = -1)
    {
        if (isReadOnly || !inCombat || dismissedThisCombat || tier == SquadSkillTier.PureGm)
        {
            return false;
        }
        if (effectiveChaos == BotSoul.ChaosOff)
        {
            return false;
        }
        if (maxHp <= 0 || hp <= 0)
        {
            return false;
        }
        return (float)hp / maxHp <= NudgeHpFrac + 1e-6f;
    }

    public static bool PresetsMatch(
        float cfgTemp,
        int cfgChaos,
        int cfgTrash,
        float presetTemp,
        int presetChaos,
        int presetTrash)
    {
        if (cfgTrash != presetTrash) return false;
        float ct = NormalizeTemp(cfgTemp);
        float pt = NormalizeTemp(presetTemp);
        int cc = BotSoul.NormalizePersonalityChaos(cfgChaos);
        int pc = BotSoul.NormalizePersonalityChaos(presetChaos);
        return MathF.Abs(ct - pt) < PresetMatchTol && cc == pc;
    }
}
