using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

// ----- Job handlers -----
//
// One class per family of AiJobKind, found by AiWorkerService (a public parameterless constructor and IAiJobHandler). Each model's
// handler (segmentation, RIFE, DeepFilterNet3, Whisper) is a file of its own; a kind without one answers Unsupported, and the editor's
// caller keeps its native path. Handlers run on the job loop's thread, one job at a time, and write outputs before returning the status.

/// <summary>Serves some kinds of job.</summary>
internal interface IAiJobHandler
{
    IReadOnlyList<AiJobKind> Kinds { get; }

    /// <summary>Runs <paramref name="job"/> (inputs and outputs in <paramref name="window"/>; OutputBytes for what it wrote) and returns its final status.</summary>
    AiJobStatus Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window);
}

/// <summary>What handlers share: the arguments, the header's message, the D3D12 device (made on first need) and the open AI ring.</summary>
internal sealed unsafe class AiWorkerContext(AiWorkerArguments arguments, AiControlHeader* header, WaitHandle parent) : IDisposable
{
    private Dx12Device? _device;
    private AiWorkerEndpoint? _ring;
    private (int Generation, AiRingLayout Layout) _ringKey;

    public AiWorkerArguments Arguments { get; } = arguments;

    /// <summary>Every handler of the worker (AiWorkerService sets it): Prepare finds the one that warms its model.</summary>
    public IReadOnlyCollection<IAiJobHandler> Handlers { get; set; } = [];

    public T? Handler<T>() where T : class, IAiJobHandler => Handlers.OfType<T>().FirstOrDefault();

    /// <summary>Signalled once the editor's process has ended (long waits end early with it).</summary>
    public WaitHandle Parent { get; } = parent;

    /// <summary>True when frames reach this worker through the shared VRAM rings (a GPU placement); else through the payload.</summary>
    public bool ZeroCopy => _zeroCopy ??= Arguments.Provider == AiExecutionProvider.DirectML
        && (Arguments.Luid == 0 ? Arguments.AdapterIndex < 0 : !HandPegApp.Compositor.Native.DxCore.Npus().Any(npu => npu.Luid == Arguments.Luid));

    private bool? _zeroCopy;

    /// <summary>Records <paramref name="model"/> in <see cref="AiControlHeader.LoadedModels"/> so the editor skips VRAM fit telemetry once loaded.</summary>
    public void MarkLoaded(AiModelId model)
    {
        var bit = (int)model;
        if (bit is > 0 and < 31)
            Interlocked.Or(ref header->LoadedModels, 1 << bit);
    }

    /// <summary>Writes the header's message (UTF-16, cut to fit, NUL-terminated).</summary>
    public void Say(string message)
    {
        var text = message.AsSpan(0, Math.Min(message.Length, AiControlLayout.MessageChars - 1));
        var target = new Span<char>(header->Message, AiControlLayout.MessageChars);
        text.CopyTo(target);
        target[text.Length] = '\0';
    }

    /// <summary>The D3D12 device on the placement's adapter (the compositor's for Auto), made on first need.</summary>
    public Dx12Device Device => _device ??= Dx12Device.Create(new Dx12DeviceOptions
    {
        Luid = Arguments.Luid,
        AdapterIndex = Arguments.Luid == 0 ? Arguments.AdapterIndex : -1,
        AllowWarp = true,
        PipelineCacheFolder = "",
    });

    /// <summary>
    /// The compositor's AI ring of <paramref name="generation"/> at <paramref name="layout"/>, opened by name on first use; null when it is
    /// not there (a generation the compositor has remade since: the job is stale).
    /// </summary>
    public AiWorkerEndpoint? Ring(int generation, AiRingLayout layout)
    {
        if (_ring is not null && _ringKey == (generation, layout))
            return _ring;
        ReleaseRing();
        var compositor = Arguments.CompositorBaseName;
        _ring = AiWorkerEndpoint.Open(Device, CompositorProtocol.AiRingHeap(compositor, generation), CompositorProtocol.AiInputFence(compositor, generation),
            CompositorProtocol.AiOutputFence(compositor, generation), layout);
        _ringKey = (generation, layout);
        return _ring;
    }

