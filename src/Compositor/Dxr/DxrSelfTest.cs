using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
using Float4 = System.Numerics.Vector4;

namespace HandPegApp.Compositor.Dxr;

/// <summary>
/// The raytraced effects on a real device against their references (Pass 6.0A, lane L4): every effect on the compute rung against the
/// CPU (DxrReference), the DXR 1.1 RayQuery and DXR 1.2 rungs against the compute rung where the device runs them, DXR 1.2 with its
/// Opacity Micromaps against itself without them (RGBA16F bit for bit, the cutout through an OMM BLAS), and the GPU OMM bake against the
/// CPU's word for word. Each case records, submits,
/// waits and reads back on the graphics queue, timed submission to fence. For the dxr-* goldens and HANDPEG_D3D12_PROBE; never on the
/// preview path.
/// </summary>
internal static unsafe class DxrSelfTest
{
    /// <summary>One case: whether it ran here, passed, its mean and worst error, the share of outlying pixels, and the GPU round trip.</summary>
    internal sealed record Result(string Name, bool Ran, bool Passed, double Mean, double Worst, double Outliers, double Milliseconds, string Detail)
    {
        public static Result Skipped(string name, string why) => new(name, false, true, 0, 0, 0, 0, why);

        public override string ToString() => Ran
            ? string.Create(CultureInfo.InvariantCulture,
                $"{Name}: {(Passed ? "pass" : "FAIL")} (mean {Mean:0.#####}, worst {Worst:0.####}, outliers {Outliers:P2}, {Milliseconds:0.###} ms){(Detail.Length > 0 ? " " + Detail : "")}")
            : $"{Name}: not run ({Detail})";
    }

    public const int W = 64, H = 48, PlaneSize = 32;

    /// <summary>The cutout's plane in the fixture's scene (the canvas is plane 0); every effect is applied to it.</summary>
    public const int CutoutPlane = 1;

    /// <summary>Mean error (max channel) and outlier share a rung may show against its reference; an outlier differs by over 1/50.</summary>
    public const double MeanTolerance = 2e-3, OutlierError = 0.02, OutlierTolerance = 0.02;

    private const uint Half4 = Dxgi12Format.R16G16B16A16Float;

    /// <summary>The four effects of the fixture, a visible setting each (8 rays).</summary>
    public static IReadOnlyList<DxrEffect> Effects { get; } =
    [
        new DxrEffect { Kind = DxrEffectKind.Shadow, Strength = 0.8f, Light = new Vector3(14, 6, -70), LightRadius = 7, Samples = 8 },
        new DxrEffect { Kind = DxrEffectKind.Reflect, Strength = 0.9f, Roughness = 0.2f, Fresnel = 0.3f, Samples = 8 },
        new DxrEffect { Kind = DxrEffectKind.Refract, IorOrDensity = 1.5f, ThicknessOrDepth = 12, Roughness = 0.3f, PictureMix = 0.2f, Samples = 8 },
        new DxrEffect
        {
            Kind = DxrEffectKind.Volume, Strength = 1, IorOrDensity = 0.5f, ThicknessOrDepth = 30, Anisotropy = 0.6f, Light = new Vector3(32, 24, -5),
            LightColor = new Vector3(1, 0.9f, 0.7f), Falloff = 64, Samples = 8,
        },
    ];

