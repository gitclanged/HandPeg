using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// The bindless heap's fixed layout, shared with HLSL (src\Compositor\D3D12\Shaders\Bindless.hlsli mirrors every number): shaders index
/// ResourceDescriptorHeap[] (Shader Model 6.6) or, on devices without bindless, the standard root signature's SRV/UAV tables.
/// <code>
///   [0, 64)          globals: 0 a null Texture2D SRV, 1 a null RWTexture2D UAV, 2 a null Texture3D SRV, 3.. reserved
///   [64, 1088)       64 layers x 16 reserved slots (LayerSlot): source, chroma, mask, LUT, curve, still, Depth, MotionVectors, AiMatte, backdrop
///   [1088, 122880)   persistent: long-lived textures (frame cache, kept planes, LUTs, atlases), allocated and freed one by one
///   [122880, 131072) per-frame ring: transient views, recycled once their frame's fence has passed
/// </code>
/// Pass 6.0A4 (A2): 128K descriptors (every resource binding tier allows 1M), so a big card's Auto frame cache (two slots per NV12/P010
/// frame) and the pool's views never run the persistent range dry; slot pressure is the frame cache's second budget next to bytes
/// (<see cref="Dx12DescriptorHeaps.PersistentFree"/>, <see cref="Dx12DescriptorHeaps.RelievePersistent"/>), so a full range evicts.
/// </summary>
internal static class Dx12Bindless
{
    public const uint HeapSize = 131072;

    /// <summary>The per-frame ring's slots, at the heap's top.</summary>
    public const uint FrameRingSize = 8192;

    public const uint NullTexture2D = 0, NullRwTexture2D = 1, NullTexture3D = 2, GlobalCount = 64;

    public const uint LayerBase = GlobalCount, SlotsPerLayer = 16, LayerCount = 64;

    /// <summary>A layer's slots (<see cref="LayerSlot"/>): what the compositor binds for the layer it draws.</summary>
    public const uint LayerSource = 0, LayerChroma = 1, LayerMask = 2, LayerLut = 3, LayerCurve = 4, LayerStill = 5,
        LayerDepth = 6, LayerMotionVectors = 7, LayerAiMatte = 8, LayerBackdrop = 9;

    public const uint PersistentBase = LayerBase + SlotsPerLayer * LayerCount, PersistentEnd = HeapSize - FrameRingSize;

    /// <summary>The persistent range's slots (121,792).</summary>
    public const uint PersistentCapacity = PersistentEnd - PersistentBase;

    /// <summary>
    /// Persistent slots the frame cache leaves free for everything else (pool views, kept planes, LUTs, atlases, stills): below it the
    /// cache evicts its least recently used frames (FrameCache.RelieveSlots) instead of letting an allocation fail.
    /// </summary>
    public const uint PersistentHeadroom = 4096;

    /// <summary>
    /// Slots a relief frees above <see cref="PersistentHeadroom"/> (F4, Pass 6.0A4: hysteresis, so slot pressure costs one cache scan per
    /// ~128 decoded frames instead of one per frame).
    /// </summary>
    public const uint ReliefBatch = 256;

    public const uint FrameRingBase = PersistentEnd, FrameRingEnd = HeapSize;

    /// <summary>The heap index of layer <paramref name="layer"/>'s slot <paramref name="kind"/> (<see cref="LayerSource"/>...).</summary>
    public static uint LayerSlot(int layer, uint kind) => LayerBase + (uint)Math.Clamp(layer, 0, (int)LayerCount - 1) * SlotsPerLayer + Math.Min(kind, SlotsPerLayer - 1);

    /// <summary>The AI input slot a GpuLayerDescriptor.AiInputs bit names (AiDepth, AiMotionVectors, AiMatte).</summary>
    public static uint AiSlot(int aiInputBit) => aiInputBit switch
    {
        Services.GpuLayerDescriptor.AiDepth => LayerDepth,
        Services.GpuLayerDescriptor.AiMotionVectors => LayerMotionVectors,
        _ => LayerAiMatte,
    };
}

