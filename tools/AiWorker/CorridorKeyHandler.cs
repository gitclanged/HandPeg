#if INCLUDE_CORRIDORKEY
using System.IO;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.CorridorKey;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// Build-gated CorridorKey 2.0 ONNX worker handler (Pass 6.0C, compiled ONLY when INCLUDE_CORRIDORKEY is defined).
/// Serves <see cref="CorridorKeyEngine.CorridorKeyJobKind"/> inside HandPeg.AiWorker.exe:
///   - Loads CorridorKey2.onnx from deps\models on the worker's placement provider (DirectML or CPU).
///   - Reads RGB24 (+ optional clean-plate RGB24) from the payload window or packed frames from the shared AI ring.
///   - Converts inputs to linear light when requested (CorridorKey 2.0 linear color contract), resizes to a multiple-of-32
///     tensor, and binds single-input [1, 3/6, H, W] or dual-input (image + clean_plate) ONNX signatures.
///   - Writes continuous 8-bit alpha matte (w*h bytes) and, when present and requested, despilled RGB24 foreground
///     (w*h*3 bytes) back into the payload window.
/// </summary>
internal sealed class CorridorKeyHandler : IAiJobHandler, IDisposable
{
    private const int RefSide = 512;
    private const int Multiple = 32;
    private const int MaxSide = 4096;

    private OrtSession? _session;

    public IReadOnlyList<AiJobKind> Kinds { get; } = [CorridorKeyEngine.CorridorKeyJobKind];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var (w, h) = (job.Width, job.Height);
        if (w < 2 || h < 2 || Math.Max(w, h) > MaxSide || (long)w * h > window.Length)
            return AiJobStatus.Failed;

        var flags = (CorridorKeyEngine.JobFlags)(job.Flags & unchecked((int)0xFF00_0000));
        var ringGeneration = job.Flags & 0x00FF_FFFF;
        var linearSpace = (flags & CorridorKeyEngine.JobFlags.LinearSpace) != 0;
        var wantFgRgb = (flags & CorridorKeyEngine.JobFlags.OutputForegroundRgb) != 0;

        float[] fgChw;
        float[]? plateChw = null;
        var rgbBytes = w * h * 3;

        if (job.RingFrame != 0)
        {
            if (!context.ZeroCopy)
            {
                context.Say("CorridorKey frames come in the payload on this placement.");
                return AiJobStatus.Unsupported;
            }

            if (job.RingFrame < 0)
                return AiJobStatus.Failed;
            if (context.Ring(ringGeneration, new AiRingLayout(w, h)) is not { } ring)
            {
                context.Say("Ring generation " + ringGeneration + " is gone.");
                return AiJobStatus.StaleRing;
            }

            fgChw = new float[3 * w * h];
            if (!ring.ReadPacked((ulong)job.RingFrame, RingFrameHandler.PackedWithinMilliseconds, fgChw))
            {
                context.Say("Frame " + job.RingFrame + " was never packed.");
                return AiJobStatus.TimedOut;
            }

            if (linearSpace)
                ConvertChwToLinearInPlace(fgChw);
            if ((flags & CorridorKeyEngine.JobFlags.HasCleanPlate) != 0 && job.InputBytes >= rgbBytes && job.InputBytes <= window.Length)
                plateChw = UnpackRgb24ToChw(window[..rgbBytes], w, h, linearSpace);
        }
        else
        {
            if (job.InputBytes < rgbBytes || job.InputBytes > window.Length)
                return AiJobStatus.Failed;

            fgChw = UnpackRgb24ToChw(window[..rgbBytes], w, h, linearSpace);
            if ((flags & CorridorKeyEngine.JobFlags.HasCleanPlate) != 0 && job.InputBytes >= rgbBytes * 2)
                plateChw = UnpackRgb24ToChw(window.Slice(rgbBytes, rgbBytes), w, h, linearSpace);
        }

        var modelPath = Path.Combine(AiModels.Folder, CorridorKeyConfig.ModelFileName);
        if (new FileInfo(modelPath) is not { Exists: true, Length: > 0 })
        {
            context.Say(CorridorKeyConfig.ModelFileName + " is not installed in deps\\models.");
            return AiJobStatus.ModelMissing;
        }

        if (!OnnxRuntime.TryLoad(out var rtMessage))
        {
            context.Say(rtMessage);
            return AiJobStatus.ModelMissing;
        }

