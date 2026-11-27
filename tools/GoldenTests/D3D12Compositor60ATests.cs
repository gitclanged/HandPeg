using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.LiquidGlass;
using HandPegApp.Compositor.Native;
using HandPegApp.Models;
using HandPegApp.Services;
using Float4 = System.Numerics.Vector4;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A lane L5, the pure Direct3D 12 compositor's goldens: a D3D12 device made with no D3D11 at all (D3D12 WARP, so every machine
/// runs them), the D3D12 kernels against their CPU references (the fused FP16 look megakernel, the groupshared blurs, the SPD pyramid,
/// a ported pass in a DX12 render pass: Dx12SelfTest), DRED's plumbing (forced on before the device, its report into the control block),
/// Liquid Glass (the spring pill is a pure function of time, its optics kernel matches LiquidGlassOptics.Shade on a real D3D12 device,
/// and preview and export take the same pill), and no D3D11 reference in the D3D12 backend's sources (all of src once D3D11.cs is gone).
/// Registration (join glue): <c>run.Suite("D3D12Compositor60ATests", D3D12Compositor60ATests.All);</c> in Program.cs.
/// </summary>
public static unsafe class D3D12Compositor60ATests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("d3d12-60a-pure-device", "# A D3D12 WARP device made with no D3D11 device: bindless SM 6.6, the queues, heaps and pipeline library; the worker's API reads D3D12.", PureDevice);
        yield return GoldenKit.Case("d3d12-60a-kernel-parity", "# Every D3D12 kernel case (look megakernel at neutral, blurs, sharpen, feather, SPD levels, glow, sparse over, ported render pass) matches its CPU reference.", KernelParity);
        yield return GoldenKit.Case("d3d12-60a-dred-plumbing", "# DRED forced on before the device (HANDPEG_D3D12_DRED=1), no removal on a live device, a report's state, fault and last op published into the control block.", DredPlumbing);
        yield return GoldenKit.Case("d3d12-60a-liquid-glass-spring", "# The Liquid Glass pill: a damped spring in closed form (0 rate at each step, a settle within 0.4 s, no jump between frames), fades at the cue's ends.", GlassSpring);
        yield return GoldenKit.Case("d3d12-60a-liquid-glass-optics", "# The CPU optics: the flat top shows the frosted backdrop tinted, outside is untouched, the rim bends and splits R and B, Fresnel brightens the rim.", GlassOptics);
        yield return GoldenKit.Case("d3d12-60a-liquid-glass-kernel", "# CSLiquidGlass on a D3D12 device against LiquidGlassOptics.Shade over a linear backdrop and its SPD pyramid, every pixel, FP16 tolerance.", GlassKernel);
        yield return GoldenKit.Case("d3d12-60a-liquid-glass-parity", "# Preview and export draw the same pill: scrub order changes nothing, output scale maps geometry, both callers take the same Evaluate path, the style persists.", GlassParity);
        yield return GoldenKit.Case("d3d12-60a-no-d3d11", "# No D3D11 reference in the D3D12 backend (D3D12, Shaders\\Dx12, LiquidGlass, Dxr); once Native\\D3D11.cs is deleted, none anywhere in src.", NoD3D11);
    }

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    // ----- Shared: a D3D12 WARP device -----

    private static void OnWarp(Action<bool, string> expect, Action<Dx12Device> body)
    {
        Dx12Device gpu;
        try
        {
            gpu = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = true, AllowWarp = true, PipelineCacheFolder = Path.Combine(Path.GetTempPath(), "HandPeg.Golden.D3D12", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)) });
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            expect(false, "a D3D12 WARP device: " + ex.Message);
            return;
        }

        using (gpu)
            body(gpu);
    }

    // ----- d3d12-60a-pure-device -----

    private static void PureDevice(Action<bool, string> expect) => OnWarp(expect, gpu =>
    {
        expect(gpu.Capabilities.Bindless && Dx12Passes.Supported(gpu), "the device runs the build's bindless DXIL (Shader Model 6.6+, binding tier 3)" + (Dx12Passes.Supported(gpu) ? "" : ": " + gpu.Capabilities));
        expect(gpu.Graphics is not null && gpu.Copy is not null && gpu.Descriptors is not null && gpu.Upload is not null && gpu.Transient is not null && gpu.Pipelines is not null,
            "graphics and copy queues, the bindless heap, the upload ring, the transient heap and the pipeline library are made");
        expect(gpu.Removal is null && gpu.RemovedReason == 0, "a live device has no removal and no removed reason");

        var control = new ControlBlock();
        gpu.Publish(ref control);
        var reported = control.RenderBackend == (int)GpuRenderBackend.D3D12 && control.ShaderModel >= 0x66;
        expect(reported, "the control block reads a D3D12 worker at Shader Model 6.6 or later" + (reported ? "" : F($" (backend {control.RenderBackend}, SM 0x{control.ShaderModel:X})")));
    });

    // ----- d3d12-60a-kernel-parity -----

    private static void KernelParity(Action<bool, string> expect) => OnWarp(expect, gpu =>
    {
        // The case list depends on the device (typed UAV loads, ExecuteIndirect), so the golden text names the required cases only.
        var results = Dx12SelfTest.Run(gpu);
        string[] required = ["look-neutral", "blur-tile-box", "blur-tile-gaussian", "blur-line-gaussian", "sharpen-zero", "feather-copy", "spd-first-level", "spd-every-level", "spd-wide-levels", "glow-zero", "ported-copy-render-pass"];
        foreach (var name in required)
        {
            var result = results.FirstOrDefault(r => r.Name == name);
            expect(result is { Passed: true }, name + " matches its CPU reference" + (result is { Passed: true } ? "" : ": " + (result?.ToString() ?? "not run")));
        }

        var failed = results.Where(r => !r.Passed).Select(r => r.ToString()).ToList();
        expect(failed.Count == 0, "every other case the device runs passes too" + (failed.Count == 0 ? "" : ": " + string.Join("; ", failed)));
    });

    // ----- d3d12-60a-dred-plumbing -----

    private static void DredPlumbing(Action<bool, string> expect)
    {
        var before = Environment.GetEnvironmentVariable("HANDPEG_D3D12_DRED");
        Environment.SetEnvironmentVariable("HANDPEG_D3D12_DRED", "1");
        try
        {
            OnWarp(expect, gpu =>
            {
                expect(GpuNativeBreadcrumbs.DredOn, "DRED's auto-breadcrumbs and page-fault capture are forced on before the device is made");
                expect(gpu.Capabilities.Dred == GpuNativeBreadcrumbs.DredOn, "the capability ladder reports DRED as the breadcrumbs set it");
                expect(gpu.Removal is null, "no DRED report is read from a live device");
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("HANDPEG_D3D12_DRED", before);
        }

        var report = new GpuNativeBreadcrumbs.DredReport(7, 0xDEAD0000, 5, ["trail"]);
        var control = new ControlBlock();
        report.Publish(ref control);
        expect(control.DredDeviceState == 7 && control.DredPageFaultAddress == 0xDEAD0000 && control.DredLastOp == 5, "a report's state, fault address and last op reach the control block");
        expect(report.Summary(unchecked((int)0x887A0006)).Contains("page fault at 0xDEAD0000", StringComparison.Ordinal), "the worker's message names the page fault");
        expect(Marshal.OffsetOf<ControlBlock>(nameof(ControlBlock.DredPageFaultAddress)) == 1576 && Marshal.OffsetOf<ControlBlock>(nameof(ControlBlock.DredDeviceState)) == 1584
            && Marshal.OffsetOf<ControlBlock>(nameof(ControlBlock.DredLastOp)) == 1588, "the DRED fields sit where the editor's crash report reads them (1576, 1584, 1588)");
    }

    // ----- d3d12-60a-liquid-glass-spring -----

    private static readonly double[] Starts = [1.0, 1.4, 1.9, 2.2];

    private static readonly LiquidGlassPill.Box[] Targets =
    [
        new(300, 900, 60, 30), new(460, 900, 90, 30), new(640, 905, 40, 32), new(780, 900, 110, 30),
    ];

    private static void GlassSpring(Action<bool, string> expect)
    {
        expect(LiquidGlassPill.Step(0) == 0 && LiquidGlassPill.Step(-1) == 0 && LiquidGlassPill.StepRate(0) == 0, "the step response starts at 0 with 0 rate (the glide starts smoothly)");
        var peak = Enumerable.Range(1, 400).Max(i => LiquidGlassPill.Step(i / 1000.0));
        expect(peak is > 1.0 and < 1.12, "a slight overshoot (the liquid settle), under 12 %" + (peak is > 1.0 and < 1.12 ? "" : F($": peak {peak:0.000}")));
        expect(Math.Abs(LiquidGlassPill.Step(0.4) - 1) < 0.02 && Math.Abs(LiquidGlassPill.Step(2) - 1) < 1e-6, "settled within 2 % by 0.4 s, fully by 2 s");

        // The rate is the step's derivative (the shader stretches along it).
        var (h, tau) = (1e-5, 0.09);
        var numeric = (LiquidGlassPill.Step(tau + h) - LiquidGlassPill.Step(tau - h)) / (2 * h);
        expect(Math.Abs(numeric - LiquidGlassPill.StepRate(tau)) < 1e-4, "StepRate is Step's derivative");

        // At 240 frames a second no frame moves the pill more than the spring's top speed allows: no teleport at a word change.
        var worst = 0.0;
        var previous = LiquidGlassPill.Evaluate(Starts, Targets, 0.9).Pill;
        for (var t = 0.9 + 1 / 240.0; t < 3; t += 1 / 240.0)
        {
            var now = LiquidGlassPill.Evaluate(Starts, Targets, t).Pill;
            worst = Math.Max(worst, Math.Abs(now.CenterX - previous.CenterX) + Math.Abs(now.HalfWidth - previous.HalfWidth));
            previous = now;
        }

        expect(worst < 12, "no frame at 240 fps moves the pill 12 px or more (a jump would be 160+)" + (worst < 12 ? "" : F($": {worst:0.00} px")));
        var before = LiquidGlassPill.Evaluate(Starts, Targets, 0.99).Pill;
        expect(Math.Abs(before.CenterX - 300) < 1e-9 && Math.Abs(before.HalfWidth - 60) < 1e-9, "before the second word the pill sits on the first word");
        var settled = LiquidGlassPill.Evaluate(Starts, Targets, 3.0).Pill;
        expect(Math.Abs(settled.CenterX - 780) < 0.5 && Math.Abs(settled.HalfWidth - 110) < 0.5, "long after the last word it rests on it");
        var (_, velocity) = LiquidGlassPill.Evaluate(Starts, Targets, 1.45);
        expect(velocity.CenterX > 0, "gliding right, the velocity points right");

        expect(LiquidGlassPill.Opacity(1, 3, 1) == 0 && LiquidGlassPill.Opacity(1, 3, 2) == 1 && LiquidGlassPill.Opacity(1, 3, 3) == 0, "the pill fades in at the cue's start and out at its end");
        var target = LiquidGlassPill.Target(100, 200, 50, 90);
        expect(target.CenterX == 150 && target.CenterY == 70 && target.HalfWidth > 50 && target.HalfHeight > 20, "a word's target is its ink, padded across and up and down");
        expect(Math.Abs(LiquidGlassPill.Linear(255) - 1) < 1e-6 && Math.Abs(LiquidGlassPill.Linear(128) - 0.2158605f) < 1e-4, "the tint is taken to linear light (sRGB 128 -> 0.2159)");
    }

    // ----- d3d12-60a-liquid-glass-optics -----

    private const int W = 128, H = 64;

    /// <summary>A linear backdrop: every bilinear tap, mip and trilinear blend of it is the same function, so the reference is exact.</summary>
    private static Float4 Ramp(float x, float y)
    {
        x = Math.Clamp(x, 0.5f, W - 0.5f);
        y = Math.Clamp(y, 0.5f, H - 0.5f);
        return new Float4(0.1f + 0.8f * x / W, 0.2f + 0.6f * y / H, 0.5f + 0.3f * (x / W - y / H), 1);
    }

    /// <summary><see cref="Ramp(float, float)"/> as LiquidGlassOptics reads a backdrop (any frost level: the same function).</summary>
    private static Float4 RampAt(float x, float y, float frost) => Ramp(x, y);

    private static GpuLayerExtension Glass(float vx = 0)
    {
        var style = new CaptionStyle { HighlightColor = "#40A0FF", GlassRefraction = 60, GlassFrost = 35 };
        var pill = new LiquidGlassPill.Box(64, 32, 30, 12);
        return LiquidGlassPill.Extension(pill, new LiquidGlassPill.Box(vx, 0, 0, 0), style, 1, 1, 0.5,
            (LiquidGlassPill.Linear(0x40), LiquidGlassPill.Linear(0xA0), LiquidGlassPill.Linear(0xFF)));
    }

    private static void GlassOptics(Action<bool, string> expect)
    {
        var glass = Glass();
        expect(glass.Kind == GpuLayerExtension.KindLiquidGlass && glass.RefractiveIndex is > 1.2f and < 1.4f && glass.FrostMip is > 1.3f and < 1.5f,
            "the style becomes the extension (refraction 60: index 1.3; frost 35: level 1.4)");
        var c = LiquidGlassOptics.Constants(glass, W, H);
        expect(c.RegionX < 34 && c.RegionX + c.RegionWidth > 94 && c.RegionWidth <= W && c.RegionHeight <= H, "the dispatch region holds the pill and stays on the frame");

        var outside = LiquidGlassOptics.Shade(c, 2, 2, Ramp(2.5f, 2.5f), RampAt);
        expect(outside == Ramp(2.5f, 2.5f), "outside the pill the frame is untouched");

        // The flat top: no bend, so the body is the backdrop beneath, tinted, adapted, plus the small top-lit specular.
        var centre = LiquidGlassOptics.Shade(c, 64, 32, Ramp(64.5f, 32.5f), RampAt);
        expect(centre.W == 1 && Math.Abs(centre.Y - Ramp(64.5f, 32.5f).Y) < 0.2f, "the flat top shows the backdrop through the tint");

        // The rim: the rays bend (R and B land apart) and Fresnel brightens.
        var rim = LiquidGlassOptics.Shade(c, 35, 32, Ramp(35.5f, 32.5f), RampAt);
        var flat = new LiquidGlassConstants { Pill = c.Pill, Shape = c.Shape, Stretch = c.Stretch, Optics = c.Optics with { Y = 0 }, Light = c.Light, Tint = c.Tint, Misc = c.Misc };
        var rimFlat = LiquidGlassOptics.Shade(flat, 35, 32, Ramp(35.5f, 32.5f), RampAt);
        expect(Math.Abs(rim.X - rimFlat.X) > 1e-4 || Math.Abs(rim.Z - rimFlat.Z) > 1e-4, "dispersion moves the red and blue landings at the rim");
        // Fresnel: with the rim light and the specular off, the outermost rim pixel loses far more light than the flat top does.
        var dull = flat with { Optics = c.Optics with { W = 0 }, Light = c.Light with { X = 0 } };
        dull.Optics = dull.Optics with { Y = c.Optics.Y };
        var edge = LiquidGlassOptics.Shade(c, 34, 32, Ramp(34.5f, 32.5f), RampAt);
        var rimLit = edge.X - LiquidGlassOptics.Shade(dull, 34, 32, Ramp(34.5f, 32.5f), RampAt).X;
        var topLit = centre.X - LiquidGlassOptics.Shade(dull, 64, 32, Ramp(64.5f, 32.5f), RampAt).X;
        expect(rimLit > 0.01f && rimLit > 2 * topLit, "the Fresnel rim highlight lights the rim, not the flat top");

        var stretched = LiquidGlassOptics.Constants(Glass(vx: 3000), W, H);
        expect(stretched.Stretch.Z > 1.1f && Math.Abs(stretched.Stretch.Z * stretched.Stretch.W - 1) < 1e-5 && stretched.Stretch.X == 1,
            "moving fast the pill stretches along its velocity and keeps its area");
    }

    // ----- d3d12-60a-liquid-glass-kernel -----

    private const uint Half4 = Dxgi12Format.R16G16B16A16Float;

    private static void GlassKernel(Action<bool, string> expect) => OnWarp(expect, gpu =>
    {
        var pixels = new Float4[W * H];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
                pixels[y * W + x] = Ramp(x + 0.5f, y + 0.5f);
        }

        var glass = Glass(vx: 900);
        var c = LiquidGlassOptics.Constants(glass, W, H);
        var expected = new Float4[W * H];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
                expected[y * W + x] = LiquidGlassOptics.Shade(c, x, y, pixels[y * W + x], RampAt);
        }

        using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden liquid glass");
        gpu.Transient.BeginFrame();
        list.Begin();
        using var source = Upload(gpu, list, pixels);
        using var output = Dx12Texture.Create(gpu, W, H, Half4, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.UnorderedAccess, "golden glass output");
        using var pyramid = new Dx12Pyramid(gpu);
        Dx12Kernels.Copy(gpu, list, source.Srv, output.Uav, W, H);
        list.UavBarrier(output.Resource);
        expect(pyramid.Build(list, source.Srv, W, H, bright: false), "the backdrop's SPD pyramid is built");
        expect(LiquidGlassOptics.Draw(gpu, list, glass, source.Srv, pyramid, output.Uav, W, H), "CSLiquidGlass is dispatched over the pill's region");

        output.Use(list, Dx12Usage.CopySource);
        var (footprint, total) = output.Footprint();
        Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(total), D3D12.StateCopyDest, null, out var readback), "readback");
        try
        {
            output.CopyTo(list, readback);
            var done = list.Submit();
            gpu.Upload.EndFrame(done);
            gpu.Descriptors.EndFrame(done);
            expect(gpu.Graphics.Fence.Wait(done, 10000), "the GPU finished the frame");
            var resource = new D3D12ResourceRef(readback);
            Com.Check(resource.Map(writeOnly: false, out var mapped), "Map");
            try
            {
                var (worst, wx, wy, changed) = (0.0, 0, 0, 0);
                for (var y = 0; y < H; y++)
                {
                    var row = (Half*)((byte*)mapped + footprint.Offset + (ulong)y * footprint.RowPitch);
                    for (var x = 0; x < W; x++)
                    {
                        var e = expected[y * W + x];
                        var got = new Float4((float)row[4 * x], (float)row[4 * x + 1], (float)row[4 * x + 2], (float)row[4 * x + 3]);
                        var error = Math.Max(Math.Max(Math.Abs(got.X - e.X), Math.Abs(got.Y - e.Y)), Math.Max(Math.Abs(got.Z - e.Z), Math.Abs(got.W - e.W)));
                        if (!(error <= worst))
                            (worst, wx, wy) = (double.IsNaN(error) ? double.PositiveInfinity : error, x, y);
                        changed += e != pixels[y * W + x] ? 1 : 0;
                    }
                }

                expect(changed > 1000, "the reference changes the pill's pixels");
                expect(worst <= 6e-3, "every pixel matches the CPU reference within 0.006" + (worst <= 6e-3 ? "" : F($": worst {worst:0.#####} at ({wx}, {wy})")));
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
    });

    private static Dx12Texture Upload(Dx12Device gpu, Dx12CommandList list, Float4[] pixels)
    {
        var texture = Dx12Texture.Create(gpu, W, H, Half4, D3D12.ResourceFlagNone, Dx12Usage.CopyDest, "golden glass backdrop");
        var (footprint, total) = texture.Footprint();
        var slice = gpu.Upload.Allocate(total, D3D12.TexturePlacementAlignment);
        for (var y = 0; y < H; y++)
        {
            var row = (Half*)(slice.Cpu + footprint.Offset + (ulong)y * footprint.RowPitch);
            for (var x = 0; x < W; x++)
            {
                var p = pixels[y * W + x];
                (row[4 * x], row[4 * x + 1], row[4 * x + 2], row[4 * x + 3]) = ((Half)p.X, (Half)p.Y, (Half)p.Z, (Half)p.W);
            }
        }

        var from = new TextureCopyLocation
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
        var to = new TextureCopyLocation { Resource = texture.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
        list.FlushBarriers();
        list.List.CopyTextureRegion(&to, 0, 0, 0, &from, null);
        texture.Use(list, Dx12Usage.ShaderResource);
        return texture;
    }

    // ----- d3d12-60a-liquid-glass-parity -----

    private static void GlassParity(Action<bool, string> expect)
    {
        // A scrub backwards, a seek and in-order playback all evaluate the same pill at a moment (no state carried between frames).
        var moments = Enumerable.Range(0, 120).Select(i => 0.9 + i / 50.0).ToArray();
        var forward = moments.Select(t => LiquidGlassPill.Evaluate(Starts, Targets, t)).ToArray();
        var backward = moments.Reverse().Select(t => LiquidGlassPill.Evaluate(Starts, Targets, t)).Reverse().ToArray();
        expect(forward.SequenceEqual(backward), "playback, a scrub backwards and a seek give bit-identical pills at every moment");

        // The export draws at the canvas size; the preview at any output scale: the same pill, scaled (and placed for a letterbox).
        var glass = Glass(vx: 600);
        var export = LiquidGlassOptics.Constants(glass, 1920, 1080);
        var preview = LiquidGlassOptics.Constants(glass, 960, 540, 0.5f);
        var boxed = LiquidGlassOptics.Constants(glass, 1000, 600, 0.5f, 20, 30);
        expect(Math.Abs(preview.Pill.X - export.Pill.X / 2) < 1e-4 && Math.Abs(preview.Pill.Z - export.Pill.Z / 2) < 1e-4 && Math.Abs(preview.Shape.Y - export.Shape.Y / 2) < 1e-4,
            "the preview at half size draws the export's pill at half size (centre, half width, lens depth)");
        expect(Math.Abs(boxed.Pill.X - (20 + export.Pill.X / 2)) < 1e-4 && Math.Abs(boxed.Pill.Y - (30 + export.Pill.Y / 2)) < 1e-4, "a letterboxed preview offsets it");
        expect(preview.Optics == export.Optics && preview.Tint == export.Tint && preview.Stretch == export.Stretch && preview.Misc == export.Misc,
            "index, dispersion, frost, tint, stretch and opacity do not depend on the output size");

        // Both scene writers take the same Evaluate path, so a Liquid Glass frame is glass in both or the flat fallback in both.
        var exporter = SourceProbe.Src("Services", "GpuExport.cs");
        var player = SourceProbe.Src("Services", "GpuPreviewEngine.cs");
        bool Extended(string text) => text.Contains("LayerExtension(", StringComparison.Ordinal);
        expect(Extended(exporter) == Extended(player), "GpuExport and the player evaluate captions the same way (both with layer extensions, or neither)");

        // The style: a third animation with its own sliders, kept by a copy.
        var style = new CaptionStyle { Animation = CaptionStyle.LiquidGlass, GlassRefraction = 80, GlassFrost = 10 };
        var copy = style.Clone();
        expect(CaptionStyle.Animations.Contains(CaptionStyle.LiquidGlass) && copy.Animation == CaptionStyle.LiquidGlass && copy.GlassRefraction == 80 && copy.GlassFrost == 10,
            "Liquid Glass is an animation and its refraction and frost are kept by Clone");
        var json = System.Text.Json.JsonSerializer.Serialize(style);
        var back = System.Text.Json.JsonSerializer.Deserialize<CaptionStyle>(json)!;
        expect(back.Animation == CaptionStyle.LiquidGlass && back.GlassRefraction == 80 && back.GlassFrost == 10, "and survive a save and load");
        expect(Marshal.SizeOf<LiquidGlassConstants>() == 128, "the kernel's constants are 128 bytes (seven float4 and the region)");
        var shader = SourceProbe.Src("Compositor", "LiquidGlass", "LiquidGlass.hlsl");
        expect(SourceProbe.InOrder(shader, "float4 Pill;", "float4 Shape;", "float4 Stretch;", "float4 Optics;", "float4 Light;", "float4 Tint;", "float4 Misc;", "uint4 Region;"),
            "LiquidGlass.hlsl's constant buffer is LiquidGlassConstants field for field");
    }

    // ----- d3d12-60a-no-d3d11 -----

    private static readonly Regex D3D11Token = new(@"\bI?D3D11[A-Za-z_]*\b|d3d11\.dll|ID3D10Multithread", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static void NoD3D11(Action<bool, string> expect)
    {
        var compositor = Path.Combine(SourceProbe.Root, "src", "Compositor");
        string[] backend = ["D3D12", Path.Combine("Shaders", "Dx12"), "LiquidGlass", "Dxr"];
        var (scanned, found) = (0, new List<string>());
        foreach (var folder in backend.Select(f => Path.Combine(compositor, f)).Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories).Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".hlsli", StringComparison.OrdinalIgnoreCase)))
            {
                scanned++;
                found.AddRange(CodeLines(file).Where(line => D3D11Token.IsMatch(line.Text)).Take(3).Select(line => F($"{Path.GetRelativePath(SourceProbe.Root, file)}:{line.Number}")));
            }
        }

        expect(scanned >= 10, "the D3D12 backend's sources were scanned (at least 10 files)");
        expect(found.Count == 0, "no code line of the D3D12 backend names D3D11" + (found.Count == 0 ? "" : ": " + string.Join(", ", found.Take(12))));

        // Once the legacy backend is deleted, nothing in src may still name it (comments included in the count would be noise: code only).
        if (!File.Exists(Path.Combine(compositor, "Native", "D3D11.cs")))
        {
            var left = Directory.EnumerateFiles(Path.Combine(SourceProbe.Root, "src"), "*.cs", SearchOption.AllDirectories)
                .Where(f => CodeLines(f).Any(line => Regex.IsMatch(line.Text, @"\bD3D11(Device|Context|Texture|Native)?\b\.|\bID3D11|d3d11\.dll"))).Select(f => Path.GetRelativePath(SourceProbe.Root, f)).ToList();
            expect(left.Count == 0, "with D3D11.cs gone no source names D3D11" + (left.Count > 0 ? ": " + string.Join(", ", left.Take(8)) : ""));
        }
    }

    /// <summary>A file's lines without // comments (so a comment explaining what D3D11 did is not a reference).</summary>
    private static IEnumerable<(int Number, string Text)> CodeLines(string file)
    {
        var number = 0;
        foreach (var line in File.ReadLines(file))
        {
            number++;
            var comment = line.IndexOf("//", StringComparison.Ordinal);
            var code = comment >= 0 ? line[..comment] : line;
            if (code.TrimStart().StartsWith('*') || code.TrimStart().StartsWith("/*", StringComparison.Ordinal))
                continue;
            if (code.Trim().Length > 0)
                yield return (number, code);
        }
    }
}
