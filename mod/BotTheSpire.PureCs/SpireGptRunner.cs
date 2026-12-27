using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BotTheSpire.PureCs;

/// <summary>
/// SGTP v1 binary file header (64 bytes, little-endian), matching companion SGTP exporter bit-for-bit.
/// </summary>
public readonly struct SgptHeader
{
    public const int MagicSize = 4;
    public const int HeaderBytes = 64;
    public const int Alignment = 32;
    public const uint ExpectedVersion = 1;
    public const uint ArchLlamaSmolLm2 = 1;
    public const uint FlagTieWordEmbeddings = 1u << 0;
    public const uint FlagVocabPruned = 1u << 1;

    public uint Version { get; init; }
    public uint ArchId { get; init; }
    public int VocabSize { get; init; }
    public int HiddenSize { get; init; }
    public int IntermediateSize { get; init; }
    public int NumLayers { get; init; }
    public int NumHeads { get; init; }
    public int NumKvHeads { get; init; }
    public int HeadDim { get; init; }
    public int MaxSeqLen { get; init; }
    public int QGroupSize { get; init; }
    public float RopeTheta { get; init; }
    public float RmsNormEps { get; init; }
    public uint Flags { get; init; }
    public uint MetaJsonLen { get; init; }

    public bool TieWordEmbeddings => (Flags & FlagTieWordEmbeddings) != 0;
    public bool VocabPruned => (Flags & FlagVocabPruned) != 0;
    public int KvDim => NumKvHeads * HeadDim;
    public int QDim => NumHeads * HeadDim;
}

public enum SgptDType : byte
{
    F32 = 0,
    F16 = 1,
    Q8_0 = 2,
    Q4_0 = 3,
}

public sealed class SgptGenerateOptions
{
    public int MaxNewTokens { get; init; } = 48;
    public float Temperature { get; init; } = 0.0f;
    public float TopP { get; init; } = 0.9f;
    public float RepetitionPenalty { get; init; } = 1.0f;
    public int Seed { get; init; } = 0;
    public bool AddBos { get; init; } = false;
    public int[]? ExtraStopTokenIds { get; init; }
    public string[]? StopStrings { get; init; }
    public IReadOnlyDictionary<int, float>? Step0LogitBiases { get; init; }
}

public readonly struct SgptGenerateResult
{
    public bool Ok { get; init; }
    public string Text { get; init; }
    public int[] PromptTokenIds { get; init; }
    public int[] GeneratedTokenIds { get; init; }
    public double PrefillMs { get; init; }
    public double DecodeMs { get; init; }
    public double TotalMs { get; init; }
    public double TokensPerSecond { get; init; }
    public bool StoppedByEos { get; init; }
    public bool TimedOutOrCancelled { get; init; }
    public string? Error { get; init; }
}

public delegate void SgptLogitsCallback(int step, ReadOnlySpan<float> logits);

public readonly struct SgptRunnerStats
{
    public string ModelName { get; init; }
    public double LoadMs { get; init; }
    public int Threads { get; init; }
    public long TotalGenerations { get; init; }
    public long TotalGeneratedTokens { get; init; }
    public double AverageTokensPerSecond { get; init; }
}

/// <summary>
/// Self-contained BPE tokenizer loaded from an SGTP v1 binary's vocab + merge table.
/// Supports both HuggingFace ByteLevel BPE (SmolLM2 / GPT-2) and direct UTF-8 piece BPE (synthetic tests).
/// Zero P/Invokes, zero unsafe code.
/// </summary>
public sealed class SgptTokenizer
{
    private readonly byte[][] _pieces;
    private readonly string[] _pieceStrings;
    private readonly byte[] _tokenTypes;
    private readonly Dictionary<string, int> _pieceToId;
    private readonly Dictionary<ulong, (int Rank, int MergedId)> _merges;
    private readonly (string Text, int Id)[] _specialTokens;
    private readonly bool _isByteLevelBpe;

