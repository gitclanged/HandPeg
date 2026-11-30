using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
using D3D12Native = HandPegApp.Compositor.Native.D3D12;

namespace HandPegApp.Compositor;

// ----- The compositor's device (Pass 6.0A3: pure Direct3D 12) -----
//
// GpuDevice is the Direct3D 12 device of the out-of-process compositor worker (Dx12Device: queues, bindless heap, upload ring,
// transient heap, pipeline library, capability ladder; D3D12 WARP as the software fallback), its only backend since the Direct3D 11
// compositor was retired (Pass 6.0A3). No keyed mutex or multithread lock: work is recorded per thread (GpuFrame) and ordered by fences.
//
// Adapter rule (Section 8): Auto is the compositor's GPU (Windows' high-performance one), never a secondary card on its own; a named
// adapter that is gone falls back to WARP only. Laws 1 and 2: the compositor device is made only in the worker, which the editor starts
// after its Frame 1 (Dx12Device.EnsureAllowedHere refuses the editor); the editor's one D3D12 object is GpuPresenter, below.

/// <summary>How a texture made by <see cref="GpuDevice.CreateTexture(int, int, uint, GpuTextureUse, string?)"/> is used (bit flags).</summary>
[Flags]
internal enum GpuTextureUse
{
    /// <summary>Sampled only: a persistent bindless SRV (one per plane for NV12/P010).</summary>
    Sampled = 0,

    /// <summary>Also drawn into: an RTV in the device's CPU RTV heap.</summary>
    RenderTarget = 1,

    /// <summary>Also written by compute: a persistent bindless UAV (none for NV12/P010).</summary>
    UnorderedAccess = 2,
}

/// <summary>The compositor's Direct3D 12 device on one adapter, its texture pool and what the adapter is.</summary>
internal sealed unsafe class GpuDevice : IDisposable
{
    /// <summary>The Direct3D 12 device: queues, bindless heap, upload ring, transient heap, pipeline library. Null once disposed.</summary>
    public Dx12Device? D3D12 { get; private set; }

    /// <summary>The graphics API of this device: D3D12 (Unknown once disposed).</summary>
    public GpuRenderBackend Backend => D3D12 is null ? GpuRenderBackend.Unknown : GpuRenderBackend.D3D12;

    /// <summary>The native device (ID3D12Device*); 0 once disposed.</summary>
    public nint DevicePointer => D3D12?.DevicePointer ?? 0;

    public long AdapterLuid { get; private set; }

    /// <summary>Adapter index in DXGI enumeration order (as used by GPU roles and FFmpeg -hwaccel_device); -1 for WARP.</summary>
    public int AdapterIndex { get; private set; } = -1;

    public string AdapterName { get; private set; } = "";

    public uint VendorId { get; private set; }

    /// <summary>True for D3D12 WARP, the CPU software rasterizer (no hardware decode).</summary>
    public bool IsWarp { get; private set; }

    /// <summary>Dedicated VRAM in bytes (0 for WARP or when unknown); scales the 3D view's plane budget.</summary>
    public long DedicatedVideoMemory { get; private set; }

    /// <summary>Shared system memory DXGI reports for the adapter, in bytes (0 for WARP).</summary>
    public long SharedSystemMemory { get; private set; }

    /// <summary>
    /// True for unified-memory SoC graphics (e.g. Snapdragon X Adreno: 128 MB carve-out, 16 GB shared): D3D12_FEATURE_DATA_ARCHITECTURE1.UMA
    /// when the device reports it, else DXCore IsIntegrated, else the DXGI size heuristic (<see cref="MemoryTier.IsUnifiedMemory"/>).
    /// Evaluated lazily on first use (the worker's Auto cache budget), never at device creation.
    /// </summary>
    public bool UnifiedMemory => _unifiedMemory ??= MemoryTier.IsUnifiedMemory(IsWarp ? null : DxCore.IsIntegratedCard(AdapterLuid), DedicatedVideoMemory, SharedSystemMemory, IsWarp);

    private bool? _unifiedMemory;

    /// <summary>Working render textures reused across passes and frames.</summary>
    public TexturePool Textures { get; }

    private GpuDevice() => Textures = new TexturePool(this);

    /// <summary>
    /// The compositor device on adapter <paramref name="adapterIndex"/> (DXGI order), on the adapter with <paramref name="luid"/> when
    /// non-zero, else Windows' high-performance GPU; D3D12 WARP when no hardware device works and <paramref name="allowWarp"/> is set
    /// (<see cref="CreateD3D12"/>).
    /// </summary>
    public static GpuDevice Create(int adapterIndex, long luid = 0, bool allowWarp = true)
    {
        // Law 1: nothing makes a GPU device in the editor before its first frame; a breadcrumb names a caller that does.
        if (GpuProcess.IsEditor && !StartupTrace.FirstFrameDrawn)
            GpuNativeBreadcrumbs.Mark("Law1", "a GPU device was made in the editor before Frame 1");
        return CreateD3D12(adapterIndex, luid, allowWarp);
    }

