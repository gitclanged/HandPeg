using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dx12;

/// <summary>A piece of the upload ring: where the CPU writes and the GPU reads it.</summary>
internal readonly unsafe struct Dx12UploadSlice(byte* cpu, ulong gpu, nint resource, ulong offset, ulong size)
{
    /// <summary>The CPU address to write (write-combined memory: write once, sequentially, never read back).</summary>
    public byte* Cpu { get; } = cpu;

    /// <summary>The GPU virtual address (a root CBV, or a copy source at <see cref="Offset"/> in <see cref="Resource"/>).</summary>
    public ulong Gpu { get; } = gpu;

    public nint Resource { get; } = resource;

    public ulong Offset { get; } = offset;

    public ulong Size { get; } = size;

    public Span<byte> Bytes => new(Cpu, (int)Size);
}

/// <summary>
/// One persistently mapped buffer the CPU fills each frame: pass constants, LUTs, curves, caption atlases, masks and scope data. With
/// Resizable BAR / Smart Access Memory the buffer is in D3D12_HEAP_TYPE_GPU_UPLOAD memory, VRAM the CPU writes directly (no bounce through
/// system memory), within the device's GPU_UPLOAD budget (none on unified memory, where UPLOAD is zero-copy already); otherwise an UPLOAD
/// heap buffer the GPU reads over the bus. A ring: each frame's end is recorded with its graphics-queue fence, and its bytes are written
/// again once that fence has passed. Pass 6.0B3: a ring the GPU has not drained (or one frame larger than it) grows, doubling within
/// <see cref="MostCapacity"/>, instead of stalling the render thread; the buffer it replaced lives until the GPU passes the submit that
/// read it last. GPU_UPLOAD slices start on a 64-byte line so sequential copies fill whole write-combining lines. One writing thread.
/// </summary>
internal sealed unsafe class Dx12UploadRing : IDisposable
{
    /// <summary>The write-combining line: GPU_UPLOAD slices start on it.</summary>
    public const ulong WriteCombineBytes = 64;

    /// <summary>The largest an UPLOAD (system memory) ring grows to; a GPU_UPLOAD one stops at half the device's GPU_UPLOAD budget.</summary>
    public const ulong MostUploadBytes = 64UL << 20;

    private readonly Dx12Device _gpu;
    private nint _buffer;
    private byte* _cpu;
    private ulong _gpuBase;
    private ulong _handed, _returned, _marked;
    private int _owner;
    private readonly Queue<(ulong Fence, ulong Handed)> _frames = new();

    // Buffers a growth replaced (still mapped), freed once the graphics fence passes the submit that read them last (0: not marked yet).
    private readonly List<(nint Buffer, ulong Bytes, bool GpuUpload, ulong Fence)> _retired = [];

    private Dx12UploadRing(Dx12Device gpu) => _gpu = gpu;

    public ulong Capacity { get; private set; }

    /// <summary>True when the ring lives in GPU_UPLOAD (ReBAR) memory.</summary>
    public bool IsGpuUpload { get; private set; }

    public nint Resource => _buffer;

    /// <summary>How many times the ring grew.</summary>
    public int Growths { get; private set; }

    /// <summary>The most the ring grows to: half the device's GPU_UPLOAD budget while in GPU_UPLOAD, else <see cref="MostUploadBytes"/>.</summary>
    public ulong MostCapacity => Math.Max(IsGpuUpload ? (ulong)Math.Max(_gpu.GpuUploadBudget / 2, 0) : MostUploadBytes, Capacity);

    public static Dx12UploadRing Create(Dx12Device gpu, ulong capacity)
    {
        var ring = new Dx12UploadRing(gpu);
        try
        {
            ring.Replace(Round(capacity));
            return ring;
        }
        catch
        {
            ring.Dispose();
            throw;
        }
    }

    private static ulong Round(ulong bytes) => (bytes + 65535) & ~65535UL;

