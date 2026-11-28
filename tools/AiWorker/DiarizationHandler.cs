using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services.Audio;

namespace HandPegApp.Tools.AiWorker;

// ----- Pass 6.0C: Speaker-Embedding Diarization for Shared Room Mics -----
//
// Upgrades Couch Voice Auto-Switcher (VoiceSceneSolver) from per-host discrete mics to multiple hosts sharing one room mic.
// Pipeline:
//   1. Voice activity detection over 20 ms hops (matching VoiceSceneSolver's adaptive 10th-percentile floor & silence gate).
//   2. Sliding-window speaker embeddings: pluggable ONNX speaker-encoder delegate (ECAPA-TDNN / Wespeaker / TitaNet when installed)
//      with a deterministic pure-C# 24-dim cepstral + pitch + spectral-envelope embedding extractor as built-in fallback.
//   3. Deterministic bottom-up Agglomerative Hierarchical Clustering (average-linkage cosine similarity, exact tie-breaking) +
//      spherical centroid refinement + canonical first-appearance speaker numbering (Speaker 0 = first host to speak).
//   4. Virtual per-speaker mic dBFS tracks (with crosstalk overlap attribution) fed straight into VoiceSceneSolver.Solve.

/// <summary>Configuration for shared-room-mic speaker diarization.</summary>
internal sealed record DiarizationOptions
{
    /// <summary>Analysis hop for RMS activity and virtual mic output (seconds; matches VoiceSceneSettings.HopSeconds).</summary>
    public double HopSeconds { get; init; } = 0.02;

    /// <summary>Embedding window duration in seconds.</summary>
    public double WindowSeconds { get; init; } = 1.0;

    /// <summary>Sliding step between embedding windows in seconds.</summary>
    public double StepSeconds { get; init; } = 0.25;

    /// <summary>Minimum fraction of active hops inside a window required to emit an embedding.</summary>
    public double MinActiveFraction { get; init; } = 0.35;

    /// <summary>Minimum number of speaker clusters to produce when speech exists.</summary>
    public int MinSpeakers { get; init; } = 1;

    /// <summary>Upper bound on automatically inferred speaker clusters.</summary>
    public int MaxSpeakers { get; init; } = 6;

    /// <summary>Optional fixed speaker count hint (e.g. 2, 3, or 4 couch hosts); null infers via <see cref="CosineMergeThreshold"/>.</summary>
    public int? ExpectedSpeakers { get; init; }

    /// <summary>Average-linkage cosine similarity threshold above which two clusters merge (range [-1, 1]).</summary>
    public double CosineMergeThreshold { get; init; } = 0.84;

    /// <summary>Margin below the winning speaker's similarity that flags crosstalk overlap onto a second speaker.</summary>
    public double OverlapSimilarityMargin { get; init; } = 0.06;

    /// <summary>Minimum cosine similarity required for a secondary speaker to count as overlapping speech.</summary>
    public double MinOverlapSimilarity { get; init; } = 0.72;

    /// <summary>Speech margin above adaptive noise floor (dB) and hard silence floor (dBFS).</summary>
    public double SpeechAboveFloorDb { get; init; } = 12.0;
    public double SilenceDb { get; init; } = -50.0;

    /// <summary>Optional external speaker-embedding extractor (e.g. ONNX ECAPA-TDNN); null uses deterministic built-in DSP embeddings.</summary>
    public Func<ReadOnlyMemory<float>, int, float[]?>? ExternalEmbeddingExtractor { get; init; }
}

/// <summary>One windowed speaker embedding extracted from active speech.</summary>
internal sealed record SpeakerSegmentEmbedding(double StartSeconds, double EndSeconds, float[] Vector, float RmsDb);

/// <summary>One merged contiguous speaker turn on the shared room mic.</summary>
internal readonly record struct SpeakerTurn(
    double StartSeconds,
    double EndSeconds,
    int SpeakerIndex,
    float Confidence,
    float RmsDb,
    int SecondarySpeaker = -1)
{
    public double DurationSeconds => EndSeconds - StartSeconds;
}

