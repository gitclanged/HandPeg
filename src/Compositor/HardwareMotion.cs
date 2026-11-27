using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

/// <summary>
/// Pass 6.0A5 C: hardware optical flow for Smooth Slow-Mo and Motion Blur (SceneRenderer.HardwareFlowOf): the device's D3D12 Video motion
/// estimator (ID3D12VideoDevice1, NV12 input, 8 x 8 blocks, quarter-pel vectors) on a private VIDEO_ENCODE queue. <see cref="Estimate"/>
/// records EstimateMotion from a reference picture to an input picture and ResolveMotionVectorHeap into <see cref="Field"/> (R16G16_SINT,
/// one vector per block in quarter pixels of the pictures, pointing from the input back to the reference), then submits; the graphics
/// queue waits for the returned fence value on the GPU before reading the field. The estimate itself waits on the GPU for every graphics
/// list submitted before it, so no picture is used by both queues at once. Made per picture size; <see cref="Probe"/> is cheap (one
/// CheckFeatureSupport). One render thread.
/// </summary>
internal sealed unsafe class HardwareMotion : IDisposable
{
    private const int Allocators = 2;

    private readonly Dx12Device _gpu;
    private readonly Dx12Queue _queue;
    private readonly nint[] _allocators = new nint[Allocators];
    private readonly ulong[] _allocatorDone = new ulong[Allocators];
    private nint _video1, _estimator, _heap, _list;
    private int _current;

    private HardwareMotion(Dx12Device gpu, Dx12Queue queue, int width, int height) => (_gpu, _queue, Width, Height) = (gpu, queue, width, height);

    /// <summary>The pictures' size (the estimator takes exactly this size).</summary>
    public int Width { get; }

    public int Height { get; }

    /// <summary>The resolved motion field: R16G16_SINT, ceil(width / 8) x ceil(height / 8), quarter-pel vectors; rests in COMMON.</summary>
    public Dx12Texture? Field { get; private set; }

    /// <summary>The motion queue's fence (the graphics queue waits on <see cref="Estimate"/>'s value before reading <see cref="Field"/>).</summary>
    public Dx12Fence Fence => _queue.Fence;

    /// <summary>
    /// NextGenCapability.EstimateMotion when the device estimates motion between NV12 pictures of <paramref name="width"/> x
    /// <paramref name="height"/> over 8 x 8 blocks at quarter-pel precision; None otherwise (WARP, no video device, no estimator, size).
    /// </summary>
    public static NextGenCapability Probe(Dx12Device gpu, int width, int height)
    {
        if (gpu.IsWarp || !gpu.Capabilities.VideoDecode)
            return NextGenCapability.None;
        var video = Com.Query(gpu.DevicePointer, Iid.D3D12VideoDevice);
        if (video == 0)
            return NextGenCapability.None;
        try
        {
            var support = new FeatureDataVideoMotionEstimator { InputFormat = DxgiFormat.Nv12 };
            if (!D3D12Motion.CheckSupport(video, ref support))
                return NextGenCapability.None;
            var range = support.SizeRange;
            var fits = width >= range.MinWidth && height >= range.MinHeight && width <= range.MaxWidth && height <= range.MaxHeight;
            return fits && (support.BlockSizeFlags & D3D12Motion.BlockSize8x8Flag) != 0 && (support.PrecisionFlags & D3D12Motion.QuarterPelFlag) != 0
                ? NextGenCapability.EstimateMotion
                : NextGenCapability.None;
        }
        finally
        {
            Com.Release(ref video);
        }
    }

    /// <summary>An estimator for <paramref name="width"/> x <paramref name="height"/> NV12 pictures; null where <see cref="Probe"/> refuses or a call fails.</summary>
    public static HardwareMotion? TryCreate(Dx12Device gpu, int width, int height)
    {
        if (Probe(gpu, width, height) == NextGenCapability.None)
            return null;
        Dx12Queue? queue = null;
        HardwareMotion? motion = null;
        try
        {
            queue = Dx12Queue.Create(gpu, D3D12Motion.CommandListVideoEncode, high: false, "VideoEncode (motion)");
            motion = new HardwareMotion(gpu, queue, width, height);
            motion.Make();
            return motion;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            AppLog.Write("Hardware motion estimation is unavailable", ex);
            if (motion is not null)
                motion.Dispose();
            else
                queue?.Dispose();
            return null;
        }
    }

