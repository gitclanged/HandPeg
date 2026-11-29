using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services.Audio;

namespace HandPegApp.Services;

// ----- Pass 6.0C: Demucs v4 overlap-add DSP, resampling, IEEE-float WAV I/O & AudioStemService -----
//
// Sample-accurate 4-stem audio separation pipeline:
//   1. Decode exact clip audio slice via HandPeg's AudioDecoder (MF -> FFmpeg -> silence).
//   2. Resample to HTDemucs v4's native 44.1 kHz via Lanczos-3 windowed sinc (pass-through if 44.1 kHz).
//   3. Stream fixed-size overlapping chunks over a single ~14 MB named MemoryMappedFile to HandPeg.AiWorker.exe
//      (DemucsHandler), staying well within the worker's 30 s per-job watchdog and supporting live cancellation.
//   4. Reconstruct all four stems via strictly positive normalized overlap-add (exact partition of unity).
//   5. Resample back to source/project sample rate with exact sample-count preservation and atomic float32 WAV output.

/// <summary>Overlap-add window envelope shape.</summary>
public enum DemucsWindowKind
{
    /// <summary>Demucs v4 triangular ramp raised to <see cref="DemucsSeparationOptions.TransitionPower"/>.</summary>
    TriangularPower = 0,

    /// <summary>Raised-cosine (Hann) envelope with a small positive floor to avoid edge singularities.</summary>
    RaisedCosine = 1,
}

/// <summary>Sample-accurate descriptor for one chunk in an overlap-add schedule.</summary>
public readonly record struct DemucsChunkDescriptor(int Index, long StartSample, int ValidSamples, int PaddedSamples);

/// <summary>Configuration for HTDemucs v4 chunked overlap-add separation.</summary>
public sealed record DemucsSeparationOptions
{
    /// <summary>Chunk length in stereo frames at model sample rate (default: 343,980 = 7.8 s at 44.1 kHz).</summary>
    public int ChunkSamples { get; init; } = DemucsSpec.DefaultChunkSamples;

    /// <summary>Fractional overlap between adjacent chunks in [0, 0.75] (default: 0.25).</summary>
    public double OverlapRatio { get; init; } = DemucsSpec.DefaultOverlapRatio;

    /// <summary>Exponent applied to the triangular overlap-add ramp (default: 1.0).</summary>
    public float TransitionPower { get; init; } = DemucsSpec.DefaultTransitionPower;

    /// <summary>Overlap-add weighting curve.</summary>
    public DemucsWindowKind WindowKind { get; init; } = DemucsWindowKind.TriangularPower;

    /// <summary>Target output WAV sample rate; 0 preserves the source clip's decoded sample rate.</summary>
    public int OutputSampleRate { get; init; }

    /// <summary>Prefer DirectML GPU acceleration when available in HandPeg.AiWorker.</summary>
    public bool PreferDirectMl { get; init; } = true;

    /// <summary>Allow automatic fallback to CPU ONNX execution if DirectML is unavailable or rejects the graph.</summary>
    public bool AllowCpuFallback { get; init; } = true;

    /// <summary>Optional explicit HTDemucs v4 ONNX model file path.</summary>
    public string? ModelPathOverride { get; init; }

    /// <summary>Optional output folder for stem WAV files; defaults to <see cref="AudioStemService.StemCacheFolder"/>.</summary>
    public string? OutputDirectory { get; init; }

    /// <summary>Per-chunk timeout when waiting on HandPeg.AiWorker.</summary>
    public TimeSpan ChunkTimeout { get; init; } = TimeSpan.FromSeconds(28);
}

/// <summary>
/// Progress update emitted during decode, chunked inference, and stem write. <paramref name="Backend"/> (Pass 6.0C) is the AI backend
/// the running job's worker session reports ("CUDA", "DirectML", "QNN", "CPU"), empty until the first chunk names it.
/// </summary>
public readonly record struct DemucsProgress(int CompletedChunks, int TotalChunks, double Fraction, string Stage, string Backend = "");

/// <summary>Energy conservation and waveform reconstruction error metrics for 4-stem overlap-add verification.</summary>
public readonly record struct DemucsReconstructionMetrics(
    float MaxAbsError,
    double RmsError,
    double InputEnergy,
    double ReconstructedEnergy,
    double EnergyRatio,
    double SnrDb);

/// <summary>In-memory 4-stem stereo float32 PCM buffers in canonical <see cref="AudioStemKind"/> order.</summary>
public sealed class DemucsStemBuffers
{
    public DemucsStemBuffers(int sampleRate, float[][] leftByStem, float[][] rightByStem)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (leftByStem.Length != AudioStemCatalog.StemCount || rightByStem.Length != AudioStemCatalog.StemCount)
            throw new ArgumentException("Expected exactly 4 stem channels.", nameof(leftByStem));

        var expected = leftByStem[0].Length;
        for (var s = 0; s < AudioStemCatalog.StemCount; s++)
        {
            if (leftByStem[s].Length != expected || rightByStem[s].Length != expected)
                throw new ArgumentException("All stems and stereo channels must share the exact same sample count.");
        }

        SampleRate = sampleRate;
        SampleCount = expected;
        LeftByStem = leftByStem;
        RightByStem = rightByStem;
    }

    public int SampleRate { get; }
    public int SampleCount { get; }
    public float[][] LeftByStem { get; }
    public float[][] RightByStem { get; }

    public (float[] Left, float[] Right) GetStem(AudioStemKind kind) => (LeftByStem[(int)kind], RightByStem[(int)kind]);
}

/// <summary>Completed separation result returned by <see cref="AudioStemService"/>.</summary>
public sealed record DemucsSeparationResult(AudioStemGroup Group, bool FromCache, string ExecutionProvider, TimeSpan Elapsed);

