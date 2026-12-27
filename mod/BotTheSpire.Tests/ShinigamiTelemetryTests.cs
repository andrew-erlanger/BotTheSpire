using System.Text;
using BotTheSpire.PureCs.Runtime;
using BotTheSpire.PureCs.Telemetry;
using BotTheSpire.Telemetry;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// 👁 Shinigami Eyes: pure telemetry math, snapshot assembly, the telemetry hub, and MiniOnnxRunner
/// telemetry-OFF vs telemetry-ON bit-for-bit invariance on a synthetic 2-layer x 2-head Transformer .btsm.
/// </summary>
public sealed class ShinigamiTelemetryTests
{
    private const float Eps = 1e-4f;

    // =====================================================================
    //  Shannon entropy / surprisal
    // =====================================================================

    [Fact]
    public void Entropy_UniformPeakedEmptyAndNaN()
    {
        Assert.Equal(3f, ShinigamiTelemetryMath.ShannonEntropyBits(Enumerable.Repeat(0.125f, 8).ToArray()), 4);
        Assert.Equal(0f, ShinigamiTelemetryMath.ShannonEntropyBits(new[] { 1f, 0f, 0f }), 6);
        Assert.Equal(0f, ShinigamiTelemetryMath.ShannonEntropyBits(Array.Empty<float>()));
        Assert.Equal(0f, ShinigamiTelemetryMath.ShannonEntropyBits(new[] { 0f, 0f, 0f }));
        // NaN, +Inf and negative entries are dropped; the rest renormalizes
        Assert.Equal(1f, ShinigamiTelemetryMath.ShannonEntropyBits(new[] { float.NaN, 0.5f, 0.5f, -3f, float.PositiveInfinity }), 4);
        // Unnormalized input renormalizes
        Assert.Equal(1f, ShinigamiTelemetryMath.ShannonEntropyBits(new[] { 2f, 2f }), 4);
    }

    [Fact]
    public void NormalizedEntropy_ExcludesMaskedActions()
    {
        Assert.Equal(1f, ShinigamiTelemetryMath.NormalizedEntropy(new[] { 0.25f, 0.25f, 0.25f, 0.25f }), 4);
        Assert.Equal(1f, ShinigamiTelemetryMath.NormalizedEntropy(new[] { 0.5f, 0.5f, 0f, 0f }), 4);
        Assert.Equal(0f, ShinigamiTelemetryMath.NormalizedEntropy(new[] { 1f }));
        Assert.Equal(0f, ShinigamiTelemetryMath.NormalizedEntropy(Array.Empty<float>()));
        float mid = ShinigamiTelemetryMath.NormalizedEntropy(new[] { 0.9f, 0.05f, 0.05f });
        Assert.InRange(mid, 0.05f, 0.6f);
    }

    [Fact]
    public void Surprisal_BitsAndEdgeCases()
    {
        Assert.Equal(1f, ShinigamiTelemetryMath.SurprisalBits(0.5f), 5);
        Assert.Equal(0f, ShinigamiTelemetryMath.SurprisalBits(1f), 5);
        Assert.Equal(0f, ShinigamiTelemetryMath.SurprisalBits(7f), 5); // clamped to p = 1
        Assert.InRange(ShinigamiTelemetryMath.SurprisalBits(0f), 29.8f, 30f); // clamped to 1e-9
        Assert.True(float.IsNaN(ShinigamiTelemetryMath.SurprisalBits(float.NaN)));
    }

    // =====================================================================
    //  HL-Gauss summaries & regime classification
    // =====================================================================

    private static float[] Gaussian(int n, float mu, float sigma, float mass = 1f)
    {
        var p = new float[n];
        for (int i = 0; i < n; i++) p[i] = mass * MathF.Exp(-0.5f * (i - mu) * (i - mu) / (sigma * sigma));
        return p;
    }

    private static float[] Normalize(float[] p)
    {
        float s = p.Sum();
        return p.Select(v => v / s).ToArray();
    }

    [Fact]
    public void HlGauss_PeakedIsSharpLockWithCorrectMean()
    {
        float[] centers = ShinigamiTelemetryMath.LinearCenters(51);
        float[] p = Normalize(Gaussian(51, 40f, 1.0f));
        HlGaussSummary s = ShinigamiTelemetryMath.SummarizeHlGauss(p, centers);
        Assert.Equal(ValueRegime.SharpLock, s.Regime);
        Assert.Equal(40, s.PeakIndex);
        Assert.Equal(centers[40], s.Mean, 3);
        Assert.InRange(s.StdDev, 0.05f, 0.07f); // 1 bin = 0.06 value units
        Assert.True(s.PeakSharpness > 10f);
        Assert.Equal(-1, s.SecondPeakIndex);
    }

    [Fact]
    public void HlGauss_UniformIsFog()
    {
        float[] p = Enumerable.Repeat(1f / 51f, 51).ToArray();
        HlGaussSummary s = ShinigamiTelemetryMath.SummarizeHlGauss(p, ShinigamiTelemetryMath.LinearCenters(51));
        Assert.Equal(ValueRegime.Fog, s.Regime);
        Assert.Equal(1f, s.NormalizedEntropy, 3);
        Assert.Equal(1.0f, s.Mean, 3);
        Assert.Equal(1f, s.PeakSharpness, 3);
        // Uniform on [-0.5, 2.5] over 51 points: std = 3 * sqrt((n+1)/(12(n-1)))
        Assert.Equal(3f * MathF.Sqrt(52f / (12f * 50f)), s.StdDev, 3);
    }

    [Fact]
    public void HlGauss_TwoSeparatedModesIsKnifeEdge()
    {
        float[] a = Gaussian(51, 10f, 2f);
        float[] b = Gaussian(51, 40f, 2f, mass: 0.8f);
        float[] p = Normalize(a.Zip(b, (x, y) => x + y).ToArray());
        HlGaussSummary s = ShinigamiTelemetryMath.SummarizeHlGauss(p, ShinigamiTelemetryMath.LinearCenters(51));
        Assert.Equal(ValueRegime.KnifeEdge, s.Regime);
        Assert.Equal(10, s.PeakIndex);
        Assert.Equal(40, s.SecondPeakIndex);
        Assert.True(s.BimodalityCoefficient > 0.555f, $"BC={s.BimodalityCoefficient}");
    }

    [Fact]
    public void HlGauss_ModerateSpreadIsLeaning()
    {
        float[] p = Normalize(Gaussian(51, 25f, 4f));
        HlGaussSummary s = ShinigamiTelemetryMath.SummarizeHlGauss(p, ShinigamiTelemetryMath.LinearCenters(51));
        Assert.Equal(ValueRegime.Leaning, s.Regime);
    }

    [Fact]
    public void HlGauss_EmptyNaNAndMismatchedCenters()
    {
        HlGaussSummary empty = ShinigamiTelemetryMath.SummarizeHlGauss(Array.Empty<float>(), Array.Empty<float>());
        Assert.Equal(ValueRegime.Empty, empty.Regime);
        Assert.True(float.IsNaN(empty.Mean));

        HlGaussSummary allNan = ShinigamiTelemetryMath.SummarizeHlGauss(new[] { float.NaN, float.NaN }, Array.Empty<float>());
        Assert.Equal(ValueRegime.Empty, allNan.Regime);
        Assert.Equal(2, allNan.Bins);

        HlGaussSummary zeros = ShinigamiTelemetryMath.SummarizeHlGauss(new float[51], Array.Empty<float>());
        Assert.Equal(ValueRegime.Empty, zeros.Regime);

        // Wrong-length centers fall back to linspace(-0.5, 2.5, N): one-hot at the middle bin -> mean 1.0
        var oneHot = new float[51];
        oneHot[25] = 1f;
        oneHot[3] = float.NaN;
        HlGaussSummary s = ShinigamiTelemetryMath.SummarizeHlGauss(oneHot, new[] { 1f, 2f });
        Assert.Equal(1.0f, s.Mean, 4);
        Assert.Equal(0f, s.StdDev, 4);
        Assert.Equal(ValueRegime.SharpLock, s.Regime);
    }

    [Fact]
    public void LinearCenters_MatchesHlGaussSupport()
    {
        float[] c = ShinigamiTelemetryMath.LinearCenters(51);
        Assert.Equal(51, c.Length);
        Assert.Equal(-0.5f, c[0], 6);
        Assert.Equal(2.5f, c[50], 5);
        Assert.Equal(0.06f, c[1] - c[0], 5);
        Assert.Empty(ShinigamiTelemetryMath.LinearCenters(0));
        Assert.Equal(1f, ShinigamiTelemetryMath.LinearCenters(1)[0], 6);
    }

    // =====================================================================
    //  Attention-row stats, focus, residual norms
    // =====================================================================

    [Fact]
    public void AttentionRowStats_UniformOneHotNaNAndEmpty()
    {
        Assert.True(ShinigamiTelemetryMath.AttentionRowStats(new[] { 0.25f, 0.25f, 0.25f, 0.25f }, 4, out float hu, out float mu));
        Assert.Equal(2f, hu, 4);
        Assert.Equal(0.25f, mu, 5);

        Assert.True(ShinigamiTelemetryMath.AttentionRowStats(new[] { 0f, 1f, 0f }, 3, out float h1, out float m1));
        Assert.Equal(0f, h1, 5);
        Assert.Equal(1f, m1, 5);

        Assert.False(ShinigamiTelemetryMath.AttentionRowStats(new[] { float.NaN, 0.5f }, 2, out _, out _));
        Assert.False(ShinigamiTelemetryMath.AttentionRowStats(new[] { 0.5f, 0.5f }, 0, out _, out _));
        Assert.False(ShinigamiTelemetryMath.AttentionRowStats(new[] { 0f, 0f }, 2, out _, out _));
        Assert.False(ShinigamiTelemetryMath.AttentionRowStats(ReadOnlySpan<float>.Empty, 5, out _, out _));

        // validKeys restricts the row (padding keys beyond it are ignored and the rest renormalizes)
        Assert.True(ShinigamiTelemetryMath.AttentionRowStats(new[] { 0.3f, 0.3f, 0.4f }, 2, out float h2, out float m2));
        Assert.Equal(1f, h2, 4);
        Assert.Equal(0.5f, m2, 4);
    }

