using System.Text;
using BotTheSpire.PureCs;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class SketchAndSgptEdgeTests
{
    private static readonly Lazy<SketchClassifier> EmbeddedSketch = new(() =>
        SketchClassifier.LoadEmbedded()
        ?? throw new InvalidOperationException("Embedded sketch_cnn_v2.btsk resource missing from BotTheSpire.PureCs"));

    private static void AssertFinitePrediction(SketchPrediction pred)
    {
        Assert.True(pred.IsValid);
        Assert.True(float.IsFinite(pred.Top1Prob));
        Assert.True(float.IsFinite(pred.Top2Prob));
        Assert.InRange(pred.Top1Prob, 0f, 1f);
        Assert.InRange(pred.Top2Prob, 0f, 1f);
        Assert.True(pred.Top1Prob >= pred.Top2Prob);
        Assert.NotNull(pred.Logits);
        foreach (float lg in pred.Logits!)
            Assert.True(float.IsFinite(lg));
    }

    [Fact]
    public void SketchClassifier_EmbeddedModelLoadsV2WithClasses()
    {
        var clf = EmbeddedSketch.Value;
        Assert.Equal(2, clf.FormatVersion);
        Assert.True(clf.NumClasses >= 20);
        Assert.Equal(clf.NumClasses, clf.Classes.Count);
    }

    [Fact]
    public void SketchClassifier_NullEmptyAndZeroPointStrokes_ReturnDefaultWithoutThrowing()
    {
        var clf = EmbeddedSketch.Value;

        Assert.False(clf.Classify(null!).IsValid);
        Assert.False(clf.Classify(Array.Empty<IReadOnlyList<(float, float)>>()).IsValid);
        Assert.False(clf.Classify(new IReadOnlyList<(float, float)>[] { Array.Empty<(float, float)>() }).IsValid);
        Assert.False(clf.Classify(new IReadOnlyList<(float, float)>[] { null!, Array.Empty<(float, float)>() }).IsValid);
    }

    [Fact]
    public void SketchClassifier_SinglePointDot_ProducesFinitePrediction()
    {
        var clf = EmbeddedSketch.Value;
        var strokes = new IReadOnlyList<(float, float)>[]
        {
            new[] { (120f, 80f) },
        };

        var pred = clf.Classify(strokes, returnLogits: true);
        AssertFinitePrediction(pred);
    }

    [Fact]
    public void SketchClassifier_NaNAndInfinityCoordinates_NeverThrowOrProduceNaN()
    {
        var clf = EmbeddedSketch.Value;

        // All non-finite points -> cleanly returns default (no ink)
        var allBad = new IReadOnlyList<(float, float)>[]
        {
            new[] { (float.NaN, 10f), (float.PositiveInfinity, float.NegativeInfinity) },
        };
        Assert.False(clf.Classify(allBad).IsValid);

        // Mixed non-finite + valid stroke -> skips non-finite points cleanly and returns finite probs
        var mixed = new IReadOnlyList<(float, float)>[]
        {
            new[] { (float.NaN, 0f), (10f, 10f), (float.PositiveInfinity, 50f), (50f, 50f), (90f, 10f) },
        };
        var pred = clf.Classify(mixed, returnLogits: true);
        AssertFinitePrediction(pred);
    }

    [Fact]
    public void SketchClassifier_HugeCoordinates_ProducesFinitePrediction()
    {
        var clf = EmbeddedSketch.Value;
        var huge = new IReadOnlyList<(float, float)>[]
        {
            new[] { (-1e6f, -1e6f), (0f, 1e6f), (1e6f, -1e6f), (-1e6f, -1e6f) },
        };

        var pred = clf.Classify(huge, returnLogits: true);
        AssertFinitePrediction(pred);
    }

    [Fact]
    public void SketchClassifier_CorruptStream_ThrowsCleanly()
    {
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes("BAD!")))
            Assert.Throws<InvalidDataException>(() => SketchClassifier.Load(ms));

        byte[] badVer = new byte[12];
        Encoding.ASCII.GetBytes("BTSK").CopyTo(badVer, 0);
        badVer[4] = 99; // version 99
        using (var ms = new MemoryStream(badVer))
            Assert.Throws<NotSupportedException>(() => SketchClassifier.Load(ms));
    }

    [Fact]
    public void SpireGptRunner_CorruptOrTruncatedBytes_ThrowCleanly()
    {
        Assert.ThrowsAny<Exception>(() => SpireGptRunner.LoadFromBytes(Array.Empty<byte>()));
        Assert.ThrowsAny<Exception>(() => SpireGptRunner.LoadFromBytes(Encoding.ASCII.GetBytes("NOPE_NOT_SGTP")));
        Assert.ThrowsAny<Exception>(() => SpireGptRunner.LoadFromBytes(Encoding.ASCII.GetBytes("SGTP\x01\x00\x00\x00")));
    }

    [Fact]
    public void SgptTokenizer_ByteLevelBpe_RoundTripsUtf8MergesAndSpecialTokens()
    {
        var bs = new List<int>(256);
        for (int b = 33; b <= 126; b++) bs.Add(b);
        for (int b = 161; b <= 172; b++) bs.Add(b);
        for (int b = 174; b <= 255; b++) bs.Add(b);
        var cs = new List<int>(bs);
        int n = 0;
        for (int b = 0; b < 256; b++)
        {
            if (!bs.Contains(b)) { bs.Add(b); cs.Add(256 + n); n++; }
        }
        var byteToStr = new string[256];
        for (int i = 0; i < 256; i++) byteToStr[bs[i]] = ((char)cs[i]).ToString();

        var pieceList = new List<byte[]>();
        var typeList = new List<byte>();
        var symToId = new Dictionary<string, int>(StringComparer.Ordinal);
        int AddTok(string s, byte t = 0)
        {
            int id = pieceList.Count;
            pieceList.Add(Encoding.UTF8.GetBytes(s));
            typeList.Add(t);
            symToId[s] = id;
            return id;
        }

        for (int b = 0; b < 256; b++) AddTok(byteToStr[b], 0);
        int spMode = AddTok("<|mode:TUTOR|>", 1);
        int spImEnd = AddTok("<|im_end|>", 1);

        int idT = symToId["t"];
        int idH = symToId["h"];
        int idE = symToId["e"];
        int idSpace = symToId["\u0120"];
        int idTh = AddTok("th");
        int idThe = AddTok("the");
        int idSpThe = AddTok("\u0120the");

        var merges = new (uint Left, uint Right, uint Merged)[]
        {
            ((uint)idT, (uint)idH, (uint)idTh),
            ((uint)idTh, (uint)idE, (uint)idThe),
            ((uint)idSpace, (uint)idThe, (uint)idSpThe),
        };

        var tok = new SgptTokenizer(
            pieceList.ToArray(),
            typeList.ToArray(),
            merges,
            bosTokenId: -1,
            eosTokenId: spImEnd,
            padTokenId: -1,
            stopTokenIds: new[] { spImEnd });

        Assert.True(tok.IsByteLevelBpe);
        Assert.Contains(spImEnd, tok.StopTokenIds);

        string sample = "<|mode:TUTOR|>\nHold the line, Ironclad! Δpwin=+4.2pp";
        int[] encoded = tok.Encode(sample);
        Assert.Equal(spMode, encoded[0]);
        Assert.Contains(idSpThe, encoded);

        Assert.Equal(sample, tok.Decode(encoded, skipSpecialTokens: false));
        Assert.Equal("\nHold the line, Ironclad! Δpwin=+4.2pp", tok.Decode(encoded, skipSpecialTokens: true));
    }

    [Fact]
    public void SpireGptRunner_SyntheticModel_Step0BiasAndDeterminismAndCancelInvariants()
    {
        byte[] sgpt = BuildTinySyntheticSgpt(vocab: 32, hidden: 32, inter: 64, layers: 1, nHeads: 2, nKv: 1, headDim: 16, maxSeq: 32);
        using var runner = SpireGptRunner.LoadFromBytes(sgpt, "tiny-unit.sgpt", threads: 1);

        Assert.Equal(32, runner.Header.VocabSize);
        Assert.Equal(1, runner.Header.NumLayers);

        int[] prompt = { 3, 4, 5 };

        // 1. ForwardSequence produces finite logits
        float[] logits = runner.ForwardSequence(prompt);
        Assert.Equal(32, logits.Length);
        Assert.All(logits, x => Assert.True(float.IsFinite(x)));

        // 2. Greedy decode is 100% deterministic
        int[] g1 = runner.GenerateTokens(prompt, maxNewTokens: 6, temperature: 0.0f);
        int[] g2 = runner.GenerateTokens(prompt, maxNewTokens: 6, temperature: 0.0f);
        Assert.Equal(6, g1.Length);
        Assert.Equal(g1, g2);

        // 3. Seeded sampling is deterministic
        int[] s1 = runner.GenerateTokens(prompt, maxNewTokens: 6, temperature: 0.8f, topP: 0.9f, seed: 42);
        int[] s2 = runner.GenerateTokens(prompt, maxNewTokens: 6, temperature: 0.8f, topP: 0.9f, seed: 42);
        Assert.Equal(s1, s2);

        // 4. Step-0 bias steers step 0 without altering later steps when step 0 matches
        int forcedTok = g1[0] == 10 ? 11 : 10;
        int[] steered = runner.GenerateTokens(
            prompt,
            maxNewTokens: 6,
            temperature: 0.0f,
            step0LogitBiases: new Dictionary<int, float> { [forcedTok] = 1000f });
        Assert.Equal(forcedTok, steered[0]);

        // Boosting the already-selected greedy step-0 token leaves the ENTIRE sequence bit-identical
        int[] sameStep0 = runner.GenerateTokens(
            prompt,
            maxNewTokens: 6,
            temperature: 0.0f,
            step0LogitBiases: new Dictionary<int, float> { [g1[0]] = 50f });
        Assert.Equal(g1, sameStep0);

        // 5. Pre-cancelled token returns cleanly without throwing
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = runner.Generate("aaa", new SgptGenerateOptions { MaxNewTokens = 6 }, cts.Token);
        Assert.False(cancelled.Ok);
        Assert.True(cancelled.TimedOutOrCancelled);
    }

    private static byte[] BuildTinySyntheticSgpt(
        int vocab, int hidden, int inter, int layers, int nHeads, int nKv, int headDim, int maxSeq)
    {
        int kvDim = nKv * headDim;
        using var ms = new MemoryStream(64 * 1024);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        byte[] metaBytes = Encoding.UTF8.GetBytes("{\"model_name\":\"tiny-unit\",\"bos_token_id\":1,\"eos_token_id\":2,\"pad_token_id\":0,\"stop_token_ids\":[2]}");

        // Header (64 bytes)
        bw.Write(Encoding.ASCII.GetBytes("SGTP"));
        bw.Write(1u); // version
        bw.Write(1u); // arch
        bw.Write((uint)vocab);
        bw.Write((uint)hidden);
        bw.Write((uint)inter);
        bw.Write((uint)layers);
        bw.Write((uint)nHeads);
        bw.Write((uint)nKv);
        bw.Write((uint)headDim);
        bw.Write((uint)maxSeq);
        bw.Write(32u); // q_group_size
        bw.Write(10000.0f);
        bw.Write(1e-5f);
        bw.Write(1u); // FLAG_TIE_WORD_EMBEDDINGS
        bw.Write((uint)metaBytes.Length);
        bw.Write(metaBytes);
        PadTo32(bw, ms);

        // Vocab
        bw.Write((uint)vocab);
        bw.Write(0u); // merges
        for (int i = 0; i < vocab; i++)
        {
            string tok = i switch
            {
                0 => "<|pad|>",
                1 => "<|bos|>",
                2 => "<|im_end|>",
                _ => ((char)('a' + (i % 26))).ToString(),
            };
            byte[] pb = Encoding.UTF8.GetBytes(tok);
            bw.Write((ushort)pb.Length);
            bw.Write(0.0f);
            bw.Write((byte)(i <= 2 ? 1 : 0));
            bw.Write((byte)0);
            bw.Write(pb);
        }
        PadTo32(bw, ms);

        var specs = new List<(string Name, byte DType, int[] Shape, long NBytes)>();
        long Q4Bytes(int r, int c) => ((long)r * c / 32) * 18;
        long Q8Bytes(int r, int c) => ((long)r * c / 32) * 34;
        long F32Bytes(int n) => (long)n * 4;

        specs.Add(("model.embed_tokens.weight", (byte)SgptDType.Q8_0, new[] { vocab, hidden }, Q8Bytes(vocab, hidden)));
        specs.Add(("model.norm.weight", (byte)SgptDType.F32, new[] { hidden }, F32Bytes(hidden)));
        for (int l = 0; l < layers; l++)
        {
            string p = $"model.layers.{l}";
            specs.Add(($"{p}.input_layernorm.weight", (byte)SgptDType.F32, new[] { hidden }, F32Bytes(hidden)));
            specs.Add(($"{p}.post_attention_layernorm.weight", (byte)SgptDType.F32, new[] { hidden }, F32Bytes(hidden)));
            specs.Add(($"{p}.self_attn.q_proj.weight", (byte)SgptDType.Q4_0, new[] { hidden, hidden }, Q4Bytes(hidden, hidden)));
            specs.Add(($"{p}.self_attn.k_proj.weight", (byte)SgptDType.Q4_0, new[] { kvDim, hidden }, Q4Bytes(kvDim, hidden)));
            specs.Add(($"{p}.self_attn.v_proj.weight", (byte)SgptDType.Q4_0, new[] { kvDim, hidden }, Q4Bytes(kvDim, hidden)));
            specs.Add(($"{p}.self_attn.o_proj.weight", (byte)SgptDType.Q4_0, new[] { hidden, hidden }, Q4Bytes(hidden, hidden)));
            specs.Add(($"{p}.mlp.gate_proj.weight", (byte)SgptDType.Q4_0, new[] { inter, hidden }, Q4Bytes(inter, hidden)));
            specs.Add(($"{p}.mlp.up_proj.weight", (byte)SgptDType.Q4_0, new[] { inter, hidden }, Q4Bytes(inter, hidden)));
            specs.Add(($"{p}.mlp.down_proj.weight", (byte)SgptDType.Q4_0, new[] { hidden, inter }, Q4Bytes(hidden, inter)));
        }

        bw.Write((uint)specs.Count);
        long relOff = 0;
        var offsets = new long[specs.Count];
        for (int i = 0; i < specs.Count; i++)
        {
            long rem = relOff & 31;
            if (rem != 0) relOff += 32 - rem;
            offsets[i] = relOff;

            var s = specs[i];
            byte[] nb = Encoding.UTF8.GetBytes(s.Name);
            bw.Write((ushort)nb.Length);
            bw.Write(nb);
            bw.Write(s.DType);
            bw.Write((byte)s.Shape.Length);
            foreach (int dim in s.Shape) bw.Write((uint)dim);
            bw.Write((ulong)relOff);
            bw.Write((ulong)s.NBytes);
            relOff += s.NBytes;
        }
        PadTo32(bw, ms);

        // Deterministic non-zero tensor blob so logits vary across tokens
        long blobStart = ms.Position;
        var rng = new Random(1337);
        for (int i = 0; i < specs.Count; i++)
        {
            long target = blobStart + offsets[i];
            while (ms.Position < target) bw.Write((byte)0);

            var s = specs[i];
            if (s.DType == (byte)SgptDType.F32)
            {
                int count = (int)(s.NBytes / 4);
                for (int k = 0; k < count; k++) bw.Write(1.0f);
            }
            else if (s.DType == (byte)SgptDType.Q8_0)
            {
                int blocks = (int)(s.NBytes / 34);
                ushort scaleF16 = BitConverter.HalfToUInt16Bits((Half)0.05f);
                for (int b = 0; b < blocks; b++)
                {
                    bw.Write(scaleF16);
                    for (int k = 0; k < 32; k++) bw.Write((sbyte)rng.Next(-16, 17));
                }
            }
            else // Q4_0
            {
                int blocks = (int)(s.NBytes / 18);
                ushort scaleF16 = BitConverter.HalfToUInt16Bits((Half)0.04f);
                for (int b = 0; b < blocks; b++)
                {
                    bw.Write(scaleF16);
                    for (int k = 0; k < 16; k++) bw.Write((byte)((rng.Next(4, 12) << 4) | rng.Next(4, 12)));
                }
            }
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static void PadTo32(BinaryWriter bw, MemoryStream ms)
    {
        long rem = ms.Position & 31;
        if (rem != 0)
        {
            for (long i = 0; i < 32 - rem; i++) bw.Write((byte)0);
        }
    }
}
