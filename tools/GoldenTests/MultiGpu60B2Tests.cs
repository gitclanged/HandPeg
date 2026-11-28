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
        expect(Has(rife, @"done = queue\.IsDone\(_retired\[i\]\.Fence\);") && Has(rife, @"_retired\.RemoveAt\(i\);\s*release\(\);"), "SweepRetired releases each entry once its fence passed");
        var dispose = Between(rife, "public void Dispose()", "\n}");
        expect(Has(dispose, @"_ring\?\.Dispose\(\);[\s\S]*_ = busy\.WaitIdle\(2000\);\s*SweepRetired\(\);"), "Dispose sweeps what was retired once the queue went idle");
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
    }

    // ----- Cross-adapter handoff and isolation -----

    private static unsafe void CrossAdapter(Action<bool, string> expect, System.Text.StringBuilder notes)
    {
        expect(CrossAdapterContract.Choose(true, planarRowMajorMade: false) == CrossAdapterMode.SharedBuffer && (CrossAdapterContract.HeapFlags & 0x20) != 0,
            "planar NV12 never crosses as a row-major texture: the shared-buffer ring is the path (user decision, brief Section 1)");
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
                notes.AppendLine("  skipped: no second Direct3D 12 device here (" + ex.Message + ")");
                return;
            }

            notes.AppendLine($"  producer {producer.AdapterName} (row-major textures {producer.CrossAdapterRowMajorTextures}), consumer {consumer.AdapterName}");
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
                notes.AppendLine("  skipped: " + producer.AdapterName + " makes no cross-adapter heap or fence (" + ex.Message + ")");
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

                opened = consumer.OpenCrossAdapterHeap(tag + ".h");
                openedFence = consumer.OpenCrossAdapterFence(tag + ".f");
                if (opened == 0 || openedFence is null)
                {
                    notes.AppendLine("  skipped: this adapter pair shares no cross-adapter heap or fence (the lane stays on the primary)");
                    return;
                }

                openedBuffer = consumer.PlaceCrossAdapterBuffer(opened, 0, bytes, "golden cross-adapter in");
                expect(openedFence.Wait(1, 5000), "the consumer sees the producer's copy done on the shared fence (a CPU wait, bounded)");
                expect(openedFence.Fence.CompletedValue < 2, "a value the producer never signalled is not reached: such a slot is never adopted (CPU check, no GPU wait)");

                Com.Check(consumer.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateCopyDest, null, out readback), "golden readback");
                consume = Dx12CommandList.Create(consumer, consumer.Copy, "golden cross-adapter in");
                consume.Begin();
                consume.CopyBuffer(readback, 0, openedBuffer, 0, bytes);
                expect(consumer.Copy.Fence.Wait(consume.Submit(), 5000), "the consumer's own copy queue copies out of the shared buffer");
                Com.Check(new D3D12ResourceRef(readback).Map(writeOnly: false, out var read), "golden map back");
                var same = true;
                for (ulong i = 0; i < bytes; i += 4096)
                    same &= ((byte*)read)[i] == (byte)(i / 4096 * 7 + 3);
                new D3D12ResourceRef(readback).Unmap();
                expect(same, $"every page of a {footprint.Width}x{footprint.Height} NV12 slot ({bytes >> 10} KB) arrives intact on the other device");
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
        expect(Has(consumer, @"MultiGpuFaults\.Latch\(inbox\.SecondaryLuid, fault\)") && Has(consumer, @"_quarantined\.Add\(inbox\);")
               && Has(consumer, @"CrossAdapterStallMs") && Has(consumer, @"the secondary GPU was removed"),
            "a removed, failed or stalled secondary latches its lane off for the session and its shared objects are quarantined");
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
