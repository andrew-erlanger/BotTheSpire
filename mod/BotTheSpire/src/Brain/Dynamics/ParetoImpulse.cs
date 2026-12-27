using System;

namespace BotTheSpire.Brain.Dynamics;

/// <summary>
/// Classification of a heavy-tailed impulse draw under the 80% calm / 15% flavor / 1-5% tail-spike regime.
/// </summary>
public enum ImpulseTier : byte
{
    Calm = 0,
    Flavor = 1,
    TailSpike = 2,
}

/// <summary>
/// Single impulse sample returned by <see cref="ParetoImpulse"/>.
/// </summary>
public readonly struct ImpulseSample
{
    public float Magnitude { get; init; }
    public ImpulseTier Tier { get; init; }
    public float TailExponent { get; init; }
    public float MaxCap { get; init; }

    public bool IsActive => Tier != ImpulseTier.Calm;
    public bool IsSpike => Tier == ImpulseTier.TailSpike;

    public static readonly ImpulseSample Zero = new ImpulseSample
    {
        Magnitude = 0f,
        Tier = ImpulseTier.Calm,
        TailExponent = 3.5f,
        MaxCap = 0f,
    };
}

/// <summary>
/// Allocation-free truncated Lomax / shifted Pareto heavy-tail impulse sampler parameterized
/// by Openness (<c>O</c>) and <see cref="BotSoul"/> <c>PersonalityChaos</c>, yielding the
/// ~80% calm / ~15% subtle flavor / ~1-5% iconic tail-spike regime with excess kurtosis &gt; 3.5.
/// </summary>
public struct ParetoImpulse
{
    public const float DefaultScaleXm = 0.25f;
    public const float DefaultSpikeThreshold = 0.50f;
    public const float DefaultFireProbability = 0.20f;

    private ulong _rngState;
    private bool _initialized;

    public ParetoImpulse(int seed)
    {
        _rngState = PinkNoiseBank.InitSeedState(seed);
        _initialized = true;
    }

    public void Reset(int seed)
    {
        _rngState = PinkNoiseBank.InitSeedState(seed);
        _initialized = true;
    }

    /// <summary>
    /// Computes canonical Lomax/Pareto parameters from Openness (<paramref name="opennessLevel"/> in <c>{-1, 0, +1}</c>),
    /// <paramref name="personalityChaos"/> (<c>0..3</c>), and optional Conscientiousness (<c>{-1, 0, +1}</c>).
    /// Higher Openness produces a fatter heavy tail (smaller <paramref name="alpha"/>) and larger cap.
    /// </summary>
    public static void GetParameters(
        int opennessLevel,
        int personalityChaos,
        out float alpha,
        out float maxCap,
        out float fireProbability,
        out float scaleXm,
        out float spikeThreshold,
        int conscientiousnessLevel = 0)
    {
        int o = Math.Clamp(opennessLevel, -1, 1);
        int c = Math.Clamp(conscientiousnessLevel, -1, 1);
        int chaos = BotSoul.NormalizePersonalityChaos(personalityChaos);

        scaleXm = DefaultScaleXm;
        spikeThreshold = DefaultSpikeThreshold;

        if (chaos == BotSoul.ChaosOff)
        {
            alpha = 3.50f;
            maxCap = 0.0f;
            fireProbability = 0.0f;
            return;
        }

        // Openness controls tail fatness (lower alpha = heavier Pareto tail);
        // Conscientiousness gently tightens tail exponent and firing rate.
        float baseAlpha = o switch
        {
            -1 => 2.55f,
            +1 => 1.65f,
            _ => 2.05f,
        };
        float chaosAlphaShift = chaos switch
        {
            BotSoul.ChaosSubtle => +0.15f,
            BotSoul.ChaosSpicy => 0.00f,
            _ => -0.18f, // ChaosFullGremlin
        };
        alpha = Math.Clamp(baseAlpha + (0.22f * c) + chaosAlphaShift, 1.35f, 3.80f);

        float baseCap = chaos switch
        {
            BotSoul.ChaosSubtle => 2.50f,
            BotSoul.ChaosSpicy => 3.50f,
            _ => 4.50f, // ChaosFullGremlin
        };
        maxCap = Math.Clamp(baseCap + (0.30f * o), 1.50f, 6.00f);

        float chaosFireShift = chaos switch
        {
            BotSoul.ChaosSubtle => -0.01f,
            BotSoul.ChaosSpicy => 0.00f,
            _ => +0.02f, // ChaosFullGremlin
        };
        fireProbability = Math.Clamp(DefaultFireProbability + (0.02f * o) - (0.015f * c) + chaosFireShift, 0.12f, 0.28f);
    }