/// <summary>Diarization output: speaker count, ordered turns, and canonical L2-normalized speaker centroids.</summary>
internal sealed record DiarizationResult(
    int SpeakerCount,
    IReadOnlyList<SpeakerTurn> Turns,
    IReadOnlyList<float[]> Centroids,
    double HopSeconds,
    double TotalDurationSeconds);

/// <summary>End-to-end room-mic auto-switcher output combining diarization with <see cref="VoiceSceneSolver"/> shots.</summary>
internal sealed record RoomMicAutoSwitchResult(
    DiarizationResult Diarization,
    float[][] VirtualMicLevels,
    List<VoiceShot> Shots);

/// <summary>
/// Deterministic speaker-embedding diarization handler upgrading Couch Voice Auto-Switcher for multiple hosts on one shared room mic.
/// </summary>
internal sealed class DiarizationHandler
{
    /// <summary>Dimensionality of the built-in deterministic acoustic speaker embedding.</summary>
    public const int BuiltInEmbeddingDim = 24;

    private const float QuietDb = -200f;
    private const int MelBandCount = 16;
    private const int MfccCount = 12;

    /// <summary>Runs diarization over a single mono room-mic waveform and returns canonical speaker turns and centroids.</summary>
    public static DiarizationResult Diarize(ReadOnlySpan<float> mono, int sampleRate, DiarizationOptions? options = null)
    {
        options ??= new DiarizationOptions();
        var rate = Math.Max(sampleRate, 8000);
        var hopSeconds = Math.Max(options.HopSeconds, 1e-3);
        var totalDuration = mono.Length / (double)rate;
        if (mono.Length == 0)
            return new DiarizationResult(0, [], [], hopSeconds, 0);

        var embeddings = ExtractWindowEmbeddings(mono, rate, options);
        return ClusterEmbeddings(embeddings, totalDuration, options);
    }

    /// <summary>
    /// Extracts L2-normalized speaker embeddings over sliding voiced windows of a mono room-mic signal.
    /// Completely deterministic: identical PCM produces bit-identical embeddings.
    /// </summary>
    public static List<SpeakerSegmentEmbedding> ExtractWindowEmbeddings(ReadOnlySpan<float> mono, int sampleRate, DiarizationOptions? options = null)
    {
        options ??= new DiarizationOptions();
        var rate = Math.Max(sampleRate, 8000);
        var hopSeconds = Math.Max(options.HopSeconds, 1e-3);
        var levels = VoiceSceneSolver.Levels(mono, rate, hopSeconds);
        if (levels.Length == 0)
            return [];

        var sceneSettings = new VoiceSceneSettings
        {
            HopSeconds = hopSeconds,
            SpeechAboveFloorDb = options.SpeechAboveFloorDb,
            SilenceDb = options.SilenceDb,
        };
        var floor = VoiceSceneSolver.Floors([levels], sceneSettings)[0];
        var active = new bool[levels.Length];
        for (var h = 0; h < levels.Length; h++)
            active[h] = float.IsFinite(levels[h]) && levels[h] >= options.SilenceDb && (levels[h] - floor) >= options.SpeechAboveFloorDb;

        var windowSamples = Math.Clamp((int)Math.Round(options.WindowSeconds * rate), 160, Math.Max(160, mono.Length));
        var stepSamples = Math.Clamp((int)Math.Round(options.StepSeconds * rate), 80, windowSamples);
        var hopSamples = Math.Max((int)Math.Round(hopSeconds * rate), 1);

        var results = new List<SpeakerSegmentEmbedding>();
        for (var start = 0; start < mono.Length; start += stepSamples)
        {
            var length = Math.Min(windowSamples, mono.Length - start);
            if (length < Math.Min(windowSamples / 2, rate / 4))
                break;

            var firstHop = Math.Clamp(start / hopSamples, 0, active.Length - 1);
            var lastHop = Math.Clamp((start + length - 1) / hopSamples, firstHop, active.Length - 1);
            var activeCount = 0;
            var energySum = 0.0;
            var hopCount = lastHop - firstHop + 1;
            for (var h = firstHop; h <= lastHop; h++)
            {
                if (!active[h])
                    continue;
                activeCount++;
                energySum += levels[h];
            }

            if (activeCount / (double)hopCount < options.MinActiveFraction)
                continue;

            var slice = mono.Slice(start, length);
            float[]? vector = null;
            if (options.ExternalEmbeddingExtractor is { } extractor)
                vector = extractor(slice.ToArray(), rate);
            vector ??= ComputeAcousticEmbedding(slice, rate);
            NormalizeInPlace(vector);

            results.Add(new SpeakerSegmentEmbedding(
                start / (double)rate,
                (start + length) / (double)rate,
                vector,
                (float)(energySum / activeCount)));
        }

        return results;
    }

