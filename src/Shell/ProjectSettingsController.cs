using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using HandPegApp.Controls;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using HandPegApp.ViewModels;

namespace HandPegApp.Shell;

/// <summary>
/// Owns the EditorHeader Project Settings button and live-preview HoverFlyout (Pass 6.0.2). Keeps all flyout UI, preview state and
/// color-picker live-preview wiring off MainWindow (shell-budget). Controls are realized lazily on first open so Frame 1 stays untouched
/// (Law 1). UI thread only.
/// </summary>
internal sealed class ProjectSettingsController : IDisposable
{
    private static readonly SolidColorBrush OkDot = UiBrushes.Frozen(0x3E, 0xCF, 0x8E);
    private static readonly SolidColorBrush WarnDot = UiBrushes.Frozen(0xF5, 0xA6, 0x23);
    private static readonly SolidColorBrush InfoDot = UiBrushes.Frozen(0x4F, 0xC3, 0xF7);
    private static readonly SolidColorBrush ClipWireFill = UiBrushes.Frozen(0x40, 0x4F, 0xC3, 0xF7);
    private static readonly SolidColorBrush ClipWireStroke = UiBrushes.Frozen(0xCC, 0x4F, 0xC3, 0xF7);
    private static readonly SolidColorBrush BlurPreviewBrush = CreateBlurPreviewBrush();
    private static readonly DrawingBrush CheckerBrush = CreateCheckerBrush();

    private readonly MainViewModel _viewModel;
    private readonly Window _owner;
    private readonly FrameworkElement _host;
    private readonly Button _button;
    private readonly Popup _popup;
    private readonly ButtonChrome _panel;
    private readonly Action<Popup, FrameworkElement> _placeFlyout;
    private readonly HoverFlyout _hover;
    private readonly TimerScope _timers = new();
    private readonly Debounce _hideSavedBadge;

    private bool _built, _syncing, _pickingColor, _disposed;
    private SmartReframePolicy _reframe = SmartReframePolicy.FitAll;
    private string _selectedAspect = ProjectSettings.Aspect16x9;
    private int _selectedTier = 1080;

    // Lazily realized flyout controls (built once on first open).
    private TextBlock? _summaryLabel, _previewBadge, _defaultSavedBadge;
    private Border? _previewStage, _previewFrame, _previewClip, _customSwatch;
    private StackPanel? _customSizeRow, _healthList;
    private TextBox? _customWidthBox, _customHeightBox;
    private Button? _matchFirstClipButton, _applyReframeButton, _customColorButton, _saveDefaultButton;
    private ComboBox? _reframeBox, _dropScalingBox, _fpsBox, _colorSpaceBox, _pixelAspectBox, _sampleRateBox, _loudnessBox;
    private readonly Dictionary<string, ToggleButton> _aspectButtons = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ToggleButton> _tierButtons = [];
    private readonly Dictionary<CanvasBackgroundMode, ToggleButton> _bgButtons = [];

    private sealed record RateItem(FrameRate Rate, string Label)
    {
        public override string ToString() => Label;
    }

    public ProjectSettingsController(
        MainViewModel viewModel,
        Window owner,
        FrameworkElement host,
        Button button,
        Popup popup,
        ButtonChrome panel,
        Action<Popup, FrameworkElement> placeFlyout)
    {
        (_viewModel, _owner, _host, _button, _popup, _panel, _placeFlyout) =
            (viewModel, owner, host, button, popup, panel, placeFlyout);

        _hover = new HoverFlyout(host, popup, panel)
        {
            HoldsWhileFocused = true,
            HoldsWhile = () => _pickingColor || AnyDropDownOpen(),
            Opening = OnOpening,
        };
        _hideSavedBadge = new Debounce(TimeSpan.FromMilliseconds(1600), () =>
        {
            if (_defaultSavedBadge is not null)
                _defaultSavedBadge.Visibility = Visibility.Collapsed;
        }, System.Windows.Threading.DispatcherPriority.Background, _timers);

        _button.Click += Button_Click;
        _panel.KeyDown += Panel_KeyDown;
        _owner.Deactivated += Owner_Deactivated;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.TimelineChanged += OnSequenceChanged;
        _viewModel.TimelineRestored += OnSequenceChanged;
        _viewModel.MediaLoaded += OnMediaLoaded;
    }

    /// <summary>True while the Project Settings flyout is open.</summary>
    public bool IsOpen => _popup.IsOpen;

    /// <summary>Currently selected per-change Smart Reframe policy.</summary>
    public SmartReframePolicy SmartReframe
    {
        get => _reframe;
        set
        {
            _reframe = value;
            if (_built && !_syncing && _reframeBox is not null)
                SelectKey(_reframeBox, value);
            UpdateLivePreview(null, null);
        }
    }

