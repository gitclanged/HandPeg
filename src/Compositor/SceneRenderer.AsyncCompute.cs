using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0.1 (review F12): compute FX overlapped on the async compute queue -----
//
// A fused colour chain that ends a layer's effects, whose output the layer reads only after graphics work its effects never feed (the blur
// fill, drawn from the source), runs on Dx12Device.Compute instead of the graphics list. The graphics list hands the picture and the output
// over in COMMON and is submitted (the producer fence); the compute list waits for that value, takes them into its own usages, dispatches
// and hands them back in COMMON. The graphics work recorded meanwhile (the blur fill) is submitted before JoinCompute makes the graphics
// queue wait for the dispatch (the consumer fence), so the queues overlap there. What the compute list read returns to the pool only once
// joined, and its constants sit in the lane's own upload slots (each reused once the compute queue passes the dispatch that read it), never
// in the frame's upload ring, which the graphics fence alone reclaims. Anything else stays on the graphics list (AsyncComputeStats).
internal sealed unsafe partial class SceneRenderer
{
    private AsyncFxLane? _asyncLane;
    private ulong _computeJoin;
    private readonly List<GpuTexture> _afterJoin = [];

    // Set by DrawLayer around its effect loop: graphics work the effects never feed (the layer's blur fill) follows them.
    private bool _layerOverlaps;

    /// <summary>A compute-queue dispatch the graphics queue has not joined yet (goldens: never once a layer is drawn).</summary>
    internal bool ComputeJoinPending => _computeJoin != 0;

    // CSColorChain on the async compute queue; false when not taken (nothing recorded, the textures' usages unchanged but for COMMON).
    private bool SubmitOverlapped(Dx12Device d3d12, in ColorChainConstants chain, in Dx12DrawIndices draw, uint groupsX, uint groupsY, GpuTexture work, GpuTexture output)
    {
        if (_computeJoin != 0 || ComputeDecline(d3d12) != AsyncComputeDecline.Dependent || work.Dx12 is not { } input || output.Dx12 is not { } written)
            return false;
        try
        {
            _asyncLane ??= new AsyncFxLane(d3d12);
            if (!_asyncLane.TryConstants(chain, out var constants, out var slot))
                return false;

            // The producer: the graphics list hands both over in COMMON and goes; the compute queue waits for its fence value.
            var list = GpuFrame.List(_gpu);
            work.Use(list, Dx12Usage.Common);
            output.Use(list, Dx12Usage.Common);
            var produced = GpuFrame.Submit(_gpu);

            // Raw barriers on the compute list: both textures' tracked usage stays COMMON, where the list leaves them for the graphics queue.
            var compute = _asyncLane.Begin();
            compute.Texture(input.Resource, Dx12Usage.Common, Dx12Usage.ShaderResource);
            compute.Texture(written.Resource, Dx12Usage.Common, Dx12Usage.UnorderedAccess);
            Dx12Passes.Dispatch(d3d12, compute, ColorChain.Entry, draw, constants, groupsX, groupsY);
            compute.Texture(written.Resource, Dx12Usage.UnorderedAccess, Dx12Usage.Common);
            compute.Texture(input.Resource, Dx12Usage.ShaderResource, Dx12Usage.Common);
            _computeJoin = _asyncLane.Submit(slot, d3d12.Graphics.Fence, produced);
            _afterJoin.Add(work);
            return true;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            // Never tried again on this renderer: the colour chains stay on the graphics list (the textures are in COMMON, a valid "before").
            AppLog.WriteOnce("async-compute-lane", "Async Compute: the compute FX lane failed (compute FX stay on the graphics queue)", ex);
            _asyncLane?.Dispose();
            _asyncLane = null;
            _computeDecline = AsyncComputeDecline.NoQueue;
            return false;
        }
    }

    /// <summary>
    /// The consumer fence: the graphics work recorded since the overlapped dispatch (independent of it) is submitted first, then the graphics
    /// queue waits for the compute queue before anything after reads what it wrote; what it read goes back to the pool only now.
    /// </summary>
    private void JoinCompute()
    {
        if (_computeJoin == 0 || _gpu.D3D12 is not { } d3d12)
            return;
        var joined = _computeJoin;
        _computeJoin = 0;
        _ = GpuFrame.Submit(_gpu);
        d3d12.Graphics.GpuWait(d3d12.Compute.Fence, joined);
        foreach (var texture in _afterJoin)
            _gpu.Textures.Return(texture);
        _afterJoin.Clear();
    }

    // Dispose: the lane waits (bounded) for its last dispatch before it frees its list and slots.
    private void DisposeAsyncCompute()
    {
        _asyncLane?.Dispose();
        _asyncLane = null;
    }

    /// <summary>A compute list on Dx12Device.Compute and its own constant slots (an upload buffer, mapped once, slot by slot reused).</summary>
    private sealed class AsyncFxLane : IDisposable
    {
        private const int Slots = 8, SlotBytes = 1024;

        private readonly Dx12Device _d3d12;
        private readonly Dx12CommandList _list;
        private readonly ulong[] _slotDone = new ulong[Slots];
        private nint _buffer;
        private bool _gpuUpload;
        private byte* _mapped;
        private ulong _gpuBase, _last;
        private int _next;

        public AsyncFxLane(Dx12Device d3d12)
        {
            _d3d12 = d3d12;
            _list = Dx12CommandList.Create(d3d12, d3d12.Compute, "HandPeg async compute FX");
            try
            {
                _buffer = d3d12.CreateUploadBuffer(Slots * SlotBytes, "HandPeg async compute FX constants", out _gpuUpload);
                var resource = new D3D12ResourceRef(_buffer);
                Com.Check(resource.Map(writeOnly: true, out var mapped), "Map (async compute FX constants)");
                _mapped = (byte*)mapped;
                _gpuBase = resource.GpuAddress;
            }
            catch
            {
                _d3d12.ReleaseUploadBuffer(ref _buffer, Slots * SlotBytes, _gpuUpload);
                _list.Dispose();
                throw;
            }
        }

        // The next slot holding value, at its GPU address; false while the dispatch that last read it is in flight.
        public bool TryConstants<T>(in T value, out ulong address, out int slot) where T : unmanaged
        {
            (address, slot) = (0, _next);
            if (sizeof(T) > SlotBytes || !_d3d12.Compute.IsDone(_slotDone[slot]))
                return false;
            *(T*)(_mapped + slot * SlotBytes) = value;
            address = _gpuBase + (ulong)(slot * SlotBytes);
            _next = (slot + 1) % Slots;
            return true;
        }

        public Dx12CommandList Begin()
        {
            _list.Begin();
            return _list;
        }

        // Behind a GPU wait for the producer's value; returns the compute fence value that marks the dispatch done.
        public ulong Submit(int slot, Dx12Fence producer, ulong value)
        {
            _d3d12.Compute.GpuWait(producer, value);
            _last = _list.Submit();
            _slotDone[slot] = _last;
            return _last;
        }

        public void Dispose()
        {
            // A dispatch still in flight (a removed device) keeps the lane to the process's exit rather than freeing it under the GPU.
            if (_last != 0 && !_d3d12.Compute.Fence.Wait(_last, 2000))
                return;
            _list.Dispose();
            if (_buffer != 0)
            {
                new D3D12ResourceRef(_buffer).Unmap();
                _d3d12.ReleaseUploadBuffer(ref _buffer, Slots * SlotBytes, _gpuUpload);
            }
        }
    }
}