    /// <summary>
    /// Deterministically clusters speaker segment embeddings via average-linkage Agglomerative Hierarchical Clustering
    /// followed by spherical centroid refinement and canonical first-appearance speaker numbering (0, 1, 2, ...).
    /// </summary>
    public static DiarizationResult ClusterEmbeddings(
        IReadOnlyList<SpeakerSegmentEmbedding> segments,
        double totalDurationSeconds,
        DiarizationOptions? options = null)
    {
        options ??= new DiarizationOptions();
        var hopSeconds = Math.Max(options.HopSeconds, 1e-3);
        if (segments.Count == 0)
            return new DiarizationResult(0, [], [], hopSeconds, totalDurationSeconds);

        var dim = segments[0].Vector.Length;
        if (dim == 0 || segments.Any(s => s.Vector.Length != dim))
            throw new ArgumentException("All speaker embeddings must share a positive dimensionality.", nameof(segments));

        var n = segments.Count;
        var normVectors = new float[n][];
        for (var i = 0; i < n; i++)
        {
            normVectors[i] = [.. segments[i].Vector];
            NormalizeInPlace(normVectors[i]);
        }

        // Precompute exact pairwise cosine similarity matrix (symmetric, deterministic).
        var sim = new double[n, n];
        for (var i = 0; i < n; i++)
        {
            sim[i, i] = 1.0;
            for (var j = i + 1; j < n; j++)
            {
                var c = CosineSimilarity(normVectors[i], normVectors[j]);
                sim[i, j] = c;
                sim[j, i] = c;
            }
        }

        var minClusters = Math.Clamp(options.ExpectedSpeakers ?? options.MinSpeakers, 1, n);
        var maxClusters = Math.Clamp(options.ExpectedSpeakers ?? options.MaxSpeakers, minClusters, n);
        var fixedK = options.ExpectedSpeakers.HasValue;

        // Start with one cluster per segment.
        var clusters = new List<List<int>>(n);
        for (var i = 0; i < n; i++)
            clusters.Add([i]);

        // Deterministic average-linkage AHC: merge the pair with maximum mean cosine similarity.
        while (clusters.Count > minClusters)
        {
            var bestA = -1;
            var bestB = -1;
            var bestScore = double.NegativeInfinity;

            for (var a = 0; a < clusters.Count; a++)
            {
                for (var b = a + 1; b < clusters.Count; b++)
                {
                    var score = AverageLinkage(clusters[a], clusters[b], sim);
                    if (score > bestScore + 1e-12)
                    {
                        bestScore = score;
                        bestA = a;
                        bestB = b;
                    }
                }
            }

            if (bestA < 0)
                break;

            // Stop when below threshold unless we still exceed MaxSpeakers or are forcing fixed K.
            if (!fixedK && clusters.Count <= maxClusters && bestScore < options.CosineMergeThreshold)
                break;

            clusters[bestA].AddRange(clusters[bestB]);
            clusters[bestA].Sort();
            clusters.RemoveAt(bestB);
        }

        // Compute normalized centroids and run deterministic spherical refinement (max 8 passes, zero randomness).
        var k = clusters.Count;
        var centroids = new float[k][];
        var labels = new int[n];
        for (var c = 0; c < k; c++)
        {
            centroids[c] = ComputeCentroid(clusters[c], normVectors, dim);
            foreach (var idx in clusters[c])
                labels[idx] = c;
        }

        if (k > 1)
        {
            for (var iter = 0; iter < 8; iter++)
            {
                var changed = false;
                for (var i = 0; i < n; i++)
                {
                    var best = labels[i];
                    var bestSim = CosineSimilarity(normVectors[i], centroids[best]);
                    for (var c = 0; c < k; c++)
                    {
                        var candidate = CosineSimilarity(normVectors[i], centroids[c]);
                        if (candidate > bestSim + 1e-9 || (Math.Abs(candidate - bestSim) <= 1e-9 && c < best))
                        {
                            bestSim = candidate;
                            best = c;
                        }
                    }

                    if (best != labels[i])
                    {
                        labels[i] = best;
                        changed = true;
                    }
                }

                if (!changed)
                    break;

                for (var c = 0; c < k; c++)
                {
                    var members = new List<int>();
                    for (var i = 0; i < n; i++)
                    {
                        if (labels[i] == c)
                            members.Add(i);
                    }

                    if (members.Count > 0)
                        centroids[c] = ComputeCentroid(members, normVectors, dim);
                }
            }
        }

        // Canonical relabeling: Speaker 0 is the first host who speaks, Speaker 1 the next, etc.
        var activeClusterIds = labels.Distinct().ToList();
        var canonicalOrder = activeClusterIds
            .OrderBy(c => FirstAppearance(c, labels, segments))
            .ThenByDescending(c => TotalDuration(c, labels, segments))
            .ThenBy(c => c)
            .ToList();

        var remap = new Dictionary<int, int>(canonicalOrder.Count);
        var orderedCentroids = new List<float[]>(canonicalOrder.Count);
        for (var i = 0; i < canonicalOrder.Count; i++)
        {
            remap[canonicalOrder[i]] = i;
            orderedCentroids.Add(centroids[canonicalOrder[i]]);
        }

        // Convert segment labels into merged contiguous speaker turns with secondary overlap hint.
        var rawTurns = new List<SpeakerTurn>(n);
        for (var i = 0; i < n; i++)
        {
            var speaker = remap[labels[i]];
            var primarySim = CosineSimilarity(normVectors[i], orderedCentroids[speaker]);
            var secondary = -1;
            var secondarySim = double.NegativeInfinity;
            for (var c = 0; c < orderedCentroids.Count; c++)
            {
                if (c == speaker)
                    continue;
                var candidate = CosineSimilarity(normVectors[i], orderedCentroids[c]);
                if (candidate > secondarySim)
                {
                    secondarySim = candidate;
                    secondary = c;
                }
            }

            var hasOverlap = secondary >= 0
                && secondarySim >= options.MinOverlapSimilarity
                && (primarySim - secondarySim) <= options.OverlapSimilarityMargin;

            rawTurns.Add(new SpeakerTurn(
                segments[i].StartSeconds,
                segments[i].EndSeconds,
                speaker,
                (float)Math.Clamp(primarySim, 0.0, 1.0),
                segments[i].RmsDb,
                hasOverlap ? secondary : -1));
        }

        var merged = MergeTurns(rawTurns, options.StepSeconds);
        return new DiarizationResult(orderedCentroids.Count, merged, orderedCentroids, hopSeconds, totalDurationSeconds);
    }