    // GPT-2 ByteLevel bijection tables (used by SmolLM2)
    private static readonly char[] ByteToUnicodeChar;
    private static readonly Dictionary<char, byte> UnicodeCharToByte;
    private static readonly Regex Gpt2PreTokenizeRegex = new Regex(
        @"'s|'t|'re|'ve|'m|'ll|'d| ?\p{L}+| ?\p{N}+| ?[^\s\p{L}\p{N}]+|\s+(?!\S)|\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public int VocabSize => _pieces.Length;
    public int NumMerges => _merges.Count;
    public bool IsByteLevelBpe => _isByteLevelBpe;
    public int BosTokenId { get; }
    public int EosTokenId { get; }
    public int PadTokenId { get; }
    public IReadOnlyCollection<int> StopTokenIds => _stopTokenIds;
    private readonly HashSet<int> _stopTokenIds;

    static SgptTokenizer()
    {
        // Exact GPT-2 bytes_to_unicode() table
        var bs = new List<int>(256);
        for (int b = 33; b <= 126; b++) bs.Add(b);
        for (int b = 161; b <= 172; b++) bs.Add(b);
        for (int b = 174; b <= 255; b++) bs.Add(b);

        var cs = new List<int>(bs);
        int n = 0;
        for (int b = 0; b < 256; b++)
        {
            if (!bs.Contains(b))
            {
                bs.Add(b);
                cs.Add(256 + n);
                n++;
            }
        }

        ByteToUnicodeChar = new char[256];
        UnicodeCharToByte = new Dictionary<char, byte>(256);
        for (int i = 0; i < 256; i++)
        {
            char c = (char)cs[i];
            ByteToUnicodeChar[bs[i]] = c;
            UnicodeCharToByte[c] = (byte)bs[i];
        }
    }

    public SgptTokenizer(
        byte[][] pieces,
        byte[] tokenTypes,
        (uint Left, uint Right, uint Merged)[] merges,
        int bosTokenId,
        int eosTokenId,
        int padTokenId,
        IEnumerable<int>? stopTokenIds)
    {
        _pieces = pieces;
        _tokenTypes = tokenTypes;
        _pieceStrings = new string[pieces.Length];
        _pieceToId = new Dictionary<string, int>(pieces.Length, StringComparer.Ordinal);

        var specials = new List<(string Text, int Id)>();
        for (int i = 0; i < pieces.Length; i++)
        {
            string s = Encoding.UTF8.GetString(pieces[i]);
            _pieceStrings[i] = s;
            if (!_pieceToId.ContainsKey(s))
                _pieceToId[s] = i;

            bool looksSpecial = tokenTypes[i] != 0
                || (s.Length >= 4 && s.StartsWith("<|", StringComparison.Ordinal) && s.EndsWith("|>", StringComparison.Ordinal));
            if (looksSpecial && s.Length > 0)
                specials.Add((s, i));
        }

        // Longest special tokens first so e.g. "<|mode:DIRECTIVE|>" matches before shorter prefixes.
        specials.Sort((a, b) => b.Text.Length.CompareTo(a.Text.Length));
        _specialTokens = specials.ToArray();

        _merges = new Dictionary<ulong, (int Rank, int MergedId)>(merges.Length);
        for (int r = 0; r < merges.Length; r++)
        {
            ulong key = PackPair((int)merges[r].Left, (int)merges[r].Right);
            if (!_merges.ContainsKey(key))
                _merges[key] = (r, (int)merges[r].Merged);
        }

        // Detect GPT-2 ByteLevel vocab (presence of 'Ġ' = U+0120 for space)
        _isByteLevelBpe = _pieceToId.ContainsKey("\u0120");

        BosTokenId = bosTokenId;
        EosTokenId = eosTokenId;
        PadTokenId = padTokenId;
        _stopTokenIds = new HashSet<int>();
        if (eosTokenId >= 0 && eosTokenId < pieces.Length)
            _stopTokenIds.Add(eosTokenId);
        if (stopTokenIds != null)
        {
            foreach (int sid in stopTokenIds)
            {
                if (sid >= 0 && sid < pieces.Length)
                    _stopTokenIds.Add(sid);
            }
        }
        // Also recognize standard chat stop token "<|im_end|>" if present in vocab
        if (_pieceToId.TryGetValue("<|im_end|>", out int imEndId))
            _stopTokenIds.Add(imEndId);
        if (_pieceToId.TryGetValue("<|endoftext|>", out int eotId))
            _stopTokenIds.Add(eotId);
    }

    public bool HasToken(string piece) => _pieceToId.ContainsKey(piece);

    public bool TryGetTokenId(string piece, out int id) => _pieceToId.TryGetValue(piece, out id);

    public string GetPieceString(int tokenId) =>
        (uint)tokenId < (uint)_pieceStrings.Length ? _pieceStrings[tokenId] : string.Empty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackPair(int left, int right) => ((ulong)(uint)left << 32) | (uint)right;

    public int[] Encode(string text, bool addBos = false)
    {
        var ids = new List<int>(Math.Max(16, text.Length / 3 + 4));
        if (addBos && BosTokenId >= 0 && BosTokenId < _pieces.Length)
            ids.Add(BosTokenId);

        if (string.IsNullOrEmpty(text))
            return ids.ToArray();

        int pos = 0;
        while (pos < text.Length)
        {
            // Check for longest matching special token at current position
            int matchedSpecialId = -1;
            int matchedSpecialLen = 0;
            for (int s = 0; s < _specialTokens.Length; s++)
            {
                string sp = _specialTokens[s].Text;
                if (pos + sp.Length <= text.Length
                    && string.CompareOrdinal(text, pos, sp, 0, sp.Length) == 0)
                {
                    matchedSpecialId = _specialTokens[s].Id;
                    matchedSpecialLen = sp.Length;
                    break;
                }
            }

            if (matchedSpecialId >= 0)
            {
                ids.Add(matchedSpecialId);
                pos += matchedSpecialLen;
                continue;
            }

            // Advance until next special token occurrence (or end of text)
            int nextSpecial = text.Length;
            for (int s = 0; s < _specialTokens.Length; s++)
            {
                int idx = text.IndexOf(_specialTokens[s].Text, pos, StringComparison.Ordinal);
                if (idx >= 0 && idx < nextSpecial)
                    nextSpecial = idx;
            }

            string segment = text.Substring(pos, nextSpecial - pos);
            EncodeOrdinarySegment(segment, ids);
            pos = nextSpecial;
        }

        return ids.ToArray();
    }

    private void EncodeOrdinarySegment(string segment, List<int> outIds)
    {
        if (segment.Length == 0) return;

        if (_isByteLevelBpe)
        {
            var matches = Gpt2PreTokenizeRegex.Matches(segment);
            var work = new List<int>(32);
            for (int m = 0; m < matches.Count; m++)
            {
                string chunk = matches[m].Value;
                byte[] utf8 = Encoding.UTF8.GetBytes(chunk);
                work.Clear();
                for (int i = 0; i < utf8.Length; i++)
                {
                    string sym = ByteToUnicodeChar[utf8[i]].ToString();
                    if (_pieceToId.TryGetValue(sym, out int tid))
                        work.Add(tid);
                }
                ApplyBpeMerges(work);
                for (int i = 0; i < work.Count; i++)
                    outIds.Add(work[i]);
            }
            return;
        }

        // Direct piece/char BPE (non-ByteLevel vocabularies, e.g. synthetic test vocabs)
        var directWork = new List<int>(segment.Length);
        int iPos = 0;
        while (iPos < segment.Length)
        {
            // Greedy longest direct token match when not byte-level
            int bestId = -1;
            int bestLen = 0;
            int maxCheck = Math.Min(32, segment.Length - iPos);
            for (int len = maxCheck; len >= 1; len--)
            {
                string sub = segment.Substring(iPos, len);
                if (_pieceToId.TryGetValue(sub, out int tid))
                {
                    bestId = tid;
                    bestLen = len;
                    break;
                }
            }
            if (bestId >= 0)
            {
                directWork.Add(bestId);
                iPos += bestLen;
            }
            else
            {
                iPos++;
            }
        }
        ApplyBpeMerges(directWork);
        for (int i = 0; i < directWork.Count; i++)
            outIds.Add(directWork[i]);
    }

    private void ApplyBpeMerges(List<int> tokens)
    {
        if (tokens.Count < 2 || _merges.Count == 0) return;

        while (tokens.Count >= 2)
        {
            int bestRank = int.MaxValue;
            int bestIdx = -1;
            int bestMerged = -1;

            for (int i = 0; i < tokens.Count - 1; i++)
            {
                if (_merges.TryGetValue(PackPair(tokens[i], tokens[i + 1]), out var m) && m.Rank < bestRank)
                {
                    bestRank = m.Rank;
                    bestIdx = i;
                    bestMerged = m.MergedId;
                }
            }

            if (bestIdx < 0) break;

            tokens[bestIdx] = bestMerged;
            tokens.RemoveAt(bestIdx + 1);
        }
    }

    public string Decode(ReadOnlySpan<int> tokenIds, bool skipSpecialTokens = true)
    {
        if (tokenIds.Length == 0) return string.Empty;

        if (!_isByteLevelBpe)
        {
            var sb = new StringBuilder(tokenIds.Length * 4);
            for (int i = 0; i < tokenIds.Length; i++)
            {
                int id = tokenIds[i];
                if ((uint)id >= (uint)_pieceStrings.Length) continue;
                if (skipSpecialTokens && IsSpecialToken(id)) continue;
                sb.Append(_pieceStrings[id]);
            }
            return sb.ToString();
        }

        // ByteLevel BPE decode: accumulate mapped raw bytes so multi-byte UTF-8 spans assemble cleanly.
        var byteBuf = new List<byte>(tokenIds.Length * 4);
        var outSb = new StringBuilder(tokenIds.Length * 4);

        for (int i = 0; i < tokenIds.Length; i++)
        {
            int id = tokenIds[i];
            if ((uint)id >= (uint)_pieceStrings.Length) continue;
            if (IsSpecialToken(id))
            {
                if (!skipSpecialTokens)
                {
                    FlushBytes(byteBuf, outSb);
                    outSb.Append(_pieceStrings[id]);
                }
                continue;
            }

            string piece = _pieceStrings[id];
            for (int c = 0; c < piece.Length; c++)
            {
                if (UnicodeCharToByte.TryGetValue(piece[c], out byte rawByte))
                {
                    byteBuf.Add(rawByte);
                }
                else
                {
                    FlushBytes(byteBuf, outSb);
                    outSb.Append(piece[c]);
                }
            }
        }
        FlushBytes(byteBuf, outSb);
        return outSb.ToString();
    }

    private bool IsSpecialToken(int id)
    {
        if (_tokenTypes[id] != 0) return true;
        if (_stopTokenIds.Contains(id) || id == BosTokenId || id == PadTokenId) return true;
        string s = _pieceStrings[id];
        return s.Length >= 4 && s.StartsWith("<|", StringComparison.Ordinal) && s.EndsWith("|>", StringComparison.Ordinal);
    }

    private static void FlushBytes(List<byte> byteBuf, StringBuilder sb)
    {
        if (byteBuf.Count == 0) return;
        sb.Append(Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(byteBuf)));
        byteBuf.Clear();
    }
}

/// <summary>
/// Quantized or FP32 weight matrix for SGTP v1 inference.
/// Q4_0 blocks are repacked at load time from interleaved (lo=2j, hi=2j+1) into split-half
/// (lo=0..15, hi=16..31) nibble layout with pre-decoded FP32 scales so SIMD Vector&lt;float&gt;
/// matvec runs with zero shuffles, zero unsafe code, and zero per-token allocations.
/// </summary>
internal sealed class SgptMatrix
{
    public readonly int Rows;
    public readonly int Cols;
    public readonly SgptDType DType;
    public readonly float[]? Scales;      // [Rows * (Cols / 32)] for Q4_0 and Q8_0
    public readonly byte[]? Q4Packed;     // [Rows * (Cols / 32) * 16] split-half nibbles
    public readonly sbyte[]? Q8Quants;    // [Rows * Cols]
    public readonly float[]? F32Weights;  // [Rows * Cols] for F32 / F16

    private SgptMatrix(
        int rows,
        int cols,
        SgptDType dtype,
        float[]? scales,
        byte[]? q4Packed,
        sbyte[]? q8Quants,
        float[]? f32Weights)
    {
        Rows = rows;
        Cols = cols;
        DType = dtype;
        Scales = scales;
        Q4Packed = q4Packed;
        Q8Quants = q8Quants;
        F32Weights = f32Weights;
    }

