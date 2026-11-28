using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 B4 (W0 contract): the export readback ring -----
//
// A readback frame (FlagReadback: exports, filmstrips, thumbnails) no longer drains the GPU (GpuFrame.Finish) in the frame that drew it,
// nor copies its rows twice (a READBACK buffer, then the section). Its GPU copy goes into one of Depth slots of the client's section and
// the worker publishes that slot once the copy's fence has passed (CompositorWorker.DrainReadbacks: a later turn, polled at
// ReadbackPollMs while copies fly). Where ID3D12Device3::OpenExistingHeapFromFileMapping opens the section as a heap (Direct), the copy
// lands in the section itself at D3D12's pitch; elsewhere (Packed, the fallback) a READBACK buffer per slot is copied out by the CPU at
// publish, rows packed.
//
// Ownership (W0-FIX F1, F2): the slot stride is fixed for a section generation (ReadbackRingLayout.Stride of its capacity, latched by
// BeginGeneration), and each slot carries its own frame descriptor beside its sequence, so publishing one slot never changes what a reader
// of the other uses. A slot is reused only once the client has acknowledged its frame (Consume: read or abandoned); TryClaim retracts the
// old sequence before any byte of the slot is overwritten and reports Backpressure while both slots hold unconsumed frames, and the worker
// then defers the readback to a later turn (never a wait in the render path: the viewport keeps presenting, Law 3). A ring frame is found
// only through TryFind: ControlBlock.ReadbackSequence and its size words stay the serial path's, so a reader still on them times out rather
// than misreads a ring frame.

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
    /// <summary>The CPU copied it from a READBACK buffer, rows packed (the fallback).</summary>
    Packed = 0,

    /// <summary>The GPU copied it straight into the section (a buffer placed in the heap opened from it), rows at Pitch.</summary>
    Direct = 1,
}

/// <summary>What TryClaim found for a new readback frame.</summary>
internal enum ReadbackClaim
{
    /// <summary>A slot is the worker's to fill (its old sequence already retracted).</summary>
    Claimed = 0,

    /// <summary>Both slots hold frames the client has not acknowledged: defer the readback (no wait), retry on a later turn.</summary>
    Backpressure = 1,

    /// <summary>The frame is larger than the generation's slot stride: not delivered (the client makes a larger section).</summary>
    DoesNotFit = 2,
}

/// <summary>
/// One frame's layout: rows of RowBytes at Pitch, the chroma plane (planar formats) at ChromaOffset from its slot's start; SlotBytes is the
/// slot footprint it needs (FrameBytes rounded up to 64 KB), never the stride between slots (ReadbackRingLayout.Stride).
/// </summary>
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

    /// <summary>
    /// The slot stride of a section of <paramref name="capacity"/> bytes: half of it, rounded down to 64 KB (a placed buffer's offset).
    /// Fixed for the section generation: both sides take it from the generation's capacity (the worker latches it, BeginGeneration).
    /// </summary>
    public static long Stride(long capacity) => Math.Max(capacity, 0) / Depth / SlotAlignment * SlotAlignment;

    /// <summary>True when <paramref name="layout"/>'s frame fits a slot of <paramref name="stride"/> (never reaching the next slot).</summary>
    public static bool Fits(in ReadbackFrameLayout layout, long stride) => layout.SlotBytes <= stride;

    /// <summary>Slot <paramref name="slot"/>'s offset in a section of slot stride <paramref name="stride"/>.</summary>
    public static long SlotOffset(long stride, int slot) => stride * Math.Clamp(slot, 0, Depth - 1);

    /// <summary>The section capacity a client makes for frames up to <paramref name="layout"/> (a multiple of 64 KB; its stride is SlotBytes).</summary>
    public static long SectionBytes(in ReadbackFrameLayout layout) => layout.SlotBytes * Depth;
}

/// <summary>
/// The ring's control words: per slot its sequence (worker; 0: empty or being filled) and its frame descriptor (worker, written before the
/// sequence), the generation's slot stride (worker) and the client's acknowledgment watermark. Words of NextGenControl's space: slot
/// descriptors in ReadbackPitch / ReadbackChromaPitch, the stride in ReadbackSlotBytes, the watermark at 1832 (free there, not reset by a
/// starting worker); ReadbackChromaOffset, ReadbackDelivery and ReadbackLatestSlot are no longer written.
/// </summary>
internal static class ReadbackRingControl
{
    /// <summary>long: the highest readback sequence the client is done with (read or abandoned; client, monotonic).</summary>
    public const int ConsumedOffset = 1832;