    /// <summary>
    /// Converts a single shared room-mic signal + diarization turns into virtual per-speaker mic dBFS tracks
    /// compatible with <see cref="VoiceSceneSolver.Solve"/>.
    /// </summary>
    public static float[][] BuildVirtualMicLevels(
        DiarizationResult diarization,
        ReadOnlySpan<float> mono,
        int sampleRate,
        VoiceSceneSettings? settings = null)
    {
        settings ??= new VoiceSceneSettings();
        var hopSeconds = Math.Max(settings.HopSeconds, 1e-3);
        var roomLevels = VoiceSceneSolver.Levels(mono, sampleRate, hopSeconds);
        var speakers = diarization.SpeakerCount;
        if (speakers <= 0 || roomLevels.Length == 0)
            return [];

        var virtualLevels = new float[speakers][];
        for (var s = 0; s < speakers; s++)
        {
            virtualLevels[s] = new float[roomLevels.Length];
            Array.Fill(virtualLevels[s], QuietDb);
        }

        foreach (var turn in diarization.Turns)
        {
            if (turn.SpeakerIndex < 0 || turn.SpeakerIndex >= speakers)
                continue;
            var startHop = Math.Clamp((int)Math.Floor(turn.StartSeconds / hopSeconds), 0, roomLevels.Length - 1);
            var endHop = Math.Clamp((int)Math.Ceiling(turn.EndSeconds / hopSeconds), startHop + 1, roomLevels.Length);
            for (var h = startHop; h < endHop; h++)
            {
                var level = roomLevels[h];
                if (level > virtualLevels[turn.SpeakerIndex][h])
                    virtualLevels[turn.SpeakerIndex][h] = level;
                if (turn.SecondarySpeaker >= 0 && turn.SecondarySpeaker < speakers && level > virtualLevels[turn.SecondarySpeaker][h])
                    virtualLevels[turn.SecondarySpeaker][h] = level - 1.5f;
            }
        }

        return virtualLevels;
    }