    public static SgptMatrix Load(ReadOnlySpan<byte> raw, int rows, int cols, SgptDType dtype)
    {
        long numelLong = (long)rows * cols;
        if (numelLong > int.MaxValue)
            throw new InvalidDataException($"Tensor too large: {rows}x{cols}");
        int numel = (int)numelLong;

        switch (dtype)
        {
            case SgptDType.Q4_0:
            {
                if (cols % 32 != 0)
                    throw new InvalidDataException($"Q4_0 cols ({cols}) must be divisible by 32");
                int nBlocks = numel / 32;
                int expected = nBlocks * 18;
                if (raw.Length != expected)
                    throw new InvalidDataException($"Q4_0 byte length {raw.Length} != expected {expected}");

                var scales = new float[nBlocks];
                var packed = new byte[nBlocks * 16];
                Span<byte> tmp = stackalloc byte[32];

                int src = 0;
                int dst = 0;
                for (int b = 0; b < nBlocks; b++)
                {
                    scales[b] = (float)BinaryPrimitives.ReadHalfLittleEndian(raw.Slice(src, 2));
                    src += 2;

                    // Unpack interleaved nibbles from SGTP disk layout:
                    // byte[j] = (q[2*j] + 8) | ((q[2*j+1] + 8) << 4)
                    for (int j = 0; j < 16; j++)
                    {
                        byte v = raw[src + j];
                        tmp[2 * j] = (byte)(v & 0x0F);
                        tmp[2 * j + 1] = (byte)((v >> 4) & 0x0F);
                    }
                    src += 16;

                    // Repack into split-half SIMD layout:
                    // packed[k] = tmp[k] | (tmp[k + 16] << 4) for k = 0..15
                    for (int k = 0; k < 16; k++)
                    {
                        packed[dst + k] = (byte)(tmp[k] | (tmp[k + 16] << 4));
                    }
                    dst += 16;
                }
                return new SgptMatrix(rows, cols, dtype, scales, packed, null, null);
            }

            case SgptDType.Q8_0:
            {
                if (cols % 32 != 0)
                    throw new InvalidDataException($"Q8_0 cols ({cols}) must be divisible by 32");
                int nBlocks = numel / 32;
                int expected = nBlocks * 34;
                if (raw.Length != expected)
                    throw new InvalidDataException($"Q8_0 byte length {raw.Length} != expected {expected}");

                var scales = new float[nBlocks];
                var quants = new sbyte[numel];
                int src = 0;
                int dst = 0;
                for (int b = 0; b < nBlocks; b++)
                {
                    scales[b] = (float)BinaryPrimitives.ReadHalfLittleEndian(raw.Slice(src, 2));
                    src += 2;
                    for (int k = 0; k < 32; k++)
                        quants[dst + k] = unchecked((sbyte)raw[src + k]);
                    src += 32;
                    dst += 32;
                }
                return new SgptMatrix(rows, cols, dtype, scales, null, quants, null);
            }

            case SgptDType.F32:
            {
                if (raw.Length != numel * 4)
                    throw new InvalidDataException($"F32 byte length {raw.Length} != expected {numel * 4}");
                var w = new float[numel];
                for (int i = 0; i < numel; i++)
                    w[i] = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(i * 4, 4));
                return new SgptMatrix(rows, cols, dtype, null, null, null, w);
            }

            case SgptDType.F16:
            {
                if (raw.Length != numel * 2)
                    throw new InvalidDataException($"F16 byte length {raw.Length} != expected {numel * 2}");
                var w = new float[numel];
                for (int i = 0; i < numel; i++)
                    w[i] = (float)BinaryPrimitives.ReadHalfLittleEndian(raw.Slice(i * 2, 2));
                return new SgptMatrix(rows, cols, dtype, null, null, null, w);
            }

            default:
                throw new NotSupportedException($"Unsupported SGTP dtype: {dtype}");
        }
    }

    public void DequantizeRow(int row, Span<float> dst)
    {
        if ((uint)row >= (uint)Rows)
            throw new ArgumentOutOfRangeException(nameof(row));

        switch (DType)
        {
            case SgptDType.Q8_0:
            {
                int blocksPerRow = Cols >> 5;
                int blkBase = row * blocksPerRow;
                float[] scales = Scales!;
                sbyte[] quants = Q8Quants!;
                for (int b = 0; b < blocksPerRow; b++)
                {
                    float s = scales[blkBase + b];
                    int qOff = (blkBase + b) << 5;
                    int dOff = b << 5;
                    for (int k = 0; k < 32; k++)
                        dst[dOff + k] = s * quants[qOff + k];
                }
                break;
            }
            case SgptDType.Q4_0:
            {
                int blocksPerRow = Cols >> 5;
                int blkBase = row * blocksPerRow;
                float[] scales = Scales!;
                byte[] packed = Q4Packed!;
                for (int b = 0; b < blocksPerRow; b++)
                {
                    float s = scales[blkBase + b];
                    int pOff = (blkBase + b) << 4;
                    int dOff = b << 5;
                    for (int k = 0; k < 16; k++)
                    {
                        byte v = packed[pOff + k];
                        dst[dOff + k] = s * ((v & 0x0F) - 8);
                        dst[dOff + 16 + k] = s * (((v >> 4) & 0x0F) - 8);
                    }
                }
                break;
            }
            default:
            {
                F32Weights!.AsSpan(row * Cols, Cols).CopyTo(dst);
                break;
            }
        }
    }

    public void MatVec(float[] x, float[] y, int threads, ParallelOptions parallelOptions)
    {
        int rows = Rows;
        if (threads > 1 && rows >= 256)
        {
            int numChunks = Math.Min(rows, threads * 2);
            int chunkSize = (rows + numChunks - 1) / numChunks;
            Parallel.For(0, numChunks, parallelOptions, chunk =>
            {
                int rStart = chunk * chunkSize;
                int rEnd = Math.Min(rows, rStart + chunkSize);
                MatVecRange(x, y, rStart, rEnd);
            });
        }
        else
        {
            MatVecRange(x, y, 0, rows);
        }
    }

    private void MatVecRange(float[] x, float[] y, int rStart, int rEnd)
    {
        switch (DType)
        {
            case SgptDType.Q4_0:
                MatVecQ4_0(x, y, rStart, rEnd);
                break;
            case SgptDType.Q8_0:
                MatVecQ8_0(x, y, rStart, rEnd);
                break;
            default:
                MatVecF32(x, y, rStart, rEnd);
                break;
        }
    }

    private void MatVecQ4_0(float[] x, float[] y, int rStart, int rEnd)
    {
        int cols = Cols;
        int blocksPerRow = cols >> 5;
        float[] scales = Scales!;
        byte[] packed = Q4Packed!;
        ReadOnlySpan<float> xSpan = x.AsSpan(0, cols);

        if (Vector.IsHardwareAccelerated && Vector<byte>.Count == 32 && Vector<float>.Count == 8)
        {
            // AVX2 path: 2 blocks (32 bytes = 64 weights) per vector load, zero horizontal adds in inner loop!
            ReadOnlySpan<Vector<float>> xv = MemoryMarshal.Cast<float, Vector<float>>(xSpan);
            var mask0F = new Vector<byte>(0x0F);
            var eight = new Vector<sbyte>(8);
            int pairLimit = blocksPerRow & ~1;

            for (int r = rStart; r < rEnd; r++)
            {
                int rowBlkBase = r * blocksPerRow;
                var totalAcc = Vector<float>.Zero;
                int b = 0;

                for (; b < pairLimit; b += 2)
                {
                    int blkIdx = rowBlkBase + b;
                    var raw = new Vector<byte>(packed, blkIdx << 4);
                    var loS = Vector.AsVectorSByte(Vector.BitwiseAnd(raw, mask0F)) - eight;
                    var hiS = Vector.AsVectorSByte(Vector.ShiftRightLogical(raw, 4)) - eight;

                    Vector.Widen(loS, out Vector<short> loB0, out Vector<short> loB1);
                    Vector.Widen(hiS, out Vector<short> hiB0, out Vector<short> hiB1);

                    int xVecOff = b << 2; // 32 floats = 4 Vector<float> of width 8

                    // Block b (weights 0..31)
                    Vector.Widen(loB0, out Vector<int> i0, out Vector<int> i1);
                    Vector.Widen(hiB0, out Vector<int> i2, out Vector<int> i3);
                    var acc0 = (Vector.ConvertToSingle(i0) * xv[xVecOff]
                              + Vector.ConvertToSingle(i1) * xv[xVecOff + 1])
                             + (Vector.ConvertToSingle(i2) * xv[xVecOff + 2]
                              + Vector.ConvertToSingle(i3) * xv[xVecOff + 3]);
                    totalAcc += new Vector<float>(scales[blkIdx]) * acc0;

                    // Block b+1 (weights 32..63)
                    Vector.Widen(loB1, out Vector<int> j0, out Vector<int> j1);
                    Vector.Widen(hiB1, out Vector<int> j2, out Vector<int> j3);
                    var acc1 = (Vector.ConvertToSingle(j0) * xv[xVecOff + 4]
                              + Vector.ConvertToSingle(j1) * xv[xVecOff + 5])
                             + (Vector.ConvertToSingle(j2) * xv[xVecOff + 6]
                              + Vector.ConvertToSingle(j3) * xv[xVecOff + 7]);
                    totalAcc += new Vector<float>(scales[blkIdx + 1]) * acc1;
                }

                float sum = Vector.Sum(totalAcc);
                if (b < blocksPerRow)
                {
                    int blkIdx = rowBlkBase + b;
                    int pOff = blkIdx << 4;
                    int xOff = b << 5;
                    float blkSum = 0f;
                    for (int k = 0; k < 16; k++)
                    {
                        byte v = packed[pOff + k];
                        blkSum += ((v & 0x0F) - 8) * xSpan[xOff + k]
                                + (((v >> 4) & 0x0F) - 8) * xSpan[xOff + 16 + k];
                    }
                    sum += scales[blkIdx] * blkSum;
                }
                y[r] = sum;
            }
            return;
        }

        if (Vector.IsHardwareAccelerated && Vector<byte>.Count == 16 && Vector<float>.Count == 4)
        {
            // ARM64 NEON / 128-bit SSE path: 1 block (16 bytes = 32 weights) per vector load!
            ReadOnlySpan<Vector<float>> xv = MemoryMarshal.Cast<float, Vector<float>>(xSpan);
            var mask0F = new Vector<byte>(0x0F);
            var eight = new Vector<sbyte>(8);

            for (int r = rStart; r < rEnd; r++)
            {
                int rowBlkBase = r * blocksPerRow;
                var totalAcc = Vector<float>.Zero;

                for (int b = 0; b < blocksPerRow; b++)
                {
                    int blkIdx = rowBlkBase + b;
                    var raw = new Vector<byte>(packed, blkIdx << 4);
                    var loS = Vector.AsVectorSByte(Vector.BitwiseAnd(raw, mask0F)) - eight;
                    var hiS = Vector.AsVectorSByte(Vector.ShiftRightLogical(raw, 4)) - eight;

                    int xVecOff = b << 3; // 32 floats = 8 Vector<float> of width 4

                    Vector.Widen(loS, out Vector<short> lo0, out Vector<short> lo1);
                    Vector.Widen(lo0, out Vector<int> i0, out Vector<int> i1);
                    Vector.Widen(lo1, out Vector<int> i2, out Vector<int> i3);
                    var accLo = (Vector.ConvertToSingle(i0) * xv[xVecOff]
                               + Vector.ConvertToSingle(i1) * xv[xVecOff + 1])
                              + (Vector.ConvertToSingle(i2) * xv[xVecOff + 2]
                               + Vector.ConvertToSingle(i3) * xv[xVecOff + 3]);

                    Vector.Widen(hiS, out Vector<short> hi0, out Vector<short> hi1);
                    Vector.Widen(hi0, out Vector<int> j0, out Vector<int> j1);
                    Vector.Widen(hi1, out Vector<int> j2, out Vector<int> j3);
                    var accHi = (Vector.ConvertToSingle(j0) * xv[xVecOff + 4]
                               + Vector.ConvertToSingle(j1) * xv[xVecOff + 5])
                              + (Vector.ConvertToSingle(j2) * xv[xVecOff + 6]
                               + Vector.ConvertToSingle(j3) * xv[xVecOff + 7]);

                    totalAcc += new Vector<float>(scales[blkIdx]) * (accLo + accHi);
                }
                y[r] = Vector.Sum(totalAcc);
            }
            return;
        }

        // Scalar portable fallback
        for (int r = rStart; r < rEnd; r++)
        {
            int rowBlkBase = r * blocksPerRow;
            float sum = 0f;
            for (int b = 0; b < blocksPerRow; b++)
            {
                int blkIdx = rowBlkBase + b;
                int pOff = blkIdx << 4;
                int xOff = b << 5;
                float blkSum = 0f;
                for (int k = 0; k < 16; k++)
                {
                    byte v = packed[pOff + k];
                    blkSum += ((v & 0x0F) - 8) * xSpan[xOff + k]
                            + (((v >> 4) & 0x0F) - 8) * xSpan[xOff + 16 + k];
                }
                sum += scales[blkIdx] * blkSum;
            }
            y[r] = sum;
        }
    }

    private void MatVecQ8_0(float[] x, float[] y, int rStart, int rEnd)
    {
        int cols = Cols;
        int blocksPerRow = cols >> 5;
        float[] scales = Scales!;
        sbyte[] quants = Q8Quants!;
        ReadOnlySpan<float> xSpan = x.AsSpan(0, cols);

        if (Vector.IsHardwareAccelerated && Vector<sbyte>.Count == 32 && Vector<float>.Count == 8)
        {
            ReadOnlySpan<Vector<float>> xv = MemoryMarshal.Cast<float, Vector<float>>(xSpan);
            for (int r = rStart; r < rEnd; r++)
            {
                int rowBlkBase = r * blocksPerRow;
                var totalAcc = Vector<float>.Zero;
                for (int b = 0; b < blocksPerRow; b++)
                {
                    int blkIdx = rowBlkBase + b;
                    var qv = new Vector<sbyte>(quants, blkIdx << 5);
                    Vector.Widen(qv, out Vector<short> s0, out Vector<short> s1);
                    Vector.Widen(s0, out Vector<int> i0, out Vector<int> i1);
                    Vector.Widen(s1, out Vector<int> i2, out Vector<int> i3);
                    int xVecOff = b << 2;
                    var blkAcc = (Vector.ConvertToSingle(i0) * xv[xVecOff]
                                + Vector.ConvertToSingle(i1) * xv[xVecOff + 1])
                               + (Vector.ConvertToSingle(i2) * xv[xVecOff + 2]
                                + Vector.ConvertToSingle(i3) * xv[xVecOff + 3]);
                    totalAcc += new Vector<float>(scales[blkIdx]) * blkAcc;
                }
                y[r] = Vector.Sum(totalAcc);
            }
            return;
        }

        if (Vector.IsHardwareAccelerated && Vector<sbyte>.Count == 16 && Vector<float>.Count == 4)
        {
            ReadOnlySpan<Vector<float>> xv = MemoryMarshal.Cast<float, Vector<float>>(xSpan);
            for (int r = rStart; r < rEnd; r++)
            {
                int rowBlkBase = r * blocksPerRow;
                var totalAcc = Vector<float>.Zero;
                for (int b = 0; b < blocksPerRow; b++)
                {
                    int blkIdx = rowBlkBase + b;
                    int qOff = blkIdx << 5;
                    int xVecOff = b << 3;

                    var q0 = new Vector<sbyte>(quants, qOff);
                    Vector.Widen(q0, out Vector<short> s0, out Vector<short> s1);
                    Vector.Widen(s0, out Vector<int> i0, out Vector<int> i1);
                    Vector.Widen(s1, out Vector<int> i2, out Vector<int> i3);
                    var accLo = (Vector.ConvertToSingle(i0) * xv[xVecOff]
                               + Vector.ConvertToSingle(i1) * xv[xVecOff + 1])
                              + (Vector.ConvertToSingle(i2) * xv[xVecOff + 2]
                               + Vector.ConvertToSingle(i3) * xv[xVecOff + 3]);

                    var q1 = new Vector<sbyte>(quants, qOff + 16);
                    Vector.Widen(q1, out Vector<short> s2, out Vector<short> s3);
                    Vector.Widen(s2, out Vector<int> j0, out Vector<int> j1);
                    Vector.Widen(s3, out Vector<int> j2, out Vector<int> j3);
                    var accHi = (Vector.ConvertToSingle(j0) * xv[xVecOff + 4]
                               + Vector.ConvertToSingle(j1) * xv[xVecOff + 5])
                              + (Vector.ConvertToSingle(j2) * xv[xVecOff + 6]
                               + Vector.ConvertToSingle(j3) * xv[xVecOff + 7]);

                    totalAcc += new Vector<float>(scales[blkIdx]) * (accLo + accHi);
                }
                y[r] = Vector.Sum(totalAcc);
            }
            return;
        }

        // Scalar portable fallback
        for (int r = rStart; r < rEnd; r++)
        {
            int rowBlkBase = r * blocksPerRow;
            float sum = 0f;
            for (int b = 0; b < blocksPerRow; b++)
            {
                int blkIdx = rowBlkBase + b;
                int qOff = blkIdx << 5;
                int xOff = b << 5;
                float blkSum = 0f;
                for (int k = 0; k < 32; k++)
                    blkSum += quants[qOff + k] * xSpan[xOff + k];
                sum += scales[blkIdx] * blkSum;
            }
            y[r] = sum;
        }
    }

    private void MatVecF32(float[] x, float[] y, int rStart, int rEnd)
    {
        int cols = Cols;
        float[] w = F32Weights!;
        ReadOnlySpan<float> xSpan = x.AsSpan(0, cols);
        for (int r = rStart; r < rEnd; r++)
        {
            y[r] = SpireGptRunner.SimdDot(w.AsSpan(r * cols, cols), xSpan);
        }
    }
}

