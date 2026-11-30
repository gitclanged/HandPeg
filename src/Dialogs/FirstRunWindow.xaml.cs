using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using CommunityToolkit.Mvvm.ComponentModel;
using HandPegApp.Models;
using HandPegApp.Services;
using HandPegApp.Shell;

namespace HandPegApp;

/// <summary>Selectable optional AI model or runtime row shown on First-Run Screen 1.</summary>
public sealed partial class OptionalPackRow : ObservableObject
{
    public required OptionalDependencySpec Spec { get; init; }
    public string Id => Spec.Id;
    public string DisplayName => Spec.DisplayName;
    public string Category => Spec.Category;
    public string Summary => Spec.Summary;
    public string AutomationId => "Pack_" + Spec.Id;
    public string SizeText => Spec.ApproximateBytes >= 1024L * 1024 * 1024
        ? string.Create(CultureInfo.InvariantCulture, $"~{Spec.ApproximateBytes / (1024.0 * 1024 * 1024):0.#} GB")
        : string.Create(CultureInfo.InvariantCulture, $"~{Math.Max(1, Spec.ApproximateBytes / (1024 * 1024))} MB");

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _canSelect = true;
    [ObservableProperty] private string _stateLabel = "Optional";
}

/// <summary>
/// Chromeless floating First-Run popover (also reopenable from Settings), two screens (FirstRunWindow.Screens.cs):
/// (1) workspace layout, theme, live background core engine status (FFmpeg -> yt-dlp), and Additional Dependencies &amp; AI Models picker;
/// (2) GPU/NPU roles, DX12 Hardware Capability Flex &amp; Multi-GPU Setup, startup encoders, close behaviour and crash reporting.
/// </summary>
public partial class FirstRunWindow : Window
{
    // Theme at open, restored if closed without confirming.
    private readonly string _originalTheme = AppSettings.Current.Theme;
    private bool _confirmed;

    // Displayed hardware profile roles (FirstRunWindow.Profile.cs); persisted only by Start (Finish) on a first start.
    private HardwareBenchmarkRoles? _benchmarkRoles;
    private bool _closed;

    // Whether a workspace card was explicitly chosen; when reopened from Settings the current layout is kept otherwise.
    private bool _workspaceChosen;
    private readonly bool _initialized;

    // Whether the window starts background work (hardware profile, encoder probe, online component check); off only for goldens,
    // which must not touch the network or spawn workers.
    private readonly bool _live;
    private readonly ObservableCollection<OptionalPackRow> _optionalPacks = [];
    private CancellationTokenSource? _packsCancellation;
    private bool _packsRunning;

    /// <summary>Raised when a floating First-Run popover closes (true = Start Editing confirmed).</summary>
    public event Action<bool>? Completed;

    /// <summary>Additional Dependencies &amp; AI Models rows shown on Screen 1 (read by goldens).</summary>
    internal IReadOnlyList<OptionalPackRow> OptionalPacks => _optionalPacks;

