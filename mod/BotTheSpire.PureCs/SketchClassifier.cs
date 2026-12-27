using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text;

namespace BotTheSpire.PureCs;

public readonly struct SketchPrediction
{
    public string Top1Label { get; init; }
    public float Top1Prob { get; init; }
    public string Top2Label { get; init; }
    public float Top2Prob { get; init; }
    public int Top1Index { get; init; }
    public int Top2Index { get; init; }
    public double InferMs { get; init; }
    public float[]? Logits { get; init; }

    public bool IsValid => !string.IsNullOrEmpty(Top1Label);
}

/// <summary>
/// Pure-C# SIMD QuickDraw Sketch Classifier supporting:
///   - BTSK v2 (default): ImageNet-pretrained MobileNetV3-Small (64x64x3 RGB Stroke-Order,
///     BN-folded INT8 per-output-channel weights, NHWC Vector&lt;float&gt; SIMD, &lt; 3 ms CPU, ~1.7 MB)
///   - BTSK v1 (legacy):  28x28x1 TinySketchCNN (FP16 folded weights)
///
/// Zero P/Invokes, zero unsafe blocks, pre-allocated scratch buffers (Steam Workshop safe).
/// Uses the exact analytical stroke rasterizer mirrored line-for-line in
/// companion Sketch-CNN v2 trainer so there is zero train/inference domain mismatch.
/// </summary>
public sealed class SketchClassifier
{
    // Legacy BTSK v1 rasterizer constants (28x28 grayscale)
    public const int GridSize = 28;
    private const float InnerSpanV1 = 22.0f;
    private const float HalfCenterV1 = 13.5f;
    private const float StrokeRadiusV1 = 1.15f;
    private const float AaWidthV1 = 0.85f;

    // BTSK v2 rasterizer constants (64x64x3 RGB stroke-order + endpoint/dot heatmap)
    public const int GridSizeV2 = 64;
    private const float InnerSpanV2 = 52.0f;
    private const float HalfCenterV2 = 32.0f;
    private const float StrokeRadiusV2 = 1.35f;
    private const float DotRadiusV2 = 1.95f;
    private const float DotLenThreshV2 = 4.5f;
    private const float AaWidthV2 = 0.90f;
    private const float DotArcWeightV2 = 4.0f;
    private const float EndpointSigmaV2 = 2.4f;
    private const float DotSigmaV2 = 2.8f;
    private const float EndpointCutoffV2 = 7.5f;
    private const float DotCutoffV2 = 8.5f;

    private const byte ActNone = 0;
    private const byte ActRelu = 1;
    private const byte ActHardSwish = 2;
    private const byte ActHardSigmoid = 3;

    private const string EmbeddedResourceV2Suffix = "sketch_cnn_v2.btsk";
    private const string EmbeddedResourceV1Suffix = "sketch_cnn.btsk";

    private sealed class ConvLayerV1
    {
        public int OutC;
        public int InC;
        public int KH;
        public int KW;
        public int Stride;
        public int Pad;
        public bool Pool2;
        public float[] Weights = Array.Empty<float>(); // [OutC, InC, KH, KW]
        public float[] Bias = Array.Empty<float>();    // [OutC]
    }

    private sealed class ConvLayerV2
    {
        public int OutC;
        public int InC;
        public int Groups;
        public int KH;
        public int KW;
        public int Stride;
        public int Pad;
        public byte Act;
        // Layout:
        //   - Pointwise 1x1 (Groups == 1, KH == 1, KW == 1): [OutC, InC]
        //   - Depthwise (Groups == InC == OutC):              [KH * KW, OutC] (contiguous C for SIMD!)
        //   - Standard kxk (Stem 3x3):                        [OutC, KH * KW * InC] (tap-major, IC-inner)
        public float[] Weights = Array.Empty<float>();
        public float[] Bias = Array.Empty<float>();
    }

    private sealed class LinearLayerV2
    {
        public int OutF;
        public int InF;
        public byte Act;
        public float[] Weights = Array.Empty<float>(); // [OutF, InF]
        public float[] Bias = Array.Empty<float>();    // [OutF]
    }

    private sealed class InvertedResidualBlockV2
    {
        public bool UseResidual;
        public ConvLayerV2? Expand;
        public ConvLayerV2 Depthwise = null!;
        public LinearLayerV2? SeFc1;
        public LinearLayerV2? SeFc2;
        public ConvLayerV2 Project = null!;
    }

    private readonly int _version;
    private readonly string[] _classes;

    // v1 model fields
    private readonly ConvLayerV1[]? _convsV1;
    private readonly int _fcOutV1;
    private readonly int _fcInV1;
    private readonly float[]? _fcWeightsV1;
    private readonly float[]? _fcBiasV1;

    // v2 model fields (MobileNetV3-Small)
    private readonly ConvLayerV2? _stemV2;
    private readonly InvertedResidualBlockV2[]? _blocksV2;
    private readonly ConvLayerV2? _headV2;
    private readonly LinearLayerV2? _fc1V2;
    private readonly LinearLayerV2? _fc2V2;

    // Pre-allocated scratch buffers (zero steady-state GC allocations per Classify call)
    private readonly object _lock = new object();
    private readonly float[] _raster;
    private readonly float[] _bufA;
    private readonly float[] _bufB;
    private readonly float[] _resBuf;
    private readonly float[] _feat;
    private readonly float[] _seMid;
    private readonly float[] _seScale;
    private readonly float[] _fc1Out;
    private readonly float[] _logits;
    private readonly float[] _probs;

    // Reusable rasterizer transform scratch (zero GC per Classify call)
    private float[] _tmpTx = new float[256];
    private float[] _tmpTy = new float[256];
    private int[] _tmpStrokeOffsets = new int[32];
    private int[] _tmpStrokeCounts = new int[32];
    private float[] _tmpStrokeLens = new float[32];

    private static readonly object _sharedLock = new object();
    private static SketchClassifier? _shared;
    private static bool _sharedAttempted;

    public IReadOnlyList<string> Classes => _classes;
    public int NumClasses => _classes.Length;
    public int FormatVersion => _version;

    // v1 constructor
    private SketchClassifier(
        string[] classes,
        ConvLayerV1[] convs,
        int fcOut,
        int fcIn,
        float[] fcWeights,
        float[] fcBias)
    {
        _version = 1;
        _classes = classes;
        _convsV1 = convs;
        _fcOutV1 = fcOut;
        _fcInV1 = fcIn;
        _fcWeightsV1 = fcWeights;
        _fcBiasV1 = fcBias;

        int maxAct = GridSize * GridSize;
        int curH = GridSize, curW = GridSize;
        for (int i = 0; i < convs.Length; i++)
        {
            ConvLayerV1 c = convs[i];
            int outH = (curH + 2 * c.Pad - c.KH) / c.Stride + 1;
            int outW = (curW + 2 * c.Pad - c.KW) / c.Stride + 1;
            int sz = c.OutC * outH * outW;
            if (sz > maxAct) maxAct = sz;
            curH = c.Pool2 ? outH / 2 : outH;
            curW = c.Pool2 ? outW / 2 : outW;
        }

        _raster = new float[GridSize * GridSize];
        _bufA = new float[maxAct];
        _bufB = new float[maxAct];
        _resBuf = Array.Empty<float>();
        _feat = new float[fcIn];
        _seMid = Array.Empty<float>();
        _seScale = Array.Empty<float>();
        _fc1Out = Array.Empty<float>();
        _logits = new float[fcOut];
        _probs = new float[fcOut];
    }