/// <summary>
/// Sample-accurate chunked overlap-add engine for HTDemucs v4. Guarantees exact partition-of-unity weighting
/// across every sample (including first/last sample and chunk seams) so linear/masking stems conserve energy.
/// </summary>
public static class DemucsOverlapAdd
{
    private const float WeightFloor = 1e-5f;

    /// <summary>
    /// Builds a gapless, sample-accurate chunk schedule covering [0, <paramref name="totalSamples"/>).
    /// When <paramref name="totalSamples"/> exceeds <paramref name="chunkSamples"/>, the final chunk aligns to
    /// <c>totalSamples - chunkSamples</c> so there is zero trailing zero-padding boundary artifact.
    /// </summary>
    public static IReadOnlyList<DemucsChunkDescriptor> BuildPlan(long totalSamples, int chunkSamples, double overlapRatio)
    {
        if (totalSamples < 0)
            throw new ArgumentOutOfRangeException(nameof(totalSamples));
        if (chunkSamples < 16)
            throw new ArgumentOutOfRangeException(nameof(chunkSamples), "ChunkSamples must be at least 16.");
        if (!double.IsFinite(overlapRatio) || overlapRatio < 0 || overlapRatio > 0.75)
            throw new ArgumentOutOfRangeException(nameof(overlapRatio), "OverlapRatio must be in [0, 0.75].");

        if (totalSamples == 0)
            return [];

        if (totalSamples <= chunkSamples)
            return [new DemucsChunkDescriptor(0, 0, (int)totalSamples, chunkSamples)];

        var stride = Math.Max(1, (int)Math.Round(chunkSamples * (1.0 - overlapRatio), MidpointRounding.AwayFromZero));
        var plan = new List<DemucsChunkDescriptor>();
        long offset = 0;
        var index = 0;
        while (offset + chunkSamples < totalSamples)
        {
            plan.Add(new DemucsChunkDescriptor(index++, offset, chunkSamples, chunkSamples));
            offset += stride;
        }

        // Final aligned tail chunk: full real-audio context with >= overlapRatio overlap against the prior chunk.
        var tailStart = totalSamples - chunkSamples;
        if (plan.Count == 0 || plan[^1].StartSample != tailStart)
            plan.Add(new DemucsChunkDescriptor(index, tailStart, chunkSamples, chunkSamples));

        return plan;
    }

    /// <summary>Builds a strictly positive symmetric overlap-add weighting window of length <paramref name="chunkSamples"/>.</summary>
    public static float[] BuildWindow(int chunkSamples, DemucsWindowKind kind, float transitionPower = DemucsSpec.DefaultTransitionPower)
    {
        if (chunkSamples < 16)
            throw new ArgumentOutOfRangeException(nameof(chunkSamples));
        if (!float.IsFinite(transitionPower) || transitionPower <= 0)
            throw new ArgumentOutOfRangeException(nameof(transitionPower));

        var window = new float[chunkSamples];
        var half = chunkSamples * 0.5f;
        for (var i = 0; i < chunkSamples; i++)
        {
            float w;
            if (kind == DemucsWindowKind.RaisedCosine)
            {
                w = 0.5f * (1f - MathF.Cos(2f * MathF.PI * (i + 0.5f) / chunkSamples));
            }
            else
            {
                var ramp = Math.Min(i + 1, chunkSamples - i) / half;
                w = MathF.Pow(Math.Clamp(ramp, 0f, 1f), transitionPower);
            }

            window[i] = MathF.Max(w, WeightFloor);
        }

        return window;
    }

    /// <summary>
    /// Extracts one stereo chunk into planar float32 layout <c>[2, chunk.PaddedSamples]</c>.
    /// For short clips (<c>ValidSamples &lt; PaddedSamples</c>), applies mirror-reflection padding past the clip end
    /// to suppress edge transients; padded samples are discarded during overlap-add accumulation.
    /// </summary>
    public static void ExtractChunkPlanar(
        ReadOnlySpan<float> inputLeft,
        ReadOnlySpan<float> inputRight,
        DemucsChunkDescriptor chunk,
        Span<float> destinationPlanar)
    {
        var padded = chunk.PaddedSamples;
        var valid = chunk.ValidSamples;
        if (destinationPlanar.Length < DemucsSpec.Channels * padded)
            throw new ArgumentException("Destination planar buffer is too small.", nameof(destinationPlanar));

        var start = checked((int)chunk.StartSample);
        var dstL = destinationPlanar[..padded];
        var dstR = destinationPlanar.Slice(padded, padded);

        inputLeft.Slice(start, valid).CopyTo(dstL);
        inputRight.Slice(start, valid).CopyTo(dstR);

        if (valid < padded)
        {
            if (valid == 0)
            {
                dstL.Clear();
                dstR.Clear();
            }
            else
            {
                for (var i = valid; i < padded; i++)
                {
                    var reflected = ReflectIndex(i, valid);
                    dstL[i] = dstL[reflected];
                    dstR[i] = dstR[reflected];
                }
            }
        }
    }

