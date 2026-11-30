using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A4 Wave 0 executable contract (DX12 engine correctness, memory/bandwidth and live Zone-4 wiring: review 6.0A3 A1-A5, A7-A11,
/// B1, B5-B13). Runtime lines check the frozen spine: the 128K bindless layout and its slot relief (A2), the pool's size buckets (A3) and
/// the output ring's per-slot fence values in free control space (A10). Source lines encode each finding's acceptance invariant; lines
/// marked "Wave 1" or "glue" read files Wave 0 does not own and stay red until their lane lands.
/// </summary>
public static class WaveContract6_0A4Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("wave-contract-6-0a4-a1-common-rest", "# A cached NV12/P010 frame stays in COMMON after a draw: no SceneRenderer barrier moves it.", A1);
        yield return GoldenKit.Case("wave-contract-6-0a4-a2-bindless-slots", "# 128K bindless heap, persistent headroom, slot relief evicting LRU frames: a full range is pressure, not a broken stream.", A2);
        yield return GoldenKit.Case("wave-contract-6-0a4-a3-pool-buckets", "# Work textures in 64 px / 1/8-octave buckets, byte-capped LRU, 8-frame off-bucket expiry, 4,096 RTVs.", A3);
        yield return GoldenKit.Case("wave-contract-6-0a4-a4-a5-decode", "# Wave 1: sticky per-source NoNative after a mid-stream native failure; HEVC reconfigure on bit depth, profile, slots.", A4A5);
        yield return GoldenKit.Case("wave-contract-6-0a4-a7-a8-zone4", "# Wave 1: Liquid Glass optics and DXR slot 31 live in Zone 4 (compute fallback).", Zone4);
        yield return GoldenKit.Case("wave-contract-6-0a4-a9-exact-streams", "# An exact scene waits (bounded) for streaming masks, LUTs and stills before it draws.", A9);
        yield return GoldenKit.Case("wave-contract-6-0a4-a10-slot-fences", "# Per-slot monotonic output fence values in control space 1676..2047: redraws never CPU-wait.", A10);
        yield return GoldenKit.Case("wave-contract-6-0a4-a11-hygiene", "# Presenter-only loss, readback claim order, fence-retired buffers, ring marks per submit, announce before index.", A11);
        yield return GoldenKit.Case("wave-contract-6-0a4-b-series", "# B1 passes, B6 HIGH presenter queue, B7 PSO key, B10 R8/BC4 masks, B11 lazy scopes, B12 heap pages, B13 one-pass NV12.", BSeries);
    }

    // ----- A1 -----

    private static void A1(Action<bool, string> expect)
    {
        var draw = Body(Source("Compositor", "SceneRenderer.cs"), "private void DrawFrame(");
        expect(draw.Length > 0 && !Has(draw, "Dx12Usage.ShaderResource") && !Has(draw, ".Use("), "SceneRenderer.DrawFrame records no barrier on a cached frame");
        var partials = Concat(Path.Combine("src", "Compositor"), "SceneRenderer*.cs", SearchOption.TopDirectoryOnly);
        expect(!Has(partials, "planar.Use(") && !Has(partials, "Planar.Use(") && !Has(partials, "Planar?.Use("), "no SceneRenderer partial moves a cached frame's Planar out of COMMON");
        expect(Has(Source("Compositor", "FrameCache.cs"), "rests in COMMON"), "FrameCache keeps its contract: frames rest in COMMON and readers never leave them in another state");
    }

    // ----- A2 -----

    private static void A2(Action<bool, string> expect)
    {
        expect(Dx12Bindless.HeapSize >= 131072, $"the bindless heap holds {Dx12Bindless.HeapSize} descriptors (>= 128K)");
        expect(Dx12Bindless.PersistentCapacity >= 120000 && Dx12Bindless.PersistentEnd - Dx12Bindless.PersistentBase == Dx12Bindless.PersistentCapacity,
            $"the persistent range holds {Dx12Bindless.PersistentCapacity} slots (>= 120,000; 7,104 before)");
        expect(Dx12Bindless.FrameRingBase == Dx12Bindless.PersistentEnd && Dx12Bindless.FrameRingEnd == Dx12Bindless.HeapSize && Dx12Bindless.FrameRingEnd - Dx12Bindless.FrameRingBase >= 8192,
            "the per-frame ring keeps >= 8,192 slots at the heap's top");
        expect(Within(Dx12Bindless.PersistentHeadroom, 1024, 16384), $"the frame cache leaves {Dx12Bindless.PersistentHeadroom} persistent slots to pool views, LUTs, atlases and stills");
        var hlsl = Source("Compositor", "D3D12", "Shaders", "Bindless.hlsli");
        expect(Define(hlsl, "HP_PERSISTENT_BASE", Dx12Bindless.PersistentBase) && Define(hlsl, "HP_FRAME_RING_BASE", Dx12Bindless.FrameRingBase) && Define(hlsl, "HP_HEAP_SIZE", Dx12Bindless.HeapSize),
            "glue: Bindless.hlsli mirrors the 128K layout number for number");
        expect(typeof(DescriptorHeapFullException).IsSubclassOf(typeof(InvalidOperationException)), "a full range throws DescriptorHeapFullException (an InvalidOperationException)");
        var heaps = Source("Compositor", "D3D12", "Dx12Descriptors.cs");
        expect(SourceProbe.InOrder(Body(heaps, "public uint AllocatePersistent("), "TryAllocatePersistent(", "RelievePersistent", "TryAllocatePersistent(", "throw new DescriptorHeapFullException"),
            "AllocatePersistent asks the frame cache for relief once before it throws");
        var cache = Source("Compositor", "FrameCache.cs");
        expect(Has(cache, "RelievePersistent ??= RelieveSlots") && SourceProbe.InOrder(Body(cache, "internal int RelieveSlots("), "frame.Pins == 0", "LastUsed", "Bury(frame)"),
            "the frame cache registers slot relief and buries its least recently used unpinned frames under slot pressure");
        expect(Has(Body(cache, "public CachedFrame Rent("), "PersistentHeadroom"), "a new cache frame below the headroom evicts first (slots are the cache's second budget)");
        expect(Has(Source("Compositor", "DecoderPool.Lanes.cs"), "DescriptorHeapFullException"),
            "Wave 1: a decode lane treats DescriptorHeapFullException as pressure (evict, retry at once), never as a 3 s mid-stream failure");
    }

    // ----- A3 -----

    private static void A3(Action<bool, string> expect)
    {
        bool grows = true, tight = true, stable = true, monotonic = true, small = true;
        var previous = 0;
        for (var n = 1; n <= 16384; n++)
        {
            var bucket = TexturePool.BucketSize(n);
            grows &= bucket >= n && bucket <= 16384;
            tight &= bucket - n <= Math.Max(63, n / 8);
            stable &= TexturePool.BucketSize(bucket) == bucket;
            monotonic &= bucket >= previous;
            small &= n > 512 || bucket % 64 == 0;
            previous = bucket;
        }

        expect(grows && tight, "a bucket is at least the size asked, at most 63 px or an eighth larger, and <= 16,384");
        expect(stable && monotonic && small, "buckets are stable (each is its own bucket), monotonic, 64 px steps up to 512 then 1/8 octave");
        var visited = Enumerable.Range(1, 4096).Select(TexturePool.BucketSize).Distinct().Count();
        expect(visited <= 40, $"a zoom from 1 to 4,096 px visits {visited} buckets (<= 40), not 4,096 sizes");
        expect(TexturePool.IsBucketed(1024, 576) && TexturePool.IsBucketed(1920, 1152) && !TexturePool.IsBucketed(1000, 563), "IsBucketed tells bucket sizes from exact ones");
        expect(Within(TexturePool.OffBucketExpiryFrames, 1, 8) && Within(TexturePool.IdleExpiryFrames, 240, 240), "off-bucket (exact) sizes expire after <= 8 unused frames, buckets after 240");
        expect(Dx12DescriptorHeaps.RtvHeapSize >= 4096, $"the RTV heap holds {Dx12DescriptorHeaps.RtvHeapSize} views (>= 4,096)");
        var device = Source("Compositor", "GpuDevice.cs");
        expect(Has(Body(device, "public void EndFrame("), "CapFreeBytes()") && SourceProbe.InOrder(Body(device, "private void CapFreeBytes("), "LastUsed", "_frame - 1", "Retire("),
            "the pool's free textures are byte-capped (ByteCap), least recently used first, never the frame just drawn");
        expect(SourceProbe.InOrder(Body(device, "public GpuTextureRegion RentBucket("), "BucketSize(width)", "BucketSize(height)"), "RentBucket rents the bucket and hands back the region to draw into (Uv)");
        expect(Has(Source("Compositor", "SceneRenderer.cs"), "RentBucket("), "Wave 1: SceneRenderer rents layer work textures by bucket and draws into their UvRect sub-rect");
    }

    // ----- A4 / A5 (Wave 1) -----

    private static void A4A5(Action<bool, string> expect)
    {
        expect(Has(Source("Compositor", "MfVideoDecoder.cs"), "NoNative") && Has(Source("Compositor", "DecoderPool.Lanes.cs"), "NoNative"),
            "Wave 1: a native D3D12 Video GpuException after open sets a sticky per-source NoNative; the lane reopens FFmpeg/MF at the current time");
        var native = Source("Compositor", "D3D12VideoDecoder.cs");
        var trigger = false;
        for (var at = native.IndexOf("sps.Width", StringComparison.Ordinal); at >= 0 && !trigger; at = native.IndexOf("sps.Width", at + 1, StringComparison.Ordinal))
        {
            var near = native.Substring(at, Math.Min(400, native.Length - at));
            trigger = near.Contains("enBit", StringComparison.Ordinal) && near.Contains("rofile", StringComparison.Ordinal) && near.Contains("lots", StringComparison.OrdinalIgnoreCase);
        }

        expect(trigger, "Wave 1: the HEVC reconfigure trigger compares bit depth, profile and DPB slots as well as the size (ready pictures handed out first)");
    }

    // ----- A7 / A8 (Wave 1) -----

    private static void Zone4(Action<bool, string> expect)
    {
        var folder = Path.Combine(SourceProbe.Root, "src", "Compositor");
        var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories) : [];
        expect(files.Any(f => File.ReadAllText(f).Contains("FlagLiquidGlass", StringComparison.Ordinal)),
            "Wave 1: the compositor reads FlagLiquidGlass (Liquid Glass optics live in Zone 4, behind text; /3 flat fallback)");
        expect(files.Where(f => !f.EndsWith("DxrSelfTest.cs", StringComparison.OrdinalIgnoreCase)).Any(f => File.ReadAllText(f).Contains("new DxrRenderer", StringComparison.Ordinal)),
            "Wave 1: DxrRenderer is made outside DxrSelfTest (RaytracedSlot wired into Zone 4)");
        expect(Has(Concat(Path.Combine("src", "Compositor"), "SceneRenderer*.cs", SearchOption.TopDirectoryOnly), "RaytracedSlot"),
            "Wave 1: SceneRenderer handles slot 31 (Shadows, Reflections, Glass, Volumetric) with a compute fallback on non-DXR GPUs");
    }

    // ----- A9 -----

    private static void A9(Action<bool, string> expect)
    {
        var worker = Source("Compositor", "CompositorWorker.cs");
        expect(Has(Body(worker, "private static void WaitForExactFrames("), "WaitForStreams(_exactResources)")
               && SourceProbe.InOrder(Body(worker, "private static void WaitForStreams("), ".Streaming", "ExactStreamWaitMs", "StreamsLanded()"),
            "an exact scene waits (bounded) while a mask, LUT or still streams to VRAM, adopting landed packs");
        expect(Has(worker, "_exactResources = resources;"), "the worker hands its resource cache to the exact-frame wait");
    }

    // ----- A10 -----

    private static void A10(Action<bool, string> expect)
    {
        var ring = CompositorProtocol.OutputRing;
        var offsets = Enumerable.Range(0, ring).Select(OutputSlotFences.OffsetOf).ToArray();
        expect(offsets.All(o => o >= OutputSlotFences.SpaceStart && o + 8 <= OutputSlotFences.SpaceEnd + 1 && o % 8 == 0) && offsets.Distinct().Count() == ring,
            "each output slot's fence value is 8-aligned, distinct and inside the free control space 1676..2047");
        var overlaps = new List<string>();
        foreach (var field in typeof(ControlBlock).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.Name == nameof(ControlBlock.SlotFences))
                continue;
            var offset = OffsetOf(field);
            var size = SizeOf(field.FieldType);
            if (offset >= 0 && offsets.Any(o => offset < o + 8 && o < offset + size))
                overlaps.Add(field.Name);
        }

        expect(overlaps.Count == 0, "no ControlBlock field overlaps the slot fence values" + (overlaps.Count == 0 ? "" : ": " + string.Join(", ", overlaps)));
        var control = default(ControlBlock);
        for (var i = 0; i < ring; i++)
            OutputSlotFences.Write(ref control, i, 1000UL + (ulong)i);
        var roundTrip = true;
        for (var i = 0; i < ring; i++)
            roundTrip &= OutputSlotFences.Read(ref control, i) == 1000UL + (ulong)i;
        expect(roundTrip && control.OutputContentSequence(0) == 0 && control.ResidencyPinned == 0, "slot fence values round-trip and touch no other control field");

        var publish = Body(Source("Compositor", "CompositorWorker.cs"), "public void Publish(");
        expect(publish.Length > 0 && !Has(publish, ".Wait(") && SourceProbe.InOrder(publish, "_signaled + 1", "Signal(", "OutputSlotFences.Write(", "OutputSlotGate.PublishWritten("),
            "Publish signals a new monotonic value per publish, writes it beside the slot, then publishes: a redraw never CPU-waits or times the worker out");
        var reader = Source("Services", "CompositorFrameReader.cs");
        expect(Has(Body(reader, "private bool Claim("), "OutputSlotFences.Read(") && Has(Body(reader, "private bool ClaimReadback("), "OutputSlotFences.Read(") && !Has(reader, "(ulong)sequence"),
            "readers wait for (and copy after) the claimed slot's fence value, never the scene sequence");
    }

    // ----- A11 -----

    private static void A11(Action<bool, string> expect)
    {
        var reader = Source("Services", "CompositorFrameReader.cs");
        expect(Has(Body(reader, "private bool Open("), "generation == _generation && !Lost(_presenter)"), "a presenter whose own device was lost reopens (Lost checked before the early return)");
        expect(SourceProbe.InOrder(Body(reader, "private bool ClaimReadback("), "OutputWriteSlot", "OutputContentSequence("), "ClaimReadback checks the write claim before it reads the content sequence");
        expect(Has(Body(reader, "private nint ReadRegion("), "RetireBuffer(ref buffer") && Has(Body(reader, "private void Close("), "RetireBuffer(ref _opened[i]"),
            "a copy that timed out retires its readback buffer and output slots to the presenter fence instead of releasing them");
        var frame = Source("Services", "Gpu", "GpuFrame.cs");
        expect(SourceProbe.InOrder(Body(frame, "void UploadRows("), "try", "List(gpu)", "catch", "Com.Release(ref buffer)"), "UploadRows gets its recorder inside the try that releases the upload buffer");
        expect(Has(Body(frame, "public static void ReadBack("), "RetireBuffer(gpu, ref buffer)"), "a ReadBack whose Finish failed retires its buffer to the fence");
        expect(SourceProbe.InOrder(Body(frame, "public static ulong Submit("), "Upload.MarkSubmitted(", "Descriptors.MarkSubmitted(", "if (endFrame", "Upload.Reclaim()"),
            "every submit of the rings' thread marks the upload and descriptor rings; a frame's end reclaims them once (B8)");
        expect(SourceProbe.InOrder(Source("Compositor", "CompositorWorker.cs"), "Volatile.Write(ref control.OutputGeneration, outputs.Generation);", "Volatile.Write(ref control.PresentedIndex, index);"),
            "a new ring generation is announced before PresentedIndex indexes it");
        var now = Body(Source("Compositor", "FrameCache.cs"), "public static GpuStamp Now(");
        expect(now.Length > 0 && !Has(now, "gpu.Compute.") && !Has(now, "gpu.BackgroundCompute."), "glue: GpuStamp.Now reads the Compute/BackgroundCompute fences only of queues already made");
        expect(!Has(Body(Source("Compositor", "D3D12", "Dx12Queue.cs"), "public bool Wait("), "lock ("), "Wave 1: Dx12Fence.Wait uses per-call or pooled events, never one lock for every waiter");
        expect(!Has(Source("Services", "GpuNativeBreadcrumbs.cs"), "catch (AccessViolationException)"), "Wave 1: DRED walks validate node pointers (bounded, null, alignment) instead of catching AccessViolationException");
        expect(!Has(Source("Compositor", "DecoderPool.Sources.cs"), "null on D3D11"), "Wave 1: no stale D3D11 comment in DecoderPool.Sources");
    }

    // ----- B series -----

    private static void BSeries(Action<bool, string> expect)
    {
        expect(Has(Source("Compositor", "GpuDevice.cs"), "Priority = D3D12Native.QueuePriorityHigh"), "B6: the presenter's queue is HIGH priority (NORMAL where the driver refuses it)");
        var worker = Source("Compositor", "CompositorWorker.cs");
        expect(Has(worker, "internal static void RequestScopes(") && !Has(Body(worker, "if (streamer is null && gpu.D3D12 is { } d3d12)"), "Dx12Scopes.Create("),
            "B11: Dx12Scopes (and its self-test) is made on the first scopes request, not on the render thread after Frame 1");
        var frame = Source("Services", "Gpu", "GpuFrame.cs");
        expect(Has(frame, "RenderPassBeginClear") || Has(frame, "RenderPassBeginDiscard"),
            "Wave 1 (B1): render passes stay open across same-target draws, DISCARD covers opaque full-target draws, Clear folds into the pass");
        expect(!Has(Source("Compositor", "D3D12", "Dx12PipelineCache.cs"), "ModuleVersionId"),
            "Wave 1 (B7): the pipeline library is keyed by DXIL hash and named by adapter, driver and SDK, not the build's ModuleVersionId");
        var sources = Source("Compositor", "DecoderPool.Sources.cs");
        expect(Has(sources, "R8Unorm") && (Has(sources, "BC4") || Has(sources, "Bc4")), "Wave 1 (B10): single-channel masks are R8 live and BC4 when static");
        var all = Concat("src", "*.cs", SearchOption.AllDirectories);
        expect(Has(all, "RegisterVideoMemoryBudgetChangeNotificationEvent") && Has(all, "NotZeroed"),
            "Wave 1 (B12): app-owned 64 MB heap pages (not zeroed) and the budget-change notification replace polling (Trim kept as fallback)");
        expect(GpuDevice.HeapPageBytes == 64UL << 20, "B12: heap pages are 64 MB");
        var nv12 = Body(Source("Compositor", "SceneRenderer.cs"), "public void ToNv12(");
        expect(nv12.Length > 0 && !Has(nv12, "\"PSRgbToNv12Chroma\""), "Wave 1 (B13): ToNv12 / ToP010 are one compute pass writing a 2x2 luma quad and its chroma");

        // ----- W3 audit fixes (F9, F10, F12-F15) -----
        var transient = Source("Compositor", "D3D12", "Dx12TransientHeap.cs");
        expect(Has(transient, "GpuFrame.Retire(_gpu, new RetiredHeap(_heap))") && !Has(Body(transient, "private void Grow()"), "WaitIdle")
               && !Has(Body(transient, "public void BeginFrame()"), "Release("),
            "F9: an outgrown or expired transient heap's resources, views and heap retire with the fence of the list that used them");
        expect(MfDecoderMft.PlanesFit(1920 * 1088 * 3 / 2, 1920, 1088, 1920, 1080) && MfDecoderMft.PlanesFit(1920 * 1080 * 3 / 2, 1920, 1080, 1920, 1080)
               && !MfDecoderMft.PlanesFit(1920 * 1080 * 3 / 2 - 1, 1920, 1080, 1920, 1080) && !MfDecoderMft.PlanesFit(1L << 40, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue)
               && !MfDecoderMft.PlanesFit(1 << 30, 1920, 1080, 3840, 1080),
            "F10: a plain decoder buffer is read only when both planes fit its locked length");
        expect(Has(Source("Services", "CompositorSharedMemory.cs"), "[FieldOffset(2044)] public int ScopesRequested;")
               && Has(Body(Source("Services", "CompositorClient.cs"), "public void RequestScopes()"), "_wake.Set()")
               && Has(worker, "Volatile.Read(ref control.ScopesRequested) != 0") && Has(Source("MainWindow.Studios.cs"), "_gpu?.RequestScopes()"),
            "F12: the open Video Scopes ask the worker through the control block and wake it, so a paused worker makes Dx12Scopes after Frame 1");
        var loop = Source("Compositor", "ExportLoopbackPreview.cs");
        expect(Has(loop, "QueuedSampleOf(luma, chroma, source.Time") && !Has(Body(loop, "private nint QueuedSampleOf("), "Finish(") && Has(loop, "Com.RefCount(pooled) == 1"),
            "F13 (B5): playing loopback frames double-buffer their readback (no GPU drain per frame) and reuse released MF samples");
        var cache = Source("Compositor", "D3D12", "Dx12PipelineCache.cs");
        expect(Has(worker, "Dx12PipelineCache.WarmStatic(") && Has(worker, "Pipelines.Save()") && Has(cache, "public bool Warm(string name, string entry)"),
            "F14 (B7): static compute PSOs warm on a background thread after Frame 1; the library is saved after it and on trims");
        expect(Has(cache, "FileName(gpu, rootFingerprint)") && Has(Body(cache, "private void Store(string name, nint state)"), "CreatePipelineLibrary(null, 0, out var fresh)"),
            "F15: the library file folds in the root signature's fingerprint, and a stale same-name entry rebuilds a fresh library");
    }

    // ----- Helpers -----

    private static bool Has(string text, string token) => text.Contains(token, StringComparison.Ordinal);

    // Not a constant pattern (CS8793): the contract constants are read as values.
    private static bool Within(long value, long low, long high) => value >= low && value <= high;

    private static bool Define(string hlsl, string name, uint value) => Regex.IsMatch(hlsl, @"#define\s+" + name + @"\s+" + value + @"\b");

    private static string Source(params string[] parts)
    {
        var path = Path.Combine([SourceProbe.Root, "src", .. parts]);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string Concat(string folder, string pattern, SearchOption option)
    {
        var path = Path.Combine(SourceProbe.Root, folder);
        return Directory.Exists(path) ? string.Concat(Directory.GetFiles(path, pattern, option).Select(File.ReadAllText)) : "";
    }

    // The declaration starting at `signature` through its braces block (or its expression body's ';'); empty when absent.
    private static string Body(string text, string signature)
    {
        var at = text.IndexOf(signature, StringComparison.Ordinal);
        if (at < 0)
            return "";
        var from = at + signature.Length;
        var open = text.IndexOf('{', from);
        var arrow = text.IndexOf("=>", from, StringComparison.Ordinal);
        if (arrow >= 0 && (open < 0 || arrow < open))
        {
            var end = text.IndexOf(';', arrow);
            return end < 0 ? "" : text[at..(end + 1)];
        }

        if (open < 0)
            return "";
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '{')
                depth++;
            else if (text[i] == '}' && --depth == 0)
                return text[at..(i + 1)];
        }

        return "";
    }

    private static int OffsetOf(FieldInfo field)
    {
        try
        {
            return (int)Marshal.OffsetOf(typeof(ControlBlock), field.Name);
        }
        catch (ArgumentException)
        {
            return -1;
        }
    }

    private static int SizeOf(Type type)
    {
        try
        {
            return type.IsValueType ? Marshal.SizeOf(type) : 8;
        }
        catch (ArgumentException)
        {
            return 8;
        }
    }
}
