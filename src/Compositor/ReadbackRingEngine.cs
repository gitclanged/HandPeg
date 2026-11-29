using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

/// <summary>
/// B4 (Pass 6.0A5): the worker's half of the export readback ring (ReadbackRing.cs). Bound to the client's section generation
/// (<see cref="Adopt"/>): Direct where the device opens the section itself as a heap (ID3D12Device3::OpenExistingHeapFromFileMapping,
/// D3D12_FEATURE_EXISTING_HEAPS), one buffer placed per slot at its 64 KB-aligned offset, so the GPU copies a frame's planes straight into
/// the section at D3D12's pitch; else Packed, a READBACK buffer per slot copied out row by row (packed) when its copy has landed.
/// <see cref="Record"/> records a claimed slot's copies into the frame's list (no submit, no wait); <see cref="Submitted"/> stamps them
/// with the graphics fence value of their submit; <see cref="TryLanded"/> hands back, oldest first, a slot whose copy passed its fence
/// (the caller publishes it: ReadbackRingControl.Publish, then <see cref="Announce"/> wakes the client). One worker render thread.
/// </summary>
internal sealed unsafe class ReadbackRingEngine : IDisposable
{
    /// <summary>D3D12_FEATURE_EXISTING_HEAPS and D3D12_FEATURE_DATA_EXISTING_HEAPS.</summary>
    private const uint FeatureExistingHeaps = 22;

    [StructLayout(LayoutKind.Sequential)]
    private struct FeatureDataExistingHeaps
    {
        public int Supported;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyBox
    {
        public uint Left, Top, Front, Right, Bottom, Back;
    }

    private struct Slot
    {
        public nint Buffer;
        public bool Filling;
        public ulong Fence;
        public long Sequence;
        public ReadbackFrameLayout Layout, Copied;
    }

    private readonly GpuDevice _gpu;
    private readonly Slot[] _slots = new Slot[ReadbackRingLayout.Depth];
    private MemoryMappedFile? _file;
    private MemoryMappedViewAccessor? _view;
    private nint _heap;
    private EventWaitHandle? _frameEvent;

    public ReadbackRingEngine(GpuDevice gpu) => _gpu = gpu;

    /// <summary>The section generation the ring is bound to (0: none).</summary>
    public int Generation { get; private set; }

    /// <summary>The generation's slot stride (ReadbackRingLayout.Stride of its capacity; 0: no ring).</summary>
    public long Stride { get; private set; }

    public ReadbackDelivery Delivery { get; private set; }

    /// <summary>A bit per slot whose copy is recorded or in flight (ReadbackRingControl.TryClaim's <c>filling</c>).</summary>
    public int Filling
    {
        get
        {
            var bits = 0;
            for (var i = 0; i < _slots.Length; i++)
                bits |= _slots[i].Filling ? 1 << i : 0;
            return bits;
        }
    }

