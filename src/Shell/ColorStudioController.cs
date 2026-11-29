using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HandPegApp.Models.Effects;
using HandPegApp.Services;
using HandPegApp.ViewModels;
using HandPegApp.Views;

namespace HandPegApp.Shell;

/// <summary>Window services the Color Studio's player side needs from the player's owner window.</summary>
/// <param name="Owner">Main window (dispatcher; the Color Match bar's key scope).</param>
/// <param name="ViewModel">Its view model (selection, crop, draw target, frame size, status line).</param>
/// <param name="Overlay">PlayerOverlay: its size is the player view the engine fits the picture in; hosts the Before/After divider.</param>
/// <param name="ExplodedLayer">The 3D view's layer (hit-testable from 3D entry until the engine draws flat again).</param>
/// <param name="PickLayer">ColorMatchHost canvas: the Color Match loupe layer, topmost over the picture.</param>
/// <param name="Engine">Current GPU engine (null when absent; replaced after a failure or reload).</param>
/// <param name="Exploded">Whether the 3D Exploded View is shown.</param>
/// <param name="Playing">Whether the player is playing.</param>
/// <param name="Pause">Pauses the player.</param>
/// <param name="PictureFocalAt">Overlay point to picture pixels (null off the picture).</param>
/// <param name="PlainPicture">Whether no Interactive Crop or Draw Target overlay is up.</param>
internal sealed record ColorStudioHost(
    Window Owner, MainViewModel ViewModel, Grid Overlay, Grid ExplodedLayer, Panel PickLayer, Func<GpuPreviewEngine?> Engine, Func<bool> Exploded,
    Func<bool> Playing, Action Pause, Func<Point, Point?> PictureFocalAt, Func<bool> PlainPicture);

/// <summary>
/// The Color tab's player side: the Color Studio pane's wiring, the grade's Before/After on the player, the Ctrl gestures that sample the
/// picture into the curves, and the Color Match bar's host.
/// </summary>
/// <remarks>
/// The pane is attached when its tab is realized; the Effects pane's Color Grade card opens it. Before/After: holding \ bypasses the
/// grade until release; the Compare eye splits the player at a draggable divider (Before left, After right); the dial's and hotbar slot's
/// Before/After toggle Bypass. The engine renders it (GpuPreviewEngine.SetGradeCompare) on player frames only. UI thread only; nothing
/// is built before the first split or the pane's attach (Law 1).
/// </remarks>
internal sealed class ColorStudioController(ColorStudioHost host) : IColorMatchHost
{
    private readonly ColorStudioHost _host = host;
    private readonly MainViewModel _viewModel = host.ViewModel;
    private readonly Grid _overlay = host.Overlay, _explodedLayer = host.ExplodedLayer;

    private ColorStudioPane? _colorStudio;
    private bool _gradeSplit, _gradeHeld, _gradeToggled;
    private double _gradeWipe = 0.5;
    private Canvas? _gradeWipeLayer;
    private Border? _gradeWipeHandle, _gradeDivider;
    private readonly MatrixTransform _gradeWipeUnzoom = new();

    // Divider placement follows events (no re-check timer): hooked once, on the first split; triggers coalesce into one queued
    // PlaceGradeWipe; the overlay's window, whose DPI change re-rounds the divider.
    private bool _wipeHooked, _wipeQueued;
    private HwndSource? _wipeSource;

    // Color Match bars made for the Color Studio (normally one; a re-attached pane makes another). Weak: a discarded pane's is collected.
    private readonly List<WeakReference<ColorMatchBar>> _matchBars = [];

    // The engine now (never cached: it is replaced after a failure or reload).
    private GpuPreviewEngine? Gpu => _host.Engine();

    /// <summary>Connects the Color tab's pane when the tab is realized (the window's RealizeTabContent).</summary>
    internal void Attach(ColorStudioPane pane)
    {
        _colorStudio = pane;
        pane.Attach(_viewModel, CaptureForColorStudio, target => CreateColorMatchBar(target));
        pane.CompareToggled += on =>
        {
            _gradeSplit = on;
            ApplyGradeCompare();
        };
        pane.ShowCompare(_gradeSplit);
        HookCurveSampling();
    }