/// <summary>
/// The device's descriptor heaps: the shader-visible CBV/SRV/UAV heap in the <see cref="Dx12Bindless"/> layout, a CPU-only RTV heap, and a
/// shader-visible sampler heap holding the four samplers every shader shares (they are also the standard root signature's static samplers).
/// Persistent and RTV slots are thread-safe; the frame ring belongs to the recording thread.
/// </summary>
internal sealed unsafe class Dx12DescriptorHeaps : IDisposable
{
    /// <summary>The CPU-only RTV heap (Pass 6.0A4, A3: 4,096; the pool's size buckets bound how many render targets live at once).</summary>
    public const uint RtvHeapSize = 4096;

    private readonly Dx12Device _gpu;
    private nint _heap, _rtvHeap, _samplerHeap;
    private readonly Lock _gate = new();
    private readonly Stack<uint> _freePersistent = new();
    private uint _nextPersistent = Dx12Bindless.PersistentBase;
    private readonly Stack<uint> _freeRtv = new();
    private uint _nextRtv;

    // The frame ring, as monotonic counts of slots handed out and given back (positions are the counts modulo the ring's size); each
    // frame's last count is queued with its graphics-queue fence.
    private const uint RingSize = Dx12Bindless.FrameRingEnd - Dx12Bindless.FrameRingBase;
    private ulong _ringHanded, _ringReturned, _ringMarked;
    private int _ringOwner;
    private readonly Queue<(ulong Fence, ulong Handed)> _ringFrames = new();

    private Dx12DescriptorHeaps(Dx12Device gpu) => _gpu = gpu;

    public uint Increment { get; private set; }

    public uint RtvIncrement { get; private set; }

    public CpuDescriptor CpuStart { get; private set; }

    public GpuDescriptor GpuStart { get; private set; }

    public nint HeapPointer => _heap;

    public nint SamplerHeapPointer => _samplerHeap;

    public static Dx12DescriptorHeaps Create(Dx12Device gpu)
    {
        var heaps = new Dx12DescriptorHeaps(gpu);
        try
        {
            var device = gpu.Device;
            Com.Check(device.CreateDescriptorHeap(new DescriptorHeapDesc
            {
                Type = D3D12.DescriptorHeapCbvSrvUav,
                NumDescriptors = Dx12Bindless.HeapSize,
                Flags = D3D12.DescriptorHeapFlagShaderVisible,
            }, out heaps._heap), "CreateDescriptorHeap (bindless)");
            Com.Check(device.CreateDescriptorHeap(new DescriptorHeapDesc { Type = D3D12.DescriptorHeapRtv, NumDescriptors = RtvHeapSize }, out heaps._rtvHeap), "CreateDescriptorHeap (RTV)");
            Com.Check(device.CreateDescriptorHeap(new DescriptorHeapDesc
            {
                Type = D3D12.DescriptorHeapSampler,
                NumDescriptors = 16,
                Flags = D3D12.DescriptorHeapFlagShaderVisible,
            }, out heaps._samplerHeap), "CreateDescriptorHeap (samplers)");
            D3D12.Name(heaps._heap, "HandPeg bindless heap");
            heaps.Increment = device.DescriptorIncrement(D3D12.DescriptorHeapCbvSrvUav);
            heaps.RtvIncrement = device.DescriptorIncrement(D3D12.DescriptorHeapRtv);
            var heap = new D3D12DescriptorHeapRef(heaps._heap);
            heaps.CpuStart = heap.CpuStart;
            heaps.GpuStart = heap.GpuStart;
            heaps.WriteNullViews();
            heaps.WriteSamplers();
            return heaps;
        }
        catch
        {
            heaps.Dispose();
            throw;
        }
    }

    public CpuDescriptor Cpu(uint index) => CpuStart.Offset(index, Increment);

