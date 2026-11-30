using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// A long-lived committed texture (frame cache entries, kept 3D planes, LUTs, atlases, the output ring) with its persistent bindless views:
/// an SRV always, a UAV when <see cref="D3D12.ResourceFlagAllowUnorderedAccess"/>, an RTV when <see cref="D3D12.ResourceFlagAllowRenderTarget"/>.
/// <see cref="Usage"/> is how the last recorded pass left it (Dx12CommandList.Texture moves it). NV12 and P010 get one SRV per plane
/// (<see cref="Srv"/> luma R8/R16, <see cref="ChromaSrv"/> chroma RG8/RG16). Disposing frees the views; call it once no frame in flight reads them.
/// </summary>
internal sealed unsafe class Dx12Texture : IDisposable
{
    private readonly Dx12Device _gpu;
    private nint _resource;
    private nint _sharedHandle;
    private Dx12HeapPagePool.Lease _pageLease;
    private bool _discardOnFirstUse;
    private static long s_firstUseDiscards;

    private Dx12Texture(Dx12Device gpu, nint resource, in ResourceDesc desc, Dx12Usage usage, Dx12HeapPagePool.Lease pageLease = default)
    {
        _gpu = gpu;
        _resource = resource;
        Desc = desc;
        Usage = usage;
        _pageLease = pageLease;
    }

    public nint Resource => _resource;

    public ResourceDesc Desc { get; }

    public int Width => (int)Desc.Width;

    public int Height => (int)Desc.Height;

    public uint Format => Desc.Format;

    /// <summary>The persistent bindless SRV (luma for NV12/P010); <see cref="uint.MaxValue"/> none.</summary>
    public uint Srv { get; private set; } = uint.MaxValue;

    /// <summary>The chroma plane's SRV of an NV12/P010 texture; <see cref="uint.MaxValue"/> otherwise.</summary>
    public uint ChromaSrv { get; private set; } = uint.MaxValue;

    public uint Uav { get; private set; } = uint.MaxValue;

    public CpuDescriptor Rtv { get; private set; }

    public Dx12Usage Usage { get; set; }

    /// <summary>The device it lives on (fence-deferred disposal: GpuTexture.Retire).</summary>
    internal Dx12Device Device => _gpu;

    /// <summary>The NT handle another process opens it by (<see cref="CreateShared"/>); 0 for a private texture.</summary>
    public nint SharedHandle => _sharedHandle;

    /// <summary>True when backed by a 64 MB <c>CREATE_NOT_ZEROED</c> placed heap page (<see cref="Dx12HeapPagePool"/>).</summary>
    public bool IsPlaced => _pageLease.IsValid;

    /// <summary>Placement byte offset inside its 64 MB heap page (0 for committed textures).</summary>
    public ulong PlacementOffset => _pageLease.Offset;

    /// <summary>Aligned bytes occupied inside its 64 MB heap page (0 for committed textures).</summary>
    public ulong PlacementSize => _pageLease.Size;

    /// <summary>True when this placed texture sits in a <c>D3D12_HEAP_FLAG_CREATE_NOT_ZEROED</c> heap page.</summary>
    public bool UsedCreateNotZeroed => _pageLease.UsedCreateNotZeroed;

    /// <summary>
    /// v6.1.0 audit: true until the first <see cref="Use"/> of a placed page-pool texture. Its memory (a <c>CREATE_NOT_ZEROED</c> page, or
    /// one a released placement used before) holds garbage and stale compression metadata, so a first render-target / UAV use discards it.
    /// </summary>
    public bool PendingFirstUseDiscard => _discardOnFirstUse;

    /// <summary>Process-wide count of first-use discards recorded on placed page-pool textures (goldens).</summary>
    public static long FirstUseDiscards => Interlocked.Read(ref s_firstUseDiscards);

    /// <summary>A 2D texture in default (VRAM) memory, in <paramref name="usage"/> (enhanced: its layout; legacy: its state).</summary>
    public static Dx12Texture Create(Dx12Device gpu, int width, int height, uint format, uint flags = D3D12.ResourceFlagNone,
        Dx12Usage usage = Dx12Usage.Common, string? name = null) =>
        Make(gpu, D3D12.Texture2D(width, height, format, flags), D3D12.HeapFlagNone, usage, name);