        var session = Session(context, modelPath);
        var (inW, inH) = ComputeModelSize(w, h);
        var outputs = RunModel(session, fgChw, plateChw, w, h, inW, inH);
        if (outputs.Length == 0)
        {
            context.Say("CorridorKey model produced no outputs.");
            return AiJobStatus.Failed;
        }

        var alphaTensor = outputs.FirstOrDefault(t => t.Name.Contains("alpha", StringComparison.OrdinalIgnoreCase) || t.Name.Contains("matte", StringComparison.OrdinalIgnoreCase))
            ?? outputs.FirstOrDefault(t => t.Shape.Length >= 4 && t.Shape[1] == 1)
            ?? outputs[0];
        var fgTensor = wantFgRgb
            ? outputs.FirstOrDefault(t => !ReferenceEquals(t, alphaTensor) && t.Shape.Length >= 4 && t.Shape[1] == 3)
            : null;

        var matteBytes = w * h;
        var (aH, aW) = SpatialDims(alphaTensor.Shape, inH, inW);
        var sharpness = Math.Clamp(float.IsFinite(job.Param1) && job.Param1 > 0 ? job.Param1 : 1f, 0.25f, 4f);
        WriteAlpha(alphaTensor.Data, aW, aH, window[..matteBytes], w, h, sharpness);

        if (fgTensor is not null && matteBytes + rgbBytes <= window.Length)
        {
            var (fH, fW) = SpatialDims(fgTensor.Shape, inH, inW);
            WriteRgb24(fgTensor.Data, fW, fH, window.Slice(matteBytes, rgbBytes), w, h, convertLinearToSrgb: linearSpace);
            job.OutputBytes = matteBytes + rgbBytes;
        }
        else
        {
            job.OutputBytes = matteBytes;
        }

