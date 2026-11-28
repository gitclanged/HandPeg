using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Native;

namespace HandPegApp.Tools.AiWorker;

// ----- The worker's job loop -----
//
// Opens the generation's control mapping and events (made by the editor before the launch), reports itself in the header (process,
// provider, adapter, cap, a heartbeat every 250 ms) and serves the job slots in order: a Pending slot is marked Running, handed to the
// handler of its kind (IAiJobHandler, found by reflection so each model's handler is a file of its own), given its final status
// (Volatile.Write, after its outputs), and its requester's done event is set (AiControlLayout.RequesterOf). Ends when the editor's process
// does (ExitParentGone); a job over the memory cap ends it with ExitOutOfMemory after reporting OutOfMemory.

/// <summary>One AI worker process's service of the control mapping.</summary>
internal sealed unsafe class AiWorkerService : IDisposable
{
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _base;
    private readonly EventWaitHandle _jobPosted, _editorDone, _compositorDone;
    private readonly ManualResetEvent _parent;
    private readonly AiWorkerContext _context;
    private readonly Dictionary<AiJobKind, IAiJobHandler> _handlers = [];
    private readonly ManualResetEvent _stopping = new(false);

    private AiWorkerService(AiWorkerArguments arguments, MemoryMappedFile mapping, MemoryMappedViewAccessor view, byte* pointer, EventWaitHandle jobPosted,
        EventWaitHandle editorDone, EventWaitHandle compositorDone, ManualResetEvent parent)
    {
        _base = pointer;
        (_mapping, _view, _jobPosted, _editorDone, _compositorDone, _parent) = (mapping, view, jobPosted, editorDone, compositorDone, parent);
        _context = new AiWorkerContext(arguments, Header, parent);
        var made = new List<IAiJobHandler>();
        foreach (var type in typeof(AiWorkerService).Assembly.GetTypes())
        {
            if (type.IsAbstract || type.IsInterface || !typeof(IAiJobHandler).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null)
                continue;
            var handler = (IAiJobHandler)Activator.CreateInstance(type)!;
            made.Add(handler);
            foreach (var kind in handler.Kinds)
            {
                // One owner per kind: a second would serve it or not by reflection order (EvictEmbeddings once lost its owner that way, F8).
                if (!_handlers.TryAdd(kind, handler))
                    throw new InvalidOperationException(kind + " has two handlers: " + _handlers[kind].GetType().Name + " and " + type.Name + ".");
            }
        }

        _context.Handlers = made;
    }

    private AiControlHeader* Header => (AiControlHeader*)_base;

