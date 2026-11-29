using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HandPegApp;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models.Effects;
using HandPegApp.Services;
using HandPegApp.Tools.AiWorker;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0.1 Wave 0 executable contract (Smart Lasso silent failure, expanded compute FX, playback contention, slow-slot and Async Compute
/// telemetry). Runtime lines check the frozen spine (MaskDrawWindow.SmartLasso: EmbedTimeout / LassoEmbedGate / LassoFailureText;
/// ComputeFx.cs: ColorChain, ComputeFxDefaults, AsyncComputePolicy / AsyncComputeStats; SceneRenderer.HardwareMotionLive, PassTimer.TopSlot;
/// GpuPreviewEngine slow-slot rules); lines marked "Wave 1" read code Wave 0 does not own and stay red until it lands.
/// </summary>
public static class WaveContract6_0_1Tests
{
    private const long Gb = 1L << 30;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("wave-contract-6-0-1-lasso-embed", "# 1/5: 60 s first embed, one embed in flight per still, busy indicator while cold.", LassoEmbed);
        yield return GoldenKit.Case("wave-contract-6-0-1-lasso-messages", "# 1: the worker's real message on the status line; Unsupported never reads as AI off.", LassoMessages);
        yield return GoldenKit.Case("wave-contract-6-0-1-lasso-worker", "# Wave 1 (1): payload stills off the compute queue, DML-on-queue fallback, SAM 2 tensor names.", LassoWorker);
        yield return GoldenKit.Case("wave-contract-6-0-1-color-chain", "# 3: point colour runs (Studio, Hue/Sat, Temperature, Balance) as one CSColorChain dispatch.", ColorChainPlan);
        yield return GoldenKit.Case("wave-contract-6-0-1-color-chain-kernel", "# Wave 1 (3): ColorChain.hlsl and its gpu-scene-differential parity scene.", ColorChainKernel);
        yield return GoldenKit.Case("wave-contract-6-0-1-spd-glow-default", "# 3: SPD glow default only behind its parity golden (a miss ships default-off).", SpdGlowDefault);
        yield return GoldenKit.Case("wave-contract-6-0-1-playback-contention", "# 3: shader FlowOf while playing on AMD VCN; Overview Scrubber strip yields to playback.", PlaybackContention);
        yield return GoldenKit.Case("wave-contract-6-0-1-slow-slot", "# 3: big-card draws over 8 ms name the slowest PassTimer slot, without blocking the worker.", SlowSlot);
        yield return GoldenKit.Case("wave-contract-6-0-1-async-compute", "# 3/6: Async Compute on big discrete cards only, and its per-play telemetry line.", AsyncCompute);
    }

    // ----- 1 / 5: Smart Lasso -----

    private static void LassoEmbed(Action<bool, string> expect)
    {
        expect(MaskDrawWindow.FirstEmbedWithin == TimeSpan.FromSeconds(60) && MaskDrawWindow.EmbedTimeout(cold: true) == TimeSpan.FromSeconds(60)
               && MaskDrawWindow.EmbedTimeout(cold: false) == MaskDrawWindow.EmbedWithin && MaskDrawWindow.EmbedWithin < MaskDrawWindow.FirstEmbedWithin,
            "a model's first embed (DirectML compiling its graph) gets 60 s; warm embeds keep the shorter limit");

        var gate = new MaskDrawWindow.LassoEmbedGate();
        var running = new TaskCompletionSource<AiJobResult>();
        var (sam, edge) = ((AiModelId)1, (AiModelId)2);
        var starts = 0;
        var first = gate.Run(7, sam, () => { starts++; return running.Task; }, out var joinedFirst);
        var second = gate.Run(7, sam, () => { starts++; return Task.FromResult(AiJobResult.Of(AiJobStatus.Done, "")); }, out var joinedSecond);
        expect(!joinedFirst && joinedSecond && ReferenceEquals(first, second) && starts == 1,
            "a second click on the same still joins the embed in flight instead of queueing a second one behind it");
        var other = gate.Run(8, sam, () => { starts++; return Task.FromResult(AiJobResult.Of(AiJobStatus.Done, "")); }, out var joinedOther);
        var model = gate.Run(8, edge, () => { starts++; return Task.FromResult(AiJobResult.Of(AiJobStatus.Done, "")); }, out var joinedModel);
        expect(!joinedOther && !joinedModel && starts == 3 && !ReferenceEquals(other, first), "another still or another model is its own embed");
        running.SetResult(AiJobResult.Of(AiJobStatus.Failed, "x"));
        gate.Run(8, edge, () => { starts++; return Task.FromResult(AiJobResult.Of(AiJobStatus.Done, "")); }, out var joinedDone);
        expect(!joinedDone && starts == 4, "a finished embed is never reused: a failure is asked again");

        // Review F20: still A, then B, then A again while the first A runs: the third joins the first (every unfinished embed is kept by
        // still and model, not only the newest), and each is forgotten as it completes.
        var aba = new MaskDrawWindow.LassoEmbedGate();
        var (embedA, embedB) = (new TaskCompletionSource<AiJobResult>(), new TaskCompletionSource<AiJobResult>());
        var abaStarts = 0;
        var firstA = aba.Run(11, sam, () => { abaStarts++; return embedA.Task; }, out _);
        _ = aba.Run(12, sam, () => { abaStarts++; return embedB.Task; }, out var joinedB);
        var againA = aba.Run(11, sam, () => { abaStarts++; return Task.FromResult(AiJobResult.Of(AiJobStatus.Done, "")); }, out var joinedA);
        expect(!joinedB && joinedA && ReferenceEquals(firstA, againA) && abaStarts == 2 && aba.Running == 2,
            "review F20: A, B, then A again joins the A in flight; no duplicate A is queued behind it");
        embedA.SetResult(AiJobResult.Of(AiJobStatus.Done, ""));
        embedB.SetResult(AiJobResult.Of(AiJobStatus.Done, ""));
        _ = aba.Run(11, sam, () => { abaStarts++; return Task.FromResult(AiJobResult.Of(AiJobStatus.Done, "")); }, out var joinedLater);
        expect(aba.Running == 0 && !joinedLater && abaStarts == 3, "review F20: a completed embed is dropped from the gate and never joined");

        var lasso = Code(Source("Dialogs", "MaskDrawWindow.SmartLasso.cs"));
        expect(Count(lasso, "EmbedAsync(request, picture.Key, model, ticket)") == 2 && !Has(lasso, "host.RunAsync(request, EmbedWithin)"),
            "both embeds of SegmentAsync (first try, after the install) go through the gate with the cold or warm limit");
        expect(Has(lasso, "Cursors.AppStarting") && Has(lasso, "DispatcherTimer") && Has(lasso, "preparing"),
            "# 5: a cold first embed shows the busy indicator (working cursor, elapsed seconds on the status line)");

        // Review F3 (Wave 1): warm only for the worker generation that compiled the model.
        var warmed = new HashSet<(int Generation, AiModelId Model)> { (3, sam) };
        expect(!MaskDrawWindow.LassoModelCold(workerRunning: true, 3, sam, warmed) && MaskDrawWindow.LassoModelCold(true, 4, sam, warmed)
               && MaskDrawWindow.LassoModelCold(false, 3, sam, warmed) && MaskDrawWindow.LassoModelCold(true, 3, edge, warmed),
            "a restarted or stopped AI worker (a new generation, none running) compiles again: its first embed gets 60 s and the busy indicator");
        expect(Has(lasso, "WarmLassoModels.Remove((served, model));") && Has(lasso, "result.Status is AiJobStatus.TimedOut or AiJobStatus.WorkerLost"),
            "a timed-out or lost embed leaves the model cold for that worker");
    }

    private static void LassoMessages(Action<bool, string> expect)
    {
        var decoder = MaskDrawWindow.LassoFailureText(AiJobKind.SegmentDecode, AiJobStatus.Unsupported, "orig_im_size: expected int64, got float");
        var encoder = MaskDrawWindow.LassoFailureText(AiJobKind.SegmentEmbed, AiJobStatus.Unsupported, "");
        expect(!decoder.Contains("AI features are off", StringComparison.Ordinal) && decoder.Contains("decoder", StringComparison.Ordinal)
               && decoder.Contains("orig_im_size: expected int64, got float", StringComparison.Ordinal),
            "a decoder Unsupported names the decoder and carries the worker's message, never \"AI features are off\"");
        expect(!encoder.Contains("AI features are off", StringComparison.Ordinal) && encoder.EndsWith('.') && !encoder.Contains(": .", StringComparison.Ordinal),
            "an encoder Unsupported without a message is a short reason alone");
        var longMessage = new string('m', 300);
        var clipped = MaskDrawWindow.LassoFailureText(AiJobKind.SegmentEmbed, AiJobStatus.Failed, "first line\r\nsecond line");
        var capped = MaskDrawWindow.LassoFailureText(AiJobKind.SegmentEmbed, AiJobStatus.TimedOut, longMessage);
        expect(clipped.Contains("first line", StringComparison.Ordinal) && !clipped.Contains("second", StringComparison.Ordinal)
               && capped.Length <= "Smart Lasso: AI worker timed out: ".Length + MaskDrawWindow.LassoMessageChars + 1,
            "the status line shows the message's first line, capped (the log keeps all of it)");

        var lasso = Code(Source("Dialogs", "MaskDrawWindow.SmartLasso.cs"));
        expect(!Has(lasso, "LassoDown(") && Count(lasso, "LassoFailed(AiJobKind.") == 2 && Has(lasso, "AppLog.Write(FormattableString.Invariant($\"Smart Lasso: {kind} {status}"),
            "embed and decode failures log the worker's whole answer and surface it (LassoFailed)");
        expect(Count(lasso, "\"Smart Lasso: AI features are off") == 1 && Has(lasso, "AppSettings.Current.AiWorkerEnabled ?"),
            "\"AI features are off\" is said only when the AI setting is off");
        expect(Has(lasso, "outcome == LassoOutcome.Fallback && !refine") && Count(lasso, "return (LassoOutcome.Failed, null);") == 2,
            "a worker failure keeps its message: the click's generic hint is only for a real fallback");
    }

    private static void LassoWorker(Action<bool, string> expect)
    {
        var segmentation = Code(Worker("SegmentationHandler.cs"));
        var device = Code(Worker("OrtSession.Device.cs"));
        expect(Has(Code(Worker("SegmentationHandler.Binding.cs")), "static bool DmlOnQueue(") && Has(segmentation, "DmlOnQueue(job.RingFrame)"),
            "Wave 1: DirectML binds to a COMPUTE queue only for ring stills (DmlOnQueue: RingFrame != 0), never for payload stills");
        expect(Has(segmentation + device, "InvalidOperationException") && Has(segmentation + device, "ProviderUnavailableException"),
            "Wave 1: a DML-on-queue bind that throws InvalidOperationException falls back to a standard DirectML adapter session too");
        var all = Code(Concat(Path.Combine("tools", "AiWorker"), "*.cs"));
        expect(new[] { "image_embed", "high_res_feats_0", "high_res_feats_1", "point_coords", "point_labels", "mask_input", "has_mask_input", "orig_im_size" }
                .All(name => all.Contains('"' + name + '"', StringComparison.Ordinal)),
            "Wave 1: sam2_hiera_small's encoder outputs and decoder inputs bind by name beside EdgeSAM's");
        expect(Has(all, "TensorElementType") || Has(all, "ElementType"), "Wave 1: decoder inputs bind by the session's declared element type (int64 / float)");

        // Review F4: the worker's own rules at runtime (SegmentationHandler.Binding.cs and OrtSession.Types.cs, compiled in by
        // GoldenTests.csproj and called by symbol), and the fallback's catch on the queue bind itself.
        expect(!SegmentationHandler.DmlOnQueue(0) && SegmentationHandler.DmlOnQueue(1),
            "runtime: DmlOnQueue(0) is false (a payload still stays off the COMPUTE queue), DmlOnQueue(1) true (a ring still)");
        expect(new[] { 1, 10, 6, 7 }.All(OrtSession.MadeFromFloat) && !OrtSession.MadeFromFloat(9) && !OrtSession.MadeFromFloat(2),
            "runtime: a prompt input is made in its declared element type: float, float16, int32 or int64, never bool or uint8");
        string[] embeds = ["image_embed", "high_res_feats_0", "high_res_feats_1"];
        string[] inputs = [.. embeds, "point_coords", "point_labels", "mask_input", "has_mask_input", "orig_im_size"];
        string? Bind(string label, string[] wanted, string[] outputs, int[] outputTypes, string[] decoder, int[] decoderTypes) =>
            SegmentationHandler.BindingProblem(label, wanted, SegmentationHandler.RequiredPrompts(AiModelId.Sam2), outputs, outputTypes, decoder, decoderTypes);
        expect(Bind("SAM 2", embeds, embeds, [1, 1, 1], inputs, [1, 1, 1, 1, 1, 1, 1, 7]) is null
               && Bind("SAM 2", embeds, embeds, [1, 1, 1], inputs, [1, 1, 1, 1, 1, 1, 1, 1]) is null
               && Bind("SAM 2", embeds, embeds, [1, 1, 1], inputs, [1, 1, 1, 1, 1, 1, 1, 9]) is { } refused && refused.Contains("orig_im_size", StringComparison.Ordinal)
               && Bind("SAM 2", embeds, ["image_embed", "high_res_feats_0"], [1, 1], inputs, [1, 1, 1, 1, 1, 1, 1, 7]) is { } missing && missing.Contains("high_res_feats_1", StringComparison.Ordinal)
               && Bind("EdgeSAM", [], ["image_embeddings"], [1], ["image_embeddings", "point_coords", "point_labels"], [1, 1, 1]) is null,
            "runtime: sam2_hiera_small binds orig_im_size as int64 or float, names a bool input or a missing feature map; EdgeSAM binds by its own names");
        expect(SourceProbe.InOrder(SourceProbe.Member(segmentation, "private OrtSession Session("), "Dx12Queue.Create(context.Device, D3D12.CommandListCompute",
                   "catch (Exception ex) when (ex is ProviderUnavailableException or InvalidOperationException", "return OrtSession.Create(path, provider, adapter);")
               && Has(SourceProbe.Member(segmentation, "private (OrtSession Encoder, OrtSession Decoder) Sessions("), "var onQueue = ringStill && provider == AiExecutionProvider.DirectML && context.ZeroCopy;")
               && SourceProbe.InOrder(SourceProbe.Member(segmentation, "private AiJobStatus Embed("), "var onQueue = DmlOnQueue(job.RingFrame);", "Sessions(context, model, onQueue)"),
            "the queue bind's own catch takes InvalidOperationException beside ProviderUnavailableException into a standard adapter session, and only a ring still asks for the queue");
    }

    // ----- 3: the fused colour chain -----

    private static GpuEffectPacket P(GpuShaderSlot slot, float p0 = 0, float p7 = 0) => new(slot, p0, 1, 0, 0, 0, 0, 0, p7);

    private static void ColorChainPlan(Action<bool, string> expect)
    {
        expect(ColorChain.OpOf(GpuShaderSlot.ColorStudio) == ColorOp.Studio && ColorChain.OpOf(GpuShaderSlot.HueSaturation) == ColorOp.HueSaturation
               && ColorChain.OpOf(GpuShaderSlot.ColorTemperature) == ColorOp.Temperature && ColorChain.OpOf(GpuShaderSlot.ColorBalance) == ColorOp.Balance
               && ColorChain.OpOf(GpuShaderSlot.ColorGrade) == ColorOp.None && ColorChain.OpOf(GpuShaderSlot.BoxBlur) == ColorOp.None,
            "the four modern colour passes are chain ops; Grade stays CSLook's, spatial passes stay theirs");
        expect(ColorChain.Plan([P(GpuShaderSlot.HueSaturation), P(GpuShaderSlot.ColorTemperature)], 0, out var two) == 2 && two == 2,
            "Hue / Saturation then Color Temperature fuse as two ops of one dispatch");
        GpuEffectPacket[] stack = [P(GpuShaderSlot.ColorStudio), P(GpuShaderSlot.ColorStudio), P(GpuShaderSlot.ColorBalance), P(GpuShaderSlot.ColorBalance), P(GpuShaderSlot.HueSaturation)];
        expect(ColorChain.StudioFused
                ? ColorChain.Plan(stack, 0, out var paired) == 5 && paired == 3
                : ColorChain.Plan(stack, 0, out _) == 0 && ColorChain.Plan(stack, 2, out var after) == 3 && after == 2,
            "Color Studio and Color Balance take their paired packet (SceneRenderer.Paired); an unported Studio ends a run (StudioFused)");
        expect(ColorChain.Plan([P(GpuShaderSlot.HueSaturation)], 0, out _) == 0 && ColorChain.Plan([P(GpuShaderSlot.ColorGrade), P(GpuShaderSlot.HueSaturation)], 0, out _) == 0,
            "a lone op keeps its ported pass; a run starts only at a chain op");
        expect(ColorChain.Plan([P(GpuShaderSlot.Flip), P(GpuShaderSlot.HueSaturation), P(GpuShaderSlot.ColorTemperature), P(GpuShaderSlot.Flip), P(GpuShaderSlot.ColorBalance)], 1, out var mid) == 2
               && mid == 2, "a run ends at the first packet the chain cannot take: a stack is never reordered");
        var many = Enumerable.Repeat(P(GpuShaderSlot.HueSaturation), ColorChain.MaxOps + 3).ToArray();
        expect(ColorChain.Plan(many, 0, out var capped) == ColorChain.MaxOps && capped == ColorChain.MaxOps, "at most MaxOps ops per dispatch; the rest start the next run");
        expect(Unsafe.SizeOf<ColorChainOp>() == 80 && Unsafe.SizeOf<ColorChainConstants>() == 672 && ColorChain.Entry == "CSColorChain",
            "ColorChainConstants is 672 bytes: a 32-byte header and eight 80-byte ops (ColorChain.hlsl's cbuffer, field for field)");
        var op = ColorChain.Of(ColorOp.Balance, new GpuEffectPacket(GpuShaderSlot.ColorBalance, 1, 2, 3, 4, 5, 6, 7, 8), new GpuEffectPacket(GpuShaderSlot.ColorBalance, 9, 1, 0, 0, 0, 0, 0, 0));
        expect(op.Op == (uint)ColorOp.Balance && op.P0123.X == 1 && op.P4567.W == 8 && op.Q0123.X == 9 && op.Q0123.Y == 1,
            "an op carries P0..P7 and its pair's Q0..Q7 as PassConstants' Packet and Packet1");

        var renderer = Source("Compositor", "SceneRenderer.cs");
        expect(Has(renderer, "(Fused & FusedKernel.Look) != 0 && TryFusedColor(layer, packets[..count], k, ref work, out var chained)")
               && Has(renderer, "TryFusedLook(layer, packets[..count], k, ref work, out var fused)"),
            "the effect loop asks the look run first, then the colour chain, both under FusedKernel.Look (HANDPEG_FUSED_KERNELS=0 draws ported passes)");
        var fused = Source("Compositor", "SceneRenderer.Fused.cs");
        expect(Has(fused, "!_shaders.Has(ColorChain.Entry)") && Has(fused, "StudioNeutral(p, q)") && Has(fused, "Dx12Passes.Dispatch(d3d12, list, ColorChain.Entry"),
            "TryFusedColor declines without the kernel, skips what the ported passes skip, and dispatches CSColorChain once");
    }

    private static void ColorChainKernel(Action<bool, string> expect)
    {
        var hlsl = Source("Compositor", "Shaders", "Dx12", "ColorChain.hlsl");
        expect(Has(hlsl, "void CSColorChain(") && Has(hlsl, "cbuffer ColorChainConstants")
               && new[] { "HueSaturation", "Temperature", "Balance", "Studio" }.All(op => hlsl.Contains(op, StringComparison.OrdinalIgnoreCase)),
            "ColorChain.hlsl runs Hue / Saturation, Temperature and Balance ops in order in one CSColorChain dispatch");
        expect(ColorChain.StudioFused && Has(hlsl, "== CHAIN_STUDIO"), "Wave 1: Color Studio (PSColorStudio) ported into the chain and StudioFused on");
        // Review F18: the parity scene is pass-601-color-chain-parity, drawn by SceneRenderer with the fused kernels on and off.
        var parity = Code(Source("..", "tools", "GoldenTests", "Pass601Tests.cs"));
        expect(Has(parity, "\"pass-601-color-chain-parity\"") && Has(parity, "(fused.Fused, ported.Fused) = (FusedKernel.Look, FusedKernel.None);")
               && new[] { "GpuShaderSlot.HueSaturation", "GpuShaderSlot.ColorTemperature", "GpuShaderSlot.ColorBalance", "StudioPackets()" }.All(token => Has(parity, token)),
            "Wave 1: a colour-chain stack (Color Studio with its tables, Hue / Saturation, Temperature, Balance) is drawn with the fused kernels on and off (parity)");
    }

    private static void SpdGlowDefault(Action<bool, string> expect)
    {
        const FusedKernel resolved = FusedKernel.Look | FusedKernel.SparseOver;
        expect(ComputeFxDefaults.Apply(resolved, runsKernels: true, asked: null, spdGlowOn: true) == (resolved | FusedKernel.SpdGlow)
               && ComputeFxDefaults.Apply(resolved, true, "all", true) == (resolved | FusedKernel.SpdGlow),
            "with the default on, an unset or \"all\" HANDPEG_FUSED_KERNELS adds SPD glow");
        expect(ComputeFxDefaults.Apply(resolved, true, "0", true) == resolved && ComputeFxDefaults.Apply(resolved, true, "look,sparse", true) == resolved
               && ComputeFxDefaults.Apply(resolved, false, null, true) == resolved && ComputeFxDefaults.Apply(resolved, true, null, false) == resolved,
            "\"0\", a list without glow, a device without the kernels, or the default off leave the set alone");
        // Every golden source but this contract's own (it names the golden and the threshold itself), comments stripped: only a real
        // spd-glow-parity case elsewhere satisfies the lines below.
        var tests = Code(OtherGoldens());
        expect(tests.Length > 0 && !Has(tests, "wave-contract-6-0-1-spd-glow-default"),
            "the parity scan reads the other goldens, never this contract's own source (no self-satisfying check)");
        expect(!ComputeFxDefaults.SpdGlowOn || Has(tests, "spd-glow-parity"),
            "SPD glow is a default only behind its parity golden (user decision: a parity miss ships default-off)");
        expect(Has(Source("Compositor", "SceneRenderer.cs"), "ComputeFxDefaults.For(gpu.D3D12, FusedKernels.Resolve(gpu.D3D12, Environment.GetEnvironmentVariable(FusedKernels.Variable)), asked)"),
            "the renderer's set is Resolve plus the Pass 6.0.1 defaults");
        expect(Has(tests, "spd-glow-parity") && Has(tests, "ComputeFxDefaults.SpdGlowParityDb"),
            "Wave 1: the spd-glow-parity golden draws Halation Glow both ways and holds SpdGlowParityDb (else SpdGlowOn stays false)");
    }

    // ----- 3: playback contention -----

    private static void PlaybackContention(Action<bool, string> expect)
    {
        const uint amd = 0x1002, nvidia = 0x10DE, intel = 0x8086;
        expect(!SceneRenderer.HardwareMotionLive(playing: true, exporting: false, amd),
            "playing live on AMD VCN, EstimateMotion yields to the shader FlowOf solve (no VideoDecode serialisation)");
        expect(SceneRenderer.HardwareMotionLive(false, false, amd) && SceneRenderer.HardwareMotionLive(true, true, amd),
            "paused and export frames keep hardware EstimateMotion on AMD");
        expect(SceneRenderer.HardwareMotionLive(true, false, nvidia) && SceneRenderer.HardwareMotionLive(true, false, intel),
            "user decision: AMD VCN only; other vendors keep hardware motion while playing");
        expect(Has(Code(Source("Compositor", "SceneRenderer.Motion.cs")), "HardwareMotionNow"),
            "Wave 1: HardwareFlowOf declines when HardwareMotionNow is false (shader FlowOf takes over)");
        expect(Has(Code(Source("Services", "GpuProgramStrip.cs")), "YieldToPlayback"),
            "Wave 1: the Overview Scrubber strip yields to live playback (YieldToPlayback) before a cell's decoder seek and MF flush");

        // Review F5: YieldToPlayback at runtime under live playback, with the strip's decode-engine pause rule (src\Services\GpuProgramStrip.cs),
        // called by symbol (GpuProgramStrip.Job and YieldToPlayback are internal).
        static GpuProgramStrip.Job NewJob(Func<bool>? pause) => new(null!, 1.0, true, 0L, CancellationToken.None) { Pause = pause };
        var (paused, free) = (NewJob(() => WorkScheduler.DecodeEnginePaused), NewJob(null));
        var wasPlaying = WorkScheduler.IsPlaying;
        try
        {
            WorkScheduler.IsPlaying = true;
            var yields = !GpuProgramStrip.YieldToPlayback(paused) && GpuProgramStrip.YieldToPlayback(free);
            WorkScheduler.IsPlaying = false;
            var resumes = GpuProgramStrip.YieldToPlayback(paused) || WorkScheduler.IsHeld;
            expect(yields && resumes, "runtime: while the player plays a sheet yields before any worker start or decoder seek; once it stops it goes on (a job nobody pauses never yields)");
        }
        finally
        {
            WorkScheduler.IsPlaying = wasPlaying;
        }
    }

    // ----- 3: slow-slot telemetry -----

    private static void SlowSlot(Action<bool, string> expect)
    {
        expect(PassTimer.TopSlot([0f, 1f, 5f, 2f]) == (2, 5f) && PassTimer.TopSlot([]) == (-1, 0f) && PassTimer.TopSlot([float.NaN, 3f]) == (1, 3f)
               && PassTimer.TopSlot([0f, 0f]) == (-1, 0f), "TopSlot names the slowest finite slot; none when nothing was timed");
        expect(GpuPreviewEngine.SlowSlotOwed(8.5, bigCardOnAc: true) && !GpuPreviewEngine.SlowSlotOwed(8.0, true) && !GpuPreviewEngine.SlowSlotOwed(30, false)
               && !GpuPreviewEngine.SlowSlotOwed(double.NaN, true), "only a big card on AC power whose draw exceeds 8 ms asks for slot timings");
        var line = GpuPreviewEngine.SlowSlotLine(9.25, (int)GpuShaderSlot.HalationGlow, 4.5f, 8.75f);
        expect(line.StartsWith("Dynamic Preview Scaling:", StringComparison.Ordinal) && line.Contains("HalationGlow", StringComparison.Ordinal)
               && line.Contains("4.50 ms GPU", StringComparison.Ordinal) && line.Contains("over 8 ms", StringComparison.Ordinal),
            "the Dynamic Preview Scaling line names the slot and its GPU ms");
        expect(GpuPreviewEngine.SlowSlotEvery >= 1, "at most one ask per SlowSlotEvery seconds");
        const long hz = 1000;
        expect(!GpuPreviewEngine.SlowSlotExpired(0, 10_000, hz) && !GpuPreviewEngine.SlowSlotExpired(1_000, 2_900, hz) && GpuPreviewEngine.SlowSlotExpired(1_000, 3_100, hz),
            "review F1: an ask unanswered past SlowSlotEvery expires (equal GPU times or an untimed frame never block later asks)");
        expect(SourceProbe.InOrder(SourceProbe.Member(Code(Source("Services", "GpuPreviewEngine.Scaling.cs")), "private void NoteSlowSlot("),
                   "SlowSlotExpired(_slotAskedTicks, now, Stopwatch.Frequency)", "(_slotAskedAt, _slotTimingOwed) = (float.NaN, false);", "frameGpuMs != _slotAskedAt"),
            "review F1: an expired ask is dropped before a late answer could be paired with its draw time");
        var scaling = Code(Source("Services", "GpuPreviewEngine.Scaling.cs"));
        expect(Has(scaling, "NoteSlowSlot(control.LastDrawMs, control.LastFrameGpuMs)") && !Has(scaling, "FlagWaitForTimings"),
            "CountFrame notes each played frame; the ask never makes the worker wait for timings (Law 3)");
        var engine = Code(Concat(Path.Combine("src", "Services"), "GpuPreviewEngine*.cs").Replace(Source("Services", "GpuPreviewEngine.Scaling.cs"), "", StringComparison.Ordinal));
        expect(Has(engine, "TakeSlotTimingOwed()"), "Wave 1: the scene builder adds FrameSceneHeader.FlagTimePasses when TakeSlotTimingOwed()");
        var worker = Code(Source("Compositor", "CompositorWorker.cs"));
        expect(Has(worker, "waited ? renderer.Timer.Collect() : renderer.Timer.TryCollectResolved()") && Has(worker, "control.SlotGpuMs[i] = renderer.Timer.SlotMs[i];")
               && Has(Code(Source("Compositor", "SceneRenderer.cs")), "_timer.BeginFrame(timing, waits: (header.Flags & FrameSceneHeader.FlagWaitForTimings) != 0);"),
            "Wave 1: the worker publishes SlotGpuMs / LastFrameGpuMs of a FlagTimePasses frame without FlagWaitForTimings, as its timestamps resolve");
    }

    // ----- 3 / 6: Async Compute -----

    private static void AsyncCompute(Action<bool, string> expect)
    {
        expect(AsyncComputePolicy.Allowed(software: false, unifiedMemory: false, 24 * Gb, null) && !AsyncComputePolicy.Allowed(true, false, 24 * Gb, null)
               && !AsyncComputePolicy.Allowed(false, true, 24 * Gb, null) && !AsyncComputePolicy.Allowed(false, false, 2 * Gb, null)
               && !AsyncComputePolicy.Allowed(false, false, 24 * Gb, "0"), "Async Compute on big discrete cards only, never WARP, unified memory or turned off");
        var stats = new AsyncComputeStats();
        expect(stats.Line(60) is null, "no dispatch, no line");
        stats.Record(overlapped: true);
        stats.Record(overlapped: false, AsyncComputeDecline.NoQueue);
        stats.Record(overlapped: false, AsyncComputeDecline.Dependent);
        var line = stats.Line(120) ?? "";
        expect(stats.Dispatches == 3 && stats.Overlapped == 1 && stats.Declined(AsyncComputeDecline.NoQueue) == 1
               && line.StartsWith("Async Compute: a play of 120 frames, 3 compute-FX dispatches, 1 overlapped", StringComparison.Ordinal)
               && line.Contains("1 no queue", StringComparison.Ordinal) && line.Contains("1 dependent", StringComparison.Ordinal),
            "the play's line counts dispatches, overlaps and why the rest stayed on the graphics queue");
        stats.Reset();
        expect(stats.Dispatches == 0 && stats.Line(1) is null, "a new play starts the counts afresh");
        stats.Record(overlapped: false, AsyncComputeDecline.Dependent, dispatches: 3);
        stats.Record(overlapped: true, dispatches: 0);
        expect(stats.Dispatches == 3 && stats.Declined(AsyncComputeDecline.Dependent) == 3 && stats.Overlapped == 0,
            "review F13: a call records every dispatch it issued (none for zero)");
        stats.Reset();
        expect(AsyncComputePolicy.Allowed(software: true, unifiedMemory: true, 0, "force") && !AsyncComputePolicy.Allowed(true, true, 0, "1"),
            "review F12: HANDPEG_ASYNC_COMPUTE=force overlaps on any device (goldens, WARP); anything else keeps the big-card rule");
        var fused = Source("Compositor", "SceneRenderer.Fused.cs");
        expect(Count(fused, "_computeStats.Record(") >= 4 && Has(Source("Compositor", "SceneRenderer.cs"), "NotePlay(wasPlaying);"),
            "every compute dispatch (look, colour chain, spatial, SPD glow) counts, and a play's end logs the line");
        expect(AsyncComputePolicy.DeclineOf(allowed: false, queueMade: true) == AsyncComputeDecline.Policy
               && AsyncComputePolicy.DeclineOf(true, false) == AsyncComputeDecline.NoQueue && AsyncComputePolicy.DeclineOf(true, true) == AsyncComputeDecline.Dependent,
            "a graphics-queue dispatch records its real reason: Policy, then NoQueue, then Dependent");
        expect(Count(fused, "_computeStats.Record(overlapped: false, ComputeDecline(d3d12)") >= 4 && !Has(fused, "Record(overlapped: false, AsyncComputeDecline.")
               && Has(fused, "AsyncComputePolicy.Allowed(d3d12.IsWarp, d3d12.Capabilities.UnifiedMemory, d3d12.DedicatedVideoMemory")
               && Has(fused, "queueMade = d3d12.Compute is not null;"),
            "no reason is hard-coded: the renderer asks the policy, then Dx12Device.Compute, once");
        var device = Code(Source("Compositor", "D3D12", "Dx12Device.cs"));
        expect(Has(device, "public Dx12Queue Compute =>"), "Dx12Device's HIGH-priority async compute queue (Compute) is the overlap target");
        expect(Has(Code(fused), "Record(overlapped: true"),
            "Wave 1: big-card compute FX with independent consumers submit on d3d12.Compute behind GPU fence waits and record overlapped");
    }

    // ----- Helpers -----

    private static bool Has(string text, string token) => text.Contains(token, StringComparison.Ordinal);

    private static int Count(string text, string token) => Regex.Matches(text, Regex.Escape(token)).Count;

    private static string Source(params string[] parts)
    {
        var path = Path.GetFullPath(Path.Combine([SourceProbe.Root, "src", .. parts]));
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string Worker(string file)
    {
        var path = Path.Combine(SourceProbe.Root, "tools", "AiWorker", file);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string Concat(string folder, string pattern)
    {
        var path = Path.Combine(SourceProbe.Root, folder);
        return Directory.Exists(path) ? string.Concat(Directory.GetFiles(path, pattern, SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).Select(File.ReadAllText)) : "";
    }

    // The golden sources but this contract's own file (which names what its scans look for).
    private static string OtherGoldens()
    {
        var path = Path.Combine(SourceProbe.Root, "tools", "GoldenTests");
        var self = nameof(WaveContract6_0_1Tests) + ".cs";
        return Directory.Exists(path)
            ? string.Concat(Directory.GetFiles(path, "*.cs", SearchOption.TopDirectoryOnly)
                .Where(file => !Path.GetFileName(file).Equals(self, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).Select(File.ReadAllText))
            : "";
    }

    // The text without whole-line and trailing // comments (source scans must find code, not a mention).
    private static string Code(string text) =>
        Regex.Replace(Regex.Replace(text, @"^\s*//.*$", "", RegexOptions.Multiline), @"\s//[^""\r\n]*$", "", RegexOptions.Multiline);
}
