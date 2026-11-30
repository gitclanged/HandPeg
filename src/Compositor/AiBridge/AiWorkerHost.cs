using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
using Microsoft.Win32.SafeHandles;

namespace HandPegApp.Compositor.AiBridge;

// ----- The editor's AI worker host (Pass 6.0B) -----
//
// Nothing starts until the first AI use after Frame 1 (AiWorkerPolicy.MayStart; StartupTrace.FirstFrameDrawn), and never with AI off. A
// start makes the control mapping and the three events of a new generation, resolves the placement (AiPlacements.Resolve: Auto keeps
// vision on the compositor's adapter, never a secondary GPU) and the memory cap, and launches HandPeg.AiWorker.exe in its own capped job
// (AiWorkerProcess). One dispatcher thread per worker waits on the editor's done event and the process handle, drains every finished
// editor slot on each wake (auto-reset wakes coalesce), and watches the heartbeat. A crash, a kill or a hang completes every in-flight job
// WorkerLost and is remembered: the next use respawns at once, then after a back-off, and three crashes in a minute leave every feature
// on its native path (Fallback) until the AI settings change or HandPeg restarts. Settings changes restart the worker at its next use
// without counting as a crash. No call blocks the caller on the worker: RunAsync starts it on the thread pool and completes on its events.

/// <summary>The editor's <see cref="IAiWorkerHost"/>: lazy, crash-isolated, capped and respawning (one per editor: <see cref="Shared"/>).</summary>
internal sealed class AiWorkerHost : IAiWorkerHost
{
    /// <summary>A worker that has not reported Ready this long after its launch (device, runtime) is treated as hung.</summary>
    public const int StartTimeoutMilliseconds = 20_000;

    /// <summary>An override of the worker's path (developer runs); otherwise HandPeg.AiWorker.exe beside HandPeg.</summary>
    public const string ProgramVariable = "HANDPEG_AI_WORKER";

    private const string NoCompositor = "HandPegNoCompositor";

    private static readonly Lazy<AiWorkerHost> SharedHost = new(() => new AiWorkerHost(), LazyThreadSafetyMode.ExecutionAndPublication);
    private static int _hosts;

    private readonly object _gate = new();
    private readonly string? _program;
    private readonly Func<bool> _frameOneShown;
    private readonly Func<AiHardware> _hardware;
    private readonly Func<string?> _compositorBaseName;
    private readonly string _baseName;
    private readonly List<long> _crashes = [];
    private Session? _session;
    private AiWorkerState _state;
    private AiPlacement _placement;
    private (bool Enabled, int Adapter, int CapMb) _settings;
    private int _generation;
    private long _sequence;
    private string _message = "";
    private bool _disposed;

    /// <param name="program">The worker executable (tests); null: <see cref="DefaultProgram"/>.</param>
    /// <param name="frameOneShown">The Frame 1 gate; null: <see cref="StartupTrace.FirstFrameDrawn"/>.</param>
    /// <param name="hardware">The machine as placement sees it; null: the compositor's adapter and DXCore's NPU.</param>
    /// <param name="compositorBaseName">The compositor whose rings the worker opens; null: the player's.</param>
    public AiWorkerHost(string? program = null, Func<bool>? frameOneShown = null, Func<AiHardware>? hardware = null, Func<string?>? compositorBaseName = null)
    {
        _program = program;
        _frameOneShown = frameOneShown ?? (() => StartupTrace.FirstFrameDrawn);
        _hardware = hardware ?? MachineHardware;
        _compositorBaseName = compositorBaseName ?? (() => GpuPreviewEngine.Current?.Client.BaseName);
        _baseName = string.Create(CultureInfo.InvariantCulture, $"HandPegAi{Environment.ProcessId}_{Interlocked.Increment(ref _hosts)}_{Environment.TickCount64 & 0xFFFFFF:X}");
        _settings = CurrentSettings();
        _state = _settings.Enabled ? AiWorkerState.Idle : AiWorkerState.Off;
    }

    /// <summary>The editor's host, made on first use (never before: nothing of it exists at Frame 1).</summary>
    public static AiWorkerHost Shared => SharedHost.Value;

    /// <summary>HandPeg.AiWorker.exe beside HandPeg (or the <see cref="ProgramVariable"/> override).</summary>
    public static string DefaultProgram =>
        Environment.GetEnvironmentVariable(ProgramVariable) is { Length: > 0 } custom ? custom : Path.Combine(AppContext.BaseDirectory, AiWorkerProtocol.ExecutableName);

    /// <summary>The running worker's last heartbeat (Environment.TickCount64), 0 when none runs: exports wait on RIFE while it advances.</summary>
    public unsafe long Heartbeat
    {
        get
        {
            lock (_gate)
                return _session is { } s ? Volatile.Read(ref s.Header->Heartbeat) : 0;
        }
    }

    public unsafe AiWorkerState State
    {
        get
        {
            lock (_gate)
            {
                if (_session is not { } s)
                    return _state;
                var reported = (AiWorkerState)Volatile.Read(ref s.Header->State);
                return reported is not (AiWorkerState.Ready or AiWorkerState.Busy) ? AiWorkerState.Starting : s.InFlight > 0 ? AiWorkerState.Busy : AiWorkerState.Ready;
            }
        }
    }

    public int Generation
    {
        get
        {
            lock (_gate)
                return _generation;
        }
    }

    public AiPlacement Placement
    {
        get
        {
            lock (_gate)
                return _placement;
        }
    }

