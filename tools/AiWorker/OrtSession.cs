using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;

namespace HandPegApp.Tools.AiWorker;

/// <summary>A tensor into or out of a session: its name, shape and values as floats (converted to the model's element type on the way in).</summary>
internal sealed record OrtTensor(string Name, long[] Shape, float[] Data);

/// <summary>An execution provider that could not be registered for a session: the job answers explicitly instead of running elsewhere.</summary>
internal sealed class ProviderUnavailableException(AiExecutionProvider provider, string why)
    : InvalidOperationException(provider + " is not available: " + why + ".")
{
    public AiExecutionProvider Provider { get; } = provider;
}

/// <summary>
/// One ONNX Runtime inference session over the C API: the OrtApi table of <see cref="ApiVersion"/> (every slot used here is ONNX Runtime
/// 1.0's; the table only ever grows), on the placement's provider: DirectML on the worker's adapter (sequential, no memory pattern, as it
/// requires), else the processor. Inputs bind by name with the model's declared element type (float, float16, int32, int64); outputs come
/// back as floats. Sessions run on the job loop's thread only.
/// </summary>
internal sealed unsafe partial class OrtSession : IDisposable
{
    /// <summary>The OrtApi version asked of the runtime (ONNX Runtime 1.14 or later).</summary>
    public const uint ApiVersion = 14;

    private const int GetErrorMessageSlot = 2, CreateEnvSlot = 3, CreateSessionSlot = 7, RunSlot = 9, CreateSessionOptionsSlot = 10,
        SetSessionExecutionModeSlot = 13, DisableMemPatternSlot = 17, SetGraphOptimizationLevelSlot = 23, InputCountSlot = 30, OutputCountSlot = 31,
        InputTypeInfoSlot = 33, InputNameSlot = 36, OutputNameSlot = 37, CreateTensorWithDataSlot = 49, GetTensorMutableDataSlot = 51,
        CastTypeInfoToTensorInfoSlot = 55, GetTensorElementTypeSlot = 60, GetDimensionsCountSlot = 61, GetDimensionsSlot = 62,
        GetTensorTypeAndShapeSlot = 65, CreateCpuMemoryInfoSlot = 69, AllocatorFreeSlot = 76, GetDefaultAllocatorSlot = 78,
        ReleaseStatusSlot = 93, ReleaseSessionSlot = 95, ReleaseValueSlot = 96, ReleaseTypeInfoSlot = 98, ReleaseTensorInfoSlot = 99,
        ReleaseSessionOptionsSlot = 100, CreateMemoryInfoSlot = 68, ReleaseMemoryInfoSlot = 94, RunWithBindingSlot = 133, CreateIoBindingSlot = 134,
        ReleaseIoBindingSlot = 135, BindInputSlot = 136, BindOutputSlot = 137, GetExecutionProviderApiSlot = 195, SynchronizeBoundOutputsSlot = 203,
        AppendExecutionProviderSlot = 216, OutputTypeInfoSlot = 34, AddSessionConfigEntrySlot = 130, BindOutputToDeviceSlot = 138,
        GetBoundOutputValuesSlot = 140;

    private const int LoggingWarning = 2, OptimizeAll = 99, Sequential = 0, ArenaAllocator = 1, DefaultMemory = 0;

    private static readonly Lock Gate = new();
    private static nint* _api;
    private static nint _env, _cpu;

    private nint _session;

    private OrtSession(nint session, string[] inputs, int[] inputTypes, string[] outputs) =>
        (_session, Inputs, InputTypes, Outputs) = (session, inputs, inputTypes, outputs);

    public IReadOnlyList<string> Inputs { get; }

    /// <summary>Each input's ONNXTensorElementDataType (0 when not a tensor).</summary>
    public IReadOnlyList<int> InputTypes { get; }

    public IReadOnlyList<string> Outputs { get; }