    /// <summary>
    /// Runs synchronous chunked overlap-add separation using <paramref name="inferChunk"/>
    /// (maps planar stereo <c>[2 * chunkSamples]</c> to canonical 4-stem planar <c>[4 * 2 * chunkSamples]</c>).
    /// </summary>
    public static DemucsStemBuffers Separate(
        ReadOnlySpan<float> inputLeft,
        ReadOnlySpan<float> inputRight,
        int sampleRate,
        DemucsSeparationOptions options,
        Func<ReadOnlyMemory<float>, int, CancellationToken, float[]> inferChunk,
        IProgress<DemucsProgress>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(inferChunk);
        if (inputLeft.Length != inputRight.Length)
            throw new ArgumentException("Left and right channels must have identical sample counts.");

        var totalSamples = inputLeft.Length;
        var accL = AllocateStemArrays(totalSamples);
        var accR = AllocateStemArrays(totalSamples);
        if (totalSamples == 0)
            return new DemucsStemBuffers(sampleRate, accL, accR);

        var plan = BuildPlan(totalSamples, options.ChunkSamples, options.OverlapRatio);
        var window = BuildWindow(options.ChunkSamples, options.WindowKind, options.TransitionPower);
        var weightSum = new float[totalSamples];
        var chunkIn = new float[DemucsSpec.Channels * options.ChunkSamples];

        for (var c = 0; c < plan.Count; c++)
        {
            cancel.ThrowIfCancellationRequested();
            var chunk = plan[c];
            ExtractChunkPlanar(inputLeft, inputRight, chunk, chunkIn);
            var chunkOut = inferChunk(chunkIn, chunk.PaddedSamples, cancel);
            cancel.ThrowIfCancellationRequested();
            AccumulateChunk(chunkOut, chunk, window, accL, accR, weightSum);

            var done = c + 1;
            progress?.Report(new DemucsProgress(done, plan.Count, (double)done / plan.Count, "Separating"));
        }

        Normalize(accL, accR, weightSum);
        return new DemucsStemBuffers(sampleRate, accL, accR);
    }

    /// <summary>
    /// Runs asynchronous chunked overlap-add separation (used by <see cref="AudioStemService"/> over <see cref="IAiWorkerHost"/>).
    /// </summary>
    public static async Task<DemucsStemBuffers> SeparateAsync(
        ReadOnlyMemory<float> inputLeft,
        ReadOnlyMemory<float> inputRight,
        int sampleRate,
        DemucsSeparationOptions options,
        Func<ReadOnlyMemory<float>, int, CancellationToken, Task<float[]>> inferChunkAsync,
        IProgress<DemucsProgress>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(inferChunkAsync);
        if (inputLeft.Length != inputRight.Length)
            throw new ArgumentException("Left and right channels must have identical sample counts.");

        var totalSamples = inputLeft.Length;
        var accL = AllocateStemArrays(totalSamples);
        var accR = AllocateStemArrays(totalSamples);
        if (totalSamples == 0)
            return new DemucsStemBuffers(sampleRate, accL, accR);

        var plan = BuildPlan(totalSamples, options.ChunkSamples, options.OverlapRatio);
        var window = BuildWindow(options.ChunkSamples, options.WindowKind, options.TransitionPower);
        var weightSum = new float[totalSamples];
        var chunkIn = new float[DemucsSpec.Channels * options.ChunkSamples];

        for (var c = 0; c < plan.Count; c++)
        {
            cancel.ThrowIfCancellationRequested();
            var chunk = plan[c];
            ExtractChunkPlanar(inputLeft.Span, inputRight.Span, chunk, chunkIn);
            var chunkOut = await inferChunkAsync(chunkIn, chunk.PaddedSamples, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            AccumulateChunk(chunkOut, chunk, window, accL, accR, weightSum);

            var done = c + 1;
            progress?.Report(new DemucsProgress(done, plan.Count, (double)done / plan.Count, "Separating"));
        }

        Normalize(accL, accR, weightSum);
        return new DemucsStemBuffers(sampleRate, accL, accR);
    }

    /// <summary>
    /// Measures energy conservation and sample-by-sample reconstruction accuracy when summing the 4 stems back to a stereo mix.
    /// </summary>
    public static DemucsReconstructionMetrics MeasureReconstruction(
        ReadOnlySpan<float> mixLeft,
        ReadOnlySpan<float> mixRight,
        DemucsStemBuffers stems)
    {
        ArgumentNullException.ThrowIfNull(stems);
        if (mixLeft.Length != mixRight.Length || mixLeft.Length != stems.SampleCount)
            throw new ArgumentException("Mix and stem buffers must have identical sample counts.");

        var n = mixLeft.Length;
        float maxAbsError = 0;
        double sumSqError = 0, inputEnergy = 0, reconEnergy = 0;
        for (var i = 0; i < n; i++)
        {
            float recL = 0, recR = 0;
            for (var s = 0; s < AudioStemCatalog.StemCount; s++)
            {
                recL += stems.LeftByStem[s][i];
                recR += stems.RightByStem[s][i];
            }

            var mL = mixLeft[i];
            var mR = mixRight[i];
            var eL = recL - mL;
            var eR = recR - mR;
            var aL = MathF.Abs(eL);
            var aR = MathF.Abs(eR);
            if (aL > maxAbsError) maxAbsError = aL;
            if (aR > maxAbsError) maxAbsError = aR;

            sumSqError += (double)eL * eL + (double)eR * eR;
            inputEnergy += (double)mL * mL + (double)mR * mR;
            reconEnergy += (double)recL * recL + (double)recR * recR;
        }

        var totalValues = Math.Max(1L, (long)n * DemucsSpec.Channels);
        var rmsError = Math.Sqrt(sumSqError / totalValues);
        var energyRatio = inputEnergy > 0 ? reconEnergy / inputEnergy : (reconEnergy == 0 ? 1.0 : double.PositiveInfinity);
        var snrDb = sumSqError > 0 && inputEnergy > 0
            ? 10.0 * Math.Log10(inputEnergy / sumSqError)
            : (sumSqError == 0 ? double.PositiveInfinity : double.NegativeInfinity);
        return new DemucsReconstructionMetrics(maxAbsError, rmsError, inputEnergy, reconEnergy, energyRatio, snrDb);
    }

    internal static void AccumulateChunk(
        ReadOnlySpan<float> chunkOutPlanar,
        DemucsChunkDescriptor chunk,
        ReadOnlySpan<float> window,
        float[][] accL,
        float[][] accR,
        Span<float> weightSum)
    {
        var padded = chunk.PaddedSamples;
        var valid = chunk.ValidSamples;
        var expected = DemucsSpec.StemCount * DemucsSpec.Channels * padded;
        if (chunkOutPlanar.Length < expected)
            throw new InvalidDataException($"Demucs chunk output has {chunkOutPlanar.Length} floats; expected {expected}.");

        var start = checked((int)chunk.StartSample);
        var stemStride = DemucsSpec.Channels * padded;
        for (var i = 0; i < valid; i++)
        {
            var w = window[i];
            var dst = start + i;
            weightSum[dst] += w;
            for (var s = 0; s < DemucsSpec.StemCount; s++)
            {
                var baseIdx = s * stemStride;
                accL[s][dst] += chunkOutPlanar[baseIdx + i] * w;
                accR[s][dst] += chunkOutPlanar[baseIdx + padded + i] * w;
            }
        }
    }

    internal static void Normalize(float[][] accL, float[][] accR, ReadOnlySpan<float> weightSum)
    {
        var total = weightSum.Length;
        for (var i = 0; i < total; i++)
        {
            var inv = weightSum[i] > 0 ? 1f / weightSum[i] : 0f;
            for (var s = 0; s < DemucsSpec.StemCount; s++)
            {
                accL[s][i] *= inv;
                accR[s][i] *= inv;
            }
        }
    }

    private static float[][] AllocateStemArrays(int totalSamples)
    {
        var arrays = new float[AudioStemCatalog.StemCount][];
        for (var s = 0; s < AudioStemCatalog.StemCount; s++)
            arrays[s] = new float[totalSamples];
        return arrays;
    }

    private static int ReflectIndex(int index, int length)
    {
        if (length <= 1)
            return 0;
        var period = 2 * (length - 1);
        var m = index % period;
        if (m < 0)
            m += period;
        return m < length ? m : period - m;
    }
}

/// <summary>
/// High-precision Lanczos-3 (6-tap windowed sinc) stereo resampler for 48 kHz &lt;-&gt; 44.1 kHz conversion
/// with exact target sample count preservation and zero phase drift.
/// </summary>
public static class DemucsResampler
{
    private const int Radius = 3;