    /// <summary>
    /// <paramref name="size"/> bytes aligned to <paramref name="alignment"/> (256 for constant buffers, 512 for texture uploads; 64 at least in
    /// GPU_UPLOAD). Reclaims, then grows, then waits for the oldest frame in flight when the ring is full; throws when one allocation is
    /// larger than the ring can grow to.
    /// </summary>
    public Dx12UploadSlice Allocate(ulong size, ulong alignment = D3D12.ConstantBufferAlignment)
    {
        if (size == 0 || (size > Capacity && !Grow(size)))
            throw new ArgumentOutOfRangeException(nameof(size), size, "An upload must fit the upload ring.");
        _owner = Environment.CurrentManagedThreadId;
        var reclaimed = false;
        while (true)
        {
            var align = Math.Max(alignment, IsGpuUpload ? WriteCombineBytes : 16);

            // Empty (nothing in flight, everything returned): restart at the ring's start, so a capacity-sized slice never falsely throws.
            if (_frames.Count == 0 && _handed == _returned)
                _handed = _returned = _marked = 0;
            var at = _handed % Capacity;
            var aligned = (at + align - 1) & ~(align - 1);
            var skip = aligned - at;
            if (aligned + size > Capacity)
                skip = Capacity - at; // to the ring's start, which is aligned to any power of two
            if (_handed + skip + size - _returned <= Capacity)
            {
                _handed += skip;
                var offset = _handed % Capacity;
                _handed += size;
                return new Dx12UploadSlice(_cpu + offset, _gpuBase + offset, _buffer, offset, size);
            }

            // B8: the fence's completed value is read only when the ring looks full (otherwise once per frame: Reclaim).
            if (!reclaimed && _frames.Count > 0)
            {
                reclaimed = true;
                Reclaim();
                continue;
            }

            // Pass 6.0B3: still full, so the GPU has not drained it: grow (the new buffer starts empty) rather than stall.
            if (Grow(size))
                continue;
            if (_frames.Count == 0)
                throw new InvalidOperationException("One frame uploads more than the upload ring holds.");
            WaitOldest();
        }
    }

