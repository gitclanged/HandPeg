using System.Windows;
using System.Windows.Input;
using HandPegApp.Models;
using HandPegApp.Services;

namespace HandPegApp;

/// <summary>
/// Layer properties: corners, opacity, soft edges and drop shadow (all layers), plus chroma key and custom mask for manually added
/// images and videos. DataContext is the layer.
/// </summary>
public partial class LayerPropertiesDialog : Window
{
    public LayerPropertiesDialog()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Services.ThemeManager.ApplyTitleBar(this);

        // Dialog-local Ctrl+Z/Ctrl+Y, one step per press.
        _ = new BoundUndo(this);
    }

    /// <summary>Toggles the layer's track visibility via the main window (undoable); null hides the eye button.</summary>
    public Action<Layer>? ToggleVisibility { get; init; }

    private void Visibility_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is Layer { CanHide: true } layer)
            ToggleVisibility?.Invoke(layer);
    }

    private void PickKeyColor_Click(object sender, RoutedEventArgs e) => PickKeyColor(sender as FrameworkElement);

    private void KeyColorSwatch_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        PickKeyColor(sender as FrameworkElement);
    }

    private void PickKeyColor(FrameworkElement? anchor)
    {
        if (DataContext is not Layer layer)
            return;

        var picked = ColorPickerService.PickHex(
            this,
            layer.ChromaColor,
            onLivePreview: hex => layer.ChromaColor = hex,
            anchorElement: anchor,
            title: "Chroma Key Color",
            projectPaletteHex: [layer.ChromaColor, layer.ShadowColor, layer.FontColor, layer.OutlineColor]);
        if (picked is not null)
            layer.ChromaColor = picked;
    }

    private void PickShadowColor_Click(object sender, RoutedEventArgs e) => PickShadowColor(sender as FrameworkElement);

    private void ShadowColorSwatch_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        PickShadowColor(sender as FrameworkElement);
    }

    private void PickShadowColor(FrameworkElement? anchor)
    {
        if (DataContext is not Layer layer)
            return;

        var picked = ColorPickerService.PickHex(
            this,
            layer.ShadowColor,
            onLivePreview: hex => layer.ShadowColor = hex,
            anchorElement: anchor,
            title: "Drop Shadow Color",
            projectPaletteHex: [layer.ShadowColor, layer.ChromaColor, layer.FontColor, layer.OutlineColor]);
        if (picked is not null)
            layer.ShadowColor = picked;
    }

    private void BrowseMask_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Select a black-and-white mask", Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp|All files|*.*" };
        if (dialog.ShowDialog(this) == true && DataContext is Layer layer)
            layer.MaskPath = dialog.FileName;
    }
}