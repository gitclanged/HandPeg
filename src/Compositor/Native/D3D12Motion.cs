using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.Native;

// ----- Pass 6.0A5 C: D3D12 Video motion estimation (d3d12video.h): ID3D12VideoDevice1 and ID3D12VideoEncodeCommandList -----

/// <summary>
/// Motion estimation constants and calls (HardwareMotion uses them). ID3D12VideoEncodeCommandList shares ID3D12VideoDecodeCommandList's
/// first twelve methods (Close, Reset, ..., ResourceBarrier, ..., EndEvent: D3D12Video.Close / Reset / ResourceBarrier take either list);
/// its thirteenth and fourteenth are EstimateMotion and ResolveMotionVectorHeap, where the decode list has DecodeFrame and WriteBufferImmediate.
/// </summary>
internal static unsafe class D3D12Motion
{
    /// <summary>D3D12_FEATURE_VIDEO_MOTION_ESTIMATOR and D3D12_COMMAND_LIST_TYPE_VIDEO_ENCODE.</summary>
    public const uint FeatureMotionEstimator = 20, CommandListVideoEncode = 6;

    /// <summary>D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ and _WRITE.</summary>
    public const uint StateVideoEncodeRead = 0x200000, StateVideoEncodeWrite = 0x800000;

    /// <summary>The 8 x 8 search block and quarter-pel precision: their support flags and their enum values.</summary>
    public const uint BlockSize8x8Flag = 0x1, QuarterPelFlag = 0x1, BlockSize8x8 = 0, QuarterPel = 0;

    public static readonly Guid IidVideoDevice1 = new("981611ad-a144-4c83-9890-f30e26d658ab"), IidMotionEstimator = new("33fdae0e-098b-428f-87bb-34b695de08f8"),
        IidMotionVectorHeap = new("5be17987-743a-4061-834b-23d22daea505"), IidVideoEncodeCommandList = new("8455293a-0cbd-4831-9b39-fbdbab724723");

    private const int EncodeListEstimateMotion = ID3D12VideoDecodeCommandListSlot.DecodeFrame, EncodeListResolveMotionVectorHeap = ID3D12VideoDecodeCommandListSlot.DecodeFrame + 1;

    /// <summary>ID3D12VideoDevice::CheckFeatureSupport(D3D12_FEATURE_VIDEO_MOTION_ESTIMATOR); false when the call fails.</summary>
    public static bool CheckSupport(nint videoDevice, ref FeatureDataVideoMotionEstimator support)
    {
        fixed (FeatureDataVideoMotionEstimator* data = &support)
            return ((delegate* unmanaged<nint, uint, void*, uint, int>)Com.Table(videoDevice)[ID3D12VideoDeviceSlot.CheckFeatureSupport])(
                videoDevice, FeatureMotionEstimator, data, (uint)sizeof(FeatureDataVideoMotionEstimator)) >= 0;
    }

    public static int CreateEstimator(nint videoDevice1, in VideoMotionEstimatorDesc desc, out nint estimator)
    {
        nint made = 0;
        var id = IidMotionEstimator;
        fixed (VideoMotionEstimatorDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, VideoMotionEstimatorDesc*, nint, Guid*, nint*, int>)Com.Table(videoDevice1)[ID3D12VideoDevice1Slot.CreateVideoMotionEstimator])(
                videoDevice1, d, 0, &id, &made);
            estimator = hr < 0 ? 0 : made;
            return hr;
        }
    }

    public static int CreateVectorHeap(nint videoDevice1, in VideoMotionEstimatorDesc desc, out nint heap)
    {
        nint made = 0;
        var id = IidMotionVectorHeap;
        fixed (VideoMotionEstimatorDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, VideoMotionEstimatorDesc*, nint, Guid*, nint*, int>)Com.Table(videoDevice1)[ID3D12VideoDevice1Slot.CreateVideoMotionVectorHeap])(
                videoDevice1, d, 0, &id, &made);
            heap = hr < 0 ? 0 : made;
            return hr;
        }
    }

    /// <summary>ID3D12VideoEncodeCommandList::EstimateMotion: the motion from the reference to the input picture into the heap.</summary>
    public static void EstimateMotion(nint list, nint estimator, nint heap, in VideoMotionEstimatorInput input)
    {
        var output = heap;
        fixed (VideoMotionEstimatorInput* i = &input)
            ((delegate* unmanaged<nint, nint, nint*, VideoMotionEstimatorInput*, void>)Com.Table(list)[EncodeListEstimateMotion])(list, estimator, &output, i);
    }

    /// <summary>ID3D12VideoEncodeCommandList::ResolveMotionVectorHeap: the heap's vectors into an R16G16_SINT texture (one per block).</summary>
    public static void ResolveMotionVectorHeap(nint list, nint texture, nint heap, int width, int height)
    {
        var output = new ResolveMotionVectorHeapOutput { MotionVectorTexture2D = texture };
        var input = new ResolveMotionVectorHeapInput { MotionVectorHeap = heap, PixelWidth = (uint)width, PixelHeight = (uint)height };
        ((delegate* unmanaged<nint, ResolveMotionVectorHeapOutput*, ResolveMotionVectorHeapInput*, void>)Com.Table(list)[EncodeListResolveMotionVectorHeap])(list, &output, &input);
    }
}

/// <summary>D3D12_VIDEO_SIZE_RANGE.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VideoSizeRange
{
    public uint MaxWidth, MaxHeight, MinWidth, MinHeight;
}

/// <summary>D3D12_FEATURE_DATA_VIDEO_MOTION_ESTIMATOR (32 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataVideoMotionEstimator
{
    public uint NodeIndex, InputFormat, BlockSizeFlags, PrecisionFlags;
    public VideoSizeRange SizeRange;
}

/// <summary>D3D12_VIDEO_MOTION_ESTIMATOR_DESC and D3D12_VIDEO_MOTION_VECTOR_HEAP_DESC (the same fields, 32 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VideoMotionEstimatorDesc
{
    public uint NodeMask, InputFormat, BlockSize, Precision;
    public VideoSizeRange SizeRange;
}

/// <summary>D3D12_VIDEO_MOTION_ESTIMATOR_INPUT (40 bytes): the input and reference pictures (NV12) and an optional hint heap.</summary>
[StructLayout(LayoutKind.Explicit, Size = 40)]
internal struct VideoMotionEstimatorInput
{
    [FieldOffset(0)] public nint InputTexture2D;
    [FieldOffset(8)] public uint InputSubresourceIndex;
    [FieldOffset(16)] public nint ReferenceTexture2D;
    [FieldOffset(24)] public uint ReferenceSubresourceIndex;
    [FieldOffset(32)] public nint HintMotionVectorHeap;
}

/// <summary>D3D12_RESOLVE_VIDEO_MOTION_VECTOR_HEAP_OUTPUT (32 bytes): the texture and its D3D12_RESOURCE_COORDINATE (origin).</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal struct ResolveMotionVectorHeapOutput
{
    [FieldOffset(0)] public nint MotionVectorTexture2D;
    [FieldOffset(8)] public ulong X;
    [FieldOffset(16)] public uint Y;
    [FieldOffset(20)] public uint Z;
    [FieldOffset(24)] public uint SubresourceIndex;
}

/// <summary>D3D12_RESOLVE_VIDEO_MOTION_VECTOR_HEAP_INPUT (16 bytes).</summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
internal struct ResolveMotionVectorHeapInput
{
    [FieldOffset(0)] public nint MotionVectorHeap;
    [FieldOffset(8)] public uint PixelWidth;
    [FieldOffset(12)] public uint PixelHeight;
}
