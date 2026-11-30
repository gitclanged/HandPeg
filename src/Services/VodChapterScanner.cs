using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models.Timeline;

namespace HandPegApp.Services;

/// <summary>What a scan covers: a source's media range and how it maps onto the Sequence (a clip's start, in-point and speed).</summary>
public sealed record VodScanSource(string Path, double MediaFrom, double MediaTo, double SequenceStart, double Speed = 1, int AudioTrack = 0)
{
    /// <summary>The Sequence time of media time <paramref name="media"/>.</summary>
    public double ToSequence(double media) => SequenceStart + (media - MediaFrom) / (Speed > 0 ? Speed : 1);

    /// <summary>The scan's end on the Sequence.</summary>
    public double SequenceEnd => ToSequence(MediaTo);
}

/// <summary>A finished scan: its samples (Sequence seconds), which embedding they carry, and the chapters built from them.</summary>
public sealed record VodScanResult(IReadOnlyList<VodSample> Samples, VodEmbeddingKind Kind, IReadOnlyList<TimelineChapter> Chapters, double End);

/// <summary>
/// Pass 6.0.4: the VOD chapterizer's scan, off the UI thread. Sample times come from the file's own keyframe index (NativeKeyFrames; one
/// every <see cref="Spacing"/> seconds, 2-15 s), each keyframe is decoded at 180 px tall by Media Foundation (MfPoster: serialized, on a
/// BelowNormal thread, nothing resident), its cues are read (VodFrameAnalyzer), batches of eight go to the AI worker for MobileCLIP-S0
/// embeddings (VodEmbed; installed on first use like every AI model, AiDownloads), and the audio's peaks (Media Foundation, the Remove Dead
/// Air reader) give each sample its loudness. Without the worker or the model the deterministic descriptor is used; the descriptor is kept
/// beside each embedding so a worker lost mid-scan falls back without decoding again. Like the --idle-indexer, it waits while the editor
/// plays, exports, holds background work or the user paused it (IdleIndexerEnvironment). No frame is kept after its sample is made.
/// </summary>
public sealed class VodChapterScanner(IdleIndexerEnvironment? environment = null)
{
    /// <summary>The decoded keyframe height (320 x 180 for 16:9).</summary>
    public const int FrameHeight = 180;

    /// <summary>At most this many samples per scan (a long VOD samples more sparsely, up to 15 s apart).</summary>
    public const int MostSamples = 720;

    /// <summary>
    /// Maximum MobileCLIP frames per VodEmbed job for a decoded <paramref name="width"/> x <paramref name="height"/> BGRA frame so
    /// ultrawide (&gt; 2.02:1) 180p frames never exceed <see cref="AiControlLayout.PayloadWindowBytes"/>. Pure.
    /// </summary>
    public static int FramesPerJob(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return 1;
        var frameBytes = (long)width * height * 4;
        return (int)Math.Clamp(AiControlLayout.PayloadWindowBytes / frameBytes, 1, AiControlLayout.VodFramesPerJob);
    }

    private readonly IdleIndexerEnvironment _environment = environment ?? new IdleIndexerEnvironment();

    /// <summary>Use the AI worker for embeddings (false: the descriptor alone; the goldens' path).</summary>
    public bool UseAiWorker { get; init; } = true;

    /// <summary>The seconds between samples for a range of <paramref name="seconds"/>: MostSamples over it, kept within 2-15 s. Pure.</summary>
    public static double Spacing(double seconds) => Math.Clamp(seconds / MostSamples, 2, 15);

    /// <summary>
    /// Sample times in [<paramref name="from"/>, <paramref name="to"/>): keyframes at least <see cref="Spacing"/> apart (a gap in the index is
    /// filled at that spacing), or a uniform grid without an index. Pure.
    /// </summary>
    public static List<double> SampleTimes(double[]? keyframes, double from, double to)
    {
        var spacing = Spacing(to - from);
        var times = new List<double>();
        var last = double.NegativeInfinity;
        foreach (var key in keyframes ?? [])
        {
            if (key < from - 1e-6 || key >= to)
                continue;
            while (key - last > 2 * spacing && last + spacing < to && double.IsFinite(last))
                times.Add(last += spacing);
            if (key - last >= spacing - 1e-6)
                times.Add(last = key);
        }

        if (times.Count == 0)
            last = from - spacing;
        for (var t = last + spacing; t < to - 1e-6; t += spacing)
            times.Add(t);
        return times;
    }

