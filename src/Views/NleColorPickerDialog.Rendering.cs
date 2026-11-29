using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using HandPegApp.Models;
using HandPegApp.Services;

namespace HandPegApp.Views;

// ----- 2D OKLCH/HSV color plane, Hue/Alpha rails, channel sliders, and Shift+Drag precision scrub -----
public partial class NleColorPickerDialog
{
    private const int PlaneW = 224, PlaneH = 140;
    private const int HueW = 4, HueH = 180;
    private const double PrecisionFactor = 0.15;

    private WriteableBitmap _planeBitmap = null!;
    private byte[] _planePixels = null!;
    private WriteableBitmap _hueBitmap = null!;
    private byte[] _huePixels = null!;

    // Drag tracking state (incremental delta so toggling Shift mid-drag is seamless with zero jump).
    private bool _draggingPlane;
    private Point _planeLastPos;
    private double _planeX, _planeY;

    private bool _draggingHue;
    private double _hueLastY;
    private double _hueDragNorm;

    private bool _draggingAlpha;
    private double _alphaLastY;
    private double _alphaDragNorm;

    private int _draggingChannel = -1;
    private double _channelLastX;
    private double _channelDragNorm;

    // Numeric TextBox horizontal scrub state.
    private TextBox? _scrubBox;
    private int _scrubChannel = -1;
    private Point _scrubStartPos;
    private double _scrubLastX;
    private double _scrubValue;
    private bool _scrubActive;

    private void InitBitmaps()
    {
        _planeBitmap = new WriteableBitmap(PlaneW, PlaneH, 96, 96, PixelFormats.Bgr32, null);
        _planePixels = new byte[PlaneW * PlaneH * 4];
        PlaneImage.Source = _planeBitmap;

        _hueBitmap = new WriteableBitmap(HueW, HueH, 96, 96, PixelFormats.Bgr32, null);
        _huePixels = new byte[HueW * HueH * 4];
        HueImage.Source = _hueBitmap;

        PlaneHost.SizeChanged += (_, _) => UpdatePlaneAndRailCursors();
        Ch0Track.SizeChanged += (_, _) => UpdateChannelControls();

        RenderHueRail();
    }

    // ----- WriteableBitmap Plane & Hue Rail Rendering -----

    private void RenderColorPlane()
    {
        if (_planePixels is null)
            return;

        if (_planeIsOklch)
            RenderOklchPlane();
        else
            RenderHsvPlane();

        _planeBitmap.WritePixels(new Int32Rect(0, 0, PlaneW, PlaneH), _planePixels, PlaneW * 4, 0);
    }

    private void RenderOklchPlane()
    {
        var rad = ColorSpaces.WrapHue(_okLchHue) * (Math.PI / 180.0);
        var (cosH, sinH) = (Math.Cos(rad), Math.Sin(rad));
        var buf = _planePixels;

        for (var y = 0; y < PlaneH; y++)
        {
            var l = 1.0 - y / (double)(PlaneH - 1);
            var maxC = ColorSpaces.MaxInGamutChroma(l, _okLchHue);
            var row = y * PlaneW * 4;
            for (var x = 0; x < PlaneW; x++)
            {
                var c = x / (double)(PlaneW - 1) * OklchMaxDisplayChroma;
                var at = row + x * 4;
                if (c <= maxC + 1e-5)
                {
                    var lin = ColorSpaces.OkLabToLinear(new OkLabColor(l, c * cosH, c * sinH));
                    var r = (byte)Math.Clamp((int)Math.Round(ColorSpaces.LinearToSrgb(Math.Max(0.0, lin.R)) * 255.0), 0, 255);
                    var g = (byte)Math.Clamp((int)Math.Round(ColorSpaces.LinearToSrgb(Math.Max(0.0, lin.G)) * 255.0), 0, 255);
                    var b = (byte)Math.Clamp((int)Math.Round(ColorSpaces.LinearToSrgb(Math.Max(0.0, lin.B)) * 255.0), 0, 255);
                    buf[at] = b;
                    buf[at + 1] = g;
                    buf[at + 2] = r;
                    buf[at + 3] = 255;
                }
                else
                {
                    // Crisp 1-pixel gamut cusp contour, then subtle out-of-gamut dark hatch.
                    var dist = c - maxC;
                    if (dist < OklchMaxDisplayChroma / PlaneW * 1.35)
                    {
                        buf[at] = 110;
                        buf[at + 1] = 110;
                        buf[at + 2] = 118;
                        buf[at + 3] = 255;
                    }
                    else
                    {
                        var stripe = ((x + y) & 4) == 0 ? (byte)28 : (byte)22;
                        buf[at] = (byte)(stripe + 4);
                        buf[at + 1] = stripe;
                        buf[at + 2] = stripe;
                        buf[at + 3] = 255;
                    }
                }
            }
        }
    }

