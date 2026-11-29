using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// The DXIL the build embedded (HandPegApp.csproj CompileShaders: DXC over src\Compositor\**\*.hlsl, one blob per VS*/PS*/CS* entry,
/// HandPegApp.Dxil.&lt;entry&gt;.dxil, plus &lt;entry&gt;.fp32.dxil where the entry uses native 16-bit types, and a DXR library per file with
/// [shader("...")] entries, Lib&lt;file&gt;.dxil). Blobs are read in place from the mapped assembly image (no copy, no private bytes).
/// </summary>
internal static unsafe class DxilLibrary
{
    private const string Prefix = "HandPegApp.Dxil.";

    private static readonly System.Reflection.Assembly Assembly = typeof(DxilLibrary).Assembly;

    /// <summary>True when the build has <paramref name="entry"/> (an HLSL0007-checked literal names it).</summary>
    public static bool Has(string entry) => Assembly.GetManifestResourceInfo(Prefix + entry + ".dxil") is not null;

    /// <summary>
    /// The bytecode of <paramref name="entry"/>: the native 16-bit variant when <paramref name="native16Bit"/> (Dx12Capabilities
    /// .Native16BitShaderOps), else its FP32 variant when the build made one (the entry uses half), else the one blob.
    /// </summary>
    public static ShaderBytecode Get(string entry, bool native16Bit)
    {
        if (!native16Bit && Open(entry + ".fp32.dxil") is { } fp32)
            return fp32;
        return Open(entry + ".dxil") ?? throw new InvalidDataException($"The shader {entry} is not in this build.");
    }

    private static ulong _hash;

    /// <summary>
    /// B7 (Pass 6.0A4): one FNV-1a hash of every embedded blob's name, length and DXIL container digest (the 16 bytes after its DXBC
    /// magic), so the pipeline library is keyed by the shaders it holds: a build that changes no shader keeps its warm library, one that
    /// changes any gets a new file. Cheap (16 bytes a blob, no blob read whole); computed once (idempotent, so no lock).
    /// </summary>
    public static ulong Hash
    {
        get
        {
            if (_hash != 0)
                return _hash;
            var hash = 14695981039346656037UL;
            foreach (var name in Assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                if (Assembly.GetManifestResourceStream(name) is not UnmanagedMemoryStream stream)
                    continue;
                using (stream)
                {
                    foreach (var c in name)
                        hash = (hash ^ c) * 1099511628211UL;
                    var length = stream.Length;
                    hash = (hash ^ (ulong)length) * 1099511628211UL;
                    var bytes = stream.PositionPointer;
                    var container = length >= 20 && bytes[0] == (byte)'D' && bytes[1] == (byte)'X' && bytes[2] == (byte)'B' && bytes[3] == (byte)'C';
                    var (from, count) = container ? (4, 16) : (0, (int)Math.Min(length, 64));
                    for (var i = 0; i < count; i++)
                        hash = (hash ^ bytes[from + i]) * 1099511628211UL;
                }
            }

            return _hash = hash == 0 ? 1 : hash;
        }
    }

    private static ShaderBytecode? Open(string name)
    {
        // Embedded resources of a loaded assembly are UnmanagedMemoryStreams over the mapped image: their pointer stays valid for the process.
        if (Assembly.GetManifestResourceStream(Prefix + name) is not UnmanagedMemoryStream stream)
            return null;
        using (stream)
            return new ShaderBytecode { Code = stream.PositionPointer, Length = (nuint)stream.Length };
    }
}