        context.Say("CorridorKey 2.0: frame keyed.");
        return AiJobStatus.Done;
    }

    private OrtSession Session(AiWorkerContext context, string path)
    {
        if (_session is not null)
            return _session;
        var args = context.Arguments;
        var provider = args.Provider == AiExecutionProvider.DirectML ? AiExecutionProvider.DirectML : AiExecutionProvider.Cpu;
        var adapter = GpuAdapters.All.FirstOrDefault(a => a.Luid == args.Luid && args.Luid != 0)?.Index ?? Math.Max(argumentsAdapter(args), 0);
        return _session = OrtSession.Create(path, provider, adapter);

        static int argumentsAdapter(AiWorkerArguments a) => a.AdapterIndex;
    }

    private static OrtTensor[] RunModel(OrtSession session, ReadOnlySpan<float> fgChw, float[]? plateChw, int srcW, int srcH, int inW, int inH)
    {
        var fgResized = ResizeChw(fgChw, 3, srcW, srcH, inW, inH);
        if (session.Inputs.Count >= 2 && plateChw is not null)
        {
            var plateResized = ResizeChw(plateChw, 3, srcW, srcH, inW, inH);
            var fgName = session.Inputs.FirstOrDefault(n => !n.Contains("plate", StringComparison.OrdinalIgnoreCase) && !n.Contains("bg", StringComparison.OrdinalIgnoreCase)) ?? session.Inputs[0];
            var plateName = session.Inputs.FirstOrDefault(n => !string.Equals(n, fgName, StringComparison.Ordinal)) ?? session.Inputs[1];
            return session.Run([
                new OrtTensor(fgName, [1, 3, inH, inW], fgResized),
                new OrtTensor(plateName, [1, 3, inH, inW], plateResized),
            ]);
        }

        return session.Run([new OrtTensor(session.Inputs[0], [1, 3, inH, inW], fgResized)]);
    }

    private static (int Width, int Height) ComputeModelSize(int width, int height)
    {
        var longest = Math.Max(width, height);
        var scale = longest > RefSide ? (double)RefSide / longest : 1.0;
        var w = Math.Max(Multiple, ((int)Math.Round(width * scale) + Multiple / 2) / Multiple * Multiple);
        var h = Math.Max(Multiple, ((int)Math.Round(height * scale) + Multiple / 2) / Multiple * Multiple);
        return (w, h);
    }

    private static float[] UnpackRgb24ToChw(ReadOnlySpan<byte> rgb, int w, int h, bool linear)
    {
        var plane = w * h;
        var chw = new float[3 * plane];
        const float inv = 1f / 255f;
        for (var i = 0; i < plane; i++)
        {
            var p = i * 3;
            var r = rgb[p] * inv;
            var g = rgb[p + 1] * inv;
            var b = rgb[p + 2] * inv;
            chw[i] = linear ? CorridorKeyEngine.SrgbToLinear(r) : r;
            chw[plane + i] = linear ? CorridorKeyEngine.SrgbToLinear(g) : g;
            chw[2 * plane + i] = linear ? CorridorKeyEngine.SrgbToLinear(b) : b;
        }

        return chw;
    }

    private static void ConvertChwToLinearInPlace(float[] chw)
    {
        for (var i = 0; i < chw.Length; i++)
            chw[i] = CorridorKeyEngine.SrgbToLinear(chw[i]);
    }

    private static float[] ResizeChw(ReadOnlySpan<float> src, int channels, int srcW, int srcH, int dstW, int dstH)
    {
        var srcPlane = srcW * srcH;
        var dstPlane = dstW * dstH;
        var dst = new float[channels * dstPlane];
        for (var c = 0; c < channels; c++)
        {
            var s = src.Slice(c * srcPlane, srcPlane);
            var offset = c * dstPlane;
            for (var y = 0; y < dstH; y++)
            {
                var sy = (y + 0.5) * srcH / dstH - 0.5;
                for (var x = 0; x < dstW; x++)
                {
                    var sx = (x + 0.5) * srcW / dstW - 0.5;
                    dst[offset + y * dstW + x] = Sample(s, srcW, srcH, sx, sy);
                }
            }
        }

        return dst;
    }

    private static void WriteAlpha(ReadOnlySpan<float> data, int srcW, int srcH, Span<byte> dest, int dstW, int dstH, float sharpness)
    {
        for (var y = 0; y < dstH; y++)
        {
            var sy = (y + 0.5) * srcH / dstH - 0.5;
            for (var x = 0; x < dstW; x++)
            {
                var sx = (x + 0.5) * srcW / dstW - 0.5;
                var a = Math.Clamp(Sample(data, srcW, srcH, sx, sy), 0f, 1f);
                if (MathF.Abs(sharpness - 1f) > 1e-3f)
                    a = MathF.Pow(a, sharpness);
                dest[y * dstW + x] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            }
        }
    }

    private static void WriteRgb24(ReadOnlySpan<float> data, int srcW, int srcH, Span<byte> dest, int dstW, int dstH, bool convertLinearToSrgb)
    {
        var plane = srcW * srcH;
        var rPlane = data[..plane];
        var gPlane = data.Slice(plane, plane);
        var bPlane = data.Slice(2 * plane, plane);
        for (var y = 0; y < dstH; y++)
        {
            var sy = (y + 0.5) * srcH / dstH - 0.5;
            for (var x = 0; x < dstW; x++)
            {
                var sx = (x + 0.5) * srcW / dstW - 0.5;
                var r = Sample(rPlane, srcW, srcH, sx, sy);
                var g = Sample(gPlane, srcW, srcH, sx, sy);
                var b = Sample(bPlane, srcW, srcH, sx, sy);
                if (convertLinearToSrgb)
                {
                    r = CorridorKeyEngine.LinearToSrgb(r);
                    g = CorridorKeyEngine.LinearToSrgb(g);
                    b = CorridorKeyEngine.LinearToSrgb(b);
                }

                var p = (y * dstW + x) * 3;
                dest[p] = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(r, 0f, 1f) * 255f), 0, 255);
                dest[p + 1] = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(g, 0f, 1f) * 255f), 0, 255);
                dest[p + 2] = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(b, 0f, 1f) * 255f), 0, 255);
            }
        }
    }

    private static (int Height, int Width) SpatialDims(long[] shape, int fallbackH, int fallbackW) => shape.Length switch
    {
        >= 4 => ((int)Math.Max(shape[^2], 1), (int)Math.Max(shape[^1], 1)),
        3 => ((int)Math.Max(shape[1], 1), (int)Math.Max(shape[2], 1)),
        _ => (fallbackH, fallbackW),
    };

    private static float Sample(ReadOnlySpan<float> plane, int width, int height, double x, double y)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
        var (fx, fy) = ((float)(x - x0), (float)(y - y0));
        var top = plane[y0 * width + x0] * (1f - fx) + plane[y0 * width + x1] * fx;
        var bottom = plane[y1 * width + x0] * (1f - fx) + plane[y1 * width + x1] * fx;
        return top * (1f - fy) + bottom * fy;
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
    }
}
#endif
