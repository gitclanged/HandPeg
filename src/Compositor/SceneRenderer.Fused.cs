using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Models.Effects;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 B2: the 6.0A fused kernels in the live frame graph (seams called by SceneRenderer.cs) -----
// Each seam is asked only for kernels in Fused (FusedKernels). Declining (false / null) leaves the work texture untouched and the ported
// passes draw, so every kernel keeps the old path as its fallback; gpu-scene-differential draws both (HANDPEG_FUSED_KERNELS) for parity.
// A seam takes only what its kernel reproduces formula for formula (Look.hlsl, Spatial.hlsl, TileCull.hlsl: the ported passes' maths):
// a look run of Grade / LUT / Curve / Key / Vignette (LookFusion.Plan), Box Blur with equal radii within the line kernels' reach, Sharpen
// with a box of at most 4 texels, Corner Feather, and a normal-blend composite of an unscaled, axis-aligned layer on whole pixels. Halation
// Glow over the SPD pyramid is a different filter from the ported Kawase glow, so it runs only when HANDPEG_FUSED_KERNELS names it
// (FusedKernels.Resolve) or ComputeFxDefaults.SpdGlowOn holds (its parity proven). Pass 6.0.1: a run of point colour packets goes as one
// CSColorChain dispatch (TryFusedColor, ComputeFx.cs), and every compute dispatch counts in the play's Async Compute line (NotePlay).
internal sealed unsafe partial class SceneRenderer
{
    private Dx12Pyramid? _glowPyramid;
    private Dx12SparseOver? _sparseOver;

    /// <summary>
    /// Zones 1-3: the run of look packets at <paramref name="start"/> of <paramref name="effects"/> (LookFusion.Plan) as one CSLook dispatch
    /// (Dx12Passes.Look) into a new work texture returned in <paramref name="work"/> (the old one returned to the pool). True with
    /// <paramref name="consumed"/> packets replaced; false: declined, <paramref name="work"/> untouched.
    /// </summary>
    private bool TryFusedLook(in GpuLayerDescriptor layer, ReadOnlySpan<GpuEffectPacket> effects, int start, ref GpuTexture work, out int consumed)
    {
        consumed = 0;
        var count = LookFusion.Plan(effects, start, out var stages);
        if (count == 0 || _gpu.D3D12 is not { } d3d12 || !_shaders.Has("CSLook"))
            return false;

        // Each stage's packet into the kernel's constants as its ported pass reads it; a LUT or curve whose table is missing is skipped,
        // as the ported pass skips it.
        var look = LookConstants.Neutral;
        var (lut, curve) = (Dx12Bindless.NullTexture3D, Dx12Bindless.NullTexture2D);
        GpuTexture? curveTable = null;
        for (var k = start; k < start + count; k++)
        {
            var p = effects[k];
            switch (LookFusion.StageOf(p))
            {
                case LookStage.Grade:
                    (look.Contrast.X, look.Lift.X, look.Gain.W) = (p.P0, p.P1, p.P2);
                    (look.Gamma.X, look.Gamma.Y, look.Gamma.Z) = (p.P3, p.P4, p.P5);
                    break;
                case LookStage.Lut:
                    if (_resources.Lut(layer.LutResourceId) is { } table)
                        (lut, look.LutDomain) = (table.Srv, new System.Numerics.Vector4(table.Size, 1f / Math.Max(table.Size, 1), 0, 0));
                    else
                        stages &= ~LookStage.Lut;
                    break;
                case LookStage.Curve:
                    curveTable = _resources.Texture(layer.CurveResourceId);
                    if (curveTable is not null)
                        curve = curveTable.SrvIndex;
                    else
                        stages &= ~LookStage.Curve;
                    break;
                case LookStage.Key:
                    look.KeyColor = new System.Numerics.Vector4(p.P0, p.P1, p.P2, p.P3);
                    look.KeyShape.X = p.P4;
                    break;
                case LookStage.Vignette:
                    look.Vignette = new System.Numerics.Vector4(p.P0, p.P1, p.P2, 0);
                    break;
            }
        }

        consumed = count;
        if (stages == LookStage.None)
            return true; // every packet of the run is one the ported passes skip too

        var list = GpuFrame.List(_gpu);
        var output = RentWritable(work.Width, work.Height);
        GpuFrame.Read(_gpu, work);
        GpuFrame.Read(_gpu, curveTable);
        Writable(list, output);
        _timer.Begin((int)effects[start].Slot);
        var drawn = Dx12Passes.Look(d3d12, list, look, stages | LookStage.Premultiplied, work.SrvIndex, Dx12Bindless.NullTexture2D, output.UavIndex,
            work.Width, work.Height, lut, curve);
        _timer.End();
        if (!drawn)
        {
            ReturnIntermediate(output);
            consumed = 0;
            return false;
        }

        _computeStats.Record(overlapped: false, ComputeDecline(d3d12));
        ReturnIntermediate(work);
        work = output;
        return true;
    }

