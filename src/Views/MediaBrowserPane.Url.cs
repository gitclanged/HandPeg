using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HandPegApp.Services;

namespace HandPegApp.Views;

// ----- URL / yt-dlp downloader popover (Pass 6.0.2) -----
// Relocated from the retired EditorHeader AddMediaFlyout into the MediaBrowserPane header. Keeps DownloadResolution and
// DownloadSubtitles synced with the host view model via delegates so MediaBrowserPane remains decoupled from MainViewModel.
public partial class MediaBrowserPane
{
    private static readonly IReadOnlyList<string> DefaultDownloadResolutions = ["Best", "2160p", "1440p", "1080p", "720p", "480p", "360p"];
    private bool _syncingUrlPopover;

    /// <summary>Supported yt-dlp maximum height options supplied by the host (defaults to standard ladder).</summary>
    public IReadOnlyList<string>? DownloadResolutions { get; set; }

    /// <summary>Reads/writes the project's selected yt-dlp DownloadResolution.</summary>
    public Func<string>? GetDownloadResolution { get; set; }
    public Action<string>? SetDownloadResolution { get; set; }

    /// <summary>Reads/writes the project's DownloadSubtitles option.</summary>
    public Func<bool>? GetDownloadSubtitles { get; set; }
    public Action<bool>? SetDownloadSubtitles { get; set; }

    /// <summary>Reads/writes the current source URL/path text when opening or submitting the popover.</summary>
    public Func<string>? GetSourceUrl { get; set; }
    public Action<string>? SetSourceUrl { get; set; }

    /// <summary>Raised when the user submits a URL or file path (Enter or Download button).</summary>
    public event Action<string>? UrlSubmitted;

    /// <summary>Raised when the URL popover opens or its input box receives keyboard focus (pre-warms player).</summary>
    public event Action? UrlBoxFocused;

    /// <summary>True while the compact URL downloader popover is open.</summary>
    public bool IsUrlPopoverOpen => UrlDownloadPopup.IsOpen;

    /// <summary>Syncs controls from host state, places the popover via UiScale.PlaceAgainst, and opens it.</summary>
    public void OpenUrlPopover()
    {
        if (PickerMode)
            return;

        SyncUrlPopoverFromHost();
        if (PresentationSource.FromVisual(UrlDownloadButton) is not null)
            UiScale.PlaceAgainst(UrlDownloadPopup, UrlDownloadButton, UiScale.FlyoutSide.BelowEnd, 6);
        UrlDownloadPopup.IsOpen = true;
    }

    /// <summary>Closes the URL downloader popover.</summary>
    public void CloseUrlPopover() => UrlDownloadPopup.IsOpen = false;

    /// <summary>Syncs DownloadResolution, DownloadSubtitles and input text from host getters.</summary>
    internal void SyncUrlPopoverFromHost()
    {
        _syncingUrlPopover = true;
        try
        {
            var resolutions = DownloadResolutions is { Count: > 0 } supplied ? supplied : DefaultDownloadResolutions;
            UrlResolutionBox.ItemsSource = resolutions;
            var currentRes = GetDownloadResolution?.Invoke();
            UrlResolutionBox.SelectedItem = resolutions.FirstOrDefault(r => string.Equals(r, currentRes, StringComparison.OrdinalIgnoreCase)) ?? resolutions[0];
            UrlSubtitlesBox.IsChecked = GetDownloadSubtitles?.Invoke() == true;
            var currentSource = GetSourceUrl?.Invoke() ?? "";
            if (currentSource.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || currentSource.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                UrlInputBox.Text = currentSource;
            }
            else if (string.IsNullOrWhiteSpace(UrlInputBox.Text))
            {
                UrlInputBox.Text = "";
            }
        }
        finally
        {
            _syncingUrlPopover = false;
        }
    }

    /// <summary>Submits the URL or path in the popover box, closing the popover and invoking <see cref="UrlSubmitted"/>.</summary>
    public bool SubmitUrl()
    {
        var text = (UrlInputBox.Text ?? "").Trim().Trim('"');
        if (text.Length == 0)
            return false;

        SetSourceUrl?.Invoke(text);
        CloseUrlPopover();
        UrlSubmitted?.Invoke(text);
        return true;
    }

    private void UrlDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (UrlDownloadPopup.IsOpen)
            CloseUrlPopover();
        else
            OpenUrlPopover();
    }

    private void UrlDownloadPopup_Opened(object? sender, EventArgs e)
    {
        UrlBoxFocused?.Invoke();
        UrlInputBox.Focus();
        UrlInputBox.SelectAll();
    }

    private void UrlDownloadPanel_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        CloseUrlPopover();
        e.Handled = true;
    }

    private void UrlInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        SubmitUrl();
    }

    private void UrlInputBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UrlBoxFocused?.Invoke();

    private void UrlSubmitButton_Click(object sender, RoutedEventArgs e) => SubmitUrl();

    private void UrlResolutionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUrlPopover || UrlResolutionBox.SelectedItem is not string chosen)
            return;
        SetDownloadResolution?.Invoke(chosen);
    }

    private void UrlSubtitlesBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUrlPopover)
            return;
        SetDownloadSubtitles?.Invoke(UrlSubtitlesBox.IsChecked == true);
    }
}
