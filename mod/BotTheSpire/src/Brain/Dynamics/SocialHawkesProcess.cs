using System;

namespace BotTheSpire.Brain.Dynamics;

/// <summary>
/// O(1) recursive 4x4 Multivariate Hawkes Process for co-op squad social timing:
/// self-inhibition (W[i,i] &lt; 0) prevents monologues while relationship-coupled,
/// asymmetric cross-excitation (W[i,j] &gt; 0) produces authentic bursty 3-bot cascades
/// (Goh-Barabasi burstiness B in [0.22, 0.65]) and quiet locked-in boss stretches.
/// Converts instantaneous firing intensity lambda_i(t) smoothly into a SpireGPT
/// step-0 [SILENT] logit offset.
/// </summary>
public sealed class SocialHawkesProcess
{
    public const int MaxSeats = 4;

    public const float DefaultBaseMu = 0.004f;            // Quiet solo baseline (~62s across 4 seats)
    public const float DefaultSelfInhibition = -0.20f;    // Refractory suppression after speaking
    public const float DefaultCrossExcitation = 0.34f;    // Mutual banter cascade excitation (64x jump!)
    public const float DefaultSelfDecay = 0.45f;          // ~2.2s refractory decay
    public const float DefaultCrossDecay = 1.32f;         // ~0.76s burst reply window (rho = 0.773 < 1)
    public const float DefaultTargetRate = 0.025f;        // Neutral [SILENT] reference intensity
    public const float MaxSafeSpectralRadius = 0.82f;     // Guarantees sub-critical cascades (rho < 1)

    private readonly float[,] _exc = new float[MaxSeats, MaxSeats];
    private readonly float[,] _weights = new float[MaxSeats, MaxSeats];
    private readonly float[,] _beta = new float[MaxSeats, MaxSeats];
    private readonly float[] _baseMu = new float[MaxSeats];

    public SocialHawkesProcess()
    {
        ResetDefaults();
    }

    /// <summary>Resets all decaying excitation accumulators while preserving configured weights and baselines.</summary>
    public void ResetState()
    {
        Array.Clear(_exc, 0, _exc.Length);
    }

    /// <summary>Resets weights, decay rates, baselines, and live accumulators to calibrated squad defaults.</summary>
    public void ResetDefaults()
    {
        Array.Clear(_exc, 0, _exc.Length);
        for (int i = 0; i < MaxSeats; i++)
        {
            _baseMu[i] = DefaultBaseMu;
            for (int j = 0; j < MaxSeats; j++)
            {
                if (i == j)
                {
                    _weights[i, j] = DefaultSelfInhibition;
                    _beta[i, j] = DefaultSelfDecay;
                }
                else
                {
                    _weights[i, j] = DefaultCrossExcitation;
                    _beta[i, j] = DefaultCrossDecay;
                }
            }
        }
    }

    public float GetBaseRate(int seat) =>
        IsValidSeat(seat) ? _baseMu[seat] : DefaultBaseMu;

    public void SetBaseRate(int seat, float mu)
    {
        if (!IsValidSeat(seat)) return;
        _baseMu[seat] = Math.Clamp(float.IsFinite(mu) ? mu : DefaultBaseMu, 0f, 1.0f);
    }

    public float GetWeight(int targetSeat, int actorSeat) =>
        (IsValidSeat(targetSeat) && IsValidSeat(actorSeat)) ? _weights[targetSeat, actorSeat] : 0f;

    public void SetWeight(int targetSeat, int actorSeat, float weight)
    {
        if (!IsValidSeat(targetSeat) || !IsValidSeat(actorSeat)) return;
        float w = float.IsFinite(weight) ? weight : 0f;
        _weights[targetSeat, actorSeat] = targetSeat == actorSeat
            ? Math.Clamp(w, -2.0f, 0.0f) // Self-inhibition must be <= 0
            : Math.Clamp(w, -0.5f, 1.5f);
    }

    public float GetDecayRate(int targetSeat, int actorSeat) =>
        (IsValidSeat(targetSeat) && IsValidSeat(actorSeat)) ? _beta[targetSeat, actorSeat] : DefaultCrossDecay;

    public void SetDecayRate(int targetSeat, int actorSeat, float beta)
    {
        if (!IsValidSeat(targetSeat) || !IsValidSeat(actorSeat)) return;
        _beta[targetSeat, actorSeat] = Math.Clamp(float.IsFinite(beta) ? beta : DefaultCrossDecay, 0.02f, 5.0f);
    }