    // v2 constructor (MobileNetV3-Small)
    private SketchClassifier(
        string[] classes,
        ConvLayerV2 stem,
        InvertedResidualBlockV2[] blocks,
        ConvLayerV2 head,
        LinearLayerV2 fc1,
        LinearLayerV2 fc2)
    {
        _version = 2;
        _classes = classes;
        _stemV2 = stem;
        _blocksV2 = blocks;
        _headV2 = head;
        _fc1V2 = fc1;
        _fc2V2 = fc2;

        // Compute exact max activation buffer size across stem + all blocks + head
        int maxAct = GridSizeV2 * GridSizeV2 * 3;
        int maxC = stem.OutC;
        int maxSeMid = 0;

        int curH = (GridSizeV2 + 2 * stem.Pad - stem.KH) / stem.Stride + 1;
        int curW = (GridSizeV2 + 2 * stem.Pad - stem.KW) / stem.Stride + 1;
        maxAct = Math.Max(maxAct, curH * curW * stem.OutC);

        for (int i = 0; i < blocks.Length; i++)
        {
            InvertedResidualBlockV2 blk = blocks[i];
            if (blk.Expand != null)
            {
                maxAct = Math.Max(maxAct, curH * curW * blk.Expand.OutC);
                maxC = Math.Max(maxC, blk.Expand.OutC);
            }
            curH = (curH + 2 * blk.Depthwise.Pad - blk.Depthwise.KH) / blk.Depthwise.Stride + 1;
            curW = (curW + 2 * blk.Depthwise.Pad - blk.Depthwise.KW) / blk.Depthwise.Stride + 1;
            maxAct = Math.Max(maxAct, curH * curW * blk.Depthwise.OutC);
            maxC = Math.Max(maxC, blk.Depthwise.OutC);
            if (blk.SeFc1 != null)
            {
                maxSeMid = Math.Max(maxSeMid, blk.SeFc1.OutF);
            }
            maxAct = Math.Max(maxAct, curH * curW * blk.Project.OutC);
            maxC = Math.Max(maxC, blk.Project.OutC);
        }

        maxAct = Math.Max(maxAct, curH * curW * head.OutC);
        maxC = Math.Max(maxC, head.OutC);

        _raster = new float[GridSizeV2 * GridSizeV2 * 3];
        _bufA = new float[maxAct];
        _bufB = new float[maxAct];
        _resBuf = new float[maxAct];
        _feat = new float[maxC];
        _seMid = new float[Math.Max(16, maxSeMid)];
        _seScale = new float[maxC];
        _fc1Out = new float[fc1.OutF];
        _logits = new float[fc2.OutF];
        _probs = new float[fc2.OutF];
    }

    /// <summary>
    /// Lazily loads and caches the embedded QuickDraw Sketch-CNN model from assembly resources.
    /// Prefers BTSK v2 (sketch_cnn_v2.btsk) and falls back to v1 (sketch_cnn.btsk).
    /// Returns null safely if no embedded resource is present.
    /// </summary>
    public static SketchClassifier? TryGetShared()
    {
        if (_shared != null) return _shared;
        lock (_sharedLock)
        {
            if (_shared != null) return _shared;
            if (_sharedAttempted) return null;
            _sharedAttempted = true;
            try
            {
                _shared = LoadEmbedded();
            }
            catch
            {
                _shared = null;
            }
            return _shared;
        }
    }

