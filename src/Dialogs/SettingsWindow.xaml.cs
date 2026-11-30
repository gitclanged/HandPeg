using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using HandPegApp.Models;
using HandPegApp.Services;
using HandPegApp.ViewModels;
using Microsoft.Win32;

namespace HandPegApp;

/// <summary>
/// Edits a copy of the settings; Save writes back only properties changed here (<see cref="AppSettings.CopyEdited"/>), preserving
/// concurrent changes to the live settings (GPU failure marks, Automation tab, hardware tests).
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings = AppSettings.Current.Clone();

    // Unedited snapshot at open; Save diffs the edited copy against it.
    private readonly AppSettings _opened = AppSettings.Current.Clone();
    private readonly System.Collections.ObjectModel.ObservableCollection<SquishPreset> _squishPresets;

    private void AddSquishPreset_Click(object sender, RoutedEventArgs e)
    {
        var preset = new SquishPreset { Name = "New Preset", TargetSizeMb = 10, AudioKbps = 96 };
        _settings.SquisherPresets.Add(preset);
        _squishPresets.Add(preset);
    }

    private static IEnumerable<TabItem> FindTabs(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is TabControl tabs)
            {
                foreach (var tab in tabs.Items.OfType<TabItem>())
                    yield return tab;
                yield break;
            }

            foreach (var tab in FindTabs(child))
                yield return tab;
        }
    }

    private void ScrollbarSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsLoaded)
            Application.Current.Resources["GlobalScrollBarThickness"] = Math.Clamp(e.NewValue, 4, 16);
    }

    private void MoveSquishPresetUp_Click(object sender, RoutedEventArgs e) => MoveSquishPreset(sender, -1);

    private void MoveSquishPresetDown_Click(object sender, RoutedEventArgs e) => MoveSquishPreset(sender, 1);

    // The order of the list is the order on the startup dialog, which shows only the first few.
    private void MoveSquishPreset(object sender, int by)
    {
        if (sender is not FrameworkElement { DataContext: SquishPreset preset })
            return;

        var (from, to) = (_squishPresets.IndexOf(preset), _squishPresets.IndexOf(preset) + by);
        if (from < 0 || to < 0 || to >= _squishPresets.Count)
            return;

        _squishPresets.Move(from, to);
        _settings.SquisherPresets.RemoveAt(from);
        _settings.SquisherPresets.Insert(to, preset);
    }

    // ----- The drop overlay's style presets: an ordered list, as the Squisher's is -----

    private List<string> _allStyles = [];
    private System.Collections.ObjectModel.ObservableCollection<string> _overlayStyles = [];

    // The list a button operates on.
    private (System.Collections.ObjectModel.ObservableCollection<string> List, List<string> All, ComboBox Add) OverlayListOf(object sender) =>
        (_overlayStyles, _allStyles, OverlayStyleAddBox);

    private void MoveOverlayPresetUp_Click(object sender, RoutedEventArgs e) => MoveOverlayPreset(sender, -1);

    private void MoveOverlayPresetDown_Click(object sender, RoutedEventArgs e) => MoveOverlayPreset(sender, 1);

    // The order of the list is the order on the overlay, which shows only the first so many.
    private void MoveOverlayPreset(object sender, int by)
    {
        if (sender is not FrameworkElement { DataContext: string name })
            return;

        var list = OverlayListOf(sender).List;
        var (from, to) = (list.IndexOf(name), list.IndexOf(name) + by);
        if (from >= 0 && to >= 0 && to < list.Count)
            list.Move(from, to);
    }

    private void RemoveOverlayPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string name })
        {
            OverlayListOf(sender).List.Remove(name);
            RefreshOverlayAddBoxes();
        }
    }

    private void AddOverlayPreset_Click(object sender, RoutedEventArgs e)
    {
        var (list, _, add) = OverlayListOf(sender);
        if (add.SelectedItem is string name && !list.Contains(name))
        {
            list.Add(name);
            RefreshOverlayAddBoxes();
        }
    }

    // An empty list is the overlay's own choice: the most recent styles, or the first encoding presets.
    private void ResetOverlayPresets_Click(object sender, RoutedEventArgs e)
    {
        OverlayListOf(sender).List.Clear();
        RefreshOverlayAddBoxes();
    }

    // Each Add box offers what is not on its list yet.
    private void RefreshOverlayAddBoxes()
    {
        var left = _allStyles.Where(name => !_overlayStyles.Contains(name)).ToList();
        OverlayStyleAddBox.ItemsSource = left;
        OverlayStyleAddBox.SelectedItem = left.FirstOrDefault();
    }

    private void RestoreSquishPresets_Click(object sender, RoutedEventArgs e)
    {
        _settings.SquisherPresets = SquishPreset.Defaults();
        _squishPresets.Clear();
        foreach (var preset in _settings.SquisherPresets)
            _squishPresets.Add(preset);
    }

    private void RemoveSquishPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SquishPreset preset })
        {
            _settings.SquisherPresets.Remove(preset);
            _squishPresets.Remove(preset);
        }
    }
    private readonly MainViewModel _viewModel;

    /// <summary>Drop-down entry whose stored value differs from its label (FFmpeg encoder name, or blank for the built-in default).</summary>
    public sealed record Choice(string Name, string Display)
    {
        public override string ToString() => Display;
    }

    // ----- About -----

    private void Link_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try
        {
            ShellOpen.Open(e.Uri.AbsoluteUri);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Controls.UiFault.Show(ErrorText, $"The page could not be opened: {ex.Message}", "Settings: open a web page", ex);
        }

        e.Handled = true;
    }

    /// <summary>Check for Updates: queries now and shows the result; the main window offers the restart after this window closes.</summary>
    private void CheckForUpdates_Click(object sender, RoutedEventArgs e) => Faults.Forget(CheckForUpdates_ClickAsync(sender, e), nameof(CheckForUpdates_Click));

    private async Task CheckForUpdates_ClickAsync(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = "Checking...";
        var (result, detail) = await AppUpdater.CheckNowAsync();
        UpdateStatusText.Text = result switch
        {
            AppUpdater.CheckResult.UpToDate => $"HandPeg {detail} is the newest release.",
            AppUpdater.CheckResult.Ready => $"HandPeg {detail} is downloaded. It goes in when HandPeg is restarted: use Restart to Update in the main window, or just close HandPeg.",
            AppUpdater.CheckResult.Found => $"HandPeg {detail} is available. Press Update at the bottom of the main window to download and put it in.",
            AppUpdater.CheckResult.Available => $"HandPeg {detail} is available. This copy does not update itself: get it from {AppUpdater.ReleasesPage}",
            _ => $"The check could not be made: {detail}",
        };
        CheckUpdateButton.IsEnabled = true;
    }

    // ----- Pinned dependency builds -----

    /// <summary>Enabling Allow Untested Dependency Updates confirms first (same warning as Force Update); disabling does not.</summary>
    private void AllowUnpinned_Click(object sender, RoutedEventArgs e)
    {
        if (AllowUnpinnedBox.IsChecked == true && !DependencyPanel.ConfirmUnpinned(this, installNow: false))
            AllowUnpinnedBox.IsChecked = false;
    }

    // ----- Auto-Captions: the style captions start with -----

    private void DefaultCaptionStyle_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new CaptionStyleDialog(_settings.DefaultCaptionStyle ?? new CaptionStyle()) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            _settings.DefaultCaptionStyle = dialog.EditedStyle;
            ShowDefaultCaptionStyle();
        }
    }

    private void ResetDefaultCaptionStyle_Click(object sender, RoutedEventArgs e)
    {
        _settings.DefaultCaptionStyle = null;
        ShowDefaultCaptionStyle();
    }

    private void ShowDefaultCaptionStyle()
    {
        DefaultCaptionStyleText.Text = _settings.DefaultCaptionStyle is { } style
            ? $"{style.FontName} {style.FontSize}, {style.Animation}, up to {style.MaxWordsPerLine} words"
            : "the built-in style";
        RefreshStageSoon();
    }

    /// <summary>
    /// Opens at the category a name routes to (<see cref="CategoryNamed"/>: "Timeline", "Preview", "Keybinds", ...), for a pane's
    /// "More > Settings..."; an unknown name leaves the selection alone.
    /// </summary>
    public void ShowTab(string header)
    {
        var category = CategoryNamed(header);
        if (SettingsTabs.Items.OfType<TabItem>().FirstOrDefault(item => category != SettingsCategory.None && CategoryOf(item) == category) is { } tab)
            SettingsTabs.SelectedItem = tab;
    }

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(this);

        // Overlays the editor at its size (CoverWindow): content follows UiScale, window size does not.
        UiScale.SetKeepsItsSize(this, true);
        _viewModel = viewModel;
        DataContext = _settings;

        // Squisher presets: the edited copy's objects in an observable list so rows can be added and removed.
        _squishPresets = new System.Collections.ObjectModel.ObservableCollection<SquishPreset>(_settings.SquisherPresets);
        SquishPresetList.ItemsSource = _squishPresets;

        // Wrap each tab's content in a ScrollViewer unless it already has one.
        foreach (var tab in FindTabs(this))
        {
            if (tab.Content is UIElement content and not ScrollViewer)
            {
                tab.Content = null;
                tab.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = content, Focusable = false };
            }
        }

        // Scrollbar style previews live with the slider; cancel reverts to the saved value.
        Closed += (_, _) => Application.Current.Resources["GlobalScrollBarThickness"] = Math.Clamp(AppSettings.Current.ScrollbarThickness, 4, 16);

        // Block installs while an encode, preview or transcription uses the tools.
        Dependencies.AppIsBusy = viewModel.IsBusy;

        Closed += (_, _) => Dependencies.CancelAll();
        Dependencies.Changed += () =>
        {
            viewModel.OnDependenciesChanged();
            UpdateWhisperStatus();
        };

        // Force Update and Restore Pinned change the live setting immediately; sync General's box (bound to the copy) so Save keeps it.
        Dependencies.OffersPinnedBuilds = true;
        Dependencies.UnpinnedChanged += allowed =>
        {
            _settings.AllowUnpinnedDependencyUpdates = allowed;
            AllowUnpinnedBox.IsChecked = allowed;
        };

        ShowCacheUsage();
        WatchCrashReports();
        InitializeExplorerPreviews();
        YtDlpDefaultText.Text = $"Default: {AppSettings.DefaultYtDlpReleaseUrl}";
        FfmpegDefaultText.Text = $"Default: {AppSettings.DefaultFfmpegReleaseUrl}";

        // About: version and whether this install can self-update.
        AboutText.Text = $"Version {AppUpdater.CurrentVersion}  ·  " + (AppPaths.IsSelfContained
            ? "self-contained copy: it keeps everything in its own folder, and is updated by replacing that folder."
            : "updates itself from its GitHub releases when it was put in by the installer: a newer one is offered at startup, and downloaded when you press Update.");
        RepositoryLink.NavigateUri = new Uri(AppSettings.HandPegRepositoryUrl);
        RepositoryLink.Inlines.Add(AppSettings.HandPegRepositoryUrl);
        if (AppUpdater.ReadyVersion is { } ready)
            UpdateStatusText.Text = $"HandPeg {ready} is downloaded and goes in when HandPeg is restarted.";
        else if (AppUpdater.FoundVersion is { } found)
            UpdateStatusText.Text = $"HandPeg {found} is available: press Update at the bottom of the main window.";
        WhisperDefaultText.Text = $"Default: {AppSettings.DefaultWhisperReleaseUrl}";

        // Two-way choices stored as a flag each.

        TimeFormatBox.SelectedIndex = _settings.ShowTimesAsFrames ? 1 : 0;
        DroppedClipsBox.SelectedIndex = _settings.DroppedClipsJoinTrack ? 1 : 0;


        // Drop overlay lists, seeded with what the overlay currently shows (picked items or its fallbacks).
        _allStyles = StyleFile.All().Select(s => s.Name).ToList();

        var styles = _settings.SplashStylePresets.Select(Path.GetFileNameWithoutExtension).OfType<string>().Where(_allStyles.Contains).Distinct().ToList();
        _overlayStyles = new(styles.Count > 0 ? styles : _allStyles.Take(8));
        OverlayStyleList.ItemsSource = _overlayStyles;
        RefreshOverlayAddBoxes();

        // Keep showing a saved model name that is no longer offered, so it is not silently replaced.
        var models = DependencyUpdater.WhisperModels.ToList();
        if (!models.Contains(_settings.WhisperModel) && !string.IsNullOrWhiteSpace(_settings.WhisperModel))
            models.Add(_settings.WhisperModel);
        ThemeBox.ItemsSource = ThemeManager.Themes;
        ResetBox.ItemsSource = AppSettings.ResetTargets;
        _settings.Theme = ThemeManager.Normalize(_settings.Theme);
        ThemeBox.SelectedItem = _settings.Theme;

        // Current GPUs for the four role lists (the Export GPU list is filled only there).
        var adapters = GpuAdapters.All;
        InitializeGpuRoles(adapters);
        InitializeGpuEngine();
        InitializeMultiGpu();
        SyncMultiGpuOverflowChecks();

        // Performance: the choices that are numbers, with Auto first.
        static List<NumberChoice> Numbers(string auto, IEnumerable<int> values) => [new(auto, 0), .. values.Select(v => new NumberChoice(v.ToString(System.Globalization.CultureInfo.InvariantCulture), v))];
        var cores = Environment.ProcessorCount;
        BackgroundJobsBox.ItemsSource = Numbers($"Auto ({WorkScheduler.LaneLimit(WorkLane.Background)})", Enumerable.Range(1, Math.Min(cores, 8)));
        BackgroundThreadsBox.ItemsSource = Numbers("Auto", new[] { 1, 2, 4, 6, 8, 12, 16 }.Where(v => v <= cores));
        WhisperThreadsBox.ItemsSource = Numbers("Auto", new[] { 1, 2, 4, 6, 8, 12, 16 }.Where(v => v <= cores));
        ReservedCoresBox.ItemsSource = new List<NumberChoice> { new($"Auto ({new AppSettings { ReservedCores = -1 }.EffectiveReservedCores})", -1), new("None", 0) }
            .Concat(Enumerable.Range(1, Math.Max(Math.Min(cores - 2, 8), 0)).Select(v => new NumberChoice(v.ToString(System.Globalization.CultureInfo.InvariantCulture), v))).ToList();
        BackgroundGpuBox.ItemsSource = new List<NumberChoice> { new(GpuAdapters.BackgroundAdapter is { } card && _settings.BackgroundGpu == -1 ? $"Auto ({card.Name})" : "Auto", -1), new("Processor Only", -2) }
            .Concat(DistinctCards(adapters).Select(a => new NumberChoice(a.Display, a.Index))).ToList();
        foreach (var (box, value) in new[] { (BackgroundJobsBox, _settings.BackgroundJobs), (BackgroundThreadsBox, _settings.BackgroundToolThreads),
                     (WhisperThreadsBox, _settings.WhisperThreads), (ReservedCoresBox, _settings.ReservedCores), (BackgroundGpuBox, _settings.BackgroundGpu) })
        {
            // Values not in the list (e.g. a core count from another PC) reset to Auto.
            if (box.ItemsSource is List<NumberChoice> choices && choices.All(c => c.Value != value))
                box.SelectedValue = choices[0].Value;
            else
                box.SelectedValue = value;
        }

        if (!AppSettings.BackgroundPriorities.Contains(_settings.BackgroundPriority))
            _settings.BackgroundPriority = AppSettings.PriorityBelowNormal;

        PresetBarBox.ItemsSource = AppSettings.PresetBarLocations;
        if (!AppSettings.PresetBarLocations.Contains(_settings.PresetBarLocation))
            _settings.PresetBarLocation = AppSettings.PresetBarInExport;
        PresetBarBox.SelectedItem = _settings.PresetBarLocation;

        WhisperModelBox.ItemsSource = models;
        WhisperModelBox.SelectedItem = _settings.WhisperModel;

        // Whisper languages; a saved language no longer offered resets to English.
        DefaultLanguageBox.ItemsSource = MainViewModel.KnownWhisperLanguages;
        if (!MainViewModel.KnownWhisperLanguages.Contains(_settings.WhisperDefaultLanguage))
            _settings.WhisperDefaultLanguage = "en";
        DefaultLanguageBox.SelectedItem = _settings.WhisperDefaultLanguage;
        ShowDefaultCaptionStyle();

        // Startup encoder choices: detected encoders plus the saved one even if undetected (hardware appears once probed).
        var video = viewModel.VideoEncoders.Where(e => e.Family != EncoderFamily.Copy).Select(e => new Choice(e.Name, e.DisplayName)).ToList();
        if (_settings.DefaultVideoEncoder.Length > 0 && video.All(c => c.Name != _settings.DefaultVideoEncoder))
            video.Add(new Choice(_settings.DefaultVideoEncoder, _settings.DefaultVideoEncoder));
        DefaultVideoBox.ItemsSource = video.Prepend(new Choice("", "Built-in default (Copy)")).ToList();
        DefaultAudioBox.ItemsSource = AudioTrack.AllCodecs.Select(c => new Choice(c, c)).Prepend(new Choice("", "Built-in default (Copy)")).ToList();
        DefaultBitrateBox.ItemsSource = AudioTrack.AllBitrates.Select(b => new Choice(b, b)).Prepend(new Choice("", "Built-in default")).ToList();
        (DefaultVideoBox.SelectedValue, DefaultAudioBox.SelectedValue, DefaultBitrateBox.SelectedValue) =
            (_settings.DefaultVideoEncoder, _settings.DefaultAudioEncoder, _settings.DefaultAudioBitrate);

        // The rest of the default encoding settings: each list leads with HandPeg's own default.
        static List<Choice> With(string builtIn, IEnumerable<string> values) => [new Choice("", builtIn), .. values.Select(v => new Choice(v, v))];
        DefaultContainerBox.ItemsSource = With("Built-in default (mp4)", viewModel.Containers);
        DefaultRateControlBox.ItemsSource = With("Built-in default (VBR)", viewModel.RateControls);
        DefaultFramerateBox.ItemsSource = With("Built-in default (match project settings)", viewModel.Framerates);
        DefaultMergeBox.ItemsSource = new List<Choice> { new("", "As the mode starts"), new("on", "Mix into one track"), new("off", "Keep them apart") };
        (DefaultSampleRateBox.ItemsSource, DefaultChannelsBox.ItemsSource) = (AudioChannelChoice.SampleRates, AudioChannelChoice.Choices);
        _settings.DefaultAudioSampleRate = AudioChannelChoice.NormalizeRate(_settings.DefaultAudioSampleRate);
        _settings.DefaultAudioChannels = AudioChannelChoice.Normalize(_settings.DefaultAudioChannels);
        (DefaultContainerBox.SelectedValue, DefaultRateControlBox.SelectedValue, DefaultFramerateBox.SelectedValue, DefaultMergeBox.SelectedValue) =
            (_settings.DefaultContainer, _settings.DefaultRateControl, _settings.DefaultFramerate, _settings.DefaultMergeAudio);
        DefaultQualityBox.Text = _settings.DefaultQuality?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        FillDefaultEncoderPresets();

        // The automation rows show the view model's rules, and the choices of the grid's two drop-down columns.
        DefaultPresetRow.DataContext = RulesGrid.DataContext = viewModel;
        RuleTypeColumn.ItemsSource = SmartRule.Types;
        PresetColumn.ItemsSource = viewModel.PresetNames;

        // Refresh installed-state when IsBusy returns to false after an install or model download.
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Closed += (_, _) => viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        UpdateWhisperStatus();

        // Title bar (mirrors the editor's), card-grouped option surfaces, category rail and live preview stage.
        GroupSectionsIntoCards();
        InitializeTitleBar();
        InitializeScreen();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsBusy))
        {
            Dependencies.AppIsBusy = _viewModel.IsBusy;
            UpdateWhisperStatus();
        }
        else if (e.PropertyName == nameof(MainViewModel.StatusText))
        {
            UpdateTitleStatus();
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TextBox target })
            return;

        var dialog = new OpenFileDialog { Title = "Select the executable", Filter = "Programs|*.exe|All files|*.*" };
        if (dialog.ShowDialog(this) == true)
            target.Text = dialog.FileName;
    }

    /// <summary>The encoder preset steps of the default encoder chosen, with the built-in default first.</summary>
    private void FillDefaultEncoderPresets()
    {
        var chosen = DefaultVideoBox.SelectedValue as string ?? "";
        var steps = _viewModel.EncoderPresetsFor(chosen);
        var current = _settings.DefaultEncoderPreset;
        DefaultEncoderPresetBox.ItemsSource = new List<Choice> { new("", "Built-in default (slowest, best)") }.Concat(steps.Select(p => new Choice(p, p))).ToList();
        DefaultEncoderPresetBox.SelectedValue = steps.Contains(current) ? current : "";
        DefaultEncoderPresetBox.IsEnabled = steps.Count > 0;
    }

    private void DefaultVideoBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DefaultEncoderPresetBox is not null)
            FillDefaultEncoderPresets();
    }

    private void UseCurrentEncoding_Click(object sender, RoutedEventArgs e)
    {
        var current = _viewModel.CurrentEncodingSettings();
        (_settings.DefaultVideoEncoder, _settings.DefaultEncoderPreset, _settings.DefaultRateControl, _settings.DefaultTargetBitrate) =
            (current.VideoEncoder, current.EncoderPreset, current.RateControl, current.TargetBitrate);
        (_settings.DefaultQuality, _settings.DefaultFramerate, _settings.DefaultCustomFramerate, _settings.DefaultTenBit) =
            (current.Quality, current.Framerate, current.CustomFramerate, current.TenBit);
        (_settings.DefaultContainer, _settings.DefaultWebOptimized) = (current.Container ?? "", _viewModel.WebOptimized);
        (_settings.DefaultOutputWidth, _settings.DefaultOutputHeight, _settings.DefaultVerticalVideo) = (current.OutputWidth, current.OutputHeight, current.UseVerticalResolution == true);
        (_settings.DefaultAudioEncoder, _settings.DefaultAudioBitrate, _settings.DefaultMergeAudio, _settings.DefaultNormalizeAudio) =
            (current.AudioEncoder == MainViewModel.CopyOption ? "" : current.AudioEncoder, current.AudioBitrate, current.MergeAudioTracks ? "on" : "off", current.NormalizeAudio);
        (_settings.DefaultAudioSampleRate, _settings.DefaultAudioChannels) = (current.AudioSampleRate, AudioChannelChoice.Normalize(current.AudioChannels));
        RefreshEncodingDefaults();
    }

    private void ResetEncodingDefaults_Click(object sender, RoutedEventArgs e)
    {
        (_settings.DefaultVideoEncoder, _settings.DefaultEncoderPreset, _settings.DefaultRateControl, _settings.DefaultTargetBitrate) = ("", "", "", "");
        (_settings.DefaultQuality, _settings.DefaultFramerate, _settings.DefaultCustomFramerate, _settings.DefaultTenBit) = (null, "", "", false);
        (_settings.DefaultContainer, _settings.DefaultWebOptimized) = ("", true);
        (_settings.DefaultOutputWidth, _settings.DefaultOutputHeight, _settings.DefaultVerticalVideo) = ("", "", false);
        (_settings.DefaultAudioEncoder, _settings.DefaultAudioBitrate, _settings.DefaultMergeAudio, _settings.DefaultNormalizeAudio) = ("", "", "", false);
        (_settings.DefaultAudioSampleRate, _settings.DefaultAudioChannels) = (0, AudioChannelChoice.Stereo);
        RefreshEncodingDefaults();
    }

    /// <summary>Refreshes default encoding fields after code changes them (the settings copy is not observable).</summary>
    private void RefreshEncodingDefaults()
    {
        var context = DataContext;
        DataContext = null;
        DataContext = context;
        (DefaultVideoBox.SelectedValue, DefaultAudioBox.SelectedValue, DefaultBitrateBox.SelectedValue) =
            (_settings.DefaultVideoEncoder, _settings.DefaultAudioEncoder, _settings.DefaultAudioBitrate);
        (DefaultContainerBox.SelectedValue, DefaultRateControlBox.SelectedValue, DefaultFramerateBox.SelectedValue, DefaultMergeBox.SelectedValue) =
            (_settings.DefaultContainer, _settings.DefaultRateControl, _settings.DefaultFramerate, _settings.DefaultMergeAudio);
        DefaultQualityBox.Text = _settings.DefaultQuality?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        FillDefaultEncoderPresets();
    }

    /// <summary>Shows each preview cache's usage beside its limit (and on the stage gauges).</summary>
    private void ShowCacheUsage()
    {
        var held = new long[3];
        var i = 0;
        foreach (var (cache, text) in new[] { (PreviewCache.Timeline, TimelineCacheUsage), (PreviewCache.Browser, BrowserCacheUsage), (PreviewCache.Proxies, ProxyCacheUsage) })
        {
            var (bytes, files) = cache.Measure();
            text.Text = files == 0 ? "Empty" : $"{PreviewCache.Describe(bytes)} in use";
            held[i++] = bytes;
        }

        _cacheBytes = (held[0], held[1], held[2]);
        RefreshStageSoon();
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e) => Faults.Forget(ClearCache_ClickAsync(sender, e), nameof(ClearCache_Click));

    private async Task ClearCache_ClickAsync(object sender, RoutedEventArgs e)
    {
        var cache = sender switch
        {
            Button { Tag: "Browser" } => PreviewCache.Browser,
            Button { Tag: "Proxies" } => PreviewCache.Proxies,
            _ => PreviewCache.Timeline,
        };

        // Delete off the UI thread; large proxy caches take time.
        IsEnabled = false;
        try
        {
            await Task.Run(cache.Clear);
        }
        finally
        {
            IsEnabled = true;
        }

        ShowCacheUsage();
    }

    // Discard the saved encoder probe; it reruns on Settings save or next start.
    private void RetestEncoders_Click(object sender, RoutedEventArgs e)
    {
        EncoderProber.ForgetSavedResult();
        RetestEncodersButton.IsEnabled = false;
        RetestEncodersButton.Content = "Hardware Encoders Will Be Tested Again";
    }

    private void BrowseCookies_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TextBox target })
            return;

        var dialog = new OpenFileDialog { Title = "Choose a cookies file", Filter = "Cookies files|*.txt|All files|*.*" };
        if (dialog.ShowDialog(this) == true)
            target.Text = dialog.FileName;
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TextBox target })
            return;

        // Never probe or open a network folder initially: an unreachable share blocks the UI thread for the SMB timeout. Use the
        // dialog's last location instead.
        var current = target.Text.Trim().Trim('"');
        var dialog = new OpenFolderDialog { Title = "Choose a folder" };
        if (current.Length > 0 && !IsNetworkPathForm(current) && Directory.Exists(current))
            dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) == true)
            target.Text = dialog.FolderName;
    }

    /// <summary>
    /// Whether a path names a network share by its form alone (\\server\share, //server/share, \\?\UNC\server\share), asking nothing of the
    /// disk or the network: safe on the window's thread. A device path to a local disk (\\?\C:\...) is not one.
    /// </summary>
    internal static bool IsNetworkPathForm(string path)
    {
        static bool Separator(char c) => c is '\\' or '/';
        if (path.Length < 2 || !Separator(path[0]) || !Separator(path[1]))
            return false;

        // \\?\ and \\.\ name a device: the network only as UNC\ (\\?\UNC\server\share), a local disk or volume otherwise.
        if (path.Length >= 4 && (path[2] is '?' or '.') && Separator(path[3]))
            return path.Length >= 8 && path.AsSpan(4).StartsWith("UNC", StringComparison.OrdinalIgnoreCase) && Separator(path[7]);
        return true;
    }

    /// <summary>
    /// Reopens the welcome window, which saves itself; this window closes without saving (its copy is stale) and the main window
    /// applies the result.
    /// </summary>
    private void RunFirstRun_Click(object sender, RoutedEventArgs e)
    {
        var firstRun = new FirstRunWindow { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, AppIsBusy = _viewModel.IsBusy };
        firstRun.DependenciesChanged += _viewModel.OnDependenciesChanged;
        firstRun.ShowDialog();
        (Owner as MainWindow)?.ApplyFirstRunLayout();
        _viewModel.OnSettingsSaved();
        DialogResult = false;
    }

    // ----- Diagnostics: crash reports (General tab; see CrashReporter) -----

    /// <summary>Shows crash report count and size; refreshed on activation.</summary>
    private void WatchCrashReports()
    {
        ShowCrashReportUsage();
        Activated += (_, _) => ShowCrashReportUsage();
    }

    private void ShowCrashReportUsage()
    {
        var (count, bytes) = CrashReports.Measure(AppPaths.Crashes);
        CrashReportsUsage.Text = count switch
        {
            0 => "No crash reports",
            1 => $"1 crash report, {PreviewCache.Describe(bytes)}",
            _ => $"{count} crash reports, {PreviewCache.Describe(bytes)}",
        };
        ClearCrashReportsButton.IsEnabled = count > 0;
    }

    // The policy box saves immediately; mirror it into the copy so a later Save keeps it.
    private void PrivacyPolicy_Click(object sender, RoutedEventArgs e) =>
        PrivacyPolicyDialog.ShowFor(this, _settings.SendCrashReports, on =>
        {
            _settings.SendCrashReports = on;
            CrashReportsCheck.IsChecked = on;
        });

    private void OpenCrashReportsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!PrivacyPolicyDialog.OpenCrashReportsFolder())
            ErrorText.Text = $"The crash reports folder could not be opened: {AppPaths.Crashes}";
    }

    private void ClearCrashReports_Click(object sender, RoutedEventArgs e)
    {
        CrashReports.Clear(AppPaths.Crashes);
        ShowCrashReportUsage();
    }

    // ----- Explorer thumbnails (General > Projects and saving) -----

    private void InitializeExplorerPreviews()
    {
        // Thumbnail handler registration is machine state, which portable copies never create.
        if (AppPaths.IsSelfContained || AppPaths.IsPortable)
            (ExplorerThumbnailsCheck.IsEnabled, ExplorerThumbnailsHint.Visibility) = (false, Visibility.Visible);
    }

    // ----- Card-grouped sections & instant search with in-place match highlighting -----

    private const string SectionCardTag = "SettingsSectionCard";
    private const string OptionRowTag = "SettingsOptionRow";

    /// <summary>Attached property set true on option rows that directly match the current Settings search query.</summary>
    public static readonly DependencyProperty IsSearchMatchProperty = DependencyProperty.RegisterAttached(
        "IsSearchMatch", typeof(bool), typeof(SettingsWindow), new PropertyMetadata(false));

    public static bool GetIsSearchMatch(DependencyObject element) => (bool)element.GetValue(IsSearchMatchProperty);

    public static void SetIsSearchMatch(DependencyObject element, bool value) => element.SetValue(IsSearchMatchProperty, value);

    // Maps each card's inner option panel to its section title and opening hint (used by SettingsWindow.Stage.cs).
    private readonly Dictionary<Panel, string> _sectionOfPanel = [];
    private readonly Dictionary<Panel, string?> _introOfPanel = [];
    private readonly List<Border> _highlightedRows = [];

    /// <summary>Count of matching option rows for the active search query (read by goldens).</summary>
    internal int SearchMatchCount { get; private set; }

    /// <summary>Option row borders currently highlighted in-place by search (read by goldens).</summary>
    internal IReadOnlyList<Border> HighlightedSearchRows => _highlightedRows;

    /// <summary>
    /// Groups each tab's flat SectionTitle-delimited options into visual inspector cards (InspectorCardBrush + 1px border) while
    /// keeping every SectionTitle TextBlock as a direct child of the tab panel and wrapping each option in an OptionRowHost border
    /// for in-place search highlighting.
    /// </summary>
    private void GroupSectionsIntoCards()
    {
        var sectionStyle = TryFindResource("SectionTitle");
        var hintStyle = TryFindResource("Hint");
        var cardStyle = TryFindResource("SectionCard") as Style;
        var rowStyle = TryFindResource("OptionRowHost") as Style;

        Border WrapRow(FrameworkElement option) => new() { Style = rowStyle, Tag = OptionRowTag, Child = option };

        void WrapFoldedPanel(Panel folded, string sectionTitle)
        {
            _sectionOfPanel[folded] = sectionTitle;
            var children = folded.Children.OfType<FrameworkElement>().ToList();
            folded.Children.Clear();
            string? intro = null;
            foreach (var child in children)
            {
                if (child is TextBlock heading && ReferenceEquals(heading.Style, sectionStyle))
                {
                    folded.Children.Add(heading);
                }
                else if (child is TextBlock hint && ReferenceEquals(hint.Style, hintStyle))
                {
                    intro ??= hint.Text;
                    folded.Children.Add(hint);
                }
                else if (child is Expander { Content: Panel nested } innerFold)
                {
                    WrapFoldedPanel(nested, innerFold.Header as string ?? sectionTitle);
                    folded.Children.Add(innerFold);
                }
                else
                {
                    folded.Children.Add(WrapRow(child));
                }
            }

            _introOfPanel[folded] = intro;
        }

        foreach (var tab in SettingsTabs.Items.OfType<TabItem>())
        {
            if ((tab.Content is ScrollViewer scroller ? scroller.Content : tab.Content) is not Panel panel)
                continue;

            var snapshot = panel.Children.OfType<FrameworkElement>().ToList();
            panel.Children.Clear();

            StackPanel? currentCardPanel = null;
            string currentSection = tab.Header as string ?? "";
            string? currentIntro = null;

            void FlushCard()
            {
                if (currentCardPanel is null)
                    return;
                _sectionOfPanel[currentCardPanel] = currentSection;
                _introOfPanel[currentCardPanel] = currentIntro;
                panel.Children.Add(new Border { Style = cardStyle, Tag = SectionCardTag, Child = currentCardPanel });
                currentCardPanel = null;
                currentIntro = null;
            }

            foreach (var child in snapshot)
            {
                if (child is TextBlock heading && ReferenceEquals(heading.Style, sectionStyle))
                {
                    FlushCard();
                    currentSection = heading.Text;
                    panel.Children.Add(heading);
                    continue;
                }

                currentCardPanel ??= new StackPanel();
                if (child is TextBlock hint && ReferenceEquals(hint.Style, hintStyle))
                {
                    currentIntro ??= hint.Text;
                    currentCardPanel.Children.Add(hint);
                }
                else if (child is Expander { Content: Panel folded } fold)
                {
                    WrapFoldedPanel(folded, fold.Header as string ?? currentSection);
                    currentCardPanel.Children.Add(fold);
                }
                else
                {
                    currentCardPanel.Children.Add(WrapRow(child));
                }
            }

            FlushCard();
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    // Pre-search expanded state per folded section, restored when the search clears.
    private Dictionary<Expander, bool>? _foldsOpenBeforeSearch;

    /// <summary>
    /// Filters options across all card-grouped sections by search text against words, tooltip, or section title; empty cards and
    /// tabs hide; matching option rows highlight in-place. Folded sections expand on match and restore when cleared.
    /// </summary>
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var query = SearchBox.Text.Trim();
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (query.Length > 0)
            _foldsOpenBeforeSearch ??= Folds().ToDictionary(fold => fold, fold => fold.IsExpanded);

        _highlightedRows.Clear();
        SearchMatchCount = 0;

        TabItem? firstMatch = null;
        foreach (var tab in SettingsTabs.Items.OfType<TabItem>())
        {
            var panel = (tab.Content is ScrollViewer scroller ? scroller.Content : tab.Content) as Panel;
            if (panel is null)
                continue;

            var any = ShowMatches(panel, query, false);
            tab.Visibility = query.Length == 0 || any ? Visibility.Visible : Visibility.Collapsed;
            if (any)
                firstMatch ??= tab;
        }

        if (query.Length == 0 && _foldsOpenBeforeSearch is { } open)
        {
            foreach (var (fold, wasOpen) in open)
                fold.IsExpanded = wasOpen;
            _foldsOpenBeforeSearch = null;
        }

        if (query.Length > 0)
        {
            SearchMatchCountText.Text = SearchMatchCount switch
            {
                0 => "No matching settings",
                1 => "1 matching setting",
                _ => $"{SearchMatchCount} matching settings",
            };
            SearchMatchCountText.Visibility = Visibility.Visible;
        }
        else
        {
            SearchMatchCountText.Visibility = Visibility.Collapsed;
        }

        // The tab that was open may just have been hidden.
        if (query.Length > 0 && firstMatch is not null && SettingsTabs.SelectedItem is TabItem { Visibility: not Visibility.Visible })
            SettingsTabs.SelectedItem = firstMatch;
    }

    // All folded sections (including inside section cards and nested) across tabs, walked by ShowMatches.
    private IEnumerable<Expander> Folds()
    {
        static IEnumerable<Expander> FoldsIn(Panel panel)
        {
            foreach (var child in panel.Children.OfType<FrameworkElement>())
            {
                if (child is Border { Tag: SectionCardTag, Child: Panel cardPanel })
                {
                    foreach (var inner in FoldsIn(cardPanel))
                        yield return inner;
                }
                else if (child is Expander fold)
                {
                    yield return fold;
                    if (fold.Content is Panel folded)
                    {
                        foreach (var inner in FoldsIn(folded))
                            yield return inner;
                    }
                }
            }
        }

        foreach (var tab in SettingsTabs.Items.OfType<TabItem>())
        {
            if ((tab.Content is ScrollViewer scroller ? scroller.Content : tab.Content) is not Panel panel)
                continue;
            foreach (var fold in FoldsIn(panel))
                yield return fold;
        }
    }

    /// <summary>Filters one panel (tab, section card, or folded section) and highlights matching rows in-place.</summary>
    /// <param name="allMatch">The section or fold title matched: show everything in it.</param>
    private bool ShowMatches(Panel panel, string query, bool allMatch)
    {
        var any = false;
        FrameworkElement? title = null;
        var titleMatches = allMatch;
        var sectionStyle = TryFindResource("SectionTitle");

        foreach (var child in panel.Children.OfType<FrameworkElement>())
        {
            if (child is TextBlock heading && ReferenceEquals(heading.Style, sectionStyle))
            {
                (title, titleMatches) = (heading, allMatch || (query.Length > 0 && Contains(heading.Text, query)));
                heading.Visibility = query.Length == 0 || titleMatches ? Visibility.Visible : Visibility.Collapsed;
                any |= titleMatches && query.Length > 0;
                continue;
            }

            if (child is Border { Tag: SectionCardTag, Child: Panel cardPanel } card)
            {
                var foundInCard = ShowMatches(cardPanel, query, titleMatches);
                var showCard = query.Length == 0 || titleMatches || foundInCard;
                card.Visibility = showCard ? Visibility.Visible : Visibility.Collapsed;
                if ((foundInCard || titleMatches) && query.Length > 0)
                {
                    any = true;
                    if (title is not null)
                        title.Visibility = Visibility.Visible;
                }

                continue;
            }

            // Folded section: search its options and expand on match (restored when cleared).
            if (child is Expander { Content: Panel folded } fold)
            {
                var headerMatch = query.Length > 0 && fold.Header is string header && Contains(header, query);
                var found = ShowMatches(folded, query, titleMatches || headerMatch) && query.Length > 0;
                var showFold = query.Length == 0 || titleMatches || headerMatch || found;
                fold.Visibility = showFold ? Visibility.Visible : Visibility.Collapsed;
                if (query.Length > 0)
                    fold.IsExpanded = found || headerMatch;
                if ((found || headerMatch) && query.Length > 0)
                {
                    any = true;
                    if (title is not null)
                        title.Visibility = Visibility.Visible;
                }

                continue;
            }

            if (child is Border { Tag: OptionRowTag } rowHost)
            {
                var directMatch = query.Length > 0 && Contains(TextOf(rowHost), query);
                var matches = query.Length == 0 || titleMatches || directMatch;
                rowHost.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
                SetIsSearchMatch(rowHost, directMatch);
                if (directMatch)
                {
                    SearchMatchCount++;
                    _highlightedRows.Add(rowHost);
                }

                if (matches && query.Length > 0)
                {
                    any = true;
                    if (title is not null)
                        title.Visibility = Visibility.Visible;
                }

                continue;
            }

            var textMatch = query.Length == 0 || titleMatches || Contains(TextOf(child), query);
            child.Visibility = textMatch ? Visibility.Visible : Visibility.Collapsed;
            if (textMatch && query.Length > 0)
            {
                any = true;
                if (title is not null)
                    title.Visibility = Visibility.Visible;
            }
        }

        return any;
    }

    // Invalid path or URL on Save: reveal its folded section and tab.
    private void ShowAdvancedTools()
    {
        // Clear the search first (which restores folds), then expand.
        if (AdvancedToolsExpander.Visibility != Visibility.Visible)
            SearchBox.Clear();
        AdvancedToolsExpander.IsExpanded = true;
        ShowTab("Tools");
        AdvancedToolsExpander.BringIntoView();
    }

    private static bool Contains(string text, string query) => text.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>All searchable text of an option: text, content and tooltip, recursively.</summary>
    private static string TextOf(DependencyObject element)
    {
        var text = new System.Text.StringBuilder();
        void Collect(DependencyObject item)
        {
            switch (item)
            {
                case TextBlock block:
                    text.Append(block.Text).Append(' ');
                    break;

                // Multi-run lines (shortcut key + action) keep their text in Inlines.
                case System.Windows.Documents.Run run:
                    text.Append(run.Text).Append(' ');
                    break;
                case ContentControl { Content: string content }:
                    text.Append(content).Append(' ');
                    break;
            }

            if (item is FrameworkElement { ToolTip: string tip })
                text.Append(tip).Append(' ');
            if (item is FrameworkElement named)
                text.Append(System.Windows.Automation.AutomationProperties.GetName(named)).Append(' ');

            foreach (var child in LogicalTreeHelper.GetChildren(item).OfType<DependencyObject>())
                Collect(child);
        }

        Collect(element);
        return text.ToString();
    }

    // ----- whisper.cpp -----

    private void WhisperModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WhisperModelBox.SelectedItem is string model)
        {
            _settings.WhisperModel = model;

            // The list above offers to download the model chosen here.
            if (IsLoaded)
                Dependencies.PreferModel(model);
        }

        UpdateWhisperStatus();
    }

    // After the binding has put the new text into the settings.
    private void WhisperPathBox_TextChanged(object sender, TextChangedEventArgs e) => Dispatcher.BeginInvoke(UpdateWhisperStatus);


    /// <summary>Says what is installed: the program, and the model selected in the box.</summary>
    private void UpdateWhisperStatus()
    {
        // Raised once while the window is still being built.
        if (WhisperStatusText is null)
            return;

        // The box may hold a path not saved yet; what counts for the status is what is typed there now.
        var custom = _settings.WhisperPath.Trim().Trim('"');
        var program = custom.Length > 0
            ? (File.Exists(custom) ? "using your own whisper.exe" : "your whisper.exe was not found")
            : File.Exists(DependencyUpdater.WhisperPath) ? "whisper.exe installed" : "whisper.exe not installed";
        var model = WhisperModelBox.SelectedItem as string ?? "";
        var modelFile = new FileInfo(DependencyUpdater.GetWhisperModelPath(model.Length > 0 ? model : "none"));
        var modelState = model.Length == 0 ? "no model selected"
            : modelFile.Exists ? $"model downloaded ({modelFile.Length / 1048576.0:0} MB)"
            : "model not downloaded";

        WhisperStatusText.Text = $"{program}; {modelState}";
    }

    // ----- Automation: smart rules -----
    // Rules save on edit; the tab has no Save button and Cancel does not revert them.

    private void AddFolderRule_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Videos in this folder get the preset" };
        if (dialog.ShowDialog(this) == true)
            SelectRule(_viewModel.AddSmartRule(SmartRule.Folder, dialog.FolderName), edit: false);
    }

    // Added with a word to replace, already in edit so it can be typed over at once.
    private void AddKeywordRule_Click(object sender, RoutedEventArgs e) => SelectRule(_viewModel.AddSmartRule(SmartRule.Keyword, "keyword"), edit: true);

    private void AddExtensionRule_Click(object sender, RoutedEventArgs e) => SelectRule(_viewModel.AddSmartRule(SmartRule.Extension, "*.mkv"), edit: true);

    private void SelectRule(SmartRule? rule, bool edit)
    {
        if (rule is null)
        {
            // Why not is said in the main window's status bar, which this window covers.
            ErrorText.Text = _viewModel.StatusText;
            return;
        }

        RulesGrid.SelectedItem = rule;
        RulesGrid.ScrollIntoView(rule);
        if (edit)
        {
            RulesGrid.CurrentCell = new DataGridCellInfo(rule, RulesGrid.Columns[1]);
            RulesGrid.Focus();
            RulesGrid.BeginEdit();
        }
    }

    private void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is SmartRule rule)
            _viewModel.RemoveSmartRule(rule);
    }

    // The edit reaches the rule once this event has returned, so the save waits for that.
    private void RulesGrid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction == DataGridEditAction.Commit)
            Dispatcher.BeginInvoke(_viewModel.SaveAutomation, System.Windows.Threading.DispatcherPriority.Background);
    }

    // ----- Backup & Export -----

    private const string BackupFileFilter = "Text file (JSON)|*.txt;*.json|All files|*.*";

    /// <summary>
    /// Initial folder for export/import dialogs: Documents\HandPeg (not Projects, where an export would be listed as a project).
    /// </summary>
    private static string BackupFolder()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.UserRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return AppPaths.UserRoot;
    }

    private void ExportSettings_Click(object sender, RoutedEventArgs e) =>
        Export("Export Settings & Presets", $"HandPeg settings {DateTime.Now:yyyy-MM-dd}.txt", path =>
        {
            BackupExporter.ExportSettingsAndPresets(path);
            return $"Settings and presets exported to {path}";
        });

    private void ExportProjects_Click(object sender, RoutedEventArgs e) =>
        Export("Export All Projects", $"HandPeg projects {DateTime.Now:yyyy-MM-dd}.txt", path =>
        {
            var (exported, skipped) = BackupExporter.ExportProjects(path);
            return $"{exported} project{(exported == 1 ? "" : "s")} exported to {path}"
                   + (skipped > 0 ? $" ({skipped} unreadable file{(skipped == 1 ? "" : "s")} left out)" : "");
        });

    /// <summary>Asks where to save, runs the export and reports how it went.</summary>
    private void Export(string title, string fileName, Func<string, string> export)
    {
        var dialog = new SaveFileDialog { Title = title, Filter = "Text file (JSON)|*.txt|All files|*.*", FileName = fileName, DefaultExt = "txt", InitialDirectory = BackupFolder() };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            ExportStatusText.Text = export(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Controls.UiFault.Show(ExportStatusText, $"Export failed: {ex.Message}", "Settings: export settings and presets", ex);
        }
    }

    private void ImportSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsBusy)
        {
            ExportStatusText.Text = "Wait for the running operation to finish before importing settings.";
            return;
        }

        var dialog = new OpenFileDialog { Title = "Import Settings & Presets", Filter = BackupFileFilter, InitialDirectory = BackupFolder() };
        if (dialog.ShowDialog(this) != true)
            return;

        int presets;
        try
        {
            // A debounced settings save still waiting would otherwise write the old settings over the imported file.
            AppSettings.FlushPendingSave();
            presets = BackupImporter.ImportSettingsAndPresets(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            Controls.UiFault.Show(ExportStatusText, $"Import failed, nothing was changed: {ex.Message}", "Settings: import settings and presets", ex);
            return;
        }

        // In-memory state is now stale: reload both so no save before the restart overwrites the import.
        AppSettings.Reload();
        _viewModel.ReloadPresets();
        _viewModel.OnSettingsSaved();
        _viewModel.StatusText = $"Imported the settings and {presets} preset{(presets == 1 ? "" : "s")}.";

        MessageBox.Show(this,
            $"The settings and {presets} preset{(presets == 1 ? "" : "s")} were imported; tool paths, download sources, folders and devices were kept from this PC. "
            + "The files they replaced are kept as appsettings.json.bak and presets.json.bak.\n\nRestart HandPeg to apply all the changes. This window will now close.",
            "HandPeg", MessageBoxButton.OK, MessageBoxImage.Information);

        // Close without saving: this window's copy predates the import.
        DialogResult = false;
    }

    private void ImportProjects_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Import Projects", Filter = "Project files|*.hproj|Exported projects (Export All Projects)|*.txt;*.json|All files|*.*", Multiselect = true, InitialDirectory = BackupFolder() };
        if (dialog.ShowDialog(this) != true)
            return;

        var (imported, skipped) = BackupImporter.ImportProjects(dialog.FileNames);
        ExportStatusText.Text = $"{imported} project{(imported == 1 ? "" : "s")} imported into {ProjectStore.Folder}"
                                + (skipped > 0 ? $" ({skipped} left out: not a project, or already there)" : "");
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        // Catch a mistyped path here rather than as a puzzling failure at the next download or encode.
        foreach (var path in new[] { _settings.YtDlpPath, _settings.FfmpegPath, _settings.FfprobePath, _settings.WhisperPath })
        {
            var cleaned = path.Trim().Trim('"');
            if (cleaned.Length > 0 && !File.Exists(cleaned))
            {
                ErrorText.Text = $"File not found: {cleaned}";
                ShowAdvancedTools();
                return;
            }
        }

        // The default quality: a whole number from 0 to 51, or blank for the built-in one.
        var quality = DefaultQualityBox.Text.Trim();
        if (quality.Length == 0)
        {
            _settings.DefaultQuality = null;
        }
        else if (int.TryParse(quality, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 51)
        {
            _settings.DefaultQuality = value;
        }
        else
        {
            ErrorText.Text = $"The default quality has to be a whole number from 0 to 51, or blank: {quality}";
            return;
        }

        var downloads = _settings.DownloadFolder.Trim().Trim('"');
        if (downloads.Length > 0 && !Path.IsPathFullyQualified(downloads))
        {
            ErrorText.Text = $"The download folder has to be a full path, such as D:\\Videos: {downloads}";
            return;
        }

        _settings.DownloadFolder = downloads;

        foreach (var url in new[] { _settings.YtDlpReleaseUrl, _settings.FfmpegReleaseUrl, _settings.WhisperReleaseUrl })
        {
            var trimmed = url.Trim();
            if (trimmed.Length > 0 && !(Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
            {
                ErrorText.Text = $"Not an https address: {trimmed}";
                ShowAdvancedTools();
                return;
            }
        }


        _settings.ShowTimesAsFrames = TimeFormatBox.SelectedIndex == 1;
        _settings.DroppedClipsJoinTrack = DroppedClipsBox.SelectedIndex == 1;
        _settings.SplashStylePresets = _overlayStyles.Select(name => name + StyleFile.Extension).ToList();


        // The keys and the Lightning Dial, as the Keybinds page has them (SettingsWindow.Keybinds.cs).
        SaveKeybinds();
        _settings.TidyForSave();

        // Write back only fields changed here; Smart Rules and the default preset are saved live by the Automation tab.
        try
        {
            AppSettings.Update(current => AppSettings.CopyEdited(_opened, _settings, current), saveNow: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Controls.UiFault.Show(ErrorText, $"Could not write {AppSettings.FilePath}: {ex.Message}", "Settings: save", ex);
            return;
        }

        // Keybinds, the dial and the GPU frame cache budget apply only after a successful save (SettingsWindow.GpuEngine.cs).
        KeybindManager.Reload(AppSettings.Current);
        ApplyGpuEngine();

        // Apply the verbose flight recorder setting immediately, off the UI thread (it touches the disk).
        _ = Task.Run(DevFlightRecorder.Follow);
        DialogResult = true;
    }

    // Keeps GPU & NPU Roles' overflow boxes (EnableMultiGpuOverflow / EnableIgpuOverflow) synced with the Multi-GPU section's
    // live toggles (MultiGpuEnabled / MultiGpuIntegratedOverflow) and live owner readout.
    private void SyncMultiGpuOverflowChecks()
    {
        if (GpuDecodeThreadsBox.Parent is not FrameworkElement anchor || anchor.Parent is not Panel page)
            return;
        var multi = page.Children.OfType<CheckBox>().FirstOrDefault(c => System.Windows.Automation.AutomationProperties.GetName(c) == "Multi-GPU offload");
        var igpu = page.Children.OfType<CheckBox>().FirstOrDefault(c => System.Windows.Automation.AutomationProperties.GetName(c) == "Integrated GPU overflow");

        MultiGpuOverflowCheck.Click += (_, _) =>
        {
            var on = MultiGpuOverflowCheck.IsChecked == true;
            _settings.MultiGpuEnabled = on;
            if (multi is not null)
                multi.IsChecked = on;
            MultiGpuChanged();
        };
        if (multi is not null)
            multi.Click += (_, _) => MultiGpuOverflowCheck.IsChecked = multi.IsChecked == true;

        IgpuOverflowCheck.Click += (_, _) =>
        {
            var on = IgpuOverflowCheck.IsChecked == true;
            _settings.MultiGpuIntegratedOverflow = on;
            if (igpu is not null)
                igpu.IsChecked = on;
            MultiGpuChanged();
        };
        if (igpu is not null)
            igpu.Click += (_, _) => IgpuOverflowCheck.IsChecked = igpu.IsChecked == true;
    }
}

/// <summary>Numeric Settings list entry: label and value.</summary>
public sealed record NumberChoice(string Display, int Value);