    // The OrtApi table, the process's environment and its CPU memory info, made once.
    private static nint* Api
    {
        get
        {
            lock (Gate)
            {
                if (_api != null)
                    return _api;
                if (!OnnxRuntime.TryLoad(out var why))
                    throw new InvalidOperationException(why);
                var api = ((delegate* unmanaged<uint, nint*>)((nint*)OnnxRuntime.ApiBase)[0])(ApiVersion);
                if (api == null)
                    throw new InvalidOperationException("This ONNX Runtime is older than API version " + ApiVersion + ".");
                nint env, cpu;
                fixed (byte* id = "HandPeg.AiWorker\0"u8)
                    Check(api, ((delegate* unmanaged<int, byte*, nint*, nint>)api[CreateEnvSlot])(LoggingWarning, id, &env));
                Check(api, ((delegate* unmanaged<int, int, nint*, nint>)api[CreateCpuMemoryInfoSlot])(ArenaAllocator, DefaultMemory, &cpu));
                (_env, _cpu) = (env, cpu);
                _api = api;
                return api;
            }
        }
    }

    /// <summary>The worker's placement (AiWorkerArguments): the adapter a DirectML session must run on (set once, at the worker's start).</summary>
    internal static long PlacementLuid { get; set; }

    internal static int PlacementIndex { get; set; } = -1;

    private static int _lastProvider = (int)AiExecutionProvider.None;

    /// <summary>The provider the last session was actually made on (what the control header reports); None before any.</summary>
    public static AiExecutionProvider LastProvider => (AiExecutionProvider)Volatile.Read(ref _lastProvider);

    /// <summary>The provider this session runs on (never a silent stand-in for the one asked; CUDA when the optional pack took DirectML's).</summary>
    public AiExecutionProvider Provider { get; private init; }

    // Pass 6.0C optional CUDA pack: the CUDA device ordinal DirectML sessions off the ring try first, probed once per worker (-1: DirectML
    // only, CudaFallbackReason says why), and the pack's own runtime its sessions run on.
    private const int CudaUnprobed = -2;
    private static readonly Lock CudaGate = new();
    private static int _cudaOrdinal = CudaUnprobed;
    private static OrtRuntime? _cudaRuntime;

    /// <summary>
    /// A loaded ONNX Runtime besides the shipped one (Pass 6.0C): the optional CUDA pack's onnxruntime.dll (a CUDA build, version-matched
    /// to the pack's provider DLLs) with its own OrtApi table, environment and CPU memory info. A session made on it uses it for every
    /// call; the shipped DirectML runtime stays loaded beside it for every other session and the fallback.
    /// </summary>
    private sealed class OrtRuntime
    {
        public required nint* Api { get; init; }
        public required nint Env { get; init; }
        public required nint Cpu { get; init; }

        /// <summary>OrtSessionOptionsAppendExecutionProvider_CUDA of this runtime.</summary>
        public required nint CudaAppend { get; init; }
    }

    // The runtime this session was made on: the CUDA pack's, or null for the shipped one.
    private OrtRuntime? Runtime { get; init; }

    private nint* SessionApi => Runtime is { } runtime ? runtime.Api : Api;

    private nint SessionCpu => Runtime is { } runtime ? runtime.Cpu : CpuInfo;

    // The shipped runtime's CPU memory info (made with its API table).
    private static nint CpuInfo
    {
        get
        {
            _ = Api;
            return _cpu;
        }
    }

    /// <summary>Why sessions do not run on the optional CUDA pack (null before the first probe and while CUDA serves).</summary>
    public static string? CudaFallbackReason { get; private set; }

