using System.Diagnostics;
using System.Globalization;
using System.IO;
using HandPegApp.Compositor.Native;
using Float4 = System.Numerics.Vector4;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// The D3D12 compositor kernels against CPU references on a real device (any adapter, D3D12 WARP included): the look megakernel at neutral,
/// the groupshared tile and line blurs, the on-chip sharpen, the corner feather (both variants), the SPD pyramid (a ramp's first level and a
/// flat field's every level, the tail included, and a wider-than-4096 field's six), the glow at zero intensity, sparse ExecuteIndirect compositing, and a ported Shader Model 5
/// pass in a DX12 render pass. Each case records, submits, waits and reads back on the graphics queue, timed on the CPU (submission to
/// fence), so the report doubles as the D3D12 half of the A/B timing. For goldens and HANDPEG_D3D12_PROBE=1 in the worker; never on the
/// preview path.
/// </summary>
internal static unsafe class Dx12SelfTest
{
    /// <summary>One case: passed, the worst absolute error against the reference, and the GPU round trip in milliseconds.</summary>
    internal sealed record Result(string Name, bool Passed, double WorstError, double Milliseconds, string Detail)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"{Name}: {(Passed ? "pass" : "FAIL")} (worst {WorstError:0.#####}, {Milliseconds:0.###} ms){(Detail.Length > 0 ? " " + Detail : "")}");
    }

    private const int W = 96, H = 64;
    private const uint Half4 = Dxgi12Format.R16G16B16A16Float;
    private const uint Writable = D3D12.ResourceFlagAllowUnorderedAccess | D3D12.ResourceFlagAllowRenderTarget;

    /// <summary>Runs every case; an empty list on a device that does not run the build's bindless DXIL.</summary>
    public static IReadOnlyList<Result> Run(Dx12Device gpu)
    {
        var results = new List<Result>();
        if (!Dx12Passes.Supported(gpu))
            return results;
        using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "self-test");
        var pattern = Pattern(W, H);
        results.Add(Look(gpu, list, pattern));
        results.Add(Blur(gpu, list, pattern, 3, gaussian: false, "blur-tile-box"));
        results.Add(Blur(gpu, list, pattern, 5.5f, gaussian: true, "blur-tile-gaussian"));
        results.Add(Blur(gpu, list, pattern, 20, gaussian: true, "blur-line-gaussian"));
        results.Add(Sharpen(gpu, list, pattern));
        results.Add(Feather(gpu, list, inPlace: false));
        if (Dx12Passes.TypedUavLoads(gpu))
            results.Add(Feather(gpu, list, inPlace: true));
        results.Add(PyramidRamp(gpu, list));
        results.Add(PyramidFlat(gpu, list));
        results.Add(PyramidWide(gpu, list));
        results.Add(Glow(gpu, list, pattern));
        using (var sparse = new Dx12SparseOver(gpu))
        {
            if (sparse.Available)
                results.Add(Sparse(gpu, list, sparse));
        }

        results.Add(Ported(gpu, list, pattern));
        return results;
    }

    // ----- Cases -----

    private static Result Look(Dx12Device gpu, Dx12CommandList list, Float4[] pattern) => Case(gpu, list, "look-neutral", (output, keep) =>
    {
        var source = keep.Add(Upload(gpu, list, W, H, pattern));
        var stages = LookStage.Grade | LookStage.Vignette | LookStage.Premultiplied;
        Dx12Passes.Look(gpu, list, LookConstants.Neutral, stages, source.Srv, 0, output.Uav, W, H);
        return Finish(gpu, list, output, pattern, 4e-3);
    });

    private static Result Blur(Dx12Device gpu, Dx12CommandList list, Float4[] pattern, float radius, bool gaussian, string name) => Case(gpu, list, name, (output, keep) =>
    {
        var source = keep.Add(Upload(gpu, list, W, H, pattern));
        Dx12Passes.Blur(gpu, list, source.Srv, output.Uav, W, H, radius, gaussian);
        return Finish(gpu, list, output, ReferenceBlur(pattern, W, H, radius, gaussian), 4e-3);
    });

    private static Result Sharpen(Dx12Device gpu, Dx12CommandList list, Float4[] pattern) => Case(gpu, list, "sharpen-zero", (output, keep) =>
    {
        var source = keep.Add(Upload(gpu, list, W, H, pattern));
        Dx12Passes.Sharpen(gpu, list, source.Srv, output.Uav, W, H, 0, 0, 2);
        return Finish(gpu, list, output, pattern, 2e-3);
    });

    private static Result Feather(Dx12Device gpu, Dx12CommandList list, bool inPlace) => Case(gpu, list, inPlace ? "feather-in-place" : "feather-copy", (output, keep) =>
    {
        var flat = Fill(W, H, new Float4(0.5f, 0.25f, 0.75f, 1));
        var source = keep.Add(Upload(gpu, list, W, H, flat));
        if (inPlace)
        {
            // The pattern into the output first (a copy kernel), then the feather in place on it.
            Dx12Kernels.Copy(gpu, list, source.Srv, output.Uav, W, H);
            list.UavBarrier(output.Resource);
        }

        Dx12Passes.CornerFeather(gpu, list, source.Srv, output.Uav, W, H, 8, 4, inPlace);
        var expected = new Float4[W * H];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
                expected[y * W + x] = flat[y * W + x] * FeatherKeep(x, y, W, H, 8, 4);
        }

        return Finish(gpu, list, output, expected, 2e-3);
    });

    private static Result PyramidRamp(Dx12Device gpu, Dx12CommandList list) => Case(gpu, list, "spd-first-level", (_, keep) =>
    {
        const int width = 128, height = 96;
        var ramp = new Float4[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
                ramp[y * width + x] = new Float4(x / (float)width, y / (float)height, (x + y) % 7 / 7f, 1);
        }

        var source = keep.Add(Upload(gpu, list, width, height, ramp));
        var pyramid = keep.Add(new Dx12Pyramid(gpu));
        pyramid.Build(list, source.Srv, width, height, bright: false);
        var expected = new Float4[(width / 2) * (height / 2)];
        for (var y = 0; y < height / 2; y++)
        {
            for (var x = 0; x < width / 2; x++)
            {
                expected[y * (width / 2) + x] = (ramp[2 * y * width + 2 * x] + ramp[2 * y * width + 2 * x + 1]
                    + ramp[(2 * y + 1) * width + 2 * x] + ramp[(2 * y + 1) * width + 2 * x + 1]) * 0.25f;
            }
        }

        return FinishMip(gpu, list, pyramid, 0, expected, 2e-3);
    });

    private static Result PyramidFlat(Dx12Device gpu, Dx12CommandList list) => Case(gpu, list, "spd-every-level", (_, keep) =>
    {
        // 300 x 200: eight levels (150 .. 1), so the tail (mips 7 and 8) runs after the 5 x 4 groups.
        const int width = 300, height = 200;
        var colour = new Float4(0.25f, 0.5f, 0.75f, 1);
        var source = keep.Add(Upload(gpu, list, width, height, Fill(width, height, colour)));
        var pyramid = keep.Add(new Dx12Pyramid(gpu));
        pyramid.Build(list, source.Srv, width, height, bright: false);
        var last = pyramid.Levels - 1;
        var (w, h) = pyramid.Size(last);
        return FinishMip(gpu, list, pyramid, last, Fill(w, h, colour), 2e-3, $"{pyramid.Levels} levels");
    });

    private static Result PyramidWide(Dx12Device gpu, Dx12CommandList list) => Case(gpu, list, "spd-wide-levels", (_, keep) =>
    {
        // 4100 x 4: past SpdMaxSide SPD writes mips 1..6 only (no tail), so the pyramid holds six levels and its last one is written.
        const int width = 4100, height = 4;
        var colour = new Float4(0.25f, 0.5f, 0.75f, 1);
        var source = keep.Add(Upload(gpu, list, width, height, Fill(width, height, colour)));
        var pyramid = keep.Add(new Dx12Pyramid(gpu));
        pyramid.Build(list, source.Srv, width, height, bright: false);
        var last = pyramid.Levels - 1;
        var (w, h) = pyramid.Size(last);
        var result = FinishMip(gpu, list, pyramid, last, Fill(w, h, colour), 2e-3, $"{pyramid.Levels} levels");
        return pyramid.Levels <= 6 ? result : result with { Passed = false };
    });

    private static Result Glow(Dx12Device gpu, Dx12CommandList list, Float4[] pattern) => Case(gpu, list, "glow-zero", (output, keep) =>
    {
        var source = keep.Add(Upload(gpu, list, W, H, pattern));
        var pyramid = keep.Add(new Dx12Pyramid(gpu));
        pyramid.Build(list, source.Srv, W, H, bright: true, threshold: 0.5f, knee: 0.25f);
        Dx12Passes.Glow(gpu, list, pyramid, source.Srv, output.Uav, W, H, 0, (1, 1, 1), 0.5f, halation: true);
        return Finish(gpu, list, output, pattern, 4e-3);
    });

    private static Result Sparse(Dx12Device gpu, Dx12CommandList list, Dx12SparseOver sparse) => Case(gpu, list, "sparse-over", (canvas, keep) =>
    {
        // A 64 x 64 layer visible only in [20, 28) x [40, 48), over a transparent canvas at (10, 5).
        const int size = 64;
        var layer = new Float4[size * size];
        for (var y = 40; y < 48; y++)
        {
            for (var x = 20; x < 28; x++)
                layer[y * size + x] = new Float4(0.4f, 0.3f, 0.2f, 0.8f);
        }

        var source = keep.Add(Upload(gpu, list, size, size, layer));
        Dx12Kernels.Clear(gpu, list, canvas.Uav, W, H, Float4.Zero);
        list.UavBarrier(canvas.Resource);
        sparse.Composite(list, source.Srv, size, size, canvas.Uav, W, H, 10, 5, 1);
        var expected = new Float4[W * H];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var (cx, cy) = (x + 10, y + 5);
                if (cx < W && cy < H)
                    expected[cy * W + cx] = layer[y * size + x];
            }
        }

        return Finish(gpu, list, canvas, expected, 2e-3);
    });

    private static Result Ported(Dx12Device gpu, Dx12CommandList list, Float4[] pattern) => Case(gpu, list, "ported-copy-render-pass", (output, keep) =>
    {
        var source = keep.Add(Upload(gpu, list, W, H, pattern));
        output.Use(list, Dx12Usage.RenderTarget);
        var constants = default(PassConstants);
        constants.Sizes(W, H, W, H);
        constants.WholeUv();
        Dx12Passes.DrawPorted(gpu, list, "VSFull", "PSCopy", Dx12Passes.Blend.None, output.Rtv, Half4, W, H, constants, PortedSlots.Of(source.Srv), discard: true);
        return Finish(gpu, list, output, pattern, 2e-3);
    });

    // ----- Plumbing -----

    /// <summary>A case's GPU objects, disposed only once the GPU has finished the case's work (or failed it).</summary>
    private sealed class Keep : IDisposable
    {
        private readonly List<IDisposable> _held = [];

        public T Add<T>(T held) where T : IDisposable
        {
            _held.Add(held);
            return held;
        }

        public void Dispose()
        {
            for (var i = _held.Count - 1; i >= 0; i--)
                _held[i].Dispose();
            _held.Clear();
        }
    }

    // Opens the list on a fresh transient frame with a W x H RGBA16F output in UnorderedAccess, runs the case, and reports failures as such.
    // A case that throws mid-recording still submits what it recorded (the list must close), and nothing it made is freed before the GPU
    // is done with it.
    private static Result Case(Dx12Device gpu, Dx12CommandList list, string name, Func<Dx12Texture, Keep, Result> body)
    {
        var clock = Stopwatch.StartNew();
        using var keep = new Keep();
        try
        {
            gpu.Transient.BeginFrame();
            list.Begin();
            var output = keep.Add(Dx12Texture.Create(gpu, W, H, Half4, Writable, Dx12Usage.UnorderedAccess, "HandPeg self-test output"));
            return body(output, keep) with { Name = name };
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or InvalidDataException or ArgumentException)
        {
            try
            {
                if (list.IsRecording)
                    list.Submit();
                if (list.LastSubmitted != 0 && !gpu.Graphics.Fence.Wait(list.LastSubmitted, 10000))
                    Dx12Queue.TimedOut(gpu, "The D3D12 self-test");
            }
            catch (GpuException)
            {
                // The device is lost: its work never runs again, so what the case made may go.
            }

            HandPegApp.Services.AppLog.Write("D3D12 self-test " + name, ex);
            return new Result(name, false, double.NaN, clock.Elapsed.TotalMilliseconds, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static Result Finish(Dx12Device gpu, Dx12CommandList list, Dx12Texture output, Float4[] expected, double tolerance, string detail = "")
    {
        output.Use(list, Dx12Usage.CopySource);
        var (footprint, total) = output.Footprint();
        var readback = Readback(gpu, total);
        try
        {
            output.CopyTo(list, readback);
            var milliseconds = SubmitAndWait(gpu, list);
            return Compare(readback, footprint, output.Width, output.Height, expected, tolerance, milliseconds, detail);
        }
        finally
        {
            Com.Release(ref readback);
        }
    }

    private static Result FinishMip(Dx12Device gpu, Dx12CommandList list, Dx12Pyramid pyramid, int level, Float4[] expected, double tolerance, string detail = "")
    {
        list.Texture(pyramid.Resource, Dx12Usage.ShaderResource, Dx12Usage.CopySource);
        PlacedSubresourceFootprint footprint;
        ulong total;
        var desc = pyramid.Desc;
        gpu.Device.GetCopyableFootprints(desc, (uint)level, 1, 0, &footprint, null, null, &total);
        var readback = Readback(gpu, total);
        try
        {
            var source = new TextureCopyLocation { Resource = pyramid.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = (uint)level };
            var destination = new TextureCopyLocation
            {
                Resource = readback,
                Type = TextureCopyLocation.TypePlacedFootprint,
                FootprintOffset = footprint.Offset,
                FootprintFormat = footprint.Format,
                FootprintWidth = footprint.Width,
                FootprintHeight = footprint.Height,
                FootprintDepth = footprint.Depth,
                FootprintRowPitch = footprint.RowPitch,
            };
            list.FlushBarriers();
            list.List.CopyTextureRegion(&destination, 0, 0, 0, &source, null);
            list.Texture(pyramid.Resource, Dx12Usage.CopySource, Dx12Usage.ShaderResource);
            var milliseconds = SubmitAndWait(gpu, list);
            var (w, h) = pyramid.Size(level);
            return Compare(readback, footprint, w, h, expected, tolerance, milliseconds, detail);
        }
        finally
        {
            Com.Release(ref readback);
        }
    }

    private static double SubmitAndWait(Dx12Device gpu, Dx12CommandList list)
    {
        var clock = Stopwatch.StartNew();
        var done = list.Submit();
        gpu.Upload.EndFrame(done);
        gpu.Descriptors.EndFrame(done);
        if (!gpu.Graphics.Fence.Wait(done, 10000))
            Dx12Queue.TimedOut(gpu, "The D3D12 self-test");
        return clock.Elapsed.TotalMilliseconds;
    }

    private static nint Readback(Dx12Device gpu, ulong bytes)
    {
        Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateCopyDest, null, out var buffer),
            "CreateCommittedResource (self-test readback)");
        return buffer;
    }

    private static Result Compare(nint readback, in PlacedSubresourceFootprint footprint, int width, int height, Float4[] expected, double tolerance, double milliseconds, string detail)
    {
        var resource = new D3D12ResourceRef(readback);
        Com.Check(resource.Map(writeOnly: false, out var mapped), "Map (self-test readback)");
        try
        {
            var worst = 0.0;
            var (worstX, worstY) = (0, 0);
            for (var y = 0; y < height; y++)
            {
                var row = (Half*)((byte*)mapped + footprint.Offset + (ulong)y * footprint.RowPitch);
                for (var x = 0; x < width; x++)
                {
                    var e = expected[y * width + x];
                    var got = new Float4((float)row[4 * x], (float)row[4 * x + 1], (float)row[4 * x + 2], (float)row[4 * x + 3]);
                    var error = Math.Max(Math.Max(Math.Abs(got.X - e.X), Math.Abs(got.Y - e.Y)), Math.Max(Math.Abs(got.Z - e.Z), Math.Abs(got.W - e.W)));
                    if (!(error <= worst))
                        (worst, worstX, worstY) = (double.IsNaN(error) ? double.PositiveInfinity : error, x, y);
                }
            }

            var passed = worst <= tolerance;
            var where = passed ? detail : string.Create(CultureInfo.InvariantCulture, $"at ({worstX}, {worstY}) {detail}").Trim();
            return new Result("", passed, worst, milliseconds, where);
        }
        finally
        {
            resource.Unmap();
        }
    }

    // A W x H RGBA16F texture holding <paramref name="pixels"/>, left readable (ShaderResource): written through the upload ring.
    private static Dx12Texture Upload(Dx12Device gpu, Dx12CommandList list, int width, int height, Float4[] pixels)
    {
        var texture = Dx12Texture.Create(gpu, width, height, Half4, D3D12.ResourceFlagNone, Dx12Usage.CopyDest, "HandPeg self-test source");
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

    // ----- CPU references -----

    // Premultiplied RGBA with structure at every scale: smooth ramps, a checker and soft alpha.
    private static Float4[] Pattern(int width, int height)
    {
        var pixels = new Float4[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var a = 0.5f + 0.5f * MathF.Cos(x * 0.11f) * MathF.Sin(y * 0.07f);
                var checker = ((x / 8) + (y / 8)) % 2 == 0 ? 0.8f : 0.2f;
                var rgb = new Float4(x / (float)width, y / (float)height, checker, 0);
                pixels[y * width + x] = new Float4(rgb.X * a, rgb.Y * a, rgb.Z * a, a);
            }
        }

        return pixels;
    }

    private static Float4[] Fill(int width, int height, Float4 colour)
    {
        var pixels = new Float4[width * height];
        Array.Fill(pixels, colour);
        return pixels;
    }

    // Spatial.hlsl TapWeight.
    private static float TapWeight(int k, float radius, bool gaussian)
    {
        var d = Math.Abs(k);
        if (gaussian)
        {
            var sigma = MathF.Max(radius * 0.5f, 0.35f);
            return d <= MathF.Ceiling(radius) ? MathF.Exp(-0.5f * d * d / (sigma * sigma)) : 0;
        }

        var whole = MathF.Floor(radius);
        return d <= whole ? 1 : d <= whole + 1 ? radius - whole : 0;
    }

    // Separable, horizontal then vertical, edge-clamped, each direction normalised (CSBlurTile and CSBlurLineX/Y alike).
    private static Float4[] ReferenceBlur(Float4[] source, int width, int height, float radius, bool gaussian)
    {
        var reach = (int)MathF.Ceiling(radius);
        Float4[] Pass(Float4[] input, bool horizontal)
        {
            var output = new Float4[width * height];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var (sum, total) = (Float4.Zero, 0f);
                    for (var k = -reach; k <= reach; k++)
                    {
                        var w = TapWeight(k, radius, gaussian);
                        var (sx, sy) = horizontal ? (Math.Clamp(x + k, 0, width - 1), y) : (x, Math.Clamp(y + k, 0, height - 1));
                        sum += input[sy * width + sx] * w;
                        total += w;
                    }

                    output[y * width + x] = sum / MathF.Max(total, 1e-5f);
                }
            }

            return output;
        }

        return Pass(Pass(source, horizontal: true), horizontal: false);
    }

    // Spatial.hlsl FeatherKeep.
    private static float FeatherKeep(int x, int y, int width, int height, float corner, float feather)
    {
        var limit = MathF.Max(MathF.Floor(Math.Min(width, height) / 2f) - 1, 1);
        corner = MathF.Min(corner, limit);
        feather = MathF.Min(feather, limit);
        var radius = MathF.Max(corner, feather);
        if (radius <= 0)
            return 1;
        var bx = MathF.Max(radius - x, 0) + MathF.Max(x - (width - 1 - radius), 0);
        var by = MathF.Max(radius - y, 0) + MathF.Max(y - (height - 1 - radius), 0);
        return Math.Clamp((radius + 0.5f - MathF.Sqrt(bx * bx + by * by)) / MathF.Max(feather, 1), 0, 1);
    }
}

