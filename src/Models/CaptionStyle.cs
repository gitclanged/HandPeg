using System.Text.Json.Serialization;

namespace HandPegApp.Models;

/// <summary>How auto-captions look and move. Colours are written #RRGGBB.</summary>
public sealed class CaptionStyle
{
    public const string KaraokeSweep = "Karaoke Sweep";
    public const string TikTokPop = "TikTok Pop";

    /// <summary>A spring-animated glass pill glides behind the spoken word, refracting the video beneath it (GPU engine).</summary>
    public const string FlexiGlass = "FlexiGlass";

    /// <summary>Legacy alias of <see cref="FlexiGlass"/> (same value), kept for callers written before the rename.</summary>
    public const string LiquidGlass = FlexiGlass;

    /// <summary>The name older projects and settings stored for <see cref="FlexiGlass"/>; read back as FlexiGlass.</summary>
    public const string LegacyLiquidGlassName = "Liquid Glass";

    public static IReadOnlyList<string> Animations { get; } = [KaraokeSweep, TikTokPop, FlexiGlass];

    /// <summary>Gap between words in spaces of the caption font: the default, and the slider's range.</summary>
    public const double DefaultWordSpacing = 2.0, MinWordSpacing = 0.5, MaxWordSpacing = 4.0;

    public string FontName { get; set; } = "Arial";

    /// <summary>Size on a frame 1080 pixels on its shorter side; other frame sizes scale it to match.</summary>
    public int FontSize { get; set; } = 72;

    /// <summary>The words as they stand.</summary>
    public string PrimaryColor { get; set; } = "#FFFFFF";

    /// <summary>The word being spoken (TikTok Pop), the words already spoken (Karaoke Sweep), or the glass pill's tint (FlexiGlass).</summary>
    public string HighlightColor { get; set; } = "#FFE600";

    public string OutlineColor { get; set; } = "#000000";

    /// <summary>Width of the outline, on the same 1080 scale as the font size.</summary>
    public int OutlineThickness { get; set; } = 5;

    /// <summary>Words shown at a time: 2 to 5.</summary>
    public int MaxWordsPerLine { get; set; } = 3;

    /// <summary>
    /// Gap between neighbouring words, in spaces of the caption font (1 = one plain space): <see cref="MinWordSpacing"/> to
    /// <see cref="MaxWordSpacing"/>, <see cref="DefaultWordSpacing"/> by default. Read through <see cref="WordGap"/>.
    /// </summary>
    public double WordSpacing { get; set; } = DefaultWordSpacing;

    /// <summary><see cref="WordSpacing"/> held to its range (the default when not a number).</summary>
    [JsonIgnore]
    public double WordGap => ClampWordSpacing(WordSpacing);

    private string _animation = TikTokPop;

    /// <summary>One of <see cref="Animations"/>; the legacy "Liquid Glass" name is stored as <see cref="FlexiGlass"/>.</summary>
    public string Animation
    {
        get => _animation;
        set => _animation = NormalizeAnimation(value);
    }

    /// <summary>FlexiGlass: 0 to 100, how strongly the pill's rim bends the video beneath it (and splits its colours).</summary>
    public int GlassRefraction { get; set; } = 60;

    /// <summary>FlexiGlass: 0 to 100, how frosted (blurred) the video seen through the pill is.</summary>
    public int GlassFrost { get; set; } = 35;

    public CaptionStyle Clone() => (CaptionStyle)MemberwiseClone();

    /// <summary>An animation name as stored: the legacy "Liquid Glass" (any case) becomes <see cref="FlexiGlass"/>; null becomes TikTok Pop.</summary>
    public static string NormalizeAnimation(string? value) =>
        value is null ? TikTokPop
        : value.Trim().Equals(LegacyLiquidGlassName, StringComparison.OrdinalIgnoreCase) || value.Trim().Equals(FlexiGlass, StringComparison.OrdinalIgnoreCase) ? FlexiGlass
        : value;

    /// <summary>A word spacing held to <see cref="MinWordSpacing"/>..<see cref="MaxWordSpacing"/>; the default when not a finite number.</summary>
    public static double ClampWordSpacing(double value) => double.IsFinite(value) ? Math.Clamp(value, MinWordSpacing, MaxWordSpacing) : DefaultWordSpacing;
}
