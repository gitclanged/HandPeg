using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;
using HandPegApp.Services.Audio;
using HandPegApp.Tools.AiWorker;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0C head-start contract tests:
///   1. Optional NVIDIA CUDA acceleration pack manifest pinning, local drop-in detection, staged SHA-256 verification,
///      seamless DirectML fallback when absent/incomplete/ARM64/driverless, and CUDA DX12 interop ABI/safety;
///   2. Deterministic speaker-embedding clustering for multiple hosts on one shared room mic upgrading Couch Voice Auto-Switcher;
///   3. Low-priority --idle-indexer background semantic clip indexer CLI parsing, pause-on-playback/export guards, batch throttling,
///      incremental fingerprinting, atomic persistence, and deterministic semantic search.
/// </summary>
public static class CudaDiarize60CTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return Case("cuda-60c-pack-manifest-fallback", "# Pass 6.0C: optional CUDA pack pinned manifest, local drop-in detection, SHA-256 staging, seamless DirectML fallback and DX12 interop ABI.", CudaPackAndInterop);
        yield return Case("diarize-60c-speaker-clustering", "# Pass 6.0C: deterministic speaker-embedding clustering on one shared room mic, VoiceSceneSolver integration and worker payload round-trip.", SpeakerClustering);
        yield return Case("idle-indexer-60c-throttling", "# Pass 6.0C: --idle-indexer CLI, pause-on-playback/export/battery/Frame-1 guards, batch throttling, atomic persistence and semantic search.", IdleIndexerThrottling);
    }

    // ----- 1: CUDA pack manifest, drop-in, SHA-256 staging, fallback & DX12 interop -----

    private static void CudaPackAndInterop(Action<bool, string> expect)
    {
        expect(CudaPackManager.IsManifestPinned(), "CUDA pack pinned manifest: every entry is HTTPS with 64-hex SHA-256, positive byte size, and required onnxruntime_providers_cuda.dll");
        expect(CudaPackManager.PinnedFiles.Any(f => f.Name == "onnxruntime_providers_cuda.dll" && f.Required)
               && CudaPackManager.PinnedFiles.Any(f => f.Name == "onnxruntime_providers_shared.dll" && f.Required)
               && CudaPackManager.PinnedFiles.Any(f => f.Name == "cudart64_12.dll" && f.Required)
               && CudaPackManager.PinnedFiles.Any(f => f.Name == "cublas64_12.dll" && f.Required)
               && CudaPackManager.PinnedFiles.Any(f => f.Name == "cudnn64_9.dll" && f.Required),
            "CUDA pack covers onnxruntime_providers_cuda, shared bridge, and minimal CUDA 12 / cuDNN 9 runtime DLLs");

        var root = Path.Combine(Path.GetTempPath(), "HandPegCuda60C_" + Environment.ProcessId + "_" + Environment.TickCount64);
        var emptyDir = Path.Combine(root, "empty");
        var dropInDir = Path.Combine(root, "dropin");
        var managedDir = Path.Combine(root, "managed");
        Directory.CreateDirectory(emptyDir);
        Directory.CreateDirectory(dropInDir);
        Directory.CreateDirectory(managedDir);

        try
        {
            // Fallback cases: missing pack, ARM64, no NVIDIA driver, disabled CUDA preference.
            var absent = CudaPackManager.Probe(preferCuda: true, hasNvidiaDriver: true, isArm64: false, searchFolders: [emptyDir]);
            var arm64 = CudaPackManager.Probe(preferCuda: true, hasNvidiaDriver: true, isArm64: true, searchFolders: [emptyDir]);
            var noDriver = CudaPackManager.Probe(preferCuda: true, hasNvidiaDriver: false, isArm64: false, searchFolders: [emptyDir]);
            var disabled = CudaPackManager.Probe(preferCuda: false, hasNvidiaDriver: true, isArm64: false, searchFolders: [emptyDir]);
            expect(!absent.CudaAvailable && absent.Resolution == CudaPackResolution.FallbackDirectMl && absent.EffectiveProvider == AiExecutionProvider.DirectML
                   && !arm64.CudaAvailable && arm64.Resolution == CudaPackResolution.FallbackDirectMl
                   && !noDriver.CudaAvailable && noDriver.Resolution == CudaPackResolution.FallbackDirectMl
                   && !disabled.CudaAvailable && disabled.Resolution == CudaPackResolution.FallbackDirectMl,
                "absent pack, ARM64, missing nvcuda.dll, and CUDA-disabled all fall back seamlessly to DirectML");

            // Synthetic 2-file manifest for deterministic pure-C# staging, SHA-256 verification and local drop-in tests.
            var dllA = Encoding.UTF8.GetBytes("HANDPEG-CUDA-EP-TEST-PAYLOAD-A");
            var dllB = Encoding.UTF8.GetBytes("HANDPEG-CUDART-TEST-PAYLOAD-B");
            var hashA = Convert.ToHexStringLower(SHA256.HashData(dllA));
            var hashB = Convert.ToHexStringLower(SHA256.HashData(dllB));
            const string ZipUrl = "https://example.invalid/handpeg-cuda-pack-test.zip";
            IReadOnlyList<CudaPackFile> syntheticManifest =
            [
                new("cudart64_12.dll", ZipUrl, hashB, dllB.Length, "bin/cudart64_12.dll", Required: true, Role: "runtime"),
                new("onnxruntime_providers_cuda.dll", ZipUrl, hashA, dllA.Length, "bin/onnxruntime_providers_cuda.dll", Required: true, Role: "provider"),
            ];

            // Partial drop-in (only 1 of 2 required DLLs) still falls back to DirectML.
            File.WriteAllBytes(Path.Combine(dropInDir, "cudart64_12.dll"), dllB);
            var partial = CudaPackManager.Probe(preferCuda: true, hasNvidiaDriver: true, isArm64: false, searchFolders: [dropInDir], manifest: syntheticManifest);
            expect(!partial.CudaAvailable && partial.Resolution == CudaPackResolution.FallbackDirectMl && partial.MissingRequired.SequenceEqual(["onnxruntime_providers_cuda.dll"]),
                "partial CUDA pack reports the missing required DLL and falls back seamlessly to DirectML");

            // Complete local drop-in (no stamp file) -> CudaReady with Origin = LocalDropIn, zero downloads.
            File.WriteAllBytes(Path.Combine(dropInDir, "onnxruntime_providers_cuda.dll"), dllA);
            var localReady = CudaPackManager.Probe(preferCuda: true, hasNvidiaDriver: true, isArm64: false, searchFolders: [dropInDir], manifest: syntheticManifest);
            var downloadCalls = 0;
            var alreadyThere = CudaPackManager.InstallAsync(dropInDir, syntheticManifest, progress: null, CancellationToken.None,
                (_, _, _, _, _) =>
                {
                    downloadCalls++;
                    return Task.FromResult("");
                }).GetAwaiter().GetResult();
            expect(localReady.CudaAvailable && localReady.Origin == CudaPackOrigin.LocalDropIn && localReady.ProviderName == CudaPackManager.CudaProviderName
                   && alreadyThere == 0 && downloadCalls == 0,
                "local drop-in DLLs are detected as LocalDropIn, mark CUDA ready, and skip download without overwriting");

            // Staged download: tampered SHA-256 fails closed and leaves managedDir completely untouched.
            var zipPath = Path.Combine(root, "pack.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "bin/cudart64_12.dll", dllB);
                WriteZipEntry(zip, "bin/onnxruntime_providers_cuda.dll", dllA);
            }

            IReadOnlyList<CudaPackFile> tamperedManifest =
            [
                syntheticManifest[0],
                syntheticManifest[1] with { Sha256 = new string('0', 64) },
            ];
            var rejected = false;
            try
            {
                _ = CudaPackManager.InstallAsync(managedDir, tamperedManifest, progress: null, CancellationToken.None, LocalZipCopy(zipPath)).GetAwaiter().GetResult();
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }

            expect(rejected && Directory.GetFiles(managedDir).Length == 0,
                "SHA-256 mismatch fails closed in staging and leaves the live CUDA folder untouched");

            // Valid staged download installs both DLLs + stamp and reports ManagedDownload.
            var installedCount = CudaPackManager.InstallAsync(managedDir, syntheticManifest, progress: null, CancellationToken.None, LocalZipCopy(zipPath)).GetAwaiter().GetResult();
            var managedProbe = CudaPackManager.Probe(preferCuda: true, hasNvidiaDriver: true, isArm64: false, searchFolders: [managedDir], manifest: syntheticManifest);
            expect(installedCount == 2 && managedProbe.CudaAvailable && managedProbe.Origin == CudaPackOrigin.ManagedDownload
                   && CudaPackManager.ComputeFileSha256(Path.Combine(managedDir, "onnxruntime_providers_cuda.dll")) == hashA,
                "valid staged download verifies SHA-256, moves DLLs atomically, writes manifest stamp, and resolves ManagedDownload");

            // CUDA DX12 interop ABI struct sizes, field offsets, descriptors, and safe non-NVIDIA probe.
            expect(Unsafe.SizeOf<CuExternalMemoryHandleDesc>() == CuExternalMemoryHandleDesc.ExpectedSize
                   && Marshal.SizeOf<CuExternalMemoryHandleDesc>() == 104
                   && Unsafe.SizeOf<CuExternalMemoryBufferDesc>() == 88
                   && Unsafe.SizeOf<CuExternalSemaphoreHandleDesc>() == 96
                   && Unsafe.SizeOf<CuExternalSemaphoreWaitParams>() == 144
                   && Unsafe.SizeOf<CuExternalSemaphoreSignalParams>() == 144,
                "CUDA DX12 interop structs match Win64 cuda.h ABI sizes (104, 88, 96, 144, 144)");

            var heapDesc = CudaDx12Interop.BuildHeapDescriptor(0x1234, 0, 1UL << 24);
            var resDesc = CudaDx12Interop.BuildResourceDescriptor(0x5678, 0, 1UL << 20, dedicated: true);
            var fenceDesc = CudaDx12Interop.BuildFenceDescriptor(0x9ABC, 0);
            var waitParams = CudaDx12Interop.BuildFenceWaitParams(42);
            var signalParams = CudaDx12Interop.BuildFenceSignalParams(43);
            var packedLuid = CudaDx12Interop.PackLuid([0x78, 0x56, 0x34, 0x12, 0x01, 0x00, 0x00, 0x00]);
            expect(heapDesc is { Type: CuExternalMemoryHandleType.D3D12Heap, Win32Handle: 0x1234, Size: 1UL << 24, Flags: 0 }
                   && resDesc is { Type: CuExternalMemoryHandleType.D3D12Resource, Flags: (uint)CuExternalMemoryFlags.Dedicated }
                   && fenceDesc is { Type: CuExternalSemaphoreHandleType.D3D12Fence, Win32Handle: 0x9ABC }
                   && waitParams.FenceValue == 42 && signalParams.FenceValue == 43
                   && packedLuid == 0x0000_0001_1234_5678L,
                "CUDA DX12 descriptors (D3D12Heap, dedicated D3D12Resource, D3D12Fence, timeline wait/signal, LUID pack) populate exact ABI fields");

            var created = CudaDx12Interop.TryCreateForLuid(0x7FFF_FFFF_FFFF_FFFFL, out var ctx, out var interopReason);
            ctx?.Dispose();
            expect(!created && interopReason.Length > 0, "TryCreateForLuid fails gracefully with a diagnostic reason when the requested LUID or nvcuda.dll is absent");
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    // ----- 2: Speaker-embedding clustering determinism & VoiceSceneSolver upgrade -----

    private static void SpeakerClustering(Action<bool, string> expect)
    {
        const int SampleRate = 16_000;

        // Three acoustically distinct synthetic voices on one shared room mic:
        //   Host A (deep baritone ~110 Hz, strong low harmonics): 0.0-4.0s and 10.5-14.0s
        //   Host B (tenor/alto ~210 Hz, mid-band formants):       4.5-8.5s and 14.5-17.5s
        //   Host C (high soprano ~330 Hz, bright harmonics):      18.0-21.5s
        // Plus quiet room noise floor throughout so adaptive floor calibration works identically to a real room mic.
        var totalSeconds = 22.0;
        var roomMic = new float[(int)(totalSeconds * SampleRate)];
        AddVoiceSegment(roomMic, SampleRate, 0.2, 4.0, f0Hz: 110.0, formantHz: 420.0, bright: 0.15f, amplitude: 0.35f);
        AddVoiceSegment(roomMic, SampleRate, 4.5, 8.5, f0Hz: 215.0, formantHz: 1350.0, bright: 0.45f, amplitude: 0.32f);
        AddVoiceSegment(roomMic, SampleRate, 10.0, 13.8, f0Hz: 112.0, formantHz: 430.0, bright: 0.16f, amplitude: 0.34f);
        AddVoiceSegment(roomMic, SampleRate, 14.3, 17.6, f0Hz: 212.0, formantHz: 1320.0, bright: 0.44f, amplitude: 0.33f);
        AddVoiceSegment(roomMic, SampleRate, 18.1, 21.6, f0Hz: 335.0, formantHz: 2650.0, bright: 0.85f, amplitude: 0.30f);

        var options = new DiarizationOptions
        {
            WindowSeconds = 1.0,
            StepSeconds = 0.25,
            ExpectedSpeakers = 3,
        };

        var run1 = DiarizationHandler.Diarize(roomMic, SampleRate, options);
        var run2 = DiarizationHandler.Diarize(roomMic, SampleRate, options);
        var bitIdentical = run1.SpeakerCount == run2.SpeakerCount
            && run1.Turns.Count == run2.Turns.Count
            && run1.Turns.SequenceEqual(run2.Turns)
            && run1.Centroids.Count == run2.Centroids.Count
            && Enumerable.Range(0, run1.Centroids.Count).All(i => run1.Centroids[i].SequenceEqual(run2.Centroids[i]));
        expect(bitIdentical, "diarization clustering is bit-identical across repeated runs (zero RNG)");

        // Canonical speaker order: Speaker 0 appears first (0.2-4.0s and 10.0-13.8s), Speaker 1 second (4.5-8.5s and 14.3-17.6s), Speaker 2 third (18.1-21.6s).
        int DominantSpeakerIn(double from, double to) =>
            run1.Turns
                .Where(t => t.EndSeconds > from && t.StartSeconds < to)
                .GroupBy(t => t.SpeakerIndex)
                .OrderByDescending(g => g.Sum(t => Math.Min(t.EndSeconds, to) - Math.Max(t.StartSeconds, from)))
                .Select(g => g.Key)
                .DefaultIfEmpty(-1)
                .First();

        var sA1 = DominantSpeakerIn(0.5, 3.5);
        var sB1 = DominantSpeakerIn(5.0, 8.0);
        var sA2 = DominantSpeakerIn(10.5, 13.3);
        var sB2 = DominantSpeakerIn(14.8, 17.1);
        var sC1 = DominantSpeakerIn(18.6, 21.1);
        expect(run1.SpeakerCount == 3 && sA1 == 0 && sB1 == 1 && sA2 == 0 && sB2 == 1 && sC1 == 2,
            "three hosts on one shared room mic separate into canonical speakers 0, 1, 2 and re-identify returning speakers consistently");

        // Auto speaker-count inference (ExpectedSpeakers = null) keeps a single-host monologue as 1 cluster.
        var monologue = new float[8 * SampleRate];
        AddVoiceSegment(monologue, SampleRate, 0.5, 7.5, f0Hz: 145.0, formantHz: 650.0, bright: 0.25f, amplitude: 0.30f);
        var monoResult = DiarizationHandler.Diarize(monologue, SampleRate, new DiarizationOptions { ExpectedSpeakers = null });
        expect(monoResult.SpeakerCount == 1 && monoResult.Turns.All(t => t.SpeakerIndex == 0),
            "single-host monologue stays 1 cluster without false splitting under auto speaker-count inference");

        // Couch Voice Auto-Switcher integration: SolveRoomMic feeds virtual per-speaker tracks into VoiceSceneSolver.
        var switched = DiarizationHandler.SolveRoomMic(roomMic, SampleRate, options, new VoiceSceneSettings { MinShotSeconds = 1.5, ReactionAfterSeconds = 0 });
        var distinctShotMics = switched.Shots.Where(s => s.Kind == VoiceShotKind.Speaker).Select(s => s.Mic).Distinct().OrderBy(static m => m).ToArray();
        var contiguous = switched.Shots.Count >= 4
            && Math.Abs(switched.Shots[0].Start) < 1e-6
            && Math.Abs(switched.Shots[^1].End - totalSeconds) < 0.05
            && Enumerable.Range(1, switched.Shots.Count - 1).All(i => Math.Abs(switched.Shots[i].Start - switched.Shots[i - 1].End) < 1e-6);
        expect(switched.VirtualMicLevels.Length == 3 && contiguous && distinctShotMics.SequenceEqual([0, 1, 2]),
            "SolveRoomMic upgrades Couch Voice Auto-Switcher with contiguous speaker shots for all 3 diarized hosts");

        // Worker job payload round-trip (16 kHz mono PCM16 -> UTF-8 turn lines -> ParseTurns).
        var payload = new byte[AiControlLayout.PayloadWindowBytes];
        var pcmSamples = Math.Min(roomMic.Length, 10 * SampleRate);
        var pcm16 = MemoryMarshal.Cast<byte, short>(payload.AsSpan(0, pcmSamples * 2));
        for (var i = 0; i < pcmSamples; i++)
            pcm16[i] = (short)Math.Clamp(MathF.Round(roomMic[i] * 32767f), short.MinValue, short.MaxValue);

        var slot = new AiJobSlot
        {
            InputBytes = pcmSamples * 2,
            Param0 = SampleRate,
            Param1 = 2,
        };
        var status = DiarizationHandler.RunJob(ref slot, payload, out var msg);
        var parsedTurns = status == AiJobStatus.Done ? DiarizationHandler.ParseTurns(Encoding.UTF8.GetString(payload, 0, slot.OutputBytes)) : [];
        expect(status == AiJobStatus.Done && slot.OutputBytes > 0 && parsedTurns.Count >= 2 && msg.Contains("Diarized", StringComparison.Ordinal),
            "DiarizationHandler.RunJob round-trips PCM16 payload into parseable UTF-8 speaker turn lines");
    }

    // ----- 3: --idle-indexer CLI, pause-on-playback/export guards, batch throttling & search -----

    private static void IdleIndexerThrottling(Action<bool, string> expect)
    {
        var root = Path.Combine(Path.GetTempPath(), "HandPegIdleIndexer60C_" + Environment.ProcessId + "_" + Environment.TickCount64);
        var mediaDir = Path.Combine(root, "clips");
        var indexPath = Path.Combine(root, "semantic-index.json");
        Directory.CreateDirectory(mediaDir);

        try
        {
            // CLI argument formatting & strict parsing.
            var args = new IdleIndexerArguments(mediaDir, indexPath, ParentProcessId: 4242, MaxClipsPerBatch: 3, ThrottleDelayMs: 25, RunOnce: true, PauseOnBattery: true);
            var tokens = SplitArgs(args.Format());
            var reparsed = IdleIndexerArguments.Parse(tokens);
            expect(reparsed == args
                   && IdleIndexerArguments.Parse([IdleSemanticIndexer.Argument, "--folder", mediaDir]) is null
                   && IdleIndexerArguments.Parse([IdleSemanticIndexer.Argument, "--folder", mediaDir, "--index", indexPath, "--batch", "0"]) is null
                   && IdleIndexerArguments.Parse(["--other"]) is null,
                "--idle-indexer CLI arguments round-trip cleanly and reject missing or invalid values");

            // Controllable environment probes for deterministic pause-on-playback / export / hold / battery / Frame-1 checks.
            var isPlaying = false;
            var isExporting = false;
            var isHeld = false;
            var isOnBattery = false;
            var frameOne = false;
            var env = new IdleIndexerEnvironment
            {
                IsPlaying = () => isPlaying,
                IsExporting = () => isExporting,
                IsBackgroundHeld = () => isHeld,
                IsUserPaused = () => false,
                IsOnBattery = () => isOnBattery,
                IsFrameOneDrawn = () => frameOne,
                IsUnderMemoryPressure = () => false,
            };

            using var indexer = new IdleSemanticIndexer(indexPath, env)
            {
                MaxClipsPerBatch = 2,
                ThrottleDelayMs = 0,
                PauseOnBattery = true,
                RequireFrameOne = true,
            };

            var clips = new SemanticClipInput[]
            {
                new("c1", Path.Combine(mediaDir, "boss_clutch_win.mp4"), "Final Boss Clutch Win", ["gaming", "boss", "clutch"], 12.5, "unbelievable final boss victory"),
                new("c2", Path.Combine(mediaDir, "couch_laugh_reaction.mp4"), "Couch Laugh Reaction", ["reaction", "podcast", "laugh"], 6.0, "everyone laughing on the couch"),
                new("c3", Path.Combine(mediaDir, "sunset_timelapse.mp4"), "Mountain Sunset Timelapse", ["nature", "timelapse", "orange"], 24.0, "golden hour mountain ridge"),
                new("c4", Path.Combine(mediaDir, "ace_headshot_clip.mp4"), "Sniper Ace Headshot", ["gaming", "fps", "ace"], 9.2, "triple sniper headshot clutch"),
                new("c5", Path.Combine(mediaDir, "synth_intro_stinger.mp4"), "Neon Synth Intro", ["motion", "intro", "music"], 4.0, "retro synth wave title card"),
            };
            foreach (var c in clips)
                indexer.EnqueueClip(c);

            // Guard 1: Before Frame 1 -> paused, 0 clips indexed.
            var beforeFrame1 = indexer.RunCycleAsync().GetAwaiter().GetResult();
            expect(beforeFrame1 == 0 && indexer.CurrentPauseReason().HasFlag(IdleIndexerPauseReason.BeforeFrameOne) && indexer.GetTelemetry().IndexedCount == 0,
                "before Frame 1: indexer stays paused and indexes 0 clips (Law 1)");

            frameOne = true;

            // Guard 2: Pause on playback (env + explicit BeginPlaybackGuard).
            isPlaying = true;
            var whilePlaying = indexer.RunCycleAsync().GetAwaiter().GetResult();
            var playReason = indexer.CurrentPauseReason();
            isPlaying = false;
            using (var playScope = indexer.BeginPlaybackGuard())
                playReason |= indexer.CurrentPauseReason();
            expect(whilePlaying == 0 && playReason == IdleIndexerPauseReason.Playing && indexer.GetTelemetry().IndexedCount == 0,
                "pause-on-playback guard halts indexing immediately during playback (Law 3)");

            // Guard 3: Pause on export (env + explicit BeginExportGuard).
            isExporting = true;
            var whileExporting = indexer.RunCycleAsync().GetAwaiter().GetResult();
            var exportReason = indexer.CurrentPauseReason();
            isExporting = false;
            using (var exportScope = indexer.BeginExportGuard())
                exportReason |= indexer.CurrentPauseReason();
            expect(whileExporting == 0 && exportReason == IdleIndexerPauseReason.Exporting && indexer.GetTelemetry().IndexedCount == 0,
                "pause-on-export guard halts indexing immediately while an export runs");

            // Guard 4: Background hold and battery guards.
            isHeld = true;
            var holdReason = indexer.CurrentPauseReason();
            isHeld = false;
            isOnBattery = true;
            var batteryReason = indexer.CurrentPauseReason();
            isOnBattery = false;
            expect(holdReason == IdleIndexerPauseReason.BackgroundHold && batteryReason == IdleIndexerPauseReason.OnBattery && indexer.CanRunNow,
                "background hold and battery guards pause indexing and clear cleanly once conditions lift");

            // Batch throttling: MaxClipsPerBatch = 2 processes 2, then 2, then 1 across three cycles.
            var batch1 = indexer.RunCycleAsync().GetAwaiter().GetResult();
            var midTelemetry = indexer.GetTelemetry();
            var batch2 = indexer.RunCycleAsync().GetAwaiter().GetResult();
            var batch3 = indexer.RunCycleAsync().GetAwaiter().GetResult();
            expect(batch1 == 2 && midTelemetry.PendingCount == 3 && batch2 == 2 && batch3 == 1 && indexer.GetTelemetry().IndexedCount == 5 && indexer.GetTelemetry().PendingCount == 0,
                "batch throttling bounds each cycle to MaxClipsPerBatch (2, 2, 1) until the queue drains");

            // Incremental fingerprinting: re-enqueuing unchanged clips skips all 5 without rewriting.
            foreach (var c in clips)
                indexer.EnqueueClip(c);
            var reindexed = indexer.RunCycleAsync().GetAwaiter().GetResult() + indexer.RunCycleAsync().GetAwaiter().GetResult() + indexer.RunCycleAsync().GetAwaiter().GetResult();
            expect(reindexed == 0 && indexer.GetTelemetry().SkippedUnchangedCount == 5,
                "unchanged clips are skipped incrementally by file fingerprint (0 redundant re-indexes)");

            // Atomic persistence & deterministic semantic search ranking.
            using var reloaded = new IdleSemanticIndexer(indexPath, env) { RequireFrameOne = false };
            var loadedCount = reloaded.LoadIndex();
            var gamingHits = reloaded.Search("boss clutch victory");
            var gamingHitsRepeat = reloaded.Search("boss clutch victory");
            var natureHits = reloaded.Search("mountain sunset golden");
            var sameHits = gamingHits.Count == gamingHitsRepeat.Count
                && Enumerable.Range(0, gamingHits.Count).All(i =>
                    gamingHits[i].ClipId == gamingHitsRepeat[i].ClipId
                    && gamingHits[i].Score == gamingHitsRepeat[i].Score
                    && gamingHits[i].MatchedTerms.SequenceEqual(gamingHitsRepeat[i].MatchedTerms));
            expect(loadedCount == 5
                   && gamingHits.Count >= 1 && gamingHits[0].ClipId == "c1"
                   && sameHits
                   && natureHits.Count >= 1 && natureHits[0].ClipId == "c3",
                "atomic semantic-index.json reloads all 5 records and ranks semantic queries deterministically");
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    // ----- Helpers -----

    private static void WriteZipEntry(ZipArchive archive, string entryPath, byte[] bytes)
    {
        var entry = archive.CreateEntry(entryPath, CompressionLevel.Fastest);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static Func<string, string, string, IProgress<InstallProgress>, CancellationToken, Task<string>> LocalZipCopy(string zipPath) =>
        (_, destination, _, _, _) =>
        {
            File.Copy(zipPath, destination, overwrite: true);
            return Task.FromResult(CudaPackManager.ComputeFileSha256(destination));
        };

    private static void AddVoiceSegment(float[] buffer, int sampleRate, double startSeconds, double endSeconds, double f0Hz, double formantHz, float bright, float amplitude)
    {
        var start = Math.Clamp((int)(startSeconds * sampleRate), 0, buffer.Length);
        var end = Math.Clamp((int)(endSeconds * sampleRate), start, buffer.Length);
        for (var i = start; i < end; i++)
        {
            var t = i / (double)sampleRate;
            var envelope = 0.75 + 0.25 * Math.Sin(2.0 * Math.PI * 3.2 * t);
            var voice = 0.55 * Math.Sin(2.0 * Math.PI * f0Hz * t)
                + 0.30 * Math.Sin(2.0 * Math.PI * 2.0 * f0Hz * t + 0.3)
                + (0.25 + 0.35 * bright) * Math.Sin(2.0 * Math.PI * formantHz * t)
                + 0.20 * bright * Math.Sin(2.0 * Math.PI * (formantHz * 1.45) * t);
            buffer[i] += (float)(amplitude * envelope * voice);
        }
    }

    private static List<string> SplitArgs(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            result.Add(current.ToString());
        return result;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
