using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
using D3D12Native = HandPegApp.Compositor.Native.D3D12;

namespace HandPegApp.Compositor;

// ----- The compositor's device (Pass 6.0A3 contract: pure Direct3D 12) -----
//
// GpuDevice is the Direct3D 12 device of the out-of-process compositor worker (Dx12Device: queues, bindless heap, upload ring,
// transient heap, pipeline library, capability ladder; D3D12 WARP as the software fallback). No D3D11 type, keyed mutex or
// ID3D10Multithread lock is named here. The retiring D3D11 backend lives entirely in src\Compositor\Native\D3D11.cs, which completes
// this partial class through the bodiless "partial void Legacy..." hooks below: deleting that file removes the hooks' bodies, makes
// Create a D3D12 device and needs no edit here.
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
internal sealed unsafe partial class GpuDevice : IDisposable
{
    /// <summary>
    /// The Direct3D 12 device: queues, bindless heap, upload ring, transient heap, pipeline library. Null only on a device of the retiring
    /// D3D11 backend (made by <see cref="Create"/> while src\Compositor\Native\D3D11.cs exists).
    /// </summary>
    public Dx12Device? D3D12 { get; private set; }

    /// <summary>The graphics API of this device (D3D12; the retiring backend reports its own through its hook).</summary>
    public GpuRenderBackend Backend
    {
        get
        {
            var backend = D3D12 is null ? GpuRenderBackend.Unknown : GpuRenderBackend.D3D12;
            if (D3D12 is null)
                LegacyBackend(ref backend);
            return backend;
        }
    }

    /// <summary>The native device (ID3D12Device*); the retiring backend's own device pointer on its devices; 0 once disposed.</summary>
    public nint DevicePointer
    {
        get
        {
            var pointer = D3D12?.DevicePointer ?? 0;
            if (pointer == 0)
                LegacyDevicePointer(ref pointer);
            return pointer;
        }
    }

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
    /// non-zero, else Windows' high-performance GPU; D3D12 WARP when no hardware device works and <paramref name="allowWarp"/> is set. While
    /// the retiring D3D11 backend's file exists its hook makes the device; once it is deleted this is <see cref="CreateD3D12"/>.
    /// </summary>
    public static GpuDevice Create(int adapterIndex, long luid = 0, bool allowWarp = true)
    {
        // Law 1: nothing makes a GPU device in the editor before its first frame; a breadcrumb names a caller that does.
        if (GpuProcess.IsEditor && !StartupTrace.FirstFrameDrawn)
            GpuNativeBreadcrumbs.Mark("Law1", "a GPU device was made in the editor before Frame 1");
        GpuDevice? legacy = null;
        CreateLegacy(adapterIndex, luid, allowWarp, ref legacy);
        return legacy ?? CreateD3D12(adapterIndex, luid, allowWarp);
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
        if (D3D12 is { } d3d12)
        {
            d3d12.CheckAlive();
            return;
        }

        var reason = 0;
        LegacyRemovedReason(ref reason);
        if (reason < 0)
            throw new GpuException(reason, "The graphics device");
    }

    /// <summary>
    /// Count of textures created on this device (any thread; decode lanes create theirs too). Published as ControlBlock.TexturesMade to
    /// prove the 3D view's enter/exit creates none after its first frame.
    /// </summary>
    public int TexturesMade => D3D12?.TexturesMade ?? Volatile.Read(ref _texturesMade);

    // The retiring backend's count (a D3D12 device counts in Dx12Device.CountTexture).
    private int _texturesMade;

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
        if (D3D12 is { } d3d12)
            return new GpuTexture(Dx12Texture.Create(d3d12, width, height, format, ResourceFlags(use), Dx12Usage.Common, name)) { Views = use };

        GpuTexture? made = null;
        LegacyTexture(width, height, format, (use & GpuTextureUse.RenderTarget) != 0, ref made);
        return made ?? throw NoDevice();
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

    private static uint ResourceFlags(GpuTextureUse use) =>
        ((use & GpuTextureUse.RenderTarget) != 0 ? D3D12Native.ResourceFlagAllowRenderTarget : D3D12Native.ResourceFlagNone)
        | ((use & GpuTextureUse.UnorderedAccess) != 0 ? D3D12Native.ResourceFlagAllowUnorderedAccess : D3D12Native.ResourceFlagNone);

    private static InvalidOperationException NoDevice() => new("This GPU device has no Direct3D 12 device (disposed, or made by the retiring backend).");

    /// <summary>
    /// Returns driver-held memory between frames (worker trim). A D3D12 device trims its own pools and heaps instead (TexturePool.ReleaseFree,
    /// the transient heap, the frame cache): there is no IDXGIDevice3::Trim for D3D12, so this is false. The retiring backend trims through
    /// its hook.
    /// </summary>
    public bool Trim()
    {
        var trimmed = false;
        if (D3D12 is null)
            LegacyTrim(ref trimmed);
        return trimmed;
    }

    public void Dispose()
    {
        // A live D3D12 device's textures go only once its queues are idle (the GPU may still read them); a removed one's work never runs
        // again. Dx12Device.Dispose itself keeps its objects when the device does not go idle.
        if (D3D12 is { } d3d12 && d3d12.CaptureRemoval() >= 0 && !d3d12.WaitIdle(1000))
            GpuNativeBreadcrumbs.Mark("D3D12", "the device was not idle at Dispose: its pooled textures are kept, not freed under the GPU");
        else
            Textures.Dispose();
        D3D12?.Dispose();
        D3D12 = null;
        DisposeLegacy();
    }

