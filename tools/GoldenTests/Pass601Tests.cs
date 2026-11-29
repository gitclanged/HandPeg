using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HandPegApp;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Models.Effects;
using HandPegApp.Services;
using Float4 = System.Numerics.Vector4;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0.1 regression goldens beside the Wave 0 contract (WaveContract6_0_1Tests): the Smart Lasso worker's placement and SAM 2 / EdgeSAM
/// binding check with its message surfaced, cross-adapter heap creation (the flag sets in order, the committed-buffer fallback opened and
/// placed for real), CSColorChain against the ported passes' formulas on WARP, SPD Halation Glow measured against the reference glow (the
/// default's parity gate), and the strip's yield and slow-slot telemetry.
/// </summary>
public static unsafe class Pass601Tests
{
    private const uint Half4 = Dxgi12Format.R16G16B16A16Float;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("pass-601-lasso-worker", "# 1: payload stills staged, DML-on-queue fallback, SAM 2 / EdgeSAM binding check and its message on the status line.", LassoWorker);
        yield return GoldenKit.Case("pass-601-cross-adapter-heap", "# 2: cross-adapter heap flag sets in order, exact-flag names, the committed buffer opened and placed for real.", CrossAdapterHeap);
        yield return GoldenKit.Case("pass-601-color-chain-parity", "# 3: CSColorChain (Hue / Saturation, Temperature, Balance in one dispatch) against the ported formulas on WARP.", ColorChainParity);
        yield return GoldenKit.Case("pass-601-spd-glow-parity", "# 3: SPD Halation Glow against the reference glow; a default only above ComputeFxDefaults.SpdGlowParityDb.", SpdGlowParity);
        yield return GoldenKit.Case("pass-601-strip-yield-slow-slot", "# 3: the strip yields before any decoder work, VCN motion yields while playing, slow big-card frames name their slot.", StripYieldSlowSlot);
    }

    // ----- 1: Smart Lasso -----

    private static void LassoWorker(Action<bool, string> expect)
    {
        var handler = WorkerAssembly()?.GetType("HandPegApp.Tools.AiWorker.SegmentationHandler");
        expect(handler is not null, @"HandPeg.AiWorker.dll (tools\AiWorker\bin) holds its SegmentationHandler");
        if (handler is null)
            return;
        const BindingFlags any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var onQueue = handler.GetMethod("DmlOnQueue", any);
        expect(onQueue is not null && !(bool)onQueue.Invoke(null, [0L])! && (bool)onQueue.Invoke(null, [7L])!,
            "a payload still (RingFrame 0) never binds DirectML on the compute queue; a ring still does");

        var inputs = handler.GetMethod("EmbeddingInputs", any);
        string[] Embedding(AiModelId model) => inputs?.Invoke(null, [Enum.ToObject(inputs.GetParameters()[0].ParameterType, (int)model)]) as string[] ?? ["?"];
        expect(Embedding(AiModelId.Sam2).SequenceEqual(["image_embed", "high_res_feats_0", "high_res_feats_1"]) && Embedding(AiModelId.EdgeSam).Length == 0,
            "sam2_hiera_small's decoder must take image_embed and both high-resolution feature maps by name; EdgeSAM whichever outputs it names");

        var check = handler.GetMethod("BindingProblem", any,
            [typeof(string), typeof(IReadOnlyList<string>), typeof(IReadOnlyList<string>), typeof(IReadOnlyList<int>), typeof(IReadOnlyList<string>), typeof(IReadOnlyList<int>)]);
        expect(check is not null, "the binding check is pure (BindingProblem over names and element types)");
        if (check is null)
            return;
        const int f32 = 1, i32 = 6, i64 = 7, boolean = 9, f16 = 10;
        string[] sam2 = ["image_embed", "high_res_feats_0", "high_res_feats_1"];
        string[] sam2Decoder = [.. sam2, "point_coords", "point_labels", "mask_input", "has_mask_input", "orig_im_size"];
        string? Problem(string[] embed, string[] outputs, int[] outputTypes, string[] decoder, int[] decoderTypes) =>
            (string?)check!.Invoke(null, ["SAM 2", embed, outputs, outputTypes, decoder, decoderTypes]);
        expect(Problem(sam2, sam2, [f32, f32, f32], sam2Decoder, [f32, f32, f32, f32, f32, f32, f32, i32]) is null
               && Problem(sam2, sam2, [f16, f16, f16], sam2Decoder, [f16, f16, f16, f32, f32, f32, f32, i64]) is null,
            "sam2_hiera_small binds: its three embeddings by name, orig_im_size int32 or int64, float16 exports too");
        expect(Problem([], ["image_embeddings"], [f32], ["image_embeddings", "point_coords", "point_labels"], [f32, f32, f32]) is null,
            "EdgeSAM binds: its image embeddings by name and two prompt inputs");
        var missing = Problem(sam2, ["image_embed", "high_res_feats_0"], [f32, f32], sam2Decoder, [f32, f32, f32, f32, f32, f32, f32, i32]);
        var unknown = Problem(sam2, sam2, [f32, f32, f32], [.. sam2Decoder, "foo_scale"], [f32, f32, f32, f32, f32, f32, f32, i32, f32]);
        var flagged = Problem(sam2, sam2, [f32, f32, f32], sam2Decoder, [f32, f32, f32, f32, f32, f32, f32, boolean]);
        var integer = Problem([], ["image_embeddings"], [i64], ["image_embeddings", "point_coords"], [i64, f32]);
        var unfed = Problem([], ["image_embeddings"], [f32], ["point_coords", "point_labels"], [f32, f32]);
        expect(missing?.Contains("high_res_feats_1", StringComparison.Ordinal) == true && unknown?.Contains("foo_scale", StringComparison.Ordinal) == true
               && flagged?.Contains("bool", StringComparison.Ordinal) == true && integer?.Contains("int64", StringComparison.Ordinal) == true
               && unfed?.Contains("none of the encoder's outputs", StringComparison.Ordinal) == true,
            "a mismatched export names the tensor and its element type (a missing feature map, an unknown input, a bool prompt, an integer embedding)");
        var shown = MaskDrawWindow.LassoFailureText(AiJobKind.SegmentEmbed, AiJobStatus.Unsupported, unknown);
        expect(shown.Contains("foo_scale", StringComparison.Ordinal) && !shown.Contains("AI features are off", StringComparison.Ordinal),
            "the worker's binding message reaches the status line, never as \"AI features are off\"");

        var segmentation = Code(SourceProbe.Repo("tools", "AiWorker", "SegmentationHandler.cs"));
        expect(SourceProbe.InOrder(SourceProbe.Member(segmentation, "private AiJobStatus Embed("), "var onQueue = DmlOnQueue(job.RingFrame);", "Sessions(context, model, onQueue)",
                   "BindingProblem(model, encoder, decoder)", "context.Say(problem);", "return AiJobStatus.Unsupported;", "embedding.OnQueue = onQueue;")
               && SourceProbe.Member(segmentation, "private AiJobStatus Decode(").Contains("Sessions(context, model, embedding.OnQueue)", StringComparison.Ordinal),
            "an embed asks for the queue pair only for a ring still, checks the binding first, and its decode uses the pair that embedded it");
        expect(Has(segmentation, "catch (Exception ex) when (ex is ProviderUnavailableException or InvalidOperationException or GpuException)")
               && Has(segmentation, "_sessions.TryGetValue((model, onQueue), out var made)") && Has(segmentation, "if (encoder.OnQueue && !decoder.OnQueue)"),
            "a refused DML-on-queue bind (InvalidOperationException too) falls back to an adapter session, and a pair is on the queue whole or not at all");
        expect(Has(segmentation, "Named(name, \"orig_im_size\", [2], PaddedSize)") && Has(segmentation, "PaddedSize = [Side, Side]"),
            "orig_im_size is the padded square the encoder saw, so SAM 2's straight-interpolated mask lines up with the picture");
    }

    // ----- 2: cross-adapter heaps -----

    private static void CrossAdapterHeap(Action<bool, string> expect)
    {
        expect(Dx12Device.CrossAdapterHeapAttempts(resourceHeapTier2: true).SequenceEqual([(0x21u, 65536ul), (0xE1u, 65536ul), (0xE1u, 0ul)])
               && Dx12Device.CrossAdapterHeapAttempts(resourceHeapTier2: false).SequenceEqual([(0xE1u, 65536ul), (0xE1u, 0ul)]),
            "tier 2 tries no category (Adreno), then buffers only (Intel Arc), then the default alignment; tier 1 always names buffers only");
        expect(Dx12Device.CrossAdapterFlagNames(0xE1) == "SHARED | SHARED_CROSS_ADAPTER | DENY_RT_DS_TEXTURES | DENY_NON_RT_DS_TEXTURES"
               && Dx12Device.CrossAdapterFlagNames(0) == "NONE" && Dx12Device.CrossAdapterFlagNames(0x23) == "SHARED | SHARED_CROSS_ADAPTER | 0x2",
            "a refusal is logged with its exact flags by name (unknown bits in hex)");
        var device = Code(SourceProbe.Src("Compositor", "D3D12", "Dx12Device.cs"));
        expect(SourceProbe.InOrder(SourceProbe.Member(device, "public (nint Heap, nint Handle) CreateCrossAdapterHeap("), "CrossAdapterHeapAttempts(", "Device.CreateHeap(desc, out heap)",
                   "Device.CreateCommittedResource(", "AppLog.Write(", "Device.CreateSharedHandle(heap, name, out var handle)"),
            "every heap flag set, then the committed buffer, then one log line naming each refusal, then the shared handle");

        Dx12Device gpu;
        try
        {
            gpu = Dx12Device.Create(new Dx12DeviceOptions { AllowWarp = true, PipelineCacheFolder = "" });
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            expect(false, "a D3D12 device: " + ex.Message);
            return;
        }

        using (gpu)
        {
            const ulong bytes = 256 * 1024;
            var tag = "HandPeg.Golden.601." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
            nint heap = 0, handle = 0, buffer = 0, committed = 0, committedHandle = 0, opened = 0, placed = 0;
            try
            {
                (heap, handle) = gpu.CreateCrossAdapterHeap(bytes, tag + ".h");
                buffer = gpu.PlaceCrossAdapterBuffer(heap, 0, bytes, "golden 601 heap buffer");
                expect(heap != 0 && handle != 0 && buffer != 0, "a cross-adapter heap and its buffer are made on " + gpu.AdapterName);

                // The fallback as CreateCrossAdapterHeap makes it: a committed cross-adapter buffer shared by name, opened and placed back.
                Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), CrossAdapterContract.HeapFlags, D3D12.Buffer(bytes, CrossAdapterContract.ResourceFlags),
                    D3D12.StateCommon, null, out committed), "a committed cross-adapter buffer");
                Com.Check(gpu.Device.CreateSharedHandle(committed, tag + ".c", out committedHandle), "its shared handle");
                opened = gpu.OpenCrossAdapterHeap(tag + ".c");
                placed = opened == 0 ? 0 : gpu.PlaceCrossAdapterBuffer(opened, 0, bytes, "golden 601 committed");
                expect(opened != 0 && placed != 0, "a committed buffer's handle opens (as the buffer itself) and places at offset 0");
                var refused = 0;
                try
                {
                    var wrong = gpu.PlaceCrossAdapterBuffer(opened, 65536, bytes, "golden 601 committed at an offset");
                    Com.Release(ref wrong);
                }
                catch (GpuException ex)
                {
                    refused = ex.Code;
                }

                expect(refused == unchecked((int)0x80070057), "a committed buffer holds one buffer: an offset is refused (E_INVALIDARG)");
            }
            catch (GpuException ex) when (ex.Code is unchecked((int)0x887A0004) or unchecked((int)0x80004001))
            {
                Console.WriteLine(F($"        {gpu.AdapterName} shares nothing across adapters (0x{ex.Code:X8}): the flag rules above still hold"));
            }
            finally
            {
                Com.Release(ref placed);
                Com.Release(ref opened);
                Com.Release(ref committed);
                Com.Release(ref buffer);
                Com.Release(ref heap);
                if (committedHandle != 0)
                    HandPegApp.Native.Kernel32.CloseHandle(committedHandle);
                if (handle != 0)
                    HandPegApp.Native.Kernel32.CloseHandle(handle);
            }
        }
    }

    // ----- 3: CSColorChain against the ported formulas -----

    private static void ColorChainParity(Action<bool, string> expect) => OnWarp(expect, gpu =>
    {
        const int w = 32, h = 16;
        var pixels = new Float4[w * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var a = y < 4 ? 1f : y < 8 ? 0.5f : y < 12 ? 0.25f : x % 4 == 0 ? 0f : 1f;
                var (r, g, b) = ((x + 0.5f) / w, (y + 0.5f) / h, (x * 7 + y * 3) % 16 / 15f);
                pixels[y * w + x] = Quantised(new Float4(r * a, g * a, b * a, a));
            }
        }

        var hue = new GpuEffectPacket(GpuShaderSlot.HueSaturation, 35, 1.3f, 0, 0, 0, 0, 0, 0);
        var temperature = new GpuEffectPacket(GpuShaderSlot.ColorTemperature, 4500, 0.8f, 0.5f, 0, 0, 0, 0, 0);
        var balance = new GpuEffectPacket(GpuShaderSlot.ColorBalance, 0.1f, -0.05f, 0.02f, 0.03f, 0, -0.04f, -0.02f, 0.05f);
        var pair = new GpuEffectPacket(GpuShaderSlot.ColorBalance, 0.06f, 1, 0, 0, 0, 0, 0, 0);
        var chain = new ColorChainConstants { Count = 3, Flags = ColorChain.FlagPremultiplied };
        chain.Ops[0] = ColorChain.Of(ColorOp.HueSaturation, hue, default);
        chain.Ops[1] = ColorChain.Of(ColorOp.Temperature, temperature, default);
        chain.Ops[2] = ColorChain.Of(ColorOp.Balance, balance, pair);

        using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden 601 colour chain");
        gpu.Transient.BeginFrame();
        list.Begin();
        using var source = Upload(gpu, list, pixels, w, h);
        using var output = Dx12Texture.Create(gpu, w, h, Half4, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.UnorderedAccess, "golden 601 colour chain output");
        var draw = Dx12DrawIndices.Of(source.Srv, output.Uav, w, h);
        Dx12Passes.Dispatch(gpu, list, ColorChain.Entry, draw, gpu.Upload.Constants(chain).Gpu, (w + 7) / 8, (h + 7) / 8);
        if (Read(gpu, list, output, w, h, expect) is not { } drawn)
            return;

        var (worst, at, changed) = (0.0, 0, 0);
        for (var i = 0; i < pixels.Length; i++)
        {
            var e = ChainReference(pixels[i], hue, temperature, balance, pair);
            var error = Math.Max(Math.Max(Math.Abs(drawn[i].X - e.X), Math.Abs(drawn[i].Y - e.Y)), Math.Max(Math.Abs(drawn[i].Z - e.Z), Math.Abs(drawn[i].W - e.W)));
            if (!(error <= worst))
                (worst, at) = (double.IsNaN(error) ? double.PositiveInfinity : error, i);
            changed += Math.Abs(e.X - pixels[i].X) + Math.Abs(e.Y - pixels[i].Y) + Math.Abs(e.Z - pixels[i].Z) > 0.01 ? 1 : 0;
        }

        expect(changed > pixels.Length / 2, "the three ops change most pixels (the comparison is not of an unchanged picture)");
        expect(worst <= 2e-3, "one CSColorChain dispatch draws what PSHueSaturation, PSColorTemperature and PSColorBalance draw in turn, within 0.002 (FP16 storage)"
                              + (worst <= 2e-3 ? "" : F($": worst {worst:0.#####} at ({at % w}, {at / w})")));
    });

    // The ported passes in turn on one premultiplied pixel (Effects.hlsl, double precision): unpremultiplied once, each op saturating.
    private static Float4 ChainReference(Float4 p, in GpuEffectPacket hue, in GpuEffectPacket temperature, in GpuEffectPacket balance, in GpuEffectPacket pair)
    {
        double a = p.W;
        var (r, g, b) = a > 0 ? (p.X / a, p.Y / a, p.Z / a) : (0.0, 0.0, 0.0);

        // PSHueSaturation.
        var y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        var (cb, cr) = ((b - y) / 1.8556, (r - y) / 1.5748);
        var (s, k) = Math.SinCos(hue.P0 * Math.PI / 180);
        var (cb2, cr2) = ((cb * k - cr * s) * hue.P1, (cb * s + cr * k) * hue.P1);
        var (hr, hb) = (y + 1.5748 * cr2, y + 1.8556 * cb2);
        (r, g, b) = (Sat(hr), Sat((y - 0.2126 * hr - 0.0722 * hb) / 0.7152), Sat(hb));

        // PSColorTemperature.
        var kelvin = temperature.P0 / 100.0;
        double mr, mg, mb;
        if (kelvin <= 66)
            (mr, mg) = (1, Sat(0.39008157876901960784 * Math.Log(kelvin) - 0.63184144378862745098));
        else
        {
            var t = Math.Max(kelvin - 60, 0);
            (mr, mg) = (Sat(1.29293618606274509804 * Math.Pow(t, -0.1332047592)), Sat(1.12989086089529411765 * Math.Pow(t, -0.0755148492)));
        }

        mb = kelvin >= 66 ? 1 : kelvin <= 19 ? 0 : Sat(0.54320678911019607843 * Math.Log(Math.Max(kelvin - 10, 1e-6)) - 1.19625408914);
        var (nr, ng, nb) = (r + (r * mr - r) * temperature.P1, g + (g * mg - g) * temperature.P1, b + (b * mb - b) * temperature.P1);
        var l0 = Math.Max(r, Math.Max(g, b)) + Math.Min(r, Math.Min(g, b)) + 1e-6;
        var l1 = Math.Max(nr, Math.Max(ng, nb)) + Math.Min(nr, Math.Min(ng, nb)) + 1e-6;
        var keep = l0 / l1;
        (r, g, b) = (Sat(nr + (nr * keep - nr) * temperature.P2), Sat(ng + (ng * keep - ng) * temperature.P2), Sat(nb + (nb * keep - nb) * temperature.P2));

        // PSColorBalance.
        var l = (Math.Max(r, Math.Max(g, b)) + Math.Min(r, Math.Min(g, b))) * 0.5;
        var (or, og, ob) = (r + Push(l, balance.P0, balance.P3, balance.P6), g + Push(l, balance.P1, balance.P4, balance.P7), b + Push(l, balance.P2, balance.P5, pair.P0));
        if (pair.P1 > 0.5)
        {
            var shift = l - (Math.Max(or, Math.Max(og, ob)) + Math.Min(or, Math.Min(og, ob))) * 0.5;
            (or, og, ob) = (or + shift, og + shift, ob + shift);
        }

        return new Float4((float)(Sat(or) * a), (float)(Sat(og) * a), (float)(Sat(ob) * a), (float)a);

        static double Push(double l, double shadow, double mid, double high)
        {
            const double a4 = 4, third = 0.333, scale = 0.7;
            return (shadow * Sat((third - l) * a4 + 0.5) + mid * Sat((l - third) * a4 + 0.5) * Sat((1 - l - third) * a4 + 0.5) + high * Sat((l + third - 1) * a4 + 0.5)) * scale;
        }
    }

    private static double Sat(double v) => Math.Clamp(v, 0, 1);

    // ----- 3: SPD Halation Glow against the reference glow -----

    private static void SpdGlowParity(Action<bool, string> expect) => OnWarp(expect, gpu =>
    {
        const int w = 128, h = 64;
        var pixels = new Float4[w * h];
        var rgba = new float[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                // A dim opaque picture with three bright highlights (what the glow takes).
                var spot = (x - 32) * (x - 32) + (y - 20) * (y - 20) < 36 || (x - 90) * (x - 90) + (y - 40) * (y - 40) < 64 || (x is > 60 and < 66 && y is > 8 and < 56);
                var c = Quantised(spot ? new Float4(1, 0.95f, 0.85f, 1) : new Float4(0.12f + 0.1f * x / w, 0.1f, 0.14f + 0.08f * y / h, 1));
                pixels[y * w + x] = c;
                (rgba[4 * (y * w + x)], rgba[4 * (y * w + x) + 1], rgba[4 * (y * w + x) + 2], rgba[4 * (y * w + x) + 3]) = (c.X, c.Y, c.Z, c.W);
            }
        }

        float[] lanes = [0.8f, 0.6f, 4, 0, 1, 1, 1, 100];
        var reference = CompositorReference.Glow(new CompositorReference.RefImage(w, h, rgba), lanes, h / 1080f);

        // SceneRenderer.SpdGlow's steps: the picture's linear copy, the bright SPD pyramid, the gathered glow added in linear light.
        using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden 601 spd glow");
        gpu.Transient.BeginFrame();
        list.Begin();
        using var source = Upload(gpu, list, pixels, w, h);
        using var linear = Dx12Texture.Create(gpu, w, h, Half4, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.UnorderedAccess, "golden 601 linear");
        using var output = Dx12Texture.Create(gpu, w, h, Half4, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.UnorderedAccess, "golden 601 glow output");
        using var pyramid = new Dx12Pyramid(gpu);
        var looked = Dx12Passes.Look(gpu, list, LookConstants.Neutral, LookStage.Premultiplied | LookStage.LinearOut, source.Srv, Dx12Bindless.NullTexture2D, linear.Uav, w, h);
        linear.Use(list, Dx12Usage.ShaderResource);
        var built = pyramid.Build(list, linear.Srv, w, h, bright: true, threshold: Math.Clamp(lanes[1], 0, 1));
        var glowed = Dx12Passes.Glow(gpu, list, pyramid, source.Srv, output.Uav, w, h, lanes[0] * Math.Clamp(lanes[7] / 100, 0, 1), (1f, 1f, 1f), Math.Clamp(lanes[2] / 8, 0, 1), halation: false);
        expect(looked && built && glowed, "the SPD glow's three dispatches run (CSLook linear copy, the bright pyramid, the gather)");
        if (Read(gpu, list, output, w, h, expect) is not { } drawn)
            return;

        var (brighter, error) = (0, 0.0);
        for (var i = 0; i < pixels.Length; i++)
        {
            brighter += Luma(drawn[i].X, drawn[i].Y, drawn[i].Z) > Luma(pixels[i].X, pixels[i].Y, pixels[i].Z) + 0.01 ? 1 : 0;
            var d = Luma(drawn[i].X, drawn[i].Y, drawn[i].Z) - Luma(reference.Rgba[4 * i], reference.Rgba[4 * i + 1], reference.Rgba[4 * i + 2]);
            error += d * d;
        }

        var db = error <= 0 ? 99 : Math.Min(99, 10 * Math.Log10(pixels.Length / error));
        var (defaultOn, gate) = (ComputeFxDefaults.SpdGlowOn, ComputeFxDefaults.SpdGlowParityDb);
        Console.WriteLine(F($"        SPD Halation Glow against the reference glow: luma {db:0.0} dB (gate {gate:0} dB; the default is {(defaultOn ? "on" : "off")})"));
        expect(brighter > 50 && double.IsFinite(db), "the SPD glow lights the highlights' surroundings and its parity is measured");
        expect(!defaultOn || db >= gate,
            F($"SPD glow is a default only while it holds {gate:0} dB of luma against the reference glow ({db:0.0} dB measured): a miss ships it default-off (user decision)"));
    });

    // ----- 3: strip yield, VCN motion, slow-slot telemetry -----

    private static void StripYieldSlowSlot(Action<bool, string> expect)
    {
        var strip = Code(SourceProbe.Src("Services", "GpuProgramStrip.cs"));
        expect(SourceProbe.InOrder(SourceProbe.Member(strip, "private ThumbnailSheet? DrawSheet("), "if (!YieldToPlayback(job))", "job.Held = !job.Token.IsCancellationRequested;",
                   "EnsureCurrentAdapter();", "!Start()", "client.Publish()", "if (!MayGoOn(job))")
               && SourceProbe.Member(strip, "private static bool YieldToPlayback(").Contains("job.Pause is not { } pause || !pause()", StringComparison.Ordinal),
            "a sheet yields to playback and scrub holds before its worker starts or loads a source table, then before every cell");
        var motion = Code(SourceProbe.Src("Compositor", "SceneRenderer.Motion.cs"));
        expect(SourceProbe.InOrder(SourceProbe.Member(motion, "private GpuTexture? HardwareFlowOf("), "if (!HardwareMotionNow)", "return null;", "HardwareMotion.TryCreate("),
            "hardware EstimateMotion declines before any estimator work while playing on AMD VCN");
        expect(!SceneRenderer.HardwareMotionLive(true, false, 0x1002) && SceneRenderer.HardwareMotionLive(true, true, 0x1002) && SceneRenderer.HardwareMotionLive(true, false, 0x8086),
            "the shader solve only while playing live on AMD; export keeps the estimator, other vendors keep it while playing");

        var slots = new float[128];
        (slots[(int)GpuShaderSlot.HalationGlow], slots[(int)GpuShaderSlot.TransformComposite], slots[0]) = (3.5f, 1.25f, 0.5f);
        var (slot, ms) = PassTimer.TopSlot(slots);
        expect(slot == (int)GpuShaderSlot.HalationGlow && ms == 3.5f, "the slowest PassTimer slot is named");
        var line = GpuPreviewEngine.SlowSlotLine(9.5, slot, ms, 7.25f);
        expect(GpuPreviewEngine.SlowSlotOwed(GpuPreviewEngine.BigCardDrawMs + 0.1, bigCardOnAc: true) && !GpuPreviewEngine.SlowSlotOwed(GpuPreviewEngine.BigCardDrawMs, true)
               && line.Contains("HalationGlow", StringComparison.Ordinal) && line.Contains("3.50 ms GPU of 7.25 ms", StringComparison.Ordinal),
            "a big card's draw past 8 ms asks for its timings once, and the Dynamic Preview Scaling line names the slot and its GPU ms");
        var scaling = Code(SourceProbe.Src("Services", "GpuPreviewEngine.Scaling.cs"));
        expect(SourceProbe.InOrder(SourceProbe.Member(scaling, "private void CountFrame("), "var slow = SlowByDraw(", "NoteSlowSlot(control.LastDrawMs, control.LastFrameGpuMs);")
               && SourceProbe.Member(scaling, "private void EndScaledRun(").Contains("(_slotTimingOwed, _slotAskedAt) = (false, float.NaN);", StringComparison.Ordinal),
            "every counted frame feeds the slow-slot telemetry, and a run's end drops an ask still outstanding");
    }

    // ----- Helpers -----

    private static void OnWarp(Action<bool, string> expect, Action<Dx12Device> body)
    {
        Dx12Device gpu;
        try
        {
            gpu = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = true, AllowWarp = true, PipelineCacheFolder = "" });
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            expect(false, "a D3D12 WARP device: " + ex.Message);
            return;
        }

        using (gpu)
            body(gpu);
    }

    private static Float4 Quantised(Float4 p) => new((float)(Half)p.X, (float)(Half)p.Y, (float)(Half)p.Z, (float)(Half)p.W);

    private static double Luma(double r, double g, double b) => 0.2126 * Sat(r) + 0.7152 * Sat(g) + 0.0722 * Sat(b);

    private static Dx12Texture Upload(Dx12Device gpu, Dx12CommandList list, Float4[] pixels, int w, int h)
    {
        var texture = Dx12Texture.Create(gpu, w, h, Half4, D3D12.ResourceFlagNone, Dx12Usage.CopyDest, "golden 601 source");
        var (footprint, total) = texture.Footprint();
        var slice = gpu.Upload.Allocate(total, D3D12.TexturePlacementAlignment);
        for (var y = 0; y < h; y++)
        {
            var row = (Half*)(slice.Cpu + footprint.Offset + (ulong)y * footprint.RowPitch);
            for (var x = 0; x < w; x++)
            {
                var p = pixels[y * w + x];
                (row[4 * x], row[4 * x + 1], row[4 * x + 2], row[4 * x + 3]) = ((Half)p.X, (Half)p.Y, (Half)p.Z, (Half)p.W);
            }
        }

        var from = new TextureCopyLocation
        {
            Resource = slice.Resource,
            Type = TextureCopyLocation.TypePlacedFootprint,
            FootprintOffset = slice.Offset + footprint.Offset,
            FootprintFormat = footprint.Format,
            FootprintWidth = footprint.Width,
            FootprintHeight = footprint.Height,
            FootprintDepth = footprint.Depth,
            FootprintRowPitch = footprint.RowPitch,
        };
        var to = new TextureCopyLocation { Resource = texture.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
        list.FlushBarriers();
        list.List.CopyTextureRegion(&to, 0, 0, 0, &from, null);
        texture.Use(list, Dx12Usage.ShaderResource);
        return texture;
    }

    // Submits the list and reads the RGBA16F output back; null (with a failed line) when the GPU does not finish.
    private static Float4[]? Read(Dx12Device gpu, Dx12CommandList list, Dx12Texture output, int w, int h, Action<bool, string> expect)
    {
        output.Use(list, Dx12Usage.CopySource);
        var (footprint, total) = output.Footprint();
        Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(total), D3D12.StateCopyDest, null, out var readback), "readback");
        try
        {
            output.CopyTo(list, readback);
            var done = list.Submit();
            gpu.Upload.EndFrame(done);
            gpu.Descriptors.EndFrame(done);
            if (!gpu.Graphics.Fence.Wait(done, 10000))
            {
                expect(false, "the GPU finished the frame");
                return null;
            }

            var resource = new D3D12ResourceRef(readback);
            Com.Check(resource.Map(writeOnly: false, out var mapped), "Map");
            try
            {
                var pixels = new Float4[w * h];
                for (var y = 0; y < h; y++)
                {
                    var row = (Half*)((byte*)mapped + footprint.Offset + (ulong)y * footprint.RowPitch);
                    for (var x = 0; x < w; x++)
                        pixels[y * w + x] = new Float4((float)row[4 * x], (float)row[4 * x + 1], (float)row[4 * x + 2], (float)row[4 * x + 3]);
                }

                return pixels;
            }
            finally
            {
                resource.Unmap();
            }
        }
        finally
        {
            Com.Release(ref readback);
        }
    }

    private static Assembly? WorkerAssembly()
    {
        var bin = Path.Combine(SourceProbe.Root, "tools", "AiWorker", "bin");
        if (!Directory.Exists(bin))
            return null;
        var configuration = AppContext.BaseDirectory.Contains(@"\Release\", StringComparison.OrdinalIgnoreCase) ? @"\Release\" : @"\Debug\";
        var path = Directory.GetFiles(bin, "HandPeg.AiWorker.dll", SearchOption.AllDirectories)
            .OrderByDescending(p => p.Contains(configuration, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        return path is null ? null : Assembly.LoadFrom(path);
    }

    private static bool Has(string text, string token) => text.Contains(token, StringComparison.Ordinal);

    // The text without whole-line and trailing // comments (source scans must find code, not a mention).
    private static string Code(string text) =>
        Regex.Replace(Regex.Replace(text, @"^\s*//.*$", "", RegexOptions.Multiline), @"\s//[^""\r\n]*$", "", RegexOptions.Multiline);

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
