using System.Reflection;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Dx12;

// ----- The Direct3D 12 device of the compositor worker (Pass 6.0A foundation) -----
//
// One device per worker: ID3D12Device (+ Device1 for the pipeline library and residency, Device5 for DXR, Device10 for enhanced-barrier
// resource creation), its queues (Graphics HIGH, async Compute HIGH, BackgroundCompute NORMAL, Copy NORMAL, VideoDecode NORMAL: background
// AI and pre-bake never take a preview frame's GPU time), the bindless descriptor heap, the upload ring (GPU_UPLOAD with ReBAR, else
// UPLOAD), the placed-resource scratch heap and the disk pipeline library. No D3D11 anywhere: WARP is D3D12 WARP (user decision, Pass 6.0A).
// Made only in the compositor worker (EnsureAllowedHere), which the editor starts after its Frame 1 (Law 1); the editor never loads d3d12.dll.

/// <summary>How a <see cref="Dx12Device"/> is made.</summary>
internal sealed record Dx12DeviceOptions
{
    /// <summary>DXGI adapter index (GpuAdapters numbering); -1 with <see cref="Luid"/> 0: Windows' high-performance GPU.</summary>
    public int AdapterIndex { get; init; } = -1;

    /// <summary>Adapter LUID (wins over <see cref="AdapterIndex"/> when non-zero): the worker's adapter as the client named it.</summary>
    public long Luid { get; init; }

    /// <summary>Fall back to D3D12 WARP when no hardware device can be made.</summary>
    public bool AllowWarp { get; init; } = true;

    /// <summary>D3D12 WARP only (tests, HANDPEG_D3D12_WARP=1).</summary>
    public bool ForceWarp { get; init; }

    /// <summary>The disk pipeline library's folder; null %LOCALAPPDATA%\HandPeg\ShaderCache\D3D12, "" no disk cache (tests).</summary>
    public string? PipelineCacheFolder { get; init; }

    /// <summary>The D3D12 debug layer (HANDPEG_D3D12_DEBUG=1; needs D3D12\d3d12SDKLayers.dll, shipped in Debug builds only).</summary>
    public bool DebugLayer { get; init; }

    /// <summary>The descriptor heap's size (<see cref="Dx12Bindless.HeapSize"/>), the upload ring's and the scratch heap's first size.</summary>
    public long UploadRingBytes { get; init; } = 8L << 20;

    public long TransientHeapBytes { get; init; } = 64L << 20;
}

/// <summary>Which process may make a D3D12 device: the compositor worker, never the editor (Law 1/2); test hosts and tools may.</summary>
internal static class GpuProcess
{
    /// <summary>This process is HandPeg.exe --compositor-worker.</summary>
    public static readonly bool IsWorker = Environment.GetCommandLineArgs().Any(a => a.Equals(CompositorWorker.Argument, StringComparison.OrdinalIgnoreCase));

