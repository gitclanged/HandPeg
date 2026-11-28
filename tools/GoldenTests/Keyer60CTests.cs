using System.Globalization;
using System.IO;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using Float3 = System.Numerics.Vector3;
using Float4 = System.Numerics.Vector4;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0C Studio Green-Screen Keyer (4-Up Keyer View) and build-gated CorridorKey 2.0 tests:
///   - Clean-plate difference keying (uneven lighting, shadow recovery, semi-transparent edges, blue-screen, AI matte blend)
///   - Dual-stage despill with exact Rec.709 luminance preservation and background edge light-wrap
///   - 4-Up Keyer View layout math and D3D12 WARP GPU kernel parity (CSStudioKeyer + CSStudioKeyer4Up)
///   - MSBuild IncludeCorridorKey gate verifying Release builds exclude all CorridorKey types, handlers, downloads, and branding
/// </summary>
public static unsafe class Keyer60CTests
{
    private const int GpuW = 96, GpuH = 64;
    private const uint Half4 = Dxgi12Format.R16G16B16A16Float;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("keyer-60c-clean-plate", "# Pass 6.0C clean-plate difference keying: uneven plates, shadows, semi-transparent edges, blue-screen, AI matte blend.", CleanPlateKeying);
        yield return GoldenKit.Case("keyer-60c-despill-luma", "# Pass 6.0C dual-stage despill: spill removal, exact Rec.709 luminance preservation, and edge light-wrap.", DespillLuminanceAndLightWrap);
        yield return GoldenKit.Case("keyer-60c-4up-layout-and-gpu", "# Pass 6.0C 4-Up Keyer View layout math and D3D12 WARP GPU parity (CSStudioKeyer and CSStudioKeyer4Up).", Quad4UpLayoutAndGpu);
        yield return GoldenKit.Case("keyer-60c-corridorkey-gate", "# Pass 6.0C CorridorKey 2.0 MSBuild gate: Debug/Preview opt-in, public Release excludes all CorridorKey hooks.", CorridorKeyBuildGate);
    }

    // ----- keyer-60c-clean-plate -----

    private static void CleanPlateKeying(Action<bool, string> expect)
    {
        var settings = StudioKeyerSettings.Default with { ClipBlack = 0f, ClipWhite = 1f, ScreenBalance = 0f };
        var c = StudioKeyerConstants.From(settings, 1920, 1080);

        var brightPlate = new Float3(0.08f, 0.82f, 0.10f);
        var darkPlate = new Float3(0.04f, 0.44f, 0.06f);

        var aBright = StudioKeyerPass.EvaluateCleanPlateAlpha(brightPlate, brightPlate, c, blueScreen: false, useCleanPlate: true, out _);
        var aDark = StudioKeyerPass.EvaluateCleanPlateAlpha(darkPlate, darkPlate, c, blueScreen: false, useCleanPlate: true, out _);
        expect(aBright <= 1e-4f && aDark <= 1e-4f, "exact clean-plate matches key to alpha 0 across bright and dim uneven screen zones");

        var shadowOnGreen = brightPlate * 0.55f;
        var aShadow = StudioKeyerPass.EvaluateCleanPlateAlpha(shadowOnGreen, brightPlate, c, blueScreen: false, useCleanPlate: true, out _);
        expect(aShadow < 0.2f, "a cast shadow on the clean plate (same chromaticity, lower luminance) recovers toward alpha 0");

        var fgRed = new Float3(0.85f, 0.15f, 0.12f);
        var fgSkin = new Float3(0.76f, 0.56f, 0.44f);
        var fgWhite = new Float3(0.88f, 0.88f, 0.88f);
        var aRed = StudioKeyerPass.EvaluateCleanPlateAlpha(fgRed, brightPlate, c, blueScreen: false, useCleanPlate: true, out _);
        var aSkin = StudioKeyerPass.EvaluateCleanPlateAlpha(fgSkin, brightPlate, c, blueScreen: false, useCleanPlate: true, out _);
        var aWhite = StudioKeyerPass.EvaluateCleanPlateAlpha(fgWhite, brightPlate, c, blueScreen: false, useCleanPlate: true, out _);
        expect(aRed >= 0.999f && aSkin >= 0.999f && aWhite >= 0.999f, "pure non-screen foreground colors (red, skin, white) keep alpha 1");

        // 50% linear edge mix between white foreground and clean plate -> exact alpha 0.5 under Vlahos excess ratio.
        var noShadowC = StudioKeyerConstants.From(settings with { ShadowTolerance = 0f }, 1920, 1080);
        var edge50 = fgWhite * 0.5f + brightPlate * 0.5f;
        var aEdge = StudioKeyerPass.EvaluateCleanPlateAlpha(edge50, brightPlate, noShadowC, blueScreen: false, useCleanPlate: true, out _);
        expect(MathF.Abs(aEdge - 0.5f) < 0.02f, "a 50% semi-transparent edge blend recovers alpha 0.5 within 0.02");

        // Blue-screen mode keys blue plate while keeping green foliage opaque.
        var bluePlate = new Float3(0.08f, 0.14f, 0.80f);
        var greenLeaf = new Float3(0.15f, 0.65f, 0.15f);
        var aBlueBg = StudioKeyerPass.EvaluateCleanPlateAlpha(bluePlate, bluePlate, c, blueScreen: true, useCleanPlate: true, out _);
        var aGreenFg = StudioKeyerPass.EvaluateCleanPlateAlpha(greenLeaf, bluePlate, c, blueScreen: true, useCleanPlate: true, out _);
        expect(aBlueBg <= 1e-4f && aGreenFg >= 0.999f, "blue-screen mode keys the blue plate to 0 while keeping green foreground at 1");

        // ClipBlack / ClipWhite shaping + AI neural matte blend.
        var shapedC = StudioKeyerConstants.From(StudioKeyerSettings.Default with { ClipBlack = 0.1f, ClipWhite = 0.9f, AiMatteBlend = 0.5f }, 1920, 1080);
        var crushed = StudioKeyerPass.ShapeMatte(0.05f, shapedC);
        var boosted = StudioKeyerPass.ShapeMatte(0.95f, shapedC);
        var blended = StudioKeyerPass.EvaluatePixel(fgWhite, brightPlate, null, aiMatte: 0.2f, shapedC,
            StudioKeyerFlags.CleanPlate | StudioKeyerFlags.AiMatte, StudioKeyerViewMode.AlphaMatte);
        expect(crushed == 0f && boosted == 1f && MathF.Abs(blended.X - 0.6f) < 1e-4f,
            "black/white matte clips crush low noise to 0, boost near-opaque to 1, and blend the AI neural matte weight");
    }

    // ----- keyer-60c-despill-luma -----

    private static void DespillLuminanceAndLightWrap(Action<bool, string> expect)
    {
        var preserve = StudioKeyerConstants.From(StudioKeyerSettings.Default with { DespillStrength = 1f, DespillBalance = 0f, LumaRestore = 1f, EdgeDespillBoost = 0f }, 1920, 1080);
        var noRestore = StudioKeyerConstants.From(StudioKeyerSettings.Default with { DespillStrength = 1f, DespillBalance = 0f, LumaRestore = 0f, EdgeDespillBoost = 0f }, 1920, 1080);

        // Heavy green spill on neutral gray.
        var spilledGray = new Float3(0.30f, 0.75f, 0.30f);
        var lumaBefore = StudioKeyerPass.Luma(spilledGray);
        var cleanPreserve = StudioKeyerPass.EvaluateDespill(spilledGray, alpha: 1f, preserve, blueScreen: false, out var spillAmount);
        var cleanDropped = StudioKeyerPass.EvaluateDespill(spilledGray, alpha: 1f, noRestore, blueScreen: false, out _);
        var lumaPreserved = StudioKeyerPass.Luma(cleanPreserve);
        var lumaDropped = StudioKeyerPass.Luma(cleanDropped);

        expect(spillAmount > 0.44f && MathF.Abs(cleanPreserve.Y - cleanPreserve.X) < 1e-4f && MathF.Abs(cleanPreserve.Y - cleanPreserve.Z) < 1e-4f,
            "neutral gray with heavy green spill despills to neutral gray with zero green excess");
        expect(MathF.Abs(lumaPreserved - lumaBefore) < 1e-4f && lumaBefore - lumaDropped > 0.25f,
            "LumaRestore=1 preserves exact Rec.709 luminance within 1e-4 while LumaRestore=0 drops luminance as expected");

        // Skin tone with green spill.
        var spilledSkin = new Float3(0.62f, 0.68f, 0.36f);
        var skinBefore = StudioKeyerPass.Luma(spilledSkin);
        var skinClean = StudioKeyerPass.EvaluateDespill(spilledSkin, alpha: 1f, preserve, blueScreen: false, out _);
        expect(skinClean.Y <= MathF.Max(skinClean.X, skinClean.Z) + 1e-5f && skinClean.X > skinClean.Z && MathF.Abs(StudioKeyerPass.Luma(skinClean) - skinBefore) < 1e-4f,
            "green-spilled skin tone removes spill, keeps warm hue, and preserves Rec.709 luminance within 1e-4");

        // Blue-screen spill + Stage-2 luma-neutral tint bias.
        var spilledBlue = new Float3(0.35f, 0.35f, 0.72f);
        var blueBefore = StudioKeyerPass.Luma(spilledBlue);
        var tintedC = StudioKeyerConstants.From(StudioKeyerSettings.Default with { BlueScreen = true, DespillStrength = 1f, DespillBalance = 0f, LumaRestore = 1f, DespillTint = 0.5f, EdgeDespillBoost = 0f }, 1920, 1080);
        var blueClean = StudioKeyerPass.EvaluateDespill(spilledBlue, alpha: 1f, tintedC, blueScreen: true, out _);
        expect(blueClean.Z <= MathF.Max(blueClean.X, blueClean.Y) + 0.02f && MathF.Abs(StudioKeyerPass.Luma(blueClean) - blueBefore) < 1e-4f,
            "blue-screen despill with Stage-2 tint bias removes blue spill and preserves Rec.709 luminance within 1e-4");

        // Edge light-wrap affects semi-transparent edge pixels while leaving opaque interior untouched.
        var wrapSettings = StudioKeyerSettings.Default with { ClipBlack = 0f, ClipWhite = 1f, LightWrapIntensity = 0.6f, LightWrapLumaBias = 0f, ShadowTolerance = 0f };
        var wrapC = StudioKeyerConstants.From(wrapSettings, 1920, 1080);
        var plate = new Float3(0.05f, 0.80f, 0.05f);
        var fgDark = new Float3(0.20f, 0.20f, 0.20f);
        var brightBg = new Float3(0.95f, 0.85f, 0.70f);
        var flags = StudioKeyerFlags.CleanPlate | StudioKeyerFlags.HasBackground | StudioKeyerFlags.LightWrap;

        var interiorNoWrap = StudioKeyerPass.EvaluatePixel(fgDark, plate, brightBg, null, wrapC, StudioKeyerFlags.CleanPlate | StudioKeyerFlags.HasBackground, StudioKeyerViewMode.Composite);
        var interiorWrapped = StudioKeyerPass.EvaluatePixel(fgDark, plate, brightBg, null, wrapC, flags, StudioKeyerViewMode.Composite, lightWrapBgBlur: brightBg, neighborAlpha: 1f);
        var edgeMixed = fgDark * 0.5f + plate * 0.5f;
        var edgeNoWrap = StudioKeyerPass.EvaluatePixel(edgeMixed, plate, brightBg, null, wrapC, StudioKeyerFlags.CleanPlate | StudioKeyerFlags.HasBackground, StudioKeyerViewMode.Composite);
        var edgeWrapped = StudioKeyerPass.EvaluatePixel(edgeMixed, plate, brightBg, null, wrapC, flags, StudioKeyerViewMode.Composite, lightWrapBgBlur: brightBg, neighborAlpha: 0.2f);
        expect((interiorWrapped - interiorNoWrap).Length() < 1e-5f && edgeWrapped.X > edgeNoWrap.X + 0.04f,
            "background edge light-wrap brightens semi-transparent foreground edges toward the background while leaving opaque interiors untouched");
    }

    // ----- keyer-60c-4up-layout-and-gpu -----

    private static void Quad4UpLayoutAndGpu(Action<bool, string> expect)
    {
        // Verify exact partition on both even (1920x1080) and odd (1281x721) dimensions.
        foreach (var (w, h, div) in new[] { (1920, 1080, 1), (1281, 721, 1), (96, 64, 2) })
        {
            var layout = StudioKeyerQuadLayout.Compute(w, h, div);
            var area = layout.Composite.Width * layout.Composite.Height
                + layout.AlphaMatte.Width * layout.AlphaMatte.Height
                + layout.DespillOnly.Width * layout.DespillOnly.Height
                + layout.EdgeSpillHeatmap.Width * layout.EdgeSpillHeatmap.Height;
            var dividerPixels = div * w + div * h - div * div;
            var okPartition = area + dividerPixels == w * h
                && layout.Composite.View == StudioKeyerViewMode.Composite
                && layout.AlphaMatte.View == StudioKeyerViewMode.AlphaMatte
                && layout.DespillOnly.View == StudioKeyerViewMode.DespillOnly
                && layout.EdgeSpillHeatmap.View == StudioKeyerViewMode.EdgeSpillHeatmap;
            expect(okPartition, string.Create(CultureInfo.InvariantCulture, $"4-Up layout {w}x{h} (div {div}px) partitions all pixels into Composite|Matte|Despill|Heatmap plus dividers"));
        }

        var odd = StudioKeyerQuadLayout.Compute(1281, 721, 1);
        var mappedTL = odd.TryMapPixel(0, 0, out var vTL, out var u0, out var v0);
        var mappedTR = odd.TryMapPixel(odd.AlphaMatte.X, 0, out var vTR, out _, out _);
        var mappedBL = odd.TryMapPixel(0, odd.DespillOnly.Y, out var vBL, out _, out _);
        var mappedBR = odd.TryMapPixel(odd.EdgeSpillHeatmap.X, odd.EdgeSpillHeatmap.Y, out var vBR, out _, out _);
        var mappedDiv = odd.TryMapPixel(odd.Composite.Width, 10, out _, out _, out _);
        expect(mappedTL && vTL == StudioKeyerViewMode.Composite && u0 > 0f && u0 < 0.01f && v0 > 0f && v0 < 0.01f
            && mappedTR && vTR == StudioKeyerViewMode.AlphaMatte
            && mappedBL && vBL == StudioKeyerViewMode.DespillOnly
            && mappedBR && vBR == StudioKeyerViewMode.EdgeSpillHeatmap
            && !mappedDiv,
            "4-Up TryMapPixel maps all four quadrants accurately and rejects crosshair divider pixels");

        // Real D3D12 WARP GPU execution + CPU parity check for CSStudioKeyer and CSStudioKeyer4Up.
        OnWarp(expect, gpu =>
        {
            var (fgPixels, platePixels, bgPixels) = BuildSyntheticScene(GpuW, GpuH);
            var settings = StudioKeyerSettings.Default with
            {
                ClipBlack = 0.05f,
                ClipWhite = 0.95f,
                LightWrapIntensity = 0f,
                DividerPx = 2,
                ViewMode = StudioKeyerViewMode.Composite,
            };
            var c = StudioKeyerConstants.From(settings, GpuW, GpuH);
            var flags = StudioKeyerFlags.CleanPlate | StudioKeyerFlags.HasBackground;

            var gotSingle = RunGpuKeyer(gpu, settings, fgPixels, platePixels, bgPixels, expect);
            if (gotSingle is null)
                return;

            var worstSingle = 0.0;
            for (var y = 0; y < GpuH; y++)
            {
                for (var x = 0; x < GpuW; x++)
                {
                    var idx = y * GpuW + x;
                    var expected = StudioKeyerPass.EvaluatePixel(To3(fgPixels[idx]), To3(platePixels[idx]), To3(bgPixels[idx]), null, c, flags, StudioKeyerViewMode.Composite, x, y);
                    worstSingle = Math.Max(worstSingle, MaxDiff(gotSingle[idx], expected));
                }
            }

            expect(worstSingle <= 5e-3, "CSStudioKeyer on D3D12 WARP matches StudioKeyerPass CPU reference within 0.005" + (worstSingle <= 5e-3 ? "" : $" (worst {worstSingle:0.#####})"));

            var quadSettings = settings with { ViewMode = StudioKeyerViewMode.Quad4Up };
            var gotQuad = RunGpuKeyer(gpu, quadSettings, fgPixels, platePixels, bgPixels, expect);
            if (gotQuad is null)
                return;

            var quadLayout = StudioKeyerQuadLayout.Compute(GpuW, GpuH, quadSettings.DividerPx);
            var dividerOk = true;
            var worstQuad = 0.0;
            for (var y = 0; y < GpuH; y++)
            {
                for (var x = 0; x < GpuW; x++)
                {
                    var got = gotQuad[y * GpuW + x];
                    if (quadLayout.IsDivider(x, y))
                    {
                        if (MaxDiff(got, quadSettings.DividerColor) > 5e-3)
                            dividerOk = false;
                        continue;
                    }

                    quadLayout.TryMapPixel(x, y, out var view, out var u, out var v);
                    var sx = Math.Clamp((int)(u * GpuW), 0, GpuW - 1);
                    var sy = Math.Clamp((int)(v * GpuH), 0, GpuH - 1);
                    // Skip 1px transition boundaries between synthetic bands where linear filtering blends adjacent regions.
                    if (sx % 24 is 0 or 23 || sy is 31 or 32)
                        continue;
                    var srcIdx = sy * GpuW + sx;
                    var expected = StudioKeyerPass.EvaluatePixel(To3(fgPixels[srcIdx]), To3(platePixels[srcIdx]), To3(bgPixels[srcIdx]), null, c, flags, view, x, y);
                    worstQuad = Math.Max(worstQuad, MaxDiff(got, expected));
                }
            }

            expect(dividerOk, "CSStudioKeyer4Up renders exact crosshair divider pixels between the four quadrants");
            expect(worstQuad <= 5e-3, "CSStudioKeyer4Up matches Composite, AlphaMatte, DespillOnly, and EdgeSpillHeatmap CPU references within 0.005" + (worstQuad <= 5e-3 ? "" : $" (worst {worstQuad:0.#####})"));
        });
    }

    // ----- keyer-60c-corridorkey-gate -----

    private static void CorridorKeyBuildGate(Action<bool, string> expect)
    {
        var root = SourceProbe.Root;
        var commonProps = File.ReadAllText(Path.Combine(root, "build", "HandPeg.Common.props"));
        var appCsproj = File.ReadAllText(Path.Combine(root, "HandPegApp.csproj"));
        var workerCsproj = File.ReadAllText(Path.Combine(root, "tools", "AiWorker", "HandPegAiWorker.csproj"));

        expect(commonProps.Contains("<IncludeCorridorKey Condition=\"'$(IncludeCorridorKey)' == '' and ('$(Configuration)' == 'Debug' or '$(Configuration)' == 'Preview' or '$(PreviewBuild)' == 'true')\">true</IncludeCorridorKey>", StringComparison.Ordinal)
            && commonProps.Contains("<IncludeCorridorKey Condition=\"'$(IncludeCorridorKey)' == ''\">false</IncludeCorridorKey>", StringComparison.Ordinal)
            && commonProps.Contains("<DefineConstants Condition=\"'$(IncludeCorridorKey)' == 'true'\">$(DefineConstants);INCLUDE_CORRIDORKEY</DefineConstants>", StringComparison.Ordinal),
            "build/HandPeg.Common.props defaults IncludeCorridorKey=true in Debug/Preview, false in public Release, and defines INCLUDE_CORRIDORKEY only when true");

        expect(appCsproj.Contains("<Compile Remove=\"src\\Compositor\\CorridorKey\\**\" Condition=\"'$(IncludeCorridorKey)' != 'true'\" />", StringComparison.Ordinal)
            && workerCsproj.Contains("<Compile Remove=\"CorridorKeyHandler.cs\" />", StringComparison.Ordinal)
            && workerCsproj.Contains("Condition=\"'$(IncludeCorridorKey)' != 'true'\"", StringComparison.Ordinal),
            "HandPegApp.csproj and HandPegAiWorker.csproj exclude CorridorKey sources whenever IncludeCorridorKey != true");

        var engineFile = Path.Combine(root, "src", "Compositor", "CorridorKey", "CorridorKeyEngine.cs");
        var handlerFile = Path.Combine(root, "tools", "AiWorker", "CorridorKeyHandler.cs");
        expect(IsFullyWrappedInCorridorKeyGuard(engineFile) && IsFullyWrappedInCorridorKeyGuard(handlerFile),
            "CorridorKeyEngine.cs and CorridorKeyHandler.cs are completely wrapped in #if INCLUDE_CORRIDORKEY ... #endif");

        // Zero unguarded CorridorKey references anywhere else under src/.
        var leaked = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "CorridorKey" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            var ext = Path.GetExtension(file);
            if (!ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".xaml", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".hlsl", StringComparison.OrdinalIgnoreCase))
                continue;
            var text = File.ReadAllText(file);
            if (text.Contains("CorridorKey", StringComparison.OrdinalIgnoreCase))
                leaked.Add(Path.GetRelativePath(root, file));
        }

        expect(leaked.Count == 0, "no unguarded CorridorKey UI, download, shader, or branding hook leaks into other src/ files" + (leaked.Count == 0 ? "" : ": " + string.Join(", ", leaked)));

        // Verify the compiled HandPeg assembly matches the active INCLUDE_CORRIDORKEY compilation gate.
        var corridorTypes = typeof(StudioKeyerPass).Assembly.GetTypes()
            .Where(t => (t.FullName ?? t.Name).Contains("CorridorKey", StringComparison.OrdinalIgnoreCase))
            .ToList();
