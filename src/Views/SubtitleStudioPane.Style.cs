using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HandPegApp.Models;
using HandPegApp.Services;
using HandPegApp.ViewModels;

namespace HandPegApp.Views;

/// <summary>
/// One Undo step per gesture of live caption style edits: the first change of a gesture takes a step (MainViewModel.Checkpoint, which
/// captures the style as it was) and later ones join it until <see cref="End"/> (a slider released, typing gone idle, a pick made, the
/// style changed elsewhere). Every change applies at once through MainViewModel.SetCaptionStyle. UI thread only.
/// </summary>
internal sealed class CaptionStyleBurst(MainViewModel viewModel)
{
    /// <summary>The step's label ("Undid: change the caption style").</summary>
    internal const string StepLabel = "change the caption style";

    /// <summary>Whether the current gesture has taken its step (later changes join it).</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Applies <paramref name="change"/> to a copy of the current style; false, with no step taken, when it changes nothing.</summary>
    public bool Apply(Action<CaptionStyle> change)
    {
        var style = viewModel.CaptionStyle.Clone();
        change(style);
        if (Same(style, viewModel.CaptionStyle))
            return false;

        if (!IsOpen)
        {
            viewModel.Checkpoint(StepLabel);
            IsOpen = true;
        }

        viewModel.SetCaptionStyle(style);
        return true;
    }

    /// <summary>Ends the gesture: the next change takes a step of its own.</summary>
    public void End() => IsOpen = false;

    /// <summary>Whether two styles are the same in every stored field.</summary>
    internal static bool Same(CaptionStyle a, CaptionStyle b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
}

// ----- Caption style (live) -----
// The Caption Style card edits MainViewModel.CaptionStyle in place of a modal dialog, so the player stays usable and shows each change at
// once. A gesture is one Undo step (CaptionStyleBurst): a slider drag until release, typing until CommitAfterMs idle or focus leaves the
// card, a pick (font, colour, animation) at once. Undo, a preset or a project load changes the style elsewhere: the card refills and the
// gesture ends. Installed fonts are listed on first open.
public partial class SubtitleStudioPane
{
    private CaptionStyleBurst? _styleEdits;

    // Ends a style gesture after the same idle time as typed cue edits (restarted on every change; held while a slider is dragged).
    private readonly DispatcherTimer _styleIdle = new() { Interval = TimeSpan.FromMilliseconds(CommitAfterMs) };

    private bool _fillingStyle, _applyingStyle, _fontsListed;

    /// <summary>Opens the Caption Style card (the timeline's Caption Style... command), filled from the current style.</summary>
    public void ShowStyle()
    {
        if (StyleToggle.IsChecked == true)
            FillStyle();
        else
            StyleToggle.IsChecked = true;
    }