    /// <summary>Opens the editor's objects for <paramref name="arguments"/>; null when they are not there or the protocol differs.</summary>
    public static AiWorkerService? Open(AiWorkerArguments arguments)
    {
        var (name, generation) = (arguments.BaseName, arguments.Generation);
        MemoryMappedFile mapping;
        try
        {
            mapping = MemoryMappedFile.OpenExisting(AiWorkerProtocol.Control(name, generation));
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        var view = mapping.CreateViewAccessor(0, AiControlLayout.MappingBytes);
        byte* pointer = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        pointer += view.PointerOffset;
        var header = (AiControlHeader*)pointer;
        var parentHandle = Kernel32.OpenProcess(Synchronize, false, arguments.ParentProcessId);
        if (header->Magic != AiWorkerProtocol.Magic || header->Version != AiWorkerProtocol.Version || parentHandle.IsInvalid)
        {
            parentHandle.Dispose();
            view.SafeMemoryMappedViewHandle.ReleasePointer();
            view.Dispose();
            mapping.Dispose();
            return null;
        }

        var parent = new ManualResetEvent(false) { SafeWaitHandle = parentHandle };
        return new AiWorkerService(arguments, mapping, view, pointer, EventWaitHandle.OpenExisting(AiWorkerProtocol.JobEvent(name, generation)),
            EventWaitHandle.OpenExisting(AiWorkerProtocol.DoneEvent(name, generation, AiRequester.Editor)),
            EventWaitHandle.OpenExisting(AiWorkerProtocol.DoneEvent(name, generation, AiRequester.Compositor)), parent);
    }

    private const uint Synchronize = 0x00100000;

    /// <summary>Serves jobs until the editor's process ends; returns the exit code.</summary>
    public int Run()
    {
        var header = Header;
        var arguments = _context.Arguments;
        header->WorkerProcessId = Environment.ProcessId;
        header->Provider = (int)arguments.Provider;
        (OrtSession.PlacementLuid, OrtSession.PlacementIndex) = (arguments.Luid, arguments.AdapterIndex);
        header->AdapterLuid = arguments.Luid;
        header->MemoryCapBytes = arguments.MemoryCapBytes;
        Volatile.Write(ref header->Heartbeat, Environment.TickCount64);
        Volatile.Write(ref header->State, (int)AiWorkerState.Starting);
        var heartbeat = new Thread(Beat) { IsBackground = true, Name = "AI worker heartbeat" };
        heartbeat.Start();
        _context.Say("Ready (" + arguments.Provider + ").");
        Volatile.Write(ref header->State, (int)AiWorkerState.Ready);

        WaitHandle[] waits = [_parent, _jobPosted];
        while (true)
        {
            // Jobs posted before the first wait are served too: the slots are scanned on every wake and every second.
            if (WaitHandle.WaitAny(waits, 1000) == 0)
                return AiWorkerProtocol.ExitParentGone;
            for (var slot = 0; slot < AiControlLayout.JobSlots; slot++)
                Serve(slot);
        }
    }

    private void Serve(int index)
    {
        ref var job = ref *(AiJobSlot*)(_base + AiControlLayout.JobSlotOffset(index));
        if (Volatile.Read(ref job.Sequence) == 0 || Volatile.Read(ref job.Status) != (int)AiJobStatus.Pending)
            return;
        Volatile.Write(ref job.Status, (int)AiJobStatus.Running);
        Volatile.Write(ref Header->State, (int)AiWorkerState.Busy);
        var window = new Span<byte>(_base + AiControlLayout.PayloadWindowOffset(index), AiControlLayout.PayloadWindowBytes);
        var started = Stopwatch.GetTimestamp();
        Volatile.Write(ref _deadline, Environment.TickCount64 + BudgetOf((AiJobKind)job.Kind, job.Param0));
        AiJobStatus status;
        var outOfMemory = false;
        try
        {
            job.OutputBytes = 0;
            status = _handlers.TryGetValue((AiJobKind)job.Kind, out var handler) ? handler.Run(_context, ref job, window) : AiJobStatus.Unsupported;
        }
        catch (ProviderUnavailableException ex)
        {
            // An explicit answer, never a processor run in the asked provider's place.
            status = AiJobStatus.Unsupported;
            _context.Say(ex.Message);
        }
        catch (OutOfMemoryException)
        {
            (status, outOfMemory) = (AiJobStatus.OutOfMemory, true);
            _context.Say("Over the memory cap.");
        }
        catch (Exception ex) when (ex is not (StackOverflowException or AccessViolationException))
        {
            status = AiJobStatus.Failed;
            job.Error = ex.HResult;
            _context.Say(ex.GetType().Name + ": " + ex.Message);
        }

        Volatile.Write(ref _deadline, 0);
        job.ElapsedMicroseconds = (int)Math.Min(Stopwatch.GetElapsedTime(started).TotalMicroseconds, int.MaxValue);
        if (OrtSession.LastProvider is not AiExecutionProvider.None and var provider)
            Volatile.Write(ref Header->Provider, (int)provider);
        Volatile.Write(ref job.Status, (int)status);
        Interlocked.Increment(ref Header->JobsDone);
        Volatile.Write(ref Header->State, (int)AiWorkerState.Ready);
        (AiControlLayout.RequesterOf(index) == AiRequester.Editor ? _editorDone : _compositorDone).Set();
        if (outOfMemory)
            Environment.Exit(AiWorkerProtocol.ExitOutOfMemory);
    }

    // The running job's deadline (Environment.TickCount64; 0 none): a job past it stops the heartbeat (Beat).
    private long _deadline;

    /// <summary>
    /// How long a job may run before the worker counts as wedged: a Ping's hold (Param0) and ten seconds; a model load or a first
    /// embedding two minutes; anything else thirty seconds.
    /// </summary>
    internal static long BudgetOf(AiJobKind kind, float param0) => kind switch
    {
        AiJobKind.Ping => (long)Math.Clamp(float.IsFinite(param0) ? param0 : 0, 0, 60_000) + 10_000,
        AiJobKind.Prepare or AiJobKind.SegmentEmbed or AiJobKind.VoiceStart => 120_000,
        _ => 30_000,
    };

    // The heartbeat and the private commit, until the service stops. A job past its deadline (BudgetOf) stops the heartbeat, so the
    // editor's host sees a wedged worker (AiWorkerProtocol.HungAfterMilliseconds), ends it and completes its jobs WorkerLost.
    private void Beat()
    {
        var self = Process.GetCurrentProcess();
        var count = 0;
        var said = false;
        do
        {
            var now = Environment.TickCount64;
            if (Volatile.Read(ref _deadline) is var deadline and not 0 && now > deadline)
            {
                if (!said)
                    _context.Say("A job ran past its deadline.");
                said = true;
                continue;
            }

            said = false;
            Volatile.Write(ref Header->Heartbeat, now);
            if (count++ % 4 == 0)
            {
                self.Refresh();
                Volatile.Write(ref Header->PrivateBytes, self.PrivateMemorySize64);
            }
        }
        while (!_stopping.WaitOne(AiWorkerProtocol.HeartbeatMilliseconds));
    }

    public void Dispose()
    {
        _stopping.Set();

        // Handlers first: RIFE's bound tensors and queue go before the context's device.
        foreach (var handler in _context.Handlers.OfType<IDisposable>())
            handler.Dispose();
        _context.Dispose();
        _jobPosted.Dispose();
        _editorDone.Dispose();
        _compositorDone.Dispose();
        _parent.Dispose();
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _mapping.Dispose();
    }
}