    public GpuDescriptor Gpu(uint index) => GpuStart.Offset(index, Increment);

    /// <summary>Binds the bindless heap and the sampler heap on a direct or compute list (Dx12CommandList.Begin does it).</summary>
    public void Bind(Dx12CommandList list)
    {
        var heaps = stackalloc nint[2] { _heap, _samplerHeap };
        list.List.SetDescriptorHeaps(2, heaps);
    }

    // ----- Persistent slots -----

    /// <summary>
    /// A persistent slot (released with <see cref="FreePersistent"/> once no frame in flight reads it). When the range is full it asks
    /// <see cref="RelievePersistent"/> (the frame cache evicts, outside this heap's lock) and tries once more; then throws
    /// <see cref="DescriptorHeapFullException"/>, which a decode lane treats as memory pressure, never as a broken stream (A2).
    /// </summary>
    public uint AllocatePersistent()
    {
        if (TryAllocatePersistent(out var index))
            return index;
        if (RelievePersistent is { } relieve)
        {
            relieve(Dx12Bindless.PersistentHeadroom);
            if (TryAllocatePersistent(out index))
                return index;
        }

        throw new DescriptorHeapFullException("The bindless heap's persistent range is full.");
    }

    /// <summary>A persistent slot, or false when the range is full (no relief asked).</summary>
    public bool TryAllocatePersistent(out uint index)
    {
        lock (_gate)
        {
            if (_freePersistent.Count > 0)
            {
                index = _freePersistent.Pop();
                return true;
            }

            if (_nextPersistent >= Dx12Bindless.PersistentEnd)
            {
                index = 0;
                return false;
            }

            index = _nextPersistent++;
            return true;
        }
    }

    /// <summary>Persistent slots in use (handed out and not freed).</summary>
    public int PersistentInUse
    {
        get
        {
            lock (_gate)
                return (int)(_nextPersistent - Dx12Bindless.PersistentBase) - _freePersistent.Count;
        }
    }

    /// <summary>Persistent slots free (never handed out, or freed).</summary>
    public int PersistentFree => (int)Dx12Bindless.PersistentCapacity - PersistentInUse;

    /// <summary>
    /// Slot-pressure relief (A2), set by the frame cache: asked for <c>wanted</c> free slots when the persistent range is full, it evicts its
    /// least recently used unpinned frames and returns the slots it freed (frames a list in flight still reads free theirs once the GPU passes
    /// them). Called outside this heap's lock, on the allocating thread.
    /// </summary>
    public Func<uint, int>? RelievePersistent { get; set; }

    public void FreePersistent(uint index)
    {
        if (index < Dx12Bindless.PersistentBase || index >= Dx12Bindless.PersistentEnd)
            return;
        WriteNullTexture2D(index);
        lock (_gate)
            _freePersistent.Push(index);
    }

    // ----- Render target views (CPU-only heap) -----

    public CpuDescriptor AllocateRtv()
    {
        var rtvStart = new D3D12DescriptorHeapRef(_rtvHeap).CpuStart;
        lock (_gate)
        {
            if (_freeRtv.Count > 0)
                return rtvStart.Offset(_freeRtv.Pop(), RtvIncrement);
            if (_nextRtv >= RtvHeapSize)
                throw new DescriptorHeapFullException("The render target view heap is full.");
            return rtvStart.Offset(_nextRtv++, RtvIncrement);
        }
    }

    /// <summary>RTVs in use (handed out and not freed).</summary>
    public int RtvInUse
    {
        get
        {
            lock (_gate)
                return (int)_nextRtv - _freeRtv.Count;
        }
    }

    public void FreeRtv(CpuDescriptor handle)
    {
        var rtvStart = new D3D12DescriptorHeapRef(_rtvHeap).CpuStart;
        if (handle.Ptr < rtvStart.Ptr)
            return;
        lock (_gate)
            _freeRtv.Push((uint)((handle.Ptr - rtvStart.Ptr) / RtvIncrement));
    }

