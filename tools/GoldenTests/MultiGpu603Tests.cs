using System.IO;
using System.Text.RegularExpressions;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0.3 regression goldens: weighted Dual / Triple-GPU decode striping (the active Tier 3 iGPU lane included), the primary's
/// double-decode suppression with its fault and miss fallback, the pipelined cross-adapter ring (packed arena, no CPU wait per frame),
/// DecodeFrame1 live tile downscaling and the many-stream DecoderPool scaling with the strip yield. Pure policies run everywhere; the wiring
/// is checked in the source tree.
/// </summary>
public static class MultiGpu603Tests
{
    private const long Gb = 1L << 30;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("multigpu-603-striping", "# Weighted striping over the Compositor GPU, Tier 2 cards and the active Tier 3 lane, sticky per clip.", Striping);
        yield return GoldenKit.Case("multigpu-603-remote-skip", "# A healthy lane's layers are not decoded on the primary; a fault or a miss decodes them there at once.", RemoteSkip);
        yield return GoldenKit.Case("multigpu-603-pipelined-ring", "# Copy-outs pipelined against the lane fence, frames packed at their own NV12 size in a deeper ring.", PipelinedRing);
        yield return GoldenKit.Case("multigpu-603-tile-downscale", "# Live multi-stream tiles decode at 1/2 or 1/4 size; zoom, solo, pause and exports snap to native.", TileDownscaling);
        yield return GoldenKit.Case("multigpu-603-pool-scaling", "# Nine streams grow the decoder capacity and lanes; heavy playback pauses background strip work.", PoolScaling);
        yield return GoldenKit.Case("multigpu-603-two-lanes", "# Two decode lanes beside the player: a three-video scene stripes one video to each card and both lanes deliver.", TwoLanes);
        yield return GoldenKit.Case("multigpu-603-ai-primary-first-and-stepdown", "# v6.1.0: primary-first model-aware AI routing and secondary-GPU crash workload-scoped step-down.", AiPrimaryFirstAndStepDown);
    }

    // End to end on this machine: a client on WARP (the player's stand-in) with lanes 0 and 1 forced onto its GPU (the policy never pools
    // WARP), and a three-video scene of one clip at three times: the bottom video stays the player's, the others stripe one to each lane,
    // and each lane hands its frames across. Without FFmpeg or a GPU beside WARP it does not run (said on the console).
    private static void TwoLanes(System.Text.StringBuilder text, List<string> problems)
    {
        text.Append("checks: the client runs one producer per lane and stripes the three videos over the player and both lanes, one each\n")
            .Append("checks: each lane hands across frames of its own video and the player adopts them\n");
        static void Skip(string why) => Console.WriteLine("  note  multigpu-603-two-lanes: not run, " + why);
        var ffmpeg = GpuExportTests.FfmpegCandidates().FirstOrDefault(File.Exists);
        if (ffmpeg is null)
        {
            Skip("no FFmpeg (HANDPEG_FFMPEG) to make its clip");
            return;
        }

        if (GpuAdapters.WarpIndex is not { } warp || GpuAdapters.All.FirstOrDefault(a => a.Index != warp && a.VendorId != GpuPoolCandidate.MicrosoftVendor) is not { } card)
        {
            Skip("this machine has no GPU beside WARP");
            return;
        }

        const int W = 640, H = 360;
        var folder = Path.Combine(Path.GetTempPath(), "HandPeg.GoldenTests.MultiGpu");
        Directory.CreateDirectory(folder);
        var clip = Path.Combine(folder, "lanes-" + Guid.NewGuid().ToString("N") + ".mp4");
        using (var make = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpeg,
                   $"-hide_banner -loglevel error -f lavfi -i \"testsrc2=s={W}x{H}:r=30:d=2\" -pix_fmt yuv420p -c:v libx264 -preset veryfast -g 30 -an -y \"{clip}\"")
                   { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!)
        {
            var errors = make.StandardError.ReadToEnd();
            make.WaitForExit();
            if (make.ExitCode != 0)
            {
                problems.Add("FFmpeg could not make the clip: " + errors);
                return;
            }
        }

        var index = card.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        CompositorClient.CrossAdapterLanesForTests = (lane, own, player) =>
            lane < 2 ? [CompositorWorker.Argument, own, index, CompositorWorker.CrossAdapterOption, player, lane.ToString(System.Globalization.CultureInfo.InvariantCulture)] : null;
        try
        {
            using var client = new CompositorClient(adapter: warp, keepStandby: false);
            if (client.CrossAdapterLanes != 2)
            {
                problems.Add($"the client started {client.CrossAdapterLanes} decode lane worker(s), not two");
                return;
            }

            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (client.State == CompositorWorkerState.Starting && clock.ElapsedMilliseconds < 15_000)
                Thread.Sleep(20);
            client.SetSource(0, clip);
            var hash = CompositorSharedMemory.PathHash(clip);
            bool Draw(int frame)
            {
                client.ClearScene();
                ref var scene = ref client.Scene;
                (scene.CanvasWidth, scene.CanvasHeight, scene.OutputWidth, scene.OutputHeight) = (W, H, W / 2, H / 2);
                scene.Flags = FrameSceneHeader.FlagExactFrames;
                for (var l = 0; l < 3; l++)
                {
                    ref var layer = ref client.Layer(l);
                    layer = Video(0, 7 + l, (frame + 0.5 + 15 * l) / 30, l * W / 3f, 0, W / 3f, H / 3f) with { SourcePathHash = hash };
                }

                scene.ActiveLayerCount = 3;
                return client.WaitForFrame(client.Publish(), 10_000);
            }

            long adopted = 0;
            var drawn = 0;
            clock.Restart();
            for (var frame = 0; clock.ElapsedMilliseconds < 30_000 && (adopted < 2 || client.CrossAdapterPublished(0) == 0 || client.CrossAdapterPublished(1) == 0); frame = (frame + 1) % 30)
            {
                drawn += Draw(frame) ? 1 : 0;
                adopted = Volatile.Read(ref MultiGpuControl.Long(ref client.Memory.Control, MultiGpuControl.CrossAdapterFrames));
            }

            Console.WriteLine($"  note  multigpu-603-two-lanes: lanes handed across {client.CrossAdapterPublished(0)} + {client.CrossAdapterPublished(1)}, {adopted} adopted on WARP after {drawn} scene(s), {clock.ElapsedMilliseconds} ms");
            if (client.StripeOwnerOf(7) != 0 || client.StripeOwnerOf(8) != 1 || client.StripeOwnerOf(9) != 2)
                problems.Add($"the three videos did not stripe one to each card (owners {client.StripeOwnerOf(7)}, {client.StripeOwnerOf(8)}, {client.StripeOwnerOf(9)})");
            if (client.CrossAdapterPublished(0) == 0 || client.CrossAdapterPublished(1) == 0)
                problems.Add("a decode lane handed nothing across");
            if (adopted < 2)
                problems.Add("the player adopted fewer than two handed-across frames");
        }
        finally
        {
            CompositorClient.CrossAdapterLanesForTests = null;
            try
            {
                File.Delete(clip);
            }
            catch (IOException)
            {
            }
        }
    }

    private static GpuPoolCandidate Card(int index, long luid, uint vendor, long dedicated, long shared, bool? integrated, string name) =>
        new(index, luid, vendor, 0x1000u + (uint)index, dedicated, shared, integrated, name);

    private static GpuLayerDescriptor Video(int source, long clip, double seconds, float x = 0, float y = 0, float w = 640, float h = 360) => new()
    {
        SourceId = source, SourceKind = (int)GpuSourceKind.Media, Flags = GpuLayerDescriptor.FlagVisible, ClipKey = clip, SourcePathHash = 0x100 + source,
        MediaSeconds = seconds, X = x, Y = y, Width = w, Height = h, Opacity = 1, MaskResourceId = -1, LutResourceId = -1, CurveResourceId = -1,
        StillResourceId = -1, CropRight = 1, CropBottom = 1, AnchorX = 0.5f, AnchorY = 0.5f,
    };

    // ----- Striping -----

    private static void Striping(Action<bool, string> expect)
    {
        const long PrimaryLuid = 0x6030001, ArcLuid = 0x6030002, IgpuLuid = 0x6030003;
        var pool = GpuPool.Rank([Card(0, PrimaryLuid, 0x1002, 24 * Gb, 0, false, "Discrete A"), Card(1, ArcLuid, 0x8086, 4 * Gb, 0, false, "Discrete B"),
            Card(2, IgpuLuid, 0x1002, 512L << 20, 16 * Gb, true, "Integrated C")], 0, PrimaryLuid);
        var on = MultiGpuChoice.Defaults with { Master = true };
        try
        {
            expect(DecodeStriping.Lanes(MultiGpuChoice.Defaults, pool, 64 * Gb).Count == 0, "every default resolves no decode lane (Section 8: one fault domain)");
            var dual = DecodeStriping.Lanes(on, pool, 64 * Gb);
            expect(dual.Count == 1 && dual[0] is { Lane: 0, Weight: DecodeStriping.DiscreteWeight } && dual[0].Member.Adapter.Luid == ArcLuid,
                "Dual-GPU: the Tier 2 card is lane 0 with a discrete weight; the iGPU stays out without the opt-in");
            var triple = DecodeStriping.Lanes(on with { IntegratedOverflow = true }, pool, 32 * Gb);
            expect(triple.Count == 2 && triple[1] is { Lane: 1, Weight: DecodeStriping.IntegratedWeight } && triple[1].Member.Adapter.Luid == IgpuLuid,
                "Triple-GPU: opted in with 16 GB free, the Tier 3 iGPU is an active concurrent lane (lane 1, weight 1), not a fallback");
            expect(DecodeStriping.Lanes(on with { IntegratedOverflow = true }, pool, 8 * Gb).Count == 1, "below 16 GB free the iGPU lane is not started");
            _ = MultiGpuFaults.Latch(ArcLuid, "golden fault");
            var faulted = DecodeStriping.Lanes(on with { IntegratedOverflow = true }, pool, 32 * Gb);
            expect(faulted.Count == 1 && faulted[0].Member.Adapter.Luid == IgpuLuid && faulted[0].Lane == 0, "a faulted Tier 2 card gets no lane; the iGPU becomes lane 0");
        }
        finally
        {
            MultiGpuFaults.ResetForTests();
        }

        Span<int> quotas = stackalloc int[3];
        DecodeStriping.Quotas(9, [2, 2, 1], quotas);
        expect(quotas[0] == 4 && quotas[1] == 3 && quotas[2] == 2, "nine streams over weights 2 / 2 / 1 split 4 / 3 / 2 (largest remainder, the Compositor GPU first)");
        Span<int> four = stackalloc int[4];
        DecodeStriping.Quotas(2, [2, 2, 0, 0], four);
        expect(four[0] == 1 && four[1] == 1 && four[2] == 0 && four[3] == 0, "a lane that is not running (weight 0) gets nothing");

        expect(DecodeStriping.LaneOf(GpuLayerDescriptor.FlagVisible) == -1 && DecodeStriping.LaneOf(DecodeStriping.WithLane(GpuLayerDescriptor.FlagVisible, 2)) == 2
               && DecodeStriping.WithLane(DecodeStriping.WithLane(GpuLayerDescriptor.FlagVisible, 1), -1) == GpuLayerDescriptor.FlagVisible
               && (GpuLayerDescriptor.CrossAdapterLaneMask & (GpuLayerDescriptor.FlagLiquidGlass * 2 - 1)) == 0,
            "a layer's lane rides in flag bits 12-13 (lane + 1), clear of every other layer flag");

        var two = new[] { Video(0, 7, 0.5), Video(0, 8, 1.5, 320, 180, 320, 180) };
        var assigner = new DecodeStripeAssigner();
        expect(assigner.Assign(two, [2, 2, 0, 0]) == 1 && DecodeStriping.LaneOf(two[0].Flags) == -1 && DecodeStriping.LaneOf(two[1].Flags) == 0,
            "two videos over two cards: the bottom one stays the Compositor GPU's, the top one goes to lane 0");

        var grid = new GpuLayerDescriptor[9];
        for (var i = 0; i < grid.Length; i++)
            grid[i] = Video(i, 100 + i, 2.0, i % 3 * 640, i / 3 * 360);
        var striped = new DecodeStripeAssigner();
        _ = striped.Assign(grid, [2, 2, 1, 0]);
        var counts = new int[4];
        foreach (var layer in grid)
            counts[DecodeStriping.LaneOf(layer.Flags) + 1]++;
        expect(counts[0] == 4 && counts[1] == 3 && counts[2] == 2 && counts[3] == 0, "a 9-up grid stripes 4 / 3 / 2 over the Compositor GPU, the Tier 2 card and the iGPU");
        var before = grid.Select(l => (l.ClipKey, Lane: DecodeStriping.LaneOf(l.Flags))).ToDictionary(p => p.ClipKey, p => p.Lane);
        var eight = grid.Where((_, i) => i != 4).ToArray();
        _ = striped.Assign(eight, [2, 2, 1, 0]);
        expect(eight.All(l => DecodeStriping.LaneOf(l.Flags) == before[l.ClipKey]), "a clip ending never moves the other tracks between cards (sticky per clip)");
        _ = striped.Assign(eight, [2, 0, 1, 0]);
        expect(eight.All(l => DecodeStriping.LaneOf(l.Flags) != 0) && eight.Count(l => DecodeStriping.LaneOf(l.Flags) == 1) == 3,
            "a lane gone (weight 0) has its layers dealt over the rest by weight");

        var twins = new[] { Video(3, 50, 4.0), Video(3, 51, 4.0) with { Flags = GpuLayerDescriptor.FlagVisible | GpuLayerDescriptor.FlagBlurFillOnly }, Video(4, 52, 4.0) };
        _ = new DecodeStripeAssigner().Assign(twins, [2, 2, 0, 0]);
        expect(DecodeStriping.LaneOf(twins[0].Flags) == DecodeStriping.LaneOf(twins[1].Flags) && DecodeStriping.LaneOf(twins[2].Flags) != DecodeStriping.LaneOf(twins[0].Flags),
            "layers showing one frame (a blur-fill twin, a Cutout) share its card: one frame is never decoded twice");

        var client = Code(Source("Services", "CompositorClient.CrossAdapter.cs"));
        expect(Has(client, @"foreach \(var lane in CompositorMultiGpu\.DecodeLanes\(\)\)\s*StartLane\(") && Has(client, @"_ = _striping\.Assign\(layers, weights\);\s*for \(var lane = 0; lane < _producers\.Length; lane\+\+\)\s*Volatile\.Read\(ref _producers\[lane\]\)\?\.Mirror\(_shared\);")
               && Has(client, @"DecodeStriping\.LaneOf\(layer\.Flags\) == _lane\)\s*Shared\.Layer\(to, kept\+\+\) = layer;"),
            "the client starts one producer per lane, stripes each scene before the player's slot is handed over and mirrors each lane only its own layers");
        expect(Has(Code(Source("Services", "CompositorClient.cs")), @"MirrorCrossAdapter\(\);[^\n]*\n\s*_shared\.Publish\(\);"), "striping runs in Publish before the scene is published");
    }

    // ----- Double-decode suppression and fallback -----

    private static void RemoteSkip(Action<bool, string> expect)
    {
        const long F = 1_000_000;
        expect(RemoteDecode.SkipsLocal(false, 0, 0b001, 0, 0, F / 10, F), "a layer of a healthy lane asks the primary for nothing while the lane is within its miss window");
        expect(!RemoteDecode.SkipsLocal(false, 0, 0b010, 0, 0, F / 10, F), "a lane latched off (not healthy) decodes its layers on the primary at once");
        expect(!RemoteDecode.SkipsLocal(false, 1, 0b011, 0, 0, F * (RemoteDecode.MissMs + 1) / 1000, F),
            "a lane that delivered nothing within RemoteDecode.MissMs falls back to local decode (miss timeout)");
        expect(RemoteDecode.SkipsLocal(false, 1, 0b011, 0, 5 * F, 5 * F + F / 20, F), "each handed-across frame renews the window");
        expect(!RemoteDecode.SkipsLocal(true, 0, 0b111, 0, 0, 0, F) && !RemoteDecode.SkipsLocal(false, -1, 0b111, 0, 0, 0, F),
            "exact-frame scenes and the Compositor GPU's own layers always decode locally");

        var pool = Code(Source("Compositor", "DecoderPool.cs"));
        var resolve = Between(pool, "public CachedFrame? Resolve(", "private void HoldShown(");
        expect(Has(resolve, @"var remote = !repeat && SkipsLocal\(clipKey, memory, exact\);") && Has(resolve, @"if \(!repeat && !remote\)\s*Ask\(source, seconds, DemandKind\.Visible")
               && Has(resolve, @"if \(_lastWasPlaying && !repeat && !remote\)"),
            "Resolve asks neither the visible nor the play-ahead frame of a lane-owned layer (no primary / secondary double decode)");
        var streams = Code(Source("Compositor", "DecoderPool.Streams.cs"));
        expect(Has(streams, @"if \(exact is \{ CrossAdapter: true \}\)\s*memory\.RemoteHit = now;") && Has(streams, @"RemoteDecode\.SkipsLocal\(_exactOnly, lane, _healthyLanes, memory\.RemoteSince, memory\.RemoteHit"),
            "an adopted frame is the lane's delivery; the miss window runs from the layer's ownership or its last delivery");
        var worker = Code(Source("Compositor", "CompositorWorker.CrossAdapter.cs"));
        expect(Has(worker, @"_inbox is \{ \} inbox \? inbox\.HealthyLanes : 0;") && Has(worker, @"\(_activeLanes & \(1 << lane\)\) != 0 && _latchedOff\[lane\]\.Length == 0\)\s*healthy \|= 1 << lane;")
               && Has(worker, @"decoders\.PlanStreams\(header, MemoryMarshal\.CreateReadOnlySpan\(ref shared\.Layer\(slot, 0\), count\), healthyLanes: 0\);"),
            "the primary trusts only lanes its inbox sees whole and not latched off; a producer decodes every layer it is given");
        expect(Has(Code(Source("Compositor", "FrameCache.CrossAdapter.cs")), @"\(frame\.CrossAdapter, frame\.Divisor\) = \(true,"), "an adopted frame is marked handed-across with its divisor");
        expect(Has(Code(Source("Compositor", "CompositorWorker.cs")), @"PlanTurbo\(shared, slot, decoders, started\);\s*PlanStreamsFor\(shared, slot, decoders\);"), "each new scene's streams are planned before it draws");
    }

    // ----- The pipelined ring -----

    private static void PipelinedRing(Action<bool, string> expect)
    {
        var uhd = CrossAdapterContract.Packed(3840 * 2, 2160);
        var tile = CrossAdapterContract.Packed(480, 270);
        expect(tile.TotalBytes < 256 * 1024 && tile.TotalBytes % CrossAdapterContract.PlacementAlignment == 0 && tile.ChromaOffset % CrossAdapterContract.PlacementAlignment == 0
               && tile.TotalBytes * 60 < CrossAdapterContract.Nv12(3840 * 2, 2160).TotalBytes,
            "a downscaled 480x270 tile packs into its own NV12 footprint (under 256 KB), not a 3840x2160 P010 slot");
        expect(CrossAdapterContract.Slots >= 12 && CrossAdapterRing.ArenaBytes >= (ulong)(4 * uhd.TotalBytes) && CrossAdapterRing.ArenaBytes % CrossAdapterContract.HeapAlignment == 0,
            "each lane rings 12 slots over one arena that still holds four UHD P010 frames");
        expect(System.Runtime.CompilerServices.Unsafe.SizeOf<CrossAdapterFrameInfo>() == CrossAdapterFrameInfo.Bytes && CrossAdapterRing.Bytes < 64 * 1024,
            "the frame info carries the arena offset and packed size; the ring section stays small");
        var arena = 10L * tile.TotalBytes;
        expect(CrossAdapterContract.Place(0, tile.TotalBytes, arena, []) == 0 && CrossAdapterContract.Place(tile.TotalBytes, tile.TotalBytes, arena, [(0, tile.TotalBytes)]) == tile.TotalBytes,
            "frames pack one after another");
        expect(CrossAdapterContract.Place(9 * tile.TotalBytes, 2 * tile.TotalBytes, arena, [(4 * tile.TotalBytes, tile.TotalBytes)]) == 0,
            "a frame that does not fit before the end wraps to the start when that is clear");
        expect(CrossAdapterContract.Place(9 * tile.TotalBytes, 2 * tile.TotalBytes, arena, [(0, tile.TotalBytes)]) == -1 && CrossAdapterContract.Place(0, arena + 1, arena, []) == -1,
            "a frame never overwrites one the consumer still holds, nor exceeds the arena (the slot waits)");

        var worker = Code(Source("Compositor", "CompositorWorker.CrossAdapter.cs"));
        var send = Between(worker, "private bool Send(", "public void Retire(");
        expect(send.Length > 0 && !send.Contains("TryWaitFor(", StringComparison.Ordinal) && !send.Contains("WaitLanded(", StringComparison.Ordinal) && Has(send, @"!frame\.Landed\(\)\)\s*return false;"),
            "no CPU wait per frame: a copy-out is submitted and never waited for, a frame still landing is offered next turn");
        expect(Has(send, @"_inFlight\.Enqueue\(\(frame, copied, Stopwatch\.GetTimestamp\(\)\)\);\s*if \(signal < 0\)\s*\{\s*CopyInFlight = true;\s*Com\.Check\(signal,"),
            "F9: once submitted, the frame stays pinned in flight on every path, a failed shared signal included");
        expect(Has(send, @"CrossAdapterContract\.Place\(_head, footprint\.TotalBytes") && Has(send, @"CrossAdapterSlots\.Publish\(ref slot, _next, id, pathHash, frame\.Time, CrossAdapterMode\.SharedBuffer, frame\.Width, frame\.Height, footprint\.LumaPitch, _signalled\);"),
            "each frame takes its packed region and its slot is published with the lane fence value its copy signals");
        var retire = Between(worker, "public void Retire(", "public void Settle(");
        expect(Has(retire, @"if \(completed >= copy\.Copied\)[\s\S]*decoders\.Cache\.Unpin\(copy\.Frame\);") && Has(retire, @"CrossAdapterCopyStallMs\)\s*\{\s*CopyInFlight = true;\s*throw new GpuException\(Com\.DeviceHung"),
            "landed copies unpin in order; a hung copy queue keeps its pins and stops the worker");
        expect(Has(worker, @"outbox\.Settle\(decoders, 2000\);\s*var copyStuck = outbox is \{ CopyInFlight: true \}"), "teardown waits for the copies in flight before anything is freed");
        expect(Has(worker, @"var inside = info\.PackedBytes >= need\.TotalBytes && need\.LumaPitch == frame\.LumaPitch && \(long\)info\.ChromaOffset == need\.ChromaOffset\s*&& info\.Offset <= CrossAdapterRing\.ArenaBytes")
               && Has(worker, @"if \(serial > 0 && inside && Buffer\(lane\) is var buffer"),
            "the consumer copies only a region inside the lane's arena that holds the frame's own footprint");
        expect(Has(worker, @"decoders\.RequestAhead\(layer\.SourceId[\s\S]{0,160}outbox\.OfferAhead\("), "while playing, a lane decodes and hands across play-ahead frames");
    }

    // ----- Live tile downscaling -----

    private static void TileDownscaling(Action<bool, string> expect)
    {
        var tile = Video(1, 9, 1.0, 640, 360, 640, 360);
        var (w, h) = TileDownscale.ShownBox(tile, 1920, 1080, 1920, 1080);
        expect(Math.Abs(w - 640) < 1e-6 && Math.Abs(h - 360) < 1e-6 && TileDownscale.ShownBox(tile, 1920, 1080, 960, 540, 2).Width is var zoomed && Math.Abs(zoomed - 640) < 1e-6,
            "a tile's on-screen box is its canvas box at the output's fit scale times the viewer's zoom");
        expect(TileDownscale.Divisor(true, false, 9, 640, 360, 1, 1, 1920, 1080, 1) == 2 && TileDownscale.Divisor(true, false, 9, 640, 360, 1, 1, 3840, 2160, 1) == 4,
            "a 9-up grid playing decodes 1080p tiles at 1/2 and UHD tiles at 1/4");
        expect(TileDownscale.Divisor(true, false, 1, 640, 360, 1, 1, 3840, 2160, 1) == 1, "a soloed video decodes at native size");
        expect(TileDownscale.Divisor(false, false, 9, 640, 360, 1, 1, 3840, 2160, 4) == 1 && TileDownscale.Divisor(true, true, 9, 640, 360, 1, 1, 3840, 2160, 4) == 1,
            "pausing and exact frames (exports, FlagExactFrames) snap back to native size");
        expect(TileDownscale.Divisor(true, false, 9, 1280, 720, 1, 1, 1920, 1080, 2) == 1 && TileDownscale.Divisor(true, false, 9, 640, 360, 0.25, 0.25, 3840, 2160, 4) == 1,
            "zooming in (a larger box, or a cropped close-up) snaps straight back to native size");
        expect(TileDownscale.Divisor(true, false, 4, 940, 530, 1, 1, 1920, 1080, 1) == 1 && TileDownscale.Divisor(true, false, 4, 940, 530, 1, 1, 1920, 1080, 2) == 2
               && TileDownscale.Divisor(true, false, 4, 860, 480, 1, 1, 1920, 1080, 1) == 2,
            "going coarser needs the box well inside the threshold (hysteresis); going finer is immediate");
        expect(TileDownscale.Eligible(tile, 0) && !TileDownscale.Eligible(tile with { EffectCount = 1 }, 0) && !TileDownscale.Eligible(tile, 9)
               && !TileDownscale.Eligible(tile with { TiltX = 15 }, 0) && !TileDownscale.Eligible(tile with { Flags = tile.Flags | GpuLayerDescriptor.FlagInterpolate }, 0)
               && !TileDownscale.Eligible(tile with { MaskResourceId = 2 }, 0),
            "only plain tiles downscale: never with effects, a mask, interpolation, a 3D tilt or under the magnifier");

        var streams = Code(Source("Compositor", "DecoderPool.Streams.cs"));
        expect(Has(streams, @"var live = !exact && \(header\.IsPlaying != 0 \|\| \(header\.Flags & FrameSceneHeader\.FlagScrubbing\) != 0\) && header\.ViewMode == 0")
               && Has(streams, @"if \(!live\)\s*\{[\s\S]*?Want\(source, 1\);"),
            "the plan is live only while playing or scrubbing the flat view; otherwise every source goes back to native");
        expect(Has(streams, @"source\.WantedDivisor = divisor;\s*_ = _cache\.SetFinest\(source\.Serial, divisor\);"), "a source's divisor and the cache's finest picture move together");
        var cache = Code(Source("Compositor", "FrameCache.Tiles.cs"));
        expect(Has(cache, @"if \(list\[i\]\.Divisor <= divisor\)\s*continue;[\s\S]*Retire\(frame\);") && Has(cache, @"_native\[frame\.Source\] = [^;]+;\s*return frame\.Divisor > \(_finest\.TryGetValue\(frame\.Source, out var divisor\) \? divisor : 1\);")
               && Has(Code(Source("Compositor", "FrameCache.cs")), @"if \(_forgotten\.Contains\(frame\.Source\) \|\| TooCoarseLocked\(frame\)\)"),
            "snapping finer evicts the coarser frames at once and refuses a coarse picture still being decoded");
        var decoder = Code(Source("Compositor", "D3D12VideoDecoder.Downscale.cs")) + Code(Source("Compositor", "D3D12VideoDecoder.cs"));
        expect(Has(decoder, @"OutputDivisor") && Has(decoder, @"DecodeDownscale\.Output\("), "DecodeFrame1's conversion output takes the tile's divisor (where the device can scale)");
        expect(Has(Code(Source("Compositor", "DecoderPool.Lanes.cs")), @"OutputDivisor = [a-zA-Z.]*WantedDivisor"), "the lanes hand each source's divisor to its decoders");
    }

    // ----- Pool scaling and the strip yield -----

    private static void PoolScaling(Action<bool, string> expect)
    {
        expect(StreamScaling.Capacity(6) == StreamScaling.BaseCapacity && StreamScaling.Capacity(9) == 18 && StreamScaling.Capacity(40) == StreamScaling.MostCapacity,
            "the open-decoder capacity stays 12 up to six videos, grows by two per stream past it (18 at nine), capped at 24");
        expect(StreamScaling.Lanes(6, 9, 32, 0, warp: false) == 10 && StreamScaling.Lanes(6, 6, 32, 0, false) == 6 && StreamScaling.Lanes(6, 20, 32, 0, false) == StreamScaling.MostLanes
               && StreamScaling.Lanes(6, 9, 8, 0, false) == 6 && StreamScaling.Lanes(6, 9, 32, 0, false, singleDecodeQueue: true) == StreamScaling.SingleQueueMaxLanes
               && StreamScaling.Lanes(6, 9, 6, 0, false, singleDecodeQueue: true) == 4,
            "nine videos run ten decode lanes on multi-queue cards, capped at 6 on single-decode-queue adapters (AMD VCN) and Math.Max(2, processors - 2) for OS/DWM headroom");
        expect(StreamScaling.Lanes(3, 9, 32, 3, false) == 3 && StreamScaling.Lanes(1, 9, 32, 0, warp: true) == 1, "an explicit thread count and WARP never scale");
        var pool = Code(Source("Compositor", "DecoderPool.cs")) + Code(Source("Compositor", "DecoderPool.Streams.cs"));
        expect(!Has(pool, @"public const int Capacity = 12;") && Has(pool, @"public int Capacity => StreamScaling\.Capacity\(") && Has(pool, @"new long\[Math\.Max\(lanes, StreamScaling\.MostLanes\)\]")
               && Has(pool, @"EnsureLanes\(videos\);"),
            "the pool's capacity follows the videos on screen and its lanes grow on the compositor thread");

        var settings = AppSettings.Current;
        var (wasPause, wasPlaying) = (settings.PauseBackgroundWhilePlaying, WorkScheduler.IsPlaying);
        try
        {
            settings.PauseBackgroundWhilePlaying = false;
            WorkScheduler.IsPlaying = true;
            WorkScheduler.NoteVideoStreams(4);
            var light = WorkScheduler.BackgroundPaused;
            WorkScheduler.NoteVideoStreams(9);
            expect(!light && WorkScheduler.HeavyPlayback && WorkScheduler.BackgroundPaused,
                "with Pause background work while playing off, four streams leave strips running and nine pause them");
            WorkScheduler.IsPlaying = false;
            expect(!WorkScheduler.HeavyPlayback && !WorkScheduler.BackgroundPaused, "the yield ends with playback");
        }
        finally
        {
            WorkScheduler.NoteVideoStreams(0);
            WorkScheduler.IsPlaying = wasPlaying;
            settings.PauseBackgroundWhilePlaying = wasPause;
        }

        expect(Has(Code(Source("Services", "CompositorClient.CrossAdapter.cs")), @"if \(_player\)[\s\S]{0,320}WorkScheduler\.NoteVideoStreams\(videos\);"), "the player's scenes report their video count");
    }

    // ----- v6.1.0: Primary-first model-aware AI routing & secondary-GPU AI crash step-down -----

    private static void AiPrimaryFirstAndStepDown(Action<bool, string> expect)
    {
        const long Mb = 1L << 20;
        const long PrimaryLuid = 0x6100001, ArcLuid = 0x6100002, IgpuLuid = 0x6100003;
        var hardware = new AiHardware(0, PrimaryLuid, 0, false, false) { Cards = [(0, PrimaryLuid), (1, ArcLuid), (2, IgpuLuid)] };
        var primaryIdle = new AiAdapterLoad(0, PrimaryLuid, GpuTier.Primary, 20 * Gb, 4 * Gb, Decoding: false, Encoding: false, Speed: 1.0, Busy: false);
        var primaryBusy = primaryIdle with { Busy = true, Decoding = true };
        var primaryFull = primaryIdle with { UsageBytes = 19800 * Mb };
        var arcIdle = new AiAdapterLoad(1, ArcLuid, GpuTier.SecondaryMedia, 3584 * Mb, 512 * Mb, Decoding: false, Encoding: false, Speed: 0.25, Busy: false);
        var arcFast = arcIdle with { Speed = 0.5 };
        var igpu = new AiAdapterLoad(2, IgpuLuid, GpuTier.Integrated, 16 * Gb, 1 * Gb, Decoding: false, Encoding: false, Speed: 0.1, Busy: false);

        MultiGpuFaults.ResetForTests();
        try
        {
            // Idle Primary (MassivelyFaster) wins Background (VOD Chapterizer MobileCLIP, Whisper), Heavy (SAM 2, RIFE, Demucs), and Interactive.
            expect(AiRouting.Route(AiRouteClass.Background, 256 * Mb, primaryIdle, [arcIdle, igpu], aiOffloadOn: true, integratedAllowed: true) is { AdapterIndex: 0, Tier: GpuTier.Primary }
                   && AiRouting.Route(AiRouteClass.Background, 1024 * Mb, primaryIdle, [arcIdle, igpu], true, true) is { AdapterIndex: 0, Tier: GpuTier.Primary }
                   && AiRouting.Route(AiRouteClass.Heavy, 2048 * Mb, primaryIdle, [arcIdle, igpu], true, true) is { AdapterIndex: 0, Tier: GpuTier.Primary }
                   && AiRouting.Route(AiRouteClass.Interactive, 512 * Mb, primaryIdle, [arcIdle, igpu], true, true) is { AdapterIndex: 0, Tier: GpuTier.Primary },
                "idle Primary GPU (MassivelyFaster) takes Background (VOD Chapterizer, Whisper), Heavy (SAM 2, RIFE, Demucs), and Interactive jobs first");

            // Idle Primary with comparably fast secondary: Background & Heavy stay on faster Primary; lightweight Interactive may offload.
            expect(AiRouting.Route(AiRouteClass.Background, 256 * Mb, primaryIdle, [arcFast, igpu], true, false) is { AdapterIndex: 0, Tier: GpuTier.Primary }
                   && AiRouting.Route(AiRouteClass.Heavy, 2048 * Mb, primaryIdle, [arcFast, igpu], true, false) is { AdapterIndex: 0, Tier: GpuTier.Primary }
                   && AiRouting.Route(AiRouteClass.Interactive, 512 * Mb, primaryIdle, [arcFast, igpu], true, false) is { AdapterIndex: 1, Tier: GpuTier.SecondaryMedia },
                "idle Primary keeps faster Background and Heavy workloads; lightweight Interactive offloads when secondary is comparably fast");

            // Primary busy (playback/scrub/export) OR Primary does not fit -> routes to usable Tier 2 secondary (or opt-in iGPU when decode busy).
            expect(AiRouting.Route(AiRouteClass.Background, 256 * Mb, primaryBusy, [arcIdle, igpu], true, true) is { AdapterIndex: 1, Tier: GpuTier.SecondaryMedia }
                   && AiRouting.Route(AiRouteClass.Background, 256 * Mb, primaryBusy, [arcIdle with { Decoding = true }, igpu], true, true) is { AdapterIndex: 2, Tier: GpuTier.Integrated }
                   && AiRouting.Route(AiRouteClass.Heavy, 2048 * Mb, primaryBusy, [arcIdle, igpu], true, false) is { AdapterIndex: 1, Tier: GpuTier.SecondaryMedia }
                   && AiRouting.Route(AiRouteClass.Background, 512 * Mb, primaryFull, [arcIdle, igpu], true, false) is { AdapterIndex: 1, Tier: GpuTier.SecondaryMedia }
                   && AiRouting.Route(AiRouteClass.Heavy, 512 * Mb, primaryFull, [arcIdle, igpu], true, false) is { AdapterIndex: 1, Tier: GpuTier.SecondaryMedia },
                "busy or full Primary offloads AI to a usable Tier 2 secondary GPU (or opt-in iGPU when decode is busy)");

            // Explicit user adapter overrides remain unchanged.
            expect(AiPlacements.Route(AiWorkload.Vision, AiRouteClass.Background, 256 * Mb, setting: 1, hardware, primaryIdle, [arcIdle], true, false) is { AdapterIndex: 1, Luid: ArcLuid }
                   && AiPlacements.Route(AiWorkload.Vision, AiRouteClass.Heavy, 2048 * Mb, setting: HardwareRoles.ProcessorOnly, hardware, primaryIdle, [arcIdle], true, false) is { Device: AiDeviceKind.Processor }
                   && AiPlacements.Route(AiWorkload.Audio, AiRouteClass.Background, 1024 * Mb, setting: AppSettings.AiAdapterNpu, hardware with { NpuLuid = 0x99 }, primaryIdle, [arcIdle], true, false) is { Device: AiDeviceKind.Npu },
                "explicit adapter index, NPU, and Processor overrides bypass Auto routing unchanged");

            // Model-aware route class mapping.
            expect(AiWorkerHost.RouteClassOf(AiModelId.MobileClip) == AiRouteClass.Background
                   && AiWorkerHost.RouteClassOf(AiModelId.Whisper) == AiRouteClass.Background
                   && AiWorkerHost.RouteClassOf(AiModelId.Sam2) == AiRouteClass.Heavy
                   && AiWorkerHost.RouteClassOf(AiModelId.Rife) == AiRouteClass.Heavy
                   && AiWorkerHost.RouteClassOf(DemucsWireProtocol.ModelId) == AiRouteClass.Heavy
                   && AiWorkerHost.RouteClassOf(AiModelId.EdgeSam) == AiRouteClass.Interactive
                   && AiWorkerHost.RouteClassOf(AiModelId.DeepFilterNet3) == AiRouteClass.Interactive,
                "AiWorkerHost classifies MobileCLIP/Whisper as Background, SAM 2/RIFE/Demucs as Heavy, and EdgeSAM/DeepFilterNet3 as Interactive");

            // Secondary-GPU AI crash step-down: Auto secondary placement latches (luid, GpuWorkload.Ai) only and routes next start back to Primary immediately.
            var secondaryPlacement = new AiPlacement(AiExecutionProvider.DirectML, AiDeviceKind.Gpu, 1, ArcLuid, false, "Second GPU");
            var primaryPlacement = new AiPlacement(AiExecutionProvider.DirectML, AiDeviceKind.Gpu, 0, PrimaryLuid, true, "Primary");
            expect(AiWorkerHost.IsAutoSecondaryPlacement(HardwareRoles.Auto, secondaryPlacement, PrimaryLuid)
                   && !AiWorkerHost.IsAutoSecondaryPlacement(HardwareRoles.Auto, primaryPlacement, PrimaryLuid)
                   && !AiWorkerHost.IsAutoSecondaryPlacement(1, secondaryPlacement, PrimaryLuid),
                "only Auto placements on a non-compositor GPU qualify for secondary-GPU crash step-down");

            var stepped = AiWorkerHost.TryStepDownSecondaryCrash(autoSecondaryGpu: true, secondaryPlacement, unchecked((int)0xC0000005), "The AI worker stopped unexpectedly.");
            expect(stepped
                   && MultiGpuFaults.IsFaulted(ArcLuid, GpuWorkload.Ai)
                   && !MultiGpuFaults.IsFaulted(ArcLuid, GpuWorkload.Strips)
                   && !MultiGpuFaults.IsFaulted(ArcLuid, GpuWorkload.TrackDecode)
                   && !MultiGpuFaults.IsFaulted(PrimaryLuid, GpuWorkload.Ai)
                   && AiRouting.Route(AiRouteClass.Background, 256 * Mb, primaryBusy, [arcIdle], true, false) is { AdapterIndex: 0, Tier: GpuTier.Primary },
                "abnormal exit (0xC0000005) on Auto secondary GPU latches only GpuWorkload.Ai on that LUID and immediately routes next start to Primary");
        }
        finally
        {
            MultiGpuFaults.ResetForTests();
        }

        var host = Code(Source("Compositor", "AiBridge", "AiWorkerHost.cs"));
        var detach = Between(host, "private void Detach(", "internal static bool IsAutoSecondaryPlacement(");
        expect(Has(detach, @"TryStepDownSecondaryCrash\(s\.AutoSecondaryGpu, s\.Placement, exitCode, why\)")
               && Has(detach, @"_state = AiWorkerState\.Lost;[\s\S]{0,600}else\s*\{\s*RecordCrash\(\);")
               && Has(host, @"stepDownSecondary: true")
               && Has(host, @"pending\.SteppedDownFromSecondary")
               && Has(host, @"ExportProgressState\.Current\.IsExporting"),
            "AiWorkerHost steps down secondary-GPU abnormal exits without tripping Primary's 3-strike breaker, retries once on Primary, and treats export as Primary busy");
    }

    // ----- helpers -----

    private static bool Has(string text, string pattern) => Regex.IsMatch(text, pattern);

    private static string Between(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        if (start < 0)
            return "";
        var end = text.IndexOf(to, start + from.Length, StringComparison.Ordinal);
        return end < 0 ? text[start..] : text[start..end];
    }

    private static string Source(params string[] parts)
    {
        var path = Path.GetFullPath(Path.Combine([SourceProbe.Root, "src", .. parts]));
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    // The text without whole-line and trailing // comments, line endings as LF (source scans must find code, not a mention).
    private static string Code(string text) =>
        Regex.Replace(Regex.Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), @"^\s*//.*$", "", RegexOptions.Multiline), @"\s//[^""\n]*$", "", RegexOptions.Multiline);
}
