using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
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
/// </summary>
internal sealed class SegmentationHandler : IAiJobHandler, IDisposable
{
    /// <summary>Embeddings kept: the current still and the one before.</summary>
    public const int Kept = 2;

    private const int Side = AiControlLayout.SegmentSide;
    private static readonly float[] Mean = [123.675f, 116.28f, 103.53f], Deviation = [58.395f, 57.12f, 57.375f];

    private readonly Dictionary<AiModelId, (OrtSession Encoder, OrtSession Decoder)> _sessions = [];
    private readonly List<(long Key, AiModelId Model, OrtTensor[] Embedding, double Scale)> _cache = [];

    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.SegmentEmbed, AiJobKind.SegmentDecode, AiJobKind.EvictEmbeddings];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        switch ((AiJobKind)job.Kind)
        {
            case AiJobKind.EvictEmbeddings:
                var evicted = job.FrameKey;
                _cache.RemoveAll(e => evicted == 0 || e.Key == evicted);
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
        float[]? packed = null;
        var scale = (double)Side / Math.Max(Math.Max(w, h), 1);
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
            if (context.Ring(job.Flags, new AiRingLayout(w, h)) is not { } ring)
            {
                context.Say("Ring generation " + job.Flags + " is gone.");
                return AiJobStatus.StaleRing;
            }

            // Pass 6.0B3: SAM's input is sampled straight from the read-back FP16 planes (only the samples the square takes are
            // converted), with no full-size float copy of the still.
            if (!ring.ReadPacked((ulong)job.RingFrame, RingFrameHandler.PackedWithinMilliseconds, planes => packed = NormalisedRgb(planes, w, h, scale)))
            {
                context.Say("Frame " + job.RingFrame + " was never packed.");
                return AiJobStatus.TimedOut;
            }
        }
        else if (w < 2 || h < 2 || (w | h) % 2 != 0 || Math.Max(w, h) > 4 * Side || job.InputBytes < w * h * 3 / 2)
        {
            return AiJobStatus.Failed;
        }

        var (key, keep) = (job.FrameKey, job.Param1 >= 1);
        if (keep)
            _cache.RemoveAll(e => e.Key != key || e.Model != model);
        var at = _cache.FindIndex(e => e.Key == key && e.Model == model);
        if (at >= 0)
        {
            var hit = _cache[at];
            _cache.RemoveAt(at);
            _cache.Insert(0, hit);
            return AiJobStatus.Done;
        }

        if (!AiModels.Installed(model))
        {
            context.Say(AiModels.Of(model).Label + " is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        var (encoder, _) = Sessions(context, model);
        var image = packed ?? Normalised(window[..(w * h * 3 / 2)], w, h, scale);
        var embedding = encoder.Run([new OrtTensor(encoder.Inputs[0], [1, 3, Side, Side], image)]);
        _cache.Insert(0, (key, model, embedding, scale));
        if (_cache.Count > Kept)
            _cache.RemoveRange(Kept, _cache.Count - Kept);
        context.Say(AiModels.Of(model).Label + ": still embedded.");
        return AiJobStatus.Done;
    }

    private AiJobStatus Decode(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var model = (AiModelId)job.Model;
        var frameKey = job.FrameKey;
        var at = _cache.FindIndex(e => e.Key == frameKey && e.Model == model);
        if (at < 0)
            return AiJobStatus.NoEmbedding;
        var (_, _, embedding, scale) = _cache[at];
        var (w, h) = (job.Width, job.Height);
        var prompts = MemoryMarshal.Cast<byte, AiSegmentPrompt>(window[..Math.Clamp(job.InputBytes, 0, window.Length)]).ToArray();
        if (prompts.Length == 0 || w < 1 || h < 1 || w * h > window.Length)
            return AiJobStatus.Failed;

        // SAM's prompt: points in its 1024 input space; without a box a padding point labelled -1 ends the list.
        var boxed = prompts.Any(p => p.Label is 2 or 3);
        var count = prompts.Length + (boxed ? 0 : 1);
        var (coords, labels) = (new float[count * 2], new float[count]);
        for (var i = 0; i < prompts.Length; i++)
            (coords[2 * i], coords[2 * i + 1], labels[i]) = ((float)(prompts[i].X * scale), (float)(prompts[i].Y * scale), prompts[i].Label);
        if (!boxed)
            labels[^1] = -1;

        var (_, decoder) = Sessions(context, model);
        var inputs = new List<OrtTensor>();
        foreach (var name in decoder.Inputs)
        {
            OrtTensor? input = embedding.FirstOrDefault(e => e.Name == name) ?? Named(name, "point_coords", [1, count, 2], coords)
                ?? Named(name, "point_labels", [1, count], labels) ?? Named(name, "has_mask_input", [1], [0f])
                ?? Named(name, "mask_input", [1, 1, 256, 256], new float[256 * 256]) ?? Named(name, "orig_im_size", [2], [h, w]);
            if (input is null)
            {
                context.Say("The decoder's input " + name + " is not known.");
                return AiJobStatus.Unsupported;
            }

            inputs.Add(input with { Name = name });
        }

        var outputs = decoder.Run(inputs);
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
        var direct = mh == h && mw == w;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                float value;
                if (direct)
                {
                    value = logits[y * mw + x];
                }
                else
                {
                    var (mx, my) = ((x + 0.5) * scale * mw / Side - 0.5, (y + 0.5) * scale * mh / Side - 0.5);
                    value = Sample(logits, mw, mh, mx, my);
                }

                target[y * w + x] = value > threshold ? (byte)255 : (byte)0;
            }
        }
    }

    private static float Sample(ReadOnlySpan<float> plane, int width, int height, double x, double y)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
        var (fx, fy) = ((float)(x - x0), (float)(y - y0));
        var top = plane[y0 * width + x0] * (1 - fx) + plane[y0 * width + x1] * fx;
        var bottom = plane[y1 * width + x0] * (1 - fx) + plane[y1 * width + x1] * fx;
        return top * (1 - fy) + bottom * fy;
    }

    // NV12 (full-range BT.601, as the editor wrote it) to SAM's input: RGB resized by `scale`, normalised, CHW, zero-padded to 1024 x 1024.
    private static float[] Normalised(ReadOnlySpan<byte> nv12, int w, int h, double scale)
    {
        var image = new float[3 * Side * Side];
        var (rw, rh) = (Math.Min(Side, (int)Math.Round(w * scale)), Math.Min(Side, (int)Math.Round(h * scale)));
        var chroma = nv12[(w * h)..];
        for (var ty = 0; ty < rh; ty++)
        {
            var sy = Math.Clamp((int)((ty + 0.5) / scale), 0, h - 1);
            for (var tx = 0; tx < rw; tx++)
            {
                var sx = Math.Clamp((int)((tx + 0.5) / scale), 0, w - 1);
                var luma = (float)nv12[sy * w + sx];
                var c = (sy / 2) * w + (sx / 2) * 2;
                var (cb, cr) = (chroma[c] - 128f, chroma[c + 1] - 128f);
                var at = ty * Side + tx;
                image[at] = (Math.Clamp(luma + 1.402f * cr, 0, 255) - Mean[0]) / Deviation[0];
                image[Side * Side + at] = (Math.Clamp(luma - 0.344136f * cb - 0.714136f * cr, 0, 255) - Mean[1]) / Deviation[1];
                image[2 * Side * Side + at] = (Math.Clamp(luma + 1.772f * cb, 0, 255) - Mean[2]) / Deviation[2];
            }
        }

        return image;
    }

    // The AI ring's packed still (NCHW FP16 in the read-back, display gamma 0..1) to SAM's input, as Normalised does for NV12: only the
    // samples the square takes are converted.
    private static float[] NormalisedRgb(ReadOnlySpan<Half> rgb, int w, int h, double scale)
    {
        var image = new float[3 * Side * Side];
        var (rw, rh) = (Math.Min(Side, (int)Math.Round(w * scale)), Math.Min(Side, (int)Math.Round(h * scale)));
        var plane = w * h;
        for (var ty = 0; ty < rh; ty++)
        {
            var sy = Math.Clamp((int)((ty + 0.5) / scale), 0, h - 1);
            for (var tx = 0; tx < rw; tx++)
            {
                var source = sy * w + Math.Clamp((int)((tx + 0.5) / scale), 0, w - 1);
                var at = ty * Side + tx;
                for (var channel = 0; channel < 3; channel++)
                    image[channel * Side * Side + at] = (Math.Clamp((float)rgb[channel * plane + source] * 255f, 0, 255) - Mean[channel]) / Deviation[channel];
            }
        }

        return image;
    }

    // The model's encoder and decoder sessions on the worker's provider, loaded on first use. QNN placements run segmentation on the
    // processor here (the audio models own the NPU); a provider pack added later (CUDA) gets its own case.
    private (OrtSession Encoder, OrtSession Decoder) Sessions(AiWorkerContext context, AiModelId model)
    {
        if (_sessions.TryGetValue(model, out var made))
            return made;
        var arguments = context.Arguments;
        var provider = arguments.Provider == AiExecutionProvider.DirectML ? AiExecutionProvider.DirectML : AiExecutionProvider.Cpu;
        var adapter = GpuAdapters.All.FirstOrDefault(a => a.Luid == arguments.Luid && arguments.Luid != 0)?.Index ?? Math.Max(arguments.AdapterIndex, 0);
        var files = AiModels.Of(model).Files;
        var encoder = OrtSession.Create(Path.Combine(AiModels.Folder, files[0].Name), provider, adapter);
        try
        {
            var decoder = OrtSession.Create(Path.Combine(AiModels.Folder, files[1].Name), provider, adapter);
            return _sessions[model] = (encoder, decoder);
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var (encoder, decoder) in _sessions.Values)
        {
            encoder.Dispose();
            decoder.Dispose();
        }

        _sessions.Clear();
        _cache.Clear();
    }
}