    /// <summary>
    /// Configures asymmetric relationship- and Extraversion-coupled weights W[i,j] across all 4 seats,
    /// damped by per-seat Focus (locked-in boss turns suppress chatter) and guaranteed sub-critical (rho &lt; 1).
    /// </summary>
    public void ConfigureFromTraitsAndRelationships(
        ReadOnlySpan<int> extraversionLevels,
        Func<int, int, float>? relationshipScoreProvider,
        ReadOnlySpan<float> focusLevels = default)
    {
        for (int i = 0; i < MaxSeats; i++)
        {
            int e = i < extraversionLevels.Length ? Math.Clamp(extraversionLevels[i], -1, 1) : 0;
            float focus = i < focusLevels.Length ? Math.Clamp(focusLevels[i], -1f, 1f) : 0f;
            float focusDamp = 1.0f - (0.60f * MathF.Max(0f, focus));

            float eGain = e switch
            {
                -1 => 0.58f,
                +1 => 1.42f,
                _ => 1.00f,
            };

            _baseMu[i] = Math.Clamp(DefaultBaseMu * eGain * focusDamp, 0.001f, 0.25f);
            _weights[i, i] = DefaultSelfInhibition * (1.0f + (0.25f * MathF.Max(0f, focus)));
            _beta[i, i] = DefaultSelfDecay;

            for (int j = 0; j < MaxSeats; j++)
            {
                if (i == j) continue;
                float relScore = relationshipScoreProvider != null ? relationshipScoreProvider(i, j) : 0f;
                if (!float.IsFinite(relScore)) relScore = 0f;
                // Both intense Rivalries and intense Bromances increase cross-excitation!
                float relBoost = 1.0f + (0.14f * MathF.Min(5.0f, MathF.Abs(relScore)));
                _weights[i, j] = DefaultCrossExcitation * eGain * relBoost * focusDamp;
                _beta[i, j] = DefaultCrossDecay;
            }
        }

        EnforceStability(MaxSafeSpectralRadius);
    }

    /// <summary>
    /// Exact O(1) exponential decay of all 16 excitation accumulators over <paramref name="dtSec"/>.
    /// Zero allocations.
    /// </summary>
    public void Decay(float dtSec)
    {
        if (!float.IsFinite(dtSec) || dtSec <= 0f) return;
        float dt = MathF.Min(dtSec, 600f);
        for (int i = 0; i < MaxSeats; i++)
        {
            for (int j = 0; j < MaxSeats; j++)
            {
                float e = _exc[i, j];
                if (e != 0f)
                {
                    e *= MathF.Exp(-_beta[i, j] * dt);
                    _exc[i, j] = MathF.Abs(e) < 1e-7f ? 0f : e;
                }
            }
        }
    }

    /// <summary>
    /// Records a social event (speech bubble, ping, blunder, canvas doodle) by <paramref name="actorSeat"/>
    /// in O(1), applying self-inhibition on the actor and cross-excitation to teammates.
    /// </summary>
    public void OnSocialEvent(int actorSeat, float salience = 1.0f)
    {
        if (!IsValidSeat(actorSeat)) return;
        float s = Math.Clamp(float.IsFinite(salience) ? salience : 1.0f, 0f, 3.0f);
        if (s <= 0f) return;

        for (int i = 0; i < MaxSeats; i++)
        {
            float next = _exc[i, actorSeat] + (s * _weights[i, actorSeat]);
            _exc[i, actorSeat] = i == actorSeat
                ? Math.Clamp(next, -1.8f, 0.0f)
                : Math.Clamp(next, -0.5f, 2.5f);
        }
    }

    /// <summary>
    /// Overload accepting a custom per-pair weight callback <paramref name="weightW"/>(targetSeat, actorSeat).
    /// </summary>
    public void OnSocialEvent(int actorSeat, float salience, Func<int, int, float> weightW)
    {
        if (!IsValidSeat(actorSeat) || weightW == null) return;
        float s = Math.Clamp(float.IsFinite(salience) ? salience : 1.0f, 0f, 3.0f);
        if (s <= 0f) return;

        for (int i = 0; i < MaxSeats; i++)
        {
            float w = weightW(i, actorSeat);
            if (!float.IsFinite(w)) continue;
            float next = _exc[i, actorSeat] + (s * w);
            _exc[i, actorSeat] = i == actorSeat
                ? Math.Clamp(next, -1.8f, 0.0f)
                : Math.Clamp(next, -0.5f, 2.5f);
        }
    }

    /// <summary>Instantaneous firing intensity lambda_i(t) (events/sec) for <paramref name="seat"/>.</summary>
    public float GetIntensity(int seat) =>
        IsValidSeat(seat) ? GetIntensity(seat, _baseMu[seat]) : 0f;

    /// <summary>Instantaneous firing intensity lambda_i(t) using an explicit baseline rate <paramref name="baseMu"/>.</summary>
    public float GetIntensity(int seat, float baseMu)
    {
        if (!IsValidSeat(seat)) return 0f;
        float sum = float.IsFinite(baseMu) ? baseMu : DefaultBaseMu;
        for (int j = 0; j < MaxSeats; j++)
        {
            sum += _exc[seat, j];
        }
        return MathF.Max(0f, sum);
    }

