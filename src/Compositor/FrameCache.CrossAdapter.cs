using System.Runtime.InteropServices;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0B2 (a, c): cross-adapter frame adoption and live adapter memory (MultiGpu.cs, CompositorWorker.CrossAdapter.cs) -----

/// <summary>
/// What a handed-across frame carries beside its <see cref="CrossAdapterSlot"/> (written by the producer before the slot is published, so
/// it is whole once the slot's even sequence is seen): its end, chroma plane offset after its luma, colour, flags and (Pass 6.0.3) its
/// decode divisor, its offset in the lane's shared arena and its packed size there.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = Bytes)]
internal struct CrossAdapterFrameInfo
{
    public const int Bytes = 48;

    public const int FlagTenBit = 1, FlagFullRange = 2, FlagKeyFrame = 4, FlagClosed = 8;

    [FieldOffset(0)] public double Until;
    [FieldOffset(8)] public ulong ChromaOffset;
    [FieldOffset(16)] public int Matrix;
    [FieldOffset(20)] public int Transfer;
    [FieldOffset(24)] public int Flags;

    /// <summary>Pass 6.0.3: the DecodeFrame1 output divisor the producer decoded the frame at (1 native).</summary>
    [FieldOffset(28)] public int Divisor;

    /// <summary>Pass 6.0.3: the frame's luma offset in the lane's shared arena and its packed bytes there (CrossAdapterContract.Packed).</summary>
    [FieldOffset(32)] public ulong Offset;
    [FieldOffset(40)] public long PackedBytes;
}

internal sealed unsafe partial class FrameCache
{
    // The primary's copy queue for adopted frames: a local fence each adopted frame lands on (never the cross-adapter one).
    private FrameUploader? _crossAdapterUploader;

    /// <summary>
    /// An adapter's live local-memory budget and usage (IDXGIAdapter3::QueryVideoMemoryInfo, segment group 0: VRAM, or all memory on unified
    /// GPUs), bytes; false when the adapter or the query is unavailable. AI routing reads it per adapter (AiRouting, AiAdapterLoad).
    /// </summary>
    internal static bool LocalMemory(long luid, out long budget, out long usage)
    {
        var adapter3 = Adapter3Of(luid);
        try
        {
            if (adapter3 != 0 && QueryLocalMemory(adapter3, out var info))
            {
                (budget, usage) = ((long)info.Budget, (long)info.CurrentUsage);
                return true;
            }
        }
        finally
        {
            Com.Release(ref adapter3);
        }

        (budget, usage) = (0, 0);
        return false;
    }

    /// <summary>
    /// Adopts a frame a secondary worker decoded on another adapter and handed across in <paramref name="sharedBuffer"/> (a slot's cross-adapter
    /// buffer, CrossAdapterContract.Nv12 layout) as cache source <paramref name="serial"/>. The caller has CPU-confirmed the producer's fence
    /// passed the slot's copy: a primary queue never GPU-waits a cross-adapter fence, so a secondary TDR cannot stall it. The copy into a local
    /// frame runs on this cache's own copy queue, and the frame lands on that local fence (CachedFrame.Pending), which is all a lookup waits
    /// for (Handed). Null when the frame cannot be adopted (no device, a size the slot does not describe).
    /// </summary>
    public CachedFrame? AdoptCrossAdapter(int serial, nint sharedBuffer, in CrossAdapterSlot slot, in CrossAdapterFrameInfo info, out ulong copied)
    {
        copied = 0;
        if (_gpu12 is not { } gpu || sharedBuffer == 0 || serial <= 0 || slot.Width < 2 || slot.Height < 2 || slot.LumaPitch <= 0)
            return null;
        var tenBit = (info.Flags & CrossAdapterFrameInfo.FlagTenBit) != 0;
        var frame = Rent(slot.Width & ~1, slot.Height & ~1, tenBit, software: false);
        try
        {
            var uploader = _crossAdapterUploader ??= new FrameUploader(gpu, "cross-adapter");
            copied = uploader.CopyFromFootprint(sharedBuffer, info.Offset, slot.LumaPitch, info.ChromaOffset, frame.Planar!, tenBit);
            frame.Pending(uploader.Fence.Pointer, copied);
        }
        catch
        {
            Return(frame);
            throw;
        }

        (frame.Source, frame.Time, frame.Until) = (serial, slot.MediaSeconds, info.Until > slot.MediaSeconds ? info.Until : slot.MediaSeconds + 1.0 / 30);
        (frame.Matrix, frame.Transfer, frame.FullRange) = (info.Matrix is 1 or 2 or 4 ? info.Matrix : 1, info.Transfer, (info.Flags & CrossAdapterFrameInfo.FlagFullRange) != 0);
        (frame.KeyFrame, frame.Closed, frame.Ahead) = ((info.Flags & CrossAdapterFrameInfo.FlagKeyFrame) != 0, (info.Flags & CrossAdapterFrameInfo.FlagClosed) != 0, true);
        (frame.CrossAdapter, frame.Divisor) = (true, info.Divisor is 2 or 4 ? info.Divisor : 1); // Pass 6.0.3: the lane's delivery (RemoteDecode)
        Insert(frame);
        return frame;
    }