    [Fact]
    public void FocusFromEntropy_Bounds()
    {
        Assert.Equal(1f, ShinigamiTelemetryMath.FocusFromEntropy(0f, 8), 5);
        Assert.Equal(0f, ShinigamiTelemetryMath.FocusFromEntropy(3f, 8), 5);
        Assert.Equal(0.5f, ShinigamiTelemetryMath.FocusFromEntropy(1.5f, 8), 5);
        Assert.Equal(0f, ShinigamiTelemetryMath.FocusFromEntropy(0f, 1));
        Assert.Equal(0f, ShinigamiTelemetryMath.FocusFromEntropy(float.NaN, 8));
    }

    [Fact]
    public void MeanRowL2_ValidRowsDimAndNaN()
    {
        float[] data = { 3f, 4f, 0f, 0f };
        Assert.Equal(2.5f, ShinigamiTelemetryMath.MeanRowL2(data, 2, 2), 5);
        Assert.Equal(5f, ShinigamiTelemetryMath.MeanRowL2(data, 2, 1), 5);
        Assert.Equal(2.5f, ShinigamiTelemetryMath.MeanRowL2(data, 2, 99), 5);
        Assert.Equal(0f, ShinigamiTelemetryMath.MeanRowL2(data, 0, 2));
        Assert.Equal(0f, ShinigamiTelemetryMath.MeanRowL2(Array.Empty<float>(), 4, 2));
        Assert.Equal(4f, ShinigamiTelemetryMath.MeanRowL2(new[] { float.NaN, 4f }, 2, 1), 5);
    }

    // =====================================================================
    //  Top-K normalization & entity ranking
    // =====================================================================

    [Fact]
    public void TopKNormalized_OrdersRenormalizesAndClamps()
    {
        Span<int> idx = stackalloc int[4];
        Span<float> w = stackalloc float[4];

        int n = ShinigamiTelemetryMath.TopKNormalized(new[] { 0.1f, 0.5f, float.NaN, 0.4f }, ReadOnlySpan<bool>.Empty, 2, idx, w);
        Assert.Equal(2, n);
        Assert.Equal(1, idx[0]);
        Assert.Equal(3, idx[1]);
        Assert.Equal(0.5f, w[0], 5);
        Assert.Equal(0.4f, w[1], 5);

        // Eligibility mask removes index 1 and renormalizes over {0, 3}
        n = ShinigamiTelemetryMath.TopKNormalized(new[] { 0.1f, 0.5f, 0f, 0.4f }, new[] { true, false, true, true }, 4, idx, w);
        Assert.Equal(2, n);
        Assert.Equal(3, idx[0]);
        Assert.Equal(0, idx[1]);
        Assert.Equal(0.8f, w[0], 5);
        Assert.Equal(0.2f, w[1], 5);

        // Ties keep the lower index first
        n = ShinigamiTelemetryMath.TopKNormalized(new[] { 0.5f, 0.5f }, ReadOnlySpan<bool>.Empty, 2, idx, w);
        Assert.Equal(2, n);
        Assert.Equal(0, idx[0]);
        Assert.Equal(1, idx[1]);

        // Overflowing weights stay clamped in [0, 1]
        n = ShinigamiTelemetryMath.TopKNormalized(new[] { 1e30f, 1e30f }, ReadOnlySpan<bool>.Empty, 1, idx, w);
        Assert.Equal(1, n);
        Assert.InRange(w[0], 0f, 1f);
    }

    [Fact]
    public void TopKNormalized_EmptyZeroNaNAndZeroK()
    {
        Span<int> idx = stackalloc int[3];
        Span<float> w = stackalloc float[3];
        Assert.Equal(0, ShinigamiTelemetryMath.TopKNormalized(Array.Empty<float>(), ReadOnlySpan<bool>.Empty, 3, idx, w));
        Assert.Equal(0, ShinigamiTelemetryMath.TopKNormalized(new[] { 0f, 0f }, ReadOnlySpan<bool>.Empty, 3, idx, w));
        Assert.Equal(0, ShinigamiTelemetryMath.TopKNormalized(new[] { float.NaN, -1f }, ReadOnlySpan<bool>.Empty, 3, idx, w));
        Assert.Equal(0, ShinigamiTelemetryMath.TopKNormalized(new[] { 0.3f }, ReadOnlySpan<bool>.Empty, 0, idx, w));
        Assert.Equal(0, ShinigamiTelemetryMath.TopKNormalized(new[] { 0.3f }, new[] { false }, 3, idx, w));
        // Mask shorter than weights: trailing entries are ineligible
        Assert.Equal(1, ShinigamiTelemetryMath.TopKNormalized(new[] { 0.3f, 0.7f }, new[] { true }, 3, idx, w));
        Assert.Equal(0, idx[0]);
        Assert.Equal(1f, w[0], 5);
    }

    [Fact]
    public void RankEntities_ExcludesGlobalAndRenormalizesOverScreenEntities()
    {
        TokenSlot[] tokens =
        {
            new TokenSlot { Kind = EntityTokenKind.Global, Table = -1 },
            new TokenSlot { Kind = EntityTokenKind.Decision, Table = -1 },
            new TokenSlot { Kind = EntityTokenKind.HandCard, Table = 1, Row = 0, Seat = 0, Zone = 1, Pos = 2 },
            new TokenSlot { Kind = EntityTokenKind.Enemy, Table = 3, Row = 4, Seat = -1, Pos = 1 },
            new TokenSlot { Kind = EntityTokenKind.Card, Table = 1, Row = 1, Zone = 2 },
            new TokenSlot { Kind = EntityTokenKind.Relic, Table = 6, Row = 0, Seat = 0, Zone = 1, Pos = 0 },
        };
        float[] attn = { 0.50f, 0.20f, 0.12f, 0.15f, 0.02f, float.NaN };
        AttendedEntity[] e = NeuralTelemetrySnapshot.RankEntities(attn, tokens, 8);
        Assert.Equal(2, e.Length);
        Assert.Equal(EntityTokenKind.Enemy, e[0].Slot.Kind);
        Assert.Equal(3, e[0].Token);
        Assert.Equal(0.15f / 0.27f, e[0].Weight, 4);
        Assert.Equal(0.15f, e[0].RawWeight, 5);
        Assert.Equal(EntityTokenKind.HandCard, e[1].Slot.Kind);
        Assert.Equal(2, e[1].Slot.Pos);

        Assert.Empty(NeuralTelemetrySnapshot.RankEntities(Array.Empty<float>(), tokens, 8));
        Assert.Empty(NeuralTelemetrySnapshot.RankEntities(attn, Array.Empty<TokenSlot>(), 8));
        Assert.Empty(NeuralTelemetrySnapshot.RankEntities(attn, tokens, 0));
    }

    [Fact]
    public void TokenSlotLayout_KindMappingAndBounds()
    {
        Assert.Equal(EntityTokenKind.HandCard, TokenSlotLayout.CardKind(1));
        Assert.Equal(EntityTokenKind.Card, TokenSlotLayout.CardKind(2));
        Assert.Equal(EntityTokenKind.Enemy, TokenSlotLayout.CreatureKind(3));
        Assert.Equal(EntityTokenKind.PlayerCreature, TokenSlotLayout.CreatureKind(1));
        Assert.Equal(EntityTokenKind.Pet, TokenSlotLayout.CreatureKind(2));
        Assert.Equal(EntityTokenKind.Other, TokenSlotLayout.CreatureKind(9));

        var layout = new TokenSlotLayout();
        layout.Reset(200);
        Assert.Equal(200, layout.Count);
        layout.Set(199, new TokenSlot { Kind = EntityTokenKind.Orb });
        layout.Set(200, new TokenSlot { Kind = EntityTokenKind.Enemy }); // out of range: ignored
        layout.Set(-1, new TokenSlot { Kind = EntityTokenKind.Enemy });
        Assert.Equal(EntityTokenKind.Orb, layout.Slots[199].Kind);
        layout.Reset(3);
        Assert.Equal(3, layout.ToArray().Length);
        Assert.All(layout.ToArray(), t => Assert.Equal(EntityTokenKind.Other, t.Kind));
    }

    // =====================================================================
    //  Snapshot assembly
    // =====================================================================

    [Fact]
    public void SnapshotBuild_PolicyStatsTopActionsAndNullTap()
    {
        float[] probs = { 0.7f, 0.2f, 0.1f, 0f };
        int[] acts =
        {
            3, 0, 1, 2, 0, 0, 0,  // PLAY_CARD seat 0 card row 2 -> creature 0
            3, 1, 1, 5, 1, 0, 0,  // PLAY_CARD seat 1 card row 5 -> creature 1
            1, 0, -1, -1, -1, 0, 0, // END_TURN
            1, 1, -1, -1, -1, 0, 0,
        };
        NeuralTelemetrySnapshot s = NeuralTelemetrySnapshot.Build(
            tap: null, layout: null, probs, acts, actionRow: 1, model: "UNIVERSAL-test", character: "SILENT",
            seat: 1, value: 0.8f, pwin: 0.61f, pwinCalibrated: true, auxFloors: float.NaN, auxHp: float.NaN, inferMs: 30.0);

        Assert.False(s.HasAttention);
        Assert.False(s.HasValueDistribution);
        Assert.False(s.HasLifespan);
        Assert.Equal(ValueRegime.Empty, s.ValueSummary.Regime);
        Assert.Equal(3, s.LegalActions);
        Assert.Equal(ShinigamiTelemetryMath.ShannonEntropyBits(probs), s.PolicyEntropyBits, 6);
        Assert.Equal(0.2f, s.ChosenProb, 6);
        Assert.Equal(-MathF.Log2(0.2f), s.SurprisalBits, 4);
        Assert.Equal(3, s.TopActions.Length);
        Assert.Equal(0, s.TopActions[0].Row);
        Assert.Equal(0.7f, s.TopActions[0].Prob, 5);
        Assert.Equal(3, s.TopActions[0].Verb);
        Assert.Equal(2, s.TopActions[0].SrcRow);
        Assert.Equal(1, s.TopActions[1].Seat);
        Assert.Equal(1, s.TopActions[2].Verb);
        Assert.Equal(1, s.Seat);
        Assert.Equal("SILENT", s.Character);
        Assert.Equal(-1, s.ExpertSlot);
        Assert.Equal(0f, s.GetHeadFocus(0, 0));
        Assert.Equal(0f, s.GetHeadEntropyBits(5, 5));
    }

