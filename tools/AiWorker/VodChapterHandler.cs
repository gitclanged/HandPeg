using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// Pass 6.0.4 VodEmbed: MobileCLIP-S0 image embeddings for the VOD chapterizer. Param0 frames of Width x Height BGRA come packed in the
/// payload (VodEmbedding.Fits); each is preprocessed (VodEmbedding.Preprocess), the batch runs once, and Dimensions L2-normalized float32
/// per frame are written back in frame order. ModelMissing until the model is downloaded (the editor's scanner then keeps its
/// deterministic descriptor). The session (12 MB) stays loaded for the rest of the scan and goes with the worker (Dispose).
/// </summary>
internal sealed class VodChapterHandler : IAiJobHandler, IDisposable
{
    private OrtSession? _session;

    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.VodEmbed];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var frames = float.IsFinite(job.Param0) ? (int)job.Param0 : 0;
        if (!VodEmbedding.Fits(frames, job.Width, job.Height) || job.InputBytes < frames * VodEmbedding.FrameBytes(job.Width, job.Height))
            return AiJobStatus.Failed;
        if (!AiModels.Installed(AiModelId.MobileClip))
        {
            context.Say("MobileCLIP-S0 is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        if (!OnnxRuntime.TryLoad(out var message))
        {
            context.Say(message);
            return AiJobStatus.ModelMissing;
        }

        var session = Session(context);
        if (session.Inputs.Count == 0)
        {
            context.Say("MobileCLIP-S0 has no model inputs.");
            return AiJobStatus.Failed;
        }

        var pixels = new float[frames * VodEmbedding.FrameFloats];
        var frameBytes = VodEmbedding.FrameBytes(job.Width, job.Height);
        for (var i = 0; i < frames; i++)
            VodEmbedding.Preprocess(window.Slice(i * frameBytes, frameBytes), job.Width, job.Height, pixels.AsSpan(i * VodEmbedding.FrameFloats, VodEmbedding.FrameFloats));

        var outputs = session.Run([new OrtTensor(session.Inputs[0], [frames, 3, VodEmbedding.Side, VodEmbedding.Side], pixels)]);
        if (outputs.Length == 0)
        {
            context.Say("MobileCLIP-S0 returned no outputs.");
            return AiJobStatus.Failed;
        }

        var embeds = outputs.FirstOrDefault(o => o.Name.Contains("image_embeds", StringComparison.OrdinalIgnoreCase)) ?? outputs[0];
        if (embeds.Data.Length < frames * VodEmbedding.Dimensions)
        {
            context.Say("MobileCLIP-S0 returned " + embeds.Data.Length + " values for " + frames + " frames.");
            return AiJobStatus.Failed;
        }

        var stride = embeds.Data.Length / frames;
        var output = MemoryMarshal.Cast<byte, float>(window[..(frames * VodEmbedding.Dimensions * sizeof(float))]);
        for (var i = 0; i < frames; i++)
        {
            var row = output.Slice(i * VodEmbedding.Dimensions, VodEmbedding.Dimensions);
            embeds.Data.AsSpan(i * stride, VodEmbedding.Dimensions).CopyTo(row);
            VodEmbedding.Normalize(row);
        }

        context.MarkLoaded(AiModelId.MobileClip);
        job.OutputBytes = frames * VodEmbedding.Dimensions * sizeof(float);
        return AiJobStatus.Done;
    }

    private OrtSession Session(AiWorkerContext context)
    {
        if (_session is { } made)
            return made;
        var args = context.Arguments;
        var provider = args.Provider == AiExecutionProvider.DirectML ? AiExecutionProvider.DirectML : AiExecutionProvider.Cpu;
        var adapter = args.Luid != 0
            ? GpuAdapters.All.FirstOrDefault(a => a.Luid == args.Luid)?.Index ?? -1
            : args.AdapterIndex;
        var path = Path.Combine(AiModels.Folder, AiModels.Of(AiModelId.MobileClip).Files[0].Name);
        return _session = OrtSession.Create(path, provider, adapter);
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
    }
}
