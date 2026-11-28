using System.Globalization;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Smooth Slow-Mo: in-between frames (GpuLayerDescriptor.FlagInterpolate) -----
// Clips slower than 1x draw the picture between a frame and the next instead of holding the first. The next frame resolves under a salted
// clip key (DecoderPool.ResolveNext: no extra layer, decoder or play rate); until it decodes the held frame is drawn (exports wait).
// FrameGeneration.Choose picks the engine per frame (AppSettings.FrameInterpolationEngine):
//   shader (and Auto)  optical flow (the Motion Blur solve, FlowOf) and PSFlowInterpolate (Motion.hlsl), warping both frames with
//                      occlusion guards;
//   rife               AI frame generation in HandPeg.AiWorker.exe through this compositor's RIFE ring (RifeBridge). Live, the in-between
//                      for the next displayed moment is asked one frame ahead and drawn when it is ready, while RifeGovernor finds it within
//                      the frame budget; anything late draws the shader's for that frame and pauses live RIFE briefly (never a dropped
//                      frame). Paused frames and exports wait for the exact in-between (FrameGeneration.ExactTimeoutMilliseconds).
// Not used for blur-fill twins, the 3D view or the loupe.
internal sealed unsafe partial class SceneRenderer
{
    // Salt for the next frame's clip key so its demand never moves the layer's own (DecoderPool.ResolveNext).
    private const long InterpolateSalt = 0x5A3C_9E17_6B2D_41F3;

    // Phase (fraction of the frame interval) below which the frame itself is drawn.
    private const double OnTheFrame = 1e-3;

    // Salt for the frame after next (live RIFE asks the next pair's in-between one draw ahead), apart from the next frame's demand.
    private const long RifeAfterSalt = 0x2F6D_83B1_C45A_097E;

    // ----- RIFE state (render thread only) -----
    // Rings by layout (layers of different sizes keep theirs, at most MostRifeRings, the least recently used retired first; one unused
    // for RifeRingIdleMs is retired too). A retired ring is let go of only once the background queue is idle, so its Dispose never waits
    // on the render thread.
    private const int MostRifeRings = 2;
    private const long RifeRingIdleMs = 30_000;
    private static int _rifeRenderers;
    private readonly Dictionary<RifeRingLayout, (RifeBridge Ring, long UsedAt)> _rifeRings = [];
    private readonly List<RifeBridge> _rifeRetired = [];
    private readonly List<RifeRingLayout> _rifeStale = [];
    private AiWorkerHost? _rifeHost;
    private string? _rifeName;
    private int _rifeGeneration;
    private bool _rifeUnavailable, _rifeWasLive;
    private RifeGovernor _rifeGovernor;
    private double _rifeIntervalMs = 1000.0 / 60;

    // Per clip: the in-between asked one draw ahead (live: its ring, pair, phase, ticket, when), and the last moment drawn (media time,
    // when), to predict the next.
    private readonly Dictionary<long, (RifeBridge Ring, double Pair, double Phi, ulong Ticket, long AskedAt)> _rifeAhead = [];
    private readonly Dictionary<long, (double Media, long At)> _rifeSeen = [];