    [Fact]
    public void SnapshotBuild_EmptyEverythingNeverThrows()
    {
        NeuralTelemetrySnapshot s = NeuralTelemetrySnapshot.Build(
            tap: new NeuralTapResult(), layout: new TokenSlotLayout(), ReadOnlySpan<float>.Empty, ReadOnlySpan<int>.Empty,
            actionRow: 7, model: null!, character: null!, seat: -1, value: float.NaN, pwin: float.NaN,
            pwinCalibrated: false, auxFloors: 12.5f, auxHp: float.NaN, inferMs: 0);
        Assert.Equal(0, s.LegalActions);
        Assert.Equal(0f, s.PolicyEntropyBits);
        Assert.True(float.IsNaN(s.ChosenProb));
        Assert.True(float.IsNaN(s.SurprisalBits));
        Assert.Empty(s.TopActions);
        Assert.Empty(s.TopEntities);
        Assert.True(s.HasLifespan);
        Assert.Equal("", s.Model);

        NeuralTelemetrySnapshot s2 = NeuralTelemetrySnapshot.Build(
            null, null, new[] { 1f }, Array.Empty<int>(), 0, "m", "c", 0, 0f, 0.5f, false, float.NaN, float.NaN, 1);
        Assert.True(s2.Sequence > s.Sequence);
        Assert.Equal(-1, s2.TopActions[0].Verb); // no ACTIONS rows: descriptors are -1
    }

    // =====================================================================
    //  Telemetry hub
    // =====================================================================

    [Fact]
    public void Hub_CaptureGatePerSeatSelectionAndClearOnDisable()
    {
        ShinigamiTelemetryHub.CaptureEnabled = false;
        NeuralTelemetrySnapshot Make(int seat) => NeuralTelemetrySnapshot.Build(
            null, null, new[] { 0.5f, 0.5f }, Array.Empty<int>(), 0, "m", "c", seat, 0f, 0.5f, false, float.NaN, float.NaN, 1);

        ShinigamiTelemetryHub.Publish(Make(0));
        Assert.Null(ShinigamiTelemetryHub.Latest); // OFF: publish is a no-op

        try
        {
            ShinigamiTelemetryHub.CaptureEnabled = true;
            NeuralTelemetrySnapshot local = Make(0);
            NeuralTelemetrySnapshot bot = Make(2);
            ShinigamiTelemetryHub.Publish(local);
            ShinigamiTelemetryHub.Publish(bot);
            ShinigamiTelemetryHub.Publish(null);
            Assert.Same(bot, ShinigamiTelemetryHub.Latest);
            Assert.Same(local, ShinigamiTelemetryHub.LatestForSeat(0));
            Assert.Same(bot, ShinigamiTelemetryHub.LatestForSeat(2));
            Assert.Null(ShinigamiTelemetryHub.LatestForSeat(9));

            // Prefers the local seat's own perspective while it is fresh, else the newest decision
            Assert.Same(local, ShinigamiTelemetryHub.SelectForDisplay(0, local.CapturedAtMs + 100, 6000));
            Assert.Same(bot, ShinigamiTelemetryHub.SelectForDisplay(0, local.CapturedAtMs + 60_000, 6000));
            Assert.Same(bot, ShinigamiTelemetryHub.SelectForDisplay(-1, local.CapturedAtMs, 6000));
        }
        finally
        {
            ShinigamiTelemetryHub.CaptureEnabled = false;
        }
        Assert.Null(ShinigamiTelemetryHub.Latest);
        Assert.Null(ShinigamiTelemetryHub.LatestForSeat(2));
    }

    private static readonly AttendedEntity[] OneEnemy =
    {
        new AttendedEntity { Token = 5, Weight = 1f, RawWeight = 0.4f, Slot = new TokenSlot { Kind = EntityTokenKind.Enemy, Seat = -1, Pos = 0 } },
    };

    private static NeuralTelemetrySnapshot GlassAt(int seat, long atMs, long seq) => new NeuralTelemetrySnapshot
    {
        Sequence = seq,
        CapturedAtMs = atMs,
        Seat = seat,
        Source = NeuralTelemetrySnapshot.SourceShadow,
        Model = "IRONCLAD-COOP-exp3-v869",
        NumLayers = 8,
        NumHeads = 8,
        NumTokens = 40,
        ValidTokens = 31,
        HeadFocus = new float[64],
        ValueProbs = new float[51],
        Pwin = 0.55f,
        TopEntities = OneEnemy,
    };

    private static NeuralTelemetrySnapshot PolicyAt(int seat, long atMs, long seq) => new NeuralTelemetrySnapshot
    {
        Sequence = seq,
        CapturedAtMs = atMs,
        Seat = seat,
        Source = NeuralTelemetrySnapshot.SourceOnnx,
        Model = "IRONCLAD-COOP-exp3-v869",
        Pwin = 0.5f,
    };

    [Fact]
    public void Hub_LocalSeatGlassBoxAndAttentionSurviveTeammateAndPolicyOnlyReads()
    {
        ShinigamiTelemetryHub.CaptureEnabled = false;
        try
        {
            ShinigamiTelemetryHub.CaptureEnabled = true;
            NeuralTelemetrySnapshot localGlass = GlassAt(0, 1_000, 1);
            NeuralTelemetrySnapshot mateGlass = GlassAt(2, 1_500, 2);
            NeuralTelemetrySnapshot localPolicy = PolicyAt(0, 1_600, 3);
            NeuralTelemetrySnapshot matePolicy = PolicyAt(3, 1_700, 4);
            ShinigamiTelemetryHub.Publish(localGlass);
            ShinigamiTelemetryHub.Publish(mateGlass);
            ShinigamiTelemetryHub.Publish(localPolicy);
            ShinigamiTelemetryHub.Publish(matePolicy);

            Assert.True(localGlass.IsGlassBox);
            Assert.False(localPolicy.IsGlassBox);
            Assert.Same(matePolicy, ShinigamiTelemetryHub.Latest);
            Assert.Same(mateGlass, ShinigamiTelemetryHub.LatestGlassBox);
            Assert.Same(localPolicy, ShinigamiTelemetryHub.LatestForSeat(0));
            Assert.Same(localGlass, ShinigamiTelemetryHub.LatestGlassBoxForSeat(0));
            Assert.Null(ShinigamiTelemetryHub.LatestGlassBoxForSeat(3));

            // HUD: the local seat's glass-box read beats its own newer policy-only read (within the grace window)
            Assert.Same(localGlass, ShinigamiTelemetryHub.SelectForDisplay(0, 2_000, 6_000));
            // No local preference: the newest glass-box read beats newer policy-only reads
            Assert.Same(mateGlass, ShinigamiTelemetryHub.SelectForDisplay(-1, 2_000, 6_000));
            // Everything stale: the newest read of any kind
            Assert.Same(matePolicy, ShinigamiTelemetryHub.SelectForDisplay(0, 60_000, 6_000));

            // Attention web: the player's own entity read is kept while AI teammates take their turns
            Assert.Same(localGlass, ShinigamiTelemetryHub.SelectForAttention(0, mateGlass, 2_000, 9_000));
            Assert.Same(localGlass, ShinigamiTelemetryHub.SelectForAttention(0, matePolicy, 2_000, 9_000));
            // ... a teammate's glass-box read then a policy-only one: entities only come from reads that have them
            Assert.Same(mateGlass, ShinigamiTelemetryHub.SelectForAttention(1, mateGlass, 2_000, 9_000));
            Assert.Null(ShinigamiTelemetryHub.SelectForAttention(1, matePolicy, 2_000, 9_000));
            // Local read stale -> fall back to the displayed one if it is fresh, else nothing
            Assert.Same(mateGlass, ShinigamiTelemetryHub.SelectForAttention(0, mateGlass, 10_200, 9_000));
            Assert.Null(ShinigamiTelemetryHub.SelectForAttention(0, mateGlass, 30_000, 9_000));

            // A teammate's newer glass-box read never replaces the local seat's attention snapshot
            ShinigamiTelemetryHub.Publish(GlassAt(2, 1_800, 5));
            Assert.Same(localGlass, ShinigamiTelemetryHub.SelectForAttention(0, null, 2_000, 9_000));

            // Grace exceeded: a much newer local policy-only read wins (shadow stalled / unavailable)
            NeuralTelemetrySnapshot latePolicy = PolicyAt(0, 1_000 + ShinigamiTelemetryHub.GlassBoxGraceMs + 1, 6);
            ShinigamiTelemetryHub.Publish(latePolicy);
            Assert.Same(latePolicy, ShinigamiTelemetryHub.SelectForDisplay(0, 4_000, 6_000));
        }
        finally
        {
            ShinigamiTelemetryHub.CaptureEnabled = false;
        }
        Assert.Null(ShinigamiTelemetryHub.LatestGlassBox);
        Assert.Null(ShinigamiTelemetryHub.LatestGlassBoxForSeat(0));
        Assert.Null(ShinigamiTelemetryHub.SelectForAttention(0, null, 2_000, 9_000));
    }

    // =====================================================================
    //  Neon cyber HUD: combat pin, α tags, center-top strip, forward-pass wave
    // =====================================================================

