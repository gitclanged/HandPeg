using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text.Json;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0C verification suite: HTDemucs v4 overlap-add energy conservation, sample-accurate framing and
/// resampling alignment, IEEE float32 WAV fidelity, AudioStemService shared-memory orchestration, 4-stem
/// child sub-lane project serialization, and live HandPeg.AiWorker DemucsHandler reflection discovery.
/// </summary>
public static class Demucs60CTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("demucs-60c-overlap-add-energy",
            "# HTDemucs v4 chunked overlap-add: exact partition-of-unity energy conservation, seam smoothness, progress and cancellation.",
            OverlapAddEnergyConservation);
        yield return GoldenKit.Case("demucs-60c-sample-alignment",
            "# HTDemucs v4 sample alignment: AudioStemSampleSpan, 48<->44.1 kHz resampling, float32 WAV codec, and AudioStemService orchestration.",
            SampleAlignmentAndOrchestration);
        yield return GoldenKit.Case("demucs-60c-sublane-serialization",
            "# HTDemucs v4 sub-lane models: 4-stem bijection, TimelineTrack projection, and ProjectFile JSON round-trip with extension data.",
            SubLaneSerialization);
        yield return GoldenKit.Case("demucs-60c-worker-handler-dispatch",
            "# HandPeg.AiWorker.exe: DemucsHandler discovered by reflection and serves Probe/Separate jobs without Unsupported.",
            WorkerHandlerDispatch);
    }

    private static void OverlapAddEnergyConservation(Action<bool, string> expect)
    {
        // 1. Plan coverage & aligned tail check across short, exact, and non-multiple lengths.
        var emptyPlan = DemucsOverlapAdd.BuildPlan(0, 1024, 0.25);
        var shortPlan = DemucsOverlapAdd.BuildPlan(333, 1024, 0.25);
        var exactPlan = DemucsOverlapAdd.BuildPlan(1024, 1024, 0.25);
        var multiPlan = DemucsOverlapAdd.BuildPlan(11_357, 4096, 0.25);
        expect(emptyPlan.Count == 0
               && shortPlan is [{ StartSample: 0, ValidSamples: 333, PaddedSamples: 1024 }]
               && exactPlan is [{ StartSample: 0, ValidSamples: 1024, PaddedSamples: 1024 }]
               && multiPlan.Count >= 4 && multiPlan[0].StartSample == 0
               && multiPlan[^1].StartSample == 11_357 - 4096 && multiPlan[^1].ValidSamples == 4096,
            "chunk framing covers short, exact, and non-multiple lengths with an aligned full-context tail chunk");

        // 2. Both overlap-add windows are strictly positive and symmetric.
        var tri = DemucsOverlapAdd.BuildWindow(1024, DemucsWindowKind.TriangularPower, 1.0f);
        var cos = DemucsOverlapAdd.BuildWindow(1024, DemucsWindowKind.RaisedCosine);
        var triOk = tri.All(v => v > 0 && float.IsFinite(v)) && MathF.Abs(tri[10] - tri[1013]) < 1e-6f;
        var cosOk = cos.All(v => v > 0 && float.IsFinite(v)) && MathF.Abs(cos[10] - cos[1013]) < 1e-6f;
        expect(triOk && cosOk, "triangular and raised-cosine overlap-add windows are strictly positive and symmetric");

        // 3. Energy conservation across lengths, overlap ratios, and window shapes with a 4-stem partition-of-unity separator.
        var cases = new (int Samples, int Chunk, double Overlap, DemucsWindowKind Window, float Power)[]
        {
            (1_000, 4096, 0.25, DemucsWindowKind.TriangularPower, 1.0f),
            (4_096, 4096, 0.25, DemucsWindowKind.TriangularPower, 1.0f),
            (11_357, 4096, 0.25, DemucsWindowKind.TriangularPower, 1.0f),
            (19_777, 4096, 0.50, DemucsWindowKind.TriangularPower, 1.5f),
            (15_231, 4096, 0.25, DemucsWindowKind.RaisedCosine, 1.0f),
            (12_000, 4096, 0.0, DemucsWindowKind.TriangularPower, 1.0f),
        };

        var allConserved = true;
        var maxSeamError = 0f;
        foreach (var (samples, chunk, overlap, windowKind, power) in cases)
        {
            var (mixL, mixR) = SynthesizeMultiToneStereo(samples, DemucsSpec.ModelSampleRate);
            var options = new DemucsSeparationOptions
            {
                ChunkSamples = chunk,
                OverlapRatio = overlap,
                WindowKind = windowKind,
                TransitionPower = power,
            };

            var stems = DemucsOverlapAdd.Separate(mixL, mixR, DemucsSpec.ModelSampleRate, options, PartitionOfUnitySeparator);
            var metrics = DemucsOverlapAdd.MeasureReconstruction(mixL, mixR, stems);
            if (metrics.MaxAbsError > 1e-5f || metrics.RmsError > 1e-6 || Math.Abs(metrics.EnergyRatio - 1.0) > 1e-5 || metrics.SnrDb < 105.0)
                allConserved = false;

            // Verify zero boundary ripple on a constant-ratio stem (VoiceComms gets exact 0.35 * mix).
            var (voiceL, voiceR) = stems.GetStem(AudioStemKind.VoiceComms);
            for (var i = 0; i < samples; i++)
            {
                var errL = MathF.Abs(voiceL[i] - 0.35f * mixL[i]);
                var errR = MathF.Abs(voiceR[i] - 0.35f * mixR[i]);
                if (errL > maxSeamError) maxSeamError = errL;
                if (errR > maxSeamError) maxSeamError = errR;
            }
        }

        expect(allConserved, "4-stem overlap-add conserves energy within 1e-5 relative error and SNR > 105 dB across all window/overlap modes");
        expect(maxSeamError < 1e-5f, "zero seam discontinuity across chunk boundaries (max stem error < 1e-5)");

        // 4. Progress reporting and cooperative cancellation.
        var (longL, longR) = SynthesizeMultiToneStereo(20_000, DemucsSpec.ModelSampleRate);
        var reports = new List<DemucsProgress>();
        var progress = new SyncProgress(reports.Add);
        var opt = new DemucsSeparationOptions { ChunkSamples = 4096, OverlapRatio = 0.25 };
        _ = DemucsOverlapAdd.Separate(longL, longR, DemucsSpec.ModelSampleRate, opt, PartitionOfUnitySeparator, progress);
        var monotonic = reports.Count >= 5 && reports[^1].CompletedChunks == reports[^1].TotalChunks && Math.Abs(reports[^1].Fraction - 1.0) < 1e-9;
        for (var i = 1; i < reports.Count; i++)
        {
            if (reports[i].CompletedChunks <= reports[i - 1].CompletedChunks)
                monotonic = false;
        }

        expect(monotonic, "progress callbacks advance monotonically to CompletedChunks == TotalChunks (Fraction 1.0)");

        using var cts = new CancellationTokenSource();
        var chunksRun = 0;
        var cancelled = false;
        try
        {
            _ = DemucsOverlapAdd.Separate(longL, longR, DemucsSpec.ModelSampleRate, opt, (planar, padded, ct) =>
            {
                if (++chunksRun == 2)
                    cts.Cancel();
                return PartitionOfUnitySeparator(planar, padded, ct);
            }, cancel: cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        expect(cancelled && chunksRun == 2, "cancellation halts separation immediately without running remaining chunks");
    }

    private static void SampleAlignmentAndOrchestration(Action<bool, string> expect)
    {
        // 1. AudioStemSampleSpan exact conversions and slicing.
        var span = new AudioStemSampleSpan(DemucsSpec.TimelineSampleRate, DemucsSpec.Channels, StartSample: 48_000, SampleCount: 96_000, SourceMediaOffsetSeconds: 1.0);
        var slice = span.Slice(24_000, 48_000);
        expect(span.IsValid && span.EndSample == 144_000 && Math.Abs(span.DurationSeconds - 2.0) < 1e-12
               && span.SampleAtSeconds(0.5) == 24_000 && Math.Abs(span.SecondsAtSample(24_000) - 0.5) < 1e-12
               && slice.StartSample == 72_000 && slice.SampleCount == 48_000 && Math.Abs(slice.SourceMediaOffsetSeconds - 1.5) < 1e-12,
            "AudioStemSampleSpan computes exact sample/second conversions and sample-aligned slices");

        // 2. Resampler exact sample-count preservation across 48 kHz <-> 44.1 kHz round-trip (odd/prime counts).
        var resampleLengths = new[] { 48_001, 12_347, 7_777 };
        var countsExact = true;
        var minCorrelation = 1.0;
        foreach (var len in resampleLengths)
        {
            var (srcL, srcR) = SynthesizeMultiToneStereo(len, DemucsSpec.TimelineSampleRate);
            var (downL, downR) = DemucsResampler.ResampleStereo(srcL, srcR, DemucsSpec.TimelineSampleRate, DemucsSpec.ModelSampleRate);
            var (upL, upR) = DemucsResampler.ResampleStereo(downL, downR, DemucsSpec.ModelSampleRate, DemucsSpec.TimelineSampleRate, exactTargetSamples: len);
            if (upL.Length != len || upR.Length != len || upL.Any(v => !float.IsFinite(v)) || upR.Any(v => !float.IsFinite(v)))
                countsExact = false;

            // Compare interior away from 16-sample filter edge warm-up.
            var corrL = Correlation(srcL.AsSpan(32, len - 64), upL.AsSpan(32, len - 64));
            var corrR = Correlation(srcR.AsSpan(32, len - 64), upR.AsSpan(32, len - 64));
            minCorrelation = Math.Min(minCorrelation, Math.Min(corrL, corrR));
        }

        var (sameL, sameR) = SynthesizeMultiToneStereo(512, DemucsSpec.ModelSampleRate);
        var (passL, passR) = DemucsResampler.ResampleStereo(sameL, sameR, DemucsSpec.ModelSampleRate, DemucsSpec.ModelSampleRate);
        var bitExactPass = sameL.SequenceEqual(passL) && sameR.SequenceEqual(passR);

        expect(countsExact && bitExactPass && minCorrelation > 0.999,
            "Lanczos-3 resampler preserves exact sample counts on prime lengths and 48<->44.1 kHz phase correlation > 0.999");

        // 3. Lossless 32-bit IEEE float stereo WAV write/read round-trip.
        var tempDir = Path.Combine(Path.GetTempPath(), "HandPeg.Demucs60CTest." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var wavPath = Path.Combine(tempDir, "source.wav");
            var (wavL, wavR) = SynthesizeMultiToneStereo(16_384, DemucsSpec.TimelineSampleRate);
            DemucsWavCodec.WriteFloat32Stereo(wavPath, wavL, wavR, DemucsSpec.TimelineSampleRate);
            var headerOk = DemucsWavCodec.TryReadHeader(wavPath, out var hRate, out var hFrames) && hRate == DemucsSpec.TimelineSampleRate && hFrames == 16_384;
            var (readL, readR, readRate) = DemucsWavCodec.ReadFloat32Stereo(wavPath);
            expect(headerOk && readRate == DemucsSpec.TimelineSampleRate && wavL.SequenceEqual(readL) && wavR.SequenceEqual(readR),
                "DemucsWavCodec writes and reads 32-bit IEEE float stereo WAV bit-for-bit identically");

            // 4. AudioStemService end-to-end orchestration over real DemucsWireProtocol shared MemoryMappedFile.
            using var fakeHost = new FakeDemucsWorkerHost(AiExecutionProvider.Cpu);
            var service = new AudioStemService(fakeHost);
            var opts = new DemucsSeparationOptions
            {
                ChunkSamples = 4096,
                OverlapRatio = 0.25,
                OutputDirectory = Path.Combine(tempDir, "stems"),
            };

            var (pcmL, pcmR) = SynthesizeMultiToneStereo(14_400, DemucsSpec.TimelineSampleRate);
            var (stems, provider) = service.SeparatePcmWithProviderAsync(pcmL, pcmR, DemucsSpec.TimelineSampleRate, opts, null, CancellationToken.None)
                .GetAwaiter().GetResult();
            var reconMetrics = DemucsOverlapAdd.MeasureReconstruction(pcmL, pcmR, stems);
            expect(stems.SampleRate == DemucsSpec.TimelineSampleRate && stems.SampleCount == pcmL.Length
                   && provider == AiExecutionProvider.Cpu && fakeHost.JobsHandled >= 4
                   && Math.Abs(reconMetrics.EnergyRatio - 1.0) < 0.01 && reconMetrics.SnrDb > 35.0,
                "AudioStemService streams chunks over shared MemoryMappedFile, reports DirectML->Cpu fallback provider, and preserves exact 48 kHz sample count");

            // 4b. AudioStemService.SeparateFileAsync end-to-end WAV decode -> separate -> atomic WAV write -> cache hit.
            var clipId = Guid.NewGuid();
            var trackId = Guid.NewGuid();
            var firstRun = service.SeparateFileAsync(wavPath, 0, 0, (double)wavL.Length / DemucsSpec.TimelineSampleRate, clipId, trackId, opts)
                .GetAwaiter().GetResult();
            var jobsAfterFirst = fakeHost.JobsHandled;
            var secondRun = service.SeparateFileAsync(wavPath, 0, 0, (double)wavL.Length / DemucsSpec.TimelineSampleRate, clipId, trackId, opts)
                .GetAwaiter().GetResult();
            var allFilesExist = firstRun.Group.Lanes.All(l => File.Exists(l.StemFilePath));
            expect(!firstRun.FromCache && secondRun.FromCache && fakeHost.JobsHandled == jobsAfterFirst
                   && firstRun.Group.ValidateAlignment(out _) && secondRun.Group.ValidateAlignment(out _) && allFilesExist,
                "AudioStemService.SeparateFileAsync writes 4 aligned stem WAVs and hits deterministic disk cache on repeat run");

            // 5. AudioStemGroup alignment validation (valid and invalid cases).
            var stemMap = AudioStemCatalog.All.ToDictionary(k => k, k => Path.Combine(tempDir, AudioStemCatalog.SlugOf(k) + ".wav"));
            var group = AudioStemGroup.Create(clipId, trackId, wavPath, 0,
                new AudioStemSampleSpan(DemucsSpec.TimelineSampleRate, DemucsSpec.Channels, 0, 16_384),
                stemMap, DemucsSpec.DefaultModelName, "Cpu", "abc123");
            var validOk = group.ValidateAlignment(out _);

            var badCountGroup = AudioStemProjectContract.DeserializeGroup(AudioStemProjectContract.SerializeGroup(group))!;
            badCountGroup.Lanes[1].SampleCount += 1;
            var catchesSampleDrift = !badCountGroup.ValidateAlignment(out _);

            var badStartGroup = AudioStemProjectContract.DeserializeGroup(AudioStemProjectContract.SerializeGroup(group))!;
            badStartGroup.Lanes[2].StartSample = 1;
            var catchesStartDrift = !badStartGroup.ValidateAlignment(out _);

            var missingStemGroup = AudioStemProjectContract.DeserializeGroup(AudioStemProjectContract.SerializeGroup(group))!;
            missingStemGroup.Lanes.RemoveAt(3);
            var catchesMissingStem = !missingStemGroup.ValidateAlignment(out _);

            expect(validOk && catchesSampleDrift && catchesStartDrift && catchesMissingStem,
                "AudioStemGroup.ValidateAlignment accepts aligned 4-stem groups and rejects sample drift, start offset mismatch, or missing stems");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
    }

    private static void SubLaneSerialization(Action<bool, string> expect)
    {
        // 1. 4-stem HTDemucs channel bijection.
        var bijectionOk = AudioStemCatalog.All.Count == 4;
        var seenChannels = new HashSet<int>();
        foreach (var kind in AudioStemCatalog.All)
        {
            var ch = AudioStemCatalog.HtDemucsChannelOf(kind);
            if (!seenChannels.Add(ch) || AudioStemCatalog.FromHtDemucsChannel(ch) != kind)
                bijectionOk = false;
            if (string.IsNullOrWhiteSpace(AudioStemCatalog.LabelOf(kind)) || string.IsNullOrWhiteSpace(AudioStemCatalog.SlugOf(kind)))
                bijectionOk = false;
        }

        expect(bijectionOk, "AudioStemCatalog defines an exact 1-to-1 bijection between the 4 HandPeg sub-lanes and HTDemucs v4 tensor channels");

        // 2. Build 4-stem group with per-lane audio filters and project onto TimelineTrackModel.
        var clipId = Guid.NewGuid();
        var trackId = Guid.NewGuid();
        var stemPaths = AudioStemCatalog.All.ToDictionary(k => k, k => $@"C:\Cache\stems\clip_{AudioStemCatalog.SlugOf(k)}.wav");
        var span = new AudioStemSampleSpan(DemucsSpec.TimelineSampleRate, DemucsSpec.Channels, StartSample: 24_000, SampleCount: 192_000, SourceMediaOffsetSeconds: 0.5);
        var group = AudioStemGroup.Create(clipId, trackId, @"C:\Media\gameplay.mkv", 0, span, stemPaths, DemucsSpec.DefaultModelName, "DirectML", "deadbeef01234567");
        group.GetLane(AudioStemKind.VoiceComms)!.AudioFilters = new TrackAudioFilters { StudioVoice = true, StudioVoiceMix = 90, HighPass = true, HighPassHz = 85 };
        group.GetLane(AudioStemKind.Music)!.GainDb = -6.5;
        group.GetLane(AudioStemKind.DrumsBass)!.IsMuted = true;
        group.Extra = new Dictionary<string, JsonElement>
        {
            ["futurePassFlag"] = JsonSerializer.SerializeToElement("preserved-60d"),
        };

        var projected = group.GetLane(AudioStemKind.VoiceComms)!.ToTimelineTrack(trackNumber: 1, clipStartSeconds: 10.0, clipEndSeconds: 14.0);
        expect(projected.Kind == TimelineTrackKind.Audio && projected.ParentTrackId == trackId && projected.Clips.Count == 1
               && projected.Clips[0].ParentClipId == clipId && projected.Clips[0].SourcePath == stemPaths[AudioStemKind.VoiceComms]
               && projected.AudioFilters?.StudioVoice == true,
            "AudioStemSubLane projects onto a parented TimelineTrackModel with a sample-aligned child audio clip and filters");

        // 3. ProjectFile JSON round-trip via ProjectStore.JsonOptions and ProjectFile.Extra["audioStemGroups"].
        var project = new ProjectFile
        {
            Format = ProjectFile.FormatName,
            Version = ProjectFile.CurrentVersion,
            WrittenBy = ProjectStore.WriterName,
            Name = "Demucs60C RoundTrip",
        };
        AudioStemProjectContract.AttachToProject(project, [group]);
        var projectJson = JsonSerializer.Serialize(project, ProjectStore.JsonOptions);
        var reloadedProject = JsonSerializer.Deserialize<ProjectFile>(projectJson, ProjectStore.JsonOptions);
        var reloadedGroups = reloadedProject is not null ? AudioStemProjectContract.ReadFromProject(reloadedProject) : [];
        var r = reloadedGroups.Count == 1 ? reloadedGroups[0] : null;

        var roundTripOk = r is not null
            && r.ValidateAlignment(out _)
            && r.Id == group.Id
            && r.ParentClipId == clipId
            && r.ParentTrackId == trackId
            && r.SampleRate == DemucsSpec.TimelineSampleRate
            && r.TotalSamples == 192_000
            && r.ExecutionProvider == "DirectML"
            && r.MuteParentAudio
            && r.GetLane(AudioStemKind.VoiceComms)?.AudioFilters?.StudioVoice == true
            && Math.Abs((r.GetLane(AudioStemKind.Music)?.GainDb ?? 0) - (-6.5)) < 1e-9
            && r.GetLane(AudioStemKind.DrumsBass)?.IsMuted == true
            && r.Extra is not null && r.Extra.TryGetValue("futurePassFlag", out var ext) && ext.GetString() == "preserved-60d";

        expect(roundTripOk, "AudioStemProjectContract round-trips all 4 sub-lanes, filters, alignment, and JsonExtensionData through ProjectFile");

        // 4. Standalone AudioStemManifest round-trip.
        var manifest = new AudioStemManifest { Groups = [group] };
        var reloadedManifest = AudioStemProjectContract.DeserializeManifest(AudioStemProjectContract.SerializeManifest(manifest));
        expect(reloadedManifest is { Format: AudioStemManifest.FormatName, Version: AudioStemManifest.CurrentVersion, Groups.Count: 1 }
               && reloadedManifest.Groups[0].ValidateAlignment(out _),
            "AudioStemManifest serializes and deserializes cleanly with format header and validated stem alignment");
    }

    private static void WorkerHandlerDispatch(Action<bool, string> expect)
    {
        if (FindWorkerProgram() is not { } program)
        {
            expect(false, "HandPeg.AiWorker.exe is built (tools\\AiWorker)");
            return;
        }

        // 1. Verify reflection discovery contract directly on HandPeg.AiWorker.dll (zero duplicate AiJobKind ownership).
        var workerDll = Path.ChangeExtension(program, ".dll");
        var workerAssembly = System.Reflection.Assembly.LoadFrom(workerDll);
        var handlerInterface = workerAssembly.GetType("HandPegApp.Tools.AiWorker.IAiJobHandler");
        var demucsType = workerAssembly.GetType("HandPegApp.Tools.AiWorker.DemucsHandler");
        var seenKinds = new HashSet<AiJobKind>();
        var duplicateKind = false;
        var demucsRegistered = false;

        // The handler contract's kinds by their type, not their name (as AiWorkerPerf60BTests reads them).
        var kindsProperty = handlerInterface?.GetProperties().Single(p => p.PropertyType == typeof(IReadOnlyList<AiJobKind>));
        if (handlerInterface is not null && kindsProperty is not null)
        {
            foreach (var type in workerAssembly.GetTypes())
            {
                if (type.IsAbstract || type.IsInterface || !handlerInterface.IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null)
                    continue;
                var instance = Activator.CreateInstance(type)!;
                var kinds = (IReadOnlyList<AiJobKind>)kindsProperty.GetValue(instance)!;
                foreach (var kind in kinds)
                {
                    if (!seenKinds.Add(kind))
                        duplicateKind = true;
                }

                if (type == demucsType)
                    demucsRegistered = kinds.Contains(DemucsWireProtocol.SeparateJobKind) && kinds.Contains(DemucsWireProtocol.ProbeJobKind);
                (instance as IDisposable)?.Dispose();
            }
        }

        expect(demucsRegistered && !duplicateKind,
            "HandPeg.AiWorker assembly registers DemucsHandler (Separate + Probe) via reflection with zero AiJobKind collisions");

        // 2. Live worker IPC probe when host memory floor permits spawning HandPeg.AiWorker.exe.
        var arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        using var host = new AiWorkerHost(program, () => true, () => new AiHardware(-1, 0, 0, false, arm64), () => "HandPegDemucsGoldenNoRing");
        var probe = host.RunAsync(
            new AiJobRequest(DemucsWireProtocol.ProbeJobKind, DemucsWireProtocol.ModelId, Flags: (int)(DemucsJobFlags.PreferDirectMl | DemucsJobFlags.AllowCpuFallback)),
            TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();

        var deferredByMemoryFloor = probe.Status == AiJobStatus.Cancelled && probe.Message.Contains("Too little free memory", StringComparison.OrdinalIgnoreCase);
        var probeOk = deferredByMemoryFloor || probe.Status is AiJobStatus.Done or AiJobStatus.ModelMissing;
        expect(probeOk, "AiWorkerService serves DemucsHandler Probe (Done, ModelMissing, or memory-floor deferred; never Unsupported)");

        var badPayloadOk = deferredByMemoryFloor;
        if (!deferredByMemoryFloor)
        {
            var badPayload = host.RunAsync(
                new AiJobRequest(DemucsWireProtocol.SeparateJobKind, DemucsWireProtocol.ModelId, Input: "invalid-prefix"u8.ToArray()),
                TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
            badPayloadOk = badPayload.Status == AiJobStatus.Failed;
        }

        expect(badPayloadOk, "DemucsHandler rejects malformed shared-memory mapping payloads");
    }

    // Deterministic 4-stem partition-of-unity separator: at every sample, stem0 + stem1 + stem2 + stem3 == mix exactly.
    // Uses both constant-ratio stem (VoiceComms = 0.35) and position-varying spectral/gain weights across the other 3 stems.
    private static float[] PartitionOfUnitySeparator(ReadOnlyMemory<float> planarStereo, int chunkSamples, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var src = planarStereo.Span;
        var stemStride = DemucsSpec.Channels * chunkSamples;
        var output = new float[DemucsSpec.StemCount * stemStride];

        for (var i = 0; i < chunkSamples; i++)
        {
            var xL = src[i];
            var xR = src[chunkSamples + i];

            // Position-varying partition of unity: w0 + w1 + w2 + w3 == 1.0f exactly.
            var phase = 2f * MathF.PI * i / Math.Max(1, chunkSamples);
            var w0 = 0.35f; // constant ratio to verify zero seam ripple
            var w1 = 0.25f + 0.08f * MathF.Sin(phase);
            var w2 = 0.20f + 0.05f * MathF.Cos(2f * phase);
            var w3 = 1.0f - w0 - w1 - w2;

            output[0 * stemStride + i] = xL * w0;
            output[0 * stemStride + chunkSamples + i] = xR * w0;

            output[1 * stemStride + i] = xL * w1;
            output[1 * stemStride + chunkSamples + i] = xR * w1;

            output[2 * stemStride + i] = xL * w2;
            output[2 * stemStride + chunkSamples + i] = xR * w2;

            output[3 * stemStride + i] = xL * w3;
            output[3 * stemStride + chunkSamples + i] = xR * w3;
        }

        return output;
    }

    private static (float[] Left, float[] Right) SynthesizeMultiToneStereo(int samples, int sampleRate)
    {
        var left = new float[samples];
        var right = new float[samples];
        for (var i = 0; i < samples; i++)
        {
            var t = (double)i / sampleRate;
            left[i] = (float)(0.40 * Math.Sin(2 * Math.PI * 220.0 * t)
                + 0.25 * Math.Sin(2 * Math.PI * 880.0 * t + 0.4)
                + 0.15 * Math.Cos(2 * Math.PI * 2400.0 * t));
            right[i] = (float)(0.35 * Math.Cos(2 * Math.PI * 330.0 * t + 0.2)
                + 0.25 * Math.Sin(2 * Math.PI * 1320.0 * t)
                + 0.10 * Math.Sin(2 * Math.PI * 3100.0 * t + 0.9));
        }

        return (left, right);
    }

    private static double Correlation(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            na += (double)a[i] * a[i];
            nb += (double)b[i] * b[i];
        }

        return na > 0 && nb > 0 ? dot / Math.Sqrt(na * nb) : 0;
    }

    private static string? FindWorkerProgram()
    {
        if (File.Exists(AiWorkerHost.DefaultProgram))
            return AiWorkerHost.DefaultProgram;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var bin = Path.Combine(dir.FullName, "tools", "AiWorker", "bin");
            if (!Directory.Exists(bin))
                continue;
            var hit = Directory.EnumerateFiles(bin, AiWorkerProtocol.ExecutableName, SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (hit is not null)
                return hit;
        }

        return null;
    }

    private sealed class SyncProgress(Action<DemucsProgress> onReport) : IProgress<DemucsProgress>
    {
        public void Report(DemucsProgress value) => onReport(value);
    }

    /// <summary>In-process fake IAiWorkerHost speaking the real DemucsWireProtocol shared MemoryMappedFile contract.</summary>
    private sealed unsafe class FakeDemucsWorkerHost(AiExecutionProvider simulatedProvider) : IAiWorkerHost
    {
        public int JobsHandled { get; private set; }
        public AiWorkerState State => AiWorkerState.Ready;
        public int Generation => 1;
        public AiPlacement Placement => new(simulatedProvider, AiDeviceKind.Processor, -1, 0, false, "Simulated CPU fallback.");
        public bool EnsureStarted() => true;
        public void Kill() { }
        public void Dispose() { }

        public Task<AiJobResult> RunAsync(AiJobRequest request, TimeSpan timeout, CancellationToken cancel = default)
        {
            cancel.ThrowIfCancellationRequested();
            if (request.Kind != DemucsWireProtocol.SeparateJobKind)
                return Task.FromResult(AiJobResult.Of(AiJobStatus.Done, "Probed."));

            if (!DemucsWireProtocol.TryDecodeMappingPayload(request.Input.Span, out var mappingName))
                return Task.FromResult(AiJobResult.Of(AiJobStatus.Failed, "Bad mapping name."));

            using var mapping = MemoryMappedFile.OpenExisting(mappingName);
            using var view = mapping.CreateViewAccessor();
            byte* ptr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            try
            {
                ptr += view.PointerOffset;
                var header = (DemucsSharedHeader*)ptr;
                var chunkSamples = header->ChunkSamples;
                var input = new ReadOnlySpan<float>(ptr + header->InputOffsetBytes, DemucsSpec.Channels * chunkSamples).ToArray();
                var output = PartitionOfUnitySeparator(input, chunkSamples, cancel);
                output.AsSpan().CopyTo(new Span<float>(ptr + header->OutputOffsetBytes, output.Length));
                Volatile.Write(ref header->CompletedChunks, 1);
                Volatile.Write(ref header->UsedProvider, (int)simulatedProvider);
                JobsHandled++;
                return Task.FromResult(new AiJobResult(AiJobStatus.Done, ReadOnlyMemory<byte>.Empty, (int)simulatedProvider, 0, 1.0, "OK"));
            }
            finally
            {
                view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }
}
