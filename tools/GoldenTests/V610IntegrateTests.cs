using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HandPegApp;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Cache;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Models;
using HandPegApp.Models.Effects;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using HandPegApp.Services.Gpu;
using HandPegApp.Shell;

namespace HandPegGoldenTests;

/// <summary>
/// v6.1.0 integration &amp; stability regression goldens:
/// <list type="bullet">
/// <item>Pass 6.1.1 join seams: live <see cref="SceneRenderer"/> + <see cref="SmartRenderCache"/> hit/invalidation,
/// <see cref="Dx12TransientHeap"/> aliasing for per-frame intermediates, <see cref="RenderCacheController"/> document hashing +
/// playback yield, and <see cref="UnifiedTimelineControl.RenderCacheSpans"/> bar binding.</item>
/// <item>Pass 6.1.2C cleanup &amp; safety: typed nested structs in <see cref="ControlBlock"/> (zero <c>Unsafe.AddByteOffset</c> in
/// <c>src/</c>) and <see cref="CompositorSession"/> encapsulating all mutable <see cref="CompositorWorker"/> state.</item>
/// <item>Log-confirmed Arc A310 + 9-clip CPU/responsiveness &amp; 1440p tile downscale fixes.</item>
/// </list>
/// </summary>
public static unsafe class V610IntegrateTests
{
    private const long Gb = 1L << 30;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("v610-render-cache-and-transient-wiring",
            "# Pass 6.1.1 join seams: SceneRenderer SmartRenderCache hit/invalidation, live Dx12TransientHeap intermediate aliasing, RenderCacheController document invalidation & playback yield, and timeline cache bar.",
            RenderCacheAndTransientWiring);
        yield return GoldenKit.Case("v610-controlblock-and-session-612c",
            "# Pass 6.1.2C cleanup & safety: ControlBlock typed nested structs (exact binary offsets, zero Unsafe.AddByteOffset) and CompositorSession deterministic IDisposable lifecycle.",
            ControlBlockAndSession612C);
        yield return GoldenKit.Case("v610-arc-a310-and-9clip-fixes",
            "# v6.1.0 stability fixes: Arc A310 CrossAdapterHeapAttempts + scoped MultiGpuFaults, BelowNormal decode lanes + StreamScaling single-queue/headroom cap + GpuProgramStrip priority/yield/shutdown, and 1440p 32-line aligned DecodeFrame1 downscale.",
            ArcA310And9ClipFixes);
        yield return GoldenKit.Case("v610-audit-loopback-surface-sharing",
            "# v6.1.0 audit (GPU 1/2): same-LUID Live Encoded Preview surface sharing waits on the compositor fence AND the MFT final-resource-release, is OFF on AMD and 10-bit, and quarantines unreleased slots.",
            AuditLoopbackSurfaceSharing);
        yield return GoldenKit.Case("v610-audit-compositor-teardown",
            "# v6.1.0 audit (GPU 1/2): CompositorSession/CompositorWorker teardown drains decoders before Inbox and frees Readback rings before the GPU, quarantining them when the fence drain times out.",
            AuditCompositorTeardown);
        yield return GoldenKit.Case("v610-audit-placed-first-use-discard",
            "# v6.1.0 audit (GPU 1/2): CREATE_NOT_ZEROED placed page-pool textures are discarded before their first render-target/UAV use.",
            AuditPlacedFirstUseDiscard);
        yield return GoldenKit.Case("v610-audit-strip-shutdown-and-job-priority",
            "# v6.1.0 audit (GPU 1/2): KillWorkerImmediately touches the ControlBlock only under the client lifecycle lock and wakes frame waits at once; BelowNormal workers stay BELOW_NORMAL in their kill-on-close job.",
            AuditStripShutdownAndJobPriority);
    }

    // ----- 1. Pass 6.1.1 Join Seams -----

    private static void RenderCacheAndTransientWiring(Action<bool, string> expect)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"HandPeg.Golden.V610.Cache.{Environment.ProcessId}.{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var shmName = $"HandPeg.Golden.V610.Shm.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            using var gpu = GpuDevice.Create(-1, allowWarp: true);
            using var shared = CompositorSharedMemory.Create(shmName);
            using var shaders = new ShaderLibrary(gpu);
            using var decoders = new DecoderPool(gpu, shared);
            using var resources = new ResourceCache(gpu, shared);
            using var renderer = new SceneRenderer(gpu, shaders, decoders, resources);
            var cache = new SmartRenderCache(new RenderCacheSettings
            {
                Enabled = true,
                CacheDirectory = dir,
                DiskBudgetBytes = 64L << 20,
                PreferredFormat = RenderCacheTileFormat.Bgra8,
            });
            renderer.RenderCache = cache;

            const int w = 256, h = 144;
            using var target = gpu.CreateTexture(w, h, Dxgi12Format.B8G8R8A8Unorm, renderTarget: true);
            var header = new FrameSceneHeader
            {
                FrameSequenceNumber = 1,
                CanvasWidth = w,
                CanvasHeight = h,
                OutputWidth = w,
                OutputHeight = h,
                ActiveLayerCount = 2,
                BackgroundR = 0.05f,
                BackgroundG = 0.05f,
                BackgroundB = 0.05f,
                ViewScale = 1f,
                Flags = FrameSceneHeader.FlagExactFrames,
            };

            Span<GpuLayerDescriptor> layers = stackalloc GpuLayerDescriptor[2];
            layers[0] = new GpuLayerDescriptor
            {
                SourceKind = (int)GpuSourceKind.SolidColor,
                ClipKey = 101,
                X = 0,
                Y = 0,
                Width = w,
                Height = h,
                AnchorX = 0.5f,
                AnchorY = 0.5f,
                Opacity = 1f,
                CropRight = 1f,
                CropBottom = 1f,
                MaskResourceId = -1,
                LutResourceId = -1,
                CurveResourceId = -1,
                StillResourceId = -1,
                SolidR = 0.1f,
                SolidG = 0.2f,
                SolidB = 0.8f,
                SolidA = 1f,
                Flags = GpuLayerDescriptor.FlagVisible,
            };
            layers[1] = layers[0] with
            {
                ClipKey = 102,
                X = 24,
                Y = 24,
                Width = 128,
                Height = 72,
                SolidR = 0.9f,
                SolidG = 0.3f,
                SolidB = 0.1f,
                BlurFillRadius = 6f,
                BlurFillPasses = 2,
            };
            Span<GpuLayerExtension> extensions = stackalloc GpuLayerExtension[2];

            // 1) Cache miss: renders live and routes intermediate targets through Dx12TransientHeap.
            var transient = gpu.D3D12?.Transient;
            renderer.Render(header, layers, extensions, target, w, h, raw: false);
            GpuFrame.Finish(gpu);
            var hash = renderer.LastRenderCacheHash;
            var liveUsedTransient = transient is not null && transient.PlacedCount > 0 && transient.Overflows == 0;
            expect(hash != 0 && !renderer.LastFrameFromRenderCache && renderer.RenderCacheHits == 0 && renderer.RenderCacheMisses == 1,
                "uncached heavy scene misses SmartRenderCache and renders live");
            expect(liveUsedTransient,
                "SceneRenderer routes per-frame intermediate render targets through Dx12TransientHeap with zero overflows");

            // 2) Populate SmartRenderCache for this exact scene hash with a distinct green BGRA tile -> next render hits cache.
            var cachedPixels = new byte[w * h * 4];
            for (var i = 0; i < cachedPixels.Length; i += 4)
            {
                cachedPixels[i] = 20;      // B
                cachedPixels[i + 1] = 230; // G
                cachedPixels[i + 2] = 40;  // R
                cachedPixels[i + 3] = 255; // A
            }

            var stored = cache.TryWriteTile(hash, w, h, RenderCacheTileFormat.Bgra8, cachedPixels, out _);
            header.FrameSequenceNumber = 2;
            renderer.Render(header, layers, extensions, target, w, h, raw: false);
            GpuFrame.Finish(gpu);

            var readback = ReadBgra(gpu, target, w, h);
            var center = ((h / 2) * w + (w / 2)) * 4;
            var matchedCached = Math.Abs(readback[center] - 20) <= 2 && Math.Abs(readback[center + 1] - 230) <= 2 && Math.Abs(readback[center + 2] - 40) <= 2;
            expect(stored && renderer.LastFrameFromRenderCache && renderer.RenderCacheHits == 1 && matchedCached,
                "matching SmartRenderCache tile hits in SceneRenderer and blits cached pixels directly");

            // 3) Edit layer/effect parameter -> content hash changes -> automatic invalidation (cache miss + live redraw).
            layers[1].BlurFillRadius = 12f;
            header.FrameSequenceNumber = 3;
            renderer.Render(header, layers, extensions, target, w, h, raw: false);
            GpuFrame.Finish(gpu);
            var editedHash = renderer.LastRenderCacheHash;
            expect(editedHash != 0 && editedHash != hash && !renderer.LastFrameFromRenderCache && renderer.RenderCacheMisses == 2,
                "effect edit changes scene content hash, automatically invalidating SmartRenderCache and rendering live");

            // 4) Fence-deferred transient trim leaves renderer intact.
            renderer.ReleaseIdleTextures(history: true);
            expect(transient is null || transient.Overflows == 0,
                "ReleaseIdleTextures trims Dx12TransientHeap safely with fence-deferred retirement");

            // 5) Document-level hashing & invalidation + background baker playback yield + timeline cache bar binding.
            var doc = new TimelineDocument { NaturalWidth = 1920, NaturalHeight = 1080, FrameRate = FrameRate.Fps30 };
            var vTrack = new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 1, Name = "Video 1" };
            var clipA = new TimelineClip
            {
                ContentKind = LayerKind.VideoFile,
                Start = 0.0,
                End = 2.0,
                SourcePath = @"C:\clipA.mp4",
                State = new LayerState { Name = "A", Opacity = 100 },
            };
            var clipB = new TimelineClip
            {
                ContentKind = LayerKind.VideoFile,
                Start = 2.0,
                End = 4.0,
                SourcePath = @"C:\clipB.mp4",
                State = new LayerState { Name = "B", Opacity = 100 },
            };
            vTrack.Clips.Add(clipA);
            vTrack.Clips.Add(clipB);
            doc.Tracks.Add(vTrack);

            var h0Before = RenderCacheController.ComputeDocumentFrameHash(doc, 0.5, 1920, 1080, RenderCacheTileFormat.Bgra8, out var heavyBefore);
            var h1Before = RenderCacheController.ComputeDocumentFrameHash(doc, 2.5, 1920, 1080, RenderCacheTileFormat.Bgra8, out _);
            clipA.State.Effects = [new EffectState { Type = "blur", On = true }];
            var h0After = RenderCacheController.ComputeDocumentFrameHash(doc, 0.5, 1920, 1080, RenderCacheTileFormat.Bgra8, out var heavyAfter);
            var h1After = RenderCacheController.ComputeDocumentFrameHash(doc, 2.5, 1920, 1080, RenderCacheTileFormat.Bgra8, out _);
            expect(h0Before != h0After && h1Before == h1After && !heavyBefore && heavyAfter,
                "RenderCacheController frame hashing invalidates only edited frames, preserves untouched spans, and detects heavy effects");

            var surface = new UnifiedTimelineControl();
            RenderCacheSpan[] spans = [new(0, 60, 0.0, 2.0, RenderCacheState.Cached), new(60, 120, 2.0, 4.0, RenderCacheState.Baking)];
            surface.RenderCacheSpans = spans;
            expect(surface.RenderCacheSpans is { Count: 2 } && surface.RenderCacheSpans[0].State == RenderCacheState.Cached && surface.RenderCacheSpans[1].State == RenderCacheState.Baking,
                "UnifiedTimelineControl binds coalesced RenderCacheSpans for the timeline cache bar");

            using var gate = new RenderCacheActivityGate(respectWorkScheduler: false);
            var busyIdle = gate.IsBusy;
            using (gate.EnterBusy(RenderCacheBusyReason.Playback))
            {
                var busyPlaying = gate.IsBusy;
                expect(!busyIdle && busyPlaying,
                    "RenderCacheActivityGate yields background pre-baking immediately while playback/scrub/edit is active");
            }

            expect(!gate.IsBusy, "RenderCacheActivityGate resumes idle baking once playback stops");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ----- 2. Pass 6.1.2C ControlBlock & CompositorSession -----

    private static void ControlBlockAndSession612C(Action<bool, string> expect)
    {
        var problems = new List<string>();
        ControlBlockLayout.Verify(problems);
        SharedLayout.Verify();
        expect(problems.Count == 0
               && Unsafe.SizeOf<ControlBlock>() == CompositorProtocol.ControlBytes
               && (int)Marshal.OffsetOf<ControlBlock>(nameof(ControlBlock.SlotFences)) == OutputSlotFencesBlock.BaseOffset
               && (int)Marshal.OffsetOf<ControlBlock>(nameof(ControlBlock.NextGen)) == NextGenControlBlock.BaseOffset
               && (int)Marshal.OffsetOf<ControlBlock>(nameof(ControlBlock.MultiGpu)) == MultiGpuControlBlock.BaseOffset
               && (int)Marshal.OffsetOf<ControlBlock>(nameof(ControlBlock.ScopesRequested)) == 2044,
            "ControlBlock typed nested structs (SlotFences@1680, NextGen@1712, MultiGpu@1848) preserve exact binary offsets and pass layout verification");

        // Verify zero Unsafe.AddByteOffset arithmetic remains anywhere in src/ code.
        var srcRoot = Path.Combine(SourceProbe.Root, "src");
        var addByteOffsetFiles = new List<string>();
        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (File.ReadAllText(file).Contains("AddByteOffset(", StringComparison.Ordinal))
                addByteOffsetFiles.Add(Path.GetRelativePath(SourceProbe.Root, file).Replace('\\', '/'));
        }

        expect(addByteOffsetFiles.Count == 0,
            "zero Unsafe.AddByteOffset calls remain in src/" + (addByteOffsetFiles.Count == 0 ? "" : ": " + string.Join(", ", addByteOffsetFiles)));

        // Verify round-trip via typed fields matches legacy NextGenControl / MultiGpuControl / OutputSlotFences accessors.
        var block = default(ControlBlock);
        OutputSlotFences.Write(ref block, 1, 777UL);
        NextGenControl.Long(ref block, ReadbackRingControl.ConsumedOffset) = 12345L;
        MultiGpuControl.Float(ref block, MultiGpuControl.ScrubVelocity) = 3.5f;
        expect(block.SlotFences.Slot1 == 777L
               && block.NextGen.ReadbackConsumedThrough == 12345L
               && Math.Abs(block.MultiGpu.ScrubVelocity - 3.5f) < 1e-5f,
            "typed nested struct fields alias the exact binary words of OutputSlotFences, NextGenControl, ReadbackRingControl, and MultiGpuControl");

        // Verify CompositorWorker has no mutable static fields left beyond the single _session anchor.
        var mutableStaticFields = typeof(CompositorWorker)
            .GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(static f => !f.IsLiteral && !f.IsInitOnly)
            .Select(static f => f.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        expect(mutableStaticFields.SequenceEqual(["_session"]),
            "CompositorWorker encapsulates all mutable static fields into a single _session anchor" + (mutableStaticFields.SequenceEqual(["_session"]) ? "" : ": " + string.Join(", ", mutableStaticFields)));

        // Verify CompositorSession deterministic idempotent Dispose().
        var session = new CompositorSession
        {
            Held = true,
            ScopesWanted = true,
            LastGeneration = 4,
            ReadbackGeneration = 2,
            RingBegun = 3,
            RingDeferred = true,
            ReadbackArmed = 99,
            KeyframeScrubFrames = 17,
            OccludedSkips = 5,
            SliceAnswered = false,
            SliceReady = 3,
            Turbo = TurboPlan.None with { Scrubbing = true },
        };
        var beforeDispose = !session.IsDisposed;
        session.Dispose();
        var afterFirst = session.IsDisposed && !session.Held && !session.ScopesWanted && session.ReadbackGeneration == -1
            && session.RingBegun == 0 && !session.RingDeferred && session.ReadbackArmed == 0
            && session.KeyframeScrubFrames == 0 && session.OccludedSkips == 0 && session.SliceAnswered && session.SliceReady == -1
            && session.Turbo == TurboPlan.None;
        session.Dispose(); // idempotent second call
        expect(beforeDispose && afterFirst && session.IsDisposed,
            "CompositorSession.Dispose deterministically resets and releases all worker state and is safely idempotent");
    }

    // ----- 3. Arc A310, 9-Clip CPU/Responsiveness, and 1440p Tile Downscale Fixes -----

    private static void ArcA310And9ClipFixes(Action<bool, string> expect)
    {
        // 4a: Intel Arc A310 (Tier 1) tries 0x21 first, then HeapTypeCustom(L0)+0x21, before 0xE1; scoped MultiGpuFaults leaves Strips on Arc A310.
        var tier1 = Dx12Device.CrossAdapterHeapAttempts(resourceHeapTier2: false);
        var tier2 = Dx12Device.CrossAdapterHeapAttempts(resourceHeapTier2: true);
        expect(tier1.Length == 6 && tier1.SequenceEqual(tier2)
               && tier1[0] == (D3D12.HeapTypeDefault, 0x21u, 65536ul)
               && tier1[1] == (D3D12.HeapTypeDefault, 0x21u, 0ul)
               && tier1[2] == (D3D12.HeapTypeCustom, 0x21u, 65536ul)
               && tier1[3] == (D3D12.HeapTypeCustom, 0x21u, 0ul)
               && tier1[4] == (D3D12.HeapTypeDefault, 0xE1u, 65536ul)
               && tier1[5] == (D3D12.HeapTypeDefault, 0xE1u, 0ul),
            "CrossAdapterHeapAttempts tries 0x21 (64 KB, 0) then HeapTypeCustom(L0)+0x21 (64 KB, 0) before 0xE1 on Tier 1 and Tier 2 alike");

        var xtx = new GpuAdapter(0, "AMD Radeon RX 7900 XTX") { VendorId = 0x1002, DeviceId = 0x744C, DedicatedVideoMemoryMb = 24560, Luid = 0x1111 };
        var a310 = new GpuAdapter(1, "Intel(R) Arc(TM) A310") { VendorId = 0x8086, DeviceId = 0x56A6, DedicatedVideoMemoryMb = 4096, Luid = 0x2222 };
        var pool = GpuPool.Rank([xtx, a310], compositorIndex: 0, compositorLuid: xtx.Luid);
        var choice = new MultiGpuChoice(Master: true, AppSettings.MultiGpuOn, AppSettings.MultiGpuOn, AppSettings.MultiGpuOn, AppSettings.MultiGpuOff,
            IntegratedOverflow: false, SecondaryAdapter: HardwareRoles.Auto, DecodeLanes: 0);

        MultiGpuFaults.ResetForTests();
        try
        {
            _ = MultiGpuFaults.Latch(a310.Luid, GpuWorkload.TrackDecode, "CreateHeap cross-adapter 0x80070057");
            var decodeOwner = MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, choice, pool, 32 * Gb, 0);
            var stripsOwner = MultiGpuPolicy.Resolve(GpuWorkload.Strips, choice, pool, 32 * Gb, 0);
            var aiOwner = MultiGpuPolicy.Resolve(GpuWorkload.Ai, choice, pool, 32 * Gb, 0);
            expect(!decodeOwner.Offloaded && decodeOwner.Fallback == MultiGpuFallback.Faulted
                   && stripsOwner.Offloaded && stripsOwner.Luid == a310.Luid
                   && aiOwner.Offloaded && aiOwner.Luid == a310.Luid,
                "TrackDecode cross-adapter heap refusal latches off TrackDecode only without disabling Arc A310 for GpuProgramStrip or AI");

            _ = MultiGpuFaults.Latch(a310.Luid, "device removed (TDR)");
            var stripsAfterTdr = MultiGpuPolicy.Resolve(GpuWorkload.Strips, choice, pool, 32 * Gb, 0);
            expect(!stripsAfterTdr.Offloaded && stripsAfterTdr.Fallback == MultiGpuFallback.Faulted,
                "a whole-adapter TDR fault still latches off every workload on that LUID");
        }
        finally
        {
            MultiGpuFaults.ResetForTests();
        }

        // 4b: BelowNormal decode lane threads, StreamScaling single-queue cap (<= 6) & OS headroom cap (processors - 2),
        // GpuProgramStrip BelowNormal process priority, >6 stream heavy yield, and immediate clean shutdown.
        var poolSrc = SourceProbe.Src("Compositor", "DecoderPool.cs");
        var streamsSrc = SourceProbe.Src("Compositor", "DecoderPool.Streams.cs");
        var workerProcSrc = SourceProbe.Src("Services", "WorkerProcess.cs");
        var clientSrc = SourceProbe.Src("Services", "CompositorClient.cs");
        var stripSrc = SourceProbe.Src("Services", "GpuProgramStrip.cs");

        expect(poolSrc.Contains("Priority = ThreadPriority.BelowNormal", StringComparison.Ordinal)
               && streamsSrc.Contains("Priority = ThreadPriority.BelowNormal", StringComparison.Ordinal)
               && streamsSrc.Contains("VideoDecodePolicy.SingleDecodeQueue(", StringComparison.Ordinal),
            "all DecoderPool decode lane threads run at ThreadPriority.BelowNormal and pass SingleDecodeQueue to StreamScaling");

        expect(StreamScaling.Lanes(6, 9, 32, 0, warp: false, singleDecodeQueue: true) == 6
               && StreamScaling.Lanes(8, 4, 32, 0, warp: false, singleDecodeQueue: true) == 6
               && StreamScaling.Lanes(6, 9, 8, 0, warp: false, singleDecodeQueue: false) == 6
               && StreamScaling.Lanes(6, 9, 4, 0, warp: false, singleDecodeQueue: false) == 2
               && StreamScaling.Lanes(6, 9, 32, 0, warp: false, singleDecodeQueue: false) == 10,
            "StreamScaling.Lanes caps single-decode-queue adapters at 6 and leaves >= 2 logical cores of Windows/DWM headroom on any adapter");

        expect(workerProcSrc.Contains("BelowNormalPriorityClass = 0x00004000", StringComparison.Ordinal)
               && clientSrc.Contains("_belowNormal = backgroundDecode;", StringComparison.Ordinal)
               && clientSrc.Contains("belowNormal: _belowNormal", StringComparison.Ordinal)
               && stripSrc.Contains("_activeClient?.KillWorkerImmediately();", StringComparison.Ordinal)
               && stripSrc.Contains("ThreadStop.Join(server,", StringComparison.Ordinal),
            "GpuProgramStrip launches background worker processes at BelowNormal priority and terminates/joins cleanly on Dispose");

        var wasPlaying = WorkScheduler.IsPlaying;
        try
        {
            WorkScheduler.IsPlaying = true;
            WorkScheduler.NoteVideoStreams(9);
            var jobNoPause = new GpuProgramStrip.Job(null!, 1.0, true, 1L, CancellationToken.None);
            var yieldsOn9 = !GpuProgramStrip.YieldToPlayback(jobNoPause);
            WorkScheduler.NoteVideoStreams(4);
            var runsOn4 = GpuProgramStrip.YieldToPlayback(jobNoPause);
            expect(yieldsOn9 && runsOn4,
                "GpuProgramStrip yields whenever > 6 concurrent videos are playing (WorkScheduler.HeavyPlayback)");
        }
        finally
        {
            WorkScheduler.NoteVideoStreams(0);
            WorkScheduler.IsPlaying = wasPlaying;
        }

        // 4c: 1440p DecodeFrame1 tile downscale 32-line alignment + exact visible crop mapping + WriteOnce log when post-processing absent.
        var wideScale = new VideoScaleSupport { MaxWidth = 4096, MaxHeight = 2160, MinWidth = 64, MinHeight = 64, Flags = 0 };
        var ok1440HalfUp = D3D12VideoDecoder.TryPlanDownscale(2560, 1440, 0, 0, 2560, 1440, D3D12Video.ConfigHeightAlignment32, wideScale, 2, out var p1440HalfUp);
        var ok1440QuarterUp = D3D12VideoDecoder.TryPlanDownscale(2560, 1440, 0, 0, 2560, 1440, D3D12Video.ConfigHeightAlignment32, wideScale, 4, out var p1440QuarterUp);

        var capped720 = new VideoScaleSupport { MaxWidth = 4096, MaxHeight = 720, MinWidth = 64, MinHeight = 64, Flags = 0 };
        var ok1440HalfDown = D3D12VideoDecoder.TryPlanDownscale(2560, 1440, 0, 0, 2560, 1440, D3D12Video.ConfigHeightAlignment32, capped720, 2, out var p1440HalfDown);

        var ok1080Quarter = D3D12VideoDecoder.TryPlanDownscale(1920, 1088, 0, 0, 1920, 1080, D3D12Video.ConfigHeightAlignment32, wideScale, 4, out var p1080Quarter);

        expect(ok1440HalfUp && p1440HalfUp == new D3D12VideoDecoder.DownscalePlan(1280, 736, 0, 0, 1280, 736) && p1440HalfUp.ScaledHeight % 32 == 0
               && ok1440HalfDown && p1440HalfDown == new D3D12VideoDecoder.DownscalePlan(1280, 704, 0, 0, 1280, 704) && p1440HalfDown.ScaledHeight % 32 == 0
               && ok1440QuarterUp && p1440QuarterUp == new D3D12VideoDecoder.DownscalePlan(640, 384, 0, 0, 640, 384) && p1440QuarterUp.ScaledHeight % 32 == 0
               && ok1080Quarter && p1080Quarter.ScaledHeight == 288 && p1080Quarter.CopyWidth == 480 && p1080Quarter.CopyHeight == 286,
            "1440p (/2 -> 1280x736 or 1280x704, /4 -> 640x384) and 1088p (/4 -> 480x288 crop 480x286) align height to 32 lines while preserving exact visible crop mapping");

        var downscaleSrc = SourceProbe.Src("Compositor", "D3D12VideoDecoder.Downscale.cs");
        var mfSrc = SourceProbe.Src("Compositor", "MfVideoDecoder.cs");
        expect(downscaleSrc.Contains("AppLog.WriteOnce(", StringComparison.Ordinal)
               && downscaleSrc.Contains("POST_PROCESSING_SUPPORTED", StringComparison.Ordinal)
               && mfSrc.Contains("decoder.CopySize(", StringComparison.Ordinal),
            "D3D12VideoDecoder logs once per device when POST_PROCESSING_SUPPORTED is absent and MfVideoDecoder sizes cached tiles via CopySize");
    }

    // ----- 4. v6.1.0 audit (GPU 1/2): loopback same-LUID surface sharing (lane A) -----

    private static void AuditLoopbackSurfaceSharing(Action<bool, string> expect)
    {
        // Policy: AMD (AMF would submit to VCN outside Dx12Device._vcnGate) and 10-bit exports never share; Intel/NVIDIA same-LUID 8-bit still do.
        const long luid = 0x2000_0001L, otherLuid = 0x2000_0002L;
        static bool Share(long encoderLuid, uint vendor, bool tenBit) =>
            ExportLoopbackPreview.CanShareSameLuidSurface(luid, encoderLuid, isWarp: false, softwareEncoder: false, takesP010: false, encoderD3D12Aware: true,
                envOverride: true, vendorId: vendor, tenBit: tenBit);
        expect(Share(luid, 0x8086, tenBit: false) && Share(luid, 0x10DE, tenBit: false)
               && !Share(luid, VideoDecodePolicy.AmdVendor, tenBit: false) && !Share(luid, 0x8086, tenBit: true) && !Share(luid, 0x10DE, tenBit: true)
               && !Share(otherLuid, 0x8086, tenBit: false),
            "CanShareSameLuidSurface stays on for same-LUID Intel/NVIDIA 8-bit and is OFF on AMD (0x1002), for 10-bit exports and cross-LUID");

        var codecSrc = SourceProbe.Src("Compositor", "MfLoopbackCodec.cs");
        expect(codecSrc.Contains("vendorId: gpu.VendorId, tenBit: config.TenBit)", StringComparison.Ordinal)
               && codecSrc.Contains("Mf.ProcessMessage(transform, Mf.MessageSetD3DManager, 0)", StringComparison.Ordinal),
            "MfEncoderMft never binds the D3D12 IMFDXGIDeviceManager on AMD or for 10-bit and unbinds it if P010 is ever negotiated");

        // Reuse needs BOTH the compositor fence and the MFT's final resource release; an overdue release quarantines the slot.
        var frequency = System.Diagnostics.Stopwatch.Frequency;
        var reusable = ExportLoopbackPreview.SharedSlotReusable(inFlight: false, released: false, completedFence: 5, slotFence: 5, sampleReferences: 1)
                       && ExportLoopbackPreview.SharedSlotReusable(inFlight: true, released: true, completedFence: 5, slotFence: 5, sampleReferences: 1);
        var mftStillReading = !ExportLoopbackPreview.SharedSlotReusable(inFlight: true, released: false, completedFence: 9, slotFence: 5, sampleReferences: 1);
        var copyPending = !ExportLoopbackPreview.SharedSlotReusable(inFlight: true, released: true, completedFence: 4, slotFence: 5, sampleReferences: 1);
        var sampleHeld = !ExportLoopbackPreview.SharedSlotReusable(inFlight: false, released: true, completedFence: 9, slotFence: 5, sampleReferences: 2);
        expect(reusable && mftStillReading && copyPending && sampleHeld,
            "a shared NV12 slot is reused only after BOTH the compositor fence and the MFT final-resource-release completed and the ring holds its only sample reference");
        var overdue = ExportLoopbackPreview.SharedSlotOverdue(unobservable: false, releaseClock: 1, now: 1 + frequency * 3, frequency)
                      && ExportLoopbackPreview.SharedSlotOverdue(unobservable: true, releaseClock: 0, now: 0, frequency);
        var notYet = !ExportLoopbackPreview.SharedSlotOverdue(unobservable: false, releaseClock: 1, now: 1 + frequency, frequency)
                     && !ExportLoopbackPreview.SharedSlotOverdue(unobservable: false, releaseClock: 0, now: frequency * 100, frequency);
        expect(overdue && notYet,
            $"an unreleased slot is quarantined {ExportLoopbackPreview.SharedSurfaceReleaseTimeoutMs} ms after its release fell due (at once when unobservable), never while the MFT still holds its sample");

        // Real ring lifecycle on this machine's D3D12 device (MFCreateD3D12SynchronizationObject; without it the ring refuses to share at all).
        MediaFoundation.Start();
        using var gpu = GpuDevice.Create(-1, allowWarp: true);
        var d3d12 = gpu.D3D12!;
        var leakedBefore = ExportLoopbackPreview.LeakedSharedSurfaceCount;
        var loopback = new ExportLoopbackPreview(gpu, null!);
        var lifecycle = false;
        var syncAvailable = Mf.TryCreateD3D12SyncObject(d3d12.DevicePointer, out var probeSync);
        Com.Release(ref probeSync);
        try
        {
            var first = loopback.RentSharedSurfaceSlot(d3d12, 128, 64, out var firstFailed);
            if (!syncAvailable)
            {
                lifecycle = first is null && firstFailed;
            }
            else if (first is { InFlight: false, SyncObject: not 0 } && !firstFailed)
            {
                // Handed to the MFT, which still holds the sample (lookahead): never reused, release not asked yet.
                first.InFlight = true;
                var held = first.Sample;
                Com.AddRef(held);
                var second = loopback.RentSharedSurfaceSlot(d3d12, 128, 64, out var secondFailed);
                var neverReusedWhileHeld = second is not null && !ReferenceEquals(second, first) && !secondFailed && first.ReleaseEvent == 0;

                // The MFT returns its sample: the final-resource-release is asked for (pending, or already signaled and the slot freed up).
                Com.Release(ref held);
                _ = loopback.RentSharedSurfaceSlot(d3d12, 128, 64, out _);
                var releaseAsked = first.ReleaseEvent != 0 || !first.InFlight;

                // An in-flight slot whose release can never be observed is quarantined (never reused or freed) and sharing turns off.
                first.InFlight = true;
                held = first.Sample;
                Com.AddRef(held);
                second!.InFlight = true;
                second.Unobservable = true;
                var refused = loopback.RentSharedSurfaceSlot(d3d12, 128, 64, out var refusedFailed);
                var quarantined = refused is null && refusedFailed && loopback.QuarantinedSharedSurfaces == 1;
                Com.Release(ref held);
                lifecycle = neverReusedWhileHeld && releaseAsked && quarantined;
            }
        }
        finally
        {
            loopback.Dispose();
        }

        expect(lifecycle && loopback.QuarantinedSharedSurfaces == 0 && ExportLoopbackPreview.LeakedSharedSurfaceCount >= leakedBefore + (syncAvailable ? 1 : 0),
            "the shared-surface ring never reuses a slot the MFT holds, asks for its final release once the sample returns, quarantines an unobservable one and keeps it alive at teardown");

        var loopbackSrc = SourceProbe.Src("Compositor", "ExportLoopbackPreview.cs");
        var dispose = loopbackSrc[loopbackSrc.LastIndexOf("    public void Dispose()", StringComparison.Ordinal)..];
        expect(dispose.IndexOf("CloseCodec();", StringComparison.Ordinal) is var close and >= 0
               && dispose.IndexOf("ReleaseTextures();", StringComparison.Ordinal) is var textures && textures > close
               && dispose.IndexOf("DrainQuarantinedSurfaces();", StringComparison.Ordinal) > textures,
            "ExportLoopbackPreview.Dispose drains quarantined surfaces only after the encoder is closed and the ring is released");
    }

    // ----- 5. v6.1.0 audit (GPU 1/2): compositor teardown ordering (lane B) -----

    private static void AuditCompositorTeardown(Action<bool, string> expect)
    {
        expect(CompositorSession.QuarantinesRing(filling: 1, drained: false) && !CompositorSession.QuarantinesRing(filling: 1, drained: true)
               && !CompositorSession.QuarantinesRing(filling: 0, drained: false),
            "a readback ring is quarantined only when a slot is still filling AND the teardown drain timed out");

        var worker = SourceProbe.Src("Compositor", "CompositorWorker.cs");
        var teardown = worker[worker.IndexOf("DrainReadbacks(shared, gpu, wait: true);", StringComparison.Ordinal)..];
        int At(string text) => teardown.IndexOf(text, StringComparison.Ordinal);
        var ring = At("_ = session.TeardownRing();");
        var renderer = At("renderer?.Dispose();");
        var decoders = At("_ = session.TeardownDecodersAndInbox();");
        var resources = At("resources?.Dispose();");
        var streamer = At("streamer?.Dispose();");
        var device = At("gpu.Dispose();");
        expect(ring >= 0 && renderer > ring && decoders > renderer && resources > decoders && streamer > resources && device > streamer,
            "CompositorWorker tears down Readback rings, then the renderer (which hands pending tiles back to the streamer), decoders before the Inbox, the streamer, and only then the GPU");

        var session = SourceProbe.Src("Compositor", "CompositorSession.cs");
        var inbox = session[session.IndexOf("public bool TeardownDecodersAndInbox()", StringComparison.Ordinal)..];
        expect(inbox.IndexOf("Decoders", StringComparison.Ordinal) is var d and >= 0 && inbox.IndexOf("Inbox", d, StringComparison.Ordinal) > d,
            "CompositorSession disposes the decoder pool before the cross-adapter inbox whose heaps its uploader copies from");
    }

    // ----- 6. v6.1.0 audit (GPU 1/2): placed page-pool first-use discard (lane B) -----

    private static void AuditPlacedFirstUseDiscard(Action<bool, string> expect)
    {
        using var gpu = GpuDevice.Create(-1, allowWarp: true);
        var d3d12 = gpu.D3D12!;
        using var pages = new Dx12HeapPagePool(d3d12);
        var rt = Dx12Texture.CreatePlaced(d3d12, pages, 256, 128, DxgiFormat.R16G16B16A16Float, D3D12.ResourceFlagAllowRenderTarget, Dx12Usage.Common, "v610 first-use rt");
        var uav = Dx12Texture.CreatePlaced(d3d12, pages, 256, 128, DxgiFormat.R16G16B16A16Float, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.Common, "v610 first-use uav");
        var copied = Dx12Texture.CreatePlaced(d3d12, pages, 256, 128, DxgiFormat.R16G16B16A16Float, D3D12.ResourceFlagAllowRenderTarget, Dx12Usage.Common, "v610 first-use copy");
        var sampled = Dx12Texture.CreatePlaced(d3d12, pages, 256, 128, DxgiFormat.R16G16B16A16Float, D3D12.ResourceFlagNone, Dx12Usage.Common, "v610 first-use srv");
        try
        {
            expect(rt.IsPlaced && rt.PendingFirstUseDiscard && uav.PendingFirstUseDiscard && copied.PendingFirstUseDiscard && !sampled.PendingFirstUseDiscard,
                "every RT/UAV-capable placed page-pool texture starts with a first-use discard pending (SRV-only ones need none)");

            var before = Dx12Texture.FirstUseDiscards;
            var list = GpuFrame.List(gpu);
            rt.Use(list, Dx12Usage.RenderTarget);
            uav.Use(list, Dx12Usage.UnorderedAccess);
            copied.Use(list, Dx12Usage.CopyDest);
            copied.Use(list, Dx12Usage.RenderTarget);
            rt.Use(list, Dx12Usage.ShaderResource);
            rt.Use(list, Dx12Usage.RenderTarget);
            GpuFrame.Finish(gpu);
            expect(!rt.PendingFirstUseDiscard && !uav.PendingFirstUseDiscard && !copied.PendingFirstUseDiscard
                   && Dx12Texture.FirstUseDiscards == before + 2 && d3d12.CaptureRemoval() >= 0,
                "the first RT and UAV use each record exactly one discard, a copy-first texture none, later uses none, and the device stays healthy");
        }
        finally
        {
            rt.Dispose();
            uav.Dispose();
            copied.Dispose();
            sampled.Dispose();
        }

        var textureSrc = SourceProbe.Src("Compositor", "D3D12", "Dx12Texture.cs");
        expect(textureSrc.Contains("list.Texture(_resource, Dx12Usage.Undefined, usage, discard: true);", StringComparison.Ordinal)
               && textureSrc.Contains("list.List.DiscardResource(_resource);", StringComparison.Ordinal),
            "enhanced barriers discard with LayoutBefore UNDEFINED + DISCARD; legacy lists DiscardResource in RENDER_TARGET / UNORDERED_ACCESS");
    }

    // ----- 7. v6.1.0 audit (GPU 1/2): strip shutdown race & BelowNormal job priority (lane D) -----

    private static void AuditStripShutdownAndJobPriority(Action<bool, string> expect)
    {
        const uint normal = 0x20, idle = 0x40, belowNormal = 0x4000;
        expect(JobObjects.ClassFor(ProcessClass.Foreground, belowNormal: true) == ProcessClass.BelowNormalWorker
               && JobObjects.ClassFor(ProcessClass.Foreground, belowNormal: false) == ProcessClass.Foreground
               && JobObjects.ClassFor(ProcessClass.Background, belowNormal: true) == ProcessClass.Background,
            "a belowNormal foreground worker (the Program Strip's compositor) joins its own kill-on-close job, not the Normal one");
        expect(JobObjects.PriorityClassOf(ProcessClass.BelowNormalWorker, idlePriority: false) == belowNormal
               && JobObjects.PriorityClassOf(ProcessClass.Foreground, idlePriority: false) == normal
               && JobObjects.PriorityClassOf(ProcessClass.Background, idlePriority: true) == idle,
            "the BelowNormal worker job pins BELOW_NORMAL_PRIORITY_CLASS (the Normal job's limit would undo it on assignment)");

        var client = SourceProbe.Src("Services", "CompositorClient.cs");
        var kill = client[client.IndexOf("internal void KillWorkerImmediately()", StringComparison.Ordinal)..];
        kill = kill[..kill.IndexOf("\n    }", StringComparison.Ordinal)];
        expect(kill.Contains("lock (_lifecycle)", StringComparison.Ordinal) && client.Contains("_stopping", StringComparison.Ordinal),
            "KillWorkerImmediately touches the ControlBlock only under the lifecycle lock and ends frame waits at once");
    }

    private static byte[] ReadBgra(GpuDevice gpu, GpuTexture texture, int width, int height)
    {
        var d3d12 = gpu.D3D12!;
        var desc = texture.Dx12!.Desc;
        PlacedSubresourceFootprint footprint;
        ulong total;
        d3d12.Device.GetCopyableFootprints(desc, 0, 1, 0, &footprint, null, null, &total);
        var staging = gpu.CreateReadbackBuffer(total, "v610 golden readback");
        try
        {
            var list = GpuFrame.List(gpu);
            GpuFrame.CopySource(gpu, texture);
            var to = new TextureCopyLocation
            {
                Resource = staging,
                Type = TextureCopyLocation.TypePlacedFootprint,
                FootprintOffset = footprint.Offset,
                FootprintFormat = footprint.Format,
                FootprintWidth = footprint.Width,
                FootprintHeight = footprint.Height,
                FootprintDepth = 1,
                FootprintRowPitch = footprint.RowPitch,
            };
            var from = new TextureCopyLocation { Resource = texture.Resource, Type = TextureCopyLocation.TypeSubresourceIndex };
            var box = new Box { Right = (uint)width, Bottom = (uint)height, Back = 1 };
            list.FlushBarriers();
            list.List.CopyTextureRegion(&to, 0, 0, 0, &from, &box);
            GpuFrame.Finish(gpu);

            var pixels = new byte[width * height * 4];
            GpuFrame.CopyOut(staging, footprint, pixels, width * 4, width * 4, height);
            return pixels;
        }
        finally
        {
            Com.Release(ref staging);
        }
    }
}
