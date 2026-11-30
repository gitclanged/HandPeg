using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// App-owned 64 MB (<see cref="GpuDevice.HeapPageBytes"/>) <c>D3D12_HEAP_FLAG_CREATE_NOT_ZEROED</c> placed heap page
/// allocator for <see cref="TexturePool"/> (Pass 6.0A4 B12 / Pass 6.1.1 DX12 Turbo).
/// <para>
/// Pooled render textures are placed into 64 MB <c>ID3D12Heap</c> pages with first-fit interval sub-allocation
/// (aligned to <see cref="D3D12.PlacementAlignment"/> / driver allocation alignment). When every placed texture in a
/// page has retired past its graphics fence and been disposed, the empty 64 MB heap is released immediately so commit
/// returns deterministically to Windows across all drivers (NVIDIA, AMD, Intel, Qualcomm Adreno, and WARP).
/// Textures larger than one page fall back seamlessly to committed allocations.
/// </para>
/// </summary>
internal sealed unsafe class Dx12HeapPagePool : IDisposable
{
    internal enum HeapCategory : byte
    {
        All = 0,
        RtDs = 1,
        NonRtDs = 2,
    }

    internal sealed class Page(nint heap, ulong size, HeapCategory category, bool notZeroed)
    {
        public nint Heap = heap;
        public readonly ulong Size = size;
        public readonly HeapCategory Category = category;
        public readonly bool NotZeroed = notZeroed;
        public readonly List<(ulong Offset, ulong Size)> Free = [(0, size)];
        public int LiveCount;
        public ulong AllocatedBytes;
    }

    /// <summary>Value-type lease held by a placed <see cref="Dx12Texture"/>; zero managed allocation on release.</summary>
    internal readonly struct Lease
    {
        private readonly Dx12HeapPagePool? _owner;
        private readonly Page? _page;

        internal Lease(Dx12HeapPagePool owner, Page page, ulong offset, ulong size) =>
            (_owner, _page, Offset, Size) = (owner, page, offset, size);

        public ulong Offset { get; }

        public ulong Size { get; }

        public bool IsValid => _owner is not null && _page is not null;

        public bool UsedCreateNotZeroed => _page?.NotZeroed ?? false;

        internal void Release()
        {
            if (_owner is not null && _page is not null)
                _owner.Release(_page, Offset, Size);
        }
    }

    private readonly Dx12Device _gpu;
    private readonly ulong _pageBytes;
    private readonly Lock _gate = new();
    private readonly List<Page> _pages = [];
    private bool _disposed;

    private int _totalPlacements;
    private int _livePlacements;
    private int _committedFallbacks;
    private int _pagesCreated;
    private int _pagesReleased;
    private int _notZeroedPages;
    private ulong _allocatedBytes;

    public Dx12HeapPagePool(Dx12Device gpu, ulong pageBytes = GpuDevice.HeapPageBytes)
    {
        _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
        _pageBytes = RoundUp(Math.Max(pageBytes, D3D12.PlacementAlignment), D3D12.PlacementAlignment);
    }

    /// <summary>Configured size of each placed heap page in bytes (64 MB by default).</summary>
    public ulong PageBytes => _pageBytes;

    /// <summary>Active 64 MB <c>ID3D12Heap</c> pages currently held.</summary>
    public int PageCount
    {
        get { lock (_gate) return _pages.Count; }
    }

    /// <summary>Total committed bytes across all active placed heap pages.</summary>
    public ulong CommittedBytes
    {
        get { lock (_gate) return (ulong)_pages.Count * _pageBytes; }
    }

    /// <summary>Bytes currently occupied by live placed textures inside active pages.</summary>
    public ulong AllocatedBytes
    {
        get { lock (_gate) return _allocatedBytes; }
    }

    /// <summary>Live placed textures currently backed by pages of this pool.</summary>
    public int LivePlacements
    {
        get { lock (_gate) return _livePlacements; }
    }

    /// <summary>Total placed textures allocated since creation.</summary>
    public int TotalPlacements
    {
        get { lock (_gate) return _totalPlacements; }
    }