    /// <summary>Why the worker is where it is (its placement, its last failure, Fallback's reason).</summary>
    public unsafe string Message
    {
        get
        {
            lock (_gate)
                return _session is { } s && ReadMessage(s.Header) is { Length: > 0 } worker ? worker : _message;
        }
    }

    /// <summary>The running worker's process id (0 none) and the cap its job enforces.</summary>
    public int WorkerProcessId
    {
        get
        {
            lock (_gate)
                return _session?.Process.ProcessId ?? 0;
        }
    }

    public long MemoryCapBytes
    {
        get
        {
            lock (_gate)
                return _session?.Arguments.MemoryCapBytes ?? 0;
        }
    }

    /// <summary>A copy of the running worker's header (zero when none runs).</summary>
    public unsafe AiControlHeader Header
    {
        get
        {
            lock (_gate)
                return _session is { } s ? *s.Header : default;
        }
    }

    /// <summary>
    /// Pass 6.0C: the provider the worker's sessions actually run on (the control header's, written after each job): CUDA when the
    /// optional pack took a DirectML placement on an NVIDIA card, DirectML when it fell back; the placement's before any session ran.
    /// </summary>
    public unsafe AiExecutionProvider ActiveProvider
    {
        get
        {
            lock (_gate)
            {
                var reported = _session is { } s ? (AiExecutionProvider)Volatile.Read(ref s.Header->Provider) : AiExecutionProvider.None;
                return reported != AiExecutionProvider.None && AiPlacements.IsKnown(reported) ? reported : _placement.Provider;
            }
        }
    }

    /// <summary>The active AI backend's label for job progress ("CUDA", "DirectML", "QNN", "CPU").</summary>
    public string ActiveBackend => AiPlacements.Label(ActiveProvider);

    public bool EnsureStarted() => EnsureStarted(null);

    // F19: the last routed start found no GPU with room for its model (cleared by the next routing that places one).
    private bool _declined;

    /// <summary>
    /// F19: the AI workload's actual owner for the Multi-GPU readout: the running worker's card (its LUID and tier in <paramref name="pool"/>),
    /// or the Compositor GPU with why when the last job was declined; null (the readout shows the policy) while the shared host was never made,
    /// no worker runs or it runs off the GPUs (NPU, processor).
    /// </summary>
    internal static GpuWorkloadOwner? LiveAiOwner(GpuPoolRanking pool) => SharedHost.IsValueCreated ? SharedHost.Value.LiveOwner(pool) : null;

    private GpuWorkloadOwner? LiveOwner(GpuPoolRanking pool)
    {
        lock (_gate)
        {
            if (_session is null || _session.Process.HasExited)
            {
                return _declined && pool.Primary is { } home
                    ? new(GpuWorkload.Ai, home.Adapter.Index, home.Adapter.Luid, GpuTier.Primary, false, MultiGpuFallback.NoRoom, MultiGpuDiagnostics.Reason(MultiGpuFallback.NoRoom))
                    : null;
            }

            if (_placement.Device != AiDeviceKind.Gpu)
                return null;
            var luid = _placement.Luid;
            foreach (var member in pool.Members)
            {
                if ((luid != 0 && member.Adapter.Luid == luid) || (luid == 0 && member.Adapter.Index == _placement.AdapterIndex))
                {
                    return new(GpuWorkload.Ai, member.Adapter.Index, member.Adapter.Luid, member.Tier, member.Tier != GpuTier.Primary, MultiGpuFallback.None, "Worker running");
                }
            }

            return null;
        }
    }

    // Pass 6.0B2 (F11): the job that asks for the worker routes its placement (its model's size, its class, its need of the zero-copy ring).
    internal bool EnsureStarted(AiJobRequest? admitting) => EnsureStarted(admitting, out _);

    // F12: each job is resolved before a running worker is reused: one that cannot take it where it runs (Unfit) is switched to a new
    // placement only while no job is pending on it; otherwise this job is refused (Cancelled, its feature keeps its native path) and the
    // pending ones finish where they run.
    private unsafe bool EnsureStarted(AiJobRequest? admitting, out AiJobResult? refused)
    {
        refused = null;
        lock (_gate)
        {
            if (_disposed)
                return false;
            Refresh();
            if (_session is { } running)
            {
                if (Compositor() is var compositor && compositor != NoCompositor && compositor != running.Arguments.CompositorBaseName)
                {
                    Stop(running, "the compositor restarted");
                }
                else if (running.Process.HasExited || Unfit(running, admitting) is not { } why)
                {
                    return !running.Process.HasExited;
                }
                else
                {
                    // A1-3: admission closes for both requesters (the editor's under this gate, the compositor's by the header word it reads
                    // before posting), then both slot ranges must be empty before the worker is stopped; a job of either keeps it running
                    // (admission reopens) and this job is refused.
                    Interlocked.Exchange(ref running.Header->AdmissionClosed, 1);
                    if (running.Busy)
                    {
                        Volatile.Write(ref running.Header->AdmissionClosed, 0);
                        refused = AiJobResult.Of(AiJobStatus.Cancelled, "The AI worker is busy where it runs: " + why + ".");
                        return false;
                    }

                    AppLog.Write("AI worker: placed again for a job (" + why + ").");
                    Stop(running, "The AI worker moved: " + why + ".");
                }
            }

            if (!AiWorkerPolicy.MayStart(_settings.Enabled, _frameOneShown(), _state))
                return false;
            var now = Environment.TickCount64;
            _crashes.RemoveAll(at => now - at >= AiWorkerRespawn.WindowMilliseconds);
            if (_crashes.Count > 0)
            {
                if (AiWorkerRespawn.DelayMilliseconds(CollectionsMarshal.AsSpan(_crashes), now) is not { } delay)
                {
                    EnterFallback();
                    return false;
                }

                if (now - _crashes[^1] < delay)
                    return false;
            }

            return Start(admitting);
        }
    }

