using System.Runtime.InteropServices;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.AiBridge;

// ----- RIFE frame generation, the compositor's side (Pass 6.0B) -----
//
// The compositor worker's RIFE ring (RifeRingLayout, AiWorkerProtocol.RifeRingHeap / RifeInputFence / RifeOutputFence) on its own adapter,
// and the HandPeg.AiWorker.exe this compositor starts for it (an AiWorkerHost of its own: RIFE never waits on the editor). Request packs
// the two decoded frames (CSAiPack, on BackgroundCompute) into a free slot, signals the input fence with a new frame number and posts an
// Interpolate job (timestep in Param0, the ring's generation in Flags); the worker answers on the output fence. Unpack, once the fence
// has passed, writes the in-between into a layer texture (CSRifeUnpack, BackgroundCompute) and makes the Graphics queue wait for that
// small dispatch only, never for the AI. A model that is not there, a worker that cannot run it, or repeated failures turn RIFE off for
// this compositor (the shader draws every in-between).

/// <summary>The compositor's RIFE ring, its fences and its AI worker.</summary>
internal sealed unsafe class RifeBridge : IDisposable
{
    /// <summary>Failed jobs after which RIFE stays off for this compositor.</summary>
    public const int MostFailures = 3;

    private readonly Dx12Device _gpu;
    private readonly Dx12SharedHeap _heap;
    private readonly Dx12Fence _input, _output;
    private nint _inputHandle, _outputHandle;
    private readonly Dx12CommandList _list;
    private readonly (uint A, uint B, uint Output)[] _parts;
    private readonly ulong[] _slotFrames;
    private readonly Task<AiJobResult>?[] _jobs;
    private readonly AiWorkerHost _host;
    private readonly string _baseName;
    private ulong _packed;
    private int _failures, _prepared;

    private RifeBridge(Dx12Device gpu, RifeRingLayout layout, int generation, string baseName, Dx12SharedHeap heap, Dx12Fence input, Dx12Fence output, Dx12CommandList list,
        AiWorkerHost host)
    {
        (_gpu, Layout, Generation, _baseName, _heap, _input, _output, _list, _host) = (gpu, layout, generation, baseName, heap, input, output, list, host);
        _parts = new (uint, uint, uint)[RifeRingLayout.Slots];
        _slotFrames = new ulong[RifeRingLayout.Slots];
        _jobs = new Task<AiJobResult>?[RifeRingLayout.Slots];
        for (var slot = 0; slot < RifeRingLayout.Slots; slot++)
            _parts[slot] = (Part(layout.FrameAOffset(slot), layout.FrameBytes, "A"), Part(layout.FrameBOffset(slot), layout.FrameBytes, "B"), Part(layout.OutputOffset(slot), layout.OutputBytes, "Out"));
    }

    public RifeRingLayout Layout { get; }

    public int Generation { get; }

    /// <summary>True once the worker has RIFE loaded (Prepare answered Done); false while it starts.</summary>
    public bool Ready => Volatile.Read(ref _prepared) == 1 && !Off;

    /// <summary>True when RIFE is off for this compositor (no model, no worker, failures): the shader draws.</summary>
    public bool Off => Volatile.Read(ref _prepared) < 0 || Volatile.Read(ref _failures) >= MostFailures;

    /// <summary>The last frame number the worker finished.</summary>
    public ulong Finished => _output.Completed is var done and not ulong.MaxValue ? done : 0;

