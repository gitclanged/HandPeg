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

    public bool EnsureStarted() => EnsureStarted(null);

    // Pass 6.0B2 (F11): the job that asks for the worker routes its placement (its model's size, its class, its need of the zero-copy ring).
    internal bool EnsureStarted(AiJobRequest? admitting)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            Refresh();
            if (_session is { } running)
            {
                if (Compositor() is var compositor && compositor != NoCompositor && compositor != running.Arguments.CompositorBaseName)
                    Stop(running, "the compositor restarted");
                else
                    return !running.Process.HasExited;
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
        if (!await Task.Run(() => EnsureStarted(request), CancellationToken.None).ConfigureAwait(false))
            return AiJobResult.Of(DownStatus(), Message);

        var (pending, refused) = Post(request);
        if (pending is null)
            return refused!;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout);
        using (limit.Token.Register(() => pending.Done.TrySetResult(AiJobResult.Of(cancel.IsCancellationRequested ? AiJobStatus.Cancelled : AiJobStatus.TimedOut,
                   cancel.IsCancellationRequested ? "The job was cancelled." : "The AI worker did not finish the job in time."))))
        {
            return await pending.Done.Task.ConfigureAwait(false);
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
        Session session;
        try
        {
            session = Session.Open(arguments, program);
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

    // The session is over: its jobs end WorkerLost, its dispatcher leaves (and disposes it), and a crash is remembered.
    private void Detach(Session s, bool crashed, string why)
    {
        if (!ReferenceEquals(_session, s))
            return;
        _session = null;
        s.Quit.Set();
        for (var i = 0; i < s.Jobs.Length; i++)
        {
            s.Jobs[i]?.Done.TrySetResult(AiJobResult.Of(AiJobStatus.WorkerLost, why));
            s.Jobs[i] = null;
        }

        _message = why;
        if (crashed)
        {
            RecordCrash();
            AppLog.Write(string.Create(CultureInfo.InvariantCulture,
                $"AI worker: {why} (generation {s.Arguments.Generation}, exit {s.Process.ExitCode}); {(_state == AiWorkerState.Fallback ? "AI features keep their native paths" : "it restarts on next use")}."));
        }
        else
        {
            _state = _settings.Enabled ? AiWorkerState.Idle : AiWorkerState.Off;
        }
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
                            ? "The AI worker went over its memory cap." : "The AI worker stopped unexpectedly.");
                        break;
                    }

                    if (Hung(s) is { } why)
                    {
                        s.Process.Kill();
                        Drain(s);
                        Detach(s, crashed: true, why);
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
            pending.Done.TrySetResult(new AiJobResult(status, output, slot.Width, slot.Height, slot.ElapsedMicroseconds / 1000.0, ReadMessage(s.Header)));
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
    /// The worker's placement across the N-GPU pool: AiPlacements.Route (AiRouting.Route) over each card's live load. Headroom from
    /// IDXGIAdapter3::QueryVideoMemoryInfo (unknown: none, so the card is never chosen); decoding / encoding from who owns Track 2+ decode and
    /// the Encoded Preview; speed from dedicated VRAM against the Primary's (a proxy until benchmark scores exist). Null: keep Resolve's.
    /// </summary>
    private static (AiPlacement? Placement, bool NoFit) RoutedPlacement(AppSettings settings, AiHardware hardware, AiJobRequest? admitting)
    {
        // F11: a ring job needs the compositor's adapter (the zero-copy ring lives there): Resolve's placement, unrouted.
        var pool = GpuAdapters.Pool;
        if (pool.Primary is not { } primary || pool.IsSingleGpu || admitting is { RingFrame: > 0 })
            return (null, false);
        var decode = GpuAdapters.OwnerOf(GpuWorkload.TrackDecode);
        var encode = GpuAdapters.OwnerOf(GpuWorkload.EncodedPreview);
        var primaryVram = Math.Max(primary.Adapter.DedicatedBytes, 1);
        AiAdapterLoad Load(GpuPoolMember member)
        {
            _ = FrameCache.LocalMemory(member.Adapter.Luid, out var budget, out var usage);
            var luid = member.Adapter.Luid;
            var decoding = member.Tier == GpuTier.Primary || (decode.Offloaded && decode.Luid == luid);
            var encoding = encode.Offloaded && encode.Luid == luid;
            return new(member.Adapter.Index, luid, member.Tier, budget, usage, decoding, encoding, Math.Clamp((double)member.Adapter.DedicatedBytes / primaryVram, 0.05, 1), Busy: false);
        }

        var others = pool.Members.Where(m => m.Tier != GpuTier.Primary).Select(Load).ToArray();
        var integrated = GpuPool.IntegratedEligible(settings.MultiGpuIntegratedOverflow, GpuAdapters.FreeSystemMemory);

        // F11: the admitting job's model and class (captions are background work; segmentation, RIFE and voice are waited on), else the
        // largest model's peak for an interactive job.
        var model = admitting?.Model ?? AiModelId.None;
        var kind = model == AiModelId.Whisper ? AiRouteClass.Background : AiRouteClass.Interactive;
        var routed = AiPlacements.Route(AiWorkload.Vision, kind, ModelBytes(model), settings.AiAdapter, hardware, Load(primary), others, aiOffloadOn: true, integrated);
        return (routed, routed is null);
    }

    // A model's peak GPU footprint (weights and DirectML workspace) the routed card must hold beside its other work.
    private static long ModelBytes(AiModelId model) => model switch
    {
        AiModelId.Sam2 => RoutedModelBytes,
        AiModelId.Rife => 1536 * Megabyte,
        AiModelId.Whisper => 1024 * Megabyte,
        AiModelId.EdgeSam => 512 * Megabyte,
        AiModelId.DeepFilterNet3 => 256 * Megabyte,
        _ => RoutedModelBytes,
    };

    private static bool IsQualcomm(DxCoreAdapter adapter) =>
        adapter.VendorId is 0x5143 or 0x4D4F4351 || adapter.Description.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase)
        || adapter.Description.Contains("Hexagon", StringComparison.OrdinalIgnoreCase) || adapter.Description.Contains("Snapdragon", StringComparison.OrdinalIgnoreCase);

    // ----- One worker's shared objects -----

    private sealed class Pending(long sequence)
    {
        public long Sequence { get; } = sequence;

        public TaskCompletionSource<AiJobResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed unsafe class Session : IDisposable
    {
        private readonly MemoryMappedFile _mapping;
        private readonly MemoryMappedViewAccessor _view;
        private readonly byte* _base;

        private Session(AiWorkerArguments arguments, MemoryMappedFile mapping, MemoryMappedViewAccessor view, byte* pointer, EventWaitHandle jobPosted,
            EventWaitHandle editorDone, EventWaitHandle compositorDone, AiWorkerProcess process)
        {
            _base = pointer;
            (Arguments, _mapping, _view, JobPosted, EditorDone, CompositorDone, Process) = (arguments, mapping, view, jobPosted, editorDone, compositorDone, process);
            StartedAt = Environment.TickCount64;
        }

        public AiWorkerArguments Arguments { get; }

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

        public ref AiJobSlot Slot(int index) => ref *(AiJobSlot*)(_base + AiControlLayout.JobSlotOffset(index));

        public byte* Window(int index) => _base + AiControlLayout.PayloadWindowOffset(index);

        public static Session Open(AiWorkerArguments arguments, string program)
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
                return new Session(arguments, mapping, view, pointer, jobPosted, editorDone, compositorDone, process);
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