    /// <summary>
    /// End-to-end Couch Voice Auto-Switcher upgrade for a single shared room mic:
    /// diarizes hosts by speaker embedding and solves camera/facecam cuts through <see cref="VoiceSceneSolver"/>.
    /// </summary>
    public static RoomMicAutoSwitchResult SolveRoomMic(
        ReadOnlySpan<float> mono,
        int sampleRate,
        DiarizationOptions? diarizationOptions = null,
        VoiceSceneSettings? sceneSettings = null)
    {
        sceneSettings ??= new VoiceSceneSettings();
        diarizationOptions = (diarizationOptions ?? new DiarizationOptions()) with { HopSeconds = sceneSettings.HopSeconds };
        var diarization = Diarize(mono, sampleRate, diarizationOptions);
        var virtualLevels = BuildVirtualMicLevels(diarization, mono, sampleRate, sceneSettings);
        var shots = virtualLevels.Length > 0 ? VoiceSceneSolver.Solve(virtualLevels, sceneSettings) : [];
        return new RoomMicAutoSwitchResult(diarization, virtualLevels, shots);
    }

    /// <summary>
    /// Executes a worker payload diarization request (16-bit signed mono PCM in <paramref name="window"/>[..job.InputBytes];
    /// sample rate in <c>job.Param0</c> defaulting to 16 kHz; optional expected speaker count in <c>job.Param1</c>).
    /// Writes UTF-8 lines "<c>start end speaker confidence</c>" into <paramref name="window"/>.
    /// </summary>
    public static AiJobStatus RunJob(ref AiJobSlot job, Span<byte> window, out string message)
    {
        if (job.InputBytes <= 0 || job.InputBytes > window.Length || (job.InputBytes & 1) != 0)
        {
            message = "Diarization input must be non-empty 16-bit mono PCM.";
            return AiJobStatus.Failed;
        }

        var pcm16 = MemoryMarshal.Cast<byte, short>(window[..job.InputBytes]);
        var mono = new float[pcm16.Length];
        for (var i = 0; i < pcm16.Length; i++)
            mono[i] = pcm16[i] / 32768f;

        var sampleRate = float.IsFinite(job.Param0) && job.Param0 >= 8000 ? (int)MathF.Round(job.Param0) : 16_000;
        int? expected = float.IsFinite(job.Param1) && job.Param1 >= 1 ? (int)MathF.Round(job.Param1) : null;
        var result = Diarize(mono, sampleRate, new DiarizationOptions { ExpectedSpeakers = expected });
        var formatted = FormatTurns(result.Turns);
        var bytes = Encoding.UTF8.GetBytes(formatted);
        if (bytes.Length > window.Length)
        {
            message = "Diarization output exceeded payload window.";
            return AiJobStatus.Failed;
        }

        bytes.CopyTo(window);
        job.OutputBytes = bytes.Length;
        message = string.Create(CultureInfo.InvariantCulture, $"Diarized {result.SpeakerCount} speaker(s), {result.Turns.Count} turn(s).");
        return AiJobStatus.Done;
    }

