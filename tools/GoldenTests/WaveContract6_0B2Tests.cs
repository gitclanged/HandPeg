using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0B2 Wave 0 executable contract (opt-in Multi-GPU / Triple-GPU offload, tiered AI routing, Dual-Video Scrub Turbo). Runtime lines
/// check the frozen spine (AppSettings.MultiGpu, GpuPool, MultiGpuPolicy / MultiGpuFaults / MultiGpuDiagnostics, CrossAdapterContract /
/// CrossAdapterSlots, MultiGpuControl, AiRouting, ScrubTurbo / ScrubTurboState / TurboPlan, OcclusionCulling, DecodeDownscale,
/// DecodeSubmissionRing, ProgressivePresentation, the compositor worker's calls); lines marked "Wave 1" read code Wave 0 does not own and
/// stay red until it lands.
/// </summary>
public static class WaveContract6_0B2Tests
{
    private const long Mb = 1L << 20, Gb = 1L << 30;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("wave-contract-6-0b2-settings", "# 2: Multi-GPU settings (master, per-workload overrides, iGPU overflow, secondary, decode lanes): all Off.", Settings);
        yield return GoldenKit.Case("wave-contract-6-0b2-gpu-pool", "# 2: the N-GPU pool: Tier 1 Primary, Tier 2 secondary discrete, Tier 3 opt-in integrated; never index 0 by assumption.", Pool);
        yield return GoldenKit.Case("wave-contract-6-0b2-workload-owners", "# 2: who owns each workload, every fallback reason, the sticky fault latch and the diagnostics readout.", Owners);
        yield return GoldenKit.Case("wave-contract-6-0b2-decode-lanes", "# 2: the Decode Lanes Override (Auto/1/2/3) under the sticky step-down and AMD VCN's single queue.", DecodeLanes);
        yield return GoldenKit.Case("wave-contract-6-0b2-cross-adapter", "# 2a: SHARED_CROSS_ADAPTER flags, the buffer fallback, the NV12 footprint and F37-safe handoff slots.", CrossAdapter);
        yield return GoldenKit.Case("wave-contract-6-0b2-control-words", "# 2/3: the 6.0B2 control words: in their space, disjoint from every other word, worker words reset.", ControlWords);
        yield return GoldenKit.Case("wave-contract-6-0b2-ai-routing", "# 2c: AI by VRAM fit, activity and speed: 4 GB secondary headroom, iGPU spill, Primary when much faster.", AiRoutes);
        yield return GoldenKit.Case("wave-contract-6-0b2-scrub-turbo", "# 3: velocity-gated key-frame-only scrubbing over multi-video stacks and the adaptive 35-50 ms snap.", Scrub);
        yield return GoldenKit.Case("wave-contract-6-0b2-occlusion-downscale", "# 3: opaque full-frame occlusion, PiP decode downscale, the submission ring depth, progressive presentation.", Occlusion);
        yield return GoldenKit.Case("wave-contract-6-0b2-worker-spine", "# 2/3: the compositor worker plans, publishes and resets the turbo and calls the cross-adapter seams.", WorkerSpine);
        yield return GoldenKit.Case("wave-contract-6-0b2-multigpu-wiring", "# Wave 1 (2): pool in GpuAdapters, cross-adapter heaps and fences, FrameCache adoption, AI routing, Settings.", MultiGpuWiring);
        yield return GoldenKit.Case("wave-contract-6-0b2-turbo-wiring", "# Wave 1 (3): DecoderPool key frames and occlusion, the decode ring and downscale, progressive presentation.", TurboWiring);
    }

    // ----- 2: settings -----

    private static void Settings(Action<bool, string> expect)
    {
        var fresh = new AppSettings();
        expect(!fresh.MultiGpuEnabled && fresh.MultiGpuTrackDecode == AppSettings.MultiGpuFollow && fresh.MultiGpuStrips == AppSettings.MultiGpuFollow
               && fresh.MultiGpuAi == AppSettings.MultiGpuFollow && fresh.MultiGpuEncodedPreview == AppSettings.MultiGpuFollow && !fresh.MultiGpuIntegratedOverflow
               && fresh.MultiGpuSecondaryAdapter == HardwareRoles.Auto && fresh.MultiGpuDecodeLanes == 0,
            "defaults: master off, every override auto, no iGPU overflow, secondary Auto, decode lanes Auto");
        expect(MultiGpuChoice.From(fresh) == MultiGpuChoice.Defaults && MultiGpuDiagnostics.Workloads.All(w => !MultiGpuPolicy.WorkloadOn(w, MultiGpuChoice.Defaults)),
            "fresh settings are the default choice, which keeps every workload on the Compositor GPU (single-GPU fault domain)");
        expect(AppSettings.MultiGpuOverrides.SequenceEqual(["auto", "on", "off"]) && MultiGpuPolicy.DecodeLaneChoices.SequenceEqual([0, 1, 2, 3]),
            "override choices auto / on / off; Decode Lanes Override Auto / 1 / 2 / 3");

        var changed = new AppSettings
        {
            MultiGpuEnabled = true, MultiGpuTrackDecode = AppSettings.MultiGpuOn, MultiGpuStrips = AppSettings.MultiGpuOff, MultiGpuAi = AppSettings.MultiGpuOn,
            MultiGpuEncodedPreview = AppSettings.MultiGpuOff, MultiGpuIntegratedOverflow = true, MultiGpuSecondaryAdapter = 2, MultiGpuDecodeLanes = 3,
        };
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(changed, AppSettingsJsonContext.Default.AppSettings), AppSettingsJsonContext.Default.AppSettings);
        expect(back is not null && MultiGpuChoice.From(back) == MultiGpuChoice.From(changed), "every Multi-GPU setting survives a save and load (appsettings.json)");

        var window = Concat(Path.Combine("src", "Dialogs"), "SettingsWindow*");
        expect(Has(window, "MultiGpuEnabled") && Has(window, "MultiGpuTrackDecode") && Has(window, "MultiGpuAi") && Has(window, "MultiGpuIntegratedOverflow"),
            "Wave 1: Settings > Export & Hardware shows the master toggle, the per-workload overrides and the iGPU overflow (Settings Parity Ledger)");
        expect(Has(window, "MultiGpuDecodeLanes") && Has(window, "MultiGpuDiagnostics"), "Wave 1: Settings shows the Decode Lanes Override and the live ownership readout");
    }

    // ----- 2: the pool -----

    private static GpuAdapter Card(int index, string name, uint vendor, uint device, long mb, long luid) =>
        new(index, name) { VendorId = vendor, DeviceId = device, DedicatedVideoMemoryMb = mb, Luid = luid };

    private static readonly GpuAdapter Uhd = Card(0, "Intel(R) UHD Graphics 770", 0x8086, 0x4680, 128, 0x10);
    private static readonly GpuAdapter Xtx = Card(1, "AMD Radeon RX 7900 XTX", 0x1002, 0x744C, 24560, 0x20);
    private static readonly GpuAdapter A310 = Card(2, "Intel(R) Arc(TM) A310", 0x8086, 0x56A6, 4096, 0x30);

    private static GpuPoolRanking Triple => GpuPool.Rank(new[] { Uhd, Xtx, A310 }, -1, 0);

    private static void Pool(Action<bool, string> expect)
    {
        var triple = Triple;
        expect(triple.Members.Count == 3 && triple.Primary?.Adapter.Index == 1 && triple.Secondary?.Adapter.Index == 2 && triple.Integrated?.Adapter.Index == 0,
            "compositor unknown: the biggest discrete card is the Primary (not DXGI index 0), the 4 GB A310 Tier 2, the UHD iGPU Tier 3");
        expect(triple.Members[0].Tier == GpuTier.Primary && triple.Members[1].Tier == GpuTier.SecondaryMedia && triple.Members[2].Tier == GpuTier.Integrated,
            "members are ordered Primary, Tier 2, Tier 3");
        expect(GpuPool.Rank(new[] { Uhd, Xtx, A310 }, -1, 0x30) is { Primary.Adapter.Index: 2, Secondary.Adapter.Index: 1 }
               && GpuPool.Rank(new[] { Uhd, Xtx, A310 }, 2, 0) is { Primary.Adapter.Index: 2 },
            "the compositor's adapter (by LUID, else by index) is the Primary whatever its size");

        var warp = Card(3, "Microsoft Basic Render Driver", 0x1414, 0x8C, 0, 0x40);
        expect(GpuPool.Rank(new[] { warp, Xtx }, -1, 0) is { IsSingleGpu: true, Primary.Adapter.Index: 1 } && GpuPool.Rank(new[] { Xtx }, -1, 0).IsSingleGpu
               && GpuPool.Rank(Array.Empty<GpuAdapter>(), -1, 0) is { IsSingleGpu: true, Primary: null },
            "WARP is never pooled; one card is a single-GPU pool; no card an empty one");
        expect(GpuPool.Rank(new[] { Uhd }, -1, 0) is { Primary.Adapter.Index: 0, IsSingleGpu: true }, "an iGPU-only laptop: the iGPU is the Primary");

        var apu = Card(4, "AMD Radeon 780M", 0x1002, 0x15BF, 2048, 0x50);
        var withApu = GpuPool.Rank([GpuPoolCandidate.Of(Xtx), GpuPoolCandidate.Of(apu, integrated: true)], -1, 0);
        expect(withApu.Integrated?.Adapter.Index == 4 && withApu.Secondary is null, "DXCore's IsIntegrated wins over a large carve-out (a 2 GB APU is Tier 3)");
        expect(GpuPool.IntegratedEligible(true, 16 * Gb) && !GpuPool.IntegratedEligible(true, 16 * Gb - 1) && !GpuPool.IntegratedEligible(false, 64 * Gb),
            "Tier 3 takes work only when opted in with at least 16 GB of system memory free");
    }

    // ----- 2: owners, fallbacks, faults, readout -----

    private static void Owners(Action<bool, string> expect)
    {
        MultiGpuFaults.ResetForTests();
        var triple = Triple;
        var off = MultiGpuChoice.Defaults;
        expect(MultiGpuDiagnostics.Workloads.All(w => MultiGpuPolicy.Resolve(w, off, triple, 32 * Gb, 0x8086) is { Offloaded: false, AdapterIndex: 1, Tier: GpuTier.Primary, Fallback: MultiGpuFallback.Off }),
            "defaults: every workload on the Compositor GPU, saying Multi-GPU off");

        var on = off with { Master = true };
        expect(MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on, triple, 32 * Gb) is { Offloaded: true, AdapterIndex: 2, Tier: GpuTier.SecondaryMedia, Fallback: MultiGpuFallback.None }
               && MultiGpuPolicy.Resolve(GpuWorkload.Strips, on, triple, 32 * Gb) is { AdapterIndex: 2 } && MultiGpuPolicy.Resolve(GpuWorkload.Ai, on, triple, 32 * Gb) is { AdapterIndex: 2 },
            "master on: Track 2+ decode, strips and AI go to the Tier 2 card");
        expect(MultiGpuPolicy.Resolve(GpuWorkload.Strips, on with { Strips = AppSettings.MultiGpuOff }, triple, 32 * Gb) is { Offloaded: false, Fallback: MultiGpuFallback.WorkloadOff }
               && MultiGpuPolicy.Resolve(GpuWorkload.Ai, off with { Ai = AppSettings.MultiGpuOn }, triple, 32 * Gb) is { Offloaded: true, AdapterIndex: 2 },
            "overrides win either way: off keeps a workload home with the master on, on opts one in with the master off");

        var dual = GpuPool.Rank(new[] { Uhd, Xtx }, -1, 0);
        expect(MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on, dual, 32 * Gb) is { Offloaded: false, Fallback: MultiGpuFallback.IntegratedNotAllowed }
               && MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on with { IntegratedOverflow = true }, dual, 8 * Gb) is { Offloaded: false, Fallback: MultiGpuFallback.LowSystemMemory }
               && MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on with { IntegratedOverflow = true }, dual, 16 * Gb) is { Offloaded: true, AdapterIndex: 0, Tier: GpuTier.Integrated },
            "Tier 3 only when opted in and 16 GB are free, saying why otherwise");
        expect(MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on, GpuPool.Rank(new[] { Xtx }, -1, 0), 32 * Gb) is { Offloaded: false, Fallback: MultiGpuFallback.NoSecondary },
            "one GPU: home, no second GPU");
        expect(MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on with { SecondaryAdapter = 0, IntegratedOverflow = true }, triple, 32 * Gb) is { AdapterIndex: 0, Tier: GpuTier.Integrated }
               && MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on with { SecondaryAdapter = 0 }, triple, 32 * Gb) is { AdapterIndex: 2 }
               && MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on with { SecondaryAdapter = 1 }, triple, 32 * Gb) is { AdapterIndex: 2 },
            "a chosen secondary is honoured when allowed; a disallowed iGPU or the Primary itself falls to the ranked Tier 2 card");

        expect(MultiGpuFaults.Latch(0x30, "TDR in the decode worker") && !MultiGpuFaults.Latch(0x30, "again") && MultiGpuFaults.IsFaulted(0x30) && !MultiGpuFaults.IsFaulted(0),
            "the fault latch is sticky, latched once, never for LUID 0");
        expect(MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on, triple, 32 * Gb) is { Offloaded: false, Fallback: MultiGpuFallback.Faulted }
               && MultiGpuPolicy.Resolve(GpuWorkload.TrackDecode, on with { IntegratedOverflow = true }, triple, 32 * Gb) is { AdapterIndex: 0 },
            "a faulted secondary is skipped for the session: home (or the allowed iGPU)");
        MultiGpuFaults.ResetForTests();

        expect(MultiGpuPolicy.Resolve(GpuWorkload.EncodedPreview, on, triple, 32 * Gb, 0x8086) is { Offloaded: true, AdapterIndex: 2 }
               && MultiGpuPolicy.Resolve(GpuWorkload.EncodedPreview, on, triple, 32 * Gb, 0x1002) is { Offloaded: false, Fallback: MultiGpuFallback.EncoderOnPrimary }
               && MultiGpuPolicy.Resolve(GpuWorkload.EncodedPreview, on, triple, 32 * Gb, 0x10DE) is { Offloaded: false, Fallback: MultiGpuFallback.NoEncoderCard },
            "Encoded Preview: QSV fed across to the Arc, AMF stays on the Compositor GPU, no NVIDIA card for NVENC (Section 8's encoder adapter)");
        var igpuOnly = GpuPool.Rank(new[] { Uhd, Xtx }, -1, 0);
        expect(MultiGpuPolicy.Resolve(GpuWorkload.EncodedPreview, on, igpuOnly, 32 * Gb, 0x8086) is { Offloaded: false, Fallback: MultiGpuFallback.IntegratedNotAllowed }
               && MultiGpuPolicy.Resolve(GpuWorkload.EncodedPreview, on with { IntegratedOverflow = true }, igpuOnly, 8 * Gb, 0x8086) is { Offloaded: false, Fallback: MultiGpuFallback.LowSystemMemory }
               && MultiGpuPolicy.Resolve(GpuWorkload.EncodedPreview, on with { IntegratedOverflow = true }, igpuOnly, 16 * Gb, 0x8086) is { Offloaded: true, AdapterIndex: 0, Tier: GpuTier.Integrated },
            "QSV on an Intel iGPU is fed across only when Tier 3 is eligible; else home (system-memory feed), saying why");

        var lines = MultiGpuDiagnostics.Lines(on, triple, 32 * Gb, 0x8086);
        expect(lines.Count == 4 && lines[0] == "Track 2+ Decode: 2: Intel(R) Arc(TM) A310 (Second GPU)"
               && MultiGpuDiagnostics.Lines(off, triple, 32 * Gb, 0)[1] == "Strips & Scrubber: Compositor GPU (Multi-GPU off)",
            "the readout names each workload's adapter and any fallback reason");
        expect(MultiGpuDiagnostics.Workloads.All(w => MultiGpuDiagnostics.Label(w).Split(' ').Length <= 4)
               && Enum.GetValues<MultiGpuFallback>().All(f => MultiGpuDiagnostics.Reason(f).Split(' ').Length <= 12),
            "labels at most 4 words, reasons at most 12 (Concise UI Microcopy Law)");
    }

    // ----- 2: decode lanes -----

    private static void DecodeLanes(Action<bool, string> expect)
    {
        VideoDecodePolicy.ResetStepDownForTests();
        expect(MultiGpuPolicy.DecodeQueues(0, 0x8086, 0x56A0, 0x60) == 2 && MultiGpuPolicy.DecodeQueues(9, 0x10DE, 0x2B85, 0x61) == 2,
            "Auto (and an out-of-range value) is VideoDecodePolicy's table: Arc A770 2, RTX 5090 2");
        expect(MultiGpuPolicy.DecodeQueues(3, 0x8086, 0x56A6, 0x62) == 3 && MultiGpuPolicy.DecodeQueues(1, 0x10DE, 0x2B85, 0x61) == 1,
            "an override of 1-3 replaces the table");
        expect(MultiGpuPolicy.DecodeQueues(3, 0x1002, 0x744C, 0x63) == 1, "AMD VCN keeps its single serialized queue whatever the override (BugCheck 0x119)");
        _ = VideoDecodePolicy.StepDown(0x62, "golden");
        expect(MultiGpuPolicy.DecodeQueues(3, 0x8086, 0x56A6, 0x62) == 1, "a sticky fault step-down beats the override");
        VideoDecodePolicy.ResetStepDownForTests();
    }

    // ----- 2a: the cross-adapter handoff -----

    private static void CrossAdapter(Action<bool, string> expect)
    {
        expect(CrossAdapterContract.HeapFlags == 0x21 && CrossAdapterContract.ResourceFlags == 0x10 && CrossAdapterContract.FenceFlags == 0x3 && CrossAdapterContract.RowMajorLayout == 1,
            "d3d12.h: HEAP_FLAG_SHARED | SHARED_CROSS_ADAPTER, RESOURCE_FLAG_ALLOW_CROSS_ADAPTER, FENCE_FLAG_SHARED | SHARED_CROSS_ADAPTER, ROW_MAJOR");
        expect(CrossAdapterContract.Choose(true, true) == CrossAdapterMode.SharedTexture && CrossAdapterContract.Choose(true, false) == CrossAdapterMode.SharedBuffer
               && CrossAdapterContract.Choose(false, true) == CrossAdapterMode.SharedBuffer,
            "planar NV12 shares as a texture only when both sides can; else the shared-buffer copy (user decision)");

        var hd = CrossAdapterContract.Nv12(1920, 1080);
        expect(hd is { Width: 1920, Height: 1080, LumaPitch: 2048, ChromaOffset: 2211840, ChromaPitch: 2048 } && hd.TotalBytes % CrossAdapterContract.HeapAlignment == 0
               && hd.TotalBytes >= hd.ChromaOffset + 2048L * 540,
            "1080p NV12 buffer: 256-byte pitch, 512-byte chroma placement, 64 KB heap");
        expect(CrossAdapterContract.Nv12(1281, 721) is { Width: 1282, Height: 722, LumaPitch: 1536 } odd && odd.ChromaOffset % CrossAdapterContract.PlacementAlignment == 0,
            "odd sizes round up to even");
        expect(CrossAdapterContract.HeapName("hp", 0, 1) != CrossAdapterContract.HeapName("hp", 1, 0) && CrossAdapterContract.FenceName("hp", 0) != CrossAdapterContract.FenceName("hp", 1)
               && CrossAdapterContract.RingName("hp") != CrossAdapterContract.FenceName("hp", 0),
            "every lane's heaps, fence and the slot ring have distinct names");
        expect(CrossAdapterContract.Crumbs.Count == 6 && CrossAdapterContract.Crumbs.Distinct().Count() == 6 && CrossAdapterContract.Crumbs.All(c => c.StartsWith("CrossAdapter", StringComparison.Ordinal)),
            "a GpuNativeBreadcrumbs slot name for each cross-adapter heap, open, fence, copy and wait");

        expect(Unsafe.SizeOf<CrossAdapterSlot>() == CrossAdapterSlot.Bytes, "a handoff slot is 64 bytes");
        var slot = new CrossAdapterSlot();
        expect(!CrossAdapterSlots.TryRead(ref slot, 0, 0, 0, out _) && CrossAdapterSlots.Free(ref slot), "an empty slot is free and never read");
        CrossAdapterSlots.Publish(ref slot, 41, 3, 0x77, 1.5, CrossAdapterMode.SharedBuffer, 1920, 1080, 2048, 9);
        expect(CrossAdapterSlots.TryRead(ref slot, 41, 3, 0x77, out var got) && got is { FrameNumber: 41, SourceId: 3, SourcePathHash: 0x77, Width: 1920, Height: 1080, LumaPitch: 2048, FenceValue: 9 }
               && got.Mode == (int)CrossAdapterMode.SharedBuffer && got.Sequence != 0 && (got.Sequence & 1) == 0,
            "a published slot reads whole with an even sequence");
        expect(!CrossAdapterSlots.TryRead(ref slot, 42, 3, 0x77, out _) && !CrossAdapterSlots.TryRead(ref slot, 41, 4, 0x77, out _),
            "F37: a slot holding another frame (or source) is never read as the expected one");
        expect(!CrossAdapterSlots.TryRead(ref slot, 41, 3, 0x78, out _), "a reused source id with another path hash (same frame) is never read");
        expect(!CrossAdapterSlots.Free(ref slot), "a published slot stays the consumer's until acknowledged");
        CrossAdapterSlots.Acknowledge(ref slot, got.Sequence);
        expect(CrossAdapterSlots.Free(ref slot), "acknowledging releases it to the producer");
        slot.Sequence |= 1;
        expect(!CrossAdapterSlots.TryRead(ref slot, 41, 3, 0x77, out _), "a slot being written (odd sequence) is never read");

        // F1: a seek past every decode-ahead frame must not exhaust the lane.
        var lane = new CrossAdapterSlot[CrossAdapterContract.Slots];
        for (var i = 0; i < lane.Length; i++)
            CrossAdapterSlots.Publish(ref lane[i], 10 + i, 3, 0x77, (10 + i) / 30.0, CrossAdapterMode.SharedBuffer, 1920, 1080, 2048, (ulong)(i + 1));
        var exhausted = true;
        for (var i = 0; i < lane.Length; i++)
            exhausted &= !CrossAdapterSlots.TryRead(ref lane[i], 100, 3, 0x77, out _) && !CrossAdapterSlots.Free(ref lane[i]);
        expect(exhausted, "after a seek to frame 100 no published slot is read, and none is free");
        expect(!CrossAdapterSlots.Discard(ref lane[3], 3, 0x77, 100, 103, completedFence: 3), "a slot whose copy has not completed is never discarded");
        var retired = true;
        for (var i = 0; i < lane.Length; i++)
            retired &= CrossAdapterSlots.Discard(ref lane[i], 3, 0x77, 100, 103, completedFence: (ulong)lane.Length) && CrossAdapterSlots.Free(ref lane[i]);
        expect(retired && !CrossAdapterSlots.Discard(ref lane[0], 3, 0x77, 100, 103, (ulong)lane.Length), "superseded slots retire once (copies complete) and are free again");
        CrossAdapterSlots.Publish(ref lane[0], 100, 3, 0x77, 100 / 30.0, CrossAdapterMode.SharedBuffer, 1920, 1080, 2048, (ulong)lane.Length + 1);
        expect(CrossAdapterSlots.TryRead(ref lane[0], 100, 3, 0x77, out var target) && target.FrameNumber == 100, "the new target publishes into a reclaimed slot and is read");
        expect(!CrossAdapterSlots.Discard(ref lane[0], 3, 0x77, 100, 103, (ulong)lane.Length + 1) && CrossAdapterSlots.Discard(ref lane[0], 3, 0x78, 100, 103, (ulong)lane.Length + 1),
            "a wanted frame is kept; the same frame of another clip (path hash) is superseded");
        var empty = new CrossAdapterSlot();
        expect(!CrossAdapterSlots.Discard(ref empty, 3, 0x77, 0, 0, ulong.MaxValue), "an empty slot is never discarded");
    }

    // ----- 2/3: control words -----

    private static void ControlWords(Action<bool, string> expect)
    {
        var words = MultiGpuControl.Words;
        var placed = true;
        foreach (var (offset, size, _, _) in words)
            placed &= offset >= MultiGpuControl.SpaceStart && offset + size <= MultiGpuControl.SpaceEnd && offset % size == 0;
        expect(placed && words.Count == 19, "every word inside [SpaceStart, SpaceEnd) and naturally aligned");

        var block = new ControlBlock();
        var scopes = (int)Unsafe.ByteOffset(ref Unsafe.As<ControlBlock, byte>(ref block), ref Unsafe.As<int, byte>(ref block.ScopesRequested));
        expect(MultiGpuControl.SpaceStart >= NextGenControl.SpaceEnd && MultiGpuControl.SpaceEnd <= scopes,
            "the space lies after NextGenControl's and before ScopesRequested");

        List<(int Offset, int Size, string Name)> all = [.. words.Select(w => (w.Offset, w.Size, w.Name)), .. NextGenControl.Words];
        for (var i = 0; i < 3; i++)
            all.Add((OutputSlotFences.FirstOffset + 8 * i, 8, "OutputSlotFence" + i));
        var disjoint = true;
        for (var i = 0; i < all.Count; i++)
        {
            for (var j = i + 1; j < all.Count; j++)
                disjoint &= all[i].Offset + all[i].Size <= all[j].Offset || all[j].Offset + all[j].Size <= all[i].Offset;
        }

        expect(disjoint, "no 6.0B2 word overlaps another one, NextGenControl's or the output slot fences");

        foreach (var (offset, size, _, _) in words)
        {
            if (size == 8)
                MultiGpuControl.Long(ref block, offset) = 7;
            else
                MultiGpuControl.Int(ref block, offset) = 7;
        }

        MultiGpuControl.ResetWorkerWords(ref block);
        var reset = true;
        foreach (var (offset, size, _, worker) in words)
            reset &= (size == 8 ? MultiGpuControl.Long(ref block, offset) : MultiGpuControl.Int(ref block, offset)) == (worker ? 0 : 7);
        expect(reset, "a starting worker zeroes its own words and keeps the editor's (MultiGpuEnable, TurboDisable, the lanes override)");

        var threw = false;
        try
        {
            _ = MultiGpuControl.Int(ref block, NextGenControl.PresentSurfaceWorker);
        }
        catch (ArgumentOutOfRangeException)
        {
            threw = true;
        }

        expect(threw, "an offset outside the 6.0B2 space throws");
    }

    // ----- 2c: AI routing -----

    private static void AiRoutes(Action<bool, string> expect)
    {
        MultiGpuFaults.ResetForTests();
        var primary = new AiAdapterLoad(1, 0x20, GpuTier.Primary, 20 * Gb, 6 * Gb, Decoding: true, Encoding: false, Speed: 1.0, Busy: true);
        var arc = new AiAdapterLoad(2, 0x30, GpuTier.SecondaryMedia, 3584 * Mb, 1200 * Mb, Decoding: true, Encoding: true, Speed: 0.25, Busy: false);
        var igpu = new AiAdapterLoad(0, 0x10, GpuTier.Integrated, 16 * Gb, 1 * Gb, Decoding: false, Encoding: false, Speed: 0.1, Busy: false);

        expect(AiRouting.Fits(arc, 1500 * Mb) && !AiRouting.Fits(arc, 1700 * Mb) && AiRouting.Fits(arc with { Decoding = false, Encoding = false }, 2100 * Mb),
            "the 4 GB card takes a model only when QueryVideoMemoryInfo headroom holds it beside its active decode / QSV");
        expect(AiRouting.Route(AiRouteClass.Interactive, 100 * Mb, primary, [arc, igpu], aiOffloadOn: false, integratedAllowed: true) is { AdapterIndex: 1, Tier: GpuTier.Primary },
            "Multi-GPU AI off: the Primary GPU");
        expect(AiRouting.Route(AiRouteClass.Interactive, 500 * Mb, primary with { Busy = false }, [arc, igpu], true, false) is { AdapterIndex: 1 },
            "interactive: the Primary GPU when idle and massively faster");
        expect(AiRouting.Route(AiRouteClass.Interactive, 500 * Mb, primary, [arc, igpu], true, false) is { AdapterIndex: 2, Tier: GpuTier.SecondaryMedia }
               && AiRouting.Route(AiRouteClass.Interactive, 500 * Mb, primary with { Busy = false }, [arc with { Speed = 0.5 }, igpu], true, false) is { AdapterIndex: 2 },
            "interactive: the fitting secondary when the Primary is busy or not massively faster");
        expect(AiRouting.Route(AiRouteClass.Heavy, 3 * Gb, primary, [arc, igpu], true, true) is { AdapterIndex: 1 }, "heavy: a model the secondary cannot fit stays on the Primary");
        expect(AiRouting.Route(AiRouteClass.Background, 500 * Mb, primary, [arc, igpu], true, integratedAllowed: true) is { AdapterIndex: 0, Tier: GpuTier.Integrated }
               && AiRouting.Route(AiRouteClass.Background, 500 * Mb, primary, [arc, igpu], true, integratedAllowed: false) is { AdapterIndex: 2 },
            "background: spills to the opted-in iGPU while decode is busy; else the fitting secondary");
        expect(AiRouting.Route(AiRouteClass.Background, 500 * Mb, primary, [arc with { Decoding = false, Encoding = false }, igpu], true, true) is { AdapterIndex: 2 },
            "background: an idle fitting secondary first");
        _ = MultiGpuFaults.Latch(0x30, "golden");
        expect(AiRouting.Route(AiRouteClass.Interactive, 500 * Mb, primary, [arc, igpu], true, false) is { AdapterIndex: 1 }, "a faulted card is never chosen");
        MultiGpuFaults.ResetForTests();

        expect(AiRouting.Route(AiRouteClass.Interactive, 30 * Gb, primary, [arc, igpu], true, true) == AiRouting.NoFit
               && AiRouting.Route(AiRouteClass.Background, 30 * Gb, primary, [arc, igpu], true, true) == AiRouting.NoFit
               && AiRouting.NoFit is { AdapterIndex: -1, Luid: 0, Tier: GpuTier.None },
            "a model no GPU fits is never put on the Compositor GPU: an explicit no-fit route the host defers or falls back from");
    }

    // ----- 3: scrub turbo -----

    private static void Scrub(Action<bool, string> expect)
    {
        expect(ScrubTurbo.DwellMs(2) == 35 && ScrubTurbo.DwellMs(4) == 35 && ScrubTurbo.DwellMs(10) == 43 && ScrubTurbo.DwellMs(16) == 50 && ScrubTurbo.DwellMs(40) == 50
               && ScrubTurbo.DwellMs(0) == 50 && ScrubTurbo.DwellMs(double.NaN) == 50,
            "the snap dwell is 35-50 ms by decode cost (user decision), the longest when the cost is unknown");
        var monotonic = true;
        for (var cost = 0.5; cost < 30; cost += 0.5)
            monotonic &= ScrubTurbo.DwellMs(cost) <= ScrubTurbo.DwellMs(cost + 0.5) && ScrubTurbo.DwellMs(cost) is >= ScrubTurbo.DwellMinMs and <= ScrubTurbo.DwellMaxMs;
        expect(monotonic, "the dwell never shortens as decoding gets dearer");

        expect(ScrubTurbo.Gate(true, false, 2, 6.0, ScrubTurboMode.Exact) == ScrubTurboMode.KeyframeOnly && ScrubTurbo.Gate(true, false, 1, 50, ScrubTurboMode.Exact) == ScrubTurboMode.Exact
               && ScrubTurbo.Gate(false, false, 3, 50, ScrubTurboMode.KeyframeOnly) == ScrubTurboMode.Exact && ScrubTurbo.Gate(true, true, 3, 50, ScrubTurboMode.KeyframeOnly) == ScrubTurboMode.Exact,
            "key frames only for a fast scrub over two or more videos; never one video, no scrub or an exact frame");
        expect(ScrubTurbo.Gate(true, false, 2, 4.0, ScrubTurboMode.KeyframeOnly) == ScrubTurboMode.KeyframeOnly && ScrubTurbo.Gate(true, false, 2, 4.0, ScrubTurboMode.Exact) == ScrubTurboMode.Exact
               && ScrubTurbo.Gate(true, false, 2, 2.9, ScrubTurboMode.KeyframeOnly) == ScrubTurboMode.Exact,
            "hysteresis: in at 6 s/s, out below 3 s/s");

        var f = Stopwatch.Frequency;
        var t0 = 10 * f;
        var state = new ScrubTurboState();
        expect(state.Observe(10.0, t0, true, false, 2, 10) == ScrubTurboMode.Exact, "the first scrub scene has no velocity yet");
        var t1 = t0 + f / 60;
        expect(state.Observe(10.5, t1, true, false, 2, 10) == ScrubTurboMode.KeyframeOnly && state.Velocity > 20 && state.DwellMs == 43,
            "whipping 0.5 s in one 60 Hz move goes key-frame-only, dwell by cost");
        expect(!state.SnapDue(t1 + f * 30 / 1000) && state.SnapDue(t1 + f * 44 / 1000) && state.Mode == ScrubTurboMode.Exact && !state.SnapDue(t1 + f),
            "resting past the dwell snaps (once) to the exact frame");
        expect(state.Observe(12.0, t1 + 2 * f, true, true, 2, 10) == ScrubTurboMode.Exact && state.Velocity == 0, "an exact frame resets the tracker");

        var single = new ScrubTurboState();
        _ = single.Observe(1.0, t0, true, false, 1, 10);
        expect(single.Observe(3.0, t1, true, false, 1, 10) == ScrubTurboMode.Exact, "one video keeps today's exact scrub however fast");
    }

    // ----- 3: occlusion, downscale, ring, progressive -----

    private static GpuLayerDescriptor Video(float x, float y, float width, float height) => new()
    {
        SourceKind = (int)GpuSourceKind.Media, Flags = GpuLayerDescriptor.FlagVisible, X = x, Y = y, Width = width, Height = height, Opacity = 1, MaskResourceId = -1,
        LutResourceId = -1, CurveResourceId = -1, StillResourceId = -1, CropRight = 1, CropBottom = 1, AnchorX = 0.5f, AnchorY = 0.5f,
    };

    private static void Occlusion(Action<bool, string> expect)
    {
        var full = Video(0, 0, 1920, 1080);
        var pip = Video(1400, 60, 480, 270);
        expect(OcclusionCulling.HiddenBelow(new[] { full, full }, 1920, 1080, true) == 1 && OcclusionCulling.HiddenBelow(new[] { full, pip, full }, 1920, 1080, true) == 2,
            "an opaque full-frame top video hides every layer below it");
        expect(OcclusionCulling.HiddenBelow(new[] { full, pip }, 1920, 1080, true) == 0 && OcclusionCulling.HiddenBelow(new[] { full, full }, 1920, 1080, false) == 0,
            "a picture-in-picture hides nothing; a 3D view culls nothing");
        var leaks = new[]
        {
            full with { Opacity = 0.99f }, full with { BlendMode = 1 }, full with { MaskResourceId = 0 }, full with { Rotation = 5 }, full with { EffectCount = 1 },
            full with { Width = 1917 }, full with { Flags = GpuLayerDescriptor.FlagVisible | GpuLayerDescriptor.FlagAdjustment }, full with { Flags = 0 },
            full with { SourceKind = (int)GpuSourceKind.Still }, full with { SourceKind = (int)GpuSourceKind.SolidColor, SolidA = 0.5f }, full with { CropLeft = 0.1f },
        };
        expect(leaks.All(top => !OcclusionCulling.Covers(top, 1920, 1080)), "anything that lets a lower layer show (alpha, blend, mask, turn, effect, gap, crop) never covers");
        expect(OcclusionCulling.Covers(full with { SourceKind = (int)GpuSourceKind.SolidColor, SolidA = 1 }, 1920, 1080) && OcclusionCulling.Covers(full with { CropRight = 0, CropBottom = 0 }, 1920, 1080)
               && OcclusionCulling.Covers(full with { X = -10, Width = 1940 }, 1920, 1080),
            "an opaque solid, an unset crop and an overscanned box cover");

        expect(DecodeDownscale.Divisor(true, false, 480, 270, 1920, 1080) == 4 && DecodeDownscale.Divisor(true, false, 960, 540, 1920, 1080) == 2
               && DecodeDownscale.Divisor(true, false, 1000, 540, 1920, 1080) == 1 && DecodeDownscale.Divisor(false, false, 480, 270, 1920, 1080) == 1
               && DecodeDownscale.Divisor(true, true, 480, 270, 1920, 1080) == 1,
            "a small PiP decodes at half or quarter size only while scrubbing, never for exact frames");
        expect(DecodeDownscale.Output(1920, 1080, 4) == (480, 270) && DecodeDownscale.Output(1920, 1080, 2) == (960, 540) && DecodeDownscale.Output(100, 100, 4) == (64, 64)
               && DecodeDownscale.Output(1920, 1080, 1) == (1920, 1080),
            "downscaled outputs stay even and at least 64 px");

        VideoDecodePolicy.ResetStepDownForTests();
        expect(DecodeSubmissionRing.Depth(0x1002, 0x744C, 0x70) == 3 && DecodeSubmissionRing.Depth(0x10DE, 0x2684, 0x71) == DecodeSubmissionRing.MaxDepth
               && DecodeSubmissionRing.Depth(0x8086, 0x56A6, 0x72) == DecodeSubmissionRing.MaxDepth,
            "ring depth: AMD's in-flight cap plus one (its single serialized queue kept), others the full ring");
        _ = VideoDecodePolicy.StepDown(0x70, "golden");
        expect(DecodeSubmissionRing.Depth(0x1002, 0x744C, 0x70) == 1, "after a sticky step-down the decode is serial again");
        VideoDecodePolicy.ResetStepDownForTests();

        var scrubbing = TurboPlan.None with { Scrubbing = true };
        expect(ProgressivePresentation.Presents(scrubbing, false) && !ProgressivePresentation.Presents(scrubbing, true) && !ProgressivePresentation.Presents(TurboPlan.None, false)
               && !ProgressivePresentation.Presents(scrubbing with { Disabled = TurboDisableBits.ProgressivePresent }, false),
            "progressive presentation only while scrubbing, never an exact frame, switchable");
        var plan = scrubbing with { Mode = ScrubTurboMode.KeyframeOnly, OccludedBelow = 1 };
        expect(plan.KeyframeOnly && plan.Hidden(0) && !plan.Hidden(1) && plan.Downscales && !(plan with { Disabled = TurboDisableBits.KeyframeScrub }).KeyframeOnly
               && !(plan with { Disabled = TurboDisableBits.OcclusionCulling }).Hidden(0) && !(plan with { Scrubbing = false }).Downscales,
            "the plan's switches: each path off with its TurboDisable bit");
    }

    // ----- 2/3: the compositor worker (Wave 0 owns it) -----

    private static void WorkerSpine(Action<bool, string> expect)
    {
        var worker = Code(Source("Compositor", "CompositorWorker.cs"));
        expect(Has(worker, "MultiGpuControl.ResetWorkerWords(ref control)") && Has(worker, "ResetTurbo()"), "a starting worker resets its 6.0B2 words and scrub state");
        expect(Has(worker, "PlanTurbo(shared, slot, decoders, started)") && Has(worker, "PublishTurbo(ref control)"), "each new scene is planned before it draws, and published");
        expect(Has(worker, "TurboSnapDue(") && Has(worker, "TurboWait("), "the loop waits short and snaps to the exact frame after the dwell");
        expect(Has(worker, "HoldAfterTurbo(decoders, decoders.HoldsForOthers()"), "the frame commit barrier passes through the progressive-presentation seam");
        expect(Has(worker, "CrossAdapterTurn(shared, decoders)") && Has(worker, "RunCrossAdapterDecode(args, ref crossAdapterExit)"), "the cross-adapter drain and worker role are wired");
        expect(CompositorWorker.RoleOf(["--compositor-worker", "b", "1", CompositorWorker.CrossAdapterOption, "p", "0"]) == CompositorWorkerRole.CrossAdapterDecode
               && CompositorWorker.RoleOf(["--compositor-worker", "b", "1"]) == CompositorWorkerRole.Compositor,
            "--cross-adapter selects the isolated Track 2+ decode role");
    }

    // ----- Wave 1 wiring -----

    private static void MultiGpuWiring(Action<bool, string> expect)
    {
        expect(Has(Code(Source("Services", "GpuAdapters.cs")), "GpuPool.Rank("), "Wave 1: GpuAdapters ranks its listing into the N-GPU pool");
        var device = Code(Source("Compositor", "D3D12", "Dx12Device.cs"));
        expect(Has(device, "CrossAdapterContract.HeapFlags") && Has(device, "CrossAdapterContract.FenceFlags"), "Wave 1: Dx12Device makes the shared cross-adapter heaps and fences");
        expect(Has(device + Code(Source("Services", "GpuNativeBreadcrumbs.cs")), "CrossAdapterContract.Crumb"), "Wave 1: breadcrumb slots around every cross-adapter heap, fence and copy");
        expect(Has(Code(Source("Compositor", "FrameCache.cs")), "CrossAdapter"), "Wave 1: FrameCache adopts the NV12 frames handed across");
        var workers = Code(Concat(Path.Combine("src", "Compositor"), "CompositorWorker*.cs"));
        expect(Count(workers, "partial void RunCrossAdapterDecode(") >= 2 && Count(workers, "partial void DrainCrossAdapter(") >= 2,
            "Wave 1: the isolated Track 2+ decode worker and the primary's drain are implemented");
        var ai = Code(Source("Compositor", "AiBridge", "AiWorkerHost.cs") + Source("Compositor", "AiBridge", "AiPlacement.cs"));
        expect(Has(ai, "AiRouting.Route("), "Wave 1: AI jobs are routed by fit, activity and speed");
        expect(Has(Code(Concat(Path.Combine("src", "Services"), "Compositor*.cs")), "MultiGpuControl.MultiGpuEnable"), "Wave 1: the editor enables the offloads it resolved");
    }

    private static void TurboWiring(Action<bool, string> expect)
    {
        var lanes = Code(Source("Compositor", "DecoderPool.Lanes.cs"));
        expect(Has(lanes, "KeyframeOnly") && Has(lanes, "Hidden("), "Wave 1: DecoderPool decodes key frames only and skips hidden layers per the plan");
        var decoder = Code(Source("Compositor", "D3D12VideoDecoder.cs"));
        expect(Has(decoder, "DecodeSubmissionRing.Depth(") && Has(decoder, "DecodeDownscale."), "Wave 1: DecodeFrame1's submission ring and hardware downscale");
        expect(Has(Code(Source("Compositor", "SceneRenderer.cs")), "CompositorWorker.Turbo"), "Wave 1: SceneRenderer draws hidden and downscaled layers per the plan");
        expect(Count(Code(Concat(Path.Combine("src", "Compositor"), "CompositorWorker*.cs")), "partial void PresentProgressively(") >= 2,
            "Wave 1: progressive presentation checks every layer is drawable");
    }

    // ----- helpers -----

    private static bool Has(string text, string token) => text.Contains(token, StringComparison.Ordinal);

    private static int Count(string text, string token) => Regex.Matches(text, Regex.Escape(token)).Count;

    private static string Source(params string[] parts)
    {
        var path = Path.GetFullPath(Path.Combine([SourceProbe.Root, "src", .. parts]));
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string Concat(string folder, string pattern)
    {
        var path = Path.Combine(SourceProbe.Root, folder);
        return Directory.Exists(path) ? string.Concat(Directory.GetFiles(path, pattern, SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).Select(File.ReadAllText)) : "";
    }

    // The text without whole-line and trailing // comments (source scans must find code, not a mention).
    private static string Code(string text) =>
        Regex.Replace(Regex.Replace(text, @"^\s*//.*$", "", RegexOptions.Multiline), @"\s//[^""\r\n]*$", "", RegexOptions.Multiline);
}