    /// <summary>
    /// Small paused-player frame with the given Color Grade card excluded (Guid.Empty: as displayed), for the Color Studio histogram.
    /// A pending save or tab still goes first (as in CaptureForScopes), since the engine holds one request.
    /// </summary>
    private async Task<(byte[] Bgra, int Width, int Height)?> CaptureForColorStudio(Guid card)
    {
        for (var waited = 0; Gpu is { IsThumbnailWaiting: true } && waited < 1000; waited += 50)
            await Task.Delay(50);
        if (Gpu is not { IsThumbnailWaiting: false } engine)
            return null;
        return card == Guid.Empty ? await engine.CaptureThumbnailAsync(256) : await engine.CaptureInputThumbnailAsync(card, 256);
    }

    // ----- Before/After -----

    /// <summary>Divider position across the picture (0 left .. 1 right) for the Split compare.</summary>
    internal double GradeWipe => _gradeWipe;

    /// <summary>Current compare mode: Bypass when held or toggled, else Split when the Compare eye is on, else Off.</summary>
    internal GradeCompareMode GradeCompareNow => _gradeHeld || _gradeToggled ? GradeCompareMode.Bypass : _gradeSplit ? GradeCompareMode.Split : GradeCompareMode.Off;

    /// <summary>\ pressed (view.compareGrade Hold action): bypass the grade until release.</summary>
    internal void BeginGradeHold()
    {
        if (_gradeHeld)
            return;
        _gradeHeld = true;
        ApplyGradeCompare();
    }

    /// <summary>\ released, or keyboard focus lost (DropTransientInput): restore the previous compare state.</summary>
    internal void EndGradeHold()
    {
        if (!_gradeHeld)
            return;
        _gradeHeld = false;
        ApplyGradeCompare();
    }

    /// <summary>Dial or hotbar Before/After: toggles grade Bypass.</summary>
    internal void ToggleGradeBypass()
    {
        _gradeToggled = !_gradeToggled;
        ApplyGradeCompare();
        _viewModel.StatusText = _gradeToggled ? "Before: the grade is off." : "After: the grade is on.";
    }

    private void ApplyGradeCompare()
    {
        Gpu?.SetGradeCompare(GradeCompareNow, _gradeWipe);
        _colorStudio?.ShowCompare(_gradeSplit);
        PlaceGradeWipe();
    }

    // ----- Split divider handle on the player -----

    private void EnsureGradeWipe()
    {
        if (_gradeWipeLayer is not null)
            return;

        // Grip and divider line drawn in WPF (the engine splits the picture but draws no line).
        var handle = _gradeWipeHandle = UiBrushes.WipeHandle("Drag: Before on the left, After on the right", "Before/After Divider");
        handle.MouseLeftButtonDown += (_, e) =>
        {
            handle.CaptureMouse();
            e.Handled = true;
        };
        handle.MouseMove += (_, e) =>
        {
            if (handle.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed && _gradeWipeLayer is { } layer)
                DragGradeWipe(e.GetPosition(layer).X);
        };
        handle.MouseLeftButtonUp += (_, e) =>
        {
            handle.ReleaseMouseCapture();
            e.Handled = true;
        };
        handle.TouchDown += (_, e) =>
        {
            handle.CaptureTouch(e.TouchDevice);
            e.Handled = true;
        };
        handle.TouchMove += (_, e) =>
        {
            if (handle.AreAnyTouchesCaptured && _gradeWipeLayer is { } layer)
            {
                DragGradeWipe(e.GetTouchPoint(layer).Position.X);
                e.Handled = true;
            }
        };
        handle.TouchUp += (_, e) =>
        {
            handle.ReleaseTouchCapture(e.TouchDevice);
            e.Handled = true;
        };

        _gradeDivider = UiBrushes.WipeDivider();
        _gradeWipeLayer = new Canvas { ClipToBounds = true, Visibility = Visibility.Collapsed, RenderTransform = _gradeWipeUnzoom };
        _gradeWipeLayer.Children.Add(_gradeDivider);
        _gradeWipeLayer.Children.Add(handle);
        _overlay.Children.Add(_gradeWipeLayer);
    }