    /// <summary>
    /// The Direct3D 12 compositor device on adapter <paramref name="adapterIndex"/> (DXGI order), on the adapter with <paramref name="luid"/>
    /// when non-zero, else Windows' high-performance GPU; D3D12 WARP when no hardware device works and <paramref name="allowWarp"/> is set.
    /// Throws <see cref="InvalidOperationException"/> in the editor process: only the compositor worker (and test hosts) make one.
    /// </summary>
    public static GpuDevice CreateD3D12(int adapterIndex, long luid = 0, bool allowWarp = true, string? pipelineCacheFolder = null)
    {
        Dx12Device.EnsureAllowedHere();
        var d3d12 = Dx12Device.Create(new Dx12DeviceOptions { AdapterIndex = adapterIndex, Luid = luid, AllowWarp = allowWarp, PipelineCacheFolder = pipelineCacheFolder });
        var gpu = new GpuDevice
        {
            D3D12 = d3d12,
            AdapterLuid = d3d12.AdapterLuid,
            AdapterIndex = d3d12.AdapterIndex,
            AdapterName = d3d12.AdapterName,
            VendorId = d3d12.VendorId,
            IsWarp = d3d12.IsWarp,
            DedicatedVideoMemory = d3d12.DedicatedVideoMemory,
            SharedSystemMemory = d3d12.SharedSystemMemory,
        };
        if (d3d12.Capabilities.UnifiedMemory && !d3d12.IsWarp)
            gpu._unifiedMemory = true; // D3D12_FEATURE_DATA_ARCHITECTURE1.UMA: no DXCore needed
        return gpu;
    }

    /// <summary>Throws <see cref="GpuException"/> (device lost) when the device has been removed (after DRED's report is captured).</summary>
    public void CheckAlive()
    {
        if (D3D12 is not { } d3d12)
            throw new GpuException(Com.DeviceRemoved, "The graphics device (disposed)");
        d3d12.CheckAlive();
    }

    /// <summary>
    /// Count of textures created on this device (any thread; decode lanes create theirs too). Published as ControlBlock.TexturesMade to
    /// prove the 3D view's enter/exit creates none after its first frame.
    /// </summary>
    public int TexturesMade => D3D12?.TexturesMade ?? 0;

    /// <summary>A sampled texture, or a render target too (<see cref="GpuTextureUse.RenderTarget"/>), in default (VRAM) memory.</summary>
    public GpuTexture CreateTexture(int width, int height, uint format, bool renderTarget) =>
        CreateTexture(width, height, format, renderTarget ? GpuTextureUse.RenderTarget : GpuTextureUse.Sampled);

    /// <summary>
    /// A committed 2D texture in default (VRAM) memory with its persistent views (<see cref="GpuTextureUse"/>), left in COMMON (the first
    /// pass moves it with <see cref="GpuTexture.Use"/>). Sizes are clamped to 1..16384.
    /// </summary>
    public GpuTexture CreateTexture(int width, int height, uint format, GpuTextureUse use, string? name = null)
    {
        width = Math.Clamp(width, 1, 16384);
        height = Math.Clamp(height, 1, 16384);
        var d3d12 = D3D12 ?? throw NoDevice();
        return new GpuTexture(Dx12Texture.Create(d3d12, width, height, format, ResourceFlags(use), Dx12Usage.Common, name)) { Views = use };
    }

    /// <summary>
    /// A texture another process opens by NT-handle name (the output ring: CompositorProtocol.OutputTexture), in a shared heap with
    /// simultaneous access, drawn into and synchronized by the generation's shared ID3D12Fence (CompositorProtocol.OutputFence), never by
    /// a keyed mutex. Disposing it closes the name's handle.
    /// </summary>
    public GpuTexture CreateSharedTexture(int width, int height, uint format, string sharedName)
    {
        var d3d12 = D3D12 ?? throw NoDevice();
        return new GpuTexture(Dx12Texture.CreateShared(d3d12, Math.Clamp(width, 1, 16384), Math.Clamp(height, 1, 16384), format, sharedName))
        {
            Views = GpuTextureUse.RenderTarget,
        };
    }

