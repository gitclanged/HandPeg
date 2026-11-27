using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using HandPegApp.Compositor;

namespace HandPegApp.Services;

/// <summary>
/// B4 (Pass 6.0A5): the client's half of the export readback ring (ReadbackRing.cs). A ring frame is found by its own slot
/// (ReadbackRingControl.TryFind: its layout and offset), copied out of the section packed (BGRA rows, or NV12 / P010 luma rows then
/// chroma rows: the bytes the serial path delivered, so FFmpeg's input is unchanged) and then acknowledged (ReadbackRingControl.Consume),
/// never before: the worker reuses only acknowledged slots. The one row copy here replaces the worker's CPU copy-out and the client's
/// second copy of the serial path.
/// </summary>
internal static class ReadbackRingReader
{
    /// <summary>The packed bytes a ring frame of <paramref name="layout"/> delivers.</summary>
    public static long PackedBytes(in ReadbackFrameLayout layout) =>
        (long)layout.RowBytes * layout.Height + (layout.Planar ? (long)layout.ChromaRowBytes * layout.ChromaRows : 0);

    /// <summary>
    /// Copies the ring frame of <paramref name="layout"/> at <paramref name="offset"/> in <paramref name="view"/> into <paramref name="into"/>,
    /// rows packed. False (nothing copied) when <paramref name="into"/> is short or the frame lies outside the mapped view.
    /// </summary>
    public static unsafe bool CopyOut(MemoryMappedViewAccessor view, in ReadbackFrameLayout layout, long offset, Span<byte> into)
    {
        var packed = PackedBytes(layout);
        if (packed <= 0 || into.Length < packed || offset < 0 || offset + layout.FrameBytes > view.Capacity)
            return false;
        byte* data = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref data);
        try
        {
            var slot = data + view.PointerOffset + offset;
            Rows(slot, layout.Pitch, into, layout.RowBytes, layout.Height);
            if (layout.Planar)
                Rows(slot + layout.ChromaOffset, layout.ChromaPitch, into[(layout.RowBytes * layout.Height)..], layout.ChromaRowBytes, layout.ChromaRows);
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }

        return true;
    }

    /// <summary>
    /// Waits up to <paramref name="milliseconds"/> for the ring frame of <paramref name="sequence"/> to land (ReadbackRingControl.SlotOf),
    /// sleeping on <paramref name="signal"/> (the frame event the worker sets after publishing a slot) in slices of at most
    /// <see cref="CompositorClient.ReadbackSliceMs"/>; false on timeout or once <paramref name="abort"/> is set. Allocation-free.
    /// </summary>
    public static bool WaitForFrame(ref ControlBlock control, long sequence, WaitHandle signal, WaitHandle? abort, int milliseconds)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(milliseconds * (Stopwatch.Frequency / 1000.0));
        while (ReadbackRingControl.SlotOf(ref control, sequence) < 0)
        {
            if (abort?.WaitOne(0) == true)
                return false;
            var left = (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (left <= 0)
                return false;
            signal.WaitOne((int)Math.Min(left, CompositorClient.ReadbackSliceMs));
        }

        return true;
    }

    private static unsafe void Rows(byte* from, int pitch, Span<byte> into, int rowBytes, int rows)
    {
        for (var y = 0; y < rows; y++)
            new ReadOnlySpan<byte>(from + (long)y * pitch, rowBytes).CopyTo(into.Slice(y * rowBytes, rowBytes));
    }
}
