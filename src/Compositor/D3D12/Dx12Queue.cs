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
    private long _next;

    // A11 (Pass 6.0A4): wait events, pooled across fences and rented per call, so concurrent waiters never queue behind one lock. They are
    // never disposed: a timed-out registration may still set its event later (a spurious wake the next renter's loop rereads past), and a
    // closed handle's value could be reused by an unrelated object the runtime would then signal.
    private static readonly System.Collections.Concurrent.ConcurrentBag<AutoResetEvent> WaitEvents = [];

    private Dx12Fence(nint fence, ulong initial)
    {
        _fence = fence;
        _next = (long)initial;
    }

    public nint Pointer => _fence;

    public D3D12FenceRef Fence => new(_fence);

    /// <summary>The value signalled last from this process (by <see cref="NextValue"/> callers).</summary>
    public ulong LastSignaled => (ulong)Volatile.Read(ref _next);

    // What ID3D12Fence::GetCompletedValue returns once the device is removed: not a completion.
    private const ulong RemovedValue = ulong.MaxValue;

    /// <summary>
    /// The device whose removal the fence's UINT64_MAX means (a queue's own fence; Dx12Queue sets it): the first fence to see it has DRED
    /// captured. Null for fences made or opened on their own.
    /// </summary>
    internal Dx12Device? Owner { get; set; }

    /// <summary>
    /// The value the GPU (or the other process) has reached. After a device removal GetCompletedValue reports UINT64_MAX, which this never
    /// passes on as completion: it throws device lost (DRED captured) instead, so no caller retires work or recycles memory as finished.
    /// </summary>
    public ulong Completed
    {
        get
        {
            var value = Fence.CompletedValue;
            return value != RemovedValue ? value : throw Removed();
        }
    }

    private GpuException Removed()
    {
        var reason = Owner?.CaptureRemoval() ?? 0;
        return new GpuException(reason < 0 ? reason : Com.DeviceRemoved, "The Direct3D 12 device (fence)");
    }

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
            var reached = opened.Fence.CompletedValue;
            Volatile.Write(ref opened._next, reached == RemovedValue ? 0 : (long)reached);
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

    /// <summary>
    /// Blocks until the fence reaches <paramref name="value"/>; false on timeout or device removal (the value then never comes; DRED is
    /// captured). Never throws. Each call rents its own pooled event (no lock shared by waiters); every wake rereads the fence and waits on
    /// against the one deadline: a pooled event can be set by an earlier wait's registration that timed out, which is no proof this value has come.
    /// </summary>
    public bool Wait(ulong value, int timeoutMilliseconds = Timeout.Infinite) => WaitRaw(_fence, value, timeoutMilliseconds, Owner);

    /// <summary>
    /// Waits on a raw ID3D12Fence pointer using the pooled never-disposed wait events (never closes a Win32 handle while dxgkrnl may still
    /// hold a pending SetEventOnCompletion callback). Returns true once <paramref name="value"/> is reached; false on timeout or removal.
    /// </summary>
    internal static bool WaitRaw(nint fencePointer, ulong value, int timeoutMilliseconds = Timeout.Infinite, Dx12Device? owner = null)
    {
        if (fencePointer == 0)
            return true;
        var fence = new D3D12FenceRef(fencePointer);
        var first = fence.CompletedValue;
        if (first != RemovedValue && first >= value)
            return true;
        var deadline = timeoutMilliseconds == Timeout.Infinite ? long.MaxValue : Environment.TickCount64 + Math.Max(timeoutMilliseconds, 0);
        var waitEvent = WaitEvents.TryTake(out var pooled) ? pooled : new AutoResetEvent(false);
        try
        {
            while (true)
            {
                var completed = fence.CompletedValue;
                if (completed == RemovedValue)
                {
                    owner?.CaptureRemoval();
                    return false;
                }

                if (completed >= value)
                    return true;
                var remaining = deadline == long.MaxValue ? Timeout.Infinite : (int)Math.Clamp(deadline - Environment.TickCount64, 0, int.MaxValue);
                if (remaining == 0 || fence.SetEventOnCompletion(value, waitEvent.SafeWaitHandle.DangerousGetHandle()) < 0)
                    return false;
                var crumb = GpuNativeBreadcrumbs.EnterHot("Fence.Wait", (long)value);
                var woke = waitEvent.WaitOne(remaining);
                crumb.Leave(woke ? 0 : Com.WaitTimeout);
            }
        }
        finally
        {
            waitEvent.Reset();
            WaitEvents.Add(waitEvent);
        }
    }

    public void Dispose() => Com.Release(ref _fence);
}

