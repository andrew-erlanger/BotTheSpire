using System;

namespace BotTheSpire.Brain.Dynamics;

/// <summary>
/// Diagnostic and decision result from <see cref="SafeRegretProjector"/>.
/// </summary>
public readonly struct ProjectionResult
{
    public int ChosenIndex { get; init; }
    public int OptimalIndex { get; init; }
    public float OptimalPwin { get; init; }
    public float ChosenPwin { get; init; }
    public float EstimatedRegret { get; init; }
    public float BudgetEpsilon { get; init; }
    public int AdmissibleCount { get; init; }
    public bool WasClamped { get; init; }
    public bool DeviatedFromOptimal => ChosenIndex != OptimalIndex;
}

/// <summary>
/// Mathematical Delta-pwin Safe-Mode Projection Operator (Pi_epsilon) gating personality logit tilts
/// over raw SpireNet policy logits/probabilities:
///   - ChaosOff (0): epsilon = 0.0pp (pure optimal argmax)
///   - ChaosSubtle (1, Safe/Grandmaster): epsilon = 1.5pp max regret (zero thrown fights!)
///   - ChaosSpicy (2): epsilon = 5.0pp relaxed human co-op budget
///   - ChaosFullGremlin (3, Chaos Engine): lifted budget (15pp base / 30pp tail-spike) allowing
///     genuine reckless in-character spikes while still rejecting nonsensical zero-effect plays.
/// Allocation-free hot path using stack buffers for typical action counts.
/// </summary>
public static class SafeRegretProjector
{
    public const float SafeSubtleBudget = 0.015f;           // 1.5pp hard Safe Mode ceiling
    public const float SpicyBudget = 0.050f;                // 5.0pp Spicy ceiling
    public const float FullGremlinBaseBudget = 0.150f;      // 15.0pp Chaos Engine baseline
    public const float FullGremlinTailSpikeBudget = 0.300f; // 30.0pp Chaos Engine tail-spike ceiling

    /// <summary>
    /// Minimum raw SpireNet policy probability required for a non-optimal action to be considered
    /// sensible even in Full Gremlin mode (filters out zero-effect / suicidal plays).
    /// </summary>
    public const float MinSensibleRawProb = 0.005f;
    public const float MaxSensibleLogitGap = 6.0f;

    private const int StackThreshold = 128;

    /// <summary>Returns the Delta-pwin regret budget epsilon (probability units) for a chaos mode + impulse tier.</summary>
    public static float GetRegretBudget(int personalityChaos, ImpulseTier impulseTier = ImpulseTier.Calm)
    {
        return BotSoul.NormalizePersonalityChaos(personalityChaos) switch
        {
            BotSoul.ChaosOff => 0.000f,
            BotSoul.ChaosSubtle => SafeSubtleBudget, // Strictly <= 1.5pp regardless of spike!
            BotSoul.ChaosSpicy => SpicyBudget,       // Strictly <= 5.0pp
            _ => impulseTier == ImpulseTier.TailSpike ? FullGremlinTailSpikeBudget : FullGremlinBaseBudget,
        };
    }

    /// <summary>
    /// Computes fast calibrated logit-margin Delta-pwin regret estimates for every legal action.
    /// Regret is &gt;= 0 (0 for the optimal action argmax).
    /// </summary>
    public static void EstimateRegretFromLogits(
        ReadOnlySpan<float> rawLogits,
        float statePwin,
        Span<float> outEstimatedRegrets,
        out int optimalIndex)
    {
        int n = rawLogits.Length;
        optimalIndex = 0;
        if (n == 0) return;

        float maxLogit = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            float lg = rawLogits[i];
            if (float.IsFinite(lg) && lg > maxLogit)
            {
                maxLogit = lg;
                optimalIndex = i;
            }
        }

        float p0 = float.IsFinite(statePwin) ? Math.Clamp(statePwin, 0.05f, 0.95f) : 0.50f;
        // Win-probability sensitivity peaks at p0=0.5 (c=0.045/logit) and keeps a conservative floor near extremes.
        float sensitivity = 0.045f * (0.50f + (2.0f * p0 * (1.0f - p0)));