    private void RenderHsvPlane()
    {
        var h = _hsvHue;
        var buf = _planePixels;
        for (var y = 0; y < PlaneH; y++)
        {
            var v = 1.0 - y / (double)(PlaneH - 1);
            var row = y * PlaneW * 4;
            for (var x = 0; x < PlaneW; x++)
            {
                var s = x / (double)(PlaneW - 1);
                var (rn, gn, bn) = ColorSpaces.HsvToSrgbNormalized(h, s, v);
                var at = row + x * 4;
                buf[at] = (byte)Math.Round(bn * 255.0);
                buf[at + 1] = (byte)Math.Round(gn * 255.0);
                buf[at + 2] = (byte)Math.Round(rn * 255.0);
                buf[at + 3] = 255;
            }
        }
    }

    private void RenderHueRail()
    {
        if (_huePixels is null)
            return;

        var buf = _huePixels;
        for (var y = 0; y < HueH; y++)
        {
            var h = y / (double)(HueH - 1) * 360.0;
            SrgbColor c;
            if (_planeIsOklch)
            {
                const double refL = 0.72;
                var maxC = ColorSpaces.MaxInGamutChroma(refL, h);
                c = ColorSpaces.OkLchToSrgb(new OkLchColor(refL, maxC, h), gamutClamp: false);
            }
            else
            {
                c = ColorSpaces.HsvToSrgb(new HsvColor(h, 1.0, 1.0));
            }

            var row = y * HueW * 4;
            for (var x = 0; x < HueW; x++)
            {
                var at = row + x * 4;
                buf[at] = c.B;
                buf[at + 1] = c.G;
                buf[at + 2] = c.R;
                buf[at + 3] = 255;
            }
        }

        _hueBitmap.WritePixels(new Int32Rect(0, 0, HueW, HueH), _huePixels, HueW * 4, 0);
    }

    // ----- Cursor & Channel Visual Sync -----

    private void UpdatePlaneAndRailCursors()
    {
        var pw = PlaneHost.ActualWidth - 2;
        var ph = PlaneHost.ActualHeight - 2;
        if (pw > 1 && ph > 1)
        {
            var nx = _planeIsOklch ? Math.Clamp(_okLch.C / OklchMaxDisplayChroma, 0.0, 1.0) : ColorSpaces.Clamp01(_hsv.S);
            var ny = _planeIsOklch ? 1.0 - ColorSpaces.Clamp01(_okLch.L) : 1.0 - ColorSpaces.Clamp01(_hsv.V);
            var cx = nx * pw;
            var cy = ny * ph;
            Canvas.SetLeft(PlaneCursorOuter, cx - PlaneCursorOuter.Width * 0.5);
            Canvas.SetTop(PlaneCursorOuter, cy - PlaneCursorOuter.Height * 0.5);
            Canvas.SetLeft(PlaneCursorInner, cx - PlaneCursorInner.Width * 0.5);
            Canvas.SetTop(PlaneCursorInner, cy - PlaneCursorInner.Height * 0.5);
        }

        var hh = HueHost.ActualHeight - 2;
        if (hh > 1)
        {
            var hueNorm = (_planeIsOklch ? _okLchHue : _hsvHue) / 360.0;
            Canvas.SetLeft(HueThumb, -1);
            Canvas.SetTop(HueThumb, Math.Clamp(hueNorm * hh - HueThumb.Height * 0.5, 0, hh - HueThumb.Height));
        }

        if (_options.SupportsAlpha)
        {
            var ah = AlphaHost.ActualHeight - 2;
            if (ah > 1)
            {
                var alphaNorm = 1.0 - _srgb.An;
                Canvas.SetLeft(AlphaThumb, -1);
                Canvas.SetTop(AlphaThumb, Math.Clamp(alphaNorm * ah - AlphaThumb.Height * 0.5, 0, ah - AlphaThumb.Height));
            }

            AlphaGradientRect.Fill = UiBrushes.Frozen(new LinearGradientBrush(
                Color.FromArgb(255, _srgb.R, _srgb.G, _srgb.B),
                Color.FromArgb(0, _srgb.R, _srgb.G, _srgb.B),
                90));
        }
    }