#if INCLUDE_CORRIDORKEY
        var linearRoundTrip = MathF.Abs(HandPegApp.Compositor.CorridorKey.CorridorKeyEngine.LinearToSrgb(
            HandPegApp.Compositor.CorridorKey.CorridorKeyEngine.SrgbToLinear(0.42f)) - 0.42f) < 1e-5f;
        var fallback = HandPegApp.Compositor.CorridorKey.CorridorKeyEngine.EvaluateOpticalFallback(
            [12, 210, 20, 220, 40, 40], [12, 210, 20, 12, 210, 20], 2, 1, StudioKeyerSettings.Default);
        var gateMatches = corridorTypes.Count > 0 && linearRoundTrip && fallback.UsedFallback && fallback.AlphaMatte[0] < 10 && fallback.AlphaMatte[1] > 245;
#else
        var gateMatches = corridorTypes.Count == 0;
#endif
        expect(gateMatches, "loaded HandPeg assembly enforces the IncludeCorridorKey compile gate (present when enabled, zero types when disabled)");
    }

    private static bool IsFullyWrappedInCorridorKeyGuard(string path)
    {
        if (!File.Exists(path))
            return false;
        var lines = File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        return lines.Length >= 3 && lines[0] == "#if INCLUDE_CORRIDORKEY" && lines[^1] == "#endif";
    }

    // ----- D3D12 WARP helpers -----

    private static void OnWarp(Action<bool, string> expect, Action<Dx12Device> body)
    {
        Dx12Device gpu;
        try
        {
            gpu = Dx12Device.Create(new Dx12DeviceOptions
            {
                ForceWarp = true,
                AllowWarp = true,
                PipelineCacheFolder = Path.Combine(Path.GetTempPath(), "HandPeg.Golden.D3D12", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)),
            });
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            expect(false, "a D3D12 WARP device: " + ex.Message);
            return;
        }

        using (gpu)
            body(gpu);
    }

    private static (Float4[] Fg, Float4[] Plate, Float4[] Bg) BuildSyntheticScene(int w, int h)
    {
        var fg = new Float4[w * h];
        var plate = new Float4[w * h];
        var bg = new Float4[w * h];

        var pBright = new Float4(0.06f, 0.80f, 0.10f, 1f);
        var pDim = new Float4(0.04f, 0.50f, 0.06f, 1f);
        var fgRed = new Float4(0.82f, 0.16f, 0.14f, 1f);
        var fgSpill = new Float4(0.32f, 0.68f, 0.32f, 1f);
        var fgEdge = new Float4(0.47f, 0.84f, 0.49f, 1f);
        var bgCol = new Float4(0.18f, 0.34f, 0.64f, 1f);

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = y * w + x;
                var pl = y < h / 2 ? pBright : pDim;
                plate[idx] = pl;
                bg[idx] = bgCol;
                fg[idx] = (x / 24) switch
                {
                    0 => pl,
                    1 => fgEdge,
                    2 => fgRed,
                    _ => fgSpill,
                };
            }
        }

        return (fg, plate, bg);
    }

    private static Float4[]? RunGpuKeyer(Dx12Device gpu, StudioKeyerSettings settings, Float4[] fgPixels, Float4[] platePixels, Float4[] bgPixels, Action<bool, string> expect)
    {
        using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden studio keyer");
        gpu.Transient.BeginFrame();
        list.Begin();
        using var fg = Upload(gpu, list, GpuW, GpuH, fgPixels, "keyer fg");
        using var plate = Upload(gpu, list, GpuW, GpuH, platePixels, "keyer plate");
        using var bg = Upload(gpu, list, GpuW, GpuH, bgPixels, "keyer bg");
        using var output = Dx12Texture.Create(gpu, GpuW, GpuH, Half4, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.UnorderedAccess, "keyer out");

        if (!StudioKeyerPass.Dispatch(gpu, list, settings, fg.Srv, output.Uav, GpuW, GpuH, plate.Srv, bg.Srv))
        {
            expect(false, "StudioKeyerPass.Dispatch succeeded");
            return null;
        }

        output.Use(list, Dx12Usage.CopySource);
        var (footprint, total) = output.Footprint();
        Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(total), D3D12.StateCopyDest, null, out var readback), "readback");
        try
        {
            output.CopyTo(list, readback);
            var done = list.Submit();
            gpu.Upload.EndFrame(done);
            gpu.Descriptors.EndFrame(done);
            if (!gpu.Graphics.Fence.Wait(done, 10000))
            {
                expect(false, "StudioKeyerPass GPU frame completed");
                return null;
            }

            var resource = new D3D12ResourceRef(readback);
            Com.Check(resource.Map(writeOnly: false, out var mapped), "Map");
            try
            {
                var result = new Float4[GpuW * GpuH];
                for (var y = 0; y < GpuH; y++)
                {
                    var row = (Half*)((byte*)mapped + footprint.Offset + (ulong)y * footprint.RowPitch);
                    for (var x = 0; x < GpuW; x++)
                        result[y * GpuW + x] = new Float4((float)row[4 * x], (float)row[4 * x + 1], (float)row[4 * x + 2], (float)row[4 * x + 3]);
                }

                return result;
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

    private static Dx12Texture Upload(Dx12Device gpu, Dx12CommandList list, int w, int h, Float4[] pixels, string name)
    {
        var texture = Dx12Texture.Create(gpu, w, h, Half4, D3D12.ResourceFlagNone, Dx12Usage.CopyDest, name);
        var (footprint, total) = texture.Footprint();
        var slice = gpu.Upload.Allocate(total, D3D12.TexturePlacementAlignment);
        for (var y = 0; y < h; y++)
        {
            var row = (Half*)(slice.Cpu + footprint.Offset + (ulong)y * footprint.RowPitch);
            for (var x = 0; x < w; x++)
            {
                var p = pixels[y * w + x];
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

    private static Float3 To3(Float4 v) => new(v.X, v.Y, v.Z);

    private static double MaxDiff(Float4 a, Float4 b) =>
        Math.Max(Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)), Math.Max(Math.Abs(a.Z - b.Z), Math.Abs(a.W - b.W)));
}
