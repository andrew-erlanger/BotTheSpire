using System;
using System.Collections.Generic;
using System.Diagnostics;
using BotTheSpire.PureCs.Runtime;

namespace BotTheSpire.PureCs.Telemetry;

/// <summary>
/// Structural analysis of a compiled <c>.btsm</c> graph identifying the intermediate nodes Shinigami Eyes taps.
/// Built once per model, with no dependence on fixed layer or head counts:
/// <list type="bullet">
/// <item><c>Softmax</c> nodes: rank-4 <c>[1, H, T, T]</c> outputs at runtime are per-layer attention probabilities
/// (layer index = execution order).</item>
/// <item>The value <c>Softmax</c>: the softmax whose output is multiplied (<c>Mul</c>/<c>MatMul</c>/<c>Gemm</c>)
/// by a strictly increasing initializer vector of the same length (the HL-Gauss bin centers).</item>
/// <item><c>LayerNormalization</c> nodes: their <c>[1, T, D]</c> inputs are the residual stream.</item>
/// <item><c>Gather</c> from a rank-3 initializer with 2–16 rows and a runtime index: hard-routed
/// <c>char_expert</c> FFN weight selection.</item>
/// </list>
/// </summary>
public sealed class NeuralTapPlan
{
    internal const byte RoleNone = 0;
    internal const byte RoleSoftmax = 1;
    internal const byte RoleValueSoftmax = 2;
    internal const byte RoleLayerNorm = 3;
    internal const byte RoleExpertGather = 4;

    internal byte[] Roles { get; }
    internal Dictionary<int, float[]> ValueCentersByNode { get; }

    public int SoftmaxNodes { get; }
    public int ValueSoftmaxNodes { get; }
    public int LayerNormNodes { get; }
    public int ExpertGatherNodes { get; }

    private NeuralTapPlan(byte[] roles, Dictionary<int, float[]> centers, int sm, int vsm, int ln, int eg)
    {
        Roles = roles;
        ValueCentersByNode = centers;
        SoftmaxNodes = sm;
        ValueSoftmaxNodes = vsm;
        LayerNormNodes = ln;
        ExpertGatherNodes = eg;
    }

    public static NeuralTapPlan Build(BtsmModel model)
    {
        BtsmNode[] nodes = model.Nodes;
        Tensor?[] inits = model.Initializers;
        var roles = new byte[nodes.Length];
        var centers = new Dictionary<int, float[]>();

        // slot -> consumer node indices
        var consumers = new Dictionary<int, List<int>>();
        for (int ni = 0; ni < nodes.Length; ni++)
        {
            foreach (int s in nodes[ni].Inputs)
            {
                if (s < 0) continue;
                if (!consumers.TryGetValue(s, out var list)) consumers[s] = list = new List<int>(2);
                list.Add(ni);
            }
        }

        int sm = 0, vsm = 0, ln = 0, eg = 0;
        for (int ni = 0; ni < nodes.Length; ni++)
        {
            BtsmNode n = nodes[ni];
            switch (n.Op)
            {
                case OpCode.Softmax:
                {
                    float[]? c = n.Outputs.Length > 0 ? FindCenters(n.Outputs[0], nodes, inits, consumers) : null;
                    if (c != null)
                    {
                        roles[ni] = RoleValueSoftmax;
                        centers[ni] = c;
                        vsm++;
                    }
                    else
                    {
                        roles[ni] = RoleSoftmax;
                        sm++;
                    }
                    break;
                }
                case OpCode.LayerNormalization:
                    roles[ni] = RoleLayerNorm;
                    ln++;
                    break;
                case OpCode.Gather:
                {
                    if (n.Inputs.Length >= 2)
                    {
                        int dataSlot = n.Inputs[0], idxSlot = n.Inputs[1];
                        Tensor? data = dataSlot >= 0 && dataSlot < inits.Length ? inits[dataSlot] : null;
                        bool idxIsRuntime = idxSlot >= 0 && (idxSlot >= inits.Length || inits[idxSlot] == null);
                        if (data is { Rank: 3 } && data.Shape[0] >= 2 && data.Shape[0] <= 16 && idxIsRuntime && (n.Axis == 0))
                        {
                            roles[ni] = RoleExpertGather;
                            eg++;
                        }
                    }
                    break;
                }
            }
        }
        return new NeuralTapPlan(roles, centers, sm, vsm, ln, eg);
    }

