using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Permanent Tier 1 SRE Regression Gate for:
///   1. WCAG 2.1 contrast ratio math (<see cref="UiContrastMath"/>) and high-contrast HUD pill palette
///      (<c>%</c>, <c>⚙</c>, <c>[?]</c>, <c>🎓 Live Tutor</c>) clearing &gt;= 6.0:1 in both inactive and active states.
///   2. Upgraded 100% baseline Tutor typography &amp; pill horizontal padding invariants across 85%–150% scales.
///   3. <see cref="ConfigMigration"/> schema versioning (<c>v0/v1 -&gt; v2</c> upgrades <c>ShowTutorMoveBadges</c>
///      to <c>true</c>, while <c>v2+</c> strictly preserves an explicit user choice of <c>false</c>).
/// </summary>
public sealed class UiContrastAndFitTests
{
    [Fact]
    public void ContrastRatio_KnownWcagAnchorsAndSymmetry()
    {
        float blackOnWhite = UiContrastMath.ContrastRatio(0f, 0f, 0f, 1f, 1f, 1f);
        float whiteOnBlack = UiContrastMath.ContrastRatio(1f, 1f, 1f, 0f, 0f, 0f);
        Assert.InRange(blackOnWhite, 20.99f, 21.01f);
        Assert.Equal(blackOnWhite, whiteOnBlack, precision: 4);

        float identical = UiContrastMath.ContrastRatio(0.35f, 0.50f, 0.55f, 0.35f, 0.50f, 0.55f);
        Assert.InRange(identical, 0.999f, 1.001f);
    }

    [Fact]
    public void HudPillInactivePalette_PercentAndGear_ExceedsSixToOneContrast()
    {
        float ratio = UiContrastMath.ContrastRatio(
            UiContrastMath.PillInactiveTextR,
            UiContrastMath.PillInactiveTextG,
            UiContrastMath.PillInactiveTextB,
            UiContrastMath.PillInactiveBgR,
            UiContrastMath.PillInactiveBgG,
            UiContrastMath.PillInactiveBgB);

        Assert.True(ratio >= 6.0f, $"Inactive %/⚙ contrast ratio was {ratio:F2}:1 (expected >= 6.0:1)");
        Assert.True(ratio >= 7.0f, $"Inactive %/⚙ contrast ratio was {ratio:F2}:1 (expected WCAG AAA >= 7.0:1)");
    }

    [Fact]
    public void HudPillActivePalette_PercentHintAndLiveTutor_ExceedsSixToOneContrast()
    {
        float ratio = UiContrastMath.ContrastRatio(
            UiContrastMath.PillActiveTextR,
            UiContrastMath.PillActiveTextG,
            UiContrastMath.PillActiveTextB,
            UiContrastMath.PillActiveBgR,
            UiContrastMath.PillActiveBgG,
            UiContrastMath.PillActiveBgB);

        Assert.True(ratio >= 6.0f, $"Active %/[?]/Live Tutor contrast ratio was {ratio:F2}:1 (expected >= 6.0:1)");
        Assert.True(ratio >= 7.0f, $"Active %/[?]/Live Tutor contrast ratio was {ratio:F2}:1 (expected WCAG AAA >= 7.0:1)");
    }

    [Fact]
    public void ContrastRatioOverOpaque_PenalizesDimTranslucentText()
    {
        float opaque = UiContrastMath.ContrastRatioOverOpaque(
            UiContrastMath.PillInactiveTextR, UiContrastMath.PillInactiveTextG, UiContrastMath.PillInactiveTextB, 1.0f,
            UiContrastMath.PillInactiveBgR, UiContrastMath.PillInactiveBgG, UiContrastMath.PillInactiveBgB);
        float dimTranslucent = UiContrastMath.ContrastRatioOverOpaque(
            UiContrastMath.PillInactiveTextR, UiContrastMath.PillInactiveTextG, UiContrastMath.PillInactiveTextB, 0.45f,
            UiContrastMath.PillInactiveBgR, UiContrastMath.PillInactiveBgG, UiContrastMath.PillInactiveBgB);

        Assert.True(dimTranslucent < opaque * 0.55f,
            $"Expected alpha=0.45 text ({dimTranslucent:F2}:1) to be strongly penalized vs opaque ({opaque:F2}:1)");
    }

    [Fact]
    public void ProbBadgePills_GoldTealCrimson_AllExceedSevenToOneWcagAaaContrast()
    {
        float goldRatio = UiContrastMath.ContrastRatio(
            UiContrastMath.ProbTopTextR, UiContrastMath.ProbTopTextG, UiContrastMath.ProbTopTextB,
            UiContrastMath.ProbTopBgR, UiContrastMath.ProbTopBgG, UiContrastMath.ProbTopBgB);
        float tealRatio = UiContrastMath.ContrastRatio(
            UiContrastMath.ProbRunnerTextR, UiContrastMath.ProbRunnerTextG, UiContrastMath.ProbRunnerTextB,
            UiContrastMath.ProbRunnerBgR, UiContrastMath.ProbRunnerBgG, UiContrastMath.ProbRunnerBgB);
        float crimsonRatio = UiContrastMath.ContrastRatio(
            UiContrastMath.ProbWarnTextR, UiContrastMath.ProbWarnTextG, UiContrastMath.ProbWarnTextB,
            UiContrastMath.ProbWarnBgR, UiContrastMath.ProbWarnBgG, UiContrastMath.ProbWarnBgB);

        Assert.True(goldRatio >= 7.0f, $"Gold ★ % pill contrast was {goldRatio:F2}:1 (expected WCAG AAA >= 7.0:1)");
        Assert.True(tealRatio >= 7.0f, $"Teal runner-up % pill contrast was {tealRatio:F2}:1 (expected WCAG AAA >= 7.0:1)");
        Assert.True(crimsonRatio >= 7.0f, $"Crimson warn % pill contrast was {crimsonRatio:F2}:1 (expected WCAG AAA >= 7.0:1)");
    }

