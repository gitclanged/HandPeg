using System.Diagnostics;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Cache;

/// <summary>Why the foreground editor or compositor is busy and background render-cache baking must yield immediately.</summary>
public enum RenderCacheBusyReason
{
    Playback = 0,
    Scrub = 1,
    Edit = 2,
    Export = 3,
    External = 4,
}

/// <summary>
/// Activity gate for <see cref="SmartRenderCacheBaker"/>. Any active playback, scrub, edit, or export token signals
/// busy and immediately cancels the current idle <see cref="CancellationToken"/> so the low-priority baker yields
/// without contending for GPU, CPU, or NVMe bandwidth.
/// </summary>
public sealed class RenderCacheActivityGate : IDisposable
{
    private sealed class BusyLease(RenderCacheActivityGate owner, RenderCacheBusyReason reason) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.LeaveBusy(reason);
        }
    }

    private readonly Lock _gate = new();
    private readonly bool _respectWorkScheduler;
    private readonly int[] _reasonCounts = new int[5];
    private int _activeCount;
    private long _idleSinceTicks = Stopwatch.GetTimestamp();
    private long _yieldCount;
    private CancellationTokenSource _idleCts = new();
    private bool _disposed;

    public RenderCacheActivityGate(bool respectWorkScheduler = true)
    {
        _respectWorkScheduler = respectWorkScheduler;
        if (_respectWorkScheduler)
        {
            WorkScheduler.PauseChanged += OnWorkSchedulerPauseChanged;
            if (WorkScheduler.DecodeEnginePaused)
                _idleCts.Cancel();
        }
    }

    /// <summary>Raised on any thread whenever the gate transitions between busy and idle.</summary>
    public event Action? StateChanged;

    /// <summary>True while any explicit busy token is held or (when enabled) <see cref="WorkScheduler.DecodeEnginePaused"/> is active.</summary>
    public bool IsBusy
    {
        get
        {
            if (_respectWorkScheduler && WorkScheduler.DecodeEnginePaused)
                return true;
            return Volatile.Read(ref _activeCount) > 0;
        }
    }

    /// <summary>Number of active busy tokens currently held across all reasons.</summary>
    public int ActiveTokens => Volatile.Read(ref _activeCount);

    /// <summary>Number of times a busy transition cancelled an active idle window.</summary>
    public long YieldCount => Interlocked.Read(ref _yieldCount);

    /// <summary>Timestamp (<see cref="Stopwatch.GetTimestamp"/>) when the gate last became idle.</summary>
    public long IdleSinceTimestamp => Volatile.Read(ref _idleSinceTicks);

    /// <summary>Active token count for a specific <paramref name="reason"/>.</summary>
    public int CountFor(RenderCacheBusyReason reason)
    {
        lock (_gate)
            return (uint)reason < (uint)_reasonCounts.Length ? _reasonCounts[(int)reason] : 0;
    }

    /// <summary>
    /// Enters a busy window (playback, scrub, edit, export). Immediately cancels any running bake job's idle token.
    /// Dispose the returned token when the foreground activity ends.
    /// </summary>
    public IDisposable EnterBusy(RenderCacheBusyReason reason)
    {
        CancellationTokenSource? toCancel = null;
        var transitioned = false;
        lock (_gate)
        {
            if (_disposed)
                return new BusyLease(this, reason);

            if ((uint)reason < (uint)_reasonCounts.Length)
                _reasonCounts[(int)reason]++;
            var next = ++_activeCount;
            if (!_idleCts.IsCancellationRequested)
            {
                toCancel = _idleCts;
                transitioned = next == 1;
            }
        }

        if (toCancel is not null)
        {
            Interlocked.Increment(ref _yieldCount);
            CancelSafe(toCancel);
        }

        if (transitioned || toCancel is not null)
            RaiseStateChanged();

        return new BusyLease(this, reason);
    }

    /// <summary>
    /// Pulses transient activity (e.g. a single edit transaction) to cancel any in-flight bake and reset the idle
    /// settle clock immediately without holding a persistent lease.
    /// </summary>
    public void PulseActivity(RenderCacheBusyReason reason = RenderCacheBusyReason.Edit)
    {
        using var _ = EnterBusy(reason);
    }

    /// <summary>
    /// Captures a <see cref="CancellationToken"/> that is already cancelled if <see cref="IsBusy"/>, or cancels
    /// immediately the moment any caller signals busy.
    /// </summary>
    public CancellationToken CaptureIdleToken()
    {
        lock (_gate)
        {
            if (_disposed)
                return new CancellationToken(canceled: true);
            if (IsBusyLocked())
                return new CancellationToken(canceled: true);
            if (_idleCts.IsCancellationRequested)
                _idleCts = new CancellationTokenSource();
            return _idleCts.Token;
        }
    }

    /// <summary>Milliseconds remaining until <paramref name="settleMs"/> of uninterrupted idle have elapsed (0 when ready; -1 when busy).</summary>
    public int RemainingSettleMs(int settleMs)
    {
        if (IsBusy)
            return -1;
        if (settleMs <= 0)
            return 0;

        var elapsed = Stopwatch.GetElapsedTime(IdleSinceTimestamp).TotalMilliseconds;
        var remaining = settleMs - elapsed;
        return remaining <= 0 ? 0 : (int)Math.Ceiling(remaining);
    }

    private void LeaveBusy(RenderCacheBusyReason reason)
    {
        var becameIdle = false;
        lock (_gate)
        {
            if ((uint)reason < (uint)_reasonCounts.Length && _reasonCounts[(int)reason] > 0)
                _reasonCounts[(int)reason]--;
            if (_activeCount > 0)
                _activeCount--;

            if (!IsBusyLocked())
            {
                Volatile.Write(ref _idleSinceTicks, Stopwatch.GetTimestamp());
                if (!_disposed && _idleCts.IsCancellationRequested)
                {
                    _idleCts.Dispose();
                    _idleCts = new CancellationTokenSource();
                }

                becameIdle = true;
            }
        }

        if (becameIdle)
            RaiseStateChanged();
    }

    private void OnWorkSchedulerPauseChanged()
    {
        CancellationTokenSource? toCancel = null;
        var notify = false;
        lock (_gate)
        {
            if (_disposed)
                return;

            if (WorkScheduler.DecodeEnginePaused)
            {
                if (!_idleCts.IsCancellationRequested)
                    toCancel = _idleCts;
                notify = true;
            }
            else if (_activeCount == 0)
            {
                Volatile.Write(ref _idleSinceTicks, Stopwatch.GetTimestamp());
                if (_idleCts.IsCancellationRequested)
                {
                    _idleCts.Dispose();
                    _idleCts = new CancellationTokenSource();
                }

                notify = true;
            }
        }

        if (toCancel is not null)
        {
            Interlocked.Increment(ref _yieldCount);
            CancelSafe(toCancel);
        }

        if (notify)
            RaiseStateChanged();
    }

    private bool IsBusyLocked() => _activeCount > 0 || (_respectWorkScheduler && WorkScheduler.DecodeEnginePaused);

    private static void CancelSafe(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void RaiseStateChanged()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write("RenderCacheActivityGate listener failed", ex);
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            cts = _idleCts;
        }

        if (_respectWorkScheduler)
            WorkScheduler.PauseChanged -= OnWorkSchedulerPauseChanged;

        CancelSafe(cts);
        cts.Dispose();
    }
}

