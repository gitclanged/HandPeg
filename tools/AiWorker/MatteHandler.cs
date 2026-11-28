using System.IO;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

/// <summary>Neural alpha matte model variant for <see cref="MatteHandler"/>.</summary>
internal enum MatteModelVariant
{
    Auto = 0,
    ModNet = 1,
    VitMatte = 2,
}

/// <summary>
/// Pass 6.0C trimap-free neural alpha matte refinement (ViTMatte / MODNet ONNX) running inside HandPeg.AiWorker.exe.
/// Serves <see cref="StudioKeyerPass.MatteRefineJobKind"/>:
///   - Reads the picture from the shared AI ring (RingFrame != 0, GPU placement) or system-memory payload (NV12 or RGB24,
///     optionally followed by a rough w*h 8-bit optical alpha prior from StudioKeyerPass).
///   - MODNet runs purely trimap-free on a 3-channel RGB tensor [1, 3, H, W] normalized to [-1, 1] at a multiple-of-32 resolution.
///   - ViTMatte stays trimap-free to the caller by synthesizing a soft trimap (0 = BG, 0.5 = unknown band, 1 = FG) automatically
///     from the rough alpha prior (or a chroma-excess estimate when no prior is supplied), binding either 4-channel [1, 4, H, W]
///     or dual-input (image + trimap) ONNX signatures.
///   - Writes the refined 8-bit alpha matte (w*h bytes) back into the payload window (OutputBytes = w*h).
///   - Answers ModelMissing without crashing when the optional ONNX file or runtime is not yet installed.
/// </summary>
internal sealed class MatteHandler : IAiJobHandler, IDisposable
{
    public const string ModNetFileName = "MODNet.onnx";
    public const string VitMatteFileName = "ViTMatte.onnx";

    private const int RefSide = 512;
    private const int Multiple = 32;
    private const int MaxSide = 4096;