    /// <summary>
    /// Scans <paramref name="source"/> and builds its chapters with <paramref name="references"/>. <paramref name="progress"/> gets 0-1.
    /// Cancellation throws OperationCanceledException.
    /// </summary>
    public async Task<VodScanResult> ScanAsync(VodScanSource source, IReadOnlyList<VodGameReference>? references, IProgress<double>? progress, CancellationToken cancel)
    {
        var times = SampleTimes(NativeKeyFrames.Read(source.Path), source.MediaFrom, source.MediaTo);
        var loudness = await LoudnessAsync(source, times, cancel).ConfigureAwait(false);
        var analyzer = new VodFrameAnalyzer();
        var samples = new List<VodSample>(times.Count);
        var descriptors = new List<float[]>(times.Count);
        var batch = new List<(int Index, byte[] Pixels, int Width, int Height)>();
        var kind = UseAiWorker && AppSettings.Current.AiWorkerEnabled ? VodEmbeddingKind.MobileClip : VodEmbeddingKind.Descriptor;
        for (var i = 0; i < times.Count; i++)
        {
            await WhileBusyAsync(cancel).ConfigureAwait(false);
            if (await FrameAsync(source.Path, times[i], cancel).ConfigureAwait(false) is not { } frame)
                continue;
            var sample = analyzer.Analyze(source.ToSequence(times[i]), frame.Pixels, frame.Width, frame.Height, null, loudness[i]);
            descriptors.Add(sample.Embedding);
            samples.Add(sample);
            if (kind == VodEmbeddingKind.MobileClip)
            {
                // Batches share a frame size (a source never changes it, but a decoder may round differently once).
                if (batch.Count > 0 && (batch[0].Width != frame.Width || batch[0].Height != frame.Height))
                    kind = await EmbedAsync(samples, batch, cancel).ConfigureAwait(false);
                if (kind == VodEmbeddingKind.MobileClip)
                {
                    batch.Add((samples.Count - 1, frame.Pixels, frame.Width, frame.Height));
                    if (batch.Count >= FramesPerJob(frame.Width, frame.Height))
                        kind = await EmbedAsync(samples, batch, cancel).ConfigureAwait(false);
                }
            }

            progress?.Report((i + 1.0) / Math.Max(times.Count, 1));
        }

        if (kind == VodEmbeddingKind.MobileClip && batch.Count > 0)
            kind = await EmbedAsync(samples, batch, cancel).ConfigureAwait(false);

        // A failed batch anywhere: every sample goes back to its descriptor (one kind per scan).
        if (kind == VodEmbeddingKind.Descriptor)
        {
            for (var i = 0; i < samples.Count; i++)
                samples[i] = samples[i] with { Embedding = descriptors[i] };
        }

        var end = source.SequenceEnd;
        return new VodScanResult(samples, kind, VodChapterizer.Build(samples, end, kind, null, references, source.SequenceStart), end);
    }

    /// <summary>One keyframe's embedding for "Teach This Game" (the kind the scan of that source would use); null when it cannot be decoded.</summary>
    public async Task<(float[] Embedding, VodEmbeddingKind Kind)?> EmbedOneAsync(string path, double media, CancellationToken cancel)
    {
        if (await FrameAsync(path, media, cancel).ConfigureAwait(false) is not { } frame)
            return null;
        if (UseAiWorker && AppSettings.Current.AiWorkerEnabled && VodEmbedding.Fits(1, frame.Width, frame.Height))
        {
            var answer = await AiDownloads.RunInstallingAsync(AiWorkerHost.Shared, AiModelId.MobileClip,
                new AiJobRequest(AiJobKind.VodEmbed, AiModelId.MobileClip, 0, frame.Width, frame.Height, Param0: 1, Input: frame.Pixels), Within, cancel).ConfigureAwait(false);
            if (answer.Status == AiJobStatus.Done && answer.Output.Length >= VodEmbedding.Dimensions * sizeof(float))
                return (MemoryMarshal.Cast<byte, float>(answer.Output.Span)[..VodEmbedding.Dimensions].ToArray(), VodEmbeddingKind.MobileClip);
        }

        return (VodFrameAnalyzer.Describe(frame.Pixels, frame.Width, frame.Height), VodEmbeddingKind.Descriptor);
    }

