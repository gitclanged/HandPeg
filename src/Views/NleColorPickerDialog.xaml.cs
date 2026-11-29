using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HandPegApp.Models;
using HandPegApp.Native;
using HandPegApp.Services;
using static HandPegApp.Native.User32;

namespace HandPegApp.Views;

/// <summary>
/// Frameless dark WPF NLE/VFX color picker dialog: perceptual OKLCH + HSV 2D color plane, Linear/sRGB/OKLCH/Hex controls,
/// neutral 18% gray Before|After compare, real-time preview with Esc/Cancel revert, multi-monitor magnifying screen eyedropper
/// with scroll-wheel kernel sizing and click-drag marquee area averaging, WCAG 2.1 contrast badge, Rec.709 broadcast-safe pill,
/// Project/Recent/Saved swatches, perceptual OKLCH harmonies, Shift+drag precision scrub, and WorkArea-clamped anchoring.
/// </summary>
public partial class NleColorPickerDialog : Window
{
    private enum SpaceTab { Oklch, Srgb, Linear, Hex }

    private const double OklchMaxDisplayChroma = 0.37;

    private static readonly SolidColorBrush SafePillBg = UiBrushes.Frozen(0x18, 0x3E, 0xCF, 0x8E);
    private static readonly SolidColorBrush SafePillBorder = UiBrushes.Frozen(0x60, 0x3E, 0xCF, 0x8E);
    private static readonly SolidColorBrush SafeDotBrush = UiBrushes.Frozen(0x3E, 0xCF, 0x8E);
    private static readonly SolidColorBrush WarnPillBg = UiBrushes.Frozen(0x28, 0xF5, 0xA6, 0x23);
    private static readonly SolidColorBrush WarnPillBorder = UiBrushes.Frozen(0x90, 0xF5, 0xA6, 0x23);
    private static readonly SolidColorBrush WarnDotBrush = UiBrushes.Frozen(0xF5, 0xA6, 0x23);

    private static readonly SolidColorBrush WcagPassBrush = UiBrushes.Frozen(0x1E, 0x6B, 0x47);
    private static readonly SolidColorBrush WcagWarnBrush = UiBrushes.Frozen(0x8C, 0x5E, 0x14);
    private static readonly SolidColorBrush WcagFailBrush = UiBrushes.Frozen(0x8E, 0x24, 0x24);
    private static readonly SolidColorBrush SwatchBorderBrush = UiBrushes.Frozen(0x48, 0x48, 0x52);
    private static readonly SolidColorBrush SwatchHoverBorder = UiBrushes.Frozen(0xFF, 0xFF, 0xFF);
    private static readonly DrawingBrush CheckerBrush = CreateCheckerBrush();

    private readonly ColorPickerOptions _options;
    private readonly SrgbColor _initialSrgb;
    private readonly SrgbColor? _companionSrgb;

    // Canonical working state kept synchronized across spaces; hues are preserved across achromatic L/C/S/V extremes.
    private SrgbColor _srgb;
    private LinearRgb _linear;
    private HsvColor _hsv;
    private OkLchColor _okLch;
    private double _okLchHue;
    private double _hsvHue;

    private bool _planeIsOklch = true;
    private SpaceTab _activeTab = SpaceTab.Oklch;
    private bool _updatingUi;
    private bool _confirmed;
    private bool _anchored;

    // Five reusable harmony chip borders (updated in place on every drag tick — zero visual tree churn).
    private readonly Border[] _harmonyChips = new Border[5];
    private static readonly string[] HarmonyLabels = ["Complementary", "Split-Comp -", "Split-Comp +", "Triadic -", "Triadic +"];

