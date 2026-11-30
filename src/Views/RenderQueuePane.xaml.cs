using System.Windows;
using System.Windows.Controls;
using HandPegApp.Services;

namespace HandPegApp.Views;

/// <summary>
/// Render Queue dock pane (batch encodes and active AI/background tasks). Binds to the main window's view model (the dock passes the
/// window's DataContext), so it stays in sync with the Export tab; stateless, and created only on first show.
/// </summary>
public partial class RenderQueuePane : UserControl
{
    public RenderQueuePane() => InitializeComponent();

    private void ActiveTaskCancel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WorkItem item })
            item.Cancel();
    }
}
