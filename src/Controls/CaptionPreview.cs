using System.Globalization;
using System.Windows;
using System.Windows.Media;
using HandPegApp.Compositor.LiquidGlass;
using HandPegApp.Models;
using static HandPegApp.UiBrushes;

namespace HandPegApp;

/// <summary>
/// Sample caption preview for a style: font, primary/highlight/outline colours, outline width, word spacing, and the animation state with
/// one word being spoken. FlexiGlass draws every word in the primary colour with its tinted pill behind the spoken word. An approximation
/// of the exported captions for visual selection.
/// </summary>
public sealed class CaptionPreview : FrameworkElement
{
    private static readonly string[] Sample = ["NO", "WAY", "HE", "MISSED"];

    /// <summary>Fixed scale from the style's 1080-frame sizes to the sample, so the largest style fits; smaller styles stay proportional.</summary>
    internal const double SampleScale = 0.42;

    // Index of the sample word currently "spoken".
    private int _spokenWord = 2;

    /// <summary>Spoken sample word index (0 to 3); the Settings preview stage and the style dialog advance it to simulate playback.</summary>
    public int SpokenWord
    {
        get => _spokenWord;
        set
        {
            _spokenWord = value;
            InvalidateVisual();
        }
    }

    /// <summary>Whether the rounded backdrop is drawn; off when the host draws it beneath layers of its own (the style dialog's pill).</summary>
    public bool DrawsBackdrop { get; set; } = true;

    /// <summary>Whether FlexiGlass draws a still pill behind the spoken word; off when the host animates its own pill beneath the sample.</summary>
    public bool DrawsGlassPill { get; set; } = true;

    /// <summary>The backdrop colour, for a host that draws the backdrop itself.</summary>
    public static Brush BackdropBrush => Backdrop;

    private CaptionStyle _style = new();

    /// <summary>Redraws with a snapshot of the style; later style mutations require another call.</summary>
    public void Show(CaptionStyle style)
    {
        _style = style.Clone();
        InvalidateVisual();
    }

    /// <summary>The sample words' boxes in this element's coordinates, as drawn (spaced, centred, fit to the width); empty before layout.</summary>
    public Rect[] WordBoxes() => Lay() is { } line ? line.Boxes : [];

    // One laid-out sample line: each word's text and unscaled origin, its box after the fit, and the fit about the centre.
    private sealed record Line(FormattedText[] Texts, Point[] Origins, Rect[] Boxes, double Fit);

    private Line? Lay()
    {
        var (width, height) = (ActualWidth, ActualHeight);
        if (!(width > 0) || !(height > 0))
            return null;

        var words = Sample.Take(Math.Clamp(_style.MaxWordsPerLine, 2, Sample.Length)).ToArray();
        var isPop = _style.Animation == CaptionStyle.TikTokPop;
        var size = Math.Clamp(_style.FontSize, 8, 400) * SampleScale;
        var typeface = new Typeface(new FontFamily(string.IsNullOrWhiteSpace(_style.FontName) ? "Arial" : _style.FontName),
            FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        FormattedText Text(string word, double scale) =>
            new(word, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size * scale, Brushes.White, pixelsPerDip);

        var gap = Text(" ", 1).WidthIncludingTrailingWhitespace * _style.WordGap;
        var texts = words.Select((word, index) => Text(word, isPop && index == SpokenWord ? 1.15 : 1)).ToArray();
        var total = texts.Sum(t => t.Width) + gap * (texts.Length - 1);

        // Scale down about the centre when the line exceeds the width.
        var fit = Math.Min(1, (width - 16) / Math.Max(total, 1));
        var (centerX, centerY) = (width / 2, height / 2);
        var (origins, boxes) = (new Point[texts.Length], new Rect[texts.Length]);
        var x = (width - total) / 2;
        for (var i = 0; i < texts.Length; i++)
        {
            origins[i] = new Point(x, (height - texts[i].Height) / 2);
            boxes[i] = new Rect(centerX + (x - centerX) * fit, centerY + (origins[i].Y - centerY) * fit, texts[i].Width * fit, texts[i].Height * fit);
            x += texts[i].Width + gap;
        }

        return new Line(texts, origins, boxes, fit);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        if (DrawsBackdrop)
            drawing.DrawRoundedRectangle(Backdrop, null, new Rect(RenderSize), 6, 6);
        if (Lay() is not { } line)
            return;

        var glass = _style.Animation == CaptionStyle.FlexiGlass;
        var isPop = _style.Animation == CaptionStyle.TikTokPop;
        var primary = Brush(_style.PrimaryColor, Colors.White);
        var highlight = Brush(_style.HighlightColor, Colors.Yellow);

        // FlexiGlass: the pill sits behind the words, never over them.
        if (glass && DrawsGlassPill && SpokenWord >= 0 && SpokenWord < line.Boxes.Length)
        {
            var word = line.Boxes[SpokenWord];
            var pill = LiquidGlassPill.Target(word.Left, word.Right, word.Top, word.Bottom);
            var radius = Math.Max(pill.HalfHeight, 0);
            drawing.DrawRoundedRectangle(GlassFill(TryParse(_style.HighlightColor, out var tint) ? tint : Colors.Yellow), null,
                new Rect(pill.CenterX - pill.HalfWidth, pill.CenterY - pill.HalfHeight, 2 * pill.HalfWidth, 2 * pill.HalfHeight), radius, radius);
        }

        var outline = new Pen(Brush(_style.OutlineColor, Colors.Black), Math.Clamp(_style.OutlineThickness, 0, 40) * SampleScale * 2) { LineJoin = PenLineJoin.Round };
        drawing.PushTransform(new ScaleTransform(line.Fit, line.Fit, ActualWidth / 2, ActualHeight / 2));
        for (var i = 0; i < line.Texts.Length; i++)
        {
            // Karaoke: words before the spoken one are highlighted. Pop: only the spoken word. FlexiGlass: none (the pill is the highlight).
            var isLit = !glass && (isPop ? i == SpokenWord : i < SpokenWord);
            var geometry = line.Texts[i].BuildGeometry(line.Origins[i]);
            if (outline.Thickness > 0)
                drawing.DrawGeometry(null, outline, geometry);
            drawing.DrawGeometry(isLit ? highlight : primary, null, geometry);
        }

        drawing.Pop();
    }

    /// <summary>The FlexiGlass pill's fill for a tint: a frozen top-to-bottom glaze of the colour, with no outline.</summary>
    internal static LinearGradientBrush GlassFill(Color tint)
    {
        var brush = new LinearGradientBrush(Color.FromArgb(0x66, tint.R, tint.G, tint.B), Color.FromArgb(0x26, tint.R, tint.G, tint.B), 90);
        brush.Freeze();
        return brush;
    }

    private static readonly SolidColorBrush Backdrop = Frozen(Color.FromRgb(0x3A, 0x4A, 0x5A));

    private static SolidColorBrush Brush(string color, Color fallback) => Frozen(TryParse(color, out var parsed) ? parsed : fallback);

    /// <summary>Parses #RRGGBB.</summary>
    public static bool TryParse(string? text, out Color color)
    {
        color = default;
        var hex = (text ?? "").Trim().TrimStart('#');
        if (hex.Length != 6 || !hex.All(Uri.IsHexDigit))
            return false;

        color = Color.FromRgb(Convert.ToByte(hex[0..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
        return true;
    }
}