    // ----- The per-frame ring -----

    /// <summary>
    /// <paramref name="count"/> contiguous slots for this frame (a descriptor table, or the views of transient textures); recycled once the
    /// fence of the frame's <see cref="EndFrame"/> has passed. Waits for the oldest frame in flight when the ring is full; throws when one
    /// frame alone needs more than the ring.
    /// </summary>
    public uint AllocateFrame(uint count)
    {
        count = Math.Clamp(count, 1, RingSize);
        _ringOwner = Environment.CurrentManagedThreadId;
        var reclaimed = false;
        while (true)
        {
            // Empty (nothing in flight, everything returned): restart at the ring's start, so a ring-sized table never falsely throws.
            if (_ringFrames.Count == 0 && _ringHanded == _ringReturned)
                _ringHanded = _ringReturned = _ringMarked = 0;
            var at = (uint)(_ringHanded % RingSize);
            var skip = at + count > RingSize ? RingSize - at : 0; // slots to the ring's end handed out unused: the range stays contiguous
            if (_ringHanded + skip + count - _ringReturned <= RingSize)
            {
                _ringHanded += skip;
                var first = Dx12Bindless.FrameRingBase + (uint)(_ringHanded % RingSize);
                _ringHanded += count;
                return first;
            }

            // B8: the fence's completed value is read only when the ring looks full (otherwise once per frame: Reclaim).
            if (!reclaimed && _ringFrames.Count > 0)
            {
                reclaimed = true;
                Reclaim();
                continue;
            }

            if (_ringFrames.Count == 0)
                throw new InvalidOperationException("One frame needs more transient descriptors than the bindless heap's ring holds.");
            WaitOldest();
        }
    }

    /// <summary>Marks the ring's slots handed out so far as the frame that <paramref name="fenceValue"/> (graphics queue) completes.</summary>
    public void EndFrame(ulong fenceValue) => MarkSubmitted(fenceValue);

    /// <summary>
    /// A11 (Pass 6.0A4): marks the slots handed out since the last mark as reusable once <paramref name="fenceValue"/> (graphics queue)
    /// passes, for any submit of the ring's thread (GpuFrame.Submit), not only a frame's last, so warm-ups and readbacks between frames never
    /// grow it to a full-ring wait. Another thread, nothing new handed out, or 0: nothing marked.
    /// </summary>
    public void MarkSubmitted(ulong fenceValue)
    {
        if ((_ringOwner != 0 && _ringOwner != Environment.CurrentManagedThreadId) || fenceValue == 0 || _ringHanded == _ringMarked)
            return;
        _ringFrames.Enqueue((fenceValue, _ringHanded));
        _ringMarked = _ringHanded;
    }

    /// <summary>Returns the slots of every marked frame the GPU has passed (B8: the drawing thread, once per frame, GpuFrame.Submit).</summary>
    public void Reclaim()
    {
        var done = _gpu.Graphics.Fence.Completed;
        while (_ringFrames.Count > 0 && _ringFrames.Peek().Fence <= done)
            _ringReturned = _ringFrames.Dequeue().Handed;
    }

    private void WaitOldest()
    {
        var (fence, handed) = _ringFrames.Dequeue();
        if (!_gpu.Graphics.Fence.Wait(fence, 5000))
            Dx12Queue.TimedOut(_gpu, "Waiting for descriptor ring slots");
        _ringReturned = handed;
    }

    // ----- Views -----

    /// <summary>A Texture2D SRV of <paramref name="resource"/> at <paramref name="index"/> (0 resource: the null view).</summary>
    public void WriteTexture2DSrv(uint index, nint resource, uint format, uint mipLevels = 1, uint planeSlice = 0)
    {
        var desc = new ShaderResourceViewDesc12
        {
            Format = format,
            ViewDimension = D3D12.SrvDimensionTexture2D,
            Shader4ComponentMapping = D3D12.DefaultComponentMapping,
            Texture2DMipLevels = mipLevels,
            Texture2DPlaneSlice = planeSlice,
        };
        _gpu.Device.CreateShaderResourceView(resource, &desc, Cpu(index));
    }