    public void ReleaseRing()
    {
        _ring?.Dispose();
        _ring = null;
    }

    public void Dispose()
    {
        ReleaseRing();
        _device?.Dispose();
        _device = null;
    }
}

/// <summary>Ping: a round trip without a model. Param0 holds it that many milliseconds (at most a minute): the AiWorker golden's long job.</summary>
internal sealed class PingHandler : IAiJobHandler
{
    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.Ping];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var hold = (int)Math.Clamp(float.IsFinite(job.Param0) ? job.Param0 : 0, 0, 60_000);
        if (hold > 0)
            context.Parent.WaitOne(hold);
        return AiJobStatus.Done;
    }
}

/// <summary>
/// RingFrame: the shared AI ring's frame RingFrame on the ring generation in Flags (Width x Height its layout), run once the compositor
/// has packed it (AiWorkerEndpoint.RunWhenPacked) and signalled on the ring's output fence. Without a depth or matte model loaded the
/// stand-in kernel writes the outputs (the bridge's contract values). StaleRing when that generation's ring is not there.
/// </summary>
internal sealed class RingFrameHandler : IAiJobHandler
{
    /// <summary>How long a job waits for the compositor to pack its frame.</summary>
    public const int PackedWithinMilliseconds = 2000;

    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.RingFrame];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        if (!context.ZeroCopy)
        {
            context.Say("Frames reach this placement through system memory, not the shared ring.");
            return AiJobStatus.Unsupported;
        }

        if (job.RingFrame <= 0 || job.Width <= 0 || job.Height <= 0)
            return AiJobStatus.Failed;
        if (context.Ring(job.Flags, new AiRingLayout(job.Width, job.Height)) is not { } ring)
        {
            context.Say("Ring generation " + job.Flags + " is gone.");
            return AiJobStatus.StaleRing;
        }

        if (!ring.RunWhenPacked((ulong)job.RingFrame, PackedWithinMilliseconds))
        {
            context.Say("Frame " + job.RingFrame + " was never packed.");
            return AiJobStatus.TimedOut;
        }

        return ring.WaitIdle(PackedWithinMilliseconds) ? AiJobStatus.Done : AiJobStatus.TimedOut;
    }
}

/// <summary>
/// Prepare: ONNX Runtime loaded from deps\onnxruntime and the model's files present (both optional downloads on first use, made by the
/// editor). ModelMissing, with the reason in the header's message, until both are there. RIFE answers Done only once its session is
/// made and warmed at Width x Height (RifeHandler.Warm).
/// </summary>
internal sealed class PrepareHandler : IAiJobHandler
{
    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.Prepare];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var model = Enum.IsDefined((AiModelId)job.Model) ? (AiModelId)job.Model : AiModelId.None;
        if (model != AiModelId.None && !AiModels.Installed(model))
        {
            context.Say(AiModels.Of(model).Label + " is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        if (!OnnxRuntime.TryLoad(out var message))
        {
            context.Say(message);
            return AiJobStatus.ModelMissing;
        }

        // RIFE: its session is made and compiled at the ring's size now, so frame 1 never pays the graph compile (F20).
        if (model == AiModelId.Rife)
        {
            if (context.Handler<RifeHandler>() is not { } rife)
                return AiJobStatus.Unsupported;
            if (rife.Warm(context, job.Width, job.Height) is var warmed and not AiJobStatus.Done)
                return warmed;
        }

        context.Say(model == AiModelId.None ? message : message + ": " + AiModels.Of(model).Label + " is ready.");
        return AiJobStatus.Done;
    }
}

/// <summary>Trim: lets go of the AI ring until next use. EvictEmbeddings is SegmentationHandler's alone (it owns the embeddings).</summary>
internal sealed class HousekeepingHandler : IAiJobHandler
{
    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.Trim];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        context.ReleaseRing();
        return AiJobStatus.Done;
    }
}
