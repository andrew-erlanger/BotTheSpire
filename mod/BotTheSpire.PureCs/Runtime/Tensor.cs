using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BotTheSpire.PureCs.Runtime;

/// <summary>
/// Per-runner power-of-2 array arena that eliminates Large Object Heap (LOH) and Gen0/Gen1
/// intermediate tensor allocations during inference, preventing GC stop-the-world pauses inside Godot.
/// All buffers rented during a single Run() stay alive until Reset() after outputs are copied out,
/// guaranteeing zero mid-run aliasing / use-after-free bugs.
/// </summary>
internal sealed class TensorArena
{
    [ThreadStatic]
    internal static TensorArena? Current;

    private readonly Stack<float[]>[] _fBuckets = MakeBuckets<float>();
    private readonly Stack<long[]>[] _iBuckets = MakeBuckets<long>();
    private readonly Stack<bool[]>[] _bBuckets = MakeBuckets<bool>();

    private readonly List<(int Bucket, float[] Arr)> _rentedF = new(2048);
    private readonly List<(int Bucket, long[] Arr)> _rentedI = new(2048);
    private readonly List<(int Bucket, bool[] Arr)> _rentedB = new(512);

    private static Stack<T[]>[] MakeBuckets<T>()
    {
        var arr = new Stack<T[]>[26]; // up to 2^25 elements
        for (int i = 0; i < arr.Length; i++) arr[i] = new Stack<T[]>(16);
        return arr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BucketIndex(int len)
    {
        if (len <= 16) return 0;
        int p2 = 32 - BitOperations.LeadingZeroCount((uint)(len - 1));
        return Math.Clamp(p2 - 4, 0, 25);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BucketSize(int idx) => 16 << idx;

    public float[] RentFloat(int len)
    {
        if (len == 0) return Array.Empty<float>();
        int bi = BucketIndex(len);
        var stk = _fBuckets[bi];
        float[] arr = stk.Count > 0 ? stk.Pop() : new float[BucketSize(bi)];
        _rentedF.Add((bi, arr));
        return arr;
    }

    public long[] RentLong(int len)
    {
        if (len == 0) return Array.Empty<long>();
        int bi = BucketIndex(len);
        var stk = _iBuckets[bi];
        long[] arr = stk.Count > 0 ? stk.Pop() : new long[BucketSize(bi)];
        _rentedI.Add((bi, arr));
        return arr;
    }

    public bool[] RentBool(int len)
    {
        if (len == 0) return Array.Empty<bool>();
        int bi = BucketIndex(len);
        var stk = _bBuckets[bi];
        bool[] arr = stk.Count > 0 ? stk.Pop() : new bool[BucketSize(bi)];
        _rentedB.Add((bi, arr));
        return arr;
    }

    public void Reset()
    {
        for (int i = 0; i < _rentedF.Count; i++)
            _fBuckets[_rentedF[i].Bucket].Push(_rentedF[i].Arr);
        _rentedF.Clear();

        for (int i = 0; i < _rentedI.Count; i++)
            _iBuckets[_rentedI[i].Bucket].Push(_rentedI[i].Arr);
        _rentedI.Clear();

        for (int i = 0; i < _rentedB.Count; i++)
            _bBuckets[_rentedB[i].Bucket].Push(_rentedB[i].Arr);
        _rentedB.Clear();
    }
}

/// <summary>
/// Dense row-major contiguous tensor supporting Float32, integer widths (backed by long[]),
/// and Bool (backed by bool[]). Exact ONNX DType tag is preserved for Cast / BitShift / Div / Mod.
/// </summary>
public sealed class Tensor
{
    public DType DType { get; }
    public int[] Shape { get; }
    public int[] Strides { get; }
    public int Length { get; }
    public int Rank => Shape.Length;

    public float[]? F { get; }
    public long[]? I { get; }
    public bool[]? B { get; }

    /// <summary>Optional cached transpose for constant 2D float32 MatMul weights [K, N] -> [N, K].</summary>
    internal float[]? TransposedF { get; set; }

    public Tensor(DType dtype, int[] shape, float[]? f = null, long[]? i = null, bool[]? b = null)
    {
        DType = dtype;
        Shape = shape;
        Strides = ComputeStrides(shape, out int len);
        Length = len;
        F = f;
        I = i;
        B = b;
    }

    public static Tensor Alloc(DType dtype, int[] shape)
    {
        var strides = ComputeStrides(shape, out int len);
        var arena = TensorArena.Current;
        return dtype switch
        {
            DType.Float32 => new Tensor(dtype, shape, strides, len, arena != null ? arena.RentFloat(len) : new float[len], null, null),
            DType.Bool => new Tensor(dtype, shape, strides, len, null, null, arena != null ? arena.RentBool(len) : new bool[len]),
            _ => new Tensor(dtype, shape, strides, len, null, arena != null ? arena.RentLong(len) : new long[len], null),
        };
    }

    private Tensor(DType dtype, int[] shape, int[] strides, int len, float[]? f, long[]? i, bool[]? b)
    {
        DType = dtype;
        Shape = shape;
        Strides = strides;
        Length = len;
        F = f;
        I = i;
        B = b;
    }

    public static Tensor ScalarFloat(float v) => new(DType.Float32, Array.Empty<int>(), f: new[] { v });
    public static Tensor ScalarInt(long v, DType dt = DType.Int64) => new(dt, Array.Empty<int>(), i: new[] { v });
    public static Tensor ScalarBool(bool v) => new(DType.Bool, Array.Empty<int>(), b: new[] { v });

    public Tensor CloneWithShape(int[] newShape) => new(DType, newShape, F, I, B);

    public Tensor DeepCopy()
    {
        var outT = Alloc(DType, (int[])Shape.Clone());
        if (Length > 0)
        {
            if (F != null) Array.Copy(F, 0, outT.F!, 0, Length);
            else if (B != null) Array.Copy(B, 0, outT.B!, 0, Length);
            else Array.Copy(I!, 0, outT.I!, 0, Length);
        }
        return outT;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int[] ComputeStrides(int[] shape, out int length)
    {
        int r = shape.Length;
        if (r == 0)
        {
            length = 1;
            return Array.Empty<int>();
        }
        var strides = new int[r];
        long acc = 1;
        for (int k = r - 1; k >= 0; k--)
        {
            strides[k] = (int)acc;
            acc *= shape[k];
        }
        length = (int)acc;
        return strides;
    }

    public static int[] BroadcastShape(int[] a, int[] b)
    {
        int ra = a.Length, rb = b.Length;
        int r = Math.Max(ra, rb);
        var res = new int[r];
        for (int k = 0; k < r; k++)
        {
            int da = k < r - ra ? 1 : a[k - (r - ra)];
            int db = k < r - rb ? 1 : b[k - (r - rb)];
            if (da == db) res[k] = da;
            else if (da == 1) res[k] = db;
            else if (db == 1) res[k] = da;
            else throw new InvalidOperationException($"Cannot broadcast shapes [{string.Join(",", a)}] and [{string.Join(",", b)}]");
        }
        return res;
    }

    public static int[] BroadcastShape3(int[] a, int[] b, int[] c) =>
        BroadcastShape(BroadcastShape(a, b), c);

    public static int[] BroadcastStrides(Tensor t, int[] outShape)
    {
        int rOut = outShape.Length;
        int rIn = t.Rank;
        var bs = new int[rOut];
        int pad = rOut - rIn;
        for (int k = 0; k < rOut; k++)
        {
            if (k < pad || t.Shape[k - pad] == 1)
                bs[k] = 0;
            else
                bs[k] = t.Strides[k - pad];
        }
        return bs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool SameShape(int[] a, int[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int NormalizeAxis(int axis, int rank)
    {
        if (axis < 0) axis += rank;
        if (axis < 0 || axis >= rank)
            throw new ArgumentOutOfRangeException(nameof(axis), $"Axis {axis} out of range for rank {rank}");
        return axis;
    }

    public float[] EnsureTransposed2DF()
    {
        if (TransposedF != null) return TransposedF;
        if (Rank != 2 || F == null)
            throw new InvalidOperationException("EnsureTransposed2DF requires 2D float32 tensor");
        int rows = Shape[0], cols = Shape[1];
        var dst = new float[rows * cols];
        for (int r = 0; r < rows; r++)
        {
            int rOff = r * cols;
            for (int c = 0; c < cols; c++)
                dst[c * rows + r] = F[rOff + c];
        }
        TransposedF = dst;
        return dst;
    }
}