    public async Task<AiJobResult> RunAsync(AiJobRequest request, TimeSpan timeout, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Input.Length > AiControlLayout.PayloadWindowBytes)
            return AiJobResult.Of(AiJobStatus.Failed, "The job's input is larger than a payload window.");
        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var attempt = 0; ; attempt++)
        {
            if (!TryAdmitWarm(request, out var pending, out var refused))
                (pending, refused) = await Task.Run(() => Admit(request), CancellationToken.None).ConfigureAwait(false);
            if (pending is null)
                return refused!;

            var remaining = attempt == 0 ? timeout : timeout - started.Elapsed;
            if (remaining <= TimeSpan.Zero)
                return AiJobResult.Of(AiJobStatus.TimedOut, "The AI worker did not finish the job in time.");

            var result = await WaitPendingAsync(pending, remaining, cancel).ConfigureAwait(false);
            if (attempt == 0 && result.Status == AiJobStatus.WorkerLost && pending.SteppedDownFromSecondary
                && request.RingFrame == 0 && !cancel.IsCancellationRequested && timeout - started.Elapsed > TimeSpan.FromMilliseconds(100))
            {
                continue;
            }

            return result;
        }
    }

    private static async Task<AiJobResult> WaitPendingAsync(Pending pending, TimeSpan timeout, CancellationToken cancel)
    {
        if (!cancel.CanBeCanceled)
        {
            try
            {
                return await pending.Done.Task.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return AiJobResult.Of(AiJobStatus.TimedOut, "The AI worker did not finish the job in time.");
            }
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout);
        using (limit.Token.Register(() => pending.Done.TrySetResult(AiJobResult.Of(cancel.IsCancellationRequested ? AiJobStatus.Cancelled : AiJobStatus.TimedOut,
                   cancel.IsCancellationRequested ? "The job was cancelled." : "The AI worker did not finish the job in time."))))
        {
            return await pending.Done.Task.ConfigureAwait(false);
        }
    }

    // Fast path avoiding a ThreadPool hop when the worker is already alive, ready, settings/compositor unchanged, and the model is already
    // loaded (or single-GPU): posts directly under _gate without blocking on process spawn or PDH/DXGI queries.
    private unsafe bool TryAdmitWarm(AiJobRequest request, out Pending? pending, out AiJobResult? refused)
    {
        lock (_gate)
        {
            if (_disposed || !_frameOneShown() || _session is not { } running || running.Process.HasExited)
            {
                (pending, refused) = (null, null);
                return false;
            }

            var current = CurrentSettings();
            var compositor = Compositor();
            if (!current.Enabled || current != _settings
                || (compositor != NoCompositor && compositor != running.Arguments.CompositorBaseName)
                || (_settings.Adapter == HardwareRoles.Auto && _placement is { Device: AiDeviceKind.Gpu, ZeroCopy: false })
                || (request.RingFrame > 0 && !_placement.ZeroCopy))
            {
                (pending, refused) = (null, null);
                return false;
            }

            var model = (int)request.Model;
            if (_placement.Device == AiDeviceKind.Gpu && model is > 0 and < 31
                && (Volatile.Read(ref running.Header->LoadedModels) & (1 << model)) == 0
                && GpuAdapters.OwnerOf(GpuWorkload.Ai) is { Offloaded: true })
            {
                (pending, refused) = (null, null);
                return false;
            }

            (pending, refused) = Post(request);
            return true;
        }
    }

    // A1-2: the job's admission (the running worker checked for it, or one started for it) and its slot reservation under one hold of the
    // gate, so no other request can replace the session in between and the job runs only where it was admitted.
    private (Pending? Pending, AiJobResult? Refused) Admit(AiJobRequest request)
    {
        lock (_gate)
        {
            return EnsureStarted(request, out var unplaced) ? Post(request) : (null, unplaced ?? AiJobResult.Of(DownStatus(), Message));
        }
    }

    // Fills a free editor slot and its window, publishes it (Sequence last) and wakes the worker; else the refusal.
    private unsafe (Pending? Pending, AiJobResult? Refused) Post(AiJobRequest request)
    {
        lock (_gate)
        {
            if (_session is not { } s)
                return (null, AiJobResult.Of(AiJobStatus.WorkerLost, _message));
            var (start, _) = AiControlLayout.SlotsOf(AiRequester.Editor);
            var free = Array.IndexOf(s.Jobs, null);
            if (free < 0)
                return (null, AiJobResult.Of(AiJobStatus.Cancelled, "Every AI job slot is busy."));
            var index = start + free;
            ref var slot = ref s.Slot(index);
            request.Input.Span.CopyTo(new Span<byte>(s.Window(index), AiControlLayout.PayloadWindowBytes));
            var pending = new Pending(++_sequence);
            slot = new AiJobSlot
            {
                Kind = (int)request.Kind, Status = (int)AiJobStatus.Pending, Model = (int)request.Model, Flags = request.Flags, FrameKey = request.FrameKey,
                InputBytes = request.Input.Length, Width = request.Width, Height = request.Height, Param0 = request.Param0, Param1 = request.Param1,
                PostedAt = Environment.TickCount64, RingFrame = request.RingFrame,
            };
            Volatile.Write(ref slot.Sequence, pending.Sequence);
            s.Jobs[free] = pending;
            s.JobPosted.Set();
            return (pending, null);
        }
    }

    public void Kill()
    {
        lock (_gate)
        {
            if (_session is not { } s)
                return;
            s.Process.Kill();
            Drain(s);
            Detach(s, crashed: true, "The AI worker was ended.");
        }
    }

    public void Dispose()
    {
        Thread? dispatcher = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_session is { } s)
            {
                dispatcher = s.Dispatcher;
                Stop(s, "HandPeg is closing.");
            }

            _state = AiWorkerState.Off;
        }

        // The dispatcher disposes its session as it leaves; nothing here frees what it uses, so a late one is only logged.
        if (dispatcher is not null)
            _ = ThreadStop.Join(dispatcher, 2000, "AI worker host");
    }

    // ----- Lifecycle (under _gate) -----

    private static (bool Enabled, int Adapter, int CapMb) CurrentSettings()
    {
        var settings = AppSettings.Current;
        return (settings.AiWorkerEnabled, settings.AiAdapter, settings.AiWorkerMemoryCapMb);
    }

    // A change of the AI settings restarts the worker at its next use, forgets its crashes and leaves Fallback.
    private void Refresh()
    {
        var now = CurrentSettings();
        if (now == _settings)
            return;
        _settings = now;
        if (_session is { } s)
            Stop(s, "The AI settings changed.");
        _crashes.Clear();
        _state = now.Enabled ? AiWorkerState.Idle : AiWorkerState.Off;
    }

    private string Compositor() => _compositorBaseName() is { Length: > 0 } name && name.AsSpan().IndexOfAny(" \t\"") < 0 && name[0] != '-' ? name : NoCompositor;

    private bool Start(AiJobRequest? admitting = null)
    {
        var program = _program ?? DefaultProgram;
        if (!File.Exists(program))
        {
            _message = AiWorkerProtocol.ExecutableName + " is not installed beside HandPeg: AI features keep their native paths.";
            _state = AiWorkerState.Fallback;
            AppLog.Write("AI worker: " + _message);
            return false;
        }

        var settings = AppSettings.Current;
        var hardware = _hardware();
        var placement = AiPlacements.Resolve(AiWorkload.Vision, settings.AiAdapter, hardware);

        // Pass 6.0B2 (c): opted-in Multi-GPU AI routes the worker by live VRAM headroom, activity and speed (AiRouting) for the job that asks
        // for it. F10: when no GPU has room for that model no worker starts (the job keeps its native path, no crash is counted): the job
        // object caps process memory, never a GPU's.
        if (GpuAdapters.OwnerOf(GpuWorkload.Ai) is { Offloaded: true })
        {
            var (routed, noFit) = RoutedPlacement(settings, hardware, admitting);
            _declined = noFit;
            if (noFit)
            {
                _message = "No GPU has room for this AI model now: AI features keep their native paths.";
                AppLog.Write("AI worker: " + _message);
                return false;
            }

            if (routed is { } chosen)
                placement = chosen;
        }

        // Pass 6.0B2: the cap fits what is free now (AvailPhys and commit left, each above a floor), not total RAM; too little starts no
        // worker (AI features keep their native paths) and counts no crash.
        var cap = AiWorkerPolicy.MemoryCapBytes(settings.AiWorkerMemoryCapMb, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        if (SystemCommit.TryRead(out var commitLeft, out _, out var availablePhysical))
            cap = Math.Min(cap, Math.Min(availablePhysical - RamFloorBytes(placement), commitLeft - CommitFloorBytes));
        if (cap < AiWorkerPolicy.MinimumCap)
        {
            _message = "Too little free memory for the AI worker now: AI features keep their native paths.";
            AppLog.Write("AI worker: " + _message);
            return false;
        }

        var arguments = new AiWorkerArguments(_baseName, _generation + 1, Environment.ProcessId, Compositor(), placement.Provider, placement.AdapterIndex, placement.Luid, cap);
        var autoSecondary = IsAutoSecondaryPlacement(settings.AiAdapter, placement, hardware.CompositorLuid);
        Session session;
        try
        {
            session = Session.Open(arguments, program, placement, autoSecondary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or WaitHandleCannotBeOpenedException)
        {
            _generation = arguments.Generation;
            _message = "The AI worker could not start: " + ex.Message;
            RecordCrash();
            AppLog.Write("AI worker: " + _message);
            return false;
        }

        (_generation, _placement, _session, _state, _message) = (arguments.Generation, placement, session, AiWorkerState.Starting, placement.Why);
        session.Dispatcher = new Thread(() => Dispatch(session)) { IsBackground = true, Name = "AI worker host " + arguments.Generation };
        session.Dispatcher.Start();
        AppLog.Write(string.Create(CultureInfo.InvariantCulture,
            $"AI worker: started generation {arguments.Generation} (process {session.Process.ProcessId}, {placement.Provider}, {placement.Why} Cap {cap >> 20} MB)."));
        return true;
    }

    // Ends a worker without counting a crash (settings changes, closing).
    private void Stop(Session s, string why)
    {
        s.Process.Kill();
        Drain(s);
        Detach(s, crashed: false, why);
    }

    // The session is over: its jobs end WorkerLost, its dispatcher leaves (and disposes it), and a crash is remembered (or, for an Auto
    // secondary GPU, latched off in MultiGpuFaults for GpuWorkload.Ai so the Primary GPU takes over without tripping its 3-strike breaker).
    private void Detach(Session s, bool crashed, string why, bool stepDownSecondary = false)
    {
        if (!ReferenceEquals(_session, s))
            return;
        _session = null;
        s.Quit.Set();
        var steppedDown = crashed && stepDownSecondary && s.AutoSecondaryGpu && s.Placement.Luid != 0;
        for (var i = 0; i < s.Jobs.Length; i++)
        {
            if (s.Jobs[i] is { } pending)
            {
                if (steppedDown)
                    pending.SteppedDownFromSecondary = true;
                pending.Done.TrySetResult(AiJobResult.Of(AiJobStatus.WorkerLost, why));
                s.Jobs[i] = null;
            }
        }

        _message = why;
        if (crashed)
        {
            var exitCode = s.Process.ExitCode;
            if (stepDownSecondary && TryStepDownSecondaryCrash(s.AutoSecondaryGpu, s.Placement, exitCode, why))
            {
                _state = AiWorkerState.Lost;
                AppLog.Write(string.Create(CultureInfo.InvariantCulture,
                    $"AI worker: {why} on secondary GPU LUID 0x{s.Placement.Luid:X} (generation {s.Arguments.Generation}, exit 0x{unchecked((uint)exitCode):X8}); latched off for AI, stepping down to Compositor GPU."));
            }
            else
            {
                RecordCrash();
                AppLog.Write(string.Create(CultureInfo.InvariantCulture,
                    $"AI worker: {why} (generation {s.Arguments.Generation}, exit {exitCode}); {(_state == AiWorkerState.Fallback ? "AI features keep their native paths" : "it restarts on next use")}."));
            }
        }
        else
        {
            _state = _settings.Enabled ? AiWorkerState.Idle : AiWorkerState.Off;
        }
    }

    /// <summary>
    /// True when <paramref name="placement"/> was automatically placed on a secondary / non-compositor GPU under Auto Multi-GPU (never an
    /// explicit user adapter override, NPU, processor, or the Compositor GPU itself). Pure.
    /// </summary>
    internal static bool IsAutoSecondaryPlacement(int adapterSetting, AiPlacement placement, long compositorLuid) =>
        adapterSetting == HardwareRoles.Auto
        && placement is { Device: AiDeviceKind.Gpu, ZeroCopy: false }
        && placement.Luid != 0
        && placement.Luid != compositorLuid;

    /// <summary>
    /// Latches <paramref name="placement"/>'s LUID off for <see cref="GpuWorkload.Ai"/> when an Auto secondary-GPU worker exits abnormally
    /// so the next start routes directly to the Primary GPU without tripping the Primary GPU's 3-strike fallback breaker.
    /// </summary>
    internal static bool TryStepDownSecondaryCrash(bool autoSecondaryGpu, AiPlacement placement, int exitCode, string why)
    {
        if (!autoSecondaryGpu || placement.Luid == 0)
            return false;
        var reason = string.Create(CultureInfo.InvariantCulture, $"AI worker exited abnormally (0x{unchecked((uint)exitCode):X8}): {why}");
        _ = MultiGpuFaults.Latch(placement.Luid, GpuWorkload.Ai, reason);
        return true;
    }

    private void RecordCrash()
    {
        var now = Environment.TickCount64;
        _crashes.Add(now);
        if (AiWorkerRespawn.DelayMilliseconds(CollectionsMarshal.AsSpan(_crashes), now) is null)
            EnterFallback();
        else
            _state = AiWorkerState.Lost;
    }

    private void EnterFallback()
    {
        _state = AiWorkerState.Fallback;
        _message = string.Create(CultureInfo.InvariantCulture,
            $"The AI worker stopped {AiWorkerRespawn.MaxCrashes} times within a minute: AI features keep their native paths until the AI settings change.");
    }

    private AiJobStatus DownStatus()
    {
        lock (_gate)
        {
            return _state switch
            {
                AiWorkerState.Off => AiJobStatus.Unsupported,
                AiWorkerState.Idle => AiJobStatus.Cancelled,
                _ => AiJobStatus.WorkerLost,
            };
        }
    }

    // ----- The dispatcher -----

    private void Dispatch(Session s)
    {
        var exited = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(s.Process.Handle, ownsHandle: false) };
        WaitHandle[] waits = [s.Quit, exited, s.EditorDone];
        try
        {
            while (true)
            {
                var hit = WaitHandle.WaitAny(waits, 250);
                lock (_gate)
                {
                    if (!ReferenceEquals(_session, s))
                        break;
                    Drain(s);
                    if (hit == 1 || s.Process.HasExited)
                    {
                        Detach(s, crashed: true, s.Process.ExitCode == AiWorkerProtocol.ExitOutOfMemory
                            ? "The AI worker went over its memory cap." : "The AI worker stopped unexpectedly.", stepDownSecondary: true);
                        break;
                    }

                    if (Hung(s) is { } why)
                    {
                        s.Process.Kill();
                        Drain(s);
                        Detach(s, crashed: true, why, stepDownSecondary: true);
                        break;
                    }
                }
            }
        }
        finally
        {
            exited.Dispose();
            s.Dispose();
        }
    }

    // Completes every finished job of the editor's slots and frees them.
    private static unsafe void Drain(Session s)
    {
        var (start, _) = AiControlLayout.SlotsOf(AiRequester.Editor);
        for (var i = 0; i < s.Jobs.Length; i++)
        {
            if (s.Jobs[i] is not { } pending)
                continue;
            ref var slot = ref s.Slot(start + i);
            var status = (AiJobStatus)Volatile.Read(ref slot.Status);
            if (!status.IsFinal() || Volatile.Read(ref slot.Sequence) != pending.Sequence)
                continue;
            var bytes = Math.Clamp(slot.OutputBytes, 0, AiControlLayout.PayloadWindowBytes);
            ReadOnlyMemory<byte> output = bytes == 0 ? ReadOnlyMemory<byte>.Empty : new ReadOnlySpan<byte>(s.Window(start + i), bytes).ToArray();
            var message = s.Header->Message[0] == '\0' ? "" : ReadMessage(s.Header);
            pending.Done.TrySetResult(new AiJobResult(status, output, slot.Width, slot.Height, slot.ElapsedMicroseconds / 1000.0, message));
            Volatile.Write(ref slot.Sequence, 0);
            s.Jobs[i] = null;
        }
    }

    private static unsafe string? Hung(Session s)
    {
        var now = Environment.TickCount64;
        if ((AiWorkerState)Volatile.Read(ref s.Header->State) is AiWorkerState.Ready or AiWorkerState.Busy)
            return now - Volatile.Read(ref s.Header->Heartbeat) > AiWorkerProtocol.HungAfterMilliseconds ? "The AI worker stopped answering." : null;
        return now - s.StartedAt > StartTimeoutMilliseconds ? "The AI worker did not start in time." : null;
    }

    private static unsafe string ReadMessage(AiControlHeader* header)
    {
        var text = new ReadOnlySpan<char>(header->Message, AiControlLayout.MessageChars);
        var end = text.IndexOf('\0');
        return new string(end < 0 ? text : text[..end]);
    }

    // The compositor's adapter (GpuAdapters), every listed card's LUID (Pass 6.0B2: a chosen card keeps its own) and the first NPU DXCore lists.
    private static AiHardware MachineHardware()
    {
        var compositor = GpuAdapters.CompositorAdapter;
        var npu = DxCore.Npus().FirstOrDefault();
        return new AiHardware(compositor?.Index ?? -1, compositor?.Luid ?? 0, npu?.Luid ?? 0, npu is { } n && IsQualcomm(n),
            RuntimeInformation.ProcessArchitecture == Architecture.Arm64) { Cards = GpuAdapters.All.Select(a => (a.Index, a.Luid)).ToList() };
    }

    // ----- Pass 6.0B2 (c): Multi-GPU AI routing and live memory floors -----

    // Kept free for the editor and the compositor: physical memory beside a discrete-GPU worker, more beside an integrated / processor one
    // (its models live in system memory); commit left (FrameCache's floor).
    private const long Megabyte = 1L << 20;
    private const long DiscreteRamFloorBytes = 3072 * Megabyte, SharedRamFloorBytes = 4096 * Megabyte, CommitFloorBytes = 3072 * Megabyte;

    // The worker's working set the routing must fit: its largest model's peak (SAM-2's DirectML workspace, ~2 GB) on a card that runs it.
    private const long RoutedModelBytes = 2048 * Megabyte;

    private static long RamFloorBytes(AiPlacement placement) =>
        placement.Device == AiDeviceKind.Gpu && GpuAdapters.All.FirstOrDefault(a => a.Luid == placement.Luid || a.Index == placement.AdapterIndex) is { Integrated: false }
            ? DiscreteRamFloorBytes
            : SharedRamFloorBytes;

    /// <summary>
    /// The worker's placement across the N-GPU pool: AiPlacements.Route (AiRouting.Route) over each card's live load (<see cref="LoadOf"/>).
    /// Null: keep Resolve's.
    /// </summary>
    private static (AiPlacement? Placement, bool NoFit) RoutedPlacement(AppSettings settings, AiHardware hardware, AiJobRequest? admitting)
    {
        // F11: a ring job needs the compositor's adapter (the zero-copy ring lives there): Resolve's placement, unrouted.
        var pool = GpuAdapters.Pool;
        if (pool.Primary is not { } primary || pool.IsSingleGpu || admitting is { RingFrame: > 0 })
            return (null, false);
        var live = AdapterTelemetry.Read();
        var others = pool.Members.Where(m => m.Tier != GpuTier.Primary).Select(m => LoadOf(m, primary, live)).ToArray();
        var integrated = GpuPool.IntegratedEligible(settings.MultiGpuIntegratedOverflow, GpuAdapters.FreeSystemMemory);

        // F11 / v6.1.0: model-aware route class: Whisper & MobileCLIP are batch Background; SAM 2, RIFE & Demucs are Heavy; lightweight
        // EdgeSAM & DeepFilterNet3 are Interactive.
        var model = admitting?.Model ?? AiModelId.None;
        var kind = RouteClassOf(model);
        var routed = AiPlacements.Route(AiWorkload.Vision, kind, ModelBytes(model), settings.AiAdapter, hardware, LoadOf(primary, primary, live), others, aiOffloadOn: true, integrated);
        return (routed, routed is null);
    }

    internal static AiRouteClass RouteClassOf(AiModelId model) =>
        model is AiModelId.Whisper or AiModelId.MobileClip ? AiRouteClass.Background
        : model is AiModelId.Sam2 or AiModelId.Rife or HandPegApp.Models.DemucsWireProtocol.ModelId ? AiRouteClass.Heavy
        : AiRouteClass.Interactive;

    /// <summary>
    /// F13: a card's live load from the processes that own its work. Memory: DXGI's budget against every process's use of the card
    /// (GpuMemoryCounters, system-wide by LUID; the player worker's evictable frame cache not counted, as it yields to pressure); without
    /// those counters a card other than the Primary shows no headroom (never chosen on the editor's own usage alone). Rendering, decoding and
    /// the Live Encoded Preview's encode from the player's compositor worker (its LUID, play or scrub, busy decode lanes, the encoder's LUID),
    /// plus an offloaded Track 2+ decode. Speed from dedicated VRAM against the Primary's (a proxy until benchmark scores exist).
    /// </summary>
    private static AiAdapterLoad LoadOf(GpuPoolMember member, GpuPoolMember primary, in AdapterTelemetry live)
    {
        var luid = member.Adapter.Luid;
        _ = FrameCache.LocalMemory(luid, out var budget, out var usage);
        if (live.Usage is { } every && every.TryGetValue(luid, out var used))
            usage = Math.Max(usage, (member.Adapter.Unified ? used.Dedicated + used.Shared : used.Dedicated) - (live.PlayerLuid == luid ? live.PlayerEvictable : 0));
        else if (member.Tier != GpuTier.Primary)
            budget = 0;
        var player = live.PlayerLuid != 0 && live.PlayerLuid == luid;
        var decoding = (player && live.PlayerDecoding) || (live.Decode.Offloaded && live.Decode.Luid == luid);
        var encoding = live.EncoderLuid != 0 && live.EncoderLuid == luid;
        var speed = Math.Clamp((double)member.Adapter.DedicatedBytes / Math.Max(primary.Adapter.DedicatedBytes, 1), 0.05, 1);
        return new(member.Adapter.Index, luid, member.Tier, budget, usage, decoding, encoding, speed, Busy: player && live.PlayerRendering);
    }

    /// <summary>F13: one reading of the live telemetry routing weighs (every card's memory use, the player worker's activity, the decode owner).</summary>
    private readonly record struct AdapterTelemetry(Dictionary<long, (long Dedicated, long Shared)>? Usage, long PlayerLuid, bool PlayerRendering, bool PlayerDecoding,
        long EncoderLuid, long PlayerEvictable, GpuWorkloadOwner Decode)
    {
        // A1-4: the player's load from the managed snapshot its engine's pump publishes (GpuPreviewEngine.Telemetry), never its control block:
        // an engine torn down meanwhile unmaps that, never this.
        public static AdapterTelemetry Read()
        {
            var usage = GpuMemoryCounters.TryRead(out var every) ? every : null;
            var decode = GpuAdapters.OwnerOf(GpuWorkload.TrackDecode);
            var exporting = ExportProgressState.Current.IsExporting;
            return GpuPreviewEngine.Telemetry is { } player
                ? new(usage, player.AdapterLuid, player.Rendering || exporting, player.Decoding, player.EncoderLuid, player.EvictableBytes, decode)
                : new(usage, exporting ? GpuAdapters.CompositorAdapter?.Luid ?? 0 : 0, exporting, false, 0, 0, decode);
        }
    }

    /// <summary>
    /// F12: why the running worker cannot take <paramref name="admitting"/> where it runs (null: it can). A RIFE ring job needs the Compositor
    /// GPU's zero-copy ring; with Multi-GPU AI on, a model the worker has not loaded needs headroom for it on the worker's card now.
    /// </summary>
    private unsafe string? Unfit(Session running, AiJobRequest? admitting)
    {
        if (admitting is null)
            return null;

        // A1-5: a worker Auto routed off the Compositor GPU stays there only while that is still allowed, checked before any shortcut
        // below (a loaded model, a fit): it drains and moves home once Multi-GPU AI is off, its card faulted or left the pool, or an
        // integrated card is no longer eligible (opted in with 16 GB free).
        if (_settings.Adapter == HardwareRoles.Auto && _placement is { Device: AiDeviceKind.Gpu, ZeroCopy: false } && RoutedAwayIneligible() is { } ineligible)
            return ineligible;

        // Only when starting again would place it there (a card chosen in Settings keeps the worker, and RIFE answers Unsupported, as before).
        if (admitting.RingFrame > 0 && !_placement.ZeroCopy)
            return AiPlacements.Resolve(AiWorkload.Vision, _settings.Adapter, _hardware()).ZeroCopy ? "a RIFE ring job runs on the Compositor GPU" : null;
        var model = (int)admitting.Model;
        if (_placement.Device != AiDeviceKind.Gpu || model is <= 0 or >= 31 || (running.Header->LoadedModels & (1 << model)) != 0
            || GpuAdapters.OwnerOf(GpuWorkload.Ai) is not { Offloaded: true })
            return null;
        var pool = GpuAdapters.Pool;
        if (pool.Primary is not { } primary || pool.Members.FirstOrDefault(m => m.Adapter.Luid == _placement.Luid) is not { Tier: not GpuTier.None } card)
            return null;
        return AiRouting.Fits(LoadOf(card, primary, AdapterTelemetry.Read()), ModelBytes(admitting.Model)) ? null : "no room for its model on the AI worker's GPU now";
    }

    // A1-5: why the routed card may no longer hold the worker (null: it may).
    private string? RoutedAwayIneligible()
    {
        if (GpuAdapters.OwnerOf(GpuWorkload.Ai) is not { Offloaded: true })
            return "Multi-GPU AI is off";
        if (MultiGpuFaults.IsFaulted(_placement.Luid, GpuWorkload.Ai))
            return "its GPU faulted";
        foreach (var member in GpuAdapters.Pool.Members)
        {
            if (member.Adapter.Luid != _placement.Luid)
                continue;
            return member.Tier == GpuTier.Integrated && !GpuPool.IntegratedEligible(AppSettings.Current.MultiGpuIntegratedOverflow, GpuAdapters.FreeSystemMemory)
                ? "the integrated GPU is no longer allowed"
                : null;
        }

        return "its GPU left the pool";
    }

    // A model's peak GPU footprint (weights and DirectML workspace) the routed card must hold beside its other work.
    private static long ModelBytes(AiModelId model) => model switch
    {
        AiModelId.Sam2 => RoutedModelBytes,
        AiModelId.Rife => 1536 * Megabyte,
        AiModelId.Whisper => 1024 * Megabyte,
        AiModelId.EdgeSam => 512 * Megabyte,
        AiModelId.DeepFilterNet3 => 256 * Megabyte,
        AiModelId.MobileClip => 256 * Megabyte,
        _ => RoutedModelBytes,
    };

    private static bool IsQualcomm(DxCoreAdapter adapter) =>
        adapter.VendorId is 0x5143 or 0x4D4F4351 || adapter.Description.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase)
        || adapter.Description.Contains("Hexagon", StringComparison.OrdinalIgnoreCase) || adapter.Description.Contains("Snapdragon", StringComparison.OrdinalIgnoreCase);

    // ----- One worker's shared objects -----

    private sealed class Pending(long sequence)
    {
        public long Sequence { get; } = sequence;

        public bool SteppedDownFromSecondary { get; set; }

        public TaskCompletionSource<AiJobResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed unsafe class Session : IDisposable
    {
        private readonly MemoryMappedFile _mapping;
        private readonly MemoryMappedViewAccessor _view;
        private readonly byte* _base;

        private Session(AiWorkerArguments arguments, AiPlacement placement, bool autoSecondaryGpu, MemoryMappedFile mapping, MemoryMappedViewAccessor view, byte* pointer,
            EventWaitHandle jobPosted, EventWaitHandle editorDone, EventWaitHandle compositorDone, AiWorkerProcess process)
        {
            _base = pointer;
            (Arguments, Placement, AutoSecondaryGpu, _mapping, _view, JobPosted, EditorDone, CompositorDone, Process) =
                (arguments, placement, autoSecondaryGpu, mapping, view, jobPosted, editorDone, compositorDone, process);
            StartedAt = Environment.TickCount64;
        }

        public AiWorkerArguments Arguments { get; }

        public AiPlacement Placement { get; }

        public bool AutoSecondaryGpu { get; }

        public EventWaitHandle JobPosted { get; }

        public EventWaitHandle EditorDone { get; }

        // Kept open so the compositor worker can open it by name while this worker lives.
        public EventWaitHandle CompositorDone { get; }

        public AiWorkerProcess Process { get; }

        public ManualResetEvent Quit { get; } = new(false);

        public Pending?[] Jobs { get; } = new Pending?[AiControlLayout.SlotsOf(AiRequester.Editor).Count];

        public Thread? Dispatcher { get; set; }

        public long StartedAt { get; }

        public AiControlHeader* Header => (AiControlHeader*)_base;

        public int InFlight => Jobs.Count(job => job is not null);

        /// <summary>A1-3: a job of either requester on this worker: an editor job not answered, or a compositor slot posted or running.</summary>
        public bool Busy
        {
            get
            {
                if (InFlight > 0)
                    return true;
                Interlocked.MemoryBarrier(); // after AdmissionClosed is set: a compositor post that read it open is seen here
                var (start, count) = AiControlLayout.SlotsOf(AiRequester.Compositor);
                for (var index = start; index < start + count; index++)
                {
                    if (Volatile.Read(ref Slot(index).Status) is (int)AiJobStatus.Pending or (int)AiJobStatus.Running)
                        return true;
                }

                return false;
            }
        }

        public ref AiJobSlot Slot(int index) => ref *(AiJobSlot*)(_base + AiControlLayout.JobSlotOffset(index));

        public byte* Window(int index) => _base + AiControlLayout.PayloadWindowOffset(index);

        public static Session Open(AiWorkerArguments arguments, string program, AiPlacement placement, bool autoSecondaryGpu)
        {
            var (name, generation) = (arguments.BaseName, arguments.Generation);
            MemoryMappedFile? mapping = null;
            MemoryMappedViewAccessor? view = null;
            EventWaitHandle? jobPosted = null, editorDone = null, compositorDone = null;
            var acquired = false;
            try
            {
                mapping = MemoryMappedFile.CreateNew(AiWorkerProtocol.Control(name, generation), AiControlLayout.MappingBytes);
                view = mapping.CreateViewAccessor(0, AiControlLayout.MappingBytes);
                byte* pointer = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                acquired = true;
                pointer += view.PointerOffset;
                var header = (AiControlHeader*)pointer;
                (header->Magic, header->Version, header->MemoryCapBytes) = (AiWorkerProtocol.Magic, AiWorkerProtocol.Version, arguments.MemoryCapBytes);
                jobPosted = new EventWaitHandle(false, EventResetMode.AutoReset, AiWorkerProtocol.JobEvent(name, generation));
                editorDone = new EventWaitHandle(false, EventResetMode.AutoReset, AiWorkerProtocol.DoneEvent(name, generation, AiRequester.Editor));
                compositorDone = new EventWaitHandle(false, EventResetMode.AutoReset, AiWorkerProtocol.DoneEvent(name, generation, AiRequester.Compositor));
                var process = AiWorkerProcess.Start(program, arguments.Format(), arguments.MemoryCapBytes);
                return new Session(arguments, placement, autoSecondaryGpu, mapping, view, pointer, jobPosted, editorDone, compositorDone, process);
            }
            catch
            {
                compositorDone?.Dispose();
                editorDone?.Dispose();
                jobPosted?.Dispose();
                if (acquired)
                    view!.SafeMemoryMappedViewHandle.ReleasePointer();
                view?.Dispose();
                mapping?.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Process.Dispose();
            Quit.Dispose();
            JobPosted.Dispose();
            EditorDone.Dispose();
            CompositorDone.Dispose();
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _mapping.Dispose();
        }
    }
}
