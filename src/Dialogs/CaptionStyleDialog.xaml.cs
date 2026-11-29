using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HandPegApp.Compositor.LiquidGlass;
using HandPegApp.Models;

namespace HandPegApp;

/// <summary>
/// Default caption style editor for Settings (font, colours, outline, words per line, word spacing, animation) with a live sample. Edits a
/// copy the caller takes on OK. FlexiGlass shows its refraction and frost rows, and its pill glides behind the sample's words on the frame
/// clock with the export's spring (LiquidGlassPill), the sample word advancing every <see cref="GlassWordSeconds"/>. A project's own style
/// is edited live in the Subtitle Studio instead.
/// </summary>
public partial class CaptionStyleDialog : Window
{
    // The style is a plain (non-observable) object, so the sample is redrawn on a timer a few times per second.
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(150) };

    // The FlexiGlass sample's word length, the settled steps kept by the spring, and the first FlexiGlass-only grid row.
    private const double GlassWordSeconds = 0.6;
    private const int GlassSteps = 6, GlassFirstRow = 9;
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

    /// <summary>Redraws the sample (FlexiGlass draws every word in the primary colour: the pill is the highlight) and runs the pill.</summary>
    private void ShowSample()
    {
        var glass = EditedStyle.Animation == CaptionStyle.FlexiGlass;
        Preview.Show(EditedStyle);
        if (_glassRows != glass)
        {
            _glassRows = glass;
            var rows = new GridLength(glass ? 34 : 0);
            (RefractionRow.Height, FrostRow.Height) = (rows, rows);
            foreach (UIElement child in StyleGrid.Children)
            {
                if (Grid.GetRow(child) >= GlassFirstRow)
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
        var boxes = SampleWords();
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
            GlassPill.Background = CaptionPreview.GlassFill(tint);
        }

        Canvas.SetLeft(GlassPill, pill.CenterX - pill.HalfWidth);
        Canvas.SetTop(GlassPill, pill.CenterY - pill.HalfHeight);
        (GlassPill.Width, GlassPill.Height) = (Math.Max(2 * pill.HalfWidth, 1), Math.Max(2 * pill.HalfHeight, 1));
        GlassPill.CornerRadius = new CornerRadius(Math.Max(pill.HalfHeight, 0));
    }

    /// <summary>The sample words' pill targets in the preview's pixels, from the line exactly as the preview lays it out (spaced, centred, fit).</summary>
    private LiquidGlassPill.Box[] SampleWords() =>
        Preview.WordBoxes().Select(box => LiquidGlassPill.Target(box.Left, box.Right, box.Top, box.Bottom)).ToArray();

    /// <summary>Edited style; valid only after OK.</summary>
    public CaptionStyle EditedStyle { get; }

    /// <summary>Opens the NLE color picker for the pressed swatch with real-time preview and cancel revert.</summary>
    private void PickColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string which } button)
            return;

        var current = GetColor(which);
        var companion = which == "Outline" ? EditedStyle.PrimaryColor : EditedStyle.OutlineColor;
        string[] palette = [EditedStyle.PrimaryColor, EditedStyle.HighlightColor, EditedStyle.OutlineColor];

        var picked = Services.ColorPickerService.PickHex(
            this,
            current,
            onLivePreview: hex =>
            {
                SetColor(which, hex);
                ShowColors();
                ShowSample();
            },
            anchorElement: button,
            title: $"{which} Color",
            companionContrastHex: companion,
            projectPaletteHex: palette);

        if (picked is not null)
        {
            SetColor(which, picked);
            ShowColors();
            ShowSample();
        }
    }

    /// <summary>
    /// Opens HandPeg's unified NLE color picker, owned by <paramref name="window"/>, starting at <paramref name="current"/> (#RRGGBB).
    /// Returns #RRGGBB, or null when cancelled.
    /// </summary>
    internal static string? PickColor(Window window, string current, FrameworkElement? anchor = null, string? title = null) =>
        Services.ColorPickerService.PickHex(window, current, anchorElement: anchor, title: title ?? "Color Picker");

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
        PaintSwatch(PrimaryButton, EditedStyle.PrimaryColor);
        PaintSwatch(HighlightButton, EditedStyle.HighlightColor);
        PaintSwatch(OutlineButton, EditedStyle.OutlineColor);
    }

    /// <summary>Paints a colour swatch button: its colour (grey when unreadable), the #RRGGBB label in a contrasting black or white.</summary>
    internal static void PaintSwatch(Button button, string value)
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