    /// <summary>
    /// A buffer in a READBACK heap (COPY_DEST) of <paramref name="bytes"/> bytes for CPU readback of a texture copied at its footprint
    /// (<see cref="Dx12Texture.Footprint"/>, <see cref="Dx12Texture.CopyTo"/>): stills, the readback section, tests, the benchmark. Never
    /// on the preview path. The caller releases it (Com.Release) once no submitted list copies into it.
    /// </summary>
    public nint CreateReadbackBuffer(ulong bytes, string? name = null)
    {
        var d3d12 = D3D12 ?? throw NoDevice();
        var heap = D3D12Native.Heap(D3D12Native.HeapTypeReadback);
        var desc = D3D12Native.Buffer(Math.Max(bytes, 256UL));
        Com.Check(d3d12.Device.CreateCommittedResource(heap, D3D12Native.HeapFlagNone, desc, Dx12Usages.Legacy(Dx12Usage.CopyDest), null, out var buffer),
            "CreateCommittedResource " + (name ?? "readback"));
        if (name is not null)
            D3D12Native.Name(buffer, name);
        return buffer;
    }

    internal static uint ResourceFlags(GpuTextureUse use) =>
        ((use & GpuTextureUse.RenderTarget) != 0 ? D3D12Native.ResourceFlagAllowRenderTarget : D3D12Native.ResourceFlagNone)
        | ((use & GpuTextureUse.UnorderedAccess) != 0 ? D3D12Native.ResourceFlagAllowUnorderedAccess : D3D12Native.ResourceFlagNone);

    private static InvalidOperationException NoDevice() => new("This GPU device has no Direct3D 12 device (disposed).");

    /// <summary>
    /// Returns driver-held memory between frames (the worker's GiveBack, once quiet). Direct3D 12 has no IDXGIDevice3::Trim, and on unified
    /// memory a driver may keep a few hundred MB of freed allocations charged to the process for reuse: measured on the Adreno X1-85, 254 MB
    /// of pool textures freed left the worker's commit at 565 MB while DXGI's usage fell to 270 MB, and only freeing one resident heap larger
    /// than that cache (<see cref="TrimHeapBytes"/>) made the driver let go of it all (565 MB to 278 MB in 58 ms, about what
    /// IDXGIDevice3::Trim cost the D3D11 worker; smaller or non-resident heaps were kept or only partly). True when done; false on a discrete
    /// card or WARP (their memory is not such a cache of the process's commit) and when the heap cannot be made (memory short).
    /// </summary>
    public bool Trim()
    {
        if (D3D12 is not { } d3d12 || IsWarp || !UnifiedMemory)
            return false;
        var desc = new HeapDesc { SizeInBytes = TrimHeapBytes, Properties = D3D12Native.Heap(D3D12Native.HeapTypeDefault), Flags = D3D12Native.HeapFlagAllowOnlyBuffers };
        if (d3d12.Device.CreateHeap(desc, out var heap) < 0)
            return false;
        Com.Release(ref heap);
        return true;
    }

    /// <summary>The heap <see cref="Trim"/> makes and frees: larger than the driver's cache of freed allocations (192 MB freed only part).</summary>
    internal const ulong TrimHeapBytes = 256UL << 20;

    /// <summary>
    /// B12 (Pass 6.0A4): the app-owned heap pages pool, cache and transient textures are placed in (CREATE_NOT_ZEROED for textures every
    /// pass fully writes), each released once empty, so commit is returned deterministically on every driver; <see cref="Trim"/> stays the
    /// fallback.
    /// </summary>
    internal const ulong HeapPageBytes = 64UL << 20;

    public void Dispose()
    {
        // Every thread's recorder, upload buffer and retired resource first (GpuFrame waits, bounded, for the queues). A live D3D12 device's
        // textures go only once its queues are idle (the GPU may still read them); a removed one's work never runs again. Dx12Device.Dispose
        // itself keeps its objects when the device does not go idle.
        GpuFrame.Release(this);
        if (D3D12 is { } d3d12 && d3d12.CaptureRemoval() >= 0 && !d3d12.WaitIdle(1000))
            GpuNativeBreadcrumbs.Mark("D3D12", "the device was not idle at Dispose: its pooled textures are kept, not freed under the GPU");
        else
            Textures.Dispose();
        D3D12?.Dispose();
        D3D12 = null;
    }
}

/// <summary>
/// A texture of the compositor: a Direct3D 12 committed texture (<see cref="Dx12"/>) with its persistent bindless SRV (luma and chroma for
/// NV12/P010), its UAV and its RTV, as <see cref="GpuTextureUse"/> asked. <see cref="Use"/> records the barrier a pass needs. Dispose frees
/// the views and the resource: call it once no submitted list reads it (<see cref="TexturePool"/> defers that for its own).
/// </summary>
internal sealed class GpuTexture : IDisposable
{
    private Dx12Texture? _dx12;
    private Dx12TransientHeap? _transientHeap;
    private Dx12TransientTexture? _transient;
    private bool _transientActivated;

    public GpuTexture(Dx12Texture texture)
    {
        _dx12 = texture;
        Width = texture.Width;
        Height = texture.Height;
        Format = texture.Format;
    }

    internal GpuTexture(Dx12TransientHeap heap, Dx12TransientTexture texture)
    {
        Views = GpuTextureUse.RenderTarget | GpuTextureUse.UnorderedAccess;
        BindTransient(heap, texture);
    }