/// <summary>
/// A command queue and its own fence. Priorities: the preview's Graphics and async Compute queues are D3D12_COMMAND_QUEUE_PRIORITY_HIGH
/// where the driver supports it; BackgroundCompute, Copy and VideoDecode are NORMAL, so background AI and pre-bake never delay a 500 Hz
/// preview frame.
/// </summary>
internal sealed unsafe class Dx12Queue : IDisposable
{
    private nint _queue;
    private readonly Lock _submitGate;

    // Perf sweep (6.0): the failure texts of Signal and Wait, made once (every Submit and GPU-side wait concatenated them before).
    private readonly string _signalWhat, _waitWhat;
    private readonly Dx12Device _gpu;
    private int _maxInFlight;

    private Dx12Queue(Dx12Device gpu, nint queue, Dx12Fence fence, uint type, bool high, string name, Lock? submitGate)
    {
        _gpu = gpu;
        _queue = queue;
        _submitGate = submitGate ?? new Lock();
        fence.Owner = gpu;
        Fence = fence;
        Type = type;
        IsHighPriority = high;
        Name = name;
        (_signalWhat, _waitWhat) = ("ID3D12CommandQueue::Signal " + name, "ID3D12CommandQueue::Wait " + name);
    }

    public nint Pointer => _queue;

    public D3D12QueueRef Queue => new(_queue);

    /// <summary>The queue's timeline: <see cref="Submit"/> and <see cref="Signal"/> raise it.</summary>
    public Dx12Fence Fence { get; }

    /// <summary>D3D12_COMMAND_LIST_TYPE.</summary>
    public uint Type { get; }

    public bool IsHighPriority { get; }

    public string Name { get; }

    public static Dx12Queue Create(Dx12Device gpu, uint type, bool high, string name, Lock? submitGate = null)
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
            return new Dx12Queue(gpu, queue, Dx12Fence.Create(gpu.Device), type, high, name, submitGate);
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

    /// <summary>VideoDecode queues on AMD or stepped-down adapters (VideoDecodePolicy): submissions unfinished at once at most; 0 is unbounded.</summary>
    public int MaxInFlight
    {
        get => Volatile.Read(ref _maxInFlight);
        internal set => Volatile.Write(ref _maxInFlight, value);
    }

    /// <summary>
    /// A native decode's submission (D3D12VideoDecoder), all under the submit lock so decoders sharing the queue never interleave: with
    /// <see cref="MaxInFlight"/> set, waits on the CPU (bounded: a hung decode engine throws device hung, no more work piles onto it) until
    /// fewer than that many earlier submissions are unfinished; on unified VCN adapters also serializes after any pending VideoEncode
    /// (HardwareMotion) submission on the GPU; then the GPU wait for <paramref name="after"/> (a picture copy out of the DPB),
    /// ExecuteCommandLists and Signal. Returns the value that marks the decode done.
    /// </summary>
    public ulong SubmitDecode(nint list, Dx12Fence? after, ulong afterValue)
    {
        var crumb = GpuNativeBreadcrumbs.EnterHot("ExecuteCommandLists", 1);
        ulong value;
        lock (_submitGate)
        {
            var mustReach = InFlightRoom(Fence.LastSignaled, MaxInFlight);
            if (mustReach != 0 && Fence.Completed < mustReach && !Fence.Wait(mustReach, 5000))
                TimedOut(_gpu, "Waiting for room on " + Name);
            if (VideoDecodePolicy.EffectiveSerializeVideoEncode(_gpu.VendorId, _gpu.DeviceId, _gpu.AdapterLuid)
                && _gpu.VideoEncodeSignaled is var encoded and not 0 && !_gpu.VideoEncodeReached(encoded))
                GpuWait(_gpu.VideoEncode!.Fence, encoded);
            if (after is not null && afterValue != 0)
                GpuWait(after, afterValue);
            Queue.ExecuteCommandLists(1, &list);
            value = SignalLocked();
        }

        crumb.Leave();
        return value;
    }

