using System;

namespace BotTheSpire.Brain.Dynamics;

/// <summary>
/// Allocation-free 4-octave continuous-time Ornstein-Uhlenbeck superposition (sup-OU)
/// generating exact 1/f^alpha pink noise with unit stationary variance and deterministic
/// seeded RNG support across nested timescales (turn, combat, segment, act).
/// </summary>
public struct PinkNoiseBank
{
    /// <summary>
    /// Default log-spaced relaxation constants (turns/events or seconds):
    /// fast turn jitter (2.0), combat arc (12.0), floor segment (60.0), act weather (300.0).
    /// </summary>
    public static readonly float[] DefaultTaus = { 2.0f, 12.0f, 60.0f, 300.0f };

    private const ulong DefaultSeedState = 0x9E3779B97F4A7C15UL;

    private float _tau0, _tau1, _tau2, _tau3;
    private float _u0, _u1, _u2, _u3;
    private float _alpha;
    private float _lastValue;
    private ulong _rngState;
    private bool _initialized;

    public float Alpha => _initialized ? _alpha : 1.0f;
    public float Value => _lastValue;
    public (float U0, float U1, float U2, float U3) Modes => (_u0, _u1, _u2, _u3);

    public PinkNoiseBank(int seed, float alpha = 1.0f, bool warmStart = true)
        : this(seed, DefaultTaus[0], DefaultTaus[1], DefaultTaus[2], DefaultTaus[3], alpha, warmStart)
    {
    }

    public PinkNoiseBank(
        int seed,
        float tau0,
        float tau1,
        float tau2,
        float tau3,
        float alpha = 1.0f,
        bool warmStart = true)
    {
        _tau0 = MathF.Max(0.1f, float.IsFinite(tau0) ? tau0 : DefaultTaus[0]);
        _tau1 = MathF.Max(_tau0 * 1.1f, float.IsFinite(tau1) ? tau1 : DefaultTaus[1]);
        _tau2 = MathF.Max(_tau1 * 1.1f, float.IsFinite(tau2) ? tau2 : DefaultTaus[2]);
        _tau3 = MathF.Max(_tau2 * 1.1f, float.IsFinite(tau3) ? tau3 : DefaultTaus[3]);
        _alpha = Math.Clamp(float.IsFinite(alpha) ? alpha : 1.0f, 0.5f, 1.5f);
        _rngState = InitSeedState(seed);
        _u0 = 0f;
        _u1 = 0f;
        _u2 = 0f;
        _u3 = 0f;
        _lastValue = 0f;
        _initialized = true;

        if (warmStart)
        {
            _u0 = NextStdNormal(ref _rngState);
            _u1 = NextStdNormal(ref _rngState);
            _u2 = NextStdNormal(ref _rngState);
            _u3 = NextStdNormal(ref _rngState);
            _lastValue = Combine(_alpha);
        }
    }

    /// <summary>Resets all 4 OU modes and reseeds the internal deterministic RNG.</summary>
    public void Reset(int seed, bool warmStart = false)
    {
        EnsureInitialized();
        _rngState = InitSeedState(seed);
        if (warmStart)
        {
            _u0 = NextStdNormal(ref _rngState);
            _u1 = NextStdNormal(ref _rngState);
            _u2 = NextStdNormal(ref _rngState);
            _u3 = NextStdNormal(ref _rngState);
            _lastValue = Combine(_alpha);
        }
        else
        {
            _u0 = 0f;
            _u1 = 0f;
            _u2 = 0f;
            _u3 = 0f;
            _lastValue = 0f;
        }
    }

    /// <summary>Advances all 4 OU octaves by <paramref name="dt"/> using the internal seeded PRNG.</summary>
    public float Step(float dt)
    {
        EnsureInitialized();
        return Step(dt, _alpha);
    }