    /// <summary>Textures that fell back to committed resources (oversized &gt; PageBytes or placement refused).</summary>
    public int CommittedFallbacks
    {
        get { lock (_gate) return _committedFallbacks; }
    }

    /// <summary>Total 64 MB pages created, and empty pages deterministically released back to the OS.</summary>
    public int PagesCreated
    {
        get { lock (_gate) return _pagesCreated; }
    }

    public int PagesReleased
    {
        get { lock (_gate) return _pagesReleased; }
    }

    /// <summary>Number of pages created with <see cref="D3D12.HeapFlagCreateNotZeroed"/>.</summary>
    public int CreateNotZeroedPages
    {
        get { lock (_gate) return _notZeroedPages; }
    }

    /// <summary>
    /// Attempts to place a 2D texture described by <paramref name="desc"/> inside a 64 MB <c>CREATE_NOT_ZEROED</c>
    /// heap page. Returns false (leaving no leaked heap interval or resource) when the texture exceeds
    /// <see cref="PageBytes"/> or placement fails so the caller falls back cleanly to a committed texture.
    /// </summary>
    public bool TryAllocate(in ResourceDesc desc, Dx12Usage usage, string? name, out nint resource, out Lease lease)
    {
        resource = 0;
        lease = default;

        var info = _gpu.Device.GetResourceAllocationInfo(desc);
        var alignment = Math.Max(info.Alignment, D3D12.PlacementAlignment);
        var size = RoundUp(info.SizeInBytes, alignment);
        if (info.SizeInBytes == 0 || size == 0 || size > _pageBytes)
        {
            lock (_gate)
                _committedFallbacks++;
            return false;
        }

        var category = CategoryFor(desc.Flags);
        Page? page = null;
        ulong offset = 0;

        lock (_gate)
        {
            if (_disposed)
                return false;

            for (var i = 0; i < _pages.Count; i++)
            {
                var candidate = _pages[i];
                if (candidate.Category != category)
                    continue;
                if (TryTake(candidate.Free, size, alignment, out offset))
                {
                    page = candidate;
                    break;
                }
            }

            if (page is null)
            {
                page = CreatePage(category);
                if (page is null)
                {
                    _committedFallbacks++;
                    return false;
                }

                if (!TryTake(page.Free, size, alignment, out offset))
                {
                    Com.Release(ref page.Heap);
                    _committedFallbacks++;
                    return false;
                }

                _pages.Add(page);
                _pagesCreated++;
                if (page.NotZeroed)
                    _notZeroedPages++;
            }

            page.LiveCount++;
            page.AllocatedBytes += size;
            _allocatedBytes += size;
            _livePlacements++;
            _totalPlacements++;
        }

        int hr;
        if (_gpu.Capabilities.EnhancedBarriers)
        {
            var layout = Dx12Usages.Enhanced(usage == Dx12Usage.Undefined ? Dx12Usage.Common : usage).Layout;
            hr = new D3D12DeviceRef(_gpu.Device10Pointer).CreatePlacedResource2(page.Heap, offset, ResourceDesc1.From(desc), layout, null, out resource);
        }
        else
        {
            hr = _gpu.Device.CreatePlacedResource(page.Heap, offset, desc, Dx12Usages.Legacy(usage), null, out resource);
        }

        if (hr < 0 || resource == 0)
        {
            // Roll back the reserved interval (Release drops the page automatically if its LiveCount hits 0).
            Release(page, offset, size);
            lock (_gate)
            {
                _totalPlacements--;
                _committedFallbacks++;
            }

            resource = 0;
            return false;
        }

        _gpu.CountTexture();
        if (name is not null)
            D3D12.Name(resource, name);

        lease = new Lease(this, page, offset, size);
        return true;
    }

    private void Release(Page page, ulong offset, ulong size)
    {
        nint heapToRelease = 0;
        lock (_gate)
        {
            FreeInterval(page.Free, offset, size);
            if (page.LiveCount > 0)
                page.LiveCount--;
            page.AllocatedBytes = page.AllocatedBytes >= size ? page.AllocatedBytes - size : 0;
            _allocatedBytes = _allocatedBytes >= size ? _allocatedBytes - size : 0;
            if (_livePlacements > 0)
                _livePlacements--;

            // Deterministic commit return: release the 64 MB heap the moment its last placed texture retires.
            if (page.LiveCount == 0 && _pages.Remove(page))
            {
                heapToRelease = page.Heap;
                page.Heap = 0;
                _pagesReleased++;
            }
        }

        if (heapToRelease != 0)
            Com.Release(ref heapToRelease);
    }