/// <summary>
/// Pure-C# KV-cached Llama/SmolLM2 causal transformer runtime for SGTP v1 (.sgpt) binaries.
/// Zero P/Invokes, zero unsafe blocks, zero NuGet dependencies — 100% Steam Workshop clean.
/// Supports GQA (e.g. SmolLM2-135M: 9 Q heads / 3 KV heads, hidden=576, 30 layers),
/// SwiGLU MLP, RMSNorm, RoPE, Q4_0 transformer weights, Q8_0 tied embeddings/LM head,
/// SIMD Vector&lt;float&gt; matvec, pre-allocated KV cache &amp; scratch buffers, and thread-safe
/// single-flight async generation with cancellation/timeout.
/// </summary>
public sealed class SpireGptRunner : IDisposable
{
    private sealed class LayerWeights
    {
        public float[] InputNorm = Array.Empty<float>();
        public float[] PostAttnNorm = Array.Empty<float>();
        public SgptMatrix Wq = null!;
        public SgptMatrix Wk = null!;
        public SgptMatrix Wv = null!;
        public SgptMatrix Wo = null!;
        public SgptMatrix WGate = null!;
        public SgptMatrix WUp = null!;
        public SgptMatrix WDown = null!;
    }

    public SgptHeader Header { get; }
    public string MetaJson { get; }
    public string ModelName { get; }
    public SgptTokenizer Tokenizer { get; }
    public double LoadMs { get; }
    public int Threads { get; }

