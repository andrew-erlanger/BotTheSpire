namespace BotTheSpire.PureCs.Runtime;

/// <summary>
/// ONNX TensorProto.DataType codes supported by the flat .btsm runtime.
/// Matches exact ONNX enum numbers so .btsm serialization is 1:1.
/// </summary>
public enum DType : byte
{
    Float32 = 1,
    UInt8 = 2,
    Int16 = 5,
    Int32 = 6,
    Int64 = 7,
    Bool = 9,
    Float16 = 10,
    UInt32 = 12,
    UInt64 = 13,
}

public static class DTypeExtensions
{
    public static bool IsFloat(this DType dt) => dt == DType.Float32 || dt == DType.Float16;
    public static bool IsBool(this DType dt) => dt == DType.Bool;
    public static bool IsInt(this DType dt) => !dt.IsFloat() && !dt.IsBool();
    public static bool IsUnsigned(this DType dt) => dt is DType.UInt8 or DType.UInt32 or DType.UInt64;
}

/// <summary>
/// 1-byte opcodes for the 54 flat ONNX operators in compiled .btsm models.
/// Must stay in exact sync with companion BTSM compiler OP_CODES.
/// </summary>
public enum OpCode : byte
{
    Abs = 1,
    Add = 2,
    And = 3,
    BitShift = 4,
    BitwiseAnd = 5,
    Cast = 6,
    Clip = 7,
    Concat = 8,
    ConstantOfShape = 9,
    CumSum = 10,
    Div = 11,
    Equal = 12,
    Expand = 13,
    Gather = 14,
    GatherElements = 15,
    GatherND = 16,
    Gemm = 17,
    Greater = 18,
    GreaterOrEqual = 19,
    Identity = 20,
    IsNaN = 21,
    LayerNormalization = 22,
    Less = 23,
    LessOrEqual = 24,
    Log = 25,
    MatMul = 26,
    Max = 27,
    Min = 28,
    Mod = 29,
    Mul = 30,
    Neg = 31,
    Not = 32,
    Or = 33,
    Pow = 34,
    Range = 35,
    ReduceMax = 36,
    ReduceSum = 37,
    Reshape = 38,
    Round = 39,
    ScatterElements = 40,
    ScatterND = 41,
    Shape = 42,
    Sign = 43,
    Size = 44,
    Slice = 45,
    Softmax = 46,
    Split = 47,
    Squeeze = 48,
    Sub = 49,
    Tanh = 50,
    TopK = 51,
    Transpose = 52,
    Unsqueeze = 53,
    Where = 54,
}
