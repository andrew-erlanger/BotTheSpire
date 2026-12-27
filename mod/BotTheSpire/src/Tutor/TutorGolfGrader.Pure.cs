using System;
using System.Globalization;

namespace BotTheSpire.Tutor;

/// <summary>
/// Coaching feedback cadence for Live Tutor:
///   - <see cref="Live"/>: real-time pre-move GM % boxes, Hover Whispers, and blunder pauses.
///   - <see cref="Golf"/>: 100% blind before committing a move (zero % pills / hover spoilers),
///     with instant post-move Chess.com-style grading, running Run Accuracy %, and optional
///     mid-air <c>Mulligan on Blunder</c> intercept.
/// </summary>
public enum TutorPlayMode
{
    Live = 0,
    Golf = 1,
}

/// <summary>
/// Chess.com Game Review style move grade assigned retroactively in Golf Mode.
/// </summary>
public enum TutorMoveGrade
{
    Unrated = 0,
    Best = 1,       // ★
    Good = 2,       // ✓
    Inaccuracy = 3, // ?!
    Blunder = 4,    // ??
}

/// <summary>
/// Immutable input to <see cref="TutorGolfGrader.GradeMove"/>.
/// </summary>
public readonly struct TutorGolfGradeInput
{
    public int LegalChoiceCount { get; init; }
    public bool ChoseGmTop { get; init; }
    public float ChosenProb { get; init; }
    public float BestProb { get; init; }
    public float DeltaPwinPp { get; init; }
    public bool HasCalibratedPwin { get; init; }
    /// <summary>
    /// Optional user-configured blunder threshold (pp) from <c>Config.TutorBlunderThresholdPct</c>.
    /// When <c>null</c>, preserves the exact Lean <c>GolfGrader.lean</c> default thresholds (<c>8.5pp</c>).
    /// When set, any non-top calibrated move with <c>DeltaPwinPp &gt;= BlunderThresholdPp</c> grades as
    /// <see cref="TutorMoveGrade.Blunder"/> (<c>??</c>) (<c>#105</c> / <c>BTS-L4L59X</c>).
    /// </summary>
    public float? BlunderThresholdPp { get; init; }
    public string ChosenLabel { get; init; }
    public string GmLabel { get; init; }
    public string SurfaceName { get; init; }
    public int Floor { get; init; }
    public TutorCritiqueContext? CritiqueContext { get; init; }
}

/// <summary>
/// Grounded retroactive verdict produced by <see cref="TutorGolfGrader"/> in &lt; 1 ms.
/// </summary>
public sealed class TutorGolfVerdict
{
    public bool IsRated { get; init; }
    public TutorMoveGrade Grade { get; init; }
    public string GradeSymbol { get; init; } = "";
    public string GradeLabel { get; init; } = "";
    public string ChosenLabel { get; init; } = "";
    public int ChosenPct { get; init; }
    public string GmLabel { get; init; } = "";
    public int GmPct { get; init; }
    public float DeltaPwinPp { get; init; }
    public float MoveAccuracyPct { get; init; } = 100f;
    public string SurfaceName { get; init; } = "";
    public int Floor { get; init; }
    public string ShortHeadline { get; init; } = "";
    public string WhyExplanation { get; init; } = "";
    public TutorCritiqueContext? CritiqueContext { get; init; }

    public bool IsMistake => IsRated && (Grade == TutorMoveGrade.Inaccuracy || Grade == TutorMoveGrade.Blunder);
    public bool IsBlunder => IsRated && Grade == TutorMoveGrade.Blunder;
}

/// <summary>
/// Per-run Golf scorecard tracking Chess.com-style Accuracy %, grade counts,
/// cumulative win-probability lost ("strokes over par"), and the latest move verdict.
/// </summary>
public sealed class TutorGolfSessionStats
{
    private double _accuracySum;