    /// <summary>Draws the in-between frame into <paramref name="target"/>; false when nothing was drawn and the caller draws the frame.</summary>
    private bool Interpolate(in GpuLayerDescriptor layer, CachedFrame frame, GpuTexture target, Vector4 uv)
    {
        if (!ReferenceEquals(_canvas, _canvasWhole) && !ReferenceEquals(_canvas, _canvasScaled) || !_shaders.Has("PSFlowInterpolate"))
            return false;

        // Phase within the covering frame's interval (never a nearest-frame stand-in shown while decoding).
        var span = frame.Until - frame.Time;
        if (!double.IsFinite(span) || span <= 1e-5)
            return false;
        var phi = (layer.MediaSeconds - frame.Time) / span;
        var lastMedia = NoteRifeMoment(layer);
        if (!(phi > OnTheFrame && phi < 1))
            return false;

        // Fall back to the single frame when the next is missing, identical (last frame) or not adjacent.
        if (_decoders.ResolveNext(layer.SourceId, frame.Until + 1e-4, layer.SourcePathHash, layer.ClipKey ^ InterpolateSalt) is not { HasPicture: true } next
            || ReferenceEquals(next, frame) || !(next.Time > frame.Time) || Math.Abs(next.Time - frame.Until) > span * 0.5)
        {
            return false;
        }

        // Exports (FlagExport; they also set IsPlaying for play-ahead decoding) wait for RIFE against one deadline for the frame.
        var mode = _exporting ? FrameGenMode.Export : _playing ? FrameGenMode.Live : FrameGenMode.Paused;
        var now = Environment.TickCount64;
        var ceiling = mode == FrameGenMode.Export ? now + FrameGeneration.ExportCeilingMilliseconds : 0;
        var path = FrameGeneration.Choose(AppSettings.Current.FrameInterpolationEngine, mode, RifeReady(frame, mode, ceiling, out var ring),
            _rifeGovernor.LiveAllowed(_rifeIntervalMs, now), vendorUsable: false);
        if (path is FrameGenPath.Rife or FrameGenPath.RifeExact && ring is not null
            && DrawRife(ring, layer, frame, next, target, uv, phi, lastMedia, path == FrameGenPath.RifeExact, ceiling))
            return true;

        if (MotionFieldOf(next, frame, out var gap) is not { } field || !(gap > 1e-5))
            return false;

        var (from, to) = (_gpu.Textures.Rent(target.Width, target.Height), _gpu.Textures.Rent(target.Width, target.Height));
        DrawFrame(frame, from, uv, layer.Flags);
        DrawFrame(next, to, uv, layer.Flags);

        // Rescale the flow (full-frame texels over its solve gap) to this picture's uv and the two frames' actual gap.
        var share = (float)((next.Time - frame.Time) / gap);
        var constants = default(PassConstants);
        constants.Params2 = uv;
        constants.Params3 = new Vector4(share / field.Width / Math.Max(uv.Z - uv.X, 1e-4f), share / field.Height / Math.Max(uv.W - uv.Y, 1e-4f), (float)phi, 0);
        constants.Params4 = new Vector4(1, 1, 0, (float)_time);
        constants.WholeUv();
        Bind(5, field);
        Step("PSFlowInterpolate", from, target, ref constants, 0, aux: to);
        _gpu.Textures.Return(from);
        _gpu.Textures.Return(to);
        return true;
    }

    /// <summary>
    /// True when RIFE can serve this frame: the engine is "rife", AI is on, and this compositor's RIFE ring for the frame's size and
    /// <paramref name="mode"/> (<paramref name="ring"/>: kept by layout, made on first need as a new generation) has its worker ready. A
    /// ring that cannot be made, or a worker without the model, turns RIFE off for this compositor. <paramref name="ceiling"/>: an export
    /// frame's deadline (Environment.TickCount64), else 0.
    /// </summary>
    private bool RifeReady(CachedFrame frame, FrameGenMode mode, long ceiling, out RifeBridge? ring)
    {
        ring = null;
        var live = mode == FrameGenMode.Live;
        if (_rifeWasLive && !live)
            _rifeGovernor.Reset();
        _rifeWasLive = live;
        if (_gpu.D3D12 is not { } device)
            return false;
        var now = Environment.TickCount64;
        ReleaseRifeRings(device, now);
        var settings = AppSettings.Current;
        if (_rifeUnavailable || settings.FrameInterpolationEngine != AppSettings.InterpolationRife || !settings.AiWorkerEnabled)
            return false;

        var layout = RifeRingLayout.For(frame.Width, frame.Height, live ? RifeRingLayout.LivePixels : RifeRingLayout.ExportPixels);
        if (_rifeRings.TryGetValue(layout, out var kept))
        {
            ring = kept.Ring;
        }
        else
        {
            while (_rifeRings.Count >= MostRifeRings)
                RetireRifeRing(_rifeRings.MinBy(entry => entry.Value.UsedAt).Key);
            _rifeName ??= string.Create(CultureInfo.InvariantCulture, $"HandPegRife{Environment.ProcessId}_{Interlocked.Increment(ref _rifeRenderers)}");
            _rifeHost ??= RifeBridge.HostFor(device, _rifeName);
            try
            {
                ring = RifeBridge.TryCreate(device, _rifeName, ++_rifeGeneration, layout, _rifeHost);
            }
            catch (Exception ex) when (ex is GpuException or InvalidOperationException)
            {
                AppLog.WriteOnce("rife-off", "RIFE is off for this compositor", ex);
                GpuNativeBreadcrumbs.Mark("RifeBridge", "RIFE is off: " + ex.Message);
                ring = null;
            }

            if (ring is null)
            {
                _rifeUnavailable = true;
                return false;
            }
        }

        _rifeRings[layout] = (ring, now);
        if (ring.Off)
        {
            _rifeUnavailable = true;
            return false;
        }

        return live ? ring.Ready : ring.WaitReady(FrameGeneration.ExactTimeoutMilliseconds, whileAlive: mode == FrameGenMode.Export, ceiling);
    }