    private readonly SgptMatrix _embedTokens;
    private readonly SgptMatrix _lmHead;
    private readonly float[] _finalNorm;
    private readonly LayerWeights[] _layers;
    private readonly ParallelOptions _parallelOptions;

    // Precomputed RoPE cos/sin tables: [maxSeqLen * (headDim / 2)]
    private readonly float[] _ropeCos;
    private readonly float[] _ropeSin;

    // Pre-allocated KV caches: [numLayers][maxSeqLen * kvDim]
    private readonly float[][] _kCache;
    private readonly float[][] _vCache;

    // Pre-allocated single-flight scratch buffers (near-zero steady-state GC pressure!)
    private readonly float[] _x;
    private readonly float[] _xn;
    private readonly float[] _q;
    private readonly float[] _k;
    private readonly float[] _v;
    private readonly float[] _attnOut;
    private readonly float[] _oProj;
    private readonly float[] _gate;
    private readonly float[] _up;
    private readonly float[] _mlpOut;
    private readonly float[] _scores;
    private readonly float[] _logits;
    private readonly float[] _probs;
    private readonly int[] _sortIndices;

    private readonly SemaphoreSlim _inferGate = new SemaphoreSlim(1, 1);
    private readonly object _statsLock = new object();
    private long _totalGenerations;
    private long _totalGeneratedTokens;
    private double _totalDecodeSec;
    private bool _disposed;

    private SpireGptRunner(
        SgptHeader header,
        string metaJson,
        string modelName,
        SgptTokenizer tokenizer,
        SgptMatrix embedTokens,
        SgptMatrix lmHead,
        float[] finalNorm,
        LayerWeights[] layers,
        int threads,
        double loadMs)
    {
        Header = header;
        MetaJson = metaJson;
        ModelName = modelName;
        Tokenizer = tokenizer;
        LoadMs = loadMs;
        Threads = Math.Clamp(threads, 1, 8);
        _parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Threads };

        _embedTokens = embedTokens;
        _lmHead = lmHead;
        _finalNorm = finalNorm;
        _layers = layers;

        int hDim = header.HiddenSize;
        int iDim = header.IntermediateSize;
        int qDim = header.QDim;
        int kvDim = header.KvDim;
        int headDim = header.HeadDim;
        int half = headDim / 2;
        int maxSeq = header.MaxSeqLen;

        // Precompute RoPE frequencies in double precision to match Python math.cos/sin
        _ropeCos = new float[maxSeq * half];
        _ropeSin = new float[maxSeq * half];
        var invFreq = new double[half];
        for (int i = 0; i < half; i++)
            invFreq[i] = 1.0 / Math.Pow(header.RopeTheta, (2.0 * i) / headDim);

        for (int pos = 0; pos < maxSeq; pos++)
        {
            int rowOff = pos * half;
            for (int i = 0; i < half; i++)
            {
                double ang = pos * invFreq[i];
                _ropeCos[rowOff + i] = (float)Math.Cos(ang);
                _ropeSin[rowOff + i] = (float)Math.Sin(ang);
            }
        }

        // Pre-allocate KV cache
        _kCache = new float[header.NumLayers][];
        _vCache = new float[header.NumLayers][];
        for (int l = 0; l < header.NumLayers; l++)
        {
            _kCache[l] = new float[maxSeq * kvDim];
            _vCache[l] = new float[maxSeq * kvDim];
        }