    /// <summary>
    /// Pass 6.0.3 (producer): pins every cached picture of <paramref name="source"/> after <paramref name="after"/> up to <paramref name="until"/>,
    /// oldest first, into <paramref name="into"/> (the play-ahead frames a lane hands across before the playhead reaches them); the caller
    /// unpins each.
    /// </summary>
    internal void PinAhead(int source, double after, double until, List<CachedFrame> into)
    {
        lock (_gate)
        {
            if (!_bySource.TryGetValue(source, out var list))
                return;
            for (var i = IndexAtOrAfter(list, after + 1e-6); i < list.Count && list[i].Time <= until; i++)
            {
                if (!list[i].HasPicture)
                    continue;
                list[i].Pins++;
                into.Add(list[i]);
            }
        }
    }

    /// <summary>The device adopted frames are copied on (the cross-adapter intake opens the shared heaps and fences on it); null without one.</summary>
    internal Dx12Device? Device12 => _gpu12;

    /// <summary>True once the intake copy queue passed <paramref name="copied"/> (a slot is acknowledged to its producer only then).</summary>
    internal bool CrossAdapterCopied(ulong copied) => copied == 0 || _crossAdapterUploader is not { } uploader || uploader.Fence.Completed >= copied;

    // After the frames (their ready fences hold their own references to the uploader's fence).
    private void DisposeCrossAdapter()
    {
        _crossAdapterUploader?.Dispose();
        _crossAdapterUploader = null;
    }
}

internal sealed unsafe partial class FrameUploader
{
    /// <summary>
    /// Pass 6.0B2: copies an NV12 / P010 frame from a buffer laid out as CrossAdapterContract.Nv12 (luma rows at <paramref name="offset"/>,
    /// chroma rows <paramref name="chromaOffset"/> further, <paramref name="rowPitch"/> bytes each) into <paramref name="target"/>'s planes;
    /// returns the copy's fence value on this queue, without waiting.
    /// </summary>
    public ulong CopyFromFootprint(nint buffer, ulong offset, int rowPitch, ulong chromaOffset, Dx12Texture target, bool tenBit)
    {
        var crumb = GpuNativeBreadcrumbs.EnterCrossAdapter(CrossAdapterContract.CrumbCopy, _gpu.AdapterLuid, (long)offset);
        _list.Begin();
        for (var plane = 0; plane < 2; plane++)
        {
            var from = BufferPlane(buffer, offset, rowPitch, chromaOffset, target.Width, target.Height, tenBit, plane);
            var to = new TextureCopyLocation { Resource = target.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = (uint)plane };
            _list.List.CopyTextureRegion(&to, 0, 0, 0, &from, null);
        }

        var value = _list.Submit();
        crumb.Leave();
        return value;
    }

    /// <summary>
    /// Pass 6.0B2 (producer): copies <paramref name="source"/>'s planes into a cross-adapter buffer footprint once <paramref name="after"/>
    /// reached <paramref name="afterValue"/> (a local fence of this adapter, waited on this queue), then signals the shared cross-adapter
    /// <paramref name="shared"/> fence with <paramref name="sharedValue"/> from this queue; returns the copy's own fence value. F9: the shared
    /// signal's HRESULT comes back in <paramref name="signalResult"/> instead of a throw, so the caller always holds the submitted copy's value
    /// (and keeps everything it touches until that value completes) whatever the signal did.
    /// </summary>
    public ulong CopyToFootprint(Dx12Texture source, nint buffer, ulong offset, int rowPitch, ulong chromaOffset, bool tenBit, nint after, ulong afterValue,
        Dx12Fence shared, ulong sharedValue, out int signalResult)
    {
        if (after != 0 && afterValue != 0)
            _queue.GpuWait(after, afterValue, "ID3D12CommandQueue::Wait (cross-adapter copy-out)");
        var crumb = GpuNativeBreadcrumbs.EnterCrossAdapter(CrossAdapterContract.CrumbCopy, _gpu.AdapterLuid, (long)sharedValue);
        _list.Begin();
        for (var plane = 0; plane < 2; plane++)
        {
            var from = new TextureCopyLocation { Resource = source.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = (uint)plane };
            var to = BufferPlane(buffer, offset, rowPitch, chromaOffset, source.Width, source.Height, tenBit, plane);
            _list.List.CopyTextureRegion(&to, 0, 0, 0, &from, null);
        }

        var value = _list.Submit();
        signalResult = _queue.Queue.Signal(shared.Pointer, sharedValue);
        crumb.Leave(signalResult);
        return value;
    }

    /// <summary>Waits (bounded) for a copy this uploader submitted; false on timeout, never a hung-GPU throw (a secondary's fault stays its own).</summary>
    public bool TryWaitFor(ulong value, int milliseconds) => _queue.Fence.Wait(value, milliseconds);

    // One plane of an NV12 / P010 footprint: R8 / R16 luma, R8G8 / R16G16 chroma at half size, 512-byte aligned (CrossAdapterContract.Nv12).
    private static TextureCopyLocation BufferPlane(nint buffer, ulong offset, int rowPitch, ulong chromaOffset, int width, int height, bool tenBit, int plane) => new()
    {
        Resource = buffer,
        Type = TextureCopyLocation.TypePlacedFootprint,
        FootprintOffset = offset + (plane == 0 ? 0 : chromaOffset),
        FootprintFormat = (uint)(plane == 0 ? (tenBit ? Dxgi12Format.R16Unorm : Dxgi12Format.R8Unorm) : (tenBit ? Dxgi12Format.R16G16Unorm : Dxgi12Format.R8G8Unorm)),
        FootprintWidth = (uint)(plane == 0 ? width : width / 2),
        FootprintHeight = (uint)(plane == 0 ? height : height / 2),
        FootprintDepth = 1,
        FootprintRowPitch = (uint)rowPitch,
    };
}