    // ----- Pass 6.0.1: the fused colour chain (ComputeFx.cs) and Async Compute telemetry -----

    private readonly AsyncComputeStats _computeStats = new();
    private AsyncComputeDecline? _computeDecline;
    private int _playFrames;

    /// <summary>This renderer's compute-FX dispatches of the current play and how many overlapped onto the async compute queue.</summary>
    internal AsyncComputeStats ComputeStats => _computeStats;

    /// <summary>
    /// Why this renderer's compute-FX dispatches stay on the graphics queue (AsyncComputePolicy.DeclineOf), decided once: the device and
    /// HANDPEG_ASYNC_COMPUTE do not change. Policy where the device is not a big discrete card; NoQueue where its compute queue cannot be
    /// made (Dx12Device.Compute, asked only once the policy allows); else Dependent for a dispatch that stays on the graphics list: its output
    /// is read by the next pass at once, with no independent work to overlap (one that has some goes on the compute queue: SubmitOverlapped).
    /// </summary>
    private AsyncComputeDecline ComputeDecline(Dx12Device d3d12)
    {
        if (_computeDecline is { } known)
            return known;
        var allowed = AsyncComputePolicy.Allowed(d3d12.IsWarp, d3d12.Capabilities.UnifiedMemory, d3d12.DedicatedVideoMemory,
            Environment.GetEnvironmentVariable(AsyncComputePolicy.Variable));
        var queueMade = false;
        if (allowed)
        {
            try
            {
                queueMade = d3d12.Compute is not null;
            }
            catch (GpuException ex)
            {
                AppLog.WriteOnce("async-compute-queue", "Async Compute: the compute queue could not be made (compute FX stay on the graphics queue)", ex);
            }
        }

        var decline = AsyncComputePolicy.DeclineOf(allowed, queueMade);
        _computeDecline = decline;
        return decline;
    }