    /// <summary>Returns the exact probability <c>1 - exp(-lambda_i * dt)</c> of firing during <paramref name="dtSec"/>.</summary>
    public float GetStepFireProbability(int seat, float dtSec)
    {
        if (!IsValidSeat(seat) || !float.IsFinite(dtSec) || dtSec <= 0f) return 0f;
        float lam = GetIntensity(seat);
        return 1.0f - MathF.Exp(-lam * dtSec);
    }

    /// <summary>
    /// Converts instantaneous Hawkes firing intensity into a smooth step-0 <c>[SILENT]</c> logit offset
    /// for <c>SpireGptVoice</c> (negative = eager to speak in burst; positive = quiet/refractory).
    /// </summary>
    public float ComputeSilentLogitOffset(int seat, float targetRate = DefaultTargetRate) =>
        ComputeSilentLogitOffset(seat, GetBaseRate(seat), targetRate);

    /// <summary>
    /// Converts instantaneous Hawkes firing intensity into a smooth step-0 <c>[SILENT]</c> logit offset
    /// using an explicit baseline <paramref name="baseMu"/>.
    /// </summary>
    public float ComputeSilentLogitOffset(int seat, float baseMu, float targetRate = DefaultTargetRate)
    {
        float refRate = MathF.Max(1e-4f, float.IsFinite(targetRate) ? targetRate : DefaultTargetRate);
        float lam = MathF.Max(1e-4f, GetIntensity(seat, baseMu));
        return Math.Clamp(-1.4f * MathF.Log(lam / refRate), -6.0f, +4.5f);
    }

    /// <summary>
    /// Computes the Perron-Frobenius spectral radius rho(M) of the nonnegative cross-excitation
    /// branching matrix M[i,j] = max(0, W[i,j]) / beta[i,j] via allocation-free power iteration.
    /// Stability requires rho(M) &lt; 1.0.
    /// </summary>
    public float ComputeSpectralRadius()
    {
        Span<float> v = stackalloc float[MaxSeats];
        Span<float> next = stackalloc float[MaxSeats];
        for (int i = 0; i < MaxSeats; i++) v[i] = 0.5f;

        float rho = 0f;
        for (int iter = 0; iter < 24; iter++)
        {
            float normSq = 0f;
            for (int i = 0; i < MaxSeats; i++)
            {
                float acc = 0f;
                for (int j = 0; j < MaxSeats; j++)
                {
                    float w = _weights[i, j];
                    if (w > 0f)
                    {
                        acc += (w / _beta[i, j]) * v[j];
                    }
                }
                next[i] = acc;
                normSq += acc * acc;
            }
            if (normSq <= 1e-18f) return 0f;
            float norm = MathF.Sqrt(normSq);
            rho = norm;
            float inv = 1.0f / norm;
            for (int i = 0; i < MaxSeats; i++) v[i] = next[i] * inv;
        }
        return rho;
    }

    /// <summary>Scales positive cross-excitation weights uniformly if spectral radius exceeds <paramref name="maxSpectralRadius"/>.</summary>
    public void EnforceStability(float maxSpectralRadius = MaxSafeSpectralRadius)
    {
        float cap = Math.Clamp(maxSpectralRadius, 0.10f, 0.95f);
        float rho = ComputeSpectralRadius();
        if (rho <= cap || rho <= 1e-6f) return;

        float scale = cap / rho;
        for (int i = 0; i < MaxSeats; i++)
        {
            for (int j = 0; j < MaxSeats; j++)
            {
                if (i != j && _weights[i, j] > 0f)
                {
                    _weights[i, j] *= scale;
                }
            }
        }
    }

    /// <summary>
    /// Computes the Goh-Barabasi (2008) Burstiness Index <c>B = (sigma - mu) / (sigma + mu)</c> in <c>[-1, +1]</c>
    /// over a sequence of positive inter-event intervals (IEIs).
    /// Metronome = -1, memoryless Poisson = 0, bursty human social timing in [0.22, 0.65].
    /// </summary>
    public static double ComputeBurstinessIndex(ReadOnlySpan<float> interEventIntervals)
    {
        int n = interEventIntervals.Length;
        if (n < 2) return 0.0;

        double sum = 0.0;
        for (int i = 0; i < n; i++) sum += interEventIntervals[i];
        double mean = sum / n;
        if (mean <= 1e-12) return 0.0;

        double varSum = 0.0;
        for (int i = 0; i < n; i++)
        {
            double d = interEventIntervals[i] - mean;
            varSum += d * d;
        }
        double std = Math.Sqrt(varSum / n);
        double denom = std + mean;
        return denom <= 1e-12 ? 0.0 : (std - mean) / denom;
    }

    private static bool IsValidSeat(int seat) => seat >= 0 && seat < MaxSeats;
}