/// <summary>One frame baking job submitted to <see cref="SmartRenderCacheBaker"/>.</summary>
public readonly record struct RenderCacheBakeJob(
    long SequenceId,
    long FrameIndex,
    long ContentHash,
    int Width,
    int Height,
    RenderCacheTileFormat Format,
    long SequenceGeneration = 0);

/// <summary>Raw tight-packed pixel output produced by the frame renderer callback for a <see cref="RenderCacheBakeJob"/>.</summary>
public readonly record struct RenderCacheFrameData(byte[] TightPixels, int Length)
{
    public RenderCacheFrameData(byte[] tightPixels)
        : this(tightPixels, tightPixels.Length)
    {
    }

    public ReadOnlySpan<byte> Span => TightPixels.AsSpan(0, Length);
}

/// <summary>
/// Strictly low-priority (<see cref="ThreadPriority.Lowest"/>), idle-gated background baker for
/// <see cref="SmartRenderCache"/>.
/// <list type="bullet">
/// <item>Yields immediately when <see cref="RenderCacheActivityGate"/> reports playback, scrubbing, editing, or export
/// busy, cancelling the active frame provider and re-queuing the frame as <see cref="RenderCacheState.Pending"/>.</item>
/// <item>Waits for <see cref="RenderCacheSettings.IdleSettleMs"/> of uninterrupted idle before resuming.</item>
/// <item>Orders work outward from the playhead, skips already-cached hashes, and drops superseded sequence generations
/// immediately upon content-hash invalidation.</item>
/// <item>Starts lazily on first enqueue (never before Frame 1 — Law 1) and stops cleanly via <see cref="ThreadStop.Join"/>.</item>
/// </list>
/// </summary>
public sealed class SmartRenderCacheBaker : IDisposable
{
    /// <summary>Callback producing tight-packed pixels for a bake job; return null to skip without error.</summary>
    public delegate RenderCacheFrameData? FrameProvider(RenderCacheBakeJob job, CancellationToken cancellationToken);