    public NleColorPickerDialog(ColorPickerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        InitializeComponent();

        _initialSrgb = ColorPickerService.FromMediaColor(options.InitialColor);
        if (!options.SupportsAlpha)
            _initialSrgb = _initialSrgb with { A = 255 };
        _companionSrgb = options.CompanionContrastColor is { } comp ? ColorPickerService.FromMediaColor(comp) : null;

        Title = string.IsNullOrWhiteSpace(options.Title) ? "Color Picker" : options.Title;
        TitleText.Text = Title;

        BeforeSwatchHost.Background = CheckerBrush;
        AfterSwatchHost.Background = CheckerBrush;
        BeforeSwatchFill.Background = UiBrushes.Frozen(ColorPickerService.ToMediaColor(_initialSrgb));

        if (options.SupportsAlpha)
        {
            AlphaGapCol.Width = new GridLength(8);
            AlphaRailCol.Width = new GridLength(22);
            AlphaHost.Visibility = Visibility.Visible;
            AlphaHost.Background = CheckerBrush;
            ChAlphaRow.Visibility = Visibility.Visible;
            Ch3Track.Background = CheckerBrush;
        }

        if (_companionSrgb is not null)
            WcagBadge.Visibility = Visibility.Visible;

        InitBitmaps();
        BuildHarmonyChips();
        PopulateStaticSwatches();
        SetFromSrgb(_initialSrgb, notifyPreview: false, preserveHues: false);

        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(this);
        Loaded += OnDialogLoaded;
        Closed += OnDialogClosed;
        PreviewKeyDown += OnDialogPreviewKeyDown;
    }

    /// <summary>Current chosen color (alpha forced to 255 when SupportsAlpha is false).</summary>
    public Color SelectedColor => ColorPickerService.ToMediaColor(_options.SupportsAlpha ? _srgb : _srgb with { A = 255 });

    private void OnDialogLoaded(object sender, RoutedEventArgs e)
    {
        RefreshVisuals();
        if (!_anchored)
        {
            _anchored = true;
            Dispatcher.BeginInvoke(AnchorBesideTrigger, DispatcherPriority.Loaded);
        }
    }

    private void OnDialogClosed(object? sender, EventArgs e)
    {
        DisarmEyedropper(revertToPrePick: false);
        if (!_confirmed)
            _options.OnLivePreview?.Invoke(_options.InitialColor);
    }

    private void OnDialogPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (IsEyedropperArmed)
            {
                DisarmEyedropper(revertToPrePick: true);
                return;
            }

