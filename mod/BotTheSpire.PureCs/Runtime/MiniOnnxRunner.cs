using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace BotTheSpire.PureCs.Runtime;

/// <summary>
/// Pure-C# .NET 9 flat graph executor for compiled .btsm models.
/// Executes all 54 ONNX ops used by SpireNet with exact broadcasting, dtype semantics,
/// and eager slot freeing via precomputed liveness tables.
/// </summary>
public sealed class MiniOnnxRunner
{
    public BtsmModel Model { get; }
    public int MaxThreads { get; set; }

    private readonly Tensor?[] _slots;
    private readonly TensorArena _arena = new();

    public MiniOnnxRunner(BtsmModel model, int maxThreads = 4)
    {
        Model = model;
        MaxThreads = Math.Max(1, maxThreads);
        _slots = new Tensor?[model.NumSlots];
    }

    public Dictionary<string, Tensor> Run(IReadOnlyDictionary<string, Tensor> inputs, Dictionary<OpCode, (int Count, double Ms)>? profile = null)
        => Run(inputs, profile, tap: null);

    /// <summary>
    /// Runs the graph. When <paramref name="tap"/> is non-null (Shinigami Eyes ON), intermediate attention /
    /// residual / value tensors are summarized read-only right after their producing node executes; graph
    /// outputs are bit-for-bit identical to an untapped run. With <paramref name="tap"/> null the only extra work
    /// is one null check per node.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Dictionary<string, Tensor> Run(
        IReadOnlyDictionary<string, Tensor> inputs,
        Dictionary<OpCode, (int Count, double Ms)>? profile,
        Telemetry.NeuralTelemetryTap? tap)
    {
        var slots = _slots;
        Array.Copy(Model.Initializers, slots, Model.NumSlots);

        foreach (var spec in Model.Inputs)
        {
            if (!inputs.TryGetValue(spec.Name, out var t))
                throw new KeyNotFoundException($"Missing model input '{spec.Name}'");
            slots[spec.Slot] = t;
        }

        TensorArena.Current = _arena;
        try
        {
            tap?.BeginForward(inputs);
            var nodes = Model.Nodes;
            var sw = profile != null ? new System.Diagnostics.Stopwatch() : null;
            for (int ni = 0; ni < nodes.Length; ni++)
            {
                var n = nodes[ni];
                sw?.Restart();
                try
                {
                    ExecuteNode(n, slots);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Node #{ni} ({n.Op}) failed: {ex.Message}", ex);
                }
                if (sw != null)
                {
                    sw.Stop();
                    double ms = sw.Elapsed.TotalMilliseconds;
                    if (ms > 10.0)
                    {
                        var o0 = n.Outputs.Length > 0 && n.Outputs[0] >= 0 ? slots[n.Outputs[0]] : null;
                        var i0 = n.Inputs.Length > 0 && n.Inputs[0] >= 0 ? slots[n.Inputs[0]] : null;
                        Console.WriteLine($"  [SLOW node #{ni} {n.Op}] {ms:F1} ms in0=[{(i0 != null ? string.Join(",", i0.Shape) : "")}] out0=[{(o0 != null ? string.Join(",", o0.Shape) : "")}]");
                        Console.Out.Flush();
                    }
                    profile!.TryGetValue(n.Op, out var cur);
                    profile[n.Op] = (cur.Count + 1, cur.Ms + ms);
                }

                if (tap != null)
                    tap.OnNodeExecuted(ni, n, slots);

                foreach (int freeSlot in n.FreeAfter)
                    slots[freeSlot] = null;
            }

            // Copy the tiny final output tensors (logits/value/pwin_logit) out of the arena before recycling!
            TensorArena.Current = null;
            var result = new Dictionary<string, Tensor>(Model.Outputs.Length);
            foreach (var o in Model.Outputs)
            {
                var t = slots[o.Slot] ?? throw new InvalidOperationException($"Output '{o.Name}' was null");
                result[o.Name] = t.DeepCopy();
            }
            return result;
        }
        finally
        {
            TensorArena.Current = null;
            Array.Clear(slots);
            _arena.Reset();
        }
    }

    private void ExecuteNode(BtsmNode n, Tensor?[] s)
    {
        var ins = n.Inputs;
        var outs = n.Outputs;
        switch (n.Op)
        {
            case OpCode.Identity:
                s[outs[0]] = s[ins[0]];
                break;

            case OpCode.Cast:
                s[outs[0]] = ExecCast(s[ins[0]]!, (DType)n.CastTo);
                break;

            case OpCode.Add:
                s[outs[0]] = ExecBinArith(s[ins[0]]!, s[ins[1]]!, BinArithOp.Add);
                break;
            case OpCode.Sub:
                s[outs[0]] = ExecBinArith(s[ins[0]]!, s[ins[1]]!, BinArithOp.Sub);
                break;
            case OpCode.Mul:
                s[outs[0]] = ExecBinArith(s[ins[0]]!, s[ins[1]]!, BinArithOp.Mul);
                break;
            case OpCode.Div:
                s[outs[0]] = ExecBinArith(s[ins[0]]!, s[ins[1]]!, BinArithOp.Div);
                break;
            case OpCode.Pow:
                s[outs[0]] = ExecBinArith(s[ins[0]]!, s[ins[1]]!, BinArithOp.Pow);
                break;
            case OpCode.Mod:
                s[outs[0]] = ExecMod(s[ins[0]]!, s[ins[1]]!, n.Fmod);
                break;
            case OpCode.BitwiseAnd:
                s[outs[0]] = ExecBinArith(s[ins[0]]!, s[ins[1]]!, BinArithOp.BitwiseAnd);
                break;
            case OpCode.BitShift:
                s[outs[0]] = ExecBitShift(s[ins[0]]!, s[ins[1]]!, n.ShiftRight);
                break;
            case OpCode.Min:
                s[outs[0]] = ExecVariadicMinMax(ins, s, isMax: false);
                break;
            case OpCode.Max:
                s[outs[0]] = ExecVariadicMinMax(ins, s, isMax: true);
                break;

            case OpCode.Neg:
                s[outs[0]] = ExecUnary(s[ins[0]]!, UnaryOp.Neg);
                break;
            case OpCode.Abs:
                s[outs[0]] = ExecUnary(s[ins[0]]!, UnaryOp.Abs);
                break;
            case OpCode.Sign:
                s[outs[0]] = ExecUnary(s[ins[0]]!, UnaryOp.Sign);
                break;
            case OpCode.Log:
                s[outs[0]] = ExecUnary(s[ins[0]]!, UnaryOp.Log);
                break;
            case OpCode.Tanh:
                s[outs[0]] = ExecUnary(s[ins[0]]!, UnaryOp.Tanh);
                break;
            case OpCode.Round:
                s[outs[0]] = ExecUnary(s[ins[0]]!, UnaryOp.Round);
                break;
            case OpCode.Not:
                s[outs[0]] = ExecNot(s[ins[0]]!);
                break;
            case OpCode.IsNaN:
                s[outs[0]] = ExecIsNaN(s[ins[0]]!);
                break;
            case OpCode.Clip:
            {
                Tensor? minT = ins.Length > 1 && ins[1] >= 0 ? s[ins[1]] : null;
                Tensor? maxT = ins.Length > 2 && ins[2] >= 0 ? s[ins[2]] : null;
                s[outs[0]] = ExecClip(s[ins[0]]!, minT, maxT);
                break;
            }

            case OpCode.Equal:
                s[outs[0]] = ExecCompare(s[ins[0]]!, s[ins[1]]!, CmpOp.Eq);
                break;
            case OpCode.Less:
                s[outs[0]] = ExecCompare(s[ins[0]]!, s[ins[1]]!, CmpOp.Lt);
                break;
            case OpCode.LessOrEqual:
                s[outs[0]] = ExecCompare(s[ins[0]]!, s[ins[1]]!, CmpOp.Le);
                break;
            case OpCode.Greater:
                s[outs[0]] = ExecCompare(s[ins[0]]!, s[ins[1]]!, CmpOp.Gt);
                break;
            case OpCode.GreaterOrEqual:
                s[outs[0]] = ExecCompare(s[ins[0]]!, s[ins[1]]!, CmpOp.Ge);
                break;
            case OpCode.And:
                s[outs[0]] = ExecBoolBin(s[ins[0]]!, s[ins[1]]!, isOr: false);
                break;
            case OpCode.Or:
                s[outs[0]] = ExecBoolBin(s[ins[0]]!, s[ins[1]]!, isOr: true);
                break;
            case OpCode.Where:
                s[outs[0]] = ExecWhere(s[ins[0]]!, s[ins[1]]!, s[ins[2]]!);
                break;

            case OpCode.Shape:
                s[outs[0]] = ExecShape(s[ins[0]]!, n.Start, n.End);
                break;
            case OpCode.Size:
                s[outs[0]] = Tensor.ScalarInt(s[ins[0]]!.Length, DType.Int64);
                break;
            case OpCode.Reshape:
                s[outs[0]] = ExecReshape(s[ins[0]]!, s[ins[1]]!, n.AllowZero);
                break;
            case OpCode.Unsqueeze:
                s[outs[0]] = ExecUnsqueeze(s[ins[0]]!, s[ins[1]]!);
                break;
            case OpCode.Squeeze:
                s[outs[0]] = ExecSqueeze(s[ins[0]]!, ins.Length > 1 && ins[1] >= 0 ? s[ins[1]] : null);
                break;
            case OpCode.Transpose:
                s[outs[0]] = OpKernels.Transpose(s[ins[0]]!, n.Perm);
                break;
            case OpCode.Expand:
                s[outs[0]] = ExecExpand(s[ins[0]]!, s[ins[1]]!);
                break;
            case OpCode.ConstantOfShape:
                s[outs[0]] = ExecConstantOfShape(s[ins[0]]!, n.ValueAttr);
                break;
            case OpCode.Range:
                s[outs[0]] = ExecRange(s[ins[0]]!, s[ins[1]]!, s[ins[2]]!);
                break;
            case OpCode.Concat:
            {
                var arr = new Tensor[ins.Length];
                for (int i = 0; i < ins.Length; i++) arr[i] = s[ins[i]]!;
                s[outs[0]] = OpKernels.Concat(arr, n.Axis);
                break;
            }
            case OpCode.Split:
            {
                Tensor? splitSz = ins.Length > 1 && ins[1] >= 0 ? s[ins[1]] : null;
                int nOut = n.NumOutputs > 0 ? n.NumOutputs : outs.Length;
                var parts = OpKernels.Split(s[ins[0]]!, splitSz, n.Axis, nOut);
                for (int i = 0; i < outs.Length && i < parts.Length; i++)
                    if (outs[i] >= 0) s[outs[i]] = parts[i];
                break;
            }
            case OpCode.Slice:
            {
                Tensor? axes = ins.Length > 3 && ins[3] >= 0 ? s[ins[3]] : null;
                Tensor? steps = ins.Length > 4 && ins[4] >= 0 ? s[ins[4]] : null;
                s[outs[0]] = OpKernels.Slice(s[ins[0]]!, s[ins[1]]!, s[ins[2]]!, axes, steps);
                break;
            }

            case OpCode.Gather:
                s[outs[0]] = OpKernels.Gather(s[ins[0]]!, s[ins[1]]!, n.Axis);
                break;
            case OpCode.GatherElements:
                s[outs[0]] = OpKernels.GatherElements(s[ins[0]]!, s[ins[1]]!, n.Axis);
                break;
            case OpCode.GatherND:
                s[outs[0]] = OpKernels.GatherND(s[ins[0]]!, s[ins[1]]!, n.BatchDims);
                break;
            case OpCode.ScatterND:
                s[outs[0]] = OpKernels.ScatterND(s[ins[0]]!, s[ins[1]]!, s[ins[2]]!, n.Reduction);
                break;
            case OpCode.ScatterElements:
                s[outs[0]] = OpKernels.ScatterElements(s[ins[0]]!, s[ins[1]]!, s[ins[2]]!, n.Axis, n.Reduction);
                break;
            case OpCode.ReduceSum:
                s[outs[0]] = OpKernels.Reduce(s[ins[0]]!, ins.Length > 1 && ins[1] >= 0 ? s[ins[1]] : null, n.AxesAttr, n.KeepDims, n.NoopWithEmptyAxes, isMax: false);
                break;
            case OpCode.ReduceMax:
                s[outs[0]] = OpKernels.Reduce(s[ins[0]]!, ins.Length > 1 && ins[1] >= 0 ? s[ins[1]] : null, n.AxesAttr, n.KeepDims, n.NoopWithEmptyAxes, isMax: true);
                break;
            case OpCode.CumSum:
                s[outs[0]] = OpKernels.CumSum(s[ins[0]]!, (int)s[ins[1]]!.I![0], n.Exclusive, n.Reverse);
                break;
            case OpCode.TopK:
            {
                int k = (int)s[ins[1]]!.I![0];
                var (vals, idxs) = OpKernels.TopK(s[ins[0]]!, k, n.Axis, n.Largest, n.Sorted);
                if (outs[0] >= 0) s[outs[0]] = vals;
                if (outs.Length > 1 && outs[1] >= 0) s[outs[1]] = idxs;
                break;
            }

            case OpCode.Gemm:
            {
                Tensor? c = ins.Length > 2 && ins[2] >= 0 ? s[ins[2]] : null;
                s[outs[0]] = OpKernels.Gemm(s[ins[0]]!, s[ins[1]]!, c, n.Alpha, n.Beta, n.TransA, n.TransB, MaxThreads);
                break;
            }
            case OpCode.MatMul:
                s[outs[0]] = OpKernels.MatMul(s[ins[0]]!, s[ins[1]]!, MaxThreads);
                break;
            case OpCode.LayerNormalization:
            {
                Tensor? bias = ins.Length > 2 && ins[2] >= 0 ? s[ins[2]] : null;
                s[outs[0]] = OpKernels.LayerNormalization(s[ins[0]]!, s[ins[1]]!, bias, n.Axis, n.Epsilon);
                break;
            }
            case OpCode.Softmax:
                s[outs[0]] = OpKernels.Softmax(s[ins[0]]!, n.Axis);
                break;

            default:
                throw new NotSupportedException($"Op {n.Op} not implemented");
        }
    }

    // ------------------------------------------------------------------ Elementwise & Shape Ops

    private enum BinArithOp { Add, Sub, Mul, Div, Pow, BitwiseAnd }
    private enum UnaryOp { Neg, Abs, Sign, Log, Tanh, Round }
    private enum CmpOp { Eq, Lt, Le, Gt, Ge }

    private static Tensor ExecCast(Tensor x, DType to)
    {
        if (x.DType == to) return x;
        var outT = Tensor.Alloc(to, (int[])x.Shape.Clone());
        int n = x.Length;
        if (n == 0) return outT;

        if (to == DType.Float32)
        {
            float[] dst = outT.F!;
            if (x.F != null) Array.Copy(x.F, dst, n);
            else if (x.B != null) { for (int i = 0; i < n; i++) dst[i] = x.B[i] ? 1f : 0f; }
            else if (x.DType == DType.UInt64) { for (int i = 0; i < n; i++) dst[i] = (float)unchecked((ulong)x.I![i]); }
            else { for (int i = 0; i < n; i++) dst[i] = (float)x.I![i]; }
            return outT;
        }
        if (to == DType.Bool)
        {
            bool[] dst = outT.B!;
            if (x.F != null) { for (int i = 0; i < n; i++) dst[i] = x.F[i] != 0f; }
            else if (x.B != null) Array.Copy(x.B, dst, n);
            else { for (int i = 0; i < n; i++) dst[i] = x.I![i] != 0; }
            return outT;
        }

        // Integer target
        long[] dstI = outT.I!;
        if (x.F != null)
        {
            float[] sf = x.F;
            for (int i = 0; i < n; i++) dstI[i] = TruncateInt((long)sf[i], to);
        }
        else if (x.B != null)
        {
            bool[] sb = x.B;
            for (int i = 0; i < n; i++) dstI[i] = sb[i] ? 1 : 0;
        }
        else
        {
            long[] si = x.I!;
            for (int i = 0; i < n; i++) dstI[i] = TruncateInt(si[i], to);
        }
        return outT;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long TruncateInt(long v, DType dt) => dt switch
    {
        DType.UInt8 => (byte)v,
        DType.Int16 => (short)v,
        DType.Int32 => (int)v,
        DType.UInt32 => (uint)v,
        DType.Int64 => v,
        DType.UInt64 => v, // bit-exact two's complement representation; unsigned ops cast via unchecked((ulong)v)
        _ => v,
    };

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Tensor ExecBinArith(Tensor a, Tensor b, BinArithOp op)
    {
        var outShape = Tensor.BroadcastShape(a.Shape, b.Shape);
        DType outDt = a.DType;
        var outT = Tensor.Alloc(outDt, outShape);
        int n = outT.Length;
        if (n == 0) return outT;

        bool same = Tensor.SameShape(a.Shape, b.Shape);
        bool bScalar = b.Length == 1;
        bool aScalar = a.Length == 1;

        if (outDt == DType.Float32)
        {
            float[] af = a.F!, bf = b.F!, df = outT.F!;
            if (same)
            {
                SimdBinFloatSame(af, bf, df, n, op);
            }
            else if (bScalar)
            {
                SimdBinFloatScalarR(af, bf[0], df, n, op);
            }
            else if (aScalar)
            {
                SimdBinFloatScalarL(af[0], bf, df, n, op);
            }
            else if (IsTrailingBroadcast(a.Shape, b.Shape, out int innerB))
            {
                // Very common in Transformer: [M, D] op [D] or [1, T, D] op [1, 1, D]
                int outer = n / innerB;
                for (int o = 0; o < outer; o++)
                    SimdBinFloatSame(af.AsSpan(o * innerB, innerB), bf.AsSpan(0, innerB), df.AsSpan(o * innerB, innerB), op);
            }
            else if (IsTrailingBroadcast(b.Shape, a.Shape, out int innerA))
            {
                int outer = n / innerA;
                for (int o = 0; o < outer; o++)
                    SimdBinFloatSame(af.AsSpan(0, innerA), bf.AsSpan(o * innerA, innerA), df.AsSpan(o * innerA, innerA), op);
            }
            else if (IsLeadingBroadcast(a.Shape, b.Shape, out int outerB, out int repB))
            {
                // Very common: [M, D] op [M, 1]
                for (int o = 0; o < outerB; o++)
                    SimdBinFloatScalarR(af.AsSpan(o * repB, repB), bf[o], df.AsSpan(o * repB, repB), op);
            }
            else if (IsLeadingBroadcast(b.Shape, a.Shape, out int outerA, out int repA))
            {
                for (int o = 0; o < outerA; o++)
                    SimdBinFloatScalarL(af[o], bf.AsSpan(o * repA, repA), df.AsSpan(o * repA, repA), op);
            }
            else
            {
                int r = outShape.Length;
                int[] os = outT.Strides, sa = Tensor.BroadcastStrides(a, outShape), sb = Tensor.BroadcastStrides(b, outShape);
                for (int i = 0; i < n; i++)
                {
                    int rem = i, ia = 0, ib = 0;
                    for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; }
                    df[i] = op switch
                    {
                        BinArithOp.Add => af[ia] + bf[ib],
                        BinArithOp.Sub => af[ia] - bf[ib],
                        BinArithOp.Mul => af[ia] * bf[ib],
                        BinArithOp.Div => af[ia] / bf[ib],
                        BinArithOp.Pow => MathF.Pow(af[ia], bf[ib]),
                        _ => 0f,
                    };
                }
            }
            return outT;
        }

        // Integer arithmetic
        long[] ai = a.I!, bi = b.I!, di = outT.I!;
        int rI = outShape.Length;
        int[] osI = outT.Strides, saI = Tensor.BroadcastStrides(a, outShape), sbI = Tensor.BroadcastStrides(b, outShape);
        bool unsigned64 = outDt == DType.UInt64;
        for (int i = 0; i < n; i++)
        {
            int ia, ib;
            if (same) { ia = i; ib = i; }
            else if (bScalar) { ia = i; ib = 0; }
            else if (aScalar) { ia = 0; ib = i; }
            else
            {
                int rem = i; ia = 0; ib = 0;
                for (int d = 0; d < rI; d++) { int c = rem / osI[d]; rem %= osI[d]; ia += c * saI[d]; ib += c * sbI[d]; }
            }
            long va = ai[ia], vb = bi[ib];
            long res = op switch
            {
                BinArithOp.Add => va + vb,
                BinArithOp.Sub => va - vb,
                BinArithOp.Mul => va * vb,
                BinArithOp.Div => unsigned64 ? unchecked((long)((ulong)va / (ulong)vb)) : (va / vb),
                BinArithOp.Pow => (long)Math.Pow(va, vb),
                BinArithOp.BitwiseAnd => va & vb,
                _ => 0,
            };
            di[i] = TruncateInt(res, outDt);
        }
        return outT;
    }

    private static bool IsTrailingBroadcast(int[] big, int[] small, out int innerLen)
    {
        innerLen = 0;
        if (small.Length > big.Length) return false;
        int pad = big.Length - small.Length;
        // All dims in small before a contiguous matching suffix must be 1
        int prod = 1;
        bool inPrefix = false;
        for (int k = small.Length - 1; k >= 0; k--)
        {
            int ds = small[k], db = big[pad + k];
            if (!inPrefix && ds == db)
            {
                prod *= ds;
            }
            else if (ds == 1)
            {
                inPrefix = true;
            }
            else
            {
                return false;
            }
        }
        if (prod <= 1) return false;
        innerLen = prod;
        return true;
    }

    private static bool IsLeadingBroadcast(int[] big, int[] small, out int outerLen, out int repeatLen)
    {
        outerLen = 0;
        repeatLen = 0;
        if (big.Length != small.Length || big.Length < 2) return false;
        // Match prefix dims, trailing dims in small are all 1
        int k = small.Length - 1;
        int rep = 1;
        while (k >= 0 && small[k] == 1)
        {
            rep *= big[k];
            k--;
        }
        if (rep <= 1 || k < 0) return false;
        int outer = 1;
        for (int i = 0; i <= k; i++)
        {
            if (small[i] != big[i]) return false;
            outer *= big[i];
        }
        outerLen = outer;
        repeatLen = rep;
        return true;
    }

    private static void SimdBinFloatSame(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> d, BinArithOp op) =>
        SimdBinFloatSame(a, b, d, a.Length, op);

    private static void SimdBinFloatSame(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> d, int n, BinArithOp op)
    {
        int i = 0;
        int w = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && n >= w && op != BinArithOp.Pow)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a.Slice(0, n));
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b.Slice(0, n));
            var vd = MemoryMarshal.Cast<float, Vector<float>>(d.Slice(0, n));
            switch (op)
            {
                case BinArithOp.Add: for (int p = 0; p < va.Length; p++) vd[p] = va[p] + vb[p]; break;
                case BinArithOp.Sub: for (int p = 0; p < va.Length; p++) vd[p] = va[p] - vb[p]; break;
                case BinArithOp.Mul: for (int p = 0; p < va.Length; p++) vd[p] = va[p] * vb[p]; break;
                case BinArithOp.Div: for (int p = 0; p < va.Length; p++) vd[p] = va[p] / vb[p]; break;
            }
            i = va.Length * w;
        }
        switch (op)
        {
            case BinArithOp.Add: for (; i < n; i++) d[i] = a[i] + b[i]; break;
            case BinArithOp.Sub: for (; i < n; i++) d[i] = a[i] - b[i]; break;
            case BinArithOp.Mul: for (; i < n; i++) d[i] = a[i] * b[i]; break;
            case BinArithOp.Div: for (; i < n; i++) d[i] = a[i] / b[i]; break;
            case BinArithOp.Pow: for (; i < n; i++) d[i] = MathF.Pow(a[i], b[i]); break;
        }
    }

    private static void SimdBinFloatScalarR(ReadOnlySpan<float> a, float bv, Span<float> d, BinArithOp op) =>
        SimdBinFloatScalarR(a, bv, d, a.Length, op);

    private static void SimdBinFloatScalarR(ReadOnlySpan<float> a, float bv, Span<float> d, int n, BinArithOp op)
    {
        int i = 0;
        int w = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && n >= w)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a.Slice(0, n));
            var vd = MemoryMarshal.Cast<float, Vector<float>>(d.Slice(0, n));
            if (op == BinArithOp.Pow && bv == 3f)
            {
                for (int p = 0; p < va.Length; p++) { var x = va[p]; vd[p] = x * x * x; }
                i = va.Length * w;
            }
            else if (op == BinArithOp.Pow && bv == 2f)
            {
                for (int p = 0; p < va.Length; p++) { var x = va[p]; vd[p] = x * x; }
                i = va.Length * w;
            }
            else if (op != BinArithOp.Pow)
            {
                var vb = new Vector<float>(bv);
                switch (op)
                {
                    case BinArithOp.Add: for (int p = 0; p < va.Length; p++) vd[p] = va[p] + vb; break;
                    case BinArithOp.Sub: for (int p = 0; p < va.Length; p++) vd[p] = va[p] - vb; break;
                    case BinArithOp.Mul: for (int p = 0; p < va.Length; p++) vd[p] = va[p] * vb; break;
                    case BinArithOp.Div: for (int p = 0; p < va.Length; p++) vd[p] = va[p] / vb; break;
                }
                i = va.Length * w;
            }
        }
        switch (op)
        {
            case BinArithOp.Add: for (; i < n; i++) d[i] = a[i] + bv; break;
            case BinArithOp.Sub: for (; i < n; i++) d[i] = a[i] - bv; break;
            case BinArithOp.Mul: for (; i < n; i++) d[i] = a[i] * bv; break;
            case BinArithOp.Div: for (; i < n; i++) d[i] = a[i] / bv; break;
            case BinArithOp.Pow:
                if (bv == 3f) { for (; i < n; i++) { float x = a[i]; d[i] = x * x * x; } }
                else if (bv == 2f) { for (; i < n; i++) { float x = a[i]; d[i] = x * x; } }
                else { for (; i < n; i++) d[i] = MathF.Pow(a[i], bv); }
                break;
        }
    }

    private static void SimdBinFloatScalarL(float av, ReadOnlySpan<float> b, Span<float> d, BinArithOp op) =>
        SimdBinFloatScalarL(av, b, d, b.Length, op);

    private static void SimdBinFloatScalarL(float av, ReadOnlySpan<float> b, Span<float> d, int n, BinArithOp op)
    {
        int i = 0;
        int w = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && n >= w && op != BinArithOp.Pow)
        {
            var va = new Vector<float>(av);
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b.Slice(0, n));
            var vd = MemoryMarshal.Cast<float, Vector<float>>(d.Slice(0, n));
            switch (op)
            {
                case BinArithOp.Add: for (int p = 0; p < vb.Length; p++) vd[p] = va + vb[p]; break;
                case BinArithOp.Sub: for (int p = 0; p < vb.Length; p++) vd[p] = va - vb[p]; break;
                case BinArithOp.Mul: for (int p = 0; p < vb.Length; p++) vd[p] = va * vb[p]; break;
                case BinArithOp.Div: for (int p = 0; p < vb.Length; p++) vd[p] = va / vb[p]; break;
            }
            i = vb.Length * w;
        }
        switch (op)
        {
            case BinArithOp.Add: for (; i < n; i++) d[i] = av + b[i]; break;
            case BinArithOp.Sub: for (; i < n; i++) d[i] = av - b[i]; break;
            case BinArithOp.Mul: for (; i < n; i++) d[i] = av * b[i]; break;
            case BinArithOp.Div: for (; i < n; i++) d[i] = av / b[i]; break;
            case BinArithOp.Pow: for (; i < n; i++) d[i] = MathF.Pow(av, b[i]); break;
        }
    }

    private static Tensor ExecMod(Tensor a, Tensor b, bool fmod)
    {
        var outShape = Tensor.BroadcastShape(a.Shape, b.Shape);
        var outT = Tensor.Alloc(a.DType, outShape);
        int n = outT.Length;
        if (n == 0) return outT;
        int r = outShape.Length;
        int[] os = outT.Strides, sa = Tensor.BroadcastStrides(a, outShape), sb = Tensor.BroadcastStrides(b, outShape);

        if (a.F != null)
        {
            float[] af = a.F, bf = b.F!, df = outT.F!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, ia = 0, ib = 0;
                for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; }
                float remv = af[ia] % bf[ib];
                if (!fmod && remv != 0f && ((remv < 0f) != (bf[ib] < 0f))) remv += bf[ib];
                df[i] = remv;
            }
        }
        else
        {
            long[] ai = a.I!, bi = b.I!, di = outT.I!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, ia = 0, ib = 0;
                for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; }
                long remv = ai[ia] % bi[ib];
                if (!fmod && remv != 0 && ((remv < 0) != (bi[ib] < 0))) remv += bi[ib];
                di[i] = TruncateInt(remv, a.DType);
            }
        }
        return outT;
    }

    private static Tensor ExecBitShift(Tensor a, Tensor b, bool shiftRight)
    {
        var outShape = Tensor.BroadcastShape(a.Shape, b.Shape);
        var outT = Tensor.Alloc(a.DType, outShape);
        int n = outT.Length;
        if (n == 0) return outT;
        int r = outShape.Length;
        int[] os = outT.Strides, sa = Tensor.BroadcastStrides(a, outShape), sb = Tensor.BroadcastStrides(b, outShape);
        long[] ai = a.I!, bi = b.I!, di = outT.I!;
        int widthBits = a.DType switch { DType.UInt8 => 8, DType.UInt32 => 32, _ => 64 };

        for (int i = 0; i < n; i++)
        {
            int rem = i, ia = 0, ib = 0;
            for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; }
            ulong ua = unchecked((ulong)ai[ia]);
            ulong sh = unchecked((ulong)bi[ib]);
            ulong res;
            if (sh >= (ulong)widthBits) res = 0;
            else res = shiftRight ? (ua >> (int)sh) : (ua << (int)sh);
            di[i] = TruncateInt(unchecked((long)res), a.DType);
        }
        return outT;
    }

    private static Tensor ExecVariadicMinMax(int[] ins, Tensor?[] s, bool isMax)
    {
        Tensor acc = s[ins[0]]!;
        for (int k = 1; k < ins.Length; k++)
        {
            Tensor b = s[ins[k]]!;
            var outShape = Tensor.BroadcastShape(acc.Shape, b.Shape);
            var outT = Tensor.Alloc(acc.DType, outShape);
            int n = outT.Length;
            if (n > 0)
            {
                int r = outShape.Length;
                int[] os = outT.Strides, sa = Tensor.BroadcastStrides(acc, outShape), sb = Tensor.BroadcastStrides(b, outShape);
                if (acc.F != null)
                {
                    float[] af = acc.F, bf = b.F!, df = outT.F!;
                    for (int i = 0; i < n; i++)
                    {
                        int rem = i, ia = 0, ib = 0;
                        for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; }
                        df[i] = isMax ? MathF.Max(af[ia], bf[ib]) : MathF.Min(af[ia], bf[ib]);
                    }
                }
                else
                {
                    long[] ai = acc.I!, bi = b.I!, di = outT.I!;
                    for (int i = 0; i < n; i++)
                    {
                        int rem = i, ia = 0, ib = 0;
                        for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; }
                        di[i] = isMax ? Math.Max(ai[ia], bi[ib]) : Math.Min(ai[ia], bi[ib]);
                    }
                }
            }
            acc = outT;
        }
        return acc;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Tensor ExecUnary(Tensor x, UnaryOp op)
    {
        var outT = Tensor.Alloc(x.DType, (int[])x.Shape.Clone());
        int n = x.Length;
        if (n == 0) return outT;
        if (x.F != null)
        {
            float[] sf = x.F, df = outT.F!;
            switch (op)
            {
                case UnaryOp.Neg: for (int i = 0; i < n; i++) df[i] = -sf[i]; break;
                case UnaryOp.Abs: for (int i = 0; i < n; i++) df[i] = MathF.Abs(sf[i]); break;
                case UnaryOp.Sign: for (int i = 0; i < n; i++) df[i] = sf[i] > 0f ? 1f : (sf[i] < 0f ? -1f : 0f); break;
                case UnaryOp.Log: for (int i = 0; i < n; i++) df[i] = MathF.Log(sf[i]); break;
                case UnaryOp.Tanh:
                    if (n >= 16384 && MaxThreads > 1)
                    {
                        int chunk = (n + MaxThreads - 1) / MaxThreads;
                        Parallel.For(0, MaxThreads, new ParallelOptions { MaxDegreeOfParallelism = MaxThreads }, t =>
                        {
                            int s0 = t * chunk, s1 = Math.Min(n, s0 + chunk);
                            for (int i = s0; i < s1; i++) df[i] = MathF.Tanh(sf[i]);
                        });
                    }
                    else
                    {
                        for (int i = 0; i < n; i++) df[i] = MathF.Tanh(sf[i]);
                    }
                    break;
                case UnaryOp.Round: for (int i = 0; i < n; i++) df[i] = MathF.Round(sf[i], MidpointRounding.ToEven); break;
            }
        }
        else
        {
            long[] si = x.I!, di = outT.I!;
            switch (op)
            {
                case UnaryOp.Neg: for (int i = 0; i < n; i++) di[i] = -si[i]; break;
                case UnaryOp.Abs: for (int i = 0; i < n; i++) di[i] = Math.Abs(si[i]); break;
                case UnaryOp.Sign: for (int i = 0; i < n; i++) di[i] = Math.Sign(si[i]); break;
            }
        }
        return outT;
    }

    private static Tensor ExecNot(Tensor x)
    {
        var outT = Tensor.Alloc(DType.Bool, (int[])x.Shape.Clone());
        bool[] sb = x.B!, db = outT.B!;
        int n = x.Length;
        for (int i = 0; i < n; i++) db[i] = !sb[i];
        return outT;
    }

    private static Tensor ExecIsNaN(Tensor x)
    {
        var outT = Tensor.Alloc(DType.Bool, (int[])x.Shape.Clone());
        float[] sf = x.F!;
        bool[] db = outT.B!;
        int n = x.Length;
        for (int i = 0; i < n; i++) db[i] = float.IsNaN(sf[i]);
        return outT;
    }

    private static Tensor ExecClip(Tensor x, Tensor? minT, Tensor? maxT)
    {
        var outT = Tensor.Alloc(x.DType, (int[])x.Shape.Clone());
        int n = x.Length;
        if (n == 0) return outT;
        if (x.F != null)
        {
            float lo = minT != null ? minT.F![0] : float.NegativeInfinity;
            float hi = maxT != null ? maxT.F![0] : float.PositiveInfinity;
            float[] sf = x.F, df = outT.F!;
            for (int i = 0; i < n; i++)
            {
                float v = sf[i];
                if (v < lo) v = lo;
                if (v > hi) v = hi;
                df[i] = v;
            }
        }
        else
        {
            long lo = minT != null ? minT.I![0] : long.MinValue;
            long hi = maxT != null ? maxT.I![0] : long.MaxValue;
            long[] si = x.I!, di = outT.I!;
            for (int i = 0; i < n; i++)
            {
                long v = si[i];
                if (v < lo) v = lo;
                if (v > hi) v = hi;
                di[i] = v;
            }
        }
        return outT;
    }

    private static Tensor ExecCompare(Tensor a, Tensor b, CmpOp op)
    {
        var outShape = Tensor.BroadcastShape(a.Shape, b.Shape);
        var outT = Tensor.Alloc(DType.Bool, outShape);
        int n = outT.Length;
        if (n == 0) return outT;
        bool same = Tensor.SameShape(a.Shape, b.Shape);
        bool bScalar = b.Length == 1;
        int r = outShape.Length;
        int[] os = outT.Strides, sa = Tensor.BroadcastStrides(a, outShape), sb = Tensor.BroadcastStrides(b, outShape);
        bool[] db = outT.B!;

        if (a.F != null)
        {
            float[] af = a.F, bf = b.F!;
            for (int i = 0; i < n; i++)
            {
                int ia, ib;
                if (same) { ia = i; ib = i; }
                else if (bScalar) { ia = i; ib = 0; }
                else { int rem = i; ia = 0; ib = 0; for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; } }
                float va = af[ia], vb = bf[ib];
                db[i] = op switch { CmpOp.Eq => va == vb, CmpOp.Lt => va < vb, CmpOp.Le => va <= vb, CmpOp.Gt => va > vb, CmpOp.Ge => va >= vb, _ => false };
            }
        }
        else if (a.B != null)
        {
            bool[] ab = a.B, bb = b.B!;
            for (int i = 0; i < n; i++)
            {
                int ia, ib;
                if (same) { ia = i; ib = i; }
                else if (bScalar) { ia = i; ib = 0; }
                else { int rem = i; ia = 0; ib = 0; for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; } }
                db[i] = ab[ia] == bb[ib];
            }
        }
        else
        {
            long[] ai = a.I!, bi = b.I!;
            for (int i = 0; i < n; i++)
            {
                int ia, ib;
                if (same) { ia = i; ib = i; }
                else if (bScalar) { ia = i; ib = 0; }
                else { int rem = i; ia = 0; ib = 0; for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; } }
                long va = ai[ia], vb = bi[ib];
                db[i] = op switch { CmpOp.Eq => va == vb, CmpOp.Lt => va < vb, CmpOp.Le => va <= vb, CmpOp.Gt => va > vb, CmpOp.Ge => va >= vb, _ => false };
            }
        }
        return outT;
    }

    private static Tensor ExecBoolBin(Tensor a, Tensor b, bool isOr)
    {
        var outShape = Tensor.BroadcastShape(a.Shape, b.Shape);
        var outT = Tensor.Alloc(DType.Bool, outShape);
        int n = outT.Length;
        if (n == 0) return outT;
        bool same = Tensor.SameShape(a.Shape, b.Shape);
        int r = outShape.Length;
        int[] os = outT.Strides, sa = Tensor.BroadcastStrides(a, outShape), sb = Tensor.BroadcastStrides(b, outShape);
        bool[] ab = a.B!, bb = b.B!, db = outT.B!;
        for (int i = 0; i < n; i++)
        {
            int ia, ib;
            if (same) { ia = i; ib = i; }
            else { int rem = i; ia = 0; ib = 0; for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ia += c * sa[d]; ib += c * sb[d]; } }
            db[i] = isOr ? (ab[ia] || bb[ib]) : (ab[ia] && bb[ib]);
        }
        return outT;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Tensor ExecWhere(Tensor cond, Tensor x, Tensor y)
    {
        var outShape = Tensor.BroadcastShape3(cond.Shape, x.Shape, y.Shape);
        var outT = Tensor.Alloc(x.DType, outShape);
        int n = outT.Length;
        if (n == 0) return outT;

        int r = outShape.Length;
        int[] os = outT.Strides;
        int[] sc = Tensor.BroadcastStrides(cond, outShape);
        int[] sx = Tensor.BroadcastStrides(x, outShape);
        int[] sy = Tensor.BroadcastStrides(y, outShape);
        bool[] cb = cond.B!;

        if (x.F != null)
        {
            float[] xf = x.F, yf = y.F!, df = outT.F!;
            if (Tensor.SameShape(cond.Shape, outShape) && Tensor.SameShape(x.Shape, outShape) && Tensor.SameShape(y.Shape, outShape))
            {
                for (int i = 0; i < n; i++) df[i] = cb[i] ? xf[i] : yf[i];
                return outT;
            }
            if (Tensor.SameShape(cond.Shape, outShape) && Tensor.SameShape(x.Shape, outShape) && y.Length == 1)
            {
                float y0 = yf[0];
                for (int i = 0; i < n; i++) df[i] = cb[i] ? xf[i] : y0;
                return outT;
            }
            if (Tensor.SameShape(cond.Shape, outShape) && x.Length == 1 && Tensor.SameShape(y.Shape, outShape))
            {
                float x0 = xf[0];
                for (int i = 0; i < n; i++) df[i] = cb[i] ? x0 : yf[i];
                return outT;
            }
            if (IsLeadingBroadcast(outShape, cond.Shape, out int outerC, out int repC))
            {
                bool xSame = Tensor.SameShape(x.Shape, outShape);
                bool ySame = Tensor.SameShape(y.Shape, outShape);
                bool xSc = x.Length == 1, ySc = y.Length == 1;
                if ((xSame || xSc) && (ySame || ySc))
                {
                    for (int o = 0; o < outerC; o++)
                    {
                        int off = o * repC;
                        if (cb[o])
                        {
                            if (xSame) Array.Copy(xf, off, df, off, repC);
                            else Array.Fill(df, xf[0], off, repC);
                        }
                        else
                        {
                            if (ySame) Array.Copy(yf, off, df, off, repC);
                            else Array.Fill(df, yf[0], off, repC);
                        }
                    }
                    return outT;
                }
            }
            for (int i = 0; i < n; i++)
            {
                int rem = i, ic = 0, ix = 0, iy = 0;
                for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ic += c * sc[d]; ix += c * sx[d]; iy += c * sy[d]; }
                df[i] = cb[ic] ? xf[ix] : yf[iy];
            }
        }
        else if (x.B != null)
        {
            bool[] xb = x.B, yb = y.B!, db = outT.B!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, ic = 0, ix = 0, iy = 0;
                for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ic += c * sc[d]; ix += c * sx[d]; iy += c * sy[d]; }
                db[i] = cb[ic] ? xb[ix] : yb[iy];
            }
        }
        else
        {
            long[] xi = x.I!, yi = y.I!, di = outT.I!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, ic = 0, ix = 0, iy = 0;
                for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ic += c * sc[d]; ix += c * sx[d]; iy += c * sy[d]; }
                di[i] = cb[ic] ? xi[ix] : yi[iy];
            }
        }
        return outT;
    }

    private static Tensor ExecShape(Tensor x, int start, int? end)
    {
        int r = x.Rank;
        int s = start < 0 ? Math.Max(0, start + r) : Math.Min(r, start);
        int e = end.HasValue ? (end.Value < 0 ? Math.Max(0, end.Value + r) : Math.Min(r, end.Value)) : r;
        int len = Math.Max(0, e - s);
        var arr = new long[len];
        for (int i = 0; i < len; i++) arr[i] = x.Shape[s + i];
        return new Tensor(DType.Int64, new[] { len }, i: arr);
    }

    private static Tensor ExecReshape(Tensor x, Tensor shapeT, bool allowZero)
    {
        long[] req = shapeT.I!;
        int reqLen = shapeT.Length;
        var outShape = new int[reqLen];
        int negIdx = -1;
        long known = 1;
        for (int i = 0; i < reqLen; i++)
        {
            long d = req[i];
            if (d == -1)
            {
                negIdx = i;
            }
            else if (d == 0 && !allowZero)
            {
                outShape[i] = x.Shape[i];
                known *= outShape[i];
            }
            else
            {
                outShape[i] = (int)d;
                known *= outShape[i];
            }
        }
        if (negIdx >= 0)
            outShape[negIdx] = known == 0 ? 0 : (int)(x.Length / known);
        return x.CloneWithShape(outShape);
    }

    private static Tensor ExecUnsqueeze(Tensor x, Tensor axesT)
    {
        int newRank = x.Rank + axesT.Length;
        var isNew = new bool[newRank];
        for (int i = 0; i < axesT.Length; i++)
            isNew[Tensor.NormalizeAxis((int)axesT.I![i], newRank)] = true;
        var outShape = new int[newRank];
        int src = 0;
        for (int i = 0; i < newRank; i++)
            outShape[i] = isNew[i] ? 1 : x.Shape[src++];
        return x.CloneWithShape(outShape);
    }

    private static Tensor ExecSqueeze(Tensor x, Tensor? axesT)
    {
        var remove = new bool[x.Rank];
        if (axesT != null)
        {
            for (int i = 0; i < axesT.Length; i++)
                remove[Tensor.NormalizeAxis((int)axesT.I![i], x.Rank)] = true;
        }
        else
        {
            for (int i = 0; i < x.Rank; i++)
                if (x.Shape[i] == 1) remove[i] = true;
        }
        var list = new List<int>(x.Rank);
        for (int i = 0; i < x.Rank; i++)
            if (!remove[i]) list.Add(x.Shape[i]);
        return x.CloneWithShape(list.ToArray());
    }

    private static Tensor ExecExpand(Tensor x, Tensor shapeT)
    {
        var target = new int[shapeT.Length];
        for (int i = 0; i < target.Length; i++) target[i] = (int)shapeT.I![i];
        var outShape = Tensor.BroadcastShape(x.Shape, target);
        var outT = Tensor.Alloc(x.DType, outShape);
        int n = outT.Length;
        if (n == 0) return outT;
        int r = outShape.Length;
        int[] os = outT.Strides, sx = Tensor.BroadcastStrides(x, outShape);

        if (x.F != null)
        {
            float[] sf = x.F, df = outT.F!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, ix = 0;
                for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ix += c * sx[d]; }
                df[i] = sf[ix];
            }
        }
        else if (x.B != null)
        {
            bool[] sb = x.B, db = outT.B!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, ix = 0;
                for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ix += c * sx[d]; }
                db[i] = sb[ix];
            }
        }
        else
        {
            long[] si = x.I!, di = outT.I!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, ix = 0;
                for (int d = 0; d < r; d++) { int c = rem / os[d]; rem %= os[d]; ix += c * sx[d]; }
                di[i] = si[ix];
            }
        }
        return outT;
    }

    private static Tensor ExecConstantOfShape(Tensor shapeT, Tensor? valAttr)
    {
        var outShape = new int[shapeT.Length];
        for (int i = 0; i < outShape.Length; i++) outShape[i] = (int)shapeT.I![i];
        DType dt = valAttr?.DType ?? DType.Float32;
        var outT = Tensor.Alloc(dt, outShape);
        if (outT.Length == 0) return outT;
        if (outT.F != null)
        {
            float v = valAttr != null ? valAttr.F![0] : 0f;
            Array.Fill(outT.F, v, 0, outT.Length);
        }
        else if (outT.B != null)
        {
            bool v = valAttr != null && valAttr.B![0];
            Array.Fill(outT.B, v, 0, outT.Length);
        }
        else if (outT.I != null)
        {
            long v = valAttr != null ? valAttr.I![0] : 0L;
            Array.Fill(outT.I, v, 0, outT.Length);
        }
        return outT;
    }

    private static Tensor ExecRange(Tensor startT, Tensor limitT, Tensor deltaT)
    {
        if (startT.F != null)
        {
            float st = startT.F[0], li = limitT.F![0], dl = deltaT.F![0];
            int cnt = Math.Max(0, (int)Math.Ceiling((li - st) / dl));
            var arr = new float[cnt];
            for (int i = 0; i < cnt; i++) arr[i] = st + i * dl;
            return new Tensor(DType.Float32, new[] { cnt }, f: arr);
        }
        else
        {
            long st = startT.I![0], li = limitT.I![0], dl = deltaT.I![0];
            int cnt = Math.Max(0, (int)Math.Ceiling((double)(li - st) / dl));
            var arr = new long[cnt];
            for (int i = 0; i < cnt; i++) arr[i] = st + i * dl;
            return new Tensor(startT.DType, new[] { cnt }, i: arr);
        }
    }
}