/// <summary>
/// The standard root signature every D3D12 pass shares (and Bindless.hlsli declares), so any shader runs under it:
/// <code>
///   [0] root CBV b0          PassConstants (the upload ring)
///   [1] 16 root constants b1 DrawIndices: bindless heap indices and small per-dispatch values
///   [2] SRV table t0..t15    for shaders written with registers (the ported Shader Model 5 passes), staged in the frame ring
///   [3] UAV table u0..u7
///   static samplers s0 LinearClamp, s1 PointClamp, s2 LinearBorder, s3 LinearWrap (Common.hlsli's)
/// </code>
/// Directly indexed (ResourceDescriptorHeap) when the device is bindless (Shader Model 6.6, binding tier 3).
/// </summary>
internal static unsafe class Dx12RootSignatures
{
    public const uint PassConstants = 0, DrawIndices = 1, SrvTable = 2, UavTable = 3;
    public const uint DrawIndexCount = 16, SrvTableSize = 16, UavTableSize = 8;

    public static StaticSamplerDesc[] StandardSamplers() =>
    [
        Sampler(D3D12.FilterMinMagMipLinear, D3D12.AddressClamp, 0),
        Sampler(D3D12.FilterMinMagMipPoint, D3D12.AddressClamp, 1),
        Sampler(D3D12.FilterMinMagMipLinear, D3D12.AddressBorder, 2),
        Sampler(D3D12.FilterMinMagMipLinear, D3D12.AddressWrap, 3),
    ];

    private static StaticSamplerDesc Sampler(uint filter, uint address, uint register) => new()
    {
        Filter = filter,
        AddressU = address,
        AddressV = address,
        AddressW = address,
        MaxAnisotropy = 1,
        ComparisonFunc = D3D12.ComparisonNever,
        BorderColor = D3D12.BorderTransparentBlack,
        MaxLod = float.MaxValue,
        ShaderRegister = register,
        ShaderVisibility = D3D12.ShaderVisibilityAll,
    };

    // F15 (Pass 6.0A4): FNV-1a of the serialized root signature, so a root-signature change the DXIL set does not see names a new library.
    private static ulong Fingerprint(byte* bytes, long count)
    {
        var hash = 14695981039346656037UL;
        for (long i = 0; i < count; i++)
            hash = (hash ^ bytes[i]) * 1099511628211UL;
        return hash;
    }

    /// <summary>
    /// Serializes and creates the standard root signature (directly indexed when <paramref name="bindless"/>); <paramref name="fingerprint"/>
    /// is its serialized form's hash (F15: part of the pipeline library's identity).
    /// </summary>
    public static nint CreateStandard(D3D12DeviceRef device, bool bindless, out ulong fingerprint)
    {
        var ranges = stackalloc DescriptorRange1[2];
        ranges[0] = new DescriptorRange1 { RangeType = D3D12.DescriptorRangeSrv, NumDescriptors = SrvTableSize, Flags = D3D12.DescriptorRangeFlagVolatile };
        ranges[1] = new DescriptorRange1 { RangeType = D3D12.DescriptorRangeUav, NumDescriptors = UavTableSize, Flags = D3D12.DescriptorRangeFlagVolatile };
        var parameters = stackalloc RootParameter1[4];
        parameters[PassConstants] = new RootParameter1 { ParameterType = D3D12.RootParameterCbv, ShaderRegister = 0, ShaderVisibility = D3D12.ShaderVisibilityAll };
        parameters[DrawIndices] = new RootParameter1 { ParameterType = D3D12.RootParameter32BitConstants, ShaderRegister = 1, Num32BitValuesOrFlags = DrawIndexCount };
        parameters[SrvTable] = new RootParameter1 { ParameterType = D3D12.RootParameterDescriptorTable, TableRangeCount = 1, TableRanges = &ranges[0] };
        parameters[UavTable] = new RootParameter1 { ParameterType = D3D12.RootParameterDescriptorTable, TableRangeCount = 1, TableRanges = &ranges[1] };
        var samplers = StandardSamplers();
        fixed (StaticSamplerDesc* s = samplers)
        {
            var desc = new VersionedRootSignatureDesc
            {
                Version = D3D12.RootSignatureVersion1_1,
                NumParameters = 4,
                Parameters = parameters,
                NumStaticSamplers = (uint)samplers.Length,
                StaticSamplers = s,
                Flags = bindless ? D3D12.RootSignatureFlagCbvSrvUavHeapDirectlyIndexed | D3D12.RootSignatureFlagSamplerHeapDirectlyIndexed : D3D12.RootSignatureFlagNone,
            };
            nint blob = 0, errors = 0;
            var hr = D3D12.D3D12SerializeVersionedRootSignature(&desc, &blob, &errors);
            try
            {
                if (hr < 0)
                    throw new GpuException(hr, "D3D12SerializeVersionedRootSignature: " + D3D12.BlobText(errors));
                var (pointer, size) = D3D12.BlobBytes(blob);
                fingerprint = Fingerprint((byte*)pointer, (long)size);
                Com.Check(device.CreateRootSignature((void*)pointer, size, out var signature), "CreateRootSignature (standard)");
                D3D12.Name(signature, bindless ? "HandPeg standard root signature (bindless)" : "HandPeg standard root signature");
                return signature;
            }
            finally
            {
                Com.Release(ref errors);
                Com.Release(ref blob);
            }
        }
    }
}

