using System.Diagnostics;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

/// <summary>
/// Background MTA disposal queue for retired <see cref="MfVideoDecoder"/> instances so <c>MF.Dispose</c> (19-23 ms per file,
/// 40+ ms back-to-back on Multi-GPU switches or source retirement) never stalls the Compositor thread or decode lanes.
/// <para>The worker thread starts lazily on the first <see cref="Enqueue"/> (zero startup cost, Law 1), initializes COM as MTA
/// matching decode lanes, drains items in FIFO order with fault isolation, and shuts down deterministically via
/// <see cref="DrainAndDispose"/> using <see cref="ThreadStop.Join"/> before DX12 device teardown.</para>
/// </summary>
internal sealed class DecoderDisposalQueue<T> : IDisposable where T : class
{
    private readonly Action<T> _dispose;
    private readonly bool _initCom;
    private readonly Lock _gate = new();
    private readonly Queue<T> _pending = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _idle = new(true);
    private Thread? _worker;
    private bool _stopping;
    private bool _drained;
    private int _inFlight;
    private long _disposedCount;
    private int _lastDisposerThreadId;

    public DecoderDisposalQueue(Action<T> dispose, bool initCom = true)
    {
        _dispose = dispose ?? throw new ArgumentNullException(nameof(dispose));
        _initCom = initCom;
    }

    /// <summary>Items currently queued or actively being disposed.</summary>
    public int PendingCount
    {
        get
        {
            lock (_gate)
                return _pending.Count + Volatile.Read(ref _inFlight);
        }
    }

    /// <summary>Total items disposed so far (lock-free).</summary>
    public long DisposedCount => Interlocked.Read(ref _disposedCount);

    /// <summary>Managed thread id that last ran a disposal (0 before the first).</summary>
    public int LastDisposerThreadId => Volatile.Read(ref _lastDisposerThreadId);

    /// <summary>True once the lazy background worker thread has been started.</summary>
    public bool WorkerStarted
    {
        get
        {
            lock (_gate)
                return _worker is not null;
        }
    }

    /// <summary>Enqueues one item for background disposal (non-blocking, O(1)). Disposes inline only if already shut down.</summary>
    public void Enqueue(T item)
    {
        var disposeInline = false;
        lock (_gate)
        {
            if (_stopping || _drained)
            {
                disposeInline = true;
            }
            else
            {
                _pending.Enqueue(item);
                _idle.Reset();
                EnsureWorkerLocked();
            }
        }

        if (disposeInline)
            DisposeOne(item);
        else
            SignalWake();
    }

    /// <summary>Enqueues a batch of items for background disposal (non-blocking). Disposes inline only if already shut down.</summary>
    public void EnqueueRange(ReadOnlySpan<T> items)
    {
        if (items.Length == 0)
            return;
        var disposeInline = false;
        lock (_gate)
        {
            if (_stopping || _drained)
            {
                disposeInline = true;
            }
            else
            {
                for (var i = 0; i < items.Length; i++)
                    _pending.Enqueue(items[i]);
                _idle.Reset();
                EnsureWorkerLocked();
            }
        }

        if (disposeInline)
        {
            for (var i = 0; i < items.Length; i++)
                DisposeOne(items[i]);
        }
        else
        {
            SignalWake();
        }
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> until all queued and in-flight disposals complete (used only on quiet idle memory trims,
    /// never on active frames or source switches).
    /// </summary>
    public bool WaitIdle(int timeoutMs)
    {
        if (PendingCount == 0)
            return true;
        try
        {
            return _idle.Wait(Math.Max(timeoutMs, 0));
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>
    /// Deterministically drains all pending items and stops the background worker within <paramref name="timeoutMs"/>.
    /// Returns true when cleanly stopped (all wait handles released); false when the worker hung in a driver (handles kept so it never
    /// faults on exit).
    /// </summary>
    public bool DrainAndDispose(int timeoutMs = 3000)
    {
        Thread? worker;
        List<T>? inline = null;
        lock (_gate)
        {
            if (_drained)
                return true;
            _stopping = true;
            worker = _worker;
            if (worker is null && _pending.Count > 0)
            {
                inline = [.. _pending];
                _pending.Clear();
            }
        }

        if (inline is not null)
        {
            for (var i = 0; i < inline.Count; i++)
                DisposeOne(inline[i]);
            _idle.Set();
        }

        var stopped = true;
        if (worker is not null)
        {
            SignalWake();
            stopped = ThreadStop.Join(worker, timeoutMs, "Decoder disposal");
        }

        lock (_gate)
            _drained = true;

        if (!stopped)
            return false;

        _wake.Dispose();
        _idle.Dispose();
        return true;
    }

    public void Dispose() => _ = DrainAndDispose(3000);

    private void EnsureWorkerLocked()
    {
        if (_worker is not null || _stopping)
            return;
        var thread = new Thread(Run) { Name = "Decoder disposal", IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA);
        _worker = thread;
        thread.Start();
    }

    private void SignalWake()
    {
        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently during shutdown.
        }
    }

    private void Run()
    {
        if (_initCom)
            _ = Com.CoInitializeEx(0, Com.CoInitMultithreaded);

        while (true)
        {
            T? item = null;
            var exit = false;
            lock (_gate)
            {
                if (_pending.Count > 0)
                {
                    item = _pending.Dequeue();
                    Volatile.Write(ref _inFlight, 1);
                }
                else
                {
                    _idle.Set();
                    if (_stopping)
                        exit = true;
                }
            }

            if (exit)
                return;

            if (item is not null)
            {
                try
                {
                    DisposeOne(item);
                }
                finally
                {
                    lock (_gate)
                    {
                        Volatile.Write(ref _inFlight, 0);
                        if (_pending.Count == 0)
                            _idle.Set();
                    }
                }

                continue;
            }

            try
            {
                _wake.WaitOne(250);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }

    private void DisposeOne(T item)
    {
        Volatile.Write(ref _lastDisposerThreadId, Environment.CurrentManagedThreadId);
        try
        {
            _dispose(item);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write("Background decoder disposal failed", ex);
        }
        finally
        {
            Interlocked.Increment(ref _disposedCount);
        }
    }
}
