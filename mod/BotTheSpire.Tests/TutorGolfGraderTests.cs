using System.Text.Json;
using System.Text.Json.Serialization;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Comprehensive Tier-1 offline xUnit tests for Live Tutor "Golf / Retroactive Mode"
/// (<see cref="TutorGolfGrader"/>, <see cref="TutorGolfSessionStats"/>, <see cref="ConfigMigration"/>).
/// Covers:
///   1. All 4 Chess.com-style grade tiers (★ Best, ✓ Good, ?! Inaccuracy, ?? Blunder) via both
///      calibrated Δpwin and policy probability ratio fallback.
///   2. Forced single-choice moves (legalChoices &lt;= 1, e.g., forced End Turn) NEVER graded or penalized.
///   3. Running Run Accuracy % smooth CAPS2 math, cumulative Δpwin lost ("strokes over par"), and session reset.
///   4. Mid-air Mulligan trigger threshold invariant (fires ONLY on ?? Blunder in Golf mode when Mulligan ON).
///   5. Grounded "Oops! ..." critique copy via LocalTacticalExplainer (non-hollow, &lt; 1 ms).
///   6. ConfigMigration v0/v1/v2 -> v3 round-trip &amp; JSON serialization defaults.
/// </summary>
public sealed class TutorGolfGraderTests
{
    private sealed class GolfConfigDto
    {
        [JsonPropertyName("config_version")] public int ConfigVersion { get; set; }
        [JsonPropertyName("show_tutor_move_badges")] public bool ShowTutorMoveBadges { get; set; }
        [JsonPropertyName("tutor_play_mode")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public TutorPlayMode TutorPlayMode { get; set; }
        [JsonPropertyName("golf_mulligan_on_blunder")] public bool GolfMulliganOnBlunder { get; set; }
    }

    [Fact]
    public void GradeMove_AllFourTiers_WithCalibratedDeltaPwin()
    {
        // 1. ★ Best — chose GM #1 directly
        TutorGolfVerdict bestTop = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 4,
            ChoseGmTop = true,
            ChosenProb = 0.62f,
            BestProb = 0.62f,
            DeltaPwinPp = 0f,
            HasCalibratedPwin = true,
            ChosenLabel = "Bash -> Cultist",
            GmLabel = "Bash -> Cultist",
            SurfaceName = "CombatPlayCard",
            Floor = 3,
        });
        Assert.True(bestTop.IsRated);
        Assert.Equal(TutorMoveGrade.Best, bestTop.Grade);
        Assert.Equal("★", bestTop.GradeSymbol);
        Assert.Equal(100f, bestTop.MoveAccuracyPct, precision: 2);
        Assert.Equal(0f, bestTop.DeltaPwinPp, precision: 2);
        Assert.False(bestTop.IsMistake);

