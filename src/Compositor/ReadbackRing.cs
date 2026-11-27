using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 B4 (W0 contract): the export readback ring -----
//
// A readback frame (FlagReadback: exports, filmstrips, thumbnails) no longer drains the GPU (GpuFrame.Finish) in the frame that drew it,
// nor copies its rows twice (a READBACK buffer, then the section). Its GPU copy goes into one of Depth slots of the client's section and
// the worker publishes that slot once the copy's fence has passed (CompositorWorker.DrainReadbacks: a later turn, polled at
// ReadbackPollMs while copies fly). Where ID3D12Device3::OpenExistingHeapFromFileMapping opens the section as a heap (Direct), the copy
// lands in the section itself at D3D12's pitch; elsewhere (Packed, the fallback) a READBACK buffer per slot is copied out by the CPU at
// publish, rows packed. ControlBlock.ReadbackSequence is still written last, so a client waiting for its sequence reads a whole frame.

/// <summary>A readback frame's pixel layout: BGRA8, or the NV12 / P010 planes (luma, then interleaved chroma at half size).</summary>
internal enum ReadbackFormat
{
    Bgra8 = 0,
    Nv12 = 1,
    P010 = 2,
}

/// <summary>How a slot's frame reached the section.</summary>
internal enum ReadbackDelivery
{
    /// <summary>The CPU copied it from a READBACK buffer, rows packed (the fallback; the pre-6.0A5 layout in slot 0).</summary>
    Packed = 0,

    /// <summary>The GPU copied it straight into the section (a buffer placed in the heap opened from it), rows at Pitch.</summary>
    Direct = 1,
}

/// <summary>One slot's layout: rows of RowBytes at Pitch, the chroma plane (planar formats) at ChromaOffset, the slot SlotBytes long.</summary>
internal readonly record struct ReadbackFrameLayout(int Width, int Height, ReadbackFormat Format, ReadbackDelivery Delivery, int RowBytes, int Pitch,
    int ChromaRows, int ChromaRowBytes, int ChromaPitch, long ChromaOffset, long FrameBytes, long SlotBytes)
{
    public bool Planar => Format != ReadbackFormat.Bgra8;
}

internal static class ReadbackRingLayout
{
    /// <summary>Slots in flight: the GPU fills one while the client reads the other.</summary>
    public const int Depth = 2;

    /// <summary>D3D12_TEXTURE_DATA_PITCH_ALIGNMENT, D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT and D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT.</summary>
    public const int RowPitchAlignment = 256, PlacementAlignment = 512, SlotAlignment = 65536;

    public static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;

    /// <summary>The layout of a <paramref name="width"/> x <paramref name="height"/> frame (Packed: exactly CompositorProtocol's frame bytes).</summary>
    public static ReadbackFrameLayout Of(int width, int height, ReadbackFormat format, ReadbackDelivery delivery)
    {
        (width, height) = (Math.Max(width, 1), Math.Max(height, 1));
        var sample = format == ReadbackFormat.P010 ? 2 : 1;
        var rowBytes = format == ReadbackFormat.Bgra8 ? width * 4 : width * sample;
        var (chromaRows, chromaRowBytes) = format == ReadbackFormat.Bgra8 ? (0, 0) : ((height + 1) / 2, (width + 1) / 2 * 2 * sample);
        var direct = delivery == ReadbackDelivery.Direct;
        var pitch = direct ? (int)AlignUp(rowBytes, RowPitchAlignment) : rowBytes;
        var chromaPitch = chromaRows == 0 ? 0 : direct ? (int)AlignUp(chromaRowBytes, RowPitchAlignment) : chromaRowBytes;
        var lumaBytes = (long)pitch * height;
        var chromaOffset = chromaRows == 0 ? 0 : direct ? AlignUp(lumaBytes, PlacementAlignment) : lumaBytes;
        var frameBytes = chromaRows == 0 ? lumaBytes : chromaOffset + (long)chromaPitch * chromaRows;
        return new(width, height, format, delivery, rowBytes, pitch, chromaRows, chromaRowBytes, chromaPitch, chromaOffset, frameBytes, AlignUp(frameBytes, SlotAlignment));
    }