    /// <summary>
    /// Opens First-Run as a chromeless floating DirectComposition popover centered over the live <paramref name="owner"/> window.
    /// Applies the chosen layout to the editor upon confirmation without blocking Frame 1.
    /// </summary>
    public static FirstRunWindow ShowFloatingOver(Window owner)
    {
        var popover = new FirstRunWindow(live: true)
        {
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        popover.Completed += confirmed =>
        {
            if (confirmed && owner is MainWindow editor)
                editor.ApplyFirstRunLayout();
        };
        popover.Show();
        return popover;
    }

    public FirstRunWindow()
        : this(live: true)
    {
    }

    /// <summary>
    /// With <paramref name="live"/> false (goldens) no background work starts and the component panel is omitted, so GitHub is never queried.
    /// </summary>
    internal FirstRunWindow(bool live)
    {
        _live = live;
        InitializeComponent();

        _chosenTheme = ThemeManager.Normalize(_originalTheme);
        PromptBox.IsChecked = AppSettings.Current.PromptToSaveOnExit;
        CrashReportsBox.IsChecked = AppSettings.Current.SendCrashReports;
        MultiGpuOverflowBox.IsChecked = AppSettings.Current.MultiGpuEnabled;
        IgpuOverflowBox.IsChecked = AppSettings.Current.MultiGpuIntegratedOverflow;

        // Default audio is encoded so audio edits never conflict with stream copy.
        AudioEncoderBox.ItemsSource = AudioTrack.AllCodecs;
        AudioEncoderBox.SelectedItem = AudioTrack.AllCodecs.Contains(AppSettings.Current.DefaultAudioEncoder) ? AppSettings.Current.DefaultAudioEncoder : "aac";
        AudioBitrateBox.ItemsSource = AudioTrack.AllBitrates;
        AudioBitrateBox.SelectedItem = AudioTrack.AllBitrates.Contains(AppSettings.Current.DefaultAudioBitrate) ? AppSettings.Current.DefaultAudioBitrate : "192k";

        // Screen 1: Additional Dependencies & AI Models picker (pinned pure-C# + local drop-ins).
        InitializeOptionalPacks();

        // Plain-language component descriptions; an existing FFmpeg is configured in Settings (ffmpeg.exe Path), not here.
        Dependencies.InstallLabel = "Download Required Components";
        Dependencies.ReadyLabel = "All required components are installed";

        // Two-screen setup: theme swatches, live miniature, slide transition, work-area fit, footer download progress.
        InitializeScreens();

        // Encoders: software immediately, hardware estimated from the profile, then probed via FFmpeg once present.
        _wantedEncoder = AppSettings.Current.DefaultVideoEncoder;
        RefreshEncoders();
        Closed += (_, _) =>
        {
            _closed = true;
            _probeCancellation.Cancel();
            _packsCancellation?.Cancel();

            // Kill hardware profile workers (estimate and full test) with the window; do not wait.
            _profileCancellation.Cancel();
        };

        // Closing aborts an install, so Start waits for it (or Cancel).
        Dependencies.RunningChanged += () => StartButton.IsEnabled = !Dependencies.IsRunning && !_finishing;

        // Compact mode: unified progress bar; per-component rows hidden.
        Dependencies.IsUnified = true;
        Dependencies.Refreshed += ApplyTier;
        ApplyTier();

        // Chromeless floating DirectComposition popover: FrameHook prevents classic NC frame; ApplyPopoverBackdrop enables rounded corners + acrylic.
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source?.AddHook(WindowFrame.FrameHook);
            ThemeManager.ApplyPopoverBackdrop(this);
        };
        Closed += (_, _) =>
        {
            if (!_confirmed)
            {
                AppSettings.Current.Theme = _originalTheme;
                ThemeManager.Apply();
            }

            Completed?.Invoke(_confirmed);
        };

        // Playback & A/V Sync Test result, persisted by Start Editing; when reopened, the last saved result is shown.
        SyncTestCard.Completed += result => _syncResult = result;
        SyncTestCard.ShowKept(AppSettings.Current.LastPlaybackSyncTest);

        // Role picked from a card menu, applied by Start Editing (FirstRunWindow.Profile.cs).
        RoleCards.RoleChosen += RoleCards_RoleChosen;

        if (live)
            StartLiveWork();
        else if (Dependencies.Parent is Panel holder)
            holder.Children.Remove(Dependencies);
        if (!live)
            ShowEngine(null, done: true);
        UpdateMultiGpuSetup();
        _initialized = true;
    }

    private void ClosePopover_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    // A/V Sync Test result from this window (null for none), written by Finish.
    private PlaybackSyncResult? _syncResult;

