using System.IO;
using System.Text.RegularExpressions;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0B2 regression goldens beside the Wave 0 contract (WaveContract6_0B2Tests): the 6.0B audit items F37 / F40 / F41, the Triple-GPU
/// pool through GpuAdapters, VRAM- and busy-aware AI routing with LUID pinning, the cross-adapter handoff between two real devices (a GPU
/// and WARP) with its buffer fallback and its isolation from a secondary's faults, velocity-gated key-frame-only scrubbing and occlusion
/// culling as wired in the decode lanes and the renderer. The runtime cases (cross-adapter, tier ranking, AI routing) need no source tree
/// and also run on the test PCs (local\harness\HandPeg\harness-60b2.json, AutoTest -Mode Full / Remote).
/// </summary>
public static class MultiGpu60B2Tests
{
    private const long Mb = 1L << 20, Gb = 1L << 30;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("multigpu-60b2-f37-ring-stamps", "# F37: each AI ring slot's frame is published and checked before it is read or acknowledged.", RingStamps);
        yield return GoldenKit.Case("multigpu-60b2-f40-warm-bound", "# F40: a bindable RIFE session warms on device buffers, never the seven FP32 staging planes.", WarmBound);
        yield return GoldenKit.Case("multigpu-60b2-f41-ring-retire", "# F41: a timed-out RIFE ring generation is fence-retired onto a swept list, never stranded.", RingRetire);
        yield return GoldenKit.Case("multigpu-60b2-tier-ranking", "# Triple-GPU pool through GpuAdapters: no index 0 or carve-out trap, discrete-first OfVendor, Section 8 Auto.", TierRanking);
        yield return GoldenKit.Case("multigpu-60b2-ai-routing", "# AI placement routed by live VRAM headroom and activity, LUID pinned, no-fit refused.", AiRoutes);
        yield return GoldenKit.Case("multigpu-60b2-cross-adapter", "# A frame-sized buffer crosses from one device to another (GPU and WARP) by name, fence CPU-checked.", CrossAdapter);
        yield return GoldenKit.Case("multigpu-60b2-secondary-isolation", "# A secondary's fault or stall latches its lane off: no primary GPU wait, no lane fault, quarantine.", Isolation);
        yield return GoldenKit.Case("multigpu-60b2-idr-scrub", "# Velocity-gated key-frame-only scrubbing in the lanes and the snap back to exact frames.", IdrScrub);
        yield return GoldenKit.Case("multigpu-60b2-occlusion", "# Hidden lower tracks are neither resolved nor drawn, only under a covering layer that has a picture.", Occlusion);
        yield return GoldenKit.Case("multigpu-60b2-producer", "# A1-1: the player's client runs the Track 2+ decode worker, mirrors its sources and scenes, and adopts its frames.", Producer);
    }

    // A1-1, end to end: a client on WARP (the player's stand-in) with the Track 2+ worker forced onto this machine's GPU (the Multi-GPU policy
    // never pools WARP) and a two-layer scene of one clip: the top layer's frames are decoded on the GPU, handed across and adopted by the
    // player's worker. The golden text is the same everywhere; without FFmpeg or a GPU beside WARP it does not run (said on the console),
    // except on the designated harness run, where it must.
    private static void Producer(System.Text.StringBuilder text, List<string> problems)
    {
        text.Append("checks: the client starts the Track 2+ decode worker when its decode bit is set, and only then\n")
            .Append("checks: its sources and Track 2+ scenes are mirrored and the player's adopted-frame counter advances\n");
        if (!Has(Code(Source("Services", "CompositorClient.CrossAdapter.cs")), @"if \(\(MultiGpuControl\.Enabled\(ref control\) & MultiGpuEnableBits\.CrossAdapterDecode\) == 0\)\s*return;"))
            problems.Add("a client without the decode bit must start no Track 2+ decode worker");
        void Skip(string why)
        {
            if (Environment.GetEnvironmentVariable(RequireCrossAdapterVariable) == "1")
                problems.Add("the designated harness run needs the Track 2+ worker to run, but " + why);
            else
                Console.WriteLine("  note  multigpu-60b2-producer: not run, " + why);
        }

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
        var clip = Path.Combine(folder, "track2-" + Guid.NewGuid().ToString("N") + ".mp4");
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
        CompositorClient.CrossAdapterForTests = (own, player) => [CompositorWorker.Argument, own, index, CompositorWorker.CrossAdapterOption, player, "0"];
        try
        {
            using var client = new CompositorClient(adapter: warp, keepStandby: false);
            if (client.CrossAdapterProcessId == 0)
            {
                problems.Add("the client did not start the Track 2+ decode worker though its decode bit was set");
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
                for (var l = 0; l < 2; l++)
                {
                    // The bottom layer (Track 1) stays the player's own; the top one (Track 2) a second later is the worker's.
                    ref var layer = ref client.Layer(l);
                    layer.SourceKind = (int)GpuSourceKind.Media;
                    (layer.SourceId, layer.MediaSeconds, layer.ClipKey, layer.SourcePathHash) = (0, (frame + 0.5 + 30 * l) / 30, 7 + l, hash);
                    (layer.X, layer.Y, layer.Width, layer.Height) = l == 0 ? (0f, 0f, W, H) : (W / 2f, H / 2f, W / 2f, H / 2f);
                    (layer.AnchorX, layer.AnchorY, layer.Opacity) = (0.5f, 0.5f, 1);
                    (layer.MaskResourceId, layer.LutResourceId, layer.CurveResourceId, layer.StillResourceId) = (-1, -1, -1, -1);
                    (layer.CropRight, layer.CropBottom) = (1, 1);
                    layer.Flags = GpuLayerDescriptor.FlagVisible;
                }

                scene.ActiveLayerCount = 2;
                return client.WaitForFrame(client.Publish(), 10_000);
            }

            long adopted = 0;
            var drawn = 0;
            clock.Restart();
            for (var frame = 0; clock.ElapsedMilliseconds < 30_000 && adopted == 0; frame = (frame + 1) % 30)
            {
                drawn += Draw(frame) ? 1 : 0;
                adopted = Volatile.Read(ref MultiGpuControl.Long(ref client.Memory.Control, MultiGpuControl.CrossAdapterFrames));
            }

            Console.WriteLine($"  note  multigpu-60b2-producer: {adopted} frame(s) adopted from {card.Name} after {drawn} scene(s) on WARP, {clock.ElapsedMilliseconds} ms");
            if (adopted == 0)
                problems.Add("the player adopted no frame the Track 2+ worker decoded on the other adapter (its adopted-frame counter did not advance)");
        }
        finally
        {
            CompositorClient.CrossAdapterForTests = null;
            try
            {
                File.Delete(clip);
            }
            catch (IOException)
            {
            }
        }
    }

    // ----- F37 / F40 / F41 -----

    private static void RingStamps(Action<bool, string> expect)
    {
        var name = "HandPegGoldenStamps" + Environment.ProcessId + "_" + Environment.TickCount64;
        expect(AiSlotStamps.Open(name) is null, "the AI side opens no stamps the compositor has not made (the ring is not there)");
        using (var made = AiSlotStamps.Create(name))
        {
            made.Publish(1, 41);
            using var opened = AiSlotStamps.Open(name);
            expect(opened is not null && opened.Frame(1) == 41 && opened.Frame(2) == 0, "a slot's published frame crosses to the AI side by name; an unpacked slot holds none");
            made.Publish(1, 0);
            expect(opened?.Frame(1) == 0, "a failed pack withdraws the slot's frame");
        }

        var bridge = Code(Source("Compositor", "AiBridge", "AiTensorBridge.cs"));
        expect(Has(bridge, @"_stamps\.Publish\(slot, frame\);\s*try\s*\{\s*_list\.Begin\(\);"), "Pack publishes the slot's frame before writing the slot");
        expect(Has(bridge, @"public bool Run\([^)]*\)\s*\{\s*if \(!Holds\(frame\)\)\s*return false;") && Has(bridge, @"_input\.Wait\(frame, timeoutMilliseconds\) && Run\(frame, infer\)"),
            "a skipped frame (its slot holds another) is never run nor acknowledged");
        expect(Has(bridge, @"!Holds\(frame\)\)\s*return false;[\s\S]*?_stamps\.Frame\(AiRingLayout\.SlotOf\(frame\)\) != frame\)\s*return false;\s*AiTensorBridge\.Signal\(_queue, _output, frame\);"),
            "ReadPacked checks the slot before the copy and again after it, then acknowledges");
        var rife = Code(Worker("RifeHandler.cs"));
        var holds = Between(rife, "private bool RingHolds(", "private StagedInputs Staged(");
        expect(Has(holds, @"ring\.Claimed\(slot\) == frame\)\s*return false;") && Has(holds, @"return _ringStamps is \{ \} stamps && stamps\.Frame\(slot\) == frame;")
               && !holds.Contains("is not { } stamps ||", StringComparison.Ordinal),
            "F8: the AI worker reads a RIFE slot only with the generation's stamp table and an exact match (a missing table admits nothing)");
        expect(Has(rife, @"if \(!RingHolds\(context, ring, frame\)\)[\s\S]*?ring\.Claim\(slot, frame\);\s*if \(Bindable\(session\)"),
            "F8: the frame is claimed before either RIFE path runs, so a retry after a timeout never reads it twice");
    }

    private static void WarmBound(Action<bool, string> expect)
    {
        var rife = Code(Worker("RifeHandler.cs"));
        var warm = Between(rife, "internal AiJobStatus Warm(", "private bool WarmBound(");
        expect(Has(warm, @"if \(Bindable\(session\) && !_bindingFailed\)[\s\S]*WarmBound\(context, session, layout\)[\s\S]*\(_warmed, _staging\) = \(layout, null\);[\s\S]*var staging = Staged\(session, layout\);"),
            "Warm binds a bindable session's warm-up on device buffers before (instead of) any staging, and drops kept staging");
        var bound = Between(rife, "private bool WarmBound(", "private void Retire(");
        expect(bound.Length > 0 && !bound.Contains("new float[", StringComparison.Ordinal) && !bound.Contains("Staged(", StringComparison.Ordinal)
               && Has(bound, @"OrtSession\.TensorFloat16") && Has(bound, @"session\.RunBound\("),
            "the bound warm-up allocates no FP32 planes: four FP16 tensors over device buffers, one bound run");
        expect(Has(bound, @"if \(finished\)\s*Release\(\);\s*else\s*Retire\(queue, Release\);"), "its buffers go once the queue is idle, else onto the retirement list");
    }

    private static void RingRetire(Action<bool, string> expect)
    {
        var rife = Code(Worker("RifeHandler.cs"));
        var ring = Code(Worker("RifeHandler.Ring.cs"));
        var open = Between(rife, "private Ring? Open(", "public void Dispose()");
        expect(Has(open, @"SweepRetired\(\);[\s\S]*if \(_ring is \{ \} old\)\s*\{\s*_ring = null;\s*Retire\(Queue\(context\), old\.Release\);") && !open.Contains("_ring?.Dispose()", StringComparison.Ordinal),
            "a generation change retires the old ring against the queue's fence (no 2 s wait that strands it on a timeout)");
        expect(Has(rife, @"fence = queue\.Signal\(\);\s*if \(queue\.IsDone\(fence\)\)") && Has(rife, @"_retired\.Add\(\(fence, release\)\);"),
            "Retire releases at once when the queue is past the work, else lists it with the fence value after that work");
        expect(Has(rife, @"done = idle \|\| queue\.IsDone\(_retired\[i\]\.Fence\);") && Has(rife, @"_retired\.RemoveAt\(i\);\s*release\(\);"), "SweepRetired releases each entry once its fence passed");
        expect(Has(rife, @"if \(!idle && _retired\[i\]\.Fence == ulong\.MaxValue\)[\s\S]*renewed = queue\.Signal\(\);[\s\S]*_retired\[i\] = \(renewed, _retired\[i\]\.Release\);"),
            "F18: an entry whose retirement signal failed takes a later signal's value (never waits for ulong.MaxValue)");
        var dispose = Between(rife, "public void Dispose()", "\n}");
        expect(Has(dispose, @"_ring\?\.Dispose\(\);[\s\S]*idle = busy\.WaitIdle\(2000\);\s*SweepRetired\(idle\);"), "Dispose sweeps what was retired once the queue went idle, every entry when it did");
        expect(Has(ring, @"public void Dispose\(\)\s*\{\s*if \(!_queue\.WaitIdle\(2000\) && _gpu\.CaptureRemoval\(\) >= 0\)\s*return;\s*Release\(\);") && Has(ring, @"public void Release\(\)"),
            "a ring's release is its own (the sweep calls it), Dispose waits for the queue first");
    }

    // ----- Triple-GPU pool and AI routing -----

    private static GpuAdapter Card(int index, string name, uint vendor, uint device, long mb, long luid, bool? integrated) =>
        new(index, name) { VendorId = vendor, DeviceId = device, DedicatedVideoMemoryMb = mb, Luid = luid, Integrated = integrated };

    private static void TierRanking(Action<bool, string> expect)
    {
        var uhd = Card(0, "Intel(R) UHD Graphics 770", 0x8086, 0x4680, 128, 0x10, true);
        var xtx = Card(1, "AMD Radeon RX 7900 XTX", 0x1002, 0x744C, 24560, 0x20, false);
        var a310 = Card(2, "Intel(R) Arc(TM) A310", 0x8086, 0x56A6, 4096, 0x30, false);
        var apu = Card(3, "AMD Radeon(TM) Graphics", 0x1002, 0x164E, 8192, 0x40, true);
        var keptIndex = GpuAdapters.CompositorIndex;
        using var listing = GpuAdapters.ListingForTests([uhd, xtx, a310, apu]);
        try
        {
            GpuAdapters.CompositorIndex = -1;
            var pool = GpuAdapters.Pool;
            expect(pool.Primary?.Adapter.Index == 1 && pool.Secondary?.Adapter.Index == 2 && pool.OfTier(GpuTier.Integrated).Select(m => m.Adapter.Index).Order().SequenceEqual([0, 3]),
                "the 24 GB card is the Primary, the 4 GB Arc Tier 2, and both iGPUs Tier 3 (an 8 GB BIOS carve-out never outranks the Arc)");
            expect(GpuAdapters.OfVendor(0x8086)?.Index == 2 && GpuAdapters.OfVendor(0x1002)?.Index == 1,
                "OfVendor takes a vendor's discrete card before its iGPU (QSV on the Arc, not the UHD DXGI lists first)");
            IReadOnlyList<GpuAdapter> cards = [uhd, xtx, a310, apu];
            expect(MfEncoderMft.SearchOrder(ExportLoopbackSettings.FamilyQuickSync, 0x20, xtx.Name, cards, pinnedLuid: GpuAdapters.OfVendor(0x8086)?.Luid ?? 0) is [(0x30, true, _), ..]
                   && MfEncoderMft.SearchOrder(ExportLoopbackSettings.FamilyQuickSync, 0x20, xtx.Name, cards) is [(0x10, _, _), ..],
                "F16: the offloaded Encoded Preview pins its QSV encoder to the Arc the editor resolved (unpinned: DXGI's first Intel card, as before)");

            GpuAdapters.CompositorIndex = 1;
            var settings = AppSettings.Current;
            if (settings is { BackgroundGpu: -1, MultiGpuEnabled: false, MultiGpuStrips: AppSettings.MultiGpuFollow })
                expect(GpuAdapters.BackgroundAdapter?.Index == 1 && !GpuAdapters.HasSeparateBackgroundCard,
                    "Section 8: Background Auto stays the Compositor GPU while Multi-GPU is off (never the Arc on its own)");
            expect(GpuAdapters.OwnerOf(GpuWorkload.Strips) is { Offloaded: false } || settings.MultiGpuEnabled || settings.MultiGpuStrips == AppSettings.MultiGpuOn,
                "with every Multi-GPU default the strips' owner is the Compositor GPU");
        }
        finally
        {
            GpuAdapters.CompositorIndex = keptIndex;
        }
    }

    private static void AiRoutes(Action<bool, string> expect)
    {
        MultiGpuFaults.ResetForTests();
        var hardware = new AiHardware(1, 0x20, 0, false, false) { Cards = [(0, 0x10), (1, 0x20), (2, 0x30)] };
        expect(AiPlacements.Resolve(AiWorkload.Vision, 2, hardware) is { AdapterIndex: 2, Luid: 0x30, ZeroCopy: false } && hardware.LuidOf(9) == 0,
            "a chosen card other than the compositor's keeps its own LUID (pinned); an unlisted one stays 0");
        var primary = new AiAdapterLoad(1, 0x20, GpuTier.Primary, 20 * Gb, 6 * Gb, Decoding: true, Encoding: false, Speed: 1.0, Busy: true);
        var arc = new AiAdapterLoad(2, 0x30, GpuTier.SecondaryMedia, 3584 * Mb, 1200 * Mb, Decoding: false, Encoding: false, Speed: 0.25, Busy: false);
        expect(AiPlacements.Route(AiWorkload.Vision, AiRouteClass.Interactive, 1 * Gb, HardwareRoles.Auto, hardware, primary, [arc], aiOffloadOn: false, integratedAllowed: false)
                   is { AdapterIndex: 1, Luid: 0x20, ZeroCopy: true },
            "Multi-GPU AI off: Resolve's zero-copy Compositor GPU placement");
        expect(AiPlacements.Route(AiWorkload.Vision, AiRouteClass.Interactive, 1 * Gb, HardwareRoles.Auto, hardware, primary, [arc], true, false)
                   is { AdapterIndex: 2, Luid: 0x30, ZeroCopy: false, Provider: AiExecutionProvider.DirectML },
            "a busy Primary: the 4 GB Arc whose live headroom fits the model takes it (LUID pinned, frames through system memory)");
        expect(AiPlacements.Route(AiWorkload.Vision, AiRouteClass.Interactive, 1 * Gb, HardwareRoles.Auto, hardware, primary, [arc with { Decoding = true, Encoding = true, UsageBytes = 2400 * Mb }], true, false)
                   is { AdapterIndex: 1 },
            "an Arc busy decoding and encoding QSV without headroom for the model leaves it on the Primary");
        expect(AiPlacements.Route(AiWorkload.Vision, AiRouteClass.Heavy, 30 * Gb, HardwareRoles.Auto, hardware, primary, [arc], true, false) is null,
            "a model no GPU fits is refused (null): the host keeps the native path instead of loading it on the Compositor GPU");
        expect(AiPlacements.Route(AiWorkload.Vision, AiRouteClass.Interactive, 1 * Gb, 2, hardware, primary, [arc], true, false) is { AdapterIndex: 2, Luid: 0x30 }
               && AiPlacements.Route(AiWorkload.Audio, AiRouteClass.Background, 1 * Gb, HardwareRoles.Auto, hardware with { NpuLuid = 0x99 }, primary, [arc], true, false) is { Device: AiDeviceKind.Npu },
            "an explicit card and audio on the NPU are never re-routed");
        var host = Code(Source("Compositor", "AiBridge", "AiWorkerHost.cs"));
        expect(Has(host, @"SystemCommit\.TryRead\(out var commitLeft, out _, out var availablePhysical\)[\s\S]*cap < AiWorkerPolicy\.MinimumCap") && Has(host, @"FrameCache\.LocalMemory\("),
            "the worker's cap fits free memory now (AvailPhys, commit left) and routing reads live QueryVideoMemoryInfo headroom");

        // F13: every process's use of each card (system-wide counters by LUID), the player worker's live render / decode / encode.
        expect(GpuMemoryCounters.Luid("luid_0x00000001_0x0000D1E6_phys_0") == 0x1_0000_D1E6L && GpuMemoryCounters.Luid("luid_0x00000000_0x00012345_phys_1") == 0x12345
               && GpuMemoryCounters.Luid("Total") is null && GpuMemoryCounters.Luid("luid_zz_0x1") is null,
            "F13: the system-wide GPU memory counters' instances are keyed by the adapter's LUID");
        var load = Between(host, "private static AiAdapterLoad LoadOf(", "private unsafe string? Unfit(");
        var telemetry = Code(Source("Services", "GpuPreviewEngine.Telemetry.cs"));
        expect(Has(load, @"GpuMemoryCounters\.TryRead\(out var every\)") && Has(load, @"else if \(member\.Tier != GpuTier\.Primary\)\s*budget = 0;")
               && Has(load, @"Busy: player && live\.PlayerRendering\)") && Has(telemetry, @"MultiGpuControl\.EncoderLuid") && Has(telemetry, @"control\.BusyDecodeThreads")
               && !host.Contains("OwnerOf(GpuWorkload.EncodedPreview)", StringComparison.Ordinal),
            "F13: routing weighs every process's memory on a card and the player worker's live render, decode and encoder LUID (never assumed)");

        // A1-4: the player's load comes from the managed snapshot its pump publishes, never from its control block's mapping.
        expect(Has(load, @"return GpuPreviewEngine\.Telemetry is \{ \} player") && !host.Contains("Client.Memory", StringComparison.Ordinal)
               && Has(telemetry, @"\|\| _disposed \|\| !ReferenceEquals\(Current, this\)\)\s*return;")
               && Has(Code(Source("Services", "GpuPreviewEngine.cs")), @"ForgetTelemetry\(\);\s*_stop\.Set\(\);\s*var pumpEnded = ThreadStop\.Join\(_pump, 2000, ""Player pump""\);\s*ForgetTelemetry\(\);"),
            "A1-4: AI routing reads a managed snapshot of the player's load that its engine's pump publishes and its teardown withdraws");

        // F12 / A1-2 / A1-3 / A1-5: each job is resolved and its slot reserved under one lock; a move never drops a job of either requester;
        // a routed worker that may no longer stay is moved before any shortcut.
        expect(Has(host, @"else if \(running\.Process\.HasExited \|\| Unfit\(running, admitting\) is not \{ \} why\)\s*\{\s*return !running\.Process\.HasExited;")
               && Has(host, @"if \(admitting\.RingFrame > 0 && !_placement\.ZeroCopy\)"),
            "F12: a running worker takes a job only where it can run it (a RIFE ring job on the Compositor GPU)");
        expect(Has(host, @"lock \(_gate\)\s*\{\s*return EnsureStarted\(request, out var unplaced\) \? Post\(request\) :") && Has(host, @"await Task\.Run\(\(\) => Admit\(request\)"),
            "A1-2: a job's admission and its slot reservation happen under one hold of the gate (no other request replaces the session between)");
        expect(Has(host, @"Interlocked\.Exchange\(ref running\.Header->AdmissionClosed, 1\);\s*if \(running\.Busy\)") && Has(host, @"SlotsOf\(AiRequester\.Compositor\)[\s\S]{0,260}AiJobStatus\.Pending or \(int\)AiJobStatus\.Running"),
            "A1-3: a move closes admission for both requesters and stops the worker only with both slot ranges empty");
        var unfit = Between(host, "private unsafe string? Unfit(", "private static long ModelBytes(");
        expect(SourceProbe.InOrder(unfit, "RoutedAwayIneligible()", "admitting.RingFrame > 0", "LoadedModels", "AiRouting.Fits(")
               && Has(host, @"is not \{ Offloaded: true \}\)\s*return ""Multi-GPU AI is off"";") && Has(host, @"GpuPool\.IntegratedEligible\(AppSettings\.Current\.MultiGpuIntegratedOverflow"),
            "A1-5: a worker routed off the Compositor GPU is moved home once Multi-GPU AI is off, its card faulted or an iGPU is no longer eligible");

        // F19: the readout's AI line is where the worker runs (or why it declined), not the policy's preference.
        var pool = GpuPool.Rank([new GpuAdapter(0, "Card A") { VendorId = 0x1002, DedicatedVideoMemoryMb = 24560, Luid = 0x20 },
            new GpuAdapter(1, "Card B") { VendorId = 0x8086, DedicatedVideoMemoryMb = 4096, Luid = 0x30 }], 0, 0x20);
        var on = MultiGpuChoice.Defaults with { Master = true };
        var preferred = MultiGpuDiagnostics.Lines(on, pool, 32 * Gb, 0)[2];
        var live = MultiGpuDiagnostics.Lines(on, pool, 32 * Gb, 0, new GpuWorkloadOwner(GpuWorkload.Ai, 0, 0x20, GpuTier.Primary, false, MultiGpuFallback.None, "Worker running"))[2];
        var declined = MultiGpuDiagnostics.Lines(on, pool, 32 * Gb, 0, new GpuWorkloadOwner(GpuWorkload.Ai, 0, 0x20, GpuTier.Primary, false, MultiGpuFallback.NoRoom, MultiGpuDiagnostics.Reason(MultiGpuFallback.NoRoom)))[2];
        expect(preferred == "AI Worker: 1: Card B (Second GPU)" && live == "AI Worker: Compositor GPU (Worker running)" && declined == "AI Worker: Compositor GPU (No GPU has room)",
            "F19: the AI Worker line names the running worker's card, or the job it declined, over the policy's preference");
    }

    // ----- Cross-adapter handoff and isolation -----

    /// <summary>
    /// F20: set to 1 on the designated harness run (local\harness\HandPeg\harness-60b2.json): a frame must cross there, so even hardware that
    /// reports cross-adapter sharing unsupported fails the case.
    /// </summary>
    internal const string RequireCrossAdapterVariable = "HANDPEG_GOLDEN_REQUIRE_CROSS_ADAPTER";

    // DXGI_ERROR_UNSUPPORTED and E_NOTIMPL: the only answers that mean the hardware cannot share (anything else is an API failure).
    private static bool Unsupported(int hresult) => hresult is unchecked((int)0x887A0004) or unchecked((int)0x80004001);

    // F20: the golden text is the same on every machine (no adapter names in it); each check's failure is a problem. Only hardware that
    // genuinely cannot share (no second Direct3D 12 device, or an Unsupported answer) skips, said on the console, and never on the designated
    // harness run; any other heap, fence, open or copy failure fails the case (a regression on every adapter never reads as a skip).
    private static unsafe void CrossAdapter(System.Text.StringBuilder text, List<string> problems)
    {
        text.Append("checks: planar NV12 never crosses as a row-major texture: the shared-buffer ring is the path (user decision, brief Section 1)\n")
            .Append("checks: a frame-sized slot buffer and its fence made on one device open by name on another (a GPU and WARP)\n")
            .Append("checks: the consumer CPU-sees the producer's copy on the shared fence, never a value not signalled, and every page arrives intact\n");
        var required = Environment.GetEnvironmentVariable(RequireCrossAdapterVariable) == "1";
        void Expect(bool holds, string what)
        {
            if (!holds)
                problems.Add(what);
        }

        void Skip(string why)
        {
            if (required)
                problems.Add("the designated harness run needs a frame to cross adapters, but " + why);
            else
                Console.WriteLine("  note  multigpu-60b2-cross-adapter: no frame crossed, " + why);
        }

        Expect(CrossAdapterContract.Choose(true, planarRowMajorMade: false) == CrossAdapterMode.SharedBuffer && (CrossAdapterContract.HeapFlags & 0x20) != 0,
            "planar NV12 must never cross as a row-major texture");
        Dx12Device? producer = null, consumer = null;
        try
        {
            try
            {
                producer = Dx12Device.Create(new Dx12DeviceOptions { PipelineCacheFolder = "" });
                consumer = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = !producer.IsWarp, PipelineCacheFolder = "" });
            }
            catch (GpuException ex)
            {
                Skip("this machine has no second Direct3D 12 device (" + ex.Message + ")");
                return;
            }

            Console.WriteLine($"  note  multigpu-60b2-cross-adapter: producer {producer.AdapterName} (row-major textures {producer.CrossAdapterRowMajorTextures}), consumer {consumer.AdapterName}");
            var footprint = CrossAdapterContract.Nv12(1282, 722);
            var bytes = (ulong)footprint.TotalBytes;
            var tag = "HandPegGoldenXa" + Environment.ProcessId + "_" + Environment.TickCount64;
            nint heap = 0, heapHandle = 0, buffer = 0, fenceHandle = 0;
            Dx12Fence fence;
            try
            {
                (heap, heapHandle) = producer.CreateCrossAdapterHeap(bytes, tag + ".h");
                buffer = producer.PlaceCrossAdapterBuffer(heap, 0, bytes, "golden cross-adapter");
                (fence, fenceHandle) = producer.CreateCrossAdapterFence(tag + ".f");
            }
            catch (Exception ex) when (ex is GpuException or System.Runtime.InteropServices.COMException)
            {
                Com.Release(ref buffer);
                Com.Release(ref heap);
                if (heapHandle != 0)
                    HandPegApp.Native.Kernel32.CloseHandle(heapHandle);
                var code = ex is GpuException gpu ? gpu.Code : ex.HResult;
                if (Unsupported(code))
                    Skip(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"its GPU makes no cross-adapter heap or fence (0x{code:X8}: unsupported)"));
                else
                    problems.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"making the cross-adapter heap, buffer or fence failed (0x{code:X8}): {ex.Message}"));
                return;
            }

            nint upload = 0, readback = 0, opened = 0, openedBuffer = 0;
            Dx12Fence? openedFence = null;
            Dx12CommandList? produce = null, consume = null;
            try
            {
                Com.Check(producer.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeUpload), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateGenericRead, null, out upload), "golden upload");
                Com.Check(new D3D12ResourceRef(upload).Map(writeOnly: true, out var written), "golden map");
                for (ulong i = 0; i < bytes; i += 4096)
                    ((byte*)written)[i] = (byte)(i / 4096 * 7 + 3);
                new D3D12ResourceRef(upload).Unmap();

                produce = Dx12CommandList.Create(producer, producer.Copy, "golden cross-adapter out");
                produce.Begin();
                produce.CopyBuffer(buffer, 0, upload, 0, bytes);
                _ = produce.Submit();
                AiTensorBridge.Signal(producer.Copy, fence, 1);

                // Made by name a moment ago on this machine: an open that fails is a failure of the sharing path, not of the hardware.
                opened = consumer.OpenCrossAdapterHeap(tag + ".h");
                openedFence = consumer.OpenCrossAdapterFence(tag + ".f");
                if (opened == 0 || openedFence is null)
                {
                    problems.Add("the other device could not open the cross-adapter heap or fence it was named");
                    return;
                }

                openedBuffer = consumer.PlaceCrossAdapterBuffer(opened, 0, bytes, "golden cross-adapter in");
                Expect(openedFence.Wait(1, 5000), "the consumer must see the producer's copy done on the shared fence (a CPU wait, bounded)");
                Expect(openedFence.Fence.CompletedValue < 2, "a value the producer never signalled must not be reached (such a slot is never adopted)");

                Com.Check(consumer.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateCopyDest, null, out readback), "golden readback");
                consume = Dx12CommandList.Create(consumer, consumer.Copy, "golden cross-adapter in");
                consume.Begin();
                consume.CopyBuffer(readback, 0, openedBuffer, 0, bytes);
                Expect(consumer.Copy.Fence.Wait(consume.Submit(), 5000), "the consumer's own copy queue must copy out of the shared buffer");
                Com.Check(new D3D12ResourceRef(readback).Map(writeOnly: false, out var read), "golden map back");
                var same = true;
                for (ulong i = 0; i < bytes; i += 4096)
                    same &= ((byte*)read)[i] == (byte)(i / 4096 * 7 + 3);
                new D3D12ResourceRef(readback).Unmap();
                Expect(same, $"every page of a {footprint.Width}x{footprint.Height} NV12 slot ({bytes >> 10} KB) must arrive intact on the other device");
            }
            catch (Exception ex) when (ex is GpuException or System.Runtime.InteropServices.COMException)
            {
                problems.Add("the producer-to-consumer transfer failed: " + ex.Message);
            }
            finally
            {
                _ = producer.WaitIdle(5000);
                _ = consumer.WaitIdle(5000);
                produce?.Dispose();
                consume?.Dispose();
                openedFence?.Dispose();
                Com.Release(ref openedBuffer);
                Com.Release(ref opened);
                Com.Release(ref readback);
                Com.Release(ref upload);
                Com.Release(ref buffer);
                Com.Release(ref heap);
                HandPegApp.Native.Kernel32.CloseHandle(heapHandle);
                HandPegApp.Native.Kernel32.CloseHandle(fenceHandle);
                fence.Dispose();
            }
        }
        finally
        {
            consumer?.Dispose();
            producer?.Dispose();
        }
    }

    private static void Isolation(Action<bool, string> expect)
    {
        var worker = Code(Source("Compositor", "CompositorWorker.CrossAdapter.cs"));
        var consumer = Between(worker, "// ----- The primary worker (consumer) -----", "\n}\n");
        consumer = consumer.Length > 0 ? consumer : worker[Math.Max(0, worker.IndexOf("DrainCrossAdapter(CompositorSharedMemory", StringComparison.Ordinal))..];
        expect(!consumer.Contains("GpuWait(", StringComparison.Ordinal) && !consumer.Contains("TimedOut(", StringComparison.Ordinal) && !consumer.Contains("_laneFault", StringComparison.Ordinal),
            "the primary never GPU-waits a cross-adapter fence, never calls Dx12Queue.TimedOut and never sets a lane fault for a secondary");
        expect(Has(consumer, @"fence\.Fence\.CompletedValue") && Has(consumer, @"if \(frame\.FenceValue > completed\)"), "a slot is adopted only once the CPU sees its copy done");
        expect(Has(consumer, @"MultiGpuFaults\.Latch\(luid, fault\)") && Has(consumer, @"\|\| _latchedOff\[lane\]\.Length > 0\)\s*continue;")
               && Has(consumer, @"CrossAdapterStallMs") && Has(consumer, @"the secondary GPU was removed") && !consumer.Contains("_inbox = null", StringComparison.Ordinal),
            "a removed, failed or stalled secondary latches its lane off for the session and its shared objects are quarantined in the kept inbox");
        expect(!Has(consumer, @"FallbackWord\)\) == \(int\)MultiGpuFallback\.Faulted\)\s*return;") && Has(consumer, @"Faulted\(lane, luid, laneFault\);\s*continue;"),
            "F10: one lane's fault never stops the others: healthy lanes keep draining and being acknowledged");
        var producer = Between(worker, "private static int CrossAdapterWork(", "private sealed class CrossAdapterOutbox");
        expect(Has(producer, @"var stuck = decoders\.LaneStuckFor\(8\);[\s\S]*if \(!stuck\)\s*Interlocked\.Increment\(ref control\.Heartbeat\);[\s\S]*if \(!stuck\)\s*outbox\.Beat\(\);"),
            "F11: a decode lane stuck in one call stops the lane heartbeat the primary watches, not only the control one");
        var loopback = Code(Source("Compositor", "ExportLoopbackPreview.cs"));
        expect(Has(loopback, @"var pin = !software && vendor != 0 \? Volatile\.Read\(ref MultiGpuControl\.Long\(ref control, MultiGpuControl\.EncoderPinLuid\)\) : 0;")
               && Has(loopback, @"out _hresult, pin\);") && Has(loopback, @"MultiGpuControl\.EncoderLuid\), _encoder\?\.Luid \?\? 0\);") && !loopback.Contains("OfVendor(", StringComparison.Ordinal),
            "F16: the Encoded Preview offload has a consumer: the loopback encoder is pinned to the encoder's card and publishes the LUID it encodes on");
        var engineLoopback = Code(Source("Services", "GpuPreviewEngine.Loopback.cs"));
        expect(Has(engineLoopback, @"WriteSoftwareArguments\(settings\.SoftwareArguments\);\s*WriteEncoderPin\(settings\);")
               && Has(engineLoopback, @"GpuAdapters\.OwnerOf\(GpuWorkload\.EncodedPreview, vendor\) is \{ Offloaded: true \} owner && !MultiGpuFaults\.IsFaulted\(owner\.Luid\)"),
            "A1-6: the editor resolves the active export encoder's card with each preview configuration and publishes it; the worker uses that LUID as given");
        var spine = Code(Source("Compositor", "CompositorWorker.cs"));
        var client = Code(Source("Services", "CompositorClient.cs"));
        expect(Has(spine, @"ApplyDecodeLanes\(ref control, gpu\);[\s\S]*decoders = new DecoderPool\(gpu, shared\);") && Has(producer, @"ApplyDecodeLanes\(ref control, gpu\);\s*decoders = new DecoderPool\(gpu, shared\);")
               && Has(spine, @"PublishDecodeLanes\(ref control, gpu\);") && Has(client, @"CompositorMultiGpu\.Apply\(ref _shared\.Control, multiGpuOffloads\);"),
            "F17: the editor writes the Decode Lanes Override before a worker starts, and the worker hands it to queue selection before any decoder");
        // Pass 6.0.3: the copy-outs are pipelined (MultiGpu603Tests): a submitted copy keeps its frame pinned in flight until its fence passed.
        var offer = Between(worker, "private bool Send(", "public void Retire(");
        expect(Has(offer, @"_inFlight\.Enqueue\(\(frame, copied, Stopwatch\.GetTimestamp\(\)\)\);\s*if \(signal < 0\)\s*\{\s*CopyInFlight = true;\s*Com\.Check\(signal,")
               && Has(worker, @"CrossAdapterCopyStallMs\)\s*\{\s*CopyInFlight = true;") && Has(worker, @"outbox\.Settle\(decoders, 2000\);\s*var copyStuck = outbox is \{ CopyInFlight: true \}"),
            "F9: a copy-out not seen done keeps its pin and everything it touches on every exit path, a failed shared signal included");
        expect(Has(consumer, @"decoders\.Cache\.CrossAdapterCopied\(pending\.Copied\)[\s\S]*CrossAdapterSlots\.Acknowledge\("),
            "a slot goes back to its producer only once the primary's copy out of it landed");
        expect(Has(consumer, @"Volatile\.Read\(ref shared\.Source\(id\)\.PathHash\)"), "the adopted frame's file is the primary's own for that source id (F4)");
    }

    // ----- Scrub Turbo in the lanes and the renderer -----

    private static void IdrScrub(Action<bool, string> expect)
    {
        var f = System.Diagnostics.Stopwatch.Frequency;
        var state = new ScrubTurboState();
        _ = state.Observe(5.0, 10 * f, true, false, 2, 3);
        expect(state.Observe(6.0, 10 * f + f / 60, true, false, 2, 3) == ScrubTurboMode.KeyframeOnly && state.DwellMs == ScrubTurbo.DwellMinMs,
            "a fast whip over two videos goes key-frame-only; cheap decodes snap after the shortest rest (35 ms)");
        expect(state.SnapDue(10 * f + f / 60 + f * 36 / 1000) && state.Mode == ScrubTurboMode.Exact, "the rest snaps back to exact frames");

        var lanes = Code(Source("Compositor", "DecoderPool.Lanes.cs"));
        expect(Has(lanes, @"if \(KeyframeOnly && !_exactOnly && demand\.Kind == DemandKind\.Visible && decoder\.KeyAtOrBefore\(target\)[\s\S]{0,160}_cache\.Has\(source\.Serial, landingKey\)\)"),
            "a visible target whose landing key frame is cached needs no read while key-frame-only");
        expect(Has(lanes, @"if \(until <= target - 1e-6 && KeyframeOnly\)\s*\{\s*Interlocked\.Increment\(ref _keyframeScrubs\);\s*break;\s*\}\s*if \(until <= target - 1e-6\)\s*DwellOnLanding"),
            "a landing key frame releases the lane at once while key-frame-only (no GOP chase, no DwellOnLanding)");
        expect(Has(lanes, @"Volatile\.Write\(ref _keyframeOnly, plan\.KeyframeOnly && !_exactOnly \? 1 : 0\);"), "exact-frame scenes (exports, filmstrips) never scrub on key frames");
        var renderer = Code(Source("Compositor", "SceneRenderer.cs"));
        expect(Has(renderer, @"_decoders\.BeginFrame\([\s\S]{0,400}_decoders\.SetTurbo\(CompositorWorker\.Turbo\);"), "each draw hands the lanes the scene's plan after BeginFrame");
        expect(Has(Code(Source("Compositor", "CompositorWorker.Progressive.cs")), @"if \(held && decoders\.EveryLayerDrawable\)\s*held = false;"),
            "a scrubbed dual-video picture is presented once every layer has something to draw (no barrier freeze, no empty layer)");
    }

    private static void Occlusion(Action<bool, string> expect)
    {
        static GpuLayerDescriptor Video(int source, float x, float y, float w, float h) => new()
        {
            SourceId = source, SourceKind = (int)GpuSourceKind.Media, Flags = GpuLayerDescriptor.FlagVisible, X = x, Y = y, Width = w, Height = h, Opacity = 1,
            MaskResourceId = -1, LutResourceId = -1, CurveResourceId = -1, StillResourceId = -1, CropRight = 1, CropBottom = 1, AnchorX = 0.5f, AnchorY = 0.5f,
        };

        var stack = new[] { Video(1, 0, 0, 1920, 1080), Video(2, 1400, 60, 480, 270), Video(3, 0, 0, 1920, 1080), Video(4, 100, 100, 400, 225) };
        expect(OcclusionCulling.HiddenBelow(stack, 1920, 1080, flatView: true) == 2, "a full-frame opaque video hides the background and the PiP under it, not the PiP above it");
        var tilted = new[] { Video(1, 0, 0, 1920, 1080), Video(2, 0, 0, 1920, 1080) with { TiltX = 20 } };
        expect(OcclusionCulling.HiddenBelow(tilted, 1920, 1080, flatView: true) == 0 && !OcclusionCulling.Covers(tilted[1] with { TiltX = 0, TiltY = -15 }, 1920, 1080)
               && !OcclusionCulling.Covers(tilted[1] with { TiltX = float.NaN }, 1920, 1080) && OcclusionCulling.Covers(tilted[1] with { TiltX = 0 }, 1920, 1080),
            "F14: a tilted full-frame layer (drawn in perspective in the flat view) never hides the track beneath it");
        var renderer = Code(Source("Compositor", "SceneRenderer.cs"));
        expect(Has(renderer, @"below > 0 && below < layers\.Length && header\.ViewMode == 0 && Draws\(layers\[below\]\) \? below : 0;"),
            "layers are culled only in the flat view and only once the covering layer has a picture of its own");
        expect(Has(renderer, @"if \(i < hiddenBelow && turbo\.Hidden\(i\) && layer\.ClipKey != header\.LoupeClipKey\)\s*continue;"), "the magnifier's clip is never culled");
        expect(Has(renderer, @"GpuSourceKind\.Media => _decoders\.Resolve\(top\.SourceId, top\.MediaSeconds, top\.SourcePathHash, top\.ClipKey\) is \{ HasPicture: true \}"),
            "an undecided or failed covering video never hides what is under it");
        var lanes = Code(Source("Compositor", "DecoderPool.Lanes.cs"));
        expect(Has(lanes, @"if \(demand\.Kind != DemandKind\.Visible && Occluded\(demand\.Source\)\)\s*continue;") && Has(lanes, @"!ShownAbove\(layers, hiddenBelow, layers\[i\]\.SourceId\)"),
            "a hidden source reads nothing speculative, unless a drawn layer above shows the same file");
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

    private static string Worker(string name)
    {
        var path = Path.Combine(SourceProbe.Root, "tools", "AiWorker", name);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    // The text without whole-line and trailing // comments, line endings as LF (source scans must find code, not a mention).
    private static string Code(string text) =>
        Regex.Replace(Regex.Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), @"^\s*//.*$", "", RegexOptions.Multiline), @"\s//[^""\n]*$", "", RegexOptions.Multiline);
}