    private void UpdateChannelControls()
    {
        if (_activeTab == SpaceTab.Hex)
            return;

        switch (_activeTab)
        {
            case SpaceTab.Oklch:
                Ch0Label.Text = "L %";
                Ch1Label.Text = "C";
                Ch2Label.Text = "H °";
                SetChannelVisual(0, _okLch.L, string.Create(CultureInfo.InvariantCulture, $"{_okLch.L * 100.0:0.0}"),
                    BuildGradient(t => ColorSpaces.OkLchToSrgb(new OkLchColor(t, _okLch.C, _okLchHue))));
                SetChannelVisual(1, Math.Clamp(_okLch.C / OklchMaxDisplayChroma, 0.0, 1.0),
                    string.Create(CultureInfo.InvariantCulture, $"{_okLch.C:0.000}"),
                    BuildGradient(t => ColorSpaces.OkLchToSrgb(new OkLchColor(_okLch.L, t * OklchMaxDisplayChroma, _okLchHue))));
                SetChannelVisual(2, _okLchHue / 360.0, string.Create(CultureInfo.InvariantCulture, $"{_okLchHue:0.0}"),
                    BuildGradient(t => ColorSpaces.OkLchToSrgb(new OkLchColor(0.72, ColorSpaces.MaxInGamutChroma(0.72, t * 360.0), t * 360.0)), stops: 12));
                break;

            case SpaceTab.Srgb:
                Ch0Label.Text = "R";
                Ch1Label.Text = "G";
                Ch2Label.Text = "B";
                SetChannelVisual(0, _srgb.Rn, _srgb.R.ToString(CultureInfo.InvariantCulture),
                    BuildGradient(t => new SrgbColor((byte)Math.Round(t * 255), _srgb.G, _srgb.B), stops: 2));
                SetChannelVisual(1, _srgb.Gn, _srgb.G.ToString(CultureInfo.InvariantCulture),
                    BuildGradient(t => new SrgbColor(_srgb.R, (byte)Math.Round(t * 255), _srgb.B), stops: 2));
                SetChannelVisual(2, _srgb.Bn, _srgb.B.ToString(CultureInfo.InvariantCulture),
                    BuildGradient(t => new SrgbColor(_srgb.R, _srgb.G, (byte)Math.Round(t * 255)), stops: 2));
                break;

            case SpaceTab.Linear:
                Ch0Label.Text = "Lin R";
                Ch1Label.Text = "Lin G";
                Ch2Label.Text = "Lin B";
                SetChannelVisual(0, _linear.R, string.Create(CultureInfo.InvariantCulture, $"{_linear.R:0.0000}"),
                    BuildGradient(t => ColorSpaces.LinearToSrgb(new LinearRgb(t, _linear.G, _linear.B))));
                SetChannelVisual(1, _linear.G, string.Create(CultureInfo.InvariantCulture, $"{_linear.G:0.0000}"),
                    BuildGradient(t => ColorSpaces.LinearToSrgb(new LinearRgb(_linear.R, t, _linear.B))));
                SetChannelVisual(2, _linear.B, string.Create(CultureInfo.InvariantCulture, $"{_linear.B:0.0000}"),
                    BuildGradient(t => ColorSpaces.LinearToSrgb(new LinearRgb(_linear.R, _linear.G, t))));
                break;
        }

        if (_options.SupportsAlpha)
        {
            var alphaText = _activeTab == SpaceTab.Srgb
                ? _srgb.A.ToString(CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{_srgb.An:0.000}");
            var alphaGrad = UiBrushes.Frozen(new LinearGradientBrush(
                Color.FromArgb(0, _srgb.R, _srgb.G, _srgb.B),
                Color.FromArgb(255, _srgb.R, _srgb.G, _srgb.B),
                0));
            SetChannelVisual(3, _srgb.An, alphaText, alphaGrad);
        }
    }

    private void SetChannelVisual(int index, double norm, string text, Brush fill)
    {
        var (track, rect, thumb, box) = index switch
        {
            0 => (Ch0Track, Ch0Fill, Ch0Thumb, Ch0Box),
            1 => (Ch1Track, Ch1Fill, Ch1Thumb, Ch1Box),
            2 => (Ch2Track, Ch2Fill, Ch2Thumb, Ch2Box),
            _ => (Ch3Track, Ch3Fill, Ch3Thumb, Ch3Box),
        };

        rect.Fill = fill;
        var w = track.ActualWidth - 2;
        if (w > 1)
            Canvas.SetLeft(thumb, Math.Clamp(ColorSpaces.Clamp01(norm) * w - thumb.Width * 0.5, 0, Math.Max(0, w - thumb.Width)));
        if (!box.IsKeyboardFocusWithin)
            box.Text = text;
    }

    private static LinearGradientBrush BuildGradient(Func<double, SrgbColor> sample, int stops = 6)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        for (var i = 0; i <= stops; i++)
        {
            var t = i / (double)stops;
            var c = sample(t);
            brush.GradientStops.Add(new GradientStop(Color.FromRgb(c.R, c.G, c.B), t));
        }

        return UiBrushes.Frozen(brush);
    }