    public static (float[] Left, float[] Right) ResampleStereo(
        ReadOnlySpan<float> left,
        ReadOnlySpan<float> right,
        int sourceRate,
        int targetRate,
        int? exactTargetSamples = null)
    {
        if (left.Length != right.Length)
            throw new ArgumentException("Left and right channels must have identical length.");
        if (sourceRate <= 0 || targetRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceRate), "Sample rates must be positive.");

        var srcLen = left.Length;
        var dstLen = exactTargetSamples ?? (srcLen == 0 ? 0 : Math.Max(1, (int)Math.Round(srcLen * (double)targetRate / sourceRate, MidpointRounding.AwayFromZero)));
        if (dstLen == 0 || srcLen == 0)
            return (new float[dstLen], new float[dstLen]);

        if (sourceRate == targetRate && dstLen == srcLen)
            return (left.ToArray(), right.ToArray());

        var outL = new float[dstLen];
        var outR = new float[dstLen];
        var ratio = (double)sourceRate / targetRate;
        var filterScale = ratio > 1.0 ? 1.0 / ratio : 1.0; // low-pass anti-alias cutoff when downsampling
        var support = Radius / filterScale;

        for (var i = 0; i < dstLen; i++)
        {
            var center = (i + 0.5) * ratio - 0.5;
            var first = (int)Math.Ceiling(center - support);
            var last = (int)Math.Floor(center + support);
            double sumL = 0, sumR = 0, sumW = 0;

            for (var k = first; k <= last; k++)
            {
                var x = (center - k) * filterScale;
                var w = Lanczos(x);
                if (w == 0)
                    continue;
                var clamped = Math.Clamp(k, 0, srcLen - 1);
                sumL += left[clamped] * w;
                sumR += right[clamped] * w;
                sumW += w;
            }

            if (sumW != 0)
            {
                outL[i] = (float)(sumL / sumW);
                outR[i] = (float)(sumR / sumW);
            }
            else
            {
                var nearest = Math.Clamp((int)Math.Round(center), 0, srcLen - 1);
                outL[i] = left[nearest];
                outR[i] = right[nearest];
            }
        }

        return (outL, outR);
    }

    private static double Lanczos(double x)
    {
        var ax = Math.Abs(x);
        if (ax >= Radius)
            return 0;
        if (ax < 1e-9)
            return 1;
        var pix = Math.PI * x;
        var pixa = pix / Radius;
        return (Math.Sin(pix) / pix) * (Math.Sin(pixa) / pixa);
    }
}

/// <summary>Lossless 32-bit IEEE float stereo WAV reader and atomic writer for separated stem files.</summary>
public static class DemucsWavCodec
{
    private const ushort FormatIeeeFloat = 3;
    private const ushort BitsPerSample = 32;
    private const int HeaderBytes = 44;