    internal GpuTexture()
    {
        Views = GpuTextureUse.RenderTarget | GpuTextureUse.UnorderedAccess;
    }

    /// <summary>Rebinds a pooled transient-wrapper instance with zero managed allocations per frame.</summary>
    internal void BindTransient(Dx12TransientHeap heap, Dx12TransientTexture texture)
    {
        _dx12 = null;
        _transientHeap = heap;
        _transient = texture;
        _transientActivated = false;
        Width = texture.Width;
        Height = texture.Height;
        Format = texture.Format;
    }

    /// <summary>The Direct3D 12 texture; null for transient-heap textures or once disposed.</summary>
    public Dx12Texture? Dx12 => _dx12;

    /// <summary>True when backed by a per-frame placed <see cref="Dx12TransientTexture"/>.</summary>
    public bool IsTransient => _transient is not null;

    /// <summary>The transient texture backing this handle; null for committed/paged textures.</summary>
    internal Dx12TransientTexture? Transient => _transient;

    /// <summary>True once <see cref="Dx12TransientHeap.Activate"/> has recorded this transient texture's initial barrier.</summary>
    internal bool TransientActivated => _transientActivated;

    /// <summary>The native resource (ID3D12Resource*); 0 once disposed.</summary>
    public nint Resource => _dx12?.Resource ?? _transient?.Resource ?? 0;

    /// <summary>The persistent bindless SRV index (the luma plane's for NV12/P010); <see cref="uint.MaxValue"/> none.</summary>
    public uint SrvIndex => _dx12?.Srv ?? _transient?.Srv ?? uint.MaxValue;

    /// <summary>The chroma plane's bindless SRV index of an NV12/P010 texture; <see cref="uint.MaxValue"/> otherwise.</summary>
    public uint ChromaSrvIndex => _dx12?.ChromaSrv ?? uint.MaxValue;

    /// <summary>The persistent bindless UAV index (<see cref="GpuTextureUse.UnorderedAccess"/>); <see cref="uint.MaxValue"/> none.</summary>
    public uint UavIndex => _dx12?.Uav ?? _transient?.Uav ?? uint.MaxValue;

    /// <summary>The RTV in the device's CPU RTV heap (<see cref="GpuTextureUse.RenderTarget"/>); Ptr 0 none.</summary>
    public CpuDescriptor RtvHandle => _dx12?.Rtv ?? _transient?.Rtv ?? default;

    /// <summary>The NT handle other processes open it by (a shared texture: GpuDevice.CreateSharedTexture); 0 for a private one.</summary>
    public nint SharedHandle => _dx12?.SharedHandle ?? 0;

    public int Width { get; private set; }

    public int Height { get; private set; }

    public uint Format { get; private set; }

    /// <summary>True while rented from <see cref="TexturePool"/>.</summary>
    public bool Rented { get; set; }

    /// <summary>The views it was made with (the pool's key with size and format).</summary>
    public GpuTextureUse Views { get; init; }

    /// <summary>Records the barrier that moves it to <paramref name="usage"/> on <paramref name="list"/> (nothing when it is already there).</summary>
    public void Use(Dx12CommandList list, Dx12Usage usage)
    {
        if (_transient is { } transient && _transientHeap is { } heap)
        {
            if (!_transientActivated)
            {
                _transientActivated = true;
                heap.Activate(list, transient, usage);
            }
            else
            {
                Dx12TransientHeap.Use(list, transient, usage);
            }

            return;
        }

        (_dx12 ?? throw new InvalidOperationException("Not a Direct3D 12 texture.")).Use(list, usage);
    }

    /// <summary>Returns a transient-heap texture to its <see cref="Dx12TransientHeap"/> so downstream passes may alias it immediately.</summary>
    internal void ReturnTransient()
    {
        if (_transient is { } transient && _transientHeap is { } heap)
        {
            _transient = null;
            _transientHeap = null;
            _transientActivated = false;
            heap.Return(transient, transient.Usage);
        }
    }

    /// <summary>
    /// Disposes it once no list that may read it can still run (GpuFrame.Retire): a texture replaced on a resize or released by a trim while
    /// the calling thread's list, or one in flight, still uses it.
    /// </summary>
    public void Retire()
    {
        if (_transient is not null)
        {
            ReturnTransient();
            return;
        }

        if (_dx12 is { } texture)
            GpuFrame.Retire(texture.Device, this);
    }

    public void Dispose()
    {
        if (_transient is not null)
        {
            ReturnTransient();
            return;
        }

        _dx12?.Dispose();
        _dx12 = null;
    }
}