/// <summary>
/// HANDPEG_D3D12_PROBE=1 (preview testers, the A/B timing report): the compositor worker makes a D3D12 device on its own adapter beside the
/// D3D11 one once it is Ready, runs <see cref="Dx12SelfTest"/> on a background thread, logs each case (correctness and round-trip time) to
/// HandPeg.log and the GPU breadcrumbs, and frees the device. Off by default: the second device costs VRAM and commit (Law 2) and the
/// preview never waits on it.
/// </summary>
internal static class Dx12Probe
{
    public const string Variable = "HANDPEG_D3D12_PROBE";

    public static void Start(long luid, bool warp)
    {
        var thread = new Thread(() => Run(luid, warp)) { Name = "D3D12 probe", IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    private static void Run(long luid, bool warp)
    {
        try
        {
            using var gpu = Dx12Device.Create(new Dx12DeviceOptions { Luid = warp ? 0 : luid, ForceWarp = warp, AllowWarp = warp });
            var results = Dx12SelfTest.Run(gpu);
            var passed = results.Count(r => r.Passed);
            var summary = string.Create(CultureInfo.InvariantCulture,
                $"D3D12 probe on {gpu.AdapterName} ({gpu.Capabilities}): {passed} of {results.Count} kernel cases pass");
            Services.AppLog.Write(summary);
            Services.GpuNativeBreadcrumbs.Mark("D3D12", summary);
            foreach (var result in results)
            {
                Services.AppLog.Write("  D3D12 probe " + result);
                Services.GpuNativeBreadcrumbs.Mark("D3D12", result.ToString());
            }

            gpu.Pipelines.Save();
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            Services.AppLog.Write("D3D12 probe", ex);
        }
    }
}
