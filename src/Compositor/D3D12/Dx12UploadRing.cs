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
/// One persistently mapped buffer the CPU fills each frame: pass constants, LUTs, curves, caption atlases and masks. With Resizable BAR the
/// buffer is in D3D12_HEAP_TYPE_GPU_UPLOAD memory, VRAM the CPU writes directly (no copy, no bounce through system memory); otherwise an
/// UPLOAD heap buffer the GPU reads over the bus (or copies from). A ring: each frame's end is recorded with its graphics-queue fence, and its
/// bytes are written again once that fence has passed. One writing thread (the worker's render thread).
/// </summary>
internal sealed unsafe class Dx12UploadRing : IDisposable
{
    private readonly Dx12Device _gpu;
    private nint _buffer;
    private byte* _cpu;
    private ulong _gpuBase;
    private ulong _handed, _returned, _marked;
    private int _owner;
    private readonly Queue<(ulong Fence, ulong Handed)> _frames = new();

    private Dx12UploadRing(Dx12Device gpu, ulong capacity, bool gpuUpload)
    {
        _gpu = gpu;
        Capacity = capacity;
        IsGpuUpload = gpuUpload;
    }

    public ulong Capacity { get; }

    /// <summary>True when the ring lives in GPU_UPLOAD (ReBAR) memory.</summary>
    public bool IsGpuUpload { get; }

    public nint Resource => _buffer;

    public static Dx12UploadRing Create(Dx12Device gpu, ulong capacity)
    {
        capacity = (capacity + 65535) & ~65535UL;
        var desc = D3D12.Buffer(capacity);
        nint buffer = 0;
        var gpuUpload = gpu.Capabilities.GpuUploadHeap
                        && gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeGpuUpload), D3D12.HeapFlagNone, desc, D3D12.StateCommon, null, out buffer) >= 0;
        if (!gpuUpload)
            Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeUpload), D3D12.HeapFlagNone, desc, D3D12.StateGenericRead, null, out buffer), "CreateCommittedResource (upload ring)");
        var ring = new Dx12UploadRing(gpu, capacity, gpuUpload) { _buffer = buffer };
        try
        {
            D3D12.Name(buffer, gpuUpload ? "HandPeg upload ring (GPU_UPLOAD)" : "HandPeg upload ring (UPLOAD)");
            var resource = new D3D12ResourceRef(buffer);
            Com.Check(resource.Map(writeOnly: true, out var mapped), "Map (upload ring)");
            ring._cpu = (byte*)mapped;
            ring._gpuBase = resource.GpuAddress;
            return ring;
        }
        catch
        {
            ring.Dispose();
            throw;
        }
    }

    /// <summary>
    /// <paramref name="size"/> bytes aligned to <paramref name="alignment"/> (256 for constant buffers, 512 for texture uploads). Waits for the
    /// oldest frame in flight when the ring is full; throws when one allocation is larger than the ring.
    /// </summary>
    public Dx12UploadSlice Allocate(ulong size, ulong alignment = D3D12.ConstantBufferAlignment)
    {
        if (size == 0 || size > Capacity)
            throw new ArgumentOutOfRangeException(nameof(size), size, "An upload must fit the upload ring.");
        alignment = Math.Max(alignment, 16);
        _owner = Environment.CurrentManagedThreadId;
        var reclaimed = false;
        while (true)
        {
            // Empty (nothing in flight, everything returned): restart at the ring's start, so a capacity-sized slice never falsely throws.
            if (_frames.Count == 0 && _handed == _returned)
                _handed = _returned = _marked = 0;
            var at = _handed % Capacity;
            var aligned = (at + alignment - 1) & ~(alignment - 1);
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

            if (_frames.Count == 0)
                throw new InvalidOperationException("One frame uploads more than the upload ring holds.");
            WaitOldest();
        }
    }

    /// <summary>Copies <paramref name="data"/> into a new slice.</summary>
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
        var slice = Allocate(((ulong)sizeof(T) + 255) & ~255UL);
        *(T*)slice.Cpu = value;
        return slice;
    }

    /// <summary>Marks everything handed out so far as the frame <paramref name="fenceValue"/> (graphics queue) completes.</summary>
    public void EndFrame(ulong fenceValue) => MarkSubmitted(fenceValue);

    /// <summary>
    /// A11 (Pass 6.0A4): marks what was handed out since the last mark as reusable once <paramref name="fenceValue"/> (graphics queue) passes,
    /// for any submit of the ring's thread (GpuFrame.Submit), not only a frame's last, so warm-ups and readbacks between frames never grow it
    /// to a full-ring wait. Another thread, nothing new handed out, or 0: nothing marked.
    /// </summary>
    public void MarkSubmitted(ulong fenceValue)
    {
        if ((_owner != 0 && _owner != Environment.CurrentManagedThreadId) || fenceValue == 0 || _handed == _marked)
            return;
        _frames.Enqueue((fenceValue, _handed));
        _marked = _handed;
    }

    /// <summary>Returns the space of every marked frame the GPU has passed (B8: the drawing thread, once per frame, GpuFrame.Submit).</summary>
    public void Reclaim()
    {
        var done = _gpu.Graphics.Fence.Completed;
        while (_frames.Count > 0 && _frames.Peek().Fence <= done)
            _returned = _frames.Dequeue().Handed;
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
        Com.Release(ref _buffer);
    }
}