/// <summary>
/// Render textures reused across passes and frames, keyed by size, format and use: a frame rents what it needs and returns it all at its
/// end; textures unused for 240 frames are released (a layer left the frame, the player resized). On a D3D12 device a released texture is
/// freed only once the graphics queue has passed the value it had signalled when the texture was released (every frame that drew with it
/// was submitted before its EndFrame), so no list in flight reads freed memory or a reused descriptor. Pooled textures are drawn and read on
/// the graphics queue; a pass that hands one to async compute makes the graphics queue wait for compute before returning it. One thread
/// (the worker's drawing thread) uses a pool.
/// </summary>
internal sealed unsafe class TexturePool(GpuDevice gpu) : IDisposable
{
    private readonly List<(GpuTexture Texture, long LastUsed)> _free = [];
    private readonly List<GpuTexture> _rented = [];
    private readonly List<(GpuTexture Texture, ulong Fence)> _retired = [];
    private Dx12HeapPagePool? _pages;
    private long _frame;

    /// <summary>Underlying 64 MB <c>CREATE_NOT_ZEROED</c> placed heap page pool (created lazily on first D3D12 rental).</summary>
    internal Dx12HeapPagePool? HeapPages => _pages;

    /// <summary>Active 64 MB placed heap pages currently backing pooled textures.</summary>
    public int PlacedPageCount => _pages?.PageCount ?? 0;

    /// <summary>Total committed bytes across active 64 MB placed heap pages.</summary>
    public ulong PlacedPageBytes => _pages?.CommittedBytes ?? 0;

    /// <summary>Live pooled textures currently placed inside 64 MB heap pages.</summary>
    public int PlacedTextureCount => _pages?.LivePlacements ?? 0;

    /// <summary>Empty 64 MB placed heap pages deterministically released back to Windows.</summary>
    public int ReleasedPageCount => _pages?.PagesReleased ?? 0;

    /// <summary>A working texture (RGBA16F linear light by default) drawn into, and sampled by the next pass.</summary>
    public GpuTexture Rent(int width, int height, uint format = Dxgi12Format.R16G16B16A16Float) => Rent(width, height, format, GpuTextureUse.RenderTarget);

    /// <summary>A working texture with the views <paramref name="use"/> asks (compute passes rent RenderTarget | UnorderedAccess).</summary>
    public GpuTexture Rent(int width, int height, uint format, GpuTextureUse use)
    {
        width = Math.Clamp(width, 1, 16384);
        height = Math.Clamp(height, 1, 16384);
        for (var i = 0; i < _free.Count; i++)
        {
            var (texture, _) = _free[i];
            if (texture.Width == width && texture.Height == height && texture.Format == format && texture.Views == use)
            {
                _free.RemoveAt(i);
                texture.Rented = true;
                _rented.Add(texture);
                return texture;
            }
        }

        // Pass 6.1.1 (B12): place pooled textures inside 64 MB CREATE_NOT_ZEROED heap pages (committed fallback if oversized).
        GpuTexture made;
        if (gpu.D3D12 is { } d3d12)
        {
            _pages ??= new Dx12HeapPagePool(d3d12, GpuDevice.HeapPageBytes);
            made = new GpuTexture(Dx12Texture.CreatePlaced(d3d12, _pages, width, height, format, GpuDevice.ResourceFlags(use), Dx12Usage.Common, "HandPeg pool")) { Views = use };
        }
        else
        {
            made = gpu.CreateTexture(width, height, format, use);
        }

        made.Rented = true;
        _rented.Add(made);
        return made;
    }

    // ----- Size buckets and the byte cap (Pass 6.0A4, A3) -----

    /// <summary>Frames a free texture of an exact (off-bucket) size is kept unused: animated sizes never pile up.</summary>
    public const int OffBucketExpiryFrames = 8;

    /// <summary>Frames a free bucket-sized texture is kept unused.</summary>
    public const int IdleExpiryFrames = 240;

    /// <summary>
    /// The bucket a work-texture side rounds up to: 64 px steps up to 512, then 1/8-octave steps (at most an eighth larger), so an animated
    /// zoom, a splitter drag or a preview-scale step rents the same few textures and draws into their top-left region (UvRect).
    /// </summary>
    public static int BucketSize(int size)
    {
        size = Math.Clamp(size, 1, 16384);
        if (size <= 512)
            return (size + 63) & ~63;
        var step = 1 << (System.Numerics.BitOperations.Log2((uint)(size - 1)) - 3);
        return Math.Min(16384, (size + step - 1) / step * step);
    }

    /// <summary>True when both sides are bucket sizes (kept <see cref="IdleExpiryFrames"/>; exact sizes <see cref="OffBucketExpiryFrames"/>).</summary>
    public static bool IsBucketed(int width, int height) => BucketSize(width) == width && BucketSize(height) == height;