    private HeapCategory CategoryFor(uint resourceFlags)
    {
        if (_gpu.Capabilities.ResourceHeapTier >= D3D12.ResourceHeapTier2)
            return HeapCategory.All;
        var isRtDs = (resourceFlags & (D3D12.ResourceFlagAllowRenderTarget | D3D12.ResourceFlagAllowDepthStencil)) != 0;
        return isRtDs ? HeapCategory.RtDs : HeapCategory.NonRtDs;
    }

    private Page? CreatePage(HeapCategory category)
    {
        var categoryFlag = category switch
        {
            HeapCategory.RtDs => D3D12.HeapFlagAllowOnlyRtDsTextures,
            HeapCategory.NonRtDs => D3D12.HeapFlagAllowOnlyNonRtDsTextures,
            _ => D3D12.HeapFlagAllowAllBuffersAndTextures,
        };

        var notZeroed = true;
        var desc = new HeapDesc
        {
            SizeInBytes = _pageBytes,
            Properties = D3D12.Heap(D3D12.HeapTypeDefault),
            Alignment = D3D12.PlacementAlignment,
            Flags = categoryFlag | D3D12.HeapFlagCreateNotZeroed,
        };

        if (_gpu.Device.CreateHeap(desc, out var heap) < 0)
        {
            notZeroed = false;
            desc.Flags = categoryFlag;
            if (_gpu.Device.CreateHeap(desc, out heap) < 0)
                return null;
        }

        D3D12.Name(heap, "HandPeg pool 64MB page");
        return new Page(heap, _pageBytes, category, notZeroed);
    }

    private static bool TryTake(List<(ulong Offset, ulong Size)> free, ulong size, ulong alignment, out ulong allocatedOffset)
    {
        for (var i = 0; i < free.Count; i++)
        {
            var (start, room) = free[i];
            var aligned = RoundUp(start, alignment);
            var pad = aligned - start;
            if (room < pad || room - pad < size)
                continue;

            var tailStart = aligned + size;
            var tailSize = start + room - tailStart;
            free.RemoveAt(i);
            if (pad > 0)
                free.Insert(i++, (start, pad));
            if (tailSize > 0)
                free.Insert(i, (tailStart, tailSize));

            allocatedOffset = aligned;
            return true;
        }

        allocatedOffset = 0;
        return false;
    }

    private static void FreeInterval(List<(ulong Offset, ulong Size)> free, ulong offset, ulong size)
    {
        var at = 0;
        while (at < free.Count && free[at].Offset < offset)
            at++;
        free.Insert(at, (offset, size));

        if (at + 1 < free.Count && free[at].Offset + free[at].Size == free[at + 1].Offset)
        {
            free[at] = (free[at].Offset, free[at].Size + free[at + 1].Size);
            free.RemoveAt(at + 1);
        }

        if (at > 0 && free[at - 1].Offset + free[at - 1].Size == free[at].Offset)
        {
            free[at - 1] = (free[at - 1].Offset, free[at - 1].Size + free[at].Size);
            free.RemoveAt(at);
        }
    }

    private static ulong RoundUp(ulong value, ulong alignment) =>
        value == 0 ? 0 : (value + alignment - 1) & ~(alignment - 1);

    public void Dispose()
    {
        List<nint> heaps;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            heaps = new List<nint>(_pages.Count);
            foreach (var page in _pages)
            {
                if (page.Heap != 0)
                {
                    heaps.Add(page.Heap);
                    page.Heap = 0;
                }
            }

            _pages.Clear();
            _allocatedBytes = 0;
            _livePlacements = 0;
        }

        foreach (var h in heaps)
        {
            var heap = h;
            Com.Release(ref heap);
        }
    }
}
