using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using HandPegApp;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Models.Effects;
using HandPegApp.Services;
using HandPegApp.Tools.AiWorker;
using Float4 = System.Numerics.Vector4;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0.1 regression goldens beside the Wave 0 contract (WaveContract6_0_1Tests): the Smart Lasso worker's placement and SAM 2 / EdgeSAM
/// binding check (its rules compiled in, GoldenTests.csproj) with its message surfaced, cross-adapter heap creation (the flag sets in order,
/// then a buffer placed on one device, opened and placed on another and a fenced copy across), the fused colour chain against the ported
/// passes through the live renderer (Color Studio's curve and LUT, partial alpha), SPD Halation Glow against the reference glow (the
/// default's parity gate), compute FX overlapped on the async compute queue, and the strip's yield, disposal and slow-slot telemetry.
/// </summary>
public static unsafe partial class Pass601Tests
{
    private const uint Half4 = Dxgi12Format.R16G16B16A16Float;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("pass-601-lasso-worker", "# 1: payload stills staged, DML-on-queue fallback, SAM 2 / EdgeSAM binding check and its message on the status line.", LassoWorker);
        yield return GoldenKit.Case("pass-601-cross-adapter-heap", "# 2: cross-adapter heap flag sets in order, exact-flag names, a buffer crossing both ways (the Arc making its own heap), every word compared.", CrossAdapterHeap);
        yield return GoldenKit.Case("pass-601-color-chain-parity", "# 3: the fused colour chain against the ported passes through SceneRenderer (Color Studio tables, partial alpha).", ColorChainParity);
        yield return GoldenKit.Case("pass-601-spd-glow-parity", "# 3: SPD Halation Glow against the reference glow; a default only above ComputeFxDefaults.SpdGlowParityDb.", SpdGlowParity);
        yield return GoldenKit.Case("pass-601-async-compute-overlap", "# 3/6: a colour chain beside its blur fill runs on the async compute queue; without one it stays dependent.", AsyncComputeOverlap);
        yield return GoldenKit.Case("pass-601-strip-yield-slow-slot", "# 3: the strip yields before any decoder work and ends with its strip, VCN motion yields while playing, slow frames name their slot.", StripYieldSlowSlot);
    }

    // ----- 1: Smart Lasso -----

    private static void LassoWorker(Action<bool, string> expect)
    {
        expect(!SegmentationHandler.DmlOnQueue(0) && SegmentationHandler.DmlOnQueue(7),
            "a payload still (RingFrame 0) never binds DirectML on the compute queue; a ring still does");
        expect(SegmentationHandler.EmbeddingInputs(AiModelId.Sam2).SequenceEqual(["image_embed", "high_res_feats_0", "high_res_feats_1"])
               && SegmentationHandler.EmbeddingInputs(AiModelId.EdgeSam).Length == 0,
            "sam2_hiera_small's decoder must take image_embed and both high-resolution feature maps by name; EdgeSAM whichever outputs it names");
        expect(SegmentationHandler.RequiredPrompts(AiModelId.Sam2).SequenceEqual(["point_coords", "point_labels"])
               && SegmentationHandler.RequiredPrompts(AiModelId.EdgeSam).SequenceEqual(["point_coords", "point_labels"]),
            "review F14: both models' decoders must take the clicks (point_coords and point_labels)");

        const int f32 = OrtSession.TensorFloat, i32 = OrtSession.TensorInt32, i64 = OrtSession.TensorInt64, boolean = 9, f16 = OrtSession.TensorFloat16;
        string[] sam2 = ["image_embed", "high_res_feats_0", "high_res_feats_1"];
        string[] sam2Decoder = [.. sam2, "point_coords", "point_labels", "mask_input", "has_mask_input", "orig_im_size"];
        string? Problem(AiModelId model, string[] outputs, int[] outputTypes, string[] decoder, int[] decoderTypes) =>
            SegmentationHandler.BindingProblem(model == AiModelId.Sam2 ? "SAM 2" : "EdgeSAM", SegmentationHandler.EmbeddingInputs(model),
                SegmentationHandler.RequiredPrompts(model), outputs, outputTypes, decoder, decoderTypes);
        expect(Problem(AiModelId.Sam2, sam2, [f32, f32, f32], sam2Decoder, [f32, f32, f32, f32, f32, f32, f32, i32]) is null
               && Problem(AiModelId.Sam2, sam2, [f16, f16, f16], sam2Decoder, [f16, f16, f16, f32, f32, f32, f32, i64]) is null,
            "sam2_hiera_small binds: its three embeddings by name, orig_im_size int32 or int64, float16 exports too");
        expect(Problem(AiModelId.EdgeSam, ["image_embeddings"], [f32], ["image_embeddings", "point_coords", "point_labels"], [f32, f32, f32]) is null,
            "EdgeSAM binds: its image embeddings by name and two prompt inputs");
        var missing = Problem(AiModelId.Sam2, ["image_embed", "high_res_feats_0"], [f32, f32], sam2Decoder, [f32, f32, f32, f32, f32, f32, f32, i32]);
        var unknown = Problem(AiModelId.Sam2, sam2, [f32, f32, f32], [.. sam2Decoder, "foo_scale"], [f32, f32, f32, f32, f32, f32, f32, i32, f32]);
        var flagged = Problem(AiModelId.Sam2, sam2, [f32, f32, f32], sam2Decoder, [f32, f32, f32, f32, f32, f32, f32, boolean]);
        var integer = Problem(AiModelId.EdgeSam, ["image_embeddings"], [i64], ["image_embeddings", "point_coords", "point_labels"], [i64, f32, f32]);
        var unfed = Problem(AiModelId.EdgeSam, ["image_embeddings"], [f32], ["point_coords", "point_labels"], [f32, f32]);
        expect(missing?.Contains("high_res_feats_1", StringComparison.Ordinal) == true && unknown?.Contains("foo_scale", StringComparison.Ordinal) == true
               && flagged?.Contains("bool", StringComparison.Ordinal) == true && integer?.Contains("int64", StringComparison.Ordinal) == true
               && unfed?.Contains("none of the encoder's outputs", StringComparison.Ordinal) == true,
            "a mismatched export names the tensor and its element type (a missing feature map, an unknown input, a bool prompt, an integer embedding)");

        // Review F14 / F6: both ends of an embedding must be float or float16 with matching element type, and click prompts must exist.
        var boolEmbedding = Problem(AiModelId.Sam2, sam2, [f32, f32, f32], sam2Decoder, [boolean, f32, f32, f32, f32, f32, f32, i32]);
        var intEmbedding = Problem(AiModelId.EdgeSam, ["image_embeddings"], [f32], ["image_embeddings", "point_coords", "point_labels"], [i64, f32, f32]);
        var f32ToF16Embedding = Problem(AiModelId.Sam2, sam2, [f32, f32, f32], sam2Decoder, [f16, f32, f32, f32, f32, f32, f32, i32]);
        var f16ToF32Embedding = Problem(AiModelId.EdgeSam, ["image_embeddings"], [f16], ["image_embeddings", "point_coords", "point_labels"], [f32, f32, f32]);
        var noLabels = Problem(AiModelId.Sam2, sam2, [f32, f32, f32], [.. sam2, "point_coords", "mask_input", "has_mask_input", "orig_im_size"], [f32, f32, f32, f32, f32, f32, i32]);
        var noCoords = Problem(AiModelId.EdgeSam, ["image_embeddings"], [f32], ["image_embeddings", "point_labels"], [f32, f32]);
        expect(boolEmbedding?.Contains("image_embed", StringComparison.Ordinal) == true && boolEmbedding.Contains("bool", StringComparison.Ordinal)
               && intEmbedding?.Contains("int64", StringComparison.Ordinal) == true,
            "review F14: a float embedding into a decoder input of another element type (bool, int64) is refused, naming the input and its type");
        expect(f32ToF16Embedding?.Contains("image_embed", StringComparison.Ordinal) == true && f32ToF16Embedding.Contains("float16", StringComparison.Ordinal)
               && f16ToF32Embedding?.Contains("image_embeddings", StringComparison.Ordinal) == true && f16ToF32Embedding.Contains("float16", StringComparison.Ordinal),
            "review F6: a decoder embedding input whose float/float16 precision disagrees with the encoder output is refused, naming tensor and types");
        expect(noLabels?.Contains("point_labels", StringComparison.Ordinal) == true && noCoords?.Contains("point_coords", StringComparison.Ordinal) == true,
            "review F14: a decoder without point_coords or point_labels is refused before any click reaches it");
        // Review A1-1: A, B, then A again through the worker's own cache rule (SegmentationHandler.Forgets, Kept) and the editor's retry
        // (MaskDrawWindow.LassoEmbedAgain). The last A joined the first; B's embed (Param1 1), queued before that click's decode, forgets A and
        // the decode answers NoEmbedding; the click embeds A once more (Param1 0: it forgot what the worker holds) and decodes it.
        var cache = new List<(long Key, AiModelId Model)>();
        void Embed(long key, bool keep)
        {
            cache.RemoveAll(e => SegmentationHandler.Forgets(keep, e.Key, e.Model, key, AiModelId.Sam2));
            if (!cache.Contains((key, AiModelId.Sam2)))
                cache.Insert(0, (key, AiModelId.Sam2));
            while (cache.Count > SegmentationHandler.Kept)
                cache.RemoveAt(cache.Count - 1);
        }

        AiJobStatus Decode(long key) => cache.Contains((key, AiModelId.Sam2)) ? AiJobStatus.Done : AiJobStatus.NoEmbedding;
        Embed(10, keep: false);
        Embed(1, keep: true);
        Embed(2, keep: true);
        var lost = Decode(1);
        var again = MaskDrawWindow.LassoEmbedAgain(lost, attempt: 0);
        if (again)
            Embed(1, keep: false);
        var found = Decode(1);
        expect(lost == AiJobStatus.NoEmbedding && again && found == AiJobStatus.Done && !MaskDrawWindow.LassoEmbedAgain(AiJobStatus.NoEmbedding, attempt: 1)
               && !MaskDrawWindow.LassoEmbedAgain(AiJobStatus.Done, 0) && !MaskDrawWindow.LassoEmbedAgain(AiJobStatus.Failed, 0),
            "review A1-1: A, B, then A again: B's queued embed forgets A before the last decode, so that click embeds A once more and decodes it (once, never a loop)");
        var lasso = Code(SourceProbe.Src("Dialogs", "MaskDrawWindow.SmartLasso.cs"));
        expect(SourceProbe.InOrder(SourceProbe.Member(lasso, "private async Task<(LassoOutcome Outcome, List<List<Point>>? Outlines)> SegmentAsync("),
                   "for (var attempt = 0; ; attempt++)", "if (_lassoEmbedded != picture.Key || _lassoModel != model)", "EmbedAsync(request, picture.Key, model, ticket)",
                   "AiJobKind.SegmentDecode", "_lassoEmbedded = 0;", "if (!LassoEmbedAgain(decode.Status, attempt))", "break;")
               && Has(Code(SourceProbe.Repo("tools", "AiWorker", "SegmentationHandler.cs")), "Evict(e => Forgets(keep, e.Key, e.Model, key, model));"),
            "review A1-1: a NoEmbedding decode embeds the still again within the same request; the worker forgets by that same rule");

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
        var sessions = SourceProbe.Member(segmentation, "private (OrtSession Encoder, OrtSession Decoder) Sessions(");
        expect(SourceProbe.InOrder(sessions, "onQueue &= !_queueRefused.Contains(model);", "_sessions.TryGetValue((model, onQueue), out var made)",
                   "var placed = encoder.OnQueue && decoder.OnQueue;", "_queueRefused.Add(model);", "_sessions.TryGetValue((model, false), out var staged)",
                   "return _sessions[(model, placed)] = (encoder, decoder);"),
            "review F7: a pair is cached where it runs; a refused queue bind is remembered and its staged pair is the model's only one");
        expect(Has(segmentation, "Named(name, \"orig_im_size\", [2], PaddedSize)") && Has(segmentation, "PaddedSize = [Side, Side]"),
            "orig_im_size is the padded square the encoder saw, so SAM 2's straight-interpolated mask lines up with the picture");

        // v6.1.0: Smart Lasso inline busy indicator + Cancel, top-bar Activity/Render Queue AI progress & Cancel, and OrtSession secondary DML audit fixes.
        var mainXaml = SourceProbe.Src("MainWindow.xaml");
        var queueXaml = SourceProbe.Src("Views", "RenderQueuePane.xaml");
        var ortDevice = Code(SourceProbe.Repo("tools", "AiWorker", "OrtSession.Device.cs"));
        var ort = Code(SourceProbe.Repo("tools", "AiWorker", "OrtSession.cs"));
        expect(Has(lasso, "InitializeSmartLassoBusyOverlay") && Has(lasso, "CancelLasso()")
               && Has(lasso, "WorkScheduler.Track(new WorkSpec($\"Smart Lasso: preparing")
               && Has(lasso, "AiDownloads.EnsureAsync(model, progress, cancel)"),
            "Smart Lasso shows an inline busy indicator + Cancel button during cold download/compile and surfaces cold compile in top-bar Activity");
        expect(mainXaml.Contains("PercentText", StringComparison.Ordinal) && mainXaml.Contains("ActiveBadgeText", StringComparison.Ordinal)
               && mainXaml.Contains("MouseLeftButtonDown=\"TitleStatus_MouseEnter\"", StringComparison.Ordinal)
               && queueXaml.Contains("WorkScheduler.Items", StringComparison.Ordinal) && queueXaml.Contains("ActiveTaskCancel_Click", StringComparison.Ordinal),
            "top-bar Activity/Render Queue popover, header badge, and RenderQueuePane surface live percentage and 1-click Cancel for active AI tasks");
        expect(Has(ortDevice, "DirectMlAdapter(PlacementIndex)") && Has(ortDevice, "if (rank > 0)")
               && Has(ort, "if (rank > 0)") && Has(ort, "if (data != null)"),
            "OrtSession tags DML memory info with the placement adapter index (not hardcoded 0) and guards rank-0 / null tensor reads");
    }

    // ----- 2: cross-adapter heaps -----

    private static void CrossAdapterHeap(Action<bool, string> expect, System.Text.StringBuilder text)
    {
        (uint, uint, ulong)[] expectedAttempts =
        [
            (D3D12.HeapTypeDefault, 0x21u, 65536ul),
            (D3D12.HeapTypeDefault, 0x21u, 0ul),
            (D3D12.HeapTypeCustom, 0x21u, 65536ul),
            (D3D12.HeapTypeCustom, 0x21u, 0ul),
            (D3D12.HeapTypeDefault, 0xE1u, 65536ul),
            (D3D12.HeapTypeDefault, 0xE1u, 0ul),
        ];
        expect(Dx12Device.CrossAdapterHeapAttempts(resourceHeapTier2: true).SequenceEqual(expectedAttempts)
               && Dx12Device.CrossAdapterHeapAttempts(resourceHeapTier2: false).SequenceEqual(expectedAttempts),
            "all resource heap tiers (including Tier 1 like Intel Arc A310) try 0x21 (64 KB, 0), then HeapTypeCustom(L0) + 0x21 (64 KB, 0), before 0xE1");
        expect(Dx12Device.CrossAdapterFlagNames(0xE1) == "SHARED | SHARED_CROSS_ADAPTER | DENY_RT_DS_TEXTURES | DENY_NON_RT_DS_TEXTURES"
               && Dx12Device.CrossAdapterFlagNames(0) == "NONE" && Dx12Device.CrossAdapterFlagNames(0x23) == "SHARED | SHARED_CROSS_ADAPTER | 0x2",
            "a refusal is logged with its exact flags by name (unknown bits in hex)");
        var device = Code(SourceProbe.Src("Compositor", "D3D12", "Dx12Device.cs"));
        var create = SourceProbe.Member(device, "public (nint Heap, nint Handle) CreateCrossAdapterHeap(");
        expect(SourceProbe.InOrder(create, "CrossAdapterHeapAttempts(", "Device.CreateHeap(desc, out heap)", "AppLog.Write(", "Device.CreateSharedHandle(heap, name, out var handle)")
               && !create.Contains("CreateCommittedResource", StringComparison.Ordinal),
            "review F11: every heap flag set in order, one log line naming each refusal, then the heap's shared handle (a heap the consumer places its buffers in)");

        // Review F11 / A1-3: the supported path end to end and both ways between the primary and the other adapter (the Arc where there is
        // one, else WARP beside a GPU): each side makes the heap, places and fills its buffer, the other opens and places it, and a copy made
        // there behind the shared fence compares every word. The Arc's own CreateCrossAdapterHeap (its 0x80070057) runs on the way back.
        Dx12Device? primary = null, other = null;
        GpuAdapter? arc = null;
        try
        {
            try
            {
                primary = Dx12Device.Create(new Dx12DeviceOptions { AllowWarp = true, PipelineCacheFolder = "" });
                arc = GpuAdapters.All.FirstOrDefault(a => a.VendorId == 0x8086 && a.Integrated != true && a.Luid != 0 && a.Luid != primary.AdapterLuid);
                other = Dx12Device.Create(arc is { } card
                    ? new Dx12DeviceOptions { Luid = card.Luid, AllowWarp = false, PipelineCacheFolder = "" }
                    : new Dx12DeviceOptions { ForceWarp = !primary.IsWarp, AllowWarp = true, PipelineCacheFolder = "" });
            }
            catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                expect(false, "two D3D12 devices: " + ex.Message);
                return;
            }

            var there = Cross(primary, other);
            var back = Cross(other, primary);
            Console.WriteLine(F($"        cross-adapter heap: {primary.AdapterName} -> {other.AdapterName}{(arc is null ? "" : " (the Arc)")}: {there.Outcome}{there.Why}; back: {back.Outcome}{back.Why}"));

            // Review A1-4: a pair that makes no cross-adapter heap or fence at all is a skip, written into the golden text and never a pass. The
            // Arc is the adapter this pass fixes, so a refusal there fails, as does a skip on the designated harness run (MultiGpu60B2Tests).
            var required = Environment.GetEnvironmentVariable(MultiGpu60B2Tests.RequireCrossAdapterVariable) == "1";
            if (arc is null && !required && there.Outcome != Crossing.Failed && back.Outcome != Crossing.Failed
                && (there.Outcome == Crossing.Unsupported || back.Outcome == Crossing.Unsupported))
            {
                text.Append("skipped: this adapter pair makes no cross-adapter heap or fence (nothing crossed, nothing compared)\n");
                return;
            }

            expect(there.Outcome == Crossing.Arrived,
                "review A1-4: the primary's heap and buffer, filled there, open and place on the other adapter, and its fenced copy compares every word");
            expect(back.Outcome == Crossing.Arrived,
                "review A1-3: the other adapter (the Arc where there is one) makes, places and fills the heap's buffer itself, and the primary's fenced copy compares every word");
        }
        finally
        {
            other?.Dispose();
            primary?.Dispose();
        }
    }

    private enum Crossing
    {
        Arrived,
        Unsupported,
        Failed,
    }

    // One way across: Arrived only once every word of a 256 KB buffer, filled on `producer`, was read back on `consumer` and compared.
    // Unsupported only when `producer` makes no cross-adapter heap or fence at all (DXGI_ERROR_UNSUPPORTED, E_NOTIMPL); anything else that
    // goes wrong (an open, a placement, a copy, a wait, a word) is Failed, with why.
    private static (Crossing Outcome, string Why) Cross(Dx12Device producer, Dx12Device consumer)
    {
        const ulong bytes = 256 * 1024;
        var words = (int)(bytes / 4);
        static uint Pattern(int i) => unchecked((uint)i * 2654435761u + 0x9E37u);
        var tag = "HandPeg.Golden.601." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "." + Environment.TickCount64.ToString(CultureInfo.InvariantCulture);
        nint heap = 0, handle = 0, buffer = 0, fenceHandle = 0, opened = 0, placed = 0, upload = 0, readback = 0;
        Dx12Fence? fence = null, openedFence = null;
        Dx12CommandList? produce = null, consume = null;
        try
        {
            try
            {
                (heap, handle) = producer.CreateCrossAdapterHeap(bytes, tag + ".h");
                (fence, fenceHandle) = producer.CreateCrossAdapterFence(tag + ".f");
            }
            catch (GpuException ex) when (ex.Code is unchecked((int)0x887A0004) or unchecked((int)0x80004001))
            {
                return (Crossing.Unsupported, F($" ({producer.AdapterName} makes no cross-adapter heap or fence: 0x{ex.Code:X8})"));
            }

            buffer = producer.PlaceCrossAdapterBuffer(heap, 0, bytes, "golden 601 out");
            Com.Check(producer.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeUpload), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateGenericRead, null, out upload), "golden 601 upload");
            Com.Check(new D3D12ResourceRef(upload).Map(writeOnly: true, out var written), "golden 601 map");
            for (var i = 0; i < words; i++)
                ((uint*)written)[i] = Pattern(i);
            new D3D12ResourceRef(upload).Unmap();
            produce = Dx12CommandList.Create(producer, producer.Copy, "golden 601 out");
            produce.Begin();
            produce.CopyBuffer(buffer, 0, upload, 0, bytes);
            _ = produce.Submit();
            AiTensorBridge.Signal(producer.Copy, fence, 1);

            opened = consumer.OpenCrossAdapterHeap(tag + ".h");
            openedFence = consumer.OpenCrossAdapterFence(tag + ".f");
            if (opened == 0 || openedFence is null)
                return (Crossing.Failed, F($" ({consumer.AdapterName} could not open the heap or fence it was named)"));
            placed = consumer.PlaceCrossAdapterBuffer(opened, 0, bytes, "golden 601 in");
            var signalled = openedFence.Wait(1, 5000);
            Com.Check(consumer.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateCopyDest, null, out readback), "golden 601 readback");
            consume = Dx12CommandList.Create(consumer, consumer.Copy, "golden 601 in");
            consume.Begin();
            consume.CopyBuffer(readback, 0, placed, 0, bytes);
            var copied = consumer.Copy.Fence.Wait(consume.Submit(), 5000);
            Com.Check(new D3D12ResourceRef(readback).Map(writeOnly: false, out var read), "golden 601 map back");
            var differing = 0;
            for (var i = 0; i < words; i++)
                differing += ((uint*)read)[i] == Pattern(i) ? 0 : 1;
            new D3D12ResourceRef(readback).Unmap();
            return signalled && copied && differing == 0
                ? (Crossing.Arrived, "")
                : (Crossing.Failed, F($" (fence signalled {signalled}, copy done {copied}, {differing} of {words} words differ)"));
        }
        catch (GpuException ex)
        {
            return (Crossing.Failed, F($" (0x{ex.Code:X8}: {ex.Message})"));
        }
        finally
        {
            _ = producer.WaitIdle(5000);
            _ = consumer.WaitIdle(5000);
            produce?.Dispose();
            consume?.Dispose();
            openedFence?.Dispose();
            Com.Release(ref placed);
            Com.Release(ref opened);
            Com.Release(ref readback);
            Com.Release(ref upload);
            Com.Release(ref buffer);
            Com.Release(ref heap);
            fence?.Dispose();
            if (fenceHandle != 0)
                HandPegApp.Native.Kernel32.CloseHandle(fenceHandle);
            if (handle != 0)
                HandPegApp.Native.Kernel32.CloseHandle(handle);
        }
    }

    // ----- 3: the fused colour chain against the ported passes, through the renderer -----

    // Review F18: the same stack (Color Studio with its curve and LUT, Hue / Saturation, Color Temperature, Color Balance) drawn by SceneRenderer
    // with the fused kernels on (one CSColorChain dispatch, counted) and off (the ported passes), over a still with partial alpha.
    private static void ColorChainParity(Action<bool, string> expect)
    {
        using var rig = new SceneRig();
        var (studio, tables) = StudioPackets();
        GpuEffectPacket[] stack =
        [
            studio, tables,
            new(GpuShaderSlot.HueSaturation, 35, 1.3f, 0, 0, 0, 0, 0, 0),
            new(GpuShaderSlot.ColorTemperature, 4500, 0.8f, 0.5f, 0, 0, 0, 0, 0),
            new(GpuShaderSlot.ColorBalance, 0.1f, -0.05f, 0.02f, 0.03f, 0, -0.04f, -0.02f, 0.05f),
            new(GpuShaderSlot.ColorBalance, 0.06f, 1, 0, 0, 0, 0, 0, 0),
        ];
        var layer = StillLayer(stack);
        using var fused = rig.Renderer();
        using var ported = rig.Renderer();
        (fused.Fused, ported.Fused) = (FusedKernel.Look, FusedKernel.None);
        var plain = StillLayer([]);
        var source = rig.Draw(ported, plain);
        var before = fused.ComputeStats.Dispatches;
        var chained = rig.Draw(fused, layer);
        var dispatched = fused.ComputeStats.Dispatches - before;
        var reference = rig.Draw(ported, layer);
        var (worst, at) = chained.Against(reference);
        var (changed, _) = reference.Against(source);
        Console.WriteLine(F($"        fused colour chain against the ported passes: worst {worst:0.#####} at ({at % SceneWidth}, {at / SceneWidth}); the stack moves pixels by up to {changed:0.###}"));
        expect(dispatched == 1 && ported.ComputeStats.Dispatches == 0, "the fused renderer draws the six packets as one CSColorChain dispatch; the ported renderer as passes");
        expect(source.Partial() > SceneWidth * SceneHeight / 4 && changed > 0.05, "the picture has partial alpha and the stack changes it (the comparison is not of an unchanged picture)");
        expect(worst <= 4e-3, "one CSColorChain dispatch draws what PSColorStudio (curve and LUT), PSHueSaturation, PSColorTemperature and PSColorBalance draw in turn, within 0.004");
    }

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
        expect(looked && built && glowed, "the SPD glow's three stages run (CSLook linear copy, the bright pyramid, the gather)");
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
            F($"SPD glow is a default only while it holds {gate:0} dB of luma against the reference glow: a miss ships it default-off (user decision)"));

        // Review F13: every dispatch counts as it is issued (the linear copy, the downsample, each upsample and the composite).
        var stats = new AsyncComputeStats();
        stats.Record(overlapped: false, AsyncComputeDecline.Policy);
        stats.Record(overlapped: false, AsyncComputeDecline.Policy);
        stats.Record(overlapped: false, AsyncComputeDecline.Policy, pyramid.Levels);
        expect(stats.Dispatches == 2 + pyramid.Levels && stats.Declined(AsyncComputeDecline.Policy) == stats.Dispatches && pyramid.Levels > 1,
            "review F13: SPD glow's dispatches are counted one by one on the queue that ran them (2 + its pyramid's levels here)");
        var fused = Code(SourceProbe.Src("Compositor", "SceneRenderer.Fused.cs"));
        expect(SourceProbe.InOrder(SourceProbe.Member(fused, "private GpuTexture? SpdGlow("), "Dx12Passes.Look(", "_computeStats.Record(overlapped: false, ComputeDecline(d3d12));",
                   "_glowPyramid.Build(", "_computeStats.Record(overlapped: false, ComputeDecline(d3d12));", "Dx12Passes.Glow(",
                   "_computeStats.Record(overlapped: false, ComputeDecline(d3d12), _glowPyramid.Levels);"),
            "review F13: the renderer counts each SPD stage as it is issued, so a later stage that declines leaves the earlier dispatches counted");
    });

    // ----- 3 / 6: compute FX on the async compute queue -----

    // Review F12: a colour chain ending a layer's effects beside its blur fill (graphics work the chain never feeds) goes on the compute queue
    // behind the producer fence and is joined behind the consumer fence, drawing exactly what the graphics queue draws; without a blur fill the
    // dispatch is dependent and stays on the graphics list. HANDPEG_ASYNC_COMPUTE=force overlaps on any device (WARP, unified memory).
    private static void AsyncComputeOverlap(Action<bool, string> expect)
    {
        GpuEffectPacket[] chain = [new(GpuShaderSlot.HueSaturation, -40, 1.4f, 0, 0, 0, 0, 0, 0), new(GpuShaderSlot.ColorTemperature, 8000, 0.7f, 1, 0, 0, 0, 0, 0)];
        var (beside, alone) = (StillLayer(chain, blurFill: 12, boxed: true), StillLayer(chain, blurFill: 0, boxed: true));
        var saved = Environment.GetEnvironmentVariable(AsyncComputePolicy.Variable);
        using var rig = new SceneRig();
        try
        {
            // A renderer reads the policy at its first compute dispatch (ComputeDecline), so each draws first under its own setting.
            using var overlapping = rig.Renderer();
            using var dependent = rig.Renderer();
            using var graphics = rig.Renderer();
            (overlapping.Fused, dependent.Fused, graphics.Fused) = (FusedKernel.Look, FusedKernel.Look, FusedKernel.Look);
            Environment.SetEnvironmentVariable(AsyncComputePolicy.Variable, "force");
            _ = rig.Draw(overlapping, beside);
            var overlapped = rig.Draw(overlapping, beside);
            var kept = rig.Draw(dependent, alone);
            Environment.SetEnvironmentVariable(AsyncComputePolicy.Variable, "0");
            var inOrder = rig.Draw(graphics, beside);
            var keptInOrder = rig.Draw(graphics, alone);

            var stats = overlapping.ComputeStats;
            var (worst, _) = overlapped.Against(inOrder);
            Console.WriteLine(F($"        async compute: {stats.Overlapped} of {stats.Dispatches} chain dispatches overlapped; worst difference from the graphics queue's frame {worst:0.######}"));
            expect(stats.Dispatches == 2 && stats.Overlapped == 2 && !overlapping.ComputeJoinPending,
                "beside its blur fill, the chain of each frame ran on the async compute queue and was joined before the layer read it");
            expect(worst <= 1e-4, "the overlapped frame is the graphics queue's frame (producer and consumer fences order every read and write)");

            var (keptWorst, _) = kept.Against(keptInOrder);
            expect(dependent.ComputeStats is { Dispatches: 1, Overlapped: 0 } && dependent.ComputeStats.Declined(AsyncComputeDecline.Dependent) == 1 && keptWorst <= 1e-4,
                "without independent graphics work the chain stays on the graphics list, counted dependent, drawing the same frame");
            expect(graphics.ComputeStats.Overlapped == 0 && graphics.ComputeStats.Declined(AsyncComputeDecline.Policy) == graphics.ComputeStats.Dispatches,
                "HANDPEG_ASYNC_COMPUTE=0 keeps every dispatch on the graphics queue, counted by policy");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AsyncComputePolicy.Variable, saved);
        }

        var fused = Code(SourceProbe.Src("Compositor", "SceneRenderer.AsyncCompute.cs"));
        expect(SourceProbe.InOrder(SourceProbe.Member(fused, "private bool SubmitOverlapped("), "work.Use(list, Dx12Usage.Common);", "var produced = GpuFrame.Submit(_gpu);",
                   "Dx12Passes.Dispatch(d3d12, compute, ColorChain.Entry", "_asyncLane.Submit(slot, d3d12.Graphics.Fence, produced)", "_afterJoin.Add(work);")
               && SourceProbe.InOrder(SourceProbe.Member(fused, "private void JoinCompute("), "GpuFrame.Submit(_gpu);", "d3d12.Graphics.GpuWait(d3d12.Compute.Fence, joined);", "_gpu.Textures.Return(texture);"),
            "the producer hands over in COMMON and submits before the compute list waits for it; the consumer submits the overlapped work, then waits, then frees");
    }

    // ----- 3: strip yield, disposal, VCN motion, slow-slot telemetry -----

    private static void StripYieldSlowSlot(Action<bool, string> expect)
    {
        var strip = Code(SourceProbe.Src("Services", "GpuProgramStrip.cs"));
        expect(SourceProbe.InOrder(SourceProbe.Member(strip, "private ThumbnailSheet? DrawSheet("), "if (!YieldToPlayback(job))", "job.Held = !job.Token.IsCancellationRequested;",
                   "EnsureCurrentAdapter();", "!Start()", "client.Publish()", "if (!MayGoOn(job))")
               && SourceProbe.Member(strip, "internal static bool YieldToPlayback(").Contains("job.Pause is not { } pause || !pause()", StringComparison.Ordinal),
            "a sheet yields to playback and scrub holds before its worker starts or loads a source table, then before every cell");

        // Review F16: a strip disposed while playback defers its prewarm ends its worker at once and keeps nothing to open later.
        var wasPlaying = WorkScheduler.IsPlaying;
        var programStrip = new GpuProgramStrip();
        try
        {
            WorkScheduler.IsPlaying = true;
            programStrip.Prewarm(Path.Combine(Path.GetTempPath(), "HandPeg.Golden.601.absent.mp4"));
            var deferred = programStrip.ServingForTests && programStrip.PendingPrewarmForTests is not null;
            programStrip.Dispose();
            var ended = SpinWait.SpinUntil(() => !programStrip.ServingForTests, 3000);
            expect(!GpuProgramStrip.IsWanted || (deferred && ended && programStrip.PendingPrewarmForTests is null),
                "review F16: disposed during playback, the strip clears its deferred prewarm and its worker ends (no OpenAhead after disposal)");

            // Review A1-2: the losing side of an enqueue racing Dispose: a sheet asked for after Dispose drained the queue is answered at once
            // (null), so DrawNowAsync without a token never waits on a worker that ended; one queued before the drain is answered by it.
            var late = programStrip.DrawNowAsync(null!, 1, forStrip: true, CancellationToken.None);
            expect(late.Wait(3000) && late.Result is null && !programStrip.ServingForTests,
                "review A1-2: a sheet asked for after Dispose is answered at once with nothing, and no worker starts for it");
            expect(SourceProbe.InOrder(SourceProbe.Member(strip, "private Task<ThumbnailSheet?> Enqueue("), "lock (_gate)", "if (_disposed)", "job.Done.TrySetResult(null);", "_jobs.Enqueue(job);")
                   && SourceProbe.InOrder(SourceProbe.Member(strip, "private void Serve("), "if (_disposed ||", "while (_jobs.TryDequeue(out var left))", "left.Done.TrySetResult(null);", "_server = null;"),
                "review A1-2: Enqueue refuses under the gate once disposed, and the worker's disposed exit answers anything still queued");
        }
        finally
        {
            WorkScheduler.IsPlaying = wasPlaying;
            programStrip.Dispose();
        }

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
        // The ask at runtime: a FlagTimePasses frame without FlagWaitForTimings never waits; its slot timings arrive once a later frame finds
        // the graphics queue past it (PassTimer.TryCollectResolved, which the worker publishes as ControlBlock.SlotGpuMs and LastFrameGpuMs).
        using (var rig = new SceneRig())
        {
            using var renderer = rig.Renderer();
            var layer = StillLayer([new(GpuShaderSlot.HueSaturation, 20, 1.2f, 0, 0, 0, 0, 0, 0)]);
            _ = rig.Draw(renderer, layer, FrameSceneHeader.FlagTimePasses);
            var early = renderer.Timer.TryCollectResolved();
            _ = rig.Draw(renderer, layer);
            var arrived = renderer.Timer.TryCollectResolved();
            var again = renderer.Timer.TryCollectResolved();
            expect(!early && arrived && !again && renderer.Timer.SlotRuns[(int)GpuShaderSlot.HueSaturation] == 1,
                "a slow-slot ask's timed frame never waits: its pass timings arrive once, after a later frame, naming the slots that ran");
        }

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

    private static double Sat(double v) => Math.Clamp(v, 0, 1);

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

    private static bool Has(string text, string token) => text.Contains(token, StringComparison.Ordinal);

    // The text without whole-line and trailing // comments (source scans must find code, not a mention).
    private static string Code(string text) =>
        Regex.Replace(Regex.Replace(text, @"^\s*//.*$", "", RegexOptions.Multiline), @"\s//[^""\r\n]*$", "", RegexOptions.Multiline);

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