    /// <summary>
    /// Zones 1-3: the run of point colour packets at <paramref name="start"/> (ColorChain.Plan: Color Studio, Hue / Saturation, Color
    /// Temperature, Color Balance in the user's order) as one CSColorChain dispatch into a new work texture returned in
    /// <paramref name="work"/>. True with <paramref name="consumed"/> packets replaced; false: declined (no run, or the shader library has
    /// no CSColorChain yet), <paramref name="work"/> untouched and the ported passes draw.
    /// </summary>
    private bool TryFusedColor(in GpuLayerDescriptor layer, ReadOnlySpan<GpuEffectPacket> effects, int start, ref GpuTexture work, out int consumed)
    {
        consumed = 0;
        var count = ColorChain.Plan(effects, start, out _);
        if (count == 0 || _gpu.D3D12 is not { } d3d12 || !_shaders.Has(ColorChain.Entry))
            return false;

        // Each op as its ported pass reads it; what the ported passes skip (a lone Color Studio packet, a neutral grade without tables) is
        // skipped here too. Color Studio's tables are the layer's (one LUT and one curve per layer, as RunColorStudio binds them).
        var chain = new ColorChainConstants { Flags = ColorChain.FlagPremultiplied };
        var (lut, curve) = (Dx12Bindless.NullTexture3D, Dx12Bindless.NullTexture2D);
        GpuTexture? curveTable = null;
        var ops = 0;
        for (var k = start; k < start + count; k++)
        {
            var p = effects[k];
            var op = ColorChain.OpOf(p.Slot);
            var q = op is ColorOp.Studio or ColorOp.Balance && k + 1 < start + count && effects[k + 1].Slot == p.Slot ? effects[++k] : default;
            var entry = ColorChain.Of(op, p, q);
            if (op == ColorOp.Studio)
            {
                if (q.Slot != GpuShaderSlot.ColorStudio)
                    continue;
                var (holdsLut, holdsCurves, mix) = HandPegApp.Services.Gpu.GpuColorTables.StudioTablesOf(q.P7);
                var table = holdsLut && mix > 0 ? _resources.Lut(layer.LutResourceId) : null;
                var curves = holdsCurves ? _resources.Texture(layer.CurveResourceId) : null;
                if (table is null && curves is null && StudioNeutral(p, q))
                    continue;
                entry.Mix = mix;
                if (table is { } found)
                    (lut, chain.Tables.X, entry.Lut) = (found.Srv, found.Size, 1u);
                if (curves is not null)
                    (curveTable, curve, entry.Curve) = (curves, curves.SrvIndex, 1u);
            }

            chain.Ops[ops++] = entry;
        }

        consumed = count;
        if (ops == 0)
            return true; // every packet of the run is one the ported passes skip too
        chain.Count = (uint)ops;

        var output = RentWritable(work.Width, work.Height);
        var draw = Dx12DrawIndices.Of(work.SrvIndex, output.UavIndex, work.Width, work.Height);
        (draw.Aux, draw.MoreX, draw.Flags) = (curve, lut, chain.Flags);
        var (groupsX, groupsY) = ((uint)((work.Width + 7) / 8), (uint)((work.Height + 7) / 8));

        // Review F12: a run that ends the layer's effects, without tables, whose output the layer reads only after independent graphics work
        // (_layerOverlaps: its blur fill) goes on the async compute queue (SceneRenderer.AsyncCompute.cs); DrawLayer joins it after that work.
        if (_layerOverlaps && curveTable is null && lut == Dx12Bindless.NullTexture3D && EndsEffects(effects, start + count)
            && SubmitOverlapped(d3d12, chain, draw, groupsX, groupsY, work, output))
        {
            _computeStats.Record(overlapped: true);
            work = output;
            return true;
        }

        var list = GpuFrame.List(_gpu);
        GpuFrame.Read(_gpu, work);
        GpuFrame.Read(_gpu, curveTable);
        Writable(list, output);
        _timer.Begin((int)effects[start].Slot);
        Dx12Passes.Dispatch(d3d12, list, ColorChain.Entry, draw, d3d12.Upload.Constants(chain).Gpu, groupsX, groupsY);
        _timer.End();
        _computeStats.Record(overlapped: false, ComputeDecline(d3d12));
        ReturnIntermediate(work);
        work = output;
        return true;
    }

