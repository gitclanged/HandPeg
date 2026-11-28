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

        var (slot, t) = (RifeRingLayout.SlotOf(frame), Math.Clamp(float.IsFinite(job.Param0) ? job.Param0 : 0.5f, 0, 1));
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
    /// so DirectML compiles before frame 1; Done only once it is ready (a size under 32 makes the session without the warm run).
    /// </summary>
    internal AiJobStatus Warm(AiWorkerContext context, int width, int height)
    {
        if (Unready(context) is { } refused)
            return refused;
        var session = Session(context);
        if (width < RifeRingLayout.Multiple || height < RifeRingLayout.Multiple)
            return AiJobStatus.Done;
        var layout = new RifeRingLayout(width, height);
        if (_warmed == layout)
            return AiJobStatus.Done;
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

    private static AiJobStatus? Unready(AiWorkerContext context)
    {
        if (!context.ZeroCopy)
        {
            context.Say("RIFE runs on the compositor's adapter.");
            return AiJobStatus.Unsupported;
        }

        if (!AiModels.Installed(AiModelId.Rife))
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
            return _session = OrtSession.Create(path, AiExecutionProvider.Cpu, Adapter(context));
        var queue = Queue(context);
        try
        {
            return _session = OrtSession.Create(path, AiExecutionProvider.DirectML, Adapter(context), context.Device.DevicePointer, queue.Pointer);
        }
        catch (ProviderUnavailableException ex)
        {
            context.Say("RIFE stages its frames: " + ex.Message);
            return _session = OrtSession.Create(path, AiExecutionProvider.DirectML, Adapter(context));
        }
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

        return _queue = queue;
    }

    // The staging arrays for the session's signature at the layout, made again only when either changes.
    private StagedInputs Staged(OrtSession session, RifeRingLayout layout) =>
        _staging is { } kept && kept.Layout == layout && ReferenceEquals(kept.Session, session) ? kept : _staging = new StagedInputs(session, layout);

    private static int Adapter(AiWorkerContext context) =>
        GpuAdapters.All.FirstOrDefault(a => a.Luid == context.Arguments.Luid && context.Arguments.Luid != 0)?.Index ?? Math.Max(context.Arguments.AdapterIndex, 0);

    private Ring? Open(AiWorkerContext context, int generation, RifeRingLayout layout)
    {
        if (_ring is { } kept && kept.Generation == generation && kept.Layout == layout)
            return kept;
        _ring?.Dispose();
        _ring = Ring.Open(context.Device, context.Arguments.CompositorBaseName, generation, layout, Queue(context), _list!);
        return _ring;
    }

    public void Dispose()
    {
        // The ring waits for the queue, then unwraps its bound tensors; the session holds its own references to the queue.
        _ring?.Dispose();
        _ring = null;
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