    // ----- Hooks the retiring D3D11 backend (src\Compositor\Native\D3D11.cs) implements; bodiless (and their calls gone) once it is deleted -----

    static partial void CreateLegacy(int adapterIndex, long luid, bool allowWarp, ref GpuDevice? made);

    partial void LegacyBackend(ref GpuRenderBackend backend);

    partial void LegacyDevicePointer(ref nint pointer);

    partial void LegacyRemovedReason(ref int reason);

    partial void LegacyTexture(int width, int height, uint format, bool renderTarget, ref GpuTexture? made);

    partial void LegacyTrim(ref bool trimmed);

    partial void DisposeLegacy();
}

/// <summary>
/// A texture of the compositor: a Direct3D 12 committed texture (<see cref="Dx12"/>) with its persistent bindless SRV (luma and chroma for
/// NV12/P010), its UAV and its RTV, as <see cref="GpuTextureUse"/> asked. <see cref="Use"/> records the barrier a pass needs. Dispose frees
/// the views and the resource: call it once no submitted list reads it (<see cref="TexturePool"/> defers that for its own).
/// </summary>
internal sealed partial class GpuTexture : IDisposable
{
    private Dx12Texture? _dx12;

    public GpuTexture(Dx12Texture texture)
    {
        _dx12 = texture;
        Width = texture.Width;
        Height = texture.Height;
        Format = texture.Format;
    }

    /// <summary>The Direct3D 12 texture; null on a texture of the retiring D3D11 backend, and once disposed.</summary>
    public Dx12Texture? Dx12 => _dx12;

    /// <summary>The native resource (ID3D12Resource*; the retiring backend's texture on its textures); 0 once disposed.</summary>
    public nint Resource
    {
        get
        {
            var resource = _dx12?.Resource ?? 0;
            if (resource == 0)
                LegacyResource(ref resource);
            return resource;
        }
    }

    /// <summary>The persistent bindless SRV index (the luma plane's for NV12/P010); <see cref="uint.MaxValue"/> none.</summary>
    public uint SrvIndex => _dx12?.Srv ?? uint.MaxValue;

    /// <summary>The chroma plane's bindless SRV index of an NV12/P010 texture; <see cref="uint.MaxValue"/> otherwise.</summary>
    public uint ChromaSrvIndex => _dx12?.ChromaSrv ?? uint.MaxValue;

    /// <summary>The persistent bindless UAV index (<see cref="GpuTextureUse.UnorderedAccess"/>); <see cref="uint.MaxValue"/> none.</summary>
    public uint UavIndex => _dx12?.Uav ?? uint.MaxValue;

    /// <summary>The RTV in the device's CPU RTV heap (<see cref="GpuTextureUse.RenderTarget"/>); Ptr 0 none.</summary>
    public CpuDescriptor RtvHandle => _dx12?.Rtv ?? default;

    /// <summary>The NT handle other processes open it by (a shared texture: GpuDevice.CreateSharedTexture); 0 for a private one.</summary>
    public nint SharedHandle => _dx12?.SharedHandle ?? 0;

    public int Width { get; }

    public int Height { get; }

    public uint Format { get; }

    /// <summary>True while rented from <see cref="TexturePool"/>.</summary>
    public bool Rented { get; set; }

    /// <summary>The views it was made with (the pool's key with size and format).</summary>
    public GpuTextureUse Views { get; init; }

    /// <summary>Records the barrier that moves it to <paramref name="usage"/> on <paramref name="list"/> (nothing when it is already there).</summary>
    public void Use(Dx12CommandList list, Dx12Usage usage) =>
        (_dx12 ?? throw new InvalidOperationException("Not a Direct3D 12 texture.")).Use(list, usage);

    public void Dispose()
    {
        _dx12?.Dispose();
        _dx12 = null;
        DisposeLegacy();
    }

    partial void LegacyResource(ref nint resource);

    partial void DisposeLegacy();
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
    private long _frame;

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

        var made = gpu.CreateTexture(width, height, format, use);
        made.Rented = true;
        _rented.Add(made);
        return made;
    }

    /// <summary>Returns one texture before the frame ends.</summary>
    public void Return(GpuTexture texture)
    {
        if (!texture.Rented)
            return;
        texture.Rented = false;
        _rented.Remove(texture);
        _free.Add((texture, _frame));
    }

    /// <summary>Returns every rented texture (once a layer is drawn, its working textures are free for the next).</summary>
    public void ReturnAll()
    {
        foreach (var texture in _rented)
        {
            texture.Rented = false;
            _free.Add((texture, _frame));
        }

        _rented.Clear();
    }

    /// <summary>Number of frames ended; returned textures are stamped with their last-use frame.</summary>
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
            if (_frame - _free[i].LastUsed > 240)
            {
                Retire(_free[i].Texture);
                _free.RemoveAt(i);
            }
        }

        Collect();
    }

    // Frees now on a device without a graphics queue fence (the retiring backend), else once the graphics queue passes its current value.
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