    /// <summary>Moves the divider to <paramref name="x"/> (handle layer, player units) using the same span and formula as line placement.</summary>
    private void DragGradeWipe(double x)
    {
        var (viewWidth, viewHeight) = (_overlay.ActualWidth, _overlay.ActualHeight);
        if (Gpu is not { } engine || viewWidth < 1)
            return;
        var span = engine.PictureSpan(viewWidth, viewHeight);
        if (span.Width <= 1)
            return;
        _gradeWipe = GpuPreviewEngine.WipeAt(x, span);
        ApplyGradeCompare();
    }

    // ----- Grade wipe triggers: layout, size, view transform, DPI, 3D, overlay modes, Live Encoded Preview, frame size, selection -----
    // PlaceGradeWipe's inputs change independently of the compare state: the player's size (SizeChanged), zoom and pan (ApplyPlayerView and
    // ResetNavigationViews call it), DPI (the overlay's HwndSource, re-hooked when the player moves to another window), 3D Exploded View (the
    // exploded layer turns hit-testable on entry and back once the engine draws flat again), Interactive Crop / Draw Target, Live Encoded
    // Preview and the output frame size (view-model properties), the canvas the engine letterboxes (each scene-plan push) and the selection.
    // Each trigger only queues one placement, and only while a split is requested or the handle is still showing.

    private void HookGradeWipeTriggers()
    {
        if (_wipeHooked)
            return;
        _wipeHooked = true;
        _overlay.SizeChanged += (_, _) => QueueGradeWipe();
        _explodedLayer.IsHitTestVisibleChanged += (_, _) => QueueGradeWipe();
        _viewModel.PropertyChanged += GradeWipe_ViewModelChanged;
        _viewModel.ClipSelectionChanged += QueueGradeWipe;
        PresentationSource.AddSourceChangedHandler(_overlay, (_, e) =>
        {
            HookGradeWipeDpi(e.NewSource as HwndSource);
            QueueGradeWipe();
        });
        HookGradeWipeDpi(PresentationSource.FromVisual(_overlay) as HwndSource);
    }

    // The player overlay's window: its DPI change re-rounds the handle and divider to the new device pixels.
    private void HookGradeWipeDpi(HwndSource? source)
    {
        if (ReferenceEquals(source, _wipeSource))
            return;
        if (_wipeSource is { } old)
            old.DpiChanged -= GradeWipe_DpiChanged;
        _wipeSource = source;
        if (source is not null)
            source.DpiChanged += GradeWipe_DpiChanged;
    }

    private void GradeWipe_DpiChanged(object? sender, HwndDpiChangedEventArgs e) => QueueGradeWipe();