        // Pre-allocate activation scratch buffers
        _x = new float[hDim];
        _xn = new float[hDim];
        _q = new float[qDim];
        _k = new float[kvDim];
        _v = new float[kvDim];
        _attnOut = new float[qDim];
        _oProj = new float[hDim];
        _gate = new float[iDim];
        _up = new float[iDim];
        _mlpOut = new float[hDim];
        _scores = new float[maxSeq];
        _logits = new float[header.VocabSize];
        _probs = new float[header.VocabSize];
        _sortIndices = new int[header.VocabSize];
    }

    public static SpireGptRunner Load(string path, int threads = 4)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"SGTP model file not found: {path}", path);

        var sw = Stopwatch.StartNew();
        byte[] raw = File.ReadAllBytes(path);
        SpireGptRunner runner = LoadFromBytes(raw, Path.GetFileName(path), threads, sw);
        return runner;
    }

    public static SpireGptRunner LoadFromBytes(byte[] raw, string fallbackName = "spiregpt.sgpt", int threads = 4, Stopwatch? sw = null)
    {
        sw ??= Stopwatch.StartNew();
        if (raw.Length < SgptHeader.HeaderBytes)
            throw new InvalidDataException($"File too small for SGTP header ({raw.Length} bytes)");

        ReadOnlySpan<byte> span = raw;
        if (span[0] != (byte)'S' || span[1] != (byte)'G' || span[2] != (byte)'T' || span[3] != (byte)'P')
            throw new InvalidDataException("Invalid SGTP magic header");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4));
        if (version != SgptHeader.ExpectedVersion)
            throw new InvalidDataException($"Unsupported SGTP version: {version}");

        var header = new SgptHeader
        {
            Version = version,
            ArchId = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(8, 4)),
            VocabSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(12, 4)),
            HiddenSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(16, 4)),
            IntermediateSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(20, 4)),
            NumLayers = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(24, 4)),
            NumHeads = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(28, 4)),
            NumKvHeads = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(32, 4)),
            HeadDim = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(36, 4)),
            MaxSeqLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(40, 4)),
            QGroupSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(44, 4)),
            RopeTheta = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(48, 4)),
            RmsNormEps = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(52, 4)),
            Flags = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(56, 4)),
            MetaJsonLen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(60, 4)),
        };

        if (header.NumHeads <= 0 || header.NumKvHeads <= 0 || header.NumHeads % header.NumKvHeads != 0)
            throw new InvalidDataException($"Invalid GQA head config: heads={header.NumHeads}, kvHeads={header.NumKvHeads}");
        if (header.QGroupSize != 32)
            throw new InvalidDataException($"Unsupported q_group_size={header.QGroupSize} (expected 32)");

        int pos = SgptHeader.HeaderBytes;
        int metaLen = checked((int)header.MetaJsonLen);
        string metaJson = Encoding.UTF8.GetString(span.Slice(pos, metaLen));
        pos += metaLen;
        pos = Align32(pos);

        // Parse metadata JSON for model_name and special token IDs
        string modelName = fallbackName;
        int bosId = 0;
        int eosId = 0;
        int padId = 0;
        var stopIds = new List<int>();
        if (!string.IsNullOrWhiteSpace(metaJson))
        {
            using var doc = JsonDocument.Parse(metaJson);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("model_name", out var mn) && mn.ValueKind == JsonValueKind.String)
                modelName = mn.GetString() ?? modelName;
            if (root.TryGetProperty("bos_token_id", out var bos) && bos.ValueKind == JsonValueKind.Number)
                bosId = bos.GetInt32();
            if (root.TryGetProperty("eos_token_id", out var eos) && eos.ValueKind == JsonValueKind.Number)
                eosId = eos.GetInt32();
            if (root.TryGetProperty("pad_token_id", out var pad) && pad.ValueKind == JsonValueKind.Number)
                padId = pad.GetInt32();
            if (root.TryGetProperty("stop_token_ids", out var st) && st.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in st.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Number)
                        stopIds.Add(el.GetInt32());
                }
            }
        }

        // Section 3: Vocab & BPE Merge Table
        int numTokens = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4)));
        int numMerges = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 4, 4)));
        pos += 8;

        if (numTokens != header.VocabSize)
            throw new InvalidDataException($"Vocab token count {numTokens} != header.vocab_size {header.VocabSize}");

        var pieces = new byte[numTokens][];
        var tokenTypes = new byte[numTokens];
        for (int i = 0; i < numTokens; i++)
        {
            ushort pieceLen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos, 2));
            // float score at pos+2..6
            byte tokType = span[pos + 6];
            // reserved at pos+7
            pos += 8;
            pieces[i] = span.Slice(pos, pieceLen).ToArray();
            tokenTypes[i] = tokType;
            pos += pieceLen;
        }

        var merges = new (uint Left, uint Right, uint Merged)[numMerges];
        for (int i = 0; i < numMerges; i++)
        {
            uint l = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4));
            uint r = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 4, 4));
            uint m = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 8, 4));
            pos += 12;
            merges[i] = (l, r, m);
        }
        pos = Align32(pos);

        var tokenizer = new SgptTokenizer(pieces, tokenTypes, merges, bosId, eosId, padId, stopIds);

        // Section 4: Tensor Directory
        int numTensors = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4)));
        pos += 4;
        var dir = new Dictionary<string, (SgptDType DType, int[] Shape, long Offset, long NBytes)>(numTensors, StringComparer.Ordinal);
        for (int i = 0; i < numTensors; i++)
        {
            ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos, 2));
            pos += 2;
            string name = Encoding.UTF8.GetString(span.Slice(pos, nameLen));
            pos += nameLen;
            var dtype = (SgptDType)span[pos];
            byte ndim = span[pos + 1];
            pos += 2;
            var shape = new int[ndim];
            for (int d = 0; d < ndim; d++)
            {
                shape[d] = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4)));
                pos += 4;
            }
            long dataOffset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(pos, 8)));
            long dataNBytes = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(pos + 8, 8)));
            pos += 16;
            dir[name] = (dtype, shape, dataOffset, dataNBytes);
        }
        pos = Align32(pos);
        long blobStart = pos;

        SgptMatrix LoadMatrix(string name, int expectedRows, int expectedCols)
        {
            if (!dir.TryGetValue(name, out var rec))
                throw new InvalidDataException($"Missing required tensor '{name}' in SGTP file");
            if (rec.Shape.Length != 2 || rec.Shape[0] != expectedRows || rec.Shape[1] != expectedCols)
                throw new InvalidDataException($"Tensor '{name}' shape mismatch: got [{string.Join(",", rec.Shape)}], expected [{expectedRows},{expectedCols}]");
            int absOff = checked((int)(blobStart + rec.Offset));
            int len = checked((int)rec.NBytes);
            return SgptMatrix.Load(raw.AsSpan(absOff, len), expectedRows, expectedCols, rec.DType);
        }

        float[] LoadNorm(string name, int expectedLen)
        {
            if (!dir.TryGetValue(name, out var rec))
                throw new InvalidDataException($"Missing required norm tensor '{name}' in SGTP file");
            if (rec.Shape.Length != 1 || rec.Shape[0] != expectedLen)
                throw new InvalidDataException($"Norm tensor '{name}' shape mismatch: got [{string.Join(",", rec.Shape)}], expected [{expectedLen}]");
            int absOff = checked((int)(blobStart + rec.Offset));
            int len = checked((int)rec.NBytes);
            ReadOnlySpan<byte> chunk = raw.AsSpan(absOff, len);
            var arr = new float[expectedLen];
            if (rec.DType == SgptDType.F32)
            {
                for (int i = 0; i < expectedLen; i++)
                    arr[i] = BinaryPrimitives.ReadSingleLittleEndian(chunk.Slice(i * 4, 4));
            }
            else if (rec.DType == SgptDType.F16)
            {
                for (int i = 0; i < expectedLen; i++)
                    arr[i] = (float)BinaryPrimitives.ReadHalfLittleEndian(chunk.Slice(i * 2, 2));
            }
            else
            {
                throw new NotSupportedException($"Norm tensor '{name}' has unsupported dtype {rec.DType}");
            }
            return arr;
        }

        int hDim = header.HiddenSize;
        int iDim = header.IntermediateSize;
        int qDim = header.QDim;
        int kvDim = header.KvDim;

        SgptMatrix embed = LoadMatrix("model.embed_tokens.weight", header.VocabSize, hDim);
        SgptMatrix lmHead = dir.ContainsKey("lm_head.weight")
            ? LoadMatrix("lm_head.weight", header.VocabSize, hDim)
            : embed;
        float[] finalNorm = LoadNorm("model.norm.weight", hDim);

        var layers = new LayerWeights[header.NumLayers];
        for (int l = 0; l < header.NumLayers; l++)
        {
            string p = $"model.layers.{l}";
            layers[l] = new LayerWeights
            {
                InputNorm = LoadNorm($"{p}.input_layernorm.weight", hDim),
                PostAttnNorm = LoadNorm($"{p}.post_attention_layernorm.weight", hDim),
                Wq = LoadMatrix($"{p}.self_attn.q_proj.weight", qDim, hDim),
                Wk = LoadMatrix($"{p}.self_attn.k_proj.weight", kvDim, hDim),
                Wv = LoadMatrix($"{p}.self_attn.v_proj.weight", kvDim, hDim),
                Wo = LoadMatrix($"{p}.self_attn.o_proj.weight", hDim, qDim),
                WGate = LoadMatrix($"{p}.mlp.gate_proj.weight", iDim, hDim),
                WUp = LoadMatrix($"{p}.mlp.up_proj.weight", iDim, hDim),
                WDown = LoadMatrix($"{p}.mlp.down_proj.weight", hDim, iDim),
            };
        }

        sw.Stop();
        return new SpireGptRunner(
            header,
            metaJson,
            modelName,
            tokenizer,
            embed,
            lmHead,
            finalNorm,
            layers,
            threads,
            sw.Elapsed.TotalMilliseconds);
    }

    public SgptRunnerStats GetStats()
    {
        lock (_statsLock)
        {
            double tps = _totalDecodeSec > 1e-6 ? _totalGeneratedTokens / _totalDecodeSec : 0.0;
            return new SgptRunnerStats
            {
                ModelName = ModelName,
                LoadMs = LoadMs,
                Threads = Threads,
                TotalGenerations = _totalGenerations,
                TotalGeneratedTokens = _totalGeneratedTokens,
                AverageTokensPerSecond = tps,
            };
        }
    }

    /// <summary>
    /// Runs a full causal forward pass over <paramref name="tokenIds"/> and returns a copy of
    /// the final-position logits. Thread-safe (single-flight).
    /// </summary>
    public float[] ForwardSequence(ReadOnlySpan<int> tokenIds)
    {
        if (tokenIds.Length == 0)
            throw new ArgumentException("tokenIds must not be empty", nameof(tokenIds));
        if (tokenIds.Length > Header.MaxSeqLen)
            throw new ArgumentException($"Sequence length {tokenIds.Length} exceeds max_seq_len {Header.MaxSeqLen}");

        _inferGate.Wait();
        try
        {
            ThrowIfDisposed();
            int last = tokenIds.Length - 1;
            for (int pos = 0; pos <= last; pos++)
                ForwardStepUnlocked(tokenIds[pos], pos, computeLogits: pos == last);

            var copy = new float[_logits.Length];
            Array.Copy(_logits, copy, _logits.Length);
            return copy;
        }
        finally
        {
            _inferGate.Release();
        }
    }

    /// <summary>
    /// Low-level token-ID generation using KV-cached prefill + autoregressive decode.
    /// Optionally records per-step logits via <paramref name="onStepLogits"/> for exact parity verification.
    /// </summary>
    public int[] GenerateTokens(
        ReadOnlySpan<int> promptIds,
        int maxNewTokens,
        float temperature = 0.0f,
        float topP = 0.9f,
        float repetitionPenalty = 1.0f,
        int seed = 0,
        HashSet<int>? stopTokenIds = null,
        SgptLogitsCallback? onStepLogits = null,
        CancellationToken ct = default,
        IReadOnlyDictionary<int, float>? step0LogitBiases = null)
    {
        if (promptIds.Length == 0 || maxNewTokens <= 0)
            return Array.Empty<int>();

        _inferGate.Wait(ct);
        try
        {
            ThrowIfDisposed();
            return GenerateTokensUnlocked(
                promptIds, maxNewTokens, temperature, topP, repetitionPenalty, seed,
                stopTokenIds, stopStrings: null, step0LogitBiases, onStepLogits, ct,
                out _, out _, out _);
        }
        finally
        {
            _inferGate.Release();
        }
    }

    /// <summary>
    /// High-level synchronous generation from text prompt. Single-flight thread-safe.
    /// Optional <paramref name="step0LogitBiases"/> applies additive biases ONLY on generated step 0
    /// (preserving greedy parity when null and never suppressing trailing tokens later in the reply).
    /// </summary>
    public SgptGenerateResult Generate(
        string prompt,
        SgptGenerateOptions? options = null,
        CancellationToken ct = default,
        IReadOnlyDictionary<int, float>? step0LogitBiases = null)
    {
        options ??= new SgptGenerateOptions();
        var swTotal = Stopwatch.StartNew();

        bool acquired = false;
        try
        {
            if (_disposed)
            {
                return new SgptGenerateResult
                {
                    Ok = false,
                    Text = string.Empty,
                    PromptTokenIds = Array.Empty<int>(),
                    GeneratedTokenIds = Array.Empty<int>(),
                    TotalMs = swTotal.Elapsed.TotalMilliseconds,
                    TimedOutOrCancelled = true,
                    Error = "disposed",
                };
            }

            // Wait cleanly up to caller's cancellation timeout (or 4000ms if uncancellable) so
            // concurrent L4/L5 bot pile-ons & voice checks queue behind an active ~700ms decode
            // instead of aborting prematurely as "busy".
            int waitMs = ct.CanBeCanceled ? Timeout.Infinite : 4000;
            acquired = _inferGate.Wait(waitMs, ct);
            if (!acquired || _disposed)
            {
                return new SgptGenerateResult
                {
                    Ok = false,
                    Text = string.Empty,
                    PromptTokenIds = Array.Empty<int>(),
                    GeneratedTokenIds = Array.Empty<int>(),
                    TotalMs = swTotal.Elapsed.TotalMilliseconds,
                    TimedOutOrCancelled = true,
                    Error = _disposed ? "disposed" : "busy",
                };
            }

            ThrowIfDisposed();
            int[] promptIds = Tokenizer.Encode(prompt ?? string.Empty, options.AddBos);
            if (promptIds.Length == 0)
            {
                return new SgptGenerateResult
                {
                    Ok = false,
                    Text = string.Empty,
                    PromptTokenIds = promptIds,
                    GeneratedTokenIds = Array.Empty<int>(),
                    TotalMs = swTotal.Elapsed.TotalMilliseconds,
                    Error = "empty_prompt",
                };
            }

            // Truncate prompt cleanly from the left if it exceeds max_seq_len - 1
            int maxPrompt = Math.Max(1, Header.MaxSeqLen - Math.Max(1, Math.Min(options.MaxNewTokens, 16)));
            if (promptIds.Length > maxPrompt)
            {
                var trimmed = new int[maxPrompt];
                Array.Copy(promptIds, promptIds.Length - maxPrompt, trimmed, 0, maxPrompt);
                promptIds = trimmed;
            }

            HashSet<int> stops = new HashSet<int>(Tokenizer.StopTokenIds);
            if (options.ExtraStopTokenIds != null)
            {
                for (int i = 0; i < options.ExtraStopTokenIds.Length; i++)
                    stops.Add(options.ExtraStopTokenIds[i]);
            }

            IReadOnlyDictionary<int, float>? effectiveStep0Biases = step0LogitBiases ?? options.Step0LogitBiases;

            int[] genIds = GenerateTokensUnlocked(
                promptIds,
                options.MaxNewTokens,
                options.Temperature,
                options.TopP,
                options.RepetitionPenalty,
                options.Seed,
                stops,
                options.StopStrings,
                effectiveStep0Biases,
                onStepLogits: null,
                ct,
                out double prefillMs,
                out double decodeMs,
                out bool stoppedByEos);

            string decoded = Tokenizer.Decode(genIds, skipSpecialTokens: true);
            if (options.StopStrings != null && options.StopStrings.Length > 0)
            {
                for (int i = 0; i < options.StopStrings.Length; i++)
                {
                    string s = options.StopStrings[i];
                    if (string.IsNullOrEmpty(s)) continue;
                    int idx = decoded.IndexOf(s, StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        decoded = decoded.Substring(0, idx);
                        stoppedByEos = true;
                    }
                }
            }

            swTotal.Stop();
            double decodeSec = decodeMs / 1000.0;
            double tps = (genIds.Length > 0 && decodeSec > 1e-6) ? genIds.Length / decodeSec : 0.0;

            lock (_statsLock)
            {
                _totalGenerations++;
                _totalGeneratedTokens += genIds.Length;
                _totalDecodeSec += decodeSec;
            }

            return new SgptGenerateResult
            {
                Ok = true,
                Text = decoded.Trim(),
                PromptTokenIds = promptIds,
                GeneratedTokenIds = genIds,
                PrefillMs = prefillMs,
                DecodeMs = decodeMs,
                TotalMs = swTotal.Elapsed.TotalMilliseconds,
                TokensPerSecond = tps,
                StoppedByEos = stoppedByEos,
                TimedOutOrCancelled = ct.IsCancellationRequested,
            };
        }
        catch (OperationCanceledException)
        {
            return new SgptGenerateResult
            {
                Ok = false,
                Text = string.Empty,
                PromptTokenIds = Array.Empty<int>(),
                GeneratedTokenIds = Array.Empty<int>(),
                TotalMs = swTotal.Elapsed.TotalMilliseconds,
                TimedOutOrCancelled = true,
                Error = "cancelled",
            };
        }
        catch (ObjectDisposedException)
        {
            return new SgptGenerateResult
            {
                Ok = false,
                Text = string.Empty,
                PromptTokenIds = Array.Empty<int>(),
                GeneratedTokenIds = Array.Empty<int>(),
                TotalMs = swTotal.Elapsed.TotalMilliseconds,
                TimedOutOrCancelled = true,
                Error = "disposed",
            };
        }
        catch (Exception ex)
        {
            return new SgptGenerateResult
            {
                Ok = false,
                Text = string.Empty,
                PromptTokenIds = Array.Empty<int>(),
                GeneratedTokenIds = Array.Empty<int>(),
                TotalMs = swTotal.Elapsed.TotalMilliseconds,
                Error = ex.Message,
            };
        }
        finally
        {
            if (acquired)
            {
                try { _inferGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public Task<SgptGenerateResult> GenerateAsync(
        string prompt,
        SgptGenerateOptions? options = null,
        CancellationToken ct = default,
        IReadOnlyDictionary<int, float>? step0LogitBiases = null)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(new SgptGenerateResult
            {
                Ok = false,
                Text = string.Empty,
                PromptTokenIds = Array.Empty<int>(),
                GeneratedTokenIds = Array.Empty<int>(),
                TimedOutOrCancelled = true,
                Error = "cancelled",
            });
        }
        return Task.Run(() => Generate(prompt, options, ct, step0LogitBiases));
    }

    private int[] GenerateTokensUnlocked(
        ReadOnlySpan<int> promptIds,
        int maxNewTokens,
        float temperature,
        float topP,
        float repetitionPenalty,
        int seed,
        HashSet<int>? stopTokenIds,
        string[]? stopStrings,
        IReadOnlyDictionary<int, float>? step0LogitBiases,
        SgptLogitsCallback? onStepLogits,
        CancellationToken ct,
        out double prefillMs,
        out double decodeMs,
        out bool stoppedByEos)
    {
        stoppedByEos = false;
        int maxSeq = Header.MaxSeqLen;
        int promptLen = Math.Min(promptIds.Length, maxSeq - 1);

        var swPrefill = Stopwatch.StartNew();
        for (int pos = 0; pos < promptLen; pos++)
        {
            if (ct.IsCancellationRequested) break;
            ForwardStepUnlocked(promptIds[pos], pos, computeLogits: pos == promptLen - 1);
        }
        swPrefill.Stop();
        prefillMs = swPrefill.Elapsed.TotalMilliseconds;

        if (ct.IsCancellationRequested)
        {
            decodeMs = 0;
            return Array.Empty<int>();
        }

        int budget = Math.Min(maxNewTokens, maxSeq - promptLen);
        var generated = new List<int>(Math.Max(1, budget));
        var seenTokens = repetitionPenalty > 1.0001f ? new HashSet<int>() : null;
        if (seenTokens != null)
        {
            for (int i = 0; i < promptLen; i++) seenTokens.Add(promptIds[i]);
        }

        Random? rng = temperature > 0f ? (seed != 0 ? new Random(seed) : new Random()) : null;
        var swDecode = Stopwatch.StartNew();

        int curPos = promptLen;
        for (int step = 0; step < budget; step++)
        {
            if (ct.IsCancellationRequested) break;

            if (seenTokens != null)
                ApplyRepetitionPenalty(_logits, seenTokens, repetitionPenalty);

            // Apply step-0 additive logit biases ONLY on generated step 0 so trailing tokens
            // (e.g. [DOODLE:...]) later in the reply are never suppressed!
            if (step == 0 && step0LogitBiases != null && step0LogitBiases.Count > 0)
            {
                foreach (var kv in step0LogitBiases)
                {
                    int tid = kv.Key;
                    if ((uint)tid < (uint)_logits.Length && float.IsFinite(kv.Value))
                        _logits[tid] += kv.Value;
                }
            }

            onStepLogits?.Invoke(step, _logits);

            int nextId = SampleNextToken(_logits, temperature, topP, rng);
            if (stopTokenIds != null && stopTokenIds.Contains(nextId))
            {
                stoppedByEos = true;
                break;
            }

            generated.Add(nextId);
            seenTokens?.Add(nextId);

            if (stopStrings != null && stopStrings.Length > 0 && generated.Count >= 2)
            {
                string partial = Tokenizer.Decode(CollectionsMarshal.AsSpan(generated), skipSpecialTokens: true);
                bool hitStop = false;
                for (int s = 0; s < stopStrings.Length; s++)
                {
                    if (!string.IsNullOrEmpty(stopStrings[s]) && partial.Contains(stopStrings[s], StringComparison.Ordinal))
                    {
                        hitStop = true;
                        break;
                    }
                }
                if (hitStop)
                {
                    stoppedByEos = true;
                    break;
                }
            }

            if (step + 1 >= budget || curPos >= maxSeq)
                break;

            ForwardStepUnlocked(nextId, curPos, computeLogits: true);
            curPos++;
        }

        swDecode.Stop();
        decodeMs = swDecode.Elapsed.TotalMilliseconds;
        return generated.ToArray();
    }

    private void ForwardStepUnlocked(int tokenId, int pos, bool computeLogits)
    {
        int hDim = Header.HiddenSize;
        int iDim = Header.IntermediateSize;
        int nHeads = Header.NumHeads;
        int nKv = Header.NumKvHeads;
        int headDim = Header.HeadDim;
        int kvDim = Header.KvDim;
        int headsPerKv = nHeads / nKv;
        float eps = Header.RmsNormEps;
        float attnScale = 1.0f / MathF.Sqrt(headDim);

        // 1. Token embedding lookup
        _embedTokens.DequantizeRow(tokenId, _x);

        // 2. Transformer layers (pre-norm RMSNorm -> GQA Attention w/ RoPE + KV cache -> SwiGLU MLP)
        for (int l = 0; l < _layers.Length; l++)
        {
            LayerWeights lw = _layers[l];

            // Pre-attention RMSNorm
            RmsNorm(_x, lw.InputNorm, _xn, eps);

            // Q, K, V projections
            lw.Wq.MatVec(_xn, _q, Threads, _parallelOptions);
            lw.Wk.MatVec(_xn, _k, Threads, _parallelOptions);
            lw.Wv.MatVec(_xn, _v, Threads, _parallelOptions);

            // RoPE (Llama/NeoX half-split) on Q and K
            ApplyRope(_q, nHeads, headDim, pos);
            ApplyRope(_k, nKv, headDim, pos);

            // Write K, V into pre-allocated KV cache
            float[] kLayer = _kCache[l];
            float[] vLayer = _vCache[l];
            int kvDst = pos * kvDim;
            Array.Copy(_k, 0, kLayer, kvDst, kvDim);
            Array.Copy(_v, 0, vLayer, kvDst, kvDim);

            // Grouped-Query Attention (causal over 0..pos)
            Array.Clear(_attnOut, 0, _attnOut.Length);
            int seqLen = pos + 1;
            for (int h = 0; h < nHeads; h++)
            {
                int kvH = h / headsPerKv;
                int qOff = h * headDim;
                int kvHeadOff = kvH * headDim;
                ReadOnlySpan<float> qHead = _q.AsSpan(qOff, headDim);

                float maxScore = float.NegativeInfinity;
                for (int t = 0; t < seqLen; t++)
                {
                    float s = SimdDot(qHead, kLayer.AsSpan(t * kvDim + kvHeadOff, headDim)) * attnScale;
                    _scores[t] = s;
                    if (s > maxScore) maxScore = s;
                }

                float expSum = 0f;
                for (int t = 0; t < seqLen; t++)
                {
                    float e = MathF.Exp(_scores[t] - maxScore);
                    _scores[t] = e;
                    expSum += e;
                }
                float invSum = expSum > 0f ? 1.0f / expSum : 1.0f;

                Span<float> outHead = _attnOut.AsSpan(qOff, headDim);
                for (int t = 0; t < seqLen; t++)
                {
                    float p = _scores[t] * invSum;
                    SimdAddScaled(outHead, vLayer.AsSpan(t * kvDim + kvHeadOff, headDim), p);
                }
            }

            // Output projection + residual
            lw.Wo.MatVec(_attnOut, _oProj, Threads, _parallelOptions);
            SimdAddInPlace(_x, _oProj);

            // Post-attention RMSNorm + SwiGLU MLP
            RmsNorm(_x, lw.PostAttnNorm, _xn, eps);
            lw.WGate.MatVec(_xn, _gate, Threads, _parallelOptions);
            lw.WUp.MatVec(_xn, _up, Threads, _parallelOptions);

            for (int i = 0; i < iDim; i++)
            {
                float g = _gate[i];
                float clamped = g < -40f ? -40f : (g > 40f ? 40f : g);
                float silu = g / (1.0f + MathF.Exp(-clamped));
                _gate[i] = silu * _up[i];
            }

            lw.WDown.MatVec(_gate, _mlpOut, Threads, _parallelOptions);
            SimdAddInPlace(_x, _mlpOut);
        }

        if (!computeLogits) return;

        // 3. Final RMSNorm + LM Head (or tied embed_tokens)
        RmsNorm(_x, _finalNorm, _xn, eps);
        _lmHead.MatVec(_xn, _logits, Threads, _parallelOptions);
    }

    private void ApplyRope(float[] vec, int nHeads, int headDim, int pos)
    {
        int half = headDim >> 1;
        int tblOff = pos * half;
        for (int h = 0; h < nHeads; h++)
        {
            int b = h * headDim;
            for (int i = 0; i < half; i++)
            {
                float c = _ropeCos[tblOff + i];
                float s = _ropeSin[tblOff + i];
                float x0 = vec[b + i];
                float x1 = vec[b + half + i];
                vec[b + i] = x0 * c - x1 * s;
                vec[b + half + i] = x0 * s + x1 * c;
            }
        }
    }

    private static void RmsNorm(float[] x, float[] w, float[] dst, float eps)
    {
        int n = x.Length;
        float sumSq = SimdDot(x, x);
        float inv = 1.0f / MathF.Sqrt(sumSq / n + eps);

        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            var vx = MemoryMarshal.Cast<float, Vector<float>>(x.AsSpan());
            var vw = MemoryMarshal.Cast<float, Vector<float>>(w.AsSpan());
            var vd = MemoryMarshal.Cast<float, Vector<float>>(dst.AsSpan());
            var vInv = new Vector<float>(inv);
            for (int p = 0; p < vx.Length; p++)
                vd[p] = vx[p] * vInv * vw[p];
            i = vx.Length * Vector<float>.Count;
        }
        for (; i < n; i++)
            dst[i] = x[i] * inv * w[i];
    }

    private static void ApplyRepetitionPenalty(float[] logits, HashSet<int> seen, float penalty)
    {
        float invPen = 1.0f / penalty;
        foreach (int tid in seen)
        {
            if ((uint)tid >= (uint)logits.Length) continue;
            float v = logits[tid];
            logits[tid] = v > 0f ? v * invPen : v * penalty;
        }
    }

    private int SampleNextToken(float[] logits, float temperature, float topP, Random? rng)
    {
        int n = logits.Length;
        if (temperature <= 0f || rng == null)
        {
            int bestIdx = 0;
            float bestVal = logits[0];
            for (int i = 1; i < n; i++)
            {
                if (logits[i] > bestVal)
                {
                    bestVal = logits[i];
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        float invTemp = 1.0f / temperature;
        float maxVal = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            float v = logits[i] * invTemp;
            if (v > maxVal) maxVal = v;
        }

        float sum = 0f;
        for (int i = 0; i < n; i++)
        {
            float e = MathF.Exp(logits[i] * invTemp - maxVal);
            _probs[i] = e;
            sum += e;
        }
        float invSum = sum > 0f ? 1.0f / sum : 1.0f;
        for (int i = 0; i < n; i++)
            _probs[i] *= invSum;

        if (topP > 0f && topP < 0.9999f)
        {
            for (int i = 0; i < n; i++) _sortIndices[i] = i;
            Array.Sort(_sortIndices, (a, b) => _probs[b].CompareTo(_probs[a]));

            float cum = 0f;
            int cutoff = 0;
            for (int i = 0; i < n; i++)
            {
                cum += _probs[_sortIndices[i]];
                cutoff = i + 1;
                if (cum >= topP) break;
            }

            double r = rng.NextDouble() * cum;
            double acc = 0.0;
            for (int i = 0; i < cutoff; i++)
            {
                int idx = _sortIndices[i];
                acc += _probs[idx];
                if (acc >= r) return idx;
            }
            return _sortIndices[Math.Max(0, cutoff - 1)];
        }

        double u = rng.NextDouble();
        double cdf = 0.0;
        for (int i = 0; i < n; i++)
        {
            cdf += _probs[i];
            if (cdf >= u) return i;
        }
        return n - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float SimdDot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = a.Length;
        int i = 0;
        float sum = 0f;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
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
            i = vn * Vector<float>.Count;
        }
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SimdAddScaled(Span<float> dst, ReadOnlySpan<float> src, float scale)
    {
        int n = dst.Length;
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            var vd = MemoryMarshal.Cast<float, Vector<float>>(dst);
            var vs = MemoryMarshal.Cast<float, Vector<float>>(src);
            var vScale = new Vector<float>(scale);
            for (int p = 0; p < vd.Length; p++)
                vd[p] += vs[p] * vScale;
            i = vd.Length * Vector<float>.Count;
        }
        for (; i < n; i++) dst[i] += src[i] * scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SimdAddInPlace(float[] dst, float[] src)
    {
        int n = dst.Length;
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            var vd = MemoryMarshal.Cast<float, Vector<float>>(dst.AsSpan());
            var vs = MemoryMarshal.Cast<float, Vector<float>>(src.AsSpan());
            for (int p = 0; p < vd.Length; p++)
                vd[p] += vs[p];
            i = vd.Length * Vector<float>.Count;
        }
        for (; i < n; i++) dst[i] += src[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Align32(int offset)
    {
        int rem = offset & 31;
        return rem == 0 ? offset : offset + (32 - rem);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(SpireGptRunner));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Avoid disposing _inferGate while an in-flight off-thread decode may still be releasing it on shutdown.
        if (_inferGate.Wait(0))
        {
            try { _inferGate.Dispose(); } catch { }
        }
    }
}
