using System.Diagnostics;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0B2 Wave 0 spine: Dual-Video Scrub Turbo -----
//
// Whipping the playhead across a stack of two or more videos decodes key frames (IDR) only, then snaps to the exact frame after an
// adaptive 35-50 ms rest (user decision: by decode cost). Hidden lower tracks under an opaque full-frame layer are not decoded, small
// picture-in-picture layers decode downscaled while scrubbing, and a scrubbed picture that mixes layer times is presented rather than held.
// Paused, playing and exact (export, filmstrip, test) frames are untouched: every path here is scrub-only and switchable (TurboDisableBits).

internal enum ScrubTurboMode
{
    /// <summary>Every layer chases its exact frame (as before this pass).</summary>
    Exact = 0,

    /// <summary>A fast scrub over a multi-video stack: lanes decode the nearest key frame only (no forward decode to the exact frame).</summary>
    KeyframeOnly = 1,
}

internal static class ScrubTurbo
{
    /// <summary>Playhead speed (timeline seconds per wall second) that enters key-frame-only scrubbing, and the lower one that leaves it.</summary>
    public const double EnterVelocity = 6.0, LeaveVelocity = 3.0;

    /// <summary>Visible video layers a stack needs before key-frame-only scrubbing pays (one video keeps today's exact scrub).</summary>
    public const int MinVideoLayers = 2;

    /// <summary>The adaptive rest before the exact frame (user decision: 35-50 ms by decode cost).</summary>
    public const int DwellMinMs = 35, DwellMaxMs = 50;

    /// <summary>Decode costs (one frame, ms) mapped to the shortest and the longest rest.</summary>
    public const double CheapDecodeMs = 4.0, CostlyDecodeMs = 16.0;

