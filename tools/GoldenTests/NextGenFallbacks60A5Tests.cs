using System.IO;
using HandPegApp.Compositor;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A5 task 6: capability-gated fallbacks per feature. The gate policy (NextGenGates: HANDPEG_NEXTGEN_OFF, the published-capability
/// mask, the fallback each feature takes) at run time, and in the sources the fallback each gated path takes when its capability is missing
/// or its call fails: VP9 / AV1 to MfVideoDecoder (and NoNative mid-stream), EstimateMotion to the shader flow solve, the readback heap to
/// Packed copies, the composition swap chain to the editor-side present.
/// </summary>
public static class NextGenFallbacks60A5Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("nextgen-fallbacks-60a5-policy", "# HANDPEG_NEXTGEN_OFF forces features onto their fallback; the published capabilities are masked to match.", Policy);
        yield return GoldenKit.Case("nextgen-fallbacks-60a5-paths", "# Each gated path has its fallback in the code: decode, motion, readback, presentation.", Paths);
    }

    private static void Policy(Action<bool, string> expect)
    {
        expect(NextGenGates.Parse(null) == NextGenFeature.None && NextGenGates.Parse("") == NextGenFeature.None && NextGenGates.Parse(" , ") == NextGenFeature.None,
            "unset: every feature runs where the device has it");
        expect(NextGenGates.Parse("ALL") == NextGenFeature.All && NextGenGates.Parse("vp9, Motion,dcomp") == (NextGenFeature.Vp9 | NextGenFeature.EstimateMotion | NextGenFeature.Composition)
               && NextGenGates.Parse("heap,av1,bogus") == (NextGenFeature.HeapFromFileMapping | NextGenFeature.Av1) && NextGenGates.Parse("composition,readback,estimatemotion")
               == (NextGenFeature.Composition | NextGenFeature.HeapFromFileMapping | NextGenFeature.EstimateMotion), "a comma list (case-insensitive, aliases, unknown names ignored) or all");
        var every = NextGenCapability.Vp9Decode | NextGenCapability.Vp9Profile2 | NextGenCapability.Av1Decode | NextGenCapability.EstimateMotion | NextGenCapability.HeapFromFileMapping
                    | NextGenCapability.CompositionSwapChain | NextGenCapability.Tearing | NextGenCapability.HdrScRgb | NextGenCapability.FusedLook;
        expect(NextGenGates.Mask(every, NextGenFeature.None) == every, "nothing forced off: the found capabilities are published as found");
        expect(NextGenGates.Mask(every, NextGenFeature.All) == (NextGenCapability.Tearing | NextGenCapability.HdrScRgb | NextGenCapability.FusedLook),
            "all forced off: only the gated features' bits go (tearing, HDR and the fused kernels have their own gates)");
        expect(NextGenGates.Mask(every, NextGenFeature.Vp9) == (every & ~(NextGenCapability.Vp9Decode | NextGenCapability.Vp9Profile2))
               && NextGenGates.Mask(every, NextGenFeature.Composition) == (every & ~NextGenCapability.CompositionSwapChain)
               && NextGenGates.Mask(every, NextGenFeature.HeapFromFileMapping) == (every & ~NextGenCapability.HeapFromFileMapping)
               && NextGenGates.Mask(every, NextGenFeature.EstimateMotion) == (every & ~NextGenCapability.EstimateMotion)
               && NextGenGates.Mask(every, NextGenFeature.Av1) == (every & ~NextGenCapability.Av1Decode), "each feature forced off clears exactly its own bits");
        var features = new[] { NextGenFeature.Vp9, NextGenFeature.Av1, NextGenFeature.EstimateMotion, NextGenFeature.HeapFromFileMapping, NextGenFeature.Composition };
        expect(features.All(f => NextGenGates.FallbackOf(f).Length > 0) && NextGenGates.FallbackOf(NextGenFeature.None).Length == 0, "every gated feature names its fallback");
        var line = NextGenGates.Describe(NextGenCapability.Vp9Decode | NextGenCapability.CompositionSwapChain, NextGenFeature.Composition);
        expect(line.Contains("VP9: on", StringComparison.Ordinal) && line.Contains("DComp: off -> the editor-side present", StringComparison.Ordinal)
               && line.Contains("AV1: not found -> MfVideoDecoder", StringComparison.Ordinal) && line.Contains("EstimateMotion: not found -> the shader flow solve", StringComparison.Ordinal),
            "the readout names on, forced off and not found, each with its fallback");
        expect(NextGenGates.Allows(NextGenFeature.None) && (NextGenGates.Off == NextGenGates.Parse(Environment.GetEnvironmentVariable(NextGenGates.Variable))),
            "this process's gate is the variable it started with");
    }

    private static void Paths(Action<bool, string> expect)
    {
        var decoder = Source("Compositor", "D3D12VideoDecoder.cs");
        var mf = Source("Compositor", "MfVideoDecoder.cs");
        expect(Has(decoder, "why = \"no D3D12 video decode profile for VP9\";") && Has(mf, "subtype == MfGuids.Vp9 ? NativeCodec.Vp9")
               && Has(mf, "\"No native D3D12 Video decoder for this codec\"") && Has(mf, "OpenWithFfmpeg(native)"),
            "VP9 without its profile, and AV1 (no native builder), open through FFmpeg or Media Foundation instead");
        expect(Has(Source("Compositor", "D3D12VideoDecoder.Vp9.cs"), "throw new GpuException(Com.Unsupported, unsupported)") && Has(Source("Compositor", "DecoderPool.Lanes.cs"), "SetNoNative("),
            "a VP9 stream the native decoder refuses mid-stream (4:4:4, RGB, 12-bit, size change) reopens through the fallback (NoNative)");
        var motion = Source("Compositor", "HardwareMotion.cs");
        expect(Has(motion, "if (Probe(gpu, width, height) == NextGenCapability.None)") && Has(motion, "AppLog.Write(\"Hardware motion estimation is unavailable\", ex);")
               && Has(Source("Compositor", "SceneRenderer.cs"), "HardwareFlowOf(frame, before, out gap) ?? FlowOf(frame, before, out gap)"),
            "without EstimateMotion (or when the estimator fails to make) the shader flow solve draws Smooth Slow-Mo and Motion Blur");
        var ring = Source("Compositor", "ReadbackRingEngine.cs");
        expect(Has(ring, "existing.Supported == 0") && Has(ring, "Delivery = _heap != 0 && PlaceSlots() ? ReadbackDelivery.Direct : ReadbackDelivery.Packed;"),
            "without D3D12_FEATURE_EXISTING_HEAPS (or when the heap does not open) readback slots are Packed copies");
        var viewport = Source("Services", "GpuViewport.cs");
        expect(Has(viewport, "(NextGenControl.Found(ref control) & NextGenCapability.CompositionSwapChain) == 0") && Has(viewport, "_compositionBroken = true;")
               && Has(viewport, "PresentMode.EditorCopy"), "without the composition swap chain (or when its surface cannot be shown) the editor presents itself");
    }

    private static bool Has(string text, string token) => text.Contains(token, StringComparison.Ordinal);

    private static string Source(params string[] parts)
    {
        var path = Path.Combine([SourceProbe.Root, "src", .. parts]);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }
}
