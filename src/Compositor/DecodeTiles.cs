using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0.3: DecodeFrame1 live tile downscaling and many-stream DecoderPool scaling -----
//
// A 9-up grid shows nine videos at a third of the canvas each: decoding them at full size wastes decode output, cache VRAM and the PCIe
// copies across adapters. While playing or scrubbing two or more videos, a plain layer drawn at half (a quarter) of its shown source size or
// less decodes through DecodeFrame1's conversion output at 1/2 (1/4) size; zooming in, soloing one video, pausing, the magnifier's clip,
// a 3D view and every exact-frame scene (FlagExactFrames: exports, captures) snap back to full native size (DecoderPool.PlanStreams).

internal static class TileDownscale
{
    /// <summary>Videos on screen below which nothing downscales (one video is soloed: always full size).</summary>
    public const int MinimumVideos = 2;

    /// <summary>A coarser divisor is taken only once the layer is this far inside its threshold (no flapping on an animated scale).</summary>
    public const double Hysteresis = 0.9;

    /// <summary>
    /// True for a layer whose picture may decode downscaled: a visible, plain video (no effect, mask, blur fill, adjustment, interpolation,
    /// deinterlacing or 3D tilt, whose processing reads source pixels) that is not the magnifier's clip. Pure.
    /// </summary>
    public static bool Eligible(in GpuLayerDescriptor layer, long loupeClipKey)
    {
        const int Excluded = GpuLayerDescriptor.FlagAdjustment | GpuLayerDescriptor.FlagBlurFillOnly | GpuLayerDescriptor.FlagInterpolate
                             | GpuLayerDescriptor.FlagDeinterlace | GpuLayerDescriptor.FlagLiquidGlass;
        return layer.SourceKind == (int)GpuSourceKind.Media && (layer.Flags & GpuLayerDescriptor.FlagVisible) != 0 && (layer.Flags & Excluded) == 0
               && layer.EffectCount == 0 && layer.MaskResourceId < 0 && layer.BlurFillRadius <= 0 && (loupeClipKey == 0 || layer.ClipKey != loupeClipKey)
               && Math.Abs(layer.TiltX) <= 0.01f && Math.Abs(layer.TiltY) <= 0.01f;
    }

    /// <summary>
    /// The layer's box on screen in output pixels: its canvas box at the output's fit scale (the canvas letterboxed into the output, as
    /// SceneRenderer.Letterbox) times the viewer's <paramref name="zoom"/> (FrameSceneHeader.ViewScale; 1 unless letterboxed). Pure.
    /// </summary>
    public static (double Width, double Height) ShownBox(in GpuLayerDescriptor layer, int canvasWidth, int canvasHeight, int outputWidth, int outputHeight, double zoom = 1)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0)
            return (0, 0);
        var (outW, outH) = (outputWidth > 0 ? outputWidth : canvasWidth, outputHeight > 0 ? outputHeight : canvasHeight);
        var scale = Math.Min(outW / (double)canvasWidth, outH / (double)canvasHeight) * (double.IsFinite(zoom) && zoom > 0 ? zoom : 1);
        return (Math.Abs((double)layer.Width) * scale, Math.Abs((double)layer.Height) * scale);
    }

    /// <summary>
    /// The decode output divisor (1, 2 or 4) of a <paramref name="sourceWidth"/> x <paramref name="sourceHeight"/> video drawn in a
    /// <paramref name="boxWidth"/> x <paramref name="boxHeight"/> box showing the <paramref name="cropWidth"/> x <paramref name="cropHeight"/>
    /// fraction of it: 1 unless live (playing or scrubbing), never for exact frames, never with fewer than <see cref="MinimumVideos"/> videos;
    /// else DecodeDownscale's thresholds, going coarser than <paramref name="current"/> only with <see cref="Hysteresis"/> (finer at once). Pure.
    /// </summary>
    public static int Divisor(bool live, bool exactFrames, int videos, double boxWidth, double boxHeight, double cropWidth, double cropHeight,
        int sourceWidth, int sourceHeight, int current)
    {
        if (!live || exactFrames || videos < MinimumVideos || sourceWidth <= 0 || sourceHeight <= 0 || !(boxWidth > 0) || !(boxHeight > 0))
            return 1;
        var shownWidth = sourceWidth * Math.Clamp(double.IsFinite(cropWidth) && cropWidth > 0 ? cropWidth : 1, 1e-3, 1);
        var shownHeight = sourceHeight * Math.Clamp(double.IsFinite(cropHeight) && cropHeight > 0 ? cropHeight : 1, 1e-3, 1);
        var ratio = Math.Max(boxWidth / shownWidth, boxHeight / shownHeight);
        var wanted = DecodeDownscale.Divisor(true, false, ratio * sourceWidth, ratio * sourceHeight, sourceWidth, sourceHeight);
        if (wanted <= Math.Max(current, 1))
            return wanted;
        var strict = DecodeDownscale.Divisor(true, false, ratio / Hysteresis * sourceWidth, ratio / Hysteresis * sourceHeight, sourceWidth, sourceHeight);
        return Math.Max(Math.Max(current, 1), strict);
    }
}