    /// <summary>
    /// Loads the model at <paramref name="path"/> on <paramref name="provider"/>: DirectML on the placement's adapter (the DXGI index of
    /// <see cref="PlacementLuid"/>, else <paramref name="adapter"/> when it is listed, else the only card), or the processor. A provider
    /// that cannot be registered (no DirectML in this runtime, an adapter not found, QNN or a later pack such as CUDA not registered by
    /// this worker) throws <see cref="ProviderUnavailableException"/>: never a processor session in its place.
    /// </summary>
    /// <remarks>
    /// With <paramref name="d3d12Device"/> and <paramref name="queue"/> (DirectML only) the session runs on this worker's own device and
    /// queue (OrtDmlApi's SessionOptionsAppendExecutionProvider_DML1), so <see cref="Wrap"/> can bind the shared ring's buffers zero-copy.
    /// QNN registers by name (<see cref="AppendNamed"/>). Pass 6.0C: a DirectML session off the ring runs on the optional CUDA pack when it
    /// serves the placement's own card (<see cref="AiPlacements.TriesCuda"/>), on the pack's own runtime (<see cref="OrtRuntime"/>), and on
    /// DirectML exactly as before when CUDA cannot make it (the pack absent or incomplete, a pack runtime without the CUDA provider, another
    /// vendor's card); an explicit CUDA ask never falls back.
    /// </remarks>
    public static OrtSession Create(string path, AiExecutionProvider provider, int adapter, nint d3d12Device = 0, nint queue = 0)
    {
        // The pack is resolved and verified first (its files, the card, its DLLs and its own runtime), then the shipped runtime loads
        // (OnnxRuntime.TryLoad binds DirectML.dll beside it) for every session that is not CUDA's.
        var onRing = d3d12Device != 0 && queue != 0;
        var cuda = provider == AiPlacements.CudaProvider || provider == AiExecutionProvider.DirectML && !onRing ? CudaFirst() : -1;
        _ = Api;
        if (provider == AiPlacements.CudaProvider)
            return CreateOn(path, provider, cuda, 0, 0);

        if (AiPlacements.TriesCuda(provider, onRing, cuda))
        {
            try
            {
                return CreateOn(path, AiPlacements.CudaProvider, cuda, 0, 0);
            }
            catch (Exception ex) when (ex is ProviderUnavailableException or InvalidOperationException)
            {
                // Seamless DirectML from here on: one failed CUDA session (a provider that will not load, no memory) retires it.
                lock (CudaGate)
                    (_cudaOrdinal, CudaFallbackReason) = (-1, "CUDA could not make a session (" + ex.Message.TrimEnd('.') + "); DirectML runs.");
            }
        }

        return CreateOn(path, provider, adapter, d3d12Device, queue);
    }

    // Create on exactly one provider (for CUDA, adapter is the CUDA device ordinal).
    private static OrtSession CreateOn(string path, AiExecutionProvider provider, int adapter, nint d3d12Device, nint queue)
    {
        // A CUDA session runs on the pack's own runtime (its API table and environment), every other on the shipped one.
        var runtime = provider == AiPlacements.CudaProvider ? CudaRuntime() : null;
        if (provider == AiPlacements.CudaProvider && (runtime is null || adapter < 0))
            throw new ProviderUnavailableException(provider, CudaFallbackReason?.TrimEnd('.') ?? "the placement's graphics card is not a CUDA device");

        var api = runtime is not null ? runtime.Api : Api;
        var env = runtime is not null ? runtime.Env : _env;
        int device = -1;
        nint append = 0, dml = 0, cuda = 0;
        string[]? qnn = null;
        switch (provider)
        {
            case AiPlacements.CudaProvider:
                cuda = runtime!.CudaAppend;
                device = adapter;
                break;
            case AiExecutionProvider.DirectML when d3d12Device != 0 && queue != 0:
                dml = DmlDevice(d3d12Device) is var made and not 0 ? made : throw new ProviderUnavailableException(provider, "DirectML.dll could not make a device here");
                break;
            case AiExecutionProvider.DirectML:
                append = DirectMlAppend();
                if (append == 0)
                    throw new ProviderUnavailableException(provider, "this ONNX Runtime has no DirectML provider");
                device = DirectMlAdapter(adapter);
                if (device < 0)
                    throw new ProviderUnavailableException(provider, "the placement's graphics card is not listed");
                break;
            case AiExecutionProvider.Qnn:
                qnn = QnnOptions() ?? throw new ProviderUnavailableException(provider, "the QNN provider is not downloaded (ARM64 only)");
                break;
            case AiExecutionProvider.Cpu:
                break;
            default:
                throw new ProviderUnavailableException(provider, "this worker does not register that provider");
        }

        nint options;
        Check(api, ((delegate* unmanaged<nint*, nint>)api[CreateSessionOptionsSlot])(&options));
        try
        {
            Check(api, ((delegate* unmanaged<nint, int, nint>)api[SetGraphOptimizationLevelSlot])(options, OptimizeAll));
            if (cuda != 0)
            {
                // OrtSessionOptionsAppendExecutionProvider_CUDA(options, device ordinal): nodes CUDA cannot take run on the processor, as
                // with DirectML.
                Check(api, ((delegate* unmanaged<nint, int, nint>)cuda)(options, device));
            }
            else if (append != 0 || dml != 0)
            {
                Check(api, ((delegate* unmanaged<nint, nint>)api[DisableMemPatternSlot])(options));
                Check(api, ((delegate* unmanaged<nint, int, nint>)api[SetSessionExecutionModeSlot])(options, Sequential));
                if (dml != 0)
                    AppendOnQueue(api, options, dml, queue);
                else
                    Check(api, ((delegate* unmanaged<nint, int, nint>)append)(options, device));
            }
            else if (qnn is not null)
            {
                // The NPU or nothing: with the processor's fallback off, a graph QNN cannot take whole fails here instead of running on the
                // processor while reported as QNN.
                fixed (byte* key = "session.disable_cpu_ep_fallback\0"u8, value = "1\0"u8)
                    Check(api, ((delegate* unmanaged<nint, byte*, byte*, nint>)api[AddSessionConfigEntrySlot])(options, key, value));
                AppendNamed(api, options, provider, "QNN", qnn);
            }

            nint session;
            nint created;
            fixed (char* file = path)
                created = ((delegate* unmanaged<nint, char*, nint, nint*, nint>)api[CreateSessionSlot])(env, file, options, &session);
            if (created != 0 && qnn is not null)
            {
                var why = Marshal.PtrToStringUTF8(((delegate* unmanaged<nint, nint>)api[GetErrorMessageSlot])(created)) ?? "the graph could not be placed on it";
                ((delegate* unmanaged<nint, void>)api[ReleaseStatusSlot])(created);
                throw new ProviderUnavailableException(provider, why.TrimEnd('.'));
            }

            Check(api, created);
            try
            {
                var made = new OrtSession(session, Names(api, session, input: true), Types(api, session), Names(api, session, input: false))
                {
                    Provider = provider, OnQueue = dml != 0, OutputTypes = OutputElementTypes(api, session), OutputShapes = OutputDimensions(api, session),
                    Runtime = runtime,
                };
                Volatile.Write(ref _lastProvider, (int)provider);
                return made;
            }
            catch
            {
                ((delegate* unmanaged<nint, void>)api[ReleaseSessionSlot])(session);
                throw;
            }
        }
        finally
        {
            ((delegate* unmanaged<nint, void>)api[ReleaseSessionOptionsSlot])(options);

            // The provider holds its own references to the DirectML device and the queue.
            if (dml != 0)
                Marshal.Release(dml);
        }
    }

