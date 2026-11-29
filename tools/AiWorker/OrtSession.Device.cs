using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// The device side of <see cref="OrtSession"/>: QNN by name (QNN HTP on a Snapdragon NPU, ARM64), and DirectML on this worker's own
/// D3D12 device and queue so the shared ring's placed buffers bind as tensors without a copy (OrtDmlApi, IO binding). Slots are the
/// OrtApi's (onnxruntime_c_api.h) and OrtDmlApi's (dml_provider_factory.h) of ONNX Runtime 1.24.4, the pinned runtime.
/// </summary>
internal sealed unsafe partial class OrtSession
{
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

    private const int DmlAppendOnQueueSlot = 1, DmlWrapResourceSlot = 2, DmlFreeAllocationSlot = 3, DeviceAllocator = 0;

    // IID_IDMLDevice (DirectML.h).
    private static readonly Guid DmlDeviceId = new("6dbd6437-96fd-423f-a98c-ae5e7c2a573f");

    private static nint* _dmlApi;
    private static nint _dmlMemory;

    /// <summary>True when the session runs on the caller's D3D12 device and queue (<see cref="Wrap"/> and <see cref="RunBound"/> apply).</summary>
    public bool OnQueue { get; private init; }

    /// <summary>Each output's ONNXTensorElementDataType (0 when not a tensor).</summary>
    public IReadOnlyList<int> OutputTypes { get; private init; } = [];

    /// <summary>Each output's declared dimensions (-1 for a dynamic one; empty when not a tensor): review F8 binds static ones in VRAM.</summary>
    public IReadOnlyList<long[]> OutputShapes { get; private init; } = [];

    // QNN's provider options (HTP backend beside the runtime), or null when the QNN files are not downloaded.
    private static string[]? QnnOptions()
    {
        var htp = Path.Combine(AiModels.RuntimeFolder, "QnnHtp.dll");
        return File.Exists(Path.Combine(AiModels.RuntimeFolder, "onnxruntime_providers_qnn.dll")) && File.Exists(htp) ? ["backend_path", htp] : null;
    }

    // SessionOptionsAppendExecutionProvider by name with key/value pairs: a provider this runtime cannot register is unavailable, never CPU.
    private static void AppendNamed(nint* api, nint options, AiExecutionProvider provider, string name, string[] pairs)
    {
        var count = pairs.Length / 2;
        var texts = new nint[1 + pairs.Length];
        try
        {
            texts[0] = Marshal.StringToCoTaskMemUTF8(name);
            for (var i = 0; i < pairs.Length; i++)
                texts[1 + i] = Marshal.StringToCoTaskMemUTF8(pairs[i]);
            Span<nint> keys = stackalloc nint[Math.Max(count, 1)], values = stackalloc nint[Math.Max(count, 1)];
            for (var i = 0; i < count; i++)
                (keys[i], values[i]) = (texts[1 + 2 * i], texts[2 + 2 * i]);
            nint status;
            fixed (nint* k = keys, v = values)
                status = ((delegate* unmanaged<nint, nint, nint*, nint*, nuint, nint>)api[AppendExecutionProviderSlot])(options, texts[0], k, v, (nuint)count);
            if (status != 0)
            {
                var message = Marshal.PtrToStringUTF8(((delegate* unmanaged<nint, nint>)api[GetErrorMessageSlot])(status)) ?? name + " failed";
                ((delegate* unmanaged<nint, void>)api[ReleaseStatusSlot])(status);
                throw new ProviderUnavailableException(provider, message.TrimEnd('.'));
            }
        }
        finally
        {
            foreach (var text in texts)
                Marshal.FreeCoTaskMem(text);
        }
    }

    // An IDMLDevice on the caller's ID3D12Device (DirectML.dll beside the runtime); 0 when it cannot be made.
    private static nint DmlDevice(nint d3d12Device)
    {
        if (!NativeLibrary.TryLoad(Path.Combine(AiModels.RuntimeFolder, "DirectML.dll"), out var library) || !NativeLibrary.TryGetExport(library, "DMLCreateDevice", out var create))
            return 0;
        nint device;
        var id = DmlDeviceId;
        return ((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)create)(d3d12Device, 0, &id, &device) >= 0 ? device : 0;
    }

    // OrtDmlApi (GetExecutionProviderApi "DML"), made once.
    private static nint* DmlApi(nint* api)
    {
        lock (Gate)
        {
            if (_dmlApi != null)
                return _dmlApi;
            nint* table;
            fixed (byte* name = "DML\0"u8)
                Check(api, ((delegate* unmanaged<byte*, uint, nint**, nint>)api[GetExecutionProviderApiSlot])(name, ApiVersion, &table));
            nint memory;
            fixed (byte* name = "DML\0"u8)
                Check(api, ((delegate* unmanaged<byte*, int, int, int, nint*, nint>)api[CreateMemoryInfoSlot])(name, DeviceAllocator, 0, DefaultMemory, &memory));
            _dmlMemory = memory;
            _dmlApi = table;
            return table;
        }
    }

