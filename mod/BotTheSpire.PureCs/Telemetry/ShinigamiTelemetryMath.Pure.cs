using System;

namespace BotTheSpire.PureCs.Telemetry;

/// <summary>
/// Shape of a 51-bin HL-Gauss value distribution as read by Shinigami Eyes:
/// <list type="bullet">
/// <item><see cref="SharpLock"/>: one narrow, confident mode.</item>
/// <item><see cref="Leaning"/>: one mode with moderate spread.</item>
/// <item><see cref="KnifeEdge"/>: two well-separated modes (the turn could swing either way).</item>
/// <item><see cref="Fog"/>: near-uniform mass (the critic has no clear read).</item>
/// </list>
/// </summary>
public enum ValueRegime : byte
{
    Empty = 0,
    SharpLock = 1,
    Leaning = 2,
    KnifeEdge = 3,
    Fog = 4,
}

/// <summary>Summary statistics of a discrete value distribution over bin centers.</summary>
public readonly struct HlGaussSummary
{
    public int Bins { get; init; }
    public float Mean { get; init; }
    public float StdDev { get; init; }
    public int PeakIndex { get; init; }
    public float PeakProb { get; init; }
    /// <summary>Peak probability divided by the uniform probability 1/N (1 = flat, N = delta).</summary>
    public float PeakSharpness { get; init; }
    public float EntropyBits { get; init; }
    /// <summary>Entropy divided by log2(N), in [0, 1].</summary>
    public float NormalizedEntropy { get; init; }
    public int SecondPeakIndex { get; init; }
    public float SecondPeakProb { get; init; }
    /// <summary>Sarle's bimodality coefficient (skew^2 + 1) / kurtosis; values above ~0.555 suggest bimodality.</summary>
    public float BimodalityCoefficient { get; init; }
    public ValueRegime Regime { get; init; }

    public static readonly HlGaussSummary Empty = new HlGaussSummary
    {
        Bins = 0,
        Mean = float.NaN,
        StdDev = float.NaN,
        PeakIndex = -1,
        SecondPeakIndex = -1,
        Regime = ValueRegime.Empty,
    };
}

/// <summary>
/// Pure-C# (zero Godot) telemetry math for Shinigami Eyes: Shannon entropy, HL-Gauss summaries,
/// attention-row statistics and NaN/empty-safe top-K normalization. Every helper accepts NaN,
/// negative, empty and all-zero inputs and never throws.
/// </summary>
public static class ShinigamiTelemetryMath
{
    public const float DefaultValueLow = -0.5f;
    public const float DefaultValueHigh = 2.5f;
    public const int DefaultValueBins = 51;

    private const float InvLn2 = 1.4426950408889634f;

    /// <summary>A probability mass is usable if it is finite and strictly positive.</summary>
    public static float SanitizeMass(float p) => float.IsFinite(p) && p > 0f ? p : 0f;

    public static float Clamp01(float v) => float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : 0f;

    /// <summary>
    /// Shannon entropy in bits of a (possibly unnormalized) distribution. NaN, infinite and
    /// non-positive entries count as zero mass, and the rest is renormalized. Returns 0 for
    /// empty or all-zero input.
    /// </summary>
    public static float ShannonEntropyBits(ReadOnlySpan<float> p)
    {
        double sum = 0;
        for (int i = 0; i < p.Length; i++) sum += SanitizeMass(p[i]);
        if (!(sum > 0)) return 0f;
        double inv = 1.0 / sum;
        double h = 0;
        for (int i = 0; i < p.Length; i++)
        {
            float m = SanitizeMass(p[i]);
            if (m <= 0f) continue;
            double q = m * inv;
            h -= q * Math.Log(q);
        }
        float bits = (float)(h * InvLn2);
        return bits > 0f && float.IsFinite(bits) ? bits : 0f;
    }

    /// <summary>
    /// Entropy normalized by log2 of the number of finite support entries (masked entries such as
    /// illegal actions that are exactly 0 or non-finite are excluded from N). Result in [0, 1].
    /// </summary>
    public static float NormalizedEntropy(ReadOnlySpan<float> p)
    {
        int n = 0;
        for (int i = 0; i < p.Length; i++) if (SanitizeMass(p[i]) > 0f) n++;
        if (n <= 1) return 0f;
        float h = ShannonEntropyBits(p);
        return Clamp01(h / MathF.Log2(n));
    }

