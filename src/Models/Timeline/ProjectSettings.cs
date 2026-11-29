using System.Globalization;

namespace HandPegApp.Models.Timeline;

// ----- Project Settings -----
// Explicit per-project frame, orientation, frame rate, colour space, pixel aspect, sample rate, drop scaling and canvas background.
// Set by the first video on an empty Sequence (or the New Project studio / Project Settings flyout); Export's "Match Project Settings"
// follows them. Stored flat on TimelineDocument and omitted at defaults so older projects round-trip byte-identically.

/// <summary>Project working colour space; export writes BT.709 SDR (tone-mapped from HDR).</summary>
public enum ProjectColorSpace
{
    Sdr709 = 0,
    HdrPq = 1,
    Hlg = 2,
}

/// <summary>Pixel aspect: square, or anamorphic 4:3/16:9 (stretched by the playback device).</summary>
public enum ProjectPixelAspect
{
    Square = 0,
    FourThree = 1,
    SixteenNine = 2,
}

/// <summary>Per-change policy for existing clips when the Sequence resolution or aspect ratio changes.</summary>
public enum SmartReframePolicy
{
    KeepLayout = 0,
    FitAll = 1,
    FillAll = 2,
    BlurFill = 3,
}

/// <summary>Per-project default scaling applied when mismatched media is dropped onto the Sequence.</summary>
public enum ProjectDropScaling
{
    /// <summary>Follow the application setting (AppSettings.NewClipSizing); omitted from JSON.</summary>
    UseAppDefault = 0,
    Fit = 1,
    Fill = 2,
    Native = 3,
    BlurFill = 4,
}

/// <summary>Sequence canvas background rendered behind uncovered or transparent regions.</summary>
public enum CanvasBackgroundMode
{
    Black = 0,
    Transparent = 1,
    CustomColor = 2,
    BlurFill = 3,
}

/// <summary>Severity of a live Sequence Health Strip item.</summary>
public enum SequenceHealthSeverity
{
    Ok = 0,
    Info = 1,
    Warning = 2,
}

/// <summary>One readout item in the Sequence Health Strip (HDR blocker, FPS/VFR/aspect mismatch, or healthy).</summary>
public sealed record SequenceHealthAlert(SequenceHealthSeverity Severity, string Category, string Message);

/// <summary>Earliest video clip on the Sequence offered by 1-click "Match First Clip".</summary>
public sealed record FirstClipTarget(string Name, int Width, int Height, FrameRate? FrameRate, ProjectColorSpace ColorSpace);

/// <summary>Snapshot of live Sequence Health Strip diagnostics and optional Match First Clip target.</summary>
public sealed record SequenceHealthReport(IReadOnlyList<SequenceHealthAlert> Alerts, FirstClipTarget? FirstClip, bool MatchesFirstClip)
{
    public bool HasWarnings => Alerts.Any(a => a.Severity == SequenceHealthSeverity.Warning);
}

/// <summary>Saved "Default for New Projects" overrides persisted in AppSettings.</summary>
public sealed class DefaultProjectSettings
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int FrameRateNumerator { get; set; }
    public int FrameRateDenominator { get; set; } = 1;
    public ProjectColorSpace ColorSpace { get; set; }
    public ProjectPixelAspect PixelAspect { get; set; }
    public int SampleRate { get; set; } = TimelineDocument.DefaultSampleRate;
    public int LoudnessTarget { get; set; } = -16;
    public ProjectDropScaling DropScaling { get; set; }
    public CanvasBackgroundMode CanvasBackground { get; set; }
    public string CanvasBackgroundColor { get; set; } = ProjectSettings.DefaultCanvasColor;
}