    // Moves a ring to the retired list; the predictions asked on it go with it.
    private void RetireRifeRing(RifeRingLayout layout)
    {
        if (!_rifeRings.Remove(layout, out var entry))
            return;
        _rifeRetired.Add(entry.Ring);
        _rifeStaleClips.Clear();
        foreach (var (clip, ahead) in _rifeAhead)
        {
            if (ReferenceEquals(ahead.Ring, entry.Ring))
                _rifeStaleClips.Add(clip);
        }

        foreach (var clip in _rifeStaleClips)
            _rifeAhead.Remove(clip);
    }

    private readonly List<long> _rifeStaleClips = [];

    // Retires rings unused for RifeRingIdleMs, and lets go of retired rings once the background queue is idle: their Dispose then never
    // waits, and the worker holds its own reference to a ring it still reads.
    private void ReleaseRifeRings(Dx12Device device, long now)
    {
        if (_rifeRings.Count > 0)
        {
            _rifeStale.Clear();
            foreach (var (layout, entry) in _rifeRings)
            {
                if (now - entry.UsedAt > RifeRingIdleMs)
                    _rifeStale.Add(layout);
            }

            foreach (var layout in _rifeStale)
                RetireRifeRing(layout);
        }

        if (_rifeRetired.Count == 0)
            return;
        var background = device.BackgroundCompute.Fence;
        if (background.Completed < background.LastSignaled)
            return;
        foreach (var retired in _rifeRetired)
            retired.Dispose();
        _rifeRetired.Clear();
    }

    /// <summary>
    /// The moment live RIFE asks for one draw ahead of a clip drawn at <paramref name="media"/> (last drawn at <paramref name="lastMedia"/>)
    /// in the pair [<paramref name="pairStart"/>, <paramref name="pairEnd"/>), the next frame's pair ending at <paramref name="nextEnd"/>:
    /// media advances by the time between draws, a moment on a frame (a phase within OnTheFrame of either end) is skipped (that draw shows
    /// the frame itself), and nothing past the next pair is asked. (NextPair, Phi), or null without history, after a seek back, or without
    /// a usable moment. At 0.5x with matching frame rates every other draw is on a frame, so the midpoint asked is the next pair's (Phi 0.5).
    /// </summary>
    internal static (bool NextPair, double Phi)? NextRifeMoment(double media, double? lastMedia, double pairStart, double pairEnd, double nextEnd)
    {
        if (lastMedia is not { } last || !(media > last) || !(pairEnd > pairStart) || !(nextEnd > pairEnd))
            return null;
        var step = media - last;
        var ahead = media + step;
        for (var tries = 0; tries < 4 && ahead < nextEnd; tries++, ahead += step)
        {
            var (start, end) = ahead < pairEnd ? (pairStart, pairEnd) : (pairEnd, nextEnd);
            var phi = (ahead - start) / (end - start);
            if (phi > OnTheFrame && phi < 1 - OnTheFrame)
                return (start == pairEnd, phi);
        }

        return null;
    }

    // Live RIFE's history of a clip's media time, noted on every draw of it (on-frame draws included, so the step is one draw's), while the
    // engine is RIFE and playback is live: the previous draw's media time when recent, else null. Also keeps the frame interval measured.
    private double? NoteRifeMoment(in GpuLayerDescriptor layer)
    {
        if (!_playing || AppSettings.Current.FrameInterpolationEngine != AppSettings.InterpolationRife)
            return null;
        var (key, media, now) = (layer.ClipKey, layer.MediaSeconds, Environment.TickCount64);
        double? last = null;
        if (_rifeSeen.TryGetValue(key, out var seen) && now - seen.At is > 0 and < 250)
        {
            _rifeIntervalMs += (now - seen.At - _rifeIntervalMs) * 0.1;
            last = seen.Media;
        }

        _rifeSeen[key] = (media, now);
        return last;
    }