    public int TotalGraded { get; private set; }
    public int BestCount { get; private set; }
    public int GoodCount { get; private set; }
    public int InaccuracyCount { get; private set; }
    public int BlunderCount { get; private set; }
    public float CumulativeDeltaPwinLostPp { get; private set; }
    public TutorGolfVerdict? LastVerdict { get; private set; }
    public TutorGolfVerdict? LastMistakeVerdict { get; private set; }

    public float AccuracyPct =>
        TotalGraded <= 0
            ? 100f
            : Math.Clamp((float)(_accuracySum / TotalGraded), 0f, 100f);

    public void Record(TutorGolfVerdict? verdict)
    {
        if (verdict == null || !verdict.IsRated || verdict.Grade == TutorMoveGrade.Unrated)
        {
            return;
        }

        TotalGraded++;
        _accuracySum += Math.Clamp(verdict.MoveAccuracyPct, 0f, 100f);

        float lost = float.IsFinite(verdict.DeltaPwinPp) && verdict.DeltaPwinPp > 0f
            ? verdict.DeltaPwinPp
            : 0f;
        CumulativeDeltaPwinLostPp += lost;

        switch (verdict.Grade)
        {
            case TutorMoveGrade.Best:
                BestCount++;
                break;
            case TutorMoveGrade.Good:
                GoodCount++;
                break;
            case TutorMoveGrade.Inaccuracy:
                InaccuracyCount++;
                LastMistakeVerdict = verdict;
                break;
            case TutorMoveGrade.Blunder:
                BlunderCount++;
                LastMistakeVerdict = verdict;
                break;
        }

        LastVerdict = verdict;
    }

    public void Reset()
    {
        _accuracySum = 0.0;
        TotalGraded = 0;
        BestCount = 0;
        GoodCount = 0;
        InaccuracyCount = 0;
        BlunderCount = 0;
        CumulativeDeltaPwinLostPp = 0f;
        LastVerdict = null;
        LastMistakeVerdict = null;
    }

    public string FormatScorecardSummary()
    {
        if (TotalGraded <= 0)
        {
            return "No graded moves yet — play blind and Golf Tutor grades every non-forced choice.";
        }
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:0}% Acc · {1} moves ({2}★ {3}✓ {4}?! {5}??) · -{6:0.0}pp over par",
            MathF.Round(AccuracyPct),
            TotalGraded,
            BestCount,
            GoodCount,
            InaccuracyCount,
            BlunderCount,
            CumulativeDeltaPwinLostPp);
    }
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit / network dependencies) Golf / Retroactive Tutor grading engine.
/// Calibrates Chess.com-style move grades (<c>★ Best</c>, <c>✓ Good</c>, <c>?! Inaccuracy</c>, <c>?? Blunder</c>)
/// from calibrated <c>Δpwin</c> (when available) and policy probability ratio, computes smooth run Accuracy %,
/// generates grounded <c>"Oops! ..."</c> explanations via <see cref="LocalTacticalExplainer"/> in &lt; 1 ms,
/// and enforces the exact Mulligan-on-Blunder trigger rule.
/// </summary>
public static class TutorGolfGrader
{
    public const float BestMaxDeltaPp = 1.5f;
    public const float GoodMaxDeltaPp = 4.5f;
    public const float InaccuracyMaxDeltaPp = 8.5f;

    public const float BestMinProbRatio = 0.80f;
    public const float GoodMinProbRatio = 0.45f;
    public const float InaccuracyMinProbRatio = 0.20f;
    public const float BlunderRatioMinBestProb = 0.45f;

    public static TutorPlayMode NormalizePlayMode(TutorPlayMode mode) =>
        mode == TutorPlayMode.Golf ? TutorPlayMode.Golf : TutorPlayMode.Live;

    public static string FormatGradeSymbol(TutorMoveGrade grade) => grade switch
    {
        TutorMoveGrade.Best => "★",
        TutorMoveGrade.Good => "✓",
        TutorMoveGrade.Inaccuracy => "?!",
        TutorMoveGrade.Blunder => "??",
        _ => "",
    };