/// <summary>
/// Read-only snapshot of project settings (<see cref="TimelineDocument.ProjectSettings"/>, not serialized): natural frame before
/// <paramref name="Vertical"/> rotation, frame rate, colour space, pixel aspect, sample rate (Hz), drop scaling and canvas background.
/// </summary>
public sealed record ProjectSettings(int NaturalWidth, int NaturalHeight, bool Vertical, FrameRate FrameRate,
    ProjectColorSpace ColorSpace, ProjectPixelAspect PixelAspect, int SampleRate)
{
    public const string DefaultCanvasColor = "#000000";

    /// <summary>Aspect ratio keys offered by one-click presets.</summary>
    public const string Aspect16x9 = "16:9", Aspect9x16 = "9:16", Aspect1x1 = "1:1", Aspect21x9 = "21:9", AspectCustom = "Custom";

    /// <summary>Resolution quality tiers offered by one-click presets (short-side height).</summary>
    public static IReadOnlyList<(string Label, int ShortSide)> ResolutionTiers { get; } =
    [
        ("4K", 2160),
        ("1440p", 1440),
        ("1080p", 1080),
    ];

    public static IReadOnlyList<string> Aspects { get; } = [Aspect16x9, Aspect9x16, Aspect1x1, Aspect21x9, AspectCustom];

    public ProjectDropScaling DropScaling { get; init; } = ProjectDropScaling.UseAppDefault;
    public CanvasBackgroundMode CanvasBackground { get; init; } = CanvasBackgroundMode.Black;
    public string CanvasBackgroundColor { get; init; } = DefaultCanvasColor;

    /// <summary>The sample rates a project can have, in hertz.</summary>
    public static IReadOnlyList<int> SampleRates { get; } = [48000, 44100, 96000];

    /// <summary>Output frame dimensions after applying <see cref="Vertical"/> orientation (0 x 0 while unset).</summary>
    public (int Width, int Height) OutputSize =>
        NaturalWidth > 0 && NaturalHeight > 0
            ? Vertical ? (NaturalHeight, NaturalWidth) : (NaturalWidth, NaturalHeight)
            : (0, 0);

    /// <summary>A colour space as the user reads it.</summary>
    public static string Label(ProjectColorSpace colorSpace) => colorSpace switch
    {
        ProjectColorSpace.HdrPq => "HDR10 PQ",
        ProjectColorSpace.Hlg => "HLG",
        _ => "BT.709 SDR",
    };

    /// <summary>Compact colour space tag for the header button summary ("BT.709", "HDR10 PQ", "HLG").</summary>
    public static string ShortLabel(ProjectColorSpace colorSpace) => colorSpace switch
    {
        ProjectColorSpace.HdrPq => "HDR10 PQ",
        ProjectColorSpace.Hlg => "HLG",
        _ => "BT.709",
    };

    /// <summary>A pixel aspect as the user reads it.</summary>
    public static string Label(ProjectPixelAspect pixelAspect) => pixelAspect switch
    {
        ProjectPixelAspect.FourThree => "4:3",
        ProjectPixelAspect.SixteenNine => "16:9",
        _ => "Square Pixels (1:1)",
    };

    public static string Label(SmartReframePolicy policy) => policy switch
    {
        SmartReframePolicy.FitAll => "Fit All",
        SmartReframePolicy.FillAll => "Fill All",
        SmartReframePolicy.BlurFill => "Blur-Fill",
        _ => "Keep Layout",
    };

    public static string Label(ProjectDropScaling scaling) => scaling switch
    {
        ProjectDropScaling.Fit => "Fit (Letterbox)",
        ProjectDropScaling.Fill => "Fill (Crop)",
        ProjectDropScaling.Native => "None (1:1 Pixels)",
        ProjectDropScaling.BlurFill => "Fit + Blur-Fill",
        _ => "App Default",
    };

    public static string Label(CanvasBackgroundMode mode) => mode switch
    {
        CanvasBackgroundMode.Transparent => "Transparent",
        CanvasBackgroundMode.CustomColor => "Custom Color",
        CanvasBackgroundMode.BlurFill => "Blur-Fill",
        _ => "Black",
    };

    /// <summary>The sample aspect an export asks for (<c>-aspect</c>), or null for square pixels, which need none.</summary>
    public static string? SampleAspectOf(ProjectPixelAspect pixelAspect) => pixelAspect switch
    {
        ProjectPixelAspect.FourThree => "4/3",
        ProjectPixelAspect.SixteenNine => "16/9",
        _ => null,
    };

    /// <summary>Maps a probed transfer characteristic to a colour space: PQ, HLG, else BT.709 SDR.</summary>
    public static ProjectColorSpace ColorSpaceOf(string? transfer) => transfer switch
    {
        "smpte2084" => ProjectColorSpace.HdrPq,
        "arib-std-b67" => ProjectColorSpace.Hlg,
        _ => ProjectColorSpace.Sdr709,
    };

    /// <summary>Whether a colour space is one of the HDR ones.</summary>
    public static bool IsHdr(ProjectColorSpace colorSpace) => colorSpace != ProjectColorSpace.Sdr709;

    /// <summary>Resolves one-click aspect + short-side tier (2160, 1440, 1080) to even output dimensions.</summary>
    public static (int Width, int Height) PresetSize(string aspect, int shortSide)
    {
        var tier = shortSide switch
        {
            >= 2000 => 2160,
            >= 1300 => 1440,
            _ => 1080,
        };
        return (aspect, tier) switch
        {
            (Aspect16x9, 2160) => (3840, 2160),
            (Aspect16x9, 1440) => (2560, 1440),
            (Aspect16x9, _) => (1920, 1080),
            (Aspect9x16, 2160) => (2160, 3840),
            (Aspect9x16, 1440) => (1440, 2560),
            (Aspect9x16, _) => (1080, 1920),
            (Aspect1x1, 2160) => (2160, 2160),
            (Aspect1x1, 1440) => (1440, 1440),
            (Aspect1x1, _) => (1080, 1080),
            (Aspect21x9, 2160) => (5120, 2160),
            (Aspect21x9, 1440) => (3440, 1440),
            (Aspect21x9, _) => (2560, 1080),
            _ => (1920, 1080),
        };
    }

    /// <summary>Identifies the matching aspect preset ("16:9", "9:16", "1:1", "21:9") or "Custom".</summary>
    public static string AspectOf(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return Aspect16x9;
        var ratio = (double)width / height;
        if (Math.Abs(ratio - 16.0 / 9.0) < 0.03)
            return Aspect16x9;
        if (Math.Abs(ratio - 9.0 / 16.0) < 0.03)
            return Aspect9x16;
        if (Math.Abs(ratio - 1.0) < 0.03)
            return Aspect1x1;
        if (ratio is >= 2.28 and <= 2.45)
            return Aspect21x9;
        return AspectCustom;
    }

    /// <summary>Matches output dimensions to one of the three short-side tiers (2160, 1440, 1080), or 0 for custom.</summary>
    public static int TierOf(int width, int height)
    {
        var aspect = AspectOf(width, height);
        if (aspect == AspectCustom)
            return 0;
        foreach (var (_, tier) in ResolutionTiers)
        {
            if (PresetSize(aspect, tier) == (width, height))
                return tier;
        }
        return 0;
    }

    /// <summary>Compact header pill readout: e.g. "1440p60 · BT.709 · 48 kHz" or "1080p60 9:16 · HDR10 PQ · 48 kHz".</summary>
    public static string CompactSummary(ProjectSettings settings, int overrideWidth = 0, int overrideHeight = 0)
    {
        var (w, h) = overrideWidth > 0 && overrideHeight > 0 ? (overrideWidth, overrideHeight) : settings.OutputSize;
        var fps = FormatCompactFps(settings.FrameRate.Fps);
        string framePart;
        if (w <= 0 || h <= 0)
        {
            framePart = $"Auto {fps}fps";
        }
        else
        {
            var aspect = AspectOf(w, h);
            var tier = TierOf(w, h);
            var tierTag = tier switch { 2160 => "4K", 1440 => "1440p", 1080 => "1080p", _ => w == 1280 && h == 720 ? "720p" : "" };
            framePart = (aspect, tierTag) switch
            {
                (Aspect16x9, { Length: > 0 }) => $"{tierTag}{fps}",
                (Aspect9x16, { Length: > 0 }) => $"{tierTag}{fps} 9:16",
                (Aspect1x1, { Length: > 0 }) => $"{tierTag}{fps} 1:1",
                (Aspect21x9, { Length: > 0 }) => $"{tierTag}{fps} 21:9",
                _ => string.Create(CultureInfo.InvariantCulture, $"{w}\u00D7{h} {fps}fps"),
            };
        }

        var khz = (settings.SampleRate / 1000.0).ToString("0.#", CultureInfo.InvariantCulture);
        return $"{framePart} \u00B7 {ShortLabel(settings.ColorSpace)} \u00B7 {khz} kHz";
    }

    private static string FormatCompactFps(double fps) =>
        Math.Abs(fps - Math.Round(fps)) < 0.005
            ? Math.Round(fps).ToString("0", CultureInfo.InvariantCulture)
            : fps.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Normalizes a custom canvas hex color to uppercase #RRGGBB; falls back to #000000.</summary>
    public static string NormalizeCanvasColor(string? hex) =>
        ColorSpaces.TryParseHex(hex, out var parsed, out _)
            ? ColorSpaces.FormatHex(parsed with { A = 255 }, includeAlpha: false)
            : DefaultCanvasColor;

    /// <summary>Parses a canvas hex color to sRGB 0..1 floats (0, 0, 0 on failure).</summary>
    public static (float R, float G, float B) CanvasRgb(string? hex) =>
        ColorSpaces.TryParseHex(hex, out var parsed, out _)
            ? (parsed.R / 255f, parsed.G / 255f, parsed.B / 255f)
            : (0f, 0f, 0f);
}
