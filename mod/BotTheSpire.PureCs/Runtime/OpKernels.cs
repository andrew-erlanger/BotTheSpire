using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace BotTheSpire.PureCs.Runtime;

/// <summary>
/// High-performance pure-C# .NET 9 SIMD kernels for Gemm, MatMul, LayerNorm, Softmax,
/// Gather/Scatter, Slice/Split/Concat, Reduce, CumSum, and TopK.
/// Zero native calls, zero unsafe blocks, zero NuGet packages — uses core BCL System.Numerics.Vector&lt;float&gt;
/// (JIT compiles directly to AVX2/AVX-512 on x86-64 and NEON on Apple Silicon ARM64).
/// </summary>
internal static class OpKernels
{
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float SimdDot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = a.Length;
        int w = Vector<float>.Count;
        float sum = 0f;
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= w)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a);
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b);
            var acc0 = Vector<float>.Zero;
            var acc1 = Vector<float>.Zero;
            int vn = va.Length;
            int p = 0;
            for (; p + 1 < vn; p += 2)
            {
                acc0 += va[p] * vb[p];
                acc1 += va[p + 1] * vb[p + 1];
            }
            if (p < vn) acc0 += va[p] * vb[p];
            sum = Vector.Sum(acc0 + acc1);
            i = vn * w;
        }
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void SimdDot2x4(
        ReadOnlySpan<float> a0, ReadOnlySpan<float> a1,
        ReadOnlySpan<float> b0, ReadOnlySpan<float> b1, ReadOnlySpan<float> b2, ReadOnlySpan<float> b3,
        out float d00, out float d01, out float d02, out float d03,
        out float d10, out float d11, out float d12, out float d13)
    {
        int n = a0.Length;
        int w = Vector<float>.Count;
        d00 = d01 = d02 = d03 = d10 = d11 = d12 = d13 = 0f;
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= w)
        {
            var va0 = MemoryMarshal.Cast<float, Vector<float>>(a0);
            var va1 = MemoryMarshal.Cast<float, Vector<float>>(a1);
            var vb0 = MemoryMarshal.Cast<float, Vector<float>>(b0);
            var vb1 = MemoryMarshal.Cast<float, Vector<float>>(b1);
            var vb2 = MemoryMarshal.Cast<float, Vector<float>>(b2);
            var vb3 = MemoryMarshal.Cast<float, Vector<float>>(b3);
            var c00 = Vector<float>.Zero; var c01 = Vector<float>.Zero; var c02 = Vector<float>.Zero; var c03 = Vector<float>.Zero;
            var c10 = Vector<float>.Zero; var c11 = Vector<float>.Zero; var c12 = Vector<float>.Zero; var c13 = Vector<float>.Zero;
            int vn = va0.Length;
            for (int p = 0; p < vn; p++)
            {
                var x0 = va0[p];
                var x1 = va1[p];
                var y0 = vb0[p];
                var y1 = vb1[p];
                var y2 = vb2[p];
                var y3 = vb3[p];
                c00 += x0 * y0; c01 += x0 * y1; c02 += x0 * y2; c03 += x0 * y3;
                c10 += x1 * y0; c11 += x1 * y1; c12 += x1 * y2; c13 += x1 * y3;
            }
            d00 = Vector.Sum(c00); d01 = Vector.Sum(c01); d02 = Vector.Sum(c02); d03 = Vector.Sum(c03);
            d10 = Vector.Sum(c10); d11 = Vector.Sum(c11); d12 = Vector.Sum(c12); d13 = Vector.Sum(c13);
            i = vn * w;
        }
        for (; i < n; i++)
        {
            float x0 = a0[i], x1 = a1[i];
            float y0 = b0[i], y1 = b1[i], y2 = b2[i], y3 = b3[i];
            d00 += x0 * y0; d01 += x0 * y1; d02 += x0 * y2; d03 += x0 * y3;
            d10 += x1 * y0; d11 += x1 * y1; d12 += x1 * y2; d13 += x1 * y3;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void SimdDot4(
        ReadOnlySpan<float> a,
        ReadOnlySpan<float> b0, ReadOnlySpan<float> b1, ReadOnlySpan<float> b2, ReadOnlySpan<float> b3,
        out float d0, out float d1, out float d2, out float d3)
    {
        int n = a.Length;
        int w = Vector<float>.Count;
        d0 = d1 = d2 = d3 = 0f;
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= w)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a);
            var vb0 = MemoryMarshal.Cast<float, Vector<float>>(b0);
            var vb1 = MemoryMarshal.Cast<float, Vector<float>>(b1);
            var vb2 = MemoryMarshal.Cast<float, Vector<float>>(b2);
            var vb3 = MemoryMarshal.Cast<float, Vector<float>>(b3);
            var acc0 = Vector<float>.Zero;
            var acc1 = Vector<float>.Zero;
            var acc2 = Vector<float>.Zero;
            var acc3 = Vector<float>.Zero;
            int vn = va.Length;
            for (int p = 0; p < vn; p++)
            {
                var x = va[p];
                acc0 += x * vb0[p];
                acc1 += x * vb1[p];
                acc2 += x * vb2[p];
                acc3 += x * vb3[p];
            }
            d0 = Vector.Sum(acc0);
            d1 = Vector.Sum(acc1);
            d2 = Vector.Sum(acc2);
            d3 = Vector.Sum(acc3);
            i = vn * w;
        }
        for (; i < n; i++)
        {
            float x = a[i];
            d0 += x * b0[i];
            d1 += x * b1[i];
            d2 += x * b2[i];
            d3 += x * b3[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float SimdSum(ReadOnlySpan<float> a)
    {
        int n = a.Length;
        int w = Vector<float>.Count;
        float sum = 0f;
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= w)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a);
            var acc = Vector<float>.Zero;
            for (int p = 0; p < va.Length; p++) acc += va[p];
            sum = Vector.Sum(acc);
            i = va.Length * w;
        }
        for (; i < n; i++) sum += a[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float SimdMax(ReadOnlySpan<float> a)
    {
        float mx = float.NegativeInfinity;
        for (int i = 0; i < a.Length; i++)
            if (a[i] > mx) mx = a[i];
        return mx;
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Tensor Gemm(Tensor a, Tensor b, Tensor? c, float alpha, float beta, bool transA, bool transB, int maxThreads)
    {
        if (a.Rank != 2 || b.Rank != 2)
            throw new InvalidOperationException("Gemm expects 2D matrices");

        int m = transA ? a.Shape[1] : a.Shape[0];
        int k = transA ? a.Shape[0] : a.Shape[1];
        int kb = transB ? b.Shape[1] : b.Shape[0];
        int n = transB ? b.Shape[0] : b.Shape[1];
        if (k != kb)
            throw new InvalidOperationException($"Gemm shape mismatch: K={k} vs {kb}");

        var outT = Tensor.Alloc(DType.Float32, new[] { m, n });
        if (m == 0 || n == 0) return outT;

        float[] af = transA ? Transpose2D(a.F!, a.Shape[0], a.Shape[1]) : a.F!;
        // For fast SIMD dot(row_i(A), row_j(B_T)), we want B stored as [N, K]!
        // When transB=true (all 74 Gemm nodes in SpireNet!), B is ALREADY [N, K] contiguous!
        float[] bt = transB ? b.F! : (b.TransposedF ?? Transpose2D(b.F!, b.Shape[0], b.Shape[1]));
        float[] of = outT.F!;
        float[]? cf = c?.F;
        int cLen = cf?.Length ?? 0;
        bool cIs1D = c != null && (c.Rank == 1 || (c.Rank == 2 && c.Shape[0] == 1 && c.Shape[1] == n));
        bool cIsScalar = c != null && cLen == 1;
        bool cIs2D = c != null && c.Rank == 2 && c.Shape[0] == m && c.Shape[1] == n;
        bool unitScale = alpha == 1f && beta == 1f;

        long flops = (long)m * n * k;
        if (maxThreads > 1 && flops >= 65536 && m >= 8)
        {
            var opts = new ParallelOptions { MaxDegreeOfParallelism = maxThreads };
            int chunk = Math.Max(2, (m + maxThreads * 2 - 1) / (maxThreads * 2));
            if ((chunk & 1) != 0) chunk++;
            Parallel.For(0, (m + chunk - 1) / chunk, opts, block =>
            {
                int r0 = block * chunk;
                int r1 = Math.Min(m, r0 + chunk);
                GemmRows(af, bt, cf, of, r0, r1, n, k, alpha, beta, unitScale, cIs1D, cIsScalar, cIs2D);
            });
        }
        else if (maxThreads > 1 && flops >= 65536 && n >= 64)
        {
            var opts = new ParallelOptions { MaxDegreeOfParallelism = maxThreads };
            int chunk = Math.Max(16, (n + maxThreads * 2 - 1) / (maxThreads * 2));
            Parallel.For(0, (n + chunk - 1) / chunk, opts, block =>
            {
                int c0 = block * chunk;
                int c1 = Math.Min(n, c0 + chunk);
                GemmCols(af, bt, cf, of, m, c0, c1, n, k, alpha, beta, unitScale, cIs1D, cIsScalar, cIs2D);
            });
        }
        else
        {
            GemmRows(af, bt, cf, of, 0, m, n, k, alpha, beta, unitScale, cIs1D, cIsScalar, cIs2D);
        }
        return outT;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void GemmRows(
        float[] af, float[] bt, float[]? cf, float[] of,
        int r0, int r1, int n, int k,
        float alpha, float beta, bool unitScale,
        bool cIs1D, bool cIsScalar, bool cIs2D)
    {
        int i = r0;
        // 2-row x 4-col SIMD register-blocked fast path: cuts weight matrix B traffic in HALF and keeps 8 FMA accumulators live!
        if (unitScale && (cf == null || cIs1D))
        {
            for (; i + 1 < r1; i += 2)
            {
                var a0 = new ReadOnlySpan<float>(af, i * k, k);
                var a1 = new ReadOnlySpan<float>(af, (i + 1) * k, k);
                int o0 = i * n, o1 = (i + 1) * n;
                int j = 0;
                for (; j + 3 < n; j += 4)
                {
                    SimdDot2x4(
                        a0, a1,
                        new ReadOnlySpan<float>(bt, j * k, k),
                        new ReadOnlySpan<float>(bt, (j + 1) * k, k),
                        new ReadOnlySpan<float>(bt, (j + 2) * k, k),
                        new ReadOnlySpan<float>(bt, (j + 3) * k, k),
                        out float d00, out float d01, out float d02, out float d03,
                        out float d10, out float d11, out float d12, out float d13);
                    if (cf == null)
                    {
                        of[o0 + j] = d00; of[o0 + j + 1] = d01; of[o0 + j + 2] = d02; of[o0 + j + 3] = d03;
                        of[o1 + j] = d10; of[o1 + j + 1] = d11; of[o1 + j + 2] = d12; of[o1 + j + 3] = d13;
                    }
                    else
                    {
                        float c0 = cf[j], c1 = cf[j + 1], c2 = cf[j + 2], c3 = cf[j + 3];
                        of[o0 + j] = d00 + c0; of[o0 + j + 1] = d01 + c1; of[o0 + j + 2] = d02 + c2; of[o0 + j + 3] = d03 + c3;
                        of[o1 + j] = d10 + c0; of[o1 + j + 1] = d11 + c1; of[o1 + j + 2] = d12 + c2; of[o1 + j + 3] = d13 + c3;
                    }
                }
                for (; j < n; j++)
                {
                    var bCol = new ReadOnlySpan<float>(bt, j * k, k);
                    float bBias = cf != null ? cf[j] : 0f;
                    of[o0 + j] = SimdDot(a0, bCol) + bBias;
                    of[o1 + j] = SimdDot(a1, bCol) + bBias;
                }
            }
        }
        for (; i < r1; i++)
        {
            var aRow = new ReadOnlySpan<float>(af, i * k, k);
            int oBase = i * n;
            int j = 0;
            // 4-way SIMD register-blocked inner loop over output columns: loads aRow ONCE per 4 columns
            for (; j + 3 < n; j += 4)
            {
                SimdDot4(
                    aRow,
                    new ReadOnlySpan<float>(bt, j * k, k),
                    new ReadOnlySpan<float>(bt, (j + 1) * k, k),
                    new ReadOnlySpan<float>(bt, (j + 2) * k, k),
                    new ReadOnlySpan<float>(bt, (j + 3) * k, k),
                    out float d0, out float d1, out float d2, out float d3);
                if (cf == null)
                {
                    of[oBase + j] = unitScale ? d0 : alpha * d0;
                    of[oBase + j + 1] = unitScale ? d1 : alpha * d1;
                    of[oBase + j + 2] = unitScale ? d2 : alpha * d2;
                    of[oBase + j + 3] = unitScale ? d3 : alpha * d3;
                }
                else if (cIs1D)
                {
                    of[oBase + j] = unitScale ? d0 + cf[j] : alpha * d0 + beta * cf[j];
                    of[oBase + j + 1] = unitScale ? d1 + cf[j + 1] : alpha * d1 + beta * cf[j + 1];
                    of[oBase + j + 2] = unitScale ? d2 + cf[j + 2] : alpha * d2 + beta * cf[j + 2];
                    of[oBase + j + 3] = unitScale ? d3 + cf[j + 3] : alpha * d3 + beta * cf[j + 3];
                }
                else if (cIsScalar)
                {
                    float cv = unitScale ? cf[0] : beta * cf[0];
                    of[oBase + j] = (unitScale ? d0 : alpha * d0) + cv;
                    of[oBase + j + 1] = (unitScale ? d1 : alpha * d1) + cv;
                    of[oBase + j + 2] = (unitScale ? d2 : alpha * d2) + cv;
                    of[oBase + j + 3] = (unitScale ? d3 : alpha * d3) + cv;
                }
                else
                {
                    int cb = cIs2D ? oBase : 0;
                    of[oBase + j] = unitScale ? d0 + cf[cb + j] : alpha * d0 + beta * cf[cb + j];
                    of[oBase + j + 1] = unitScale ? d1 + cf[cb + j + 1] : alpha * d1 + beta * cf[cb + j + 1];
                    of[oBase + j + 2] = unitScale ? d2 + cf[cb + j + 2] : alpha * d2 + beta * cf[cb + j + 2];
                    of[oBase + j + 3] = unitScale ? d3 + cf[cb + j + 3] : alpha * d3 + beta * cf[cb + j + 3];
                }
            }
            for (; j < n; j++)
            {
                float d = SimdDot(aRow, new ReadOnlySpan<float>(bt, j * k, k));
                if (cf == null) of[oBase + j] = unitScale ? d : alpha * d;
                else
                {
                    float cv = cIs1D ? cf[j] : (cIsScalar ? cf[0] : cf[oBase + j]);
                    of[oBase + j] = unitScale ? d + cv : alpha * d + beta * cv;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void GemmCols(
        float[] af, float[] bt, float[]? cf, float[] of,
        int m, int c0, int c1, int n, int k,
        float alpha, float beta, bool unitScale,
        bool cIs1D, bool cIsScalar, bool cIs2D)
    {
        for (int i = 0; i < m; i++)
        {
            var aRow = new ReadOnlySpan<float>(af, i * k, k);
            int oBase = i * n;
            for (int j = c0; j < c1; j++)
            {
                float d = SimdDot(aRow, new ReadOnlySpan<float>(bt, j * k, k));
                if (cf == null) of[oBase + j] = unitScale ? d : alpha * d;
                else
                {
                    float cv = cIs1D ? cf[j] : (cIsScalar ? cf[0] : cf[oBase + j]);
                    of[oBase + j] = unitScale ? d + cv : alpha * d + beta * cv;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Tensor MatMul(Tensor a, Tensor b, int maxThreads)
    {
        if (a.DType != DType.Float32 || b.DType != DType.Float32)
            throw new NotSupportedException("MatMul currently supports Float32");

        // Handle 1D vectors per NumPy/ONNX MatMul semantics
        bool squeezeA = a.Rank == 1;
        bool squeezeB = b.Rank == 1;
        Tensor ta = squeezeA ? a.CloneWithShape(new[] { 1, a.Shape[0] }) : a;
        Tensor tb = squeezeB ? b.CloneWithShape(new[] { b.Shape[0], 1 }) : b;

        int m = ta.Shape[^2];
        int k = ta.Shape[^1];
        int kb = tb.Shape[^2];
        int n = tb.Shape[^1];
        if (k != kb)
            throw new InvalidOperationException($"MatMul inner dim mismatch: {k} vs {kb}");

        // Fast path: 2D x 2D OR single-batch 3D+ x 2D/3D+ (nBatch == 1, e.g. [1, T, D] @ [D, 4D] in Transformer blocks!)
        if (ta.Rank == 2 && tb.Rank == 2)
        {
            var res2 = Gemm(ta, tb, null, 1f, 0f, false, false, maxThreads);
            return UnwrapMatMul1D(res2, squeezeA, squeezeB);
        }

        // Batched N-D MatMul with broadcasting over batch dims
        int[] batchA = ta.Shape[..^2];
        int[] batchB = tb.Shape[..^2];
        int[] batchOut = Tensor.BroadcastShape(batchA, batchB);
        var outShape = new int[batchOut.Length + 2];
        Array.Copy(batchOut, outShape, batchOut.Length);
        outShape[^2] = m;
        outShape[^1] = n;

        int nBatch = 1;
        for (int i = 0; i < batchOut.Length; i++) nBatch *= batchOut[i];

        // Single-batch N-D MatMul (all Transformer QKV/Proj/FFN layers!) -> route straight to multi-threaded SimdDot4 Gemm!
        if (nBatch == 1)
        {
            var a2 = ta.CloneWithShape(new[] { m, k });
            var b2 = tb.CloneWithShape(new[] { k, n });
            b2.TransposedF = tb.TransposedF;
            var res2 = Gemm(a2, b2, null, 1f, 0f, false, false, maxThreads);
            return UnwrapMatMul1D(res2.CloneWithShape(outShape), squeezeA, squeezeB);
        }

        var outT = Tensor.Alloc(DType.Float32, outShape);
        if (outT.Length == 0) return UnwrapMatMul1D(outT, squeezeA, squeezeB);

        int[] bStridesOut = Tensor.ComputeStrides(batchOut, out _);
        int[] bStridesA = ComputeBatchBroadcastStrides(batchA, batchOut, m * k);
        int[] bStridesB = ComputeBatchBroadcastStrides(batchB, batchOut, k * n);

        float[] af = ta.F!;
        float[] bf = tb.F!;
        float[] of = outT.F!;
        bool bHasConstT = tb.Rank == 2 && tb.TransposedF != null;
        float[]? constBt = bHasConstT ? tb.TransposedF : null;

        long totalFlops = (long)nBatch * m * n * k;
        if (maxThreads > 1 && totalFlops >= 65536 && nBatch >= 2)
        {
            var opts = new ParallelOptions { MaxDegreeOfParallelism = maxThreads };
            Parallel.For(0, nBatch, opts, bi =>
            {
                ComputeBatchMatMulSlice(bi, batchOut.Length, bStridesOut, bStridesA, bStridesB, af, bf, constBt, of, m, n, k);
            });
        }
        else
        {
            for (int bi = 0; bi < nBatch; bi++)
                ComputeBatchMatMulSlice(bi, batchOut.Length, bStridesOut, bStridesA, bStridesB, af, bf, constBt, of, m, n, k);
        }

        return UnwrapMatMul1D(outT, squeezeA, squeezeB);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ComputeBatchMatMulSlice(
        int bi, int bRank, int[] bStridesOut, int[] bStridesA, int[] bStridesB,
        float[] af, float[] bf, float[]? constBt, float[] of, int m, int n, int k)
    {
        int rem = bi;
        int offA = 0, offB = 0;
        for (int d = 0; d < bRank; d++)
        {
            int coord = rem / bStridesOut[d];
            rem %= bStridesOut[d];
            offA += coord * bStridesA[d];
            offB += coord * bStridesB[d];
        }
        int offO = bi * m * n;

        float[] bt;
        if (constBt != null)
        {
            bt = constBt;
        }
        else
        {
            bt = new float[n * k];
            for (int r = 0; r < k; r++)
            {
                int rOff = offB + r * n;
                for (int c = 0; c < n; c++)
                    bt[c * k + r] = bf[rOff + c];
            }
        }

        for (int i = 0; i < m; i++)
        {
            var aRow = new ReadOnlySpan<float>(af, offA + i * k, k);
            int oRow = offO + i * n;
            int j = 0;
            for (; j + 3 < n; j += 4)
            {
                SimdDot4(
                    aRow,
                    new ReadOnlySpan<float>(bt, j * k, k),
                    new ReadOnlySpan<float>(bt, (j + 1) * k, k),
                    new ReadOnlySpan<float>(bt, (j + 2) * k, k),
                    new ReadOnlySpan<float>(bt, (j + 3) * k, k),
                    out of[oRow + j], out of[oRow + j + 1], out of[oRow + j + 2], out of[oRow + j + 3]);
            }
            for (; j < n; j++)
                of[oRow + j] = SimdDot(aRow, new ReadOnlySpan<float>(bt, j * k, k));
        }
    }

    private static int[] ComputeBatchBroadcastStrides(int[] batchIn, int[] batchOut, int matSize)
    {
        int rOut = batchOut.Length;
        int rIn = batchIn.Length;
        int pad = rOut - rIn;
        var inStrides = new int[rIn];
        int acc = matSize;
        for (int i = rIn - 1; i >= 0; i--)
        {
            inStrides[i] = acc;
            acc *= batchIn[i];
        }
        var res = new int[rOut];
        for (int i = 0; i < rOut; i++)
            res[i] = (i < pad || batchIn[i - pad] == 1) ? 0 : inStrides[i - pad];
        return res;
    }

    private static Tensor UnwrapMatMul1D(Tensor res, bool squeezeA, bool squeezeB)
    {
        if (!squeezeA && !squeezeB) return res;
        if (squeezeA && squeezeB) return res.CloneWithShape(Array.Empty<int>());
        if (squeezeA)
        {
            var s = new int[res.Rank - 1];
            Array.Copy(res.Shape, 0, s, 0, res.Rank - 2);
            s[^1] = res.Shape[^1];
            return res.CloneWithShape(s);
        }
        else
        {
            var s = new int[res.Rank - 1];
            Array.Copy(res.Shape, 0, s, 0, res.Rank - 1);
            return res.CloneWithShape(s);
        }
    }

    private static float[] Transpose2D(float[] src, int rows, int cols)
    {
        var dst = new float[rows * cols];
        for (int r = 0; r < rows; r++)
        {
            int rOff = r * cols;
            for (int c = 0; c < cols; c++)
                dst[c * rows + r] = src[rOff + c];
        }
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Tensor LayerNormalization(Tensor x, Tensor scale, Tensor? bias, int axis, float eps)
    {
        int ax = Tensor.NormalizeAxis(axis, x.Rank);
        int outer = 1;
        for (int i = 0; i < ax; i++) outer *= x.Shape[i];
        int inner = 1;
        for (int i = ax; i < x.Rank; i++) inner *= x.Shape[i];

        var outT = Tensor.Alloc(DType.Float32, (int[])x.Shape.Clone());
        if (outer == 0 || inner == 0) return outT;

        float[] xf = x.F!;
        float[] sf = scale.F!;
        float[]? bf = bias?.F;
        float[] of = outT.F!;
        float invInner = 1f / inner;

        for (int o = 0; o < outer; o++)
        {
            int off = o * inner;
            var row = new ReadOnlySpan<float>(xf, off, inner);
            float mean = SimdSum(row) * invInner;
            double varSum = 0;
            for (int i = 0; i < inner; i++)
            {
                double d = xf[off + i] - mean;
                varSum += d * d;
            }
            float invStd = (float)(1.0 / Math.Sqrt(varSum * invInner + eps));
            if (bf != null)
            {
                for (int i = 0; i < inner; i++)
                    of[off + i] = (xf[off + i] - mean) * invStd * sf[i] + bf[i];
            }
            else
            {
                for (int i = 0; i < inner; i++)
                    of[off + i] = (xf[off + i] - mean) * invStd * sf[i];
            }
        }
        return outT;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Tensor Softmax(Tensor x, int axis)
    {
        int ax = Tensor.NormalizeAxis(axis, x.Rank);
        int outer = 1;
        for (int i = 0; i < ax; i++) outer *= x.Shape[i];
        int dim = x.Shape[ax];
        int inner = 1;
        for (int i = ax + 1; i < x.Rank; i++) inner *= x.Shape[i];

        var outT = Tensor.Alloc(DType.Float32, (int[])x.Shape.Clone());
        if (outT.Length == 0) return outT;

        float[] xf = x.F!;
        float[] of = outT.F!;
        if (inner == 1)
        {
            for (int o = 0; o < outer; o++)
            {
                int off = o * dim;
                var row = new ReadOnlySpan<float>(xf, off, dim);
                float mx = SimdMax(row);
                float sum = 0f;
                for (int i = 0; i < dim; i++)
                {
                    float e = MathF.Exp(xf[off + i] - mx);
                    of[off + i] = e;
                    sum += e;
                }
                float inv = 1f / sum;
                for (int i = 0; i < dim; i++)
                    of[off + i] *= inv;
            }
        }
        else
        {
            for (int o = 0; o < outer; o++)
            {
                for (int j = 0; j < inner; j++)
                {
                    int baseOff = o * dim * inner + j;
                    float mx = float.NegativeInfinity;
                    for (int i = 0; i < dim; i++)
                    {
                        float v = xf[baseOff + i * inner];
                        if (v > mx) mx = v;
                    }
                    float sum = 0f;
                    for (int i = 0; i < dim; i++)
                    {
                        float e = MathF.Exp(xf[baseOff + i * inner] - mx);
                        of[baseOff + i * inner] = e;
                        sum += e;
                    }
                    float inv = 1f / sum;
                    for (int i = 0; i < dim; i++)
                        of[baseOff + i * inner] *= inv;
                }
            }
        }
        return outT;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Tensor Transpose(Tensor x, int[]? perm)
    {
        int r = x.Rank;
        int[] p = perm ?? Enumerable.Range(0, r).Reverse().ToArray();
        var outShape = new int[r];
        for (int i = 0; i < r; i++) outShape[i] = x.Shape[p[i]];
        var outT = Tensor.Alloc(x.DType, outShape);
        if (outT.Length == 0) return outT;

        // Fast path: 2D float32 transpose
        if (r == 2 && p[0] == 1 && p[1] == 0 && x.F != null)
        {
            int rows = x.Shape[0], cols = x.Shape[1];
            float[] sf = x.F, df = outT.F!;
            for (int i = 0; i < rows; i++)
            {
                int ro = i * cols;
                for (int j = 0; j < cols; j++) df[j * rows + i] = sf[ro + j];
            }
            return outT;
        }

        // Fast path: 3D (0, 2, 1) float32
        if (r == 3 && p[0] == 0 && p[1] == 2 && p[2] == 1 && x.F != null)
        {
            int d0 = x.Shape[0], d1 = x.Shape[1], d2 = x.Shape[2];
            float[] sf = x.F, df = outT.F!;
            for (int a = 0; a < d0; a++)
            {
                int ab = a * d1 * d2;
                for (int b = 0; b < d1; b++)
                    for (int c = 0; c < d2; c++)
                        df[ab + c * d1 + b] = sf[ab + b * d2 + c];
            }
            return outT;
        }

        // Fast path: 4D (0, 2, 1, 3) float32 (multi-head attention [B, T, H, Dh] <-> [B, H, T, Dh])
        if (r == 4 && p[0] == 0 && p[1] == 2 && p[2] == 1 && p[3] == 3 && x.F != null)
        {
            int d0 = x.Shape[0], d1 = x.Shape[1], d2 = x.Shape[2], d3 = x.Shape[3];
            float[] sf = x.F, df = outT.F!;
            for (int a = 0; a < d0; a++)
            {
                int aIn = a * d1 * d2 * d3;
                int aOut = a * d2 * d1 * d3;
                for (int b = 0; b < d1; b++)
                    for (int c = 0; c < d2; c++)
                        Array.Copy(sf, aIn + (b * d2 + c) * d3, df, aOut + (c * d1 + b) * d3, d3);
            }
            return outT;
        }

        var inStridesPerm = new int[r];
        for (int i = 0; i < r; i++) inStridesPerm[i] = x.Strides[p[i]];
        int[] outStrides = outT.Strides;
        int n = outT.Length;

        if (x.F != null)
        {
            float[] sf = x.F, df = outT.F!;
            for (int idx = 0; idx < n; idx++)
            {
                int rem = idx, src = 0;
                for (int d = 0; d < r; d++) { int c = rem / outStrides[d]; rem %= outStrides[d]; src += c * inStridesPerm[d]; }
                df[idx] = sf[src];
            }
        }
        else if (x.B != null)
        {
            bool[] sb = x.B, db = outT.B!;
            for (int idx = 0; idx < n; idx++)
            {
                int rem = idx, src = 0;
                for (int d = 0; d < r; d++) { int c = rem / outStrides[d]; rem %= outStrides[d]; src += c * inStridesPerm[d]; }
                db[idx] = sb[src];
            }
        }
        else
        {
            long[] si = x.I!, di = outT.I!;
            for (int idx = 0; idx < n; idx++)
            {
                int rem = idx, src = 0;
                for (int d = 0; d < r; d++) { int c = rem / outStrides[d]; rem %= outStrides[d]; src += c * inStridesPerm[d]; }
                di[idx] = si[src];
            }
        }
        return outT;
    }

    public static Tensor Concat(Tensor[] inputs, int axis)
    {
        int r = inputs[0].Rank;
        int ax = Tensor.NormalizeAxis(axis, r);
        var outShape = (int[])inputs[0].Shape.Clone();
        int sumDim = 0;
        for (int k = 0; k < inputs.Length; k++) sumDim += inputs[k].Shape[ax];
        outShape[ax] = sumDim;

        var outT = Tensor.Alloc(inputs[0].DType, outShape);
        if (outT.Length == 0) return outT;

        int outer = 1;
        for (int i = 0; i < ax; i++) outer *= outShape[i];
        int inner = 1;
        for (int i = ax + 1; i < r; i++) inner *= outShape[i];

        int outAxisStride = sumDim * inner;
        int axisOffset = 0;
        for (int k = 0; k < inputs.Length; k++)
        {
            var inp = inputs[k];
            int block = inp.Shape[ax] * inner;
            if (block > 0)
            {
                for (int o = 0; o < outer; o++)
                {
                    int srcOff = o * block;
                    int dstOff = o * outAxisStride + axisOffset * inner;
                    CopyBlock(inp, srcOff, outT, dstOff, block);
                }
            }
            axisOffset += inp.Shape[ax];
        }
        return outT;
    }

    public static Tensor[] Split(Tensor x, Tensor? splitSizes, int axis, int nOutputs)
    {
        int ax = Tensor.NormalizeAxis(axis, x.Rank);
        int dim = x.Shape[ax];
        int[] sizes;
        if (splitSizes != null)
        {
            sizes = new int[splitSizes.Length];
            for (int i = 0; i < sizes.Length; i++) sizes[i] = (int)splitSizes.I![i];
        }
        else
        {
            sizes = new int[nOutputs];
            int baseSz = (dim + nOutputs - 1) / nOutputs;
            int rem = dim;
            for (int i = 0; i < nOutputs; i++)
            {
                sizes[i] = Math.Min(baseSz, rem);
                rem -= sizes[i];
            }
        }

        int outer = 1;
        for (int i = 0; i < ax; i++) outer *= x.Shape[i];
        int inner = 1;
        for (int i = ax + 1; i < x.Rank; i++) inner *= x.Shape[i];
        int inAxisStride = dim * inner;

        var outs = new Tensor[sizes.Length];
        int axisOffset = 0;
        for (int k = 0; k < sizes.Length; k++)
        {
            var s = (int[])x.Shape.Clone();
            s[ax] = sizes[k];
            var oT = Tensor.Alloc(x.DType, s);
            int block = sizes[k] * inner;
            if (block > 0)
            {
                for (int o = 0; o < outer; o++)
                    CopyBlock(x, o * inAxisStride + axisOffset * inner, oT, o * block, block);
            }
            outs[k] = oT;
            axisOffset += sizes[k];
        }
        return outs;
    }

    public static Tensor Slice(Tensor data, Tensor startsT, Tensor endsT, Tensor? axesT, Tensor? stepsT)
    {
        int r = data.Rank;
        var st = new int[r];
        var en = new int[r];
        var sp = new int[r];
        for (int i = 0; i < r; i++) { st[i] = 0; en[i] = data.Shape[i]; sp[i] = 1; }

        int nSlice = startsT.Length;
        for (int k = 0; k < nSlice; k++)
        {
            int ax = axesT != null ? Tensor.NormalizeAxis((int)axesT.I![k], r) : k;
            int dim = data.Shape[ax];
            long step = stepsT != null ? stepsT.I![k] : 1;
            long s = startsT.I![k];
            long e = endsT.I![k];

            if (s < 0) s += dim;
            if (e < 0) e += dim;
            if (step > 0)
            {
                s = Math.Clamp(s, 0, dim);
                e = Math.Clamp(e, 0, dim);
            }
            else
            {
                s = Math.Clamp(s, -1, dim - 1);
                e = Math.Clamp(e, -1, dim - 1);
            }
            st[ax] = (int)s;
            en[ax] = (int)e;
            sp[ax] = (int)step;
        }

        var outShape = new int[r];
        for (int i = 0; i < r; i++)
        {
            int step = sp[i];
            if (step > 0)
                outShape[i] = en[i] > st[i] ? (en[i] - st[i] + step - 1) / step : 0;
            else
                outShape[i] = st[i] > en[i] ? (st[i] - en[i] - step - 1) / (-step) : 0;
        }

        var outT = Tensor.Alloc(data.DType, outShape);
        if (outT.Length == 0) return outT;

        // Fast path: slicing only axis 0 with step 1
        bool onlyAxis0Contig = sp[0] == 1;
        for (int i = 1; i < r && onlyAxis0Contig; i++)
            if (st[i] != 0 || outShape[i] != data.Shape[i] || sp[i] != 1) onlyAxis0Contig = false;
        if (onlyAxis0Contig)
        {
            int stride0 = data.Strides[0];
            CopyBlock(data, st[0] * stride0, outT, 0, outShape[0] * stride0);
            return outT;
        }

        int[] inStrides = data.Strides;
        int[] outStrides = outT.Strides;
        int total = outT.Length;
        for (int idx = 0; idx < total; idx++)
        {
            int rem = idx, src = 0;
            for (int d = 0; d < r; d++)
            {
                int c = rem / outStrides[d];
                rem %= outStrides[d];
                src += (st[d] + c * sp[d]) * inStrides[d];
            }
            CopyElement(data, src, outT, idx);
        }
        return outT;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Tensor Gather(Tensor data, Tensor indices, int axis)
    {
        int ax = Tensor.NormalizeAxis(axis, data.Rank);
        int dim = data.Shape[ax];
        var outShape = new int[data.Rank - 1 + indices.Rank];
        int p = 0;
        for (int i = 0; i < ax; i++) outShape[p++] = data.Shape[i];
        for (int i = 0; i < indices.Rank; i++) outShape[p++] = indices.Shape[i];
        for (int i = ax + 1; i < data.Rank; i++) outShape[p++] = data.Shape[i];

        var outT = Tensor.Alloc(data.DType, outShape);
        if (outT.Length == 0) return outT;

        int outer = 1;
        for (int i = 0; i < ax; i++) outer *= data.Shape[i];
        int inner = 1;
        for (int i = ax + 1; i < data.Rank; i++) inner *= data.Shape[i];

        int nIdx = indices.Length;
        long[] idxs = indices.I!;
        int inOuterStride = dim * inner;
        int outOuterStride = nIdx * inner;

        for (int o = 0; o < outer; o++)
        {
            int srcBase = o * inOuterStride;
            int dstBase = o * outOuterStride;
            for (int j = 0; j < nIdx; j++)
            {
                int k = (int)idxs[j];
                if (k < 0) k += dim;
                CopyBlock(data, srcBase + k * inner, outT, dstBase + j * inner, inner);
            }
        }
        return outT;
    }

    public static Tensor GatherElements(Tensor data, Tensor indices, int axis)
    {
        int ax = Tensor.NormalizeAxis(axis, data.Rank);
        int dim = data.Shape[ax];
        var outT = Tensor.Alloc(data.DType, (int[])indices.Shape.Clone());
        if (outT.Length == 0) return outT;

        int r = data.Rank;
        int[] idxStrides = indices.Strides;
        int[] dataStrides = data.Strides;
        long[] idxs = indices.I!;
        int n = outT.Length;
        for (int i = 0; i < n; i++)
        {
            int rem = i, src = 0;
            for (int d = 0; d < r; d++)
            {
                int c = rem / idxStrides[d];
                rem %= idxStrides[d];
                if (d == ax)
                {
                    int k = (int)idxs[i];
                    if (k < 0) k += dim;
                    src += k * dataStrides[d];
                }
                else
                {
                    src += c * dataStrides[d];
                }
            }
            CopyElement(data, src, outT, i);
        }
        return outT;
    }

    public static Tensor GatherND(Tensor data, Tensor indices, int batchDims)
    {
        if (batchDims != 0) throw new NotSupportedException("GatherND batchDims != 0 not supported");
        int q = indices.Rank;
        int k = indices.Shape[q - 1];
        var outShape = new int[q - 1 + data.Rank - k];
        int p = 0;
        for (int i = 0; i < q - 1; i++) outShape[p++] = indices.Shape[i];
        for (int i = k; i < data.Rank; i++) outShape[p++] = data.Shape[i];

        var outT = Tensor.Alloc(data.DType, outShape);
        if (outT.Length == 0) return outT;

        int sliceSize = 1;
        for (int i = k; i < data.Rank; i++) sliceSize *= data.Shape[i];
        int nSlices = 1;
        for (int i = 0; i < q - 1; i++) nSlices *= indices.Shape[i];

        long[] idxs = indices.I!;
        int[] dStrides = data.Strides;
        for (int s = 0; s < nSlices; s++)
        {
            int srcOff = 0;
            int iBase = s * k;
            for (int d = 0; d < k; d++)
            {
                int c = (int)idxs[iBase + d];
                if (c < 0) c += data.Shape[d];
                srcOff += c * dStrides[d];
            }
            CopyBlock(data, srcOff, outT, s * sliceSize, sliceSize);
        }
        return outT;
    }

    public static Tensor ScatterND(Tensor data, Tensor indices, Tensor updates, ScatterReduction reduction)
    {
        var outT = data.DeepCopy();
        if (indices.Length == 0 || updates.Length == 0) return outT;

        int q = indices.Rank;
        int k = indices.Shape[q - 1];
        int sliceSize = 1;
        for (int i = k; i < data.Rank; i++) sliceSize *= data.Shape[i];
        int nSlices = 1;
        for (int i = 0; i < q - 1; i++) nSlices *= indices.Shape[i];

        long[] idxs = indices.I!;
        int[] dStrides = outT.Strides;
        for (int s = 0; s < nSlices; s++)
        {
            int dstOff = 0;
            int iBase = s * k;
            for (int d = 0; d < k; d++)
            {
                int c = (int)idxs[iBase + d];
                if (c < 0) c += outT.Shape[d];
                dstOff += c * dStrides[d];
            }
            int updOff = s * sliceSize;
            if (reduction == ScatterReduction.None)
            {
                CopyBlock(updates, updOff, outT, dstOff, sliceSize);
            }
            else if (reduction == ScatterReduction.Add)
            {
                if (outT.F != null)
                {
                    float[] df = outT.F, uf = updates.F!;
                    for (int j = 0; j < sliceSize; j++) df[dstOff + j] += uf[updOff + j];
                }
                else if (outT.I != null)
                {
                    long[] di = outT.I, ui = updates.I!;
                    for (int j = 0; j < sliceSize; j++) di[dstOff + j] += ui[updOff + j];
                }
            }
            else
            {
                throw new NotSupportedException($"ScatterND reduction {reduction} not supported");
            }
        }
        return outT;
    }

    public static Tensor ScatterElements(Tensor data, Tensor indices, Tensor updates, int axis, ScatterReduction reduction)
    {
        var outT = data.DeepCopy();
        if (indices.Length == 0) return outT;

        int ax = Tensor.NormalizeAxis(axis, data.Rank);
        int dim = data.Shape[ax];
        int r = data.Rank;
        int[] idxStrides = indices.Strides;
        int[] dataStrides = outT.Strides;
        long[] idxs = indices.I!;
        int n = indices.Length;

        for (int i = 0; i < n; i++)
        {
            int rem = i, dst = 0;
            for (int d = 0; d < r; d++)
            {
                int c = rem / idxStrides[d];
                rem %= idxStrides[d];
                if (d == ax)
                {
                    int k = (int)idxs[i];
                    if (k < 0) k += dim;
                    if ((uint)k >= (uint)dim)
                        throw new IndexOutOfRangeException($"ScatterElements axis={ax} dim={dim} k={k} (raw={idxs[i]}) data=[{string.Join(",", data.Shape)}] idx=[{string.Join(",", indices.Shape)}] upd=[{string.Join(",", updates.Shape)}]");
                    dst += k * dataStrides[d];
                }
                else
                {
                    dst += c * dataStrides[d];
                }
            }
            switch (reduction)
            {
                case ScatterReduction.None:
                    CopyElement(updates, i, outT, dst);
                    break;
                case ScatterReduction.Max:
                    if (outT.F != null) outT.F[dst] = MathF.Max(outT.F[dst], updates.F![i]);
                    else if (outT.I != null) outT.I[dst] = Math.Max(outT.I[dst], updates.I![i]);
                    else if (outT.B != null) outT.B[dst] |= updates.B![i];
                    break;
                case ScatterReduction.Min:
                    if (outT.F != null) outT.F[dst] = MathF.Min(outT.F[dst], updates.F![i]);
                    else if (outT.I != null) outT.I[dst] = Math.Min(outT.I[dst], updates.I![i]);
                    else if (outT.B != null) outT.B[dst] &= updates.B![i];
                    break;
                case ScatterReduction.Add:
                    if (outT.F != null) outT.F[dst] += updates.F![i];
                    else if (outT.I != null) outT.I[dst] += updates.I![i];
                    break;
            }
        }
        return outT;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Tensor Reduce(Tensor x, Tensor? axesT, int[]? axesAttr, bool keepDims, bool noopWithEmptyAxes, bool isMax)
    {
        var redMask = new bool[x.Rank];
        int nAxes = 0;
        if (axesT != null)
        {
            nAxes = axesT.Length;
            for (int i = 0; i < nAxes; i++) redMask[Tensor.NormalizeAxis((int)axesT.I![i], x.Rank)] = true;
        }
        else if (axesAttr != null && axesAttr.Length > 0)
        {
            nAxes = axesAttr.Length;
            for (int i = 0; i < nAxes; i++) redMask[Tensor.NormalizeAxis(axesAttr[i], x.Rank)] = true;
        }
        else if (noopWithEmptyAxes)
        {
            return x.DeepCopy();
        }
        else
        {
            for (int i = 0; i < x.Rank; i++) redMask[i] = true;
            nAxes = x.Rank;
        }

        if (nAxes == 0 && noopWithEmptyAxes) return x.DeepCopy();

        var outShapeList = new List<int>(x.Rank);
        var outToIn = new List<int>(x.Rank);
        for (int i = 0; i < x.Rank; i++)
        {
            if (redMask[i])
            {
                if (keepDims) outShapeList.Add(1);
            }
            else
            {
                outShapeList.Add(x.Shape[i]);
                outToIn.Add(i);
            }
        }
        var outShape = outShapeList.ToArray();
        var outT = Tensor.Alloc(x.DType, outShape);

        // Initialize accumulators (arena buffers are unzeroed!)
        if (outT.Length > 0)
        {
            if (isMax)
            {
                if (outT.F != null) Array.Fill(outT.F, float.NegativeInfinity, 0, outT.Length);
                else if (outT.I != null) Array.Fill(outT.I, long.MinValue, 0, outT.Length);
                else if (outT.B != null) Array.Clear(outT.B, 0, outT.Length);
            }
            else
            {
                if (outT.F != null) Array.Clear(outT.F, 0, outT.Length);
                else if (outT.I != null) Array.Clear(outT.I, 0, outT.Length);
                else if (outT.B != null) Array.Clear(outT.B, 0, outT.Length);
            }
        }
        if (x.Length == 0 || outT.Length == 0) return outT;

        // Compute stride mapping from input coordinate -> output flat index
        var outDimStride = new int[x.Rank];
        int od = 0;
        for (int i = 0; i < x.Rank; i++)
        {
            if (redMask[i])
            {
                outDimStride[i] = 0;
                if (keepDims) od++;
            }
            else
            {
                outDimStride[i] = outT.Strides[od++];
            }
        }

        int r = x.Rank;
        int[] inStrides = x.Strides;
        int n = x.Length;

        if (x.F != null)
        {
            float[] sf = x.F, df = outT.F!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, dst = 0;
                for (int d = 0; d < r; d++) { int c = rem / inStrides[d]; rem %= inStrides[d]; dst += c * outDimStride[d]; }
                if (isMax) { if (sf[i] > df[dst] || float.IsNaN(sf[i])) df[dst] = sf[i]; }
                else df[dst] += sf[i];
            }
        }
        else if (x.I != null)
        {
            long[] si = x.I, di = outT.I!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, dst = 0;
                for (int d = 0; d < r; d++) { int c = rem / inStrides[d]; rem %= inStrides[d]; dst += c * outDimStride[d]; }
                if (isMax) { if (si[i] > di[dst]) di[dst] = si[i]; }
                else di[dst] += si[i];
            }
        }
        else if (x.B != null)
        {
            bool[] sb = x.B, db = outT.B!;
            for (int i = 0; i < n; i++)
            {
                int rem = i, dst = 0;
                for (int d = 0; d < r; d++) { int c = rem / inStrides[d]; rem %= inStrides[d]; dst += c * outDimStride[d]; }
                db[dst] |= sb[i];
            }
        }
        return outT;
    }

    public static Tensor CumSum(Tensor x, int axis, bool exclusive, bool reverse)
    {
        int ax = Tensor.NormalizeAxis(axis, x.Rank);
        var outT = Tensor.Alloc(x.DType, (int[])x.Shape.Clone());
        if (outT.Length == 0) return outT;

        int outer = 1;
        for (int i = 0; i < ax; i++) outer *= x.Shape[i];
        int dim = x.Shape[ax];
        int inner = 1;
        for (int i = ax + 1; i < x.Rank; i++) inner *= x.Shape[i];

        for (int o = 0; o < outer; o++)
        {
            for (int j = 0; j < inner; j++)
            {
                int baseOff = o * dim * inner + j;
                if (x.F != null)
                {
                    float acc = 0f;
                    for (int t = 0; t < dim; t++)
                    {
                        int k = reverse ? (dim - 1 - t) : t;
                        int idx = baseOff + k * inner;
                        if (exclusive) { outT.F![idx] = acc; acc += x.F[idx]; }
                        else { acc += x.F[idx]; outT.F![idx] = acc; }
                    }
                }
                else
                {
                    long acc = 0;
                    for (int t = 0; t < dim; t++)
                    {
                        int k = reverse ? (dim - 1 - t) : t;
                        int idx = baseOff + k * inner;
                        if (exclusive) { outT.I![idx] = acc; acc += x.I![idx]; }
                        else { acc += x.I![idx]; outT.I![idx] = acc; }
                    }
                }
            }
        }
        return outT;
    }

    public static (Tensor Values, Tensor Indices) TopK(Tensor x, int k, int axis, bool largest, bool sorted)
    {
        int ax = Tensor.NormalizeAxis(axis, x.Rank);
        var outShape = (int[])x.Shape.Clone();
        outShape[ax] = k;
        var valT = Tensor.Alloc(x.DType, outShape);
        var idxT = Tensor.Alloc(DType.Int64, (int[])outShape.Clone());
        if (valT.Length == 0) return (valT, idxT);

        int outer = 1;
        for (int i = 0; i < ax; i++) outer *= x.Shape[i];
        int dim = x.Shape[ax];
        int inner = 1;
        for (int i = ax + 1; i < x.Rank; i++) inner *= x.Shape[i];

        var order = new int[dim];
        for (int o = 0; o < outer; o++)
        {
            for (int j = 0; j < inner; j++)
            {
                int inBase = o * dim * inner + j;
                int outBase = o * k * inner + j;
                for (int i = 0; i < dim; i++) order[i] = i;

                if (x.F != null)
                {
                    float[] xf = x.F;
                    Array.Sort(order, (a, b) =>
                    {
                        float va = xf[inBase + a * inner];
                        float vb = xf[inBase + b * inner];
                        int cmp = largest ? vb.CompareTo(va) : va.CompareTo(vb);
                        return cmp != 0 ? cmp : a.CompareTo(b);
                    });
                    for (int t = 0; t < k; t++)
                    {
                        int srcIdx = order[t];
                        valT.F![outBase + t * inner] = xf[inBase + srcIdx * inner];
                        idxT.I![outBase + t * inner] = srcIdx;
                    }
                }
                else
                {
                    long[] xi = x.I!;
                    Array.Sort(order, (a, b) =>
                    {
                        long va = xi[inBase + a * inner];
                        long vb = xi[inBase + b * inner];
                        int cmp = largest ? vb.CompareTo(va) : va.CompareTo(vb);
                        return cmp != 0 ? cmp : a.CompareTo(b);
                    });
                    for (int t = 0; t < k; t++)
                    {
                        int srcIdx = order[t];
                        valT.I![outBase + t * inner] = xi[inBase + srcIdx * inner];
                        idxT.I![outBase + t * inner] = srcIdx;
                    }
                }
            }
        }
        return (valT, idxT);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CopyBlock(Tensor src, int srcOff, Tensor dst, int dstOff, int count)
    {
        if (count == 0) return;
        if (src.F != null) Array.Copy(src.F, srcOff, dst.F!, dstOff, count);
        else if (src.B != null) Array.Copy(src.B, srcOff, dst.B!, dstOff, count);
        else Array.Copy(src.I!, srcOff, dst.I!, dstOff, count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CopyElement(Tensor src, int srcIdx, Tensor dst, int dstIdx)
    {
        if (src.F != null) dst.F![dstIdx] = src.F[srcIdx];
        else if (src.B != null) dst.B![dstIdx] = src.B[srcIdx];
        else dst.I![dstIdx] = src.I![srcIdx];
    }
}