    /// <summary>Starts background work: core auto-download status mirror, encoder probe (with re-probes), and hardware profile.</summary>
    private void StartLiveWork()
    {
        _ = ProbeEncodersAsync();
        Dependencies.Changed += () => _ = ProbeEncodersAsync();

        // Re-probe after every install pass, including cancelled or failed ones that may still have installed FFmpeg.
        Dependencies.RunningChanged += () =>
        {
            if (!Dependencies.IsRunning)
                _ = ProbeEncodersAsync();
        };

        // Mirror immediate post-Frame-1 background core downloads (FFmpeg -> yt-dlp) without blocking UI.
        Action<CoreAutoDownloadProgress> coreProgress = update => Dispatcher.BeginInvoke(() =>
        {
            if (!_closed)
                ShowCoreAutoDownload(update);
        });
        DependencyUpdater.CoreAutoDownloadChanged += coreProgress;
        Closed += (_, _) => DependencyUpdater.CoreAutoDownloadChanged -= coreProgress;
        ShowCoreAutoDownload(DependencyUpdater.CurrentCoreAutoDownload);
        _ = DependencyUpdater.StartBackgroundCoreAutoDownload();

        // FFmpeg installed from any source while open: probe its encoders immediately on the UI thread, and rerun the full hardware
        // test that lacked a test clip without FFmpeg.
        Action<string> installed = tool =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_closed)
                    return;
                RefreshOptionalPackStates();
                if (tool == DependencyUpdater.Ffmpeg)
                {
                    _ = ProbeEncodersAsync();
                    MeasureAgainWithDecoding();
                }
            });
        };
        DependencyUpdater.Installed += installed;
        Closed += (_, _) => DependencyUpdater.Installed -= installed;

        // Hardware profile: estimate and the Direct3D 12 engine check now off-thread; full test once the window is shown (every open).
        StartProfile();
        StartEngineCheck();
        Loaded += Profile_Loaded;
    }

    // ----- Screen 1: Background Core Auto-Download status & Additional Dependencies / AI Models picker -----

    internal void ShowCoreAutoDownload(CoreAutoDownloadProgress progress)
    {
        if (progress.Active)
        {
            CoreAutoBadge.Text = "Downloading";
            CoreAutoStatusText.Text = progress.Text.Length > 0 ? progress.Text : "Downloading FFmpeg then yt-dlp...";
            CoreAutoProgress.Visibility = Visibility.Visible;
            CoreAutoProgress.IsIndeterminate = progress.Fraction < 0;
            CoreAutoProgress.Value = Math.Clamp(progress.Fraction, 0, 1);
            if (!Dependencies.IsRunning)
            {
                FooterProgressPanel.Visibility = Visibility.Visible;
                FooterProgress.Value = Math.Clamp(progress.Fraction, 0, 1);
                FooterProgressText.Text = CoreAutoStatusText.Text;
            }
        }
        else if (progress.Error is { Length: > 0 })
        {
            CoreAutoBadge.Text = "Failed";
            CoreAutoStatusText.Text = progress.Text.Length > 0 ? progress.Text : "Core engine install failed.";
            CoreAutoProgress.Visibility = Visibility.Collapsed;
            if (!Dependencies.IsRunning)
                FooterProgressPanel.Visibility = Visibility.Collapsed;
        }
        else if (progress.Completed)
        {
            CoreAutoBadge.Text = "Ready";
            CoreAutoStatusText.Text = "FFmpeg and yt-dlp ready.";
            CoreAutoProgress.Visibility = Visibility.Collapsed;
            if (!Dependencies.IsRunning)
                FooterProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void InitializeOptionalPacks()
    {
        _optionalPacks.Clear();
        foreach (var spec in DependencyUpdater.OptionalPacks)
        {
            var row = new OptionalPackRow { Spec = spec };
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(OptionalPackRow.IsSelected))
                {
                    ApplyTier();
                    UpdatePackButton();
                }
            };
            _optionalPacks.Add(row);
        }

        OptionalPacksList.ItemsSource = _optionalPacks;
        RefreshOptionalPackStates();
    }

    internal void RefreshOptionalPackStates()
    {
        var hasCuda = DependencyUpdater.IsNvidiaCudaAvailable;
        foreach (var row in _optionalPacks)
        {
            var state = DependencyUpdater.GetOptionalPackState(row.Id);
            switch (state)
            {
                case OptionalPackState.Installed:
                    row.StateLabel = "Installed";
                    row.IsSelected = true;
                    row.CanSelect = false;
                    break;
                case OptionalPackState.LocalDropIn:
                    row.StateLabel = "Local drop-in";
                    row.IsSelected = true;
                    row.CanSelect = true;
                    break;
                default:
                    if (row.Spec.RequiresNvidiaCuda && !hasCuda)
                    {
                        row.StateLabel = "NVIDIA only";
                        row.IsSelected = false;
                        row.CanSelect = false;
                    }
                    else
                    {
                        row.StateLabel = row.Spec.DefaultSelected ? "Recommended" : "Optional";
                        if (!_initialized)
                            row.IsSelected = row.Spec.DefaultSelected || (row.Spec.RequiresNvidiaCuda && hasCuda);
                        row.CanSelect = true;
                    }
                    break;
            }
        }

        UpdatePackButton();
    }

    private void UpdatePackButton()
    {
        if (DownloadSelectedPacksButton is null)
            return;

        var pending = _optionalPacks.Count(p => p.IsSelected && p.CanSelect);
        DownloadSelectedPacksButton.IsEnabled = !_packsRunning && !Dependencies.IsRunning && pending > 0;
        DownloadSelectedPacksButton.Content = _packsRunning ? "Installing..." : pending > 0 ? $"Install Selected ({pending})" : "All Selected Ready";
    }

    private void DownloadSelectedPacks_Click(object sender, RoutedEventArgs e) =>
        Faults.Forget(DownloadSelectedPacksAsync(), nameof(DownloadSelectedPacks_Click));

    private async Task DownloadSelectedPacksAsync()
    {
        if (_packsRunning)
            return;

        var chosen = _optionalPacks.Where(p => p.IsSelected && p.CanSelect).ToList();
        if (chosen.Count == 0)
            return;

        _packsRunning = true;
        _packsCancellation?.Dispose();
        _packsCancellation = new CancellationTokenSource();
        var token = _packsCancellation.Token;
        UpdatePackButton();
        FooterProgressPanel.Visibility = Visibility.Visible;
        try
        {
            var (installed, failed) = await InstallPacksSequentiallyAsync(
                chosen.Select(r => r.Id).ToList(),
                DependencyUpdater.InstallOptionalPackAsync,
                (index, count, p) =>
                {
                    if (_closed)
                        return;
                    var frac = p.Fraction >= 0 ? (index + Math.Clamp(p.Fraction, 0, 1)) / count : (double)index / count;
                    FooterProgress.Value = Math.Clamp(frac, 0, 1);
                    FooterProgressText.Text = p.Text;
                    OptionalPacksStatusText.Text = p.Text;
                },
                () =>
                {
                    if (!_closed)
                        RefreshOptionalPackStates();
                },
                token);

            if (!_closed)
            {
                var failedNames = failed.Select(f => chosen.FirstOrDefault(r => r.Id == f.Id)?.DisplayName ?? f.Id).ToList();
                OptionalPacksStatusText.Text = FormatPackBatchStatus(installed.Count, failedNames);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _packsRunning = false;
            if (!_closed)
            {
                if (!Dependencies.IsRunning && !DependencyUpdater.IsCoreAutoDownloading)
                    FooterProgressPanel.Visibility = Visibility.Collapsed;
                RefreshOptionalPackStates();
            }
        }
    }

    /// <summary>
    /// Installs every selected pack in order without letting a single pack failure skip the rest (injectable for deterministic goldens).
    /// </summary>
    internal static async Task<(List<string> Installed, List<(string Id, string Error)> Failed)> InstallPacksSequentiallyAsync(
        IReadOnlyList<string> ids,
        Func<string, IProgress<InstallProgress>, CancellationToken, Task<bool>> installer,
        Action<int, int, InstallProgress>? onProgress,
        Action? afterEach,
        CancellationToken token)
    {
        var installed = new List<string>();
        var failed = new List<(string Id, string Error)>();
        for (var i = 0; i < ids.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var id = ids[i];
            var index = i;
            var progress = new Progress<InstallProgress>(p => onProgress?.Invoke(index, ids.Count, p));
            try
            {
                if (await installer(id, progress, token))
                    installed.Add(id);
                else
                    failed.Add((id, "Unavailable on this device"));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (DependencyUpdater.IsInstallFailure(ex))
            {
                AppLog.Write($"First run: optional AI pack '{id}' install failed", ex);
                failed.Add((id, ex.Message));
            }

            afterEach?.Invoke();
        }

        return (installed, failed);
    }

    internal static string FormatPackBatchStatus(int installedCount, IReadOnlyList<string> failedNames)
    {
        if (failedNames.Count == 0)
            return "Selected AI models and packs are ready.";
        var names = string.Join(", ", failedNames);
        return installedCount > 0 ? $"Installed {installedCount}; failed: {names}." : $"Failed to install: {names}.";
    }

    // ----- The starting workspace -----

    private void Workspace_Checked(object sender, RoutedEventArgs e)
    {
        if (_initialized)
            _workspaceChosen = true;
        ShowStage();
    }

    /// <summary>
    /// Selected built-in layout name (as listed by the Layout button); the main window applies it and makes it the Default layout
    /// (MainWindow.TakeFirstRunLayout).
    /// </summary>
    private string ChosenWorkspace() =>
        new[] { StandardLayoutCard, ColorLayoutCard, AssemblyLayoutCard, ShortsLayoutCard, VerticalCreatorLayoutCard }.FirstOrDefault(c => c?.IsChecked == true)?.Tag as string
        ?? "Standard Editing";

    // ----- The required components -----

    // Speech models fetched by the whisper.cpp pack; the second becomes the active model.
    private const string TierBaseModel = "ggml-base.en.bin";
    private const string TierDefaultModel = "ggml-medium.en.bin";

    private bool WhisperPackSelected =>
        _optionalPacks.FirstOrDefault(p => p.Id == DependencyUpdater.PackWhisper)?.IsSelected == true;

    /// <summary>Updates the unified component panel payloads to match Screen 1's selected packs.</summary>
    private void ApplyTier()
    {
        if (Dependencies is null)
            return;

        if (WhisperPackSelected)
            Dependencies.SelectPayloads(DependencyUpdater.Tools, [TierBaseModel, TierDefaultModel, DependencyUpdater.VadModel]);
        else
            Dependencies.SelectPayloads([DependencyUpdater.Ffmpeg, DependencyUpdater.YtDlp], []);
    }

    // ----- The default encoders -----

    private readonly CancellationTokenSource _probeCancellation = new();

    // Encoder to select on refill: the saved one, or blank for the best available.
    private string _wantedEncoder;
    private bool _fillingEncoders;

    // Probed hardware encoders (null until answered; the profile estimate stands in), the estimate, and the last fill signature.
    private IReadOnlyList<string>? _verifiedHardware;
    private IReadOnlyList<string> _estimatedHardware = [];
    private string? _encodersShown;

    private void EncoderBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Preserve a manual choice across refills.
        if (!_fillingEncoders && EncoderBox.SelectedItem is EncoderOption chosen)
            _wantedEncoder = chosen.Name;
        UpdateCopyWarning();
    }

    private void UpdateCopyWarning()
    {
        // May fire during window construction.
        if (CopyWarningText is not null)
            CopyWarningText.Visibility = EncoderBox.SelectedItem is EncoderOption { Family: EncoderFamily.Copy } ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Refills the encoder list when its source changes: the FFmpeg probe once available (always authoritative), else the profile
    /// estimate; ranked for the Export role GPU.
    /// </summary>
    private void RefreshEncoders()
    {
        var hardware = _verifiedHardware ?? _estimatedHardware;
        var shown = $"{string.Join(",", hardware)}|{ExportEncoderSuffix(_profile)}|{HasQualcommAdreno(_profile)}";
        if (shown == _encodersShown)
            return;

        _encodersShown = shown;
        FillEncoders(hardware);
    }

    /// <summary>
    /// Encoder ranking: hardware first with the Export GPU's family leading (e.g. AMF before QSV when an AMD card is the Export GPU beside
    /// an Intel one), then NVENC, QSV, AMF, MF; then software; Copy last.
    /// </summary>
    private void FillEncoders(IReadOnlyList<string> hardware)
    {
        var (ordered, best) = RankEncoders(hardware, ExportEncoderSuffix(_profile));
        var adreno = HasQualcommAdreno(_profile);
        var encoders = ordered.Select(name => EncoderOption.FromHardwareName(name, adreno)).Concat(EncoderOption.Software).Append(EncoderOption.Copy).ToList();
        var select = encoders.FirstOrDefault(e => e.Name == _wantedEncoder) ?? encoders.First(e => e.Name == best);

        _fillingEncoders = true;
        EncoderBox.ItemsSource = encoders;
        EncoderBox.SelectedItem = select;
        _fillingEncoders = false;
        UpdateCopyWarning();
    }

    /// <summary>Applies the FFmpeg probe result (working hardware encoders), superseding the estimate.</summary>
    internal void ShowVerifiedEncoders(IReadOnlyList<string> hardware)
    {
        _verifiedHardware = hardware;
        RefreshEncoders();
        EncoderStatusText.Text = hardware.Count switch
        {
            0 => "No hardware encoders found on this machine.",
            1 => "1 hardware encoder found.",
            _ => $"{hardware.Count} hardware encoders found.",
        };
    }

    // Last probed FFmpeg identity and probe generation: re-probe only on a different FFmpeg; stale answers are dropped.
    private string _probedFfmpeg = "";
    private int _probeRun;

    // Latest probe task (running or completed); Start awaits it.
    private Task _probeTask = Task.CompletedTask;

    /// <summary>Probes the current FFmpeg's hardware encoders unless already probed.</summary>
    private Task ProbeEncodersAsync()
    {
        var task = ProbeOnceAsync();
        if (!task.IsCompleted)
            _probeTask = task;
        return task;
    }

    private async Task ProbeOnceAsync()
    {
        var ffmpeg = DependencyUpdater.FfmpegPath;
        if (!File.Exists(ffmpeg))
        {
            (_probedFfmpeg, _probeRun, _verifiedHardware) = ("", _probeRun + 1, null);
            RefreshEncoders();
            ProbeBar.Visibility = Visibility.Collapsed;
            ShowEstimatedEncoderStatus();
            return;
        }

        // Same file (path, size, mtime): the previous result stands.
        var file = new FileInfo(ffmpeg);
        var identity = FormattableString.Invariant($"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
        if (identity == _probedFfmpeg)
            return;

        _probedFfmpeg = identity;
        var run = ++_probeRun;
        ProbeBar.Visibility = Visibility.Visible;
        EncoderStatusText.Text = "Detecting GPU hardware encoders...";
        try
        {
            // ProbeAsync persists to encoder-probe.json, which the main window loads at start.
            var (hardware, _) = await EncoderProber.ProbeAsync(_probeCancellation.Token);
            if (run != _probeRun)
                return;

            ShowVerifiedEncoders(hardware);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Not recorded as probed: the next component change retries.
            if (run == _probeRun)
                (_probedFfmpeg, EncoderStatusText.Text) = ("", "Hardware encoders could not be checked.");
        }
        finally
        {
            if (run == _probeRun)
                ProbeBar.Visibility = Visibility.Collapsed;
        }
    }

    // Before FFmpeg exists: profile-estimated encoders, labelled as estimates.
    private void ShowEstimatedEncoderStatus()
    {
        // Probe answered or in progress (it reports its own status).
        if (_verifiedHardware is not null || _probedFfmpeg.Length > 0)
            return;

        EncoderStatusText.Text = _estimatedHardware.Count > 0
            ? "Estimated from the graphics cards: confirmed by FFmpeg once the core engines are downloaded."
            : "Hardware encoders are detected once the core engines are downloaded.";
    }

    // Crash report contents disclosure (included and excluded data).
    private void PrivacyPolicy_Click(object sender, RoutedEventArgs e) =>
        PrivacyPolicyDialog.ShowFor(this, CrashReportsBox.IsChecked == true, on => CrashReportsBox.IsChecked = on);

    /// <summary>Whether an encode, preview or transcription is running (only when reopened from Settings); installs are blocked meanwhile.</summary>
    public bool AppIsBusy
    {
        get => Dependencies.AppIsBusy;
        set => Dependencies.AppIsBusy = value;
    }

    /// <summary>Raised after components are installed or replaced from this window.</summary>
    public event Action? DependenciesChanged
    {
        add => Dependencies.Changed += value;
        remove => Dependencies.Changed -= value;
    }

    // Set while Start awaits the encoder probe.
    private bool _finishing;

    /// <summary>
    /// Start Editing: with FFmpeg present, awaits (or starts) the encoder probe so its result is saved and the best encoder selected
    /// (unless chosen manually) before settings are written.
    /// </summary>
    private void Start_Click(object sender, RoutedEventArgs e) => Faults.Forget(Start_ClickAsync(sender, e), nameof(Start_Click));

    private async Task Start_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (_finishing)
            return;

        if (_live && File.Exists(DependencyUpdater.FfmpegPath))
        {
            _finishing = true;
            StartButton.IsEnabled = false;
            (StartStatusText.Text, StartStatusText.Visibility) = ("Finishing GPU hardware encoder check...", Visibility.Visible);
            try
            {
                await ProbeEncodersAsync();
                while (!_probeTask.IsCompleted)
                    await _probeTask;
            }
            finally
            {
                _finishing = false;
                StartStatusText.Visibility = Visibility.Collapsed;
                StartButton.IsEnabled = !Dependencies.IsRunning;
            }

            // Window closed during the wait: not a Start.
            if (_closed)
                return;
        }

        Finish();
    }

    private void Finish()
    {
        // Kill hardware profile workers (pending estimate or full test) before the main window and compositor start.
        _profileCancellation.Cancel();
        SyncTestCard.Cancel();

        var settings = AppSettings.Current.Clone();
        if (_syncResult is { } sync)
            settings.LastPlaybackSyncTest = sync;
        var firstStart = !settings.FirstRunComplete;
        settings.Theme = _chosenTheme;

        // Reset UI defaults on a first start only; when reopened (Settings, or missing engines) existing view settings and layout stay.
        if (firstStart)
            settings.ApplyEditorDefaults();
        settings.DefaultVideoEncoder = EncoderBox.SelectedItem is EncoderOption encoder ? encoder.Name : "";
        if (EncoderBox.SelectedItem is EncoderOption { Family: var family } && ViewModels.MainViewModel.BestStepOf(family) is { } best)
            settings.DefaultEncoderPreset = best;
        settings.PromptToSaveOnExit = PromptBox.IsChecked == true;
        settings.SendCrashReports = CrashReportsBox.IsChecked == true;
        settings.MultiGpuEnabled = MultiGpuOverflowBox.IsChecked == true;
        settings.MultiGpuIntegratedOverflow = IgpuOverflowBox.IsChecked == true;
        (settings.DefaultAudioEncoder, settings.DefaultAudioBitrate) = (AudioEncoderBox.SelectedItem as string ?? "aac", AudioBitrateBox.SelectedItem as string ?? "192k");

        // Workspace: always on a first start; when reopened only if a card was explicitly chosen (a pre-ticked card never replaces the
        // current layout). The main window applies it and writes DockLayout (MainWindow.TakeFirstRunLayout).
        if (firstStart || _workspaceChosen)
            settings.FirstRunLayout = ChosenWorkspace();
        settings.FirstRunComplete = true;

        // Profile GPU roles apply on a first start only (reopened, Settings' roles are kept), matched against the profile's own GPU list
        // (this process does not enumerate GPUs). Decode and Background are always Auto regardless of older saved results.
        if (firstStart && _benchmarkRoles is { } roles && _profile is { } profile)
            HardwareBenchmarkService.WriteRoles(HardwareBenchmarkService.DecodeAndBackgroundAuto(roles), settings, [.. profile.Adapters.Select(a => a.Index)]);

        // Manually picked card roles apply on any open (roles are only ever assigned by explicit pick), matched to the profile's GPU list.
        if (_rolesChosen && (_profile ?? _figures) is { } listed)
            WritePicks(_picks, settings, [.. listed.Adapters.Where(a => a.SameCardAs < 0).Select(a => a.Index)]);

        // Use the captions package's larger model once installed.
        if (WhisperPackSelected && File.Exists(DependencyUpdater.GetWhisperModelPath(TierDefaultModel)))
            settings.WhisperModel = TierDefaultModel;

        try
        {
            settings.SaveAsCurrent();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("First run: the settings could not be saved", ex);

            // Settings folder not writable: choices apply for this session and the window reappears next start.
            MessageBox.Show(this, $"The settings could not be saved, so this window will be shown again next time.\n\n{ex.Message}",
                "HandPeg", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        _confirmed = true;
        ThemeManager.Apply();
        if (ComponentDispatcher.IsThreadModal)
            DialogResult = true;
        else
            Close();
    }
}