    public static SketchClassifier? LoadEmbedded(Assembly? assembly = null)
    {
        Assembly asm = assembly ?? typeof(SketchClassifier).Assembly;
        string? resName = null;
        string[] names = asm.GetManifestResourceNames();
        for (int i = 0; i < names.Length; i++)
        {
            if (names[i].EndsWith(EmbeddedResourceV2Suffix, StringComparison.OrdinalIgnoreCase))
            {
                resName = names[i];
                break;
            }
        }
        if (resName == null)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i].EndsWith(EmbeddedResourceV1Suffix, StringComparison.OrdinalIgnoreCase))
                {
                    resName = names[i];
                    break;
                }
            }
        }
        if (resName == null) return null;
        using Stream? s = asm.GetManifestResourceStream(resName);
        if (s == null) return null;
        return Load(s);
    }

    public static SketchClassifier Load(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Load(fs);
    }

    public static SketchClassifier Load(Stream stream)
    {
        byte[] allBytes;
        using (var ms = new MemoryStream())
        {
            stream.CopyTo(ms);
            allBytes = ms.ToArray();
        }

        ReadOnlySpan<byte> data = allBytes;
        int pos = 0;
        if (data.Length < 12 || data[0] != (byte)'B' || data[1] != (byte)'T' || data[2] != (byte)'S' || data[3] != (byte)'K')
        {
            throw new InvalidDataException("Invalid BTSK sketch model header.");
        }
        pos += 4;

        ushort version = ReadU16(data, ref pos);
        if (version == 1)
        {
            return LoadV1(data, ref pos);
        }
        if (version == 2)
        {
            return LoadV2(data, ref pos);
        }
        throw new NotSupportedException($"Unsupported BTSK version {version}.");
    }

    private static SketchClassifier LoadV1(ReadOnlySpan<byte> data, ref int pos)
    {
        ushort numClasses = ReadU16(data, ref pos);
        ushort gridSize = ReadU16(data, ref pos);
        ushort numConvs = ReadU16(data, ref pos);
        if (gridSize != GridSize) throw new NotSupportedException($"Unsupported BTSK v1 grid size {gridSize}.");

        string[] classes = ReadClassNames(data, ref pos, numClasses);

        ConvLayerV1[] convs = new ConvLayerV1[numConvs];
        for (int i = 0; i < numConvs; i++)
        {
            ushort outC = ReadU16(data, ref pos);
            ushort inC = ReadU16(data, ref pos);
            byte kh = data[pos++];
            byte kw = data[pos++];
            byte stride = data[pos++];
            byte pad = data[pos++];
            byte pool2 = data[pos++];

            int wCount = outC * inC * kh * kw;
            float[] w = ReadFp16Array(data, ref pos, wCount);
            float[] b = ReadFp16Array(data, ref pos, outC);

            convs[i] = new ConvLayerV1
            {
                OutC = outC,
                InC = inC,
                KH = kh,
                KW = kw,
                Stride = stride,
                Pad = pad,
                Pool2 = pool2 != 0,
                Weights = w,
                Bias = b,
            };
        }

        ushort fcOut = ReadU16(data, ref pos);
        ushort fcIn = ReadU16(data, ref pos);
        float[] fcW = ReadFp16Array(data, ref pos, fcOut * fcIn);
        float[] fcB = ReadFp16Array(data, ref pos, fcOut);

        return new SketchClassifier(classes, convs, fcOut, fcIn, fcW, fcB);
    }

    private static SketchClassifier LoadV2(ReadOnlySpan<byte> data, ref int pos)
    {
        ushort numClasses = ReadU16(data, ref pos);
        ushort gridSize = ReadU16(data, ref pos);
        ushort inChannels = ReadU16(data, ref pos);
        ushort numBlocks = ReadU16(data, ref pos);
        if (gridSize != GridSizeV2 || inChannels != 3)
        {
            throw new NotSupportedException($"Unsupported BTSK v2 input {inChannels}x{gridSize}x{gridSize}.");
        }

        string[] classes = ReadClassNames(data, ref pos, numClasses);
        ConvLayerV2 stem = ReadConvV2(data, ref pos);

        var blocks = new InvertedResidualBlockV2[numBlocks];
        for (int bi = 0; bi < numBlocks; bi++)
        {
            byte flags = data[pos++];
            bool hasExpand = (flags & 1) != 0;
            bool hasSe = (flags & 2) != 0;
            bool useResidual = (flags & 4) != 0;

            ConvLayerV2? expand = hasExpand ? ReadConvV2(data, ref pos) : null;
            ConvLayerV2 dw = ReadConvV2(data, ref pos);
            LinearLayerV2? se1 = null;
            LinearLayerV2? se2 = null;
            if (hasSe)
            {
                se1 = ReadLinearV2(data, ref pos);
                se2 = ReadLinearV2(data, ref pos);
            }
            ConvLayerV2 proj = ReadConvV2(data, ref pos);

            blocks[bi] = new InvertedResidualBlockV2
            {
                UseResidual = useResidual,
                Expand = expand,
                Depthwise = dw,
                SeFc1 = se1,
                SeFc2 = se2,
                Project = proj,
            };
        }

        ConvLayerV2 head = ReadConvV2(data, ref pos);
        LinearLayerV2 fc1 = ReadLinearV2(data, ref pos);
        LinearLayerV2 fc2 = ReadLinearV2(data, ref pos);

        return new SketchClassifier(classes, stem, blocks, head, fc1, fc2);
    }

    private static string[] ReadClassNames(ReadOnlySpan<byte> data, ref int pos, int numClasses)
    {
        string[] classes = new string[numClasses];
        for (int i = 0; i < numClasses; i++)
        {
            byte len = data[pos++];
            classes[i] = Encoding.UTF8.GetString(data.Slice(pos, len));
            pos += len;
        }
        return classes;
    }

    private static ConvLayerV2 ReadConvV2(ReadOnlySpan<byte> data, ref int pos)
    {
        ushort outC = ReadU16(data, ref pos);
        ushort inC = ReadU16(data, ref pos);
        ushort groups = ReadU16(data, ref pos);
        byte kh = data[pos++];
        byte kw = data[pos++];
        byte stride = data[pos++];
        byte pad = data[pos++];
        byte act = data[pos++];

        float[] scales = ReadFp32Array(data, ref pos, outC);
        float[] bias = ReadFp32Array(data, ref pos, outC);

        int inPerG = inC / groups;
        int kSpatial = kh * kw;
        int perOut = inPerG * kSpatial;
        int totalW = outC * perOut;
        ReadOnlySpan<byte> qBytes = data.Slice(pos, totalW);
        pos += totalW;

        float[] weights = new float[totalW];
        if (groups == outC && inPerG == 1)
        {
            // Depthwise: transpose OIHW [OutC, 1, kH, kW] -> [kH * kW, OutC] for full-width SIMD over C!
            for (int oc = 0; oc < outC; oc++)
            {
                float s = scales[oc];
                int qOff = oc * kSpatial;
                for (int k = 0; k < kSpatial; k++)
                {
                    weights[k * outC + oc] = (sbyte)qBytes[qOff + k] * s;
                }
            }
        }
        else if (groups == 1 && kh == 1 && kw == 1)
        {
            // Pointwise 1x1: keep [OutC, InC] directly (matches NHWC [spatial, InC] SIMD dot!)
            for (int oc = 0; oc < outC; oc++)
            {
                float s = scales[oc];
                int off = oc * inC;
                for (int ic = 0; ic < inC; ic++)
                {
                    weights[off + ic] = (sbyte)qBytes[off + ic] * s;
                }
            }
        }
        else
        {
            // Standard kxk conv (e.g. Stem 3->16, 3x3): reorder [OutC, InC, kH, kW] -> [OutC, kH*kW, InC]
            for (int oc = 0; oc < outC; oc++)
            {
                float s = scales[oc];
                int qOc = oc * perOut;
                int dOc = oc * perOut;
                for (int ic = 0; ic < inPerG; ic++)
                {
                    int qIc = qOc + ic * kSpatial;
                    for (int k = 0; k < kSpatial; k++)
                    {
                        weights[dOc + k * inPerG + ic] = (sbyte)qBytes[qIc + k] * s;
                    }
                }
            }
        }

        return new ConvLayerV2
        {
            OutC = outC,
            InC = inC,
            Groups = groups,
            KH = kh,
            KW = kw,
            Stride = stride,
            Pad = pad,
            Act = act,
            Weights = weights,
            Bias = bias,
        };
    }

    private static LinearLayerV2 ReadLinearV2(ReadOnlySpan<byte> data, ref int pos)
    {
        ushort outF = ReadU16(data, ref pos);
        ushort inF = ReadU16(data, ref pos);
        byte act = data[pos++];

        float[] scales = ReadFp32Array(data, ref pos, outF);
        float[] bias = ReadFp32Array(data, ref pos, outF);

        int totalW = outF * inF;
        ReadOnlySpan<byte> qBytes = data.Slice(pos, totalW);
        pos += totalW;

        float[] weights = new float[totalW];
        for (int o = 0; o < outF; o++)
        {
            float s = scales[o];
            int off = o * inF;
            for (int k = 0; k < inF; k++)
            {
                weights[off + k] = (sbyte)qBytes[off + k] * s;
            }
        }

        return new LinearLayerV2
        {
            OutF = outF,
            InF = inF,
            Act = act,
            Weights = weights,
            Bias = bias,
        };
    }

    /// <summary>
    /// Classifies a multi-stroke polyline drawing (arbitrary 2D coordinates) into the trained classes.
    /// Thread-safe, zero-allocation steady-state (when returnLogits is false).
    /// </summary>
    public SketchPrediction Classify(
        IReadOnlyList<IReadOnlyList<(float X, float Y)>> strokes,
        bool returnLogits = false)
    {
        if (strokes == null || strokes.Count == 0)
        {
            return default;
        }

        lock (_lock)
        {
            long t0 = Stopwatch.GetTimestamp();

            int numClasses;
            if (_version == 2)
            {
                if (!RasterizeStrokesV2Internal(strokes, _raster))
                {
                    return default;
                }
                RunForwardV2();
                numClasses = _fc2V2!.OutF;
            }
            else
            {
                if (!RasterizeStrokes(strokes, _raster))
                {
                    return default;
                }
                RunForwardV1();
                numClasses = _fcOutV1;
            }

            // Softmax + top-2
            float maxLogit = float.NegativeInfinity;
            for (int o = 0; o < numClasses; o++)
            {
                if (_logits[o] > maxLogit) maxLogit = _logits[o];
            }

            float expSum = 0f;
            for (int o = 0; o < numClasses; o++)
            {
                float e = MathF.Exp(_logits[o] - maxLogit);
                _probs[o] = e;
                expSum += e;
            }
            float invSum = expSum > 0f ? (1.0f / expSum) : 0f;

            int top1 = 0, top2 = numClasses > 1 ? 1 : 0;
            float p1 = -1f, p2 = -1f;
            for (int o = 0; o < numClasses; o++)
            {
                float p = _probs[o] * invSum;
                if (p > p1)
                {
                    p2 = p1;
                    top2 = top1;
                    p1 = p;
                    top1 = o;
                }
                else if (p > p2)
                {
                    p2 = p;
                    top2 = o;
                }
            }

            double inferMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            float[]? logitsCopy = null;
            if (returnLogits)
            {
                logitsCopy = new float[numClasses];
                Array.Copy(_logits, logitsCopy, numClasses);
            }

            return new SketchPrediction
            {
                Top1Label = _classes[top1],
                Top1Prob = p1,
                Top2Label = _classes[top2],
                Top2Prob = p2,
                Top1Index = top1,
                Top2Index = top2,
                InferMs = inferMs,
                Logits = logitsCopy,
            };
        }
    }

    // =========================================================================
    //  BTSK v2 Forward Pass (MobileNetV3-Small, NHWC Vector<float> SIMD)
    // =========================================================================

    private void RunForwardV2()
    {
        ConvLayerV2 stem = _stemV2!;
        InvertedResidualBlockV2[] blocks = _blocksV2!;
        ConvLayerV2 head = _headV2!;
        LinearLayerV2 fc1 = _fc1V2!;
        LinearLayerV2 fc2 = _fc2V2!;

        // 1. Stem Conv (64x64x3 -> 32x32x16, k=3, s=2, p=1, HardSwish)
        int curH = (GridSizeV2 + 2 * stem.Pad - stem.KH) / stem.Stride + 1;
        int curW = (GridSizeV2 + 2 * stem.Pad - stem.KW) / stem.Stride + 1;
        RunStandardConvNhwc(_raster, GridSizeV2, GridSizeV2, stem, _bufA, curH, curW);

        float[] cur = _bufA;
        float[] nxt = _bufB;
        int curC = stem.OutC;

        // 2. 11 MobileNetV3 InvertedResidual Blocks
        for (int bi = 0; bi < blocks.Length; bi++)
        {
            InvertedResidualBlockV2 blk = blocks[bi];
            int inLen = curH * curW * curC;
            if (blk.UseResidual)
            {
                Array.Copy(cur, 0, _resBuf, 0, inLen);
            }

            // Optional 1x1 Expand
            if (blk.Expand != null)
            {
                RunPointwise1x1Nhwc(cur, curH * curW, blk.Expand, nxt);
                (cur, nxt) = (nxt, cur);
                curC = blk.Expand.OutC;
            }

            // Depthwise kxk (3x3 or 5x5)
            int outH = (curH + 2 * blk.Depthwise.Pad - blk.Depthwise.KH) / blk.Depthwise.Stride + 1;
            int outW = (curW + 2 * blk.Depthwise.Pad - blk.Depthwise.KW) / blk.Depthwise.Stride + 1;
            RunDepthwiseConvNhwc(cur, curH, curW, blk.Depthwise, nxt, outH, outW);
            (cur, nxt) = (nxt, cur);
            curH = outH;
            curW = outW;
            curC = blk.Depthwise.OutC;

            // Optional Squeeze-Excite (GlobalAvgPool -> FC1+ReLU -> FC2+HardSigmoid -> channel mul)
            if (blk.SeFc1 != null && blk.SeFc2 != null)
            {
                int spatial = curH * curW;
                RunGlobalAvgPoolNhwc(cur, spatial, curC, _feat);
                RunLinearSimd(_feat, blk.SeFc1, _seMid);
                RunLinearSimd(_seMid, blk.SeFc2, _seScale);
                ApplyChannelScaleInPlaceNhwc(cur, spatial, curC, _seScale);
            }

            // 1x1 Project (linear)
            RunPointwise1x1Nhwc(cur, curH * curW, blk.Project, nxt);
            (cur, nxt) = (nxt, cur);
            curC = blk.Project.OutC;

            // Optional Residual Add
            if (blk.UseResidual)
            {
                AddInPlaceSimd(cur, _resBuf, curH * curW * curC);
            }
        }

        // 3. Head 1x1 Conv (96 -> 576, HardSwish)
        RunPointwise1x1Nhwc(cur, curH * curW, head, nxt);
        (cur, nxt) = (nxt, cur);
        curC = head.OutC;

        // 4. GlobalAvgPool (2x2x576 -> 576) + Classifier Linear (576 -> 1024 -> NumClasses)
        RunGlobalAvgPoolNhwc(cur, curH * curW, curC, _feat);
        RunLinearSimd(_feat, fc1, _fc1Out);
        RunLinearSimd(_fc1Out, fc2, _logits);
    }

    private static void RunStandardConvNhwc(
        float[] src, int inH, int inW,
        ConvLayerV2 conv,
        float[] dst, int outH, int outW)
    {
        int inC = conv.InC;
        int outC = conv.OutC;
        int kh = conv.KH;
        int kw = conv.KW;
        int stride = conv.Stride;
        int pad = conv.Pad;
        int kSpatial = kh * kw;
        int perOut = kSpatial * inC;
        float[] w = conv.Weights;
        float[] b = conv.Bias;
        byte act = conv.Act;

        for (int oy = 0; oy < outH; oy++)
        {
            int iy0 = oy * stride - pad;
            for (int ox = 0; ox < outW; ox++)
            {
                int ix0 = ox * stride - pad;
                int dBase = (oy * outW + ox) * outC;

                for (int oc = 0; oc < outC; oc++)
                {
                    float acc = b[oc];
                    int wOc = oc * perOut;

                    for (int ky = 0; ky < kh; ky++)
                    {
                        int iy = iy0 + ky;
                        if ((uint)iy >= (uint)inH) continue;
                        int sRow = iy * inW;
                        int kRow = ky * kw;

                        for (int kx = 0; kx < kw; kx++)
                        {
                            int ix = ix0 + kx;
                            if ((uint)ix >= (uint)inW) continue;
                            int sOff = (sRow + ix) * inC;
                            int wOff = wOc + (kRow + kx) * inC;
                            for (int ic = 0; ic < inC; ic++)
                            {
                                acc += src[sOff + ic] * w[wOff + ic];
                            }
                        }
                    }

                    dst[dBase + oc] = ApplyActScalar(acc, act);
                }
            }
        }
    }

    private static void RunDepthwiseConvNhwc(
        float[] src, int inH, int inW,
        ConvLayerV2 conv,
        float[] dst, int outH, int outW)
    {
        int c = conv.OutC;
        int kh = conv.KH;
        int kw = conv.KW;
        int stride = conv.Stride;
        int pad = conv.Pad;
        float[] w = conv.Weights; // [kH * kW, C]
        float[] b = conv.Bias;
        byte act = conv.Act;
        int vecLen = Vector<float>.Count;

        for (int oy = 0; oy < outH; oy++)
        {
            int iy0 = oy * stride - pad;
            for (int ox = 0; ox < outW; ox++)
            {
                int ix0 = ox * stride - pad;
                int dBase = (oy * outW + ox) * c;

                // Seed output pixel with bias
                Array.Copy(b, 0, dst, dBase, c);

                for (int ky = 0; ky < kh; ky++)
                {
                    int iy = iy0 + ky;
                    if ((uint)iy >= (uint)inH) continue;
                    int sRow = iy * inW;
                    int kRow = ky * kw;

                    for (int kx = 0; kx < kw; kx++)
                    {
                        int ix = ix0 + kx;
                        if ((uint)ix >= (uint)inW) continue;

                        int sOff = (sRow + ix) * c;
                        int wOff = (kRow + kx) * c;

                        int ch = 0;
                        for (; ch <= c - vecLen; ch += vecLen)
                        {
                            var vd = new Vector<float>(dst, dBase + ch);
                            var vs = new Vector<float>(src, sOff + ch);
                            var vw = new Vector<float>(w, wOff + ch);
                            (vd + vs * vw).CopyTo(dst, dBase + ch);
                        }
                        for (; ch < c; ch++)
                        {
                            dst[dBase + ch] += src[sOff + ch] * w[wOff + ch];
                        }
                    }
                }

                ApplyActInPlaceSimd(dst, dBase, c, act);
            }
        }
    }

    private static void RunPointwise1x1Nhwc(
        float[] src, int spatial,
        ConvLayerV2 conv,
        float[] dst)
    {
        int inC = conv.InC;
        int outC = conv.OutC;
        float[] w = conv.Weights; // [OutC, InC]
        float[] b = conv.Bias;
        byte act = conv.Act;
        int vecLen = Vector<float>.Count;

        for (int p = 0; p < spatial; p++)
        {
            int sBase = p * inC;
            int dBase = p * outC;

            int oc = 0;
            // 4-way unrolled output channels to reuse src[sBase..] in SIMD registers
            for (; oc <= outC - 4; oc += 4)
            {
                int w0 = oc * inC;
                int w1 = w0 + inC;
                int w2 = w1 + inC;
                int w3 = w2 + inC;

                var v0 = Vector<float>.Zero;
                var v1 = Vector<float>.Zero;
                var v2 = Vector<float>.Zero;
                var v3 = Vector<float>.Zero;

                int ic = 0;
                for (; ic <= inC - vecLen; ic += vecLen)
                {
                    var vx = new Vector<float>(src, sBase + ic);
                    v0 += vx * new Vector<float>(w, w0 + ic);
                    v1 += vx * new Vector<float>(w, w1 + ic);
                    v2 += vx * new Vector<float>(w, w2 + ic);
                    v3 += vx * new Vector<float>(w, w3 + ic);
                }

                float a0 = b[oc + 0] + Vector.Sum(v0);
                float a1 = b[oc + 1] + Vector.Sum(v1);
                float a2 = b[oc + 2] + Vector.Sum(v2);
                float a3 = b[oc + 3] + Vector.Sum(v3);

                for (; ic < inC; ic++)
                {
                    float x = src[sBase + ic];
                    a0 += x * w[w0 + ic];
                    a1 += x * w[w1 + ic];
                    a2 += x * w[w2 + ic];
                    a3 += x * w[w3 + ic];
                }

                dst[dBase + oc + 0] = ApplyActScalar(a0, act);
                dst[dBase + oc + 1] = ApplyActScalar(a1, act);
                dst[dBase + oc + 2] = ApplyActScalar(a2, act);
                dst[dBase + oc + 3] = ApplyActScalar(a3, act);
            }

            for (; oc < outC; oc++)
            {
                int wOff = oc * inC;
                var v = Vector<float>.Zero;
                int ic = 0;
                for (; ic <= inC - vecLen; ic += vecLen)
                {
                    v += new Vector<float>(src, sBase + ic) * new Vector<float>(w, wOff + ic);
                }
                float acc = b[oc] + Vector.Sum(v);
                for (; ic < inC; ic++)
                {
                    acc += src[sBase + ic] * w[wOff + ic];
                }
                dst[dBase + oc] = ApplyActScalar(acc, act);
            }
        }
    }

    private static void RunGlobalAvgPoolNhwc(float[] src, int spatial, int c, float[] dst)
    {
        Array.Clear(dst, 0, c);
        int vecLen = Vector<float>.Count;

        for (int p = 0; p < spatial; p++)
        {
            int sBase = p * c;
            int ch = 0;
            for (; ch <= c - vecLen; ch += vecLen)
            {
                var vd = new Vector<float>(dst, ch);
                var vs = new Vector<float>(src, sBase + ch);
                (vd + vs).CopyTo(dst, ch);
            }
            for (; ch < c; ch++)
            {
                dst[ch] += src[sBase + ch];
            }
        }

        float inv = 1.0f / spatial;
        var vInv = new Vector<float>(inv);
        int i = 0;
        for (; i <= c - vecLen; i += vecLen)
        {
            (new Vector<float>(dst, i) * vInv).CopyTo(dst, i);
        }
        for (; i < c; i++)
        {
            dst[i] *= inv;
        }
    }

    private static void ApplyChannelScaleInPlaceNhwc(float[] buf, int spatial, int c, float[] scale)
    {
        int vecLen = Vector<float>.Count;
        for (int p = 0; p < spatial; p++)
        {
            int off = p * c;
            int ch = 0;
            for (; ch <= c - vecLen; ch += vecLen)
            {
                var vx = new Vector<float>(buf, off + ch);
                var vs = new Vector<float>(scale, ch);
                (vx * vs).CopyTo(buf, off + ch);
            }
            for (; ch < c; ch++)
            {
                buf[off + ch] *= scale[ch];
            }
        }
    }

    private static void AddInPlaceSimd(float[] dst, float[] addend, int count)
    {
        int vecLen = Vector<float>.Count;
        int i = 0;
        for (; i <= count - vecLen; i += vecLen)
        {
            (new Vector<float>(dst, i) + new Vector<float>(addend, i)).CopyTo(dst, i);
        }
        for (; i < count; i++)
        {
            dst[i] += addend[i];
        }
    }

    private static void RunLinearSimd(float[] src, LinearLayerV2 lin, float[] dst)
    {
        int inF = lin.InF;
        int outF = lin.OutF;
        float[] w = lin.Weights;
        float[] b = lin.Bias;
        byte act = lin.Act;
        int vecLen = Vector<float>.Count;

        int o = 0;
        for (; o <= outF - 4; o += 4)
        {
            int w0 = o * inF;
            int w1 = w0 + inF;
            int w2 = w1 + inF;
            int w3 = w2 + inF;

            var v0 = Vector<float>.Zero;
            var v1 = Vector<float>.Zero;
            var v2 = Vector<float>.Zero;
            var v3 = Vector<float>.Zero;

            int k = 0;
            for (; k <= inF - vecLen; k += vecLen)
            {
                var vx = new Vector<float>(src, k);
                v0 += vx * new Vector<float>(w, w0 + k);
                v1 += vx * new Vector<float>(w, w1 + k);
                v2 += vx * new Vector<float>(w, w2 + k);
                v3 += vx * new Vector<float>(w, w3 + k);
            }

            float a0 = b[o + 0] + Vector.Sum(v0);
            float a1 = b[o + 1] + Vector.Sum(v1);
            float a2 = b[o + 2] + Vector.Sum(v2);
            float a3 = b[o + 3] + Vector.Sum(v3);

            for (; k < inF; k++)
            {
                float x = src[k];
                a0 += x * w[w0 + k];
                a1 += x * w[w1 + k];
                a2 += x * w[w2 + k];
                a3 += x * w[w3 + k];
            }

            dst[o + 0] = ApplyActScalar(a0, act);
            dst[o + 1] = ApplyActScalar(a1, act);
            dst[o + 2] = ApplyActScalar(a2, act);
            dst[o + 3] = ApplyActScalar(a3, act);
        }

        for (; o < outF; o++)
        {
            int wOff = o * inF;
            var v = Vector<float>.Zero;
            int k = 0;
            for (; k <= inF - vecLen; k += vecLen)
            {
                v += new Vector<float>(src, k) * new Vector<float>(w, wOff + k);
            }
            float acc = b[o] + Vector.Sum(v);
            for (; k < inF; k++)
            {
                acc += src[k] * w[wOff + k];
            }
            dst[o] = ApplyActScalar(acc, act);
        }
    }

    private static float ApplyActScalar(float x, byte act)
    {
        if (act == ActRelu) return x > 0f ? x : 0f;
        if (act == ActHardSwish)
        {
            float c = x + 3f;
            if (c < 0f) c = 0f;
            else if (c > 6f) c = 6f;
            return x * c * (1f / 6f);
        }
        if (act == ActHardSigmoid)
        {
            float c = x + 3f;
            if (c < 0f) c = 0f;
            else if (c > 6f) c = 6f;
            return c * (1f / 6f);
        }
        return x;
    }

    private static void ApplyActInPlaceSimd(float[] buf, int offset, int count, byte act)
    {
        if (act == ActNone) return;
        int vecLen = Vector<float>.Count;
        int i = 0;
        if (act == ActRelu)
        {
            var zero = Vector<float>.Zero;
            for (; i <= count - vecLen; i += vecLen)
            {
                Vector.Max(new Vector<float>(buf, offset + i), zero).CopyTo(buf, offset + i);
            }
            for (; i < count; i++)
            {
                if (buf[offset + i] < 0f) buf[offset + i] = 0f;
            }
        }
        else if (act == ActHardSwish)
        {
            var v0 = Vector<float>.Zero;
            var v3 = new Vector<float>(3f);
            var v6 = new Vector<float>(6f);
            var vInv6 = new Vector<float>(1f / 6f);
            for (; i <= count - vecLen; i += vecLen)
            {
                var vx = new Vector<float>(buf, offset + i);
                var vc = Vector.Min(Vector.Max(vx + v3, v0), v6);
                (vx * vc * vInv6).CopyTo(buf, offset + i);
            }
            for (; i < count; i++)
            {
                buf[offset + i] = ApplyActScalar(buf[offset + i], ActHardSwish);
            }
        }
        else
        {
            for (; i < count; i++)
            {
                buf[offset + i] = ApplyActScalar(buf[offset + i], act);
            }
        }
    }

    // =========================================================================
    //  Exact Shared 64x64x3 RGB Stroke-Order Rasterizer (BTSK v2, NHWC)
    // =========================================================================

    /// <summary>
    /// Exact analytical 64x64x3 RGB stroke-order rasterizer (NHWC: [py * 64 + px] * 3 + ch)
    /// matching companion Sketch-CNN v2 trainer line-for-line:
    ///   ch 0 (R): Chronological stroke progress (0.25 -&gt; 1.0)
    ///   ch 1 (G): Crisp anti-aliased ink intensity (0..1), with boosted radius for tiny dots (? / !)
    ///   ch 2 (B): Stroke start/end &amp; isolated short-dot Gaussian heatmap (0..1)
    /// </summary>
    public static bool RasterizeStrokesV2(
        IReadOnlyList<IReadOnlyList<(float X, float Y)>> strokes,
        float[] dst64x64x3Nhwc)
    {
        int totalPts = 0;
        for (int s = 0; s < strokes.Count; s++)
        {
            var st = strokes[s];
            if (st != null) totalPts += st.Count;
        }
        float[] tx = new float[Math.Max(1, totalPts)];
        float[] ty = new float[Math.Max(1, totalPts)];
        int[] offsets = new int[Math.Max(1, strokes.Count)];
        int[] counts = new int[Math.Max(1, strokes.Count)];
        float[] lens = new float[Math.Max(1, strokes.Count)];
        return RasterizeStrokesV2Core(strokes, dst64x64x3Nhwc, tx, ty, offsets, counts, lens);
    }

    private bool RasterizeStrokesV2Internal(
        IReadOnlyList<IReadOnlyList<(float X, float Y)>> strokes,
        float[] dst64x64x3Nhwc)
    {
        int totalPts = 0;
        for (int s = 0; s < strokes.Count; s++)
        {
            var st = strokes[s];
            if (st != null) totalPts += st.Count;
        }
        if (totalPts > _tmpTx.Length)
        {
            int cap = Math.Max(totalPts, _tmpTx.Length * 2);
            _tmpTx = new float[cap];
            _tmpTy = new float[cap];
        }
        if (strokes.Count > _tmpStrokeOffsets.Length)
        {
            int cap = Math.Max(strokes.Count, _tmpStrokeOffsets.Length * 2);
            _tmpStrokeOffsets = new int[cap];
            _tmpStrokeCounts = new int[cap];
            _tmpStrokeLens = new float[cap];
        }
        return RasterizeStrokesV2Core(
            strokes, dst64x64x3Nhwc,
            _tmpTx, _tmpTy, _tmpStrokeOffsets, _tmpStrokeCounts, _tmpStrokeLens);
    }

    private static bool RasterizeStrokesV2Core(
        IReadOnlyList<IReadOnlyList<(float X, float Y)>> strokes,
        float[] dstNhwc,
        float[] txBuf,
        float[] tyBuf,
        int[] stOffsets,
        int[] stCounts,
        float[] stLens)
    {
        Array.Clear(dstNhwc, 0, GridSizeV2 * GridSizeV2 * 3);

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        bool hasPt = false;

        for (int s = 0; s < strokes.Count; s++)
        {
            var st = strokes[s];
            if (st == null) continue;
            for (int i = 0; i < st.Count; i++)
            {
                float x = st[i].X;
                float y = st[i].Y;
                if (!float.IsFinite(x) || !float.IsFinite(y)) continue;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
                hasPt = true;
            }
        }
        if (!hasPt) return false;

        float span = MathF.Max(maxX - minX, maxY - minY);
        if (span < 1e-3f) span = 1.0f;
        float cx = 0.5f * (minX + maxX);
        float cy = 0.5f * (minY + maxY);
        float scale = InnerSpanV2 / span;

        // Transform strokes & compute chronological arc weights
        int validStrokes = 0;
        int ptCursor = 0;
        float totalW = 0f;

        for (int s = 0; s < strokes.Count; s++)
        {
            var st = strokes[s];
            if (st == null || st.Count == 0) continue;
            int off = ptCursor;
            for (int i = 0; i < st.Count; i++)
            {
                float x = st[i].X;
                float y = st[i].Y;
                if (!float.IsFinite(x) || !float.IsFinite(y)) continue;
                txBuf[ptCursor] = (x - cx) * scale + HalfCenterV2;
                tyBuf[ptCursor] = (y - cy) * scale + HalfCenterV2;
                ptCursor++;
            }
            int cnt = ptCursor - off;
            if (cnt == 0) continue;

            float slen = 0f;
            for (int i = 0; i < cnt - 1; i++)
            {
                float dx = txBuf[off + i + 1] - txBuf[off + i];
                float dy = tyBuf[off + i + 1] - tyBuf[off + i];
                slen += MathF.Sqrt(dx * dx + dy * dy);
            }

            stOffsets[validStrokes] = off;
            stCounts[validStrokes] = cnt;
            stLens[validStrokes] = slen;
            validStrokes++;
            totalW += slen >= DotArcWeightV2 ? slen : DotArcWeightV2;
        }

        if (validStrokes == 0) return false;
        if (totalW < 1e-6f) totalW = 1.0f;

        float invAa = 1.0f / AaWidthV2;
        float inv2s2Ep = 0.5f / (EndpointSigmaV2 * EndpointSigmaV2);
        float inv2s2Dot = 0.5f / (DotSigmaV2 * DotSigmaV2);
        float cumW = 0f;

        for (int si = 0; si < validStrokes; si++)
        {
            int off = stOffsets[si];
            int n = stCounts[si];
            float slen = stLens[si];
            bool isDot = slen < DotLenThreshV2;
            float rad = isDot ? DotRadiusV2 : StrokeRadiusV2;
            float rPad = rad + 0.5f * AaWidthV2;
            float strokeW = slen >= DotArcWeightV2 ? slen : DotArcWeightV2;

            // 1. Segments -> Channel 0 (R progress) & Channel 1 (G ink)
            int segCount = n == 1 ? 1 : (n - 1);
            float segScale = slen > 1e-6f ? (strokeW / slen) : (strokeW / segCount);

            for (int i = 0; i < segCount; i++)
            {
                float x0 = txBuf[off + i];
                float y0 = tyBuf[off + i];
                float x1 = n == 1 ? x0 : txBuf[off + i + 1];
                float y1 = n == 1 ? y0 : tyBuf[off + i + 1];
                float dx = x1 - x0;
                float dy = y1 - y0;
                float segLenSq = dx * dx + dy * dy;
                float sw = n == 1
                    ? strokeW
                    : (slen > 1e-6f ? MathF.Sqrt(segLenSq) * segScale : segScale);

                float midFrac = (cumW + 0.5f * sw) / totalW;
                if (midFrac < 0f) midFrac = 0f;
                else if (midFrac > 1f) midFrac = 1f;
                float prog = 0.25f + 0.75f * midFrac;
                cumW += sw;

                int bx0 = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, x1) - rPad));
                int bx1 = Math.Min(GridSizeV2 - 1, (int)MathF.Ceiling(MathF.Max(x0, x1) + rPad));
                int by0 = Math.Max(0, (int)MathF.Floor(MathF.Min(y0, y1) - rPad));
                int by1 = Math.Min(GridSizeV2 - 1, (int)MathF.Ceiling(MathF.Max(y0, y1) + rPad));

                for (int py = by0; py <= by1; py++)
                {
                    float cyP = py + 0.5f;
                    int rowBase = py * GridSizeV2;
                    for (int px = bx0; px <= bx1; px++)
                    {
                        float cxP = px + 0.5f;
                        float qx, qy;
                        if (segLenSq > 1e-8f)
                        {
                            float t = ((cxP - x0) * dx + (cyP - y0) * dy) / segLenSq;
                            if (t < 0f) t = 0f;
                            else if (t > 1f) t = 1f;
                            qx = x0 + t * dx;
                            qy = y0 + t * dy;
                        }
                        else
                        {
                            qx = x0;
                            qy = y0;
                        }

                        float ddx = cxP - qx;
                        float ddy = cyP - qy;
                        float d = MathF.Sqrt(ddx * ddx + ddy * ddy);
                        float cov = (rad - d) * invAa + 0.5f;
                        if (cov > 0f)
                        {
                            if (cov > 1f) cov = 1f;
                            int pixIdx = (rowBase + px) * 3;
                            if (cov > dstNhwc[pixIdx + 1]) dstNhwc[pixIdx + 1] = cov;
                            float vr = cov * prog;
                            if (vr > dstNhwc[pixIdx]) dstNhwc[pixIdx] = vr;
                        }
                    }
                }
            }

            // 2. Channel 2 (B): Stroke start/end & isolated short-dot blobs
            if (isDot)
            {
                float mx = 0f, my = 0f;
                for (int i = 0; i < n; i++)
                {
                    mx += txBuf[off + i];
                    my += tyBuf[off + i];
                }
                SplatGaussianBlobB(dstNhwc, mx / n, my / n, 1.0f, DotCutoffV2, inv2s2Dot);
            }
            else
            {
                SplatGaussianBlobB(dstNhwc, txBuf[off], tyBuf[off], 0.85f, EndpointCutoffV2, inv2s2Ep);
                SplatGaussianBlobB(dstNhwc, txBuf[off + n - 1], tyBuf[off + n - 1], 1.00f, EndpointCutoffV2, inv2s2Ep);
            }
        }

        return true;
    }

    private static void SplatGaussianBlobB(
        float[] dstNhwc, float bx, float by, float amp, float cutoff, float inv2s2)
    {
        int x0 = Math.Max(0, (int)MathF.Floor(bx - cutoff));
        int x1 = Math.Min(GridSizeV2 - 1, (int)MathF.Ceiling(bx + cutoff));
        int y0 = Math.Max(0, (int)MathF.Floor(by - cutoff));
        int y1 = Math.Min(GridSizeV2 - 1, (int)MathF.Ceiling(by + cutoff));

        for (int py = y0; py <= y1; py++)
        {
            float dy = (py + 0.5f) - by;
            float dy2 = dy * dy;
            int rowBase = py * GridSizeV2;
            for (int px = x0; px <= x1; px++)
            {
                float dx = (px + 0.5f) - bx;
                float val = amp * MathF.Exp(-(dx * dx + dy2) * inv2s2);
                int idx = (rowBase + px) * 3 + 2;
                if (val > dstNhwc[idx]) dstNhwc[idx] = val;
            }
        }
    }

    // =========================================================================
    //  Legacy BTSK v1 Forward Pass & 28x28 Rasterizer (Backward Compatible)
    // =========================================================================

    private void RunForwardV1()
    {
        ConvLayerV1[] convs = _convsV1!;
        float[] fcWeights = _fcWeightsV1!;
        float[] fcBias = _fcBiasV1!;

        Array.Copy(_raster, 0, _bufA, 0, GridSize * GridSize);
        float[] cur = _bufA;
        float[] nxt = _bufB;
        int curC = 1;
        int curH = GridSize;
        int curW = GridSize;

        for (int li = 0; li < convs.Length; li++)
        {
            ConvLayerV1 conv = convs[li];
            int outH = (curH + 2 * conv.Pad - conv.KH) / conv.Stride + 1;
            int outW = (curW + 2 * conv.Pad - conv.KW) / conv.Stride + 1;

            RunConv3x3ReluV1(
                cur, curC, curH, curW,
                conv.Weights, conv.Bias,
                conv.OutC, conv.Stride, conv.Pad,
                nxt, outH, outW);

            if (conv.Pool2)
            {
                int pH = outH / 2;
                int pW = outW / 2;
                RunMaxPool2x2V1(nxt, conv.OutC, outH, outW, cur, pH, pW);
                curC = conv.OutC;
                curH = pH;
                curW = pW;
            }
            else
            {
                (cur, nxt) = (nxt, cur);
                curC = conv.OutC;
                curH = outH;
                curW = outW;
            }
        }

        int spatial = curH * curW;
        float invSpatial = 1.0f / spatial;
        for (int c = 0; c < curC; c++)
        {
            int baseIdx = c * spatial;
            float sum = 0f;
            float maxV = float.NegativeInfinity;
            for (int i = 0; i < spatial; i++)
            {
                float v = cur[baseIdx + i];
                sum += v;
                if (v > maxV) maxV = v;
            }
            _feat[c] = sum * invSpatial;
            _feat[curC + c] = maxV;
        }

        for (int o = 0; o < _fcOutV1; o++)
        {
            int wOff = o * _fcInV1;
            float acc = fcBias[o];
            for (int k = 0; k < _fcInV1; k++)
            {
                acc += fcWeights[wOff + k] * _feat[k];
            }
            _logits[o] = acc;
        }
    }

    public static bool RasterizeStrokes(
        IReadOnlyList<IReadOnlyList<(float X, float Y)>> strokes,
        float[] dst28x28)
    {
        Array.Clear(dst28x28, 0, GridSize * GridSize);

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        bool hasPt = false;

        for (int s = 0; s < strokes.Count; s++)
        {
            var st = strokes[s];
            if (st == null) continue;
            for (int i = 0; i < st.Count; i++)
            {
                float x = st[i].X;
                float y = st[i].Y;
                if (!float.IsFinite(x) || !float.IsFinite(y)) continue;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
                hasPt = true;
            }
        }
        if (!hasPt) return false;

        float span = MathF.Max(maxX - minX, maxY - minY);
        if (span < 1e-3f) span = 1.0f;
        float cx = 0.5f * (minX + maxX);
        float cy = 0.5f * (minY + maxY);
        float scale = InnerSpanV1 / span;

        float rPad = StrokeRadiusV1 + 0.5f * AaWidthV1;
        float invAa = 1.0f / AaWidthV1;

        for (int s = 0; s < strokes.Count; s++)
        {
            var st = strokes[s];
            if (st == null || st.Count == 0) continue;

            int n = st.Count;
            int segCount = n == 1 ? 1 : (n - 1);
            for (int i = 0; i < segCount; i++)
            {
                var p0 = st[i];
                var p1 = n == 1 ? p0 : st[i + 1];
                float x0 = (p0.X - cx) * scale + HalfCenterV1;
                float y0 = (p0.Y - cy) * scale + HalfCenterV1;
                float x1 = (p1.X - cx) * scale + HalfCenterV1;
                float y1 = (p1.Y - cy) * scale + HalfCenterV1;

                int bx0 = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, x1) - rPad));
                int bx1 = Math.Min(GridSize - 1, (int)MathF.Ceiling(MathF.Max(x0, x1) + rPad));
                int by0 = Math.Max(0, (int)MathF.Floor(MathF.Min(y0, y1) - rPad));
                int by1 = Math.Min(GridSize - 1, (int)MathF.Ceiling(MathF.Max(y0, y1) + rPad));

                float dx = x1 - x0;
                float dy = y1 - y0;
                float segLenSq = dx * dx + dy * dy;

                for (int py = by0; py <= by1; py++)
                {
                    float cyP = py + 0.5f;
                    int rowOff = py * GridSize;
                    for (int px = bx0; px <= bx1; px++)
                    {
                        float cxP = px + 0.5f;
                        float qx, qy;
                        if (segLenSq > 1e-8f)
                        {
                            float t = ((cxP - x0) * dx + (cyP - y0) * dy) / segLenSq;
                            if (t < 0f) t = 0f;
                            else if (t > 1f) t = 1f;
                            qx = x0 + t * dx;
                            qy = y0 + t * dy;
                        }
                        else
                        {
                            qx = x0;
                            qy = y0;
                        }

                        float ddx = cxP - qx;
                        float ddy = cyP - qy;
                        float d = MathF.Sqrt(ddx * ddx + ddy * ddy);
                        float cov = (StrokeRadiusV1 - d) * invAa + 0.5f;
                        if (cov > 0f)
                        {
                            if (cov > 1f) cov = 1f;
                            if (cov > dst28x28[rowOff + px])
                            {
                                dst28x28[rowOff + px] = cov;
                            }
                        }
                    }
                }
            }
        }

        return true;
    }

    private static void RunConv3x3ReluV1(
        float[] src, int inC, int inH, int inW,
        float[] weights, float[] bias,
        int outC, int stride, int pad,
        float[] dst, int outH, int outW)
    {
        int inPlane = inH * inW;
        int outPlane = outH * outW;

        for (int oc = 0; oc < outC; oc++)
        {
            int dstBase = oc * outPlane;
            float b = bias[oc];
            for (int i = 0; i < outPlane; i++)
            {
                dst[dstBase + i] = b;
            }

            int wOcBase = oc * inC * 9;
            for (int ic = 0; ic < inC; ic++)
            {
                int srcBase = ic * inPlane;
                int wBase = wOcBase + ic * 9;
                for (int oy = 0; oy < outH; oy++)
                {
                    int iy0 = oy * stride - pad;
                    int dRow = dstBase + oy * outW;
                    for (int ox = 0; ox < outW; ox++)
                    {
                        int ix0 = ox * stride - pad;
                        float acc = 0f;
                        for (int ky = 0; ky < 3; ky++)
                        {
                            int iy = iy0 + ky;
                            if ((uint)iy >= (uint)inH) continue;
                            int sRow = srcBase + iy * inW;
                            int kRow = wBase + ky * 3;
                            for (int kx = 0; kx < 3; kx++)
                            {
                                int ix = ix0 + kx;
                                if ((uint)ix >= (uint)inW) continue;
                                acc += weights[kRow + kx] * src[sRow + ix];
                            }
                        }
                        dst[dRow + ox] += acc;
                    }
                }
            }

            for (int i = 0; i < outPlane; i++)
            {
                if (dst[dstBase + i] < 0f) dst[dstBase + i] = 0f;
            }
        }
    }

    private static void RunMaxPool2x2V1(
        float[] src, int channels, int inH, int inW,
        float[] dst, int outH, int outW)
    {
        int inPlane = inH * inW;
        int outPlane = outH * outW;
        for (int c = 0; c < channels; c++)
        {
            int sBase = c * inPlane;
            int dBase = c * outPlane;
            for (int oy = 0; oy < outH; oy++)
            {
                int r0 = sBase + (oy * 2) * inW;
                int r1 = r0 + inW;
                int dRow = dBase + oy * outW;
                for (int ox = 0; ox < outW; ox++)
                {
                    int x0 = ox * 2;
                    float m0 = src[r0 + x0];
                    float m1 = src[r0 + x0 + 1];
                    float m2 = src[r1 + x0];
                    float m3 = src[r1 + x0 + 1];
                    float a = m0 >= m1 ? m0 : m1;
                    float b = m2 >= m3 ? m2 : m3;
                    dst[dRow + ox] = a >= b ? a : b;
                }
            }
        }
    }

    private static ushort ReadU16(ReadOnlySpan<byte> data, ref int pos)
    {
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
        pos += 2;
        return v;
    }

    private static float[] ReadFp16Array(ReadOnlySpan<byte> data, ref int pos, int count)
    {
        float[] arr = new float[count];
        for (int i = 0; i < count; i++)
        {
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
            pos += 2;
            arr[i] = (float)BitConverter.UInt16BitsToHalf(bits);
        }
        return arr;
    }

    private static float[] ReadFp32Array(ReadOnlySpan<byte> data, ref int pos, int count)
    {
        float[] arr = new float[count];
        for (int i = 0; i < count; i++)
        {
            arr[i] = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(pos, 4));
            pos += 4;
        }
        return arr;
    }
}