    /// <summary>Information content −log2 p in bits (p clamped to [1e-9, 1]). NaN input yields NaN.</summary>
    public static float SurprisalBits(float p)
    {
        if (float.IsNaN(p)) return float.NaN;
        float q = Math.Clamp(p, 1e-9f, 1f);
        return -MathF.Log2(q);
    }

    /// <summary>Default HL-Gauss bin centers: N evenly spaced points on [low, high].</summary>
    public static float[] LinearCenters(int bins, float low = DefaultValueLow, float high = DefaultValueHigh)
    {
        if (bins <= 0) return Array.Empty<float>();
        var c = new float[bins];
        if (bins == 1)
        {
            c[0] = 0.5f * (low + high);
            return c;
        }
        float step = (high - low) / (bins - 1);
        for (int i = 0; i < bins; i++) c[i] = low + step * i;
        return c;
    }

    /// <summary>
    /// Summarizes a discrete value distribution. <paramref name="centers"/> may be empty (or length-mismatched),
    /// in which case evenly spaced centers on [-0.5, 2.5] are used.
    /// </summary>
    public static HlGaussSummary SummarizeHlGauss(ReadOnlySpan<float> probs, ReadOnlySpan<float> centers)
    {
        int n = probs.Length;
        if (n == 0) return HlGaussSummary.Empty;

        double sum = 0;
        for (int i = 0; i < n; i++) sum += SanitizeMass(probs[i]);
        if (!(sum > 0)) return HlGaussSummary.Empty with { Bins = n };

        ReadOnlySpan<float> c = centers.Length == n ? centers : (ReadOnlySpan<float>)LinearCenters(n);

        double inv = 1.0 / sum;
        double mean = 0;
        int peak = 0;
        double peakP = -1;
        for (int i = 0; i < n; i++)
        {
            double q = SanitizeMass(probs[i]) * inv;
            float ci = float.IsFinite(c[i]) ? c[i] : 0f;
            mean += q * ci;
            if (q > peakP)
            {
                peakP = q;
                peak = i;
            }
        }

        double m2 = 0, m3 = 0, m4 = 0;
        for (int i = 0; i < n; i++)
        {
            double q = SanitizeMass(probs[i]) * inv;
            float ci = float.IsFinite(c[i]) ? c[i] : 0f;
            double d = ci - mean;
            double d2 = d * d;
            m2 += q * d2;
            m3 += q * d2 * d;
            m4 += q * d2 * d2;
        }
        double std = Math.Sqrt(Math.Max(0, m2));
        double bc = 0;
        if (m2 > 1e-12)
        {
            double skew = m3 / Math.Pow(m2, 1.5);
            double kurt = m4 / (m2 * m2);
            bc = kurt > 1e-9 ? (skew * skew + 1.0) / kurt : 0;
        }

        // Secondary mode: the strongest local maximum separated from the main peak by a real valley.
        int second = -1;
        double secondP = 0;
        for (int i = 0; i < n; i++)
        {
            if (Math.Abs(i - peak) < 3) continue;
            double q = SanitizeMass(probs[i]) * inv;
            if (q <= 0) continue;
            double left = i > 0 ? SanitizeMass(probs[i - 1]) * inv : -1;
            double right = i < n - 1 ? SanitizeMass(probs[i + 1]) * inv : -1;
            if (q < left || q < right) continue;

            int lo = Math.Min(i, peak), hi = Math.Max(i, peak);
            double valley = double.MaxValue;
            for (int j = lo + 1; j < hi; j++) valley = Math.Min(valley, SanitizeMass(probs[j]) * inv);
            if (valley > 0.6 * q) continue;
            if (q > secondP)
            {
                secondP = q;
                second = i;
            }
        }

        float entBits = ShannonEntropyBits(probs);
        float normEnt = n > 1 ? Clamp01(entBits / MathF.Log2(n)) : 0f;
        float sharp = (float)(peakP * n);

        ValueRegime regime;
        if (second >= 0 && secondP >= 0.35 * peakP)
            regime = ValueRegime.KnifeEdge;
        else if (normEnt >= 0.88f)
            regime = ValueRegime.Fog;
        else if (normEnt <= 0.55f)
            regime = ValueRegime.SharpLock;
        else
            regime = ValueRegime.Leaning;

        return new HlGaussSummary
        {
            Bins = n,
            Mean = (float)mean,
            StdDev = (float)std,
            PeakIndex = peak,
            PeakProb = (float)peakP,
            PeakSharpness = float.IsFinite(sharp) ? sharp : 0f,
            EntropyBits = entBits,
            NormalizedEntropy = normEnt,
            SecondPeakIndex = second,
            SecondPeakProb = (float)secondP,
            BimodalityCoefficient = float.IsFinite((float)bc) ? (float)bc : 0f,
            Regime = regime,
        };
    }

