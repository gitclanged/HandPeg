using System.Globalization;

namespace HandPegApp.Models;

/// <summary>Display-referred 8-bit sRGB color with alpha (pure model type; zero WPF dependency).</summary>
public readonly record struct SrgbColor(byte R, byte G, byte B, byte A = 255)
{
    public double Rn => R / 255.0;
    public double Gn => G / 255.0;
    public double Bn => B / 255.0;
    public double An => A / 255.0;

    public static SrgbColor FromNormalized(double r, double g, double b, double a = 1.0) => new(
        ToByte(r), ToByte(g), ToByte(b), ToByte(a));

    private static byte ToByte(double v) =>
        (byte)Math.Clamp((int)Math.Round((double.IsFinite(v) ? v : 0.0) * 255.0), 0, 255);
}

/// <summary>Linear-light RGB (IEC 61966-2-1 scene/display linear 0..1, unclamped for gamut math).</summary>
public readonly record struct LinearRgb(double R, double G, double B, double A = 1.0);

/// <summary>HSV cylindrical color (H in [0, 360), S in [0, 1], V in [0, 1], A in [0, 1]).</summary>
public readonly record struct HsvColor(double H, double S, double V, double A = 1.0);

/// <summary>Perceptual Oklab color (L in [0, 1], opponent axes a/b, Alpha in [0, 1]).</summary>
public readonly record struct OkLabColor(double L, double A, double B, double Alpha = 1.0);

/// <summary>Perceptual OKLCH polar color (L in [0, 1], C >= 0, H in [0, 360), Alpha in [0, 1]).</summary>
public readonly record struct OkLchColor(double L, double C, double H, double Alpha = 1.0);

/// <summary>Perceptual OKLCH harmony set derived from a base color.</summary>
public readonly record struct ColorHarmony(
    SrgbColor Complementary,
    SrgbColor SplitLeft,
    SrgbColor SplitRight,
    SrgbColor TriadicLeft,
    SrgbColor TriadicRight);

/// <summary>WCAG 2.1 contrast evaluation between a foreground color and a companion background.</summary>
public readonly record struct WcagContrast(
    double Ratio,
    bool PassAaLarge,
    bool PassAaNormal,
    bool PassAaaLarge,
    bool PassAaaNormal,
    string Badge);

/// <summary>ITU-R BT.709 / EBU R103 studio broadcast-safety analysis.</summary>
public readonly record struct BroadcastSafety(
    bool IsRec709Safe,
    double Y709,
    double Cb709,
    double Cr709,
    double ChromaMagnitude,
    string Reason);

/// <summary>
/// Pure color-math engine for HandPeg's unified NLE color picker: sRGB &lt;-&gt; Linear RGB, HSV, perceptual Oklab/OKLCH with
/// constant-L/H sRGB gamut clamping, Hex #RRGGBB/#AARRGGBB parsing, WCAG 2.1 contrast ratio, Rec.709 broadcast-safe check,
/// perceptual harmony generator, and linear-light eyedropper area-averaging. Zero UI/WPF dependencies (ModelSeamTests).
/// </summary>
public static class ColorSpaces
{
    /// <summary>Rec.709 luma coefficients (matches ColorGradeMath).</summary>
    public const double LumaR = 0.2126, LumaG = 0.7152, LumaB = 0.0722;

    /// <summary>Supported square point-sample kernels for the screen eyedropper.</summary>
    public static readonly int[] EyedropperSampleSizes = [1, 3, 5, 9];

    /// <summary>Studio-legal 8-bit Rec.709 RGB floor and ceiling (16..235 / 255) and maximum safe chroma vector.</summary>
    public const byte Rec709MinCode = 16, Rec709MaxCode = 235;
    public const double Rec709MaxChroma = 0.45;

    // Lazy sRGB-byte -> linear LUT (256 entries, ~2 KB) for allocation-free area averaging at 60 Hz.
    private static readonly double[] SrgbByteToLinearLut = BuildLinearLut();

    private static double[] BuildLinearLut()
    {
        var lut = new double[256];
        for (var i = 0; i < 256; i++)
            lut[i] = SrgbToLinear(i / 255.0);
        return lut;
    }

    // ----- sRGB <-> Linear RGB (IEC 61966-2-1) -----