    [Fact]
    public void Hub_Seat0CombatSnapshotStaysPinnedWithNoNineSecondExpiry()
    {
        ShinigamiTelemetryHub.CaptureEnabled = false;
        try
        {
            ShinigamiTelemetryHub.CaptureEnabled = true;
            const long combatStart = 500;
            NeuralTelemetrySnapshot localGlass = GlassAt(0, 1_000, 11);
            NeuralTelemetrySnapshot mateGlass = GlassAt(2, 1_500, 12);
            NeuralTelemetrySnapshot localPolicy = PolicyAt(0, 1_600, 13);
            ShinigamiTelemetryHub.Publish(localGlass);
            ShinigamiTelemetryHub.Publish(mateGlass);
            ShinigamiTelemetryHub.Publish(localPolicy);

            // The old wall-clock TTL blanked the attention web 9 s after the last read while the player was still thinking...
            Assert.Null(ShinigamiTelemetryHub.SelectForAttention(0, null, 1_000 + 61_000, 9_000));
            // ...the combat pin has no clock at all: the local glass-box read survives teammates and policy-only replies.
            Assert.Same(localGlass, ShinigamiTelemetryHub.SelectPinnedForSeat(0, combatStart));
            Assert.Same(localGlass, ShinigamiTelemetryHub.SelectPinnedAttention(0, combatStart));
            Assert.Same(mateGlass, ShinigamiTelemetryHub.SelectPinnedAttention(2, combatStart));
            Assert.Equal(1_600, ShinigamiTelemetryHub.LatestCapturedAtForSeat(0));
            Assert.Equal(long.MinValue, ShinigamiTelemetryHub.LatestCapturedAtForSeat(3));
            Assert.Equal(long.MinValue, ShinigamiTelemetryHub.LatestCapturedAtForSeat(9));
            Assert.Null(ShinigamiTelemetryHub.SelectPinnedForSeat(9, combatStart));
            Assert.Null(ShinigamiTelemetryHub.SelectPinnedAttention(-1, combatStart));

            // Only a newer read for the same seat moves the pin
            NeuralTelemetrySnapshot localGlass2 = GlassAt(0, 1_700, 14);
            ShinigamiTelemetryHub.Publish(localGlass2);
            Assert.Same(localGlass2, ShinigamiTelemetryHub.SelectPinnedForSeat(0, combatStart));
            Assert.Same(localGlass2, ShinigamiTelemetryHub.SelectPinnedAttention(0, combatStart));

            // A new combat (pin since 2 000) ignores the previous combat's reads until a fresh one lands
            Assert.Null(ShinigamiTelemetryHub.SelectPinnedForSeat(0, 2_000));
            Assert.Null(ShinigamiTelemetryHub.SelectPinnedAttention(0, 2_000));
            NeuralTelemetrySnapshot policyOnly = PolicyAt(0, 2_100, 15);
            ShinigamiTelemetryHub.Publish(policyOnly);
            Assert.Same(policyOnly, ShinigamiTelemetryHub.SelectPinnedForSeat(0, 2_000)); // any-kind fallback until the tap lands
            Assert.Null(ShinigamiTelemetryHub.SelectPinnedAttention(0, 2_000));            // policy-only reads carry no entities
        }
        finally
        {
            ShinigamiTelemetryHub.CaptureEnabled = false;
        }
        Assert.Null(ShinigamiTelemetryHub.SelectPinnedForSeat(0, 0));
        Assert.Null(ShinigamiTelemetryHub.SelectPinnedAttention(0, 0));
    }

    [Fact]
    public void FormatCyberAttnTag_NeverEmitsPercentAndHandlesEdgeCases()
    {
        Assert.Equal("▯▯▯▯ α.00", ShinigamiTelemetryMath.FormatCyberAttnTag(0f));
        Assert.Equal("▮▮▮▮ α1.0", ShinigamiTelemetryMath.FormatCyberAttnTag(1f));
        Assert.Equal("▮▮▮▯ α.28", ShinigamiTelemetryMath.FormatCyberAttnTag(0.28f));
        Assert.Equal("▯▯▯▯ α.--", ShinigamiTelemetryMath.FormatCyberAttnTag(float.NaN));
        Assert.Equal("▮▮▮▮ α1.0", ShinigamiTelemetryMath.FormatCyberAttnTag(7f));
        Assert.Equal("▯▯▯▯ α.00", ShinigamiTelemetryMath.FormatCyberAttnTag(-0.4f));
        Assert.Equal(".31", ShinigamiTelemetryMath.FormatAlpha(0.31f));

        float[] probes =
        {
            float.NaN, float.PositiveInfinity, float.NegativeInfinity, -1f, 0f, 1e-6f, 0.004f, 0.005f, 0.06f,
            0.0625f, 0.1f, 0.249f, 0.25f, 0.28f, 0.5f, 0.5625f, 0.75f, 0.994f, 0.995f, 0.999f, 1f, 1.5f, float.MaxValue,
        };
        foreach (float w in probes)
        {
            string tag = ShinigamiTelemetryMath.FormatCyberAttnTag(w);
            Assert.DoesNotContain("%", tag);
            Assert.Contains("α", tag);
            Assert.Equal(ShinigamiTelemetryMath.CyberHeatSegments, tag.IndexOf(' '));
            int lit = tag.Count(ch => ch == ShinigamiTelemetryMath.CyberHeatOn);
            int off = tag.Count(ch => ch == ShinigamiTelemetryMath.CyberHeatOff);
            Assert.Equal(ShinigamiTelemetryMath.CyberHeatSegments, lit + off);
            Assert.Equal(ShinigamiTelemetryMath.CyberHeatBlocks(w), lit);
        }
    }

    [Fact]
    public void CyberHeatBlocks_ScaleMonotonicallyFromDarkToFullyLit()
    {
        int prev = 0;
        for (int i = 0; i <= 1000; i++)
        {
            float w = i / 1000f;
            int b = ShinigamiTelemetryMath.CyberHeatBlocks(w);
            Assert.InRange(b, 0, ShinigamiTelemetryMath.CyberHeatSegments);
            Assert.True(b >= prev, $"heat blocks dropped at w={w}: {b} < {prev}");
            prev = b;
        }
        Assert.Equal(0, ShinigamiTelemetryMath.CyberHeatBlocks(0f));
        Assert.Equal(1, ShinigamiTelemetryMath.CyberHeatBlocks(0.01f)); // any real attention lights one segment
        Assert.Equal(ShinigamiTelemetryMath.CyberHeatSegments, ShinigamiTelemetryMath.CyberHeatBlocks(1f));
    }

    public static IEnumerable<object[]> StripViewports() => new[]
    {
        new object[] { 1920f, 1080f, 1.0f },    // 1080p
        new object[] { 2560f, 1440f, 1.3333f }, // 1440p
        new object[] { 1920f, 1200f, 1.0f },    // 16:10
        new object[] { 2560f, 1600f, 1.3333f }, // 16:10 hi-dpi
        new object[] { 1280f, 720f, 0.6667f },  // 720p
        new object[] { 3440f, 1440f, 1.3333f }, // ultrawide
    };

    [Theory]
    [MemberData(nameof(StripViewports))]
    public void CenterStrip_CentersCompactlyBelowTopBarAndRelics(float vpW, float vpH, float s)
    {
        float safeTop = 80f * s;
        float relics = 128f * s;
        ShinigamiStripBounds b = ShinigamiTelemetryMath.ComputeCenterStripBounds(vpW, vpH, s, safeTop, relics);
        Assert.InRange(b.CenterX, vpW * 0.5f - 1f, vpW * 0.5f + 1f);
        Assert.True(b.H <= ShinigamiTelemetryMath.StripMaxHeight * s + 0.5f, $"strip too tall: {b.H}");
        Assert.True(b.H >= 96f * s - 0.5f, $"strip too short: {b.H}");
        Assert.InRange(b.W, 520f * s - 0.5f, 560f * s + 0.5f);
        Assert.True(b.Y >= safeTop + ShinigamiTelemetryMath.StripGap * s - 0.5f);
        Assert.True(b.Y >= relics + ShinigamiTelemetryMath.StripGap * s - 0.5f);
        Assert.True(b.Bottom <= vpH * 0.35f, "strip must stay in the upper dead space, above the combat stage");
        Assert.True(b.X >= 0f && b.Right <= vpW);
        Assert.False(b.ShiftedForDeck);

        // Unknown probes: fallback top line, still centered
        ShinigamiStripBounds bare = ShinigamiTelemetryMath.ComputeCenterStripBounds(vpW, vpH, s);
        Assert.Equal(MathF.Round(ShinigamiTelemetryMath.StripFallbackTop * s), bare.Y);
        Assert.InRange(bare.CenterX, vpW * 0.5f - 1f, vpW * 0.5f + 1f);

        // A deck in the upper-right far from center never moves it; a deck far below the band is ignored too
        ShinigamiStripBounds farDeck = ShinigamiTelemetryMath.ComputeCenterStripBounds(vpW, vpH, s, safeTop, relics, vpW - 300f * s, 90f * s, 600f * s);
        Assert.Equal(b.X, farDeck.X);
        Assert.Equal(b.W, farDeck.W);
        ShinigamiStripBounds lowDeck = ShinigamiTelemetryMath.ComputeCenterStripBounds(vpW, vpH, s, safeTop, relics, vpW * 0.5f, vpH * 0.6f, vpH * 0.9f);
        Assert.Equal(b.X, lowDeck.X);
    }