    private static float[]? FindCenters(int outSlot, BtsmNode[] nodes, Tensor?[] inits, Dictionary<int, List<int>> consumers)
    {
        if (!consumers.TryGetValue(outSlot, out var list)) return null;
        foreach (int ci in list)
        {
            BtsmNode c = nodes[ci];
            if (c.Op is not (OpCode.Mul or OpCode.MatMul or OpCode.Gemm)) continue;
            foreach (int s in c.Inputs)
            {
                if (s < 0 || s == outSlot || s >= inits.Length) continue;
                Tensor? t = inits[s];
                if (t?.F == null || t.Length < 5 || t.Length > 1024) continue;
                bool vectorLike = t.Rank == 1 || (t.Rank == 2 && (t.Shape[0] == 1 || t.Shape[1] == 1));
                if (!vectorLike) continue;
                bool increasing = true;
                for (int i = 1; i < t.Length; i++)
                {
                    if (!(t.F[i] > t.F[i - 1])) { increasing = false; break; }
                }
                if (!increasing) continue;
                var copy = new float[t.Length];
                Array.Copy(t.F, copy, t.Length);
                return copy;
            }
        }
        return null;
    }
}

/// <summary>
/// Read-only per-forward-pass tap passed to <see cref="MiniOnnxRunner.Run(IReadOnlyDictionary{string, Tensor}, Dictionary{OpCode, ValueTuple{int, double}}?, NeuralTelemetryTap?)"/>.
/// Summarizes intermediate tensors right after their producing node runs. It never writes to graph tensors
/// and never allocates from the inference arena, so logits/value/pwin stay bit-for-bit identical
/// to an untapped run. Not thread-safe: use one tap per runner under the runner's lock.
/// </summary>
public sealed class NeuralTelemetryTap
{
    private const int MaxSampledQueries = 32;
    private const int FallbackValueBins = 51;

    public NeuralTapPlan Plan { get; }

    // per-forward state
    private int _tokens;
    private int _valid;
    private int _layers;
    private int _heads;
    private float _embedNorm;
    private float _lastLnNorm;
    private int _lnSinceSoftmax;
    private float[] _residual = new float[16];
    private bool[] _residualSet = new bool[16];
    private float[] _headEnt = new float[256];
    private float[] _headFocus = new float[256];
    private float[] _globalAttn = Array.Empty<float>();
    private float[] _queryMeanAttn = Array.Empty<float>();
    private float[] _valueProbs = Array.Empty<float>();
    private float[] _valueCenters = Array.Empty<float>();
    private bool _centersFromGraph;
    private bool _valueFromPlan;
    private int _expertSlot;
    private int _expertCount;
    private long _ticks;
    private readonly int[] _sampleQ = new int[MaxSampledQueries];

    public NeuralTelemetryTap(NeuralTapPlan plan)
    {
        Plan = plan;
    }

    internal void BeginForward(IReadOnlyDictionary<string, Tensor> inputs)
    {
        long t0 = Stopwatch.GetTimestamp();
        _tokens = 0;
        _valid = -1;
        if (inputs.TryGetValue("tok_mask", out var mask) && mask.B != null && mask.Length > 0)
        {
            _tokens = mask.Shape.Length > 0 ? mask.Shape[^1] : mask.Length;
            int v = 0;
            for (int i = 0; i < _tokens && i < mask.Length; i++) if (mask.B[i]) v++;
            _valid = v;
        }
        _layers = 0;
        _heads = 0;
        _embedNorm = float.NaN;
        _lastLnNorm = float.NaN;
        _lnSinceSoftmax = 0;
        Array.Clear(_residualSet);
        _valueProbs = Array.Empty<float>();
        _valueCenters = Array.Empty<float>();
        _centersFromGraph = false;
        _valueFromPlan = false;
        _expertSlot = -1;
        _expertCount = 0;
        _globalAttn = Array.Empty<float>();
        _queryMeanAttn = Array.Empty<float>();
        _ticks = Stopwatch.GetTimestamp() - t0;
    }