    /// <summary>Decodes one display sRGB channel (0..1) into linear light.</summary>
    public static double SrgbToLinear(double c)
    {
        if (!double.IsFinite(c))
            return 0.0;
        if (c < 0.0)
            return -SrgbToLinear(-c);
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    /// <summary>Encodes one linear-light channel into display sRGB.</summary>
    public static double LinearToSrgb(double c)
    {
        if (!double.IsFinite(c))
            return 0.0;
        if (c < 0.0)
            return -LinearToSrgb(-c);
        return c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055;
    }

    public static LinearRgb SrgbToLinear(SrgbColor c) => new(
        SrgbByteToLinearLut[c.R], SrgbByteToLinearLut[c.G], SrgbByteToLinearLut[c.B], c.An);

    public static LinearRgb SrgbToLinear(double r, double g, double b, double a = 1.0) => new(
        SrgbToLinear(r), SrgbToLinear(g), SrgbToLinear(b), Clamp01(a));

    public static SrgbColor LinearToSrgb(LinearRgb lin) => SrgbColor.FromNormalized(
        Clamp01(LinearToSrgb(Math.Max(0.0, lin.R))),
        Clamp01(LinearToSrgb(Math.Max(0.0, lin.G))),
        Clamp01(LinearToSrgb(Math.Max(0.0, lin.B))),
        Clamp01(lin.A));

    // ----- sRGB <-> HSV -----

    public static HsvColor SrgbToHsv(SrgbColor c) => SrgbToHsv(c.Rn, c.Gn, c.Bn, c.An);

    public static HsvColor SrgbToHsv(double r, double g, double b, double a = 1.0)
    {
        r = Clamp01(r);
        g = Clamp01(g);
        b = Clamp01(b);
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var s = max > 1e-12 ? delta / max : 0.0;
        double h;
        if (delta <= 1e-12)
        {
            h = 0.0;
        }
        else if (max == r)
        {
            h = 60.0 * (((g - b) / delta) % 6.0);
        }
        else if (max == g)
        {
            h = 60.0 * ((b - r) / delta + 2.0);
        }
        else
        {
            h = 60.0 * ((r - g) / delta + 4.0);
        }

        return new HsvColor(WrapHue(h), s, max, Clamp01(a));
    }

    public static (double R, double G, double B) HsvToSrgbNormalized(double h, double s, double v)
    {
        h = WrapHue(h);
        s = Clamp01(s);
        v = Clamp01(v);
        var c = v * s;
        var sector = h / 60.0;
        var x = c * (1.0 - Math.Abs(sector % 2.0 - 1.0));
        var m = v - c;
        var (r1, g1, b1) = sector switch
        {
            < 1.0 => (c, x, 0.0),
            < 2.0 => (x, c, 0.0),
            < 3.0 => (0.0, c, x),
            < 4.0 => (0.0, x, c),
            < 5.0 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return (Clamp01(r1 + m), Clamp01(g1 + m), Clamp01(b1 + m));
    }

    public static SrgbColor HsvToSrgb(HsvColor hsv)
    {
        var (r, g, b) = HsvToSrgbNormalized(hsv.H, hsv.S, hsv.V);
        return SrgbColor.FromNormalized(r, g, b, hsv.A);
    }

    // ----- Linear RGB <-> Oklab <-> OKLCH (Ottosson) -----

    public static OkLabColor LinearToOkLab(LinearRgb lin)
    {
        var l = Math.Cbrt(0.4122214708 * lin.R + 0.5363325363 * lin.G + 0.0514459929 * lin.B);
        var m = Math.Cbrt(0.2119034982 * lin.R + 0.6806995451 * lin.G + 0.1073969566 * lin.B);
        var s = Math.Cbrt(0.0883024619 * lin.R + 0.2817188376 * lin.G + 0.6299787005 * lin.B);
        return new OkLabColor(
            0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
            1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
            0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s,
            Clamp01(lin.A));
    }

    public static LinearRgb OkLabToLinear(OkLabColor lab)
    {
        var l = Cube(lab.L + 0.3963377774 * lab.A + 0.2158037573 * lab.B);
        var m = Cube(lab.L - 0.1055613458 * lab.A - 0.0638541728 * lab.B);
        var s = Cube(lab.L - 0.0894841775 * lab.A - 1.2914855480 * lab.B);
        return new LinearRgb(
            4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
            -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
            -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s,
            Clamp01(lab.Alpha));

        static double Cube(double x) => x * x * x;
    }

    public static OkLchColor OkLabToOkLch(OkLabColor lab)
    {
        var c = Math.Sqrt(lab.A * lab.A + lab.B * lab.B);
        var h = c < 1e-7 ? 0.0 : WrapHue(Math.Atan2(lab.B, lab.A) * (180.0 / Math.PI));
        return new OkLchColor(lab.L, c, h, lab.Alpha);
    }

    public static OkLabColor OkLchToOkLab(OkLchColor lch)
    {
        var rad = WrapHue(lch.H) * (Math.PI / 180.0);
        var c = Math.Max(0.0, lch.C);
        return new OkLabColor(lch.L, c * Math.Cos(rad), c * Math.Sin(rad), Clamp01(lch.Alpha));
    }

    public static OkLabColor SrgbToOkLab(SrgbColor c) => LinearToOkLab(SrgbToLinear(c));

    public static OkLchColor SrgbToOkLch(SrgbColor c) => OkLabToOkLch(SrgbToOkLab(c));

    public static OkLchColor SrgbToOkLch(double r, double g, double b, double a = 1.0) =>
        OkLabToOkLch(LinearToOkLab(SrgbToLinear(r, g, b, a)));

    /// <summary>True when all linear RGB channels lie inside [0, 1] within numerical tolerance.</summary>
    public static bool IsInSrgbGamut(LinearRgb lin, double eps = 1e-6) =>
        lin.R >= -eps && lin.R <= 1.0 + eps &&
        lin.G >= -eps && lin.G <= 1.0 + eps &&
        lin.B >= -eps && lin.B <= 1.0 + eps;

    /// <summary>True when an OKLCH color lies inside the display sRGB gamut.</summary>
    public static bool IsInSrgbGamut(OkLchColor lch, double eps = 1e-6) =>
        lch.L >= -eps && lch.L <= 1.0 + eps && lch.C >= -eps && IsInSrgbGamut(OkLabToLinear(OkLchToOkLab(lch)), eps);

    /// <summary>
    /// Computes the maximum in-gamut sRGB chroma at perceptual lightness <paramref name="l"/> and hue <paramref name="h"/> (degrees).
    /// Constant-L/H binary search; exact to &lt; 1e-6 chroma units.
    /// </summary>
    public static double MaxInGamutChroma(double l, double h)
    {
        if (!double.IsFinite(l) || l <= 1e-7 || l >= 1.0 - 1e-7)
            return 0.0;

        var rad = WrapHue(h) * (Math.PI / 180.0);
        var (cosH, sinH) = (Math.Cos(rad), Math.Sin(rad));
        double lo = 0.0, hi = 0.40;
        for (var i = 0; i < 24; i++)
        {
            var mid = 0.5 * (lo + hi);
            var lin = OkLabToLinear(new OkLabColor(l, mid * cosH, mid * sinH));
            if (IsInSrgbGamut(lin, 0.0))
                lo = mid;
            else
                hi = mid;
        }

        return lo;
    }

    /// <summary>Clamps an OKLCH color into the sRGB gamut by preserving L and H and reducing chroma C when needed.</summary>
    public static OkLchColor ClampOkLchToSrgbGamut(OkLchColor lch)
    {
        var l = Clamp01(lch.L);
        var h = WrapHue(lch.H);
        var c = Math.Max(0.0, double.IsFinite(lch.C) ? lch.C : 0.0);
        var a = Clamp01(lch.Alpha);
        if (l <= 1e-7)
            return new OkLchColor(0.0, 0.0, h, a);
        if (l >= 1.0 - 1e-7)
            return new OkLchColor(1.0, 0.0, h, a);

        var candidate = new OkLchColor(l, c, h, a);
        if (IsInSrgbGamut(OkLabToLinear(OkLchToOkLab(candidate)), 1e-6))
            return candidate;

        var rad = h * (Math.PI / 180.0);
        var (cosH, sinH) = (Math.Cos(rad), Math.Sin(rad));
        double lo = 0.0, hi = Math.Min(c, 0.45);
        for (var i = 0; i < 24; i++)
        {
            var mid = 0.5 * (lo + hi);
            if (IsInSrgbGamut(OkLabToLinear(new OkLabColor(l, mid * cosH, mid * sinH, a)), 0.0))
                lo = mid;
            else
                hi = mid;
        }

        return new OkLchColor(l, lo, h, a);
    }

    /// <summary>Converts OKLCH to normalized sRGB (0..1), optionally gamut-clamping at constant lightness and hue.</summary>
    public static (double R, double G, double B) OkLchToSrgbNormalized(OkLchColor lch, bool gamutClamp = true)
    {
        var mapped = gamutClamp ? ClampOkLchToSrgbGamut(lch) : lch;
        var lin = OkLabToLinear(OkLchToOkLab(mapped));
        return (
            Clamp01(LinearToSrgb(Math.Max(0.0, lin.R))),
            Clamp01(LinearToSrgb(Math.Max(0.0, lin.G))),
            Clamp01(LinearToSrgb(Math.Max(0.0, lin.B))));
    }

    /// <summary>Converts OKLCH to 8-bit sRGB with constant-L/H gamut clamping.</summary>
    public static SrgbColor OkLchToSrgb(OkLchColor lch, bool gamutClamp = true)
    {
        var (r, g, b) = OkLchToSrgbNormalized(lch, gamutClamp);
        return SrgbColor.FromNormalized(r, g, b, lch.Alpha);
    }

    // ----- Hex #RGB / #RGBA / #RRGGBB / #AARRGGBB -----

    /// <summary>
    /// Parses hex color notation (#RRGGBB, #AARRGGBB, #RGB, #RGBA, with or without '#').
    /// For 8-digit hex, WPF order #AARRGGBB is used.
    /// </summary>
    public static bool TryParseHex(string? text, out SrgbColor color, out bool hasAlpha)
    {
        color = default;
        hasAlpha = false;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var span = text.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
            span = span[1..];

        switch (span.Length)
        {
            case 3:
            {
                if (!TryNibble(span[0], out var r) || !TryNibble(span[1], out var g) || !TryNibble(span[2], out var b))
                    return false;
                color = new SrgbColor((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), 255);
                return true;
            }
            case 4:
            {
                if (!TryNibble(span[0], out var a) || !TryNibble(span[1], out var r) || !TryNibble(span[2], out var g) || !TryNibble(span[3], out var b))
                    return false;
                color = new SrgbColor((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), (byte)(a * 17));
                hasAlpha = true;
                return true;
            }
            case 6:
            {
                if (!TryByte(span[0..2], out var r) || !TryByte(span[2..4], out var g) || !TryByte(span[4..6], out var b))
                    return false;
                color = new SrgbColor(r, g, b, 255);
                return true;
            }
            case 8:
            {
                if (!TryByte(span[0..2], out var a) || !TryByte(span[2..4], out var r) || !TryByte(span[4..6], out var g) || !TryByte(span[6..8], out var b))
                    return false;
                color = new SrgbColor(r, g, b, a);
                hasAlpha = true;
                return true;
            }
            default:
                return false;
        }
    }

    public static bool TryParseHex(string? text, out SrgbColor color) => TryParseHex(text, out color, out _);

    public static string FormatHex(SrgbColor color, bool includeAlpha = false) => includeAlpha
        ? string.Create(CultureInfo.InvariantCulture, $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}")
        : string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");

    // ----- WCAG 2.1 Contrast -----

    /// <summary>WCAG 2.1 relative luminance (0 black .. 1 white).</summary>
    public static double RelativeLuminance(SrgbColor c) =>
        LumaR * SrgbByteToLinearLut[c.R] + LumaG * SrgbByteToLinearLut[c.G] + LumaB * SrgbByteToLinearLut[c.B];

    /// <summary>Composites semi-transparent <paramref name="foreground"/> over opaque <paramref name="background"/> in sRGB.</summary>
    public static SrgbColor CompositeOver(SrgbColor foreground, SrgbColor background)
    {
        if (foreground.A == 255)
            return foreground;
        if (foreground.A == 0)
            return background with { A = 255 };

        var a = foreground.An;
        var inv = 1.0 - a;
        return SrgbColor.FromNormalized(
            foreground.Rn * a + background.Rn * inv,
            foreground.Gn * a + background.Gn * inv,
            foreground.Bn * a + background.Bn * inv,
            1.0);
    }

    /// <summary>WCAG 2.1 contrast ratio (1.0..21.0), compositing foreground alpha over background when translucent.</summary>
    public static double ContrastRatio(SrgbColor foreground, SrgbColor background)
    {
        var fg = CompositeOver(foreground, background);
        var l1 = RelativeLuminance(fg);
        var l2 = RelativeLuminance(background);
        var (lighter, darker) = l1 >= l2 ? (l1, l2) : (l2, l1);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>Evaluates WCAG 2.1 AA/AAA thresholds (Normal: 4.5 / 7.0, Large: 3.0 / 4.5).</summary>
    public static WcagContrast EvaluateWcag(SrgbColor foreground, SrgbColor background)
    {
        var ratio = ContrastRatio(foreground, background);
        var aaLarge = ratio >= 3.0;
        var aaNormal = ratio >= 4.5;
        var aaaLarge = ratio >= 4.5;
        var aaaNormal = ratio >= 7.0;
        var badge = aaaNormal ? "AAA" : aaNormal ? "AA" : aaLarge ? "AA Large" : "Fail";
        return new WcagContrast(ratio, aaLarge, aaNormal, aaaLarge, aaaNormal, badge);
    }

    // ----- Rec.709 Broadcast-Safe Check -----

    /// <summary>
    /// Evaluates studio-legal ITU-R BT.709 / EBU R103 safety: RGB channels within 16..235 and chroma magnitude within
    /// <see cref="Rec709MaxChroma"/> (flags illegal black crush, super-white overshoot, and hot saturated broadcast chroma).
    /// </summary>
    public static BroadcastSafety CheckRec709BroadcastSafe(SrgbColor c)
    {
        var (r, g, b) = (c.Rn, c.Gn, c.Bn);
        var y = LumaR * r + LumaG * g + LumaB * b;
        var cb = (b - y) / 1.8556;
        var cr = (r - y) / 1.5748;
        var chroma = Math.Sqrt(cb * cb + cr * cr);

        var belowBlack = c.R < Rec709MinCode || c.G < Rec709MinCode || c.B < Rec709MinCode;
        var aboveWhite = c.R > Rec709MaxCode || c.G > Rec709MaxCode || c.B > Rec709MaxCode;
        var hotChroma = chroma > Rec709MaxChroma;

        if (!belowBlack && !aboveWhite && !hotChroma)
            return new BroadcastSafety(true, y, cb, cr, chroma, "Rec.709 Legal (16–235)");

        var reason = (belowBlack, aboveWhite, hotChroma) switch
        {
            (_, _, true) => "High chroma saturation",
            (true, true, false) => "Out of 16–235 studio swing",
            (true, false, false) => "Below 16 black floor",
            _ => "Exceeds 235 peak white",
        };
        return new BroadcastSafety(false, y, cb, cr, chroma, reason);
    }

    /// <summary>Clamps an sRGB color into the Rec.709 16..235 legal range and safe chroma envelope.</summary>
    public static SrgbColor ClampToRec709BroadcastSafe(SrgbColor c)
    {
        var safe = new SrgbColor(
            Math.Clamp(c.R, Rec709MinCode, Rec709MaxCode),
            Math.Clamp(c.G, Rec709MinCode, Rec709MaxCode),
            Math.Clamp(c.B, Rec709MinCode, Rec709MaxCode),
            c.A);
        var check = CheckRec709BroadcastSafe(safe);
        if (check.IsRec709Safe)
            return safe;

        // Pull chroma linearly toward Rec.709 luma until within legal chroma envelope.
        var scale = Rec709MaxChroma / Math.Max(check.ChromaMagnitude, 1e-6) * 0.99;
        var y = check.Y709;
        var clamped = SrgbColor.FromNormalized(
            y + (safe.Rn - y) * scale,
            y + (safe.Gn - y) * scale,
            y + (safe.Bn - y) * scale,
            safe.An);
        return new SrgbColor(
            Math.Clamp(clamped.R, Rec709MinCode, Rec709MaxCode),
            Math.Clamp(clamped.G, Rec709MinCode, Rec709MaxCode),
            Math.Clamp(clamped.B, Rec709MinCode, Rec709MaxCode),
            c.A);
    }

    // ----- Perceptual OKLCH Harmony Generator -----

    /// <summary>Generates complementary, split-complementary (+-150 deg), and triadic (+-120 deg) accents in OKLCH.</summary>
    public static ColorHarmony GenerateHarmonies(SrgbColor baseColor)
    {
        var lch = SrgbToOkLch(baseColor);
        SrgbColor Rotated(double degrees) => OkLchToSrgb(new OkLchColor(lch.L, lch.C, WrapHue(lch.H + degrees), baseColor.An));
        return new ColorHarmony(
            Complementary: Rotated(180.0),
            SplitLeft: Rotated(150.0),
            SplitRight: Rotated(210.0),
            TriadicLeft: Rotated(120.0),
            TriadicRight: Rotated(240.0));
    }

    // ----- Eyedropper Area-Averaging & Marquee Math -----

    /// <summary>Normalizes any drag start/end physical pixel pair into a non-empty (X, Y, Width, Height) marquee box.</summary>
    public static (int X, int Y, int Width, int Height) ComputeMarqueeBounds(int startX, int startY, int endX, int endY)
    {
        var left = Math.Min(startX, endX);
        var top = Math.Min(startY, endY);
        var width = Math.Abs(endX - startX) + 1;
        var height = Math.Abs(endY - startY) + 1;
        return (left, top, width, height);
    }

    /// <summary>
    /// Averages a BGRA32 rectangle clipped to buffer dimensions, in linear light (physically accurate NLE area sampling)
    /// or gamma-encoded sRGB. Returns null when the clipped region is empty or buffer is undersized.
    /// </summary>
    public static SrgbColor? AverageBgraRect(
        ReadOnlySpan<byte> bgra, int strideBytes, int bufferWidth, int bufferHeight,
        int rectX, int rectY, int rectWidth, int rectHeight, bool linearLight = true)
    {
        if (bufferWidth <= 0 || bufferHeight <= 0 || strideBytes < bufferWidth * 4 || bgra.Length < strideBytes * bufferHeight)
            return null;

        var x0 = Math.Clamp(rectX, 0, bufferWidth);
        var y0 = Math.Clamp(rectY, 0, bufferHeight);
        var x1 = Math.Clamp(rectX + rectWidth, 0, bufferWidth);
        var y1 = Math.Clamp(rectY + rectHeight, 0, bufferHeight);
        if (x1 <= x0 || y1 <= y0)
            return null;

        double sumR = 0.0, sumG = 0.0, sumB = 0.0;
        long count = 0;
        var lut = SrgbByteToLinearLut;
        for (var y = y0; y < y1; y++)
        {
            var row = y * strideBytes;
            for (var x = x0; x < x1; x++)
            {
                var at = row + x * 4;
                if (linearLight)
                {
                    sumB += lut[bgra[at]];
                    sumG += lut[bgra[at + 1]];
                    sumR += lut[bgra[at + 2]];
                }
                else
                {
                    sumB += bgra[at] / 255.0;
                    sumG += bgra[at + 1] / 255.0;
                    sumR += bgra[at + 2] / 255.0;
                }

                count++;
            }
        }

        if (count == 0)
            return null;

        var inv = 1.0 / count;
        return linearLight
            ? LinearToSrgb(new LinearRgb(sumR * inv, sumG * inv, sumB * inv, 1.0))
            : SrgbColor.FromNormalized(sumR * inv, sumG * inv, sumB * inv, 1.0);
    }

    /// <summary>
    /// Samples an odd square kernel (1x1, 3x3, 5x5, 9x9) centered at (<paramref name="centerX"/>, <paramref name="centerY"/>)
    /// inside a BGRA32 buffer, averaged in linear light.
    /// </summary>
    public static SrgbColor? AverageBgraKernel(
        ReadOnlySpan<byte> bgra, int width, int height, int centerX, int centerY, int sampleSize, bool linearLight = true)
    {
        var size = Math.Max(1, sampleSize);
        var half = size / 2;
        return AverageBgraRect(bgra, width * 4, width, height, centerX - half, centerY - half, size, size, linearLight);
    }

    // ----- Helpers -----

    public static double Clamp01(double v) => double.IsFinite(v) ? Math.Clamp(v, 0.0, 1.0) : 0.0;

    public static double WrapHue(double h)
    {
        if (!double.IsFinite(h))
            return 0.0;
        var wrapped = h % 360.0;
        return wrapped < 0.0 ? wrapped + 360.0 : wrapped;
    }

    private static bool TryNibble(char ch, out byte value)
    {
        if (ch is >= '0' and <= '9') { value = (byte)(ch - '0'); return true; }
        if (ch is >= 'a' and <= 'f') { value = (byte)(ch - 'a' + 10); return true; }
        if (ch is >= 'A' and <= 'F') { value = (byte)(ch - 'A' + 10); return true; }
        value = 0;
        return false;
    }

    private static bool TryByte(ReadOnlySpan<char> pair, out byte value)
    {
        if (TryNibble(pair[0], out var hi) && TryNibble(pair[1], out var lo))
        {
            value = (byte)((hi << 4) | lo);
            return true;
        }

        value = 0;
        return false;
    }
}