    // The DXGI EnumAdapters1 index DirectML's device id names for the placement: its LUID's, else the given index when listed, else the
    // only card; -1 when none can be told apart (never a guessed secondary GPU, Section 8).
    internal static int DirectMlAdapter(int adapter)
    {
        var cards = HandPegApp.Services.GpuAdapters.All;
        if (PlacementLuid != 0)
            return cards.FirstOrDefault(a => a.Luid == PlacementLuid)?.Index ?? -1;
        var index = adapter >= 0 ? adapter : PlacementIndex;
        if (index >= 0 && cards.Any(a => a.Index == index))
            return index;
        return cards.Count == 1 ? cards[0].Index : -1;
    }

    // OrtSessionOptionsAppendExecutionProvider_DML, exported by the DirectML build of the runtime; 0 when absent.
    private static nint DirectMlAppend() =>
        NativeLibrary.TryLoad(Path.Combine(AiModels.RuntimeFolder, "onnxruntime.dll"), out var library)
        && NativeLibrary.TryGetExport(library, "OrtSessionOptionsAppendExecutionProvider_DML", out var append) ? append : 0;

    // The CUDA ordinal a DirectML session off the ring tries first, probed once per worker; -1: DirectML only (CudaFallbackReason).
    private static int CudaFirst()
    {
        lock (CudaGate)
        {
            if (_cudaOrdinal == CudaUnprobed)
            {
                _cudaOrdinal = ProbeCuda(out var runtime, out var why);
                _cudaRuntime = _cudaOrdinal >= 0 ? runtime : null;
                CudaFallbackReason = _cudaOrdinal < 0 ? why : null;
            }

            return _cudaOrdinal;
        }
    }