    /// <summary>Advances all 4 OU octaves by <paramref name="dt"/> with spectral slope <paramref name="alpha"/>.</summary>
    public float Step(float dt, float alpha)
    {
        EnsureInitialized();
        float clampedDt = Math.Clamp(float.IsFinite(dt) ? dt : 1.0f, 1e-3f, 600.0f);
        float clampedAlpha = Math.Clamp(float.IsFinite(alpha) ? alpha : 1.0f, 0.5f, 1.5f);

        _u0 = StepMode(_u0, clampedDt, _tau0, NextStdNormal(ref _rngState));
        _u1 = StepMode(_u1, clampedDt, _tau1, NextStdNormal(ref _rngState));
        _u2 = StepMode(_u2, clampedDt, _tau2, NextStdNormal(ref _rngState));
        _u3 = StepMode(_u3, clampedDt, _tau3, NextStdNormal(ref _rngState));

        _lastValue = Combine(clampedAlpha);
        return _lastValue;
    }

    /// <summary>Advances all 4 OU octaves by <paramref name="dt"/> using an external <see cref="Random"/>.</summary>
    public float Step(float dt, float alpha, Random rng)
    {
        EnsureInitialized();
        if (rng == null) return Step(dt, alpha);

        float clampedDt = Math.Clamp(float.IsFinite(dt) ? dt : 1.0f, 1e-3f, 600.0f);
        float clampedAlpha = Math.Clamp(float.IsFinite(alpha) ? alpha : 1.0f, 0.5f, 1.5f);

        _u0 = StepMode(_u0, clampedDt, _tau0, SampleStdNormal(rng));
        _u1 = StepMode(_u1, clampedDt, _tau1, SampleStdNormal(rng));
        _u2 = StepMode(_u2, clampedDt, _tau2, SampleStdNormal(rng));
        _u3 = StepMode(_u3, clampedDt, _tau3, SampleStdNormal(rng));

        _lastValue = Combine(clampedAlpha);
        return _lastValue;
    }

    private float Combine(float alpha)
    {
        float expPower = 0.5f * (alpha - 1.0f);
        float w0 = 1.0f;
        float w1 = MathF.Pow(_tau1 / _tau0, expPower);
        float w2 = MathF.Pow(_tau2 / _tau0, expPower);
        float w3 = MathF.Pow(_tau3 / _tau0, expPower);

        float sum = (w0 * _u0) + (w1 * _u1) + (w2 * _u2) + (w3 * _u3);
        float normSq = (w0 * w0) + (w1 * w1) + (w2 * w2) + (w3 * w3);
        return sum / MathF.Sqrt(MathF.Max(1e-12f, normSq));
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        _tau0 = DefaultTaus[0];
        _tau1 = DefaultTaus[1];
        _tau2 = DefaultTaus[2];
        _tau3 = DefaultTaus[3];
        _alpha = 1.0f;
        _rngState = DefaultSeedState;
        _initialized = true;
    }

    private static float StepMode(float prev, float dt, float tau, float stdNormal)
    {
        float phi = MathF.Exp(-dt / tau);
        float sigma = MathF.Sqrt(MathF.Max(0f, 1.0f - (phi * phi)));
        return (phi * prev) + (sigma * stdNormal);
    }

    internal static ulong InitSeedState(int seed)
    {
        ulong z = unchecked((ulong)(long)seed) + DefaultSeedState;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return z == 0UL ? DefaultSeedState : z;
    }

    internal static double NextUniform01(ref ulong state)
    {
        if (state == 0UL) state = DefaultSeedState;
        // SplitMix64 step — fast, zero-allocation, passes BigCrush
        ulong z = (state += 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        // Top 53 bits mapped into [0, 1)
        return (z >> 11) * (1.0 / (1UL << 53));
    }

    internal static float NextStdNormal(ref ulong state)
    {
        double u1 = Math.Max(1e-7, 1.0 - NextUniform01(ref state));
        double u2 = NextUniform01(ref state);
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
    }

    private static float SampleStdNormal(Random rng)
    {
        double u1 = Math.Max(1e-7, 1.0 - rng.NextDouble());
        double u2 = rng.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
    }
}