        // 1b. ★ Best — non-top choice within <= 1.5pp Δpwin
        TutorGolfVerdict bestClose = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = false,
            ChosenProb = 0.44f,
            BestProb = 0.52f,
            DeltaPwinPp = 1.5f,
            HasCalibratedPwin = true,
            ChosenLabel = "Strike -> Cultist",
            GmLabel = "Bash -> Cultist",
            SurfaceName = "CombatPlayCard",
            Floor = 3,
        });
        Assert.Equal(TutorMoveGrade.Best, bestClose.Grade);
        Assert.InRange(bestClose.MoveAccuracyPct, 92f, 96f);

        // 2. ✓ Good — 1.5pp < Δpwin <= 4.5pp
        TutorGolfVerdict good = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 4,
            ChoseGmTop = false,
            ChosenProb = 0.30f,
            BestProb = 0.58f,
            DeltaPwinPp = 4.5f,
            HasCalibratedPwin = true,
            ChosenLabel = "Defend",
            GmLabel = "Bash -> Cultist",
            SurfaceName = "CombatPlayCard",
            Floor = 4,
        });
        Assert.Equal(TutorMoveGrade.Good, good.Grade);
        Assert.Equal("✓", good.GradeSymbol);
        Assert.InRange(good.MoveAccuracyPct, 79f, 84f);
        Assert.False(good.IsMistake);

        // 3. ?! Inaccuracy — 4.5pp < Δpwin <= 8.5pp
        TutorGolfVerdict inaccuracy = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 4,
            ChoseGmTop = false,
            ChosenProb = 0.14f,
            BestProb = 0.72f,
            DeltaPwinPp = 8.5f,
            HasCalibratedPwin = true,
            ChosenLabel = "Strike -> Louse",
            GmLabel = "Bash -> Jaw Worm",
            SurfaceName = "CombatPlayCard",
            Floor = 5,
        });
        Assert.Equal(TutorMoveGrade.Inaccuracy, inaccuracy.Grade);
        Assert.Equal("?!", inaccuracy.GradeSymbol);
        Assert.True(inaccuracy.IsMistake);
        Assert.False(inaccuracy.IsBlunder);
        Assert.StartsWith("Oops!", inaccuracy.WhyExplanation);
        Assert.Contains("?! Inaccuracy (-8.5pp)", inaccuracy.ShortHeadline);

        // 4. ?? Blunder — Δpwin > 8.5pp (even when chosen/GM prob ratio isn't tiny!)
        TutorGolfVerdict blunder = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 4,
            ChoseGmTop = false,
            ChosenProb = 0.34f,
            BestProb = 0.62f,
            DeltaPwinPp = 11.2f,
            HasCalibratedPwin = true,
            ChosenLabel = "Defend",
            GmLabel = "Bash",
            SurfaceName = "CombatPlayCard",
            Floor = 6,
        });
        Assert.Equal(TutorMoveGrade.Blunder, blunder.Grade);
        Assert.Equal("??", blunder.GradeSymbol);
        Assert.True(blunder.IsMistake);
        Assert.True(blunder.IsBlunder);
        Assert.Contains("?? Blunder (-11.2pp) — You played Defend (34%) vs GM Bash (62%)", blunder.ShortHeadline);
        Assert.StartsWith("Oops!", blunder.WhyExplanation);
        Assert.InRange(blunder.MoveAccuracyPct, 55f, 65f);
    }

    [Fact]
    public void GradeMove_AllFourTiers_PolicyProbRatioFallback_WhenCalibratedPwinUnavailable()
    {
        // ratio = 0.40 / 0.50 = 0.80 -> Best
        TutorGolfVerdict best = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = false,
            ChosenProb = 0.40f,
            BestProb = 0.50f,
            HasCalibratedPwin = false,
            ChosenLabel = "A",
            GmLabel = "B",
        });
        Assert.Equal(TutorMoveGrade.Best, best.Grade);

        // ratio = 0.27 / 0.60 = 0.45 -> Good
        TutorGolfVerdict good = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = false,
            ChosenProb = 0.27f,
            BestProb = 0.60f,
            HasCalibratedPwin = false,
            ChosenLabel = "A",
            GmLabel = "B",
        });
        Assert.Equal(TutorMoveGrade.Good, good.Grade);

        // ratio = 0.14 / 0.70 = 0.20 -> Inaccuracy
        TutorGolfVerdict inacc = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = false,
            ChosenProb = 0.14f,
            BestProb = 0.70f,
            HasCalibratedPwin = false,
            ChosenLabel = "A",
            GmLabel = "B",
        });
        Assert.Equal(TutorMoveGrade.Inaccuracy, inacc.Grade);

        // ratio = 0.05 / 0.60 = 0.083 < 0.20 AND GM #1 >= 45% -> Blunder
        TutorGolfVerdict blunder = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = false,
            ChosenProb = 0.05f,
            BestProb = 0.60f,
            HasCalibratedPwin = false,
            ChosenLabel = "A",
            GmLabel = "B",
        });
        Assert.Equal(TutorMoveGrade.Blunder, blunder.Grade);

        // ratio < 0.20 BUT flat noisy distribution where GM #1 < 45% -> capped at Inaccuracy (never unfair Blunder!)
        TutorGolfVerdict flatDist = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 6,
            ChoseGmTop = false,
            ChosenProb = 0.05f,
            BestProb = 0.35f,
            HasCalibratedPwin = false,
            ChosenLabel = "A",
            GmLabel = "B",
        });
        Assert.Equal(TutorMoveGrade.Inaccuracy, flatDist.Grade);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ForcedSingleChoice_NeverGradedOrPenalized(int legalChoices)
    {
        var stats = new TutorGolfSessionStats();
        TutorGolfVerdict verdict = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = legalChoices,
            ChoseGmTop = false,
            ChosenProb = 0.01f,
            BestProb = 0.99f,
            DeltaPwinPp = 20.0f,
            HasCalibratedPwin = true,
            ChosenLabel = "End Turn",
            GmLabel = "End Turn",
            SurfaceName = "CombatEndTurn",
            Floor = 1,
        });

        Assert.False(verdict.IsRated);
        Assert.Equal(TutorMoveGrade.Unrated, verdict.Grade);
        Assert.False(verdict.IsMistake);
        Assert.False(verdict.IsBlunder);
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, verdict));

        stats.Record(verdict);
        Assert.Equal(0, stats.TotalGraded);
        Assert.Equal(0, stats.BlunderCount);
        Assert.Equal(0f, stats.CumulativeDeltaPwinLostPp, precision: 3);
        Assert.Equal(100f, stats.AccuracyPct, precision: 2);
        Assert.Null(stats.LastVerdict);
    }

    [Fact]
    public void SessionStats_RunningAccuracyAndStrokesOverPar_TrackAndResetCleanly()
    {
        var stats = new TutorGolfSessionStats();
        Assert.Equal("— Acc", TutorGolfGrader.FormatAccuracyPillText(stats));

        TutorGolfVerdict v1 = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 4, ChoseGmTop = true, ChosenProb = 0.70f, BestProb = 0.70f,
            DeltaPwinPp = 0f, HasCalibratedPwin = true, ChosenLabel = "Bash", GmLabel = "Bash",
        });
        TutorGolfVerdict v2 = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 4, ChoseGmTop = false, ChosenProb = 0.35f, BestProb = 0.55f,
            DeltaPwinPp = 3.0f, HasCalibratedPwin = true, ChosenLabel = "Strike", GmLabel = "Defend",
        });
        TutorGolfVerdict v3 = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 4, ChoseGmTop = false, ChosenProb = 0.15f, BestProb = 0.72f,
            DeltaPwinPp = 6.5f, HasCalibratedPwin = true, ChosenLabel = "Skip", GmLabel = "Draft Pommel Strike",
        });
        TutorGolfVerdict v4 = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 4, ChoseGmTop = false, ChosenProb = 0.04f, BestProb = 0.86f,
            DeltaPwinPp = 12.0f, HasCalibratedPwin = true, ChosenLabel = "End Turn", GmLabel = "Defend",
        });

        stats.Record(v1);
        stats.Record(v2);
        stats.Record(v3);
        stats.Record(v4);

        Assert.Equal(4, stats.TotalGraded);
        Assert.Equal(1, stats.BestCount);
        Assert.Equal(1, stats.GoodCount);
        Assert.Equal(1, stats.InaccuracyCount);
        Assert.Equal(1, stats.BlunderCount);
        Assert.Equal(21.5f, stats.CumulativeDeltaPwinLostPp, precision: 2);
        Assert.Same(v4, stats.LastVerdict);
        Assert.Same(v4, stats.LastMistakeVerdict);

        float expectedMeanAcc = (v1.MoveAccuracyPct + v2.MoveAccuracyPct + v3.MoveAccuracyPct + v4.MoveAccuracyPct) / 4f;
        Assert.Equal(expectedMeanAcc, stats.AccuracyPct, precision: 2);
        Assert.InRange(stats.AccuracyPct, 75f, 85f);
        Assert.EndsWith("% Acc", TutorGolfGrader.FormatAccuracyPillText(stats));

        stats.Reset();
        Assert.Equal(0, stats.TotalGraded);
        Assert.Equal(0, stats.BlunderCount);
        Assert.Equal(0f, stats.CumulativeDeltaPwinLostPp, precision: 3);
        Assert.Equal(100f, stats.AccuracyPct, precision: 2);
        Assert.Null(stats.LastVerdict);
    }

    [Fact]
    public void MulliganTrigger_FiresOnlyOnBlunderInGolfModeWhenMulliganEnabled()
    {
        TutorGolfVerdict best = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3, ChoseGmTop = true, ChosenProb = 0.7f, BestProb = 0.7f,
            DeltaPwinPp = 0f, HasCalibratedPwin = true, ChosenLabel = "Bash", GmLabel = "Bash",
        });
        TutorGolfVerdict good = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3, ChoseGmTop = false, ChosenProb = 0.35f, BestProb = 0.55f,
            DeltaPwinPp = 3.2f, HasCalibratedPwin = true, ChosenLabel = "Strike", GmLabel = "Bash",
        });
        TutorGolfVerdict inaccuracy = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3, ChoseGmTop = false, ChosenProb = 0.16f, BestProb = 0.70f,
            DeltaPwinPp = 7.0f, HasCalibratedPwin = true, ChosenLabel = "Defend", GmLabel = "Bash",
        });
        TutorGolfVerdict blunder = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 3, ChoseGmTop = false, ChosenProb = 0.05f, BestProb = 0.85f,
            DeltaPwinPp = 11.2f, HasCalibratedPwin = true, ChosenLabel = "Defend", GmLabel = "Bash",
        });

        // Pure Golf (Mulligan = OFF): NEVER pauses on any grade!
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, false, best));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, false, good));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, false, inaccuracy));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, false, blunder));

        // Live Mode: Mulligan helper never triggers (Live mode uses its own What-If intercept)
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Live, true, blunder));

        // Golf + Mulligan ON: pauses ONLY on ?? Blunder!
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, true, best));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, true, good));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, true, inaccuracy));
        Assert.True(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, true, blunder));
    }

    [Fact]
    public void GroundedCritiqueCopy_UsesLocalTacticalExplainer_NonHollow()
    {
        var ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.CombatPlayCard,
            Act = 1,
            Floor = 4,
            RoundNumber = 1,
            CharacterEntry = "IRONCLAD",
            HumanActionLabel = "Strike -> Cultist",
            GmActionLabel = "Bash -> Cultist",
            HumanCardTitle = "Strike",
            HumanCardIsAttack = true,
            GmCardTitle = "Bash",
            GmCardAppliesVulnerable = true,
            GmTargetName = "Cultist",
            GmTargetHp = 50,
            GmTargetHasVulnerable = false,
            PlayerHp = 72,
            PlayerMaxHp = 80,
            PlayerEnergy = 3,
            HumanProb = 0.10f,
            GmProb = 0.78f,
            EstimatedPwinDropPct = 10.5f,
        };

        TutorGolfVerdict verdict = TutorGolfGrader.GradeMove(new TutorGolfGradeInput
        {
            LegalChoiceCount = 4,
            ChoseGmTop = false,
            ChosenProb = 0.10f,
            BestProb = 0.78f,
            DeltaPwinPp = 10.5f,
            HasCalibratedPwin = true,
            ChosenLabel = "Strike -> Cultist",
            GmLabel = "Bash -> Cultist",
            SurfaceName = "CombatPlayCard",
            Floor = 4,
            CritiqueContext = ctx,
        });

        Assert.Equal(TutorMoveGrade.Blunder, verdict.Grade);
        Assert.StartsWith("Oops!", verdict.WhyExplanation);
        Assert.Contains("Vulnerable", verdict.WhyExplanation);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(verdict.WhyExplanation));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ConfigMigration_UpgradesLegacyToV3_DefaultsLiveAndMulliganOff(int oldVersion)
    {
        bool showBadges = oldVersion == 2 ? false : false;
        TutorPlayMode playMode = TutorPlayMode.Golf; // stale/corrupt pre-v3 value must be defaulted cleanly
        bool mulligan = true;

        bool migrated = ConfigMigration.Apply(
            oldVersion,
            ref showBadges,
            ref playMode,
            ref mulligan,
            out int newVersion);

        Assert.True(migrated);
        Assert.Equal(6, ConfigMigration.CurrentConfigVersion);
        Assert.Equal(ConfigMigration.CurrentConfigVersion, newVersion);
        Assert.Equal(TutorPlayMode.Live, playMode);
        Assert.False(mulligan);
        // v0/v1 enables move badges; v2 preserves explicit user choice (false)
        Assert.Equal(oldVersion < 2, showBadges);
    }

    [Fact]
    public void ConfigMigration_V3RoundTrip_PreservesGolfModeAndMulliganChoice()
    {
        var saved = new GolfConfigDto
        {
            ConfigVersion = ConfigMigration.CurrentConfigVersion,
            ShowTutorMoveBadges = false,
            TutorPlayMode = TutorPlayMode.Golf,
            GolfMulliganOnBlunder = true,
        };

        string json = JsonSerializer.Serialize(saved);
        Assert.Contains("\"Golf\"", json);
        Assert.Contains("\"golf_mulligan_on_blunder\":true", json);

        GolfConfigDto? loaded = JsonSerializer.Deserialize<GolfConfigDto>(json);
        Assert.NotNull(loaded);

        bool showBadges = loaded!.ShowTutorMoveBadges;
        TutorPlayMode playMode = loaded.TutorPlayMode;
        bool mulligan = loaded.GolfMulliganOnBlunder;

        bool migrated = ConfigMigration.Apply(
            loaded.ConfigVersion,
            ref showBadges,
            ref playMode,
            ref mulligan,
            out int newVersion);

        Assert.False(migrated);
        Assert.Equal(ConfigMigration.CurrentConfigVersion, newVersion);
        Assert.False(showBadges);
        Assert.Equal(TutorPlayMode.Golf, playMode);
        Assert.True(mulligan);
    }
}
