using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 C: hardware optical flow (D3D12 Video EstimateMotion) for Smooth Slow-Mo and Motion Blur -----
// MotionFieldOf (SceneRenderer.cs) asks HardwareFlowOf first and falls back to the shader solve (FlowOf) when it declines: no
// NextGenCapability.EstimateMotion (ID3D12VideoDevice1 motion estimator, NV12 input in its size range) or HANDPEG_NEXTGEN_OFF=motion, a
// failure, or a frame pair the estimator cannot take (not NV12 at the picture's own size, a copy still landing, sizes that differ), and
// (Pass 6.0.1) live playback on AMD VCN, whose single queue would serialise the estimate behind VideoDecode (HardwareMotionNow).
// HardwareMotion records EstimateMotion and ResolveMotionVectorHeap on its VIDEO_ENCODE queue after every graphics list submitted so far;
// the graphics queue waits for the estimate on the GPU (Dx12Queue.GpuWait), then CSMotionField turns the R16G16_SINT vectors into FlowOf's
// field (RGBA16F, block texels, this(x) = before(x - f)), cached with the shader solve's fields (one estimate per frame).
internal sealed unsafe partial class SceneRenderer
{
    private HardwareMotion? _motion;
    private (int Width, int Height) _motionRefused;
    private long _motionUsedFrame = -1;
    private bool _motionBroken, _motionYieldNoted;

    /// <summary>
    /// The flow from <paramref name="before"/> (null: the frame preceding <paramref name="frame"/> in FlowOf's sense) to
    /// <paramref name="frame"/>: EstimateMotion over 8 x 8 blocks (MotionEstimation), resolved by ResolveMotionVectorHeap and converted
    /// into FlowOf's field convention (texture format, units, sign and <paramref name="gap"/>), so both consumers take either field. Null:
    /// declined.
    /// </summary>
    private GpuTexture? HardwareFlowOf(CachedFrame frame, CachedFrame? before, out double gap)
    {
        gap = 0;

        // Pass 6.0.1: playing live on AMD, EstimateMotion would queue behind VideoDecode on VCN's single queue (a late frame at 60 fps): the
        // shader solve draws instead; paused and export frames keep the estimator (HardwareMotionLive, user decision: AMD VCN only).
        if (!HardwareMotionNow)
        {
            if (!_motionYieldNoted)
            {
                _motionYieldNoted = true;
                AppLog.Write("Hardware motion estimation yields to the shader flow solve while playing on AMD VCN (paused and export frames keep it).");
            }

            return null;
        }

        if (_motionBroken || !NextGenGates.Allows(NextGenFeature.EstimateMotion) || _gpu.D3D12 is not { } d3d12 || !_shaders.Has("CSMotionField")
            || frame.Planar is not { } now || !Nv12At(frame, now))
            return null;

        // One estimate per frame: a field already made for it (either path) is reused.
        foreach (var known in _flows)
        {
            if (known.Source == frame.Source && known.Ready && Math.Abs(known.Time - frame.Time) < 1e-6)
            {
                known.LastFrame = _frame;
                gap = known.Gap;
                return known.Field;
            }
        }

        if ((before ?? _decoders.FrameBefore(frame)) is not { HasPicture: true } was || !(was.Time < frame.Time) || was.Planar is not { } then
            || !Nv12At(was, then) || (then.Width, then.Height) != (now.Width, now.Height) || !frame.Landed() || !was.Landed())
            return null;
        if (_motion is null || (_motion.Width, _motion.Height) != (now.Width, now.Height))
        {
            if (_motionRefused == (now.Width, now.Height))
                return null;
            if (_motion is not null)
            {
                GpuFrame.Retire(_gpu, _motion);
                _motion = null;
            }

            _motion = HardwareMotion.TryCreate(d3d12, now.Width, now.Height);
            if (_motion is null)
            {
                _motionRefused = (now.Width, now.Height);
                return null;
            }
        }

        try
        {
            // A prior layer in the same open Graphics command list may still have an unsubmitted CSMotionField read of _motion.Field:
            // submit it first so Estimate's GpuWait(Graphics) orders the overwrite strictly after that read.
            if (_motionUsedFrame == _frame && GpuFrame.Pending(_gpu))
                GpuFrame.Submit(_gpu);

            var estimated = _motion.Estimate(now, then);
            if (estimated == 0 || _motion.Field is not { Srv: not uint.MaxValue } vectors)
                return null;

            // The graphics queue reads the field (and draws the two pictures again) only after the estimate.
            d3d12.Graphics.GpuWait(_motion.Fence, estimated);
            var (width, height) = (vectors.Width, vectors.Height);
            var entry = TakeFlow(width, height);
            if (entry.Field!.UavIndex == uint.MaxValue)
            {
                entry.Field.Retire();
                entry.Field = _gpu.CreateTexture(width, height, DxgiFormat.R16G16B16A16Float, GpuTextureUse.RenderTarget | GpuTextureUse.UnorderedAccess);
                entry.Previous = null;
            }

            var list = GpuFrame.List(_gpu);
            vectors.Use(list, Dx12Usage.ShaderResource);
            Writable(list, entry.Field);
            var draw = Dx12DrawIndices.Of(vectors.Srv, entry.Field.UavIndex, width, height);
            draw.Values = new System.Numerics.Vector4(-1f / (MotionEstimation.SubPixels * MotionEstimation.BlockSize), 0, 0, 0);
            _timer.Begin((int)Models.Effects.GpuShaderSlot.MotionBlur);
            Dx12Passes.Dispatch(d3d12, list, "CSMotionField", draw, 0, (uint)((width + 7) / 8), (uint)((height + 7) / 8));
            _timer.End();
            vectors.Use(list, Dx12Usage.Common); // the estimator's next list takes it from COMMON
            _motionUsedFrame = _frame;
            (entry.Source, entry.Time, entry.Gap, entry.Ready, entry.LastFrame) = (frame.Source, frame.Time, frame.Time - was.Time, true, _frame);
            gap = entry.Gap;
            return entry.Field;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            // This device's estimator failed: the shader flow solve draws from here on.
            GpuNativeBreadcrumbs.Mark(NativeCallNames.EstimateMotion, "failed: the shader flow solve (FlowOf) takes over");
            AppLog.Write("Hardware motion estimation failed (the shader flow solve takes over)", ex);
            _motionBroken = true;
            return null;
        }
    }

    // An NV12 picture at the frame's own size (a padded decode surface would shift the field against the frame).
    private static bool Nv12At(CachedFrame frame, Dx12Texture picture) =>
        picture.Format == DxgiFormat.Nv12 && !frame.TenBit && (picture.Width, picture.Height) == (frame.Width, frame.Height);

    /// <summary>Releases the estimator, its motion vector heaps and resolve targets (fence-deferred): Dispose.</summary>
    private void DisposeMotion()
    {
        if (_motion is null)
            return;
        GpuFrame.Retire(_gpu, _motion);
        _motion = null;
    }
}