    public static string FormatRegime(ValueRegime r) => r switch
    {
        ValueRegime.SharpLock => "SHARP LOCK",
        ValueRegime.Leaning => "LEANING",
        ValueRegime.KnifeEdge => "KNIFE-EDGE",
        ValueRegime.Fog => "FOG",
        _ => "NO SIGNAL",
    };

    /// <summary>
    /// Entropy (bits) and max weight of one attention row restricted to the first <paramref name="validKeys"/>
    /// keys. Non-finite rows (e.g. fully masked queries) return false.
    /// </summary>
    public static bool AttentionRowStats(ReadOnlySpan<float> row, int validKeys, out float entropyBits, out float maxWeight)
    {
        entropyBits = 0f;
        maxWeight = 0f;
        int n = Math.Min(Math.Max(0, validKeys), row.Length);
        if (n == 0) return false;
        float sum = 0f, mx = 0f;
        for (int i = 0; i < n; i++)
        {
            float v = row[i];
            if (float.IsNaN(v)) return false;
            if (v > 0f && float.IsFinite(v))
            {
                sum += v;
                if (v > mx) mx = v;
            }
        }
        if (!(sum > 0f)) return false;
        float inv = 1f / sum;
        float h = 0f;
        for (int i = 0; i < n; i++)
        {
            float v = row[i];
            if (!(v > 1e-12f) || !float.IsFinite(v)) continue;
            float q = v * inv;
            h -= q * MathF.Log(q);
        }
        entropyBits = Math.Max(0f, h * InvLn2);
        maxWeight = Clamp01(mx * inv);
        return true;
    }

    /// <summary>
    /// Focus score in [0, 1] from a mean attention entropy over <paramref name="validKeys"/> keys:
    /// 1 = all mass on one key, 0 = uniform.
    /// </summary>
    public static float FocusFromEntropy(float entropyBits, int validKeys)
    {
        if (validKeys <= 1 || !float.IsFinite(entropyBits)) return 0f;
        return Clamp01(1f - entropyBits / MathF.Log2(validKeys));
    }

    /// <summary>Mean per-row L2 norm of the first <paramref name="validRows"/> rows of a row-major [rows, dim] buffer.</summary>
    public static float MeanRowL2(ReadOnlySpan<float> data, int dim, int validRows)
    {
        if (dim <= 0 || validRows <= 0) return 0f;
        int rows = Math.Min(validRows, data.Length / dim);
        if (rows <= 0) return 0f;
        double acc = 0;
        int counted = 0;
        for (int r = 0; r < rows; r++)
        {
            ReadOnlySpan<float> v = data.Slice(r * dim, dim);
            double ss = 0;
            for (int k = 0; k < dim; k++)
            {
                float x = v[k];
                if (float.IsFinite(x)) ss += (double)x * x;
            }
            acc += Math.Sqrt(ss);
            counted++;
        }
        return counted > 0 ? (float)(acc / counted) : 0f;
    }