    // Descriptor bits: width 0-13, height 14-27, format 28-29, delivery 30 (positive; 0: none).
    private const int SideBits = 14, MaxSide = (1 << SideBits) - 1;

    public static int SequenceOffset(int slot) => NextGenControl.ReadbackSequence0 + 8 * Math.Clamp(slot, 0, ReadbackRingLayout.Depth - 1);

    public static int DescriptorOffset(int slot) => slot <= 0 ? NextGenControl.ReadbackPitch : NextGenControl.ReadbackChromaPitch;

    public static long Sequence(ref ControlBlock control, int slot) => Volatile.Read(ref NextGenControl.Long(ref control, SequenceOffset(slot)));

    /// <summary>The slot stride the worker latched for the current section generation (0: none; nothing fits).</summary>
    public static long Stride(ref ControlBlock control) => Volatile.Read(ref NextGenControl.Long(ref control, NextGenControl.ReadbackSlotBytes));

    public static long ConsumedThrough(ref ControlBlock control) => Volatile.Read(ref NextGenControl.Long(ref control, ConsumedOffset));

    /// <summary>
    /// A new section generation of <paramref name="capacity"/> bytes (worker, once no copy into the old section is in flight): forgets
    /// every slot, then latches the generation's stride. The client acknowledges (Consume) what it still awaited before replacing a section.
    /// </summary>
    public static void BeginGeneration(ref ControlBlock control, long capacity)
    {
        for (var slot = 0; slot < ReadbackRingLayout.Depth; slot++)
        {
            Volatile.Write(ref NextGenControl.Long(ref control, SequenceOffset(slot)), 0);
            Volatile.Write(ref NextGenControl.Int(ref control, DescriptorOffset(slot)), 0);
        }

        Volatile.Write(ref NextGenControl.Long(ref control, NextGenControl.ReadbackSlotBytes), ReadbackRingLayout.Stride(capacity));
    }