    private static void AppendOnQueue(nint* api, nint options, nint dml, nint queue)
    {
        var dmlApi = DmlApi(api);
        Check(api, ((delegate* unmanaged<nint, nint, nint, nint>)dmlApi[DmlAppendOnQueueSlot])(options, dml, queue));
    }

    /// <summary>
    /// A tensor over <paramref name="resource"/> (a UAV buffer on the session's device) of <paramref name="shape"/> and
    /// <paramref name="elementType"/>, without a copy; release it with <see cref="Unwrap"/>.
    /// </summary>
    public static (nint Value, nint Allocation) Wrap(nint resource, long[] shape, int elementType)
    {
        var api = Api;
        var dmlApi = DmlApi(api);
        nint allocation, value = 0;
        Check(api, ((delegate* unmanaged<nint, nint*, nint>)dmlApi[DmlWrapResourceSlot])(resource, &allocation));
        try
        {
            var bytes = shape.Aggregate(1L, (a, d) => a * d) * (elementType == Float16 ? 2 : 4);
            fixed (long* dims = shape)
            {
                Check(api, ((delegate* unmanaged<nint, void*, nuint, long*, nuint, int, nint*, nint>)api[CreateTensorWithDataSlot])(_dmlMemory, (void*)allocation,
                    (nuint)bytes, dims, (nuint)shape.Length, elementType, &value));
            }

            return (value, allocation);
        }
        catch
        {
            ((delegate* unmanaged<nint, nint>)dmlApi[DmlFreeAllocationSlot])(allocation);
            throw;
        }
    }

    public static void Unwrap((nint Value, nint Allocation) tensor)
    {
        if (_api == null || _dmlApi == null)
            return;
        if (tensor.Value != 0)
            ((delegate* unmanaged<nint, void>)_api[ReleaseValueSlot])(tensor.Value);
        if (tensor.Allocation != 0)
            ((delegate* unmanaged<nint, nint>)_dmlApi[DmlFreeAllocationSlot])(tensor.Allocation);
    }

    /// <summary>Runs with device tensors bound by name (IO binding) and waits for the outputs; the work goes onto the session's queue.</summary>
    public void RunBound(ReadOnlySpan<(string Name, nint Value)> inputs, ReadOnlySpan<(string Name, nint Value)> outputs)
    {
        var api = SessionApi;
        nint binding;
        Check(api, ((delegate* unmanaged<nint, nint*, nint>)api[CreateIoBindingSlot])(_session, &binding));
        try
        {
            foreach (var (name, value) in inputs)
                Bind(api, BindInputSlot, binding, name, value);
            foreach (var (name, value) in outputs)
                Bind(api, BindOutputSlot, binding, name, value);
            Check(api, ((delegate* unmanaged<nint, nint, nint, nint>)api[RunWithBindingSlot])(_session, 0, binding));
            Check(api, ((delegate* unmanaged<nint, nint>)api[SynchronizeBoundOutputsSlot])(binding));
        }
        finally
        {
            ((delegate* unmanaged<nint, void>)api[ReleaseIoBindingSlot])(binding);
        }
    }