    public static string FormatGradeLabel(TutorMoveGrade grade) => grade switch
    {
        TutorMoveGrade.Best => "Best",
        TutorMoveGrade.Good => "Good",
        TutorMoveGrade.Inaccuracy => "Inaccuracy",
        TutorMoveGrade.Blunder => "Blunder",
        _ => "Unrated",
    };

    /// <summary>
    /// Smoothly estimates percentage-point win-probability loss (<c>0..35pp</c>) from SpireNet's
    /// policy advantage (<paramref name="logitGap"/>) and probability mass gap, without artificially
    /// flooring near-ties at 1.0pp.
    /// </summary>
    public static float EstimateDeltaPwinPp(
        float logitGap,
        float chosenProb,
        float bestProb,
        bool hasLogitGap)
    {
        float safeBest = float.IsFinite(bestProb) ? Math.Clamp(bestProb, 0f, 1f) : 0f;
        float safeChosen = float.IsFinite(chosenProb) ? Math.Clamp(chosenProb, 0f, 1f) : 0f;
        if (safeChosen >= safeBest - 1e-4f)
        {
            return 0f;
        }

        if (hasLogitGap && float.IsFinite(logitGap))
        {
            if (logitGap <= 0f) return 0f;
            float probGap = MathF.Max(0f, safeBest - safeChosen);
            return Math.Clamp(logitGap * 2.8f + MathF.Max(0f, probGap - 0.35f) * 8.0f, 0f, 35f);
        }

        float ratio = safeBest > 1e-5f ? Math.Clamp(safeChosen / safeBest, 0f, 1f) : 1f;
        return Math.Clamp(-MathF.Log(MathF.Max(ratio, 0.02f)) * 4.2f, 0f, 30f);
    }

    /// <summary>
    /// Smooth Chess.com CAPS2-style per-move accuracy curve (<c>0–100%</c>) from win-probability loss in pp:
    ///   - 0.0pp -> 100.0%
    ///   - 1.5pp ->  93.5%
    ///   - 4.5pp ->  81.6%
    ///   - 8.5pp ->  68.1%
    ///   - 11.2pp -> 60.2%
    /// </summary>
    public static float ComputeMoveAccuracyPct(float effectiveDeltaPwinPp)
    {
        if (!float.IsFinite(effectiveDeltaPwinPp) || effectiveDeltaPwinPp <= 0f)
        {
            return 100f;
        }
        float raw = 103.1668f * MathF.Exp(-0.04354f * effectiveDeltaPwinPp) - 3.1669f;
        return Math.Clamp(raw, 0f, 100f);
    }