    public void WriteTexture2DUav(uint index, nint resource, uint format, uint mipSlice = 0)
    {
        var desc = new UnorderedAccessViewDesc12 { Format = format, ViewDimension = D3D12.UavDimensionTexture2D, Texture2DMipSlice = mipSlice };
        _gpu.Device.CreateUnorderedAccessView(resource, 0, &desc, Cpu(index));
    }

    public void WriteNullTexture2D(uint index) => WriteTexture2DSrv(index, 0, Dxgi12Format.R16G16B16A16Float);

    public void WriteRtv(CpuDescriptor at, nint resource, uint format)
    {
        var desc = new RenderTargetViewDesc12 { Format = format, ViewDimension = D3D12.RtvDimensionTexture2D };
        _gpu.Device.CreateRenderTargetView(resource, &desc, at);
    }

    private void WriteNullViews()
    {
        for (uint i = 0; i < Dx12Bindless.PersistentBase; i++)
            WriteNullTexture2D(i);
        var uav = new UnorderedAccessViewDesc12 { Format = Dxgi12Format.R16G16B16A16Float, ViewDimension = D3D12.UavDimensionTexture2D };
        _gpu.Device.CreateUnorderedAccessView(0, 0, &uav, Cpu(Dx12Bindless.NullRwTexture2D));
        var volume = new ShaderResourceViewDesc12
        {
            Format = Dxgi12Format.R16G16B16A16Float,
            ViewDimension = D3D12.SrvDimensionTexture3D,
            Shader4ComponentMapping = D3D12.DefaultComponentMapping,
            Texture2DMipLevels = 1,
        };
        _gpu.Device.CreateShaderResourceView(0, &volume, Cpu(Dx12Bindless.NullTexture3D));
    }

    // The four samplers of Common.hlsli (s0 LinearClamp, s1 PointClamp, s2 LinearBorder, s3 LinearWrap) at sampler-heap indices 0..3.
    private void WriteSamplers()
    {
        var start = new D3D12DescriptorHeapRef(_samplerHeap).CpuStart;
        var increment = _gpu.Device.DescriptorIncrement(D3D12.DescriptorHeapSampler);
        var samplers = Dx12RootSignatures.StandardSamplers();
        var desc = stackalloc uint[13];
        for (var i = 0; i < samplers.Length; i++)
        {
            var s = samplers[i];
            // D3D12_SAMPLER_DESC: Filter, AddressU, V, W, MipLODBias, MaxAnisotropy, ComparisonFunc, BorderColor[4], MinLOD, MaxLOD.
            var floats = (float*)desc;
            desc[0] = s.Filter;
            desc[1] = s.AddressU;
            desc[2] = s.AddressV;
            desc[3] = s.AddressW;
            floats[4] = 0;
            desc[5] = 1;
            desc[6] = D3D12.ComparisonNever;
            floats[7] = floats[8] = floats[9] = floats[10] = 0;
            floats[11] = 0;
            floats[12] = float.MaxValue;
            ((delegate* unmanaged<nint, uint*, CpuDescriptor, void>)Com.Table(_gpu.DevicePointer)[ID3D12DeviceSlot.CreateSampler])(_gpu.DevicePointer, desc, start.Offset((uint)i, increment));
        }
    }

    public void Dispose()
    {
        Com.Release(ref _samplerHeap);
        Com.Release(ref _rtvHeap);
        Com.Release(ref _heap);
    }
}

/// <summary>
/// The bindless persistent range or the RTV heap is full (Pass 6.0A4, A2/A3): memory pressure to relieve by evicting, never a broken stream.
/// An InvalidOperationException, as the full heaps threw before.
/// </summary>
internal sealed class DescriptorHeapFullException(string message) : InvalidOperationException(message)
{
}