    /// <summary>This process is the HandPeg editor (the HandPeg assembly started without --compositor-worker).</summary>
    public static readonly bool IsEditor = !IsWorker && string.Equals(Assembly.GetEntryAssembly()?.GetName().Name, "HandPeg", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The compositor worker's Direct3D 12 device, its queues and its shared GPU state.</summary>
internal sealed unsafe class Dx12Device : IDisposable
{
    private nint _device, _device1, _device5, _device10;
    private Dx12Queue? _compute, _backgroundCompute, _videoDecode, _videoDecode2, _videoDecode3, _videoEncode;
    private readonly Lock _queueGate = new();
    private readonly Lock _vcnGate = new();

    /// <summary>The device (ID3D12Device).</summary>
    public D3D12DeviceRef Device => new(_device);

    public nint DevicePointer => _device;

    /// <summary>ID3D12Device1 (pipeline library, SetResidencyPriority); 0 on runtimes without it.</summary>
    public nint Device1Pointer => _device1;

    /// <summary>ID3D12Device5 (raytracing state objects and acceleration structures, the DXR lane); 0 without it.</summary>
    public nint Device5Pointer => _device5;

    /// <summary>ID3D12Device10 (CreateCommittedResource3 / CreatePlacedResource2 with enhanced-barrier layouts); 0 without it.</summary>
    public nint Device10Pointer => _device10;

    public long AdapterLuid { get; private set; }

    /// <summary>Adapter index in DXGI order (GPU roles, FFmpeg -hwaccel_device); -1 for WARP.</summary>
    public int AdapterIndex { get; private set; } = -1;

    public string AdapterName { get; private set; } = "";

    public uint VendorId { get; private set; }

    public uint DeviceId { get; private set; }

    /// <summary>The adapter's user-mode driver version (DXGI); keys the disk pipeline library.</summary>
    public long DriverVersion { get; private set; }

    public bool IsWarp { get; private set; }

    public long DedicatedVideoMemory { get; private set; }

    public long SharedSystemMemory { get; private set; }

    /// <summary>What the device supports, probed once at creation (the 3-tier raytracing ladder among it).</summary>
    public Dx12Capabilities Capabilities { get; private set; } = Dx12Capabilities.None;

    /// <summary>Where the device's D3D12 runtime came from (the program's Agility SDK, or Windows).</summary>
    public AgilitySdkMode Sdk { get; private set; }

    /// <summary>The direct queue the preview and exports draw on (HIGH priority where the driver allows it).</summary>
    public Dx12Queue Graphics { get; private set; } = null!;

    /// <summary>The copy queue (uploads, readbacks, filmstrip atlases), NORMAL priority.</summary>
    public Dx12Queue Copy { get; private set; } = null!;

    /// <summary>The async compute queue of the preview frame (blurs, SPD mips, optical flow, wave-intrinsic scopes), HIGH priority.</summary>
    public Dx12Queue Compute => _compute ?? MakeQueue(ref _compute, D3D12.CommandListCompute, high: true, "Compute");

    /// <summary>Background compute (AI bridge tensor packing, pre-bake, Priority 3 work), NORMAL priority: never ahead of a preview frame.</summary>
    public Dx12Queue BackgroundCompute => _backgroundCompute ?? MakeQueue(ref _backgroundCompute, D3D12.CommandListCompute, high: false, "BackgroundCompute");

    /// <summary>The compute queue's last signaled fence value, 0 while it was never made (F5, Pass 6.0A4: reading it never makes the queue).</summary>
    public ulong ComputeSignaled => Volatile.Read(ref _compute)?.Fence.LastSignaled ?? 0;

    /// <summary>The background compute queue's last signaled fence value, 0 while it was never made (never makes the queue).</summary>
    public ulong BackgroundComputeSignaled => Volatile.Read(ref _backgroundCompute)?.Fence.LastSignaled ?? 0;

    /// <summary>True once the compute queue passed <paramref name="value"/> (0, or a queue never made or already gone, is passed).</summary>
    public bool ComputeReached(ulong value) => value == 0 || Volatile.Read(ref _compute) is not { } queue || queue.Fence.Completed >= value;

    /// <summary>True once the background compute queue passed <paramref name="value"/> (never makes the queue).</summary>
    public bool BackgroundComputeReached(ulong value) => value == 0 || Volatile.Read(ref _backgroundCompute) is not { } queue || queue.Fence.Completed >= value;

    /// <summary>The video decode queue (native D3D12 Video decode lane); null when the device has no ID3D12VideoDevice.</summary>
    public Dx12Queue? VideoDecode
    {
        get
        {
            if (_videoDecode is not null || !Capabilities.VideoDecode)
                return _videoDecode;
            return MakeQueue(ref _videoDecode, D3D12.CommandListVideoDecode, high: false, "VideoDecode");
        }
    }

    /// <summary>B3 (Pass 6.0A5): the second video decode queue, so two lanes decode at once on cards with two decode engines (made on first use).</summary>
    public Dx12Queue? VideoDecode2
    {
        get
        {
            if (_videoDecode2 is not null || !Capabilities.VideoDecode)
                return _videoDecode2;
            return MakeQueue(ref _videoDecode2, D3D12.CommandListVideoDecode, high: false, "VideoDecode2");
        }
    }

    /// <summary>The third video decode queue for 3x+ NVDEC workstation / datacenter adapters (made on first use).</summary>
    public Dx12Queue? VideoDecode3
    {
        get
        {
            if (_videoDecode3 is not null || !Capabilities.VideoDecode)
                return _videoDecode3;
            return MakeQueue(ref _videoDecode3, D3D12.CommandListVideoDecode, high: false, "VideoDecode3");
        }
    }

    /// <summary>The video encode queue (D3D12 Video motion estimation); device-owned so WaitIdle and Dispose track it and VCN can serialize it.</summary>
    public Dx12Queue? VideoEncode
    {
        get
        {
            if (_videoEncode is not null || !Capabilities.VideoDecode)
                return _videoEncode;
            return MakeQueue(ref _videoEncode, D3D12Motion.CommandListVideoEncode, high: false, "VideoEncode");
        }
    }

    /// <summary>The primary VideoDecode queue's last signaled fence value, 0 while never made (never makes the queue).</summary>
    public ulong VideoDecodeSignaled => Volatile.Read(ref _videoDecode)?.Fence.LastSignaled ?? 0;

    /// <summary>True once the primary VideoDecode queue passed <paramref name="value"/> (never makes the queue).</summary>
    public bool VideoDecodeReached(ulong value) => value == 0 || Volatile.Read(ref _videoDecode) is not { } queue || queue.Fence.Completed >= value;

    /// <summary>The VideoEncode queue's last signaled fence value, 0 while never made (never makes the queue).</summary>
    public ulong VideoEncodeSignaled => Volatile.Read(ref _videoEncode)?.Fence.LastSignaled ?? 0;

    /// <summary>True once the VideoEncode queue passed <paramref name="value"/> (never makes the queue).</summary>
    public bool VideoEncodeReached(ulong value) => value == 0 || Volatile.Read(ref _videoEncode) is not { } queue || queue.Fence.Completed >= value;

    private int _decodeTurn, _decodeLanesOverride;

    /// <summary>
    /// Pass 6.0B2 (F17): the editor's Decode Lanes Override (MultiGpuControl.DecodeLanesOverride: 0 Auto, 1-3), set by the worker as it
    /// starts; anything else reads as Auto.
    /// </summary>
    public int DecodeLanesOverride
    {
        get => Volatile.Read(ref _decodeLanesOverride);
        set => Volatile.Write(ref _decodeLanesOverride, value is >= 1 and <= VideoDecodePolicy.MaxDecodeQueues ? value : 0);
    }

    /// <summary>
    /// The VideoDecode queues <see cref="NextVideoDecode"/> spreads decoders across (published as MultiGpuControl.DecodeLanesActive):
    /// MultiGpuPolicy.DecodeQueues, so the override replaces VideoDecodePolicy.EffectiveDecodeQueues' table while the sticky step-down and
    /// AMD VCN's single serialized queue always win.
    /// </summary>
    public int DecodeLanes => MultiGpuPolicy.DecodeQueues(DecodeLanesOverride, VendorId, DeviceId, AdapterLuid);

    /// <summary>
    /// The queue the next native decoder records for: selected by <see cref="DecodeLanes"/> (the Decode Lanes Override, else
    /// <see cref="VideoDecodePolicy.EffectiveDecodeQueues"/>) across <see cref="VideoDecode"/>, <see cref="VideoDecode2"/> and
    /// <see cref="VideoDecode3"/>, or on AMD (and after sticky step-down) always <see cref="VideoDecode"/> (VideoDecodePolicy: one decode
    /// queue, its in-flight submissions capped; the 0x119 fix).
    /// </summary>
    public Dx12Queue? NextVideoDecode()
    {
        var lanes = DecodeLanes;
        return VideoDecodePolicy.SingleDecodeQueue(VendorId) ? VideoDecode
            : lanes <= 1 ? VideoDecode
            : ((uint)Interlocked.Increment(ref _decodeTurn) % (uint)lanes) switch
            {
                0 => VideoDecode,
                1 => VideoDecode2 ?? VideoDecode,
                _ => VideoDecode3 ?? VideoDecode,
            };
    }

    /// <summary>
    /// Latches the sticky runtime step-down to 1 decode queue (MaxInFlight = 1, serialized VideoEncode) after a fence timeout or
    /// DeviceRemoved, and clamps any live VideoDecode queues on this device immediately.
    /// </summary>
    internal void StepDownDecodeLanes(string reason)
    {
        VideoDecodePolicy.StepDown(AdapterLuid, reason);
        foreach (var queue in new[] { Volatile.Read(ref _videoDecode), Volatile.Read(ref _videoDecode2), Volatile.Read(ref _videoDecode3) })
        {
            if (queue is not null)
                queue.MaxInFlight = 1;
        }
    }

    /// <summary>The bindless CBV/SRV/UAV heap (shader-visible, <see cref="Dx12Bindless"/> layout) and the CPU-only RTV heap.</summary>
    public Dx12DescriptorHeaps Descriptors { get; private set; } = null!;

    /// <summary>Per-frame constants, LUTs, curves, captions and masks: GPU_UPLOAD (ReBAR) or UPLOAD.</summary>
    public Dx12UploadRing Upload { get; private set; } = null!;

    /// <summary>Pass 6.0B3: pooled GPU_UPLOAD (else UPLOAD) staging for copy-queue uploads (streamed packs; <see cref="Dx12StagingPool"/>).</summary>
    public Dx12StagingPool Staging { get; private set; } = null!;

    // ----- GPU_UPLOAD (Resizable BAR / Smart Access Memory) budget, Pass 6.0B3 -----

    /// <summary>GPU_UPLOAD bytes a card that is not big (4 GB or less) keeps at most, and a big card's ceiling (also VRAM / 32).</summary>
    public const long SmallCardGpuUpload = 64L << 20, BigCardGpuUpload = 256L << 20;

    /// <summary>VRAM a GPU_UPLOAD reservation leaves free in the DXGI budget (the frame cache and the decoders need it more).</summary>
    public const long GpuUploadFloor = 512L << 20;

    // _pendingSinceSample: GPU_UPLOAD bytes reserved (net of returns) since the frame cache last sampled _localFree; zeroed with each sample.
    private long _gpuUploadInUse, _localFree = long.MaxValue, _pendingSinceSample;

    /// <summary>
    /// The most this device keeps in GPU_UPLOAD memory, every user together (the upload ring, <see cref="Staging"/>, video bitstreams, frame
    /// uploads): each such byte is pinned VRAM. 0 (UPLOAD only) without the heap, on unified memory (UPLOAD is zero-copy there already) or WARP.
    /// </summary>
    public long GpuUploadBudget { get; private set; }

    /// <summary>GPU_UPLOAD bytes held now.</summary>
    public long GpuUploadInUse => Volatile.Read(ref _gpuUploadInUse);

    /// <summary>VRAM left in the DXGI budget as the frame cache last polled it (long.MaxValue before a poll).</summary>
    internal long LocalFreeBytes
    {
        get => Volatile.Read(ref _localFree);
        set
        {
            // A fresh DXGI sample already counts the reservations made before it: the pending delta starts again from 0.
            Volatile.Write(ref _localFree, value);
            Interlocked.Exchange(ref _pendingSinceSample, 0);
        }
    }

    /// <summary>GPU_UPLOAD bytes allowed: 0 without the heap, on unified memory or WARP; 64 MB (at most VRAM / 16) on a card that is not big; min(256 MB, VRAM / 32) on a big one. Pure; goldens.</summary>
    internal static long GpuUploadBudgetFor(bool heap, bool unified, bool warp, long dedicated) =>
        !heap || unified || warp || dedicated <= 0 ? 0
        : MemoryTier.IsBigCard(warp, unified, dedicated) ? Math.Min(BigCardGpuUpload, dedicated / 32)
        : Math.Min(SmallCardGpuUpload, dedicated / 16);

    /// <summary>Reserves <paramref name="bytes"/> of <see cref="GpuUploadBudget"/>; false (UPLOAD instead) past it or the DXGI budget's floor.</summary>
    public bool TryReserveGpuUpload(long bytes)
    {
        if (bytes <= 0)
            return false;

        // Review F3: debit the pending delta first (atomically), so concurrent reservations between DXGI polls see each other's bytes
        // against the floor; a refused one credits its bytes back.
        var pending = Interlocked.Add(ref _pendingSinceSample, bytes);
        if (LocalFreeBytes - Math.Max(pending, 0) < GpuUploadFloor)
        {
            Interlocked.Add(ref _pendingSinceSample, -bytes);
            return false;
        }

        while (true)
        {
            var used = Volatile.Read(ref _gpuUploadInUse);
            if (used + bytes > GpuUploadBudget)
            {
                Interlocked.Add(ref _pendingSinceSample, -bytes);
                return false;
            }

            if (Interlocked.CompareExchange(ref _gpuUploadInUse, used + bytes, used) == used)
                return true;
        }
    }

    /// <summary>Gives back a <see cref="TryReserveGpuUpload"/> reservation.</summary>
    public void ReturnGpuUpload(long bytes)
    {
        if (bytes <= 0)
            return;
        Interlocked.Add(ref _gpuUploadInUse, -bytes);
        Interlocked.Add(ref _pendingSinceSample, -bytes);
    }

    /// <summary>
    /// A mappable upload buffer of <paramref name="bytes"/>: GPU_UPLOAD (in COMMON; the CPU writes VRAM directly) when
    /// <paramref name="preferGpuUpload"/> and the budget takes it, else UPLOAD (in GENERIC_READ), silently, as on a small-BAR host.
    /// <see cref="ReleaseUploadBuffer"/> frees it and returns its budget.
    /// </summary>
    public nint CreateUploadBuffer(ulong bytes, string name, out bool gpuUpload, bool preferGpuUpload = true)
    {
        var desc = D3D12.Buffer(bytes);
        nint buffer = 0;
        var charge = GpuUploadCharge(bytes);
        gpuUpload = preferGpuUpload && TryReserveGpuUpload(charge);
        if (gpuUpload && Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeGpuUpload), D3D12.HeapFlagNone, desc, D3D12.StateCommon, null, out buffer) < 0)
        {
            ReturnGpuUpload(charge);
            (gpuUpload, buffer) = (false, 0);
        }

        if (!gpuUpload)
            Com.Check(Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeUpload), D3D12.HeapFlagNone, desc, D3D12.StateGenericRead, null, out buffer), "CreateCommittedResource (" + name + ")");
        D3D12.Name(buffer, name + (gpuUpload ? " (GPU_UPLOAD)" : " (UPLOAD)"));
        return buffer;
    }

    /// <summary>Frees a <see cref="CreateUploadBuffer"/> buffer (mapped or not) and returns its GPU_UPLOAD budget.</summary>
    public void ReleaseUploadBuffer(ref nint buffer, ulong bytes, bool gpuUpload)
    {
        if (buffer == 0)
            return;
        Com.Release(ref buffer);
        if (gpuUpload)
            ReturnGpuUpload(GpuUploadCharge(bytes));
    }

    /// <summary>
    /// Review F11: what a committed GPU_UPLOAD buffer of <paramref name="bytes"/> takes of the budget: its size rounded up to the 64 KB
    /// placement alignment D3D12 commits buffers in (the VRAM actually pinned), charged and returned alike. Pure; goldens.
    /// </summary>
    internal static long GpuUploadCharge(ulong bytes) =>
        bytes > (ulong)long.MaxValue - 65535 ? long.MaxValue : (long)((bytes + 65535) & ~65535UL);

    /// <summary>The placed-resource scratch heap for a frame's intermediates (aliased between passes).</summary>
    public Dx12TransientHeap Transient { get; private set; } = null!;

    /// <summary>The disk ID3D12PipelineLibrary, the embedded DXIL and the standard root signature.</summary>
    public Dx12PipelineCache Pipelines { get; private set; } = null!;

    /// <summary>
    /// Count of committed textures made on this device (any thread): published as ControlBlock.TexturesMade, to
    /// prove the 3D view's enter and exit make none after its first frame.
    /// </summary>
    public int TexturesMade => Volatile.Read(ref _texturesMade);

    private int _texturesMade;

    internal void CountTexture() => Interlocked.Increment(ref _texturesMade);

    private Dx12Device()
    {
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> in the editor process: a D3D12 device (d3d12.dll, D3D12Core, the driver's user-mode
    /// half) costs tens of MB of commit and tens of ms, so it is made only in the out-of-process compositor worker, after Frame 1.
    /// </summary>
    public static void EnsureAllowedHere()
    {
        if (GpuProcess.IsEditor)
            throw new InvalidOperationException("Direct3D 12 devices are made only in the compositor worker (HandPeg.exe --compositor-worker), never in the editor (Laws 1 and 2).");
    }

    /// <summary>Makes the device on the adapter <paramref name="options"/> names (Section 8: Auto is the compositor's GPU, never a second one).</summary>
    public static Dx12Device Create(Dx12DeviceOptions options)
    {
        EnsureAllowedHere();
        D3D12Layout.Verify();
        var gpu = new Dx12Device();
        try
        {
            gpu.CreateOn(options);
            gpu.Capabilities = Dx12Capabilities.Probe(gpu);
            gpu.GpuUploadBudget = GpuUploadBudgetFor(gpu.Capabilities.GpuUploadHeap, gpu.Capabilities.UnifiedMemory, gpu.Capabilities.IsWarp, gpu.DedicatedVideoMemory);
            gpu.Graphics = Dx12Queue.Create(gpu, D3D12.CommandListDirect, high: gpu.Capabilities.HighPriorityGraphics, "Graphics");
            gpu.Copy = Dx12Queue.Create(gpu, D3D12.CommandListCopy, high: false, "Copy");
            gpu.Descriptors = Dx12DescriptorHeaps.Create(gpu);
            gpu.Upload = Dx12UploadRing.Create(gpu, (ulong)Math.Max(options.UploadRingBytes, 1L << 20));
            gpu.Staging = new Dx12StagingPool(gpu);
            gpu.Transient = new Dx12TransientHeap(gpu, (ulong)Math.Max(options.TransientHeapBytes, 4L << 20));
            gpu.Pipelines = Dx12PipelineCache.Create(gpu, options.PipelineCacheFolder);
            GpuNativeBreadcrumbs.Mark("D3D12", string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"device {gpu.AdapterName} (0x{gpu.VendorId:X4}:0x{gpu.DeviceId:X4}) {gpu.Sdk} SDK {gpu.Capabilities.SdkVersion} {gpu.Capabilities}"));
            return gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    private void CreateOn(Dx12DeviceOptions options)
    {
        var (mode, factory) = AgilitySdk.Resolve();
        Sdk = mode;
        GpuNativeBreadcrumbs.EnableDred(factory);
        if (options.DebugLayer || Environment.GetEnvironmentVariable("HANDPEG_D3D12_DEBUG") == "1")
            EnableDebugLayer(factory);

        var dxgi = Dxgi12.CreateFactory();
        if (dxgi == 0)
            throw new GpuException(Com.Unsupported, "CreateDXGIFactory2");
        nint adapter = 0;
        try
        {
            var forceWarp = options.ForceWarp || Environment.GetEnvironmentVariable("HANDPEG_D3D12_WARP") == "1";
            if (!forceWarp)
            {
                if (options.Luid != 0)
                    adapter = Dxgi12.AdapterByLuid(dxgi, options.Luid);
                else if (options.AdapterIndex >= 0)
                    adapter = Dxgi12.AdapterAt(dxgi, (uint)options.AdapterIndex);

                // Auto (no LUID, no index) is Windows' high-performance GPU, the compositor's own; a named adapter that is gone is not
                // replaced by another card (Section 8: never a secondary GPU on its own), only by WARP below.
                if (adapter == 0 && options.Luid == 0 && options.AdapterIndex < 0)
                    adapter = Dxgi12.HighPerformance(dxgi) is var preferred and not 0 ? preferred : Dxgi12.AdapterAt(dxgi, 0);
                if (adapter != 0 && (Dxgi12.Describe(adapter).Flags & DxgiAdapterDesc1.FlagSoftware) != 0 && !options.AllowWarp)
                    Com.Release(ref adapter);
            }

            var hr = adapter != 0 ? CreateDevice(factory, adapter, out _device) : Com.Unsupported;
            if (hr < 0)
            {
                if (!options.AllowWarp && !forceWarp)
                    Com.Check(hr, "D3D12CreateDevice");
                Com.Release(ref adapter);
                adapter = Dxgi12.Warp(dxgi);
                hr = adapter != 0 ? CreateDevice(factory, adapter, out _device) : Com.Unsupported;
                Com.Check(hr, "D3D12CreateDevice (WARP)");
            }

            var desc = Dxgi12.Describe(adapter);
            AdapterLuid = desc.Luid;
            AdapterName = desc.Name;
            VendorId = desc.VendorId;
            DeviceId = desc.DeviceId;
            IsWarp = (desc.Flags & DxgiAdapterDesc1.FlagSoftware) != 0;
            DedicatedVideoMemory = IsWarp ? 0 : (long)desc.DedicatedVideoMemory;
            SharedSystemMemory = IsWarp ? 0 : (long)desc.SharedSystemMemory;
            DriverVersion = Dxgi12.DriverVersion(adapter);
            AdapterIndex = IsWarp ? -1 : Dxgi12.IndexOf(dxgi, desc.Luid);
            GpuNativeBreadcrumbs.Adapter = desc.Luid;

            _device1 = Com.Query(_device, Iid.D3D12Device1);
            _device5 = Com.Query(_device, Iid.D3D12Device5);
            _device10 = Com.Query(_device, Iid.D3D12Device10);
            D3D12.Name(_device, "HandPeg compositor");
        }
        finally
        {
            Com.Release(ref adapter);
            Com.Release(ref dxgi);
        }
    }

    // D3D12CreateDevice, or the Agility SDK device factory's CreateDevice when the program runs it that way (AgilitySdk.Resolve).
    private static int CreateDevice(nint factory, nint adapter, out nint device)
    {
        nint made = 0;
        var id = Iid.D3D12Device;
        var crumb = GpuNativeBreadcrumbs.Enter("D3D12CreateDevice", factory != 0 ? "factory" : "global");
        var hr = factory != 0
            ? ((delegate* unmanaged<nint, nint, uint, Guid*, nint*, int>)Com.Table(factory)[ID3D12DeviceFactorySlot.CreateDevice])(factory, adapter, D3D12.FeatureLevel11_0, &id, &made)
            : D3D12.D3D12CreateDevice(adapter, D3D12.FeatureLevel11_0, &id, &made);
        crumb.Leave(hr);
        device = hr < 0 ? 0 : made;
        return hr;
    }

    // ID3D12Debug::EnableDebugLayer before the device is made (through the factory's configuration when there is one).
    private static void EnableDebugLayer(nint factory)
    {
        nint debug = 0;
        var id = Iid.D3D12Debug;
        var classId = Clsid.D3D12Debug;
        var hr = factory != 0
            ? ((delegate* unmanaged<nint, Guid*, Guid*, nint*, int>)Com.Table(factory)[ID3D12DeviceFactorySlot.GetConfigurationInterface])(factory, &classId, &id, &debug)
            : D3D12.D3D12GetDebugInterface(&id, &debug);
        if (hr < 0 || debug == 0)
            return;
        ((delegate* unmanaged<nint, void>)Com.Table(debug)[ID3D12DebugSlot.EnableDebugLayer])(debug);
        Com.Release(ref debug);
    }

    private Dx12Queue MakeQueue(ref Dx12Queue? field, uint type, bool high, string name)
    {
        lock (_queueGate)
        {
            if (field is not null)
                return field;
            var priority = high && (type == D3D12.CommandListCompute ? Capabilities.HighPriorityCompute : Capabilities.HighPriorityGraphics);
            var sharedVcnGate = name == "VideoDecode" || type == D3D12Motion.CommandListVideoEncode ? _vcnGate : null;
            var made = Dx12Queue.Create(this, type, priority, name, sharedVcnGate);
            if (type == D3D12.CommandListVideoDecode)
            {
                made.MaxInFlight = VideoDecodePolicy.DecodesInFlight(VendorId);
                var effective = VideoDecodePolicy.EffectiveDecodesInFlight(VendorId, DeviceId, AdapterLuid);
                if (effective > 0 && (made.MaxInFlight == 0 || effective < made.MaxInFlight))
                    made.MaxInFlight = effective;
            }

            Volatile.Write(ref field, made);
            return made;
        }
    }

    /// <summary>The device-removed reason (S_OK while alive).</summary>
    public int RemovedReason => _device == 0 ? Com.DeviceRemoved : Device.GetDeviceRemovedReason();

    /// <summary>
    /// Throws <see cref="GpuException"/> (device lost) when the device has been removed, after DRED's report is captured into the
    /// breadcrumbs (or, with none, its file next to HandPeg.log) and, when given, <paramref name="memory"/>'s Dred fields while the device
    /// still holds it. The message carries the report's summary (state, last completed operation, page fault: Pass 6.0A2 F1).
    /// </summary>
    public void CheckAlive(CompositorSharedMemory? memory = null)
    {
        var reason = CaptureRemoval();
        if (reason >= 0)
            return;
        var removal = Removal;
        if (memory is not null)
            removal?.Publish(ref memory.Control);
        throw new GpuException(reason, removal is null ? "The Direct3D 12 device" : "The Direct3D 12 device (" + removal.Summary(reason) + ")");
    }

    private readonly Lock _removalGate = new();
    private GpuNativeBreadcrumbs.DredReport? _removal;

    /// <summary>DRED's report of the device's removal, read once when the removal is first seen; null while the device lives.</summary>
    public GpuNativeBreadcrumbs.DredReport? Removal => Volatile.Read(ref _removal);

    /// <summary>
    /// The removed reason (S_OK while alive). The first call that sees the device removed reads DRED's report (<see cref="Removal"/>) while
    /// the device still holds it, once; a call on another thread meanwhile waits for that read, so its CheckAlive names the report too.
    /// Every detection point calls this before anything is released: CheckAlive, a queue's failed signal or wait, a fence's removal
    /// value, and Dispose.
    /// </summary>
    internal int CaptureRemoval()
    {
        var reason = RemovedReason;
        if (reason < 0 && _device != 0 && Volatile.Read(ref _removal) is null)
        {
            lock (_removalGate)
            {
                if (_removal is null)
                {
                    StepDownDecodeLanes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"DeviceRemoved (0x{reason:X8})"));
                    Volatile.Write(ref _removal, GpuNativeBreadcrumbs.CaptureDred(_device, reason));
                }
            }
        }

        return reason;
    }

    /// <summary>Publishes what the device is into the control block (the editor's tier pills and the DXR effects' fallbacks read it).</summary>
    public void Publish(ref ControlBlock control)
    {
        control.RenderBackend = (int)GpuRenderBackend.D3D12;
        Capabilities.Publish(ref control);
        control.TransientHeapBytes = (long)Transient.Capacity;
        control.UploadRingBytes = (long)Upload.Capacity;
        control.PipelineCacheHits = Pipelines.Hits;
        control.PipelineCacheMisses = Pipelines.Misses;

        // Pass 6.0A5 (A6): native VP9 Profile 0 / 2 decode where the device has it (two CheckFeatureSupport calls; no decoder is made).
        NextGenControl.Publish(ref control, NextGenGates.Mask(D3D12VideoDecoder.Capabilities(this))); // F17: HANDPEG_NEXTGEN_OFF masks them
    }

    /// <summary>
    /// Pins the given resources (the active playhead's cache tiles) at HIGH residency priority and the rest at NORMAL: under VRAM pressure
    /// the OS evicts others first. The whole span goes in 256-entry slices (every slice applied); false without ID3D12Device1 or when any
    /// slice's SetResidencyPriority failed.
    /// </summary>
    public bool SetResidency(ReadOnlySpan<nint> pageables, uint priority)
    {
        if (_device1 == 0 || pageables.IsEmpty)
            return false;
        const int Slice = 256;
        var priorities = stackalloc uint[Slice];
        new Span<uint>(priorities, Slice).Fill(priority);
        var ok = true;
        fixed (nint* objects = pageables)
        {
            for (var at = 0; at < pageables.Length; at += Slice)
            {
                var count = Math.Min(Slice, pageables.Length - at);
                ok &= new D3D12DeviceRef(_device1).SetResidencyPriority((uint)count, objects + at, priorities) >= 0;
            }
        }

        return ok;
    }

    // WaitIdle for teardown: true once every queue is confirmed idle, or the device is removed (its work never runs again, so its objects
    // may go; DRED is captured); false on a live device that did not finish in time.
    private bool Quiesce(int timeoutMilliseconds)
    {
        try
        {
            return WaitIdle(timeoutMilliseconds) || CaptureRemoval() < 0;
        }
        catch (GpuException)
        {
            return CaptureRemoval() < 0;
        }
    }

    // ----- Pass 6.0B2 (opt-in Multi-GPU): cross-adapter heaps, fences and buffers (CrossAdapterContract, MultiGpu.cs) -----
    //
    // D3D12 never shares a planar NV12 / P010 texture across adapters, so frames cross in a shared cross-adapter buffer ring (CrossAdapterContract
    // .Nv12 footprints, 256-byte pitch, 512-byte chroma placement) on every WDDM 2.0+ pair; a row-major texture pair is optional only. Every
    // native call is breadcrumbed (GpuNativeBreadcrumbs.EnterCrossAdapter), so a secondary TDR names its last cross-adapter call. A primary
    // queue never GPU-waits a cross-adapter fence: the consumer CPU-checks it first (a secondary's TDR must not stall the primary's queues).

    private int _crossAdapterRowMajor = -1;

    /// <summary>D3D12_FEATURE_DATA_D3D12_OPTIONS.CrossAdapterRowMajorTextureSupported (probed once; both devices must report it).</summary>
    public bool CrossAdapterRowMajorTextures
    {
        get
        {
            if (_crossAdapterRowMajor < 0)
            {
                var options = new FeatureDataOptions();
                _crossAdapterRowMajor = Device.CheckFeatureSupport(D3D12.FeatureOptions, ref options) >= 0 && options.CrossAdapterRowMajorTextureSupported != 0 ? 1 : 0;
            }

            return _crossAdapterRowMajor == 1;
        }
    }

    // E_INVALIDARG: what a driver answers for heap flags it refuses beside SHARED_CROSS_ADAPTER.
    private const int InvalidArgument = unchecked((int)0x80070057);

    /// <summary>
    /// Pass 6.0.1: the heap flags and alignments CreateCrossAdapterHeap tries, in order, before its committed buffer. Resource heap tier 2:
    /// SHARED | SHARED_CROSS_ADAPTER with no category first (F20: Adreno refuses the deny flags beside it), then buffers only (a driver that
    /// cannot place cross-adapter textures, as Intel Arc's, may refuse a cross-adapter heap that could hold them: E_INVALIDARG), then buffers
    /// only at the driver's default alignment; tier 1: buffers only, the category it must name, at 64 KB and then the default. Pure; goldens.
    /// </summary>
    internal static (uint Flags, ulong Alignment)[] CrossAdapterHeapAttempts(bool resourceHeapTier2)
    {
        const uint buffers = CrossAdapterContract.HeapFlags | D3D12.HeapFlagAllowOnlyBuffers;
        return resourceHeapTier2
            ? [(CrossAdapterContract.HeapFlags | D3D12.HeapFlagAllowAllBuffersAndTextures, D3D12.PlacementAlignment), (buffers, D3D12.PlacementAlignment), (buffers, 0)]
            : [(buffers, D3D12.PlacementAlignment), (buffers, 0)];
    }

    /// <summary>D3D12_HEAP_FLAGS bits by name, for the cross-adapter log line (unknown bits as hex). Pure; goldens.</summary>
    internal static string CrossAdapterFlagNames(uint flags)
    {
        (uint Bit, string Name)[] known =
        [
            (0x1, "SHARED"), (0x4, "DENY_BUFFERS"), (0x8, "ALLOW_DISPLAY"), (0x20, "SHARED_CROSS_ADAPTER"), (0x40, "DENY_RT_DS_TEXTURES"),
            (0x80, "DENY_NON_RT_DS_TEXTURES"), (0x100, "HARDWARE_PROTECTED"), (0x200, "ALLOW_WRITE_WATCH"), (0x400, "ALLOW_SHADER_ATOMICS"),
            (0x800, "CREATE_NOT_RESIDENT"), (0x1000, "CREATE_NOT_ZEROED"),
        ];
        var names = new List<string>(4);
        var rest = flags;
        foreach (var (bit, name) in known)
        {
            if ((flags & bit) == 0)
                continue;
            names.Add(name);
            rest &= ~bit;
        }

        if (rest != 0)
            names.Add(FormattableString.Invariant($"0x{rest:X}"));
        return names.Count == 0 ? "NONE" : string.Join(" | ", names);
    }

    /// <summary>
    /// A buffer-only heap shared across adapters (<see cref="CrossAdapterContract.HeapFlags"/>, buffers only, 64 KB aligned) named
    /// <paramref name="name"/> for the other process; returns the heap and its NT handle (closed by the caller after the consumer is done).
    /// Pass 6.0.1: the flag sets of <see cref="CrossAdapterHeapAttempts"/> are tried in order, then a committed cross-adapter buffer stands in
    /// for the heap (<see cref="PlaceCrossAdapterBuffer"/> hands it back; <see cref="OpenCrossAdapterHeap"/> opens it); every refusal is
    /// logged with its exact flags. When all are refused the last error is thrown and the lane falls back to primary-GPU decode.
    /// </summary>
    public (nint Heap, nint Handle) CreateCrossAdapterHeap(ulong bytes, string name)
    {
        bytes = (bytes + D3D12.PlacementAlignment - 1) & ~(D3D12.PlacementAlignment - 1);
        var hr = 0;
        nint heap = 0;
        var refused = new List<string>(4);
        foreach (var (flags, alignment) in CrossAdapterHeapAttempts(Capabilities.ResourceHeapTier >= D3D12.ResourceHeapTier2))
        {
            var desc = new HeapDesc { SizeInBytes = bytes, Properties = D3D12.Heap(D3D12.HeapTypeDefault), Alignment = alignment, Flags = flags };
            var attempt = GpuNativeBreadcrumbs.EnterCrossAdapter(CrossAdapterContract.CrumbHeap, AdapterLuid, (long)bytes);
            hr = Device.CreateHeap(desc, out heap);
            attempt.Leave(hr);
            if (hr >= 0 && heap != 0)
                break;
            heap = 0;
            refused.Add(FormattableString.Invariant($"CreateHeap flags 0x{flags:X} ({CrossAdapterFlagNames(flags)}), alignment {alignment}: 0x{hr:X8}"));
        }

        // A committed buffer of its own (SHARED | SHARED_CROSS_ADAPTER, ALLOW_CROSS_ADAPTER: no heap category, which committed resources never name).
        var committed = false;
        if (heap == 0)
        {
            var attempt = GpuNativeBreadcrumbs.EnterCrossAdapter(CrossAdapterContract.CrumbHeap, AdapterLuid, (long)bytes);
            hr = Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), CrossAdapterContract.HeapFlags, D3D12.Buffer(bytes, CrossAdapterContract.ResourceFlags),
                D3D12.StateCommon, null, out heap);
            attempt.Leave(hr);
            committed = hr >= 0 && heap != 0;
            if (!committed)
            {
                heap = 0;
                refused.Add(FormattableString.Invariant(
                    $"CreateCommittedResource flags 0x{CrossAdapterContract.HeapFlags:X} ({CrossAdapterFlagNames(CrossAdapterContract.HeapFlags)}), resource 0x{CrossAdapterContract.ResourceFlags:X}: 0x{hr:X8}"));
            }
        }

        if (refused.Count > 0)
        {
            AppLog.Write(FormattableString.Invariant(
                $"Cross-adapter heap on {AdapterName} (0x{VendorId:X4}:0x{DeviceId:X4}, resource heap tier {Capabilities.ResourceHeapTier}, {bytes} bytes): {string.Join("; ", refused)}; {(heap == 0 ? "nothing shared (primary-GPU decode)" : committed ? "a committed cross-adapter buffer is shared instead" : "shared with the next flags")}"));
        }

        if (heap == 0)
            Com.Check(hr < 0 ? hr : InvalidArgument, "CreateHeap (cross-adapter, every flag set and the committed buffer refused)");
        D3D12.Name(heap, (committed ? "HandPeg cross-adapter buffer " : "HandPeg cross-adapter heap ") + name);
        var crumb = GpuNativeBreadcrumbs.EnterCrossAdapter(CrossAdapterContract.CrumbHeap, AdapterLuid, 0);
        hr = Device.CreateSharedHandle(heap, name, out var handle);
        crumb.Leave(hr);
        if (hr < 0)
        {
            Com.Release(ref heap);
            Com.Check(hr, "CreateSharedHandle (cross-adapter heap)");
        }

        return (heap, handle);
    }

    /// <summary>Opens another adapter's cross-adapter heap by name; 0 when it is not there (yet) or this pair cannot share.</summary>
    public nint OpenCrossAdapterHeap(string name)
    {
        var crumb = GpuNativeBreadcrumbs.EnterCrossAdapter(CrossAdapterContract.CrumbOpenHeap, AdapterLuid, 0);
        var hr = Device.OpenSharedHandleByName(name, out var handle);
        if (hr < 0 || handle == 0)
        {
            crumb.Leave(hr);
            return 0;
        }

        try
        {
            hr = Device.OpenSharedHandle(handle, Iid.D3D12Heap, out var heap);

            // Pass 6.0.1: the producer's committed cross-adapter buffer (its heap refused), opened as the buffer itself.
            if (hr < 0 || heap == 0)
                hr = Device.OpenSharedHandle(handle, Iid.D3D12Resource, out heap);
            crumb.Leave(hr);
            return hr < 0 ? 0 : heap;
        }
        finally
        {
            HandPegApp.Native.Kernel32.CloseHandle(handle);
        }
    }

    /// <summary>A buffer placed in a cross-adapter heap (<see cref="CrossAdapterContract.ResourceFlags"/>, row-major, COMMON).</summary>
    public nint PlaceCrossAdapterBuffer(nint heap, ulong offset, ulong bytes, string name)
    {
        // Pass 6.0.1: a committed cross-adapter buffer standing in for the heap is the slot's buffer itself, handed back with a reference of
        // its own (the caller releases both); it holds one buffer, at offset 0.
        if (Com.Query(heap, Iid.D3D12Resource) is var committed and not 0)
        {
            if (offset == 0)
                return committed;
            Com.Release(ref committed);
            Com.Check(InvalidArgument, FormattableString.Invariant($"PlaceCrossAdapterBuffer (a committed cross-adapter buffer at offset {offset})"));
        }

        var desc = D3D12.Buffer(bytes, CrossAdapterContract.ResourceFlags);
        var crumb = GpuNativeBreadcrumbs.EnterCrossAdapter(CrossAdapterContract.CrumbHeap, AdapterLuid, (long)offset);
        var hr = Device.CreatePlacedResource(heap, offset, desc, D3D12.StateCommon, null, out var buffer);
        crumb.Leave(hr);
        Com.Check(hr, "CreatePlacedResource (cross-adapter " + name + ")");
        D3D12.Name(buffer, name);
        return buffer;
    }

    /// <summary>
    /// A fence shared across adapters (<see cref="CrossAdapterContract.FenceFlags"/>) named <paramref name="name"/>, wrapped as this process's
    /// <see cref="Dx12Fence"/> (opened back by name), with its NT handle (kept open while the other side may open it).
    /// </summary>
    public (Dx12Fence Fence, nint Handle) CreateCrossAdapterFence(string name)
    {
        var crumb = GpuNativeBreadcrumbs.EnterCrossAdapter(CrossAdapterContract.CrumbFence, AdapterLuid, 0);
        var hr = Device.CreateFence(0, CrossAdapterContract.FenceFlags, out var raw);
        crumb.Leave(hr);
        Com.Check(hr, "CreateFence (cross-adapter)");
        try
        {
            Com.Check(Device.CreateSharedHandle(raw, name, out var handle), "CreateSharedHandle (cross-adapter fence)");
            var fence = Dx12Fence.Open(Device, name);
            if (fence is null)
            {
                HandPegApp.Native.Kernel32.CloseHandle(handle);
                throw new GpuException(Com.Unsupported, "The cross-adapter fence could not be opened back by name");
            }

            return (fence, handle);
        }
        finally
        {
            Com.Release(ref raw);
        }
    }

    /// <summary>Opens another adapter's cross-adapter fence by name; null when it is not there or this pair cannot share it.</summary>
    public Dx12Fence? OpenCrossAdapterFence(string name)
    {
        var crumb = GpuNativeBreadcrumbs.EnterCrossAdapter(CrossAdapterContract.CrumbOpenFence, AdapterLuid, 0);
        var fence = Dx12Fence.Open(Device, name);
        crumb.Leave(fence is null ? Com.Unsupported : 0);
        return fence;
    }

    /// <summary>Waits until every queue made has finished its work (resize, trim, shutdown); false when one timed out.</summary>
    public bool WaitIdle(int timeoutMilliseconds = 2000)
    {
        var idle = true;
        foreach (var queue in new[] { Graphics, Copy, _compute, _backgroundCompute, _videoDecode, _videoDecode2, _videoDecode3, _videoEncode })
            idle &= queue?.WaitIdle(timeoutMilliseconds) ?? true;
        return idle;
    }

    public void Dispose()
    {
        // A removed device's DRED is read before it goes; a live device's objects go only once every queue is confirmed idle, else they are
        // kept (the GPU may still read them) rather than freed under it. Never throws: a teardown must not mask the error that caused it.
        if (_device != 0 && CaptureRemoval() >= 0 && !Quiesce(1000))
        {
            GpuNativeBreadcrumbs.Mark("D3D12", "the device was not idle at Dispose: its objects are kept, not freed under the GPU");
            return;
        }

        // Sweep any fence-retired video decode / motion bundles now that all queues are idle (or removed) while descriptor heaps still live.
        D3D12VideoDecoder.SweepRetired();
        HardwareMotion.SweepRetired();

        Pipelines?.Dispose();
        Transient?.Dispose();
        Staging?.Dispose();
        Upload?.Dispose();
        Descriptors?.Dispose();
        _videoEncode?.Dispose();
        _videoDecode3?.Dispose();
        _videoDecode2?.Dispose();
        _videoDecode?.Dispose();
        _backgroundCompute?.Dispose();
        _compute?.Dispose();
        Copy?.Dispose();
        Graphics?.Dispose();
        Com.Release(ref _device10);
        Com.Release(ref _device5);
        Com.Release(ref _device1);
        Com.Release(ref _device);
    }
}
