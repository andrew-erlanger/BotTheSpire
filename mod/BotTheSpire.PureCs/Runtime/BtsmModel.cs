using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BotTheSpire.PureCs.Runtime;

public sealed class BtsmInputSpec
{
    public int Slot { get; init; }
    public string Name { get; init; } = "";
    public DType DType { get; init; }
}

public sealed class BtsmOutputSpec
{
    public int Slot { get; init; }
    public string Name { get; init; } = "";
}

public enum ScatterReduction : byte
{
    None = 0,
    Add = 1,
    Max = 2,
    Min = 3,
}

public sealed class BtsmNode
{
    public OpCode Op { get; init; }
    public int[] Inputs { get; init; } = Array.Empty<int>();
    public int[] Outputs { get; init; } = Array.Empty<int>();
    public int[] FreeAfter { get; init; } = Array.Empty<int>();

    // Pre-decoded operator attributes (zero dictionary lookups at inference time)
    public int Axis { get; set; } = 0;
    public bool HasAxis { get; set; }
    public int CastTo { get; set; }
    public float Alpha { get; set; } = 1f;
    public float Beta { get; set; } = 1f;
    public bool TransA { get; set; }
    public bool TransB { get; set; }
    public float Epsilon { get; set; } = 1e-5f;
    public bool KeepDims { get; set; } = true;
    public bool NoopWithEmptyAxes { get; set; }
    public bool AllowZero { get; set; }
    public bool Fmod { get; set; }
    public bool Exclusive { get; set; }
    public bool Reverse { get; set; }
    public bool Largest { get; set; } = true;
    public bool Sorted { get; set; } = true;
    public int BatchDims { get; set; }
    public int NumOutputs { get; set; }
    public int Start { get; set; }
    public int? End { get; set; }
    public bool ShiftRight { get; set; } = true;
    public ScatterReduction Reduction { get; set; } = ScatterReduction.None;
    public int[]? Perm { get; set; }
    public int[]? AxesAttr { get; set; }
    public Tensor? ValueAttr { get; set; }
}

public sealed class BtsmModel
{
    public int Version { get; private set; }
    public int NumSlots { get; private set; }
    public string MetaJson { get; private set; } = "{}";
    public BtsmInputSpec[] Inputs { get; private set; } = Array.Empty<BtsmInputSpec>();
    public BtsmOutputSpec[] Outputs { get; private set; } = Array.Empty<BtsmOutputSpec>();
    public Dictionary<string, BtsmInputSpec> InputByName { get; private set; } = new();
    public Tensor?[] Initializers { get; private set; } = Array.Empty<Tensor?>();
    public BtsmNode[] Nodes { get; private set; } = Array.Empty<BtsmNode>();

    public static BtsmModel Load(string path)
    {
        using var fs = File.OpenRead(path);
        return Load(fs);
    }

    /// <summary>Reads only the header + embedded <c>MetaJson</c> without decoding weights or graph nodes.</summary>
    public static string PeekMetaJson(string path)
    {
        using var fs = File.OpenRead(path);
        return PeekMetaJson(fs);
    }

    /// <summary>Reads only the header + embedded <c>MetaJson</c> without decoding weights or graph nodes.</summary>
    public static string PeekMetaJson(Stream stream)
    {
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var magic = br.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != (byte)'B' || magic[1] != (byte)'T' || magic[2] != (byte)'S' || magic[3] != (byte)'M')
            throw new InvalidDataException("Invalid .btsm magic header");

        int version = (int)br.ReadUInt32();
        if (version != 1)
            throw new InvalidDataException($"Unsupported .btsm version {version}");

        br.ReadUInt32(); // numSlots
        br.ReadUInt32(); // nInputs
        br.ReadUInt32(); // nOutputs
        br.ReadUInt32(); // nInits
        br.ReadUInt32(); // nNodes