    private static readonly float[] ImageNetMean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] ImageNetStd = [0.229f, 0.224f, 0.225f];

    private readonly Dictionary<MatteModelVariant, OrtSession> _sessions = [];

    public IReadOnlyList<AiJobKind> Kinds { get; } = [StudioKeyerPass.MatteRefineJobKind];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var (w, h) = (job.Width, job.Height);
        if (w < 2 || h < 2 || Math.Max(w, h) > MaxSide || (long)w * h > window.Length)
            return AiJobStatus.Failed;

        // Decode variant from high 8 bits of Flags (low 24 bits hold ring generation when RingFrame != 0).
        var requested = (MatteModelVariant)((job.Flags >> 24) & 0xFF);
        var ringGeneration = job.Flags & 0x00FF_FFFF;

        float[]? rgbChw;
        byte[]? roughPrior = null;

        if (job.RingFrame != 0)
        {
            if (!context.ZeroCopy)
            {
                context.Say("Matte refinement pictures come in the payload on this placement.");
                return AiJobStatus.Unsupported;
            }

            if (job.RingFrame < 0)
                return AiJobStatus.Failed;
            if (context.Ring(ringGeneration, new AiRingLayout(w, h)) is not { } ring)
            {
                context.Say("Ring generation " + ringGeneration + " is gone.");
                return AiJobStatus.StaleRing;
            }

            rgbChw = new float[3 * w * h];
            if (!ring.ReadPacked((ulong)job.RingFrame, RingFrameHandler.PackedWithinMilliseconds, rgbChw))
            {
                context.Say("Frame " + job.RingFrame + " was never packed.");
                return AiJobStatus.TimedOut;
            }

            if (job.InputBytes >= w * h && job.InputBytes <= window.Length)
                roughPrior = window[..(w * h)].ToArray();
        }
        else
        {
            var nv12Size = (int)AiControlLayout.Nv12Bytes(w, h);
            var rgb24Size = w * h * 3;
            var priorSize = w * h;

            if (job.InputBytes <= 0 || job.InputBytes > window.Length)
                return AiJobStatus.Failed;

            if (job.InputBytes >= rgb24Size)
            {
                rgbChw = Rgb24ToChw(window[..rgb24Size], w, h);
                if (job.InputBytes >= rgb24Size + priorSize)
                    roughPrior = window.Slice(rgb24Size, priorSize).ToArray();
            }
            else if (w % 2 == 0 && h % 2 == 0 && job.InputBytes >= nv12Size)
            {
                rgbChw = Nv12ToChw(window[..nv12Size], w, h);
                if (job.InputBytes >= nv12Size + priorSize)
                    roughPrior = window.Slice(nv12Size, priorSize).ToArray();
            }
            else
            {
                return AiJobStatus.Failed;
            }
        }

        var (variant, modelPath) = ResolveModel(requested, hasPrior: roughPrior is not null);
        if (modelPath is null)
        {
            context.Say("Neural matte model (" + (requested == MatteModelVariant.VitMatte ? VitMatteFileName : ModNetFileName) + ") is not installed in deps\\models.");
            return AiJobStatus.ModelMissing;
        }

        if (!OnnxRuntime.TryLoad(out var rtMessage))
        {
            context.Say(rtMessage);
            return AiJobStatus.ModelMissing;
        }

        var session = Session(context, variant, modelPath);
        var (inW, inH) = ComputeModelSize(w, h);

        OrtTensor[] outputs;
        if (variant == MatteModelVariant.VitMatte)
        {
            var bandRadius = (int)Math.Clamp(float.IsFinite(job.Param0) && job.Param0 > 0 ? job.Param0 : 8f, 1f, 32f);
            var trimap = BuildAutoTrimap(roughPrior, rgbChw, w, h, bandRadius);
            outputs = RunVitMatte(session, rgbChw, trimap, w, h, inW, inH);
        }
        else
        {
            var input = PreprocessModNet(rgbChw, w, h, inW, inH);
            outputs = session.Run([new OrtTensor(session.Inputs[0], [1, 3, inH, inW], input)]);
        }

        var matteTensor = outputs.FirstOrDefault(t => t.Shape.Length >= 3) ?? outputs.FirstOrDefault();
        if (matteTensor is null || matteTensor.Data.Length == 0)
        {
            context.Say("Neural matte model produced no alpha output.");
            return AiJobStatus.Failed;
        }

        var (outH, outW) = ExtractSpatialShape(matteTensor.Shape, inH, inW);
        var contrast = Math.Clamp(float.IsFinite(job.Param1) && job.Param1 > 0 ? job.Param1 : 1.0f, 0.25f, 4.0f);
        PostprocessAlpha(matteTensor.Data, outW, outH, window[..(w * h)], w, h, contrast);
        job.OutputBytes = w * h;
        context.Say((variant == MatteModelVariant.VitMatte ? "ViTMatte" : "MODNet") + ": alpha matte refined.");
        return AiJobStatus.Done;
    }

    // ----- Model resolution & session cache -----

    internal static (MatteModelVariant Variant, string? Path) ResolveModel(MatteModelVariant requested, bool hasPrior, string? folder = null)
    {
        var root = folder ?? AiModels.Folder;
        var vitPath = Path.Combine(root, VitMatteFileName);
        var modPath = Path.Combine(root, ModNetFileName);
        var hasVit = FileExistsNonEmpty(vitPath);
        var hasMod = FileExistsNonEmpty(modPath);

        return requested switch
        {
            MatteModelVariant.ModNet => (MatteModelVariant.ModNet, hasMod ? modPath : null),
            MatteModelVariant.VitMatte => (MatteModelVariant.VitMatte, hasVit ? vitPath : null),
            _ when hasPrior && hasVit => (MatteModelVariant.VitMatte, vitPath),
            _ when hasMod => (MatteModelVariant.ModNet, modPath),
            _ when hasVit => (MatteModelVariant.VitMatte, vitPath),
            _ => (MatteModelVariant.ModNet, null),
        };
    }

    private OrtSession Session(AiWorkerContext context, MatteModelVariant variant, string path)
    {
        if (_sessions.TryGetValue(variant, out var cached))
            return cached;
        var args = context.Arguments;
        var provider = args.Provider == AiExecutionProvider.DirectML ? AiExecutionProvider.DirectML : AiExecutionProvider.Cpu;
        var adapter = GpuAdapters.All.FirstOrDefault(a => a.Luid == args.Luid && args.Luid != 0)?.Index ?? Math.Max(args.AdapterIndex, 0);
        return _sessions[variant] = OrtSession.Create(path, provider, adapter);
    }

    // ----- Pure pre/post-processing & trimap-free synthesis -----

    internal static (int Width, int Height) ComputeModelSize(int width, int height)
    {
        var longest = Math.Max(width, height);
        var scale = longest > RefSide ? (double)RefSide / longest : 1.0;
        var w = Math.Max(Multiple, ((int)Math.Round(width * scale) + Multiple / 2) / Multiple * Multiple);
        var h = Math.Max(Multiple, ((int)Math.Round(height * scale) + Multiple / 2) / Multiple * Multiple);
        return (w, h);
    }

    /// <summary>
    /// Synthesizes a soft trimap (0 = definite background, 0.5 = unknown edge transition, 1 = definite foreground)
    /// from an optional rough alpha prior (or a green-excess optical estimate when no prior is supplied),
    /// keeping ViTMatte completely trimap-free for the user.
    /// </summary>
    internal static float[] BuildAutoTrimap(ReadOnlySpan<byte> roughPrior, ReadOnlySpan<float> rgbChw, int w, int h, int radius)
    {
        var count = w * h;
        var rough = new float[count];
        if (roughPrior.Length >= count)
        {
            for (var i = 0; i < count; i++)
                rough[i] = roughPrior[i] / 255f;
        }
        else
        {
            // Trimap-free optical prior fallback from green-screen excess.
            for (var i = 0; i < count; i++)
            {
                var r = rgbChw[i];
                var g = rgbChw[count + i];
                var b = rgbChw[2 * count + i];
                var excess = g - MathF.Max(r, b);
                rough[i] = Math.Clamp(1f - excess * 2.5f, 0f, 1f);
            }
        }

        // Separable morphological min (erosion) & max (dilation) for definite FG/BG vs unknown band.
        var step = Math.Clamp(radius, 1, 32);
        var erodedH = new float[count];
        var dilatedH = new float[count];
        for (var y = 0; y < h; y++)
        {
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                var lo = 1f;
                var hi = 0f;
                var x0 = Math.Max(0, x - step);
                var x1 = Math.Min(w - 1, x + step);
                for (var k = x0; k <= x1; k++)
                {
                    var v = rough[row + k];
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                }

                erodedH[row + x] = lo;
                dilatedH[row + x] = hi;
            }
        }

        var trimap = new float[count];
        for (var y = 0; y < h; y++)
        {
            var y0 = Math.Max(0, y - step);
            var y1 = Math.Min(h - 1, y + step);
            for (var x = 0; x < w; x++)
            {
                var lo = 1f;
                var hi = 0f;
                for (var k = y0; k <= y1; k++)
                {
                    var idx = k * w + x;
                    if (erodedH[idx] < lo) lo = erodedH[idx];
                    if (dilatedH[idx] > hi) hi = dilatedH[idx];
                }

                trimap[y * w + x] = lo >= 0.85f ? 1.0f : hi <= 0.15f ? 0.0f : 0.5f;
            }
        }

        return trimap;
    }

    /// <summary>MODNet preprocessing: bilinear resize to (inW, inH) and normalize RGB from [0, 1] to [-1, 1].</summary>
    internal static float[] PreprocessModNet(ReadOnlySpan<float> rgbChw, int srcW, int srcH, int inW, int inH)
    {
        var srcPlane = srcW * srcH;
        var dstPlane = inW * inH;
        var tensor = new float[3 * dstPlane];
        for (var c = 0; c < 3; c++)
        {
            var src = rgbChw.Slice(c * srcPlane, srcPlane);
            var dstOffset = c * dstPlane;
            for (var y = 0; y < inH; y++)
            {
                var sy = (y + 0.5) * srcH / inH - 0.5;
                for (var x = 0; x < inW; x++)
                {
                    var sx = (x + 0.5) * srcW / inW - 0.5;
                    var v = SampleBilinear(src, srcW, srcH, sx, sy);
                    tensor[dstOffset + y * inW + x] = Math.Clamp(v, 0f, 1f) * 2f - 1f;
                }
            }
        }

        return tensor;
    }

    private static OrtTensor[] RunVitMatte(OrtSession session, ReadOnlySpan<float> rgbChw, ReadOnlySpan<float> trimap, int srcW, int srcH, int inW, int inH)
    {
        var srcPlane = srcW * srcH;
        var dstPlane = inW * inH;
        var image = new float[3 * dstPlane];
        var tri = new float[dstPlane];

        for (var c = 0; c < 3; c++)
        {
            var src = rgbChw.Slice(c * srcPlane, srcPlane);
            var dstOffset = c * dstPlane;
            var mean = ImageNetMean[c];
            var std = ImageNetStd[c];
            for (var y = 0; y < inH; y++)
            {
                var sy = (y + 0.5) * srcH / inH - 0.5;
                for (var x = 0; x < inW; x++)
                {
                    var sx = (x + 0.5) * srcW / inW - 0.5;
                    image[dstOffset + y * inW + x] = (Math.Clamp(SampleBilinear(src, srcW, srcH, sx, sy), 0f, 1f) - mean) / std;
                }
            }
        }

        for (var y = 0; y < inH; y++)
        {
            var sy = (y + 0.5) * srcH / inH - 0.5;
            for (var x = 0; x < inW; x++)
            {
                var sx = (x + 0.5) * srcW / inW - 0.5;
                tri[y * inW + x] = Math.Clamp(SampleBilinear(trimap, srcW, srcH, sx, sy), 0f, 1f);
            }
        }

        // Support both dual-input ViTMatte (image + trimap) and fused 4-channel [1, 4, H, W] exports.
        if (session.Inputs.Count >= 2)
        {
            var imgName = session.Inputs.FirstOrDefault(n => !n.Contains("trimap", StringComparison.OrdinalIgnoreCase)) ?? session.Inputs[0];
            var triName = session.Inputs.FirstOrDefault(n => n.Contains("trimap", StringComparison.OrdinalIgnoreCase)) ?? session.Inputs[1];
            return session.Run([
                new OrtTensor(imgName, [1, 3, inH, inW], image),
                new OrtTensor(triName, [1, 1, inH, inW], tri),
            ]);
        }

        var fused = new float[4 * dstPlane];
        image.CopyTo(fused, 0);
        tri.CopyTo(fused, 3 * dstPlane);
        return session.Run([new OrtTensor(session.Inputs[0], [1, 4, inH, inW], fused)]);
    }

    internal static void PostprocessAlpha(ReadOnlySpan<float> matte, int srcW, int srcH, Span<byte> dest, int dstW, int dstH, float contrastGamma)
    {
        var direct = srcW == dstW && srcH == dstH;
        for (var y = 0; y < dstH; y++)
        {
            var sy = direct ? y : (y + 0.5) * srcH / dstH - 0.5;
            for (var x = 0; x < dstW; x++)
            {
                var sx = direct ? x : (x + 0.5) * srcW / dstW - 0.5;
                var raw = direct ? matte[y * srcW + x] : SampleBilinear(matte, srcW, srcH, sx, sy);
                var alpha = Math.Clamp(raw, 0f, 1f);
                if (MathF.Abs(contrastGamma - 1f) > 1e-3f)
                    alpha = MathF.Pow(alpha, contrastGamma);
                dest[y * dstW + x] = (byte)Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255);
            }
        }
    }

    private static (int Height, int Width) ExtractSpatialShape(long[] shape, int fallbackH, int fallbackW) => shape.Length switch
    {
        >= 4 => ((int)Math.Max(shape[^2], 1), (int)Math.Max(shape[^1], 1)),
        3 => ((int)Math.Max(shape[1], 1), (int)Math.Max(shape[2], 1)),
        2 => ((int)Math.Max(shape[0], 1), (int)Math.Max(shape[1], 1)),
        _ => (fallbackH, fallbackW),
    };

    private static float[] Rgb24ToChw(ReadOnlySpan<byte> rgb, int w, int h)
    {
        var plane = w * h;
        var chw = new float[3 * plane];
        const float inv = 1f / 255f;
        for (var i = 0; i < plane; i++)
        {
            var p = i * 3;
            chw[i] = rgb[p] * inv;
            chw[plane + i] = rgb[p + 1] * inv;
            chw[2 * plane + i] = rgb[p + 2] * inv;
        }

        return chw;
    }

    private static float[] Nv12ToChw(ReadOnlySpan<byte> nv12, int w, int h)
    {
        var plane = w * h;
        var chw = new float[3 * plane];
        var chroma = nv12[plane..];
        const float inv = 1f / 255f;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = y * w + x;
                var luma = (float)nv12[idx];
                var c = (y / 2) * w + (x / 2) * 2;
                var (cb, cr) = (chroma[c] - 128f, chroma[c + 1] - 128f);
                chw[idx] = Math.Clamp(luma + 1.402f * cr, 0f, 255f) * inv;
                chw[plane + idx] = Math.Clamp(luma - 0.344136f * cb - 0.714136f * cr, 0f, 255f) * inv;
                chw[2 * plane + idx] = Math.Clamp(luma + 1.772f * cb, 0f, 255f) * inv;
            }
        }

        return chw;
    }

    private static float SampleBilinear(ReadOnlySpan<float> plane, int width, int height, double x, double y)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
        var (fx, fy) = ((float)(x - x0), (float)(y - y0));
        var top = plane[y0 * width + x0] * (1f - fx) + plane[y0 * width + x1] * fx;
        var bottom = plane[y1 * width + x0] * (1f - fx) + plane[y1 * width + x1] * fx;
        return top * (1f - fy) + bottom * fy;
    }

    private static bool FileExistsNonEmpty(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    public void Dispose()
    {
        foreach (var session in _sessions.Values)
            session.Dispose();
        _sessions.Clear();
    }
}
