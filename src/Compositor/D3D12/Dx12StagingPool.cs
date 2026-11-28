using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// Pass 6.0B3: pooled, persistently mapped staging buffers for copy-queue uploads (streamed GPU packs and the like): GPU_UPLOAD (Resizable BAR
/// / Smart Access Memory VRAM, within <see cref="Dx12Device.GpuUploadBudget"/>) where the device has it, else UPLOAD, silently. A lease comes
/// back with the fence of the copy that reads it and is handed out again once that fence passes; passed idle leases beyond
/// <see cref="MostIdleBytes"/> (GPU_UPLOAD ones beyond half the budget) are freed. Thread-safe. The CPU fills a lease once, sequentially, from
/// cached scratch (write-combined memory: never read it back, never poke it piecemeal).
/// </summary>
internal sealed unsafe class Dx12StagingPool(Dx12Device gpu) : IDisposable
{
    /// <summary>The smallest lease (smaller asks share its size class); larger ones round up to 64 KB.</summary>
    public const ulong LeastBytes = 64UL << 10;

    /// <summary>Idle bytes kept for reuse at most (UPLOAD and GPU_UPLOAD together).</summary>
    public const ulong MostIdleBytes = 96UL << 20;

    /// <summary>A mapped staging buffer on loan (<see cref="Rent"/> to <see cref="Return"/>).</summary>
    internal sealed class Lease
    {
        public nint Buffer;
        public byte* Cpu;
        public ulong Bytes;
        public bool GpuUpload;
        internal Dx12Fence? Fence;
        internal ulong Value;

        /// <summary>The initial state of the buffer: COMMON for GPU_UPLOAD (copy queues promote it), GENERIC_READ for UPLOAD.</summary>
        public uint State => GpuUpload ? D3D12.StateCommon : D3D12.StateGenericRead;

        /// <summary>Whether the GPU is done with it: no copy recorded, or the copy's fence passed.</summary>
        internal bool Passed => Fence is null || Value == 0 || Fence.Completed >= Value;
    }

    private readonly Lock _gate = new();
    private readonly List<Lease> _idle = [];
    private ulong _idleBytes, _idleGpuUpload;
    private bool _disposed;

    /// <summary>The size class of an ask: at least <see cref="LeastBytes"/>, rounded up to 64 KB. Pure; goldens.</summary>
    public static ulong SizeOf(ulong bytes) => bytes <= LeastBytes ? LeastBytes : (bytes + 65535) & ~65535UL;

    /// <summary>A mapped buffer of at least <paramref name="bytes"/>: a passed idle one of up to twice the size, else a new one.</summary>
    public Lease Rent(ulong bytes, string name)
    {
        var size = SizeOf(bytes);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var best = -1;
            for (var i = 0; i < _idle.Count; i++)
            {
                var idle = _idle[i];
                if (idle.Bytes >= size && idle.Bytes <= 2 * size && idle.Passed && (best < 0 || idle.Bytes < _idle[best].Bytes))
                    best = i;
            }

            if (best >= 0)
            {
                var lease = _idle[best];
                _idle.RemoveAt(best);
                Forget(lease);
                (lease.Fence, lease.Value) = (null, 0);
                return lease;
            }
        }

        var buffer = gpu.CreateUploadBuffer(size, name, out var gpuUpload);
        try
        {
            Com.Check(new D3D12ResourceRef(buffer).Map(writeOnly: true, out var mapped), "ID3D12Resource::Map (" + name + ")");
            return new Lease { Buffer = buffer, Cpu = (byte*)mapped, Bytes = size, GpuUpload = gpuUpload };
        }
        catch
        {
            gpu.ReleaseUploadBuffer(ref buffer, size, gpuUpload);
            throw;
        }
    }

    /// <summary>Gives a lease back, reusable once <paramref name="fence"/> reaches <paramref name="value"/> (null or 0: no copy read it).</summary>
    public void Return(Lease? lease, Dx12Fence? fence, ulong value)
    {
        if (lease is null || lease.Buffer == 0)
            return;
        (lease.Fence, lease.Value) = (fence, value);
        lock (_gate)
        {
            if (!_disposed)
            {
                _idle.Add(lease);
                _idleBytes += lease.Bytes;
                if (lease.GpuUpload)
                    _idleGpuUpload += lease.Bytes;
                Trim();
                return;
            }
        }

        // The pool is gone (device teardown, its queues idle): freed now.
        Free(lease);
    }

    /// <summary>Idle bytes held (UPLOAD and GPU_UPLOAD), for diagnostics and goldens.</summary>
    public ulong IdleBytes
    {
        get
        {
            lock (_gate)
                return _idleBytes;
        }
    }

    // Oldest first: passed idle leases go while the pool holds too much (GPU_UPLOAD ones also while past half the device's budget).
    private void Trim()
    {
        for (var i = 0; i < _idle.Count && (_idleBytes > MostIdleBytes || _idleGpuUpload > (ulong)Math.Max(gpu.GpuUploadBudget / 2, 0));)
        {
            var lease = _idle[i];
            var over = _idleBytes > MostIdleBytes || lease.GpuUpload;
            if (!over || !lease.Passed)
            {
                i++;
                continue;
            }

            _idle.RemoveAt(i);
            Forget(lease);
            Free(lease);
        }
    }

    private void Forget(Lease lease)
    {
        _idleBytes -= lease.Bytes;
        if (lease.GpuUpload)
            _idleGpuUpload -= lease.Bytes;
    }

    private void Free(Lease lease)
    {
        if (lease.Buffer != 0 && lease.Cpu != null)
            new D3D12ResourceRef(lease.Buffer).Unmap();
        lease.Cpu = null;
        gpu.ReleaseUploadBuffer(ref lease.Buffer, lease.Bytes, lease.GpuUpload);
    }

    /// <summary>Frees every idle lease (device teardown: its queues are idle); leases still out are freed as they come back.</summary>
    public void Dispose()
    {
        List<Lease> idle;
        lock (_gate)
        {
            _disposed = true;
            idle = [.. _idle];
            _idle.Clear();
            (_idleBytes, _idleGpuUpload) = (0, 0);
        }

        foreach (var lease in idle)
            Free(lease);
    }
}
