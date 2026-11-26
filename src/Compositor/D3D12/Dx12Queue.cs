using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// A timeline fence (ID3D12Fence): a 64-bit value that only rises. Queues signal it on the GPU, other queues wait on it on the GPU
/// (<see cref="Dx12Queue.GpuWait"/>, no CPU block), and the CPU waits on it with an event. Shared fences (D3D12_FENCE_FLAG_SHARED, named)
/// carry the editor's output sync and the AI bridge's handshakes across processes (CompositorProtocol.OutputFence, AiInputFence, AiOutputFence).
/// </summary>
internal sealed unsafe class Dx12Fence : IDisposable
{
    private nint _fence;
    private readonly AutoResetEvent _event = new(false);
    private readonly Lock _waitGate = new();
    private long _next;

    private Dx12Fence(nint fence, ulong initial)
    {
        _fence = fence;
        _next = (long)initial;
    }

    public nint Pointer => _fence;

    public D3D12FenceRef Fence => new(_fence);

    /// <summary>The value signalled last from this process (by <see cref="NextValue"/> callers).</summary>
    public ulong LastSignaled => (ulong)Volatile.Read(ref _next);

    /// <summary>The value the GPU (or the other process) has reached; ulong.MaxValue after a device removal.</summary>
    public ulong Completed => Fence.CompletedValue;

    /// <summary>The next value to signal (increments; any thread).</summary>
    public ulong NextValue() => (ulong)Interlocked.Increment(ref _next);

    public static Dx12Fence Create(D3D12DeviceRef device, bool shared = false, ulong initial = 0)
    {
        Com.Check(device.CreateFence(initial, shared ? D3D12.FenceFlagShared : D3D12.FenceFlagNone, out var fence), "CreateFence");
        return new Dx12Fence(fence, initial);
    }

    /// <summary>Opens another process's shared fence by name (ID3D12Device::OpenSharedHandleByName); null when it is not there.</summary>
    public static Dx12Fence? Open(D3D12DeviceRef device, string name)
    {
        if (device.OpenSharedHandleByName(name, out var handle) < 0 || handle == 0)
            return null;
        try
        {
            if (device.OpenSharedHandle(handle, Iid.D3D12Fence, out var fence) < 0 || fence == 0)
                return null;
            var opened = new Dx12Fence(fence, 0);
            Volatile.Write(ref opened._next, (long)opened.Completed);
            return opened;
        }
        finally
        {
            HandPegApp.Native.Kernel32.CloseHandle(handle);
        }
    }

    /// <summary>Names this (shared) fence for other processes; the returned NT handle keeps the name alive until closed (Kernel32.CloseHandle).</summary>
    public nint Share(D3D12DeviceRef device, string name)
    {
        Com.Check(device.CreateSharedHandle(_fence, name, out var handle), "CreateSharedHandle (fence)");
        return handle;
    }

    /// <summary>Signals <paramref name="value"/> from the CPU.</summary>
    public void SignalFromCpu(ulong value) => Com.Check(Fence.Signal(value), "ID3D12Fence::Signal");

    /// <summary>Blocks until the fence reaches <paramref name="value"/>; false on timeout or device removal (the value then never comes).</summary>
    public bool Wait(ulong value, int timeoutMilliseconds = Timeout.Infinite)
    {
        var completed = Completed;
        if (completed >= value)
            return completed != ulong.MaxValue || value == ulong.MaxValue;
        lock (_waitGate)
        {
            if (Fence.SetEventOnCompletion(value, _event.SafeWaitHandle.DangerousGetHandle()) < 0)
                return false;
            var crumb = GpuNativeBreadcrumbs.EnterHot("Fence.Wait", (long)value);
            var reached = _event.WaitOne(timeoutMilliseconds);
            crumb.Leave(reached ? 0 : Com.WaitTimeout);
            return reached && Completed != ulong.MaxValue;
        }
    }

    public void Dispose()
    {
        Com.Release(ref _fence);
        _event.Dispose();
    }
}