    /// <summary>
    /// A starting worker's ring (NextGenControl.ResetWorkerWords; W0 F1): every slot sequence and descriptor, the stride and the retired
    /// legacy words cleared, and the serial path's ControlBlock.ReadbackSequence too, so no completion a previous worker published (ring or
    /// serial) reads as a frame of this one at offset 0. ControlBlock.ReadbackGeneration names the client's section and stays the client's
    /// (CompositorClient.EnsureReadback); the worker's latch of it starts unset in the new process (CompositorWorker._ringBegun, _readbackGeneration),
    /// so the next readback re-opens the section and begins its generation anew. The acknowledgment watermark is the client's, kept.
    /// </summary>
    public static void Reset(ref ControlBlock control)
    {
        Volatile.Write(ref NextGenControl.Long(ref control, NextGenControl.ReadbackSlotBytes), 0);
        for (var slot = 0; slot < ReadbackRingLayout.Depth; slot++)
        {
            Volatile.Write(ref NextGenControl.Long(ref control, SequenceOffset(slot)), 0);
            Volatile.Write(ref NextGenControl.Int(ref control, DescriptorOffset(slot)), 0);
        }

        Volatile.Write(ref NextGenControl.Long(ref control, NextGenControl.ReadbackChromaOffset), 0);
        Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.ReadbackDelivery), 0);
        Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.ReadbackLatestSlot), 0);
        Volatile.Write(ref control.ReadbackSequence, 0);
    }

    /// <summary>
    /// Claims a slot for a new frame of <paramref name="layout"/> (worker, before recording its copy): an empty slot, else the one whose frame
    /// the client acknowledged, never one in <paramref name="filling"/> (bit per slot the worker is filling). Its old sequence and descriptor
    /// are retracted before any byte of it is overwritten. Backpressure: both slots hold unconsumed frames (none is overwritten).
    /// </summary>
    public static ReadbackClaim TryClaim(ref ControlBlock control, in ReadbackFrameLayout layout, int filling, out int slot)
    {
        slot = -1;
        if (!ReadbackRingLayout.Fits(layout, Stride(ref control)) || !TryDescribe(layout, out _))
            return ReadbackClaim.DoesNotFit;
        var consumed = ConsumedThrough(ref control);
        var oldest = long.MaxValue;
        for (var at = 0; at < ReadbackRingLayout.Depth; at++)
        {
            var held = Sequence(ref control, at);
            if ((filling & (1 << at)) != 0 || (held != 0 && held > consumed) || held >= oldest)
                continue;
            (slot, oldest) = (at, held);
        }

        if (slot < 0)
            return ReadbackClaim.Backpressure;
        Volatile.Write(ref NextGenControl.Long(ref control, SequenceOffset(slot)), 0);
        Volatile.Write(ref NextGenControl.Int(ref control, DescriptorOffset(slot)), 0);
        return ReadbackClaim.Claimed;
    }

    /// <summary>
    /// Publishes a claimed slot whose copy has landed (worker): its descriptor, then its sequence (release). False: not a slot, no sequence,
    /// or a layout the generation's stride does not hold (nothing written).
    /// </summary>
    public static bool Publish(ref ControlBlock control, int slot, in ReadbackFrameLayout layout, long sequence)
    {
        if ((uint)slot >= ReadbackRingLayout.Depth || sequence <= 0 || !ReadbackRingLayout.Fits(layout, Stride(ref control)) || !TryDescribe(layout, out var descriptor))
            return false;
        Volatile.Write(ref NextGenControl.Int(ref control, DescriptorOffset(slot)), descriptor);
        Volatile.Write(ref NextGenControl.Long(ref control, SequenceOffset(slot)), sequence);
        return true;
    }

    /// <summary>The slot holding <paramref name="sequence"/>, or -1.</summary>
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

    /// <summary>
    /// The frame of <paramref name="sequence"/> (client): its slot, its own layout and its offset in the section (checked by the client
    /// against its mapping). Valid until the client acknowledges it (Consume), which it does after copying it out, never before.
    /// </summary>
    public static bool TryFind(ref ControlBlock control, long sequence, out int slot, out ReadbackFrameLayout layout, out long offset)
    {
        slot = SlotOf(ref control, sequence);
        if (slot >= 0 && TryLayoutOf(Volatile.Read(ref NextGenControl.Int(ref control, DescriptorOffset(slot))), out layout)
            && Sequence(ref control, slot) == sequence)
        {
            offset = ReadbackRingLayout.SlotOffset(Stride(ref control), slot);
            return true;
        }

        (slot, layout, offset) = (-1, default, 0);
        return false;
    }

    /// <summary>Acknowledges every readback through <paramref name="sequence"/> (client: read or abandoned): their slots may be reused.</summary>
    public static void Consume(ref ControlBlock control, long sequence)
    {
        ref var consumed = ref NextGenControl.Long(ref control, ConsumedOffset);
        for (var seen = Volatile.Read(ref consumed); sequence > seen;)
        {
            var was = Interlocked.CompareExchange(ref consumed, sequence, seen);
            if (was == seen)
                return;
            seen = was;
        }
    }

    private static bool TryDescribe(in ReadbackFrameLayout layout, out int descriptor)
    {
        descriptor = 0;
        if (layout.Width is < 1 or > MaxSide || layout.Height is < 1 or > MaxSide || (uint)layout.Format > (uint)ReadbackFormat.P010 || (uint)layout.Delivery > (uint)ReadbackDelivery.Direct)
            return false;
        descriptor = layout.Width | layout.Height << SideBits | (int)layout.Format << 28 | (int)layout.Delivery << 30;
        return true;
    }

    private static bool TryLayoutOf(int descriptor, out ReadbackFrameLayout layout)
    {
        var (width, height, format) = (descriptor & MaxSide, (descriptor >> SideBits) & MaxSide, (descriptor >> 28) & 3);
        if (descriptor <= 0 || width == 0 || height == 0 || format > (int)ReadbackFormat.P010)
        {
            layout = default;
            return false;
        }

        layout = ReadbackRingLayout.Of(width, height, (ReadbackFormat)format, (ReadbackDelivery)((descriptor >> 30) & 1));
        return true;
    }
}