    /// <summary>Opens the flyout immediately (e.g. from button click or tests).</summary>
    public void Open() => _hover.Open(_host);

    /// <summary>Closes the flyout immediately.</summary>
    public void Close() => _hover.Close();

    /// <summary>Builds the flyout tree if not yet built and syncs all controls to the live Sequence (usable by tests).</summary>
    internal void EnsureBuiltAndSynced()
    {
        if (!_built)
            BuildContent();
        SyncFromViewModel();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _button.Click -= Button_Click;
        _panel.KeyDown -= Panel_KeyDown;
        _owner.Deactivated -= Owner_Deactivated;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.TimelineChanged -= OnSequenceChanged;
        _viewModel.TimelineRestored -= OnSequenceChanged;
        _viewModel.MediaLoaded -= OnMediaLoaded;
        _hover.Close();
        _timers.Dispose();
    }

    private void Button_Click(object sender, RoutedEventArgs e)
    {
        if (_popup.IsOpen)
            _hover.Close();
        else
            _hover.Open(_host);
    }

    private void Panel_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _pickingColor)
            return;

        _hover.Close();
        e.Handled = true;
    }

    private void Owner_Deactivated(object? sender, EventArgs e)
    {
        if (!_pickingColor && _popup.IsOpen)
            _hover.Close();
    }

    private void OnOpening()
    {
        EnsureBuiltAndSynced();
        _placeFlyout(_popup, _host);
    }

    private bool AnyDropDownOpen() =>
        _reframeBox?.IsDropDownOpen == true || _dropScalingBox?.IsDropDownOpen == true || _fpsBox?.IsDropDownOpen == true
        || _colorSpaceBox?.IsDropDownOpen == true || _pixelAspectBox?.IsDropDownOpen == true
        || _sampleRateBox?.IsDropDownOpen == true || _loudnessBox?.IsDropDownOpen == true;

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_built || !_popup.IsOpen)
            return;
        if (e.PropertyName is nameof(MainViewModel.ProjectSettingsSummary) or nameof(MainViewModel.FrameWidth) or nameof(MainViewModel.FrameHeight)
            or nameof(MainViewModel.UseVerticalResolution) or nameof(MainViewModel.LoudnessTarget) or nameof(MainViewModel.AutoCaptions)
            or nameof(MainViewModel.VideoEncoder) or nameof(MainViewModel.TenBit) or nameof(MainViewModel.Colorspace))
        {
            SyncFromViewModel();
        }
    }

    private void OnSequenceChanged()
    {
        if (_built && _popup.IsOpen)
            SyncFromViewModel();
    }

    private void OnMediaLoaded(string _)
    {
        if (_built && _popup.IsOpen)
            SyncFromViewModel();
    }

    // ----- Lazy UI construction -----

    private void BuildContent()
    {
        _built = true;
        var root = new StackPanel();

        // 1. Header: title + live summary readout.
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _summaryLabel = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        _summaryLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
        DockPanel.SetDock(_summaryLabel, Dock.Right);
        header.Children.Add(_summaryLabel);
        header.Children.Add(new TextBlock { Text = "Project Settings", FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        root.Children.Add(header);

        // 2. Live Canvas Preview + Aspect/Resolution Presets card.
        root.Children.Add(MakeCard(BuildFrameAndPresetsSection()));

        // 3. Smart Reframe + Default Drop Scaling card.
        root.Children.Add(MakeCard(BuildReframeAndDropSection()));

        // 4. FPS, Color Space, Pixel Aspect, Sample Rate, Loudness card.
        root.Children.Add(MakeCard(BuildFormatGridSection()));

        // 5. Canvas Background card.
        root.Children.Add(MakeCard(BuildCanvasBackgroundSection()));

        // 6. Live Sequence Health Strip card.
        root.Children.Add(MakeCard(BuildHealthStripSection()));

        // 7. Footer: Save as Default for New Projects.
        var footer = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        _defaultSavedBadge = new TextBlock
        {
            Text = "Saved",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Foreground = OkDot,
            Visibility = Visibility.Collapsed,
        };
        DockPanel.SetDock(_defaultSavedBadge, Dock.Right);
        footer.Children.Add(_defaultSavedBadge);

        _saveDefaultButton = new Button
        {
            Content = "Save as Default for New Projects",
            Padding = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = "Use these settings for newly created projects.",
        };
        System.Windows.Automation.AutomationProperties.SetName(_saveDefaultButton, "Save as Default for New Projects");
        _saveDefaultButton.Click += (_, _) =>
        {
            _viewModel.SaveCurrentAsDefaultProject();
            ShowSavedConfirmation();
        };
        footer.Children.Add(_saveDefaultButton);
        root.Children.Add(footer);

        _panel.Child = root;
    }

    private Border MakeCard(UIElement child)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
            Child = child,
        };
        card.SetResourceReference(Border.BackgroundProperty, "InsetBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
        return card;
    }

    private UIElement BuildFrameAndPresetsSection()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(122) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: Live Canvas Preview stage + badge.
        var previewCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _previewStage = new Border
        {
            Width = 120,
            Height = 76,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Background = UiBrushes.Frozen(0x14, 0x14, 0x18),
        };
        _previewStage.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
        _previewFrame = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1),
            BorderBrush = UiBrushes.Frozen(0x70, 0xFF, 0xFF, 0xFF),
            ClipToBounds = true,
        };
        _previewClip = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = ClipWireFill,
            BorderBrush = ClipWireStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(1),
        };
        _previewFrame.Child = _previewClip;
        _previewStage.Child = _previewFrame;
        previewCol.Children.Add(_previewStage);

        _previewBadge = new TextBlock
        {
            FontSize = 10.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        };
        _previewBadge.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
        previewCol.Children.Add(_previewBadge);
        Grid.SetColumn(previewCol, 0);
        grid.Children.Add(previewCol);

        // Right: Aspect buttons, Resolution tier buttons, and Custom W x H row.
        var controls = new StackPanel();
        controls.Children.Add(SectionLabel("Aspect & Resolution"));

        var aspectRow = new UniformGrid { Columns = 5, Margin = new Thickness(0, 4, 0, 4) };
        foreach (var aspect in ProjectSettings.Aspects)
        {
            var pill = MakePresetPill(aspect, $"Aspect {aspect}");
            pill.Click += (_, _) => OnAspectClicked(aspect);
            pill.MouseEnter += (_, _) => PreviewAspectHover(aspect);
            pill.MouseLeave += (_, _) => UpdateLivePreview(null, null);
            _aspectButtons[aspect] = pill;
            aspectRow.Children.Add(pill);
        }
        controls.Children.Add(aspectRow);

        var tierRow = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var (label, shortSide) in ProjectSettings.ResolutionTiers)
        {
            var pill = MakePresetPill(label, $"Resolution {label}");
            pill.Click += (_, _) => OnTierClicked(shortSide);
            pill.MouseEnter += (_, _) => PreviewTierHover(shortSide);
            pill.MouseLeave += (_, _) => UpdateLivePreview(null, null);
            _tierButtons[shortSide] = pill;
            tierRow.Children.Add(pill);
        }
        controls.Children.Add(tierRow);

        _customSizeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0), Visibility = Visibility.Collapsed };
        _customWidthBox = new TextBox { Width = 64, Padding = new Thickness(5, 3, 5, 3), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(_customWidthBox, "Custom Width");
        _customWidthBox.KeyDown += CustomBox_KeyDown;
        _customWidthBox.TextChanged += (_, _) => PreviewCustomInputs();

        var xLabel = new TextBlock { Text = "\u00D7", Margin = new Thickness(5, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        xLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");

        _customHeightBox = new TextBox { Width = 64, Padding = new Thickness(5, 3, 5, 3), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(_customHeightBox, "Custom Height");
        _customHeightBox.KeyDown += CustomBox_KeyDown;
        _customHeightBox.TextChanged += (_, _) => PreviewCustomInputs();

        var applyCustom = new Button { Content = "Apply", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(applyCustom, "Apply Custom Resolution");
        applyCustom.Click += (_, _) => ApplyCustomSize();

        _customSizeRow.Children.Add(_customWidthBox);
        _customSizeRow.Children.Add(xLabel);
        _customSizeRow.Children.Add(_customHeightBox);
        _customSizeRow.Children.Add(applyCustom);
        controls.Children.Add(_customSizeRow);

        Grid.SetColumn(controls, 2);
        grid.Children.Add(controls);
        return grid;
    }

    private UIElement BuildReframeAndDropSection()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var reframeLabel = RowLabel("Smart Reframe");
        Grid.SetRow(reframeLabel, 0);
        Grid.SetColumn(reframeLabel, 0);
        grid.Children.Add(reframeLabel);

        _reframeBox = new ComboBox
        {
            ItemsSource = Enum.GetValues<SmartReframePolicy>().Select(p => new LabeledChoice<SmartReframePolicy>(p, ProjectSettings.Label(p))).ToList(),
            ToolTip = "How existing clips adjust when resolution or aspect changes.",
        };
        System.Windows.Automation.AutomationProperties.SetName(_reframeBox, "Smart Reframe Policy");
        _reframeBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _reframeBox.SelectedItem is not LabeledChoice<SmartReframePolicy> choice)
                return;
            _reframe = choice.Key;
            UpdateReframeButtonState();
            UpdateLivePreview(null, null);
        };
        Grid.SetRow(_reframeBox, 0);
        Grid.SetColumn(_reframeBox, 1);
        grid.Children.Add(_reframeBox);

        _applyReframeButton = new Button
        {
            Content = "Reframe",
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "Apply this reframe policy to existing clips now.",
        };
        System.Windows.Automation.AutomationProperties.SetName(_applyReframeButton, "Apply Smart Reframe");
        _applyReframeButton.Click += (_, _) => ApplyReframeNow();
        Grid.SetRow(_applyReframeButton, 0);
        Grid.SetColumn(_applyReframeButton, 2);
        grid.Children.Add(_applyReframeButton);

        var dropLabel = RowLabel("Drop Scaling");
        Grid.SetRow(dropLabel, 2);
        Grid.SetColumn(dropLabel, 0);
        grid.Children.Add(dropLabel);

        _dropScalingBox = new ComboBox
        {
            ItemsSource = Enum.GetValues<ProjectDropScaling>().Select(s => new LabeledChoice<ProjectDropScaling>(s, ProjectSettings.Label(s))).ToList(),
            ToolTip = "Default scaling for mismatched media dropped in this project.",
        };
        System.Windows.Automation.AutomationProperties.SetName(_dropScalingBox, "Default Drop Scaling");
        _dropScalingBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _dropScalingBox.SelectedItem is not LabeledChoice<ProjectDropScaling> choice)
                return;
            ApplySettings(dropScaling: choice.Key);
        };
        Grid.SetRow(_dropScalingBox, 2);
        Grid.SetColumn(_dropScalingBox, 1);
        Grid.SetColumnSpan(_dropScalingBox, 2);
        grid.Children.Add(_dropScalingBox);

        return grid;
    }

    private UIElement BuildFormatGridSection()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var r = 0; r < 3; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _fpsBox = new ComboBox { ToolTip = "Sequence frame rate; re-quantizes clips onto the new grid." };
        System.Windows.Automation.AutomationProperties.SetName(_fpsBox, "Project Frame Rate");
        _fpsBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _fpsBox.SelectedItem is not RateItem picked)
                return;
            ApplySettings(frameRate: picked.Rate);
        };
        AddLabeledCell(grid, 0, 0, "Frame Rate", _fpsBox);

        _colorSpaceBox = new ComboBox
        {
            ItemsSource = Enum.GetValues<ProjectColorSpace>().Select(c => new LabeledChoice<ProjectColorSpace>(c, ProjectSettings.Label(c))).ToList(),
            ToolTip = "Working colour space for Match Project Settings exports.",
        };
        System.Windows.Automation.AutomationProperties.SetName(_colorSpaceBox, "Project Color Space");
        _colorSpaceBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _colorSpaceBox.SelectedItem is not LabeledChoice<ProjectColorSpace> picked)
                return;
            ApplySettings(colorSpace: picked.Key);
        };
        AddLabeledCell(grid, 0, 2, "Color Space", _colorSpaceBox);

        _sampleRateBox = new ComboBox
        {
            ItemsSource = ProjectSettings.SampleRates.Select(r => new LabeledChoice<int>(r, string.Create(CultureInfo.InvariantCulture, $"{r / 1000.0:0.#} kHz"))).ToList(),
            ToolTip = "Audio mixing sample rate for this project.",
        };
        System.Windows.Automation.AutomationProperties.SetName(_sampleRateBox, "Project Sample Rate");
        _sampleRateBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _sampleRateBox.SelectedItem is not LabeledChoice<int> picked)
                return;
            ApplySettings(sampleRate: picked.Key);
        };
        AddLabeledCell(grid, 1, 0, "Sample Rate", _sampleRateBox);

        _loudnessBox = new ComboBox
        {
            ItemsSource = _viewModel.LoudnessTargets,
            ToolTip = "Target integrated loudness for Normalize Audio.",
        };
        System.Windows.Automation.AutomationProperties.SetName(_loudnessBox, "Project Loudness Target");
        _loudnessBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _loudnessBox.SelectedItem is not LabeledChoice<int> picked)
                return;
            ApplySettings(loudnessTarget: picked.Key);
        };
        AddLabeledCell(grid, 1, 2, "Loudness Target", _loudnessBox);

        _pixelAspectBox = new ComboBox
        {
            ItemsSource = Enum.GetValues<ProjectPixelAspect>().Select(a => new LabeledChoice<ProjectPixelAspect>(a, ProjectSettings.Label(a))).ToList(),
            ToolTip = "Pixel aspect ratio exported under Match Project Settings.",
        };
        System.Windows.Automation.AutomationProperties.SetName(_pixelAspectBox, "Project Pixel Aspect");
        _pixelAspectBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _pixelAspectBox.SelectedItem is not LabeledChoice<ProjectPixelAspect> picked)
                return;
            ApplySettings(pixelAspect: picked.Key);
        };
        AddLabeledCell(grid, 2, 0, "Pixel Aspect", _pixelAspectBox, spanCols: 3);

        return grid;
    }

    private UIElement BuildCanvasBackgroundSection()
    {
        var stack = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        _customColorButton = new Button
        {
            Padding = new Thickness(5, 2, 7, 2),
            ToolTip = "Pick a custom canvas background color.",
            Visibility = Visibility.Collapsed,
        };
        System.Windows.Automation.AutomationProperties.SetName(_customColorButton, "Pick Canvas Background Color");
        var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _customSwatch = new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 5, 0),
        };
        _customSwatch.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
        swatchRow.Children.Add(_customSwatch);
        swatchRow.Children.Add(new TextBlock { Text = "Color...", FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        _customColorButton.Content = swatchRow;
        _customColorButton.Click += (_, _) => PickCanvasColor();
        DockPanel.SetDock(_customColorButton, Dock.Right);
        header.Children.Add(_customColorButton);
        header.Children.Add(SectionLabel("Canvas Background"));
        stack.Children.Add(header);

        var row = new UniformGrid { Columns = 4 };
        foreach (var mode in Enum.GetValues<CanvasBackgroundMode>())
        {
            var shortName = mode == CanvasBackgroundMode.CustomColor ? "Custom" : ProjectSettings.Label(mode);
            var pill = MakePresetPill(shortName, $"Canvas Background {ProjectSettings.Label(mode)}");
            pill.Click += (_, _) => OnCanvasBackgroundClicked(mode);
            _bgButtons[mode] = pill;
            row.Children.Add(pill);
        }
        stack.Children.Add(row);
        return stack;
    }

    private UIElement BuildHealthStripSection()
    {
        var stack = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };

        _matchFirstClipButton = new Button
        {
            Content = "Match First Clip",
            Padding = new Thickness(8, 2, 8, 2),
            FontSize = 11,
            ToolTip = "Match Sequence size, FPS and colour to the first clip.",
        };
        System.Windows.Automation.AutomationProperties.SetName(_matchFirstClipButton, "Match First Clip");
        _matchFirstClipButton.Click += (_, _) =>
        {
            _viewModel.MatchFirstClip(_reframe);
            SyncFromViewModel();
        };
        DockPanel.SetDock(_matchFirstClipButton, Dock.Right);
        header.Children.Add(_matchFirstClipButton);
        header.Children.Add(SectionLabel("Sequence Health"));
        stack.Children.Add(header);

        _healthList = new StackPanel();
        stack.Children.Add(_healthList);
        return stack;
    }

    // ----- Sync & Interaction -----

    private void SyncFromViewModel()
    {
        if (!_built)
            return;
        _syncing = true;
        try
        {
            var current = _viewModel.CurrentProjectSettings;
            var (w, h) = (_viewModel.FrameWidth, _viewModel.FrameHeight);
            if (_summaryLabel is not null)
                _summaryLabel.Text = _viewModel.ProjectSettingsSummary;

            var aspect = w > 0 && h > 0 ? ProjectSettings.AspectOf(w, h) : ProjectSettings.Aspect16x9;
            var tier = w > 0 && h > 0 ? ProjectSettings.TierOf(w, h) : 1080;
            _selectedAspect = aspect;
            if (tier > 0)
                _selectedTier = tier;

            foreach (var (key, pill) in _aspectButtons)
                pill.IsChecked = key == _selectedAspect;
            foreach (var (side, pill) in _tierButtons)
                pill.IsChecked = _selectedAspect != ProjectSettings.AspectCustom && side == tier;

            if (_customSizeRow is not null)
                _customSizeRow.Visibility = _selectedAspect == ProjectSettings.AspectCustom || tier == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_customWidthBox is not null && !_customWidthBox.IsKeyboardFocusWithin)
                _customWidthBox.Text = w > 0 ? w.ToString(CultureInfo.InvariantCulture) : "";
            if (_customHeightBox is not null && !_customHeightBox.IsKeyboardFocusWithin)
                _customHeightBox.Text = h > 0 ? h.ToString(CultureInfo.InvariantCulture) : "";

            if (_reframeBox is not null)
                SelectKey(_reframeBox, _reframe);
            if (_dropScalingBox is not null)
                SelectKey(_dropScalingBox, current.DropScaling);

            if (_fpsBox is not null)
            {
                var rates = FrameRate.Standard.Append(current.FrameRate).Distinct()
                    .Select(r => new RateItem(r, string.Create(CultureInfo.InvariantCulture, $"{r.Fps:0.###} fps"))).ToList();
                _fpsBox.ItemsSource = rates;
                _fpsBox.SelectedItem = rates.First(r => r.Rate == current.FrameRate);
            }

            if (_colorSpaceBox is not null)
                SelectKey(_colorSpaceBox, current.ColorSpace);
            if (_pixelAspectBox is not null)
                SelectKey(_pixelAspectBox, current.PixelAspect);
            if (_sampleRateBox is not null)
                SelectKey(_sampleRateBox, current.SampleRate);
            if (_loudnessBox is not null)
                SelectKey(_loudnessBox, _viewModel.LoudnessTarget);

            foreach (var (mode, pill) in _bgButtons)
                pill.IsChecked = mode == current.CanvasBackground;
            if (_customColorButton is not null)
                _customColorButton.Visibility = current.CanvasBackground == CanvasBackgroundMode.CustomColor ? Visibility.Visible : Visibility.Collapsed;
            if (_customSwatch is not null)
                _customSwatch.Background = BrushFromHex(current.CanvasBackgroundColor);

            UpdateReframeButtonState();
            UpdateLivePreview(null, null);
            UpdateHealthStrip();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnAspectClicked(string aspect)
    {
        _selectedAspect = aspect;
        if (aspect == ProjectSettings.AspectCustom)
        {
            _syncing = true;
            try
            {
                foreach (var (key, pill) in _aspectButtons)
                    pill.IsChecked = key == aspect;
                foreach (var (_, pill) in _tierButtons)
                    pill.IsChecked = false;
                if (_customSizeRow is not null)
                    _customSizeRow.Visibility = Visibility.Visible;
            }
            finally
            {
                _syncing = false;
            }

            _customWidthBox?.Focus();
            _customWidthBox?.SelectAll();
            return;
        }

        var (w, h) = ProjectSettings.PresetSize(aspect, _selectedTier);
        ApplySettings(frameWidth: w, frameHeight: h);
    }

    private void OnTierClicked(int shortSide)
    {
        _selectedTier = shortSide;
        var aspect = _selectedAspect == ProjectSettings.AspectCustom ? ProjectSettings.Aspect16x9 : _selectedAspect;
        _selectedAspect = aspect;
        var (w, h) = ProjectSettings.PresetSize(aspect, shortSide);
        ApplySettings(frameWidth: w, frameHeight: h);
    }

    private void CustomBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        ApplyCustomSize();
    }

    private void ApplyCustomSize()
    {
        if (_customWidthBox is null || _customHeightBox is null)
            return;
        if (!int.TryParse(_customWidthBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
            || !int.TryParse(_customHeightBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            || w < Models.NewProjectRequest.SmallestSide || h < Models.NewProjectRequest.SmallestSide
            || w > Models.NewProjectRequest.LargestSide || h > Models.NewProjectRequest.LargestSide)
        {
            _viewModel.StatusText = $"Enter width and height between {Models.NewProjectRequest.SmallestSide} and {Models.NewProjectRequest.LargestSide} px.";
            return;
        }

        ApplySettings(frameWidth: w / 2 * 2, frameHeight: h / 2 * 2);
    }

    private void ApplyReframeNow()
    {
        if (!_viewModel.SequenceHasClips || _reframe == SmartReframePolicy.KeepLayout)
            return;
        ApplySettings(frameWidth: _viewModel.FrameWidth, frameHeight: _viewModel.FrameHeight);
    }

    private void OnCanvasBackgroundClicked(CanvasBackgroundMode mode)
    {
        if (mode == CanvasBackgroundMode.CustomColor)
        {
            if (_viewModel.Document.CanvasBackground != CanvasBackgroundMode.CustomColor)
                ApplySettings(canvasBackground: CanvasBackgroundMode.CustomColor);
            PickCanvasColor();
            return;
        }

        ApplySettings(canvasBackground: mode);
    }

    private void PickCanvasColor()
    {
        if (_pickingColor)
            return;

        var originalMode = _viewModel.Document.CanvasBackground;
        var originalColor = _viewModel.CurrentProjectSettings.CanvasBackgroundColor;
        _pickingColor = true;
        try
        {
            var chosen = ColorPickerService.PickHex(
                _owner,
                originalColor,
                onLivePreview: hex =>
                {
                    _viewModel.PreviewCanvasBackground(CanvasBackgroundMode.CustomColor, hex);
                    if (_customSwatch is not null)
                        _customSwatch.Background = BrushFromHex(hex);
                    UpdateLivePreview(null, null, overrideBg: CanvasBackgroundMode.CustomColor, overrideHex: hex);
                },
                anchorElement: _customColorButton is { IsVisible: true } ? _customColorButton : _panel,
                title: "Canvas Background Color",
                supportsAlpha: false);

            // Restore pre-picker state before either reverting (Cancel) or committing as one clean Undo step (OK).
            _viewModel.PreviewCanvasBackground(originalMode, originalColor);
            if (chosen is not null)
                ApplySettings(canvasBackground: CanvasBackgroundMode.CustomColor, canvasBackgroundColor: chosen);
            else
                SyncFromViewModel();
        }
        finally
        {
            _pickingColor = false;
            _hover.Release();
        }
    }

    private void ApplySettings(
        int frameWidth = 0,
        int frameHeight = 0,
        FrameRate? frameRate = null,
        ProjectColorSpace? colorSpace = null,
        ProjectPixelAspect? pixelAspect = null,
        int? sampleRate = null,
        ProjectDropScaling? dropScaling = null,
        CanvasBackgroundMode? canvasBackground = null,
        string? canvasBackgroundColor = null,
        int? loudnessTarget = null)
    {
        var current = _viewModel.CurrentProjectSettings;
        _viewModel.ApplyProjectSettings(
            frameWidth,
            frameHeight,
            frameRate,
            colorSpace ?? current.ColorSpace,
            pixelAspect ?? current.PixelAspect,
            sampleRate ?? current.SampleRate,
            undoable: true,
            _reframe,
            dropScaling,
            canvasBackground,
            canvasBackgroundColor,
            loudnessTarget);
        SyncFromViewModel();
    }

    // ----- Live Canvas Preview (within flyout) -----

    private void PreviewAspectHover(string aspect)
    {
        if (aspect == ProjectSettings.AspectCustom)
            return;
        var (w, h) = ProjectSettings.PresetSize(aspect, _selectedTier);
        UpdateLivePreview(w, h);
    }

    private void PreviewTierHover(int shortSide)
    {
        var aspect = _selectedAspect == ProjectSettings.AspectCustom ? ProjectSettings.Aspect16x9 : _selectedAspect;
        var (w, h) = ProjectSettings.PresetSize(aspect, shortSide);
        UpdateLivePreview(w, h);
    }

    private void PreviewCustomInputs()
    {
        if (_syncing || _customWidthBox is null || _customHeightBox is null)
            return;
        if (int.TryParse(_customWidthBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
            && int.TryParse(_customHeightBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            && w >= Models.NewProjectRequest.SmallestSide && h >= Models.NewProjectRequest.SmallestSide)
        {
            UpdateLivePreview(w / 2 * 2, h / 2 * 2);
        }
    }

    private void UpdateLivePreview(int? previewW, int? previewH, CanvasBackgroundMode? overrideBg = null, string? overrideHex = null)
    {
        if (_previewFrame is null || _previewClip is null || _previewBadge is null)
            return;

        var w = previewW ?? (_viewModel.FrameWidth > 0 ? _viewModel.FrameWidth : 1920);
        var h = previewH ?? (_viewModel.FrameHeight > 0 ? _viewModel.FrameHeight : 1080);
        var aspect = (double)w / Math.Max(h, 1);

        const double maxW = 108, maxH = 66;
        double frameW, frameH;
        if (aspect >= maxW / maxH)
        {
            frameW = maxW;
            frameH = Math.Max(14, Math.Round(maxW / aspect));
        }
        else
        {
            frameH = maxH;
            frameW = Math.Max(14, Math.Round(maxH * aspect));
        }

        _previewFrame.Width = frameW;
        _previewFrame.Height = frameH;

        var current = _viewModel.CurrentProjectSettings;
        var bg = overrideBg ?? (previewW.HasValue && _reframe == SmartReframePolicy.BlurFill ? CanvasBackgroundMode.BlurFill : current.CanvasBackground);
        var hex = overrideHex ?? current.CanvasBackgroundColor;
        _previewFrame.Background = bg switch
        {
            CanvasBackgroundMode.Transparent => CheckerBrush,
            CanvasBackgroundMode.CustomColor => BrushFromHex(hex),
            CanvasBackgroundMode.BlurFill => BlurPreviewBrush,
            _ => Brushes.Black,
        };

        // Preview clip aspect (earliest video clip if known, else standard 16:9 sample clip).
        var clipAspect = 16.0 / 9.0;
        if (_viewModel.ComputeSequenceHealth().FirstClip is { Width: > 0, Height: > 0 } first)
            clipAspect = (double)first.Width / first.Height;

        double clipW, clipH;
        switch (_reframe)
        {
            case SmartReframePolicy.FillAll:
                if (clipAspect >= aspect)
                {
                    clipH = frameH;
                    clipW = Math.Round(frameH * clipAspect);
                }
                else
                {
                    clipW = frameW;
                    clipH = Math.Round(frameW / clipAspect);
                }
                break;

            case SmartReframePolicy.KeepLayout:
                clipW = Math.Round(frameW * 0.68);
                clipH = Math.Round(clipW / clipAspect);
                break;

            default: // FitAll or BlurFill
                if (clipAspect >= aspect)
                {
                    clipW = frameW;
                    clipH = Math.Max(8, Math.Round(frameW / clipAspect));
                }
                else
                {
                    clipH = frameH;
                    clipW = Math.Max(8, Math.Round(frameH * clipAspect));
                }
                break;
        }

        _previewClip.Width = clipW;
        _previewClip.Height = clipH;
        var tag = ProjectSettings.AspectOf(w, h);
        _previewBadge.Text = string.Create(CultureInfo.InvariantCulture, $"{w}\u00D7{h} \u00B7 {tag}");
    }

    private void UpdateReframeButtonState()
    {
        if (_applyReframeButton is null)
            return;
        _applyReframeButton.IsEnabled = _viewModel.SequenceHasClips && _reframe != SmartReframePolicy.KeepLayout;
    }

    private void UpdateHealthStrip()
    {
        if (_healthList is null || _matchFirstClipButton is null)
            return;

        var report = _viewModel.ComputeSequenceHealth();
        _healthList.Children.Clear();
        foreach (var alert in report.Alerts.Take(4))
        {
            var row = new DockPanel { Margin = new Thickness(0, 1.5, 0, 1.5) };
            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                Fill = alert.Severity switch
                {
                    SequenceHealthSeverity.Warning => WarnDot,
                    SequenceHealthSeverity.Info => InfoDot,
                    _ => OkDot,
                },
            };
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);

            var text = new TextBlock
            {
                Text = alert.Message,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = alert.Message,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (alert.Severity == SequenceHealthSeverity.Ok)
                text.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
            row.Children.Add(text);
            _healthList.Children.Add(row);
        }

        _matchFirstClipButton.IsEnabled = report.FirstClip is not null && !report.MatchesFirstClip;
        _matchFirstClipButton.ToolTip = report.FirstClip is { } target
            ? report.MatchesFirstClip
                ? $"Sequence already matches {target.Name}."
                : $"Match {target.Name} ({target.Width}\u00D7{target.Height})."
            : "No video clip on the Sequence yet.";
    }

    private void ShowSavedConfirmation()
    {
        if (_defaultSavedBadge is null)
            return;
        _defaultSavedBadge.Visibility = Visibility.Visible;
        _hideSavedBadge.Poke();
    }

    // ----- Small UI builders -----

    private static TextBlock SectionLabel(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
        return label;
    }

    private static TextBlock RowLabel(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
        return label;
    }

    private static ToggleButton MakePresetPill(string label, string automationName)
    {
        var pill = new ToggleButton
        {
            Content = label,
            FontSize = 11,
            Padding = new Thickness(4, 3, 4, 3),
            Margin = new Thickness(1.5, 0, 1.5, 0),
        };
        System.Windows.Automation.AutomationProperties.SetName(pill, automationName);
        return pill;
    }

    private static void AddLabeledCell(Grid grid, int row, int col, string labelText, FrameworkElement control, int spanCols = 1)
    {
        var stack = new StackPanel { Margin = new Thickness(0, row == 0 ? 0 : 5, 0, 0) };
        var label = new TextBlock { Text = labelText, FontSize = 10.5, Margin = new Thickness(0, 0, 0, 2) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
        stack.Children.Add(label);
        stack.Children.Add(control);
        Grid.SetRow(stack, row);
        Grid.SetColumn(stack, col);
        if (spanCols > 1)
            Grid.SetColumnSpan(stack, spanCols);
        grid.Children.Add(stack);
    }

    private static void SelectKey<T>(ComboBox box, T key)
    {
        if (box.ItemsSource is IEnumerable<LabeledChoice<T>> choices)
            box.SelectedItem = choices.FirstOrDefault(c => EqualityComparer<T>.Default.Equals(c.Key, key));
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        Models.ColorSpaces.TryParseHex(hex, out var parsed, out _)
            ? UiBrushes.Frozen(parsed.R, parsed.G, parsed.B)
            : UiBrushes.Frozen(0, 0, 0);

    private static DrawingBrush CreateCheckerBrush()
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(UiBrushes.Frozen(0x20, 0x20, 0x24), null, new RectangleGeometry(new Rect(0, 0, 12, 12))));
        var light = new GeometryGroup();
        light.Children.Add(new RectangleGeometry(new Rect(0, 0, 6, 6)));
        light.Children.Add(new RectangleGeometry(new Rect(6, 6, 6, 6)));
        group.Children.Add(new GeometryDrawing(UiBrushes.Frozen(0x34, 0x34, 0x3A), null, light));
        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 12, 12),
            ViewportUnits = BrushMappingMode.Absolute,
        };
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateBlurPreviewBrush() => UiBrushes.Frozen(0x28, 0x32, 0x42);
}