    // A batch's wait: the first one may install the model and ONNX Runtime (AiDownloads) and load the session.
    private static readonly TimeSpan Within = TimeSpan.FromMinutes(3);

    // Embeds the batch into its samples; Descriptor (the scan's fallback) when the worker, the model or the job fails. The batch is emptied.
    private static async Task<VodEmbeddingKind> EmbedAsync(List<VodSample> samples, List<(int Index, byte[] Pixels, int Width, int Height)> batch, CancellationToken cancel)
    {
        var (width, height, count) = (batch[0].Width, batch[0].Height, batch.Count);
        try
        {
            if (!VodEmbedding.Fits(count, width, height))
                return VodEmbeddingKind.Descriptor;
            var input = new byte[count * VodEmbedding.FrameBytes(width, height)];
            for (var i = 0; i < count; i++)
                batch[i].Pixels.CopyTo(input, i * VodEmbedding.FrameBytes(width, height));
            var job = new AiJobRequest(AiJobKind.VodEmbed, AiModelId.MobileClip, 0, width, height, Param0: count, Input: input);
            cancel.ThrowIfCancellationRequested();
            var answer = await AiDownloads.RunInstallingAsync(AiWorkerHost.Shared, AiModelId.MobileClip, job, Within, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (answer.Status != AiJobStatus.Done || answer.Output.Length < count * VodEmbedding.Dimensions * sizeof(float))
            {
                AppLog.Write("VOD chapters: MobileCLIP embeddings unavailable (" + answer.Status + "); the frame descriptor is used");
                return VodEmbeddingKind.Descriptor;
            }

            var floats = MemoryMarshal.Cast<byte, float>(answer.Output.Span);
            for (var i = 0; i < count; i++)
                samples[batch[i].Index] = samples[batch[i].Index] with { Embedding = floats.Slice(i * VodEmbedding.Dimensions, VodEmbedding.Dimensions).ToArray() };
            return VodEmbeddingKind.MobileClip;
        }
        finally
        {
            batch.Clear();
        }
    }

    // Waits while the editor plays, exports, holds background work or the user paused idle work (the idle indexer's guards).
    private async Task WhileBusyAsync(CancellationToken cancel)
    {
        while (_environment.IsPlaying() || _environment.IsExporting() || _environment.IsBackgroundHeld() || _environment.IsUserPaused())
            await Task.Delay(250, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
    }

    // The keyframe nearest media time `at`, 180 px tall, as tightly packed BGRA; null when Media Foundation cannot decode it.
    private static async Task<(byte[] Pixels, int Width, int Height)?> FrameAsync(string path, double at, CancellationToken cancel)
    {
        if (await MfPoster.DecodeAsync(path, at, FrameHeight, cancel).ConfigureAwait(false) is not { } picture)
            return null;
        // MfPoster's pictures are frozen Bgr32 (BGRA byte order, alpha unused): copied as they are, no converter made on this thread.
        var (width, height) = (picture.PixelWidth, picture.PixelHeight);
        if (width <= 0 || height <= 0 || picture.Format != PixelFormats.Bgr32 && picture.Format != PixelFormats.Bgra32)
            return null;
        var pixels = new byte[width * height * 4];
        picture.CopyPixels(pixels, width * 4, 0);
        return (pixels, width, height);
    }

    // Each sample's loudness (0-1 between the scan's 10th and 90th percentile) from the file's peaks; NaN for all without sound.
    private static async Task<double[]> LoudnessAsync(VodScanSource source, List<double> times, CancellationToken cancel)
    {
        var levels = new double[times.Count];
        Array.Fill(levels, double.NaN);
        if (source.AudioTrack < 0 || times.Count == 0)
            return levels;
        WaveformData? peaks;
        try
        {
            peaks = await Waveforms.PeaksOfAsync(source.Path, source.AudioTrack, cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLog.WriteOnce("vod-loudness", "VOD chapters: the sound's peaks could not be read; matches are found from the picture alone", ex);
            return levels;
        }

        if (peaks is null)
            return levels;
        var half = Spacing(source.MediaTo - source.MediaFrom) / 2;
        return NormalizeLoudness(peaks, times, half);
    }

    /// <summary>
    /// Computes normalized 0..1 loudness per sample time from <paramref name="peaks"/> using 0..1 length fractions (time / duration,
    /// guarded for duration &gt; 0). Returns all NaN when peaks carry no duration. Pure.
    /// </summary>
    internal static double[] NormalizeLoudness(WaveformData peaks, IReadOnlyList<double> times, double halfWindowSeconds)
    {
        var levels = new double[times.Count];
        Array.Fill(levels, double.NaN);
        var duration = peaks.Seconds;
        if (times.Count == 0 || !(duration > 0) || !double.IsFinite(duration))
            return levels;

        var raw = new double[times.Count];
        for (var i = 0; i < times.Count; i++)
        {
            var t = times[i];
            var fromFrac = Math.Clamp((t - halfWindowSeconds) / duration, 0, 1);
            var toFrac = Math.Clamp((t + halfWindowSeconds) / duration, 0, 1);
            var range = peaks.Range(fromFrac, toFrac);
            raw[i] = (double)(range.High - range.Low) / 2;
        }

        var sorted = raw.Order().ToArray();
        var (low, high) = (sorted[(int)(0.1 * (sorted.Length - 1))], sorted[(int)(0.9 * (sorted.Length - 1))]);
        for (var i = 0; i < raw.Length; i++)
            levels[i] = high - low > 1e-6 ? Math.Clamp((raw[i] - low) / (high - low), 0, 1) : 0.5;
        return levels;
    }
}

/// <summary>
/// Pass 6.0.4 "Teach This Game": taught reference frames (Styles\vod-references.json, beside the Game Presets). Each names a game, its
/// Game Preset and whether it shows a match or a lobby; scans use them to name games, suggest presets and sharpen match boundaries.
/// </summary>
public static class VodReferenceStore
{
    /// <summary>At most this many references are kept (the oldest go first).</summary>
    public const int MostReferences = 256;

    public static string DefaultPath => Path.Combine(AppPaths.Styles, "vod-references.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    /// <summary>The references in <paramref name="path"/> (default <see cref="DefaultPath"/>); none when it is missing or unreadable.</summary>
    public static List<VodGameReference> Load(string? path = null)
    {
        try
        {
            var file = path ?? DefaultPath;
            return File.Exists(file) ? JsonSerializer.Deserialize<List<VodGameReference>>(File.ReadAllText(file), Options)?.Where(r => r.Embedding is { Length: > 0 }).ToList() ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.WriteOnce("vod-references-load", "VOD chapters: the taught references could not be read", ex);
            return [];
        }
    }

    /// <summary>Adds <paramref name="reference"/> (the oldest go past <see cref="MostReferences"/>) and saves; false when it could not be saved.</summary>
    public static bool Add(VodGameReference reference, string? path = null)
    {
        var all = Load(path);
        all.Add(reference);
        if (all.Count > MostReferences)
            all.RemoveRange(0, all.Count - MostReferences);
        try
        {
            var file = path ?? DefaultPath;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            AtomicFile.WriteAllText(file, JsonSerializer.Serialize(all, Options), durable: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.WriteOnce("vod-references-save", "VOD chapters: a taught reference could not be saved", ex);
            return false;
        }
    }
}
