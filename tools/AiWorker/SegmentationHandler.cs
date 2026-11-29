using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// The Smart Lasso's segmentation (EdgeSAM or SAM-2, chosen by the editor by device tier). SegmentEmbed runs the image encoder once per
/// still (NV12 in the payload, resized so its longest side is 1024, normalised and zero-padded as SAM expects) and keeps every encoder
/// output under the still's key and model (the newest <see cref="Kept"/>; Param1 1 forgets the others: the editor's still changed).
/// SegmentDecode runs only the mask decoder against that cache with the prompt points (a box as labels 2 and 3, clicks as 1 and 0), so a
/// refinement costs a decode; its best mask (by the decoder's scores) comes back at the picture's size, 8 bits, thresholded at Param0.
/// Decoder inputs bind by name: the encoder's outputs by theirs, then point_coords, point_labels, mask_input, has_mask_input, orig_im_size.
/// EvictEmbeddings (this handler alone) forgets FrameKey's embeddings (all with 0). RingFrame != 0 (a GPU placement): the still is the
/// shared AI ring's packed frame, read once packed. A missing model answers ModelMissing; the editor keeps the circle.
/// Review F8 (Pass 6.0B3): the cache is looked at before the ring, so a still already embedded only acknowledges its frame (no pixel is
/// read). On a ring placement both sessions run on this handler's queue on the ring's device: CSAiSamInput resizes and normalises the
/// slot's FP16 planes into the encoder's input in VRAM (a DEFAULT buffer), the encoder binds it and DEFAULT buffers for its outputs
/// (OrtSession.Wrap, RunBound), and those stay the embedding the decoder binds; only the prompt and the masks cross to the processor.
/// </summary>
internal sealed unsafe class SegmentationHandler : IAiJobHandler, IDisposable
{
    /// <summary>Embeddings kept: the current still and the one before.</summary>
    public const int Kept = 2;

    private const int Side = AiControlLayout.SegmentSide;
    private const string SamInput = "CSAiSamInput";
    private static readonly float[] Mean = [123.675f, 116.28f, 103.53f], InvDeviation = [1f / 58.395f, 1f / 57.12f, 1f / 57.375f];
    private static readonly float[] EmptyMaskInput = new float[256 * 256], ZeroFlag = [0f];

    // Pass 6.0.1: orig_im_size is the padded square the encoder saw (Side x Side), so every decoder's mask covers that square whatever its
    // postprocessing (sam2_hiera_small interpolates straight to orig_im_size; SAM's crops a square's padding: none) and WriteMask samples
    // the picture's part of it. The picture's own size under SAM 2 stretched the padding into the picture (a misplaced mask).
    private static readonly float[] PaddedSize = [Side, Side];

    /// <summary>
    /// Pass 6.0.1: the encoder outputs a model's decoder must take by name: sam2_hiera_small's image embedding and its two high-resolution
    /// feature maps (EdgeSAM: whichever outputs its decoder names, at least one).
    /// </summary>
    internal static string[] EmbeddingInputs(AiModelId model) => model == AiModelId.Sam2 ? ["image_embed", "high_res_feats_0", "high_res_feats_1"] : [];

    /// <summary>The decoder inputs bound as prompts, by role (Decode's Named): any other input must be an encoder output.</summary>
    internal static readonly string[] PromptInputs = ["point_coords", "point_labels", "has_mask_input", "mask_input", "orig_im_size"];

    /// <summary>
    /// Pass 6.0.1: true when a SegmentEmbed binds DirectML on the handler's COMPUTE queue: a ring still only (RingFrame != 0, in VRAM on the
    /// ring's device). A payload still (RingFrame 0: NV12 in the job's window, the editor's Smart Lasso) never forces DirectML onto that
    /// queue; it runs on a standard DirectML adapter session, staged.
    /// </summary>
    internal static bool DmlOnQueue(long ringFrame) => ringFrame != 0;

    /// <summary>Why <paramref name="model"/>'s sessions cannot segment, naming the tensor (null: they can). Checked before each embed.</summary>
    private static string? BindingProblem(AiModelId model, OrtSession encoder, OrtSession decoder) =>
        BindingProblem(AiModels.Of(model).Label, EmbeddingInputs(model), encoder.Outputs, encoder.OutputTypes, decoder.Inputs, decoder.InputTypes);

