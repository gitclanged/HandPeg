namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// The ONNX element types <see cref="OrtSession"/> binds by (ONNXTensorElementDataType) and the rules over them. A file of its own with no
/// native call, so the goldens compile it in beside SegmentationHandler.Binding.cs (GoldenTests.csproj) and call it by symbol.
/// </summary>
internal sealed partial class OrtSession
{
    private const int Float = 1, UInt8 = 2, Int32 = 6, Int64 = 7, Bool = 9, Float16 = 10;

    /// <summary>ONNXTensorElementDataType values a caller binds by.</summary>
    public const int TensorFloat = Float, TensorFloat16 = Float16;

    /// <summary>The integer element types a processor tensor is also made in (CpuValue: SAM 2's orig_im_size is int32).</summary>
    public const int TensorInt32 = Int32, TensorInt64 = Int64;

    /// <summary>True for an element type a processor tensor is made in from float data (float, float16, int32, int64: CpuValue).</summary>
    public static bool MadeFromFloat(int elementType) => elementType is Float or Float16 or Int32 or Int64;

    /// <summary>An ONNXTensorElementDataType's name for messages.</summary>
    public static string ElementTypeName(int elementType) => elementType switch
    {
        Float => "float",
        UInt8 => "uint8",
        Int32 => "int32",
        Int64 => "int64",
        Bool => "bool",
        Float16 => "float16",
        _ => "element type " + elementType,
    };
}