/// <summary>
/// Pipeline states through a disk-backed ID3D12PipelineLibrary (%LOCALAPPDATA%\HandPeg\ShaderCache\D3D12): a start after the first loads
/// every pipeline the worker made before instead of compiling it (zero-stutter start-up, under 400 ms to the first composite). The file
/// is per adapter, driver and build; a library the driver refuses (D3D12_ERROR_DRIVER_VERSION_MISMATCH, ADAPTER_NOT_FOUND) starts empty.
/// Also holds the standard root signature. Thread-safe.
/// </summary>
internal sealed unsafe class Dx12PipelineCache : IDisposable
{
    private readonly Dx12Device _gpu;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, nint> _states = new(StringComparer.Ordinal);

    // Perf sweep (6.0): standard compute pipelines by entry point, read without the lock, so a dispatch neither builds (allocates) and hashes
    // its "entry|standard" key nor waits behind a warm-up or a library save holding _gate. A state, once made, is never replaced.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, nint> _standard = new(StringComparer.Ordinal);
    private readonly string? _file;
    private nint _library;

    // F15: the library a rebuild replaced (kept for its loaded pipelines and blob until Dispose); F14: one writer of the file at a time.
    private nint _stale;
    private readonly Lock _fileGate = new();
    private byte* _blob;
    private bool _dirty;
    private int _hits, _misses;

    private Dx12PipelineCache(Dx12Device gpu, string? file)
    {
        _gpu = gpu;
        _file = file;
        _prefix = Prefix(gpu);
    }

    private readonly string _prefix;

    /// <summary>The standard root signature (<see cref="Dx12RootSignatures"/>).</summary>
    public nint RootSignature { get; private set; }

    public int Hits => Volatile.Read(ref _hits);

    public int Misses => Volatile.Read(ref _misses);

    public string? File => _file;

    /// <summary><paramref name="folder"/> null: the default folder; "": no disk library (pipelines are compiled every start).</summary>
    public static Dx12PipelineCache Create(Dx12Device gpu, string? folder)
    {
        folder ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HandPeg", "ShaderCache", "D3D12");
        var root = Dx12RootSignatures.CreateStandard(gpu.Device, gpu.Capabilities.Bindless, out var rootFingerprint);
        var file = folder.Length == 0 || gpu.Device1Pointer == 0 ? null : Path.Combine(folder, FileName(gpu, rootFingerprint));
        var cache = new Dx12PipelineCache(gpu, file) { RootSignature = root };
        try
        {
            cache.OpenLibrary();
            return cache;
        }
        catch
        {
            cache.Dispose();
            throw;
        }
    }

