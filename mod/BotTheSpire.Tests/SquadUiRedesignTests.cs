using System;
using System.Collections.Generic;
using BotTheSpire.Brain;
using BotTheSpire.Driver;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class SquadUiRedesignTests
{
    // =========================================================================
    //  1. Independent (T, ε) Quadrants & Hard Cap at ε = 0%
    // =========================================================================

    [Theory]
    [InlineData(0.00f)]
    [InlineData(0.35f)]
    [InlineData(0.70f)]
    [InlineData(1.00f)]
    [InlineData(float.NaN)]
    public void Quadrant_ZeroRegretCap_AlwaysForcesPureArgmax_RegardlessOfTemperature(float baseTemp)
    {
        int effectiveChaos = BotPersonalityDisplay.EffectivePlayChaos(baseTemp, BotSoul.ChaosOff);
        Assert.Equal(BotSoul.ChaosOff, effectiveChaos);
        Assert.Equal(0f, BotSoul.GetChaosBiasScale(effectiveChaos));
        Assert.Equal(0f, BotSoul.GetChaosTemperatureScale(effectiveChaos));

        foreach (string pers in BotPersonalityDisplay.All)
        {
            Assert.Equal(0.0f, BotPersonalityDisplay.EffectiveTemperature(baseTemp, pers, BotSoul.ChaosOff));
            Assert.False(BotPersonalityDisplay.ShouldUseSafeRegretProjection(effectiveChaos, 0.0f, hasSeatBias: true));
            Assert.False(BotPersonalityDisplay.ShouldUseSafeRegretProjection(effectiveChaos, baseTemp, hasSeatBias: false));
        }

        Assert.False(BotPersonalityDisplay.ShouldRequestRawLogitsForSafeProjection(
            baseTemp, BotSoul.ChaosOff, hasAnyPersonalityBias: true, hasAnyNonZeroSeatTemp: true));

        string formula = SquadSkillMath.FormatFormulaLine(baseTemp, BotSoul.ChaosOff);
        Assert.Contains("argmax z_a", formula);
        Assert.Contains("T has no effect", formula);
    }

    [Theory]
    [InlineData(BotSoul.ChaosSubtle)]
    [InlineData(BotSoul.ChaosSpicy)]
    [InlineData(BotSoul.ChaosFullGremlin)]
    public void Quadrant_ZeroTemp_PositiveRegretCap_DeterministicTiltedArgmax_NoDivByZero(int chaosLevel)
    {
        int effectiveChaos = BotPersonalityDisplay.EffectivePlayChaos(0.0f, chaosLevel);
        Assert.Equal(chaosLevel, effectiveChaos);
        Assert.Equal(SquadSkillTier.Custom, SquadSkillMath.Resolve(0.0f, chaosLevel));

        // Zero base temp stays 0.0f even for Clown / HypeMan / Gremlin so no random sampling leaks in.
        foreach (string pers in BotPersonalityDisplay.All)
        {
            Assert.Equal(0.0f, BotPersonalityDisplay.EffectiveTemperature(0.0f, pers, chaosLevel));
        }

        // Role bias alone routes through SafeRegretProjector at T=0.00.
        Assert.True(BotPersonalityDisplay.ShouldUseSafeRegretProjection(effectiveChaos, 0.0f, hasSeatBias: true));
        Assert.True(BotPersonalityDisplay.ShouldRequestRawLogitsForSafeProjection(
            0.0f, chaosLevel, hasAnyPersonalityBias: true, hasAnyNonZeroSeatTemp: false));

        // Formula accurately describes deterministic role tilt.
        string formula = SquadSkillMath.FormatFormulaLine(0.0f, chaosLevel);
        Assert.Contains("argmax(z_a + role_bias)", formula);
        Assert.Contains("deterministic", formula);

        // SafeRegretProjector handles T=0.00 with ε > 0 deterministically without NaN/div-by-zero.
        float[] logits = { 2.00f, 1.90f, 0.50f };
        float[] pwins = { 0.70f, 0.67f, 0.20f }; // idx 1 has 3.0pp regret (inside 5%/15%, outside 1.5%); idx 2 has 50pp regret
        float[] tilt = { 0.0f, 1.0f, 10.0f };
        float[] outProbs = new float[3];
        var res = BotTheSpire.Brain.Dynamics.SafeRegretProjector.ProjectWithExactPwin(
            logits, pwins, tilt, chaosLevel, temperature: 0.0f,
            BotTheSpire.Brain.Dynamics.ImpulseTier.Calm, new Random(42), outProbs);

        foreach (float p in outProbs) Assert.True(float.IsFinite(p));
        int expected = chaosLevel == BotSoul.ChaosSubtle ? 0 : 1;
        Assert.Equal(expected, res.ChosenIndex);
        Assert.Equal(1.0f, outProbs[expected]);
        Assert.True(res.EstimatedRegret <= res.BudgetEpsilon + 1e-6f);
    }

    [Fact]
    public void Quadrant_PositiveTemp_HighRegretCap_CustomPillActive_AndSoftmaxWithinCap()
    {
        float temp = 0.70f;
        int chaos = BotSoul.ChaosFullGremlin;

        Assert.Equal(chaos, BotPersonalityDisplay.EffectivePlayChaos(temp, chaos));
        Assert.Equal(SquadSkillTier.Custom, SquadSkillMath.Resolve(temp, chaos));
        Assert.Equal("🎛 Custom (T=0.70, ε=15%)", SquadSkillMath.FormatCustomBadge(temp, chaos));

        string cons = SquadSkillMath.FormatConsequenceLine(SquadSkillTier.Custom, chaos, temp);
        Assert.Contains("Custom (T=0.70, ε=15%)", cons);
        Assert.Contains("ΔP(win) ≤ 15%", cons);

        string formula = SquadSkillMath.FormatFormulaLine(temp, chaos);
        Assert.Contains("exp((z_a + role_bias) / T)", formula);
        Assert.Contains("ΔP(win) ≤ ε", formula);

        float[] logits = { 2.0f, 1.6f, 0.1f };
        float[] pwins = { 0.70f, 0.60f, 0.15f }; // idx 1 = 10pp (allowed at 15%), idx 2 = 55pp (blocked)
        float[] tilt = { 0f, 0.2f, 5.0f };
        float[] outProbs = new float[3];
        var rng = new Random(123);
        int sawIdx0 = 0, sawIdx1 = 0;
        for (int i = 0; i < 60; i++)
        {
            var res = BotTheSpire.Brain.Dynamics.SafeRegretProjector.ProjectWithExactPwin(
                logits, pwins, tilt, chaos, temp,
                BotTheSpire.Brain.Dynamics.ImpulseTier.Calm, rng, outProbs);
            Assert.NotEqual(2, res.ChosenIndex);
            Assert.True(res.EstimatedRegret <= 0.15f + 1e-6f);
            Assert.Equal(0f, outProbs[2]);
            if (res.ChosenIndex == 0) sawIdx0++;
            if (res.ChosenIndex == 1) sawIdx1++;
        }
        Assert.True(sawIdx0 > 0 && sawIdx1 > 0, "Expected softmax sampling across admissible actions");
    }

    [Fact]
    public void SquadSkillMath_PresetsResetBothTAndEps_AndMatchStrictly()
    {
        (float gmT, int gmC) = SquadSkillMath.Values(SquadSkillTier.PureGm);
        Assert.Equal(0.00f, gmT);
        Assert.Equal(BotSoul.ChaosOff, gmC);

        (float balT, int balC) = SquadSkillMath.Values(SquadSkillTier.Balanced);
        Assert.Equal(0.35f, balT);
        Assert.Equal(BotSoul.ChaosSubtle, balC);

        (float wildT, int wildC) = SquadSkillMath.Values(SquadSkillTier.Wild);
        Assert.Equal(0.70f, wildT);
        Assert.Equal(BotSoul.ChaosSpicy, wildC);

        foreach (SquadSkillTier tier in new[] { SquadSkillTier.PureGm, SquadSkillTier.Balanced, SquadSkillTier.Wild })
        {
            (float t, int c) = SquadSkillMath.Values(tier);
            Assert.Equal(tier, SquadSkillMath.Resolve(t, c));
            Assert.True(SquadSkillMath.PresetsMatch(t, c, 1, t, c, 1));
        }

        // Non-preset combinations strictly resolve to Custom (never falsely light up a preset).
        Assert.Equal(SquadSkillTier.Custom, SquadSkillMath.Resolve(0.70f, BotSoul.ChaosOff));
        Assert.Equal(SquadSkillTier.Custom, SquadSkillMath.Resolve(0.00f, BotSoul.ChaosSpicy));
        Assert.Equal(SquadSkillTier.Custom, SquadSkillMath.Resolve(0.00f, BotSoul.ChaosFullGremlin));
        Assert.Equal(SquadSkillTier.Custom, SquadSkillMath.Resolve(0.70f, BotSoul.ChaosFullGremlin));
        Assert.Equal(SquadSkillTier.Custom, SquadSkillMath.Resolve(1.00f, BotSoul.ChaosSubtle));
        Assert.Equal(SquadSkillTier.Custom, SquadSkillMath.Resolve(0.35f, BotSoul.ChaosFullGremlin));
        Assert.Equal(SquadSkillTier.Custom, SquadSkillMath.Resolve(0.45f, BotSoul.ChaosSubtle));

        Assert.False(SquadSkillMath.PresetsMatch(0.70f, BotSoul.ChaosOff, 1, 0.00f, BotSoul.ChaosOff, 1));
        Assert.False(SquadSkillMath.PresetsMatch(0.00f, BotSoul.ChaosFullGremlin, 1, 0.00f, BotSoul.ChaosOff, 1));

        // Slider clamping and stepping stay cleanly within [0.00, 1.20] on 0.05 steps.
        Assert.Equal(0.00f, SquadSkillMath.StepTemp(0.00f, -0.05f));
        Assert.Equal(0.40f, SquadSkillMath.StepTemp(0.35f, +0.05f));
        Assert.Equal(1.20f, SquadSkillMath.StepTemp(1.20f, +0.05f));
        Assert.Equal(1.20f, SquadSkillMath.StepTemp(1.50f, +0.05f));

        // Regret cap labels drop "Play-Chaos" / "Full Gremlin" jargon.
        Assert.Equal("0% (Argmax)", SquadSkillMath.FormatRegretCapLabel(BotSoul.ChaosOff));
        Assert.Equal("1.5%", SquadSkillMath.FormatRegretCapLabel(BotSoul.ChaosSubtle));
        Assert.Equal("5%", SquadSkillMath.FormatRegretCapLabel(BotSoul.ChaosSpicy));
        Assert.Equal("15% (30% spike)", SquadSkillMath.FormatRegretCapLabel(BotSoul.ChaosFullGremlin));
    }

    [Fact]
    public void SquadSkillMath_SliderNormalization_Legacy105_ScaleTicks_AndPlainEnglishCopy()
    {
        // Range constants match continuous HSlider [0.00, 1.20] step 0.05.
        Assert.Equal(0.00f, SquadSkillMath.MinTemp);
        Assert.Equal(1.20f, SquadSkillMath.MaxTemp);
        Assert.Equal(0.05f, SquadSkillMath.TempStep);

        // Every 0.05 step from 0.00 to 1.20 round-trips cleanly (including legacy 1.05 and DevApi 0.70 / 0.40).
        for (int i = 0; i <= 24; i++)
        {
            float expected = MathF.Round(i * 0.05f, 2);
            Assert.Equal(expected, SquadSkillMath.NormalizeTemp(expected));
        }
        Assert.Equal(1.05f, SquadSkillMath.NormalizeTemp(1.05f));
        Assert.Equal(0.70f, SquadSkillMath.NormalizeTemp(0.7f));
        Assert.Equal(0.40f, SquadSkillMath.NormalizeTemp(0.4f));
        Assert.Equal(0.45f, SquadSkillMath.NormalizeTemp(0.45f));

        // Quantization and clamping.
        Assert.Equal(0.35f, SquadSkillMath.NormalizeTemp(0.37f));
        Assert.Equal(0.40f, SquadSkillMath.NormalizeTemp(0.38f));
        Assert.Equal(1.20f, SquadSkillMath.NormalizeTemp(1.50f));
        Assert.Equal(1.20f, SquadSkillMath.NormalizeTemp(2.00f));
        Assert.Equal(0.00f, SquadSkillMath.NormalizeTemp(-0.25f));
        Assert.Equal(0.00f, SquadSkillMath.NormalizeTemp(float.NaN));
        Assert.Equal(0.00f, SquadSkillMath.NormalizeTemp(float.PositiveInfinity));

        // Scale fractions align slider thumb positions accurately.
        Assert.Equal(0.0f, SquadSkillMath.TempScaleFraction(0.00f), precision: 4);
        Assert.Equal(0.35f / 1.20f, SquadSkillMath.TempScaleFraction(0.35f), precision: 4);
        Assert.Equal(0.70f / 1.20f, SquadSkillMath.TempScaleFraction(0.70f), precision: 4);
        Assert.Equal(0.875f, SquadSkillMath.TempScaleFraction(1.05f), precision: 4);
        Assert.Equal(1.0f, SquadSkillMath.TempScaleFraction(1.20f), precision: 4);
        Assert.Equal(1.0f, SquadSkillMath.TempScaleFraction(1.50f), precision: 4);

        // Readout pill highlights exact T or marks ignored at ε = 0%.
        Assert.Equal("T = 1.05", SquadSkillMath.FormatTempPillText(1.05f, BotSoul.ChaosSpicy));
        Assert.Equal("T = 1.05 (ignored at ε=0%)", SquadSkillMath.FormatTempPillText(1.05f, BotSoul.ChaosOff));
        Assert.Equal("T = 0.00 (ignored at ε=0%)", SquadSkillMath.FormatTempPillText(0.00f, BotSoul.ChaosOff));
        Assert.Equal("T = 0.00", SquadSkillMath.FormatTempPillText(0.00f, BotSoul.ChaosSubtle));
        Assert.Equal("T = 1.20", SquadSkillMath.FormatTempPillText(1.50f, BotSoul.ChaosFullGremlin));

        // Scale ticks span the slider cleanly.
        Assert.Equal(4, SquadSkillMath.TempScaleTicks.Length);
        Assert.Equal((0.00f, "0.00 Argmax"), SquadSkillMath.TempScaleTicks[0]);
        Assert.Equal((0.35f, "0.35"), SquadSkillMath.TempScaleTicks[1]);
        Assert.Equal((0.70f, "0.70"), SquadSkillMath.TempScaleTicks[2]);
        Assert.Equal((1.20f, "1.20 Wild"), SquadSkillMath.TempScaleTicks[3]);

        // Plain-English captions are present and explain both controls clearly.
        Assert.Contains("0.00", SquadSkillMath.BotTemperaturePlainEnglish);
        Assert.Contains("variety", SquadSkillMath.BotTemperaturePlainEnglish, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("win-rate %", SquadSkillMath.MaxRegretCapPlainEnglish, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0%", SquadSkillMath.MaxRegretCapPlainEnglish);
    }

    [Fact]
    public void SquadSkillMath_ConsequenceLine_ExplicitValuesAndFormulas()
    {
        string gmLine = SquadSkillMath.FormatConsequenceLine(SquadSkillTier.PureGm, BotSoul.ChaosOff, 0.0f);
        Assert.Contains("T=0.00", gmLine);
        Assert.Contains("ε=0%", gmLine);
        Assert.Contains("argmax z_a", gmLine);
        Assert.DoesNotContain("Impure", gmLine, StringComparison.OrdinalIgnoreCase);

        string heurLine = SquadSkillMath.FormatConsequenceLine(SquadSkillTier.PureGm, BotSoul.ChaosOff, 0.0f, isHeuristic: true);
        Assert.Contains("Heuristic", heurLine);

        string wildLine = SquadSkillMath.FormatConsequenceLine(SquadSkillTier.Wild, BotSoul.ChaosSpicy, 0.70f);
        Assert.Contains("T=0.70", wildLine);
        Assert.Contains("ε=5%", wildLine);
        Assert.Contains("push back", wildLine, StringComparison.OrdinalIgnoreCase);

        string customZeroEps = SquadSkillMath.FormatConsequenceLine(SquadSkillTier.Custom, BotSoul.ChaosOff, 0.70f);
        Assert.Contains("Custom (T=0.70, ε=0%)", customZeroEps);
        Assert.Contains("argmax locked", customZeroEps);

        string customZeroT = SquadSkillMath.FormatConsequenceLine(SquadSkillTier.Custom, BotSoul.ChaosSpicy, 0.00f);
        Assert.Contains("Custom (T=0.00, ε=5%)", customZeroT);
        Assert.Contains("ΔP(win) ≤ 5%", customZeroT);
    }

    // =========================================================================
    //  2. Non-GM SafeRegretProjector Bypass Fix (Clown / Hype Man without Gremlin)
    // =========================================================================

    [Theory]
    [InlineData("HypeMan", 0.35f, BotSoul.ChaosSubtle)]
    [InlineData("Clown", 0.35f, BotSoul.ChaosSubtle)]
    [InlineData("Gremlin", 0.70f, BotSoul.ChaosSpicy)]
    public void NonGm_RoutesThroughSafeRegretProjector_EvenWithZeroGremlinBias(string personality, float baseTemp, int chaos)
    {
        int effectiveChaos = BotPersonalityDisplay.EffectivePlayChaos(baseTemp, chaos);
        Assert.Equal(chaos, effectiveChaos);

        float seatTemp = BotPersonalityDisplay.EffectiveTemperature(baseTemp, personality, chaos);
        Assert.True(seatTemp > baseTemp);

        Assert.True(BotPersonalityDisplay.ShouldUseSafeRegretProjection(effectiveChaos, seatTemp, hasSeatBias: false));
        Assert.True(BotPersonalityDisplay.ShouldRequestRawLogitsForSafeProjection(
            baseTemp, chaos, hasAnyPersonalityBias: false, hasAnyNonZeroSeatTemp: true));
    }

    // =========================================================================
    //  3. Low-HP Rescue Nudge Thresholds
    // =========================================================================

    [Theory]
    [InlineData(1, 72, SquadSkillTier.Balanced, true, false, false, -1, true)]
    [InlineData(1, 72, SquadSkillTier.Wild, true, false, false, -1, true)]
    [InlineData(1, 72, SquadSkillTier.PureGm, true, false, false, -1, false)]
    [InlineData(1, 72, SquadSkillTier.Custom, true, false, false, BotSoul.ChaosOff, false)] // ε=0% already argmax!
    [InlineData(1, 72, SquadSkillTier.Custom, true, false, false, BotSoul.ChaosSpicy, true)]
    [InlineData(11, 72, SquadSkillTier.Balanced, true, false, false, -1, false)] // 15.27%
    [InlineData(10, 72, SquadSkillTier.Balanced, true, false, false, -1, true)]  // 13.89%
    [InlineData(1, 72, SquadSkillTier.Balanced, true, true, false, -1, false)]   // dismissed
    [InlineData(1, 72, SquadSkillTier.Balanced, false, false, false, -1, false)] // out of combat
    [InlineData(0, 72, SquadSkillTier.Balanced, true, false, false, -1, false)]  // dead
    [InlineData(1, 72, SquadSkillTier.Balanced, true, false, true, -1, false)]   // read-only client
    public void LowHpNudge_RespectsExactThresholdsAndGuards(
        int hp, int maxHp, SquadSkillTier tier, bool inCombat, bool dismissed, bool readOnly, int effChaos, bool expected)
    {
        Assert.Equal(expected, SquadSkillMath.ShouldShowLowHpNudge(hp, maxHp, tier, inCombat, dismissed, readOnly, effChaos));
    }

    // =========================================================================
    //  4. Hybrid MP Real NetId & Run-Scoped Seat Personality Resolution
    // =========================================================================

    [Fact]
    public void SeatPersonalityResolver_PriorityAndRealNetIdSafety()
    {
        string[] cfg = { "Tryhard", "Stoic", "Gremlin" };

        // Non-AI (local/human/AFK) seat always stays Balanced even if an override string is passed
        Assert.Equal("Balanced", SeatPersonalityResolver.Resolve(true, "Gremlin", isAiSeat: false, isHybrid: false, "Clown", cfg, seat: 0));

        // Override wins over both Hybrid bridge and Solo config defaults
        Assert.Equal("Clown", SeatPersonalityResolver.Resolve(true, "Clown", isAiSeat: true, isHybrid: true, "Gremlin", cfg, seat: 2));
        Assert.Equal("HypeMan", SeatPersonalityResolver.Resolve(true, "HypeMan", isAiSeat: true, isHybrid: false, null, cfg, seat: 1));

        // Without override: Hybrid reads bridge (real NetId lookup), Solo reads cfg[seat-1]
        Assert.Equal("Gremlin", SeatPersonalityResolver.Resolve(false, null, isAiSeat: true, isHybrid: true, "Gremlin", cfg, seat: 2));
        Assert.Equal("Stoic", SeatPersonalityResolver.Resolve(false, null, isAiSeat: true, isHybrid: false, null, cfg, seat: 2));
        Assert.Equal("Balanced", SeatPersonalityResolver.Resolve(false, null, isAiSeat: true, isHybrid: false, null, cfg, seat: 9));

        // Real NetId resolver never fabricates 9001 + slot
        Assert.Equal(9003UL, SeatPersonalityResolver.ResolveRealNetId(true, 9003UL));
        Assert.Null(SeatPersonalityResolver.ResolveRealNetId(true, 0UL));
        Assert.Null(SeatPersonalityResolver.ResolveRealNetId(true, null));
        Assert.Null(SeatPersonalityResolver.ResolveRealNetId(false, 9001UL));

        // Promote maps Hybrid via BotSlotIndex(netId) and Solo via seat - 1
        Assert.Equal(2, SeatPersonalityResolver.ResolveSlotIndexForPromote(isHybrid: true, botSlotIndexFromNetId: 2, seat: 1));
        Assert.Equal(-1, SeatPersonalityResolver.ResolveSlotIndexForPromote(isHybrid: true, botSlotIndexFromNetId: -1, seat: 1));
        Assert.Equal(0, SeatPersonalityResolver.ResolveSlotIndexForPromote(isHybrid: false, botSlotIndexFromNetId: -1, seat: 1));
        Assert.Equal(-1, SeatPersonalityResolver.ResolveSlotIndexForPromote(isHybrid: false, botSlotIndexFromNetId: -1, seat: 4));
    }

    // =========================================================================
    //  5. UiScaleMath 1.40x Default Bug Regression & Multi-Resolution Sizing
    // =========================================================================

    [Theory]
    [InlineData(1280f, 800f, 0.0f)]   // Steam Deck Auto (s = 1.19x)
    [InlineData(1920f, 1080f, 0.0f)]  // 1080p Auto (s = 1.40x — MUST stay Full!)
    [InlineData(2560f, 1440f, 0.0f)]  // 1440p Auto (s = 1.61x)
    [InlineData(1920f, 1080f, 1.50f)] // 150% Desktop (s = 2.10x)
    public void SquadLiveMath_BadgeMode_StaysFullAcrossAllDefaultAndHighScales(float vpW, float vpH, float overrideScale)
    {
        float effScale = UiScaleMath.ComputeEffectiveScale(vpH, overrideScale);
        float deckW = MathF.Min(UiScaleMath.ScaledPx(SquadPanelDeckMath.DeckWidthPx, effScale), vpW - 8f);
        float innerW = deckW - 2f * UiScaleMath.ScaledInt(4, effScale, 3) - 2f * UiScaleMath.ScaledInt(8, effScale, 6);

        Assert.Equal(PersonalityBadgeMode.Full, SquadLiveMath.BadgeMode(effScale, innerW));
        Assert.True(deckW <= vpW - 8f + 0.01f);
    }

    [Fact]
    public void SquadLiveMath_BadgeMode_CollapsesOnlyWhenRefInnerWidthTooNarrow()
    {
        Assert.Equal(PersonalityBadgeMode.IconOnly, SquadLiveMath.BadgeMode(1.0f, 300f));
        Assert.Equal(PersonalityBadgeMode.IconOnly, SquadLiveMath.BadgeMode(1.4f, 300f * 1.4f));
        Assert.Equal(PersonalityBadgeMode.Full, SquadLiveMath.BadgeMode(1.4f, 364f * 1.4f));
    }

    // =========================================================================
    //  6. Personality Display, Cycle Order, Chaos-Aware Effect Copy & WCAG >= 4.5:1
    // =========================================================================

    [Fact]
    public void BotPersonalityDisplay_AllOrderUnchanged_UiCycleOrderUnique_AndContrastPassesWcagAA()
    {
        Assert.Equal(new[] { "Balanced", "HypeMan", "Tryhard", "Gremlin", "Stoic", "Clown" }, BotPersonalityDisplay.All);
        Assert.Equal(6, new HashSet<string>(BotPersonalityDisplay.UiCycleOrder).Count);
        Assert.Equal("🧭 Steady", BotPersonalityDisplay.FormatShortBadge("Balanced"));
        Assert.Equal("Balanced", BotPersonalityDisplay.Normalize("Steady"));

        // Walk full UI cycle and return to start
        string cur = BotPersonalityDisplay.Balanced;
        for (int i = 0; i < 6; i++) cur = BotPersonalityDisplay.NextForUi(cur);
        Assert.Equal(BotPersonalityDisplay.Balanced, cur);

        // WCAG AA >= 4.5:1 on badge dark slate bg #1E2B30 (0.118, 0.169, 0.188)
        foreach (string pid in BotPersonalityDisplay.All)
        {
            (float r, float g, float b) = BotPersonalityDisplay.AccentRgb(pid);
            float ratio = UiContrastMath.ContrastRatio(r, g, b, 0.118f, 0.169f, 0.188f);
            Assert.True(ratio >= 4.5f, $"{pid} contrast {ratio:F2}:1 < 4.5:1 on #1E2B30");

            string effOff = SquadLiveMath.FormatPersonalityEffect(pid, BotSoul.ChaosOff);
            Assert.Contains("still plays pure GM", effOff);
        }
    }

    [Fact]
    public void SquadLiveMath_ScopeHeader_HpTone_Truncate_AndOrderLabels()
    {
        Assert.Equal("THIS RUN · 2H · 2 AI · LIVE", SquadLiveMath.FormatScopeHeader(2, 2, isHybrid: true, isClient: false, isGameOver: false));
        Assert.Equal("THIS RUN · 3 AI BOTS · LIVE", SquadLiveMath.FormatScopeHeader(1, 3, isHybrid: false, isClient: false, isGameOver: false));
        Assert.Equal("THIS RUN · 2 AI · HOST-CONTROLLED", SquadLiveMath.FormatScopeHeader(2, 2, isHybrid: true, isClient: true, isGameOver: false));
        Assert.Equal("THIS RUN · 2 AI BOTS · RUN OVER", SquadLiveMath.FormatScopeHeader(2, 2, isHybrid: true, isClient: false, isGameOver: true));

        Assert.Equal(HpToneKind.Dead, SquadLiveMath.GetHpTone(0, 72, alive: true));
        Assert.Equal(HpToneKind.Dead, SquadLiveMath.GetHpTone(10, 72, alive: false));
        Assert.Equal(HpToneKind.Critical, SquadLiveMath.GetHpTone(1, 72, alive: true));
        Assert.Equal(HpToneKind.Low, SquadLiveMath.GetHpTone(20, 72, alive: true));
        Assert.Equal(HpToneKind.Ok, SquadLiveMath.GetHpTone(60, 72, alive: true));

        Assert.Equal("Superlong…", SquadLiveMath.TruncateName("Superlongname", 10));
        Assert.Equal("⚔ Stance", SquadLiveMath.FormatStanceOrderLabel(0));
        Assert.Equal("🛡 Safe", SquadLiveMath.FormatStanceOrderLabel(1));
        Assert.Equal("⚔ Aggro!", SquadLiveMath.FormatStanceOrderLabel(2));
        Assert.Equal("🧪 Potions", SquadLiveMath.FormatPotionsOrderLabel(0));
        Assert.Equal("🧪 Save", SquadLiveMath.FormatPotionsOrderLabel(1));
        Assert.Equal("🧪 Use!", SquadLiveMath.FormatPotionsOrderLabel(2));
        Assert.Equal("💬 Banter: L3", BotInsanityDisplay.FormatCompactBadge(3));
    }
}