    /// <summary>
    /// A working texture of at least <paramref name="width"/> x <paramref name="height"/>, sized to the buckets: the caller draws into and
    /// samples the region's top-left <see cref="GpuTextureRegion.Width"/> x <see cref="GpuTextureRegion.Height"/> (<see cref="GpuTextureRegion.Uv"/>).
    /// </summary>
    public GpuTextureRegion RentBucket(int width, int height, uint format, GpuTextureUse use)
    {
        width = Math.Clamp(width, 1, 16384);
        height = Math.Clamp(height, 1, 16384);
        return new GpuTextureRegion(Rent(BucketSize(width), BucketSize(height), format, use), width, height);
    }

    private long? _byteCap;

    /// <summary>The free textures' bytes the pool keeps at most (least recently used released first at EndFrame); 0 or less: no cap.</summary>
    public long ByteCap
    {
        get => _byteCap ??= DefaultByteCap(gpu);
        set => _byteCap = value;
    }

    /// <summary>256 MB on unified memory, WARP or no device; an eighth of dedicated VRAM (256 MB to 2 GB) on a discrete card.</summary>
    internal static long DefaultByteCap(GpuDevice device) =>
        device.D3D12 is null || device.IsWarp || device.UnifiedMemory ? 256L << 20 : Math.Clamp(device.DedicatedVideoMemory / 8, 256L << 20, 2L << 30);

    // The free textures above ByteCap go, least recently used first; never those of the frame just drawn (its working set comes back).
    private void CapFreeBytes()
    {
        var cap = ByteCap;
        if (cap <= 0 || _free.Count == 0)
            return;
        long bytes = 0;
        foreach (var (texture, _) in _free)
            bytes += BytesOf(texture);
        if (bytes <= cap)
            return;
        _free.Sort(static (a, b) => a.LastUsed.CompareTo(b.LastUsed));
        var drop = 0;
        // F3 (Pass 6.0A4): every texture of the frame just drawn carries _frame (Return stamps the frame being drawn), so only it is kept.
        while (drop < _free.Count && bytes > cap && _free[drop].LastUsed <= _frame - 1)
        {
            bytes -= BytesOf(_free[drop].Texture);
            Retire(_free[drop].Texture);
            drop++;
        }

        _free.RemoveRange(0, drop);
    }

    /// <summary>Returns one texture before the frame ends.</summary>
    public void Return(GpuTexture texture)
    {
        if (!texture.Rented)
            return;
        texture.Rented = false;
        _rented.Remove(texture);
        _free.Add((texture, _frame + 1)); // the frame being drawn: EndFrame makes it _frame (F3)
    }

    /// <summary>Returns every rented texture (once a layer is drawn, its working textures are free for the next).</summary>
    public void ReturnAll()
    {
        foreach (var texture in _rented)
        {
            texture.Rented = false;
            _free.Add((texture, _frame + 1)); // F3: stamped like EndFrame's, one frame one stamp
        }

        _rented.Clear();
    }

    /// <summary>Number of frames ended; returned textures are stamped with their last-use frame (the one being drawn).</summary>
    public long Frame => _frame;

    /// <summary>
    /// Releases every non-rented texture and returns the bytes released (worker trim: between frames nothing is rented, so the pool empties
    /// and the next frame recreates what it needs). On D3D12 the memory goes once the GPU is past the frames that used them.
    /// </summary>
    public long ReleaseFree()
    {
        long released = 0;
        foreach (var (texture, _) in _free)
        {
            released += BytesOf(texture);
            Retire(texture);
        }

        _free.Clear();
        Collect();
        return released;
    }

    /// <summary>Number of free (non-rented) textures.</summary>
    public int FreeCount => _free.Count;

    /// <summary>Released textures a list in flight may still read, freed by a later EndFrame, ReleaseFree or Dispose.</summary>
    public int RetiredCount => _retired.Count;

    private static long BytesOf(GpuTexture texture) => (long)texture.Width * texture.Height * Dxgi12Format.BytesPerPixel(texture.Format);

    /// <summary>Releases every free texture last used before frame <paramref name="frame"/> (e.g. the 3D view's after it closes).</summary>
    public void ReleaseUnusedSince(long frame)
    {
        for (var i = _free.Count - 1; i >= 0; i--)
        {
            if (_free[i].LastUsed < frame)
            {
                Retire(_free[i].Texture);
                _free.RemoveAt(i);
            }
        }

        Collect();
    }

    /// <summary>Ends the frame: returns every rented texture, releases those unused for 240 frames, frees retired ones the GPU is done with.</summary>
    public void EndFrame()
    {
        _frame++;
        foreach (var texture in _rented)
        {
            texture.Rented = false;
            _free.Add((texture, _frame));
        }

        _rented.Clear();
        for (var i = _free.Count - 1; i >= 0; i--)
        {
            // A3: an off-bucket (exact) size is kept OffBucketExpiryFrames unused, a bucket IdleExpiryFrames.
            var free = _free[i].Texture;
            if (_frame - _free[i].LastUsed > (IsBucketed(free.Width, free.Height) ? IdleExpiryFrames : OffBucketExpiryFrames))
            {
                Retire(free);
                _free.RemoveAt(i);
            }
        }

        CapFreeBytes();
        Collect();
    }