    /// <summary>
    /// Places a 2D texture inside a 64 MB <c>CREATE_NOT_ZEROED</c> heap page from <paramref name="pages"/>; falls back
    /// seamlessly to a committed texture when oversized (&gt; 64 MB) or placement is refused.
    /// </summary>
    public static Dx12Texture CreatePlaced(Dx12Device gpu, Dx12HeapPagePool pages, int width, int height, uint format,
        uint flags = D3D12.ResourceFlagNone, Dx12Usage usage = Dx12Usage.Common, string? name = null)
    {
        var desc = D3D12.Texture2D(width, height, format, flags);
        var initial = usage == Dx12Usage.Undefined ? Dx12Usage.Common : usage;
        if (!pages.TryAllocate(desc, initial, name, out var resource, out var lease))
            return Make(gpu, desc, D3D12.HeapFlagNone, initial, name);

        // v6.1.0 audit: placed in pooled heap memory: RT/UAV-capable ones are discarded before their first render-target / UAV use.
        var texture = new Dx12Texture(gpu, resource, desc, initial, lease)
        {
            _discardOnFirstUse = (desc.Flags & (D3D12.ResourceFlagAllowRenderTarget | D3D12.ResourceFlagAllowUnorderedAccess)) != 0,
        };
        try
        {
            texture.Describe();
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A 2D texture in a shared heap, named <paramref name="sharedName"/> for another process (the editor opens the output ring this way:
    /// CompositorProtocol.OutputTexture, synchronized by CompositorProtocol.OutputFence instead of a keyed mutex).
    /// </summary>
    public static Dx12Texture CreateShared(Dx12Device gpu, int width, int height, uint format, string sharedName, uint flags = D3D12.ResourceFlagAllowRenderTarget)
    {
        var texture = Make(gpu, D3D12.Texture2D(width, height, format, flags | D3D12.ResourceFlagAllowSimultaneousAccess), D3D12.HeapFlagShared, Dx12Usage.Common, sharedName);
        texture.Simultaneous = true;
        try
        {
            Com.Check(gpu.Device.CreateSharedHandle(texture._resource, sharedName, out texture._sharedHandle), "CreateSharedHandle (texture)");
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Pass 6.0A5 C: a texture over an existing render-target resource (a composition swap chain's buffer, referenced here and released on
    /// Dispose) at <paramref name="usage"/>, with Make's views (its RTV for PSFinal).
    /// </summary>
    public static Dx12Texture Wrap(Dx12Device gpu, nint resource, int width, int height, uint format, Dx12Usage usage)
    {
        Com.AddRef(resource);
        var texture = new Dx12Texture(gpu, resource, D3D12.Texture2D(width, height, format, D3D12.ResourceFlagAllowRenderTarget), usage);
        try
        {
            texture.Describe();
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    private static Dx12Texture Make(Dx12Device gpu, in ResourceDesc desc, uint heapFlags, Dx12Usage usage, string? name)
    {
        gpu.CountTexture();
        var heap = D3D12.Heap(D3D12.HeapTypeDefault);
        nint resource;
        int hr;
        if (gpu.Capabilities.EnhancedBarriers)
        {
            var layout = Dx12Usages.Enhanced(usage == Dx12Usage.Undefined ? Dx12Usage.Common : usage).Layout;
            hr = new D3D12DeviceRef(gpu.Device10Pointer).CreateCommittedResource3(heap, heapFlags, ResourceDesc1.From(desc), layout, null, out resource);
        }
        else
        {
            hr = gpu.Device.CreateCommittedResource(heap, heapFlags, desc, Dx12Usages.Legacy(usage), null, out resource);
        }

        Com.Check(hr, "CreateCommittedResource " + (name ?? "texture"));
        if (name is not null)
            D3D12.Name(resource, name);
        var texture = new Dx12Texture(gpu, resource, desc, usage == Dx12Usage.Undefined ? Dx12Usage.Common : usage);
        try
        {
            texture.Describe();
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    private void Describe()
    {
        var descriptors = _gpu.Descriptors;
        if ((Desc.Flags & D3D12.ResourceFlagDenyShaderResource) == 0)
        {
            Srv = descriptors.AllocatePersistent();
            if (Format is Dxgi12Format.Nv12 or Dxgi12Format.P010)
            {
                var tenBit = Format == Dxgi12Format.P010;
                descriptors.WriteTexture2DSrv(Srv, _resource, tenBit ? Dxgi12Format.R16Unorm : Dxgi12Format.R8Unorm, planeSlice: 0);
                ChromaSrv = descriptors.AllocatePersistent();
                descriptors.WriteTexture2DSrv(ChromaSrv, _resource, tenBit ? Dxgi12Format.R16G16Unorm : Dxgi12Format.R8G8Unorm, planeSlice: 1);
            }
            else
            {
                descriptors.WriteTexture2DSrv(Srv, _resource, Format, Desc.MipLevels);
            }
        }

        if ((Desc.Flags & D3D12.ResourceFlagAllowUnorderedAccess) != 0 && Format is not (Dxgi12Format.Nv12 or Dxgi12Format.P010))
        {
            Uav = descriptors.AllocatePersistent();
            descriptors.WriteTexture2DUav(Uav, _resource, Format);
        }

        if ((Desc.Flags & D3D12.ResourceFlagAllowRenderTarget) != 0)
        {
            Rtv = descriptors.AllocateRtv();
            descriptors.WriteRtv(Rtv, _resource, Format);
        }
    }

    /// <summary>
    /// True for a simultaneous-access texture (<see cref="CreateShared"/>): another device reads it, so on enhanced barriers its layout stays
    /// COMMON and only sync and access change.
    /// </summary>
    public bool Simultaneous { get; private set; }

    // The list whose barriers last moved Usage: Usage follows recording order, so two lists recording barriers on one texture between their
    // submissions would track it wrongly (the GPU runs them in submission order). Checked in debug builds.
    private Dx12CommandList? _recorder;

    /// <summary>Records the barrier that moves the texture to <paramref name="usage"/> (nothing when it is already there).</summary>
    public void Use(Dx12CommandList list, Dx12Usage usage)
    {
        System.Diagnostics.Debug.Assert(_recorder is null || ReferenceEquals(_recorder, list) || !_recorder.IsRecording,
            "Two command lists record barriers on one texture between their submissions.");
        _recorder = list;
        if (_discardOnFirstUse)
        {
            // Only the first use decides: a copy or a shader read first means the contents were initialized (or never needed) otherwise.
            _discardOnFirstUse = false;
            if (usage is Dx12Usage.RenderTarget or Dx12Usage.UnorderedAccess)
            {
                DiscardForFirstUse(list, usage);
                Usage = usage;
                return;
            }
        }

        list.Texture(_resource, Usage, usage, commonLayout: Simultaneous);
        Usage = usage;
    }

    // v6.1.0 audit: initializes a placed page-pool texture's memory before its first render-target / UAV write. Enhanced barriers: one
    // LayoutBefore UNDEFINED barrier with TEXTURE_BARRIER_FLAG_DISCARD (its page's previous resident was fence-retired, so nothing to wait
    // for). Legacy: DiscardResource in RENDER_TARGET (RT-capable) or UNORDERED_ACCESS (UAV-only), then on to the usage asked.
    private void DiscardForFirstUse(Dx12CommandList list, Dx12Usage usage)
    {
        Interlocked.Increment(ref s_firstUseDiscards);
        if (_gpu.Capabilities.EnhancedBarriers)
        {
            list.Texture(_resource, Dx12Usage.Undefined, usage, discard: true);
            return;
        }

        var discardIn = (Desc.Flags & D3D12.ResourceFlagAllowRenderTarget) != 0 ? Dx12Usage.RenderTarget : Dx12Usage.UnorderedAccess;
        list.Texture(_resource, Usage, discardIn);
        list.FlushBarriers();
        list.List.DiscardResource(_resource);
        list.Texture(_resource, discardIn, usage);
    }

    /// <summary>
    /// The layout of subresource <paramref name="subresource"/> in a buffer (GetCopyableFootprints: rows padded to 256 bytes) and the bytes
    /// the buffer needs, for readbacks and uploads (CopyTextureRegion with <see cref="TextureCopyLocation.TypePlacedFootprint"/>).
    /// </summary>
    public (PlacedSubresourceFootprint Footprint, ulong TotalBytes) Footprint(uint subresource = 0)
    {
        PlacedSubresourceFootprint footprint;
        ulong total;
        var desc = Desc;
        _gpu.Device.GetCopyableFootprints(desc, subresource, 1, 0, &footprint, null, null, &total);
        return (footprint, total);
    }

    /// <summary>Records a copy of subresource <paramref name="subresource"/> into <paramref name="buffer"/> at its footprint (the texture must be a copy source).</summary>
    public void CopyTo(Dx12CommandList list, nint buffer, uint subresource = 0)
    {
        var (footprint, _) = Footprint(subresource);
        var source = new TextureCopyLocation { Resource = _resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = subresource };
        var destination = new TextureCopyLocation
        {
            Resource = buffer,
            Type = TextureCopyLocation.TypePlacedFootprint,
            FootprintOffset = footprint.Offset,
            FootprintFormat = footprint.Format,
            FootprintWidth = footprint.Width,
            FootprintHeight = footprint.Height,
            FootprintDepth = footprint.Depth,
            FootprintRowPitch = footprint.RowPitch,
        };
        list.FlushBarriers();
        list.List.CopyTextureRegion(&destination, 0, 0, 0, &source, null);
    }

    public void Dispose()
    {
        var descriptors = _gpu.Descriptors;
        if (Srv != uint.MaxValue)
            descriptors.FreePersistent(Srv);
        if (ChromaSrv != uint.MaxValue)
            descriptors.FreePersistent(ChromaSrv);
        if (Uav != uint.MaxValue)
            descriptors.FreePersistent(Uav);
        if (Rtv.Ptr != 0)
            descriptors.FreeRtv(Rtv);
        (Srv, ChromaSrv, Uav, Rtv) = (uint.MaxValue, uint.MaxValue, uint.MaxValue, default);
        if (_sharedHandle != 0)
        {
            HandPegApp.Native.Kernel32.CloseHandle(_sharedHandle);
            _sharedHandle = 0;
        }

        Com.Release(ref _resource);
        var lease = _pageLease;
        _pageLease = default;
        lease.Release();
    }
}
