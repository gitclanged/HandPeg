using System.IO;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// RIFE frame generation for the compositor that started this worker (RifeBridge). An Interpolate job names the RIFE ring's frame
/// (RingFrame), its generation (Flags), its size (Width x Height) and the timestep (Param0). The ring is opened by name on this worker's
/// device on the compositor's adapter, and the session runs DirectML on that device and this handler's own compute queue (made once,
/// kept across ring generations), so the queue GPU-waits the input fence, the slot's Timestep part is filled, and FrameA / FrameB /
/// Timestep / Output (NCHW FP16, display gamma) bind as tensors without a copy (IO binding) before the queue signals the output fence
/// with the frame. A model whose signature or element types do not match the ring's buffers (or a processor session) goes through
/// staging instead: read-back and upload buffers and float arrays made once per layout, never per frame. Staged inputs bind by the
/// model's own signature: three inputs (frame, frame, timestep), two (the frames' six channels, timestep), or one (seven channels: both
/// frames and the timestep plane). Prepare warms the session at the ring's size (<see cref="Warm"/>), so frame 1 never pays the graph
/// compile. A ring generation that is gone answers StaleRing; no model, ModelMissing.
/// </summary>
internal sealed unsafe partial class RifeHandler : IAiJobHandler, IDisposable
{
    /// <summary>How long a job waits for the compositor to pack its frames.</summary>
    public const int PackedWithinMilliseconds = 2000;

    private OrtSession? _session;
    private Dx12Queue? _queue;
    private Dx12CommandList? _list;
    private Ring? _ring;
    private StagedInputs? _staging;
    private RifeRingLayout _warmed;

    // Set once IO binding failed for this session (a model whose shapes the ring's buffers do not fit): staging from then on.
    private bool _bindingFailed;