    /// <summary>Copies <paramref name="data"/> (assembled in cached memory) into a new slice in one sequential burst.</summary>
    public Dx12UploadSlice Upload<T>(ReadOnlySpan<T> data, ulong alignment = D3D12.ConstantBufferAlignment) where T : unmanaged
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(data);
        var slice = Allocate((ulong)bytes.Length, alignment);
        bytes.CopyTo(slice.Bytes);
        return slice;
    }

    /// <summary>A constant buffer (padded to 256 bytes) holding <paramref name="value"/>; bind its <see cref="Dx12UploadSlice.Gpu"/> as a root CBV.</summary>
    public Dx12UploadSlice Constants<T>(in T value) where T : unmanaged
    {
        var size = ((ulong)sizeof(T) + 255) & ~255UL;
        var slice = Allocate(size);
        if (size > 4096)
        {
            *(T*)slice.Cpu = value;
            return slice;
        }

        // Assembled in cached scratch and copied as whole lines: no partial-line stores into write-combined memory.
        var scratch = stackalloc byte[(int)size];
        *(T*)scratch = value;
        Buffer.MemoryCopy(scratch, slice.Cpu, size, size);
        return slice;
    }

    /// <summary>Marks everything handed out so far as the frame <paramref name="fenceValue"/> (graphics queue) completes.</summary>
    public void EndFrame(ulong fenceValue) => MarkSubmitted(fenceValue);

    /// <summary>
    /// A11 (Pass 6.0A4): marks what was handed out since the last mark as reusable once <paramref name="fenceValue"/> (graphics queue) passes,
    /// for any submit of the ring's thread (GpuFrame.Submit), not only a frame's last, so warm-ups and readbacks between frames never grow it
    /// to a full-ring wait. Buffers a growth replaced are freed once that submit passes. Another thread or 0: nothing marked.
    /// </summary>
    public void MarkSubmitted(ulong fenceValue)
    {
        if ((_owner != 0 && _owner != Environment.CurrentManagedThreadId) || fenceValue == 0)
            return;
        for (var i = 0; i < _retired.Count; i++)
        {
            if (_retired[i].Fence == 0)
                _retired[i] = _retired[i] with { Fence = fenceValue };
        }

        if (_handed == _marked)
            return;
        _frames.Enqueue((fenceValue, _handed));
        _marked = _handed;
    }

    /// <summary>Returns the space of every marked frame the GPU has passed, and frees replaced buffers it has passed (B8: once per frame).</summary>
    public void Reclaim()
    {
        var done = _gpu.Graphics.Fence.Completed;
        while (_frames.Count > 0 && _frames.Peek().Fence <= done)
            _returned = _frames.Dequeue().Handed;
        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            if (_retired[i].Fence != 0 && _retired[i].Fence <= done)
                FreeRetired(i);
        }
    }

    /// <summary>
    /// Review F12: the capacity a growth of a <paramref name="capacity"/> ring for a <paramref name="size"/>-byte slice makes, 0 when it cannot
    /// grow: doubling, clamped to the largest 64 KB multiple of <paramref name="most"/>, and at least <paramref name="size"/> rounded to 64 KB (the
    /// new ring starts empty at offset 0, aligned for any slice, so no padding). Pure; goldens.
    /// </summary>
    internal static ulong GrowthFor(ulong capacity, ulong size, ulong most)
    {
        most &= ~65535UL;
        if (size == 0 || size > most)
            return 0;
        var grown = Math.Max(Math.Min(capacity * 2, most), Round(size));
        return grown > capacity ? grown : 0;
    }

    // Doubles the ring (at least to `size`) within MostCapacity: GPU_UPLOAD while the budget takes it, else UPLOAD. False: no room to grow.
    private bool Grow(ulong size)
    {
        var capacity = GrowthFor(Capacity, size, MostCapacity);
        if (capacity == 0)
            return false;
        try
        {
            Replace(capacity);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }

        Growths++;
        return true;
    }

    // Makes a new empty buffer the ring's; the one it replaces is retired (kept mapped: slices handed out may still be written).
    private void Replace(ulong capacity)
    {
        var buffer = _gpu.CreateUploadBuffer(capacity, "HandPeg upload ring", out var gpuUpload);
        byte* cpu;
        ulong gpuBase;
        try
        {
            var resource = new D3D12ResourceRef(buffer);
            Com.Check(resource.Map(writeOnly: true, out var mapped), "Map (upload ring)");
            cpu = (byte*)mapped;
            gpuBase = resource.GpuAddress;
        }
        catch
        {
            _gpu.ReleaseUploadBuffer(ref buffer, capacity, gpuUpload);
            throw;
        }

        if (_buffer != 0)
            _retired.Add((_buffer, Capacity, IsGpuUpload, 0));
        _cpu = cpu;
        (_buffer, _gpuBase, Capacity, IsGpuUpload) = (buffer, gpuBase, capacity, gpuUpload);
        (_handed, _returned, _marked) = (0, 0, 0);
        _frames.Clear();
    }

    private void FreeRetired(int index)
    {
        var (buffer, bytes, gpuUpload, _) = _retired[index];
        _retired.RemoveAt(index);
        new D3D12ResourceRef(buffer).Unmap();
        _gpu.ReleaseUploadBuffer(ref buffer, bytes, gpuUpload);
    }

    private void WaitOldest()
    {
        var (fence, handed) = _frames.Dequeue();
        if (!_gpu.Graphics.Fence.Wait(fence, 5000))
            Dx12Queue.TimedOut(_gpu, "Waiting for upload ring space");
        _returned = handed;
    }

    public void Dispose()
    {
        if (_buffer != 0 && _cpu != null)
            new D3D12ResourceRef(_buffer).Unmap();
        _cpu = null;
        _gpu.ReleaseUploadBuffer(ref _buffer, Capacity, IsGpuUpload);
        for (var i = _retired.Count - 1; i >= 0; i--)
            FreeRetired(i);
    }
}
