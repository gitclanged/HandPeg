using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Services.Audio;

/// <summary>
/// Whisper on the NPU through HandPeg.AiWorker.exe (Pass 6.0B): Transcribe jobs of 16 kHz mono PCM16 (at most a payload window, 60 s) whose
/// words come back as UTF-8 lines "start end text" in clip seconds. <see cref="Available"/> is what CaptionGenerator's NPU choice asks: an
/// NPU, AI on, the Whisper model and ONNX Runtime downloaded, and a worker that answered a probe without refusing (asked once, off the
/// UI thread, by <see cref="ProbeAsync"/>); until then captions keep whisper.cpp on the graphics card or the processor.
/// </summary>
internal static class AiWhisper
{
    /// <summary>The sample rate Whisper takes.</summary>
    public const int SampleRate = 16_000;

    /// <summary>The longest stretch one job carries (a payload window of PCM16).</summary>
    public static double MostSeconds => AiControlLayout.PayloadWindowBytes / 2.0 / SampleRate;

    private static int _probe; // 0 not asked, 1 asking, 2 the worker transcribes, -1 it refused

    /// <summary>True when NPU captions can run here (see the class summary).</summary>
    public static bool Available =>
        Volatile.Read(ref _probe) == 2 && Installed && DxCore.Npus().Count > 0;

    /// <summary>The model, the runtime and AI on (what the probe needs before it asks the worker).</summary>
    public static bool Installed =>
        AppSettings.Current.AiWorkerEnabled && AiModels.Installed(AiModelId.Whisper) && File.Exists(Path.Combine(AiModels.RuntimeFolder, "onnxruntime.dll"));

    /// <summary>
    /// Asks the worker once (an empty Transcribe) whether it transcribes; <see cref="Available"/> follows the answer. Without an NPU or
    /// with AI off nothing is asked (no worker is started for it). On first use the model and runtime are installed in the background
    /// (AiDownloads, the thread pool) and the probe follows once they are there; this run keeps whisper.cpp, never waiting on a download.
    /// </summary>
    public static async Task ProbeAsync()
    {
        if (!AppSettings.Current.AiWorkerEnabled || DxCore.Npus().Count == 0)
            return;
        if (!Installed)
        {
            Faults.Forget(InstallThenProbeAsync(), nameof(InstallThenProbeAsync));
            return;
        }

        if (Interlocked.CompareExchange(ref _probe, 1, 0) != 0)
            return;
        var answer = await AiWorkerHost.Shared.RunAsync(new AiJobRequest(AiJobKind.Transcribe, AiModelId.Whisper), TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        Volatile.Write(ref _probe, answer.Status == AiJobStatus.Done ? 2 : -1);
        AppLog.Write(answer.Status == AiJobStatus.Done ? "Auto-Captions: Whisper runs on the NPU in the AI worker." : $"Auto-Captions: the AI worker does not transcribe ({answer.Status}: {answer.Message}).");
    }

    // First use on an NPU: Whisper and ONNX Runtime installed (shared with an install already running), then the probe.
    private static async Task InstallThenProbeAsync()
    {
        if (await AiDownloads.EnsureAsync(AiModelId.Whisper).ConfigureAwait(false) && Installed)
            await ProbeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Transcribes <paramref name="pcm16"/> (16 kHz mono) whose first sample is at <paramref name="startSeconds"/>; the words, or null when
    /// the worker refused or failed (the caller keeps whisper.cpp).
    /// </summary>
    public static async Task<List<CaptionWord>?> TranscribeAsync(ReadOnlyMemory<short> pcm16, double startSeconds, CancellationToken cancel = default)
    {
        if (pcm16.Length == 0 || pcm16.Length * 2 > AiControlLayout.PayloadWindowBytes)
            return null;
        var bytes = MemoryMarshal.AsBytes(pcm16.Span).ToArray();
        var result = await AiWorkerHost.Shared.RunAsync(new AiJobRequest(AiJobKind.Transcribe, AiModelId.Whisper, Param0: (float)startSeconds, Input: bytes),
            TimeSpan.FromSeconds(Math.Max(30, pcm16.Length / (double)SampleRate * 4)), cancel).ConfigureAwait(false);
        return result.Status == AiJobStatus.Done ? ParseWords(Encoding.UTF8.GetString(result.Output.Span)) : null;
    }

    /// <summary>The worker's answer: one word per line, "start end text" in seconds; lines that cannot be read are skipped.</summary>
    internal static List<CaptionWord> ParseWords(string text)
    {
        var words = new List<CaptionWord>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var start)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var end) && double.IsFinite(start) && end >= start)
            {
                words.Add(new CaptionWord(parts[2], start, end));
            }
        }

        return words;
    }
}