    [Fact]
    public void CenterStrip_SlidesLeftOfAWideDeckAndSurvivesGarbageInputs()
    {
        // 1280×720 with a wide deck reaching into the center band
        float s = 0.6667f;
        float deckX = 800f;
        ShinigamiStripBounds b = ShinigamiTelemetryMath.ComputeCenterStripBounds(1280f, 720f, s, 54f, 86f, deckX, 60f, 400f);
        Assert.True(b.ShiftedForDeck);
        Assert.True(b.Right <= deckX - ShinigamiTelemetryMath.StripGap * s + 0.5f, $"strip right {b.Right} under deck at {deckX}");
        Assert.True(b.W >= ShinigamiTelemetryMath.StripMinWidth * s - 0.5f);
        Assert.True(b.X >= 0f);

        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, -5f, 0f })
        {
            ShinigamiStripBounds g = ShinigamiTelemetryMath.ComputeCenterStripBounds(bad, bad, bad, bad, bad, bad, bad, bad);
            Assert.True(float.IsFinite(g.X) && float.IsFinite(g.Y) && float.IsFinite(g.W) && float.IsFinite(g.H));
            Assert.Equal(960f, g.CenterX, 1);
            Assert.True(g.H <= ShinigamiTelemetryMath.StripMaxHeight);
        }
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.5f)]
    [InlineData(1f)]
    public void LayerWaveGlow_PeaksSharplyAtTheWavefrontLayer(float norm)
    {
        const int L = 8;
        for (int k = 0; k < L; k++)
        {
            float phase = (k + 1) / (float)(L + 1); // wavefront exactly on layer k
            Assert.Equal(k, ShinigamiTelemetryMath.WaveFrontPosition(L, phase), 3);
            float peak = ShinigamiTelemetryMath.ComputeLayerWaveGlow(k, L, phase, norm);
            Assert.True(peak >= 0.999f, $"front layer {k} glow {peak}");
            for (int l = 0; l < L; l++)
            {
                if (l == k) continue;
                float g = ShinigamiTelemetryMath.ComputeLayerWaveGlow(l, L, phase, norm);
                Assert.True(peak - g >= 0.25f, $"layer {l} glow {g} too close to the front {k} ({peak})");
            }
        }
        // Before the sweep starts / after it ends every layer rests near its residual-norm glow
        float rest = ShinigamiTelemetryMath.LayerRestGlow(norm);
        Assert.InRange(ShinigamiTelemetryMath.ComputeLayerWaveGlow(L - 1, L, 0f, norm), rest, rest + 0.01f);
        Assert.Equal(rest, ShinigamiTelemetryMath.ComputeLayerWaveGlow(3, L, float.NaN, norm), 5);
    }

    [Fact]
    public void LayerWaveGlow_StaysBoundedForAnyInput()
    {
        float[] phases = { float.NaN, float.NegativeInfinity, -3f, 0f, 0.13f, 0.5f, 0.999f, 1f, 4f, float.PositiveInfinity };
        float[] norms = { float.NaN, -2f, 0f, 0.3f, 1f, 9f, float.PositiveInfinity };
        foreach (int L in new[] { 1, 2, 8, 16 })
            for (int l = -1; l <= L; l++)
                foreach (float ph in phases)
                    foreach (float n in norms)
                    {
                        float g = ShinigamiTelemetryMath.ComputeLayerWaveGlow(l, L, ph, n);
                        Assert.True(float.IsFinite(g) && g >= 0f && g <= 1f, $"glow {g} for l={l} L={L} ph={ph} n={n}");
                        if (l < 0 || l >= L) Assert.Equal(0f, g);
                    }
        Assert.Equal(0f, ShinigamiTelemetryMath.ComputeLayerWaveGlow(0, 0, 0.5f, 0.5f));
        Assert.Equal(-1f, ShinigamiTelemetryMath.WaveFrontPosition(0, 0.5f));
    }

    [Fact]
    public void SeatProbe_FiresOnlyWhenNoReadLandedForTheCurrentBoard()
    {
        // Board changed at t=1000; nobody has published for the local seat since.
        Assert.False(ShinigamiTelemetryMath.ShouldFireSeatProbe(1_000, 1_200, 900, 450, inflight: false)); // grace: Tutor goes first
        Assert.True(ShinigamiTelemetryMath.ShouldFireSeatProbe(1_000, 1_450, 900, 450, inflight: false));
        Assert.True(ShinigamiTelemetryMath.ShouldFireSeatProbe(1_000, 60_000, long.MinValue, 450, inflight: false)); // Tutor pre-warmed before the HUD was ON
        Assert.False(ShinigamiTelemetryMath.ShouldFireSeatProbe(1_000, 1_500, 1_100, 450, inflight: false)); // Tutor / probe already read it
        Assert.False(ShinigamiTelemetryMath.ShouldFireSeatProbe(1_000, 1_500, 900, 450, inflight: true));
        Assert.False(ShinigamiTelemetryMath.ShouldFireSeatProbe(0, 1_500, 900, 450, inflight: false));
    }

    [Fact]
    public void SmoothingAlpha_IsBoundedAndFrameRateIndependent()
    {
        Assert.Equal(0f, ShinigamiTelemetryMath.SmoothingAlpha(0f, 8f));
        Assert.Equal(0f, ShinigamiTelemetryMath.SmoothingAlpha(float.NaN, 8f));
        Assert.Equal(0f, ShinigamiTelemetryMath.SmoothingAlpha(0.016f, -1f));
        Assert.InRange(ShinigamiTelemetryMath.SmoothingAlpha(100f, 8f), 0.9f, 1f);
        float one = ShinigamiTelemetryMath.SmoothingAlpha(0.032f, 8f);
        float half = ShinigamiTelemetryMath.SmoothingAlpha(0.016f, 8f);
        Assert.Equal(1f - one, (1f - half) * (1f - half), 4); // 1 step at 30 fps == 2 steps at 60 fps
    }

    [Fact]
    public void RankEntities_DeepRankReachesPastTheSnapshotTopEight()
    {
        // 20 screen entities + GLOBAL/DECISION: the reticles rank deeper than MaxTopEntities so tokens without an on-screen
        // anchor (potions, orbs, other seats' cards) no longer starve the visible brackets.
        int n = 22;
        var tokens = new TokenSlot[n];
        var attn = new float[n];
        tokens[0] = new TokenSlot { Kind = EntityTokenKind.Global };
        tokens[1] = new TokenSlot { Kind = EntityTokenKind.Decision };
        for (int i = 2; i < n; i++)
        {
            tokens[i] = new TokenSlot { Kind = i % 2 == 0 ? EntityTokenKind.Potion : EntityTokenKind.Enemy, Pos = i };
            attn[i] = 1f / i;
        }
        attn[0] = 5f;
        AttendedEntity[] deep = NeuralTelemetrySnapshot.RankEntities(attn, tokens, 24);
        Assert.Equal(20, deep.Length);
        Assert.True(deep.Length > NeuralTelemetrySnapshot.MaxTopEntities);
        Assert.Equal(10, deep.Count(e => e.Slot.Kind == EntityTokenKind.Enemy));
        Assert.Equal(1f, deep.Sum(e => e.Weight), 3);
        for (int i = 1; i < deep.Length; i++) Assert.True(deep[i - 1].Weight >= deep[i].Weight);
    }

    [Fact]
    public void Hub_FirstFrameDiagnosticLogsOncePerCaptureSession()
    {
        var lines = new List<string>();
        ShinigamiTelemetryHub.CaptureEnabled = false;
        ShinigamiTelemetryHub.DiagnosticLog = lines.Add;
        try
        {
            ShinigamiTelemetryHub.CaptureEnabled = true;
            ShinigamiTelemetryHub.Publish(PolicyAt(0, 100, 1));
            Assert.Single(lines);
            Assert.StartsWith("[Shinigami] first telemetry frame captured: model=IRONCLAD-COOP-exp3-v869", lines[0]);
            Assert.Contains("source=onnx", lines[0]);
            Assert.Contains("pwin=0.500", lines[0]);

            ShinigamiTelemetryHub.Publish(GlassAt(0, 200, 2));
            Assert.Equal(2, lines.Count);
            Assert.StartsWith("[Shinigami] first glass-box telemetry frame captured:", lines[1]);
            Assert.Contains("layers=8 heads=8 tokens=31/40", lines[1]);
            Assert.Contains("bins=51", lines[1]);

            ShinigamiTelemetryHub.Publish(GlassAt(1, 300, 3));
            ShinigamiTelemetryHub.Publish(PolicyAt(1, 400, 4));
            Assert.Equal(2, lines.Count); // one-shot per session

            ShinigamiTelemetryHub.CaptureEnabled = false;
            ShinigamiTelemetryHub.CaptureEnabled = true;
            ShinigamiTelemetryHub.Publish(GlassAt(0, 500, 5)); // a glass-box first frame logs both lines
            Assert.Equal(4, lines.Count);
        }
        finally
        {
            ShinigamiTelemetryHub.DiagnosticLog = null;
            ShinigamiTelemetryHub.CaptureEnabled = false;
        }
        string nan = ShinigamiTelemetryHub.FormatFirstFrameLine(new NeuralTelemetrySnapshot(), glassBox: false);
        Assert.Contains("model=?", nan);
        Assert.Contains("pwin=n/a", nan);
    }

    // =====================================================================
    //  Local ONNX / TCP policy-only fallback snapshot
    // =====================================================================

    [Fact]
    public void BuildFromPolicy_TcpReplyEntropyTopActionsPwinAndSurprisal()
    {
        float[] probs = { 0.6f, 0.3f, 0.1f, 0f };
        NeuralTelemetrySnapshot s = NeuralTelemetrySnapshot.BuildFromPolicy(
            probs, actionRow: 1, chosenProb: 0.3f, model: "IRONCLAD-COOP-exp3-v869", character: "IRONCLAD",
            seat: 2, value: 0.25f, pwin: 0.42f, inferMs: 7.5);

        Assert.Equal(NeuralTelemetrySnapshot.SourceOnnx, s.Source);
        Assert.False(s.IsGlassBox);
        Assert.Empty(s.TopEntities);
        Assert.Equal(2, s.Seat);
        Assert.Equal("IRONCLAD-COOP-exp3-v869", s.Model);
        Assert.Equal(0.42f, s.Pwin, 6);
        Assert.True(s.PwinCalibrated);
        Assert.Equal(0.25f, s.Value, 6);
        Assert.Equal(3, s.LegalActions);
        Assert.Equal(ShinigamiTelemetryMath.ShannonEntropyBits(probs), s.PolicyEntropyBits, 6);
        Assert.True(s.PolicyEntropyBits > 0f);
        Assert.InRange(s.PolicyEntropyNormalized, 0.01f, 1f);
        Assert.Equal(3, s.TopActions.Length);
        Assert.Equal(0, s.TopActions[0].Row);
        Assert.Equal(0.6f, s.TopActions[0].Prob, 5);
        Assert.Equal(-1, s.TopActions[0].Verb); // no ACTIONS table on the wire
        Assert.Equal(0.3f, s.ChosenProb, 6);
        Assert.Equal(-MathF.Log2(0.3f), s.SurprisalBits, 4);
        Assert.Equal(7.5, s.InferMs, 6);
        Assert.True(s.Sequence > 0);
    }

    [Fact]
    public void BuildFromPolicy_MissingProbsAndAbsentPwinNeverThrow()
    {
        // Wire "pwin absent" sentinel (-1) -> NaN; probs missing but chosen prob known -> two-mass stand-in
        NeuralTelemetrySnapshot s = NeuralTelemetrySnapshot.BuildFromPolicy(
            null, actionRow: 4, chosenProb: 0.8f, model: null!, character: null!, seat: 0, value: 0f, pwin: -1f, inferMs: 3);
        Assert.True(float.IsNaN(s.Pwin));
        Assert.False(s.PwinCalibrated);
        Assert.Equal(2, s.LegalActions);
        Assert.Equal(0.8f, s.ChosenProb, 6);
        Assert.True(s.PolicyEntropyBits > 0f);
        Assert.Equal("", s.Model);

        NeuralTelemetrySnapshot e = NeuralTelemetrySnapshot.BuildFromPolicy(
            Array.Empty<float>(), actionRow: 0, chosenProb: float.NaN, model: "m", character: "c", seat: -1, value: float.NaN, pwin: float.NaN, inferMs: 0);
        Assert.Equal(0, e.LegalActions);
        Assert.Empty(e.TopActions);
        Assert.True(float.IsNaN(e.SurprisalBits));
        Assert.Equal(NeuralTelemetrySnapshot.SourceOnnx, e.Source);

        NeuralTelemetrySnapshot one = NeuralTelemetrySnapshot.BuildFromPolicy(
            null, actionRow: 2, chosenProb: 1f, model: "m", character: "c", seat: 1, value: 0f, pwin: 1.7f, inferMs: 0);
        Assert.Equal(1, one.LegalActions);
        Assert.Equal(0f, one.PolicyEntropyBits);
        Assert.Equal(1f, one.Pwin); // clamped
    }

    // =====================================================================
    //  Shadow .btsm mailbox (latest frame per seat, local seat first)
    // =====================================================================

    [Fact]
    public void ShadowMailbox_CoalescesPerSeatAndServesLocalSeatFirst()
    {
        static ShinigamiShadowRequest Req(int seat, byte tag) =>
            ShinigamiShadowRequest.Copy(new[] { tag }, "IRONCLAD", seat, null, null, null);

        var box = new ShinigamiFrameMailbox();
        Assert.False(box.Offer(Req(2, 1)));
        Assert.True(box.Offer(Req(2, 2)));  // same seat: replaces the older frame
        Assert.False(box.Offer(Req(0, 3)));
        Assert.False(box.Offer(Req(-1, 4))); // joint frame
        Assert.True(box.Offer(Req(9, 5)));   // out-of-range seat shares (and coalesces into) the joint slot
        Assert.Equal(2, box.CoalescedCount);
        Assert.Equal(3, box.Count);

        Assert.True(box.TryTake(0, out ShinigamiShadowRequest? a));
        Assert.Equal(3, a!.Frame[0]); // local seat first
        Assert.True(box.TryTake(0, out ShinigamiShadowRequest? b));
        Assert.Equal(2, b!.Frame[0]); // then the oldest pending seat, with its newest frame
        Assert.True(box.TryTake(0, out ShinigamiShadowRequest? c));
        Assert.Equal(5, c!.Frame[0]);
        Assert.False(box.TryTake(0, out ShinigamiShadowRequest? none));
        Assert.Null(none);

        box.Offer(Req(1, 6));
        box.Clear();
        Assert.Equal(0, box.Count);
    }

    [Fact]
    public void ShadowRequest_CopyIsDefensive()
    {
        byte[] frame = { 1, 2, 3 };
        var ai = new List<int> { 1, 2, 3 };
        var bans = new List<int> { 7 };
        float[] biases = { 0.5f };
        ShinigamiShadowRequest r = ShinigamiShadowRequest.Copy(frame, null, 0, ai, bans, biases);
        frame[0] = 99;
        ai.Add(4);
        bans[0] = 8;
        biases[0] = -1f;
        Assert.Equal(1, r.Frame[0]);
        Assert.Equal(new[] { 1, 2, 3 }, r.AiSeats);
        Assert.Equal(new[] { 7 }, r.BannedRows);
        Assert.Equal(0.5f, r.ActionBiases![0]);
        Assert.Equal("", r.Character);

        ShinigamiShadowRequest empty = ShinigamiShadowRequest.Copy(new byte[1], "SILENT", -1, Array.Empty<int>(), null, null);
        Assert.Null(empty.AiSeats);
        Assert.Null(empty.BannedRows);
        Assert.Null(empty.ActionBiases);
    }

    // =====================================================================
    //  Left-margin HUD placement
    // =====================================================================

    // Expanded Squad Crest control panel, right-aligned below the top bar (AiLobbyOverlay)
    private static readonly HudRect Crest1080 = new HudRect(1480f, 86f, 422f, 640f);

    [Fact]
    public void HudLayout_LeftMarginBelowRelicsAboveCommsDockClearOfSquadCrest()
    {
        const float panelW = 292f, panelH = 480f;
        var dock = new HudRect(22f, 819f, 204f, 40f);
        ShinigamiHudPlacement p = ShinigamiHudLayout.Compute(
            1920f, 1080f, 1f, panelW, panelH,
            safeTopY: 84f, relicsBottomY: 128f, portraits: default, commsDockTopY: dock.Y, crest: Crest1080);

        Assert.Equal(16f, p.X);
        Assert.Equal(136f, p.Y); // below the relic strip (128 + 8), which is lower than the 118 floor
        HudRect r = p.Rect(panelW, panelH);
        Assert.False(r.Intersects(Crest1080));
        Assert.False(r.Intersects(dock));
        Assert.True(r.Bottom <= dock.Y - 10f);
        Assert.True(r.Right < 1920f * 0.25f); // stays in the left margin, clear of hand cards and enemies
        Assert.False(p.NeedsCompact);
        Assert.False(p.BesidePortraits);

        // No relic strip / top bar measured: the 118·s floor applies
        ShinigamiHudPlacement bare = ShinigamiHudLayout.Compute(
            1920f, 1080f, 1f, panelW, panelH, float.NaN, float.NaN, default, float.NaN, default);
        Assert.Equal(16f, bare.X);
        Assert.Equal(118f, bare.Y);
        Assert.True(bare.Y + panelH <= ShinigamiHudLayout.DefaultBottomLimit(1080f));
    }

    [Fact]
    public void HudLayout_AvoidsCoopPortraitStack()
    {
        const float panelW = 292f, panelH = 480f;
        // 4P portrait stack too tall to sit under: panel moves beside it
        var tall = new HudRect(8f, 140f, 180f, 360f);
        ShinigamiHudPlacement beside = ShinigamiHudLayout.Compute(
            1920f, 1080f, 1f, panelW, panelH, 84f, 128f, tall, 819f, Crest1080);
        Assert.True(beside.BesidePortraits);
        Assert.Equal(198f, beside.X);
        Assert.False(beside.Rect(panelW, panelH).Intersects(tall));
        Assert.False(beside.Rect(panelW, panelH).Intersects(Crest1080));

        // Short stack: panel slides underneath it in the left margin
        var shortStack = new HudRect(8f, 140f, 180f, 120f);
        ShinigamiHudPlacement below = ShinigamiHudLayout.Compute(
            1920f, 1080f, 1f, panelW, panelH, 84f, 128f, shortStack, 819f, Crest1080);
        Assert.False(below.BesidePortraits);
        Assert.Equal(16f, below.X);
        Assert.Equal(270f, below.Y);
        Assert.False(below.Rect(panelW, panelH).Intersects(shortStack));
        Assert.True(below.Y + panelH <= 809f);
    }

    [Fact]
    public void HudLayout_ScalesAndFlagsCompactWhenTooTall()
    {
        // 4K at 2x: everything doubles
        ShinigamiHudPlacement k4 = ShinigamiHudLayout.Compute(
            3840f, 2160f, 2f, 584f, 960f, float.NaN, float.NaN, default, float.NaN, default);
        Assert.Equal(32f, k4.X);
        Assert.Equal(236f, k4.Y);
        Assert.False(k4.NeedsCompact);

        // Too tall for the band above the Comms Dock: pinned at the top and flagged compact
        ShinigamiHudPlacement tall = ShinigamiHudLayout.Compute(
            1920f, 1080f, 1f, 292f, 900f, 84f, 128f, default, 819f, Crest1080);
        Assert.True(tall.NeedsCompact);
        Assert.Equal(136f, tall.Y);
        Assert.Equal(809f - 136f, tall.AvailableHeight, 3);

        // Garbage inputs fall back to sane 1080p defaults without throwing
        ShinigamiHudPlacement junk = ShinigamiHudLayout.Compute(
            float.NaN, -5f, float.NaN, float.NaN, 0f, float.PositiveInfinity, -1f, new HudRect(float.NaN, 0f, 10f, 10f), 0f, default);
        Assert.Equal(16f, junk.X);
        Assert.Equal(118f, junk.Y);

        // Narrow viewport where the crest reaches the left column: slide left of it, never underneath
        var narrowCrest = new HudRect(230f, 86f, 300f, 400f);
        Assert.True(new HudRect(16f, 118f, 220f, 200f).Intersects(narrowCrest)); // default column would touch it
        ShinigamiHudPlacement narrow = ShinigamiHudLayout.Compute(
            800f, 600f, 1f, 220f, 200f, 84f, float.NaN, default, float.NaN, narrowCrest);
        Assert.Equal(0f, narrow.X);
        Assert.False(narrow.Rect(220f, 200f).Intersects(narrowCrest));
    }

    // =====================================================================
    //  MiniOnnxRunner: telemetry OFF vs ON invariance on a synthetic Transformer
    // =====================================================================

    private const int T = 4, D = 8, H = 2, Dh = 4, A = 5, Bins = 51, Experts = 3, Layers = 2;

    [Fact]
    public void TapPlan_DetectsAttentionValueLayerNormAndExpertNodes()
    {
        BtsmModel model = SyntheticTransformer.Build(out _);
        NeuralTapPlan plan = NeuralTapPlan.Build(model);
        Assert.Equal(Layers, plan.SoftmaxNodes);          // per-layer attention softmaxes
        Assert.Equal(1, plan.ValueSoftmaxNodes);          // value softmax feeding the bin-centers MatMul
        Assert.Equal(2 * Layers + 1, plan.LayerNormNodes); // ln1 + ln2 per block + out_norm
        Assert.Equal(1, plan.ExpertGatherNodes);          // Gather(experts[3, D, D], expert_idx)
    }

    [Fact]
    public void Runner_TelemetryOnIsBitForBitIdenticalToOff()
    {
        BtsmModel model = SyntheticTransformer.Build(out float[] centers);
        var runner = new MiniOnnxRunner(model, maxThreads: 1);
        var tap = new NeuralTelemetryTap(NeuralTapPlan.Build(model));

        for (int trial = 0; trial < 3; trial++)
        {
            var inputs = SyntheticTransformer.Inputs(seed: 100 + trial, expert: trial % Experts);
            Dictionary<string, Tensor> off1 = runner.Run(inputs);
            Dictionary<string, Tensor> on = runner.Run(inputs, profile: null, tap);
            NeuralTapResult r = tap.Harvest();
            Dictionary<string, Tensor> off2 = runner.Run(inputs, profile: null, tap: null);

            foreach (string name in new[] { "logits", "value", "pwin_logit" })
            {
                AssertBitIdentical(off1[name], on[name], name);
                AssertBitIdentical(off1[name], off2[name], name);
            }

            // ---- Pulse: dynamic layer/head detection
            Assert.Equal(Layers, r.Layers);
            Assert.Equal(H, r.Heads);
            Assert.Equal(T, r.Tokens);
            Assert.Equal(3, r.ValidTokens); // tok_mask = [T, T, T, F]
            Assert.Equal(Layers, r.ResidualNorms.Length);
            Assert.All(r.ResidualNorms, v => Assert.True(float.IsFinite(v) && v > 0f));
            Assert.True(float.IsFinite(r.EmbedResidualNorm) && r.EmbedResidualNorm > 0f);
            Assert.Equal(Layers * H, r.HeadFocus.Length);
            Assert.All(r.HeadFocus, f => Assert.InRange(f, 0f, 1f));
            Assert.All(r.HeadEntropyBits, e => Assert.InRange(e, 0f, MathF.Log2(3) + 1e-4f));

            // Residual after block 0 equals the mean L2 of block 1's ln1 input (independently recomputed)
            float expected0 = SyntheticTransformer.ReferenceResidualAfterBlock0(inputs);
            Assert.Equal(expected0, r.ResidualNorms[0], 3);

            // ---- Final-layer GLOBAL-query attention over the 3 valid tokens
            Assert.Equal(3, r.FinalGlobalAttention.Length);
            Assert.Equal(1f, r.FinalGlobalAttention.Sum(), 3);
            Assert.Equal(1f, r.FinalQueryMeanAttention.Sum(), 3);

            // ---- Value distribution captured from the graph with its own bin centers
            Assert.Equal(Bins, r.ValueProbs.Length);
            Assert.Equal(1f, r.ValueProbs.Sum(), 3);
            Assert.True(r.ValueCentersFromGraph);
            Assert.Equal(centers, r.ValueCenters);
            float ev = 0f;
            for (int i = 0; i < Bins; i++) ev += r.ValueProbs[i] * r.ValueCenters[i];
            Assert.Equal(on["value"].F![0], ev, 4);

            // ---- char_expert slot
            Assert.Equal(trial % Experts, r.ExpertSlot);
            Assert.Equal(Experts, r.ExpertCount);
            Assert.True(r.CaptureMs >= 0.0);
        }
    }

    [Fact]
    public void Runner_TapResetsBetweenForwardPasses()
    {
        BtsmModel model = SyntheticTransformer.Build(out _);
        var runner = new MiniOnnxRunner(model, maxThreads: 1);
        var tap = new NeuralTelemetryTap(NeuralTapPlan.Build(model));
        var inputs = SyntheticTransformer.Inputs(seed: 7, expert: 1);

        runner.Run(inputs, null, tap);
        NeuralTapResult a = tap.Harvest();
        runner.Run(SyntheticTransformer.Inputs(seed: 99, expert: 2), null, tap);
        runner.Run(inputs, null, tap);
        NeuralTapResult b = tap.Harvest();

        Assert.Equal(a.Layers, b.Layers);
        Assert.Equal(a.ResidualNorms, b.ResidualNorms);
        Assert.Equal(a.HeadFocus, b.HeadFocus);
        Assert.Equal(a.FinalGlobalAttention, b.FinalGlobalAttention);
        Assert.Equal(a.ValueProbs, b.ValueProbs);
        Assert.Equal(1, b.ExpertSlot);
    }

    [Fact]
    public void Runner_TapOnGraphWithoutTransformerReportsEmptyPulse()
    {
        // logits = MatMul(x[1, 8], W[8, 5]); no softmax / layernorm / gather
        var g = new SyntheticTransformer.GraphBuilder();
        int x = g.Input("x", DType.Float32);
        int w = g.InitF(SyntheticTransformer.Rand(new Random(3), D * A), D, A);
        int y = g.Node(OpCode.MatMul, new[] { x, w })[0];
        g.Output("logits", y);
        BtsmModel model = g.Build();
        var runner = new MiniOnnxRunner(model, 1);
        var tap = new NeuralTelemetryTap(NeuralTapPlan.Build(model));
        var inputs = new Dictionary<string, Tensor> { ["x"] = new Tensor(DType.Float32, new[] { 1, D }, f: SyntheticTransformer.Rand(new Random(4), D)) };
        AssertBitIdentical(runner.Run(inputs)["logits"], runner.Run(inputs, null, tap)["logits"], "logits");
        NeuralTapResult r = tap.Harvest();
        Assert.Equal(0, r.Layers);
        Assert.Empty(r.ValueProbs);
        Assert.Equal(-1, r.ExpertSlot);
        Assert.Empty(r.FinalGlobalAttention);
    }

    private static void AssertBitIdentical(Tensor expected, Tensor actual, string name)
    {
        Assert.Equal(expected.Shape, actual.Shape);
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            int eb = BitConverter.SingleToInt32Bits(expected.F![i]);
            int ab = BitConverter.SingleToInt32Bits(actual.F![i]);
            Assert.True(eb == ab, $"{name}[{i}] differs: {expected.F[i]:R} vs {actual.F[i]:R}");
        }
    }

    /// <summary>
    /// Serializes a tiny pre-LN Transformer into the exact .btsm v1 binary format and loads it through
    /// <see cref="BtsmModel.Load(Stream)"/>: 2 blocks × 2 heads over a masked 4-token sequence, a hard-routed
    /// char_expert FFN Gather, and a 51-bin HL-Gauss value head (Softmax → MatMul bin centers).
    /// </summary>
    internal static class SyntheticTransformer
    {
        public static float[] Rand(Random rng, int n, float scale = 0.5f)
        {
            var a = new float[n];
            for (int i = 0; i < n; i++) a[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * scale);
            return a;
        }

        public static Dictionary<string, Tensor> Inputs(int seed, int expert)
        {
            var rng = new Random(seed);
            return new Dictionary<string, Tensor>
            {
                ["x"] = new Tensor(DType.Float32, new[] { 1, T, D }, f: Rand(rng, T * D, 1.5f)),
                ["tok_mask"] = new Tensor(DType.Bool, new[] { 1, T }, b: new[] { true, true, true, false }),
                ["expert"] = new Tensor(DType.Int64, Array.Empty<int>(), i: new long[] { expert }),
            };
        }

        public static BtsmModel Build(out float[] centers)
        {
            var rng = new Random(1234);
            var g = new GraphBuilder();
            int x = g.Input("x", DType.Float32);
            g.Input("tok_mask", DType.Bool);
            int expertIdx = g.Input("expert", DType.Int64);

            int shapeHeads = g.InitI(new long[] { 1, T, H, Dh }, 4);
            int shapeFlat = g.InitI(new long[] { 1, T, D }, 3);
            int scale = g.InitF(new[] { 1f / MathF.Sqrt(Dh) });
            int maskBias = g.InitF(new[] { 0f, 0f, 0f, -1e9f }, 1, 1, 1, T);
            int experts = g.InitF(Rand(rng, Experts * D * D, 0.3f), Experts, D, D);
            int ones = g.InitF(Enumerable.Repeat(1f, D).ToArray(), D);
            int zeros = g.InitF(new float[D], D);

            int h = x;
            for (int l = 0; l < Layers; l++)
            {
                int ln1 = g.Node(OpCode.LayerNormalization, new[] { h, ones, zeros })[0];
                int q = g.Node(OpCode.MatMul, new[] { ln1, g.InitF(Rand(rng, D * D), D, D) })[0];
                int k = g.Node(OpCode.MatMul, new[] { ln1, g.InitF(Rand(rng, D * D), D, D) })[0];
                int v = g.Node(OpCode.MatMul, new[] { ln1, g.InitF(Rand(rng, D * D), D, D) })[0];
                int qh = g.Node(OpCode.Transpose, new[] { g.Node(OpCode.Reshape, new[] { q, shapeHeads })[0] }, perm: new[] { 0, 2, 1, 3 })[0];
                int kh = g.Node(OpCode.Transpose, new[] { g.Node(OpCode.Reshape, new[] { k, shapeHeads })[0] }, perm: new[] { 0, 2, 3, 1 })[0];
                int vh = g.Node(OpCode.Transpose, new[] { g.Node(OpCode.Reshape, new[] { v, shapeHeads })[0] }, perm: new[] { 0, 2, 1, 3 })[0];
                int scores = g.Node(OpCode.MatMul, new[] { qh, kh })[0];
                int scaled = g.Node(OpCode.Mul, new[] { scores, scale })[0];
                int masked = g.Node(OpCode.Add, new[] { scaled, maskBias })[0];
                int attn = g.Node(OpCode.Softmax, new[] { masked }, axis: -1)[0];
                int ctx = g.Node(OpCode.MatMul, new[] { attn, vh })[0];
                int ctxT = g.Node(OpCode.Transpose, new[] { ctx }, perm: new[] { 0, 2, 1, 3 })[0];
                int ctxF = g.Node(OpCode.Reshape, new[] { ctxT, shapeFlat })[0];
                int xm = g.Node(OpCode.Add, new[] { h, ctxF })[0];
                int ln2 = g.Node(OpCode.LayerNormalization, new[] { xm, ones, zeros })[0];
                int ff = g.Node(OpCode.Tanh, new[] { g.Node(OpCode.MatMul, new[] { ln2, g.InitF(Rand(rng, D * D), D, D) })[0] })[0];
                if (l == 0)
                {
                    int ew = g.Node(OpCode.Gather, new[] { experts, expertIdx }, axis: 0)[0];
                    ff = g.Node(OpCode.MatMul, new[] { ff, ew })[0];
                }
                h = g.Node(OpCode.Add, new[] { xm, ff })[0];
            }

            int hf = g.Node(OpCode.LayerNormalization, new[] { h, ones, zeros })[0];
            int g0 = g.Node(OpCode.Gather, new[] { hf, g.InitI(new long[] { 0 }) }, axis: 1)[0]; // GLOBAL token -> [1, D]
            int logits = g.Node(OpCode.MatMul, new[] { g0, g.InitF(Rand(rng, D * A), D, A) })[0];
            int vlog = g.Node(OpCode.MatMul, new[] { g0, g.InitF(Rand(rng, D * Bins, 2f), D, Bins) })[0];
            int vp = g.Node(OpCode.Softmax, new[] { vlog }, axis: -1)[0];
            centers = ShinigamiTelemetryMath.LinearCenters(Bins);
            int value = g.Node(OpCode.MatMul, new[] { vp, g.InitF(centers, Bins, 1) })[0];
            int pw = g.Node(OpCode.MatMul, new[] { g0, g.InitF(Rand(rng, D), D, 1) })[0];
            g.Output("logits", logits);
            g.Output("value", value);
            g.Output("pwin_logit", pw);
            return g.Build();
        }

        /// <summary>Independent C# reference for the residual stream after block 0 (= block 1's ln1 input).</summary>
        public static float ReferenceResidualAfterBlock0(Dictionary<string, Tensor> inputs)
        {
            // Re-run the graph truncated at block 1's ln1 by exporting that tensor as an output.
            var rng = new Random(1234);
            var g = new GraphBuilder();
            int x = g.Input("x", DType.Float32);
            g.Input("tok_mask", DType.Bool);
            int expertIdx = g.Input("expert", DType.Int64);
            int shapeHeads = g.InitI(new long[] { 1, T, H, Dh }, 4);
            int shapeFlat = g.InitI(new long[] { 1, T, D }, 3);
            int scale = g.InitF(new[] { 1f / MathF.Sqrt(Dh) });
            int maskBias = g.InitF(new[] { 0f, 0f, 0f, -1e9f }, 1, 1, 1, T);
            int experts = g.InitF(Rand(rng, Experts * D * D, 0.3f), Experts, D, D);
            int ones = g.InitF(Enumerable.Repeat(1f, D).ToArray(), D);
            int zeros = g.InitF(new float[D], D);
            int ln1 = g.Node(OpCode.LayerNormalization, new[] { x, ones, zeros })[0];
            int q = g.Node(OpCode.MatMul, new[] { ln1, g.InitF(Rand(rng, D * D), D, D) })[0];
            int k = g.Node(OpCode.MatMul, new[] { ln1, g.InitF(Rand(rng, D * D), D, D) })[0];
            int v = g.Node(OpCode.MatMul, new[] { ln1, g.InitF(Rand(rng, D * D), D, D) })[0];
            int qh = g.Node(OpCode.Transpose, new[] { g.Node(OpCode.Reshape, new[] { q, shapeHeads })[0] }, perm: new[] { 0, 2, 1, 3 })[0];
            int kh = g.Node(OpCode.Transpose, new[] { g.Node(OpCode.Reshape, new[] { k, shapeHeads })[0] }, perm: new[] { 0, 2, 3, 1 })[0];
            int vh = g.Node(OpCode.Transpose, new[] { g.Node(OpCode.Reshape, new[] { v, shapeHeads })[0] }, perm: new[] { 0, 2, 1, 3 })[0];
            int scores = g.Node(OpCode.MatMul, new[] { qh, kh })[0];
            int scaled = g.Node(OpCode.Mul, new[] { scores, scale })[0];
            int masked = g.Node(OpCode.Add, new[] { scaled, maskBias })[0];
            int attn = g.Node(OpCode.Softmax, new[] { masked }, axis: -1)[0];
            int ctx = g.Node(OpCode.MatMul, new[] { attn, vh })[0];
            int ctxT = g.Node(OpCode.Transpose, new[] { ctx }, perm: new[] { 0, 2, 1, 3 })[0];
            int ctxF = g.Node(OpCode.Reshape, new[] { ctxT, shapeFlat })[0];
            int xm = g.Node(OpCode.Add, new[] { x, ctxF })[0];
            int ln2 = g.Node(OpCode.LayerNormalization, new[] { xm, ones, zeros })[0];
            int ff = g.Node(OpCode.Tanh, new[] { g.Node(OpCode.MatMul, new[] { ln2, g.InitF(Rand(rng, D * D), D, D) })[0] })[0];
            int ew = g.Node(OpCode.Gather, new[] { experts, expertIdx }, axis: 0)[0];
            ff = g.Node(OpCode.MatMul, new[] { ff, ew })[0];
            int h1 = g.Node(OpCode.Add, new[] { xm, ff })[0];
            g.Output("h1", h1);
            Tensor t = new MiniOnnxRunner(g.Build(), 1).Run(inputs)["h1"];

            double acc = 0;
            for (int r = 0; r < 3; r++) // 3 valid tokens
            {
                double ss = 0;
                for (int c = 0; c < D; c++) ss += (double)t.F![r * D + c] * t.F[r * D + c];
                acc += Math.Sqrt(ss);
            }
            return (float)(acc / 3);
        }

        /// <summary>Minimal .btsm v1 writer mirroring companion BTSM serializer (with exact liveness free-lists).</summary>
        internal sealed class GraphBuilder
        {
            private sealed class NodeSpec
            {
                public OpCode Op;
                public int[] Ins = Array.Empty<int>();
                public int[] Outs = Array.Empty<int>();
                public int? Axis;
                public int[]? Perm;
            }

            private int _nextSlot;
            private readonly List<(int Slot, DType Dt, string Name)> _inputs = new();
            private readonly List<(int Slot, string Name)> _outputs = new();
            private readonly List<(int Slot, DType Dt, int[] Shape, byte[] Raw)> _inits = new();
            private readonly List<NodeSpec> _nodes = new();

            public int Input(string name, DType dt)
            {
                int s = _nextSlot++;
                _inputs.Add((s, dt, name));
                return s;
            }

            public int InitF(float[] data, params int[] shape)
            {
                if (shape.Length == 0) shape = Array.Empty<int>();
                var raw = new byte[data.Length * 4];
                Buffer.BlockCopy(data, 0, raw, 0, raw.Length);
                int s = _nextSlot++;
                _inits.Add((s, DType.Float32, shape, raw));
                return s;
            }

            public int InitI(long[] data, params int[] shape)
            {
                var raw = new byte[data.Length * 8];
                Buffer.BlockCopy(data, 0, raw, 0, raw.Length);
                int s = _nextSlot++;
                _inits.Add((s, DType.Int64, shape, raw));
                return s;
            }

            public int[] Node(OpCode op, int[] ins, int nOut = 1, int? axis = null, int[]? perm = null)
            {
                var outs = new int[nOut];
                for (int i = 0; i < nOut; i++) outs[i] = _nextSlot++;
                _nodes.Add(new NodeSpec { Op = op, Ins = ins, Outs = outs, Axis = axis, Perm = perm });
                return outs;
            }

            public void Output(string name, int slot) => _outputs.Add((slot, name));

            public BtsmModel Build()
            {
                var keep = new HashSet<int>(_outputs.Select(o => o.Slot));
                foreach (var init in _inits) keep.Add(init.Slot);
                var lastUse = new Dictionary<int, int>();
                for (int ni = 0; ni < _nodes.Count; ni++)
                    foreach (int s in _nodes[ni].Ins) lastUse[s] = ni;

                using var ms = new MemoryStream();
                using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(Encoding.ASCII.GetBytes("BTSM"));
                    bw.Write(1u);
                    bw.Write((uint)_nextSlot);
                    bw.Write((uint)_inputs.Count);
                    bw.Write((uint)_outputs.Count);
                    bw.Write((uint)_inits.Count);
                    bw.Write((uint)_nodes.Count);
                    WriteStr(bw, "{}");
                    foreach (var (slot, dt, name) in _inputs)
                    {
                        bw.Write((uint)slot);
                        bw.Write((byte)dt);
                        WriteStr(bw, name);
                    }
                    foreach (var (slot, name) in _outputs)
                    {
                        bw.Write((uint)slot);
                        WriteStr(bw, name);
                    }
                    foreach (var (slot, dt, shape, raw) in _inits)
                    {
                        bw.Write((uint)slot);
                        bw.Write((byte)dt);
                        bw.Write((byte)0);
                        bw.Write((byte)shape.Length);
                        foreach (int d in shape) bw.Write((uint)d);
                        bw.Write((uint)raw.Length);
                        bw.Write(raw);
                    }
                    for (int ni = 0; ni < _nodes.Count; ni++)
                    {
                        NodeSpec n = _nodes[ni];
                        var free = n.Ins.Distinct().Where(s => !keep.Contains(s) && lastUse.TryGetValue(s, out int lu) && lu == ni).ToArray();
                        int nAttr = (n.Axis.HasValue ? 1 : 0) + (n.Perm != null ? 1 : 0);
                        bw.Write((byte)n.Op);
                        bw.Write((byte)n.Ins.Length);
                        bw.Write((byte)n.Outs.Length);
                        bw.Write((byte)nAttr);
                        bw.Write((byte)free.Length);
                        foreach (int s in n.Ins) bw.Write(s);
                        foreach (int s in n.Outs) bw.Write(s);
                        foreach (int s in free) bw.Write((uint)s);
                        if (n.Axis.HasValue)
                        {
                            WriteStr(bw, "axis");
                            bw.Write((byte)1);
                            bw.Write((long)n.Axis.Value);
                        }
                        if (n.Perm != null)
                        {
                            WriteStr(bw, "perm");
                            bw.Write((byte)4);
                            bw.Write((uint)n.Perm.Length);
                            foreach (int p in n.Perm) bw.Write((long)p);
                        }
                    }
                }
                ms.Position = 0;
                return BtsmModel.Load(ms);
            }

            private static void WriteStr(BinaryWriter bw, string s)
            {
                byte[] b = Encoding.UTF8.GetBytes(s);
                bw.Write((uint)b.Length);
                bw.Write(b);
            }
        }
    }
}