    /// <summary>The fixture's canvas: smooth ramps under a checker, opaque, half-quantized as the GPU holds it.</summary>
    public static Float4[] Canvas()
    {
        var pixels = new Float4[W * H];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var checker = ((x / 6) + (y / 6)) % 2 == 0 ? 0.7f : 0.3f;
                pixels[y * W + x] = Quantize(new Float4(x / (float)W, checker, y / (float)H, 1));
            }
        }

        return pixels;
    }

    /// <summary>The fixture's cutout (premultiplied): a ring with a solid core and four holes, the alpha a hard matte as text and HUDs have.</summary>
    public static Float4[] Cutout()
    {
        var pixels = new Float4[PlaneSize * PlaneSize];
        for (var y = 0; y < PlaneSize; y++)
        {
            for (var x = 0; x < PlaneSize; x++)
            {
                var (dx, dy) = (x + 0.5f - PlaneSize / 2f, y + 0.5f - PlaneSize / 2f);
                var r = MathF.Sqrt(dx * dx + dy * dy);
                var hole = (Math.Abs(dx) > 4 && Math.Abs(dy) > 4 && r < 10) || r > 15;
                var a = hole ? 0 : 1f;
                pixels[y * PlaneSize + x] = Quantize(new Float4(0.9f * a, (0.3f + 0.02f * x) * a, (0.8f - 0.02f * y) * a, a));
            }
        }

        return pixels;
    }

    /// <summary>The fixture's scene: the canvas and the cutout, tilted and lifted, for <paramref name="kind"/> (a reflector leans further back).</summary>
    public static DxrScene Scene(DxrEffectKind kind, uint canvasSrv, uint planeSrv)
    {
        var scene = DxrScene.ForCanvas(W, H, canvasSrv);
        var quad = kind == DxrEffectKind.Reflect
            ? DxrPlaneMath.Layer(32, 26, 34, 26, rollDegrees: 10, pitchDegrees: 62, yawDegrees: -15, lift: 8)
            : DxrPlaneMath.Layer(30, 22, 30, 24, rollDegrees: 12, pitchDegrees: 28, yawDegrees: -22, lift: 18);
        scene.Add(DxrPlaneMath.Plane(quad, planeSrv, PlaneSize, PlaneSize), stamp: 1);
        return scene;
    }

    public static Float4 Quantize(Float4 v) => new((float)(Half)v.X, (float)(Half)v.Y, (float)(Half)v.Z, (float)(Half)v.W);

    /// <summary>The CPU reference of an effect of the fixture with <paramref name="samples"/> rays a pixel (the device's budget: DxrRenderer.SamplesFor).</summary>
    public static Float4[] Reference(DxrEffect effect, int samples)
    {
        var scene = Scene(effect.Kind, 0, 0);
        return DxrReference.Shade(scene, [new(Canvas(), W, H), new(Cutout(), PlaneSize, PlaneSize)], effect with { Plane = CutoutPlane }, samples);
    }

    /// <summary>Runs every case this device can; the cases it cannot are reported as not run.</summary>
    public static IReadOnlyList<Result> Run(Dx12Device gpu)
    {
        var results = new List<Result>();
        if (!Dx12Passes.Supported(gpu))
            return results;
        using var renderer = new DxrRenderer(gpu, demoteSoftware: false);
        using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "DXR self-test");
        foreach (var effect in Effects)
        {
            var name = effect.Kind.ToString().ToLowerInvariant();
            var compute = Draw(gpu, list, renderer, effect, GpuRenderTier.Compute, out var computeMs);
            results.Add(compute is null ? Failed("dxr-compute-" + name, computeMs) : Compare("dxr-compute-" + name, compute, Reference(effect, renderer.SamplesFor(effect)), computeMs));
            results.Add(Against(gpu, list, renderer, effect, GpuRenderTier.RayQuery, compute, "dxr11-rayquery-" + name));
            results.Add(Against(gpu, list, renderer, effect, GpuRenderTier.Dxr12, compute, "dxr12-ser-" + name));
        }

        results.Add(OmmParity(gpu, list, renderer));
        results.Add(OmmBake(gpu, list));
        return results;
    }

    private static Result Failed(string name, double ms) => new(name, true, false, double.NaN, double.NaN, 1, ms, "nothing drawn");

    private static Result Against(Dx12Device gpu, Dx12CommandList list, DxrRenderer renderer, DxrEffect effect, GpuRenderTier tier, Float4[]? compute, string name)
    {
        if (!renderer.Runs(tier))
            return Result.Skipped(name, $"{GpuRenderTiers.Label(tier)} not on this device");
        if (compute is null)
            return Failed(name, 0);
        var got = Draw(gpu, list, renderer, effect, tier, out var ms);
        return got is null ? Failed(name, ms) : Compare(name, got, compute, ms);
    }

    // DXR 1.2 with its OMMs against itself with them off: the micromaps may only skip any-hit, never change a pixel, so the two pictures are
    // the same RGBA16F bit for bit, every channel finite (F16). The OMM-on frame also records the cutout's OMM BLAS in a probe, from the plane
    // the renderer was given (its own OmmBlas call, same inputs): where none can be made the renderer drew plain quads both times, so the
    // case is skipped with the reason instead of passing on two any-hit pictures. Where one can, the renderer's own binding must show it
    // (DxrRenderer.LastOmmPlanes: none for the any-hit baseline, at least the cutout for the OMM picture), else the case fails.
    private static Result OmmParity(Dx12Device gpu, Dx12CommandList list, DxrRenderer renderer)
    {
        const string name = "dxr12-omm-parity";
        if (!renderer.Runs(GpuRenderTier.Dxr12) || !gpu.Capabilities.Dxr12)
            return Result.Skipped(name, "no Opacity Micromaps here (DXR 1.2 not on this device)");
        var effect = Effects[0];
        renderer.UseOpacityMicromaps = false;
        var plain = Draw(gpu, list, renderer, effect, GpuRenderTier.Dxr12, out _);
        var plainOmm = renderer.LastOmmPlanes;
        renderer.UseOpacityMicromaps = true;
        using var probe = new DxrAccelerationStructures(gpu);
        ulong ommBlas = 0;
        var omm = Draw(gpu, list, renderer, effect, GpuRenderTier.Dxr12, out var ms,
            (recording, scene) => ommBlas = probe.OmmBlas(recording, CutoutPlane, scene.Planes[CutoutPlane], scene.StampOf(CutoutPlane)));
        var usedOmm = renderer.LastOmmPlanes;
        if (plain is null || omm is null)
            return Failed(name, ms);
        if (ommBlas == 0)
            return Result.Skipped(name, "no OMM BLAS for the cutout on this device (its driver or the bake refused one)");
        if (plainOmm != 0 || usedOmm == 0)
        {
            renderer.UseOpacityMicromaps = false;
            return new Result(name, true, false, double.NaN, double.NaN, 1, ms,
                string.Create(CultureInfo.InvariantCulture, $"the renderer bound {plainOmm} OMM BLAS planes for the any-hit baseline and {usedOmm} for the OMM picture (0, then 1 or more)"));
        }

        var result = Exact(name, omm, plain, ms, "the cutout through its OMM BLAS");
        renderer.UseOpacityMicromaps = result.Passed;
        return result;
    }

    // The GPU bake of the cutout's alpha against the CPU's, word for word.
    private static Result OmmBake(Dx12Device gpu, Dx12CommandList list)
    {
        const string name = "dxr-omm-bake-gpu";
        const int level = 4;
        var cutout = Cutout();
        var alpha = cutout.Select(p => p.W).ToArray();
        var expected = DxrOmmBaker.BakeCpu(alpha, PlaneSize, PlaneSize, level, 1, 0.5f);
        var clock = Stopwatch.StartNew();
        nint buffer = 0, readback = 0;
        uint uav = 0;
        Dx12Texture? texture = null;
        try
        {
            list.Begin();
            texture = Upload(gpu, list, PlaneSize, PlaneSize, cutout);
            var bytes = (ulong)expected.Length * 4;
            (buffer, uav) = Dx12Passes.RawBuffer(gpu, bytes, "HandPeg DXR self-test OMM");
            Dx12Passes.Use(list, buffer, Dx12Usage.UnorderedAccess);
            if (!DxrOmmBaker.BakeGpu(gpu, list, texture.Srv, PlaneSize, PlaneSize, level, 1, 0.5f, uav))
            {
                SubmitAndWait(gpu, list);
                return Result.Skipped(name, "no bake kernel");
            }

            list.Buffer(buffer, Dx12Usage.UnorderedAccess, Dx12Usage.CopySource);
            readback = Readback(gpu, bytes);
            list.CopyBuffer(readback, 0, buffer, 0, bytes);
            var ms = SubmitAndWait(gpu, list);
            var resource = new D3D12ResourceRef(readback);
            Com.Check(resource.Map(writeOnly: false, out var mapped), "Map (DXR OMM readback)");
            var differing = 0;
            try
            {
                for (var i = 0; i < expected.Length; i++)
                    differing += ((uint*)mapped)[i] == expected[i] ? 0 : 1;
            }
            finally
            {
                resource.Unmap();
            }

            return new Result(name, true, differing == 0, differing, differing, differing / (double)expected.Length, ms,
                string.Create(CultureInfo.InvariantCulture, $"{expected.Length} words, {DxrOmmBaker.KnownShare(expected, level):P0} settled"));
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or InvalidDataException)
        {
            Abandon(gpu, list);
            AppLog.Write("DXR self-test " + name, ex);
            return new Result(name, true, false, double.NaN, double.NaN, 1, clock.Elapsed.TotalMilliseconds, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            Dx12Passes.FreeRawBuffer(gpu, ref buffer, ref uav);
            Com.Release(ref readback);
            texture?.Dispose();
        }
    }

    // ----- Plumbing -----

    /// <summary>
    /// Draws <paramref name="effect"/> on the fixture at <paramref name="tier"/> and reads the output back; null when nothing was drawn.
    /// <paramref name="alongside"/> records more work into the same frame after the effect, given the scene drawn (the OMM parity's probe).
    /// </summary>
    public static Float4[]? Draw(Dx12Device gpu, Dx12CommandList list, DxrRenderer renderer, DxrEffect effect, GpuRenderTier tier, out double milliseconds,
        Action<Dx12CommandList, DxrScene>? alongside = null)
    {
        milliseconds = 0;
        Dx12Texture? canvas = null, plane = null, output = null;
        try
        {
            list.Begin();
            renderer.BeginFrame();
            canvas = Upload(gpu, list, W, H, Canvas());
            plane = Upload(gpu, list, PlaneSize, PlaneSize, Cutout());
            output = Dx12Texture.Create(gpu, W, H, Half4, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.UnorderedAccess, "HandPeg DXR self-test output");
            var scene = Scene(effect.Kind, canvas.Srv, plane.Srv);
            if (!renderer.Apply(list, scene, effect with { Plane = CutoutPlane }, output.Uav, seed: 0, tier))
            {
                SubmitAndWait(gpu, list);
                return null;
            }

            alongside?.Invoke(list, scene);
            return ReadBack(gpu, list, output, out milliseconds);
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or InvalidDataException)
        {
            AppLog.Write("DXR self-test", ex);
            Abandon(gpu, list);
            return null;
        }
        finally
        {
            output?.Dispose();
            plane?.Dispose();
            canvas?.Dispose();
        }
    }

    private static void Abandon(Dx12Device gpu, Dx12CommandList list)
    {
        try
        {
            if (list.IsRecording)
                list.Submit();
            if (list.LastSubmitted != 0)
                gpu.Graphics.Fence.Wait(list.LastSubmitted, 10000);
        }
        catch (GpuException)
        {
            // The device is lost: its work never runs again.
        }
    }

    private static Result Compare(string name, Float4[] got, Float4[] expected, double milliseconds)
    {
        double sum = 0, worst = 0;
        var outliers = 0;
        var (worstX, worstY) = (0, 0);
        for (var i = 0; i < expected.Length; i++)
        {
            var (g, e) = (got[i], expected[i]);
            var error = (double)Math.Max(Math.Max(Math.Abs(g.X - e.X), Math.Abs(g.Y - e.Y)), Math.Max(Math.Abs(g.Z - e.Z), Math.Abs(g.W - e.W)));
            if (double.IsNaN(error))
                error = double.PositiveInfinity;
            sum += Math.Min(error, 1);
            outliers += error > OutlierError ? 1 : 0;
            if (error > worst)
                (worst, worstX, worstY) = (error, i % W, i / W);
        }

        var mean = sum / expected.Length;
        var share = outliers / (double)expected.Length;
        var passed = mean <= MeanTolerance && share <= OutlierTolerance;
        return new Result(name, true, passed, mean, worst, share, milliseconds, passed ? "" : string.Create(CultureInfo.InvariantCulture, $"worst at ({worstX}, {worstY})"));
    }

    // Exact parity: every channel of both pictures finite and the same RGBA16F bits (ReadBack widens each half exactly, so narrowing gives
    // its bits back). Mean and worst are the error over the pixels that differ (a non-finite one counts as infinity); outliers is the share
    // of pixels that differ at all, even by a zero's sign.
    private static Result Exact(string name, Float4[] got, Float4[] expected, double milliseconds, string detail)
    {
        double sum = 0, worst = 0;
        int differing = 0, nonFinite = 0, first = -1;
        for (var i = 0; i < expected.Length; i++)
        {
            var (g, e) = (got[i], expected[i]);
            var finite = Finite(g) && Finite(e);
            if (finite && Half16(g.X) == Half16(e.X) && Half16(g.Y) == Half16(e.Y) && Half16(g.Z) == Half16(e.Z) && Half16(g.W) == Half16(e.W))
                continue;
            var error = finite
                ? (double)Math.Max(Math.Max(Math.Abs(g.X - e.X), Math.Abs(g.Y - e.Y)), Math.Max(Math.Abs(g.Z - e.Z), Math.Abs(g.W - e.W)))
                : double.PositiveInfinity;
            nonFinite += finite ? 0 : 1;
            differing++;
            sum += Math.Min(error, 1);
            worst = Math.Max(worst, error);
            if (first < 0)
                first = i;
        }

        var passed = differing == 0;
        return new Result(name, true, passed, sum / expected.Length, worst, differing / (double)expected.Length, milliseconds, passed
            ? string.Create(CultureInfo.InvariantCulture, $"bit-exact over {expected.Length} pixels, {detail}")
            : string.Create(CultureInfo.InvariantCulture, $"{differing} pixels differ ({nonFinite} not finite), first at ({first % W}, {first / W}); {detail}"));
    }

    private static bool Finite(Float4 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W);

    private static ushort Half16(float value) => BitConverter.HalfToUInt16Bits((Half)value);

    private static double SubmitAndWait(Dx12Device gpu, Dx12CommandList list)
    {
        var clock = Stopwatch.StartNew();
        var done = list.Submit();
        gpu.Upload.EndFrame(done);
        gpu.Descriptors.EndFrame(done);
        if (!gpu.Graphics.Fence.Wait(done, 20000))
            Dx12Queue.TimedOut(gpu, "The DXR self-test");
        return clock.Elapsed.TotalMilliseconds;
    }

    private static nint Readback(Dx12Device gpu, ulong bytes)
    {
        Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateCopyDest, null, out var buffer),
            "CreateCommittedResource (DXR self-test readback)");
        return buffer;
    }

    private static Float4[] ReadBack(Dx12Device gpu, Dx12CommandList list, Dx12Texture output, out double milliseconds)
    {
        output.Use(list, Dx12Usage.CopySource);
        var (footprint, total) = output.Footprint();
        var readback = Readback(gpu, total);
        try
        {
            output.CopyTo(list, readback);
            milliseconds = SubmitAndWait(gpu, list);
            var resource = new D3D12ResourceRef(readback);
            Com.Check(resource.Map(writeOnly: false, out var mapped), "Map (DXR self-test readback)");
            try
            {
                var pixels = new Float4[output.Width * output.Height];
                for (var y = 0; y < output.Height; y++)
                {
                    var row = (Half*)((byte*)mapped + footprint.Offset + (ulong)y * footprint.RowPitch);
                    for (var x = 0; x < output.Width; x++)
                        pixels[y * output.Width + x] = new Float4((float)row[4 * x], (float)row[4 * x + 1], (float)row[4 * x + 2], (float)row[4 * x + 3]);
                }

                return pixels;
            }
            finally
            {
                resource.Unmap();
            }
        }
        finally
        {
            Com.Release(ref readback);
        }
    }

    // A texture holding pixels, left readable (ShaderResource), written through the upload ring.
    private static Dx12Texture Upload(Dx12Device gpu, Dx12CommandList list, int width, int height, Float4[] pixels)
    {
        var texture = Dx12Texture.Create(gpu, width, height, Half4, D3D12.ResourceFlagNone, Dx12Usage.CopyDest, "HandPeg DXR self-test texture");
        var (footprint, total) = texture.Footprint();
        var slice = gpu.Upload.Allocate(total, D3D12.TexturePlacementAlignment);
        for (var y = 0; y < height; y++)
        {
            var row = (Half*)(slice.Cpu + footprint.Offset + (ulong)y * footprint.RowPitch);
            for (var x = 0; x < width; x++)
            {
                var p = pixels[y * width + x];
                (row[4 * x], row[4 * x + 1], row[4 * x + 2], row[4 * x + 3]) = ((Half)p.X, (Half)p.Y, (Half)p.Z, (Half)p.W);
            }
        }

        var source = new TextureCopyLocation
        {
            Resource = slice.Resource,
            Type = TextureCopyLocation.TypePlacedFootprint,
            FootprintOffset = slice.Offset + footprint.Offset,
            FootprintFormat = footprint.Format,
            FootprintWidth = footprint.Width,
            FootprintHeight = footprint.Height,
            FootprintDepth = footprint.Depth,
            FootprintRowPitch = footprint.RowPitch,
        };
        var destination = new TextureCopyLocation { Resource = texture.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
        list.FlushBarriers();
        list.List.CopyTextureRegion(&destination, 0, 0, 0, &source, null);
        texture.Use(list, Dx12Usage.ShaderResource);
        return texture;
    }
}