    // The pack's runtime once the probe verified it; null while CUDA is unprobed or retired.
    private static OrtRuntime? CudaRuntime()
    {
        lock (CudaGate)
            return _cudaOrdinal >= 0 ? _cudaRuntime : null;
    }

    // Cheapest first, the shipped runtime never consulted: the switch, the pack's files (CudaPackManager.Probe: managed folder or drop-in,
    // nvcuda.dll, x64), the placement's card as a CUDA device (by LUID, never another card), the pack's DLLs preloaded in dependency order,
    // then the pack's own runtime (its CUDA export, API table and environment).
    private static int ProbeCuda(out OrtRuntime? runtime, out string why)
    {
        runtime = null;
        if (AiPlacements.CudaSwitchedOff(Environment.GetEnvironmentVariable(AiPlacements.CudaVariable)))
        {
            why = "CUDA is switched off (" + AiPlacements.CudaVariable + ").";
            return -1;
        }

        var probe = CudaPackManager.Probe();
        if (!probe.CudaAvailable)
        {
            why = probe.Reason;
            return -1;
        }

        var luid = PlacementLuid != 0 ? PlacementLuid : HandPegApp.Services.GpuAdapters.All.FirstOrDefault(a => a.Index == PlacementIndex)?.Luid ?? 0;
        var ordinal = CudaOrdinalOf(luid);
        if (ordinal < 0)
        {
            why = "The placement's graphics card is not a CUDA device.";
            return -1;
        }

        // A pack dropped in beside the shipped runtime shares its onnxruntime.dll: that loads the shipped way first (DirectML.dll before
        // it, OnnxRuntime.TryLoad), never early through the preload below.
        if (string.Equals(Path.GetFullPath(probe.Folder).TrimEnd('\\'), Path.GetFullPath(AiModels.RuntimeFolder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            _ = OnnxRuntime.TryLoad(out _);

        if (!CudaPackManager.TryPreloadNativeLibraries(probe.Folder, out _, out var preload))
        {
            why = preload;
            return -1;
        }

        runtime = LoadCudaRuntime(probe.Folder, out why);
        if (runtime is null)
            return -1;

        why = probe.Reason;
        return ordinal;
    }

    // The pack's onnxruntime.dll by its full path (a module of its own beside the shipped runtime; in the drop-in folder beside the shipped
    // runtime it is that same file, which serves CUDA only when it is a CUDA build): its CUDA export, its OrtApi table, its environment and
    // CPU memory info. Null, with the reason, when it is no CUDA build or will not start.
    private static OrtRuntime? LoadCudaRuntime(string folder, out string why)
    {
        var file = Path.Combine(folder, "onnxruntime.dll");
        if (!NativeLibrary.TryLoad(file, out var library) || !NativeLibrary.TryGetExport(library, "OrtGetApiBase", out var getApiBase))
        {
            why = "The CUDA pack's ONNX Runtime (" + file + ") could not be loaded.";
            return null;
        }

        if (!NativeLibrary.TryGetExport(library, "OrtSessionOptionsAppendExecutionProvider_CUDA", out var append))
        {
            why = "The ONNX Runtime in " + folder + " has no CUDA provider (the CUDA pack brings its own CUDA build of it).";
            return null;
        }

        var apiBase = ((delegate* unmanaged<nint>)getApiBase)();
        var api = apiBase == 0 ? null : ((delegate* unmanaged<uint, nint*>)((nint*)apiBase)[0])(ApiVersion);
        if (api == null)
        {
            why = "The CUDA pack's ONNX Runtime is older than API version " + ApiVersion + ".";
            return null;
        }

        nint env, cpu;
        try
        {
            fixed (byte* id = "HandPeg.AiWorker.Cuda\0"u8)
                Check(api, ((delegate* unmanaged<int, byte*, nint*, nint>)api[CreateEnvSlot])(LoggingWarning, id, &env));
            Check(api, ((delegate* unmanaged<int, int, nint*, nint>)api[CreateCpuMemoryInfoSlot])(ArenaAllocator, DefaultMemory, &cpu));
        }
        catch (InvalidOperationException ex)
        {
            why = "The CUDA pack's ONNX Runtime could not start (" + ex.Message.TrimEnd('.') + ").";
            return null;
        }

        why = "";
        return new OrtRuntime { Api = api, Env = env, Cpu = cpu, CudaAppend = append };
    }

    // The CUDA device ordinal whose LUID (cuDeviceGetLuid) is the card's; -1 when none is, the LUID is unknown or there is no driver.
    private static int CudaOrdinalOf(long luid)
    {
        if (luid == 0 || !CudaDx12Interop.IsDriverAvailable)
            return -1;

        try
        {
            if (CudaDx12Interop.cuInit(0) != CuResult.Success || CudaDx12Interop.cuDeviceGetCount(out var count) != CuResult.Success)
                return -1;

            Span<byte> bytes = stackalloc byte[8];
            for (var ordinal = 0; ordinal < count; ordinal++)
            {
                if (CudaDx12Interop.cuDeviceGet(out var cuDevice, ordinal) != CuResult.Success)
                    continue;
                fixed (byte* luidBytes = bytes)
                {
                    if (CudaDx12Interop.cuDeviceGetLuid(luidBytes, out _, cuDevice) != CuResult.Success)
                        continue;
                }

                if (CudaDx12Interop.PackLuid(bytes) == luid)
                    return ordinal;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        return -1;
    }

    /// <summary>Runs the session on <paramref name="inputs"/> (by name) and returns every output.</summary>
    public OrtTensor[] Run(IReadOnlyList<OrtTensor> inputs)
    {
        var api = SessionApi;
        var values = new nint[inputs.Count];
        var inputNames = new nint[inputs.Count];
        var outputs = new nint[Outputs.Count];
        var outputNames = new nint[Outputs.Count];
        var pins = new List<GCHandle>();
        try
        {
            for (var i = 0; i < inputs.Count; i++)
            {
                values[i] = CpuValue(api, inputs[i], pins);
                inputNames[i] = Marshal.StringToCoTaskMemUTF8(inputs[i].Name);
            }

            for (var o = 0; o < outputNames.Length; o++)
                outputNames[o] = Marshal.StringToCoTaskMemUTF8(Outputs[o]);
            fixed (nint* inNames = inputNames, inValues = values, outNames = outputNames, outValues = outputs)
            {
                Check(api, ((delegate* unmanaged<nint, nint, byte**, nint*, nuint, byte**, nuint, nint*, nint>)api[RunSlot])(_session, 0, (byte**)inNames, inValues,
                    (nuint)values.Length, (byte**)outNames, (nuint)outputs.Length, outValues));
            }

            var results = new OrtTensor[outputs.Length];
            for (var o = 0; o < outputs.Length; o++)
                results[o] = Read(api, Outputs[o], outputs[o]);
            return results;
        }
        finally
        {
            foreach (var value in values.Concat(outputs))
            {
                if (value != 0)
                    ((delegate* unmanaged<nint, void>)api[ReleaseValueSlot])(value);
            }

            foreach (var name in inputNames.Concat(outputNames))
                Marshal.FreeCoTaskMem(name);
            foreach (var pin in pins)
                pin.Free();
        }
    }

    // A tensor over pinned processor memory in the input's declared element type (float, float16, int32, int64), its pins added to `pins`.
    private nint CpuValue(nint* api, OrtTensor tensor, List<GCHandle> pins)
    {
        var at = IndexOf(Inputs, tensor.Name);
        var type = at >= 0 && InputTypes[at] is Int32 or Int64 or Float16 ? InputTypes[at] : Float;
        Array data = type switch
        {
            Int32 => Array.ConvertAll(tensor.Data, v => (int)MathF.Round(v)),
            Int64 => Array.ConvertAll(tensor.Data, v => (long)MathF.Round(v)),
            Float16 => Array.ConvertAll(tensor.Data, v => (Half)v),
            _ => tensor.Data,
        };
        var bytes = data.Length * (type switch { Int64 => 8, Float16 => 2, _ => 4 });
        var pinnedData = GCHandle.Alloc(data, GCHandleType.Pinned);
        pins.Add(pinnedData);
        var pinnedShape = GCHandle.Alloc(tensor.Shape, GCHandleType.Pinned);
        pins.Add(pinnedShape);
        nint value;
        Check(api, ((delegate* unmanaged<nint, void*, nuint, long*, nuint, int, nint*, nint>)api[CreateTensorWithDataSlot])(SessionCpu,
            (void*)pinnedData.AddrOfPinnedObject(), (nuint)bytes, (long*)pinnedShape.AddrOfPinnedObject(), (nuint)tensor.Shape.Length, type, &value));
        return value;
    }

    private static OrtTensor Read(nint* api, string name, nint value)
    {
        nint info;
        Check(api, ((delegate* unmanaged<nint, nint*, nint>)api[GetTensorTypeAndShapeSlot])(value, &info));
        long[] shape;
        int type;
        try
        {
            nuint rank;
            Check(api, ((delegate* unmanaged<nint, nuint*, nint>)api[GetDimensionsCountSlot])(info, &rank));
            shape = new long[(int)rank];
            if (rank > 0)
            {
                fixed (long* dims = shape)
                    Check(api, ((delegate* unmanaged<nint, long*, nuint, nint>)api[GetDimensionsSlot])(info, dims, rank));
            }
            Check(api, ((delegate* unmanaged<nint, int*, nint>)api[GetTensorElementTypeSlot])(info, &type));
        }
        finally
        {
            ((delegate* unmanaged<nint, void>)api[ReleaseTensorInfoSlot])(info);
        }

        void* data;
        Check(api, ((delegate* unmanaged<nint, void**, nint>)api[GetTensorMutableDataSlot])(value, &data));
        var count = shape.Length == 0 ? 1 : (int)Math.Clamp(shape.Aggregate(1L, (a, d) => a * Math.Max(d, 0)), 0, int.MaxValue);
        var floats = new float[count];
        if (data != null)
        {
            for (var i = 0; i < count; i++)
            {
                floats[i] = type switch
                {
                    Float => ((float*)data)[i],
                    Float16 => (float)((Half*)data)[i],
                    Int32 => ((int*)data)[i],
                    Int64 => ((long*)data)[i],
                    UInt8 or Bool => ((byte*)data)[i],
                    _ => 0,
                };
            }
        }

        return new OrtTensor(name, shape, floats);
    }

    private static string[] Names(nint* api, nint session, bool input)
    {
        nuint count;
        Check(api, ((delegate* unmanaged<nint, nuint*, nint>)api[input ? InputCountSlot : OutputCountSlot])(session, &count));
        nint allocator;
        Check(api, ((delegate* unmanaged<nint*, nint>)api[GetDefaultAllocatorSlot])(&allocator));
        var names = new string[(int)count];
        for (var i = 0; i < names.Length; i++)
        {
            byte* name;
            Check(api, ((delegate* unmanaged<nint, nuint, nint, byte**, nint>)api[input ? InputNameSlot : OutputNameSlot])(session, (nuint)i, allocator, &name));
            names[i] = Marshal.PtrToStringUTF8((nint)name) ?? "";
            Check(api, ((delegate* unmanaged<nint, void*, nint>)api[AllocatorFreeSlot])(allocator, name));
        }

        return names;
    }

    private static int[] Types(nint* api, nint session)
    {
        nuint count;
        Check(api, ((delegate* unmanaged<nint, nuint*, nint>)api[InputCountSlot])(session, &count));
        var types = new int[(int)count];
        for (var i = 0; i < types.Length; i++)
        {
            nint typeInfo;
            Check(api, ((delegate* unmanaged<nint, nuint, nint*, nint>)api[InputTypeInfoSlot])(session, (nuint)i, &typeInfo));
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

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] == name)
                return i;
        }

        return -1;
    }

    // A non-null OrtStatus is a failure: its message, released, as an exception.
    private static void Check(nint* api, nint status)
    {
        if (status == 0)
            return;
        var message = Marshal.PtrToStringUTF8(((delegate* unmanaged<nint, nint>)api[GetErrorMessageSlot])(status)) ?? "ONNX Runtime failed.";
        ((delegate* unmanaged<nint, void>)api[ReleaseStatusSlot])(status);
        throw new InvalidOperationException(message);
    }

    public void Dispose()
    {
        // Released by the runtime that made it (the CUDA pack's for a CUDA session).
        var api = Runtime is { } runtime ? runtime.Api : _api;
        if (_session == 0 || api == null)
            return;
        ((delegate* unmanaged<nint, void>)api[ReleaseSessionSlot])(_session);
        _session = 0;
    }
}