    // The frame after next, for the next pair's in-between (a salted demand of its own); null until it decoded or when not adjacent.
    private CachedFrame? AfterNext(in GpuLayerDescriptor layer, CachedFrame next)
    {
        var span = next.Until - next.Time;
        return span > 1e-5 && _decoders.ResolveNext(layer.SourceId, next.Until + 1e-4, layer.SourcePathHash, layer.ClipKey ^ InterpolateSalt ^ RifeAfterSalt) is { HasPicture: true } after
               && !ReferenceEquals(after, next) && after.Time > next.Time && Math.Abs(after.Time - next.Until) <= span * 0.5
            ? after
            : null;
    }

    /// <summary>
    /// Draws RIFE's in-between into <paramref name="target"/>. Exact (paused, exports): asked now and waited for. Live: the one asked a
    /// frame ago for this moment when it is done (its latency and lateness feed the governor), and the next moment is asked for.
    /// False when nothing was drawn (the caller draws the shader's in-between). <paramref name="ceiling"/>: an export frame's deadline, else 0.
    /// </summary>
    private bool DrawRife(RifeBridge rife, in GpuLayerDescriptor layer, CachedFrame frame, CachedFrame next, GpuTexture target, Vector4 uv, double phi, double? lastMedia,
        bool exact, long ceiling)
    {
        var now = Environment.TickCount64;
        ulong ticket = 0;
        if (exact)
        {
            // Exports wait while the worker's heartbeat advances, to the frame's one ceiling (slot, job and fence); paused frames one window.
            var export = ceiling > 0;
            ticket = rife.RequestExact(frame, next, (float)phi, FrameGeneration.ExactTimeoutMilliseconds, whileAlive: export, ceiling);
            if (!(export
                    ? rife.WaitFinishedWhileAlive(ticket, FrameGeneration.ExactTimeoutMilliseconds, ceiling)
                    : rife.WaitFinished(ticket, FrameGeneration.ExactTimeoutMilliseconds)))
                return false;
        }
        else
        {
            // Media time between this clip's draws (on-frame ones and across frame pairs too) predicts the next draw's moment.
            var (key, media) = (layer.ClipKey, layer.MediaSeconds);
            var span = frame.Until - frame.Time;
            var tolerance = lastMedia is { } was && media > was ? Math.Max((media - was) / span * 0.25, 1e-3) : 1e-3;
            if (_rifeAhead.Remove(key, out var ahead) && ReferenceEquals(ahead.Ring, rife) && ahead.Pair == frame.Time && Math.Abs(ahead.Phi - phi) <= tolerance)
            {
                var ready = rife.Done(ahead.Ticket);
                _rifeGovernor.Observe(now - ahead.AskedAt, onTime: ready, now);
                ticket = ready ? ahead.Ticket : 0;
            }

            if (NextRifeMoment(media, lastMedia, frame.Time, frame.Until, next.Until) is { } moment)
            {
                var (from, to) = moment.NextPair ? (next, AfterNext(layer, next)) : (frame, next);
                if (to is not null && rife.Request(from, to, (float)moment.Phi) is var asked and not 0)
                    _rifeAhead[key] = (rife, from.Time, moment.Phi, asked, now);
            }

            if (ticket == 0)
                return false;
        }

        var picture = _gpu.Textures.Rent(rife.Layout.Width, rife.Layout.Height, Dxgi12Format.R16G16B16A16Float, GpuTextureUse.UnorderedAccess);
        try
        {
            if (picture.Dx12 is not { } texture || !rife.Unpack(ticket, texture))
                return false;

            // The ring holds the whole frame: copy the layer's part of it.
            var copy = default(PassConstants);
            copy.WholeUv();
            (copy.U0, copy.V0, copy.U1, copy.V1) = (uv.X, uv.Y, uv.Z, uv.W);
            Step("PSCopy", picture, target, ref copy, 0);
            return true;
        }
        finally
        {
            _gpu.Textures.Return(picture);
        }
    }

    /// <summary>Lets go of the RIFE rings and ends this compositor's AI worker (renderer disposal).</summary>
    private void DisposeRife()
    {
        foreach (var (ring, _) in _rifeRings.Values)
            ring.Dispose();
        _rifeRings.Clear();
        foreach (var retired in _rifeRetired)
            retired.Dispose();
        _rifeRetired.Clear();
        _rifeHost?.Dispose();
        _rifeHost = null;
        _rifeAhead.Clear();
        _rifeSeen.Clear();
    }
}