    private void GradeWipe_ViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsExportQualityPreview):
            case nameof(MainViewModel.IsInteractiveCropActive):
            case nameof(MainViewModel.DrawTargetLayer):
            case nameof(MainViewModel.FrameWidth):
            case nameof(MainViewModel.FrameHeight):
            case nameof(MainViewModel.HasSource):
                QueueGradeWipe();
                break;
        }
    }

    /// <summary>
    /// Queues one PlaceGradeWipe after the current dispatcher work (other handlers of the same change, e.g. Live Encoded Preview's engine
    /// switch, run first); idle unless a split is requested or the handle still shows.
    /// </summary>
    internal void QueueGradeWipe()
    {
        if (_wipeQueued || (GradeCompareNow != GradeCompareMode.Split && _gradeWipeLayer is not { Visibility: Visibility.Visible }))
            return;
        _wipeQueued = true;
        _host.Owner.Dispatcher.BeginInvoke(() =>
        {
            _wipeQueued = false;
            PlaceGradeWipe();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Positions handle and divider on the engine's split line (device-pixel rounded, 2 px wide), only while splitting; hidden in the 3D
    /// view, Live Encoded Preview or a source view, where the engine shows plain Before. Called directly on compare, zoom and pan changes,
    /// and queued by the triggers above.
    /// </summary>
    internal void PlaceGradeWipe()
    {
        var splitting = GradeCompareNow == GradeCompareMode.Split;
        if (splitting)
            HookGradeWipeTriggers();

        var (viewWidth, viewHeight) = (_overlay.ActualWidth, _overlay.ActualHeight);
        // 3D: from entry until the engine draws flat again (the exploded layer is hit-testable exactly that long, and its change is a trigger).
        var shown = splitting && !_host.Exploded() && !_explodedLayer.IsHitTestVisible && Gpu is { LoopbackOn: false } && _host.PlainPicture()
            && viewWidth > 1 && viewHeight > 1;
        if (!shown)
        {
            if (_gradeWipeLayer is not null)
                _gradeWipeLayer.Visibility = Visibility.Collapsed;
            return;
        }

        EnsureGradeWipe();
        _gradeWipeLayer!.Visibility = Visibility.Visible;
        var view = _overlay.RenderTransform?.Value ?? Matrix.Identity;
        if (view.HasInverse)
            view.Invert();
        else
            view = Matrix.Identity;
        _gradeWipeUnzoom.Matrix = view;

        var engine = Gpu!;
        var x = GpuPreviewEngine.WipeLineX(_gradeWipe, engine.PictureSpan(viewWidth, viewHeight));
        var scale = VisualTreeHelper.GetDpi(_overlay).DpiScaleX;
        scale = scale > 0 && double.IsFinite(scale) ? scale : 1;
        _gradeWipeHandle!.Height = _overlay.ActualHeight;
        Canvas.SetLeft(_gradeWipeHandle, Math.Round((x - _gradeWipeHandle.Width / 2) * scale) / scale);
        Canvas.SetTop(_gradeWipeHandle, 0);

        var (_, top, _, height) = engine.PictureRect(viewWidth, viewHeight);
        var (from, to) = (Math.Max(top, 0), Math.Min(top + height, viewHeight));
        _gradeDivider!.Width = 2 / scale;
        _gradeDivider.Height = Math.Max(to - from, 0);
        Canvas.SetLeft(_gradeDivider, (Math.Round(x * scale) - 1) / scale);
        Canvas.SetTop(_gradeDivider, from);
    }

    // ----- Ctrl + Hover / Ctrl + Click on the player: tonal pips and curve points in the Color Studio -----
    // While the Color tab is shown, Ctrl + Hover over the picture shows the pixel's Y/R/G/B pips on the curves (ColorStudioPane.SampleAt: the
    // pre-grade still graded through the card's other stages, i.e. the value entering the curves); Ctrl + Click drops a point on the active
    // curve (luma on Master, its own channel on Red/Green/Blue) and Ctrl + Shift + Click matched points on all four, one Undo step either way
    // (user decisions). The picture is read from the Color Studio's last paused still: no capture, no GPU or decoder work per move (Law 3).

    /// <summary>
    /// Which curves a click feeds: null without Ctrl (the player keeps the click), false (Ctrl) the active curve, true (Ctrl + Shift) all
    /// four. Pure; golden-tested.
    /// </summary>
    internal static bool? CurveClickScope(ModifierKeys modifiers) => modifiers switch
    {
        ModifierKeys.Control => false,
        ModifierKeys.Control | ModifierKeys.Shift => true,
        _ => null,
    };

    /// <summary>True while the player's Ctrl gestures belong to the Color Studio curves: its tab shown, no 3D, crop or source view.</summary>
    private bool CurveSamplingLive => _colorStudio is { IsVisible: true } && !_host.Exploded() && !_viewModel.IsInteractiveCropActive && _viewModel.DrawTargetLayer is null;

    /// <summary>Hooks the player overlay (Attach): named handlers removed first, so hooking again never doubles them.</summary>
    private void HookCurveSampling()
    {
        _overlay.PreviewMouseMove -= CurveSampling_MouseMove;
        _overlay.PreviewMouseMove += CurveSampling_MouseMove;
        _overlay.MouseLeave -= CurveSampling_MouseLeave;
        _overlay.MouseLeave += CurveSampling_MouseLeave;
        _overlay.PreviewMouseLeftButtonDown -= CurveSampling_MouseDown;
        _overlay.PreviewMouseLeftButtonDown += CurveSampling_MouseDown;
    }

    private void CurveSampling_MouseMove(object? sender, MouseEventArgs e)
    {
        if (_colorStudio is not { } pane)
            return;
        var sample = CurveSamplingLive && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.LeftButton != MouseButtonState.Pressed
            && _host.PictureFocalAt(e.GetPosition(_overlay)) is { } focal ? pane.SampleAt(focal) : null;
        pane.ShowTonalPips(sample);
    }

    private void CurveSampling_MouseLeave(object? sender, MouseEventArgs e) => _colorStudio?.ShowTonalPips(null);

    private void CurveSampling_MouseDown(object? sender, MouseButtonEventArgs e)
    {
        if (_colorStudio is not { } pane || e.ClickCount != 1 || CurveClickScope(Keyboard.Modifiers) is not { } allChannels || !CurveSamplingLive)
            return;
        if (_host.PictureFocalAt(e.GetPosition(_overlay)) is { } focal && pane.SampleAt(focal) is { } sample && pane.AddCurvePoints(sample, allChannels))
            e.Handled = true;
    }

    // ----- Color Match host -----
    // The Color Studio's Color Match bar reaches the window only through IColorMatchHost (explicit members below): the view model, the
    // Color Studio, the picture state, one frame capture, the player overlay as the pick surface and the ColorMatchHost canvas (topmost over
    // the picture) as its loupe layer. Pick mode ends itself on playback, seeks, edits, source views and Esc; a project tab switch ends it
    // here (EndColorMatchPicks).

    /// <summary>
    /// Creates the Color Studio's Color Match bar; <paramref name="target"/> is evaluated at use time.
    /// </summary>
    private FrameworkElement? CreateColorMatchBar(Func<ColorGradeTarget> target)
    {
        _matchBars.RemoveAll(bar => !bar.TryGetTarget(out _));
        var created = new ColorMatchBar(this, target);
        _matchBars.Add(new WeakReference<ColorMatchBar>(created));
        return created;
    }

    /// <summary>Ends any Color Match pick in progress (project tab switch: its captured frame belongs to the tab being left).</summary>
    internal void EndColorMatchPicks()
    {
        foreach (var weak in _matchBars)
        {
            if (weak.TryGetTarget(out var bar))
                bar.CancelPick();
        }
    }

    MainViewModel IColorMatchHost.ViewModel => _viewModel;

    ColorStudioPane? IColorMatchHost.Studio => _colorStudio;

    bool IColorMatchHost.IsExploded => _host.Exploded();

    bool IColorMatchHost.HasEngine => Gpu is not null;

    bool IColorMatchHost.IsPlaying => _host.Playing();

    void IColorMatchHost.Pause() => _host.Pause();

    Task<(byte[] Bgra, int Width, int Height)?> IColorMatchHost.CaptureFrameAsync() =>
        Gpu is { } engine ? engine.CaptureFrameAsync() : Task.FromResult<(byte[] Bgra, int Width, int Height)?>(null);

    Point? IColorMatchHost.PictureFocalAt(Point surfacePoint) => _host.PictureFocalAt(surfacePoint);

    FrameworkElement IColorMatchHost.PickSurface => _overlay;

    Panel IColorMatchHost.PickLayer => _host.PickLayer;

    UIElement IColorMatchHost.KeyScope => _host.Owner;
}