    /// <summary>
    /// A video encode / motion-estimation submission (HardwareMotion), under the submit lock (shared with VideoDecode on unified VCN
    /// adapters): when <see cref="VideoDecodePolicy.EffectiveSerializeVideoEncode"/> is set, caps in-flight motion submissions to 1 and waits
    /// on the GPU for any pending VideoDecode submission so VCN never runs DecodeFrame1 and EstimateMotion concurrently; then waits on the GPU
    /// for <paramref name="after"/> (graphics lists reading the input pictures), executes and signals.
    /// </summary>
    public ulong SubmitVideoEncode(nint list, Dx12Fence? after, ulong afterValue)
    {
        var crumb = GpuNativeBreadcrumbs.EnterHot("ExecuteCommandLists", 1);
        ulong value;
        lock (_submitGate)
        {
            if (VideoDecodePolicy.EffectiveSerializeVideoEncode(_gpu.VendorId, _gpu.DeviceId, _gpu.AdapterLuid))
            {
                var mustReach = InFlightRoom(Fence.LastSignaled, 1);
                if (mustReach != 0 && Fence.Completed < mustReach && !Fence.Wait(mustReach, 5000))
                    TimedOut(_gpu, "Waiting for room on " + Name);
                if (_gpu.VideoDecodeSignaled is var decoded and not 0 && !_gpu.VideoDecodeReached(decoded))
                    GpuWait(_gpu.VideoDecode!.Fence, decoded);
            }

            if (after is not null && afterValue != 0)
                GpuWait(after, afterValue);
            Queue.ExecuteCommandLists(1, &list);
            value = SignalLocked();
        }

        crumb.Leave();
        return value;
    }

    /// <summary>The fence value a capped queue must reach before one more submission (0: room already, or no cap).</summary>
    internal static ulong InFlightRoom(ulong lastSignaled, int maxInFlight) =>
        maxInFlight > 0 && lastSignaled >= (ulong)maxInFlight ? lastSignaled - (ulong)maxInFlight + 1 : 0;

    /// <summary>Signals the queue's fence once everything submitted so far is done; returns the value.</summary>
    public ulong Signal()
    {
        lock (_submitGate)
            return SignalLocked();
    }

    private ulong SignalLocked()
    {
        var value = Fence.NextValue();
        Check(Queue.Signal(Fence.Pointer, value), _signalWhat);
        return value;
    }

    // Com.Check, with DRED read first when the failure is a device removal (before the exception unwinds into a teardown that releases it).
    private void Check(int hresult, string what)
    {
        if (hresult >= 0)
            return;
        if (Com.IsDeviceLost(hresult))
            _gpu.CaptureRemoval();
        Com.Check(hresult, what);
    }

    /// <summary>
    /// After a wait for this queue's fence timed out: latches the sticky single-queue step-down, throws device lost (the device was removed,
    /// DRED captured) or, the device alive, a hung GPU, so the worker restarts rather than reuse memory the GPU may still read.
    /// </summary>
    internal static void TimedOut(Dx12Device gpu, string what)
    {
        gpu.StepDownDecodeLanes(what);
        gpu.CheckAlive();
        throw new GpuException(Com.DeviceHung, what + " (the GPU did not finish within 5 s)");
    }

    /// <summary>Later work on this queue waits (on the GPU) for <paramref name="other"/>'s fence to reach <paramref name="value"/>.</summary>
    public void GpuWait(Dx12Fence other, ulong value) => Check(Queue.Wait(other.Pointer, value), _waitWhat);

    /// <summary>Later work on this queue waits (on the GPU) for a raw ID3D12Fence pointer (lock-ordered with submissions, DRED-checked).</summary>
    public void GpuWait(nint fence, ulong value, string? what = null)
    {
        lock (_submitGate)
            Check(Queue.Wait(fence, value), what ?? _waitWhat);
    }

    /// <summary>
    /// True once the work marked by <paramref name="value"/> has finished; throws device lost (DRED captured) once the device is removed,
    /// whose work is never finished (<see cref="Dx12Fence.Completed"/>).
    /// </summary>
    public bool IsDone(ulong value) => Fence.Completed >= value;

    /// <summary>
    /// Blocks until everything submitted so far has finished; false on timeout or device removal. Never throws: a removed device fails the
    /// signal itself (DRED is captured first), which teardowns (Dispose, Quiesce) must read as "not idle", not as an exception that skips
    /// their keep-or-free decision (Pass 6.0A3 L2).
    /// </summary>
    public bool WaitIdle(int timeoutMilliseconds = Timeout.Infinite)
    {
        if (_queue == 0)
            return true;
        ulong value;
        try
        {
            value = Signal();
        }
        catch (GpuException)
        {
            return false;
        }

        return Fence.Wait(value, timeoutMilliseconds);
    }

    public void Dispose()
    {
        Fence.Dispose();
        Com.Release(ref _queue);
    }
}
