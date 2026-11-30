using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using HandPegApp.Models;
using HandPegApp.Services;

namespace HandPegApp.Views;

// ----- Automatic folder watching, diff-in-place updates, write-lock deferral, and folder indexing (Pass 6.0.2) -----
// Local folders use a non-recursive FileSystemWatcher debounced by 300 ms, reconciling _items in place so scroll offset,
// selection and decoded posters survive file additions/deletions/renames. Freshly created or actively written files (e.g. OBS
// recordings or exports) have ffprobe/poster/strip work deferred until unlocked and size + write-time stabilize.
// Network / UNC shares (PowerStatus.IsNetworkFolder) never open a FileSystemWatcher (avoiding SMB directory locks); instead
// they refresh automatically on window focus / pane visible plus a gentle metadata poll while visible.
public partial class MediaBrowserPane
{
    /// <summary>Debounce window coalescing rapid FileSystemWatcher bursts before diffing the folder (ms).</summary>
    internal const int WatchDebounceMs = 300;

    /// <summary>Poll interval checking whether write-locked or growing files have stabilized (ms).</summary>
    internal const int StabilizeIntervalMs = 600;

    /// <summary>Gentle metadata poll interval for visible UNC / network shares (seconds).</summary>
    internal const int NetworkPollSeconds = 12;

    internal sealed record FolderDiffResult(int Added, int Removed, int Updated, int Unchanged, int Deferred);

    private sealed record DeferredFileState(long Length, long LastWriteUtcTicks, int StableChecks);

    private FileSystemWatcher? _watcher;
    private string? _watchedFolder;
    private bool _watchingNetwork;
    private Window? _watchedWindow;
    private int _watchPending;
    private Task<FolderDiffResult?>? _diffTask;
    private bool _diffAgain, _stabilizing;
    private string? _lastFolderSignature;
    private readonly DispatcherTimer _watchDebounce = new() { Interval = TimeSpan.FromMilliseconds(WatchDebounceMs) };
    private readonly DispatcherTimer _stabilizeTimer = new() { Interval = TimeSpan.FromMilliseconds(StabilizeIntervalMs) };
    private readonly DispatcherTimer _networkPoll = new() { Interval = TimeSpan.FromSeconds(NetworkPollSeconds) };
    private readonly Dictionary<string, DeferredFileState> _deferredFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Testable seam overriding <see cref="PowerStatus.IsNetworkFolder"/> (null = production check).</summary>
    internal Func<string, bool>? IsNetworkFolderCheck { get; set; }

    /// <summary>True when a local non-recursive FileSystemWatcher is currently active.</summary>
    internal bool IsWatchingLocal => _watcher is not null;

    /// <summary>True when the active watcher has IncludeSubdirectories enabled (always false).</summary>
    internal bool WatcherIsRecursive => _watcher?.IncludeSubdirectories == true;

    /// <summary>True when watching a network / UNC share via focus + visible metadata poll (no FileSystemWatcher).</summary>
    internal bool IsWatchingNetwork => _watchingNetwork;

    /// <summary>Count of files currently deferred because they are write-locked or still growing.</summary>
    internal int DeferredFileCount => _deferredFiles.Count;

    /// <summary>Read-only view of the currently listed items (for tests without reflection).</summary>
    internal IReadOnlyList<MediaBrowserItem> ListedItems => _items;

    /// <summary>Wires watch/stabilize/network-poll timers once from the constructor.</summary>
    private void InitializeWatching()
    {
        _watchDebounce.Tick += (_, _) =>
        {
            _watchDebounce.Stop();
            _ = DiffFolderAsync();
        };
        _stabilizeTimer.Tick += (_, _) => _ = CheckStabilizingFilesAsync();
        _networkPoll.Tick += (_, _) =>
        {
            if (IsVisible && FolderMode && _watchingNetwork)
                _ = DiffFolderAsync(onlyIfChanged: true);
        };
        Unloaded += (_, _) => StopWatching();
    }

