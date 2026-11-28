using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// How a resource is used, in one word, on both barrier models: each usage maps to an enhanced barrier's sync, access and layout
/// (ID3D12GraphicsCommandList7::Barrier) and to a legacy D3D12_RESOURCE_STATES value (ResourceBarrier), so passes say what they do and the
/// command list picks the model the device has.
/// </summary>
internal enum Dx12Usage
{
    /// <summary>Contents undefined (first use of a transient or aliased texture): only ever a "before", and it discards.</summary>
    Undefined,

    /// <summary>COMMON (any queue; presentation and cross-API sharing).</summary>
    Common,
    RenderTarget,

    /// <summary>Read by pixel and compute shaders on the direct queue.</summary>
    ShaderResource,

    /// <summary>
    /// Read at once by the graphics queue's compositing and the async compute queue's scopes and optical flow (GENERIC_READ, no queue-specific
    /// layout): a decoded frame stays here so neither queue transitions it while the other reads (zero-copy simultaneous read).
    /// </summary>
    SharedRead,
    UnorderedAccess,
    CopySource,
    CopyDest,

    /// <summary>Buffers only: a constant buffer.</summary>
    ConstantBuffer,

    /// <summary>Buffers only: ExecuteIndirect arguments (sparse tile culling).</summary>
    IndirectArgument,
    VideoDecodeWrite,
    VideoDecodeRead,

    /// <summary>Buffers only: a raytracing acceleration structure being read by shaders.</summary>
    AccelerationStructureRead,

    /// <summary>Buffers only: a raytracing acceleration structure being built.</summary>
    AccelerationStructureWrite,

    /// <summary>Unordered access by compute dispatches only (review F16: a compute kernel's buffer syncs with compute, not every shading stage).</summary>
    ComputeUnorderedAccess,

    /// <summary>Written by ClearUnorderedAccessView* only (review F16: a reset syncs with the clear alone).</summary>
    ClearUnorderedAccess,
}

/// <summary>The barrier terms of each <see cref="Dx12Usage"/>.</summary>
internal static class Dx12Usages
{
    public static (uint Sync, uint Access, uint Layout) Enhanced(Dx12Usage usage) => usage switch
    {
        Dx12Usage.Undefined => (D3D12.SyncNone, D3D12.AccessNoAccess, D3D12.LayoutUndefined),
        Dx12Usage.Common => (D3D12.SyncAll, D3D12.AccessCommon, D3D12.LayoutCommon),
        Dx12Usage.RenderTarget => (D3D12.SyncRenderTarget, D3D12.AccessRenderTarget, D3D12.LayoutRenderTarget),
        Dx12Usage.ShaderResource => (D3D12.SyncAllShading, D3D12.AccessShaderResource, D3D12.LayoutShaderResource),
        Dx12Usage.SharedRead => (D3D12.SyncAllShading | D3D12.SyncCopy, D3D12.AccessShaderResource | D3D12.AccessCopySource, D3D12.LayoutGenericRead),
        Dx12Usage.UnorderedAccess => (D3D12.SyncAllShading | D3D12.SyncClearUnorderedAccessView, D3D12.AccessUnorderedAccess, D3D12.LayoutUnorderedAccess),
        Dx12Usage.CopySource => (D3D12.SyncCopy, D3D12.AccessCopySource, D3D12.LayoutCopySource),
        Dx12Usage.CopyDest => (D3D12.SyncCopy, D3D12.AccessCopyDest, D3D12.LayoutCopyDest),
        Dx12Usage.ConstantBuffer => (D3D12.SyncAllShading, D3D12.AccessConstantBuffer, D3D12.LayoutUndefined),
        Dx12Usage.IndirectArgument => (D3D12.SyncExecuteIndirect, D3D12.AccessIndirectArgument, D3D12.LayoutUndefined),
        Dx12Usage.VideoDecodeWrite => (D3D12.SyncVideoDecode, D3D12.AccessVideoDecodeWrite, D3D12.LayoutVideoDecodeWrite),
        Dx12Usage.VideoDecodeRead => (D3D12.SyncVideoDecode, D3D12.AccessVideoDecodeRead, D3D12.LayoutVideoDecodeRead),
        Dx12Usage.AccelerationStructureRead => (D3D12.SyncRaytracing | D3D12.SyncAllShading, D3D12.AccessRaytracingAccelerationStructureRead, D3D12.LayoutUndefined),
        Dx12Usage.AccelerationStructureWrite => (D3D12.SyncBuildRaytracingAccelerationStructure, D3D12.AccessRaytracingAccelerationStructureWrite, D3D12.LayoutUndefined),
        Dx12Usage.ComputeUnorderedAccess => (D3D12.SyncComputeShading, D3D12.AccessUnorderedAccess, D3D12.LayoutUnorderedAccess),
        Dx12Usage.ClearUnorderedAccess => (D3D12.SyncClearUnorderedAccessView, D3D12.AccessUnorderedAccess, D3D12.LayoutUnorderedAccess),
        _ => (D3D12.SyncAll, D3D12.AccessCommon, D3D12.LayoutCommon),
    };