    /// <summary>
    /// True when no packet of <paramref name="effects"/> from <paramref name="from"/> on draws a pass of its own: each is a composite-stage
    /// packet (RunEffect's default, read in Zone 4), so nothing on the graphics list reads the layer's picture before its composite.
    /// </summary>
    private static bool EndsEffects(ReadOnlySpan<GpuEffectPacket> effects, int from)
    {
        for (var k = Math.Max(from, 0); k < effects.Length; k++)
        {
            if (effects[k].Slot is not (GpuShaderSlot.TransformComposite or GpuShaderSlot.DropShadow or GpuShaderSlot.BlendMode or GpuShaderSlot.TransitionDissolve
                or GpuShaderSlot.TransitionWipe or GpuShaderSlot.TransitionSlide or GpuShaderSlot.TransitionZoom))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Counts the frames of a play and, when it ends, logs its Async Compute line (AsyncComputeStats.Line); a new play starts the counts
    /// afresh. Render, after <see cref="_playing"/> is set.
    /// </summary>
    private void NotePlay(bool wasPlaying)
    {
        if (_playing)
        {
            if (!wasPlaying)
            {
                _computeStats.Reset();
                _playFrames = 0;
            }

            _playFrames++;
            return;
        }

        if (!wasPlaying)
            return;
        if (_computeStats.Line(_playFrames) is { } line)
            AppLog.Write(line);
        _computeStats.Reset();
        _playFrames = 0;
    }

    /// <summary>
    /// Zones 1-3: Box Blur, Sharpen and Corner Feather (FusedKernel.Spatial: Dx12Passes.Blur / Sharpen / CornerFeather) and Halation Glow
    /// (FusedKernel.SpdGlow: Dx12Passes.Glow over a Dx12Pyramid) with RunEffect's parameter semantics; null: declined.
    /// </summary>
    private GpuTexture? FusedEffect(in GpuLayerDescriptor layer, GpuEffectPacket packet, GpuEffectPacket second, GpuTexture work)
    {
        if (_gpu.D3D12 is not { } d3d12)
            return null;
        var spatial = (Fused & FusedKernel.Spatial) != 0;
        switch (packet.Slot)
        {
            case GpuShaderSlot.BoxBlur when spatial:
            {
                var (radius, passes) = Dx12Passes.BoxBlurOf(packet, _pxScale1080, work.Width, work.Height);
                if (passes <= 0)
                    return null;
                for (var pass = 0; pass < passes; pass++)
                    work = Spatial(d3d12, work, SpatialKernel.Blur, (int)GpuShaderSlot.BoxBlur, radius);
                return packet.P3 >= 0.5f ? Dim(work, -Math.Clamp(packet.P3, 0, 50) / 100 * EqBrightness, (int)GpuShaderSlot.BoxBlur) : work;
            }

            case GpuShaderSlot.Sharpen when spatial:
            {
                var (strength, threshold, radius) = Dx12Passes.SharpenOf(packet, _pxScale1080, work.Width, work.Height);
                if (radius <= 0)
                    return null;
                return Spatial(d3d12, work, SpatialKernel.Sharpen, (int)GpuShaderSlot.Sharpen, strength, threshold, radius);
            }

            case GpuShaderSlot.CornerFeather when spatial:
            {
                var (corner, feather) = Dx12Passes.CornerFeatherOf(packet, work.Width, work.Height, _pixelScale);
                if (corner <= 0 && feather <= 0)
                    return work; // PSCornerFeather changes nothing either

                // In place where the work texture is a UAV and the device loads RGBA16F through UAVs (only the edge tiles run).
                if (work.UavIndex != uint.MaxValue && Dx12Passes.TypedUavLoads(d3d12))
                {
                    var list = GpuFrame.List(_gpu);
                    Writable(list, work);
                    _timer.Begin((int)GpuShaderSlot.CornerFeather);
                    var done = Dx12Passes.CornerFeather(d3d12, list, work.SrvIndex, work.UavIndex, work.Width, work.Height, corner, feather, inPlace: true);
                    _timer.End();
                    if (done)
                    {
                        _computeStats.Record(overlapped: false, ComputeDecline(d3d12));
                        return work;
                    }
                }

                return Spatial(d3d12, work, SpatialKernel.CornerFeather, (int)GpuShaderSlot.CornerFeather, corner, feather);
            }

            case GpuShaderSlot.HalationGlow when (Fused & FusedKernel.SpdGlow) != 0:
                return SpdGlow(d3d12, packet, second, work);

            default:
                return null;
        }
    }

    /// <summary>
    /// Zone 4: a normal-blend composite of <paramref name="work"/> at <paramref name="box"/> (axis-aligned: no rotation or tilt, no wipe)
    /// over its covered tiles only (TileCull / Dx12SparseOver.Composite) with <paramref name="constants"/>' opacity and dissolve; false:
    /// declined, and PSComposite draws.
    /// </summary>
    private bool TrySparseOver(in GpuLayerDescriptor layer, GpuTexture work, (float X, float Y, float W, float H) box, float rotation, ref PassConstants constants)
    {
        // PSComposite over a box of the texture's own size on whole pixels samples each texel at its centre: a per-pixel over, which the
        // tile kernel draws exactly. Anything else (scaled, turned, tilted, wiped, a canvas without a UAV) is PSComposite's.
        if (_canvas is not { } canvas || canvas.UavIndex == uint.MaxValue || _gpu.D3D12 is not { } d3d12
            || rotation != 0 || layer.TiltX != 0 || layer.TiltY != 0 || constants.Params2.X >= 0.5f
            || MathF.Abs(box.W - work.Width) > 1e-3f || MathF.Abs(box.H - work.Height) > 1e-3f
            || MathF.Abs(box.X - MathF.Round(box.X)) > 1e-3f || MathF.Abs(box.Y - MathF.Round(box.Y)) > 1e-3f)
        {
            return false;
        }

        // Pass 6.0B3: letterboxed (the live player), PSComposite is scissored to the picture (Submit's clipToFrame). The tile kernel clips at
        // the canvas size it is given, so the scissor's right and bottom bound it there; a box reaching left of or above the picture (which
        // the kernel cannot clip) stays PSComposite's.
        var (clipRight, clipBottom) = (_outWidth, _outHeight);
        if (_letterbox)
        {
            var (left, top, right, bottom) = FrameScissor(_frameRect, _outWidth, _outHeight);
            if (MathF.Round(box.X) < left || MathF.Round(box.Y) < top || right <= left || bottom <= top)
                return false;
            (clipRight, clipBottom) = (right, bottom);
        }

        var opacity = constants.Params4.X * constants.Params4.Y;
        if (opacity is < 0 or > 1)
            return false;
        _sparseOver ??= new Dx12SparseOver(d3d12);
        if (!_sparseOver.Available)
            return false;
        var list = GpuFrame.List(_gpu);
        GpuFrame.Read(_gpu, work);
        Writable(list, canvas);

        // Threshold 0: only tiles wholly transparent are skipped (an over of alpha 0 changes nothing), so no pixel differs from the quad's.
        return _sparseOver.Composite(list, work.SrvIndex, work.Width, work.Height, canvas.UavIndex, clipRight, clipBottom, (int)MathF.Round(box.X), (int)MathF.Round(box.Y),
            opacity, threshold: 0);
    }

    /// <summary>
    /// The picture's scissor in output pixels, as Submit's clipToFrame makes it: the frame rectangle widened to whole pixels and kept on the
    /// <paramref name="width"/> x <paramref name="height"/> output. Pure; goldens.
    /// </summary>
    internal static (int Left, int Top, int Right, int Bottom) FrameScissor((float X, float Y, float W, float H) frame, int width, int height)
    {
        var (left, top) = ((int)MathF.Floor(Math.Max(frame.X, 0)), (int)MathF.Floor(Math.Max(frame.Y, 0)));
        var (right, bottom) = ((int)MathF.Ceiling(Math.Min(frame.X + frame.W, width)), (int)MathF.Ceiling(Math.Min(frame.Y + frame.H, height)));
        return (left, top, Math.Max(right, left), Math.Max(bottom, top));
    }

    /// <summary>Releases the fused kernels' idle textures and buffers (pyramids, tile lists): ReleaseIdleTextures.</summary>
    private void ReleaseFused()
    {
        // Frames in flight may still read them: freed once the queue passes them.
        GpuFrame.Retire(_gpu, _glowPyramid);
        GpuFrame.Retire(_gpu, _sparseOver);
        (_glowPyramid, _sparseOver) = (null, null);
    }

    /// <summary>Releases everything the fused kernels hold (fence-deferred) and the async compute lane: Dispose.</summary>
    private void DisposeFused()
    {
        ReleaseFused();
        DisposeAsyncCompute();
    }

    // ----- Helpers -----

    // A working texture compute kernels write (RGBA16F, render target and UAV: placed in Dx12TransientHeap unless async compute may overlap).
    private GpuTexture RentWritable(int width, int height)
    {
        if (_gpu.D3D12 is { } d3d12 && _computeJoin == 0 && !(_layerOverlaps && ComputeDecline(d3d12) == AsyncComputeDecline.Dependent))
            return RentIntermediate(width, height, Dxgi12Format.R16G16B16A16Float, allowTransient: true);
        return _gpu.Textures.Rent(width, height, Dxgi12Format.R16G16B16A16Float, GpuTextureUse.RenderTarget | GpuTextureUse.UnorderedAccess);
    }

    // Into UnorderedAccess; already there (a previous dispatch wrote it), a UAV barrier orders the writes.
    private static void Writable(Dx12CommandList list, GpuTexture texture)
    {
        if (texture.Dx12 is { Usage: Dx12Usage.UnorderedAccess } texture12)
            list.UavBarrier(texture12.Resource);
        else if (texture.Transient is { Usage: Dx12Usage.UnorderedAccess } tr && texture.TransientActivated)
            list.UavBarrier(tr.Resource);
        else
            texture.Use(list, Dx12Usage.UnorderedAccess);
    }

    private enum SpatialKernel
    {
        Blur,
        Sharpen,
        CornerFeather,
    }

    // One spatial kernel from `work` into a new working texture (`work` returned); the input when the kernel cannot run. a, b, c: Blur's
    // radius; Sharpen's strength, threshold and box radius; Corner Feather's corner and feather.
    private GpuTexture Spatial(Dx12Device d3d12, GpuTexture work, SpatialKernel kernel, int timedAs, float a, float b = 0, int c = 0)
    {
        var list = GpuFrame.List(_gpu);
        var output = RentWritable(work.Width, work.Height);
        GpuFrame.Read(_gpu, work);
        Writable(list, output);
        _timer.Begin(timedAs);
        var done = kernel switch
        {
            SpatialKernel.Blur => Dx12Passes.Blur(d3d12, list, work.SrvIndex, output.UavIndex, work.Width, work.Height, a, gaussian: false),
            SpatialKernel.Sharpen => Dx12Passes.Sharpen(d3d12, list, work.SrvIndex, output.UavIndex, work.Width, work.Height, a, b, c),
            _ => Dx12Passes.CornerFeather(d3d12, list, work.SrvIndex, output.UavIndex, work.Width, work.Height, a, b, inPlace: false),
        };
        _timer.End();
        if (!done)
        {
            ReturnIntermediate(output);
            return work;
        }

        // Review F13: every dispatch the kernel issued (a wide blur is two line passes).
        _computeStats.Record(overlapped: false, ComputeDecline(d3d12), kernel == SpatialKernel.Blur ? Dx12Passes.BlurDispatches(a) : 1);
        ReturnIntermediate(work);
        return output;
    }

    // Halation Glow over the SPD pyramid (asked by name only): the picture's linear copy, bright-passed into one SPD dispatch, gathered coarse
    // to fine and added in linear light (Dx12Passes.Glow), with the ported pass's amount, threshold, spread, colour and mix.
    private GpuTexture? SpdGlow(Dx12Device d3d12, GpuEffectPacket packet, GpuEffectPacket second, GpuTexture work)
    {
        if (GpuEffectPacket.IsPulsePacket(second) && PulseOf(second.P0, second.P1) is var lift && lift != 1)
            packet = packet with { P0 = packet.P0 * lift };
        if (packet.P0 < 0.001f || packet.P7 < 0.05f)
            return work;
        if (!_shaders.Has("CSLook") || work.Width < 2 || work.Height < 2 || Math.Max(work.Width, work.Height) > Dx12Passes.SpdMaxSide)
            return null;

        var list = GpuFrame.List(_gpu);
        var linear = RentWritable(work.Width, work.Height);
        GpuFrame.Read(_gpu, work);
        Writable(list, linear);
        _timer.Begin((int)GpuShaderSlot.HalationGlow);
        try
        {
            // Review F13: each stage's dispatches count as they are issued (one a later stage declines leaves the earlier ones counted).
            if (!Dx12Passes.Look(d3d12, list, LookConstants.Neutral, LookStage.Premultiplied | LookStage.LinearOut, work.SrvIndex, Dx12Bindless.NullTexture2D,
                    linear.UavIndex, work.Width, work.Height))
                return null;
            _computeStats.Record(overlapped: false, ComputeDecline(d3d12));
            GpuFrame.Read(_gpu, linear);
            _glowPyramid ??= new Dx12Pyramid(d3d12);
            if (!_glowPyramid.Build(list, linear.SrvIndex, work.Width, work.Height, bright: true, threshold: Math.Clamp(packet.P1, 0, 1)))
                return null;
            _computeStats.Record(overlapped: false, ComputeDecline(d3d12));
            var output = RentWritable(work.Width, work.Height);
            Writable(list, output);
            var tint = Math.Clamp(packet.P3, 0, 1);
            var colour = (1 + (packet.P4 - 1) * tint, 1 + (packet.P5 - 1) * tint, 1 + (packet.P6 - 1) * tint);
            if (!Dx12Passes.Glow(d3d12, list, _glowPyramid, work.SrvIndex, output.UavIndex, work.Width, work.Height, packet.P0 * Math.Clamp(packet.P7 / 100, 0, 1),
                    colour, Math.Clamp(packet.P2 / 8, 0, 1), halation: false))
            {
                ReturnIntermediate(output);
                return null;
            }

            // The gather: Levels - 1 upsamples and the composite (Dx12Passes.Glow).
            _computeStats.Record(overlapped: false, ComputeDecline(d3d12), _glowPyramid.Levels);
            ReturnIntermediate(work);
            return output;
        }
        finally
        {
            _timer.End();
            ReturnIntermediate(linear);
        }
    }
}