    internal void OnNodeExecuted(int nodeIndex, BtsmNode n, Tensor?[] slots)
    {
        byte role = (uint)nodeIndex < (uint)Plan.Roles.Length ? Plan.Roles[nodeIndex] : NeuralTapPlan.RoleNone;
        if (role == NeuralTapPlan.RoleNone) return;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            switch (role)
            {
                case NeuralTapPlan.RoleSoftmax:
                {
                    Tensor? o = n.Outputs.Length > 0 && n.Outputs[0] >= 0 ? slots[n.Outputs[0]] : null;
                    if (o?.F == null) break;
                    if (IsAttention(o)) CaptureAttention(o);
                    else if (!_valueFromPlan && o.Shape.Length > 0 && o.Shape[^1] == FallbackValueBins && o.Length == FallbackValueBins)
                        CaptureValue(o, null);
                    break;
                }
                case NeuralTapPlan.RoleValueSoftmax:
                {
                    Tensor? o = n.Outputs.Length > 0 && n.Outputs[0] >= 0 ? slots[n.Outputs[0]] : null;
                    if (o?.F == null) break;
                    Plan.ValueCentersByNode.TryGetValue(nodeIndex, out var c);
                    CaptureValue(o, c);
                    _valueFromPlan = true;
                    break;
                }
                case NeuralTapPlan.RoleLayerNorm:
                {
                    Tensor? x = n.Inputs.Length > 0 && n.Inputs[0] >= 0 ? slots[n.Inputs[0]] : null;
                    if (x?.F != null) CaptureLayerNormInput(x);
                    break;
                }
                case NeuralTapPlan.RoleExpertGather:
                {
                    if (_expertSlot >= 0 || n.Inputs.Length < 2) break;
                    Tensor? data = slots[n.Inputs[0]];
                    Tensor? idx = slots[n.Inputs[1]];
                    if (idx?.I != null && idx.Length > 0 && data != null)
                    {
                        _expertCount = data.Shape[0];
                        long v = idx.I[0];
                        _expertSlot = v >= 0 && v < _expertCount ? (int)v : -1;
                    }
                    break;
                }
            }
        }
        catch
        {
            // Telemetry must never break inference.
        }
        _ticks += Stopwatch.GetTimestamp() - t0;
    }

    /// <summary>Harvests the captures of the most recent tapped forward pass (allocates the result arrays).</summary>
    public NeuralTapResult Harvest()
    {
        long t0 = Stopwatch.GetTimestamp();
        if (_layers > 0 && !_residualSet[_layers - 1] && float.IsFinite(_lastLnNorm) && _lnSinceSoftmax > 0)
        {
            _residual[_layers - 1] = _lastLnNorm;
            _residualSet[_layers - 1] = true;
        }
        var res = new float[_layers];
        for (int l = 0; l < _layers; l++) res[l] = _residualSet[l] ? _residual[l] : float.NaN;
        int lh = _layers * _heads;
        var ent = new float[lh];
        var foc = new float[lh];
        Array.Copy(_headEnt, ent, lh);
        Array.Copy(_headFocus, foc, lh);
        _ticks += Stopwatch.GetTimestamp() - t0;

        return new NeuralTapResult
        {
            Layers = _layers,
            Heads = _heads,
            Tokens = _tokens,
            ValidTokens = Math.Max(0, _valid),
            EmbedResidualNorm = _embedNorm,
            ResidualNorms = res,
            HeadEntropyBits = ent,
            HeadFocus = foc,
            FinalGlobalAttention = _globalAttn,
            FinalQueryMeanAttention = _queryMeanAttn,
            ValueProbs = _valueProbs,
            ValueCenters = _valueCenters,
            ValueCentersFromGraph = _centersFromGraph,
            ExpertSlot = _expertSlot,
            ExpertCount = _expertCount,
            CaptureMs = _ticks * 1000.0 / Stopwatch.Frequency,
        };
    }

    private bool IsAttention(Tensor o)
    {
        int r = o.Rank;
        if (r < 3) return false;
        int t = o.Shape[r - 1];
        if (t != o.Shape[r - 2] || t <= 0) return false;
        if (_tokens > 0 && t != _tokens) return false;
        return true;
    }

    private void CaptureAttention(Tensor o)
    {
        int r = o.Rank;
        int T = o.Shape[r - 1];
        int H = 1;
        for (int i = 0; i < r - 2; i++) H *= o.Shape[i];
        if (H <= 0) return;
        if (_tokens <= 0) _tokens = T;
        int nv = _valid > 0 ? Math.Min(_valid, T) : T;

        int layer = _layers;
        if (layer > 0 && H != _heads) return; // heterogeneous head counts are not a SpireNet shape; skip rather than mis-stride
        if (layer == 0)
        {
            _heads = H;
            _embedNorm = _lastLnNorm;
        }
        else if (!_residualSet[layer - 1] && float.IsFinite(_lastLnNorm))
        {
            _residual[layer - 1] = _lastLnNorm;
            _residualSet[layer - 1] = true;
        }
        int heads = H;
        EnsureLayerCapacity(layer + 1, heads);

        // Query sample: all valid queries when few, else GLOBAL, DECISION + evenly strided tokens.
        int nq;
        if (nv <= MaxSampledQueries)
        {
            nq = nv;
            for (int q = 0; q < nq; q++) _sampleQ[q] = q;
        }
        else
        {
            nq = MaxSampledQueries;
            _sampleQ[0] = 0;
            _sampleQ[1] = 1;
            int rest = MaxSampledQueries - 2;
            for (int i = 0; i < rest; i++) _sampleQ[2 + i] = 2 + (int)((long)i * (nv - 2) / rest);
        }

        if (_globalAttn.Length != nv) _globalAttn = new float[nv];
        else Array.Clear(_globalAttn);
        if (_queryMeanAttn.Length != nv) _queryMeanAttn = new float[nv];
        else Array.Clear(_queryMeanAttn);

        float[] f = o.F!;
        float invH = 1f / heads;
        int qmCount = 0;
        for (int h = 0; h < heads; h++)
        {
            int headOff = h * T * T;
            float entSum = 0f;
            int cnt = 0;
            for (int s = 0; s < nq; s++)
            {
                int q = _sampleQ[s];
                ReadOnlySpan<float> row = f.AsSpan(headOff + q * T, T);
                if (!ShinigamiTelemetryMath.AttentionRowStats(row, nv, out float eb, out _)) continue;
                entSum += eb;
                cnt++;
                for (int k = 0; k < nv; k++)
                {
                    float v = row[k];
                    if (v > 0f && float.IsFinite(v))
                    {
                        _queryMeanAttn[k] += v;
                        if (q == 0) _globalAttn[k] += v * invH;
                    }
                }
                qmCount++;
            }
            float meanEnt = cnt > 0 ? entSum / cnt : float.NaN;
            int cell = layer * heads + h;
            _headEnt[cell] = float.IsFinite(meanEnt) ? meanEnt : 0f;
            _headFocus[cell] = cnt > 0 ? ShinigamiTelemetryMath.FocusFromEntropy(meanEnt, nv) : 0f;
        }
        if (qmCount > 0)
        {
            float inv = 1f / qmCount;
            for (int k = 0; k < nv; k++) _queryMeanAttn[k] *= inv;
        }
        _layers = layer + 1;
        _lnSinceSoftmax = 0;
    }

    private void CaptureLayerNormInput(Tensor x)
    {
        int r = x.Rank;
        if (r < 2) return;
        int D = x.Shape[r - 1];
        int rows = x.Shape[r - 2];
        if (D <= 0 || rows <= 0) return;
        if (_tokens > 0 && rows != _tokens) return;
        int lead = 1;
        for (int i = 0; i < r - 2; i++) lead *= x.Shape[i];
        if (lead != 1) return;
        int nv = _valid > 0 ? Math.Min(_valid, rows) : rows;
        float norm = ShinigamiTelemetryMath.MeanRowL2(x.F!.AsSpan(0, x.Length), D, nv);
        _lastLnNorm = norm;
        _lnSinceSoftmax++;
        if (_layers > 0 && _lnSinceSoftmax == 2 && !_residualSet[_layers - 1])
        {
            _residual[_layers - 1] = norm;
            _residualSet[_layers - 1] = true;
        }
    }

    private void CaptureValue(Tensor o, float[]? centers)
    {
        int bins = o.Shape.Length > 0 ? o.Shape[^1] : o.Length;
        if (bins <= 0 || bins > o.Length) return;
        var p = new float[bins];
        Array.Copy(o.F!, p, bins);
        _valueProbs = p;
        if (centers != null && centers.Length == bins)
        {
            _valueCenters = centers;
            _centersFromGraph = true;
        }
        else
        {
            _valueCenters = ShinigamiTelemetryMath.LinearCenters(bins);
            _centersFromGraph = false;
        }
    }

    private void EnsureLayerCapacity(int layers, int heads)
    {
        if (_residual.Length < layers)
        {
            int n = Math.Max(layers, _residual.Length * 2);
            Array.Resize(ref _residual, n);
            Array.Resize(ref _residualSet, n);
        }
        int cells = layers * Math.Max(1, heads);
        if (_headEnt.Length < cells)
        {
            int n = Math.Max(cells, _headEnt.Length * 2);
            Array.Resize(ref _headEnt, n);
            Array.Resize(ref _headFocus, n);
        }
    }
}
