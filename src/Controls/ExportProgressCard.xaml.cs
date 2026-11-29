using System.Windows;
using System.Windows.Controls;
using HandPegApp.Services;

namespace HandPegApp;

/// <summary>
/// Live export progress card: downscaled live preview frame, one-click Live Preview toggle (default On), progress bar,
/// telemetry (timecode, frame N/Total, encode FPS, real-time speed Nx, ETA, live file size) and Cancel.
/// Collapsed whenever no export is running.
/// </summary>
public partial class ExportProgressCard : UserControl
{
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(ExportProgressCard), new PropertyMetadata(false, OnIsCompactChanged));

    public ExportProgressCard() => InitializeComponent();

    /// <summary>Compact sizing for narrow hosts such as the title-bar Work flyout.</summary>
    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    private static void OnIsCompactChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ExportProgressCard card)
            return;
        var compact = (bool)e.NewValue;
        card.PreviewFrameHost.Width = compact ? 128 : 176;
        card.PreviewFrameHost.Height = compact ? 72 : 100;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => ExportProgressState.Current.CancelExport();
}