    // Frees once the graphics queue passes its current value (now when the device is gone).
    private void Retire(GpuTexture texture)
    {
        if (gpu.D3D12 is { } d3d12 && texture.Dx12 is not null)
            _retired.Add((texture, d3d12.Graphics.Fence.LastSignaled));
        else
            texture.Dispose();
    }

    private void Collect()
    {
        if (_retired.Count == 0 || gpu.D3D12 is not { } d3d12)
            return;
        var completed = d3d12.Graphics.Fence.Completed;
        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            if (completed >= _retired[i].Fence)
            {
                _retired[i].Texture.Dispose();
                _retired.RemoveAt(i);
            }
        }
    }

    /// <summary>Frees everything (GpuDevice.Dispose calls it once the device's queues are idle).</summary>
    public void Dispose()
    {
        foreach (var texture in _rented)
            texture.Dispose();
        foreach (var (texture, _) in _free)
            texture.Dispose();
        foreach (var (texture, _) in _retired)
            texture.Dispose();
        _rented.Clear();
        _free.Clear();
        _retired.Clear();
        _pages?.Dispose();
        _pages = null;
    }
}

/// <summary>
/// The editor's presentation device (Pass 6.0A3 output contract): a bare ID3D12Device with one DIRECT queue and its fence on the worker's
/// adapter (ControlBlock.AdapterLuid), with none of the compositor's heaps, rings or pipeline library. It opens the D3D12 worker's output
/// ring by NT-handle name (<see cref="CompositorProtocol.OutputTexture"/>, <see cref="OpenOutputTexture"/>) and the generation's shared
/// output fence (<see cref="CompositorProtocol.OutputFence"/>, <see cref="OpenOutputFence"/>); its queue waits for a slot's content
/// sequence (<see cref="WaitForOutput"/>) before the copy into the swap chain is submitted: no keyed mutex, no D3D11. The swap chain is a
/// flip-model one on the video surface HWND, made on <see cref="Queue"/> (IDXGIFactory2::CreateSwapChainForHwnd takes the queue).
/// Made on the frame pump thread after Frame 1 (Law 1: a breadcrumb names a caller that does it earlier) and the editor's only D3D12
/// object (Law 2: it replaces the D3D11 reader device of before Pass 6.0A3). One thread uses it.
/// </summary>
internal sealed unsafe class GpuPresenter : IDisposable
{
    private nint _device, _queue;
    private Dx12Fence? _fence;

    private GpuPresenter()
    {
    }

    public D3D12DeviceRef Device => new(_device);

    public nint DevicePointer => _device;

    /// <summary>The DIRECT queue (ID3D12CommandQueue*): the swap chain's device, and the one the output copies run on.</summary>
    public nint Queue => _queue;

    /// <summary>The queue's own fence: <see cref="Signal"/> after each submitted copy, waited on before its allocator or a back buffer is reused.</summary>
    public Dx12Fence Fence => _fence ?? throw new ObjectDisposedException(nameof(GpuPresenter));

    public long AdapterLuid { get; private set; }

    public string AdapterName { get; private set; } = "";

    public bool IsWarp { get; private set; }

    /// <summary>
    /// The presenter on the adapter with <paramref name="luid"/> (the worker's: readers must open its output on the same adapter); D3D12
    /// WARP when that adapter is gone and <paramref name="allowWarp"/> is set (a WARP worker's output), never another card (Section 8).
    /// </summary>
    public static GpuPresenter Create(long luid, bool allowWarp)
    {
        if (GpuProcess.IsEditor && !StartupTrace.FirstFrameDrawn)
            GpuNativeBreadcrumbs.Mark("Law1", "the presentation device was made in the editor before Frame 1");
        var presenter = new GpuPresenter();
        try
        {
            presenter.CreateOn(luid, allowWarp);
            return presenter;
        }
        catch
        {
            presenter.Dispose();
            throw;
        }
    }