    /// <summary>
    /// Grades a single committed human move retroactively.
    /// Forced single-choice moves (<see cref="TutorGolfGradeInput.LegalChoiceCount"/> &lt;= 1,
    /// e.g. forced End Turn) ALWAYS return <see cref="TutorMoveGrade.Unrated"/> and are never penalized.
    /// </summary>
    public static TutorGolfVerdict GradeMove(TutorGolfGradeInput input)
    {
        if (input.LegalChoiceCount <= 1)
        {
            return new TutorGolfVerdict
            {
                IsRated = false,
                Grade = TutorMoveGrade.Unrated,
                GradeSymbol = "",
                GradeLabel = "Unrated",
                ChosenLabel = SafeLabel(input.ChosenLabel, "Your Move"),
                ChosenPct = 100,
                GmLabel = SafeLabel(input.GmLabel, "Your Move"),
                GmPct = 100,
                DeltaPwinPp = 0f,
                MoveAccuracyPct = 100f,
                SurfaceName = input.SurfaceName ?? "",
                Floor = input.Floor,
                ShortHeadline = "",
                WhyExplanation = "",
                CritiqueContext = input.CritiqueContext,
            };
        }

        float bestProb = float.IsFinite(input.BestProb) ? Math.Clamp(input.BestProb, 0f, 1f) : 0f;
        float chosenProb = float.IsFinite(input.ChosenProb) ? Math.Clamp(input.ChosenProb, 0f, 1f) : 0f;
        float ratio = bestProb > 1e-5f ? Math.Clamp(chosenProb / bestProb, 0f, 1f) : 1f;
        bool isGmTop = input.ChoseGmTop || (bestProb > 1e-5f && chosenProb >= bestProb - 1e-4f);

        float deltaPp;
        if (isGmTop)
        {
            deltaPp = 0f;
        }
        else if (input.HasCalibratedPwin && float.IsFinite(input.DeltaPwinPp) && input.DeltaPwinPp >= 0f)
        {
            deltaPp = Math.Clamp(input.DeltaPwinPp, 0f, 50f);
        }
        else
        {
            deltaPp = EstimateDeltaPwinPp(0f, chosenProb, bestProb, hasLogitGap: false);
        }

        TutorMoveGrade grade;
        if (isGmTop)
        {
            grade = TutorMoveGrade.Best;
        }
        else if (input.HasCalibratedPwin)
        {
            float? customBlunderPp = input.BlunderThresholdPp.HasValue && float.IsFinite(input.BlunderThresholdPp.Value)
                ? Math.Clamp(input.BlunderThresholdPp.Value, 1.0f, 35.0f)
                : null;
            if (customBlunderPp.HasValue && deltaPp >= customBlunderPp.Value)
            {
                grade = TutorMoveGrade.Blunder;
            }
            else if (deltaPp <= BestMaxDeltaPp)
            {
                grade = TutorMoveGrade.Best;
            }
            else if (deltaPp <= GoodMaxDeltaPp)
            {
                grade = TutorMoveGrade.Good;
            }
            else if (!customBlunderPp.HasValue && deltaPp <= InaccuracyMaxDeltaPp)
            {
                grade = TutorMoveGrade.Inaccuracy;
            }
            else if (customBlunderPp.HasValue)
            {
                grade = TutorMoveGrade.Inaccuracy;
            }
            else
            {
                grade = TutorMoveGrade.Blunder;
            }
        }
        else
        {
            if (ratio >= BestMinProbRatio)
            {
                grade = TutorMoveGrade.Best;
            }
            else if (ratio >= GoodMinProbRatio)
            {
                grade = TutorMoveGrade.Good;
            }
            else if (ratio >= InaccuracyMinProbRatio)
            {
                grade = TutorMoveGrade.Inaccuracy;
            }
            else
            {
                grade = bestProb >= BlunderRatioMinBestProb
                    ? TutorMoveGrade.Blunder
                    : TutorMoveGrade.Inaccuracy;
            }
        }

        int chosenPct = Math.Clamp((int)MathF.Round(chosenProb * 100f), 0, 100);
        int gmPct = Math.Clamp((int)MathF.Round(bestProb * 100f), 0, 100);
        string chosenLabel = SafeLabel(input.ChosenLabel, "Your Move");
        string gmLabel = SafeLabel(input.GmLabel, "Grandmaster Pick");

        string symbol = FormatGradeSymbol(grade);
        string label = FormatGradeLabel(grade);
        float moveAcc = isGmTop ? 100f : ComputeMoveAccuracyPct(deltaPp);

        string headline = BuildShortHeadline(grade, symbol, label, deltaPp, chosenLabel, chosenPct, gmLabel, gmPct);
        string why = BuildWhyExplanation(grade, deltaPp, chosenLabel, chosenPct, gmLabel, gmPct, input.CritiqueContext);

        return new TutorGolfVerdict
        {
            IsRated = true,
            Grade = grade,
            GradeSymbol = symbol,
            GradeLabel = label,
            ChosenLabel = chosenLabel,
            ChosenPct = chosenPct,
            GmLabel = gmLabel,
            GmPct = gmPct,
            DeltaPwinPp = deltaPp,
            MoveAccuracyPct = moveAcc,
            SurfaceName = input.SurfaceName ?? "",
            Floor = input.Floor,
            ShortHeadline = headline,
            WhyExplanation = why,
            CritiqueContext = input.CritiqueContext,
        };
    }