    [Fact]
    public void UpgradedTutorBaselines_MeetComfortableDefaultAndScaleResponsiveness()
    {
        // Promoted Playtest #1 100% default baseline (1.40x effective scale at 1080p, ~1.56x Auto on 1200p Retina)
        float s100 = UiScaleMath.ComputeEffectiveScale(1080f, 1.00f);
        float s130 = UiScaleMath.ComputeEffectiveScale(1080f, 1.30f);
        float s150 = UiScaleMath.ComputeEffectiveScale(1080f, 1.50f);
        float sRetinaAuto = UiScaleMath.ComputeEffectiveScale(1200f, 0.0f);

        Assert.InRange(s100, 1.35f, 1.45f);
        Assert.InRange(sRetinaAuto, 1.45f, 1.60f);
        Assert.True(s130 / s100 >= 1.29f);
        Assert.True(s150 > s130);

        // User-facing Mod Options scale remains 1.00 at 100% so [100%] preset highlights accurately
        Assert.Equal(1.00f, UiScaleMath.ComputeUserScale(1080f, 1.00f), precision: 3);
        Assert.Equal(1, UiScaleMath.NearestPresetIndex(UiScaleMath.ComputeUserScale(1080f, 0.0f)));
        Assert.Equal(3, UiScaleMath.NearestPresetIndex(UiScaleMath.ComputeUserScale(1080f, 1.30f)));

        // Whisper & What-If promoted 100% defaults are comfortably large & clear 1.18x growth from 100% -> 130%
        Assert.True(UiScaleMath.ScaledFont(17, s100) >= 22);
        Assert.True(UiScaleMath.ScaledFont(22, s100) >= 29);
        Assert.True((float)UiScaleMath.ScaledFont(17, s130) / UiScaleMath.ScaledFont(17, s100) >= 1.18f);
        Assert.True((float)UiScaleMath.ScaledFont(22, s130) / UiScaleMath.ScaledFont(22, s100) >= 1.18f);

        // Whisper width respects vp.X * 0.34f cap on 1920x1080 AND clears 1.18x growth from 100% -> 130%
        float maxWhisperCap = 1920f * 0.34f;
        float w100 = System.MathF.Min(UiScaleMath.ScaledPx(356f, s100), maxWhisperCap);
        float w130 = System.MathF.Min(UiScaleMath.ScaledPx(356f, s130), maxWhisperCap);
        float w150 = System.MathF.Min(UiScaleMath.ScaledPx(356f, s150), maxWhisperCap);
        Assert.True(w100 >= 480f && w100 <= maxWhisperCap);
        Assert.True(w130 <= maxWhisperCap && (w130 / w100) >= 1.18f);
        Assert.True(w150 <= maxWhisperCap);

        // Modal width respects vp.X - 48f across all presets up to 150%
        Assert.True(UiScaleMath.ScaledPx(600f, s150) <= 1920f - 48f);

        // HUD pill padding stays >= 10px on each side across ALL effective scales 85%-150%
        foreach (float preset in UiScaleMath.Presets)
        {
            float eff = UiScaleMath.ComputeEffectiveScale(1080f, preset);
            Assert.True(UiScaleMath.ScaledInt(14, eff, minPx: 12) >= 12);
            Assert.True(UiScaleMath.ScaledInt(11, eff, minPx: 10) >= 10);
            Assert.True(UiScaleMath.ScaledFont(15, eff) >= 15);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public void ConfigMigration_UpgradesV0AndV1ToLatest_AndEnablesMoveBadgesByDefault(int oldVersion, bool oldShowBadges)
    {
        bool showBadges = oldShowBadges;
        bool migrated = ConfigMigration.Apply(oldVersion, ref showBadges, out int newVersion);

        Assert.True(migrated);
        Assert.Equal(ConfigMigration.CurrentConfigVersion, newVersion);
        Assert.True(newVersion >= 2);
        Assert.True(showBadges);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void ConfigMigration_V2ToV3_PreservesExplicitUserMoveBadgesChoice(int oldVersion, bool userChoice)
    {
        bool showBadges = userChoice;
        bool migrated = ConfigMigration.Apply(oldVersion, ref showBadges, out int newVersion);

        Assert.True(migrated);
        Assert.Equal(ConfigMigration.CurrentConfigVersion, newVersion);
        Assert.Equal(userChoice, showBadges);
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(6, true)]
    [InlineData(7, false)]
    [InlineData(7, true)]
    public void ConfigMigration_CurrentAndNewer_IsNoOpAndPreservesExplicitUserMoveBadgesChoice(int currentVersion, bool userChoice)
    {
        bool showBadges = userChoice;
        bool migrated = ConfigMigration.Apply(currentVersion, ref showBadges, out int newVersion);

        Assert.False(migrated);
        Assert.Equal(currentVersion, newVersion);
        Assert.Equal(userChoice, showBadges);
    }
}
