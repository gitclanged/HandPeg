using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace HandPegApp;

/// <summary>
/// Keeps a dialog inside the work area of the monitor it is on (Pass 6.0A2 F18/F32): MaxHeight follows that work area in window DIPs
/// (when shown, after a DPI change, after a move to another monitor), and a shown window reaching past its bottom moves up so the footer
/// stays reachable. For a SizeToContent="Height" window whose body scrolls above a fixed footer: local:DialogWorkArea.Fit="True".
/// </summary>
public static class DialogWorkArea
{
    public static readonly DependencyProperty FitProperty = DependencyProperty.RegisterAttached(
        "Fit", typeof(bool), typeof(DialogWorkArea), new PropertyMetadata(false, OnFitChanged));

    public static bool GetFit(Window window) => (bool)window.GetValue(FitProperty);

    public static void SetFit(Window window, bool value) => window.SetValue(FitProperty, value);

    private static void OnFitChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not Window window)
            return;
        window.Loaded -= Shown;
        window.DpiChanged -= Rescaled;
        window.LocationChanged -= Moved;
        if (e.NewValue is not true)
            return;
        window.Loaded += Shown;
        window.DpiChanged += Rescaled;
        window.LocationChanged += Moved;
    }

    private static void Shown(object sender, RoutedEventArgs e) => Fit((Window)sender, keepInside: true);

    // After WPF has rescaled the window for the new monitor's DPI.
    private static void Rescaled(object sender, DpiChangedEventArgs e)
    {
        var window = (Window)sender;
        window.Dispatcher.BeginInvoke(() => Fit(window, keepInside: true), DispatcherPriority.Loaded);
    }

    // Dragged onto another monitor: only the cap follows (a window is never moved under the user's drag).
    private static void Moved(object? sender, EventArgs e)
    {
        if (sender is Window window)
            Fit(window, keepInside: false);
    }

    /// <summary>
    /// Caps <see cref="FrameworkElement.MaxHeight"/> at the height of the work area of the window's monitor (the primary's before its
    /// HWND exists) and, with <paramref name="keepInside"/>, moves a positioned window up so its bottom edge is inside that work area.
    /// </summary>
    internal static void Fit(Window window, bool keepInside)
    {
        var work = Shell.WindowFrame.WorkAreaOf(window, new WindowInteropHelper(window).Handle);
        if (work.IsEmpty || work.Height < 1)
            work = SystemParameters.WorkArea;
        if (!(Math.Abs(window.MaxHeight - work.Height) <= 0.5))
            window.MaxHeight = work.Height;
        if (!keepInside || !double.IsFinite(window.Top) || !(window.ActualHeight > 0))
            return;

        // The height SizeToContent settles at under the cap; Max/Min rather than Clamp (a window filling the work area may round past it).
        var height = Math.Min(window.ActualHeight, work.Height);
        var top = Math.Max(work.Top, Math.Min(window.Top, work.Bottom - height));
        if (!(Math.Abs(top - window.Top) <= 0.5))
            window.Top = top;
    }
}