    /// <summary>
    /// Mid-air Mulligan invariant: pauses pre-execution ONLY in <see cref="TutorPlayMode.Golf"/>
    /// when <paramref name="mulliganOnBlunder"/> is ON AND the move is graded <see cref="TutorMoveGrade.Blunder"/> (<c>??</c>).
    /// Never fires on <c>★ Best</c>, <c>✓ Good</c>, <c>?! Inaccuracy</c>, or forced single-choice moves.
    /// </summary>
    public static bool ShouldTriggerMulligan(
        TutorPlayMode playMode,
        bool mulliganOnBlunder,
        TutorGolfVerdict? verdict) =>
        playMode == TutorPlayMode.Golf
        && mulliganOnBlunder
        && verdict != null
        && verdict.IsRated
        && verdict.Grade == TutorMoveGrade.Blunder;

    /// <summary>
    /// Unified Mulligan intercept decision wired directly through Lean-verified
    /// <see cref="TutorSemanticsPolicy.EvalMulliganIntercept"/> across all 10
    /// <see cref="MulliganActionKind"/>s (explicitly including <see cref="MulliganActionKind.RestSiteMendAlly"/>).
    /// </summary>
    public static bool ShouldTriggerMulligan(
        TutorPlayMode playMode,
        bool mulliganOnBlunder,
        TutorGolfVerdict? verdict,
        MulliganActionKind kind,
        float thresholdPp,
        bool alreadyBypassed = false)
    {
        if (playMode != TutorPlayMode.Golf || verdict == null || !verdict.IsRated)
        {
            return false;
        }
        int regretBps = (int)MathF.Round(Math.Clamp(float.IsFinite(verdict.DeltaPwinPp) ? verdict.DeltaPwinPp : 0f, 0f, 100f) * 100f);
        int threshBps = (int)MathF.Round(Math.Clamp(float.IsFinite(thresholdPp) ? thresholdPp : 5.0f, 1.0f, 35.0f) * 100f);
        return TutorSemanticsPolicy.EvalMulliganIntercept(
            mulliganEnabled: mulliganOnBlunder,
            alreadyBypassed: alreadyBypassed,
            kind: kind,
            regretBps: regretBps,
            thresholdBps: threshBps) == MulliganDecision.Intercept;
    }

    /// <summary>Maps a Tutor surface name and optional Rest Site option metadata to <see cref="MulliganActionKind"/>.</summary>
    public static MulliganActionKind ResolveMulliganActionKind(string? surfaceName, string? optionId = null, string? actionLabel = null)
    {
        string s = surfaceName ?? "";
        if (string.Equals(s, "RestSite", StringComparison.OrdinalIgnoreCase))
        {
            bool isMend = (optionId?.Contains("MEND", StringComparison.OrdinalIgnoreCase) ?? false)
                || (actionLabel?.Contains("MEND", StringComparison.OrdinalIgnoreCase) ?? false);
            return isMend ? MulliganActionKind.RestSiteMendAlly : MulliganActionKind.RestSiteSelf;
        }
        if (s.Contains("EndTurn", StringComparison.OrdinalIgnoreCase)) return MulliganActionKind.CombatEndTurn;
        if (s.Contains("Potion", StringComparison.OrdinalIgnoreCase)) return MulliganActionKind.CombatPotion;
        if (s.Contains("Combat", StringComparison.OrdinalIgnoreCase)) return MulliganActionKind.CombatCardPlay;
        if (s.Contains("RewardSkip", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "Rewards", StringComparison.OrdinalIgnoreCase)) return MulliganActionKind.RewardSkip;
        if (s.Contains("Card", StringComparison.OrdinalIgnoreCase) || s.Contains("Bundle", StringComparison.OrdinalIgnoreCase)) return MulliganActionKind.CardRewardPick;
        if (s.Contains("Map", StringComparison.OrdinalIgnoreCase)) return MulliganActionKind.MapNodePick;
        if (s.Contains("Event", StringComparison.OrdinalIgnoreCase)) return MulliganActionKind.EventChoice;
        if (s.Contains("Shop", StringComparison.OrdinalIgnoreCase)) return MulliganActionKind.ShopPurchase;
        return MulliganActionKind.CombatCardPlay;
    }