    /// <summary>
    /// Pass 6.0.1 binding check (pure; goldens): every name in <paramref name="embedding"/> is an encoder output the decoder takes by that
    /// name, at least one encoder output feeds the decoder, each of those is float or float16, and every other decoder input is a prompt
    /// (<see cref="PromptInputs"/>) in an element type a tensor is made in (float, float16, int32, int64). Null when they bind.
    /// </summary>
    internal static string? BindingProblem(string label, IReadOnlyList<string> embedding, IReadOnlyList<string> encoderOutputs, IReadOnlyList<int> encoderTypes,
        IReadOnlyList<string> decoderInputs, IReadOnlyList<int> decoderTypes)
    {
        foreach (var name in embedding)
        {
            if (!encoderOutputs.Contains(name))
                return label + ": the encoder has no output " + name + ".";
            if (!decoderInputs.Contains(name))
                return label + ": the decoder takes no input " + name + ".";
        }

        var fed = 0;
        for (var i = 0; i < decoderInputs.Count; i++)
        {
            var name = decoderInputs[i];
            var type = i < decoderTypes.Count ? decoderTypes[i] : OrtSession.TensorFloat;
            var output = IndexOf(encoderOutputs, name);
            if (output >= 0)
            {
                var made = output < encoderTypes.Count ? encoderTypes[output] : OrtSession.TensorFloat;
                if (made is not (OrtSession.TensorFloat or OrtSession.TensorFloat16))
                    return label + ": encoder output " + name + " is " + OrtSession.ElementTypeName(made) + ", not float.";
                fed++;
                continue;
            }

            if (!PromptInputs.Any(role => name.Contains(role, StringComparison.OrdinalIgnoreCase)))
                return label + ": the decoder's input " + name + " is not known.";
            if (!OrtSession.MadeFromFloat(type))
                return label + ": decoder input " + name + " takes " + OrtSession.ElementTypeName(type) + ".";
        }

        return fed == 0 ? label + ": the decoder takes none of the encoder's outputs." : null;
    }

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] == name)
                return i;
        }

        return -1;
    }

    // Pass 6.0.1: each model's sessions by placement: on the handler's queue (ring stills, DmlOnQueue) or staged (payload stills).
    private readonly Dictionary<(AiModelId Model, bool OnQueue), (OrtSession Encoder, OrtSession Decoder)> _sessions = [];
    private readonly List<Embedding> _cache = [];
    private float[]? _stagedInput;

    // Review F8: the handler's compute queue on the ring's device (the sessions' when the still comes from the ring), and the encoder's
    // input in VRAM (SAM's normalised square, NCHW FP32, with its raw UAV and its bound tensor), made on first use.
    private Dx12Queue? _queue;
    private Dx12Device? _inputDevice;
    private nint _input;
    private uint _inputUav;
    private (nint Value, nint Allocation) _inputTensor;

    // Review A1-1: the ring queue that last wrote the input (its ID3D12Fence, AddRef'd) and the value after that write: the input and its UAV
    // are written again, or freed, only once it passes (a read that timed out may still be writing them, on a queue that is not the sessions').
    private (nint Fence, ulong Value) _inputWrite;

    // One still's encoder outputs under its key and model: on the processor, or (review F8) in VRAM as bound DEFAULT buffers, freed with it.
    private sealed class Embedding(long key, AiModelId model, double scale) : IDisposable
    {
        public long Key { get; } = key;

        public AiModelId Model { get; } = model;

        public double Scale { get; } = scale;

        /// <summary>Pass 6.0.1: made by the queue sessions (a ring still) rather than the staged ones; its decode uses the same pair.</summary>
        public bool OnQueue { get; set; }

        public OrtTensor[] Cpu { get; init; } = [];

        public (string Name, nint Buffer, (nint Value, nint Allocation) Tensor)[] Device { get; init; } = [];

        public void Dispose()
        {
            for (var i = 0; i < Device.Length; i++)
            {
                OrtSession.Unwrap(Device[i].Tensor);
                Device[i].Tensor = default;
                Com.Release(ref Device[i].Buffer);
            }
        }
    }

    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.SegmentEmbed, AiJobKind.SegmentDecode, AiJobKind.EvictEmbeddings];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        switch ((AiJobKind)job.Kind)
        {
            case AiJobKind.EvictEmbeddings:
                var evicted = job.FrameKey;
                Evict(e => evicted == 0 || e.Key == evicted);
                return AiJobStatus.Done;
            case AiJobKind.SegmentEmbed:
                return Embed(context, ref job, window);
            default:
                return Decode(context, ref job, window);
        }
    }

    private AiJobStatus Embed(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var model = (AiModelId)job.Model;
        if (model is not (AiModelId.EdgeSam or AiModelId.Sam2))
            return AiJobStatus.Unsupported;
        var (w, h) = (job.Width, job.Height);
        var scale = (double)Side / Math.Max(Math.Max(w, h), 1);
        AiWorkerEndpoint? ring = null;
        if (job.RingFrame != 0)
        {
            // The still from the shared AI ring (a GPU placement): read once packed, which also frees its slot for the compositor.
            if (!context.ZeroCopy)
            {
                context.Say("Smart Lasso pictures come in the payload on this placement.");
                return AiJobStatus.Unsupported;
            }

            if (job.RingFrame < 0 || w < 1 || h < 1 || Math.Max(w, h) > 4 * Side)
                return AiJobStatus.Failed;
            if (context.Ring(job.Flags, new AiRingLayout(w, h)) is not { } opened)
            {
                context.Say("Ring generation " + job.Flags + " is gone.");
                return AiJobStatus.StaleRing;
            }

            ring = opened;
        }
        else if (w < 2 || h < 2 || (w | h) % 2 != 0 || Math.Max(w, h) > 4 * Side || job.InputBytes < w * h * 3 / 2)
        {
            return AiJobStatus.Failed;
        }

        // Review F8: the cache before the ring: a still already embedded only acknowledges its frame (nothing copied, converted or run).
        var (key, keep, frame) = (job.FrameKey, job.Param1 >= 1, (ulong)job.RingFrame);
        if (keep)
            Evict(e => e.Key != key || e.Model != model);
        var at = _cache.FindIndex(e => e.Key == key && e.Model == model);
        if (at >= 0)
        {
            var hit = _cache[at];
            _cache.RemoveAt(at);
            _cache.Insert(0, hit);
            return ring is null || ring.ReadOnQueue(frame, RingFrameHandler.PackedWithinMilliseconds, null) ? AiJobStatus.Done : NeverPacked(context, frame);
        }

        // A model not downloaded still takes its ring frame (acknowledged, freeing the slot); one never packed is TimedOut, as a read is.
        if (!AiModels.Installed(model))
        {
            if (ring is not null && !ring.ReadOnQueue(frame, RingFrameHandler.PackedWithinMilliseconds, null))
                return NeverPacked(context, frame);
            context.Say(AiModels.Of(model).Label + " is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        // Pass 6.0.1: DirectML binds to the handler's COMPUTE queue for ring stills only; a payload still runs on a staged adapter session.
        var onQueue = DmlOnQueue(job.RingFrame);
        var (encoder, decoder) = Sessions(context, model, onQueue);
        if (BindingProblem(model, encoder, decoder) is { } problem)
        {
            // An export whose tensors this handler cannot bind (names or element types) says which, still acknowledging a ring frame.
            if (ring is not null && !ring.ReadOnQueue(frame, RingFrameHandler.PackedWithinMilliseconds, null))
                return NeverPacked(context, frame);
            context.Say(problem);
            return AiJobStatus.Unsupported;
        }

        Embedding embedding;
        if (ring is not null && Bindable(encoder, decoder))
        {
            if (EmbedInVram(context, ring, encoder, frame, w, h, scale, key, model) is not { } bound)
                return NeverPacked(context, frame);
            embedding = bound;
        }
        else
        {
            // Staged (a session off the ring's queue): SAM's input is sampled straight from the read-back FP16 planes (only the samples
            // the square takes are converted), with no full-size float copy of the still.
            float[]? packed = null;
            if (ring is not null && !ring.ReadPacked(frame, RingFrameHandler.PackedWithinMilliseconds, planes => packed = NormalisedRgb(planes, w, h, scale)))
                return NeverPacked(context, frame);
            var image = packed ?? Normalised(window[..(w * h * 3 / 2)], w, h, scale);
            embedding = new Embedding(key, model, scale) { Cpu = encoder.Run([new OrtTensor(encoder.Inputs[0], [1, 3, Side, Side], image)]) };
        }

        embedding.OnQueue = onQueue;
        _cache.Insert(0, embedding);
        while (_cache.Count > Kept)
        {
            _cache[^1].Dispose();
            _cache.RemoveAt(_cache.Count - 1);
        }

        context.Say(AiModels.Of(model).Label + ": still embedded.");
        return AiJobStatus.Done;
    }

    private static AiJobStatus NeverPacked(AiWorkerContext context, ulong frame)
    {
        context.Say("Frame " + frame + " was never packed.");
        return AiJobStatus.TimedOut;
    }

    // Forgets (and frees) the embeddings that match.
    private void Evict(Predicate<Embedding> match)
    {
        for (var i = _cache.Count - 1; i >= 0; i--)
        {
            if (!match(_cache[i]))
                continue;
            _cache[i].Dispose();
            _cache.RemoveAt(i);
        }
    }

    /// <summary>
    /// Review F8: whether a ring still embeds in VRAM: both sessions on the handler's queue, one FP32 image input, outputs (float or float16)
    /// of static shapes (made before the run and bound where they lie), each taken by the decoder in its own element type.
    /// </summary>
    internal static bool Bindable(OrtSession encoder, OrtSession decoder)
    {
        if (!encoder.OnQueue || !decoder.OnQueue || encoder.Inputs.Count != 1 || encoder.InputTypes.Count != 1 || encoder.InputTypes[0] != OrtSession.TensorFloat
            || encoder.Outputs.Count == 0 || encoder.OutputShapes.Count != encoder.Outputs.Count || encoder.OutputTypes.Count != encoder.Outputs.Count)
            return false;
        for (var i = 0; i < encoder.Outputs.Count; i++)
        {
            var (shape, type) = (encoder.OutputShapes[i], encoder.OutputTypes[i]);
            if (shape.Length == 0 || shape.Any(d => d <= 0) || type is not (OrtSession.TensorFloat or OrtSession.TensorFloat16))
                return false;
            for (var j = 0; j < decoder.Inputs.Count; j++)
            {
                if (decoder.Inputs[j] == encoder.Outputs[i] && (j >= decoder.InputTypes.Count || decoder.InputTypes[j] != type))
                    return false;
            }
        }

        return true;
    }

    // Review F8: CSAiSamInput writes SAM's input from the ring slot into the encoder's bound DEFAULT buffer on the ring's queue (the frame is
    // acknowledged once that is done), then the encoder runs on the handler's queue into DEFAULT buffers that stay the embedding. Null when
    // the frame was never packed (or its slot was retaken).
    private Embedding? EmbedInVram(AiWorkerContext context, AiWorkerEndpoint ring, OrtSession encoder, ulong frame, int w, int h, double scale, long key, AiModelId model)
    {
        var gpu = context.Device;
        EnsureInput(gpu);
        if (!InputWritten(RingFrameHandler.PackedWithinMilliseconds))
            throw new TimeoutException("An earlier Smart Lasso read is still writing the encoder's input.");
        _ = gpu.Pipelines.Compute(SamInput + "|standard", SamInput); // resolved before recording: ReadOnQueue records nothing that throws
        var (input, rw, rh) = (_inputUav, Math.Min(Side, (int)Math.Round(w * scale)), Math.Min(Side, (int)Math.Round(h * scale)));
        bool read;
        try
        {
            read = ring.ReadOnQueue(frame, RingFrameHandler.PackedWithinMilliseconds, (list, _, slot) =>
            {
                var draw = Dx12DrawIndices.Of(slot, input, w, h);
                draw.Values = new Vector4((float)(1 / scale), 0, 0, 0);
                (draw.MoreX, draw.MoreY, draw.MoreZ) = ((uint)Side, (uint)rw, (uint)rh);
                Dx12Passes.Dispatch(gpu, list, SamInput, draw, 0, Side / 8, Side / 8);
            });
        }
        finally
        {
            // Review A1-1: whatever the read did (done, refused, timed out), the input is the ring queue's until that queue passes this point.
            _inputWrite = ring.RetainQueuePosition();
        }

        if (!read)
            return null;

        var made = new (string Name, nint Buffer, (nint Value, nint Allocation) Tensor)[encoder.Outputs.Count];
        var embedding = new Embedding(key, model, scale) { Device = made };
        try
        {
            var outputs = new (string Name, nint Value)[made.Length];
            for (var i = 0; i < made.Length; i++)
            {
                var (shape, type) = (encoder.OutputShapes[i], encoder.OutputTypes[i]);
                var bytes = (ulong)shape.Aggregate(1L, (a, d) => checked(a * d)) * (type == OrtSession.TensorFloat16 ? 2UL : 4UL);
                Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, D3D12.Buffer(bytes, D3D12.ResourceFlagAllowUnorderedAccess),
                    D3D12.StateCommon, null, out var buffer), "CreateCommittedResource (Smart Lasso embedding)");
                D3D12.Name(buffer, "HandPeg Smart Lasso " + encoder.Outputs[i]);
                made[i] = (encoder.Outputs[i], buffer, default);
                made[i].Tensor = OrtSession.Wrap(buffer, shape, type);
                outputs[i] = (encoder.Outputs[i], made[i].Tensor.Value);
            }

            encoder.RunBound([(encoder.Inputs[0], _inputTensor.Value)], outputs);
            return embedding;
        }
        catch
        {
            embedding.Dispose();
            throw;
        }
    }

    // Review A1-1: true once the ring queue that last wrote the input has passed that write (its fence then let go); false while it has not
    // within `timeoutMilliseconds`, or its device was removed (nothing then proves the write finished).
    private bool InputWritten(int timeoutMilliseconds)
    {
        if (_inputWrite.Fence == 0)
            return true;
        if (!Dx12Fence.WaitRaw(_inputWrite.Fence, _inputWrite.Value, timeoutMilliseconds, _inputDevice))
            return false;
        Com.Release(ref _inputWrite.Fence);
        _inputWrite = default;
        return true;
    }

    // The encoder's input in VRAM (3 x Side x Side FP32, raw UAV for CSAiSamInput) and its tensor, made once on the ring's device.
    private void EnsureInput(Dx12Device gpu)
    {
        if (_input != 0)
            return;
        var (buffer, uav) = Dx12Passes.RawBuffer(gpu, 3UL * Side * Side * 4, "HandPeg Smart Lasso input");
        try
        {
            _inputTensor = OrtSession.Wrap(buffer, [1, 3, Side, Side], OrtSession.TensorFloat);
        }
        catch
        {
            Dx12Passes.FreeRawBuffer(gpu, ref buffer, ref uav);
            throw;
        }

        (_input, _inputUav, _inputDevice) = (buffer, uav, gpu);
    }

    private AiJobStatus Decode(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var model = (AiModelId)job.Model;
        var frameKey = job.FrameKey;
        var at = _cache.FindIndex(e => e.Key == frameKey && e.Model == model);
        if (at < 0)
            return AiJobStatus.NoEmbedding;
        var embedding = _cache[at];
        var scale = embedding.Scale;
        var (w, h) = (job.Width, job.Height);
        var prompts = MemoryMarshal.Cast<byte, AiSegmentPrompt>(window[..Math.Clamp(job.InputBytes, 0, window.Length)]);
        if (prompts.Length == 0 || w < 1 || h < 1 || w * h > window.Length)
            return AiJobStatus.Failed;

        // SAM's prompt: points in its 1024 input space; without a box a padding point labelled -1 ends the list.
        var boxed = false;
        for (var i = 0; i < prompts.Length; i++)
        {
            if (prompts[i].Label is 2 or 3)
            {
                boxed = true;
                break;
            }
        }

        var count = prompts.Length + (boxed ? 0 : 1);
        var (coords, labels) = (new float[count * 2], new float[count]);
        for (var i = 0; i < prompts.Length; i++)
            (coords[2 * i], coords[2 * i + 1], labels[i]) = ((float)(prompts[i].X * scale), (float)(prompts[i].Y * scale), prompts[i].Label);
        if (!boxed)
            labels[^1] = -1;

        var (_, decoder) = Sessions(context, model, embedding.OnQueue);
        var inputs = new List<OrtTensor>(decoder.Inputs.Count);
        var bound = new List<(string Name, nint Value)>(embedding.Device.Length);
        foreach (var name in decoder.Inputs)
        {
            var kept = Array.FindIndex(embedding.Device, d => d.Name == name);
            if (kept >= 0)
            {
                bound.Add((name, embedding.Device[kept].Tensor.Value));
                continue;
            }

            OrtTensor? input = embedding.Cpu.FirstOrDefault(e => e.Name == name) ?? Named(name, "point_coords", [1, count, 2], coords)
                ?? Named(name, "point_labels", [1, count], labels) ?? Named(name, "has_mask_input", [1], ZeroFlag)
                ?? Named(name, "mask_input", [1, 1, 256, 256], EmptyMaskInput) ?? Named(name, "orig_im_size", [2], PaddedSize);
            if (input is null)
            {
                context.Say("The decoder's input " + name + " is not known.");
                return AiJobStatus.Unsupported;
            }

            inputs.Add(input with { Name = name });
        }

        // Review F8: an embedding in VRAM is bound where it lies (the decoder on the handler's queue); only the prompt and the masks cross.
        var outputs = embedding.Device.Length > 0 ? decoder.RunBound(CollectionsMarshal.AsSpan(bound), inputs) : decoder.Run(inputs);
        var masks = outputs.FirstOrDefault(t => t.Shape.Length == 4 && t.Name.Contains("mask", StringComparison.OrdinalIgnoreCase))
                    ?? outputs.FirstOrDefault(t => t.Shape.Length == 4);
        if (masks is null)
            return AiJobStatus.Failed;
        var scores = outputs.FirstOrDefault(t => !ReferenceEquals(t, masks) && (t.Name.Contains("score", StringComparison.OrdinalIgnoreCase)
                                                                                || t.Name.Contains("iou", StringComparison.OrdinalIgnoreCase)));
        var (choices, mh, mw) = ((int)masks.Shape[1], (int)masks.Shape[2], (int)masks.Shape[3]);
        var best = 0;
        for (var k = 1; scores is not null && k < Math.Min(choices, scores.Data.Length); k++)
        {
            if (scores.Data[k] > scores.Data[best])
                best = k;
        }

        WriteMask(masks.Data.AsSpan(best * mh * mw, mh * mw), mh, mw, window[..(w * h)], w, h, scale, job.Param0);
        job.OutputBytes = w * h;
        return AiJobStatus.Done;
    }

    private static OrtTensor? Named(string name, string role, long[] shape, float[] data) =>
        name.Contains(role, StringComparison.OrdinalIgnoreCase) ? new OrtTensor(name, shape, data) : null;

    // The mask at the picture's size: directly when the decoder made it so, else sampled from its square over the padded 1024 input.
    private static void WriteMask(ReadOnlySpan<float> logits, int mh, int mw, Span<byte> target, int w, int h, double scale, float threshold)
    {
        if (mh == h && mw == w)
        {
            var count = w * h;
            for (var i = 0; i < count; i++)
                target[i] = logits[i] > threshold ? (byte)255 : (byte)0;
            return;
        }

        Span<int> x0s = w <= 2048 ? stackalloc int[w] : new int[w];
        Span<int> x1s = w <= 2048 ? stackalloc int[w] : new int[w];
        Span<float> fxs = w <= 2048 ? stackalloc float[w] : new float[w];
        var xScale = scale * mw / Side;
        var yScale = scale * mh / Side;
        var maxX = mw - 1;
        var maxY = mh - 1;
        for (var x = 0; x < w; x++)
        {
            var mx = Math.Clamp((x + 0.5) * xScale - 0.5, 0, maxX);
            var x0 = (int)mx;
            x0s[x] = x0;
            x1s[x] = Math.Min(x0 + 1, maxX);
            fxs[x] = (float)(mx - x0);
        }

        for (var y = 0; y < h; y++)
        {
            var my = Math.Clamp((y + 0.5) * yScale - 0.5, 0, maxY);
            var y0 = (int)my;
            var y1 = Math.Min(y0 + 1, maxY);
            var fy = (float)(my - y0);
            var invFy = 1f - fy;
            var row0 = logits.Slice(y0 * mw, mw);
            var row1 = logits.Slice(y1 * mw, mw);
            var dst = target.Slice(y * w, w);
            for (var x = 0; x < w; x++)
            {
                var x0 = x0s[x];
                var x1 = x1s[x];
                var fx = fxs[x];
                var invFx = 1f - fx;
                var top = row0[x0] * invFx + row0[x1] * fx;
                var bottom = row1[x0] * invFx + row1[x1] * fx;
                dst[x] = top * invFy + bottom * fy > threshold ? (byte)255 : (byte)0;
            }
        }
    }

    private float[] AcquireStagedInput(int rw, int rh)
    {
        var image = _stagedInput ??= new float[3 * Side * Side];
        const int plane = Side * Side;
        // Zero only the padding strips outside (rw, rh) on reuse.
        if (rw < Side)
        {
            var pad = Side - rw;
            for (var c = 0; c < 3; c++)
            {
                var cBase = c * plane;
                for (var y = 0; y < rh; y++)
                    image.AsSpan(cBase + y * Side + rw, pad).Clear();
            }
        }

        if (rh < Side)
        {
            var tail = (Side - rh) * Side;
            for (var c = 0; c < 3; c++)
                image.AsSpan(c * plane + rh * Side, tail).Clear();
        }

        return image;
    }

    // NV12 (full-range BT.601, as the editor wrote it) to SAM's input: RGB resized by `scale`, normalised, CHW, zero-padded to 1024 x 1024.
    private float[] Normalised(ReadOnlySpan<byte> nv12, int w, int h, double scale)
    {
        var (rw, rh) = (Math.Min(Side, (int)Math.Round(w * scale)), Math.Min(Side, (int)Math.Round(h * scale)));
        var image = AcquireStagedInput(rw, rh);
        var chroma = nv12[(w * h)..];
        Span<int> sxs = stackalloc int[rw];
        var invScale = 1.0 / scale;
        for (var tx = 0; tx < rw; tx++)
            sxs[tx] = Math.Clamp((int)((tx + 0.5) * invScale), 0, w - 1);

        var (m0, m1, m2) = (Mean[0], Mean[1], Mean[2]);
        var (d0, d1, d2) = (InvDeviation[0], InvDeviation[1], InvDeviation[2]);
        const int plane = Side * Side;
        for (var ty = 0; ty < rh; ty++)
        {
            var sy = Math.Clamp((int)((ty + 0.5) * invScale), 0, h - 1);
            var yRow = sy * w;
            var cRow = (sy >> 1) * w;
            var dstRow = ty * Side;
            for (var tx = 0; tx < rw; tx++)
            {
                var sx = sxs[tx];
                var luma = (float)nv12[yRow + sx];
                var c = cRow + (sx & ~1);
                var (cb, cr) = (chroma[c] - 128f, chroma[c + 1] - 128f);
                var at = dstRow + tx;
                image[at] = (Math.Clamp(luma + 1.402f * cr, 0, 255) - m0) * d0;
                image[plane + at] = (Math.Clamp(luma - 0.344136f * cb - 0.714136f * cr, 0, 255) - m1) * d1;
                image[2 * plane + at] = (Math.Clamp(luma + 1.772f * cb, 0, 255) - m2) * d2;
            }
        }

        return image;
    }

    // The AI ring's packed still (NCHW FP16 in the read-back, display gamma 0..1) to SAM's input, as Normalised does for NV12: only the
    // samples the square takes are converted.
    private float[] NormalisedRgb(ReadOnlySpan<Half> rgb, int w, int h, double scale)
    {
        var (rw, rh) = (Math.Min(Side, (int)Math.Round(w * scale)), Math.Min(Side, (int)Math.Round(h * scale)));
        var image = AcquireStagedInput(rw, rh);
        var srcPlane = w * h;
        const int dstPlane = Side * Side;
        Span<int> sxs = stackalloc int[rw];
        var invScale = 1.0 / scale;
        for (var tx = 0; tx < rw; tx++)
            sxs[tx] = Math.Clamp((int)((tx + 0.5) * invScale), 0, w - 1);

        var (m0, m1, m2) = (Mean[0], Mean[1], Mean[2]);
        var (d0, d1, d2) = (InvDeviation[0], InvDeviation[1], InvDeviation[2]);
        for (var ty = 0; ty < rh; ty++)
        {
            var sy = Math.Clamp((int)((ty + 0.5) * invScale), 0, h - 1);
            var srcRow = sy * w;
            var dstRow = ty * Side;
            for (var tx = 0; tx < rw; tx++)
            {
                var source = srcRow + sxs[tx];
                var at = dstRow + tx;
                image[at] = (Math.Clamp((float)rgb[source] * 255f, 0, 255) - m0) * d0;
                image[dstPlane + at] = (Math.Clamp((float)rgb[srcPlane + source] * 255f, 0, 255) - m1) * d1;
                image[2 * dstPlane + at] = (Math.Clamp((float)rgb[2 * srcPlane + source] * 255f, 0, 255) - m2) * d2;
            }
        }

        return image;
    }

    // The model's encoder and decoder sessions on the worker's provider, loaded on first use. QNN placements run segmentation on the
    // processor here (the audio models own the NPU); a provider pack added later (CUDA) gets its own case. Review F8: on a ring placement
    // DirectML runs on the handler's queue on the ring's device (VRAM buffers bind as tensors), else, when DirectML.dll cannot make a
    // device there, on the adapter (staged).
    // Pass 6.0.1: ringStill (DmlOnQueue) asks for the queue pair; a payload still always gets the staged pair. A pair is on the queue whole
    // or not at all: an encoder on it beside a decoder that fell back is made again staged.
    private (OrtSession Encoder, OrtSession Decoder) Sessions(AiWorkerContext context, AiModelId model, bool ringStill)
    {
        var arguments = context.Arguments;
        var provider = arguments.Provider == AiExecutionProvider.DirectML ? AiExecutionProvider.DirectML : AiExecutionProvider.Cpu;
        var onQueue = ringStill && provider == AiExecutionProvider.DirectML && context.ZeroCopy;
        if (_sessions.TryGetValue((model, onQueue), out var made))
            return made;
        var adapter = GpuAdapters.All.FirstOrDefault(a => a.Luid == arguments.Luid && arguments.Luid != 0)?.Index ?? Math.Max(arguments.AdapterIndex, 0);
        var files = AiModels.Of(model).Files;
        var encoder = Session(context, files[0].Name, provider, adapter, onQueue);
        OrtSession? decoder = null;
        try
        {
            decoder = Session(context, files[1].Name, provider, adapter, onQueue && encoder.OnQueue);
            if (encoder.OnQueue && !decoder.OnQueue)
            {
                var staged = Session(context, files[0].Name, provider, adapter, onQueue: false);
                encoder.Dispose();
                encoder = staged;
            }

            context.MarkLoaded(model);
            return _sessions[(model, onQueue)] = (encoder, decoder);
        }
        catch
        {
            encoder.Dispose();
            decoder?.Dispose();
            throw;
        }
    }

    private OrtSession Session(AiWorkerContext context, string file, AiExecutionProvider provider, int adapter, bool onQueue)
    {
        var path = Path.Combine(AiModels.Folder, file);
        if (!onQueue)
            return OrtSession.Create(path, provider, adapter);
        try
        {
            _queue ??= Dx12Queue.Create(context.Device, D3D12.CommandListCompute, high: false, "AI worker Smart Lasso");
            return OrtSession.Create(path, provider, adapter, context.Device.DevicePointer, _queue.Pointer);
        }
        catch (Exception ex) when (ex is ProviderUnavailableException or InvalidOperationException or GpuException)
        {
            // Pass 6.0.1: DML-on-queue refused (no DirectML device there, ONNX Runtime declining the queue or the graph, no compute queue):
            // a standard DirectML adapter session, staged.
            context.Say("Smart Lasso stages its stills: " + ex.Message);
            return OrtSession.Create(path, provider, adapter);
        }
    }

    public void Dispose()
    {
        // Every run waits for its outputs, so the queue is idle; one that is not (a removed device) keeps its VRAM to the process's exit.
        // Review A1-1: the input and its UAV also wait for the ring queue that last wrote them (a read that timed out may still be writing).
        var idle = _queue is not { } queue || queue.WaitIdle(2000);
        if (idle)
        {
            Evict(_ => true);
            if (InputWritten(2000))
            {
                OrtSession.Unwrap(_inputTensor);
                _inputTensor = default;
                if (_inputDevice is { } gpu)
                    Dx12Passes.FreeRawBuffer(gpu, ref _input, ref _inputUav);
            }
        }

        foreach (var (encoder, decoder) in _sessions.Values)
        {
            encoder.Dispose();
            decoder.Dispose();
        }

        _sessions.Clear();
        _cache.Clear();
        if (idle)
            _queue?.Dispose();
        _queue = null;
    }
}
