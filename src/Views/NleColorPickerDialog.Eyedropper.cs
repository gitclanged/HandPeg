using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using HandPegApp.Models;
using HandPegApp.Native;
using HandPegApp.Services;
using static HandPegApp.Native.Gdi32;
using static HandPegApp.Native.Shcore;
using static HandPegApp.Native.User32;

namespace HandPegApp.Views;

// ----- Multi-monitor DPI-aware magnifying screen eyedropper (scroll-wheel 1/3/5/9 kernel + click-drag marquee area average) -----
public partial class NleColorPickerDialog
{
    private const int LoupePatchSide = 17;
    private const int LoupePatchRadius = LoupePatchSide / 2;
    private const int MarqueeMaxSide = 256;
    private const int MarqueeDragThresholdPx = 4;
    private const int EyedropperReadEveryMs = 16;
    private const int EyedropperOwedUpTimeoutMs = 2000;

    // Static global low-level mouse hook (UI thread only, active only while eyedropper is armed or swallowing owed button-up).
    private static nint _eyedropperHook;
    private static NleColorPickerDialog? _eyedropperHookOwner;
    private static bool _swallowLeftUp, _swallowRightUp;
    private static DispatcherTimer? _owedUpTimer;

    private readonly byte[] _loupePatch = new byte[LoupePatchSide * LoupePatchSide * 4];
    private byte[]? _marqueePatch;
    private nint _eyeScreenDc, _eyeMemDc, _eyeDib, _eyeOldBmp, _eyeBits;
    private nint _marqueeMemDc, _marqueeDib, _marqueeOldBmp, _marqueeBits;

    private bool _eyedropperArmed;
    private SrgbColor _preEyedropperSrgb;
    private int _kernelIndex = 1; // Default 3x3 (scroll wheel cycles 1x1, 3x3, 5x5, 9x9)
    private long _lastEyeRead;
    private bool _eyeLeftDown;
    private bool _eyeMarqueeActive;
    private NativePoint _marqueeOrigin;
    private NativePoint _marqueeCurrent;

    private DispatcherTimer? _eyePoll;
    private EyedropperLoupe? _eyeLoupe;
    private MarqueeOverlay? _marqueeOverlay;

    private bool IsEyedropperArmed => _eyedropperArmed;

    private int CurrentKernelSize => ColorSpaces.EyedropperSampleSizes[_kernelIndex];

    private void Eyedropper_Click(object sender, RoutedEventArgs e) => ToggleEyedropper();

    private void ToggleEyedropper()
    {
        if (_eyedropperArmed)
            DisarmEyedropper(revertToPrePick: true);
        else
            ArmEyedropper();
    }

    private void ArmEyedropper()
    {
        if (_eyedropperArmed)
            return;

        _eyeScreenDc = GetDC(0);
        if (_eyeScreenDc == 0)
            return;

        _eyeMemDc = CreateCompatibleDC(_eyeScreenDc);
        var info = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = LoupePatchSide,
            Height = -LoupePatchSide,
            Planes = 1,
            BitCount = 32,
        };
        _eyeDib = _eyeMemDc == 0 ? 0 : CreateDIBSection(_eyeMemDc, ref info, 0, out _eyeBits, 0, 0);
        if (_eyeDib == 0 || _eyeBits == 0)
        {
            ReleaseEyedropperGdi();
            return;
        }

        _eyeOldBmp = SelectObject(_eyeMemDc, _eyeDib);
        _preEyedropperSrgb = _srgb;
        _eyedropperArmed = true;
        _eyeLeftDown = false;
        _eyeMarqueeActive = false;
        _lastEyeRead = 0;

        EyedropperButton.Tag = "Armed";
        EyedropperText.Text = $"Pick {CurrentKernelSize}×{CurrentKernelSize}";