    /// <summary>Serializes speaker turns as invariant UTF-8 lines: "<c>start end speaker confidence</c>".</summary>
    public static string FormatTurns(IReadOnlyList<SpeakerTurn> turns)
    {
        var sb = new StringBuilder(turns.Count * 32);
        foreach (var t in turns)
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"{t.StartSeconds:0.###} {t.EndSeconds:0.###} {t.SpeakerIndex} {t.Confidence:0.###}\n"));
        }

        return sb.ToString();
    }

    /// <summary>Parses speaker turns written by <see cref="FormatTurns"/>.</summary>
    public static List<SpeakerTurn> ParseTurns(string text)
    {
        var turns = new List<SpeakerTurn>();
        foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
                continue;
            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var start)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var end)
                && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var speaker)
                && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var conf))
            {
                turns.Add(new SpeakerTurn(start, end, speaker, conf, -20f));
            }
        }

        return turns;
    }

    /// <summary>Cosine similarity between two equal-length vectors; 0 when either vector is zero.</summary>
    public static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0;
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * (double)b[i];
            normA += a[i] * (double)a[i];
            normB += b[i] * (double)b[i];
        }

        var denom = Math.Sqrt(normA * normB);
        return denom > 1e-12 ? Math.Clamp(dot / denom, -1.0, 1.0) : 0;
    }

    // ----- Deterministic pure-C# acoustic speaker embedding (24 dimensions) -----
    // Extracts pitch (F0 lag + voicing strength), 12 DCT-II log-mel cepstral coefficients (vocal tract timbre),
    // 4 spectral shape descriptors (centroid, spread, rolloff, ZCR), and 6 sub-band energy ratios across short-time frames.
    internal static float[] ComputeAcousticEmbedding(ReadOnlySpan<float> samples, int sampleRate)
    {
        var embedding = new float[BuiltInEmbeddingDim];
        if (samples.Length < 64)
            return embedding;

        var frameLen = Math.Min(512, samples.Length);
        var frameHop = Math.Max(frameLen / 2, 128);
        var melCenters = MelCenterFrequencies(sampleRate);
        var logMels = new double[MelBandCount];
        var mfccAccum = new double[MfccCount];
        var bandRatioAccum = new double[6];
        double f0Sum = 0, f0SqSum = 0, voicingSum = 0, centroidSum = 0, spreadSum = 0, zcrSum = 0;
        var frameCount = 0;

        var windowed = new double[frameLen];
        for (var offset = 0; offset + frameLen <= samples.Length; offset += frameHop)
        {
            var prev = 0.0;
            var energy = 0.0;
            var zc = 0;
            for (var i = 0; i < frameLen; i++)
            {
                var x = (double)samples[offset + i];
                var pre = x - 0.95 * prev;
                prev = x;
                var w = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (frameLen - 1));
                windowed[i] = pre * w;
                energy += x * x;
                if (i > 0 && ((samples[offset + i] >= 0) != (samples[offset + i - 1] >= 0)))
                    zc++;
            }

            if (energy / frameLen < 1e-7)
                continue;

            frameCount++;
            zcrSum += zc / (double)frameLen;

            // Goertzel power at 16 mel-spaced frequencies (85 Hz .. min(7200 Hz, 0.45 * Fs)).
            double totalMelPower = 1e-12;
            double weightedFreq = 0;
            var melPowers = new double[MelBandCount];
            for (var b = 0; b < MelBandCount; b++)
            {
                var p = GoertzelPower(windowed, melCenters[b], sampleRate);
                melPowers[b] = p;
                logMels[b] = Math.Log(p + 1e-9);
                totalMelPower += p;
                weightedFreq += p * melCenters[b];
            }

            var centroid = weightedFreq / totalMelPower;
            centroidSum += centroid / (sampleRate * 0.5);
            double spread = 0;
            for (var b = 0; b < MelBandCount; b++)
            {
                var diff = melCenters[b] - centroid;
                spread += melPowers[b] * diff * diff;
            }

            spreadSum += Math.Sqrt(spread / totalMelPower) / (sampleRate * 0.5);

            // DCT-II of log-mel energies -> MFCC 1..12 (skipping c0 energy so volume changes do not split one speaker).
            for (var c = 0; c < MfccCount; c++)
            {
                var k = c + 1;
                var sum = 0.0;
                for (var b = 0; b < MelBandCount; b++)
                    sum += logMels[b] * Math.Cos(Math.PI * k * (b + 0.5) / MelBandCount);
                mfccAccum[c] += sum * Math.Sqrt(2.0 / MelBandCount);
            }

            // 6 coarse spectral-envelope ratios across the 16 mel bands.
            for (var g = 0; g < 6; g++)
            {
                var lo = g * MelBandCount / 6;
                var hi = (g + 1) * MelBandCount / 6;
                double grp = 0;
                for (var b = lo; b < hi; b++)
                    grp += melPowers[b];
                bandRatioAccum[g] += grp / totalMelPower;
            }

            // Fundamental pitch proxy via normalized autocorrelation in human speech F0 range (75 Hz .. 420 Hz).
            var (f0Hz, voicing) = EstimatePitch(samples.Slice(offset, frameLen), sampleRate);
            var f0Norm = Math.Clamp((f0Hz - 75.0) / 345.0, 0.0, 1.0);
            f0Sum += f0Norm;
            f0SqSum += f0Norm * f0Norm;
            voicingSum += voicing;
        }

        if (frameCount == 0)
            return embedding;

        var inv = 1.0 / frameCount;
        for (var c = 0; c < MfccCount; c++)
            embedding[c] = (float)(mfccAccum[c] * inv * 0.35);

        var meanF0 = f0Sum * inv;
        var stdF0 = Math.Sqrt(Math.Max(0, f0SqSum * inv - meanF0 * meanF0));
        embedding[12] = (float)(meanF0 * 2.5);
        embedding[13] = (float)(stdF0 * 1.5);
        embedding[14] = (float)(voicingSum * inv * 1.2);
        embedding[15] = (float)(centroidSum * inv * 2.2);
        embedding[16] = (float)(spreadSum * inv * 1.8);
        embedding[17] = (float)(zcrSum * inv * 1.6);

        for (var g = 0; g < 6; g++)
            embedding[18 + g] = (float)(bandRatioAccum[g] * inv * 2.0);

        NormalizeInPlace(embedding);
        return embedding;
    }

    private static double[] MelCenterFrequencies(int sampleRate)
    {
        static double HzToMel(double hz) => 2595.0 * Math.Log10(1.0 + hz / 700.0);
        static double MelToHz(double mel) => 700.0 * (Math.Pow(10.0, mel / 2595.0) - 1.0);

        var minMel = HzToMel(85.0);
        var maxMel = HzToMel(Math.Min(7200.0, sampleRate * 0.45));
        var freqs = new double[MelBandCount];
        for (var i = 0; i < MelBandCount; i++)
            freqs[i] = MelToHz(minMel + (maxMel - minMel) * i / (MelBandCount - 1));
        return freqs;
    }

    private static double GoertzelPower(double[] frame, double frequencyHz, int sampleRate)
    {
        var omega = 2.0 * Math.PI * frequencyHz / sampleRate;
        var coeff = 2.0 * Math.Cos(omega);
        double s0 = 0, s1 = 0, s2 = 0;
        for (var i = 0; i < frame.Length; i++)
        {
            s0 = frame[i] + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }

        return Math.Max(0.0, s1 * s1 + s2 * s2 - coeff * s1 * s2) / frame.Length;
    }

    private static (double F0Hz, double Voicing) EstimatePitch(ReadOnlySpan<float> frame, int sampleRate)
    {
        // Stride-2 decimation keeps full 75..420 Hz human F0 fidelity while cutting autocorrelation cost ~4x.
        var stride = sampleRate >= 16_000 ? 2 : 1;
        var effRate = sampleRate / stride;
        var count = frame.Length / stride;
        var minLag = Math.Max(1, effRate / 420);
        var maxLag = Math.Min(count - 2, effRate / 75);
        if (maxLag <= minLag)
            return (150.0, 0.0);

        double energy0 = 0;
        for (var i = 0; i < count; i++)
        {
            var s = (double)frame[i * stride];
            energy0 += s * s;
        }

        if (energy0 <= 1e-10)
            return (150.0, 0.0);

        var bestLag = minLag;
        var bestCorr = -1.0;
        for (var lag = minLag; lag <= maxLag; lag++)
        {
            double corr = 0;
            var len = count - lag;
            for (var i = 0; i < len; i++)
                corr += frame[i * stride] * (double)frame[(i + lag) * stride];
            var normalized = corr / energy0;
            if (normalized > bestCorr)
            {
                bestCorr = normalized;
                bestLag = lag;
            }
        }

        return (effRate / (double)bestLag, Math.Clamp(bestCorr, 0.0, 1.0));
    }

    private static double AverageLinkage(List<int> a, List<int> b, double[,] sim)
    {
        double sum = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var ai = a[i];
            for (var j = 0; j < b.Count; j++)
                sum += sim[ai, b[j]];
        }

        return sum / (a.Count * (double)b.Count);
    }

    private static float[] ComputeCentroid(List<int> members, float[][] vectors, int dim)
    {
        var centroid = new float[dim];
        foreach (var idx in members)
        {
            var v = vectors[idx];
            for (var d = 0; d < dim; d++)
                centroid[d] += v[d];
        }

        NormalizeInPlace(centroid);
        return centroid;
    }

    private static double FirstAppearance(int cluster, int[] labels, IReadOnlyList<SpeakerSegmentEmbedding> segments)
    {
        var earliest = double.PositiveInfinity;
        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i] == cluster && segments[i].StartSeconds < earliest)
                earliest = segments[i].StartSeconds;
        }

        return earliest;
    }

    private static double TotalDuration(int cluster, int[] labels, IReadOnlyList<SpeakerSegmentEmbedding> segments)
    {
        var total = 0.0;
        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i] == cluster)
                total += segments[i].EndSeconds - segments[i].StartSeconds;
        }

        return total;
    }

    private static List<SpeakerTurn> MergeTurns(List<SpeakerTurn> raw, double maxGapSeconds)
    {
        if (raw.Count == 0)
            return [];

        var sorted = raw.OrderBy(static t => t.StartSeconds).ThenBy(static t => t.EndSeconds).ToList();
        var merged = new List<SpeakerTurn>(sorted.Count) { sorted[0] };
        var gapTolerance = Math.Max(maxGapSeconds * 1.1, 0.05);

        for (var i = 1; i < sorted.Count; i++)
        {
            var next = sorted[i];
            var prev = merged[^1];
            if (next.SpeakerIndex == prev.SpeakerIndex
                && next.SecondarySpeaker == prev.SecondarySpeaker
                && next.StartSeconds <= prev.EndSeconds + gapTolerance)
            {
                var combinedEnd = Math.Max(prev.EndSeconds, next.EndSeconds);
                merged[^1] = prev with
                {
                    EndSeconds = combinedEnd,
                    Confidence = (prev.Confidence + next.Confidence) * 0.5f,
                    RmsDb = Math.Max(prev.RmsDb, next.RmsDb),
                };
            }
            else
            {
                merged.Add(next);
            }
        }

        return merged;
    }

    private static void NormalizeInPlace(float[] vector)
    {
        double sumSq = 0;
        for (var i = 0; i < vector.Length; i++)
            sumSq += vector[i] * (double)vector[i];
        var norm = Math.Sqrt(sumSq);
        if (norm <= 1e-12)
            return;
        var inv = (float)(1.0 / norm);
        for (var i = 0; i < vector.Length; i++)
            vector[i] *= inv;
    }
}
