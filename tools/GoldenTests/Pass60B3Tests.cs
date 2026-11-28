using System.Text.Json;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.LiquidGlass;
using HandPegApp.Compositor.Native;
using HandPegApp.Models;
using HandPegApp.Services;
using Float4 = System.Numerics.Vector4;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0B3: FlexiGlass's optics (dome magnification, curved Snell rim, light-facing rim, catchlight, contact shadow, the jello spring and
/// the spoken word's swell) and its legacy load; the progressive Slice-Preview strip (core first, grace, kept cells); ReBAR / SAM GPU_UPLOAD
/// (the budget by VRAM tier, UPLOAD fallback, the growing ring, pooled staging, no CPU reads of write-combined memory, packed bakes
/// streamed); render-pass DISCARD, first barriers out of COMMON, in-place resets, the letterboxed sparse over and the loopback debounce.
/// </summary>
public static class Pass60B3Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("flexiglass-60b3-optics", "# FlexiGlass optics (Pass 6.0B3): the dome magnifies, the curved rim bends rays inward, the rim light faces the light, a catchlight sits in the upper dome, a dropped shadow floats the pill, the jello spring squashes on landing, legacy styles draw the same.", FlexiGlassOptics);
        yield return GoldenKit.Case("slice-60b3-progressive", "# Progressive Slice-Preview (Pass 6.0B3): the playhead's core slots post first and draw alone after a 16 ms grace, the rest follow, cells not cached keep the previous strip's frames.", SliceProgressive);
        yield return GoldenKit.Case("rebar-60b3-gpu-upload", "# ReBAR / SAM GPU_UPLOAD (Pass 6.0B3): the budget by VRAM tier, none on unified memory or WARP, silent UPLOAD fallback, a growing ring, pooled staging, no CPU reads of write-combined memory, packed bakes streamed.", GpuUpload);
        yield return GoldenKit.Case("barriers-60b3-passes", "# Render passes, barriers and loopback (Pass 6.0B3): DISCARD only for a full unblended draw, a first barrier out of COMMON waits for nothing, tiny resets written in place, the letterboxed sparse over bounded by the picture, playback debounced.", BarriersAndPasses);
    }

    private static bool Near(double a, double b, double tolerance = 1e-6) => Math.Abs(a - b) <= tolerance;

    // ----- flexiglass-60b3-optics -----

    private const int W = 128, H = 64;

    private static CaptionStyle Style() => new() { Animation = CaptionStyle.FlexiGlass, HighlightColor = "#40A0FF", GlassRefraction = 60, GlassFrost = 35 };

    private static GpuLayerExtension Glass(CaptionStyle style) =>
        LiquidGlassPill.Extension(new LiquidGlassPill.Box(64, 32, 30, 12), default, style, 1, 1, 0.5,
            (LiquidGlassPill.Linear(0x40), LiquidGlassPill.Linear(0xA0), LiquidGlassPill.Linear(0xFF)));

    // A backdrop whose red is the landing's x and green its y: the shaded red of a bare glass is where its ray landed.
    private static Float4 Where(float x, float y, float frost) => new(x, y, 0, 1);

    private static Float4 Grey(float x, float y, float frost) => new(0.5f, 0.5f, 0.5f, 1);

    private static void FlexiGlassOptics(Action<bool, string> expect)
    {
        var shader = SourceProbe.Src("Compositor", "LiquidGlass", "FlexiGlass.hlsl");
        expect(LiquidGlassOptics.Entry == "CSFlexiGlass" && shader.Contains("void CSFlexiGlass(", StringComparison.Ordinal)
               && SourceProbe.InOrder(shader, "float4 Pill;", "float4 Shape;", "float4 Stretch;", "float4 Optics;", "float4 Light;", "float4 Tint;", "float4 Misc;", "uint4 Region;"),
            "the kernel is CSFlexiGlass in FlexiGlass.hlsl, its constant buffer LiquidGlassConstants field for field");
        expect(Near(LiquidGlassOptics.Magnification(1), 0.04) && Near(LiquidGlassOptics.Magnification(1.25f), 0.06) && Near(LiquidGlassOptics.Magnification(1.5f), 0.08)
               && Near(LiquidGlassOptics.Magnification(3f), 0.08),
            "the dome magnifies 4 % at index 1, rising to 8 % from index 1.5");

        var c = LiquidGlassOptics.Constants(Glass(Style()), W, H);
        expect(Near(c.Shape.W, 0.064, 1e-5) && Near(c.Shape.W, LiquidGlassOptics.Magnification(c.Optics.X)), "the constants carry the style's magnification (refraction 60: 6.4 %)");

        // A bare glass: no dispersion, tint, adaptation, rim light, specular, catchlight or shadow, so the red is the ray's landing.
        var bare = c with
        {
            Optics = c.Optics with { Y = 0, W = 0 },
            Light = c.Light with { X = 0 },
            Tint = c.Tint with { W = 0 },
            Misc = c.Misc with { X = 0, Z = 0, W = 0 },
        };
        var flat = LiquidGlassOptics.Shade(bare, 74, 32, Where(74.5f, 32.5f, 0), Where);
        var magnified = 64f + (74.5f - 64f) / (1 + bare.Shape.W);
        expect(Math.Abs(flat.X - magnified) < 1e-3f && flat.X < 74.5f, "the dome magnifies about the centre: a pixel 10.5 px right of it sees the backdrop 9.87 px right");
        var rim = LiquidGlassOptics.Shade(bare, 35, 32, Where(35.5f, 32.5f, 0), Where);
        expect(rim.X > 64f + (35.5f - 64f) / (1 + bare.Shape.W) + 0.5f, "the curved rim bends the rays inward by Snell's law (the left rim sees past its magnified position, towards the centre)");

        var lit = bare with { Optics = bare.Optics with { W = c.Optics.W } };
        var left = LiquidGlassOptics.Shade(lit, 34, 32, Where(34.5f, 32.5f, 0), Where).X - LiquidGlassOptics.Shade(bare, 34, 32, Where(34.5f, 32.5f, 0), Where).X;
        var right = LiquidGlassOptics.Shade(lit, 93, 32, Where(93.5f, 32.5f, 0), Where).X - LiquidGlassOptics.Shade(bare, 93, 32, Where(93.5f, 32.5f, 0), Where).X;
        expect(right > 0 && left > right * 1.3f, "the soft rim light is brightest on the side facing the light (top left), dimmer opposite: no uniform outline");

        var dark = c with { Misc = c.Misc with { Z = 0 } };
        var upper = LiquidGlassOptics.Shade(c, 64, 25, Grey(0, 0, 0), Grey).X - LiquidGlassOptics.Shade(dark, 64, 25, Grey(0, 0, 0), Grey).X;
        var middle = LiquidGlassOptics.Shade(c, 64, 32, Grey(0, 0, 0), Grey).X - LiquidGlassOptics.Shade(dark, 64, 32, Grey(0, 0, 0), Grey).X;
        expect(upper > 0.02f && Math.Abs(middle) < 1e-6f, "a soft catchlight lights the upper dome, not its middle row");

        var here = Grey(0, 0, 0);
        var below = LiquidGlassOptics.Shade(c, 64, 46, here, Grey);
        var above = LiquidGlassOptics.Shade(c, 64, 18, here, Grey);
        var far = LiquidGlassOptics.Shade(c, 2, 2, here, Grey);
        expect(below.X < here.X * 0.9f && above.X > below.X && below.W >= here.W && far == here,
            "a soft contact shadow dropped below the pill darkens the frame under it more than above it (the pill floats); far away nothing changes");

        var legacy = JsonSerializer.Deserialize<CaptionStyle>(JsonSerializer.Serialize(Style()).Replace("\"FlexiGlass\"", "\"Liquid Glass\"", StringComparison.Ordinal))!;
        var old = LiquidGlassOptics.Constants(Glass(legacy), W, H);
        expect(legacy.Animation == CaptionStyle.FlexiGlass && old.Optics == c.Optics && old.Shape == c.Shape && old.Misc == c.Misc && old.Tint == c.Tint && old.Light == c.Light,
            "a style saved as Liquid Glass loads as FlexiGlass and draws the same glass (index, magnification, rim, catchlight, shadow, tint)");

        expect(LiquidGlassPill.JelloZeta == 0.52 && LiquidGlassOptics.MostStretch == 0.28f && LiquidGlassPill.JelloRate(0) == 0
               && LiquidGlassPill.JelloRate(0.05) > 0 && LiquidGlassPill.JelloRate(0.2) < 0,
            "the jello spring (zeta 0.52) stretches along a glide, then rebounds into a squash; the most stretch is 28 %");
        double[] starts = [1.0, 1.4];
        LiquidGlassPill.Box[] targets = [new(300, 900, 60, 30), new(460, 900, 90, 30)];
        var (_, gliding) = LiquidGlassPill.Evaluate(starts, targets, 1.45);
        var (_, landing) = LiquidGlassPill.Evaluate(starts, targets, 1.6);
        expect(gliding.CenterX > 0 && gliding.CenterY == 0 && Math.Abs(landing.CenterY) > 10 * Math.Abs(landing.CenterX),
            "just after a word change the pill stretches along the glide; as it lands the rebound squashes it (stretched across)");
        expect(LiquidGlassPill.Swell(0) == 0 && LiquidGlassPill.Swell(0.35) == 0 && LiquidGlassPill.Swell(0.9) == 0 && Near(LiquidGlassPill.Swell(0.175), 0.05, 1e-9)
               && LiquidGlassPill.Swell(0.1) > 0,
            "the spoken word's pill swells up to 5 % early in the word, from 0 at its start and back to 0 (no jump at a word change)");
    }

    // ----- slice-60b3-progressive -----

    private static void SliceProgressive(Action<bool, string> expect)
    {
        expect(GpuPreviewEngine.SliceCoreMask(8, 4) == 0b111000 && GpuPreviewEngine.SliceCoreMask(8, 0) == 0b111 && GpuPreviewEngine.SliceCoreMask(8, 7) == 0b11100000
               && GpuPreviewEngine.SliceCoreMask(3, 1) == 0b111 && GpuPreviewEngine.SliceCoreMask(2, 1) == 0b11 && GpuPreviewEngine.SliceCoreMask(0, 0) == 0,
            "the core is the playhead's slot and its two neighbours, kept inside the burst (all of a burst of 3 or fewer)");

        const long f = 1000;
        const int core = 0b111000, all = 0xFF;
        expect(GpuPreviewEngine.SliceStripMask(core, 0, all, 15, 0, f) == 0 && GpuPreviewEngine.SliceStripMask(core, 0, all, 16, 0, f) == core
               && GpuPreviewEngine.SliceStripMask(core, core, all, 100, 0, f) == 0 && GpuPreviewEngine.SliceStripMask(all, core, all, 100, 0, f) == all
               && GpuPreviewEngine.SliceStripMask(all, all, all, 100, 0, f) == 0 && GpuPreviewEngine.SliceStripMask(all, 0, all, 0, 0, f) == all,
            "the core draws alone only after the 16 ms grace; a whole cached burst draws at once; nothing is drawn twice");

        var into = Enumerable.Repeat((byte)1, 32).ToArray();
        GpuPreviewEngine.KeepCells(into, Enumerable.Repeat((byte)2, 32).ToArray(), 4, 2, 2, 2, drawn: 0b01);
        var untouched = Enumerable.Repeat((byte)1, 32).ToArray();
        GpuPreviewEngine.KeepCells(untouched, new byte[16], 4, 2, 2, 2, drawn: 0b01);
        expect(into[0] == 1 && into[7] == 1 && into[8] == 2 && into[15] == 2 && into[16] == 1 && into[24] == 2 && into[31] == 2 && untouched.All(b => b == 1),
            "a progressive strip keeps the previous strip's frames in the cells it has not drawn (same size only)");
        expect(new SlicePreviewStrip(1, null!, [], 0, 0, 0).ReadyMask == -1, "a strip names the cells it drew fresh (every cell by default)");

        // Review F13: a cached playhead with one neighbour still decoding draws once the grace passes; the neighbour joins it once cached.
        expect(GpuPreviewEngine.SliceSlotsOf(0b010, core) == 0b010000 && GpuPreviewEngine.SliceSlotsOf(-1, core) == core && GpuPreviewEngine.SliceSlotsOf(0b101, all) == 0b101
               && GpuPreviewEngine.SliceStripMask(0b010000, 0, all, 15, 0, f) == 0 && GpuPreviewEngine.SliceStripMask(0b010000, 0, all, 16, 0, f) == 0b010000
               && GpuPreviewEngine.SliceStripMask(0b011000, 0b010000, all, 16, 0, f) == 0b011000 && GpuPreviewEngine.SliceStripMask(0b010000, 0b010000, all, 100, 0, f) == 0,
            "each slot draws as it is cached: a cached playhead shows while a neighbour still decodes, the neighbour joins it once cached");
        var block = new ControlBlock();
        SliceBurstSlot.PublishReady(ref block, 4, 0b10);
        var (mine, other) = (SliceBurstSlot.ReadyOf(ref block, 4), SliceBurstSlot.ReadyOf(ref block, 6));
        SliceBurstSlot.PublishReady(ref block, 6, 0x1FF);
        expect(mine == 0b10 && other == 0 && SliceBurstSlot.ReadyOf(ref block, 0) == 0 && SliceBurstSlot.ReadyOf(ref block, 6) == 0xFF && SliceBurstSlot.ReadyOf(ref block, 4) == 0,
            "the worker publishes a burst's cached slices with its version: another burst's never count");

        var engine = SourceProbe.Src("Services", "GpuPreviewEngine.SlicePreview.cs");
        var draw = SourceProbe.Member(engine, "private void DrawSliceStrip(");
        expect(draw.Contains("if ((mask & (1 << i)) == 0)", StringComparison.Ordinal) && draw.Contains("scene.ActiveLayerCount = layers;", StringComparison.Ordinal)
               && SourceProbe.Member(engine, "private void PostSlices(").Contains("SliceCoreMask(", StringComparison.Ordinal)
               && SourceProbe.Member(engine, "private void AdvanceSlices(").Contains("PostBurst(ask, all)", StringComparison.Ordinal),
            "the strip scene holds only cached slots (the worker never waits); the core is posted first and every slot after it");
        var turn = SourceProbe.Member(SourceProbe.Src("Compositor", "CompositorWorker.SlicePreview.cs"), "private static void SliceBurstTurn(");
        expect(SourceProbe.InOrder(turn, "decoders.HasExact(", "SliceBurstSlot.PublishReady(ref control, _slice.Version, ready);", "Volatile.Write(ref control.SliceBurstDone, _slice.Version);")
               && SourceProbe.Member(engine, "partial void SliceBurstTurn(bool playing)").Contains("_client.SliceBurstReady(_sliceVersion)", StringComparison.Ordinal),
            "the worker publishes each cached slice before the whole burst's answer; the pump reads them every turn");

        // Review F14
        expect(SourceProbe.InOrder(SourceProbe.Member(engine, "private void AdvanceSlices("), "var version = PostBurst(ask, all);", "if (version > 0)",
                   "(_sliceStage, _sliceVersion, _sliceBurstMask) = (2, version, all);", "++_sliceTries >= SliceStripTries", "Volatile.Write(ref _sliceFailed, ask.Ticket);"),
            "every slot is posted (stage 2) only once that post took; one that did not is tried again, then the ribbon is told");
    }

    // ----- rebar-60b3-gpu-upload -----

    private const long Mb = 1L << 20, Gb = 1L << 30;

    private static void GpuUpload(Action<bool, string> expect)
    {
        expect(Dx12Device.GpuUploadBudgetFor(false, false, false, 8 * Gb) == 0 && Dx12Device.GpuUploadBudgetFor(true, true, false, 8 * Gb) == 0
               && Dx12Device.GpuUploadBudgetFor(true, false, true, 8 * Gb) == 0 && Dx12Device.GpuUploadBudgetFor(true, false, false, 0) == 0,
            "no GPU_UPLOAD without the heap, on unified memory, on WARP or with no VRAM");
        expect(Dx12Device.GpuUploadBudgetFor(true, false, false, 4 * Gb) == 64 * Mb && Dx12Device.GpuUploadBudgetFor(true, false, false, 2 * Gb) == 64 * Mb
               && Dx12Device.GpuUploadBudgetFor(true, false, false, 512 * Mb) == 32 * Mb,
            "a card of 4 GB or less keeps at most 64 MB (VRAM / 16 on smaller ones)");
        expect(Dx12Device.GpuUploadBudgetFor(true, false, false, 24 * Gb) == 256 * Mb && Dx12Device.GpuUploadBudgetFor(true, false, false, 8 * Gb) == 256 * Mb
               && Dx12Device.GpuUploadBudgetFor(true, false, false, 6 * Gb) == 192 * Mb,
            "a big card keeps min(256 MB, VRAM / 32)");
        expect(Dx12StagingPool.SizeOf(1) == 64 << 10 && Dx12StagingPool.SizeOf(64 << 10) == 64 << 10 && Dx12StagingPool.SizeOf((64 << 10) + 1) == 128 << 10
               && Dx12StagingPool.SizeOf(100 << 10) == 128 << 10,
            "staging leases come in 64 KB steps (64 KB at least)");

        // Review F11 / F12 / F10.
        expect(Dx12Device.GpuUploadCharge(0) == 0 && Dx12Device.GpuUploadCharge(1) == 64 << 10 && Dx12Device.GpuUploadCharge(64 << 10) == 64 << 10
               && Dx12Device.GpuUploadCharge((64 << 10) + 1) == 128 << 10,
            "GPU_UPLOAD is charged as committed: each buffer rounded up to 64 KB, returned the same");
        expect(Dx12UploadRing.GrowthFor(64 * Mb, 1, 96 * Mb) == 96 * Mb && Dx12UploadRing.GrowthFor(32 * Mb, 64 * Mb, 64 * Mb) == 64 * Mb
               && Dx12UploadRing.GrowthFor(64 * Mb, 1, 64 * Mb) == 0 && Dx12UploadRing.GrowthFor(1 * Mb, 3 * Mb + 1, 64 * Mb) == 3 * Mb + (64 << 10)
               && Dx12UploadRing.GrowthFor(1 * Mb, 65 * Mb, 64 * Mb) == 0,
            "a ring grows by doubling clamped to its cap (64 to 96 MB on a 6 GB card), to exactly the cap for a slice that size, never past it");
        expect(RowsRefused(16, 4, 4, 4, 1, 4, 4, 1) == null && RowsRefused(15, 4, 4, 4, 1, 4, 4, 1) == typeof(ArgumentException)
               && RowsRefused(16, 4, 4, 3, 1, 4, 4, 1) == typeof(ArgumentOutOfRangeException) && RowsRefused(32, 4, 4, 4, 2, 4, 4, 1) == typeof(ArgumentOutOfRangeException)
               && RowsRefused(16, 4, 3, 4, 1, 4, 4, 1) == typeof(ArgumentOutOfRangeException) && RowsRefused(16, 2, 4, 4, 1, 4, 4, 1) == typeof(ArgumentOutOfRangeException)
               && RowsRefused(64, 8, 8, 4, 2, 4, 8, 2) == null && RowsRefused(63, 8, 8, 4, 2, 4, 8, 2) == typeof(ArgumentException),
            "a row upload covers its whole footprint (rows, slices, row size) from a source long enough, checked before a pooled lease is rented");

        using (var gpu = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = true, AllowWarp = true }))
        {
            var buffer = gpu.CreateUploadBuffer(4096, "golden upload", out var gpuUpload);
            var made = buffer != 0;
            gpu.ReleaseUploadBuffer(ref buffer, 4096, gpuUpload);
            expect(gpu.GpuUploadBudget == 0 && !gpu.Upload.IsGpuUpload && made && !gpuUpload && buffer == 0 && gpu.GpuUploadInUse == 0 && !gpu.TryReserveGpuUpload(4096),
                "on WARP the budget is 0: the ring and every upload buffer are UPLOAD, silently");

            var capacity = gpu.Upload.Capacity;
            var slice = gpu.Upload.Allocate(capacity + (1UL << 20));
            expect(gpu.Upload.Growths >= 1 && gpu.Upload.Capacity >= capacity + (1UL << 20) && slice.Size == capacity + (1UL << 20) && gpu.Upload.Capacity <= gpu.Upload.MostCapacity,
                "a frame larger than the upload ring grows it (doubling, within its cap) instead of throwing");
            var most = gpu.Upload.MostCapacity;
            var whole = gpu.Upload.Allocate(most);
            expect(whole.Size == most && gpu.Upload.Capacity == most, "an upload exactly the ring's cap grows it to the cap (no padding past it) instead of throwing");

            var lease = gpu.Staging.Rent(100 << 10, "golden staging");
            var fresh = lease.Bytes == 128 << 10 && !lease.GpuUpload && lease.Buffer != 0;
            gpu.Staging.Return(lease, null, 0);
            var idle = gpu.Staging.IdleBytes == 128 << 10;
            var again = gpu.Staging.Rent(70 << 10, "golden staging");
            expect(fresh && idle && ReferenceEquals(again, lease) && gpu.Staging.IdleBytes == 0,
                "a staging lease comes back with its copy's fence and is reused once that fence passes; idle leases are counted");

            // Review F17: a lease returned against an unsignaled fence is not handed out again until that fence passes.
            using (var fence = Dx12Fence.Create(gpu.Device))
            {
                gpu.Staging.Return(again, fence, 1);
                var busy = gpu.Staging.Rent(100 << 10, "golden staging");
                var distinct = !ReferenceEquals(busy, again) && busy.Buffer != again.Buffer;
                gpu.Staging.Return(busy, null, 0);
                fence.SignalFromCpu(1);
                var reused = gpu.Staging.Rent(100 << 10, "golden staging");
                var second = gpu.Staging.Rent(100 << 10, "golden staging");
                expect(distinct && (ReferenceEquals(reused, again) || ReferenceEquals(second, again)),
                    "a lease in flight (fence unsignaled) is never rented again; once its fence passes it is reused");
                gpu.Staging.Return(reused, null, 0);
                gpu.Staging.Return(second, null, 0);
            }
        }

        var decoder = SourceProbe.Src("Compositor", "D3D12VideoDecoder.cs");
        var streamer = SourceProbe.Src("Compositor", "DirectStorage", "Dx12Streamer.cs");
        var ring = SourceProbe.Src("Compositor", "D3D12", "Dx12UploadRing.cs");
        expect(decoder.Contains("scratch.CopyTo(new Span<byte>(data, (int)size));", StringComparison.Ordinal) && !decoder.Contains("data[at + 2] = 1;", StringComparison.Ordinal)
               && streamer.Contains("GpuPackStore.Decompress(stored, inflated)", StringComparison.Ordinal) && !streamer.Contains("GpuPackStore.Decompress(stored, payload)", StringComparison.Ordinal)
               && ring.Contains("Buffer.MemoryCopy(scratch, slice.Cpu, size, size);", StringComparison.Ordinal),
            "write-combined memory is written once from cached scratch: bitstreams assembled before one copy, GDeflate inflated before the burst, constants copied as whole lines");
        expect(SourceProbe.Src("Services", "Gpu", "GpuResourceBroker.cs").Contains("packHash: baked.Packed ? slot.Hash : 0", StringComparison.Ordinal),
            "a packed bake names its pack, so the worker streams it to VRAM (DirectStorage restored)");

        // Review F9.
        var copy = SourceProbe.Member(streamer, "private bool CopyFromPack(");
        expect(SourceProbe.InOrder(copy, "var lease = _gpu.Staging.Rent(", "GpuPackStore.Decompress(stored, inflated)", "lock (_gate)", "if (_disposed)", "_copyList.Submit();",
                   "(texture.Staging, texture.StagingPool, texture.FenceValue, texture.Fence) = (lease, _gpu.Staging, value, _gpu.Copy.Fence);", "finally", "if (!submitted)",
                   "_gpu.Staging.Return(lease, null, 0);")
               && !copy.Contains("(texture.Staging, texture.StagingPool) = (lease, _gpu.Staging);", StringComparison.Ordinal),
            "a streamed pack's staging lease stays its copy's until submitted (then the texture's, with the copy's fence, under the teardown lock); a copy that gives up returns it");

        // Review A1-3.
        expect(SourceProbe.InOrder(copy, "value = _copyList.Submit();", "catch (Exception) when (!_copyList.IsRecording)", "_inFlight.Remove(texture);",
                   "_quarantine.Add((texture, lease, ulong.MaxValue));", "submitted = true;", "throw;")
               && SourceProbe.InOrder(SourceProbe.Member(streamer, "public void Poll("), "ReleaseQuarantined(0);", "lock (_gate)")
               && SourceProbe.InOrder(streamer, "public void Publish(ref ControlBlock control)", "public void Dispose()", "if (ReleaseQuarantined(2000))", "_copyList?.Dispose();"),
            "a copy whose list ran but whose signal failed keeps its lease and destination in quarantine until a later signal on the copy queue passes or the device is gone");

        // Review F8.
        var segmentation = SourceProbe.Repo("tools", "AiWorker", "SegmentationHandler.cs");
        var embed = SourceProbe.Member(segmentation, "private AiJobStatus Embed(");
        var inVram = SourceProbe.Member(segmentation, "private Embedding? EmbedInVram(");
        var endpoint = SourceProbe.Member(SourceProbe.Src("Compositor", "AiBridge", "AiTensorBridge.cs"), "public bool ReadOnQueue(");
        expect(SourceProbe.InOrder(embed, "context.Ring(job.Flags, new AiRingLayout(w, h))", "_cache.FindIndex(", "ring.ReadOnQueue(frame, RingFrameHandler.PackedWithinMilliseconds, null)",
                   "Bindable(encoder, decoder)", "EmbedInVram(", "ReadPacked(")
               && SourceProbe.InOrder(inVram, "ring.ReadOnQueue(frame", "Dx12Passes.Dispatch(gpu, list, SamInput", "D3D12.HeapTypeDefault", "OrtSession.Wrap(buffer, shape, type)", "encoder.RunBound(")
               && SourceProbe.Member(segmentation, "private AiJobStatus Decode(").Contains("decoder.RunBound(CollectionsMarshal.AsSpan(bound), inputs)", StringComparison.Ordinal)
               && SourceProbe.InOrder(endpoint, "!Holds(frame)", "if (read is not null)", "_queue.GpuWait(_input, frame);", "_queue.WaitIdle(timeoutMilliseconds)",
                   "_stamps.Frame(AiRingLayout.SlotOf(frame)) != frame", "AiTensorBridge.Signal(_queue, _output, frame);"),
            "a Smart Lasso still already embedded only acknowledges its ring frame; a new one is made in VRAM, its embedding kept in DEFAULT buffers the encoder and decoder bind");

        // Review A1-1.
        expect(SourceProbe.InOrder(inVram, "InputWritten(RingFrameHandler.PackedWithinMilliseconds)", "ring.ReadOnQueue(frame", "finally", "_inputWrite = ring.RetainQueuePosition();", "if (!read)")
               && SourceProbe.InOrder(segmentation, "private OrtSession Session(", "public void Dispose()", "queue.WaitIdle(2000)", "InputWritten(2000)",
                   "Dx12Passes.FreeRawBuffer(gpu, ref _input, ref _inputUav);")
               && SourceProbe.Member(SourceProbe.Src("Compositor", "AiBridge", "AiTensorBridge.cs"), "public (nint Fence, ulong Value) RetainQueuePosition(").Contains("Com.AddRef(fence);", StringComparison.Ordinal),
            "the encoder's input is written again or freed only once the ring queue that last wrote it has passed that write (a timed-out read keeps it)");
        expect(SamInputError() < 1e-4f, "CSAiSamInput writes SAM's square in VRAM as the CPU path would: nearest samples scaled, normalised, zero-padded");
    }

    private static Type? RowsRefused(long length, int pitch, int rowBytes, int rows, int slices, uint footprintRows, ulong rowSize, uint depth)
    {
        try
        {
            GpuFrame.CheckRows(length, pitch, rowBytes, rows, slices, footprintRows, rowSize, depth);
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.GetType();
        }
    }

    // Review F8: CSAiSamInput on WARP (an 8 x 6 still into a 64-square at scale 8) against SegmentationHandler's CPU sampling and normalisation.
    private static unsafe float SamInputError()
    {
        const int w = 8, h = 6, side = 64;
        const double scale = (double)side / w;
        var (rw, rh) = (Math.Min(side, (int)Math.Round(w * scale)), Math.Min(side, (int)Math.Round(h * scale)));
        var planes = new Half[3 * w * h];
        for (var i = 0; i < planes.Length; i++)
            planes[i] = (Half)(i * 37 % 101 / 100f);
        using var gpu = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = true, AllowWarp = true });
        if (!Dx12Passes.Supported(gpu))
            return 0;
        const ulong bytes = 3UL * side * side * 4;
        var (slot, slotUav) = Dx12Passes.RawBuffer(gpu, (ulong)planes.Length * 2, "golden SAM slot");
        var (output, outputUav) = Dx12Passes.RawBuffer(gpu, bytes, "golden SAM input");
        nint readback = 0;
        try
        {
            Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateCopyDest, null, out readback), "readback");
            using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden SAM input");
            list.Begin();
            var upload = gpu.Upload.Upload<Half>(planes, 16);
            list.Buffer(slot, Dx12Usage.Common, Dx12Usage.CopyDest);
            list.CopyBuffer(slot, 0, upload.Resource, upload.Offset, (ulong)planes.Length * 2);
            list.Buffer(slot, Dx12Usage.CopyDest, Dx12Usage.ComputeUnorderedAccess);
            list.Buffer(output, Dx12Usage.Common, Dx12Usage.ComputeUnorderedAccess);
            var draw = Dx12DrawIndices.Of(slotUav, outputUav, w, h);
            draw.Values = new Float4((float)(1 / scale), 0, 0, 0);
            (draw.MoreX, draw.MoreY, draw.MoreZ) = ((uint)side, (uint)rw, (uint)rh);
            Dx12Passes.Dispatch(gpu, list, "CSAiSamInput", draw, 0, side / 8, side / 8);
            list.Buffer(output, Dx12Usage.ComputeUnorderedAccess, Dx12Usage.CopySource);
            list.CopyBuffer(readback, 0, output, 0, bytes);
            if (!gpu.Graphics.Fence.Wait(list.Submit(), 5000))
                return float.MaxValue;
            Com.Check(new D3D12ResourceRef(readback).Map(writeOnly: false, out var data), "Map (golden SAM input)");
            try
            {
                var got = (float*)data;
                float[] mean = [123.675f, 116.28f, 103.53f], deviation = [58.395f, 57.12f, 57.375f];
                var worst = 0f;
                for (var c = 0; c < 3; c++)
                {
                    for (var ty = 0; ty < side; ty++)
                    {
                        for (var tx = 0; tx < side; tx++)
                        {
                            var expected = 0f;
                            if (tx < rw && ty < rh)
                            {
                                var (sx, sy) = (Math.Clamp((int)((tx + 0.5) / scale), 0, w - 1), Math.Clamp((int)((ty + 0.5) / scale), 0, h - 1));
                                expected = (Math.Clamp((float)planes[c * w * h + sy * w + sx] * 255f, 0, 255) - mean[c]) / deviation[c];
                            }

                            worst = Math.Max(worst, Math.Abs(got[c * side * side + ty * side + tx] - expected));
                        }
                    }
                }

                return worst;
            }
            finally
            {
                new D3D12ResourceRef(readback).Unmap();
            }
        }
        finally
        {
            Com.Release(ref readback);
            Dx12Passes.FreeRawBuffer(gpu, ref output, ref outputUav);
            Dx12Passes.FreeRawBuffer(gpu, ref slot, ref slotUav);
        }
    }

    // ----- barriers-60b3-passes -----

    // A 16-byte kernel buffer on WARP: every word cleared to 7, then Dx12Passes.Reset with the sparse over's runs; its four words read back.
    private static unsafe uint[] ResetWords()
    {
        using var gpu = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = true, AllowWarp = true });
        var (buffer, uav) = Dx12Passes.RawBuffer(gpu, 16, "golden reset");
        nint readback = 0;
        try
        {
            using var fill = new Dx12ClearViews(gpu, buffer, (0, 4, 7));
            using var arguments = new Dx12ClearViews(gpu, buffer, (0, 1, 0), (1, 2, 1));
            Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(256), D3D12.StateCopyDest, null, out readback), "readback");
            using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden reset");
            list.Begin();
            list.Buffer(buffer, Dx12Usage.Common, Dx12Usage.UnorderedAccess);
            fill.Clear(list);
            list.Buffer(buffer, Dx12Usage.UnorderedAccess, Dx12Usage.Common);
            Dx12Passes.Reset(list, arguments);
            list.Buffer(buffer, Dx12Usage.UnorderedAccess, Dx12Usage.CopySource);
            list.CopyBuffer(readback, 0, buffer, 0, 16);
            if (!gpu.Graphics.Fence.Wait(list.Submit(), 5000))
                return [];
            Com.Check(new D3D12ResourceRef(readback).Map(writeOnly: false, out var data), "Map (golden reset)");
            var at = (uint*)data;
            uint[] words = [at[0], at[1], at[2], at[3]];
            new D3D12ResourceRef(readback).Unmap();
            return words;
        }
        finally
        {
            Com.Release(ref readback);
            Dx12Passes.FreeRawBuffer(gpu, ref buffer, ref uav);
        }
    }

    // Review F16 / A1-2: the buffer barriers recorded on WARP (enhanced barriers there; a legacy device records none to read). Scoped: a
    // bracketed kernel buffer's reset and compute use sync only those stages. Kept: COMMON's full scope for a buffer a copy touched first in
    // the list (bracketed or not) and for one whose caller does not bracket its uses.
    private static (bool Scoped, bool Kept) BufferBarriers()
    {
        using var gpu = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = true, AllowWarp = true });
        if (!gpu.Capabilities.EnhancedBarriers)
            return (true, true);
        var buffers = new (nint Buffer, uint Uav)[4];
        try
        {
            for (var i = 0; i < buffers.Length; i++)
                buffers[i] = Dx12Passes.RawBuffer(gpu, 16, "golden barriers");
            var (kernel, copied, source, unbracketed) = (buffers[0].Buffer, buffers[1].Buffer, buffers[2].Buffer, buffers[3].Buffer);
            using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden barriers");
            list.Begin();
            list.Buffer(kernel, Dx12Usage.Common, Dx12Usage.ClearUnorderedAccess, bracketed: true);
            list.Buffer(kernel, Dx12Usage.ClearUnorderedAccess, Dx12Usage.ComputeUnorderedAccess);
            list.Buffer(kernel, Dx12Usage.ComputeUnorderedAccess, Dx12Usage.Common);
            list.Buffer(kernel, Dx12Usage.Common, Dx12Usage.ComputeUnorderedAccess, bracketed: true);
            var p = list.PendingBufferBarriers;
            var scoped = p.Length == 4
                         && p[0].SyncBefore == D3D12.SyncNone && p[0].AccessBefore == D3D12.AccessNoAccess && p[0].SyncAfter == D3D12.SyncClearUnorderedAccessView
                         && p[1].SyncBefore == D3D12.SyncClearUnorderedAccessView && p[1].SyncAfter == D3D12.SyncComputeShading
                         && p[2].SyncBefore == D3D12.SyncComputeShading && p[3].SyncBefore == D3D12.SyncAll && p[3].SyncAfter == D3D12.SyncComputeShading;
            list.CopyBuffer(copied, 0, source, 0, 16);
            list.Buffer(copied, Dx12Usage.Common, Dx12Usage.ComputeUnorderedAccess, bracketed: true);
            list.Buffer(unbracketed, Dx12Usage.Common, Dx12Usage.ComputeUnorderedAccess);
            p = list.PendingBufferBarriers;
            var kept = p.Length == 2 && p[0].SyncBefore == D3D12.SyncAll && p[0].AccessBefore == D3D12.AccessCommon && p[1].SyncBefore == D3D12.SyncAll
                       && p[1].AccessBefore == D3D12.AccessCommon;
            var finished = gpu.Graphics.Fence.Wait(list.Submit(), 5000);
            return (finished && scoped, finished && kept);
        }
        finally
        {
            for (var i = 0; i < buffers.Length; i++)
                Dx12Passes.FreeRawBuffer(gpu, ref buffers[i].Buffer, ref buffers[i].Uav);
        }
    }

    private static void BarriersAndPasses(Action<bool, string> expect)
    {
        var blended = Enum.GetValues<Dx12Passes.Blend>().First(b => b != Dx12Passes.Blend.None);
        expect(Dx12Passes.BeginAccess(true, Dx12Passes.Blend.None, (0, 0, 100, 50), 100, 50) == D3D12.RenderPassBeginDiscard
               && Dx12Passes.BeginAccess(true, blended, (0, 0, 100, 50), 100, 50) == D3D12.RenderPassBeginPreserve
               && Dx12Passes.BeginAccess(true, Dx12Passes.Blend.None, (0, 0, 99, 50), 100, 50) == D3D12.RenderPassBeginPreserve
               && Dx12Passes.BeginAccess(false, Dx12Passes.Blend.None, (0, 0, 100, 50), 100, 50) == D3D12.RenderPassBeginPreserve,
            "DISCARD only for an unblended draw over the whole target; blended, scissored or quad draws preserve it");
        expect(SourceProbe.Src("Services", "Gpu", "GpuFrame.cs").Contains("Dx12Passes.BeginAccess(vertex == \"VSFull\"", StringComparison.Ordinal),
            "GpuFrame.Draw asks for DISCARD only for its full-screen triangle");

        var list = SourceProbe.Src("Compositor", "D3D12", "Dx12CommandList.cs");
        expect(list.Contains("_touched.Add(resource) && before == Dx12Usage.Common && !commonLayout", StringComparison.Ordinal) && list.Contains("_touched.Clear();", StringComparison.Ordinal),
            "a texture's first barrier out of COMMON in a list waits for nothing; the set clears with each list");
        // Review F2: the reset's result on a device (a buffer of 7s reset as the sparse over's arguments are), and its ClearUnorderedAccessViewUint path.
        var words = ResetWords();
        var passes = SourceProbe.Src("Compositor", "Shaders", "Dx12", "Dx12Passes.cs");
        var reset = SourceProbe.Member(passes, "internal static void Reset(");
        expect(words is [0, 1, 1, 7] && reset.Contains("views.Clear(list);", StringComparison.Ordinal) && !reset.Contains("WriteBufferImmediate", StringComparison.Ordinal),
            "tiny resets clear in place (ClearUnorderedAccessViewUint): the indirect count to 0, Y and Z to 1, nothing past them");

        // Review F16 / F15.
        var barriers = BufferBarriers();
        var (computeSync, computeAccess, computeLayout) = Dx12Usages.Enhanced(Dx12Usage.ComputeUnorderedAccess);
        var (clearSync, clearAccess, _) = Dx12Usages.Enhanced(Dx12Usage.ClearUnorderedAccess);
        expect(computeSync == D3D12.SyncComputeShading && computeAccess == D3D12.AccessUnorderedAccess && computeLayout == D3D12.LayoutUnorderedAccess
               && clearSync == D3D12.SyncClearUnorderedAccessView && clearAccess == D3D12.AccessUnorderedAccess
               && Dx12Usages.Legacy(Dx12Usage.ComputeUnorderedAccess) == D3D12.StateUnorderedAccess && Dx12Usages.Legacy(Dx12Usage.ClearUnorderedAccess) == D3D12.StateUnorderedAccess
               && reset.Contains("Dx12Usage.ClearUnorderedAccess, Dx12Usage.ComputeUnorderedAccess", StringComparison.Ordinal) && barriers.Scoped,
            "a kernel buffer's first barrier out of COMMON waits for nothing; its reset and compute uses sync only the clear and compute stages");

        // Review A1-2.
        expect(barriers.Kept && reset.Contains("Dx12Usage.Common, Dx12Usage.ClearUnorderedAccess, bracketed: true", StringComparison.Ordinal)
               && passes.Contains("list.Buffer(buffer, Dx12Usage.Common, usage, bracketed: true)", StringComparison.Ordinal)
               && SourceProbe.InOrder(SourceProbe.Member(list, "public void CopyBuffer("), "Touch(destination, source);", "CopyBufferRegion("),
            "only a caller that brackets every use of a buffer skips its first COMMON wait; a buffer a copy touched first, or one unbracketed, keeps the full scope");
        expect(SourceProbe.InOrder(SourceProbe.Member(passes, "private void Ensure(int tiles)"), "Dx12Passes.RawBuffer(_gpu, 16", "new Dx12ClearViews(_gpu, arguments", "catch",
                   "Com.Release(ref signature);", "(_signature, _arguments, _argumentsUav, _argumentsClear) = (signature, arguments, argumentsUav, clear);")
               && SourceProbe.InOrder(SourceProbe.Member(passes, "public Dx12ClearViews(Dx12Device gpu"), "_slots[i] = gpu.Descriptors.AllocatePersistent();", "made++;", "catch",
                   "gpu.Descriptors.FreePersistent(_slots[i]);", "Com.Release(ref _heap);", "throw;"),
            "the sparse over's signature, arguments and clear views are published together once all exist; clear views short of a slot give back those taken and their heap");

        expect(SceneRenderer.FrameScissor((10.5f, 20.25f, 100f, 50f), 1920, 1080) == (10, 20, 111, 71) && SceneRenderer.FrameScissor((-5f, -5f, 3000f, 3000f), 1920, 1080) == (0, 0, 1920, 1080),
            "the letterboxed sparse over is bounded by the picture's scissor (whole pixels, on the output)");

        var config = new LoopbackConfig(Guid.Empty, 1920, 1080, 60, 0, 8000, 23);
        expect(ExportLoopbackPreview.TuningOnly(config, config with { BitrateKbps = 12000 }) && ExportLoopbackPreview.TuningOnly(config, config with { QualityVsSpeed = 10, SoftwareArguments = "-crf 18" })
               && !ExportLoopbackPreview.TuningOnly(config, config) && !ExportLoopbackPreview.TuningOnly(config, config with { Width = 1280 })
               && !ExportLoopbackPreview.TuningOnly(config, config with { TenBit = true }) && !ExportLoopbackPreview.TuningOnly(config, config with { Family = 2 })
               && ExportLoopbackPreview.ReconfigureRestMs == 250,
            "while playing, only tuning changes wait 250 ms to reopen the encoder; size, 10-bit or encoder family apply at once");
    }
}