    private void InitStyle()
    {
        _styleEdits = new CaptionStyleBurst(_viewModel);
        StyleAnimationBox.ItemsSource = CaptionStyle.Animations;
        _styleIdle.Tick += (_, _) =>
        {
            // A slider still held keeps its gesture open, however long the pointer rests.
            if (Mouse.LeftButton == MouseButtonState.Pressed && StylePanel.IsMouseCaptureWithin)
                return;
            EndStyleGesture();
        };
        StylePanel.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => EndStyleGesture()));
        StylePanel.IsKeyboardFocusWithinChanged += (_, e) =>
        {
            if (e.NewValue is false)
                EndStyleGesture();
        };
    }

    private void EndStyleGesture()
    {
        _styleIdle.Stop();
        _styleEdits?.End();
    }

    /// <summary>The style changed outside the card (Undo, a preset, a project): the gesture ends and an open card shows the new style.</summary>
    private void StyleChangedElsewhere()
    {
        if (_applyingStyle)
            return;

        EndStyleGesture();
        if (StylePanel.IsVisible || StyleToggle.IsChecked == true)
            FillStyle();
    }

    private void StyleToggle_Changed(object sender, RoutedEventArgs e)
    {
        var open = StyleToggle.IsChecked == true;
        StylePanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        StyleChevron.RenderTransform = open ? OpenChevron : Transform.Identity;
        if (open)
            FillStyle();
        else
            EndStyleGesture();
    }

    private static readonly RotateTransform OpenChevron = Frozen(new RotateTransform(90));

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    /// <summary>Shows the current style in the card's controls (no edits are made while filling); a box being typed in keeps its text.</summary>
    private void FillStyle()
    {
        var style = _viewModel.CaptionStyle;
        _fillingStyle = true;
        try
        {
            if (!_fontsListed)
            {
                _fontsListed = true;
                StyleFontBox.ItemsSource = Fonts.SystemFontFamilies.Select(f => f.Source).Order(StringComparer.OrdinalIgnoreCase).ToList();
            }

            // A style's missing font is kept as it is, listed first.
            if (StyleFontBox.ItemsSource is List<string> fonts && !fonts.Contains(style.FontName))
            {
                StyleFontBox.ItemsSource = null;
                fonts.Insert(0, style.FontName);
                StyleFontBox.ItemsSource = fonts;
            }

            StyleFontBox.SelectedItem = style.FontName;
            if (!StyleSizeBox.IsKeyboardFocusWithin)
                StyleSizeBox.Text = style.FontSize.ToString(CultureInfo.InvariantCulture);
            CaptionStyleDialog.PaintSwatch(StylePrimaryButton, style.PrimaryColor);
            CaptionStyleDialog.PaintSwatch(StyleHighlightButton, style.HighlightColor);
            CaptionStyleDialog.PaintSwatch(StyleOutlineButton, style.OutlineColor);
            StyleOutlineSlider.Value = style.OutlineThickness;
            StyleWordsSlider.Value = style.MaxWordsPerLine;
            StyleSpacingSlider.Value = style.WordGap;
            StyleAnimationBox.SelectedItem = style.Animation;
            StyleRefractionSlider.Value = style.GlassRefraction;
            StyleFrostSlider.Value = style.GlassFrost;
            StyleBurnBox.IsChecked = _viewModel.AutoCaptions;
            ShowGlassFields(style);
        }
        finally
        {
            _fillingStyle = false;
        }
    }

    // Refraction and Frost apply to FlexiGlass only.
    private void ShowGlassFields(CaptionStyle style)
    {
        var glass = style.Animation == CaptionStyle.FlexiGlass ? Visibility.Visible : Visibility.Collapsed;
        (StyleRefractionField.Visibility, StyleFrostField.Visibility) = (glass, glass);
    }

    /// <summary>
    /// Applies one change live: a pending cue edit is committed first (its own step), then the change joins the open gesture or takes a
    /// step. <paramref name="endsGesture"/>: a pick, complete in one change.
    /// </summary>
    private void ApplyStyle(Action<CaptionStyle> change, bool endsGesture = false)
    {
        if (_fillingStyle || _styleEdits is not { } edits || !_attached)
            return;

        if (!edits.IsOpen)
            FlushEdits();
        _applyingStyle = true;
        try
        {
            if (!edits.Apply(change))
                return;
        }
        finally
        {
            _applyingStyle = false;
        }

        ShowGlassFields(_viewModel.CaptionStyle);
        if (endsGesture)
        {
            EndStyleGesture();
            return;
        }

        _styleIdle.Stop();
        _styleIdle.Start();
    }

    private void StyleFont_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StyleFontBox.SelectedItem is string { Length: > 0 } font)
            ApplyStyle(s => s.FontName = font, endsGesture: true);
    }

    private void StyleSize_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (int.TryParse(StyleSizeBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) && size is >= 8 and <= 400)
            ApplyStyle(s => s.FontSize = size);
    }

    private void StyleColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string which } button || Window.GetWindow(this) is not { } window || !_attached)
            return;

        var original = _viewModel.CaptionStyle.Clone();
        var current = which switch { "Primary" => original.PrimaryColor, "Highlight" => original.HighlightColor, _ => original.OutlineColor };
        var companion = which == "Outline" ? original.PrimaryColor : original.OutlineColor;
        var projectPalette = _viewModel.Layers
            .SelectMany(l => new[] { l.FontColor, l.OutlineColor, l.ShadowColor, l.ChromaColor })
            .Prepend(original.OutlineColor).Prepend(original.HighlightColor).Prepend(original.PrimaryColor);

        void ApplyColorTo(CaptionStyle target, string hex)
        {
            switch (which)
            {
                case "Primary": target.PrimaryColor = hex; break;
                case "Highlight": target.HighlightColor = hex; break;
                default: target.OutlineColor = hex; break;
            }
        }

        void PreviewColor(string hex)
        {
            var preview = original.Clone();
            ApplyColorTo(preview, hex);
            _applyingStyle = true;
            try
            {
                _viewModel.SetCaptionStyle(preview);
            }
            finally
            {
                _applyingStyle = false;
            }

            CaptionStyleDialog.PaintSwatch(button, hex);
        }

        var picked = ColorPickerService.PickHex(
            window,
            current,
            onLivePreview: PreviewColor,
            anchorElement: button,
            title: $"Caption {which} Color",
            companionContrastHex: companion,
            projectPaletteHex: projectPalette);

        if (picked is null)
            return;

        // Restore original silently before ApplyStyle so the Undo checkpoint captures the pre-pick style.
        _applyingStyle = true;
        try
        {
            _viewModel.SetCaptionStyle(original);
        }
        finally
        {
            _applyingStyle = false;
        }

        ApplyStyle(s => ApplyColorTo(s, picked), endsGesture: true);
        CaptionStyleDialog.PaintSwatch(button, picked);
    }

    private void StyleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var value = e.NewValue;
        if (!double.IsFinite(value))
            return;

        Action<CaptionStyle>? change = sender switch
        {
            _ when ReferenceEquals(sender, StyleOutlineSlider) => s => s.OutlineThickness = (int)Math.Round(value),
            _ when ReferenceEquals(sender, StyleWordsSlider) => s => s.MaxWordsPerLine = (int)Math.Round(value),
            _ when ReferenceEquals(sender, StyleSpacingSlider) => s => s.WordSpacing = CaptionStyle.ClampWordSpacing(Math.Round(value, 2)),
            _ when ReferenceEquals(sender, StyleRefractionSlider) => s => s.GlassRefraction = (int)Math.Round(value),
            _ when ReferenceEquals(sender, StyleFrostSlider) => s => s.GlassFrost = (int)Math.Round(value),
            _ => null,
        };
        if (change is not null)
            ApplyStyle(change);
    }

    private void StyleAnimation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StyleAnimationBox.SelectedItem is string animation)
            ApplyStyle(s => s.Animation = animation, endsGesture: true);
    }

    // Burn Captions is the same switch as the captions menu's (not a style field).
    private void StyleBurn_Click(object sender, RoutedEventArgs e)
    {
        if (_attached)
            _viewModel.AutoCaptions = StyleBurnBox.IsChecked == true;
    }
}