    public static string FormatAccuracyPillText(TutorGolfSessionStats? stats)
    {
        if (stats == null || stats.TotalGraded <= 0)
        {
            return "— Acc";
        }
        return string.Format(CultureInfo.InvariantCulture, "{0:0}% Acc", MathF.Round(stats.AccuracyPct));
    }

    public static string FormatPositiveToastText(TutorGolfVerdict verdict, TutorGolfSessionStats stats)
    {
        string accPart = FormatAccuracyPillText(stats);
        if (verdict.Grade == TutorMoveGrade.Good && verdict.DeltaPwinPp >= 0.5f)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0} {1} (-{2:0.0}pp) · {3}",
                verdict.GradeSymbol,
                verdict.GradeLabel,
                verdict.DeltaPwinPp,
                accPart);
        }
        return $"{verdict.GradeSymbol} {verdict.GradeLabel} · {accPart}";
    }

    private static string BuildShortHeadline(
        TutorMoveGrade grade,
        string symbol,
        string label,
        float deltaPp,
        string chosenLabel,
        int chosenPct,
        string gmLabel,
        int gmPct)
    {
        string deltaTag = deltaPp >= 0.05f
            ? string.Format(CultureInfo.InvariantCulture, " (-{0:0.0}pp)", deltaPp)
            : "";

        if (grade == TutorMoveGrade.Best)
        {
            return string.IsNullOrEmpty(deltaTag)
                ? $"{symbol} {label} — {chosenLabel} ({chosenPct}%)"
                : $"{symbol} {label}{deltaTag} — {chosenLabel} ({chosenPct}%)";
        }

        if (grade == TutorMoveGrade.Good)
        {
            return $"{symbol} {label}{deltaTag} — {chosenLabel} ({chosenPct}%) vs GM {gmLabel} ({gmPct}%)";
        }

        return $"{symbol} {label}{deltaTag} — You played {chosenLabel} ({chosenPct}%) vs GM {gmLabel} ({gmPct}%)";
    }

    private static string BuildWhyExplanation(
        TutorMoveGrade grade,
        float deltaPp,
        string chosenLabel,
        int chosenPct,
        string gmLabel,
        int gmPct,
        TutorCritiqueContext? ctx)
    {
        if (grade == TutorMoveGrade.Best)
        {
            if (ctx != null)
            {
                return LocalTacticalExplainer.ExplainHover(ctx, HoverWhisperTier.GmPick);
            }
            return $"Clean find — {chosenLabel} ({chosenPct}%) matches Grandmaster's top line and keeps your win probability maximized.";
        }

        if (grade == TutorMoveGrade.Good)
        {
            if (ctx != null)
            {
                return LocalTacticalExplainer.ExplainHover(ctx, HoverWhisperTier.CloseAlternative);
            }
            return string.Format(
                CultureInfo.InvariantCulture,
                "Solid move — {0} ({1}%) gives up only {2:0.0}pp compared to Grandmaster's {3} ({4}%).",
                chosenLabel,
                chosenPct,
                deltaPp,
                gmLabel,
                gmPct);
        }

        string grounded = ctx != null
            ? LocalTacticalExplainer.ExplainCritiqueText(ctx)
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0} ({1}%) gives up {2:0.0}pp win probability compared to Grandmaster's {3} ({4}%), leaving stronger value on the table.",
                chosenLabel,
                chosenPct,
                deltaPp,
                gmLabel,
                gmPct);

        if (string.IsNullOrWhiteSpace(grounded))
        {
            grounded = $"Grandmaster strongly prefers {gmLabel} ({gmPct}%) over {chosenLabel} ({chosenPct}%) to protect your run equity.";
        }

        string trimmed = grounded.Trim();
        return trimmed.StartsWith("Oops!", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : "Oops! " + trimmed;
    }

    private static string SafeLabel(string? raw, string fallback) =>
        string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
}