    /// <summary>
    /// The rest before snapping to the exact frame: <see cref="DwellMinMs"/> at or below <see cref="CheapDecodeMs"/>, <see cref="DwellMaxMs"/>
    /// at or above <see cref="CostlyDecodeMs"/> (and when the cost is unknown), linear between. Pure.
    /// </summary>
    public static int DwellMs(double decodeCostMs)
    {
        if (double.IsNaN(decodeCostMs) || decodeCostMs <= 0)
            return DwellMaxMs;
        var t = Math.Clamp((decodeCostMs - CheapDecodeMs) / (CostlyDecodeMs - CheapDecodeMs), 0, 1);
        return (int)Math.Round(DwellMinMs + t * (DwellMaxMs - DwellMinMs), MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The velocity gate: key frames only while a held or rapid scrub (never an exact frame) moves a stack of at least
    /// <see cref="MinVideoLayers"/> videos at <see cref="EnterVelocity"/> or more; once in, until it slows below <see cref="LeaveVelocity"/>. Pure.
    /// </summary>
    public static ScrubTurboMode Gate(bool scrubbing, bool exactFrames, int videoLayers, double velocity, ScrubTurboMode current) =>
        !scrubbing || exactFrames || videoLayers < MinVideoLayers ? ScrubTurboMode.Exact
        : velocity >= (current == ScrubTurboMode.KeyframeOnly ? LeaveVelocity : EnterVelocity) ? ScrubTurboMode.KeyframeOnly
        : ScrubTurboMode.Exact;
}

/// <summary>
/// One worker's scrub tracker (compositor thread only): the playhead velocity over scrub scenes (smoothed), the gate's mode, and the snap
/// to the exact frame once the playhead rested <see cref="DwellMs"/>.
/// </summary>
internal sealed class ScrubTurboState
{
    private double _lastSeconds = double.NaN;
    private long _lastAt, _movedAt;

    public ScrubTurboMode Mode { get; private set; }

    /// <summary>Smoothed playhead speed, timeline seconds per wall second (0 when not scrubbing).</summary>
    public double Velocity { get; private set; }

    public int DwellMs { get; private set; } = ScrubTurbo.DwellMaxMs;

    /// <summary>
    /// Observes a scene (Stopwatch <paramref name="timestamp"/>): outside a scrub, or for an exact frame, everything resets to Exact; inside,
    /// the velocity follows the playhead, the dwell the decode cost, and the gate decides. Returns the mode for this scene.
    /// </summary>
    public ScrubTurboMode Observe(double playheadSeconds, long timestamp, bool scrubbing, bool exactFrames, int videoLayers, double decodeCostMs)
    {
        if (!scrubbing || exactFrames)
        {
            Reset();
            return Mode;
        }

        if (!double.IsNaN(_lastSeconds) && timestamp > _lastAt)
        {
            var moved = Math.Abs(playheadSeconds - _lastSeconds);
            var speed = moved / ((timestamp - _lastAt) / (double)Stopwatch.Frequency);
            Velocity = Velocity <= 0 ? speed : Velocity * 0.5 + speed * 0.5;
            if (moved > 0)
                _movedAt = timestamp;
        }
        else if (double.IsNaN(_lastSeconds))
        {
            _movedAt = timestamp;
        }

        (_lastSeconds, _lastAt) = (playheadSeconds, timestamp);
        DwellMs = ScrubTurbo.DwellMs(decodeCostMs);
        Mode = ScrubTurbo.Gate(true, false, videoLayers, Velocity, Mode);
        return Mode;
    }

    /// <summary>True (once) when key-frame-only scrubbing rested <see cref="DwellMs"/>: the mode drops to Exact and the caller redraws.</summary>
    public bool SnapDue(long now)
    {
        if (Mode != ScrubTurboMode.KeyframeOnly || (now - _movedAt) * 1000 < (long)DwellMs * Stopwatch.Frequency)
            return false;
        (Mode, Velocity) = (ScrubTurboMode.Exact, 0);
        return true;
    }

    public void Reset()
    {
        (Mode, Velocity, _lastSeconds, _lastAt, _movedAt) = (ScrubTurboMode.Exact, 0, double.NaN, 0, 0);
    }
}

/// <summary>
/// The scene's turbo plan, made by the worker before it draws (CompositorWorker.PlanTurbo) and read on the compositor thread by DecoderPool
/// demands and SceneRenderer: the scrub mode, the snap dwell, how many bottom layers are hidden, the scrub flag, and the disabled paths.
/// </summary>
internal readonly record struct TurboPlan(ScrubTurboMode Mode, int DwellMs, int OccludedBelow, bool Scrubbing, TurboDisableBits Disabled, double Velocity)
{
    public static TurboPlan None { get; } = new(ScrubTurboMode.Exact, ScrubTurbo.DwellMaxMs, 0, false, TurboDisableBits.None, 0);

    /// <summary>Lanes decode key frames only for this scene.</summary>
    public bool KeyframeOnly => Mode == ScrubTurboMode.KeyframeOnly && (Disabled & TurboDisableBits.KeyframeScrub) == 0;

    /// <summary>Layer <paramref name="index"/> (bottom first) is hidden: its decode demand is skipped.</summary>
    public bool Hidden(int index) => (Disabled & TurboDisableBits.OcclusionCulling) == 0 && index >= 0 && index < OccludedBelow;

    /// <summary>Small layers may decode downscaled (<see cref="DecodeDownscale"/>).</summary>
    public bool Downscales => Scrubbing && (Disabled & TurboDisableBits.Downscale) == 0;
}

/// <summary>Opaque full-frame occlusion: lower tracks wholly under an opaque layer that covers the canvas are not decoded.</summary>
internal static class OcclusionCulling
{
    /// <summary>Half a pixel of slack on each canvas edge.</summary>
    private const float Slack = 0.5f;

    /// <summary>
    /// The number of bottom layers hidden under the topmost layer that <see cref="Covers"/> the canvas (0: none, or a 3D view, where every
    /// plane shows). Layers are bottom first. Pure.
    /// </summary>
    public static int HiddenBelow(ReadOnlySpan<GpuLayerDescriptor> layers, int canvasWidth, int canvasHeight, bool flatView)
    {
        if (!flatView || canvasWidth <= 0 || canvasHeight <= 0)
            return 0;
        for (var i = layers.Length - 1; i > 0; i--)
        {
            if (Covers(layers[i], canvasWidth, canvasHeight))
                return i;
        }

        return 0;
    }

    /// <summary>
    /// True for a visible, opaque, normal-blend, unmasked, effect-free, unrotated and untilted video (or opaque solid colour) whose full source
    /// fills a box covering the canvas. Anything that could let a lower layer show (adjustment, blur fill, Liquid Glass, a still with alpha, a
    /// 3D tilt, which the flat view draws in perspective: SceneRenderer's Matrix4.Box) does not cover.
    /// </summary>
    public static bool Covers(in GpuLayerDescriptor layer, int canvasWidth, int canvasHeight)
    {
        const int Excluded = GpuLayerDescriptor.FlagAdjustment | GpuLayerDescriptor.FlagBlurFillOnly | GpuLayerDescriptor.FlagLiquidGlass;
        if ((layer.Flags & GpuLayerDescriptor.FlagVisible) == 0 || (layer.Flags & Excluded) != 0)
            return false;
        var opaqueSource = layer.SourceKind == (int)GpuSourceKind.Media || (layer.SourceKind == (int)GpuSourceKind.SolidColor && layer.SolidA >= 1f);
        if (!opaqueSource || layer.Opacity < 1f || layer.BlendMode != 0 || layer.MaskResourceId >= 0 || layer.EffectCount != 0 || layer.BlurFillRadius > 0)
            return false;
        // F14: a tilted layer's perspective quad no longer fills its box, so it never hides what is under it (non-finite tilt included).
        if (Math.Abs(layer.Rotation % 360f) > 0.01f || !(Math.Abs(layer.TiltX) <= 0.01f && Math.Abs(layer.TiltY) <= 0.01f) || !FullSource(layer))
            return false;
        return layer.X <= Slack && layer.Y <= Slack && layer.X + layer.Width >= canvasWidth - Slack && layer.Y + layer.Height >= canvasHeight - Slack;
    }

    // The whole source is shown: edges (0, 0, 1, 1), or an unset crop (all 0).
    private static bool FullSource(in GpuLayerDescriptor layer) =>
        layer.CropLeft <= 0 && layer.CropTop <= 0 && ((layer.CropRight >= 1 && layer.CropBottom >= 1) || (layer.CropRight == 0 && layer.CropBottom == 0));
}

/// <summary>DecodeFrame1 hardware downscale for small picture-in-picture / overlay layers during an active scrub.</summary>
internal static class DecodeDownscale
{
    /// <summary>
    /// The decode output divisor (1, 2 or 4) for a <paramref name="sourceWidth"/> x <paramref name="sourceHeight"/> video drawn in a box of
    /// <paramref name="boxWidth"/> x <paramref name="boxHeight"/> output pixels: 1 unless scrubbing (never exact frames); 2 when the box is at
    /// most half the source on both sides; 4 at a quarter. Pure.
    /// </summary>
    public static int Divisor(bool scrubbing, bool exactFrames, double boxWidth, double boxHeight, int sourceWidth, int sourceHeight)
    {
        if (!scrubbing || exactFrames || sourceWidth <= 0 || sourceHeight <= 0 || boxWidth <= 0 || boxHeight <= 0)
            return 1;
        var ratio = Math.Max(boxWidth / sourceWidth, boxHeight / sourceHeight);
        return ratio <= 0.25 ? 4 : ratio <= 0.5 ? 2 : 1;
    }

    /// <summary>The downscaled NV12 output size: each side divided, rounded down to even, at least 64 (never above the source). Pure.</summary>
    public static (int Width, int Height) Output(int sourceWidth, int sourceHeight, int divisor)
    {
        if (divisor <= 1)
            return (sourceWidth, sourceHeight);
        return (Math.Min(sourceWidth, Math.Max(64, sourceWidth / divisor & ~1)), Math.Min(sourceHeight, Math.Max(64, sourceHeight / divisor & ~1)));
    }
}

/// <summary>The DecodeFrame1 command-allocator / bitstream submission ring: decode the next frame while earlier ones run, no CPU fence wait.</summary>
internal static class DecodeSubmissionRing
{
    /// <summary>The deepest ring a lane keeps.</summary>
    public const int MaxDepth = 4;

    /// <summary>
    /// Ring depth for an adapter: 1 (today's serial record-submit-wait) after a sticky step-down; the in-flight cap plus one where
    /// VideoDecodePolicy caps it (AMD VCN: 2 in flight on one serialized queue, so 3, the cap itself still enforced at submission); else
    /// <see cref="MaxDepth"/>. Pure but for the step-down latch.
    /// </summary>
    public static int Depth(uint vendorId, uint deviceId, long adapterLuid)
    {
        if (VideoDecodePolicy.IsSteppedDown(adapterLuid))
            return 1;
        var cap = VideoDecodePolicy.EffectiveDecodesInFlight(vendorId, deviceId, adapterLuid);
        return cap > 0 ? Math.Min(cap + 1, MaxDepth) : MaxDepth;
    }
}

/// <summary>Progressive non-blocking multi-layer presentation while scrubbing.</summary>
internal static class ProgressivePresentation
{
    /// <summary>
    /// True when a picture whose layers come from different times is presented now (each layer refines as its frame lands) instead of held
    /// by the frame commit barrier: only while scrubbing, never an exact frame, unless switched off. Pure.
    /// </summary>
    public static bool Presents(in TurboPlan plan, bool exactFrames) =>
        plan.Scrubbing && !exactFrames && (plan.Disabled & TurboDisableBits.ProgressivePresent) == 0;
}