    /// <summary>Handles F5 refresh anywhere inside the Media Browser pane (manual toolbar button retired in Pass 6.0.2).</summary>
    private void Pane_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F5 || Keyboard.Modifiers != ModifierKeys.None)
            return;

        e.Handled = true;
        _ = RefreshNowAsync();
    }

    /// <summary>Refreshes the active view: diff-in-place for an open folder (preserving scroll/selection/posters), else relist.</summary>
    public Task RefreshNowAsync() =>
        FolderMode && _folder is not null && _items.Count > 0 ? DiffFolderAsync() : ListAgain();

    /// <summary>Starts either a local non-recursive watcher or network focus+poll watching for <paramref name="folder"/>.</summary>
    internal async Task StartWatchingAsync(string? folder, CancellationToken token)
    {
        StopWatching();
        if (folder is null || !FolderMode || !IsVisible)
            return;

        bool isNetwork;
        try
        {
            var check = IsNetworkFolderCheck ?? PowerStatus.IsNetworkFolder;
            isNetwork = await Task.Run(() => check(folder), token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (token.IsCancellationRequested || !FolderMode || !IsVisible || !string.Equals(_folder, folder, StringComparison.OrdinalIgnoreCase))
            return;

        _watchedFolder = folder;
        if (isNetwork)
        {
            _watchingNetwork = true;
            HookWatchedWindow();
            _networkPoll.Start();
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 16384,
            };
            watcher.Created += OnWatcherEvent;
            watcher.Deleted += OnWatcherEvent;
            watcher.Changed += OnWatcherEvent;
            watcher.Renamed += OnWatcherRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Write($"Media browser: could not watch {folder}; falling back to visible poll", ex);
            _watchingNetwork = true;
            HookWatchedWindow();
            _networkPoll.Start();
        }
    }

    private void HookWatchedWindow()
    {
        UnhookWatchedWindow();
        if (Window.GetWindow(this) is { } window)
        {
            _watchedWindow = window;
            window.Activated += WatchedWindow_Activated;
        }
    }

    private void UnhookWatchedWindow()
    {
        if (_watchedWindow is not { } window)
            return;
        window.Activated -= WatchedWindow_Activated;
        _watchedWindow = null;
    }

    private void WatchedWindow_Activated(object? sender, EventArgs e)
    {
        if (IsVisible && FolderMode && _watchingNetwork && _folder is not null)
            _ = DiffFolderAsync(onlyIfChanged: true);
    }

    /// <summary>Stops and disposes any active watcher, debounce/stabilize/network-poll timers, and window-focus hook.</summary>
    internal void StopWatching()
    {
        _watchDebounce.Stop();
        _networkPoll.Stop();
        _stabilizeTimer.Stop();
        UnhookWatchedWindow();
        _watchingNetwork = false;
        _watchedFolder = null;
        _lastFolderSignature = null;
        _deferredFiles.Clear();
        Volatile.Write(ref _watchPending, 0);

        if (_watcher is not { } watcher)
            return;
        _watcher = null;
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnWatcherEvent;
            watcher.Deleted -= OnWatcherEvent;
            watcher.Changed -= OnWatcherEvent;
            watcher.Renamed -= OnWatcherRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException)
        {
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e) => SignalWatchBurst();
    private void OnWatcherRenamed(object sender, RenamedEventArgs e) => SignalWatchBurst();
    private void OnWatcherError(object sender, ErrorEventArgs e) => SignalWatchBurst();

    private void SignalWatchBurst()
    {
        if (_watcher is null)
            return;
        if (Interlocked.Exchange(ref _watchPending, 1) == 0)
            _ = Dispatcher.BeginInvoke(ArmWatchDebounce, DispatcherPriority.Background);
    }

    private void ArmWatchDebounce()
    {
        Volatile.Write(ref _watchPending, 0);
        if (_watcher is null || !FolderMode || !IsVisible)
            return;
        _watchDebounce.Stop();
        _watchDebounce.Start();
    }

    /// <summary>
    /// True when another process currently holds a write handle to <paramref name="path"/> (e.g. OBS recording or FFmpeg export).
    /// Opening with <see cref="FileShare.Read"/> fails whenever any open handle has write access, while succeeding for idle or read-only files.
    /// </summary>
    internal static bool IsFileWriteLocked(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Scans the open folder off the UI thread, checks write locks on new/changed files, and reconciles <c>_items</c> in place
    /// preserving scroll position, selection, and already-decoded posters.
    /// </summary>
    internal Task<FolderDiffResult?> DiffFolderAsync(bool onlyIfChanged = false)
    {
        if (!FolderMode || _folder is not { } folder)
            return Task.FromResult<FolderDiffResult?>(null);

        _watchDebounce.Stop();
        if (_diffTask is { IsCompleted: false } running)
        {
            _diffAgain = true;
            return AwaitCoalescedDiffAsync(running, onlyIfChanged);
        }

        var task = RunDiffFolderAsync(folder, onlyIfChanged);
        _diffTask = task;
        return task;
    }

    private async Task<FolderDiffResult?> AwaitCoalescedDiffAsync(Task<FolderDiffResult?> running, bool onlyIfChanged)
    {
        var first = await running;
        if (!FolderMode || _folder is null)
            return first;
        if (_diffTask is { IsCompleted: false } next && !ReferenceEquals(next, running))
            return await next;
        if (_diffAgain)
        {
            _diffAgain = false;
            return await DiffFolderAsync(onlyIfChanged);
        }
        return first;
    }

    private async Task<FolderDiffResult?> RunDiffFolderAsync(string folder, bool onlyIfChanged)
    {
        var token = _listing.Token;
        try
        {
            // Snapshot known metadata on the UI thread before scanning on the pool so we only check write locks on new/changed files.
            var known = new Dictionary<string, (long Bytes, DateTime Modified, bool Deferred)>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _items)
                known[item.Path] = (item.Bytes, item.Modified, item.IsDeferred);

            var scan = await Task.Run<(bool Exists, List<MediaBrowserItem>? Entries, string Signature, HashSet<string>? Locked)>(() =>
            {
                if (!Directory.Exists(folder))
                    return (false, null, "", null);

                var entries = List(folder);
                var signature = FolderSignature(entries);
                if (onlyIfChanged && string.Equals(signature, _lastFolderSignature, StringComparison.Ordinal))
                    return (true, entries, signature, null);

                var locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in entries)
                {
                    if (!entry.IsFile)
                        continue;
                    var isNewOrChanged = !known.TryGetValue(entry.Path, out var prev)
                                         || prev.Bytes != entry.Bytes
                                         || prev.Modified != entry.Modified
                                         || prev.Deferred;
                    if (isNewOrChanged && (entry.Bytes == 0 || IsFileWriteLocked(entry.Path)))
                        locked.Add(entry.Path);
                }

                return (true, entries, signature, locked);
            }, token);

            if (token.IsCancellationRequested || !FolderMode || !string.Equals(_folder, folder, StringComparison.OrdinalIgnoreCase))
                return null;

            if (!scan.Exists)
            {
                StopWatching();
                StatusText.Text = $"The folder is no longer available: {folder}";
                return null;
            }

            if (onlyIfChanged && scan.Locked is null && string.Equals(scan.Signature, _lastFolderSignature, StringComparison.Ordinal))
                return new FolderDiffResult(0, 0, 0, _items.Count, _deferredFiles.Count);

            _lastFolderSignature = scan.Signature;
            return ApplyFolderDiff(scan.Entries!, scan.Locked);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            AppLog.Write($"Media browser: folder diff failed for {folder}", ex);
            return null;
        }
        finally
        {
            _diffTask = null;
            if (_diffAgain && !token.IsCancellationRequested && FolderMode && _folder is not null)
            {
                _diffAgain = false;
                _ = DiffFolderAsync(onlyIfChanged: false);
            }
        }
    }

    private static string FolderSignature(List<MediaBrowserItem> entries)
    {
        var hash = new HashCode();
        hash.Add(entries.Count);
        foreach (var entry in entries)
        {
            hash.Add(entry.Path, StringComparer.OrdinalIgnoreCase);
            hash.Add(entry.Bytes);
            hash.Add(entry.Modified.Ticks);
        }
        return $"{entries.Count}:{hash.ToHashCode()}";
    }

    /// <summary>
    /// Reconciles <c>_items</c> in place against <paramref name="fresh"/>, reusing existing <see cref="MediaBrowserItem"/> instances
    /// for unchanged entries so scroll offset, selection, and decoded posters are preserved intact.
    /// </summary>
    internal FolderDiffResult ApplyFolderDiff(IReadOnlyList<MediaBrowserItem> fresh, IReadOnlySet<string>? writeLockedPaths = null)
    {
        var existingByPath = new Dictionary<string, MediaBrowserItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _items)
            existingByPath.TryAdd(item.Path, item);

        var reconciled = new List<MediaBrowserItem>(fresh.Count);
        var keptSet = new HashSet<MediaBrowserItem>(ReferenceEqualityComparer.Instance);
        int added = 0, updated = 0, unchanged = 0, deferredCount = 0;

        foreach (var entry in fresh)
        {
            var isLocked = entry.IsFile && writeLockedPaths?.Contains(entry.Path) == true;
            if (existingByPath.TryGetValue(entry.Path, out var existing))
            {
                var changed = existing.Bytes != entry.Bytes || existing.Modified != entry.Modified;
                if (changed)
                {
                    existing.Bytes = entry.Bytes;
                    existing.Modified = entry.Modified;
                    existing.RefreshSizeText();
                    if (isLocked)
                    {
                        DeferItem(existing, entry.Bytes, entry.Modified);
                        deferredCount++;
                    }
                    else
                    {
                        existing.IsDeferred = false;
                        _deferredFiles.Remove(existing.Path);
                        InvalidateItemPictures(existing);
                        existing.Info = entry.IsFile ? MediaBrowserItem.FormatSize(entry.Bytes) : "";
                    }
                    updated++;
                }
                else if (isLocked)
                {
                    DeferItem(existing, entry.Bytes, entry.Modified);
                    deferredCount++;
                    unchanged++;
                }
                else
                {
                    unchanged++;
                }

                reconciled.Add(existing);
                keptSet.Add(existing);
            }
            else
            {
                if (isLocked)
                {
                    DeferItem(entry, entry.Bytes, entry.Modified);
                    deferredCount++;
                }

                reconciled.Add(entry);
                keptSet.Add(entry);
                added++;
            }
        }

        var desired = Sorted(reconciled);
        var scroller = Scroller;
        var savedOffset = scroller?.VerticalOffset ?? 0;

        // 1. Remove gone entries (purging queues, strips and deferred state without touching remaining entries).
        var removed = 0;
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var item = _items[i];
            if (keptSet.Contains(item))
                continue;

            _items.RemoveAt(i);
            PurgeItem(item);
            removed++;
        }

        // 2. Insert new items and move reordered items in place to match sorted order.
        for (var i = 0; i < desired.Count; i++)
        {
            var target = desired[i];
            if (i < _items.Count && ReferenceEquals(_items[i], target))
                continue;

            var existingIndex = IndexOfReference(_items, target, i);
            if (existingIndex >= 0)
                _items.Move(existingIndex, i);
            else
                _items.Insert(i, target);
        }

        if (scroller is not null && savedOffset > 0 && Math.Abs(scroller.VerticalOffset - savedOffset) > 0.5)
            scroller.ScrollToVerticalOffset(Math.Min(savedOffset, scroller.ScrollableHeight));

        UpdateFolderStatusText(fresh.Count);
        if (_deferredFiles.Count > 0)
            _stabilizeTimer.Start();
        else
            _stabilizeTimer.Stop();

        if (added > 0 || updated > 0 || removed > 0)
            ScheduleVisibleCheck();

        return new FolderDiffResult(added, removed, updated, unchanged, _deferredFiles.Count);
    }

    private void DeferItem(MediaBrowserItem item, long bytes, DateTime modified)
    {
        item.IsDeferred = true;
        item.Info = bytes > 0 ? $"{MediaBrowserItem.FormatSize(bytes)} (writing)" : "writing...";
        _queue.Remove(item);
        _detailsWanted.Remove(item);
        _stripsWanted.Remove(item);
        var ticks = modified.ToUniversalTime().Ticks;
        _deferredFiles[item.Path] = new DeferredFileState(bytes, ticks, StableChecks: 0);
    }

    private void InvalidateItemPictures(MediaBrowserItem item)
    {
        (item.Poster, item.HoverFrame, item.StripPath, item.PreviewRequested, item.DetailsRequested, item.DetailsKnown) =
            (null, null, null, false, false, false);
        RemoveStripFor(item);
    }

    private void PurgeItem(MediaBrowserItem item)
    {
        _queue.Remove(item);
        _detailsWanted.Remove(item);
        _stripsWanted.Remove(item);
        _inSight.Remove(item);
        _deferredFiles.Remove(item.Path);
        RemoveStripFor(item);
    }

    private void RemoveStripFor(MediaBrowserItem item)
    {
        for (var node = _strips.First; node is not null;)
        {
            var next = node.Next;
            if (ReferenceEquals(node.Value.Item, item))
                _strips.Remove(node);
            node = next;
        }
    }

    private static int IndexOfReference(IList<MediaBrowserItem> items, MediaBrowserItem target, int startIndex)
    {
        for (var i = startIndex; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], target))
                return i;
        }
        return -1;
    }

    private void UpdateFolderStatusText(int entryCount)
    {
        var files = _items.Count(e => e.IsFile);
        var folders = _items.Count - files;
        StatusText.Text = _folder is null
            ? $"{folders} drive{(folders == 1 ? "" : "s")}."
            : $"{files} file{(files == 1 ? "" : "s")}, {folders} folder{(folders == 1 ? "" : "s")}{(entryCount >= MostEntries ? $" (the first {MostEntries})" : "")}. Drag files onto the timeline.";
    }

    /// <summary>
    /// Checks every deferred (write-locked / growing) file off the UI thread and releases it for ffprobe/poster/strip work once
    /// unlocked and its size and write-time remain unchanged across two consecutive checks.
    /// </summary>
    internal async Task<int> CheckStabilizingFilesAsync()
    {
        if (_stabilizing || _deferredFiles.Count == 0)
        {
            if (_deferredFiles.Count == 0)
                _stabilizeTimer.Stop();
            return 0;
        }

        _stabilizing = true;
        var token = _listing.Token;
        try
        {
            var snapshot = _deferredFiles.ToList();
            var probed = await Task.Run(() =>
            {
                var results = new List<(string Path, bool Exists, bool Locked, long Length, long Ticks, DeferredFileState Previous)>(snapshot.Count);
                foreach (var (path, prev) in snapshot)
                {
                    try
                    {
                        var info = new FileInfo(path);
                        if (!info.Exists)
                        {
                            results.Add((path, false, false, 0, 0, prev));
                            continue;
                        }

                        var locked = IsFileWriteLocked(path);
                        results.Add((path, true, locked, info.Length, info.LastWriteTimeUtc.Ticks, prev));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        results.Add((path, true, true, prev.Length, prev.LastWriteUtcTicks, prev));
                    }
                }
                return results;
            }, token);

            if (token.IsCancellationRequested)
                return 0;

            var byPath = new Dictionary<string, MediaBrowserItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _items)
                byPath.TryAdd(item.Path, item);

            var stabilized = 0;
            foreach (var (path, exists, locked, length, ticks, prev) in probed)
            {
                if (!exists)
                {
                    _deferredFiles.Remove(path);
                    continue;
                }

                byPath.TryGetValue(path, out var item);
                if (locked || length == 0 || length != prev.Length || ticks != prev.LastWriteUtcTicks)
                {
                    _deferredFiles[path] = new DeferredFileState(length, ticks, StableChecks: 0);
                    if (item is not null)
                    {
                        item.Bytes = length;
                        item.Modified = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
                        item.RefreshSizeText();
                        item.Info = length > 0 ? $"{MediaBrowserItem.FormatSize(length)} (writing)" : "writing...";
                    }
                    continue;
                }

                if (prev.StableChecks < 1)
                {
                    _deferredFiles[path] = prev with { StableChecks = prev.StableChecks + 1 };
                    continue;
                }

                // Unlocked and unchanged across two checks: release for ffprobe, poster and strip generation.
                _deferredFiles.Remove(path);
                stabilized++;
                if (item is not null)
                {
                    item.IsDeferred = false;
                    item.Bytes = length;
                    item.Modified = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
                    item.RefreshSizeText();
                    item.Info = MediaBrowserItem.FormatSize(length);
                    InvalidateItemPictures(item);
                }
            }

            if (_deferredFiles.Count == 0)
                _stabilizeTimer.Stop();

            if (stabilized > 0)
                ScheduleVisibleCheck();

            return stabilized;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            _stabilizing = false;
        }
    }

    // ----- Folder indexing (moved from MediaBrowserPane.xaml.cs to stay well under the 1,800-line modularity limit) -----
    // After the folder stays open for a dwell (Settings, default 40 s), every video's scrub strip is built one at a time as Idle work
    // (WorkScheduler), after visible-tile work. Posters remain visible-only. Skipped on battery or network drives unless Settings allow.

    private readonly DispatcherTimer _indexDwell = new();
    private CancellationTokenSource? _indexing;
    private bool _indexHooked;

    private void StartIndexDwell()
    {
        var delay = AppSettings.Current.BrowserIndexDelaySeconds;
        // Not in picker mode: a short-lived dialog prepares only visible tiles.
        if (_folder is null || !FolderMode || !IsVisible || delay <= 0 || _indexing is not null || PickerMode)
            return;

        if (!_indexHooked)
        {
            _indexDwell.Tick += (_, _) =>
            {
                _indexDwell.Stop();
                _ = IndexFolderAsync();
            };
            _indexHooked = true;
        }

        _indexDwell.Interval = TimeSpan.FromSeconds(delay);
        _indexDwell.Stop();
        _indexDwell.Start();
    }

    private void StopIndexing()
    {
        _indexDwell.Stop();
        _indexing?.Cancel();
        _indexing = null;
    }

    private async Task IndexFolderAsync()
    {
        var settings = AppSettings.Current;
        if (_folder is not { } folder || (!settings.BrowserIndexOnBattery && PowerStatus.OnBattery))
            return;
        if (!settings.BrowserIndexNetwork && await Task.Run(() => PowerStatus.IsNetworkFolder(folder)))
            return;

        var videos = _items.Where(i => i.IsVideo && !i.IsDeferred && i.StripPath is null).Take(Math.Max(settings.BrowserIndexMaxFiles, 0)).ToList();
        if (videos.Count == 0 || _folder != folder)
            return;

        var indexing = _indexing = CancellationTokenSource.CreateLinkedTokenSource(_listing.Token);
        try
        {
            var shown = Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } name ? name : folder;
            await WorkScheduler.Run(new WorkSpec($"Indexing {shown}", WorkLane.Idle) { Key = $"index|{folder}" }, async work =>
            {
                for (var i = 0; i < videos.Count; i++)
                {
                    // Visible tiles first: wait while the pane has pending images or a drag-and-drop is in progress (tools paused meanwhile).
                    while (_queue.Count > 0 || _working || WorkScheduler.IsHeld)
                        await Task.Delay(250, work.Token);

                    if (videos[i].IsDeferred)
                        continue;

                    work.Report((double)i / videos.Count, $"{i + 1} of {videos.Count} videos");
                    if (videos[i].StripPath is null)
                        await PrepareStripAsync(videos[i], work.Token, WorkLane.Idle);
                    await PrebakeTimelineAsync(videos[i].Path, work.Token);
                }
            }, indexing.Token);

            if (settings.NotifyIndexingDone)
                Notifier.Show("Folder indexed", $"The videos in {folder} are ready to scrub in the media browser.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AppLog.Write($"Media browser: indexing {folder}", ex);
        }
        finally
        {
            if (ReferenceEquals(_indexing, indexing))
                _indexing = null;
            indexing.Dispose();
        }
    }

    /// <summary>Folder listing: subfolders, then media files, each sorted by name.</summary>
    private static List<MediaBrowserItem> List(string? folder)
    {
        if (folder is null)
        {
            return [.. DriveInfo.GetDrives().Where(d => d.IsReady).Select(d =>
                new MediaBrowserItem(d.RootDirectory.FullName, MediaBrowserKind.Drive, d.VolumeLabel.Length > 0 ? $"{d.VolumeLabel} ({d.Name.TrimEnd('\\')})" : d.Name.TrimEnd('\\')))];
        }

        static bool Shown(FileSystemInfo entry) => (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;
        var directory = new DirectoryInfo(folder);
        var list = new List<MediaBrowserItem>();
        foreach (var sub in directory.EnumerateDirectories().Where(Shown).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (list.Count >= MostEntries)
                return list;
            list.Add(new MediaBrowserItem(sub.FullName, MediaBrowserKind.Folder, sub.Name) { Modified = sub.LastWriteTime });
        }

        foreach (var file in directory.EnumerateFiles().Where(Shown).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (list.Count >= MostEntries)
                break;
            if (MediaFiles.KindOf(file.Name) is not { } kind)
                continue;

            list.Add(new MediaBrowserItem(file.FullName, kind, file.Name) { Info = MediaBrowserItem.FormatSize(file.Length), Bytes = file.Length, Modified = file.LastWriteTime });
        }

        return list;
    }
}