    public static uint Legacy(Dx12Usage usage) => usage switch
    {
        Dx12Usage.Undefined or Dx12Usage.Common => D3D12.StateCommon,
        Dx12Usage.RenderTarget => D3D12.StateRenderTarget,
        Dx12Usage.ShaderResource => D3D12.StateAllShaderResource,
        Dx12Usage.SharedRead => D3D12.StateAllShaderResource | D3D12.StateCopySource,
        Dx12Usage.UnorderedAccess or Dx12Usage.ComputeUnorderedAccess or Dx12Usage.ClearUnorderedAccess => D3D12.StateUnorderedAccess,
        Dx12Usage.CopySource => D3D12.StateCopySource,
        Dx12Usage.CopyDest => D3D12.StateCopyDest,
        Dx12Usage.ConstantBuffer => D3D12.StateVertexAndConstantBuffer,
        Dx12Usage.IndirectArgument => D3D12.StateIndirectArgument,
        Dx12Usage.VideoDecodeWrite => D3D12.StateVideoDecodeWrite,
        Dx12Usage.VideoDecodeRead => D3D12.StateVideoDecodeRead,
        Dx12Usage.AccelerationStructureRead or Dx12Usage.AccelerationStructureWrite => D3D12.StateRaytracingAccelerationStructure,
        _ => D3D12.StateCommon,
    };

    /// <summary>Whether a usage is unordered access: a usage to itself is then a UAV barrier between writes, not a no-op.</summary>
    public static bool IsUnordered(Dx12Usage usage) => usage is Dx12Usage.UnorderedAccess or Dx12Usage.ComputeUnorderedAccess or Dx12Usage.ClearUnorderedAccess;
}

/// <summary>
/// A command list and its allocators (one per frame in flight, each reused once its last submission's fence has passed) for one queue type,
/// with batched barriers in the device's model. Not thread-safe: one recording thread per list (record several lists for parallel work).
/// </summary>
internal sealed unsafe class Dx12CommandList : IDisposable
{
    public const int FramesInFlight = 3;

    private readonly Dx12Device _gpu;
    private readonly Dx12Queue _queue;
    private readonly nint[] _allocators = new nint[FramesInFlight];
    private readonly ulong[] _allocatorDone = new ulong[FramesInFlight];
    private nint _list, _list4, _list7;
    private int _current = -1;
    private readonly bool _enhanced;

    // Pending barriers, flushed together before the next command that needs them.
    private readonly TextureBarrier[] _textures = new TextureBarrier[32];
    private readonly BufferBarrier[] _buffers = new BufferBarrier[16];
    private readonly ResourceBarrier[] _legacy = new ResourceBarrier[48];
    private int _textureCount, _bufferCount, _legacyCount;

    private Dx12CommandList(Dx12Device gpu, Dx12Queue queue)
    {
        _gpu = gpu;
        _queue = queue;
        _enhanced = gpu.Capabilities.EnhancedBarriers;
    }

    /// <summary>The list (ID3D12GraphicsCommandList; compute and copy lists share the interface).</summary>
    public D3D12ListRef List => new(_list);

    public nint Pointer => _list;