    // B7 (Pass 6.0A4): vendor-device, driver version, SDK version and the DXIL set's hash: a new driver, SDK or shader set never reads
    // another's file, and a rebuild that changes no shader keeps its PSOs warm. F15: the standard root signature's fingerprint is folded in.
    private static string FileName(Dx12Device gpu, ulong rootFingerprint)
    {
        var shaders = (DxilLibrary.Hash ^ rootFingerprint) * 1099511628211UL;
        return Prefix(gpu) + string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{gpu.DriverVersion:X16}-{AgilitySdk.Version}-{shaders:X16}.d3d12pl");
    }

    private static string Prefix(Dx12Device gpu) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{gpu.VendorId:X4}-{gpu.DeviceId:X4}-");

    private void OpenLibrary()
    {
        if (_file is null)
            return;
        var device1 = new D3D12DeviceRef(_gpu.Device1Pointer);
        try
        {
            if (System.IO.File.Exists(_file))
            {
                var bytes = System.IO.File.ReadAllBytes(_file);
                _blob = (byte*)NativeMemory.Alloc((nuint)Math.Max(bytes.Length, 1));
                bytes.CopyTo(new Span<byte>(_blob, bytes.Length));
                var hr = device1.CreatePipelineLibrary(_blob, (nuint)bytes.Length, out _library);
                GpuNativeBreadcrumbs.Mark("D3D12", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"pipeline library {bytes.Length} bytes 0x{hr:X8}"));
                if (hr >= 0)
                    return;
                NativeMemory.Free(_blob);
                _blob = null;
                _library = 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        // A new (empty) library: D3D12_ERROR_DRIVER_VERSION_MISMATCH, ADAPTER_NOT_FOUND or a damaged file all start here.
        if (device1.CreatePipelineLibrary(null, 0, out _library) < 0)
            _library = 0;
        else
            _dirty = true;
    }

    /// <summary>
    /// A compute pipeline of <paramref name="entry"/> (DxilLibrary) under the standard root signature, from the library when stored, else
    /// compiled and stored. <paramref name="name"/> must name the shader and state uniquely (it keys the library); the state lives as long
    /// as the cache.
    /// </summary>
    public nint Compute(string name, string entry)
    {
        lock (_gate)
        {
            if (_states.TryGetValue(name, out var cached))
                return cached;
        }

        var desc = new ComputePipelineStateDesc { RootSignature = RootSignature, CS = DxilLibrary.Get(entry, _gpu.Capabilities.Native16BitShaderOps) };
        return Compute(name, desc);
    }

    /// <summary>
    /// The compute pipeline of <paramref name="entry"/> under the standard root signature: <see cref="Compute(string, string)"/> with the
    /// library key "entry|standard" (the one <see cref="WarmStatic"/> warms), allocation-free once made (perf sweep 6.0: every dispatch
    /// concatenated that key before).
    /// </summary>
    public nint Standard(string entry)
    {
        if (_standard.TryGetValue(entry, out var cached))
            return cached;
        var state = Compute(entry + "|standard", entry);
        _standard[entry] = state;
        return state;
    }

    /// <summary>A compute pipeline from a full description (its own root signature, or bytecode not from <see cref="DxilLibrary"/>).</summary>
    public nint Compute(string name, in ComputePipelineStateDesc desc)
    {
        lock (_gate)
        {
            if (_states.TryGetValue(name, out var cached))
                return cached;
            nint state = 0;
            var hr = Com.SFalse;
            if (_library != 0)
            {
                var id = Iid.D3D12PipelineState;
                fixed (char* n = name)
                fixed (ComputePipelineStateDesc* d = &desc)
                    hr = ((delegate* unmanaged<nint, char*, ComputePipelineStateDesc*, Guid*, nint*, int>)Com.Table(_library)[ID3D12PipelineLibrarySlot.LoadComputePipeline])(_library, n, d, &id, &state);
            }

            if (hr >= 0 && state != 0)
            {
                _hits++;
            }
            else
            {
                Com.Check(_gpu.Device.CreateComputePipelineState(desc, out state), "CreateComputePipelineState " + name);
                Store(name, state);
            }

            _states[name] = state;
            return state;
        }
    }

    /// <summary>A graphics pipeline from a full description, from the library when stored, else compiled and stored.</summary>
    public nint Graphics(string name, in GraphicsPipelineStateDesc desc)
    {
        lock (_gate)
        {
            if (_states.TryGetValue(name, out var cached))
                return cached;
            nint state = 0;
            var hr = Com.SFalse;
            if (_library != 0)
            {
                var id = Iid.D3D12PipelineState;
                fixed (char* n = name)
                fixed (GraphicsPipelineStateDesc* d = &desc)
                    hr = ((delegate* unmanaged<nint, char*, GraphicsPipelineStateDesc*, Guid*, nint*, int>)Com.Table(_library)[ID3D12PipelineLibrarySlot.LoadGraphicsPipeline])(_library, n, d, &id, &state);
            }

            if (hr >= 0 && state != 0)
            {
                _hits++;
            }
            else
            {
                Com.Check(_gpu.Device.CreateGraphicsPipelineState(desc, out state), "CreateGraphicsPipelineState " + name);
                Store(name, state);
            }

            _states[name] = state;
            return state;
        }
    }

    /// <summary>
    /// F14 (Pass 6.0A4): makes <paramref name="entry"/>'s compute pipeline as <see cref="Compute(string, string)"/> would, off the render
    /// thread: the library load and store run under the lock, the compile does not (a render-thread lookup never waits for it). False when
    /// it was made already.
    /// </summary>
    public bool Warm(string name, string entry)
    {
        var desc = new ComputePipelineStateDesc { RootSignature = RootSignature, CS = DxilLibrary.Get(entry, _gpu.Capabilities.Native16BitShaderOps) };
        nint state = 0;
        lock (_gate)
        {
            if (_states.ContainsKey(name))
                return false;
            if (_library != 0)
            {
                var id = Iid.D3D12PipelineState;
                int hr;
                fixed (char* n = name)
                    hr = ((delegate* unmanaged<nint, char*, ComputePipelineStateDesc*, Guid*, nint*, int>)Com.Table(_library)[ID3D12PipelineLibrarySlot.LoadComputePipeline])(_library, n, &desc, &id, &state);
                if (hr >= 0 && state != 0)
                {
                    _hits++;
                    _states[name] = state;
                    return true;
                }

                state = 0;
            }
        }

        Com.Check(_gpu.Device.CreateComputePipelineState(desc, out state), "CreateComputePipelineState " + name);
        lock (_gate)
        {
            if (_states.ContainsKey(name))
            {
                Com.Release(ref state);
                return false;
            }

            Store(name, state);
            _states[name] = state;
            return true;
        }
    }

    /// <summary>F14 (Pass 6.0A4): the compute passes nearly every session runs (tile compositing, the look, SPD, blur, sharpen, feather).</summary>
    internal static readonly string[] StaticCompute =
    [
        "CSTileClassify", "CSTileOver", "CSLook", "CSSpdDownsample", "CSBlurTile", "CSBlurLineX", "CSBlurLineY", "CSSharpenTile",
        "CSCornerFeatherTile", "CSCornerFeatherCopy",
    ];

    /// <summary>
    /// F14 (Pass 6.0A4): after Frame 1, compiles <see cref="StaticCompute"/> on a below-normal background thread, named as the passes name
    /// them (their first use is a lookup), then saves the library. The worker joins it before the device goes; a failure is only logged.
    /// </summary>
    public static Thread WarmStatic(Dx12Device gpu)
    {
        var thread = new Thread(() =>
        {
            try
            {
                foreach (var entry in StaticCompute)
                {
                    if (DxilLibrary.Has(entry))
                        gpu.Pipelines.Warm(entry + "|standard", entry);
                }

                gpu.Pipelines.Save();
            }
            catch (Exception ex) when (ex is GpuException or InvalidDataException or ObjectDisposedException)
            {
                AppLog.Write("Compositor worker: the pipeline warm-up stopped", ex);
            }
        }) { Name = "PSO warm-up", IsBackground = true, Priority = ThreadPriority.BelowNormal };
        thread.Start();
        return thread;
    }

    private void Store(string name, nint state)
    {
        _misses++;
        D3D12.Name(state, name);
        if (_library == 0)
            return;
        var hr = StoreIn(_library, name, state);
        if (hr < 0 && _stale == 0 && new D3D12DeviceRef(_gpu.Device1Pointer).CreatePipelineLibrary(null, 0, out var fresh) >= 0)
        {
            // F15 (Pass 6.0A4): the library holds this name for another description (a root signature or fixed-function state its file name
            // did not see), so it can never take the new pipeline: a fresh library takes every pipeline made so far and Save replaces the
            // file. The old one stays alive (its loaded pipelines and blob) until Dispose; at most once per cache.
            _stale = _library;
            _library = fresh;
            foreach (var (other, made) in _states)
                _ = StoreIn(fresh, other, made);
            hr = StoreIn(fresh, name, state);
            _dirty = true;
        }

        _dirty |= hr >= 0;
    }

    private static int StoreIn(nint library, string name, nint state)
    {
        fixed (char* n = name)
            return ((delegate* unmanaged<nint, char*, nint, int>)Com.Table(library)[ID3D12PipelineLibrarySlot.StorePipeline])(library, n, state);
    }

    /// <summary>
    /// Writes the library to disk when it gained pipelines (call when idle: after the first frames, on trim, at exit). The old files of this
    /// adapter go, so the folder holds one per adapter. False when nothing was written.
    /// </summary>
    public bool Save()
    {
        byte[] bytes;
        lock (_gate)
        {
            if (!_dirty || _library == 0 || _file is null)
                return false;
            var size = ((delegate* unmanaged<nint, nuint>)Com.Table(_library)[ID3D12PipelineLibrarySlot.GetSerializedSize])(_library);
            if (size == 0 || size > int.MaxValue)
                return false;
            bytes = new byte[(int)size];
            int hr;
            fixed (byte* b = bytes)
                hr = ((delegate* unmanaged<nint, void*, nuint, int>)Com.Table(_library)[ID3D12PipelineLibrarySlot.Serialize])(_library, b, size);
            if (hr < 0)
                return false;
            _dirty = false;
        }

        // F14 (Pass 6.0A4): the file is written outside the pipeline lock (a warm-up or idle-trim save never holds a render-thread lookup);
        // a failed write leaves the library dirty for the next save.
        lock (_fileGate)
        {
            try
            {
                var folder = Path.GetDirectoryName(_file)!;
                Directory.CreateDirectory(folder);
                var temporary = _file + ".tmp";
                System.IO.File.WriteAllBytes(temporary, bytes);
                System.IO.File.Move(temporary, _file, overwrite: true);
                foreach (var old in Directory.EnumerateFiles(folder, _prefix + "*.d3d12pl"))
                {
                    if (!string.Equals(old, _file, StringComparison.OrdinalIgnoreCase))
                        System.IO.File.Delete(old);
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lock (_gate)
                    _dirty = true;
                return false;
            }
        }
    }

    public void Dispose()
    {
        Save();
        lock (_gate)
        {
            foreach (var key in _states.Keys.ToList())
            {
                var state = _states[key];
                Com.Release(ref state);
            }

            _states.Clear();
            _standard.Clear(); // the same states, released above
        }

        var root = RootSignature;
        Com.Release(ref root);
        RootSignature = 0;
        Com.Release(ref _library);
        Com.Release(ref _stale);
        if (_blob != null)
        {
            NativeMemory.Free(_blob);
            _blob = null;
        }
    }
}