    // ----- 2D Plane Pointer Handling (with Shift+Drag Precision Scrub) -----

    private static bool IsPrecisionHeld => (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

    private void Plane_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var pos = e.GetPosition(PlaneHost);
        var w = Math.Max(PlaneHost.ActualWidth - 2, 1);
        var h = Math.Max(PlaneHost.ActualHeight - 2, 1);
        _draggingPlane = true;
        _planeLastPos = pos;
        _planeX = Math.Clamp((pos.X - 1) / w, 0.0, 1.0);
        _planeY = Math.Clamp((pos.Y - 1) / h, 0.0, 1.0);
        PlaneHost.CaptureMouse();
        ApplyPlaneCoords(_planeX, _planeY);
    }

    private void Plane_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingPlane)
            return;

        var pos = e.GetPosition(PlaneHost);
        var w = Math.Max(PlaneHost.ActualWidth - 2, 1);
        var h = Math.Max(PlaneHost.ActualHeight - 2, 1);
        var factor = IsPrecisionHeld ? PrecisionFactor : 1.0;
        _planeX = Math.Clamp(_planeX + (pos.X - _planeLastPos.X) / w * factor, 0.0, 1.0);
        _planeY = Math.Clamp(_planeY + (pos.Y - _planeLastPos.Y) / h * factor, 0.0, 1.0);
        _planeLastPos = pos;
        ApplyPlaneCoords(_planeX, _planeY);
    }

    private void Plane_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingPlane)
            return;

        _draggingPlane = false;
        PlaneHost.ReleaseMouseCapture();
    }

    private void ApplyPlaneCoords(double nx, double ny)
    {
        if (_planeIsOklch)
        {
            var l = 1.0 - ny;
            var c = nx * OklchMaxDisplayChroma;
            SetFromOkLch(new OkLchColor(l, c, _okLchHue, _okLch.Alpha), notifyPreview: true, hueChanged: false);
        }
        else
        {
            SetFromHsv(new HsvColor(_hsvHue, nx, 1.0 - ny, _hsv.A), notifyPreview: true, hueChanged: false);
        }
    }

    // ----- Hue Rail Pointer Handling -----

    private void Hue_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var pos = e.GetPosition(HueHost);
        var h = Math.Max(HueHost.ActualHeight - 2, 1);
        _draggingHue = true;
        _hueLastY = pos.Y;
        _hueDragNorm = Math.Clamp((pos.Y - 1) / h, 0.0, 1.0);
        HueHost.CaptureMouse();
        ApplyHueNorm(_hueDragNorm);
    }

    private void Hue_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingHue)
            return;

        var pos = e.GetPosition(HueHost);
        var h = Math.Max(HueHost.ActualHeight - 2, 1);
        var factor = IsPrecisionHeld ? PrecisionFactor : 1.0;
        _hueDragNorm = Math.Clamp(_hueDragNorm + (pos.Y - _hueLastY) / h * factor, 0.0, 1.0);
        _hueLastY = pos.Y;
        ApplyHueNorm(_hueDragNorm);
    }

    private void Hue_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingHue)
            return;

        _draggingHue = false;
        HueHost.ReleaseMouseCapture();
    }

    private void ApplyHueNorm(double norm)
    {
        var degrees = norm * 359.99;
        if (_planeIsOklch)
            SetFromOkLch(_okLch with { H = degrees }, notifyPreview: true, hueChanged: true);
        else
            SetFromHsv(_hsv with { H = degrees }, notifyPreview: true, hueChanged: true);
    }

    // ----- Alpha Rail Pointer Handling -----

    private void Alpha_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var pos = e.GetPosition(AlphaHost);
        var h = Math.Max(AlphaHost.ActualHeight - 2, 1);
        _draggingAlpha = true;
        _alphaLastY = pos.Y;
        _alphaDragNorm = Math.Clamp((pos.Y - 1) / h, 0.0, 1.0);
        AlphaHost.CaptureMouse();
        ApplyAlphaNorm(1.0 - _alphaDragNorm);
    }

    private void Alpha_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingAlpha)
            return;

        var pos = e.GetPosition(AlphaHost);
        var h = Math.Max(AlphaHost.ActualHeight - 2, 1);
        var factor = IsPrecisionHeld ? PrecisionFactor : 1.0;
        _alphaDragNorm = Math.Clamp(_alphaDragNorm + (pos.Y - _alphaLastY) / h * factor, 0.0, 1.0);
        _alphaLastY = pos.Y;
        ApplyAlphaNorm(1.0 - _alphaDragNorm);
    }

    private void Alpha_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingAlpha)
            return;

        _draggingAlpha = false;
        AlphaHost.ReleaseMouseCapture();
    }

    private void ApplyAlphaNorm(double alpha01)
    {
        var aByte = (byte)Math.Clamp((int)Math.Round(alpha01 * 255.0), 0, 255);
        SetFromSrgb(_srgb with { A = aByte }, notifyPreview: true, preserveHues: true);
    }

    // ----- Channel Slider Track Dragging -----

    private void ChannelTrack_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: string tag } track || !int.TryParse(tag, out var ch))
            return;

        e.Handled = true;
        var pos = e.GetPosition(track);
        var w = Math.Max(track.ActualWidth - 2, 1);
        _draggingChannel = ch;
        _channelLastX = pos.X;
        _channelDragNorm = Math.Clamp((pos.X - 1) / w, 0.0, 1.0);
        track.CaptureMouse();
        ApplyChannelNorm(ch, _channelDragNorm);
    }

    private void ChannelTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingChannel < 0 || sender is not Border track)
            return;

        var pos = e.GetPosition(track);
        var w = Math.Max(track.ActualWidth - 2, 1);
        var factor = IsPrecisionHeld ? PrecisionFactor : 1.0;
        _channelDragNorm = Math.Clamp(_channelDragNorm + (pos.X - _channelLastX) / w * factor, 0.0, 1.0);
        _channelLastX = pos.X;
        ApplyChannelNorm(_draggingChannel, _channelDragNorm);
    }

    private void ChannelTrack_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingChannel < 0 || sender is not Border track)
            return;

        _draggingChannel = -1;
        track.ReleaseMouseCapture();
    }

    private void ApplyChannelNorm(int channel, double norm)
    {
        norm = ColorSpaces.Clamp01(norm);
        if (channel == 3)
        {
            ApplyAlphaNorm(norm);
            return;
        }

        switch (_activeTab)
        {
            case SpaceTab.Oklch:
                if (channel == 0) SetFromOkLch(_okLch with { L = norm }, true, hueChanged: false);
                else if (channel == 1) SetFromOkLch(_okLch with { C = norm * OklchMaxDisplayChroma }, true, hueChanged: false);
                else SetFromOkLch(_okLch with { H = norm * 359.99 }, true, hueChanged: true);
                break;

            case SpaceTab.Srgb:
                var b = (byte)Math.Clamp((int)Math.Round(norm * 255.0), 0, 255);
                SetFromSrgb(channel switch
                {
                    0 => _srgb with { R = b },
                    1 => _srgb with { G = b },
                    _ => _srgb with { B = b },
                }, notifyPreview: true, preserveHues: true);
                break;

            case SpaceTab.Linear:
                SetFromLinear(channel switch
                {
                    0 => _linear with { R = norm },
                    1 => _linear with { G = norm },
                    _ => _linear with { B = norm },
                }, notifyPreview: true);
                break;
        }
    }

    // ----- Numeric ScrubBox Drag & Direct Typing -----

    private void ScrubBox_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox { Tag: string tag } box || box.IsKeyboardFocusWithin || !int.TryParse(tag, out var ch))
            return;

        e.Handled = true;
        _scrubBox = box;
        _scrubChannel = ch;
        _scrubStartPos = e.GetPosition(this);
        _scrubLastX = _scrubStartPos.X;
        _scrubValue = ReadChannelDisplayValue(ch);
        _scrubActive = false;
        box.CaptureMouse();
    }

    private void ScrubBox_MouseMove(object sender, MouseEventArgs e)
    {
        if (!ReferenceEquals(sender, _scrubBox) || _scrubChannel < 0)
            return;

        var pos = e.GetPosition(this);
        if (!_scrubActive)
        {
            if (Math.Abs(pos.X - _scrubStartPos.X) < 3.0)
                return;
            _scrubActive = true;
        }

        var dx = pos.X - _scrubLastX;
        _scrubLastX = pos.X;
        var (min, max, step) = ChannelRange(_scrubChannel);
        var mult = IsPrecisionHeld ? 0.1 : (Keyboard.Modifiers & ModifierKeys.Control) != 0 ? 5.0 : 1.0;
        _scrubValue = Math.Clamp(_scrubValue + dx * step * mult, min, max);
        ApplyChannelDisplayValue(_scrubChannel, _scrubValue);
    }

    private void ScrubBox_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!ReferenceEquals(sender, _scrubBox))
            return;

        var box = _scrubBox;
        var dragged = _scrubActive;
        _scrubBox = null;
        _scrubChannel = -1;
        _scrubActive = false;
        box.ReleaseMouseCapture();

        if (!dragged)
        {
            box.Focus();
            box.SelectAll();
        }
    }

    private void ChannelBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box)
        {
            e.Handled = true;
            CommitChannelBox(box);
            Keyboard.ClearFocus();
        }
    }

    private void ChannelBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
            CommitChannelBox(box);
    }

    private void CommitChannelBox(TextBox box)
    {
        if (_updatingUi || box.Tag is not string tag || !int.TryParse(tag, out var ch))
            return;

        var cleaned = box.Text.Trim().TrimEnd('%', '°');
        if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
            ApplyChannelDisplayValue(ch, value);
        else
            UpdateChannelControls();
    }

    private double ReadChannelDisplayValue(int channel)
    {
        if (channel == 3)
            return _activeTab == SpaceTab.Srgb ? _srgb.A : _srgb.An;

        return (_activeTab, channel) switch
        {
            (SpaceTab.Oklch, 0) => _okLch.L * 100.0,
            (SpaceTab.Oklch, 1) => _okLch.C,
            (SpaceTab.Oklch, 2) => _okLchHue,
            (SpaceTab.Srgb, 0) => _srgb.R,
            (SpaceTab.Srgb, 1) => _srgb.G,
            (SpaceTab.Srgb, 2) => _srgb.B,
            (SpaceTab.Linear, 0) => _linear.R,
            (SpaceTab.Linear, 1) => _linear.G,
            _ => _linear.B,
        };
    }

    private (double Min, double Max, double StepPerPx) ChannelRange(int channel)
    {
        if (channel == 3)
            return _activeTab == SpaceTab.Srgb ? (0, 255, 1.0) : (0, 1, 0.005);

        return (_activeTab, channel) switch
        {
            (SpaceTab.Oklch, 0) => (0, 100, 0.4),
            (SpaceTab.Oklch, 1) => (0, OklchMaxDisplayChroma, 0.0015),
            (SpaceTab.Oklch, 2) => (0, 360, 1.0),
            (SpaceTab.Srgb, _) => (0, 255, 1.0),
            _ => (0, 1, 0.004),
        };
    }

    private void ApplyChannelDisplayValue(int channel, double value)
    {
        var (min, max, _) = ChannelRange(channel);
        value = Math.Clamp(value, min, max);
        if (channel == 3)
        {
            ApplyAlphaNorm(_activeTab == SpaceTab.Srgb ? value / 255.0 : value);
            return;
        }

        switch (_activeTab)
        {
            case SpaceTab.Oklch:
                if (channel == 0) SetFromOkLch(_okLch with { L = value / 100.0 }, true, hueChanged: false);
                else if (channel == 1) SetFromOkLch(_okLch with { C = value }, true, hueChanged: false);
                else SetFromOkLch(_okLch with { H = value }, true, hueChanged: true);
                break;

            case SpaceTab.Srgb:
                var b = (byte)Math.Clamp((int)Math.Round(value), 0, 255);
                SetFromSrgb(channel switch
                {
                    0 => _srgb with { R = b },
                    1 => _srgb with { G = b },
                    _ => _srgb with { B = b },
                }, notifyPreview: true, preserveHues: true);
                break;

            case SpaceTab.Linear:
                SetFromLinear(channel switch
                {
                    0 => _linear with { R = value },
                    1 => _linear with { G = value },
                    _ => _linear with { B = value },
                }, notifyPreview: true);
                break;
        }
    }
}