    /// <summary>ID3D12GraphicsCommandList4 (render passes, DXR); 0 without it.</summary>
    public nint List4Pointer => _list4;

    /// <summary>ID3D12GraphicsCommandList7 (enhanced barriers); 0 without it.</summary>
    public nint List7Pointer => _list7;

    public Dx12Queue Queue => _queue;

    public bool IsRecording { get; private set; }

    /// <summary>The fence value of the last <see cref="Submit"/> (0 before the first).</summary>
    public ulong LastSubmitted { get; private set; }

    /// <summary>A list for a direct, compute or copy queue (video queues record ID3D12VideoDecodeCommandList: the decode lane's own).</summary>
    public static Dx12CommandList Create(Dx12Device gpu, Dx12Queue queue, string name)
    {
        if (queue.Type is not (D3D12.CommandListDirect or D3D12.CommandListCompute or D3D12.CommandListCopy))
            throw new ArgumentException("Dx12CommandList records direct, compute and copy queues only.", nameof(queue));
        var list = new Dx12CommandList(gpu, queue);
        try
        {
            for (var i = 0; i < FramesInFlight; i++)
                Com.Check(gpu.Device.CreateCommandAllocator(queue.Type, out list._allocators[i]), "CreateCommandAllocator " + name);
            Com.Check(gpu.Device.CreateCommandList(queue.Type, list._allocators[0], 0, Iid.D3D12GraphicsCommandList, out list._list), "CreateCommandList " + name);
            Com.Check(list.List.Close(), "ID3D12GraphicsCommandList::Close");
            list._list4 = Com.Query(list._list, Iid.D3D12GraphicsCommandList4);
            list._list7 = Com.Query(list._list, Iid.D3D12GraphicsCommandList7);
            D3D12.Name(list._list, "HandPeg " + name);
            return list;
        }
        catch
        {
            list.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens the list on the next allocator (waiting, at worst, for the frame that used it three submissions ago) and binds the bindless
    /// heap on direct and compute lists.
    /// </summary>
    public void Begin(nint initialState = 0)
    {
        if (IsRecording)
            throw new InvalidOperationException("The command list is already recording.");
        _current = (_current + 1) % FramesInFlight;
        if (_allocatorDone[_current] != 0 && !_queue.Fence.Wait(_allocatorDone[_current], 5000))
            Dx12Queue.TimedOut(_gpu, "Waiting for a command allocator");
        Com.Check(((delegate* unmanaged<nint, int>)Com.Table(_allocators[_current])[ID3D12CommandAllocatorSlot.Reset])(_allocators[_current]), "ID3D12CommandAllocator::Reset");
        Com.Check(List.Reset(_allocators[_current], initialState), "ID3D12GraphicsCommandList::Reset");
        IsRecording = true;
        _touched.Clear();
        if (_queue.Type is D3D12.CommandListDirect or D3D12.CommandListCompute)
            _gpu.Descriptors.Bind(this);
    }

    /// <summary>Closes and executes the list on its queue; returns the fence value that marks it done.</summary>
    public ulong Submit()
    {
        FlushBarriers();
        Com.Check(List.Close(), "ID3D12GraphicsCommandList::Close");
        IsRecording = false;
        var list = _list;
        var value = _queue.Submit(new ReadOnlySpan<nint>(&list, 1));
        _allocatorDone[_current] = value;
        LastSubmitted = value;
        return value;
    }

    // ----- Barriers (batched; flushed by FlushBarriers, which every draw, dispatch and copy wrapper below calls) -----

    // Textures and buffers given a barrier since Begin (Pass 6.0B3: a first barrier out of COMMON waits for nothing in this list).
    private readonly HashSet<nint> _touched = [];

    /// <summary>
    /// A texture moves from one usage to another. <paramref name="discard"/> (with <see cref="Dx12Usage.Undefined"/> before) activates a
    /// transient or aliased texture whose old contents are not needed. <paramref name="commonLayout"/>: a simultaneous-access texture (the
    /// shared output slots), whose layout stays COMMON on enhanced barriers (only its sync and access change).
    /// </summary>
    public void Texture(nint resource, Dx12Usage before, Dx12Usage after, bool discard = false, bool commonLayout = false)
    {
        if (before == after && !Dx12Usages.IsUnordered(after))
            return;
        if (_enhanced)
        {
            if (_textureCount == _textures.Length)
                FlushBarriers();
            var (syncBefore, accessBefore, layoutBefore) = Dx12Usages.Enhanced(before);

            // Pass 6.0B3: a texture whose first barrier in this list starts in COMMON was last used by an earlier submission (the end-of-frame
            // settle, a pool retirement, another queue behind a fence), so nothing before it in this ExecuteCommandLists scope needs waiting
            // for: SyncAll there drained the whole pipeline on every pooled texture's first use. A simultaneous-access texture (COMMON layout
            // throughout, which a list may read without a barrier) keeps the full wait.
            if (_touched.Add(resource) && before == Dx12Usage.Common && !commonLayout)
                (syncBefore, accessBefore) = (D3D12.SyncNone, D3D12.AccessNoAccess);
            var (syncAfter, accessAfter, layoutAfter) = Dx12Usages.Enhanced(after);
            if (commonLayout)
                (layoutBefore, layoutAfter) = (D3D12.LayoutCommon, D3D12.LayoutCommon);
            _textures[_textureCount++] = new TextureBarrier
            {
                SyncBefore = syncBefore,
                SyncAfter = syncAfter,
                AccessBefore = accessBefore,
                AccessAfter = accessAfter,
                LayoutBefore = layoutBefore,
                LayoutAfter = layoutAfter,
                Resource = resource,
                Subresources = BarrierSubresourceRange.All,
                Flags = discard && before == Dx12Usage.Undefined ? D3D12.TextureBarrierFlagDiscard : D3D12.TextureBarrierFlagNone,
            };
            return;
        }

        if (before == after)
        {
            Legacy(ResourceBarrier.Uav(resource));
            return;
        }

        var (from, to) = (LegacyState(before), LegacyState(after));
        if (from != to)
            Legacy(ResourceBarrier.Transition(resource, from, to));
    }

    /// <summary>
    /// Activates a texture whose old contents are not needed (enhanced: LayoutBefore UNDEFINED with DISCARD) once the work in
    /// <paramref name="waitForSync"/> is done: the sync scope of the last use of every aliased resource that shared its memory, so its first
    /// write never overlaps their last reads or writes (a NO_ACCESS barrier on them has SyncAfter NONE and orders nothing by itself).
    /// Legacy lists: an Undefined-to-<paramref name="after"/> transition (the aliasing barrier with a null before covers the memory).
    /// </summary>
    public void Discard(nint resource, Dx12Usage after, uint waitForSync)
    {
        if (!_enhanced)
        {
            Texture(resource, Dx12Usage.Undefined, after, discard: true);
            return;
        }

        if (after == Dx12Usage.Undefined)
            return;
        if (_textureCount == _textures.Length)
            FlushBarriers();
        var (syncAfter, accessAfter, layoutAfter) = Dx12Usages.Enhanced(after);
        _textures[_textureCount++] = new TextureBarrier
        {
            SyncBefore = (waitForSync & D3D12.SyncAll) != 0 ? D3D12.SyncAll : waitForSync,
            SyncAfter = syncAfter,
            AccessBefore = D3D12.AccessNoAccess,
            AccessAfter = accessAfter,
            LayoutBefore = D3D12.LayoutUndefined,
            LayoutAfter = layoutAfter,
            Resource = resource,
            Subresources = BarrierSubresourceRange.All,
            Flags = D3D12.TextureBarrierFlagDiscard,
        };
    }

    private uint LegacyState(Dx12Usage usage) => LegacyStateOn(_queue.Type, usage);

    /// <summary>
    /// A usage's legacy state on a queue of <paramref name="queueType"/>: compute lists take no PIXEL_SHADER_RESOURCE (nor RENDER_TARGET)
    /// bit, which the runtime rejects there, so a shader read on the compute queue is NON_PIXEL_SHADER_RESOURCE (Pass 6.0A3 L2).
    /// </summary>
    internal static uint LegacyStateOn(uint queueType, Dx12Usage usage)
    {
        var state = Dx12Usages.Legacy(usage);
        return queueType == D3D12.CommandListCompute ? state & ~(D3D12.StatePixelShaderResource | D3D12.StateRenderTarget) : state;
    }

    /// <summary>Test seam: the enhanced texture barriers recorded since the last flush (goldens read them before the next command).</summary>
    internal ReadOnlySpan<TextureBarrier> PendingTextureBarriers => _textures.AsSpan(0, _textureCount);

    /// <summary>Test seam: the enhanced buffer barriers recorded since the last flush.</summary>
    internal ReadOnlySpan<BufferBarrier> PendingBufferBarriers => _buffers.AsSpan(0, _bufferCount);

    /// <summary>
    /// A buffer moves from one usage to another (enhanced: a buffer barrier; legacy: a transition, or a UAV barrier between writes).
    /// <paramref name="bracketed"/>: the caller's word that every access of the buffer in a list lies between this list's barriers on it
    /// (Dx12Passes.Use and Reset open its kernels' uses, Rest closes them), so the list's first barrier on it is its first use.
    /// </summary>
    public void Buffer(nint resource, Dx12Usage before, Dx12Usage after, bool bracketed = false)
    {
        if (_enhanced)
        {
            if (_bufferCount == _buffers.Length)
                FlushBarriers();
            var (syncBefore, accessBefore, _) = Dx12Usages.Enhanced(before);

            // Review F16: as for a texture, a bracketed buffer whose first barrier in this list starts in COMMON was last used by an earlier
            // submission (buffers decay to COMMON after every ExecuteCommandLists), so nothing before it here needs waiting for (SyncAll drained
            // the whole pipeline at every kernel buffer's reset). Review A1-2: only then: without the caller's word, or once a barrier or a copy
            // here touched the buffer in this list (a later use after a Rest to COMMON), COMMON keeps its full prior access scope.
            if (_touched.Add(resource) && bracketed && before == Dx12Usage.Common)
                (syncBefore, accessBefore) = (D3D12.SyncNone, D3D12.AccessNoAccess);
            var (syncAfter, accessAfter, _) = Dx12Usages.Enhanced(after);
            _buffers[_bufferCount++] = new BufferBarrier
            {
                SyncBefore = syncBefore,
                SyncAfter = syncAfter,
                AccessBefore = accessBefore,
                AccessAfter = accessAfter,
                Resource = resource,
                Offset = 0,
                Size = ulong.MaxValue,
            };
            return;
        }

        var (from, to) = (LegacyState(before), LegacyState(after));
        Legacy(from == to ? ResourceBarrier.Uav(resource) : ResourceBarrier.Transition(resource, from, to));
    }

    /// <summary>Orders two unordered-access writes of the same resource (a texture keeps its UAV layout).</summary>
    public void UavBarrier(nint resource) => Texture(resource, Dx12Usage.UnorderedAccess, Dx12Usage.UnorderedAccess);

    /// <summary>
    /// Activates a placed resource that shares memory with <paramref name="previous"/> (the transient heap's aliasing): the old one's last use
    /// finishes, the new one's contents start undefined, and (enhanced) the new one's first use waits for the old one's last (Discard).
    /// </summary>
    public void Alias(nint previous, Dx12Usage previousUsage, nint next, Dx12Usage nextUsage)
    {
        if (_enhanced)
        {
            var waitFor = D3D12.SyncNone;
            if (previous != 0)
            {
                var (sync, access, layout) = Dx12Usages.Enhanced(previousUsage);
                waitFor = sync;
                if (_textureCount == _textures.Length)
                    FlushBarriers();
                _textures[_textureCount++] = new TextureBarrier
                {
                    SyncBefore = sync,
                    SyncAfter = D3D12.SyncNone,
                    AccessBefore = access,
                    AccessAfter = D3D12.AccessNoAccess,
                    LayoutBefore = layout,
                    LayoutAfter = layout,
                    Resource = previous,
                    Subresources = BarrierSubresourceRange.All,
                };
            }

            if (next != 0)
                Discard(next, nextUsage, waitFor);
            return;
        }

        Legacy(ResourceBarrier.Aliasing(previous, next));
    }

    /// <summary>Writes every pending barrier into the list.</summary>
    public void FlushBarriers()
    {
        if (_enhanced)
        {
            if (_textureCount == 0 && _bufferCount == 0)
                return;
            var groups = stackalloc BarrierGroup[2];
            var count = 0u;
            fixed (TextureBarrier* textures = _textures)
            fixed (BufferBarrier* buffers = _buffers)
            {
                if (_textureCount > 0)
                    groups[count++] = new BarrierGroup { Type = D3D12.BarrierTexture, NumBarriers = (uint)_textureCount, Barriers = textures };
                if (_bufferCount > 0)
                    groups[count++] = new BarrierGroup { Type = D3D12.BarrierBuffer, NumBarriers = (uint)_bufferCount, Barriers = buffers };
                new D3D12ListRef(_list7).Barrier(count, groups);
            }

            (_textureCount, _bufferCount) = (0, 0);
            return;
        }

        if (_legacyCount == 0)
            return;
        fixed (ResourceBarrier* barriers = _legacy)
            List.ResourceBarrier((uint)_legacyCount, barriers);
        _legacyCount = 0;
    }

    private void Legacy(in ResourceBarrier barrier)
    {
        if (_legacyCount == _legacy.Length)
            FlushBarriers();
        _legacy[_legacyCount++] = barrier;
    }

    // ----- Work (each flushes pending barriers first) -----

    public void Dispatch(uint x, uint y, uint z = 1)
    {
        FlushBarriers();
        List.Dispatch(x, y, z);
    }

    public void Draw(uint vertices, uint instances = 1)
    {
        FlushBarriers();
        List.DrawInstanced(vertices, instances, 0, 0);
    }

    public void CopyResource(nint destination, nint source)
    {
        Touch(destination, source);
        FlushBarriers();
        List.CopyResource(destination, source);
    }

    public void CopyBuffer(nint destination, ulong destinationOffset, nint source, ulong sourceOffset, ulong bytes)
    {
        Touch(destination, source);
        FlushBarriers();
        List.CopyBufferRegion(destination, destinationOffset, source, sourceOffset, bytes);
    }

    // Review A1-2: a copy accesses both resources, so a later first barrier out of COMMON on either keeps the full prior access scope.
    private void Touch(nint destination, nint source)
    {
        _touched.Add(destination);
        _touched.Add(source);
    }

    /// <summary>
    /// Opens a render pass on one colour target (ID3D12GraphicsCommandList4): <paramref name="load"/> and <paramref name="store"/> are
    /// D3D12_RENDER_PASS_BEGINNING/ENDING_ACCESS_TYPE (DISCARD lets a tile-based GPU such as Adreno skip the load or store). False without
    /// render passes: the caller binds the target with OMSetRenderTargets instead.
    /// </summary>
    public bool BeginRenderPass(CpuDescriptor target, uint load, uint store, ClearValue clear = default)
    {
        if (_list4 == 0 || _queue.Type != D3D12.CommandListDirect)
            return false;
        FlushBarriers();
        var desc = new RenderPassRenderTargetDesc { CpuDescriptor = target, BeginningAccessType = load, Clear = clear, EndingAccessType = store };
        new D3D12ListRef(_list4).BeginRenderPass(1, &desc, D3D12.RenderPassFlagNone);
        return true;
    }

    public void EndRenderPass() => new D3D12ListRef(_list4).EndRenderPass();

    public void Dispose()
    {
        // The allocators hold the commands the GPU runs: on a live device whose last submission has not finished they are kept (leaked),
        // never reset or freed under it; a removed device's work never runs again, so they go (Pass 6.0A3 L2).
        if (_list != 0 && LastSubmitted != 0 && !_queue.Fence.Wait(LastSubmitted, 2000) && _gpu.CaptureRemoval() >= 0)
        {
            Services.GpuNativeBreadcrumbs.Mark("D3D12", "a command list was disposed with its work still running: its allocators are kept");
            return;
        }

        Com.Release(ref _list7);
        Com.Release(ref _list4);
        Com.Release(ref _list);
        for (var i = 0; i < _allocators.Length; i++)
            Com.Release(ref _allocators[i]);
    }
}