        for (int i = 0; i < n; i++)
        {
            float lg = rawLogits[i];
            if (!float.IsFinite(lg))
            {
                outEstimatedRegrets[i] = 1.0f;
                continue;
            }
            float gap = MathF.Max(0f, maxLogit - lg);
            outEstimatedRegrets[i] = Math.Clamp(sensitivity * gap, 0f, 1.0f);
        }
        outEstimatedRegrets[optimalIndex] = 0f;
    }

    /// <summary>
    /// Projects candidate personality tilts using exact per-action calibrated win probabilities
    /// <paramref name="actionPwins"/>. Strictly guarantees <c>max(actionPwins) - actionPwins[chosen] &lt;= epsilon</c>.
    /// </summary>
    public static ProjectionResult ProjectWithExactPwin(
        ReadOnlySpan<float> rawLogits,
        ReadOnlySpan<float> actionPwins,
        ReadOnlySpan<float> personalityTilt,
        int personalityChaos,
        float temperature,
        ImpulseTier impulseTier,
        Random? rng,
        Span<float> outProbs,
        ReadOnlySpan<bool> nonSensicalMask = default)
    {
        int n = rawLogits.Length;
        if (n == 0 || actionPwins.Length < n || outProbs.Length < n)
        {
            return default;
        }

        // Optimal action maximizes exact pwin (tie-broken by raw logit).
        int optimalIdx = 0;
        float maxPwin = float.NegativeInfinity;
        float optLogit = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            float pw = float.IsFinite(actionPwins[i]) ? actionPwins[i] : 0f;
            float lg = float.IsFinite(rawLogits[i]) ? rawLogits[i] : float.NegativeInfinity;
            if (pw > maxPwin + 1e-7f || (MathF.Abs(pw - maxPwin) <= 1e-7f && lg > optLogit))
            {
                maxPwin = pw;
                optLogit = lg;
                optimalIdx = i;
            }
        }

        Span<float> regrets = n <= StackThreshold ? stackalloc float[n] : new float[n];
        for (int i = 0; i < n; i++)
        {
            float pw = float.IsFinite(actionPwins[i]) ? actionPwins[i] : 0f;
            regrets[i] = MathF.Max(0f, maxPwin - pw);
        }
        regrets[optimalIdx] = 0f;

        ProjectionResult res = ProjectCore(
            rawLogits,
            regrets,
            optimalIdx,
            maxPwin,
            personalityTilt,
            personalityChaos,
            temperature,
            impulseTier,
            rng,
            outProbs,
            nonSensicalMask);

        float chosenPwin = float.IsFinite(actionPwins[res.ChosenIndex]) ? actionPwins[res.ChosenIndex] : maxPwin;
        return new ProjectionResult
        {
            ChosenIndex = res.ChosenIndex,
            OptimalIndex = optimalIdx,
            OptimalPwin = maxPwin,
            ChosenPwin = chosenPwin,
            EstimatedRegret = MathF.Max(0f, maxPwin - chosenPwin),
            BudgetEpsilon = res.BudgetEpsilon,
            AdmissibleCount = res.AdmissibleCount,
            WasClamped = res.WasClamped,
        };
    }

    /// <summary>
    /// Projects candidate personality tilts over raw SpireNet policy logits using the calibrated
    /// logit-margin Delta-pwin proxy (&lt; 0.05 ms overhead, zero extra SpireNet rollouts).
    /// </summary>
    public static ProjectionResult ProjectFromLogits(
        ReadOnlySpan<float> rawLogits,
        float statePwin,
        ReadOnlySpan<float> personalityTilt,
        int personalityChaos,
        float temperature,
        ImpulseTier impulseTier,
        Random? rng,
        Span<float> outProbs,
        ReadOnlySpan<bool> nonSensicalMask = default)
    {
        int n = rawLogits.Length;
        if (n == 0 || outProbs.Length < n)
        {
            return default;
        }

        Span<float> regrets = n <= StackThreshold ? stackalloc float[n] : new float[n];
        EstimateRegretFromLogits(rawLogits, statePwin, regrets, out int optimalIdx);
        float p0 = float.IsFinite(statePwin) ? Math.Clamp(statePwin, 0f, 1f) : 0.50f;

        return ProjectCore(
            rawLogits,
            regrets,
            optimalIdx,
            p0,
            personalityTilt,
            personalityChaos,
            temperature,
            impulseTier,
            rng,
            outProbs,
            nonSensicalMask);
    }

    /// <summary>
    /// Convenience overload accepting raw SpireNet action probabilities directly.
    /// </summary>
    public static ProjectionResult ProjectFromProbabilities(
        ReadOnlySpan<float> rawProbs,
        float statePwin,
        ReadOnlySpan<float> personalityTilt,
        int personalityChaos,
        float temperature,
        ImpulseTier impulseTier,
        Random? rng,
        Span<float> outProbs,
        ReadOnlySpan<bool> nonSensicalMask = default)
    {
        int n = rawProbs.Length;
        if (n == 0 || outProbs.Length < n)
        {
            return default;
        }

        Span<float> logProbs = n <= StackThreshold ? stackalloc float[n] : new float[n];
        for (int i = 0; i < n; i++)
        {
            float p = float.IsFinite(rawProbs[i]) ? rawProbs[i] : 0f;
            logProbs[i] = p > 1e-7f ? MathF.Log(p) : -16.118095f;
        }

        return ProjectFromLogits(
            logProbs,
            statePwin,
            personalityTilt,
            personalityChaos,
            temperature,
            impulseTier,
            rng,
            outProbs,
            nonSensicalMask);
    }

    private static ProjectionResult ProjectCore(
        ReadOnlySpan<float> rawLogits,
        ReadOnlySpan<float> regrets,
        int optimalIdx,
        float optimalPwin,
        ReadOnlySpan<float> personalityTilt,
        int personalityChaos,
        float temperature,
        ImpulseTier impulseTier,
        Random? rng,
        Span<float> outProbs,
        ReadOnlySpan<bool> nonSensicalMask)
    {
        int n = rawLogits.Length;
        int chaos = BotSoul.NormalizePersonalityChaos(personalityChaos);
        float epsilon = GetRegretBudget(chaos, impulseTier);

        for (int i = 0; i < n; i++) outProbs[i] = 0f;

        // Compute raw softmax probabilities & max logit to detect nonsensical zero-effect plays.
        float maxRawLogit = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            if (float.IsFinite(rawLogits[i]) && rawLogits[i] > maxRawLogit)
                maxRawLogit = rawLogits[i];
        }

        Span<float> rawProbs = n <= StackThreshold ? stackalloc float[n] : new float[n];
        float rawExpSum = 0f;
        for (int i = 0; i < n; i++)
        {
            if (float.IsFinite(rawLogits[i]))
            {
                float e = MathF.Exp(Math.Clamp(rawLogits[i] - maxRawLogit, -60f, 0f));
                rawProbs[i] = e;
                rawExpSum += e;
            }
            else
            {
                rawProbs[i] = 0f;
            }
        }
        float invRaw = 1.0f / MathF.Max(1e-12f, rawExpSum);
        for (int i = 0; i < n; i++) rawProbs[i] *= invRaw;

        // Determine unconstrained tilted argmax (to detect whether projection clamped a tilt).
        int unconstrainedBest = optimalIdx;
        float unconstrainedMax = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            if (!float.IsFinite(rawLogits[i])) continue;
            float tilt = i < personalityTilt.Length && float.IsFinite(personalityTilt[i]) ? personalityTilt[i] : 0f;
            float score = rawLogits[i] + tilt;
            if (score > unconstrainedMax)
            {
                unconstrainedMax = score;
                unconstrainedBest = i;
            }
        }

        // ChaosOff: strict optimal argmax with 0.0pp regret.
        if (chaos == BotSoul.ChaosOff || epsilon <= 0f)
        {
            outProbs[optimalIdx] = 1.0f;
            return new ProjectionResult
            {
                ChosenIndex = optimalIdx,
                OptimalIndex = optimalIdx,
                OptimalPwin = optimalPwin,
                ChosenPwin = optimalPwin,
                EstimatedRegret = 0f,
                BudgetEpsilon = 0f,
                AdmissibleCount = 1,
                WasClamped = unconstrainedBest != optimalIdx,
            };
        }

        // Build admissible action set A_epsilon:
        //   1) optimalIdx is ALWAYS admissible (guarantees A_epsilon non-empty)
        //   2) regret[i] <= epsilon (+ tiny FP tolerance 1e-6f)
        //   3) rejects nonsensical zero-effect plays even in Full Gremlin!
        Span<bool> admissible = n <= StackThreshold ? stackalloc bool[n] : new bool[n];
        int admissibleCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == optimalIdx)
            {
                admissible[i] = true;
                admissibleCount++;
                continue;
            }
            if (!float.IsFinite(rawLogits[i]))
            {
                admissible[i] = false;
                continue;
            }
            bool flaggedNonsensical = i < nonSensicalMask.Length && nonSensicalMask[i];
            bool zeroEffectTail = rawProbs[i] < MinSensibleRawProb || (maxRawLogit - rawLogits[i]) > MaxSensibleLogitGap;
            if (flaggedNonsensical || zeroEffectTail)
            {
                admissible[i] = false;
                continue;
            }

            if (regrets[i] <= epsilon + 1e-6f)
            {
                admissible[i] = true;
                admissibleCount++;
            }
            else
            {
                admissible[i] = false;
            }
        }

        bool wasClamped = !admissible[unconstrainedBest];

        // Compute tilted scores strictly inside A_epsilon.
        float maxTilted = float.NegativeInfinity;
        int bestAdmissible = optimalIdx;
        Span<float> tilted = n <= StackThreshold ? stackalloc float[n] : new float[n];
        for (int i = 0; i < n; i++)
        {
            if (!admissible[i])
            {
                tilted[i] = float.NegativeInfinity;
                continue;
            }
            float tilt = i < personalityTilt.Length && float.IsFinite(personalityTilt[i]) ? personalityTilt[i] : 0f;
            float score = rawLogits[i] + tilt;
            tilted[i] = score;
            if (score > maxTilted)
            {
                maxTilted = score;
                bestAdmissible = i;
            }
        }

        float temp = float.IsFinite(temperature) ? Math.Clamp(temperature, 0f, 2.0f) : 0f;
        int chosen;
        if (temp <= 1e-3f || admissibleCount == 1)
        {
            outProbs[bestAdmissible] = 1.0f;
            chosen = bestAdmissible;
        }
        else
        {
            float sumExp = 0f;
            for (int i = 0; i < n; i++)
            {
                if (!admissible[i]) continue;
                float e = MathF.Exp(Math.Clamp((tilted[i] - maxTilted) / temp, -60f, 0f));
                outProbs[i] = e;
                sumExp += e;
            }
            float inv = 1.0f / MathF.Max(1e-12f, sumExp);
            for (int i = 0; i < n; i++)
            {
                if (admissible[i]) outProbs[i] *= inv;
            }

            if (rng != null)
            {
                double u = rng.NextDouble();
                double acc = 0.0;
                chosen = bestAdmissible;
                for (int i = 0; i < n; i++)
                {
                    if (!admissible[i]) continue;
                    acc += outProbs[i];
                    if (u <= acc)
                    {
                        chosen = i;
                        break;
                    }
                }
            }
            else
            {
                chosen = bestAdmissible;
            }
        }

        float chosenRegret = regrets[chosen];
        return new ProjectionResult
        {
            ChosenIndex = chosen,
            OptimalIndex = optimalIdx,
            OptimalPwin = optimalPwin,
            ChosenPwin = Math.Clamp(optimalPwin - chosenRegret, 0f, 1f),
            EstimatedRegret = chosenRegret,
            BudgetEpsilon = epsilon,
            AdmissibleCount = admissibleCount,
            WasClamped = wasClamped,
        };
    }
}