    /// <summary>
    /// Review F8 (Pass 6.0B3): runs with the device tensors of <paramref name="bound"/> (by name: embeddings kept in VRAM) beside
    /// <paramref name="inputs"/> from the processor, every output bound to processor memory and returned (the Smart Lasso decoder's masks and
    /// scores are small). The work goes onto the session's queue; the outputs are read once it is done.
    /// </summary>
    public OrtTensor[] RunBound(ReadOnlySpan<(string Name, nint Value)> bound, IReadOnlyList<OrtTensor> inputs)
    {
        var api = SessionApi;
        var values = new nint[inputs.Count];
        var pins = new List<GCHandle>();
        nint binding = 0, allocator = 0;
        nint* outputs = null;
        nuint count = 0;
        try
        {
            for (var i = 0; i < inputs.Count; i++)
                values[i] = CpuValue(api, inputs[i], pins);
            Check(api, ((delegate* unmanaged<nint, nint*, nint>)api[CreateIoBindingSlot])(_session, &binding));
            foreach (var (name, value) in bound)
                Bind(api, BindInputSlot, binding, name, value);
            for (var i = 0; i < inputs.Count; i++)
                Bind(api, BindInputSlot, binding, inputs[i].Name, values[i]);
            foreach (var name in Outputs)
                Bind(api, BindOutputToDeviceSlot, binding, name, SessionCpu);
            Check(api, ((delegate* unmanaged<nint, nint, nint, nint>)api[RunWithBindingSlot])(_session, 0, binding));
            Check(api, ((delegate* unmanaged<nint, nint>)api[SynchronizeBoundOutputsSlot])(binding));
            Check(api, ((delegate* unmanaged<nint*, nint>)api[GetDefaultAllocatorSlot])(&allocator));
            Check(api, ((delegate* unmanaged<nint, nint, nint**, nuint*, nint>)api[GetBoundOutputValuesSlot])(binding, allocator, &outputs, &count));

            // In binding order: the session's outputs, each on the processor.
            var results = new OrtTensor[(int)count];
            for (var o = 0; o < results.Length; o++)
                results[o] = Read(api, o < Outputs.Count ? Outputs[o] : "", outputs[o]);
            return results;
        }
        finally
        {
            if (outputs != null)
            {
                for (var o = 0; o < (int)count; o++)
                {
                    if (outputs[o] != 0)
                        ((delegate* unmanaged<nint, void>)api[ReleaseValueSlot])(outputs[o]);
                }

                ((delegate* unmanaged<nint, void*, nint>)api[AllocatorFreeSlot])(allocator, outputs);
            }

            if (binding != 0)
                ((delegate* unmanaged<nint, void>)api[ReleaseIoBindingSlot])(binding);
            foreach (var value in values)
            {
                if (value != 0)
                    ((delegate* unmanaged<nint, void>)api[ReleaseValueSlot])(value);
            }

            foreach (var pin in pins)
                pin.Free();
        }
    }

    // BindInput, BindOutput (a value) or BindOutputToDevice (an OrtMemoryInfo) by name.
    private static void Bind(nint* api, int slot, nint binding, string name, nint value)
    {
        var text = Marshal.StringToCoTaskMemUTF8(name);
        try
        {
            Check(api, ((delegate* unmanaged<nint, nint, nint, nint>)api[slot])(binding, text, value));
        }
        finally
        {
            Marshal.FreeCoTaskMem(text);
        }
    }

    // Each output's declared dimensions (SessionGetOutputTypeInfo's tensor shape; -1 where dynamic, empty when not a tensor).
    private static long[][] OutputDimensions(nint* api, nint session)
    {
        nuint count;
        Check(api, ((delegate* unmanaged<nint, nuint*, nint>)api[OutputCountSlot])(session, &count));
        var shapes = new long[(int)count][];
        for (var i = 0; i < shapes.Length; i++)
        {
            nint typeInfo;
            Check(api, ((delegate* unmanaged<nint, nuint, nint*, nint>)api[OutputTypeInfoSlot])(session, (nuint)i, &typeInfo));
            try
            {
                nint tensorInfo;
                Check(api, ((delegate* unmanaged<nint, nint*, nint>)api[CastTypeInfoToTensorInfoSlot])(typeInfo, &tensorInfo));
                shapes[i] = [];
                if (tensorInfo == 0)
                    continue;
                nuint rank;
                Check(api, ((delegate* unmanaged<nint, nuint*, nint>)api[GetDimensionsCountSlot])(tensorInfo, &rank));
                var dims = new long[(int)rank];
                fixed (long* at = dims)
                    Check(api, ((delegate* unmanaged<nint, long*, nuint, nint>)api[GetDimensionsSlot])(tensorInfo, at, rank));
                shapes[i] = dims;
            }
            finally
            {
                ((delegate* unmanaged<nint, void>)api[ReleaseTypeInfoSlot])(typeInfo);
            }
        }

        return shapes;
    }

    private static int[] OutputElementTypes(nint* api, nint session)
    {
        nuint count;
        Check(api, ((delegate* unmanaged<nint, nuint*, nint>)api[OutputCountSlot])(session, &count));
        var types = new int[(int)count];
        for (var i = 0; i < types.Length; i++)
        {
            nint typeInfo;
            Check(api, ((delegate* unmanaged<nint, nuint, nint*, nint>)api[OutputTypeInfoSlot])(session, (nuint)i, &typeInfo));
            try
            {
                nint tensorInfo;
                Check(api, ((delegate* unmanaged<nint, nint*, nint>)api[CastTypeInfoToTensorInfoSlot])(typeInfo, &tensorInfo));
                var type = 0;
                if (tensorInfo != 0)
                    Check(api, ((delegate* unmanaged<nint, int*, nint>)api[GetTensorElementTypeSlot])(tensorInfo, &type));
                types[i] = type;
            }
            finally
            {
                ((delegate* unmanaged<nint, void>)api[ReleaseTypeInfoSlot])(typeInfo);
            }
        }

        return types;
    }
}