    /// <summary>Slot <paramref name="slot"/>'s offset in the section (64 KB-aligned: a placed buffer's offset).</summary>
    public static long SlotOffset(in ReadbackFrameLayout layout, int slot) => layout.SlotBytes * Math.Clamp(slot, 0, Depth - 1);

    /// <summary>The section capacity the client makes for the ring (a multiple of 64 KB).</summary>
    public static long SectionBytes(in ReadbackFrameLayout layout) => layout.SlotBytes * Depth;
}

/// <summary>The ring's control words (NextGenControl.Readback*): the worker publishes, the client finds the slot holding its sequence.</summary>
internal static class ReadbackRingControl
{
    public static int SequenceOffset(int slot) => NextGenControl.ReadbackSequence0 + 8 * Math.Clamp(slot, 0, ReadbackRingLayout.Depth - 1);

    public static long Sequence(ref ControlBlock control, int slot) => Volatile.Read(ref NextGenControl.Long(ref control, SequenceOffset(slot)));

    /// <summary>
    /// Publishes a landed slot (worker): its layout words, the slot's sequence, the latest slot, the legacy size words (ReadbackRowBytes
    /// stays the packed row, as CompositorClient sizes frames by it), then ControlBlock.ReadbackSequence last (release).
    /// </summary>
    public static void Publish(ref ControlBlock control, int slot, in ReadbackFrameLayout layout, long sequence)
    {
        slot = Math.Clamp(slot, 0, ReadbackRingLayout.Depth - 1);
        NextGenControl.Int(ref control, NextGenControl.ReadbackPitch) = layout.Pitch;
        NextGenControl.Int(ref control, NextGenControl.ReadbackChromaPitch) = layout.ChromaPitch;
        NextGenControl.Long(ref control, NextGenControl.ReadbackChromaOffset) = layout.ChromaOffset;
        NextGenControl.Long(ref control, NextGenControl.ReadbackSlotBytes) = layout.SlotBytes;
        NextGenControl.Int(ref control, NextGenControl.ReadbackDelivery) = (int)layout.Delivery;
        Volatile.Write(ref NextGenControl.Long(ref control, SequenceOffset(slot)), sequence);
        Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.ReadbackLatestSlot), slot);
        (control.ReadbackWidth, control.ReadbackHeight, control.ReadbackRowBytes) = (layout.Width, layout.Height, layout.RowBytes);
        Volatile.Write(ref control.ReadbackSequence, sequence);
    }

    /// <summary>The slot holding <paramref name="sequence"/> (client), or -1 (not landed, or the legacy single frame at offset 0).</summary>
    public static int SlotOf(ref ControlBlock control, long sequence)
    {
        if (sequence <= 0)
            return -1;
        for (var slot = 0; slot < ReadbackRingLayout.Depth; slot++)
        {
            if (Sequence(ref control, slot) == sequence)
                return slot;
        }

        return -1;
    }

    public static ReadbackDelivery Delivery(ref ControlBlock control) => (ReadbackDelivery)Volatile.Read(ref NextGenControl.Int(ref control, NextGenControl.ReadbackDelivery));

    public static int Pitch(ref ControlBlock control) => Volatile.Read(ref NextGenControl.Int(ref control, NextGenControl.ReadbackPitch));

    public static long ChromaOffset(ref ControlBlock control) => Volatile.Read(ref NextGenControl.Long(ref control, NextGenControl.ReadbackChromaOffset));

    public static long SlotBytes(ref ControlBlock control) => Volatile.Read(ref NextGenControl.Long(ref control, NextGenControl.ReadbackSlotBytes));

    /// <summary>Forgets every slot (a new section generation: nothing in the old one is readable any more).</summary>
    public static void Reset(ref ControlBlock control)
    {
        for (var slot = 0; slot < ReadbackRingLayout.Depth; slot++)
            Volatile.Write(ref NextGenControl.Long(ref control, SequenceOffset(slot)), 0);
        Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.ReadbackDelivery), 0);
    }
}
