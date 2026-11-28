using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services.Audio;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// VoiceStart / VoiceStop: Studio Voice's DeepFilterNet3 over the editor's voice rings (AiVoiceModel; the mapping's name in the payload,
/// the sample rate in Param0). The rings are opened and checked here, but DeepFilterNet3 needs about 40 ms of look-ahead and Studio Voice's
/// chain allows 10.7 ms (StudioVoiceEffect.Latency), so no block could come back in time: until the chain is fed ahead of the mixer the
/// answer is Unsupported (ModelMissing without the model) and the editor keeps the native chain.
/// </summary>
internal sealed class VoiceHandler : IAiJobHandler
{
    /// <summary>DeepFilterNet3's own delay in samples at 48 kHz (a 960-sample frame, a 480 hop and two frames of look-ahead).</summary>
    public const int ModelDelay = 960 + 2 * 480;

    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.VoiceStart, AiJobKind.VoiceStop];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        if ((AiJobKind)job.Kind == AiJobKind.VoiceStop)
            return AiJobStatus.Done;
        var name = Encoding.UTF8.GetString(window[..Math.Clamp(job.InputBytes, 0, 256)]);
        if (!name.StartsWith(AiVoiceModel.RingsBase, StringComparison.Ordinal) || name.AsSpan().IndexOfAny(" \t\r\n\"") >= 0)
            return AiJobStatus.Failed;
        try
        {
            using var rings = MemoryMappedFile.OpenExisting(name);
        }
        catch (FileNotFoundException)
        {
            return AiJobStatus.Failed;
        }

        if (!AiModels.Installed(AiModelId.DeepFilterNet3))
        {
            context.Say("DeepFilterNet3 is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        // ModelDelay is well over StudioVoiceEffect.Latency: no cleaned block could reach the mixer in time.
        context.Say("DeepFilterNet3 needs " + ModelDelay + " samples of look-ahead; Studio Voice allows " + StudioVoiceEffect.Latency + ".");
        return AiJobStatus.Unsupported;
    }
}

/// <summary>
/// Transcribe: Whisper over 16 kHz mono PCM16 in the payload (Param0 its clip start). The catalog's Whisper pack has the encoder and the
/// decoder but no tokenizer, so token ids cannot become words yet: Unsupported (ModelMissing without the model), and captions keep
/// whisper.cpp (AiWhisper.Available stays false). An empty job is the editor's probe and gets the same answer.
/// </summary>
internal sealed class TranscribeHandler : IAiJobHandler
{
    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.Transcribe];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        if (!AiModels.Installed(AiModelId.Whisper))
        {
            context.Say("Whisper is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        context.Say("The Whisper pack has no tokenizer yet.");
        return AiJobStatus.Unsupported;
    }
}