    /// <summary>
    /// Selects the top-K eligible weights (descending), renormalized to sum to 1 over the eligible set,
    /// with NaN/negative entries treated as 0 and every output clamped to [0, 1]. Returns how many entries
    /// were written (0 for empty, all-ineligible or all-zero input). Ties keep the lower index first.
    /// </summary>
    public static int TopKNormalized(
        ReadOnlySpan<float> weights,
        ReadOnlySpan<bool> eligible,
        int k,
        Span<int> outIndex,
        Span<float> outWeight)
    {
        int cap = Math.Min(Math.Min(k, outIndex.Length), outWeight.Length);
        if (cap <= 0 || weights.Length == 0) return 0;
        bool useMask = eligible.Length > 0;

        double total = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            if (useMask && (i >= eligible.Length || !eligible[i])) continue;
            total += SanitizeMass(weights[i]);
        }
        if (!(total > 0)) return 0;

        int count = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            if (useMask && (i >= eligible.Length || !eligible[i])) continue;
            float w = SanitizeMass(weights[i]);
            if (w <= 0f) continue;
            if (count < cap)
            {
                int pos = count++;
                while (pos > 0 && outWeight[pos - 1] < w)
                {
                    outWeight[pos] = outWeight[pos - 1];
                    outIndex[pos] = outIndex[pos - 1];
                    pos--;
                }
                outWeight[pos] = w;
                outIndex[pos] = i;
            }
            else if (w > outWeight[cap - 1])
            {
                int pos = cap - 1;
                while (pos > 0 && outWeight[pos - 1] < w)
                {
                    outWeight[pos] = outWeight[pos - 1];
                    outIndex[pos] = outIndex[pos - 1];
                    pos--;
                }
                outWeight[pos] = w;
                outIndex[pos] = i;
            }
        }

        float inv = (float)(1.0 / total);
        for (int i = 0; i < count; i++) outWeight[i] = Clamp01(outWeight[i] * inv);
        return count;
    }

    /// <summary>Maps x in [lo, hi] to [0, 1] (NaN-safe; degenerate ranges map to 0).</summary>
    public static float Normalize(float x, float lo, float hi)
    {
        if (!float.IsFinite(x) || !float.IsFinite(lo) || !float.IsFinite(hi) || hi - lo <= 1e-12f) return 0f;
        return Clamp01((x - lo) / (hi - lo));
    }

    // =====================================================================
    //  Neon cyber HUD: center-top neural flow strip geometry
    // =====================================================================

    /// <summary>Reference (1×) width of the center-top neural flow strip.</summary>
    public const float StripBaseWidth = 540f;
    /// <summary>Reference (1×) height of the center-top neural flow strip.</summary>
    public const float StripBaseHeight = 108f;
    /// <summary>Hard cap: the strip never grows taller than this (× scale).</summary>
    public const float StripMaxHeight = 125f;
    /// <summary>Fallback top line (× scale) when STS2's top bar could not be measured.</summary>
    public const float StripFallbackTop = 92f;
    /// <summary>Gap (× scale) kept below the top bar / relic strip and beside the Tabbed Control Deck.</summary>
    public const float StripGap = 8f;
    /// <summary>Narrowest the strip will shrink to (× scale) to stay clear of the deck before it gives up and recenters.</summary>
    public const float StripMinWidth = 380f;

    /// <summary>
    /// Bounds of the 👁 center-top neural flow strip: horizontally centered, just below STS2's top bar and relic strip
    /// (<c>y = max(topBar + 8, relics + 8)</c>), compact (<c>108·s</c> tall, never above <see cref="StripMaxHeight"/>·s) and
    /// shifted / narrowed so it never slides under the upper-right Tabbed Control Deck. Pure; NaN / ≤ 0 inputs mean
    /// "unknown / absent" and fall back to sane defaults.
    /// </summary>
    /// <param name="vpW">Viewport width.</param>
    /// <param name="vpH">Viewport height.</param>
    /// <param name="scale">UI scale (1 = 1080p reference).</param>
    /// <param name="safeTopY">Bottom of STS2's top bar (NaN / ≤ 0 = unknown).</param>
    /// <param name="relicsBottomY">Bottom of the relic strip under the top bar (NaN / ≤ 0 = none).</param>
    /// <param name="deckX">Left edge of the Tabbed Control Deck (NaN / ≤ 0 = hidden).</param>
    /// <param name="deckY">Top edge of the deck.</param>
    /// <param name="deckBottomY">Bottom edge of the deck (the deck only matters if it overlaps the strip's band).</param>
    public static ShinigamiStripBounds ComputeCenterStripBounds(
        float vpW,
        float vpH,
        float scale,
        float safeTopY = float.NaN,
        float relicsBottomY = float.NaN,
        float deckX = float.NaN,
        float deckY = float.NaN,
        float deckBottomY = float.NaN)
    {
        float w0 = float.IsFinite(vpW) && vpW > 320f ? vpW : 1920f;
        float h0 = float.IsFinite(vpH) && vpH > 240f ? vpH : 1080f;
        float s = float.IsFinite(scale) && scale > 0f ? Math.Clamp(scale, 0.5f, 3f) : 1f;
        float gap = StripGap * s;
        float margin = 12f * s;

        float w = MathF.Min(StripBaseWidth * s, w0 - 2f * margin);
        float h = MathF.Min(StripBaseHeight * s, StripMaxHeight * s);

        float y = StripFallbackTop * s;
        if (float.IsFinite(safeTopY) && safeTopY > 0f) y = safeTopY + gap;
        if (float.IsFinite(relicsBottomY) && relicsBottomY > 0f) y = MathF.Max(y, relicsBottomY + gap);
        y = MathF.Min(y, h0 * 0.42f); // degenerate probes: never drop into the combat stage

        float x = (w0 - w) * 0.5f;
        bool deckVisible = float.IsFinite(deckX) && deckX > 0f && deckX < w0;
        bool deckOverlapsBand = deckVisible
            && (!float.IsFinite(deckY) || deckY < y + h)
            && (!float.IsFinite(deckBottomY) || deckBottomY <= 0f || deckBottomY > y);
        bool shifted = false;
        if (deckOverlapsBand && x + w > deckX - gap)
        {
            float right = deckX - gap;
            float minW = MathF.Min(StripMinWidth * s, w);
            if (right - margin >= minW)
            {
                w = MathF.Min(w, right - margin);
                x = MathF.Max(margin, right - w);
                shifted = true;
            }
        }
        x = Math.Clamp(x, 0f, MathF.Max(0f, w0 - w));
        return new ShinigamiStripBounds
        {
            X = MathF.Round(x),
            Y = MathF.Round(y),
            W = MathF.Round(w),
            H = MathF.Round(h),
            Scale = s,
            ShiftedForDeck = shifted,
        };
    }

    // =====================================================================
    //  Neon cyber HUD: forward-pass activation wave
    // =====================================================================

    /// <summary>Width (in layers) of the white-hot wavefront.</summary>
    public const float WaveSigmaLayers = 0.35f;

    /// <summary>Resting glow of a layer column from its normalized residual norm, in [0.22, 0.70].</summary>
    public static float LayerRestGlow(float norm01) => 0.22f + 0.48f * Clamp01(norm01);

    /// <summary>
    /// Fractional layer index of the forward-pass wavefront: phase 0 sits one layer before <c>L0</c> (the IN node),
    /// phase 1 one layer past the last layer (the OUT node).
    /// </summary>
    public static float WaveFrontPosition(int layerCount, float wavePhase01)
    {
        if (layerCount <= 0) return -1f;
        return Clamp01(wavePhase01) * (layerCount + 1) - 1f;
    }

    /// <summary>
    /// Glow in [0, 1] of layer <paramref name="layerIdx"/> while a forward-pass signal wave sweeps <c>L0 → L(n-1)</c>:
    /// the layer at the wavefront peaks white-hot at exactly 1, layers behind it keep a short decaying afterglow, layers
    /// ahead rest at <see cref="LayerRestGlow"/> of their residual norm. NaN / out-of-range inputs never throw.
    /// </summary>
    public static float ComputeLayerWaveGlow(int layerIdx, int layerCount, float wavePhase01, float norm01)
    {
        if (layerCount <= 0 || layerIdx < 0 || layerIdx >= layerCount) return 0f;
        float rest = LayerRestGlow(norm01);
        if (!float.IsFinite(wavePhase01)) return rest;
        float d = layerIdx - WaveFrontPosition(layerCount, wavePhase01);
        float wave = MathF.Exp(-(d * d) / (2f * WaveSigmaLayers * WaveSigmaLayers));
        if (d < 0f) wave = MathF.Max(wave, 0.28f * MathF.Exp(d * 0.8f)); // afterglow behind the front
        return Clamp01(rest + (1f - rest) * wave);
    }

    // =====================================================================
    //  Neon cyber HUD: α attention tags (never a '%' — that is the Tutor's language)
    // =====================================================================

    public const int CyberHeatSegments = 4;
    public const char CyberHeatOn = '▮';
    public const char CyberHeatOff = '▯';

    /// <summary>Lit heat segments (0–4) for attention weight <paramref name="weight"/>; perceptual √ scaling, monotonic.</summary>
    public static int CyberHeatBlocks(float weight)
    {
        if (!float.IsFinite(weight) || weight <= 0f) return 0;
        float q = MathF.Sqrt(Clamp01(weight));
        return Math.Clamp((int)MathF.Ceiling(q * CyberHeatSegments - 1e-4f), 0, CyberHeatSegments);
    }

    /// <summary>Attention weight as a bare decimal (<c>.28</c>, <c>.00</c>, <c>1.0</c>; NaN → <c>.--</c>). Never contains '%'.</summary>
    public static string FormatAlpha(float weight)
    {
        if (!float.IsFinite(weight)) return ".--";
        int hundredths = (int)MathF.Round(Clamp01(weight) * 100f);
        if (hundredths >= 100) return "1.0";
        return "." + hundredths.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Segmented neon heat bar + α tag for an attended entity, e.g. <c>▮▮▮▯ α.28</c>. Never contains '%'.</summary>
    public static string FormatCyberAttnTag(float weight)
    {
        int n = CyberHeatBlocks(weight);
        return string.Create(CyberHeatSegments, n, static (span, lit) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = i < lit ? CyberHeatOn : CyberHeatOff;
        }) + " α" + FormatAlpha(weight);
    }

    // =====================================================================
    //  Neon cyber HUD: glass-box seat probe cadence
    // =====================================================================

    /// <summary>
    /// Whether the overlay should fire its own local-seat glass-box probe for the current board: the board changed at
    /// <paramref name="boardChangedAtMs"/>, nothing (Tutor pre-warm, live decision, Tutor-OFF probe) has published a read
    /// for the local seat since then (<paramref name="lastLocalReadAtMs"/>), the board has been stable for
    /// <paramref name="graceMs"/> (so whoever normally evaluates it gets first go) and no probe is already in flight.
    /// </summary>
    public static bool ShouldFireSeatProbe(long boardChangedAtMs, long nowMs, long lastLocalReadAtMs, long graceMs, bool inflight)
    {
        if (inflight || boardChangedAtMs <= 0) return false;
        if (lastLocalReadAtMs >= boardChangedAtMs) return false;
        return nowMs - boardChangedAtMs >= Math.Max(0, graceMs);
    }

    /// <summary>Frame-rate independent exponential smoothing factor for a lerp toward a target at <paramref name="ratePerSec"/>.</summary>
    public static float SmoothingAlpha(float dtSec, float ratePerSec)
    {
        if (!float.IsFinite(dtSec) || dtSec <= 0f || !float.IsFinite(ratePerSec) || ratePerSec <= 0f) return 0f;
        return Clamp01(1f - MathF.Exp(-ratePerSec * MathF.Min(dtSec, 0.5f)));
    }
}

/// <summary>Screen bounds of the 👁 center-top neural flow strip (viewport pixels).</summary>
public readonly struct ShinigamiStripBounds
{
    public float X { get; init; }
    public float Y { get; init; }
    public float W { get; init; }
    public float H { get; init; }
    public float Scale { get; init; }
    /// <summary>True when the strip was shifted left / narrowed to stay clear of the Tabbed Control Deck.</summary>
    public bool ShiftedForDeck { get; init; }
    public float Right => X + W;
    public float Bottom => Y + H;
    public float CenterX => X + W * 0.5f;
}