    private readonly SmartRenderCache _cache;
    private readonly RenderCacheActivityGate _activity;
    private readonly FrameProvider _provider;
    private readonly Lock _gate = new();
    private readonly List<RenderCacheBakeJob> _queue = [];
    private readonly Dictionary<(long SequenceId, long FrameIndex), long> _queuedHashes = [];
    private readonly Dictionary<long, long> _generations = [];
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly ManualResetEventSlim _idleSignal = new(true);
    private readonly CancellationTokenSource _stop = new();

    private Thread? _thread;
    private CancellationTokenSource? _activeJobCts;
    private long _activeSequenceId;
    private long _priorityFrame;
    private bool _runningJob;
    private bool _disposed;

    private long _completed;
    private long _yielded;
    private long _skippedCached;
    private long _droppedStale;
    private long _failed;

    public SmartRenderCacheBaker(SmartRenderCache cache, RenderCacheActivityGate activity, FrameProvider provider)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _activity.StateChanged += OnActivityChanged;
    }

    public SmartRenderCache Cache => _cache;

    public RenderCacheActivityGate Activity => _activity;

    public int PendingCount
    {
        get { lock (_gate) return _queue.Count; }
    }

    public long JobsCompleted => Interlocked.Read(ref _completed);

    public long JobsYielded => Interlocked.Read(ref _yielded);

    public long JobsSkippedCached => Interlocked.Read(ref _skippedCached);

    public long JobsDroppedStale => Interlocked.Read(ref _droppedStale);

    public long JobsFailed => Interlocked.Read(ref _failed);

    /// <summary>Returns the current invalidation generation of <paramref name="sequenceId"/>.</summary>
    public long GenerationOf(long sequenceId)
    {
        lock (_gate)
            return _generations.GetValueOrDefault(sequenceId, 0);
    }

    /// <summary>
    /// Enqueues a batch of frames for low-priority idle baking, prioritized outward from <paramref name="priorityFrame"/>.
    /// Already-cached hashes are skipped immediately.
    /// </summary>
    public int EnqueueRange(long sequenceId, ReadOnlySpan<RenderCacheBakeJob> jobs, long priorityFrame = 0)
    {
        if (jobs.IsEmpty || !_cache.Settings.Enabled)
            return 0;

        var added = 0;
        var marks = System.Buffers.ArrayPool<(long FrameIndex, long ContentHash)>.Shared.Rent(jobs.Length);
        try
        {
            lock (_gate)
            {
                if (_disposed)
                    return 0;

                _priorityFrame = priorityFrame;
                var gen = _generations.GetValueOrDefault(sequenceId, 0);

                foreach (var raw in jobs)
                {
                    if (raw.ContentHash == 0 || raw.Width <= 0 || raw.Height <= 0)
                        continue;

                    var job = raw with { SequenceId = sequenceId, SequenceGeneration = gen };
                    if (_cache.HasIndexedTile(job.ContentHash, job.Width, job.Height, job.Format))
                    {
                        Interlocked.Increment(ref _skippedCached);
                        continue;
                    }

                    var key = (job.SequenceId, job.FrameIndex);
                    if (_queuedHashes.TryGetValue(key, out var queuedHash) && queuedHash == job.ContentHash)
                        continue;

                    if (queuedHash != 0)
                        RemoveQueuedLocked(job.SequenceId, job.FrameIndex);

                    _queue.Add(job);
                    _queuedHashes[key] = job.ContentHash;
                    marks[added++] = (job.FrameIndex, job.ContentHash);
                }

                if (added > 0)
                {
                    // v6.1.0 audit (21.5 s edit freeze): ONE status change for the whole batch, never one per frame.
                    _ = _cache.SetFrameBakeStates(sequenceId, marks.AsSpan(0, added), RenderCacheState.Pending);
                    SortQueueLocked();
                    _idleSignal.Reset();
                    EnsureWorkerStartedLocked();
                    _wake.Set();
                }
            }
        }
        finally
        {
            System.Buffers.ArrayPool<(long FrameIndex, long ContentHash)>.Shared.Return(marks);
        }

        return added;
    }

    /// <summary>Enqueues one frame job at priority <see cref="RenderCacheBakeJob.FrameIndex"/>.</summary>
    public bool Enqueue(RenderCacheBakeJob job)
    {
        ReadOnlySpan<RenderCacheBakeJob> single = [job];
        return EnqueueRange(job.SequenceId, single, job.FrameIndex) > 0;
    }

    /// <summary>
    /// Bumps the generation for <paramref name="sequenceId"/>, drops all pending jobs of older generations, and
    /// cancels any in-flight job on that sequence so edited clips never write stale tiles.
    /// </summary>
    public int InvalidateSequence(long sequenceId)
    {
        CancellationTokenSource? toCancel = null;
        var dropped = 0;
        (long FrameIndex, long ContentHash)[]? marks = null;
        lock (_gate)
        {
            var nextGen = _generations.GetValueOrDefault(sequenceId, 0) + 1;
            _generations[sequenceId] = nextGen;

            // v6.1.0 audit (21.5 s edit freeze): drop in one O(n) pass and clear the bar state in ONE batch (one status change).
            var kept = 0;
            for (var i = 0; i < _queue.Count; i++)
            {
                var job = _queue[i];
                if (job.SequenceId != sequenceId)
                {
                    _queue[kept++] = job;
                    continue;
                }

                _queuedHashes.Remove((job.SequenceId, job.FrameIndex));
                marks ??= System.Buffers.ArrayPool<(long FrameIndex, long ContentHash)>.Shared.Rent(_queue.Count);
                marks[dropped++] = (job.FrameIndex, 0);
            }

            if (dropped > 0)
            {
                _queue.RemoveRange(kept, _queue.Count - kept);
                _ = _cache.SetFrameBakeStates(sequenceId, marks.AsSpan(0, dropped), RenderCacheState.Uncached);
            }

            if (_runningJob && _activeSequenceId == sequenceId && _activeJobCts is { } active)
                toCancel = active;

            if (_queue.Count == 0 && !_runningJob)
                _idleSignal.Set();
        }

        if (marks is not null)
            System.Buffers.ArrayPool<(long FrameIndex, long ContentHash)>.Shared.Return(marks);

        if (dropped > 0)
            Interlocked.Add(ref _droppedStale, dropped);

        if (toCancel is not null)
        {
            try
            {
                toCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return dropped;
    }

    /// <summary>Waits up to <paramref name="timeoutMs"/> until all currently queued jobs have drained and no job is running.</summary>
    public bool WaitUntilDrained(int timeoutMs) => _idleSignal.Wait(timeoutMs);

    private void OnActivityChanged()
    {
        if (!_activity.IsBusy)
            _wake.Set();
    }

    private void EnsureWorkerStartedLocked()
    {
        if (_thread is not null || _disposed)
            return;

        _thread = new Thread(WorkerLoop)
        {
            Name = "SmartRenderCacheBaker",
            IsBackground = true,
            Priority = ThreadPriority.Lowest,
        };
        _thread.Start();
    }

    private void WorkerLoop()
    {
        var stopToken = _stop.Token;
        while (!stopToken.IsCancellationRequested)
        {
            // Gate 1: wait for queued work without burning CPU (reset wake under _gate so no Enqueue wake is missed).
            var empty = false;
            lock (_gate)
            {
                if (_queue.Count == 0)
                {
                    if (!_runningJob)
                        _idleSignal.Set();
                    _wake.Reset();
                    empty = true;
                }
            }

            if (empty)
            {
                WaitWakeSignal(250, stopToken);
                continue;
            }

            // Gate 2: strictly idle-gated — wait while playback/scrub/edit/export is busy or within idle settle window.
            var settleMs = _cache.Settings.IdleSettleMs;
            var remaining = _activity.RemainingSettleMs(settleMs);
            if (remaining != 0)
            {
                _wake.Reset();
                remaining = _activity.RemainingSettleMs(settleMs);
                if (remaining != 0)
                    WaitWakeSignal(remaining < 0 ? 100 : Math.Min(remaining, 50), stopToken);
                continue;
            }

            var idleToken = _activity.CaptureIdleToken();
            if (idleToken.IsCancellationRequested)
            {
                Interlocked.Increment(ref _yielded);
                continue;
            }

            if (!TryDequeueNext(out var job, out var jobCts))
                continue;

            try
            {
                ProcessJob(job, idleToken, jobCts, stopToken);
            }
            finally
            {
                lock (_gate)
                {
                    _runningJob = false;
                    _activeSequenceId = 0;
                    _activeJobCts = null;
                    if (_queue.Count == 0)
                        _idleSignal.Set();
                }

                jobCts.Dispose();
            }
        }
    }

    private void ProcessJob(RenderCacheBakeJob job, CancellationToken idleToken, CancellationTokenSource jobCts, CancellationToken stopToken)
    {
        // Double-check cache and generation before invoking renderer.
        if (IsStale(job))
        {
            Interlocked.Increment(ref _droppedStale);
            return;
        }

        if (_cache.HasTile(job.ContentHash, job.Width, job.Height, job.Format, out _))
        {
            _cache.SetFrameBakeState(job.SequenceId, job.FrameIndex, job.ContentHash, RenderCacheState.Cached);
            Interlocked.Increment(ref _skippedCached);
            return;
        }

        _cache.SetFrameBakeState(job.SequenceId, job.FrameIndex, job.ContentHash, RenderCacheState.Baking);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopToken, idleToken, jobCts.Token);
        var token = linked.Token;

        try
        {
            if (token.IsCancellationRequested)
                throw new OperationCanceledException(token);

            var data = _provider(job, token);

            if (token.IsCancellationRequested || _activity.IsBusy)
                throw new OperationCanceledException(token);

            if (IsStale(job))
            {
                _cache.SetFrameBakeState(job.SequenceId, job.FrameIndex, 0, RenderCacheState.Uncached);
                Interlocked.Increment(ref _droppedStale);
                return;
            }

            if (data is not { TightPixels: { Length: > 0 } } frame)
            {
                _cache.SetFrameBakeState(job.SequenceId, job.FrameIndex, 0, RenderCacheState.Uncached);
                Interlocked.Increment(ref _failed);
                return;
            }

            if (_cache.TryWriteTile(job.ContentHash, job.Width, job.Height, job.Format, frame.Span, out _, job.SequenceId, job.FrameIndex, token))
            {
                Interlocked.Increment(ref _completed);
            }
            else
            {
                _cache.SetFrameBakeState(job.SequenceId, job.FrameIndex, 0, RenderCacheState.Uncached);
                Interlocked.Increment(ref _failed);
            }
        }
        catch (OperationCanceledException)
        {
            if (stopToken.IsCancellationRequested)
                return;

            if (jobCts.IsCancellationRequested || IsStale(job))
            {
                _cache.SetFrameBakeState(job.SequenceId, job.FrameIndex, 0, RenderCacheState.Uncached);
                Interlocked.Increment(ref _droppedStale);
                return;
            }

            // Yielded immediately due to busy playback/scrub/edit: put back as Pending for the next idle window.
            Interlocked.Increment(ref _yielded);
            RequeueYielded(job);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write("SmartRenderCacheBaker: frame bake failed", ex);
            _cache.SetFrameBakeState(job.SequenceId, job.FrameIndex, 0, RenderCacheState.Uncached);
            Interlocked.Increment(ref _failed);
        }
    }

    private bool TryDequeueNext(out RenderCacheBakeJob job, out CancellationTokenSource jobCts)
    {
        lock (_gate)
        {
            while (_queue.Count > 0)
            {
                job = _queue[0];
                _queue.RemoveAt(0);
                _queuedHashes.Remove((job.SequenceId, job.FrameIndex));

                if (job.SequenceGeneration != _generations.GetValueOrDefault(job.SequenceId, 0))
                {
                    Interlocked.Increment(ref _droppedStale);
                    continue;
                }

                jobCts = new CancellationTokenSource();
                _runningJob = true;
                _activeSequenceId = job.SequenceId;
                _activeJobCts = jobCts;
                return true;
            }
        }

        job = default;
        jobCts = null!;
        return false;
    }

    private void RequeueYielded(RenderCacheBakeJob job)
    {
        lock (_gate)
        {
            if (_disposed || job.SequenceGeneration != _generations.GetValueOrDefault(job.SequenceId, 0))
                return;

            var key = (job.SequenceId, job.FrameIndex);
            if (!_queuedHashes.ContainsKey(key))
            {
                _queue.Insert(0, job);
                _queuedHashes[key] = job.ContentHash;
                _cache.SetFrameBakeState(job.SequenceId, job.FrameIndex, job.ContentHash, RenderCacheState.Pending);
            }
        }
    }

    private bool IsStale(in RenderCacheBakeJob job)
    {
        lock (_gate)
            return job.SequenceGeneration != _generations.GetValueOrDefault(job.SequenceId, 0);
    }

    private void RemoveQueuedLocked(long sequenceId, long frameIndex)
    {
        for (var i = _queue.Count - 1; i >= 0; i--)
        {
            if (_queue[i].SequenceId == sequenceId && _queue[i].FrameIndex == frameIndex)
                _queue.RemoveAt(i);
        }
    }

    private void SortQueueLocked()
    {
        var anchor = _priorityFrame;
        _queue.Sort((a, b) =>
        {
            var da = Math.Abs(a.FrameIndex - anchor);
            var db = Math.Abs(b.FrameIndex - anchor);
            var cmp = da.CompareTo(db);
            return cmp != 0 ? cmp : a.FrameIndex.CompareTo(b.FrameIndex);
        });
    }

    private void WaitWakeSignal(int timeoutMs, CancellationToken stopToken)
    {
        try
        {
            if (!stopToken.IsCancellationRequested)
                _wake.Wait(Math.Max(1, timeoutMs), stopToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        Thread? thread;
        CancellationTokenSource? activeJob;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            thread = _thread;
            activeJob = _activeJobCts;
            _queue.Clear();
            _queuedHashes.Clear();
        }

        _activity.StateChanged -= OnActivityChanged;
        _stop.Cancel();
        if (activeJob is not null)
        {
            try
            {
                activeJob.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _wake.Set();
        if (thread is not null && ThreadStop.Join(thread, 2000, "SmartRenderCacheBaker"))
        {
            _wake.Dispose();
            _idleSignal.Dispose();
            _stop.Dispose();
        }
    }
}