    /// <summary>
    /// Samples a heavy-tailed impulse parameterized by Openness (<c>-1..+1</c>), <paramref name="personalityChaos"/>,
    /// optional Conscientiousness (<c>-1..+1</c>), and optional <paramref name="focusLockInDamping"/> in <c>[0, 1]</c>.
    /// </summary>
    public ImpulseSample Sample(
        int opennessLevel,
        int personalityChaos,
        int conscientiousnessLevel = 0,
        float focusLockInDamping = 0f)
    {
        EnsureInitialized();
        GetParameters(
            opennessLevel,
            personalityChaos,
            out float alpha,
            out float maxCap,
            out float fireProb,
            out float scaleXm,
            out float spikeThreshold,
            conscientiousnessLevel);

        if (fireProb <= 0f || maxCap <= 0f)
        {
            return ImpulseSample.Zero;
        }

        float damping = Math.Clamp(float.IsFinite(focusLockInDamping) ? focusLockInDamping : 0f, 0f, 0.90f);
        float effFire = fireProb * (1.0f - (0.65f * damping));
        float effAlpha = alpha + (0.45f * damping);
        return SampleRaw(effAlpha, maxCap, effFire, scaleXm, spikeThreshold);
    }

    /// <summary>Samples directly from a gated truncated Lomax/Pareto distribution using the internal seeded PRNG.</summary>
    public ImpulseSample SampleRaw(
        float alpha,
        float maxCap,
        float fireProbability = DefaultFireProbability,
        float scaleXm = DefaultScaleXm,
        float spikeThreshold = DefaultSpikeThreshold)
    {
        EnsureInitialized();
        double gate = PinkNoiseBank.NextUniform01(ref _rngState);
        double u = PinkNoiseBank.NextUniform01(ref _rngState);
        return EvaluateSample(gate, u, alpha, maxCap, fireProbability, scaleXm, spikeThreshold);
    }

    /// <summary>Samples directly from a gated truncated Lomax/Pareto distribution using an external <see cref="Random"/>.</summary>
    public static ImpulseSample SampleRaw(
        float alpha,
        float maxCap,
        Random rng,
        float fireProbability = DefaultFireProbability,
        float scaleXm = DefaultScaleXm,
        float spikeThreshold = DefaultSpikeThreshold)
    {
        if (rng == null) throw new ArgumentNullException(nameof(rng));
        double gate = rng.NextDouble();
        double u = rng.NextDouble();
        return EvaluateSample(gate, u, alpha, maxCap, fireProbability, scaleXm, spikeThreshold);
    }

    /// <summary>Computes sample excess kurtosis (<c>E[(X-mu)^4] / sigma^4 - 3</c>) for statistical verification.</summary>
    public static double ComputeExcessKurtosis(ReadOnlySpan<float> samples)
    {
        int n = samples.Length;
        if (n < 4) return 0.0;

        double sum = 0.0;
        for (int i = 0; i < n; i++) sum += samples[i];
        double mean = sum / n;

        double m2 = 0.0;
        double m4 = 0.0;
        for (int i = 0; i < n; i++)
        {
            double d = samples[i] - mean;
            double d2 = d * d;
            m2 += d2;
            m4 += d2 * d2;
        }
        m2 /= n;
        m4 /= n;
        if (m2 <= 1e-18) return 0.0;
        return (m4 / (m2 * m2)) - 3.0;
    }

    private static ImpulseSample EvaluateSample(
        double gate,
        double u,
        float alpha,
        float maxCap,
        float fireProbability,
        float scaleXm,
        float spikeThreshold)
    {
        float a = Math.Clamp(float.IsFinite(alpha) ? alpha : 2.0f, 1.05f, 10.0f);
        float cap = MathF.Max(0f, float.IsFinite(maxCap) ? maxCap : 3.0f);
        float pFire = Math.Clamp(float.IsFinite(fireProbability) ? fireProbability : DefaultFireProbability, 0f, 1f);
        float xm = MathF.Max(1e-4f, float.IsFinite(scaleXm) ? scaleXm : DefaultScaleXm);
        float thresh = MathF.Max(1e-4f, float.IsFinite(spikeThreshold) ? spikeThreshold : DefaultSpikeThreshold);

        if (cap <= 0f || pFire <= 0f || gate >= pFire)
        {
            return new ImpulseSample
            {
                Magnitude = 0f,
                Tier = ImpulseTier.Calm,
                TailExponent = a,
                MaxCap = cap,
            };
        }

        double oneMinusU = Math.Max(1e-9, 1.0 - Math.Clamp(u, 0.0, 1.0 - 1e-9));
        double raw = xm * (Math.Pow(oneMinusU, -1.0 / a) - 1.0);
        float mag = (float)Math.Min(cap, Math.Max(0.0, raw));
        ImpulseTier tier = mag >= thresh ? ImpulseTier.TailSpike : ImpulseTier.Flavor;

        return new ImpulseSample
        {
            Magnitude = mag,
            Tier = tier,
            TailExponent = a,
            MaxCap = cap,
        };
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        _rngState = PinkNoiseBank.InitSeedState(0x51A7);
        _initialized = true;
    }
}