    /// <summary>
    /// The ring at <paramref name="layout"/> on <paramref name="gpu"/> under <paramref name="baseName"/> and <paramref name="generation"/>
    /// (the compositor's base name), with its worker host; null when the device cannot (no bindless) or the names are taken.
    /// </summary>
    public static RifeBridge? TryCreate(Dx12Device gpu, string baseName, int generation, RifeRingLayout layout, AiWorkerHost host)
    {
        if (AiTensorBridge.Unavailable(gpu) is not null)
            return null;
        Dx12SharedHeap? heap = null;
        Dx12Fence? input = null, output = null;
        Dx12CommandList? list = null;
        try
        {
            heap = Dx12SharedHeap.Create(gpu, layout.HeapBytes, AiWorkerProtocol.RifeRingHeap(baseName, generation));
            input = Dx12Fence.Create(gpu.Device, shared: true);
            output = Dx12Fence.Create(gpu.Device, shared: true);
            list = Dx12CommandList.Create(gpu, gpu.BackgroundCompute, "RIFE bridge");
            var bridge = new RifeBridge(gpu, layout, generation, baseName, heap, input, output, list, host);
            bridge._inputHandle = input.Share(gpu.Device, AiWorkerProtocol.RifeInputFence(baseName, generation));
            bridge._outputHandle = output.Share(gpu.Device, AiWorkerProtocol.RifeOutputFence(baseName, generation));
            bridge.Prepare();
            return bridge;
        }
        catch (GpuException ex)
        {
            AppLog.WriteOnce("rife-ring", "RIFE: the ring could not be made", ex);
            GpuNativeBreadcrumbs.Mark("RifeBridge", "the RIFE ring could not be made: " + ex.Message);
            list?.Dispose();
            output?.Dispose();
            input?.Dispose();
            heap?.Dispose();
            return null;
        }
    }

    // Asks the worker to load RIFE once (PrepareAsync); any other answer than Done turns RIFE off for this compositor.
    private void Prepare()
    {
        _preparing = PrepareAsync();
        _ = _preparing.ContinueWith(done => Volatile.Write(ref _prepared, Succeeded(done) ? 1 : -1), TaskScheduler.Default);
    }

    private Task<AiJobResult>? _preparing;

    // The ring's size lets the worker make and warm its session at the size it will run (DirectML compiles before frame 1). Prepare holds
    // no ring slot and live or paused frames never wait on its answer (Ready; one ExactTimeoutMilliseconds window), so its job may take an
    // export's ceiling (a slow card's first compile). On first use (ModelMissing) RIFE and ONNX Runtime are installed (AiDownloads, on the
    // thread pool, never this compositor's render thread) and the worker is asked once more.
    private Task<AiJobResult> PrepareAsync() =>
        AiDownloads.RunInstallingAsync(_host, AiModelId.Rife, new AiJobRequest(AiJobKind.Prepare, AiModelId.Rife, Width: Layout.Width, Height: Layout.Height),
            TimeSpan.FromMilliseconds(FrameGeneration.ExportCeilingMilliseconds));

    // The job timeout of a live or paused frame's in-between (an export's job takes what is left of its ceiling).
    private const int LiveJobMilliseconds = 10_000;

    // An export frame's one deadline (Environment.TickCount64) through readiness, slot, job and fence: the one given, else from now.
    private static long Ceiling(long ceiling) => ceiling > 0 ? ceiling : Environment.TickCount64 + FrameGeneration.ExportCeilingMilliseconds;