/// <summary>
/// A command queue and its own fence. Priorities: the preview's Graphics and async Compute queues are D3D12_COMMAND_QUEUE_PRIORITY_HIGH
/// where the driver supports it; BackgroundCompute, Copy and VideoDecode are NORMAL, so background AI and pre-bake never delay a 500 Hz
/// preview frame.
/// </summary>
internal sealed unsafe class Dx12Queue : IDisposable
{
    private nint _queue;
    private readonly Lock _submitGate = new();

    private Dx12Queue(nint queue, Dx12Fence fence, uint type, bool high, string name)
    {
        _queue = queue;
        Fence = fence;
        Type = type;
        IsHighPriority = high;
        Name = name;
    }

    public nint Pointer => _queue;

    public D3D12QueueRef Queue => new(_queue);

    /// <summary>The queue's timeline: <see cref="Submit"/> and <see cref="Signal"/> raise it.</summary>
    public Dx12Fence Fence { get; }

    /// <summary>D3D12_COMMAND_LIST_TYPE.</summary>
    public uint Type { get; }

    public bool IsHighPriority { get; }

    public string Name { get; }

    public static Dx12Queue Create(Dx12Device gpu, uint type, bool high, string name)
    {
        var desc = new CommandQueueDesc { Type = type, Priority = high ? D3D12.QueuePriorityHigh : D3D12.QueuePriorityNormal };
        var hr = gpu.Device.CreateCommandQueue(desc, out var queue);
        if (hr < 0 && high)
        {
            desc.Priority = D3D12.QueuePriorityNormal;
            (hr, high) = (gpu.Device.CreateCommandQueue(desc, out queue), false);
        }

        Com.Check(hr, "CreateCommandQueue " + name);
        D3D12.Name(queue, "HandPeg " + name);
        try
        {
            return new Dx12Queue(queue, Dx12Fence.Create(gpu.Device), type, high, name);
        }
        catch
        {
            Com.Release(ref queue);
            throw;
        }
    }

    /// <summary>Executes closed command lists and signals the queue's fence after them; returns the value that marks them done.</summary>
    public ulong Submit(ReadOnlySpan<nint> lists)
    {
        var crumb = GpuNativeBreadcrumbs.EnterHot("ExecuteCommandLists", lists.Length);
        ulong value;
        lock (_submitGate)
        {
            fixed (nint* pointers = lists)
                Queue.ExecuteCommandLists((uint)lists.Length, pointers);
            value = SignalLocked();
        }

        crumb.Leave();
        return value;
    }

    /// <summary>Signals the queue's fence once everything submitted so far is done; returns the value.</summary>
    public ulong Signal()
    {
        lock (_submitGate)
            return SignalLocked();
    }

    private ulong SignalLocked()
    {
        var value = Fence.NextValue();
        Com.Check(Queue.Signal(Fence.Pointer, value), "ID3D12CommandQueue::Signal " + Name);
        return value;
    }

    /// <summary>
    /// After a wait for this queue's fence timed out: throws device lost (the device was removed, DRED captured) or, the device alive,
    /// a hung GPU, so the worker restarts rather than reuse memory the GPU may still read.
    /// </summary>
    internal static void TimedOut(Dx12Device gpu, string what)
    {
        gpu.CheckAlive();
        throw new GpuException(Com.DeviceHung, what + " (the GPU did not finish within 5 s)");
    }

    /// <summary>Later work on this queue waits (on the GPU) for <paramref name="other"/>'s fence to reach <paramref name="value"/>.</summary>
    public void GpuWait(Dx12Fence other, ulong value) => Com.Check(Queue.Wait(other.Pointer, value), "ID3D12CommandQueue::Wait " + Name);

    /// <summary>True once the work marked by <paramref name="value"/> has finished.</summary>
    public bool IsDone(ulong value) => Fence.Completed >= value;

    /// <summary>Blocks until everything submitted so far has finished; false on timeout or device removal.</summary>
    public bool WaitIdle(int timeoutMilliseconds = Timeout.Infinite) => _queue == 0 || Fence.Wait(Signal(), timeoutMilliseconds);

    public void Dispose()
    {
        Fence.Dispose();
        Com.Release(ref _queue);
    }
}