        InstallEyedropperHook();
        _eyePoll ??= CreateEyedropperPoll();
        _eyePoll.Start();
        SampleAtCursor(force: true);
    }

    private void DisarmEyedropper(bool revertToPrePick)
    {
        var wasArmed = _eyedropperArmed;
        _eyedropperArmed = false;
        _eyeLeftDown = false;
        _eyeMarqueeActive = false;
        _eyePoll?.Stop();

        _eyeLoupe?.Close();
        _eyeLoupe = null;
        _marqueeOverlay?.Close();
        _marqueeOverlay = null;
        ReleaseEyedropperGdi();

        if (wasArmed)
        {
            EyedropperButton.Tag = null;
            EyedropperText.Text = "Sample";
            if (revertToPrePick)
                SetFromSrgb(_preEyedropperSrgb, notifyPreview: true, preserveHues: true);
        }

        UnhookEyedropperWhenDone();
    }

    private DispatcherTimer CreateEyedropperPoll()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(EyedropperReadEveryMs) };
        timer.Tick += (_, _) =>
        {
            if (!_eyedropperArmed)
            {
                timer.Stop();
                return;
            }

            if ((GetAsyncKeyState(VkEscape) & 0x8000) != 0)
            {
                DisarmEyedropper(revertToPrePick: true);
                return;
            }

            if (_eyeMarqueeActive)
                SampleMarquee(force: false);
            else
                SampleAtCursor(force: false);
        };
        return timer;
    }

    private void StepSampleKernel(int direction)
    {
        if (!_eyedropperArmed)
            return;

        var sizes = ColorSpaces.EyedropperSampleSizes;
        _kernelIndex = Math.Clamp(_kernelIndex + (direction > 0 ? 1 : -1), 0, sizes.Length - 1);
        EyedropperText.Text = $"Pick {CurrentKernelSize}×{CurrentKernelSize}";
        if (!_eyeMarqueeActive)
            SampleAtCursor(force: true);
    }

    private bool SampleAtCursor(bool force, NativePoint? explicitPoint = null)
    {
        if (!_eyedropperArmed || _eyeMemDc == 0)
            return false;

        var now = Stopwatch.GetTimestamp();
        if (!force && Stopwatch.GetElapsedTime(_lastEyeRead, now).TotalMilliseconds < EyedropperReadEveryMs)
            return false;
        _lastEyeRead = now;

        NativePoint at;
        if (explicitPoint is { } given)
            at = given;
        else if (!GetCursorPos(out at))
            return false;

        if (!BitBlt(_eyeMemDc, 0, 0, LoupePatchSide, LoupePatchSide, _eyeScreenDc, at.X - LoupePatchRadius, at.Y - LoupePatchRadius, SrcCopy))
            return false;

        _ = GdiFlush();
        Marshal.Copy(_eyeBits, _loupePatch, 0, _loupePatch.Length);
        var kernel = CurrentKernelSize;
        if (ColorSpaces.AverageBgraKernel(_loupePatch, LoupePatchSide, LoupePatchSide, LoupePatchRadius, LoupePatchRadius, kernel, linearLight: true) is not { } sampled)
            return false;

        var withAlpha = sampled with { A = _options.SupportsAlpha ? _srgb.A : (byte)255 };
        SetFromSrgb(withAlpha, notifyPreview: true, preserveHues: false);

        _eyeLoupe ??= new EyedropperLoupe();
        _eyeLoupe.Present(_loupePatch, withAlpha, at.X, at.Y, kernel, marqueeSize: null);
        return true;
    }

    private bool SampleMarquee(bool force)
    {
        if (!_eyedropperArmed || _eyeScreenDc == 0)
            return false;

        var now = Stopwatch.GetTimestamp();
        if (!force && Stopwatch.GetElapsedTime(_lastEyeRead, now).TotalMilliseconds < EyedropperReadEveryMs)
            return false;
        _lastEyeRead = now;

        var (x, y, w, h) = ColorSpaces.ComputeMarqueeBounds(_marqueeOrigin.X, _marqueeOrigin.Y, _marqueeCurrent.X, _marqueeCurrent.Y);
        _marqueeOverlay ??= new MarqueeOverlay();
        _marqueeOverlay.Present(x, y, w, h);

        if (!EnsureMarqueeSurface())
            return false;

        int sampleW, sampleH;
        if (w <= MarqueeMaxSide && h <= MarqueeMaxSide)
        {
            if (!BitBlt(_marqueeMemDc, 0, 0, w, h, _eyeScreenDc, x, y, SrcCopy))
                return false;
            (sampleW, sampleH) = (w, h);
        }
        else
        {
            // Bounded multi-monitor area sampling: 8x8 evenly distributed 16x16 tiles packed into 128x128 of the reusable DIB.
            const int grid = 8, tile = 16;
            for (var gy = 0; gy < grid; gy++)
            {
                var sy = y + (int)((gy + 0.5) * (h - tile) / grid);
                sy = Math.Clamp(sy, y, y + Math.Max(0, h - tile));
                for (var gx = 0; gx < grid; gx++)
                {
                    var sx = x + (int)((gx + 0.5) * (w - tile) / grid);
                    sx = Math.Clamp(sx, x, x + Math.Max(0, w - tile));
                    _ = BitBlt(_marqueeMemDc, gx * tile, gy * tile, tile, tile, _eyeScreenDc, sx, sy, SrcCopy);
                }
            }

            (sampleW, sampleH) = (grid * tile, grid * tile);
        }

        _ = GdiFlush();
        Marshal.Copy(_marqueeBits, _marqueePatch!, 0, _marqueePatch!.Length);
        if (ColorSpaces.AverageBgraRect(_marqueePatch!, MarqueeMaxSide * 4, MarqueeMaxSide, MarqueeMaxSide, 0, 0, sampleW, sampleH, linearLight: true) is not { } averaged)
            return false;

        // Also update the magnifying loupe image around the drag corner so crosshair stays live.
        if (_eyeMemDc != 0 && BitBlt(_eyeMemDc, 0, 0, LoupePatchSide, LoupePatchSide, _eyeScreenDc, _marqueeCurrent.X - LoupePatchRadius, _marqueeCurrent.Y - LoupePatchRadius, SrcCopy))
        {
            _ = GdiFlush();
            Marshal.Copy(_eyeBits, _loupePatch, 0, _loupePatch.Length);
        }

        var withAlpha = averaged with { A = _options.SupportsAlpha ? _srgb.A : (byte)255 };
        SetFromSrgb(withAlpha, notifyPreview: true, preserveHues: false);

        _eyeLoupe ??= new EyedropperLoupe();
        _eyeLoupe.Present(_loupePatch, withAlpha, _marqueeCurrent.X, _marqueeCurrent.Y, kernelSize: 1, marqueeSize: (w, h));
        return true;
    }

    private bool EnsureMarqueeSurface()
    {
        if (_marqueeMemDc != 0 && _marqueeBits != 0 && _marqueePatch is not null)
            return true;

        _marqueeMemDc = CreateCompatibleDC(_eyeScreenDc);
        var info = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = MarqueeMaxSide,
            Height = -MarqueeMaxSide,
            Planes = 1,
            BitCount = 32,
        };
        _marqueeDib = _marqueeMemDc == 0 ? 0 : CreateDIBSection(_marqueeMemDc, ref info, 0, out _marqueeBits, 0, 0);
        if (_marqueeDib == 0 || _marqueeBits == 0)
            return false;

        _marqueeOldBmp = SelectObject(_marqueeMemDc, _marqueeDib);
        _marqueePatch = new byte[MarqueeMaxSide * MarqueeMaxSide * 4];
        return true;
    }

    private void ReleaseEyedropperGdi()
    {
        if (_marqueeMemDc != 0 && _marqueeOldBmp != 0)
            _ = SelectObject(_marqueeMemDc, _marqueeOldBmp);
        if (_marqueeDib != 0)
            _ = DeleteObject(_marqueeDib);
        if (_marqueeMemDc != 0)
            _ = DeleteDC(_marqueeMemDc);
        (_marqueeMemDc, _marqueeDib, _marqueeOldBmp, _marqueeBits, _marqueePatch) = (0, 0, 0, 0, null);

        if (_eyeMemDc != 0 && _eyeOldBmp != 0)
            _ = SelectObject(_eyeMemDc, _eyeOldBmp);
        if (_eyeDib != 0)
            _ = DeleteObject(_eyeDib);
        if (_eyeMemDc != 0)
            _ = DeleteDC(_eyeMemDc);
        if (_eyeScreenDc != 0)
            _ = ReleaseDC(0, _eyeScreenDc);
        (_eyeScreenDc, _eyeMemDc, _eyeDib, _eyeOldBmp, _eyeBits) = (0, 0, 0, 0, 0);
    }

    private bool IsOverEyedropperButton(NativePoint screenPt)
    {
        if (!EyedropperButton.IsVisible || PresentationSource.FromVisual(EyedropperButton) is null)
            return false;
        try
        {
            var local = EyedropperButton.PointFromScreen(new Point(screenPt.X, screenPt.Y));
            return new Rect(EyedropperButton.RenderSize).Contains(local);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // ----- Global Low-Level Mouse Hook (WH_MOUSE_LL) -----

    private void InstallEyedropperHook()
    {
        UnhookEyedropper();
        unsafe
        {
            delegate* unmanaged<int, nint, nint, nint> proc = &EyedropperMouseProc;
            _eyedropperHook = SetWindowsHookEx(WhMouseLl, (nint)proc, Kernel32.GetModuleHandle(null), 0);
        }

        if (_eyedropperHook != 0)
            _eyedropperHookOwner = this;
    }

    private static void UnhookEyedropper()
    {
        _owedUpTimer?.Stop();
        if (_eyedropperHook != 0)
            _ = UnhookWindowsHookEx(_eyedropperHook);
        (_eyedropperHook, _eyedropperHookOwner, _swallowLeftUp, _swallowRightUp) = (0, null, false, false);
    }

    private void UnhookEyedropperWhenDone()
    {
        if (!ReferenceEquals(_eyedropperHookOwner, this) || _eyedropperArmed)
            return;
        if (!_swallowLeftUp && !_swallowRightUp)
        {
            UnhookEyedropper();
            return;
        }

        _owedUpTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(EyedropperOwedUpTimeoutMs) };
        _owedUpTimer.Tick -= OnOwedUpTimeout;
        _owedUpTimer.Tick += OnOwedUpTimeout;
        _owedUpTimer.Stop();
        _owedUpTimer.Start();
    }

    private static void OnOwedUpTimeout(object? sender, EventArgs e)
    {
        _owedUpTimer?.Stop();
        if (_eyedropperHookOwner is { _eyedropperArmed: false })
            UnhookEyedropper();
    }

    [UnmanagedCallersOnly]
    private static unsafe nint EyedropperMouseProc(int code, nint wParam, nint lParam)
    {
        try
        {
            if (code >= 0 && _eyedropperHookOwner is { } owner)
            {
                var info = *(MsllHookStruct*)lParam;
                if (owner.HandleHookMessage((int)wParam, info))
                    return 1;
            }
        }
        catch (Exception)
        {
            // Never throw across native hook boundary.
        }

        return CallNextHookEx(0, code, wParam, lParam);
    }

    private bool HandleHookMessage(int message, MsllHookStruct info)
    {
        switch (message)
        {
            case WmLButtonDown when _eyedropperArmed:
                _swallowLeftUp = true;
                _eyeLeftDown = true;
                _eyeMarqueeActive = false;
                _marqueeOrigin = info.Point;
                _marqueeCurrent = info.Point;
                return true;

            case WmMouseMove when _eyedropperArmed && _eyeLeftDown:
                _marqueeCurrent = info.Point;
                if (!_eyeMarqueeActive && (Math.Abs(info.Point.X - _marqueeOrigin.X) >= MarqueeDragThresholdPx
                    || Math.Abs(info.Point.Y - _marqueeOrigin.Y) >= MarqueeDragThresholdPx))
                {
                    _eyeMarqueeActive = true;
                    _ = Dispatcher.InvokeAsync(() => SampleMarquee(force: true), DispatcherPriority.Input);
                }
                return false;

            case WmLButtonUp when _swallowLeftUp:
                _swallowLeftUp = false;
                if (_eyedropperArmed && _eyeLeftDown)
                {
                    var endPt = info.Point;
                    var wasMarquee = _eyeMarqueeActive;
                    _eyeLeftDown = false;
                    _marqueeCurrent = endPt;
                    _ = Dispatcher.InvokeAsync(() => CommitEyedropperRelease(endPt, wasMarquee), DispatcherPriority.Input);
                }
                else
                {
                    _ = Dispatcher.InvokeAsync(UnhookEyedropperWhenDone, DispatcherPriority.Input);
                }

                return true;

            case WmMouseWheel when _eyedropperArmed:
                var delta = unchecked((short)(info.MouseData >> 16));
                if (delta != 0)
                    _ = Dispatcher.InvokeAsync(() => StepSampleKernel(delta), DispatcherPriority.Input);
                return true;

            case WmRButtonDown when _eyedropperArmed:
                _swallowRightUp = true;
                _ = Dispatcher.InvokeAsync(() => DisarmEyedropper(revertToPrePick: true), DispatcherPriority.Input);
                return true;

            case WmRButtonUp when _swallowRightUp:
                _swallowRightUp = false;
                _ = Dispatcher.InvokeAsync(UnhookEyedropperWhenDone, DispatcherPriority.Input);
                return true;

            default:
                return false;
        }
    }

    private void CommitEyedropperRelease(NativePoint endPoint, bool wasMarquee)
    {
        if (!_eyedropperArmed)
        {
            UnhookEyedropperWhenDone();
            return;
        }

        if (wasMarquee)
        {
            _ = SampleMarquee(force: true);
            DisarmEyedropper(revertToPrePick: false);
            return;
        }

        if (IsOverEyedropperButton(endPoint))
        {
            DisarmEyedropper(revertToPrePick: true);
            return;
        }

        _ = SampleAtCursor(force: true, explicitPoint: endPoint);
        DisarmEyedropper(revertToPrePick: false);
    }

    // ----- Topmost Click-Through Crosshair Magnifying Loupe (WDA_EXCLUDEFROMCAPTURE) -----

    private sealed class EyedropperLoupe : Window
    {
        private const double PictureSide = 136, SwatchHeight = 16, ReadoutHeight = 36, Gap = 20;

        private static readonly Brush FrameBrush = UiBrushes.Frozen(0x3A, 0x3A, 0x44);
        private static readonly Brush GroundBrush = UiBrushes.Frozen(0x18, 0x18, 0x1C);
        private static readonly Brush CrosshairBrush = UiBrushes.Frozen(0x90, 0xFF, 0xFF, 0xFF);
        private static readonly Brush KernelOutlineBrush = UiBrushes.Frozen(0x22, 0xE6, 0xFF);
        private static readonly Brush KernelDarkBrush = UiBrushes.Frozen(0xD0, 0x00, 0x00, 0x00);
        private static readonly Brush TextPrimary = UiBrushes.Frozen(0xF4, 0xF4, 0xF8);
        private static readonly Brush TextMuted = UiBrushes.Frozen(0xA8, 0xAA, 0xB4);

        private readonly WriteableBitmap _bitmap = new(LoupePatchSide, LoupePatchSide, 96, 96, PixelFormats.Bgr32, null);
        private readonly SolidColorBrush _swatchBrush = new(Colors.Black);
        private readonly Canvas _reticleCanvas = new() { IsHitTestVisible = false };
        private readonly Rectangle _kernelOuter = new() { Stroke = KernelDarkBrush, StrokeThickness = 2.5 };
        private readonly Rectangle _kernelInner = new() { Stroke = KernelOutlineBrush, StrokeThickness = 1.2 };
        private readonly Line _crossH = new() { Stroke = CrosshairBrush, StrokeThickness = 0.75 };
        private readonly Line _crossV = new() { Stroke = CrosshairBrush, StrokeThickness = 0.75 };
        private readonly TextBlock _modeLine = new() { FontFamily = new FontFamily("Consolas"), FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary };
        private readonly TextBlock _detailLine = new() { FontFamily = new FontFamily("Consolas"), FontSize = 9.5, Foreground = TextMuted };
        private nint _hwnd;

        public EyedropperLoupe()
        {
            UiScale.SetKeepsItsSize(this, true);
            (WindowStyle, ResizeMode, ShowInTaskbar, ShowActivated, Topmost, Focusable, IsHitTestVisible) =
                (WindowStyle.None, ResizeMode.NoResize, false, false, true, false, false);
            (Left, Top, Width, Height) = (-32000, -32000, PictureSide, PictureSide + SwatchHeight + ReadoutHeight);
            (Background, BorderBrush, BorderThickness) = (GroundBrush, FrameBrush, new Thickness(1));

            var image = new Image { Source = _bitmap, Stretch = Stretch.Fill };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);

            _reticleCanvas.Children.Add(_crossH);
            _reticleCanvas.Children.Add(_crossV);
            _reticleCanvas.Children.Add(_kernelOuter);
            _reticleCanvas.Children.Add(_kernelInner);

            var pictureGrid = new Grid();
            pictureGrid.Children.Add(image);
            pictureGrid.Children.Add(_reticleCanvas);

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(SwatchHeight) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ReadoutHeight) });
            root.Children.Add(pictureGrid);

            var swatch = new Border { Background = _swatchBrush };
            Grid.SetRow(swatch, 1);
            root.Children.Add(swatch);

            var readout = new StackPanel { Margin = new Thickness(5, 3, 5, 2), VerticalAlignment = VerticalAlignment.Center };
            readout.Children.Add(_modeLine);
            readout.Children.Add(_detailLine);
            var view = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left, Child = readout };
            Grid.SetRow(view, 2);
            root.Children.Add(view);

            Content = root;
        }

        public void Present(byte[] patch, SrgbColor color, int screenX, int screenY, int kernelSize, (int W, int H)? marqueeSize)
        {
            _bitmap.WritePixels(new Int32Rect(0, 0, LoupePatchSide, LoupePatchSide), patch, LoupePatchSide * 4, 0);
            _swatchBrush.Color = Color.FromRgb(color.R, color.G, color.B);

            var hex = ColorSpaces.FormatHex(color);
            var lch = ColorSpaces.SrgbToOkLch(color);
            _modeLine.Text = marqueeSize is { } m
                ? string.Create(CultureInfo.InvariantCulture, $"AREA {m.W}×{m.H} · {hex}")
                : string.Create(CultureInfo.InvariantCulture, $"{kernelSize}×{kernelSize} · {hex}");
            _detailLine.Text = string.Create(CultureInfo.InvariantCulture,
                $"RGB {color.R},{color.G},{color.B} · L{lch.L * 100:0} C{lch.C:0.00}");

            if (_hwnd == 0)
            {
                _hwnd = new WindowInteropHelper(this).EnsureHandle();
                _ = SetWindowDisplayAffinity(_hwnd, WdaExcludeFromCapture);
                _ = SetWindowLongPtr(_hwnd, GwlExStyle, GetWindowLongPtr(_hwnd, GwlExStyle) | WsExTransparent | WsExNoActivate | WsExToolWindow);
                Show();
            }

            Place(screenX, screenY);
            UpdateReticle(kernelSize);
        }

        private void UpdateReticle(int kernelSize)
        {
            var side = _reticleCanvas.ActualWidth;
            if (side <= 1)
                side = PictureSide - 2;

            var mid = side * 0.5;
            (_crossH.X1, _crossH.Y1, _crossH.X2, _crossH.Y2) = (0, mid, side, mid);
            (_crossV.X1, _crossV.Y1, _crossV.X2, _crossV.Y2) = (mid, 0, mid, side);

            var boxSide = Math.Clamp(side * kernelSize / LoupePatchSide, 6, side - 2);
            var offset = (side - boxSide) * 0.5;
            (_kernelOuter.Width, _kernelOuter.Height) = (boxSide, boxSide);
            (_kernelInner.Width, _kernelInner.Height) = (boxSide, boxSide);
            Canvas.SetLeft(_kernelOuter, offset);
            Canvas.SetTop(_kernelOuter, offset);
            Canvas.SetLeft(_kernelInner, offset);
            Canvas.SetTop(_kernelInner, offset);
        }

        private void Place(int x, int y)
        {
            var monitor = MonitorFromPoint(new NativePoint { X = x, Y = y }, MonitorDefaultToNearest);
            var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;
            var content = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var rowScale = content > 0 ? content : scale;
            var width = (int)Math.Round(PictureSide * scale);
            var height = width + (int)Math.Round((SwatchHeight + ReadoutHeight) * rowScale);
            var gap = (int)Math.Round(Gap * scale);

            var work = TryMonitorInfo(monitor, out var info)
                ? info.Work
                : new NativeRect { Left = int.MinValue / 2, Top = int.MinValue / 2, Right = int.MaxValue / 2, Bottom = int.MaxValue / 2 };

            var left = x + gap + width <= work.Right ? x + gap : x - gap - width;
            var top = y + gap + height <= work.Bottom ? y + gap : y - gap - height;
            _ = SetWindowPos(_hwnd, HwndTopmost, left, top, width, height, SwpNoActivate | SwpShowWindow);
        }
    }

    // ----- Topmost Click-Through Marquee Selection Box (WDA_EXCLUDEFROMCAPTURE) -----

    private sealed class MarqueeOverlay : Window
    {
        private static readonly Brush OuterStroke = UiBrushes.Frozen(0xC8, 0x00, 0x00, 0x00);
        private static readonly Brush InnerStroke = UiBrushes.Frozen(0x22, 0xE6, 0xFF);
        private static readonly Brush SubtleFill = UiBrushes.Frozen(0x18, 0x22, 0xE6, 0xFF);
        private nint _hwnd;

        public MarqueeOverlay()
        {
            UiScale.SetKeepsItsSize(this, true);
            (WindowStyle, ResizeMode, ShowInTaskbar, ShowActivated, Topmost, Focusable, IsHitTestVisible, AllowsTransparency) =
                (WindowStyle.None, ResizeMode.NoResize, false, false, true, false, false, true);
            Background = Brushes.Transparent;
            (Left, Top, Width, Height) = (-32000, -32000, 10, 10);

            Content = new Border
            {
                BorderBrush = OuterStroke,
                BorderThickness = new Thickness(1),
                Child = new Border
                {
                    BorderBrush = InnerStroke,
                    BorderThickness = new Thickness(1),
                    Background = SubtleFill,
                },
            };
        }

        public void Present(int x, int y, int width, int height)
        {
            if (_hwnd == 0)
            {
                _hwnd = new WindowInteropHelper(this).EnsureHandle();
                _ = SetWindowDisplayAffinity(_hwnd, WdaExcludeFromCapture);
                _ = SetWindowLongPtr(_hwnd, GwlExStyle, GetWindowLongPtr(_hwnd, GwlExStyle) | WsExTransparent | WsExNoActivate | WsExToolWindow);
                Show();
            }

            // Expand by 2 px on each side so border surrounds the exact sampled pixels cleanly.
            _ = SetWindowPos(_hwnd, HwndTopmost, x - 2, y - 2, Math.Max(width + 4, 6), Math.Max(height + 4, 6), SwpNoActivate | SwpShowWindow);
        }
    }
}
