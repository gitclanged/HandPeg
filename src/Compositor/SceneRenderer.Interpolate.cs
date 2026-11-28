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

    // ----- RIFE state (render thread only) -----
    private static int _rifeRenderers;
    private RifeBridge? _rife;
    private AiWorkerHost? _rifeHost;
    private string? _rifeName;
    private int _rifeGeneration;
    private bool _rifeUnavailable, _rifeWasLive;
    private RifeGovernor _rifeGovernor;
    private double _rifeIntervalMs = 1000.0 / 60;

    // Per clip: the in-between asked one frame ahead (live), and the last moment drawn (its pair, phase and when), to predict the next.
    private readonly Dictionary<long, (double Pair, double Phi, ulong Ticket, long AskedAt)> _rifeAhead = [];
    private readonly Dictionary<long, (double Pair, double Phi, long At)> _rifeSeen = [];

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
        if (!(phi > OnTheFrame && phi < 1))
            return false;

        // Fall back to the single frame when the next is missing, identical (last frame) or not adjacent.
        if (_decoders.ResolveNext(layer.SourceId, frame.Until + 1e-4, layer.SourcePathHash, layer.ClipKey ^ InterpolateSalt) is not { HasPicture: true } next
            || ReferenceEquals(next, frame) || !(next.Time > frame.Time) || Math.Abs(next.Time - frame.Until) > span * 0.5)
        {
            return false;
        }

        var mode = _playing ? FrameGenMode.Live : FrameGenMode.Paused;
        var now = Environment.TickCount64;
        var path = FrameGeneration.Choose(AppSettings.Current.FrameInterpolationEngine, mode, RifeReady(frame, mode), _rifeGovernor.LiveAllowed(_rifeIntervalMs, now),
            vendorUsable: false);
        if (path is FrameGenPath.Rife or FrameGenPath.RifeExact && DrawRife(layer, frame, next, target, uv, phi, path == FrameGenPath.RifeExact))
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
    /// True when RIFE can serve this frame: the engine is "rife", AI is on, and this compositor's RIFE ring (made on first need at the
    /// size for <paramref name="mode"/>, remade as a new generation when that changes) has its worker ready. A ring that cannot be made,
    /// or a worker without the model, turns RIFE off for this compositor.
    /// </summary>
    private bool RifeReady(CachedFrame frame, FrameGenMode mode)
    {
        var live = mode == FrameGenMode.Live;
        if (_rifeWasLive && !live)
            _rifeGovernor.Reset();
        _rifeWasLive = live;
        var settings = AppSettings.Current;
        if (_rifeUnavailable || settings.FrameInterpolationEngine != AppSettings.InterpolationRife || !settings.AiWorkerEnabled || _gpu.D3D12 is not { } device)
            return false;

        var layout = RifeRingLayout.For(frame.Width, frame.Height, live ? RifeRingLayout.LivePixels : RifeRingLayout.ExportPixels);
        if (_rife is { } kept && kept.Layout != layout)
        {
            kept.Dispose();
            _rife = null;
        }

        if (_rife is null)
        {
            _rifeName ??= string.Create(CultureInfo.InvariantCulture, $"HandPegRife{Environment.ProcessId}_{Interlocked.Increment(ref _rifeRenderers)}");
            _rifeHost ??= RifeBridge.HostFor(device, _rifeName);
            try
            {
                _rife = RifeBridge.TryCreate(device, _rifeName, ++_rifeGeneration, layout, _rifeHost);
            }
            catch (Exception ex) when (ex is GpuException or InvalidOperationException)
            {
                GpuNativeBreadcrumbs.Mark("RifeBridge", "RIFE is off: " + ex.Message);
                _rife = null;
            }

            _rifeAhead.Clear();
            if (_rife is null)
            {
                _rifeUnavailable = true;
                return false;
            }
        }

        if (_rife.Off)
        {
            _rifeUnavailable = true;
            return false;
        }

        return live ? _rife.Ready : _rife.WaitReady(FrameGeneration.ExactTimeoutMilliseconds);
    }

    /// <summary>
    /// Draws RIFE's in-between into <paramref name="target"/>. Exact (paused, exports): asked now and waited for. Live: the one asked a
    /// frame ago for this moment when it is done (its latency and lateness feed the governor), and the next moment is asked for.
    /// False when nothing was drawn (the caller draws the shader's in-between).
    /// </summary>
    private bool DrawRife(in GpuLayerDescriptor layer, CachedFrame frame, CachedFrame next, GpuTexture target, Vector4 uv, double phi, bool exact)
    {
        var rife = _rife!;
        var now = Environment.TickCount64;
        ulong ticket = 0;
        if (exact)
        {
            ticket = rife.RequestExact(frame, next, (float)phi, FrameGeneration.ExactTimeoutMilliseconds);
            if (!rife.WaitFinished(ticket, FrameGeneration.ExactTimeoutMilliseconds))
                return false;
        }
        else
        {
            var key = layer.ClipKey;
            var step = 0.0;
            if (_rifeSeen.TryGetValue(key, out var seen))
            {
                if (now - seen.At is > 0 and < 250)
                    _rifeIntervalMs += (now - seen.At - _rifeIntervalMs) * 0.1;
                if (seen.Pair == frame.Time && phi > seen.Phi)
                    step = phi - seen.Phi;
            }

            _rifeSeen[key] = (frame.Time, phi, now);
            if (_rifeAhead.Remove(key, out var ahead) && ahead.Pair == frame.Time && Math.Abs(ahead.Phi - phi) <= Math.Max(step * 0.5, 1e-3))
            {
                var ready = rife.Done(ahead.Ticket);
                _rifeGovernor.Observe(now - ahead.AskedAt, onTime: ready, now);
                ticket = ready ? ahead.Ticket : 0;
            }

            if (step > 0 && phi + step < 1 && rife.Request(frame, next, (float)(phi + step)) is var asked and not 0)
                _rifeAhead[key] = (frame.Time, phi + step, asked, now);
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

    /// <summary>Lets go of the RIFE ring and ends this compositor's AI worker (renderer disposal).</summary>
    private void DisposeRife()
    {
        _rife?.Dispose();
        _rife = null;
        _rifeHost?.Dispose();
        _rifeHost = null;
        _rifeAhead.Clear();
        _rifeSeen.Clear();
    }
}