            CancelAndClose();
            return;
        }

        if (e.Key == Key.I && Keyboard.FocusedElement is not TextBox)
        {
            e.Handled = true;
            ToggleEyedropper();
        }
    }

    /// <summary>Anchors the dialog beside <see cref="ColorPickerOptions.AnchorElement"/> in physical monitor coordinates, clamped to WorkArea.</summary>
    private void AnchorBesideTrigger()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0)
            return;

        if (_options.AnchorElement is { IsLoaded: true } anchor && PresentationSource.FromVisual(anchor) is not null)
        {
            try
            {
                var topLeft = anchor.PointToScreen(new Point(0, 0));
                var bottomRight = anchor.PointToScreen(new Point(Math.Max(anchor.ActualWidth, 1), Math.Max(anchor.ActualHeight, 1)));
                var anchorPx = new Rect(topLeft, bottomRight);
                var center = new NativePoint
                {
                    X = (int)Math.Round(anchorPx.Left + anchorPx.Width * 0.5),
                    Y = (int)Math.Round(anchorPx.Top + anchorPx.Height * 0.5),
                };

                var monitor = MonitorFromPoint(center, MonitorDefaultToNearest);
                if (TryMonitorInfo(monitor, out var info) && GetWindowRect(hwnd, out var winRect))
                {
                    var scale = Shcore.GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : UiScale.MonitorScale(this);
                    var dialogPx = new Size(Math.Max(winRect.Right - winRect.Left, 1), Math.Max(winRect.Bottom - winRect.Top, 1));
                    var workPx = new Rect(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
                    var (pxLeft, pxTop) = ColorPickerService.ComputeAnchoredPosition(anchorPx, dialogPx, workPx, gap: Math.Round(8 * scale));
                    _ = SetWindowPos(hwnd, 0, (int)pxLeft, (int)pxTop, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
                    return;
                }
            }
            catch (InvalidOperationException)
            {
                // Anchor detached between trigger and load: fall back to owner-centered placement below.
            }
        }

        // Fallback: center on owner inside monitor work area.
        if (Owner is { IsLoaded: true } owner)
        {
            var ownerHwnd = new WindowInteropHelper(owner).Handle;
            if (ownerHwnd != 0 && GetWindowRect(ownerHwnd, out var ownerRect) && GetWindowRect(hwnd, out var winRect))
            {
                var monitor = MonitorFromWindow(ownerHwnd, MonitorDefaultToNearest);
                if (TryMonitorInfo(monitor, out var info))
                {
                    var w = Math.Max(winRect.Right - winRect.Left, 1);
                    var h = Math.Max(winRect.Bottom - winRect.Top, 1);
                    var cx = ownerRect.Left + (ownerRect.Right - ownerRect.Left - w) / 2;
                    var cy = ownerRect.Top + (ownerRect.Bottom - ownerRect.Top - h) / 2;
                    var left = Math.Clamp(cx, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - w));
                    var top = Math.Clamp(cy, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - h));
                    _ = SetWindowPos(hwnd, 0, left, top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
                }
            }
        }
    }

    // ----- Canonical State Transitions -----

    private void SetFromSrgb(SrgbColor color, bool notifyPreview = true, bool preserveHues = true)
    {
        if (!_options.SupportsAlpha)
            color = color with { A = 255 };

        _srgb = color;
        _linear = ColorSpaces.SrgbToLinear(color);
        var hsv = ColorSpaces.SrgbToHsv(color);
        var lch = ColorSpaces.SrgbToOkLch(color);

        if (preserveHues && hsv.S < 1e-4)
            hsv = hsv with { H = _hsvHue };
        else
            _hsvHue = hsv.H;

        if (preserveHues && lch.C < 1e-4)
            lch = lch with { H = _okLchHue };
        else
            _okLchHue = lch.H;

        _hsv = hsv;
        _okLch = lch;
        RefreshAllAndNotify(notifyPreview, rebuildPlane: true);
    }

    private void SetFromLinear(LinearRgb linear, bool notifyPreview = true)
    {
        var clamped = new LinearRgb(
            ColorSpaces.Clamp01(linear.R),
            ColorSpaces.Clamp01(linear.G),
            ColorSpaces.Clamp01(linear.B),
            _options.SupportsAlpha ? ColorSpaces.Clamp01(linear.A) : 1.0);
        _linear = clamped;
        _srgb = ColorSpaces.LinearToSrgb(clamped);

        var hsv = ColorSpaces.SrgbToHsv(_srgb);
        var lch = ColorSpaces.OkLabToOkLch(ColorSpaces.LinearToOkLab(clamped));
        _hsvHue = hsv.S < 1e-4 ? _hsvHue : hsv.H;
        _okLchHue = lch.C < 1e-4 ? _okLchHue : lch.H;
        _hsv = hsv with { H = _hsvHue };
        _okLch = lch with { H = _okLchHue };
        RefreshAllAndNotify(notifyPreview, rebuildPlane: true);
    }

    private void SetFromOkLch(OkLchColor lch, bool notifyPreview = true, bool hueChanged = false)
    {
        var h = ColorSpaces.WrapHue(lch.H);
        _okLchHue = h;
        var mapped = ColorSpaces.ClampOkLchToSrgbGamut(new OkLchColor(
            ColorSpaces.Clamp01(lch.L),
            Math.Max(0.0, lch.C),
            h,
            _options.SupportsAlpha ? ColorSpaces.Clamp01(lch.Alpha) : 1.0));

        _okLch = mapped;
        _linear = ColorSpaces.OkLabToLinear(ColorSpaces.OkLchToOkLab(mapped));
        _linear = new LinearRgb(ColorSpaces.Clamp01(_linear.R), ColorSpaces.Clamp01(_linear.G), ColorSpaces.Clamp01(_linear.B), mapped.Alpha);
        _srgb = ColorSpaces.LinearToSrgb(_linear);

        var hsv = ColorSpaces.SrgbToHsv(_srgb);
        if (hsv.S >= 1e-4)
            _hsvHue = hsv.H;
        _hsv = hsv with { H = _hsvHue };
        RefreshAllAndNotify(notifyPreview, rebuildPlane: hueChanged);
    }

    private void SetFromHsv(HsvColor hsv, bool notifyPreview = true, bool hueChanged = false)
    {
        var h = ColorSpaces.WrapHue(hsv.H);
        _hsvHue = h;
        _hsv = new HsvColor(h, ColorSpaces.Clamp01(hsv.S), ColorSpaces.Clamp01(hsv.V), _options.SupportsAlpha ? ColorSpaces.Clamp01(hsv.A) : 1.0);
        _srgb = ColorSpaces.HsvToSrgb(_hsv);
        _linear = ColorSpaces.SrgbToLinear(_srgb);

        var lch = ColorSpaces.SrgbToOkLch(_srgb);
        if (lch.C >= 1e-4)
            _okLchHue = lch.H;
        _okLch = lch with { H = _okLchHue };
        RefreshAllAndNotify(notifyPreview, rebuildPlane: hueChanged);
    }

    private void RefreshAllAndNotify(bool notifyPreview, bool rebuildPlane)
    {
        if (rebuildPlane)
            RenderColorPlane();
        RefreshVisuals();
        if (notifyPreview)
            _options.OnLivePreview?.Invoke(SelectedColor);
    }

    // ----- UI Refresh -----

    private void RefreshVisuals()
    {
        if (!IsInitialized)
            return;

        _updatingUi = true;
        try
        {
            var media = SelectedColor;
            AfterSwatchFill.Background = UiBrushes.Frozen(media);

            UpdatePlaneAndRailCursors();
            UpdateChannelControls();
            UpdateHexReadouts();
            UpdateBroadcastBadge();
            UpdateWcagBadge();
            UpdateHarmonyChips();
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void UpdateHexReadouts()
    {
        var hex = ColorSpaces.FormatHex(_srgb, _options.SupportsAlpha);
        if (!QuickHexBox.IsKeyboardFocusWithin)
            QuickHexBox.Text = hex;
        if (!DetailHexBox.IsKeyboardFocusWithin)
            DetailHexBox.Text = hex;

        HexTechLine1.Text = string.Create(CultureInfo.InvariantCulture,
            $"oklch({_okLch.L:0.000} {_okLch.C:0.000} {_okLchHue:0.0}) · rgb({_srgb.R}, {_srgb.G}, {_srgb.B})");
        var safety = ColorSpaces.CheckRec709BroadcastSafe(_srgb);
        HexTechLine2.Text = string.Create(CultureInfo.InvariantCulture,
            $"linear({_linear.R:0.000}, {_linear.G:0.000}, {_linear.B:0.000}) · Y709 {safety.Y709:0.000}");
        FooterSummary.Text = string.Create(CultureInfo.InvariantCulture,
            $"{hex} · L {_okLch.L * 100:0}% · Y {safety.Y709:0.00}");
    }

    private void UpdateBroadcastBadge()
    {
        var safety = ColorSpaces.CheckRec709BroadcastSafe(_srgb);
        if (safety.IsRec709Safe)
        {
            BroadcastPill.Background = SafePillBg;
            BroadcastPill.BorderBrush = SafePillBorder;
            BroadcastDot.Fill = SafeDotBrush;
            BroadcastLabel.Text = "Rec.709";
            BroadcastPill.ToolTip = "Rec.709 broadcast-legal (16–235 studio swing)";
        }
        else
        {
            BroadcastPill.Background = WarnPillBg;
            BroadcastPill.BorderBrush = WarnPillBorder;
            BroadcastDot.Fill = WarnDotBrush;
            BroadcastLabel.Text = "Rec.709 !";
            BroadcastPill.ToolTip = $"{safety.Reason} — click to clamp broadcast-safe";
        }
    }

    private void UpdateWcagBadge()
    {
        if (_companionSrgb is not { } companion)
            return;

        var eval = ColorSpaces.EvaluateWcag(_srgb, companion);
        WcagRatioText.Text = string.Create(CultureInfo.InvariantCulture, $"{eval.Ratio:0.0}:1");
        WcagGradeText.Text = eval.Badge;
        WcagGradePill.Background = eval.PassAaNormal ? WcagPassBrush : eval.PassAaLarge ? WcagWarnBrush : WcagFailBrush;
        WcagPreviewChip.Background = UiBrushes.Frozen(ColorPickerService.ToMediaColor(companion));
        WcagPreviewGlyph.Foreground = UiBrushes.Frozen(ColorPickerService.ToMediaColor(_srgb));
        WcagBadge.ToolTip = string.Create(CultureInfo.InvariantCulture,
            $"Contrast {eval.Ratio:0.00}:1 vs {ColorSpaces.FormatHex(companion)} (AA 4.5, AAA 7.0)");
    }

    // ----- Swatches & Harmonies -----

    private void BuildHarmonyChips()
    {
        HarmonyPanel.Children.Clear();
        for (var i = 0; i < _harmonyChips.Length; i++)
        {
            var chip = CreateSwatchBorder(SrgbColor.FromNormalized(0.5, 0.5, 0.5), removable: false, size: 20);
            chip.Margin = new Thickness(i == 0 ? 0 : 5, 0, 0, 0);
            _harmonyChips[i] = chip;
            HarmonyPanel.Children.Add(chip);
        }
    }

    private void UpdateHarmonyChips()
    {
        var h = ColorSpaces.GenerateHarmonies(_srgb);
        SrgbColor[] colors = [h.Complementary, h.SplitLeft, h.SplitRight, h.TriadicLeft, h.TriadicRight];
        for (var i = 0; i < colors.Length; i++)
        {
            var chip = _harmonyChips[i];
            var c = colors[i];
            chip.Tag = c;
            chip.Background = UiBrushes.Frozen(ColorPickerService.ToMediaColor(c));
            chip.ToolTip = $"{HarmonyLabels[i]} ({ColorSpaces.FormatHex(c)})";
        }
    }

    private void PopulateStaticSwatches()
    {
        // Project palette
        ProjectPalettePanel.Children.Clear();
        if (_options.ProjectPaletteColors is { Count: > 0 } projectColors)
        {
            ProjectPaletteSection.Visibility = Visibility.Visible;
            foreach (var color in projectColors.Take(12))
                ProjectPalettePanel.Children.Add(CreateSwatchBorder(ColorPickerService.FromMediaColor(color), removable: false));
        }

        // Persisted recents & saved
        var (recents, saved) = ColorPickerService.GetSwatches();
        RecentSwatchesPanel.Children.Clear();
        if (recents.Count > 0)
        {
            RecentSection.Visibility = Visibility.Visible;
            foreach (var hex in recents.Take(12))
            {
                if (ColorSpaces.TryParseHex(hex, out var parsed))
                    RecentSwatchesPanel.Children.Add(CreateSwatchBorder(parsed, removable: false));
            }
        }

        RebuildSavedSwatchChips(saved);
    }

    private void RebuildSavedSwatchChips(IReadOnlyList<string> savedHexList)
    {
        SavedSwatchesPanel.Children.Clear();
        foreach (var hex in savedHexList)
        {
            if (ColorSpaces.TryParseHex(hex, out var parsed))
                SavedSwatchesPanel.Children.Add(CreateSwatchBorder(parsed, removable: true, savedHex: hex));
        }
    }

    private Border CreateSwatchBorder(SrgbColor color, bool removable, string? savedHex = null, double size = 18)
    {
        var border = new Border
        {
            Width = size,
            Height = size,
            Margin = new Thickness(0, 0, 4, 4),
            CornerRadius = new CornerRadius(3),
            BorderBrush = SwatchBorderBrush,
            BorderThickness = new Thickness(1),
            Background = UiBrushes.Frozen(ColorPickerService.ToMediaColor(color)),
            Cursor = Cursors.Hand,
            Tag = color,
            ToolTip = removable
                ? $"{ColorSpaces.FormatHex(color, _options.SupportsAlpha && color.A < 255)} — right-click to remove"
                : ColorSpaces.FormatHex(color, _options.SupportsAlpha && color.A < 255),
        };
        border.MouseEnter += (_, _) => border.BorderBrush = SwatchHoverBorder;
        border.MouseLeave += (_, _) => border.BorderBrush = SwatchBorderBrush;
        border.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (border.Tag is SrgbColor picked)
                SetFromSrgb(picked, notifyPreview: true, preserveHues: false);
        };
        if (removable && savedHex is not null)
        {
            border.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                var updated = ColorPickerService.RemoveSavedSwatch(savedHex);
                RebuildSavedSwatchChips(updated);
            };
        }

        return border;
    }

    // ----- Button & Tab Event Handlers -----

    private void PlaneMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;

        _planeIsOklch = PlaneOklchRadio.IsChecked == true;
        PlaneAxisHint.Text = _planeIsOklch ? "OKLCH · C × L" : "HSV · S × V";
        RenderHueRail();
        RenderColorPlane();
        UpdatePlaneAndRailCursors();
    }

    private void SpaceTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;

        _activeTab = TabOklch.IsChecked == true ? SpaceTab.Oklch
            : TabSrgb.IsChecked == true ? SpaceTab.Srgb
            : TabLinear.IsChecked == true ? SpaceTab.Linear
            : SpaceTab.Hex;

        var isHex = _activeTab == SpaceTab.Hex;
        SlidersPanel.Visibility = isHex ? Visibility.Collapsed : Visibility.Visible;
        HexPanel.Visibility = isHex ? Visibility.Visible : Visibility.Collapsed;
        RefreshVisuals();
    }

    private void BeforeSwatch_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SetFromSrgb(_initialSrgb, notifyPreview: true, preserveHues: false);
    }

    private void BroadcastPill_Click(object sender, RoutedEventArgs e)
    {
        var safety = ColorSpaces.CheckRec709BroadcastSafe(_srgb);
        if (!safety.IsRec709Safe)
            SetFromSrgb(ColorSpaces.ClampToRec709BroadcastSafe(_srgb), notifyPreview: true, preserveHues: true);
    }

    private void SaveSwatch_Click(object sender, RoutedEventArgs e)
    {
        var updated = ColorPickerService.AddSavedSwatch(_srgb, _options.SupportsAlpha);
        RebuildSavedSwatchChips(updated);
    }

    private void CopyHex_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ColorSpaces.FormatHex(_srgb, _options.SupportsAlpha));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            // Clipboard temporarily locked by another process.
        }
    }

    private void PasteHex_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText() && ColorSpaces.TryParseHex(Clipboard.GetText(), out var parsed))
                SetFromSrgb(parsed, notifyPreview: true, preserveHues: false);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            // Ignore clipboard lock.
        }
    }

    private void HexBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box)
        {
            e.Handled = true;
            CommitHexBox(box);
            Keyboard.ClearFocus();
        }
    }

    private void HexBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
            CommitHexBox(box);
    }

    private void CommitHexBox(TextBox box)
    {
        if (_updatingUi)
            return;

        if (ColorSpaces.TryParseHex(box.Text, out var parsed, out var hasAlpha))
        {
            var alpha = _options.SupportsAlpha ? (hasAlpha ? parsed.A : _srgb.A) : (byte)255;
            SetFromSrgb(parsed with { A = alpha }, notifyPreview: true, preserveHues: false);
        }
        else
        {
            UpdateHexReadouts();
        }
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        DisarmEyedropper(revertToPrePick: false);
        _confirmed = true;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelAndClose();

    private void CancelAndClose()
    {
        DisarmEyedropper(revertToPrePick: false);
        _confirmed = false;
        DialogResult = false;
    }

    private static DrawingBrush CreateCheckerBrush()
    {
        var dark = UiBrushes.Frozen(0x2A, 0x2A, 0x30);
        var light = UiBrushes.Frozen(0x46, 0x46, 0x4E);
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(dark, null, new RectangleGeometry(new Rect(0, 0, 10, 10))));
        group.Children.Add(new GeometryDrawing(light, null, new RectangleGeometry(new Rect(0, 0, 5, 5))));
        group.Children.Add(new GeometryDrawing(light, null, new RectangleGeometry(new Rect(5, 5, 5, 5))));
        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 10, 10),
            ViewportUnits = BrushMappingMode.Absolute,
        };
        return UiBrushes.Frozen(brush);
    }
}