    /// <summary>
    /// Waits (CPU) up to <paramref name="timeoutMilliseconds"/> for the worker to have RIFE loaded: paused frames and exports only. With
    /// <paramref name="whileAlive"/> (exports) the wait goes on while the worker's heartbeat advances (<see cref="KeepWaiting"/>), until
    /// <paramref name="ceiling"/> (the export frame's deadline, Environment.TickCount64; 0: <see cref="FrameGeneration.ExportCeilingMilliseconds"/> from now).
    /// </summary>
    public bool WaitReady(int timeoutMilliseconds, bool whileAlive = false, long ceiling = 0)
    {
        ceiling = Ceiling(ceiling);
        try
        {
            while (!Ready && _preparing is { } preparing && !Off)
            {
                if (preparing.Wait(timeoutMilliseconds))
                    return Succeeded(preparing) && !Off;
                if (!whileAlive || !KeepWaiting(ceiling))
                    return false;
            }

            return Ready;
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    /// <summary>
    /// True while an export may keep waiting on the worker: RIFE on, the worker's heartbeat within AiWorkerProtocol.HungAfterMilliseconds
    /// (a slow card or a first compile, not a hang), and <paramref name="ceiling"/> (Environment.TickCount64) not reached.
    /// </summary>
    private bool KeepWaiting(long ceiling) => !Off && Environment.TickCount64 < ceiling && Alive();

    // The worker's heartbeat within AiWorkerProtocol.HungAfterMilliseconds.
    private bool Alive() => _host.Heartbeat is var beat and > 0 && Environment.TickCount64 - beat <= AiWorkerProtocol.HungAfterMilliseconds;

    /// <summary>
    /// <see cref="WaitFinished"/> for an export: waits in windows of <paramref name="windowMilliseconds"/> for as long as the worker's
    /// heartbeat advances (<see cref="KeepWaiting"/>), instead of drawing the shader after one window, also while a job that answered Done
    /// still has its output fence to pass; false when the job failed, a later frame took the slot, the device was removed, the worker
    /// stopped answering or <paramref name="ceiling"/> (the export frame's deadline; 0: <see cref="FrameGeneration.ExportCeilingMilliseconds"/> from now) passed.
    /// </summary>
    public bool WaitFinishedWhileAlive(ulong frame, int windowMilliseconds, long ceiling = 0)
    {
        ceiling = Ceiling(ceiling);
        while (true)
        {
            if (WaitFinished(frame, windowMilliseconds))
                return true;
            var slot = RifeRingLayout.SlotOf(frame);
            if (frame == 0 || _slotFrames[slot] != frame || _jobs[slot] is not { } job || job.IsCompleted && !Succeeded(job) || _gpu.CaptureRemoval() < 0
                || !KeepWaiting(ceiling))
                return false;
        }
    }

    /// <summary>
    /// <see cref="Request"/> for a paused frame or an export: waits (CPU, at most <paramref name="timeoutMilliseconds"/>) for a slot that
    /// live requests still hold; 0 when none frees in time. With <paramref name="whileAlive"/> (exports) the wait and the job's own
    /// timeout run to <paramref name="ceiling"/> (the export frame's deadline; 0: <see cref="FrameGeneration.ExportCeilingMilliseconds"/> from now).
    /// </summary>
    public ulong RequestExact(CachedFrame from, CachedFrame to, float timestep, int timeoutMilliseconds, bool whileAlive = false, long ceiling = 0)
    {
        if (!from.HasPicture || !to.HasPicture)
            return 0;
        var deadline = Environment.TickCount64 + Math.Max(timeoutMilliseconds, 0);
        ceiling = Ceiling(ceiling);
        while (true)
        {
            if (Request(from, to, timestep, whileAlive ? Math.Max(ceiling - Environment.TickCount64, 1) : 0) is var frame and not 0)
                return frame;
            if (whileAlive && Environment.TickCount64 >= deadline && KeepWaiting(ceiling))
                deadline = Environment.TickCount64 + Math.Max(timeoutMilliseconds, 1);
            var slot = RifeRingLayout.SlotOf(_packed + 1);
            if (Off || _jobs[slot] is not { } holding || Environment.TickCount64 >= deadline)
                return 0;
            var remaining = (int)Math.Max(deadline - Environment.TickCount64, 1);
            if (holding.IsCompleted)
            {
                // A job the host gave up on keeps its slot until the worker passes its frame: wait on the output fence (the finished task
                // would return at once and spin); a removed device never passes it.
                if (!_output.Wait(_slotFrames[slot], remaining) && _gpu.CaptureRemoval() < 0)
                    return 0;
                continue;
            }

            try
            {
                holding.Wait(remaining);
            }
            catch (AggregateException)
            {
                // A failed job frees its slot too.
            }
        }
    }

    private uint Part(ulong offset, ulong bytes, string name)
    {
        var buffer = _heap.PlaceBuffer(offset, bytes, "HandPeg RIFE " + name);
        var uav = _gpu.Descriptors.AllocatePersistent();
        var desc = new UnorderedAccessViewDesc12
        {
            Format = Dxgi12Format.R32Typeless,
            ViewDimension = D3D12.UavDimensionBuffer,
            BufferNumElements = (uint)(bytes / 4),
            BufferFlags = D3D12.BufferUavFlagRaw,
        };
        _gpu.Device.CreateUnorderedAccessView(buffer, 0, &desc, _gpu.Descriptors.Cpu(uav));
        return uav;
    }

    /// <summary>
    /// Packs <paramref name="from"/> and <paramref name="to"/> into a free slot and posts their in-between at <paramref name="timestep"/>
    /// (0..1); the frame number to look for, or 0 when every slot is still busy (the caller draws the shader's in-between).
    /// <paramref name="withinMilliseconds"/>: an export's job timeout (what is left of its ceiling); 0, a live or paused frame's.
    /// </summary>
    public ulong Request(CachedFrame from, CachedFrame to, float timestep, long withinMilliseconds = 0)
    {
        if (Off || !from.HasPicture || !to.HasPicture)
            return 0;
        var frame = _packed + 1;
        var slot = RifeRingLayout.SlotOf(frame);
        // A slot is free once its last job has ended (done or failed); one the host gave up on (timed out) only once the worker has passed it.
        if (_jobs[slot] is { } held && (!held.IsCompleted || (held.IsCompletedSuccessfully && held.Result.Status == AiJobStatus.TimedOut && Finished < _slotFrames[slot])))
            return 0;
        _list.Begin();
        Pack(from, _parts[slot].A);
        Pack(to, _parts[slot].B);
        _list.Submit();
        AiTensorBridge.Signal(_gpu.BackgroundCompute, _input, frame);
        (_packed, _slotFrames[slot]) = (frame, frame);
        var job = new AiJobRequest(AiJobKind.Interpolate, AiModelId.Rife, Width: Layout.Width, Height: Layout.Height, Param0: Math.Clamp(timestep, 0, 1),
            Flags: Generation, RingFrame: (long)frame);
        var export = withinMilliseconds > 0;
        var running = _host.RunAsync(job, TimeSpan.FromMilliseconds(export ? withinMilliseconds : LiveJobMilliseconds));
        _jobs[slot] = running;
        _ = running.ContinueWith(done =>
        {
            // An export job out of time while the worker's heartbeat still advances is a slow card, not a failure.
            if (!Succeeded(done) && !(export && done is { IsCompletedSuccessfully: true, Result.Status: AiJobStatus.TimedOut } && Alive()))
                Interlocked.Increment(ref _failures);
        }, TaskScheduler.Default);
        return frame;
    }

    private static bool Succeeded(Task<AiJobResult>? job) => job is { IsCompletedSuccessfully: true, Result.Status: AiJobStatus.Done };

    /// <summary>
    /// True once <paramref name="frame"/>'s in-between is written: its job answered Done (a failed job never counts, even after a later
    /// frame passed the cumulative fence) and the output fence passed it, with no later frame in its slot.
    /// </summary>
    public bool Done(ulong frame)
    {
        var slot = RifeRingLayout.SlotOf(frame);
        return frame != 0 && _slotFrames[slot] == frame && Succeeded(_jobs[slot]) && Finished >= frame;
    }

    private void Pack(CachedFrame frame, uint part)
    {
        var flags = (frame.ChromaSrv != 0 ? 1u : 0) | (frame.Matrix == 2 ? 2u : 0) | (frame.FullRange ? 4u : 0) | (frame.Matrix == 4 ? 8u : 0);
        var indices = stackalloc uint[(int)Dx12RootSignatures.DrawIndexCount];
        new Span<uint>(indices, (int)Dx12RootSignatures.DrawIndexCount).Clear();
        (indices[0], indices[1], indices[2]) = (frame.LumaSrv, part, frame.ChromaSrv);
        (indices[4], indices[5], indices[6]) = ((uint)Layout.Width, (uint)Layout.Height, flags);
        Dispatch("CSAiPack", indices, (Layout.Width / 2 + 7) / 8, (Layout.Height + 7) / 8);
    }

    /// <summary>
    /// Waits (CPU) for <paramref name="frame"/>'s in-between: paused frames and exports only, never live playback. A job that answered
    /// Done has its output fence waited for too, within the same <paramref name="timeoutMilliseconds"/> (false on a removed device).
    /// </summary>
    public bool WaitFinished(ulong frame, int timeoutMilliseconds)
    {
        var slot = RifeRingLayout.SlotOf(frame);
        if (frame == 0 || _slotFrames[slot] != frame || _jobs[slot] is not { } job)
            return false;
        var deadline = Environment.TickCount64 + Math.Max(timeoutMilliseconds, 0);
        try
        {
            if (!job.Wait(timeoutMilliseconds) || !Succeeded(job))
                return false;
        }
        catch (AggregateException)
        {
            return false;
        }

        // The worker answers once it queued the fence's signal, which the GPU can pass later.
        if (!_output.Wait(frame, (int)Math.Clamp(deadline - Environment.TickCount64, 0, int.MaxValue)))
        {
            _gpu.CaptureRemoval();
            return false;
        }

        return Done(frame);
    }

    /// <summary>
    /// Writes <paramref name="frame"/>'s in-between into <paramref name="target"/> (RGBA16F with a UAV, the ring's size) and makes the
    /// Graphics queue wait for that dispatch; false, recording nothing, until the worker finished it or when a later frame took its slot.
    /// </summary>
    public bool Unpack(ulong frame, Dx12Texture target)
    {
        if (!Done(frame))
            return false;
        var slot = RifeRingLayout.SlotOf(frame);
        _gpu.BackgroundCompute.GpuWait(_output, frame);
        _list.Begin();
        target.Use(_list, Dx12Usage.UnorderedAccess);
        var indices = stackalloc uint[(int)Dx12RootSignatures.DrawIndexCount];
        new Span<uint>(indices, (int)Dx12RootSignatures.DrawIndexCount).Clear();
        (indices[0], indices[1], indices[4], indices[5]) = (_parts[slot].Output, target.Uav, (uint)Layout.Width, (uint)Layout.Height);
        Dispatch("CSRifeUnpack", indices, (Layout.Width + 7) / 8, (Layout.Height + 7) / 8);
        target.Use(_list, Dx12Usage.Common);
        var done = _list.Submit();
        _gpu.Graphics.GpuWait(_gpu.BackgroundCompute.Fence, done);
        return true;
    }

    private nint _packPso, _unpackPso;

    private void Dispatch(string entry, uint* indices, int x, int y)
    {
        var state = entry == "CSAiPack"
            ? (_packPso != 0 ? _packPso : _packPso = _gpu.Pipelines.Compute("CSAiPack|standard", "CSAiPack"))
            : entry == "CSRifeUnpack"
                ? (_unpackPso != 0 ? _unpackPso : _unpackPso = _gpu.Pipelines.Compute("CSRifeUnpack|standard", "CSRifeUnpack"))
                : _gpu.Pipelines.Compute(entry + "|standard", entry);
        _list.List.SetComputeRootSignature(_gpu.Pipelines.RootSignature);
        _list.List.SetPipelineState(state);
        _list.List.SetComputeRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, indices, 0);
        _list.Dispatch((uint)Math.Max(x, 1), (uint)Math.Max(y, 1));
    }

    public void Dispose()
    {
        if (!_gpu.BackgroundCompute.WaitIdle(2000) && _gpu.CaptureRemoval() >= 0)
        {
            GpuNativeBreadcrumbs.Mark("RifeBridge", "the background queue was busy at Dispose: the ring is kept");
            return;
        }

        foreach (var (a, b, output) in _parts)
        {
            foreach (var uav in (ReadOnlySpan<uint>)[a, b, output])
            {
                if (uav != 0)
                    _gpu.Descriptors.FreePersistent(uav);
            }
        }

        _list.Dispose();
        _heap.Dispose();
        foreach (var handle in (ReadOnlySpan<nint>)[_inputHandle, _outputHandle])
        {
            if (handle != 0)
                HandPegApp.Native.Kernel32.CloseHandle(handle);
        }

        (_inputHandle, _outputHandle) = (0, 0);
        _input.Dispose();
        _output.Dispose();
    }

    /// <summary>The compositor's AI worker for RIFE: placed on this compositor's adapter, its rings named after this compositor.</summary>
    public static AiWorkerHost HostFor(Dx12Device gpu, string baseName) =>
        new(frameOneShown: () => true, hardware: () => new AiHardware(-1, gpu.AdapterLuid, 0, false, RuntimeInformation.ProcessArchitecture == Architecture.Arm64),
            compositorBaseName: () => baseName);
}