    // F41 (Pass 6.0B2): what was let go while the queue may still run its work (a ring of a gone generation, warm-up buffers after a
    // timeout), each with the queue's fence value after that work: released by SweepRetired once the fence passes it, never stranded.
    private readonly List<(ulong Fence, Action Release)> _retired = [];

    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.Interpolate];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        if (Unready(context) is { } refused)
            return refused;
        if (job.RingFrame <= 0 || job.Width < RifeRingLayout.Multiple || job.Height < RifeRingLayout.Multiple)
            return AiJobStatus.Failed;
        var layout = new RifeRingLayout(job.Width, job.Height);
        var session = Session(context);
        if (Open(context, job.Flags, layout) is not { } ring)
        {
            context.Say("RIFE ring generation " + job.Flags + " is gone.");
            return AiJobStatus.StaleRing;
        }

        // A CPU wait first, so the queue never holds a GPU-side wait that no signal ends (a compositor that died or skipped the frame).
        var frame = (ulong)job.RingFrame;
        if (!ring.Input.Wait(frame, PackedWithinMilliseconds))
            return AiJobStatus.TimedOut;

        // F37 / F6 / F8 (Pass 6.0B2): the input fence is cumulative, so a later frame's pack passes a skipped one: neither path reads or
        // signals a slot unless this generation's ring still owes this frame (output below it), its stamp table (AiSlotStamps beside the RIFE
        // heap, required) says the slot holds exactly this frame, and this handler has not taken it already.
        if (!RingHolds(context, ring, frame))
        {
            context.Say("RIFE frame " + frame + " was never packed in its slot, or was taken already.");
            return AiJobStatus.TimedOut;
        }

        var (slot, t) = (RifeRingLayout.SlotOf(frame), Math.Clamp(float.IsFinite(job.Param0) ? job.Param0 : 0.5f, 0, 1));

        // F8: claimed before either path records or reads anything, so a retry after a timeout never reads (or acknowledges) it twice.
        ring.Claim(slot, frame);
        if (Bindable(session) && !_bindingFailed)
        {
            try
            {
                return ring.RunBound(session, slot, t, frame) ? AiJobStatus.Done : AiJobStatus.TimedOut;
            }
            catch (InvalidOperationException ex) when (ex is not ProviderUnavailableException)
            {
                _bindingFailed = true;
                context.Say("RIFE stages its frames: " + ex.Message);
            }
        }

        var staging = Staged(session, layout);
        ring.ReadFrames(slot, frame, staging.A, staging.B);
        staging.SetTimestep(t);
        var outputs = session.Run(staging.Tensors);
        if (outputs.Length == 0 || outputs[0].Data.Length < staging.Planes)
        {
            context.Say("RIFE returned no picture of the ring's size.");
            return AiJobStatus.Failed;
        }

        ring.WriteOutput(slot, outputs[0].Data.AsSpan(0, staging.Planes), frame);
        return AiJobStatus.Done;
    }

    /// <summary>
    /// Prepare's RIFE step: makes the session (on this handler's queue) and runs it once at <paramref name="width"/> x <paramref name="height"/>
    /// so DirectML compiles before frame 1; Done only once it is ready (a size under 32 is Failed: nothing was warmed).
    /// </summary>
    internal AiJobStatus Warm(AiWorkerContext context, int width, int height)
    {
        if (Unready(context) is { } refused)
            return refused;
        if (width < RifeRingLayout.Multiple || height < RifeRingLayout.Multiple)
            return AiJobStatus.Failed;
        var session = Session(context);
        var layout = new RifeRingLayout(width, height);
        if (_warmed == layout)
            return AiJobStatus.Done;

        // F40: a session the ring binds zero-copy warms on device buffers: the seven FP32 staging planes it never uses (~221 MiB at 4K)
        // are neither made nor kept. A model whose shapes the buffers do not fit stages from then on, as Run does.
        if (Bindable(session) && !_bindingFailed)
        {
            try
            {
                SweepRetired();
                if (!WarmBound(context, session, layout))
                {
                    context.Say("RIFE's warm-up run did not finish.");
                    return AiJobStatus.TimedOut;
                }

                (_warmed, _staging) = (layout, null);
                return AiJobStatus.Done;
            }
            catch (InvalidOperationException ex) when (ex is not ProviderUnavailableException)
            {
                _bindingFailed = true;
                context.Say("RIFE stages its frames: " + ex.Message);
            }
        }

        var staging = Staged(session, layout);
        staging.SetTimestep(0.5f);
        var outputs = session.Run(staging.Tensors);
        if (outputs.Length == 0 || outputs[0].Data.Length < staging.Planes)
        {
            context.Say("RIFE returned no picture of the ring's size.");
            return AiJobStatus.Failed;
        }

        _warmed = layout;
        return AiJobStatus.Done;
    }

    // F40: one bound run at the layout on transient device buffers (FrameA, FrameB, Timestep, Output; their contents do not matter to the
    // compile), so DirectML compiles before frame 1. They go once the queue is idle, else onto the retirement list. False on a timeout.
    private bool WarmBound(AiWorkerContext context, OrtSession session, RifeRingLayout layout)
    {
        var queue = Queue(context);
        var (w, h) = ((long)layout.Width, (long)layout.Height);
        var buffers = new nint[4];
        var tensors = new (nint Value, nint Allocation)[4];
        var finished = false;
        try
        {
            ReadOnlySpan<ulong> sizes = [layout.FrameBytes, layout.FrameBytes, layout.TimestepBytes, layout.OutputBytes];
            for (var i = 0; i < buffers.Length; i++)
            {
                Com.Check(context.Device.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone,
                    D3D12.Buffer(sizes[i], D3D12.ResourceFlagAllowUnorderedAccess), D3D12.StateCommon, null, out var buffer), "CreateCommittedResource (RIFE warm-up)");
                buffers[i] = buffer;
            }

            tensors[0] = OrtSession.Wrap(buffers[0], [1, 3, h, w], OrtSession.TensorFloat16);
            tensors[1] = OrtSession.Wrap(buffers[1], [1, 3, h, w], OrtSession.TensorFloat16);
            tensors[2] = OrtSession.Wrap(buffers[2], [1, 1, h, w], OrtSession.TensorFloat16);
            tensors[3] = OrtSession.Wrap(buffers[3], [1, 3, h, w], OrtSession.TensorFloat16);
            session.RunBound([(session.Inputs[0], tensors[0].Value), (session.Inputs[1], tensors[1].Value), (session.Inputs[2], tensors[2].Value)],
                [(session.Outputs[0], tensors[3].Value)]);
            finished = queue.WaitIdle(PackedWithinMilliseconds);
            return finished;
        }
        finally
        {
            void Release()
            {
                foreach (var tensor in tensors)
                    OrtSession.Unwrap(tensor);
                for (var i = 0; i < buffers.Length; i++)
                    Com.Release(ref buffers[i]);
            }

            if (finished)
                Release();
            else
                Retire(queue, Release);
        }
    }

    // F41: releases what the queue may still use once its work is done: now when it already is (or the device is gone, which runs nothing
    // more, as Ring.Dispose lets go then), else onto the retirement list with the queue's fence value after that work.
    private void Retire(Dx12Queue queue, Action release)
    {
        ulong fence;
        try
        {
            fence = queue.Signal();
            if (queue.IsDone(fence))
            {
                release();
                return;
            }
        }
        catch (GpuException)
        {
            // F9: only a removed device proves its earlier work will never run; any other signal failure keeps it quarantined (the
            // process's exit releases it) rather than freeing what the queue may still use. F18: SweepRetired signals again for it.
            if (Removed())
            {
                release();
                return;
            }

            fence = ulong.MaxValue;
        }

        _retired.Add((fence, release));
    }

    // F9: true once the handler's device is confirmed removed (its queues run nothing more).
    private bool Removed() => _queueDevice is { } device && device.CaptureRemoval() < 0;

    // F41: releases every retired entry whose fence value the queue has passed (each job, Warm and Dispose sweep). F18: an entry whose
    // retirement signal failed (ulong.MaxValue, never reached) takes the value of a signal that succeeds now (the queue runs in order, so it
    // marks that earlier work done too), and a queue confirmed idle (<paramref name="idle"/>: WaitIdle passed) releases every entry.
    private void SweepRetired(bool idle = false)
    {
        if (_queue is not { } queue)
            return;
        ulong renewed = 0;
        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            if (!idle && _retired[i].Fence == ulong.MaxValue)
            {
                if (renewed == 0)
                {
                    try
                    {
                        renewed = queue.Signal();
                    }
                    catch (GpuException)
                    {
                        renewed = ulong.MaxValue; // still failing: kept quarantined, tried again next sweep
                    }
                }

                _retired[i] = (renewed, _retired[i].Release);
            }

            bool done;
            try
            {
                done = idle || queue.IsDone(_retired[i].Fence);
            }
            catch (GpuException)
            {
                done = Removed(); // F9: a removed device runs nothing more; another failure keeps the entry quarantined
            }

            if (!done)
                continue;
            var release = _retired[i].Release;
            _retired.RemoveAt(i);
            release();
        }
    }

    private AiJobStatus? Unready(AiWorkerContext context)
    {
        if (!context.ZeroCopy)
        {
            context.Say("RIFE runs on the compositor's adapter.");
            return AiJobStatus.Unsupported;
        }

        // Skip per-frame filesystem FileInfo check once the RIFE session is already loaded.
        if (_session is null && !AiModels.Installed(AiModelId.Rife))
        {
            context.Say("RIFE is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        return null;
    }

    /// <summary>True when the ring's placed buffers bind as the model's tensors: on this queue, frame, frame, timestep and one output, all FP16.</summary>
    internal static bool Bindable(OrtSession session) =>
        session.OnQueue && session.Inputs.Count == 3 && session.InputTypes.All(type => type == OrtSession.TensorFloat16)
        && session.Outputs.Count == 1 && session.OutputTypes.Count == 1 && session.OutputTypes[0] == OrtSession.TensorFloat16;

    // The session, made once: DirectML on this handler's queue on the ring's device; DirectML on the adapter (staging) when DirectML.dll
    // cannot make a device there; the processor for a processor placement.
    private OrtSession Session(AiWorkerContext context)
    {
        if (_session is { } kept)
            return kept;
        var path = Path.Combine(AiModels.Folder, AiModels.Of(AiModelId.Rife).Files[0].Name);
        if (context.Arguments.Provider != AiExecutionProvider.DirectML)
        {
            _session = OrtSession.Create(path, AiExecutionProvider.Cpu, Adapter(context));
            context.MarkLoaded(AiModelId.Rife);
            return _session;
        }

        var queue = Queue(context);
        try
        {
            _session = OrtSession.Create(path, AiExecutionProvider.DirectML, Adapter(context), context.Device.DevicePointer, queue.Pointer);
        }
        catch (ProviderUnavailableException ex)
        {
            context.Say("RIFE stages its frames: " + ex.Message);
            _session = OrtSession.Create(path, AiExecutionProvider.DirectML, Adapter(context));
        }

        context.MarkLoaded(AiModelId.Rife);
        return _session;
    }

    private Dx12Queue Queue(AiWorkerContext context)
    {
        if (_queue is { } kept)
            return kept;
        var queue = Dx12Queue.Create(context.Device, D3D12.CommandListCompute, high: false, "AI worker RIFE");
        try
        {
            _list = Dx12CommandList.Create(context.Device, queue, "AI worker RIFE");
        }
        catch
        {
            queue.Dispose();
            throw;
        }

        _queueDevice = context.Device;
        return _queue = queue;
    }

    // The device the handler's queue runs on (F9: removal is checked on it), set with the queue.
    private Dx12Device? _queueDevice;

    // F6: the compositor's per-slot frame stamps for the current RIFE ring generation (null where the compositor publishes none).
    private AiSlotStamps? _ringStamps;

    // F6 / F8: the ring of this generation still owes the frame (its output fence below it), the handler has not claimed it in its slot, and
    // the generation's stamp table (required: opened again here should the ring have come first) says the slot holds exactly that frame.
    private bool RingHolds(AiWorkerContext context, Ring ring, ulong frame)
    {
        var slot = RifeRingLayout.SlotOf(frame);
        if (ring.Output.Completed >= frame || ring.Claimed(slot) == frame)
            return false;
        _ringStamps ??= AiSlotStamps.Open(AiWorkerProtocol.RifeRingHeap(context.Arguments.CompositorBaseName, ring.Generation));
        return _ringStamps is { } stamps && stamps.Frame(slot) == frame;
    }

    // The staging arrays for the session's signature at the layout, made again only when either changes.
    private StagedInputs Staged(OrtSession session, RifeRingLayout layout) =>
        _staging is { } kept && kept.Layout == layout && ReferenceEquals(kept.Session, session) ? kept : _staging = new StagedInputs(session, layout);

    private static int Adapter(AiWorkerContext context) =>
        GpuAdapters.All.FirstOrDefault(a => a.Luid == context.Arguments.Luid && context.Arguments.Luid != 0)?.Index ?? Math.Max(context.Arguments.AdapterIndex, 0);

    private Ring? Open(AiWorkerContext context, int generation, RifeRingLayout layout)
    {
        SweepRetired();
        if (_ring is { } kept && kept.Generation == generation && kept.Layout == layout)
            return kept;

        // F41: the ring of a gone generation (or size) is fence-retired: released once the queue passed its work, even after a timed-out
        // job left that work in flight (it was stranded, buffers, heap, fences and bound tensors, for the process's life).
        if (_ring is { } old)
        {
            _ring = null;
            Retire(Queue(context), old.Release);
        }

        _ring = Ring.Open(context.Device, context.Arguments.CompositorBaseName, generation, layout, Queue(context), _list!);
        _ringStamps?.Dispose();
        _ringStamps = _ring is null ? null : AiSlotStamps.Open(AiWorkerProtocol.RifeRingHeap(context.Arguments.CompositorBaseName, generation));
        return _ring;
    }

    public void Dispose()
    {
        // The ring waits for the queue, then unwraps its bound tensors; the session holds its own references to the queue.
        _ring?.Dispose();
        _ring = null;
        _ringStamps?.Dispose();
        _ringStamps = null;

        // F41 / F18: what was retired goes once the queue is idle, every entry (a queue that does not go idle keeps each one its fence has
        // not passed to the process's exit).
        var idle = false;
        if (_retired.Count > 0 && _queue is { } busy)
            idle = busy.WaitIdle(2000);
        SweepRetired(idle);
        _staging = null;
        _session?.Dispose();
        _session = null;
        // A queue that does not go idle (a removed device) is left to the process's exit, as the ring's buffers are.
        if (_queue is { } queue && queue.WaitIdle(2000))
        {
            _list?.Dispose();
            queue.Dispose();
        }

        (_list, _queue) = (null, null);
    }
}