        uint metaLen = br.ReadUInt32();
        if (metaLen == 0) return "";
        if (metaLen > 16u * 1024u * 1024u || (stream.CanSeek && metaLen > stream.Length - stream.Position))
            throw new InvalidDataException($"Invalid .btsm metadata length {metaLen}");
        byte[] b = br.ReadBytes((int)metaLen);
        if (b.Length != (int)metaLen)
            throw new EndOfStreamException("Truncated .btsm metadata payload");
        return Encoding.UTF8.GetString(b);
    }

    public static BtsmModel Load(Stream stream)
    {
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var magic = br.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != (byte)'B' || magic[1] != (byte)'T' || magic[2] != (byte)'S' || magic[3] != (byte)'M')
            throw new InvalidDataException("Invalid .btsm magic header");

        var m = new BtsmModel
        {
            Version = (int)br.ReadUInt32(),
            NumSlots = (int)br.ReadUInt32(),
        };
        if (m.Version != 1)
            throw new InvalidDataException($"Unsupported .btsm version {m.Version}");

        int nInputs = (int)br.ReadUInt32();
        int nOutputs = (int)br.ReadUInt32();
        int nInits = (int)br.ReadUInt32();
        int nNodes = (int)br.ReadUInt32();
        m.MetaJson = ReadStr(br);

        m.Inputs = new BtsmInputSpec[nInputs];
        for (int i = 0; i < nInputs; i++)
        {
            int sid = (int)br.ReadUInt32();
            var dt = (DType)br.ReadByte();
            string name = ReadStr(br);
            var spec = new BtsmInputSpec { Slot = sid, Name = name, DType = dt };
            m.Inputs[i] = spec;
            m.InputByName[name] = spec;
        }

        m.Outputs = new BtsmOutputSpec[nOutputs];
        for (int i = 0; i < nOutputs; i++)
        {
            int sid = (int)br.ReadUInt32();
            string name = ReadStr(br);
            m.Outputs[i] = new BtsmOutputSpec { Slot = sid, Name = name };
        }

        m.Initializers = new Tensor?[m.NumSlots];
        for (int i = 0; i < nInits; i++)
        {
            int sid = (int)br.ReadUInt32();
            var dt = (DType)br.ReadByte();
            byte flags = br.ReadByte();
            int ndim = br.ReadByte();
            var shape = new int[ndim];
            for (int d = 0; d < ndim; d++)
                shape[d] = (int)br.ReadUInt32();
            int rawLen = (int)br.ReadUInt32();
            byte[] raw = br.ReadBytes(rawLen);
            if (raw.Length != rawLen)
                throw new EndOfStreamException("Truncated .btsm initializer payload");

            bool widenFp16 = (flags & 1) != 0;
            m.Initializers[sid] = DecodeTensor(dt, shape, raw, widenFp16);
        }

        m.Nodes = new BtsmNode[nNodes];
        for (int i = 0; i < nNodes; i++)
        {
            var op = (OpCode)br.ReadByte();
            int nIn = br.ReadByte();
            int nOut = br.ReadByte();
            int nAttr = br.ReadByte();
            int nFree = br.ReadByte();

            var ins = new int[nIn];
            for (int k = 0; k < nIn; k++) ins[k] = br.ReadInt32();
            var outs = new int[nOut];
            for (int k = 0; k < nOut; k++) outs[k] = br.ReadInt32();
            var fa = new int[nFree];
            for (int k = 0; k < nFree; k++) fa[k] = (int)br.ReadUInt32();

            var node = new BtsmNode
            {
                Op = op,
                Inputs = ins,
                Outputs = outs,
                FreeAfter = fa,
            };
            // Op-specific ONNX defaults
            if (op is OpCode.Softmax or OpCode.LayerNormalization or OpCode.TopK)
                node.Axis = -1;

            for (int a = 0; a < nAttr; a++)
            {
                string aname = ReadStr(br);
                byte akind = br.ReadByte();
                switch (akind)
                {
                    case 1: // INT
                    {
                        long v = br.ReadInt64();
                        switch (aname)
                        {
                            case "axis": node.Axis = (int)v; node.HasAxis = true; break;
                            case "to": node.CastTo = (int)v; break;
                            case "transA": node.TransA = v != 0; break;
                            case "transB": node.TransB = v != 0; break;
                            case "keepdims": node.KeepDims = v != 0; break;
                            case "noop_with_empty_axes": node.NoopWithEmptyAxes = v != 0; break;
                            case "allowzero": node.AllowZero = v != 0; break;
                            case "fmod": node.Fmod = v != 0; break;
                            case "exclusive": node.Exclusive = v != 0; break;
                            case "reverse": node.Reverse = v != 0; break;
                            case "largest": node.Largest = v != 0; break;
                            case "sorted": node.Sorted = v != 0; break;
                            case "batch_dims": node.BatchDims = (int)v; break;
                            case "num_outputs": node.NumOutputs = (int)v; break;
                            case "start": node.Start = (int)v; break;
                            case "end": node.End = (int)v; break;
                        }
                        break;
                    }
                    case 2: // FLOAT
                    {
                        float v = br.ReadSingle();
                        switch (aname)
                        {
                            case "alpha": node.Alpha = v; break;
                            case "beta": node.Beta = v; break;
                            case "epsilon": node.Epsilon = v; break;
                        }
                        break;
                    }
                    case 3: // STRING
                    {
                        string v = ReadStr(br);
                        switch (aname)
                        {
                            case "reduction":
                                node.Reduction = v switch
                                {
                                    "add" => ScatterReduction.Add,
                                    "max" => ScatterReduction.Max,
                                    "min" => ScatterReduction.Min,
                                    _ => ScatterReduction.None,
                                };
                                break;
                            case "direction":
                                node.ShiftRight = !string.Equals(v, "LEFT", StringComparison.OrdinalIgnoreCase);
                                break;
                        }
                        break;
                    }
                    case 4: // INTS
                    {
                        int cnt = (int)br.ReadUInt32();
                        var arr = new int[cnt];
                        for (int k = 0; k < cnt; k++) arr[k] = (int)br.ReadInt64();
                        if (aname == "perm") node.Perm = arr;
                        else if (aname == "axes") node.AxesAttr = arr;
                        break;
                    }
                    case 5: // TENSOR
                    {
                        var tdt = (DType)br.ReadByte();
                        int tnd = br.ReadByte();
                        int tlen = (int)br.ReadUInt32();
                        var tshape = new int[tnd];
                        for (int k = 0; k < tnd; k++) tshape[k] = (int)br.ReadUInt32();
                        byte[] traw = br.ReadBytes(tlen);
                        var tv = DecodeTensor(tdt, tshape, traw, widenFp16: tdt == DType.Float16);
                        if (aname == "value") node.ValueAttr = tv;
                        break;
                    }
                    default:
                        throw new InvalidDataException($"Unknown attribute kind {akind} ({aname})");
                }
            }
            m.Nodes[i] = node;
        }

        // Pre-transpose any constant 2D float32 MatMul RHS weights once at load time for SIMD dot speed
        foreach (var node in m.Nodes)
        {
            if (node.Op == OpCode.MatMul && node.Inputs.Length >= 2)
            {
                int rhsSlot = node.Inputs[1];
                if (rhsSlot >= 0 && m.Initializers[rhsSlot] is { Rank: 2, DType: DType.Float32 } rhs)
                    rhs.EnsureTransposed2DF();
            }
        }

        return m;
    }

    private static string ReadStr(BinaryReader br)
    {
        int len = (int)br.ReadUInt32();
        if (len == 0) return "";
        byte[] b = br.ReadBytes(len);
        return Encoding.UTF8.GetString(b);
    }

    private static Tensor DecodeTensor(DType dt, int[] shape, byte[] raw, bool widenFp16)
    {
        Tensor.ComputeStrides(shape, out int n);
        switch (dt)
        {
            case DType.Float32:
            {
                var f = new float[n];
                Buffer.BlockCopy(raw, 0, f, 0, raw.Length);
                return new Tensor(DType.Float32, shape, f: f);
            }
            case DType.Float16:
            {
                var f = new float[n];
                ReadOnlySpan<byte> s = raw;
                for (int i = 0; i < n; i++)
                {
                    ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(i * 2, 2));
                    f[i] = (float)BitConverter.UInt16BitsToHalf(bits);
                }
                return new Tensor(DType.Float32, shape, f: f);
            }
            case DType.Bool:
            {
                var b = new bool[n];
                for (int i = 0; i < n; i++) b[i] = raw[i] != 0;
                return new Tensor(DType.Bool, shape, b: b);
            }
            case DType.UInt8:
            {
                var arr = new long[n];
                for (int i = 0; i < n; i++) arr[i] = raw[i];
                return new Tensor(DType.UInt8, shape, i: arr);
            }
            case DType.Int16:
            {
                var arr = new long[n];
                ReadOnlySpan<byte> s = raw;
                for (int i = 0; i < n; i++) arr[i] = BinaryPrimitives.ReadInt16LittleEndian(s.Slice(i * 2, 2));
                return new Tensor(DType.Int16, shape, i: arr);
            }
            case DType.Int32:
            {
                var arr = new long[n];
                ReadOnlySpan<byte> s = raw;
                for (int i = 0; i < n; i++) arr[i] = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(i * 4, 4));
                return new Tensor(DType.Int32, shape, i: arr);
            }
            case DType.Int64:
            {
                var arr = new long[n];
                Buffer.BlockCopy(raw, 0, arr, 0, raw.Length);
                return new Tensor(DType.Int64, shape, i: arr);
            }
            case DType.UInt32:
            {
                var arr = new long[n];
                ReadOnlySpan<byte> s = raw;
                for (int i = 0; i < n; i++) arr[i] = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(i * 4, 4));
                return new Tensor(DType.UInt32, shape, i: arr);
            }
            case DType.UInt64:
            {
                var arr = new long[n];
                Buffer.BlockCopy(raw, 0, arr, 0, raw.Length);
                return new Tensor(DType.UInt64, shape, i: arr);
            }
            default:
                throw new NotSupportedException($"Unsupported initializer dtype {dt}");
        }
    }
}