    /// <summary>Writes stereo float32 PCM atomically to <paramref name="path"/> (RIFF/WAVE IEEE float).</summary>
    public static void WriteFloat32Stereo(string path, ReadOnlySpan<float> left, ReadOnlySpan<float> right, int sampleRate)
    {
        if (left.Length != right.Length)
            throw new ArgumentException("Left and right channel lengths must match.");
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        var frameCount = left.Length;
        var dataBytes = checked((uint)(frameCount * DemucsSpec.Channels * sizeof(float)));
        var interleaved = new float[frameCount * DemucsSpec.Channels];
        for (var i = 0; i < frameCount; i++)
        {
            interleaved[i * 2] = left[i];
            interleaved[i * 2 + 1] = right[i];
        }

        var header = new byte[HeaderBytes];
        "RIFF"u8.CopyTo(header.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), checked(36u + dataBytes));
        "WAVE"u8.CopyTo(header.AsSpan(8, 4));
        "fmt "u8.CopyTo(header.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20, 2), FormatIeeeFloat);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22, 2), DemucsSpec.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), checked((uint)(sampleRate * DemucsSpec.Channels * sizeof(float))));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32, 2), DemucsSpec.Channels * sizeof(float));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34, 2), BitsPerSample);
        "data"u8.CopyTo(header.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40, 4), dataBytes);

        AtomicFile.Write(path, stream =>
        {
            stream.Write(header);
            stream.Write(MemoryMarshal.AsBytes(interleaved.AsSpan()));
        }, durable: false);
    }

    /// <summary>Reads a 32-bit IEEE float stereo WAV file back into sample-exact planar float arrays.</summary>
    public static (float[] Left, float[] Right, int SampleRate) ReadFloat32Stereo(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < HeaderBytes || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException($"Not a valid RIFF/WAVE file: {path}");

        ushort format = 0, channels = 0, bits = 0;
        var sampleRate = 0;
        var dataOffset = -1;
        var dataSize = 0;

        var pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            var chunkId = bytes.AsSpan(pos, 4);
            var chunkSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            var payloadStart = pos + 8;
            if (chunkSize < 0 || payloadStart + chunkSize > bytes.Length)
                throw new InvalidDataException($"Truncated WAV chunk in {path}.");

            if (chunkId.SequenceEqual("fmt "u8) && chunkSize >= 16)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(payloadStart, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(payloadStart + 2, 2));
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(payloadStart + 4, 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(payloadStart + 14, 2));
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataOffset = payloadStart;
                dataSize = chunkSize;
                break;
            }

            pos = payloadStart + chunkSize + (chunkSize & 1);
        }

        if (format != FormatIeeeFloat || channels != DemucsSpec.Channels || bits != BitsPerSample || sampleRate <= 0 || dataOffset < 0)
            throw new InvalidDataException($"Unsupported stem WAV format in {path} (expected 32-bit IEEE float stereo).");

        var frameBytes = DemucsSpec.Channels * sizeof(float);
        var frameCount = dataSize / frameBytes;
        var interleaved = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(dataOffset, frameCount * frameBytes));
        var left = new float[frameCount];
        var right = new float[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            left[i] = interleaved[i * 2];
            right[i] = interleaved[i * 2 + 1];
        }

        return (left, right, sampleRate);
    }

    /// <summary>Peeks sample rate and frame count from a 32-bit float stereo WAV header without loading sample data.</summary>
    public static bool TryReadHeader(string path, out int sampleRate, out long frameCount)
    {
        sampleRate = 0;
        frameCount = 0;
        if (!File.Exists(path))
            return false;
        try
        {
            Span<byte> header = stackalloc byte[HeaderBytes];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Read(header) < HeaderBytes)
                return false;
            if (!header[..4].SequenceEqual("RIFF"u8) || !header.Slice(8, 4).SequenceEqual("WAVE"u8) || !header.Slice(36, 4).SequenceEqual("data"u8))
                return false;
            var format = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(20, 2));
            var channels = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(22, 2));
            var rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(24, 4));
            var bits = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(34, 2));
            var dataBytes = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(40, 4));
            if (format != FormatIeeeFloat || channels != DemucsSpec.Channels || bits != BitsPerSample || rate <= 0)
                return false;
            if (HeaderBytes + dataBytes > stream.Length)
                return false;
            sampleRate = rate;
            frameCount = dataBytes / (DemucsSpec.Channels * sizeof(float));
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}

/// <summary>
/// Orchestrates HTDemucs v4 4-stem extraction: decodes clip audio via <see cref="AudioDecoder"/>,
/// dispatches chunked inference requests to <see cref="IAiWorkerHost"/> over a constant-size shared PCM mapping,
/// reconstructs sample-aligned stems via <see cref="DemucsOverlapAdd"/>, and writes cached IEEE float32 WAV sub-lanes.
/// </summary>
public sealed class AudioStemService
{
    private static long _mappingSequence;

    private readonly IAiWorkerHost _host;

    /// <summary>Creates a service targeting the editor's shared <see cref="AiWorkerHost"/>.</summary>
    public AudioStemService() : this(AiWorkerHost.Shared) { }

    /// <summary>Creates a service with an injected worker host (for unit/golden tests).</summary>
    internal AudioStemService(IAiWorkerHost host) => _host = host ?? throw new ArgumentNullException(nameof(host));

    /// <summary>Default cache folder for separated stem WAV files (<c>cache\stems</c>).</summary>
    public static string StemCacheFolder => Path.Combine(AppPaths.Cache, "stems");

    /// <summary>Probes HandPeg.AiWorker for HTDemucs v4 readiness and active execution provider (DirectML or Cpu).</summary>
    public async Task<(bool Ready, string Provider, string Message)> ProbeWorkerAsync(CancellationToken cancel = default)
    {
        var flags = (int)(DemucsJobFlags.PreferDirectMl | DemucsJobFlags.AllowCpuFallback);
        var result = await _host.RunAsync(
            new AiJobRequest(DemucsWireProtocol.ProbeJobKind, DemucsWireProtocol.ModelId, Flags: flags),
            TimeSpan.FromSeconds(30),
            cancel).ConfigureAwait(false);
        var provider = Enum.IsDefined((AiExecutionProvider)result.Width)
            ? ((AiExecutionProvider)result.Width).ToString()
            : _host.Placement.Provider.ToString();
        return (result.Status == AiJobStatus.Done, provider, result.Message);
    }