    /// <summary>
    /// ID3D12Device3::OpenExistingHeapFromFileMapping: the file mapping <paramref name="fileMapping"/> as an ID3D12Heap the GPU writes into
    /// (0 where the device lacks D3D12_FEATURE_EXISTING_HEAPS or ID3D12Device3, or the call fails: the Packed fallback).
    /// </summary>
    public static nint OpenExistingHeapFromFileMapping(Dx12Device gpu, nint fileMapping)
    {
        var existing = default(FeatureDataExistingHeaps);
        if (fileMapping == 0 || gpu.Device.CheckFeatureSupport(FeatureExistingHeaps, ref existing) < 0 || existing.Supported == 0)
            return 0;
        var device3 = Com.Query(gpu.DevicePointer, Iid.D3D12Device3);
        if (device3 == 0)
            return 0;
        try
        {
            nint heap = 0;
            var id = Iid.D3D12Heap;
            var crumb = GpuNativeBreadcrumbs.Enter(NativeCallNames.OpenExistingHeapFromFileMapping);
            var hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)Com.Table(device3)[ID3D12Device3Slot.OpenExistingHeapFromFileMapping])(device3, fileMapping, &id, &heap);
            crumb.Leave();
            return hr >= 0 ? heap : 0;
        }
        finally
        {
            Com.Release(ref device3);
        }
    }

    /// <summary>
    /// Binds the ring to section generation <paramref name="generation"/> of <paramref name="capacity"/> bytes (after the old one drained,
    /// <see cref="TryLanded"/> with wait). False: no section, or one too small for two slots (the serial path reads back then).
    /// </summary>
    public bool Adopt(CompositorSharedMemory shared, int generation, long capacity)
    {
        if (generation == Generation)
            return Stride > 0;
        Release();
        Generation = generation;
        Stride = generation > 0 ? ReadbackRingLayout.Stride(capacity) : 0;
        if (Stride <= 0 || _gpu.D3D12 is not { } d3d12)
        {
            Stride = 0;
            return false;
        }

        try
        {
            _file = MemoryMappedFile.OpenExisting(CompositorProtocol.ReadbackSection(shared.BaseName, generation), MemoryMappedFileRights.ReadWrite);
            // HANDPEG_NEXTGEN_OFF=heap forces the Packed fallback on a capable device too.
            _heap = NextGenGates.Allows(NextGenFeature.HeapFromFileMapping) ? OpenExistingHeapFromFileMapping(d3d12, _file.SafeMemoryMappedFileHandle.DangerousGetHandle()) : 0;
            // W1 F6: Direct only once every slot's placed buffer exists (made here, not in Record), so a device that opens the heap but
            // refuses a placement falls back to Packed before any frame claims a slot.
            Delivery = _heap != 0 && PlaceSlots() ? ReadbackDelivery.Direct : ReadbackDelivery.Packed;
            if (Delivery == ReadbackDelivery.Packed)
                _view = _file.CreateViewAccessor(0, Stride * ReadbackRingLayout.Depth, MemoryMappedFileAccess.ReadWrite);
            if (_frameEvent is null && EventWaitHandle.TryOpenExisting(CompositorProtocol.FrameEvent(shared.BaseName), out var frameEvent))
                _frameEvent = frameEvent;
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or GpuException { IsDeviceLost: false })
        {
            AppLog.Write("Compositor worker: readback ring", ex);
            Release();
            Stride = 0;
            return false;
        }
    }

    // Direct: a buffer placed over each slot of the heap; false (each one made, and the heap, retired) where a placement is refused.
    private bool PlaceSlots()
    {
        Delivery = ReadbackDelivery.Direct;
        try
        {
            for (var i = 0; i < _slots.Length; i++)
                _slots[i].Buffer = MakeBuffer(i);
            return true;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            AppLog.Write("Compositor worker: readback ring placed buffers (Packed readback takes over)", ex);
            for (var i = 0; i < _slots.Length; i++)
                GpuFrame.RetireBuffer(_gpu, ref _slots[i].Buffer);
            GpuFrame.Retire(_gpu, new RetiredHeap(_heap));
            _heap = 0;
            Delivery = ReadbackDelivery.Packed;
            return false;
        }
    }

    /// <summary>
    /// Records the copy of a frame into <paramref name="slot"/> (claimed through ReadbackRingControl.TryClaim) into <paramref name="list"/>:
    /// <paramref name="first"/> (the BGRA frame, or the luma plane) and <paramref name="second"/> (the chroma plane, planar formats) at
    /// <paramref name="layout"/>'s place. Direct copies land in the section; Packed ones in the slot's READBACK buffer at D3D12's pitch.
    /// </summary>
    public void Record(Dx12CommandList list, int slot, in ReadbackFrameLayout layout, long sequence, GpuTexture first, GpuTexture? second)
    {
        ref var s = ref _slots[slot];
        var copied = Delivery == ReadbackDelivery.Direct ? layout : ReadbackRingLayout.Of(layout.Width, layout.Height, layout.Format, ReadbackDelivery.Direct);
        if (s.Buffer == 0)
            s.Buffer = MakeBuffer(slot);
        CopyPlane(list, first, s.Buffer, 0, layout.Width, layout.Height, copied.Pitch);
        if (layout.Planar && second is not null)
            CopyPlane(list, second, s.Buffer, (ulong)copied.ChromaOffset, (layout.Width + 1) / 2, copied.ChromaRows, copied.ChromaPitch);
        (s.Filling, s.Fence, s.Sequence, s.Layout, s.Copied) = (true, 0, sequence, layout, copied);
    }

    /// <summary>
    /// The graphics fence value of the oldest submitted slot still filling (the one <see cref="TryLanded"/> publishes next); 0 when none:
    /// the worker loop's wake (CompositorWorker.ArmReadbackWake, perf sweep 6.0).
    /// </summary>
    public ulong OldestPendingFence
    {
        get
        {
            var slot = -1;
            for (var i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].Filling && _slots[i].Fence != 0 && (slot < 0 || _slots[i].Sequence < _slots[slot].Sequence))
                    slot = i;
            }

            return slot < 0 ? 0 : _slots[slot].Fence;
        }
    }

    /// <summary>Stamps every slot recorded since the last submit with <paramref name="fence"/> (the graphics fence value of that submit).</summary>
    public void Submitted(ulong fence)
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].Filling && _slots[i].Fence == 0)
                _slots[i].Fence = fence;
        }
    }

    /// <summary>
    /// The oldest submitted slot whose copy has landed (<paramref name="wait"/>: waiting for it, bounded); a Packed slot is copied out into the
    /// section first. False when none has. The slot stops filling; the caller publishes it.
    /// </summary>
    public bool TryLanded(bool wait, out int slot, out ReadbackFrameLayout layout, out long sequence)
    {
        (slot, layout, sequence) = (-1, default, 0);
        for (var i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].Filling && _slots[i].Fence != 0 && (slot < 0 || _slots[i].Sequence < _slots[slot].Sequence))
                slot = i;
        }

        if (slot < 0 || _gpu.D3D12 is not { } d3d12)
            return false;
        ref var s = ref _slots[slot];
        if (!d3d12.Graphics.IsDone(s.Fence) && (!wait || !d3d12.Graphics.Fence.Wait(s.Fence, 2000)))
        {
            slot = -1;
            return false;
        }

        if (Delivery == ReadbackDelivery.Packed && !CopyOut(slot))
        {
            s.Filling = false;
            slot = -1;
            return false;
        }

        s.Filling = false;
        (layout, sequence) = (s.Layout, s.Sequence);
        return true;
    }

    /// <summary>Wakes a client waiting for a readback (the frame event the worker also sets after each scene).</summary>
    public void Announce() => _frameEvent?.Set();

    // Packed: the landed READBACK buffer's rows (D3D12's pitch) into the section slot, rows packed.
    private bool CopyOut(int slot)
    {
        ref var s = ref _slots[slot];
        if (_view is not { } view)
            return false;
        byte* data = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref data);
        try
        {
            var into = data + view.PointerOffset + ReadbackRingLayout.SlotOffset(Stride, slot);
            var (layout, copied) = (s.Layout, s.Copied);
            var luma = Footprint(0, layout.Width, layout.Height, copied.Pitch);
            GpuFrame.CopyOut(s.Buffer, luma, new Span<byte>(into, (int)Math.Min(layout.FrameBytes, int.MaxValue)), layout.Pitch, layout.RowBytes, layout.Height);
            if (layout.Planar)
            {
                var chroma = Footprint((ulong)copied.ChromaOffset, (layout.Width + 1) / 2, copied.ChromaRows, copied.ChromaPitch);
                GpuFrame.CopyOut(s.Buffer, chroma, new Span<byte>(into + layout.ChromaOffset, (int)Math.Min(layout.FrameBytes - layout.ChromaOffset, int.MaxValue)),
                    layout.ChromaPitch, layout.ChromaRowBytes, layout.ChromaRows);
            }

            return true;
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static PlacedSubresourceFootprint Footprint(ulong offset, int width, int height, int pitch) =>
        new() { Offset = offset, Width = (uint)width, Height = (uint)height, Depth = 1, RowPitch = (uint)pitch };

    // Direct: a buffer placed in the section heap over the slot; Packed: a READBACK buffer of the stride.
    private nint MakeBuffer(int slot)
    {
        var d3d12 = _gpu.D3D12 ?? throw new GpuException(Com.Unsupported, "No Direct3D 12 device");
        if (Delivery == ReadbackDelivery.Packed)
            return _gpu.CreateReadbackBuffer((ulong)Stride, "readback ring slot");
        Com.Check(d3d12.Device.CreatePlacedResource(_heap, (ulong)ReadbackRingLayout.SlotOffset(Stride, slot), D3D12.Buffer((ulong)Stride), D3D12.StateCopyDest, null,
            out var buffer), "CreatePlacedResource (readback ring slot)");
        D3D12.Name(buffer, "HandPeg readback ring slot");
        return buffer;
    }

    // Records the copy of `texture`'s top-left width x height into `buffer` at `offset` (512-aligned), rows at `pitch` (256-aligned).
    private void CopyPlane(Dx12CommandList list, GpuTexture texture, nint buffer, ulong offset, int width, int height, int pitch)
    {
        GpuFrame.CopySource(_gpu, texture);
        var to = new TextureCopyLocation
        {
            Resource = buffer,
            Type = TextureCopyLocation.TypePlacedFootprint,
            FootprintOffset = offset,
            FootprintFormat = texture.Dx12!.Format,
            FootprintWidth = (uint)width,
            FootprintHeight = (uint)height,
            FootprintDepth = 1,
            FootprintRowPitch = (uint)pitch,
        };
        var from = new TextureCopyLocation { Resource = texture.Resource, Type = TextureCopyLocation.TypeSubresourceIndex };
        var box = new CopyBox { Right = (uint)width, Bottom = (uint)height, Back = 1 };
        list.FlushBarriers();
        list.List.CopyTextureRegion(&to, 0, 0, 0, &from, &box);
    }

    // The bound generation's buffers, heap and view: freed once the GPU passed their last copy (fence-deferred otherwise).
    private void Release()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            GpuFrame.RetireBuffer(_gpu, ref _slots[i].Buffer);
            _slots[i] = default;
        }

        if (_heap != 0)
        {
            GpuFrame.Retire(_gpu, new RetiredHeap(_heap));
            _heap = 0;
        }

        _view?.Dispose();
        _view = null;
        _file?.Dispose();
        _file = null;
        (Generation, Stride, Delivery) = (0, 0, ReadbackDelivery.Packed);
    }

    public void Dispose()
    {
        Release();
        _frameEvent?.Dispose();
        _frameEvent = null;
    }

    private sealed class RetiredHeap(nint heap) : IDisposable
    {
        private nint _heap = heap;

        public void Dispose() => Com.Release(ref _heap);
    }
}
