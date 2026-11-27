using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HandPegApp.Compositor.LiquidGlass;
using HandPegApp.Models;

namespace HandPegApp;

/// <summary>
/// Auto-caption style editor (font, colours, outline, words per line, animation) with a live sample. Edits a copy the caller takes on OK.
/// Liquid Glass shows its refraction and frost rows, and its pill glides over the sample on the frame clock with the export's spring
/// (LiquidGlassPill), the sample word advancing every <see cref="GlassWordSeconds"/>.
/// </summary>
public partial class CaptionStyleDialog : Window
{
    // The style is a plain (non-observable) object, so the sample is redrawn on a timer a few times per second.
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(150) };

    // CaptionPreview's sample line, its fixed scale, and the Liquid Glass sample's word length and settled steps kept by the spring.
    private static readonly string[] GlassSample = ["NO", "WAY", "HE", "MISSED"];
    private const double SampleScale = 0.42, GlassWordSeconds = 0.6;
    private const int GlassSteps = 6;
    private readonly Stopwatch _glassClock = new();
    private bool _glassRunning;
    private bool? _glassRows;
    private string _pillColor = "";

    public CaptionStyleDialog(CaptionStyle style)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Services.ThemeManager.ApplyTitleBar(this);

        // Dialog-local Ctrl+Z/Ctrl+Y, one step per press.
        _ = new BoundUndo(this);
        EditedStyle = style.Clone();

        // Installed fonts; a style's missing font is preserved as-is.
        var fonts = Fonts.SystemFontFamilies.Select(f => f.Source).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (!fonts.Contains(EditedStyle.FontName))
            fonts.Insert(0, EditedStyle.FontName);
        FontBox.ItemsSource = fonts;
        AnimationBox.ItemsSource = CaptionStyle.Animations;
        DataContext = EditedStyle;

        ShowColors();
        _refresh.Tick += (_, _) => ShowSample();
        Loaded += (_, _) =>
        {
            ShowSample();
            _refresh.Start();
        };
        Closed += (_, _) =>
        {
            _refresh.Stop();
            RunGlass(false);
        };
    }

    /// <summary>Redraws the sample; Liquid Glass draws every word in the primary colour (the pill is the highlight) and runs the pill.</summary>
    private void ShowSample()
    {
        var glass = EditedStyle.Animation == CaptionStyle.LiquidGlass;
        var sample = EditedStyle;
        if (glass)
        {
            sample = EditedStyle.Clone();
            sample.HighlightColor = sample.PrimaryColor;
        }

        Preview.Show(sample);
        if (_glassRows != glass)
        {
            _glassRows = glass;
            var rows = new GridLength(glass ? 34 : 0);
            (RefractionRow.Height, FrostRow.Height) = (rows, rows);
            foreach (UIElement child in StyleGrid.Children)
            {
                if (Grid.GetRow(child) >= 8)
                    child.Visibility = glass ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        RunGlass(glass);
    }

    private void RunGlass(bool on)
    {
        if (on == _glassRunning)
            return;
        _glassRunning = on;
        GlassOverlay.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            _glassClock.Restart();
            CompositionTarget.Rendering += GlassFrame;
        }
        else
        {
            CompositionTarget.Rendering -= GlassFrame;
            _glassClock.Reset();
            Preview.SpokenWord = 2;
        }
    }

    /// <summary>
    /// One frame of the sample pill: the sample word k = t / GlassWordSeconds cycles through the line and the spring sums the last
    /// <see cref="GlassSteps"/> word changes (older ones have settled), so the pill glides back to the first word too.
    /// </summary>
    private void GlassFrame(object? sender, EventArgs e)
    {
        var words = GlassSample.Take(Math.Clamp(EditedStyle.MaxWordsPerLine, 2, GlassSample.Length)).ToArray();
        var boxes = SampleWords(words);
        if (boxes.Length == 0)
            return;

        var t = _glassClock.Elapsed.TotalSeconds;
        var step = (int)Math.Floor(t / GlassWordSeconds);
        var first = Math.Max(step - GlassSteps + 1, 0);
        var count = step - first + 1;
        var (starts, targets) = (new double[count], new LiquidGlassPill.Box[count]);
        for (var i = 0; i < count; i++)
            (starts[i], targets[i]) = ((first + i) * GlassWordSeconds, boxes[(first + i) % boxes.Length]);
        starts[0] = double.NegativeInfinity;

        var (pill, _) = LiquidGlassPill.Evaluate(starts, targets, t);
        var spoken = step % boxes.Length;
        if (Preview.SpokenWord != spoken)
            Preview.SpokenWord = spoken;

        if (_pillColor != EditedStyle.HighlightColor)
        {
            _pillColor = EditedStyle.HighlightColor;
            if (!CaptionPreview.TryParse(_pillColor, out var tint))
                tint = Color.FromRgb(0xFF, 0xE6, 0x00);
            GlassPill.Background = Gradient(Color.FromArgb(0x66, tint.R, tint.G, tint.B), Color.FromArgb(0x26, tint.R, tint.G, tint.B));
            GlassPill.BorderBrush = Gradient(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF));
        }

        Canvas.SetLeft(GlassPill, pill.CenterX - pill.HalfWidth);
        Canvas.SetTop(GlassPill, pill.CenterY - pill.HalfHeight);
        (GlassPill.Width, GlassPill.Height) = (Math.Max(2 * pill.HalfWidth, 1), Math.Max(2 * pill.HalfHeight, 1));
        GlassPill.CornerRadius = new CornerRadius(Math.Max(pill.HalfHeight, 0));
    }

    /// <summary>The sample words' pill targets in the preview's pixels, laid out as CaptionPreview lays out its line (bold, centred, fit to width).</summary>
    private LiquidGlassPill.Box[] SampleWords(string[] words)
    {
        var (width, height) = (Preview.ActualWidth, Preview.ActualHeight);
        if (width <= 0 || height <= 0)
            return [];
        var size = Math.Clamp(EditedStyle.FontSize, 8, 400) * SampleScale;
        var typeface = new Typeface(new FontFamily(string.IsNullOrWhiteSpace(EditedStyle.FontName) ? "Arial" : EditedStyle.FontName),
            FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Text(string word) => new(word, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, Brushes.White, pixelsPerDip);

        var space = Text(" ").WidthIncludingTrailingWhitespace;
        var texts = words.Select(Text).ToArray();
        var total = texts.Sum(t => t.Width) + space * (texts.Length - 1);
        var fit = Math.Min(1, (width - 16) / Math.Max(total, 1));
        var boxes = new LiquidGlassPill.Box[texts.Length];
        var x = (width - total) / 2;
        for (var i = 0; i < texts.Length; i++)
        {
            var top = (height - texts[i].Height) / 2;
            var box = LiquidGlassPill.Target(x, x + texts[i].Width, top, top + texts[i].Height);
            boxes[i] = new(width / 2 + (box.CenterX - width / 2) * fit, height / 2 + (box.CenterY - height / 2) * fit, box.HalfWidth * fit, box.HalfHeight * fit);
            x += texts[i].Width + space;
        }

        return boxes;
    }

    private static LinearGradientBrush Gradient(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush(top, bottom, 90);
        brush.Freeze();
        return brush;
    }

    /// <summary>Edited style; valid only after OK.</summary>
    public CaptionStyle EditedStyle { get; }

    /// <summary>Opens the Windows colour picker for the pressed button.</summary>
    private void PickColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string which })
            return;

        CaptionPreview.TryParse(GetColor(which), out var current);
        using var picker = new System.Windows.Forms.ColorDialog
        {
            Color = System.Drawing.Color.FromArgb(current.R, current.G, current.B),
            FullOpen = true,
        };

        // Owned by this window so it opens on top and is modal to it.
        var owner = new System.Windows.Forms.NativeWindow();
        owner.AssignHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        try
        {
            if (picker.ShowDialog(owner) != System.Windows.Forms.DialogResult.OK)
                return;
        }
        finally
        {
            owner.ReleaseHandle();
        }

        SetColor(which, $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}");
        ShowColors();
    }

    private string GetColor(string which) => which switch
    {
        "Primary" => EditedStyle.PrimaryColor,
        "Highlight" => EditedStyle.HighlightColor,
        _ => EditedStyle.OutlineColor,
    };

    private void SetColor(string which, string value)
    {
        switch (which)
        {
            case "Primary": EditedStyle.PrimaryColor = value; break;
            case "Highlight": EditedStyle.HighlightColor = value; break;
            default: EditedStyle.OutlineColor = value; break;
        }
    }

    /// <summary>Fills each colour button with its colour and value label, using contrasting text.</summary>
    private void ShowColors()
    {
        foreach (var (button, value) in new[]
                 {
                     (PrimaryButton, EditedStyle.PrimaryColor), (HighlightButton, EditedStyle.HighlightColor), (OutlineButton, EditedStyle.OutlineColor),
                 })
        {
            if (!CaptionPreview.TryParse(value, out var color))
                color = Colors.Gray;

            var brightness = (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255;
            var fill = new SolidColorBrush(color);
            fill.Freeze();
            button.Background = fill;
            button.Foreground = brightness > 0.55 ? Brushes.Black : Brushes.White;
            button.Content = value.ToUpperInvariant();
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (EditedStyle.FontSize is < 8 or > 400)
        {
            ErrorText.Text = "Font Size has to be between 8 and 400.";
            return;
        }

        if (string.IsNullOrWhiteSpace(EditedStyle.FontName))
            EditedStyle.FontName = "Arial";

        DialogResult = true;
    }
}