    private void CreateOn(long luid, bool allowWarp)
    {
        var dxgi = Dxgi12.CreateFactory();
        if (dxgi == 0)
            throw new GpuException(Com.Unsupported, "CreateDXGIFactory2");
        nint adapter = 0;
        try
        {
            adapter = luid != 0 ? Dxgi12.AdapterByLuid(dxgi, luid) : Dxgi12.HighPerformance(dxgi);
            var id = Iid.D3D12Device;
            nint device = 0;
            var hr = adapter != 0 ? D3D12Native.D3D12CreateDevice(adapter, D3D12Native.FeatureLevel11_0, &id, &device) : Com.Unsupported;
            if (hr < 0)
            {
                if (!allowWarp)
                    Com.Check(hr, "D3D12CreateDevice (presenter)");
                Com.Release(ref adapter);
                adapter = Dxgi12.Warp(dxgi);
                hr = adapter != 0 ? D3D12Native.D3D12CreateDevice(adapter, D3D12Native.FeatureLevel11_0, &id, &device) : Com.Unsupported;
                Com.Check(hr, "D3D12CreateDevice (presenter, WARP)");
            }

            _device = device;
            var desc = Dxgi12.Describe(adapter);
            (AdapterLuid, AdapterName, IsWarp) = (desc.Luid, desc.Name, (desc.Flags & DxgiAdapterDesc1.FlagSoftware) != 0);
            D3D12Native.Name(_device, "HandPeg presenter");
            // B6 (Pass 6.0A4): HIGH priority, as the worker's graphics queue (NORMAL where the driver refuses it).
            if (Device.CreateCommandQueue(new CommandQueueDesc { Type = D3D12Native.CommandListDirect, Priority = D3D12Native.QueuePriorityHigh }, out _queue) < 0)
                Com.Check(Device.CreateCommandQueue(new CommandQueueDesc { Type = D3D12Native.CommandListDirect }, out _queue), "CreateCommandQueue (presenter)");
            D3D12Native.Name(_queue, "HandPeg presenter");
            _fence = Dx12Fence.Create(Device);
        }
        finally
        {
            Com.Release(ref adapter);
            Com.Release(ref dxgi);
        }
    }

    /// <summary>
    /// Opens output slot texture <paramref name="name"/> (<see cref="CompositorProtocol.OutputTexture"/>) as an ID3D12Resource; 0 when it is
    /// not there (the worker's generation moved on). The caller releases it.
    /// </summary>
    public nint OpenOutputTexture(string name)
    {
        if (Device.OpenSharedHandleByName(name, out var handle) < 0 || handle == 0)
            return 0;
        try
        {
            return Device.OpenSharedHandle(handle, Iid.D3D12Resource, out var resource) < 0 ? 0 : resource;
        }
        finally
        {
            HandPegApp.Native.Kernel32.CloseHandle(handle);
        }
    }

    /// <summary>Opens the generation's shared output fence (<see cref="CompositorProtocol.OutputFence"/>); null when it is not there.</summary>
    public Dx12Fence? OpenOutputFence(string name) => Dx12Fence.Open(Device, name);

    /// <summary>
    /// Makes the queue wait, on the GPU, until <paramref name="output"/> reaches <paramref name="contentSequence"/> (the slot's
    /// ControlBlock.OutputContentSequence): the copy submitted next reads the slot only once the worker's frame in it is whole.
    /// </summary>
    public void WaitForOutput(Dx12Fence output, ulong contentSequence) =>
        Com.Check(new D3D12QueueRef(_queue).Wait(output.Pointer, contentSequence), "ID3D12CommandQueue::Wait (output fence)");

    /// <summary>Signals the queue's own fence after the last submitted work; returns the value.</summary>
    public ulong Signal()
    {
        var value = Fence.NextValue();
        Com.Check(new D3D12QueueRef(_queue).Signal(Fence.Pointer, value), "ID3D12CommandQueue::Signal (presenter)");
        return value;
    }

    /// <summary>Throws <see cref="GpuException"/> (device lost) when the presentation device has been removed (TDR, adapter gone).</summary>
    public void CheckAlive()
    {
        var reason = _device == 0 ? Com.DeviceRemoved : Device.GetDeviceRemovedReason();
        if (reason < 0)
            throw new GpuException(reason, "The presentation device");
    }

    public void Dispose()
    {
        // Wait (bounded) for the last copy before the queue goes; a removed device's work never runs again. Never throws: a teardown must
        // not mask the error that caused it.
        try
        {
            if (_fence is { } fence && _queue != 0 && _device != 0 && Device.GetDeviceRemovedReason() >= 0)
                _ = fence.Wait(Signal(), 1000);
        }
        catch (GpuException)
        {
            // Removed between the check and the signal: nothing more runs on the queue.
        }

        _fence?.Dispose();
        _fence = null;
        Com.Release(ref _queue);
        Com.Release(ref _device);
    }
}

/// <summary>
/// A rented bucket texture (TexturePool.RentBucket, Pass 6.0A4 A3) and the top-left region a pass draws into and samples: the layer's own
/// size, the texture's a bucket at least as large.
/// </summary>
internal readonly record struct GpuTextureRegion(GpuTexture Texture, int Width, int Height)
{
    /// <summary>The region as a UV rect (u0, v0, u1, v1) of the texture: PassConstants U0..V1, LookConstants.UvRect.</summary>
    public System.Numerics.Vector4 Uv => new(0, 0, (float)Width / Math.Max(Texture.Width, 1), (float)Height / Math.Max(Texture.Height, 1));
}