    private void Make()
    {
        _video1 = Com.Query(_gpu.DevicePointer, D3D12Motion.IidVideoDevice1);
        if (_video1 == 0)
            throw new GpuException(Com.Unsupported, "ID3D12VideoDevice1");
        var desc = new VideoMotionEstimatorDesc
        {
            InputFormat = DxgiFormat.Nv12,
            BlockSize = D3D12Motion.BlockSize8x8,
            Precision = D3D12Motion.QuarterPel,
            SizeRange = new VideoSizeRange { MaxWidth = (uint)Width, MaxHeight = (uint)Height, MinWidth = (uint)Width, MinHeight = (uint)Height },
        };
        Com.Check(D3D12Motion.CreateEstimator(_video1, desc, out _estimator), "ID3D12VideoDevice1::CreateVideoMotionEstimator");
        Com.Check(D3D12Motion.CreateVectorHeap(_video1, desc, out _heap), "ID3D12VideoDevice1::CreateVideoMotionVectorHeap");
        for (var i = 0; i < Allocators; i++)
            Com.Check(_gpu.Device.CreateCommandAllocator(D3D12Motion.CommandListVideoEncode, out _allocators[i]), "CreateCommandAllocator (motion)");
        Com.Check(_gpu.Device.CreateCommandList(D3D12Motion.CommandListVideoEncode, _allocators[0], 0, D3D12Motion.IidVideoEncodeCommandList, out _list),
            "CreateCommandList (motion)");
        Com.Check(D3D12Video.Close(_list), "ID3D12VideoEncodeCommandList::Close");
        D3D12.Name(_list, "HandPeg motion estimation");
        Field = Dx12Texture.Create(_gpu, (Width + 7) / 8, (Height + 7) / 8, MotionEstimation.ResolvedFormat, D3D12.ResourceFlagNone, Dx12Usage.Common, "HandPeg motion field");
    }

    /// <summary>
    /// Estimates the motion from <paramref name="reference"/> to <paramref name="input"/> (NV12, this size, resting in COMMON) into
    /// <see cref="Field"/> and submits; returns the fence value to wait for on the GPU (0: nothing submitted).
    /// </summary>
    public ulong Estimate(Dx12Texture input, Dx12Texture reference)
    {
        if (ReferenceEquals(input, reference) || Field is not { } field || input.Width != Width || input.Height != Height || reference.Width != Width
            || reference.Height != Height)
            return 0;
        _current = (_current + 1) % Allocators;
        if (_allocatorDone[_current] != 0 && !_queue.Fence.Wait(_allocatorDone[_current], 2000))
            return 0;
        var allocator = _allocators[_current];
        Com.Check(((delegate* unmanaged<nint, int>)Com.Table(allocator)[ID3D12CommandAllocatorSlot.Reset])(allocator), "ID3D12CommandAllocator::Reset (motion)");
        Com.Check(D3D12Video.Reset(_list, allocator), "ID3D12VideoEncodeCommandList::Reset");

        var barriers = stackalloc ResourceBarrier[3];
        barriers[0] = ResourceBarrier.Transition(input.Resource, D3D12.StateCommon, D3D12Motion.StateVideoEncodeRead);
        barriers[1] = ResourceBarrier.Transition(reference.Resource, D3D12.StateCommon, D3D12Motion.StateVideoEncodeRead);
        barriers[2] = ResourceBarrier.Transition(field.Resource, D3D12.StateCommon, D3D12Motion.StateVideoEncodeWrite);
        D3D12Video.ResourceBarrier(_list, 3, barriers);
        var crumb = GpuNativeBreadcrumbs.EnterHot(NativeCallNames.EstimateMotion);
        D3D12Motion.EstimateMotion(_list, _estimator, _heap, new VideoMotionEstimatorInput { InputTexture2D = input.Resource, ReferenceTexture2D = reference.Resource });
        crumb.Leave();
        crumb = GpuNativeBreadcrumbs.EnterHot(NativeCallNames.ResolveMotionVectorHeap);
        D3D12Motion.ResolveMotionVectorHeap(_list, field.Resource, _heap, Width, Height);
        crumb.Leave();
        for (var i = 0; i < 3; i++)
            (barriers[i].StateBefore, barriers[i].StateAfter) = (barriers[i].StateAfter, barriers[i].StateBefore);
        D3D12Video.ResourceBarrier(_list, 3, barriers);
        Com.Check(D3D12Video.Close(_list), "ID3D12VideoEncodeCommandList::Close");

        // The graphics lists submitted so far may still read these pictures: the estimate starts after them (GPU-side), never beside them.
        var graphics = _gpu.Graphics;
        var drawn = graphics.Fence.LastSignaled;
        if (drawn != 0 && !graphics.IsDone(drawn))
            _queue.GpuWait(graphics.Fence, drawn);
        var list = _list;
        var value = _queue.Submit(new ReadOnlySpan<nint>(&list, 1));
        _allocatorDone[_current] = value;
        return value;
    }

    public void Dispose()
    {
        // Objects the GPU may still use are kept (not freed under it) when the queue does not finish.
        if (!_queue.WaitIdle(2000) && _gpu.CaptureRemoval() >= 0)
        {
            GpuNativeBreadcrumbs.Mark("D3D12Video", "a motion estimator was disposed with its estimate still running: its objects are kept");
            return;
        }

        Field?.Dispose();
        Field = null;
        Com.Release(ref _list);
        for (var i = 0; i < Allocators; i++)
            Com.Release(ref _allocators[i]);
        Com.Release(ref _heap);
        Com.Release(ref _estimator);
        Com.Release(ref _video1);
        _queue.Dispose();
    }
}