    /// <summary>Computes a deterministic SHA-256 stem cache key for a source audio slice.</summary>
    public static string ComputeStemCacheKey(
        string sourcePath,
        int audioStreamIndex,
        double mediaOffsetSeconds,
        double durationSeconds,
        int outputSampleRate,
        string modelId = DemucsSpec.DefaultModelName)
    {
        var info = new FileInfo(sourcePath);
        var length = info.Exists ? info.Length : 0L;
        var written = info.Exists ? info.LastWriteTimeUtc.Ticks : 0L;
        var descriptor = string.Create(CultureInfo.InvariantCulture,
            $"{Path.GetFullPath(sourcePath).ToUpperInvariant()}|{length}|{written}|a:{audioStreamIndex}|{mediaOffsetSeconds:R}|{durationSeconds:R}|sr:{outputSampleRate}|{modelId}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(descriptor));
        return Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    /// <summary>Separates a <see cref="TimelineClip"/>'s audio stream into four sample-aligned stem sub-lanes.</summary>
    public Task<DemucsSeparationResult> SeparateClipAsync(
        TimelineClip clip,
        Guid parentTrackId,
        DemucsSeparationOptions? options = null,
        IProgress<DemucsProgress>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (string.IsNullOrWhiteSpace(clip.SourcePath))
            throw new ArgumentException("Clip has no SourcePath to separate.", nameof(clip));

        var streamIndex = Math.Max(0, clip.AudioStreamIndex);
        var duration = clip.Duration > 0 ? clip.Duration : clip.SourceDuration;
        return SeparateFileAsync(
            clip.SourcePath,
            streamIndex,
            clip.MediaOffset,
            duration,
            clip.Id,
            parentTrackId,
            options,
            progress,
            cancel);
    }

    /// <summary>
    /// Decodes <paramref name="durationSeconds"/> starting at <paramref name="mediaOffsetSeconds"/> from
    /// <paramref name="sourcePath"/> (stream <paramref name="audioStreamIndex"/>), separates it into four stems,
    /// writes atomic float32 WAV files, and returns a validated <see cref="AudioStemGroup"/>.
    /// </summary>
    public async Task<DemucsSeparationResult> SeparateFileAsync(
        string sourcePath,
        int audioStreamIndex,
        double mediaOffsetSeconds,
        double durationSeconds,
        Guid parentClipId,
        Guid parentTrackId,
        DemucsSeparationOptions? options = null,
        IProgress<DemucsProgress>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Source media file was not found.", sourcePath);
        if (parentClipId == Guid.Empty)
            throw new ArgumentException("ParentClipId must not be empty.", nameof(parentClipId));

        options ??= new DemucsSeparationOptions();
        var clock = Stopwatch.StartNew();
        progress?.Report(new DemucsProgress(0, 1, 0, "Decoding"));

        // 1. Decode exact clip span on a background thread using HandPeg's AudioDecoder.
        var (srcLeft, srcRight, srcRate) = await Task.Run(
            () => DecodeSlice(sourcePath, audioStreamIndex, mediaOffsetSeconds, durationSeconds, cancel),
            cancel).ConfigureAwait(false);

        if (srcLeft.Length == 0)
            throw new InvalidOperationException($"No audio samples decoded from {Path.GetFileName(sourcePath)} stream {audioStreamIndex}.");

        var outputRate = options.OutputSampleRate > 0 ? options.OutputSampleRate : srcRate;
        var expectedOutputSamples = outputRate == srcRate
            ? srcLeft.Length
            : Math.Max(1, (int)Math.Round(srcLeft.Length * (double)outputRate / srcRate, MidpointRounding.AwayFromZero));

        var outputDir = string.IsNullOrWhiteSpace(options.OutputDirectory) ? StemCacheFolder : options.OutputDirectory;
        var cacheKey = ComputeStemCacheKey(sourcePath, audioStreamIndex, mediaOffsetSeconds, (double)srcLeft.Length / srcRate, outputRate);
        var stemPaths = BuildStemPaths(outputDir, cacheKey);

        // 2. Deterministic disk cache hit check (all 4 WAV headers match exact rate & frame count).
        if (AllCachedStemsValid(stemPaths, outputRate, expectedOutputSamples))
        {
            var cachedSpan = new AudioStemSampleSpan(outputRate, DemucsSpec.Channels, 0, expectedOutputSamples, mediaOffsetSeconds);
            var cachedGroup = AudioStemGroup.Create(
                parentClipId, parentTrackId, sourcePath, audioStreamIndex, cachedSpan, stemPaths,
                DemucsSpec.DefaultModelName, "Cached", cacheKey);
            progress?.Report(new DemucsProgress(1, 1, 1.0, "Cached"));
            return new DemucsSeparationResult(cachedGroup, FromCache: true, "Cached", clock.Elapsed);
        }

        // 3. Separate PCM via HandPeg.AiWorker (DemucsHandler).
        var (stems, provider) = await SeparatePcmWithProviderAsync(srcLeft, srcRight, srcRate, options, progress, cancel).ConfigureAwait(false);

        // 4. Write all four 32-bit IEEE float stereo WAV files atomically.
        progress?.Report(new DemucsProgress(1, 1, 0.98, "Writing stems"));
        Directory.CreateDirectory(outputDir);
        foreach (var kind in AudioStemCatalog.All)
        {
            cancel.ThrowIfCancellationRequested();
            var (l, r) = stems.GetStem(kind);
            DemucsWavCodec.WriteFloat32Stereo(stemPaths[kind], l, r, stems.SampleRate);
        }

        var finalSpan = new AudioStemSampleSpan(stems.SampleRate, DemucsSpec.Channels, 0, stems.SampleCount, mediaOffsetSeconds);
        // The backend's label ("CUDA" for the optional pack's sessions, whose provider value is unnamed in AiExecutionProvider).
        var backend = AiPlacements.Label(provider) is { Length: > 0 } label ? label : provider.ToString();
        var group = AudioStemGroup.Create(
            parentClipId, parentTrackId, sourcePath, audioStreamIndex, finalSpan, stemPaths,
            DemucsSpec.DefaultModelName, backend, cacheKey);

        if (!group.ValidateAlignment(out var validationError))
            throw new InvalidOperationException("Stem group alignment check failed: " + validationError);

        progress?.Report(new DemucsProgress(1, 1, 1.0, "Complete", backend));
        return new DemucsSeparationResult(group, FromCache: false, backend, clock.Elapsed);
    }

    /// <summary>
    /// Separates stereo float32 PCM directly via <see cref="IAiWorkerHost"/> and returns sample-aligned
    /// <see cref="DemucsStemBuffers"/> at the target output sample rate.
    /// </summary>
    public async Task<DemucsStemBuffers> SeparatePcmAsync(
        ReadOnlyMemory<float> left,
        ReadOnlyMemory<float> right,
        int sourceSampleRate,
        DemucsSeparationOptions? options = null,
        IProgress<DemucsProgress>? progress = null,
        CancellationToken cancel = default)
    {
        var (stems, _) = await SeparatePcmWithProviderAsync(left, right, sourceSampleRate, options ?? new DemucsSeparationOptions(), progress, cancel).ConfigureAwait(false);
        return stems;
    }

    internal async Task<(DemucsStemBuffers Stems, AiExecutionProvider Provider)> SeparatePcmWithProviderAsync(
        ReadOnlyMemory<float> left,
        ReadOnlyMemory<float> right,
        int sourceSampleRate,
        DemucsSeparationOptions options,
        IProgress<DemucsProgress>? progress,
        CancellationToken cancel)
    {
        if (left.Length != right.Length)
            throw new ArgumentException("Left and right buffers must have equal sample counts.");
        if (sourceSampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceSampleRate));

        var sourceSamples = left.Length;
        var outputRate = options.OutputSampleRate > 0 ? options.OutputSampleRate : sourceSampleRate;
        var expectedOutputSamples = outputRate == sourceSampleRate
            ? sourceSamples
            : Math.Max(1, (int)Math.Round(sourceSamples * (double)outputRate / sourceSampleRate, MidpointRounding.AwayFromZero));

        // Resample to 44.1 kHz (HTDemucs v4 native rate) when needed.
        var (modelLeft, modelRight) = sourceSampleRate == DemucsSpec.ModelSampleRate
            ? (left, right)
            : ToMemoryPair(DemucsResampler.ResampleStereo(left.Span, right.Span, sourceSampleRate, DemucsSpec.ModelSampleRate));

        var chunkSamples = options.ChunkSamples;
        if (!DemucsWireProtocol.TryComputeLayout(chunkSamples, out var inputOffset, out var outputOffset, out var mappingBytes))
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid ChunkSamples layout.");

        var mappingName = DemucsWireProtocol.MappingName(Environment.ProcessId, Interlocked.Increment(ref _mappingSequence));
        var payloadBytes = DemucsWireProtocol.EncodeMappingPayload(mappingName);
        var jobFlags = DemucsJobFlags.None;
        if (options.PreferDirectMl) jobFlags |= DemucsJobFlags.PreferDirectMl;
        if (options.AllowCpuFallback) jobFlags |= DemucsJobFlags.AllowCpuFallback;
        if (options.WindowKind == DemucsWindowKind.RaisedCosine) jobFlags |= DemucsJobFlags.RaisedCosineWindow;

        var usedProvider = AiExecutionProvider.None;

        // Each chunk's progress carries the backend the worker's session reported so far (the job's actual one, CUDA or its fallback).
        var tagged = progress is null ? null : new BackendProgress(progress, () => AiPlacements.Label(usedProvider));

        using var mapping = MemoryMappedFile.CreateNew(mappingName, mappingBytes);
        using var view = mapping.CreateViewAccessor(0, mappingBytes);

        var separatedAtModelRate = await DemucsOverlapAdd.SeparateAsync(
            modelLeft,
            modelRight,
            DemucsSpec.ModelSampleRate,
            options,
            async (chunkPlanar, paddedSamples, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                WriteChunkInput(view, inputOffset, outputOffset, paddedSamples, options, jobFlags, chunkPlanar.Span);

                using var cancelReg = ct.Register(() => SignalCancel(view));
                var request = new AiJobRequest(
                    DemucsWireProtocol.SeparateJobKind,
                    DemucsWireProtocol.ModelId,
                    Width: paddedSamples,
                    Height: DemucsSpec.ModelSampleRate,
                    Param0: (float)options.OverlapRatio,
                    Param1: options.TransitionPower,
                    Input: payloadBytes,
                    Flags: (int)jobFlags);

                var answer = await _host.RunAsync(request, options.ChunkTimeout, ct).ConfigureAwait(false);
                ThrowIfJobFailed(answer, ct);

                var reported = ReadUsedProvider(view);
                if (reported != AiExecutionProvider.None)
                    usedProvider = reported;

                return ReadChunkOutput(view, outputOffset, paddedSamples);
            },
            tagged,
            cancel).ConfigureAwait(false);

        if (usedProvider == AiExecutionProvider.None)
            usedProvider = _host.Placement.Provider;

        // Resample all 4 stems back to exact project/source sample rate and sample count.
        if (outputRate == DemucsSpec.ModelSampleRate && separatedAtModelRate.SampleCount == expectedOutputSamples)
            return (separatedAtModelRate, usedProvider);

        var outL = new float[AudioStemCatalog.StemCount][];
        var outR = new float[AudioStemCatalog.StemCount][];
        for (var s = 0; s < AudioStemCatalog.StemCount; s++)
        {
            cancel.ThrowIfCancellationRequested();
            (outL[s], outR[s]) = DemucsResampler.ResampleStereo(
                separatedAtModelRate.LeftByStem[s],
                separatedAtModelRate.RightByStem[s],
                DemucsSpec.ModelSampleRate,
                outputRate,
                exactTargetSamples: expectedOutputSamples);
        }

        return (new DemucsStemBuffers(outputRate, outL, outR), usedProvider);
    }

    private static (float[] Left, float[] Right, int SampleRate) DecodeSlice(
        string sourcePath,
        int audioStreamIndex,
        double mediaOffsetSeconds,
        double durationSeconds,
        CancellationToken cancel)
    {
        using var decoder = AudioDecoder.Open(new AudioSource(sourcePath, audioStreamIndex), DemucsSpec.TimelineSampleRate);
        var sampleRate = decoder.SampleRate > 0 ? decoder.SampleRate : DemucsSpec.TimelineSampleRate;
        var spanSeconds = durationSeconds > 0 ? durationSeconds : Math.Max(0, decoder.Duration - mediaOffsetSeconds);
        if (spanSeconds <= 0)
            return ([], [], sampleRate);

        var totalFrames = Math.Max(1, (int)Math.Round(spanSeconds * sampleRate, MidpointRounding.AwayFromZero));
        var left = new float[totalFrames];
        var right = new float[totalFrames];
        decoder.Seek(Math.Max(0, mediaOffsetSeconds));

        const int block = 8192;
        var filled = 0;
        var emptyReads = 0;
        while (filled < totalFrames)
        {
            cancel.ThrowIfCancellationRequested();
            var want = Math.Min(block, totalFrames - filled);
            var read = decoder.Read(left.AsSpan(filled, want), right.AsSpan(filled, want));
            if (read <= 0)
            {
                if (++emptyReads > 8)
                    break;
                Thread.Sleep(5);
                continue;
            }

            emptyReads = 0;
            filled += read;
        }

        return (left, right, sampleRate);
    }

    private static Dictionary<AudioStemKind, string> BuildStemPaths(string outputDir, string cacheKey)
    {
        var map = new Dictionary<AudioStemKind, string>(AudioStemCatalog.StemCount);
        foreach (var kind in AudioStemCatalog.All)
            map[kind] = Path.Combine(outputDir, $"{cacheKey}_{AudioStemCatalog.SlugOf(kind)}.wav");
        return map;
    }

    private static bool AllCachedStemsValid(IReadOnlyDictionary<AudioStemKind, string> stemPaths, int sampleRate, long expectedFrames)
    {
        foreach (var kind in AudioStemCatalog.All)
        {
            if (!DemucsWavCodec.TryReadHeader(stemPaths[kind], out var rate, out var frames) || rate != sampleRate || frames != expectedFrames)
                return false;
        }

        return true;
    }

    private static (ReadOnlyMemory<float> Left, ReadOnlyMemory<float> Right) ToMemoryPair((float[] Left, float[] Right) pair) => (pair.Left, pair.Right);

    private static unsafe void WriteChunkInput(
        MemoryMappedViewAccessor view,
        long inputOffset,
        long outputOffset,
        int chunkSamples,
        DemucsSeparationOptions options,
        DemucsJobFlags flags,
        ReadOnlySpan<float> planarStereo)
    {
        byte* ptr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            ptr += view.PointerOffset;
            var header = (DemucsSharedHeader*)ptr;
            *header = new DemucsSharedHeader
            {
                Magic = DemucsSharedHeader.MagicValue,
                Version = DemucsSharedHeader.CurrentVersion,
                Mode = (int)DemucsJobMode.SingleChunk,
                SampleRate = DemucsSpec.ModelSampleRate,
                Channels = DemucsSpec.Channels,
                StemCount = DemucsSpec.StemCount,
                TotalSamples = chunkSamples,
                ChunkSamples = chunkSamples,
                OverlapRatio = (float)options.OverlapRatio,
                TransitionPower = options.TransitionPower,
                Flags = (int)flags,
                TotalChunks = 1,
                CompletedChunks = 0,
                CancelRequested = 0,
                UsedProvider = (int)AiExecutionProvider.None,
                InputOffsetBytes = inputOffset,
                OutputOffsetBytes = outputOffset,
            };

            var dst = new Span<float>(ptr + inputOffset, DemucsSpec.Channels * chunkSamples);
            planarStereo[..dst.Length].CopyTo(dst);
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static unsafe float[] ReadChunkOutput(MemoryMappedViewAccessor view, long outputOffset, int chunkSamples)
    {
        var count = DemucsSpec.StemCount * DemucsSpec.Channels * chunkSamples;
        var output = new float[count];
        byte* ptr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            ptr += view.PointerOffset;
            new ReadOnlySpan<float>(ptr + outputOffset, count).CopyTo(output);
            return output;
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static unsafe void SignalCancel(MemoryMappedViewAccessor view)
    {
        try
        {
            byte* ptr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            try
            {
                var header = (DemucsSharedHeader*)(ptr + view.PointerOffset);
                Volatile.Write(ref header->CancelRequested, 1);
            }
            finally
            {
                view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static unsafe AiExecutionProvider ReadUsedProvider(MemoryMappedViewAccessor view)
    {
        byte* ptr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            var header = (DemucsSharedHeader*)(ptr + view.PointerOffset);
            return (AiExecutionProvider)Volatile.Read(ref header->UsedProvider);
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static void ThrowIfJobFailed(AiJobResult answer, CancellationToken cancel)
    {
        if (answer.Status == AiJobStatus.Done)
            return;
        if (cancel.IsCancellationRequested || answer.Status == AiJobStatus.Cancelled)
            throw new OperationCanceledException(answer.Message.Length > 0 ? answer.Message : "Stem separation was cancelled.", cancel);
        if (answer.Status == AiJobStatus.ModelMissing)
            throw new FileNotFoundException(answer.Message.Length > 0 ? answer.Message : "HTDemucs v4 model or ONNX Runtime is not installed.", DemucsModelPath.Resolve());
        if (answer.Status == AiJobStatus.OutOfMemory)
            throw new OutOfMemoryException(answer.Message.Length > 0 ? answer.Message : "AI worker exceeded its memory cap during stem separation.");
        throw new InvalidOperationException($"HTDemucs v4 stem separation failed ({answer.Status}): {answer.Message}");
    }

    // Forwards each progress update with the backend the job's worker session has reported so far (synchronously, keeping their order).
    private sealed class BackendProgress(IProgress<DemucsProgress> inner, Func<string> backend) : IProgress<DemucsProgress>
    {
        public void Report(DemucsProgress value) => inner.Report(value.Backend.Length > 0 ? value : value with { Backend = backend() });
    }
}
