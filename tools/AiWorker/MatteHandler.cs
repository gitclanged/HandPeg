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
    private static readonly float[] ImageNetInvStd = [1f / 0.229f, 1f / 0.224f, 1f / 0.225f];

    private readonly Dictionary<MatteModelVariant, OrtSession> _sessions = [];
    // Reusable scratch buffers (eliminates ~60 MB/frame LOH churn at 1080p inside the memory-capped AI worker).
    private float[]? _rgbScratch, _roughScratch, _erodedScratch, _dilatedScratch, _trimapScratch, _in3Scratch, _in1Scratch, _in4Scratch;
    private float[]? _vhPrefixLo, _vhSuffixLo, _vhPrefixHi, _vhSuffixHi;

    private static float[] EnsureScratch(ref float[]? field, int length) =>
        field is not null && field.Length >= length ? field : field = new float[length];

    // Exact-length reuse for arrays handed directly to OrtTensor (OrtSession.CpuValue computes byte count from Data.Length).
    private static float[] EnsureTensorScratch(ref float[]? field, int length) =>
        field is not null && field.Length == length ? field : field = new float[length];

    public IReadOnlyList<AiJobKind> Kinds { get; } = [StudioKeyerPass.MatteRefineJobKind];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var (w, h) = (job.Width, job.Height);
        if (w < 2 || h < 2 || Math.Max(w, h) > MaxSide || (long)w * h > window.Length)
            return AiJobStatus.Failed;

        // Decode variant from high 8 bits of Flags (low 24 bits hold ring generation when RingFrame != 0).
        var requested = (MatteModelVariant)((job.Flags >> 24) & 0xFF);
        var ringGeneration = job.Flags & 0x00FF_FFFF;

        var priorSize = w * h;
        ReadOnlySpan<byte> roughPrior = default;
        var hasPrior = false;
        var fromRing = job.RingFrame != 0;
        var rgb24Size = w * h * 3;
        var nv12Size = (int)AiControlLayout.Nv12Bytes(w, h);
        var payloadIsRgb24 = false;

        if (fromRing)
        {
            if (!context.ZeroCopy)
            {
                context.Say("Matte refinement pictures come in the payload on this placement.");
                return AiJobStatus.Unsupported;
            }

            if (job.RingFrame < 0)
                return AiJobStatus.Failed;
            if (job.InputBytes >= priorSize && job.InputBytes <= window.Length)
            {
                roughPrior = window[..priorSize];
                hasPrior = true;
            }
        }
        else
        {
            if (job.InputBytes <= 0 || job.InputBytes > window.Length)
                return AiJobStatus.Failed;

            if (job.InputBytes >= rgb24Size)
            {
                payloadIsRgb24 = true;
                if (job.InputBytes >= rgb24Size + priorSize)
                {
                    roughPrior = window.Slice(rgb24Size, priorSize);
                    hasPrior = true;
                }
            }
            else if (w % 2 == 0 && h % 2 == 0 && job.InputBytes >= nv12Size)
            {
                if (job.InputBytes >= nv12Size + priorSize)
                {
                    roughPrior = window.Slice(nv12Size, priorSize);
                    hasPrior = true;
                }
            }
            else
            {
                return AiJobStatus.Failed;
            }
        }

        var (variant, modelPath) = ResolveModel(requested, hasPrior: hasPrior);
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
        if (fromRing)
        {
            if (context.Ring(ringGeneration, new AiRingLayout(w, h)) is not { } ring)
            {
                context.Say("Ring generation " + ringGeneration + " is gone.");
                return AiJobStatus.StaleRing;
            }

            if (variant == MatteModelVariant.ModNet)
            {
                // MODNet only needs RGB at (inW, inH): sample straight from mapped FP16 readback instead of converting 6.2M full-res pixels.
                var input = EnsureTensorScratch(ref _in3Scratch, 3 * inW * inH);
                if (!ring.ReadPacked((ulong)job.RingFrame, RingFrameHandler.PackedWithinMilliseconds, planes => PreprocessModNetFromHalf(planes, w, h, inW, inH, input)))
                {
                    context.Say("Frame " + job.RingFrame + " was never packed.");
                    return AiJobStatus.TimedOut;
                }

                outputs = session.Run([new OrtTensor(session.Inputs[0], [1, 3, inH, inW], input)]);
            }
            else if (hasPrior)
            {
                // ViTMatte with optical roughPrior only needs RGB at (inW, inH): sample straight from mapped FP16 readback.
                var bandRadius = (int)Math.Clamp(float.IsFinite(job.Param0) && job.Param0 > 0 ? job.Param0 : 8f, 1f, 32f);
                var trimap = BuildAutoTrimapCore(roughPrior, default, w, h, bandRadius);
                var dstPlane = inW * inH;
                var imgBuf = session.Inputs.Count >= 2 ? EnsureTensorScratch(ref _in3Scratch, 3 * dstPlane) : EnsureTensorScratch(ref _in4Scratch, 4 * dstPlane);
                if (!ring.ReadPacked((ulong)job.RingFrame, RingFrameHandler.PackedWithinMilliseconds, planes => ResizeNormalizeImageNetFromHalf(planes, w, h, inW, inH, imgBuf)))
                {
                    context.Say("Frame " + job.RingFrame + " was never packed.");
                    return AiJobStatus.TimedOut;
                }

                outputs = RunVitMatteWithPreparedImage(session, imgBuf, trimap, w, h, inW, inH);
            }
            else
            {
                var rgbChw = EnsureScratch(ref _rgbScratch, 3 * w * h);
                if (!ring.ReadPacked((ulong)job.RingFrame, RingFrameHandler.PackedWithinMilliseconds, rgbChw.AsSpan(0, 3 * w * h)))
                {
                    context.Say("Frame " + job.RingFrame + " was never packed.");
                    return AiJobStatus.TimedOut;
                }

                var bandRadius = (int)Math.Clamp(float.IsFinite(job.Param0) && job.Param0 > 0 ? job.Param0 : 8f, 1f, 32f);
                var trimap = BuildAutoTrimapCore(roughPrior, rgbChw.AsSpan(0, 3 * w * h), w, h, bandRadius);
                outputs = RunVitMatte(session, rgbChw.AsSpan(0, 3 * w * h), trimap, w, h, inW, inH);
            }
        }
        else
        {
            var rgbChw = EnsureScratch(ref _rgbScratch, 3 * w * h);
            if (payloadIsRgb24)
                Rgb24ToChwInto(window[..rgb24Size], w, h, rgbChw);
            else
                Nv12ToChwInto(window[..nv12Size], w, h, rgbChw);

            if (variant == MatteModelVariant.VitMatte)
            {
                var bandRadius = (int)Math.Clamp(float.IsFinite(job.Param0) && job.Param0 > 0 ? job.Param0 : 8f, 1f, 32f);
                var trimap = BuildAutoTrimapCore(roughPrior, rgbChw.AsSpan(0, 3 * w * h), w, h, bandRadius);
                outputs = RunVitMatte(session, rgbChw.AsSpan(0, 3 * w * h), trimap, w, h, inW, inH);
            }
            else
            {
                var input = EnsureTensorScratch(ref _in3Scratch, 3 * inW * inH);
                PreprocessModNetInto(rgbChw.AsSpan(0, 3 * w * h), w, h, inW, inH, input);
                outputs = session.Run([new OrtTensor(session.Inputs[0], [1, 3, inH, inW], input)]);
            }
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
        var erodedH = new float[count];
        var dilatedH = new float[count];
        var trimap = new float[count];
        var maxDim = Math.Max(w, h);
        BuildAutoTrimapInto(roughPrior, rgbChw, w, h, radius, rough, erodedH, dilatedH, trimap,
            new float[maxDim], new float[maxDim], new float[maxDim], new float[maxDim]);
        return trimap;
    }

    private ReadOnlySpan<float> BuildAutoTrimapCore(ReadOnlySpan<byte> roughPrior, ReadOnlySpan<float> rgbChw, int w, int h, int radius)
    {
        var count = w * h;
        var rough = EnsureScratch(ref _roughScratch, count);
        var erodedH = EnsureScratch(ref _erodedScratch, count);
        var dilatedH = EnsureScratch(ref _dilatedScratch, count);
        var trimap = EnsureScratch(ref _trimapScratch, count);
        var maxDim = Math.Max(w, h);
        BuildAutoTrimapInto(roughPrior, rgbChw, w, h, radius, rough, erodedH, dilatedH, trimap,
            EnsureScratch(ref _vhPrefixLo, maxDim), EnsureScratch(ref _vhSuffixLo, maxDim),
            EnsureScratch(ref _vhPrefixHi, maxDim), EnsureScratch(ref _vhSuffixHi, maxDim));
        return trimap.AsSpan(0, count);
    }

    // Separable O(1)-per-pixel van Herk / Gil-Werman morphological min/max horizontally + row-major contiguous SIMD vertical pass (bit-identical).
    private static void BuildAutoTrimapInto(ReadOnlySpan<byte> roughPrior, ReadOnlySpan<float> rgbChw, int w, int h, int radius,
        float[] rough, float[] erodedH, float[] dilatedH, float[] trimap,
        float[] pLo, float[] sLo, float[] pHi, float[] sHi)
    {
        var count = w * h;
        if (roughPrior.Length >= count)
        {
            const float inv255 = 1f / 255f;
            for (var i = 0; i < count; i++)
                rough[i] = roughPrior[i] * inv255;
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

        // Horizontal O(1)/pixel van Herk / Gil-Werman sliding window of diameter 2*step+1.
        var step = Math.Clamp(radius, 1, 32);
        var win = 2 * step + 1;
        for (var y = 0; y < h; y++)
        {
            var row = y * w;
            var src = rough.AsSpan(row, w);
            for (var x = 0; x < w; x++)
            {
                var v = src[x];
                if (x % win == 0)
                    pLo[x] = pHi[x] = v;
                else
                {
                    pLo[x] = MathF.Min(pLo[x - 1], v);
                    pHi[x] = MathF.Max(pHi[x - 1], v);
                }
            }

            for (var x = w - 1; x >= 0; x--)
            {
                var v = src[x];
                if (x == w - 1 || (x + 1) % win == 0)
                    sLo[x] = sHi[x] = v;
                else
                {
                    sLo[x] = MathF.Min(sLo[x + 1], v);
                    sHi[x] = MathF.Max(sHi[x + 1], v);
                }
            }

            var dstLo = erodedH.AsSpan(row, w);
            var dstHi = dilatedH.AsSpan(row, w);
            var lastBlock = (w - 1) / win;
            for (var x = 0; x < w; x++)
            {
                var l = x - step;
                var r = x + step;
                if (l <= 0)
                {
                    var rr = Math.Min(r, w - 1);
                    dstLo[x] = pLo[rr];
                    dstHi[x] = pHi[rr];
                }
                else if (r >= w)
                {
                    if (l / win == lastBlock)
                    {
                        dstLo[x] = sLo[l];
                        dstHi[x] = sHi[l];
                    }
                    else
                    {
                        dstLo[x] = MathF.Min(sLo[l], pLo[w - 1]);
                        dstHi[x] = MathF.Max(sHi[l], pHi[w - 1]);
                    }
                }
                else
                {
                    dstLo[x] = MathF.Min(sLo[l], pLo[r]);
                    dstHi[x] = MathF.Max(sHi[l], pHi[r]);
                }
            }
        }

        // Row-major contiguous vertical pass (linear memory sweeps across x with SIMD Vector<float> instead of 7.6 KB strided column reads).
        var vecWidth = System.Numerics.Vector<float>.Count;
        var loRow = pLo;
        var hiRow = pHi;
        for (var y = 0; y < h; y++)
        {
            var y0 = Math.Max(0, y - step);
            var y1 = Math.Min(h - 1, y + step);
            erodedH.AsSpan(y0 * w, w).CopyTo(loRow.AsSpan(0, w));
            dilatedH.AsSpan(y0 * w, w).CopyTo(hiRow.AsSpan(0, w));
            var vLo = System.Runtime.InteropServices.MemoryMarshal.Cast<float, System.Numerics.Vector<float>>(loRow.AsSpan(0, w));
            var vHi = System.Runtime.InteropServices.MemoryMarshal.Cast<float, System.Numerics.Vector<float>>(hiRow.AsSpan(0, w));
            var tailStart = vLo.Length * vecWidth;
            for (var k = y0 + 1; k <= y1; k++)
            {
                var eSpan = erodedH.AsSpan(k * w, w);
                var dSpan = dilatedH.AsSpan(k * w, w);
                var ve = System.Runtime.InteropServices.MemoryMarshal.Cast<float, System.Numerics.Vector<float>>(eSpan);
                var vd = System.Runtime.InteropServices.MemoryMarshal.Cast<float, System.Numerics.Vector<float>>(dSpan);
                for (var v = 0; v < vLo.Length; v++)
                {
                    vLo[v] = System.Numerics.Vector.Min(vLo[v], ve[v]);
                    vHi[v] = System.Numerics.Vector.Max(vHi[v], vd[v]);
                }

                for (var x = tailStart; x < w; x++)
                {
                    if (eSpan[x] < loRow[x]) loRow[x] = eSpan[x];
                    if (dSpan[x] > hiRow[x]) hiRow[x] = dSpan[x];
                }
            }

            var dst = trimap.AsSpan(y * w, w);
            for (var x = 0; x < w; x++)
                dst[x] = loRow[x] >= 0.85f ? 1.0f : hiRow[x] <= 0.15f ? 0.0f : 0.5f;
        }
    }

    /// <summary>MODNet preprocessing: bilinear resize to (inW, inH) and normalize RGB from [0, 1] to [-1, 1].</summary>
    internal static float[] PreprocessModNet(ReadOnlySpan<float> rgbChw, int srcW, int srcH, int inW, int inH)
    {
        var tensor = new float[3 * inW * inH];
        PreprocessModNetInto(rgbChw, srcW, srcH, inW, inH, tensor);
        return tensor;
    }

    private static void PreprocessModNetInto(ReadOnlySpan<float> rgbChw, int srcW, int srcH, int inW, int inH, float[] tensor)
    {
        var srcPlane = srcW * srcH;
        var dstPlane = inW * inH;
        Span<int> x0s = stackalloc int[inW];
        Span<int> x1s = stackalloc int[inW];
        Span<float> fxs = stackalloc float[inW];
        PrepareAxis(inW, srcW, x0s, x1s, fxs);

        var maxY = srcH - 1;
        for (var y = 0; y < inH; y++)
        {
            var sy = Math.Clamp((y + 0.5) * srcH / inH - 0.5, 0, maxY);
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, maxY);
            var fy = (float)(sy - y0);
            var invFy = 1f - fy;
            var dstRow = y * inW;
            for (var c = 0; c < 3; c++)
            {
                var cSrc = c * srcPlane;
                var row0 = rgbChw.Slice(cSrc + y0 * srcW, srcW);
                var row1 = rgbChw.Slice(cSrc + y1 * srcW, srcW);
                var dst = tensor.AsSpan(c * dstPlane + dstRow, inW);
                for (var x = 0; x < inW; x++)
                {
                    var x0 = x0s[x];
                    var x1 = x1s[x];
                    var fx = fxs[x];
                    var invFx = 1f - fx;
                    var v = (row0[x0] * invFx + row0[x1] * fx) * invFy + (row1[x0] * invFx + row1[x1] * fx) * fy;
                    dst[x] = Math.Clamp(v, 0f, 1f) * 2f - 1f;
                }
            }
        }
    }

    private static void PreprocessModNetFromHalf(ReadOnlySpan<Half> rgbHalf, int srcW, int srcH, int inW, int inH, float[] tensor)
    {
        var srcPlane = srcW * srcH;
        var dstPlane = inW * inH;
        Span<int> x0s = stackalloc int[inW];
        Span<int> x1s = stackalloc int[inW];
        Span<float> fxs = stackalloc float[inW];
        PrepareAxis(inW, srcW, x0s, x1s, fxs);

        var maxY = srcH - 1;
        for (var y = 0; y < inH; y++)
        {
            var sy = Math.Clamp((y + 0.5) * srcH / inH - 0.5, 0, maxY);
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, maxY);
            var fy = (float)(sy - y0);
            var invFy = 1f - fy;
            var dstRow = y * inW;
            for (var c = 0; c < 3; c++)
            {
                var cSrc = c * srcPlane;
                var row0 = rgbHalf.Slice(cSrc + y0 * srcW, srcW);
                var row1 = rgbHalf.Slice(cSrc + y1 * srcW, srcW);
                var dst = tensor.AsSpan(c * dstPlane + dstRow, inW);
                for (var x = 0; x < inW; x++)
                {
                    var x0 = x0s[x];
                    var x1 = x1s[x];
                    var fx = fxs[x];
                    var invFx = 1f - fx;
                    var v = ((float)row0[x0] * invFx + (float)row0[x1] * fx) * invFy + ((float)row1[x0] * invFx + (float)row1[x1] * fx) * fy;
                    dst[x] = Math.Clamp(v, 0f, 1f) * 2f - 1f;
                }
            }
        }
    }

    private static void ResizeNormalizeImageNetFromHalf(ReadOnlySpan<Half> rgbHalf, int srcW, int srcH, int inW, int inH, float[] dst)
    {
        var srcPlane = srcW * srcH;
        var dstPlane = inW * inH;
        Span<int> x0s = stackalloc int[inW];
        Span<int> x1s = stackalloc int[inW];
        Span<float> fxs = stackalloc float[inW];
        PrepareAxis(inW, srcW, x0s, x1s, fxs);

        var maxY = srcH - 1;
        for (var y = 0; y < inH; y++)
        {
            var sy = Math.Clamp((y + 0.5) * srcH / inH - 0.5, 0, maxY);
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, maxY);
            var fy = (float)(sy - y0);
            var invFy = 1f - fy;
            var dstRow = y * inW;
            for (var c = 0; c < 3; c++)
            {
                var mean = ImageNetMean[c];
                var invStd = ImageNetInvStd[c];
                var cSrc = c * srcPlane;
                var row0 = rgbHalf.Slice(cSrc + y0 * srcW, srcW);
                var row1 = rgbHalf.Slice(cSrc + y1 * srcW, srcW);
                var outRow = dst.AsSpan(c * dstPlane + dstRow, inW);
                for (var x = 0; x < inW; x++)
                {
                    var x0 = x0s[x];
                    var x1 = x1s[x];
                    var fx = fxs[x];
                    var invFx = 1f - fx;
                    var v = ((float)row0[x0] * invFx + (float)row0[x1] * fx) * invFy + ((float)row1[x0] * invFx + (float)row1[x1] * fx) * fy;
                    outRow[x] = (Math.Clamp(v, 0f, 1f) - mean) * invStd;
                }
            }
        }
    }

    private OrtTensor[] RunVitMatte(OrtSession session, ReadOnlySpan<float> rgbChw, ReadOnlySpan<float> trimap, int srcW, int srcH, int inW, int inH)
    {
        var srcPlane = srcW * srcH;
        var dstPlane = inW * inH;
        var dual = session.Inputs.Count >= 2;
        var imgBuf = dual ? EnsureTensorScratch(ref _in3Scratch, 3 * dstPlane) : EnsureTensorScratch(ref _in4Scratch, 4 * dstPlane);
        Span<int> x0s = stackalloc int[inW];
        Span<int> x1s = stackalloc int[inW];
        Span<float> fxs = stackalloc float[inW];
        PrepareAxis(inW, srcW, x0s, x1s, fxs);

        var maxY = srcH - 1;
        for (var y = 0; y < inH; y++)
        {
            var sy = Math.Clamp((y + 0.5) * srcH / inH - 0.5, 0, maxY);
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, maxY);
            var fy = (float)(sy - y0);
            var invFy = 1f - fy;
            var dstRow = y * inW;
            for (var c = 0; c < 3; c++)
            {
                var mean = ImageNetMean[c];
                var invStd = ImageNetInvStd[c];
                var cSrc = c * srcPlane;
                var row0 = rgbChw.Slice(cSrc + y0 * srcW, srcW);
                var row1 = rgbChw.Slice(cSrc + y1 * srcW, srcW);
                var outRow = imgBuf.AsSpan(c * dstPlane + dstRow, inW);
                for (var x = 0; x < inW; x++)
                {
                    var x0 = x0s[x];
                    var x1 = x1s[x];
                    var fx = fxs[x];
                    var invFx = 1f - fx;
                    var v = (row0[x0] * invFx + row0[x1] * fx) * invFy + (row1[x0] * invFx + row1[x1] * fx) * fy;
                    outRow[x] = (Math.Clamp(v, 0f, 1f) - mean) * invStd;
                }
            }
        }

        return RunVitMatteWithPreparedImage(session, imgBuf, trimap, srcW, srcH, inW, inH);
    }

    private OrtTensor[] RunVitMatteWithPreparedImage(OrtSession session, float[] imgBuf, ReadOnlySpan<float> trimap, int srcW, int srcH, int inW, int inH)
    {
        var dstPlane = inW * inH;
        var dual = session.Inputs.Count >= 2;
        var triDst = dual ? EnsureTensorScratch(ref _in1Scratch, dstPlane).AsSpan(0, dstPlane) : imgBuf.AsSpan(3 * dstPlane, dstPlane);
        Span<int> x0s = stackalloc int[inW];
        Span<int> x1s = stackalloc int[inW];
        Span<float> fxs = stackalloc float[inW];
        PrepareAxis(inW, srcW, x0s, x1s, fxs);

        var maxY = srcH - 1;
        for (var y = 0; y < inH; y++)
        {
            var sy = Math.Clamp((y + 0.5) * srcH / inH - 0.5, 0, maxY);
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, maxY);
            var fy = (float)(sy - y0);
            var invFy = 1f - fy;
            var row0 = trimap.Slice(y0 * srcW, srcW);
            var row1 = trimap.Slice(y1 * srcW, srcW);
            var outRow = triDst.Slice(y * inW, inW);
            for (var x = 0; x < inW; x++)
            {
                var x0 = x0s[x];
                var x1 = x1s[x];
                var fx = fxs[x];
                var invFx = 1f - fx;
                var v = (row0[x0] * invFx + row0[x1] * fx) * invFy + (row1[x0] * invFx + row1[x1] * fx) * fy;
                outRow[x] = Math.Clamp(v, 0f, 1f);
            }
        }

        // Support both dual-input ViTMatte (image + trimap) and fused 4-channel [1, 4, H, W] exports.
        if (dual)
        {
            var imgName = session.Inputs.FirstOrDefault(n => !n.Contains("trimap", StringComparison.OrdinalIgnoreCase)) ?? session.Inputs[0];
            var triName = session.Inputs.FirstOrDefault(n => n.Contains("trimap", StringComparison.OrdinalIgnoreCase)) ?? session.Inputs[1];
            return session.Run([
                new OrtTensor(imgName, [1, 3, inH, inW], imgBuf),
                new OrtTensor(triName, [1, 1, inH, inW], _in1Scratch!),
            ]);
        }

        return session.Run([new OrtTensor(session.Inputs[0], [1, 4, inH, inW], imgBuf)]);
    }

    private static void PrepareAxis(int dstLen, int srcLen, Span<int> x0s, Span<int> x1s, Span<float> fxs)
    {
        var max = srcLen - 1;
        for (var x = 0; x < dstLen; x++)
        {
            var sx = Math.Clamp((x + 0.5) * srcLen / dstLen - 0.5, 0, max);
            var x0 = (int)sx;
            x0s[x] = x0;
            x1s[x] = Math.Min(x0 + 1, max);
            fxs[x] = (float)(sx - x0);
        }
    }

    internal static void PostprocessAlpha(ReadOnlySpan<float> matte, int srcW, int srcH, Span<byte> dest, int dstW, int dstH, float contrastGamma)
    {
        var hasGamma = MathF.Abs(contrastGamma - 1f) > 1e-3f;
        if (srcW == dstW && srcH == dstH)
        {
            var count = dstW * dstH;
            if (!hasGamma)
            {
                for (var i = 0; i < count; i++)
                    dest[i] = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(matte[i], 0f, 1f) * 255f), 0, 255);
            }
            else
            {
                for (var i = 0; i < count; i++)
                    dest[i] = (byte)Math.Clamp((int)MathF.Round(MathF.Pow(Math.Clamp(matte[i], 0f, 1f), contrastGamma) * 255f), 0, 255);
            }

            return;
        }

        Span<int> x0s = dstW <= 2048 ? stackalloc int[dstW] : new int[dstW];
        Span<int> x1s = dstW <= 2048 ? stackalloc int[dstW] : new int[dstW];
        Span<float> fxs = dstW <= 2048 ? stackalloc float[dstW] : new float[dstW];
        PrepareAxis(dstW, srcW, x0s, x1s, fxs);

        var maxY = srcH - 1;
        for (var y = 0; y < dstH; y++)
        {
            var sy = Math.Clamp((y + 0.5) * srcH / dstH - 0.5, 0, maxY);
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, maxY);
            var fy = (float)(sy - y0);
            var invFy = 1f - fy;
            var row0 = matte.Slice(y0 * srcW, srcW);
            var row1 = matte.Slice(y1 * srcW, srcW);
            var outRow = dest.Slice(y * dstW, dstW);
            if (!hasGamma)
            {
                for (var x = 0; x < dstW; x++)
                {
                    var x0 = x0s[x];
                    var x1 = x1s[x];
                    var fx = fxs[x];
                    var invFx = 1f - fx;
                    var raw = (row0[x0] * invFx + row0[x1] * fx) * invFy + (row1[x0] * invFx + row1[x1] * fx) * fy;
                    outRow[x] = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(raw, 0f, 1f) * 255f), 0, 255);
                }
            }
            else
            {
                for (var x = 0; x < dstW; x++)
                {
                    var x0 = x0s[x];
                    var x1 = x1s[x];
                    var fx = fxs[x];
                    var invFx = 1f - fx;
                    var raw = (row0[x0] * invFx + row0[x1] * fx) * invFy + (row1[x0] * invFx + row1[x1] * fx) * fy;
                    outRow[x] = (byte)Math.Clamp((int)MathF.Round(MathF.Pow(Math.Clamp(raw, 0f, 1f), contrastGamma) * 255f), 0, 255);
                }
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

    private static void Rgb24ToChwInto(ReadOnlySpan<byte> rgb, int w, int h, float[] chw)
    {
        var plane = w * h;
        const float inv = 1f / 255f;
        for (var i = 0; i < plane; i++)
        {
            var p = i * 3;
            chw[i] = rgb[p] * inv;
            chw[plane + i] = rgb[p + 1] * inv;
            chw[2 * plane + i] = rgb[p + 2] * inv;
        }
    }

    private static void Nv12ToChwInto(ReadOnlySpan<byte> nv12, int w, int h, float[] chw)
    {
        var plane = w * h;
        var chroma = nv12[plane..];
        const float inv = 1f / 255f;
        for (var y = 0; y < h; y++)
        {
            var yRow = y * w;
            var cRow = (y >> 1) * w;
            for (var x = 0; x < w; x++)
            {
                var idx = yRow + x;
                var luma = (float)nv12[idx];
                var c = cRow + (x & ~1);
                var (cb, cr) = (chroma[c] - 128f, chroma[c + 1] - 128f);
                chw[idx] = Math.Clamp(luma + 1.402f * cr, 0f, 255f) * inv;
                chw[plane + idx] = Math.Clamp(luma - 0.344136f * cb - 0.714136f * cr, 0f, 255f) * inv;
                chw[2 * plane + idx] = Math.Clamp(luma + 1.772f * cb, 0f, 255f) * inv;
            }
        }
    }

    private static bool FileExistsNonEmpty(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    public void Dispose()
    {
        foreach (var session in _sessions.Values)
            session.Dispose();
        _sessions.Clear();
    }
}