/// <summary>
/// DecoderPool scaling with the videos on screen: past <see cref="HeavyStreams"/> concurrent videos the open-decoder capacity and the decode
/// lane threads grow (12 decoders thrash on 9+ streams: each stream wants its playhead decoder plus one at its next cut), and the editor's
/// piecewise background strip work yields (WorkScheduler.NoteVideoStreams).
/// </summary>
internal static class StreamScaling
{
    /// <summary>Concurrent videos above which the pool scales and background strip work yields.</summary>
    public const int HeavyStreams = 6;

    /// <summary>Open decoders: the base capacity, the most it grows to, and the decoders each video past <see cref="HeavyStreams"/> adds.</summary>
    public const int BaseCapacity = 12, MostCapacity = 24, DecodersPerStream = 2;

    /// <summary>Decode lane threads at most once scaled (each sleeps until it has a frame to decode).</summary>
    public const int MostLanes = 12;

    /// <summary>Active decode lane cap for single-decode-queue adapters (e.g. AMD VCN) so extra lanes do not slam CPU/DWM.</summary>
    public const int SingleQueueMaxLanes = 6;

    /// <summary>The open-decoder capacity for <paramref name="videos"/> concurrent videos. Pure.</summary>
    public static int Capacity(int videos) =>
        videos > HeavyStreams ? Math.Min(MostCapacity, BaseCapacity + (videos - HeavyStreams) * DecodersPerStream) : BaseCapacity;

    /// <summary>
    /// The decode lanes for <paramref name="videos"/> videos: <paramref name="baseLanes"/> up to the heavy threshold, then one per video
    /// plus one, capped at <see cref="MostLanes"/> (or <see cref="SingleQueueMaxLanes"/> when <paramref name="singleDecodeQueue"/> is true)
    /// and never above <c>Math.Max(2, processors - 2)</c> so Windows/DWM retain scheduler headroom; an explicit request or WARP never scales. Pure.
    /// </summary>
    public static int Lanes(int baseLanes, int videos, int processors, int requested, bool warp, bool singleDecodeQueue = false)
    {
        if (requested > 0 || warp)
            return baseLanes;
        var headroom = Math.Max(2, processors - 2);
        var cap = Math.Min(singleDecodeQueue ? SingleQueueMaxLanes : MostLanes, headroom);
        if (videos <= HeavyStreams)
            return Math.Min(baseLanes, cap);
        return Math.Min(Math.Max(baseLanes, videos + 1), cap);
    }

    /// <summary>True when <paramref name="videos"/> concurrent videos make playback heavy (background strip work yields). Pure.</summary>
    public static bool Heavy(int videos) => videos > HeavyStreams;
}
