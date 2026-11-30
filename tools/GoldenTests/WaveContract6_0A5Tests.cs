using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Models.Effects;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A5 Wave 0 executable contract (review 6.0A3 B2, B4, C: live fused kernels, the async export readback ring, worker-owned
/// DirectComposition presentation, fullscreen VRR, HDR output transforms and hardware motion estimation). Runtime lines check the frozen
/// spine (FusedKernels, LookFusion, ReadbackRingLayout / ReadbackRingControl, PresentPolicy, OutputTransforms, NextGenControl); source lines
/// encode each item's acceptance invariant. Lines marked "Wave 1" or "glue" read code Wave 0 does not own and stay red until it lands.
/// </summary>
public static class WaveContract6_0A5Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("wave-contract-6-0a5-b2-fused-policy", "# B2: the fused-kernel set (device, HANDPEG_FUSED_KERNELS) and look runs in the kernel's fixed stage order.", B2Policy);
        yield return GoldenKit.Case("wave-contract-6-0a5-b2-live-wiring", "# Wave 1 (B2): Look.hlsl fixes; Look, Spatial, SPD Glow and SparseOver drawn live behind parity goldens.", B2Wiring);
        yield return GoldenKit.Case("wave-contract-6-0a5-b4-readback-ring", "# B4: a 2-deep readback ring at D3D12 pitch and placement; its control words publish a slot whole.", B4Ring);
        yield return GoldenKit.Case("wave-contract-6-0a5-b4-async-export", "# Wave 1 (B4): no GPU drain per export frame; direct GPU copy into the section (OpenExistingHeapFromFileMapping).", B4Async);
        yield return GoldenKit.Case("wave-contract-6-0a5-c-present-policy", "# C: tearing only in fullscreen VRR, swap-chain colors, PSFinal transforms, HDR export by project ColorSpace.", CPolicy);
        yield return GoldenKit.Case("wave-contract-6-0a5-c-control-space", "# 6.0A5 control words in free control space: no ControlBlock field or slot fence overlaps them; each round-trips.", ControlSpace);
        yield return GoldenKit.Case("wave-contract-6-0a5-c-wiring", "# Wave 1 (C): worker DComp swap chain, SetColorSpace1, EstimateMotion, breadcrumbs and capability fallbacks.", CWiring);
    }

    // ----- B2 -----

    private static void B2Policy(Action<bool, string> expect)
    {
        expect(FusedKernels.Parse(null) == FusedKernel.All && FusedKernels.Parse("") == FusedKernel.All && FusedKernels.Parse(" All ") == FusedKernel.All,
            "unset or 'all': every fused kernel the device runs");
        expect(FusedKernels.Parse("0") == FusedKernel.None && FusedKernels.Parse("none") == FusedKernel.None && FusedKernels.Parse("OFF") == FusedKernel.None,
            "'0', 'none', 'off': the ported passes only (the parity golden's other side)");
        expect(FusedKernels.Parse("look, Spatial") == (FusedKernel.Look | FusedKernel.Spatial) && FusedKernels.Parse("glow,sparse,bogus") == (FusedKernel.SpdGlow | FusedKernel.SparseOver),
            "a comma list picks kernels (case-insensitive, unknown names ignored)");
        expect(FusedKernels.Resolve(null, null) == FusedKernel.None, "no D3D12 device: no fused kernel");
        expect(FusedKernels.Capabilities(FusedKernel.All) == (NextGenCapability.FusedLook | NextGenCapability.FusedSpatial | NextGenCapability.FusedSpdGlow | NextGenCapability.FusedSparseOver)
               && FusedKernels.Capabilities(FusedKernel.None) == NextGenCapability.None, "each kernel publishes its capability bit");

        static GpuEffectPacket P(GpuShaderSlot slot, float p5 = 0) => new(slot, 0.5f, 0, 0, 0, 0, p5, 0, 0);
        expect(LookFusion.Plan([P(GpuShaderSlot.ColorGrade), P(GpuShaderSlot.Lut3D), P(GpuShaderSlot.ToneCurve)], 0, out var three) == 3
               && three == (LookStage.Grade | LookStage.Lut | LookStage.Curve), "Grade, LUT and Curve in order: one dispatch for three packets");
        expect(LookFusion.Plan([P(GpuShaderSlot.Lut3D), P(GpuShaderSlot.ColorGrade)], 0, out _) == 0, "out of the kernel's order: no fusion (fusing never reorders a stack)");
        expect(LookFusion.Plan([P(GpuShaderSlot.ColorGrade)], 0, out _) == 0 && LookFusion.Plan([P(GpuShaderSlot.ColorGrade), P(GpuShaderSlot.ColorGrade)], 0, out _) == 0,
            "a lone stage, or a stage repeated, keeps its ported pass");
        expect(LookFusion.Plan([P(GpuShaderSlot.ChromaKey), P(GpuShaderSlot.Vignette)], 0, out var keyed) == 2 && keyed == (LookStage.Key | LookStage.Vignette),
            "a key before a vignette fuses: the kernel keys the clean source");
        expect(LookFusion.Plan([P(GpuShaderSlot.Vignette), P(GpuShaderSlot.ChromaKey)], 0, out _) == 0, "a key after a vignette does not (it keys the darkened picture)");
        expect(LookFusion.Plan([P(GpuShaderSlot.ColorGrade), P(GpuShaderSlot.ChromaKey, p5: 0.3f)], 0, out _) == 0, "a key with despill, choke or smooth keeps its passes");
        expect(LookFusion.Plan([P(GpuShaderSlot.Flip), P(GpuShaderSlot.ColorGrade), P(GpuShaderSlot.Vignette), P(GpuShaderSlot.Denoise)], 1, out var mid) == 2
               && mid == (LookStage.Grade | LookStage.Vignette), "a run starts at its index and ends at the first packet the kernel cannot take");

        var renderer = Source("Compositor", "SceneRenderer.cs");
        expect(Has(renderer, "TryFusedLook(layer, packets[..count], k, ref work, out var fused)") && Has(Body(renderer, "private GpuTexture RunEffect("), "FusedEffect(layer, packet, second, work)")
               && Has(renderer, "TrySparseOver(layer, work, box, rotation, ref constants)") && Has(renderer, "FusedKernels.Resolve(gpu.D3D12, Environment.GetEnvironmentVariable(FusedKernels.Variable))"),
            "SceneRenderer asks the B2 seams (look run, spatial / glow, sparse over), each gated by its Fused bit");
    }

    private static void B2Wiring(Action<bool, string> expect)
    {
        var look = Source("Compositor", "Shaders", "Dx12", "Look.hlsl");
        var (key, vignette, grain) = (look.IndexOf("(stages & LOOK_KEY)", StringComparison.Ordinal), look.IndexOf("(stages & LOOK_VIGNETTE)", StringComparison.Ordinal),
            look.IndexOf("(stages & LOOK_GRAIN)", StringComparison.Ordinal));
        expect(key >= 0 && vignette >= 0 && grain >= 0 && key < vignette && key < grain, "Wave 1: Look.hlsl measures the key on the clean source, before vignette and grain");
        expect(!Has(look, "ApplyGrain(c, id.xy"), "Wave 1: the grain cell is a source pixel, not an output pixel");
        expect(Regex.Matches(look, @"\bLOOK_TEN_BIT\b").Count >= 2, "Wave 1: Look.hlsl reads LOOK_TEN_BIT (not only defines it)");
        expect(!Has(look, "float3 result = saturate("), "Wave 1: linear / 10-bit output keeps HDR headroom (no saturate on the result)");

        var fused = Source("Compositor", "SceneRenderer.Fused.cs");
        expect(Has(fused, "LookFusion.Plan(") && Has(fused, "Dx12Passes.Look("), "Wave 1: a planned look run is one CSLook dispatch");
        expect(Has(fused, "Dx12Passes.Blur(") && Has(fused, "Dx12Passes.Sharpen(") && Has(fused, "Dx12Passes.CornerFeather("),
            "Wave 1: Box Blur, Sharpen and Corner Feather run the groupshared Spatial kernels");
        expect(Has(fused, "Dx12Passes.Glow(") && Has(fused, "Dx12Pyramid"), "Wave 1: Halation Glow runs over the SPD pyramid");
        expect(Has(fused, "Dx12SparseOver") && Has(fused, ".Composite("), "Wave 1: axis-aligned normal-blend composites cover only their tiles (TileCull / SparseOver)");
        expect(Has(Source("..", "tools", "GoldenTests", "GpuSceneDifferentialTests.cs"), "FusedKernels.Variable"),
            "Wave 1: gpu-scene-differential draws the scenes with the fused kernels on and off and holds them to parity");
    }

    // ----- B4 -----

    private static void B4Ring(Action<bool, string> expect)
    {
        expect(ReadbackRingLayout.Depth == 2, "two readback slots: the GPU fills one while the client reads the other");
        bool pitched = true, packed = true, sized = true;
        foreach (var (w, h) in new[] { (1920, 1080), (1280, 720), (720, 480), (3840, 2160), (321, 181), (16, 16), (7680, 4320) })
        {
            foreach (var format in new[] { ReadbackFormat.Bgra8, ReadbackFormat.Nv12, ReadbackFormat.P010 })
            {
                var direct = ReadbackRingLayout.Of(w, h, format, ReadbackDelivery.Direct);
                pitched &= direct.Pitch % ReadbackRingLayout.RowPitchAlignment == 0 && direct.Pitch >= direct.RowBytes && direct.SlotBytes % ReadbackRingLayout.SlotAlignment == 0
                           && direct.SlotBytes >= direct.FrameBytes && ReadbackRingLayout.SlotOffset(ReadbackRingLayout.Stride(ReadbackRingLayout.SectionBytes(direct)), 1) == direct.SlotBytes
                           && (!direct.Planar || (direct.ChromaOffset % ReadbackRingLayout.PlacementAlignment == 0 && direct.ChromaPitch % ReadbackRingLayout.RowPitchAlignment == 0
                                                  && direct.ChromaOffset >= (long)direct.Pitch * h && direct.ChromaPitch >= direct.ChromaRowBytes));
                var flat = ReadbackRingLayout.Of(w, h, format, ReadbackDelivery.Packed);
                var bytes = format switch
                {
                    ReadbackFormat.Bgra8 => (long)w * h * 4,
                    ReadbackFormat.Nv12 => CompositorProtocol.Nv12Bytes(w, h),
                    _ => CompositorProtocol.P010Bytes(w, h),
                };
                packed &= flat.FrameBytes == bytes && flat.Pitch == flat.RowBytes && (!flat.Planar || flat.ChromaOffset == (long)flat.RowBytes * h);
                var stride = ReadbackRingLayout.Stride(ReadbackRingLayout.SectionBytes(direct));
                sized &= ReadbackRingLayout.SectionBytes(direct) == 2 * direct.SlotBytes && ReadbackRingLayout.SectionBytes(direct) % 65536 == 0
                         && stride == direct.SlotBytes && ReadbackRingLayout.Fits(direct, stride) && ReadbackRingLayout.Fits(flat, stride);
            }
        }

        expect(pitched, "Direct slots: rows at 256-byte pitch, chroma at a 512-byte placement, each slot 64 KB-aligned and holding its frame");
        expect(packed, "Packed slots: exactly the pre-6.0A5 BGRA / NV12 / P010 frame bytes, rows packed");
        expect(sized, "the section holds both slots, a multiple of 64 KB; its stride (half, 64 KB down) holds the frame and its Packed fallback");

        // W0-FIX F1 / F2: per-slot layouts, a stride fixed per section generation, consumer acknowledgment and backpressure.
        var control = default(ControlBlock);
        var big = ReadbackRingLayout.Of(1920, 1080, ReadbackFormat.Nv12, ReadbackDelivery.Direct);
        var small = ReadbackRingLayout.Of(320, 180, ReadbackFormat.Bgra8, ReadbackDelivery.Packed);
        ReadbackRingControl.BeginGeneration(ref control, ReadbackRingLayout.SectionBytes(big));
        var latched = ReadbackRingControl.Stride(ref control);
        var first = ReadbackRingControl.TryClaim(ref control, big, 0, out var a) == ReadbackClaim.Claimed && ReadbackRingControl.Publish(ref control, a, big, 41);
        var second = ReadbackRingControl.TryClaim(ref control, small, 0, out var b) == ReadbackClaim.Claimed && b != a && ReadbackRingControl.Publish(ref control, b, small, 42);
        expect(first && second && latched == big.SlotBytes, "two frames of different layouts fill both slots of one generation (its stride latched from its capacity)");
        var older = ReadbackRingControl.TryFind(ref control, 41, out var olderSlot, out var olderLayout, out var olderOffset);
        var newer = ReadbackRingControl.TryFind(ref control, 42, out var newerSlot, out var newerLayout, out var newerOffset);
        expect(older && newer && olderSlot == a && newerSlot == b && olderLayout == big && newerLayout == small && olderOffset == latched * a && newerOffset == latched * b
               && ReadbackRingControl.Stride(ref control) == latched,
            "F1: each slot keeps its own layout and offset: publishing the newer frame changes nothing a reader of the older one uses");
        expect(!ReadbackRingControl.TryFind(ref control, 40, out _, out _, out _) && !ReadbackRingControl.TryFind(ref control, 0, out _, out _, out _)
               && control.ReadbackSequence == 0 && control.ReadbackRowBytes == 0 && control.ReadbackWidth == 0,
            "no slot for a sequence never published; ring frames leave the serial path's ReadbackSequence and size words alone");
        expect(ReadbackRingControl.TryClaim(ref control, big, 0, out _) == ReadbackClaim.Backpressure && ReadbackRingControl.TryFind(ref control, 41, out _, out _, out _),
            "F2: both slots unconsumed: backpressure, and no published frame is retracted or overwritten");
        ReadbackRingControl.Consume(ref control, 41);
        ReadbackRingControl.Consume(ref control, 40);
        var reused = ReadbackRingControl.TryClaim(ref control, big, 0, out var c) == ReadbackClaim.Claimed;
        expect(reused && c == a && ReadbackRingControl.ConsumedThrough(ref control) == 41 && !ReadbackRingControl.TryFind(ref control, 41, out _, out _, out _)
               && ReadbackRingControl.TryFind(ref control, 42, out _, out _, out _),
            "F2: an acknowledged slot is reused with its old sequence retracted before the copy; the unconsumed frame is kept; acknowledgment never goes back");
        expect(ReadbackRingControl.TryClaim(ref control, big, 1 << c, out _) == ReadbackClaim.Backpressure, "a slot being filled is never claimed twice");
        expect(ReadbackRingControl.TryClaim(ref control, ReadbackRingLayout.Of(3840, 2160, ReadbackFormat.Bgra8, ReadbackDelivery.Direct), 0, out _) == ReadbackClaim.DoesNotFit
               && !ReadbackRingControl.Publish(ref control, b, ReadbackRingLayout.Of(3840, 2160, ReadbackFormat.Bgra8, ReadbackDelivery.Direct), 43),
            "a frame larger than the generation's slot is never written past it");
        ReadbackRingControl.BeginGeneration(ref control, 0);
        expect(!ReadbackRingControl.TryFind(ref control, 42, out _, out _, out _) && ReadbackRingControl.TryClaim(ref control, small, 0, out _) == ReadbackClaim.DoesNotFit
               && ReadbackRingControl.ConsumedThrough(ref control) == 41, "a new section generation forgets every slot; the client's acknowledgment carries over");
        var ack = ReadbackRingControl.ConsumedOffset;
        expect(ack >= NextGenControl.SpaceStart && ack + 8 <= NextGenControl.SpaceEnd && ack % 8 == 0 && NextGenControl.Words.All(w => ack + 8 <= w.Offset || w.Offset + w.Size <= ack)
               && typeof(ControlBlock).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).All(f => f.Name == nameof(ControlBlock.NextGen) || OffsetOf(f) < 0 || OffsetOf(f) + SizeOf(f.FieldType) <= ack || ack + 8 <= OffsetOf(f))
               && ReadbackRingControl.DescriptorOffset(0) == NextGenControl.ReadbackPitch && ReadbackRingControl.DescriptorOffset(1) == NextGenControl.ReadbackChromaPitch,
            "the acknowledgment word sits in the 6.0A5 space clear of every other word and ControlBlock field; slot descriptors use the ring's own words");

        var worker = Source("Compositor", "CompositorWorker.cs");
        expect(Has(worker, "ReadBackRing(shared, gpu, renderer, output") && Has(worker, "DrainReadbacks(shared, gpu, wait: false)") && Has(worker, "DrainReadbacks(shared, gpu, wait: true)")
               && Has(worker, "ReadbacksInFlight ? ReadbackWaitMs(_ringDeferred, ArmReadbackWake(gpu), others)"), "the worker hands readbacks to the ring, drains it every turn and at teardown, and polls while copies fly");
    }

    private static void B4Async(Action<bool, string> expect)
    {
        var ring = Source("Compositor", "CompositorWorker.Readback.cs");
        var record = Body(ring, "private static bool ReadBackRing(");
        expect(record.Length > 0 && !Has(record, "ReadBack(shared") && !Has(record, "GpuFrame.Finish(") && Has(record, "ReadbackRingControl.TryClaim("),
            "Wave 1: a readback frame claims a slot (Backpressure defers it, never a wait), records its copy and returns (no GPU drain)");
        expect(Has(Body(ring, "private static void DrainReadbacks("), "ReadbackRingControl.Publish("), "Wave 1: DrainReadbacks publishes each slot once its copy fence passes");
        expect(Has(Body(Source("Compositor", "ReadbackRingEngine.cs"), "public bool Adopt("), "OpenExistingHeapFromFileMapping(d3d12,") && Has(record, "AdoptRing(shared, gpu)")
               && Has(Source("Compositor", "ReadbackRingEngine.cs"), "Delivery = _heap != 0 && PlaceSlots() ? ReadbackDelivery.Direct : ReadbackDelivery.Packed;"),
            "Wave 1: the client's section opens as a heap (ID3D12Device3::OpenExistingHeapFromFileMapping) for direct GPU copies, Packed where refused");
        expect(Has(ring, "NextGenCapability.HeapFromFileMapping"), "Wave 1: the direct path publishes its capability bit");
        var client = Source("Services", "CompositorClient.cs");
        expect(Has(client, "ReadbackRingControl.TryFind(") && Has(client, "ReadbackRingControl.Consume("),
            "Wave 1: the client reads the slot holding its sequence at that slot's layout, then acknowledges it");
    }

    // ----- C -----

    private static void CPolicy(Action<bool, string> expect)
    {
        var full = PresentRequest.Composition | PresentRequest.Fullscreen | PresentRequest.AllowTearing;
        expect(PresentPolicy.PresentArgs(full, tearingSupported: true) == (0u, PresentPolicy.PresentAllowTearing) && PresentPolicy.ModeFor(full, true) == PresentMode.CompositionTearing,
            "fullscreen with VRR allowed: sync interval 0 with DXGI_PRESENT_ALLOW_TEARING (content rate)");
        expect(PresentPolicy.PresentArgs(PresentRequest.Composition | PresentRequest.AllowTearing, true) == (1u, 0u) && PresentPolicy.PresentArgs(full, false) == (1u, 0u)
               && PresentPolicy.PresentArgs(PresentRequest.Composition | PresentRequest.Fullscreen, true) == (1u, 0u), "windowed, not allowed or unsupported: vsync, never tearing");
        expect(PresentPolicy.ModeFor(PresentRequest.Fullscreen | PresentRequest.AllowTearing, true) == PresentMode.EditorCopy && PresentPolicy.ModeFor(PresentRequest.Composition, true) == PresentMode.Composition,
            "no surface: the editor-side present path (the fallback)");
        expect(PresentPolicy.TearingByDefault && PresentPolicy.SwapChainFlags(true) == 2048 && PresentPolicy.SwapChainFlags(false) == 0,
            "VRR tearing is on by default in fullscreen (user decision); swap chains carry ALLOW_TEARING where supported");
        expect(PresentPolicy.ColorFor(true, false, true, true) == new SwapChainColor(87, 0, OutputTransform.SdrGamma) && PresentPolicy.ColorFor(false, true, true, true).Transform == OutputTransform.SdrGamma,
            "an SDR monitor, or HDR not allowed: BGRA8 sRGB");
        expect(PresentPolicy.ColorFor(true, true, true, true) == new SwapChainColor(10, 1, OutputTransform.ScRgbLinear)
               && PresentPolicy.ColorFor(true, true, false, true) == new SwapChainColor(24, 12, OutputTransform.Pq), "an HDR monitor: FP16 scRGB, else 10-bit HDR10 (SetColorSpace1)");
        var sdr = OutputTransforms.FinalConstants(OutputTarget.Sdr);
        expect(sdr.X == 0 && sdr.Y == 0 && sdr.Z == 0 && sdr.W == 0, "SDR leaves PSFinal's Params3 zero: the pre-6.0A5 output, bit for bit");
        var scrgb = OutputTransforms.FinalConstants(new OutputTarget(OutputTransform.ScRgbLinear, 240, 1000));
        var pq = OutputTransforms.FinalConstants(OutputTransforms.ForExport(ProjectColorSpace.HdrPq));
        expect(scrgb.X == 1 && Math.Abs(scrgb.Y - 3) < 1e-6 && scrgb.Z == 1000 && pq.X == 2 && Math.Abs(pq.Y - 0.0203f) < 1e-6, "scRGB white = SDR white / 80 nits; PQ white = 203 / 10,000");
        expect(OutputTransforms.ForExport(ProjectColorSpace.HdrPq).Transform == OutputTransform.Pq && OutputTransforms.ForExport(ProjectColorSpace.Hlg).Transform == OutputTransform.Hlg
               && OutputTransforms.ForExport(ProjectColorSpace.Sdr709) == OutputTarget.Sdr, "HDR (P010) export follows the project's ColorSpace, not the display (user decision)");
        var display = new DisplayState(true, 1200, 240);
        expect(OutputTransforms.ForDisplay(new SwapChainColor(10, 1, OutputTransform.ScRgbLinear), display) == new OutputTarget(OutputTransform.ScRgbLinear, 240, 1200)
               && OutputTransforms.ForDisplay(new SwapChainColor(87, 0, OutputTransform.SdrGamma), display) == OutputTarget.Sdr, "a player frame takes its swap chain's transform at the monitor's levels");
        expect(NativeCallNames.All.Count == 7 && NativeCallNames.All.Distinct().Count() == 7 && NativeCallNames.All.All(n => n.Contains("::", StringComparison.Ordinal)),
            "a breadcrumb name for each new native call (DecodeFrame1, EstimateMotion, CreateSwapChainForCompositionSurfaceHandle, SetColorSpace1, ...)");
        expect(MotionEstimation.BlockSize == 8 && MotionEstimation.SubPixels == 4 && MotionEstimation.ResolvedFormat == 38, "motion vectors per 8 x 8 block, quarter-pel, resolved to R16G16_SINT");
        var renderer = Source("Compositor", "SceneRenderer.cs");
        expect(Has(renderer, "constants.Params3 = OutputTransforms.FinalConstants(Output);") && Has(renderer, "HardwareFlowOf(frame, before, out gap) ?? FlowOf(frame, before, out gap)"),
            "PSFinal gets the frame's output transform; the motion field asks the hardware estimator first");
        var worker = Source("Compositor", "CompositorWorker.cs");
        expect(Has(worker, "renderer.Output = OutputTargetFor(shared, slot);") && Has(worker, "_ = PresentDirect(shared, gpu, renderer, output, width, height);")
               && Has(worker, "NextGenControl.ResetWorkerWords(ref control);") && Has(worker, "ProbePresent(gpu)"),
            "the worker sets each frame's transform, presents player frames on its own swap chain when bound, and probes after Frame 1");
    }

    private static void ControlSpace(Action<bool, string> expect)
    {
        var words = NextGenControl.Words;
        var fences = Enumerable.Range(0, CompositorProtocol.OutputRing).Select(OutputSlotFences.OffsetOf).ToArray();
        expect(NextGenControl.SpaceStart >= fences.Max() + 8 && NextGenControl.SpaceEnd <= 2044, "the words sit after the slot fences and before ScopesRequested (2044)");
        expect(words.All(w => w.Offset >= NextGenControl.SpaceStart && w.Offset + w.Size <= NextGenControl.SpaceEnd && w.Offset % w.Size == 0), "every word is aligned and inside the space");
        var clashes = new List<string>();
        for (var i = 0; i < words.Count; i++)
        {
            for (var j = i + 1; j < words.Count; j++)
            {
                if (words[i].Offset < words[j].Offset + words[j].Size && words[j].Offset < words[i].Offset + words[i].Size)
                    clashes.Add(words[i].Name + "/" + words[j].Name);
            }
        }

        foreach (var field in typeof(ControlBlock).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.Name == nameof(ControlBlock.NextGen))
                continue;
            var offset = OffsetOf(field);
            var size = SizeOf(field.FieldType);
            if (offset >= 0 && words.Any(w => offset < w.Offset + w.Size && w.Offset < offset + size))
                clashes.Add(field.Name);
        }

        expect(clashes.Count == 0, "no word overlaps another or a ControlBlock field" + (clashes.Count == 0 ? "" : ": " + string.Join(", ", clashes)));

        var control = default(ControlBlock);
        var alone = true;
        foreach (var (offset, size, _) in words)
        {
            if (size == 8)
                NextGenControl.Long(ref control, offset) = offset;
            else
                NextGenControl.Int(ref control, offset) = offset;
        }

        foreach (var (offset, size, _) in words)
            alone &= (size == 8 ? NextGenControl.Long(ref control, offset) : NextGenControl.Int(ref control, offset)) == offset;
        for (var i = 0; i < CompositorProtocol.OutputRing; i++)
            alone &= OutputSlotFences.Read(ref control, i) == 0;
        expect(alone && control.ScopesRequested == 0 && control.OutputWriteDetours == 0, "each word round-trips and touches no slot fence or other control field");

        control = default;
        NextGenControl.Publish(ref control, NextGenCapability.Tearing);
        NextGenControl.Publish(ref control, NextGenCapability.HdrScRgb | NextGenCapability.FusedLook);
        expect(NextGenControl.Found(ref control) == (NextGenCapability.Tearing | NextGenCapability.HdrScRgb | NextGenCapability.FusedLook), "capability bits accumulate (the probe and the decode lanes each add theirs)");
        NextGenControl.ResetWorkerWords(ref control);
        expect(NextGenControl.Found(ref control) == NextGenCapability.None && NextGenControl.Display(ref control).SdrWhiteNits == 80, "a starting worker clears its words; unknown SDR white is 80 nits");
        var threw = false;
        try
        {
            _ = NextGenControl.Int(ref control, 2044);
        }
        catch (ArgumentOutOfRangeException)
        {
            threw = true;
        }

        expect(threw, "an offset outside the space throws instead of writing another field");
    }

    // F3: every line reads code only (comments stripped) and, where a method owns the call, only that method's body, so a comment or an
    // inactive declaration elsewhere never satisfies it.
    private static void CWiring(Action<bool, string> expect)
    {
        var present = Code(Source("Compositor", "CompositorWorker.Present.cs"));
        var direct = Body(present, "private static bool PresentDirect(");
        var bind = Body(present, "private static bool BindSurface(");
        expect(Has(bind, "Dxgi.CreateSwapChainForCompositionSurfaceHandle(") && Has(direct, "NextGenControl.PresentSurface)") && Has(direct, "BindSurface(ref control, d3d12, surface, generation"),
            "Wave 1: the worker presents on its own swap chain made for the editor's composition surface handle");
        expect(Has(bind, "Dxgi.SetColorSpace(") && Has(bind, "PresentPolicy.ColorFor("), "Wave 1: an HDR monitor gets an FP16 scRGB / HDR10 swap chain (SetColorSpace1)");
        expect(Has(direct, "PresentPolicy.PresentArgs(") && Has(bind, "PresentPolicy.SwapChainFlags("), "Wave 1: fullscreen VRR presents tear at content rate");
        var dxgi = Code(Source("Services", "Gpu", "DxgiInterop.cs"));
        var chain = Body(dxgi, "public static nint CreateSwapChainForCompositionSurfaceHandle(");
        var colorSpace = Body(dxgi, "public static bool SetColorSpace(");
        expect(Has(dxgi, "IidFactoryMedia") && Has(chain, "IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle"), "Wave 1: DxgiInterop declares IDXGIFactoryMedia");
        var viewport = Code(Source("Services", "GpuViewport.cs"));
        expect(Has(Body(viewport, "private bool OfferSurface("), "NextGenControl.PresentSurface)") && Has(Body(viewport, "private bool? ComposedPresent("), "PresentMode.EditorCopy"),
            "Wave 1: the viewport hands the worker a composition surface and keeps the editor-side present as the fallback");
        expect(Has(Body(Code(Source("Compositor", "Shaders", "Core.hlsl")), "float4 PSFinal("), "Params3"), "Wave 1: PSFinal applies the output transform (Params3) to the linear canvas");
        expect(Has(Body(Code(Source("Compositor", "SceneRenderer.Motion.cs")), "private GpuTexture? HardwareFlowOf("), "NativeCallNames.EstimateMotion")
               && Has(Body(Code(Source("Compositor", "SceneRenderer.Interpolate.cs")), "private bool Interpolate("), "MotionFieldOf("),
            "Wave 1: Smooth Slow-Mo takes hardware optical flow (EstimateMotion) first");
        expect(Has(Body(Code(Source("Compositor", "SceneRenderer.Fx.cs")), "private bool MediaFlow("), "MotionFieldOf("), "glue: Motion Blur takes MotionFieldOf too");
        var all = Code(Concat("src", "*.cs", SearchOption.AllDirectories));
        expect(Has(Code(Source("Compositor", "D3D12VideoDecoder.cs")), "GpuNativeBreadcrumbs.EnterHot(NativeCallNames.DecodeFrame1")
               && Has(chain, "NativeCallNames.CreateSwapChainForCompositionSurfaceHandle") && Has(colorSpace, "NativeCallNames.SetColorSpace1"),
            "Wave 1: breadcrumbs around DecodeFrame1, CreateSwapChainForCompositionSurfaceHandle and SetColorSpace1");
        expect(Has(all, "NextGenCapability.EstimateMotion") && Has(all, "NextGenCapability.CompositionSwapChain") && Has(all, "NextGenCapability.Av1Decode") && Has(all, "NextGenCapability.Vp9Decode"),
            "Wave 1: each feature publishes its capability bit and falls back without it (AV1 / VP9 to MfVideoDecoder)");
    }

    // ----- Helpers -----

    private static bool Has(string text, string token) => text.Contains(token, StringComparison.Ordinal);

    private static string Source(params string[] parts)
    {
        var path = Path.GetFullPath(Path.Combine([SourceProbe.Root, "src", .. parts]));
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string Concat(string folder, string pattern, SearchOption option)
    {
        var path = Path.Combine(SourceProbe.Root, folder);
        return Directory.Exists(path) ? string.Concat(Directory.GetFiles(path, pattern, option).Select(File.ReadAllText)) : "";
    }

    // The text with its // and /* */ comments removed (string and character literals kept whole: a "//" inside one is not a comment).
    private static string Code(string text)
    {
        var code = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : ' ';
            if (ch == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n')
                    i++;
                code.Append('\n');
            }
            else if (ch == '/' && next == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? text.Length : close + 1;
                code.Append(' ');
            }
            else if (ch is '"' or '\'')
            {
                var verbatim = ch == '"' && i > 0 && (text[i - 1] == '@' || (text[i - 1] == '$' && i > 1 && text[i - 2] == '@'));
                var at = i;
                for (i++; i < text.Length && text[i] != '\n'; i++)
                {
                    if (!verbatim && text[i] == '\\')
                        i++;
                    else if (text[i] == ch && !(verbatim && i + 1 < text.Length && text[i + 1] == '"'))
                        break;
                    else if (verbatim && text[i] == '"')
                        i++;
                }

                code.Append(text, at, Math.Min(i + 1, text.Length) - at);
            }
            else
            {
                code.Append(ch);
            }
        }

        return code.ToString();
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
