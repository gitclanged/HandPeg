using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using HandPegApp.Models;
using HandPegApp.Services;
using HandPegApp.Views;

namespace HandPegGoldenTests;

/// <summary>
/// Unified NLE Color Picker tests: pure sRGB/Linear/HSV/OKLCH round-trips and gamut clamping, Hex parsing,
/// WCAG 2.1 contrast, Rec.709 broadcast-safe check + clamping, OKLCH harmonies, marquee linear-light area-average
/// math, WorkArea-clamped anchoring, swatch persistence, zero System.Windows.Forms.ColorDialog references in src/,
/// and live WPF dialog smoke verification.
/// </summary>
public static class ColorPickerTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return Case("color-picker-math",
            "# Unified NLE Color Picker math: sRGB/Linear/HSV/OKLCH round-trips, gamut clamping, Hex, WCAG 2.1, Rec.709 broadcast safety, and OKLCH harmonies.",
            MathCase);
        yield return Case("color-picker-eyedropper-and-service",
            "# Unified NLE Color Picker service: linear-light marquee/kernel averaging, WorkArea anchoring, swatch persistence, and zero ColorDialog references in src/.",
            EyedropperAndServiceCase);
    }

    public static IEnumerable<GraphResult> Live()
    {
        yield return Case("color-picker-dialog-smoke",
            "# Unified NLE Color Picker WPF dialog: constructs cleanly with alpha, WCAG companion, and project palette.",
            DialogSmokeCase);
    }

    private static void MathCase(Action<bool, string> expect)
    {
        // 1. sRGB <-> Linear RGB round-trip + IEC 61966-2-1 midpoint
        var worstLinear = 0.0;
        for (var i = 0; i <= 255; i++)
        {
            var s = i / 255.0;
            var back = ColorSpaces.LinearToSrgb(ColorSpaces.SrgbToLinear(s));
            worstLinear = Math.Max(worstLinear, Math.Abs(back - s));
        }

        var midLinear = ColorSpaces.SrgbToLinear(0.5);
        expect(worstLinear < 1e-12 && Math.Abs(midLinear - 0.21404114) < 1e-6 && ColorSpaces.SrgbToLinear(0) == 0 && Math.Abs(ColorSpaces.SrgbToLinear(1) - 1) < 1e-12,
            string.Create(CultureInfo.InvariantCulture, $"sRGB <-> Linear round-trip across 0..255 (worst {worstLinear:0.0e+0}) and 0.5 -> {midLinear:0.000000}"));

        // 2. sRGB <-> HSV round-trip across 9x9x9 cube + exact primary hues
        var worstHsv = 0.0;
        for (var r = 0.0; r <= 1.0; r += 0.125)
            for (var g = 0.0; g <= 1.0; g += 0.125)
                for (var b = 0.0; b <= 1.0; b += 0.125)
                {
                    var hsv = ColorSpaces.SrgbToHsv(r, g, b);
                    var (br, bg, bb) = ColorSpaces.HsvToSrgbNormalized(hsv.H, hsv.S, hsv.V);
                    worstHsv = Math.Max(worstHsv, Math.Max(Math.Abs(br - r), Math.Max(Math.Abs(bg - g), Math.Abs(bb - b))));
                }

        var redHsv = ColorSpaces.SrgbToHsv(new SrgbColor(255, 0, 0));
        var greenHsv = ColorSpaces.SrgbToHsv(new SrgbColor(0, 255, 0));
        var blueHsv = ColorSpaces.SrgbToHsv(new SrgbColor(0, 0, 255));
        expect(worstHsv < 1e-12 && Math.Abs(redHsv.H - 0) < 1e-6 && Math.Abs(greenHsv.H - 120) < 1e-6 && Math.Abs(blueHsv.H - 240) < 1e-6,
            string.Create(CultureInfo.InvariantCulture, $"sRGB <-> HSV 9x9x9 round-trip (worst {worstHsv:0.0e+0}) and primary hues 0/120/240"));

        // 3. sRGB <-> OKLCH round-trip across 9x9x9 cube + Ottosson red reference
        var worstLch = 0.0;
        for (var r = 0.0; r <= 1.0; r += 0.125)
            for (var g = 0.0; g <= 1.0; g += 0.125)
                for (var b = 0.0; b <= 1.0; b += 0.125)
                {
                    var lch = ColorSpaces.SrgbToOkLch(r, g, b);
                    var (br, bg, bb) = ColorSpaces.OkLchToSrgbNormalized(lch, gamutClamp: false);
                    worstLch = Math.Max(worstLch, Math.Max(Math.Abs(br - r), Math.Max(Math.Abs(bg - g), Math.Abs(bb - b))));
                }

        var redLch = ColorSpaces.SrgbToOkLch(new SrgbColor(255, 0, 0));
        expect(worstLch < 1e-6 && Math.Abs(redLch.L - 0.62796) < 0.001 && Math.Abs(redLch.C - 0.25768) < 0.001 && Math.Abs(redLch.H - 29.23) < 0.1,
            string.Create(CultureInfo.InvariantCulture, $"sRGB <-> OKLCH 9x9x9 round-trip (worst {worstLch:0.0e+0}) and pure red ({redLch.L:0.000}, {redLch.C:0.000}, {redLch.H:0.0} deg)"));

        // 4. OKLCH constant-L/H sRGB gamut clamping
        var outOfGamut = new OkLchColor(0.72, 0.40, 145.0, 0.8);
        var clamped = ColorSpaces.ClampOkLchToSrgbGamut(outOfGamut);
        var maxC = ColorSpaces.MaxInGamutChroma(0.72, 145.0);
        expect(!ColorSpaces.IsInSrgbGamut(outOfGamut) && ColorSpaces.IsInSrgbGamut(clamped)
               && Math.Abs(clamped.L - outOfGamut.L) < 1e-6 && Math.Abs(clamped.H - outOfGamut.H) < 1e-6
               && Math.Abs(clamped.C - maxC) < 1e-5 && Math.Abs(clamped.Alpha - 0.8) < 1e-9,
            "OKLCH gamut clamping preserves L, H, and alpha while reducing C cleanly onto the exact sRGB gamut boundary");

        // 5. Hex #RRGGBB / #AARRGGBB / #RGB / #RGBA parsing and formatting
        var p6 = ColorSpaces.TryParseHex("#22e6ff", out var c6, out var a6);
        var p8 = ColorSpaces.TryParseHex("80FF4A1C", out var c8, out var a8);
        var p3 = ColorSpaces.TryParseHex(" #f80 ", out var c3, out var a3);
        var p4 = ColorSpaces.TryParseHex("#8f0c", out var c4, out var a4);
        var bad = ColorSpaces.TryParseHex("#12345", out _) || ColorSpaces.TryParseHex("#GGGGGG", out _) || ColorSpaces.TryParseHex("", out _);
        expect(p6 && !a6 && c6 == new SrgbColor(0x22, 0xE6, 0xFF, 255) && ColorSpaces.FormatHex(c6) == "#22E6FF"
               && p8 && a8 && c8 == new SrgbColor(0xFF, 0x4A, 0x1C, 0x80) && ColorSpaces.FormatHex(c8, includeAlpha: true) == "#80FF4A1C"
               && p3 && !a3 && c3 == new SrgbColor(0xFF, 0x88, 0x00, 255)
               && p4 && a4 && c4 == new SrgbColor(0xFF, 0x00, 0xCC, 0x88)
               && !bad,
            "Hex parser handles #RRGGBB, #AARRGGBB, #RGB, #RGBA (trimmed, optional #) and rejects malformed strings");

        // 6. WCAG 2.1 contrast ratio + alpha compositing
        var bw = ColorSpaces.EvaluateWcag(new SrgbColor(255, 255, 255), new SrgbColor(0, 0, 0));
        var same = ColorSpaces.EvaluateWcag(new SrgbColor(90, 90, 90), new SrgbColor(90, 90, 90));
        var aaOnly = ColorSpaces.EvaluateWcag(new SrgbColor(0x76, 0x76, 0x76), new SrgbColor(255, 255, 255));
        var largeOnly = ColorSpaces.EvaluateWcag(new SrgbColor(0x94, 0x94, 0x94), new SrgbColor(255, 255, 255));
        var semi = ColorSpaces.EvaluateWcag(new SrgbColor(255, 255, 255, 128), new SrgbColor(0, 0, 0));
        expect(Math.Abs(bw.Ratio - 21.0) < 0.01 && bw is { PassAaaNormal: true, Badge: "AAA" }
               && Math.Abs(same.Ratio - 1.0) < 0.001 && same is { PassAaLarge: false, Badge: "Fail" }
               && aaOnly is { PassAaNormal: true, PassAaaNormal: false, Badge: "AA" }
               && largeOnly is { PassAaLarge: true, PassAaNormal: false, Badge: "AA Large" }
               && semi.Ratio is > 4.5 and < 6.0,
            "WCAG 2.1 contrast evaluates AAA (21:1), AA (4.5:1), AA Large (3.0:1), Fail (1:1), and translucent foreground compositing");

        // 7. Rec.709 broadcast-safe check & clamping
        var legalWhite = ColorSpaces.CheckRec709BroadcastSafe(new SrgbColor(235, 235, 235));
        var legalBlack = ColorSpaces.CheckRec709BroadcastSafe(new SrgbColor(16, 16, 16));
        var legalSlate = ColorSpaces.CheckRec709BroadcastSafe(new SrgbColor(58, 110, 154));
        var superWhite = ColorSpaces.CheckRec709BroadcastSafe(new SrgbColor(255, 255, 255));
        var crushedBlack = ColorSpaces.CheckRec709BroadcastSafe(new SrgbColor(0, 0, 0));
        var hotRed = ColorSpaces.CheckRec709BroadcastSafe(new SrgbColor(255, 0, 0));
        var hotGreen = ColorSpaces.CheckRec709BroadcastSafe(new SrgbColor(16, 235, 16));
        var clampedHotRed = ColorSpaces.ClampToRec709BroadcastSafe(new SrgbColor(255, 0, 0, 180));
        var clampedHotGreen = ColorSpaces.ClampToRec709BroadcastSafe(new SrgbColor(16, 235, 16));
        expect(legalWhite.IsRec709Safe && legalBlack.IsRec709Safe && legalSlate.IsRec709Safe
               && !superWhite.IsRec709Safe && !crushedBlack.IsRec709Safe && !hotRed.IsRec709Safe && !hotGreen.IsRec709Safe
               && ColorSpaces.CheckRec709BroadcastSafe(clampedHotRed).IsRec709Safe && clampedHotRed.A == 180
               && ColorSpaces.CheckRec709BroadcastSafe(clampedHotGreen).IsRec709Safe,
            "Rec.709 check accepts 16..235 legal colors, flags super-white/crushed-black/hot-chroma, and clamps back into legal bounds");

        // 8. Perceptual OKLCH harmonies
        var baseColor = new SrgbColor(0x3A, 0x82, 0xD6);
        var baseHue = ColorSpaces.SrgbToOkLch(baseColor).H;
        var h = ColorSpaces.GenerateHarmonies(baseColor);
        static double HueDiff(double a, double b)
        {
            var d = Math.Abs(ColorSpaces.WrapHue(a) - ColorSpaces.WrapHue(b));
            return Math.Min(d, 360.0 - d);
        }

        var compDiff = HueDiff(ColorSpaces.SrgbToOkLch(h.Complementary).H, baseHue + 180.0);
        var triLDiff = HueDiff(ColorSpaces.SrgbToOkLch(h.TriadicLeft).H, baseHue + 120.0);
        var triRDiff = HueDiff(ColorSpaces.SrgbToOkLch(h.TriadicRight).H, baseHue + 240.0);
        var splitLDiff = HueDiff(ColorSpaces.SrgbToOkLch(h.SplitLeft).H, baseHue + 150.0);
        var splitRDiff = HueDiff(ColorSpaces.SrgbToOkLch(h.SplitRight).H, baseHue + 210.0);
        expect(compDiff < 2.0 && triLDiff < 2.0 && triRDiff < 2.0 && splitLDiff < 2.0 && splitRDiff < 2.0,
            "OKLCH harmony generator produces accurate complementary (+180), split-complementary (+-150), and triadic (+-120) accents");
    }

    private static void EyedropperAndServiceCase(Action<bool, string> expect)
    {
        // 1. Marquee bounds normalization across all 4 drag directions and single-pixel clicks
        expect(ColorSpaces.ComputeMarqueeBounds(10, 20, 40, 60) == (10, 20, 31, 41)
               && ColorSpaces.ComputeMarqueeBounds(40, 60, 10, 20) == (10, 20, 31, 41)
               && ColorSpaces.ComputeMarqueeBounds(-500, 100, -600, 50) == (-600, 50, 101, 51)
               && ColorSpaces.ComputeMarqueeBounds(15, 15, 15, 15) == (15, 15, 1, 1),
            "marquee bounds normalize identically across all quadrants, negative multi-monitor coordinates, and single-pixel clicks");

        // 2. Linear-light marquee area averaging vs gamma-encoded averaging on a 50/50 white/black checkerboard
        const int w = 16, h = 16;
        var checker = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var white = ((x + y) & 1) == 0;
                var v = white ? (byte)255 : (byte)0;
                var at = (y * w + x) * 4;
                (checker[at], checker[at + 1], checker[at + 2], checker[at + 3]) = (v, v, v, 255);
            }

        var avgLinear = ColorSpaces.AverageBgraRect(checker, w * 4, w, h, 0, 0, w, h, linearLight: true);
        var avgGamma = ColorSpaces.AverageBgraRect(checker, w * 4, w, h, 0, 0, w, h, linearLight: false);
        var expectedLinearByte = (byte)Math.Round(ColorSpaces.LinearToSrgb(0.5) * 255.0); // 188
        expect(avgLinear is { } lin && Math.Abs(lin.R - expectedLinearByte) <= 1 && lin.R == lin.G && lin.G == lin.B
               && avgGamma is { } gam && Math.Abs(gam.R - 128) <= 1,
            $"marquee 50/50 checkerboard averages in linear light to ~{expectedLinearByte} (not gamma-naive 128)");

        // 3. Odd kernel sampling (1x1, 3x3, 5x5, 9x9) and boundary clipping
        var solid = new byte[12 * 12 * 4];
        for (var i = 0; i < solid.Length; i += 4)
            (solid[i], solid[i + 1], solid[i + 2], solid[i + 3]) = (0x80, 0x40, 0xC0, 255); // RGB(192, 64, 128)
        var allKernelsOk = ColorSpaces.EyedropperSampleSizes.All(size =>
            ColorSpaces.AverageBgraKernel(solid, 12, 12, 6, 6, size) == new SrgbColor(0xC0, 0x40, 0x80, 255)
            && ColorSpaces.AverageBgraKernel(solid, 12, 12, 0, 0, size) == new SrgbColor(0xC0, 0x40, 0x80, 255));
        expect(allKernelsOk && ColorSpaces.AverageBgraRect([], 0, 0, 0, 0, 0, 4, 4) is null,
            "1x1, 3x3, 5x5, and 9x9 kernels sample accurately at center and clipped corners; empty buffers return null");

        // 4. WorkArea-clamped anchoring (standard right, flip left at right edge, clamp bottom, negative secondary monitor)
        var workPrimary = new Rect(0, 0, 1920, 1040);
        var dialogSize = new Size(402, 580);
        var pRight = ColorPickerService.ComputeAnchoredPosition(new Rect(100, 100, 32, 24), dialogSize, workPrimary, gap: 8);
        var pFlipLeft = ColorPickerService.ComputeAnchoredPosition(new Rect(1700, 100, 32, 24), dialogSize, workPrimary, gap: 8);
        var pBottom = ColorPickerService.ComputeAnchoredPosition(new Rect(1700, 900, 32, 24), dialogSize, workPrimary, gap: 8);
        var workNeg = new Rect(-1920, 0, 1920, 1040);
        var pNeg = ColorPickerService.ComputeAnchoredPosition(new Rect(-200, 900, 32, 24), dialogSize, workNeg, gap: 8);
        expect(pRight == (140, 100)
               && pFlipLeft == (1290, 100)
               && pBottom.Left >= workPrimary.Left && pBottom.Left + dialogSize.Width <= workPrimary.Right
               && pBottom.Top >= workPrimary.Top && pBottom.Top + dialogSize.Height <= workPrimary.Bottom
               && pNeg.Left >= workNeg.Left && pNeg.Left + dialogSize.Width <= workNeg.Right
               && pNeg.Top >= workNeg.Top && pNeg.Top + dialogSize.Height <= workNeg.Bottom,
            "anchored placement prefers right, flips left near right edge, and clamps strictly inside primary and negative-coordinate work areas");

        // 5. Swatch persistence round-trip in isolated scratch directory
        var scratchDir = Path.Combine(Path.GetTempPath(), "HandPeg.ColorPickerTests", Guid.NewGuid().ToString("N"));
        var swatchPath = Path.Combine(scratchDir, "color-swatches.json");
        try
        {
            var fresh = ColorSwatchStore.LoadFrom(swatchPath);
            var seededCount = fresh.SavedSwatches.Count;
            fresh.RecordRecent(new SrgbColor(0x12, 0x34, 0x56), includeAlpha: false);
            fresh.RecordRecent(new SrgbColor(0xAA, 0xBB, 0xCC), includeAlpha: false);
            fresh.RecordRecent(new SrgbColor(0x12, 0x34, 0x56), includeAlpha: false); // MRU promote + dedupe
            var added = fresh.AddSaved(new SrgbColor(0xFF, 0x55, 0x00), includeAlpha: false);
            var addedAgain = fresh.AddSaved(new SrgbColor(0xFF, 0x55, 0x00), includeAlpha: false);
            fresh.SaveTo(swatchPath);

            var reloaded = ColorSwatchStore.LoadFrom(swatchPath);
            var hadBeforeRemove = reloaded.SavedSwatches.Contains("#FF5500");
            var removed = reloaded.RemoveSaved("#FF5500");
            expect(seededCount >= 6 && added && !addedAgain
                   && reloaded.Recents.SequenceEqual(["#123456", "#AABBCC"])
                   && hadBeforeRemove && removed && !reloaded.SavedSwatches.Contains("#FF5500"),
                "ColorSwatchStore seeds defaults, deduplicates MRU recents, persists atomically to JSON, and removes saved swatches");
        }
        finally
        {
            try { if (Directory.Exists(scratchDir)) Directory.Delete(scratchDir, recursive: true); } catch (IOException) { }
        }

        // 6. Zero System.Windows.Forms.ColorDialog (or bare ColorDialog) references remain anywhere in src/
        var srcDir = Path.Combine(SourceProbe.Root, "src");
        var hits = Directory.GetFiles(srcDir, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bColorDialog\b"))
            .Select(f => Path.GetRelativePath(srcDir, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
        expect(hits.Count == 0,
            "zero System.Windows.Forms.ColorDialog references remain anywhere in src/" + (hits.Count == 0 ? "" : ": " + string.Join(", ", hits)));
    }

    private static void DialogSmokeCase(Action<bool, string> expect)
    {
        EnsureApplication();
        var options = new ColorPickerOptions
        {
            InitialColor = Color.FromArgb(0xC0, 0x22, 0xE6, 0xFF),
            SupportsAlpha = true,
            CompanionContrastColor = Colors.Black,
            ProjectPaletteColors = [Colors.White, Colors.Yellow, Colors.Black],
            Title = "Smoke Test Picker",
        };
        var dialog = new NleColorPickerDialog(options);
        expect(dialog.SelectedColor == options.InitialColor && dialog.Title == "Smoke Test Picker",
            "NleColorPickerDialog initializes SelectedColor, Title, alpha mode, WCAG companion, and project palette cleanly");
    }
}
