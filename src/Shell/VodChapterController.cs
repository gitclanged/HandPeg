using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using HandPegApp.ViewModels;

namespace HandPegApp.Shell;

/// <summary>Host services the VOD chapterizer needs from the main window.</summary>
/// <param name="ViewModel">Its view model (the Sequence, edits, status, export queue).</param>
/// <param name="Surface">The timeline control (chapter band, playhead).</param>
/// <param name="OpenInNewTab">Opens a project state in a new tab (MainWindow.OpenStateInNewTabAsync).</param>
internal sealed record VodChapterHost(MainViewModel ViewModel, UnifiedTimelineControl Surface, Func<ProjectState, string, Task<bool>> OpenInNewTab);

/// <summary>
/// Pass 6.0.4: the AI VOD Match &amp; Game Chapterizer's UI glue. Puts a "VOD Chapters" submenu on the timeline's menus (Scan, Extract
/// Match to Tab, Strip Dead Air, Queue All Matches, Teach Match / Lobby Frame, Clear), runs the scan (VodChapterScanner, off the UI thread,
/// cancellable) and writes its chapters as one Undo step, mirrors the Sequence's chapters onto the timeline's band and commits the band's
/// edge drags. One per main window (<see cref="For"/>): no field on MainWindow. UI thread only.
/// </summary>
internal sealed class VodChapterController
{
    private static readonly ConditionalWeakTable<object, VodChapterController> Controllers = [];

    private readonly VodChapterHost _host;
    private CancellationTokenSource? _scan;

    private VodChapterController(VodChapterHost host)
    {
        _host = host;
        host.Surface.ChaptersEdited = chapters => Commit("Edit Chapter", chapters);
        host.Surface.ChapterMenu = (chapter, seconds) =>
        {
            var menu = new ContextMenu();
            Fill(menu, seconds, chapter);
            return menu;
        };
    }

    /// <summary>The controller of <paramref name="window"/>, made with <paramref name="host"/> on first use (cheap: no work before a scan).</summary>
    public static VodChapterController For(object window, Func<VodChapterHost> host) => Controllers.GetValue(window, _ => new VodChapterController(host()));

    private MainViewModel ViewModel => _host.ViewModel;

    private TimelineDocument Document => ViewModel.Document;

    /// <summary>True while a scan runs.</summary>
    public bool Scanning => _scan is not null;

    /// <summary>Shows the Sequence's chapters on the band (after every row rebuild: load, undo, tab switch).</summary>
    public void Sync() => _host.Surface.Chapters = Document.Chapters;

    /// <summary>Appends the "VOD Chapters" submenu to a timeline menu asked at <paramref name="seconds"/> (NaN: the playhead).</summary>
    public void AddMenu(ContextMenu menu, double seconds)
    {
        var chapters = new MenuItem { Header = "VOD Chapters" };
        Fill(chapters, seconds, null);
        if (menu.Items.Count > 0)
            menu.Items.Add(new Separator());
        menu.Items.Add(chapters);
    }

    // ----- Menu -----

    private void Fill(ItemsControl menu, double seconds, TimelineChapter? clicked)
    {
        var at = double.IsFinite(seconds) ? seconds : ViewModel.PositionMs / 1000;
        var match = clicked is { Kind: TimelineChapterKind.Match } ? clicked : VodChapterActions.At(Document, at, TimelineChapterKind.Match);
        var any = Document.Chapters is { Count: > 0 };
        void Add(string header, string tip, bool enabled, Action run) =>
            menu.Items.Add(Item(header, tip, enabled, run));

        if (Scanning)
            Add("Cancel Chapter Scan", "Stop the running VOD scan", true, () => _scan?.Cancel());
        else
            Add("Scan VOD Chapters", "Find games, matches and dead air", PickClip(at) is not null, () => _ = ScanAsync(at));
        menu.Items.Add(new Separator());
        Add("Extract Match to Tab", "Open this match in a new tab", match is not null, () => _ = ExtractAsync(match!));
        Add("Strip Dead Air", "Ripple out lobby, queue and loading time", any && Document.Chapters!.Any(c => c.Kind == TimelineChapterKind.Lobby), StripDeadAir);
        Add("Queue All Matches", "Queue one export per match", VodChapterActions.Matches(Document).Count > 0, () => _ = QueueAllAsync());
        menu.Items.Add(new Separator());
        Add("Teach Match Frame", "Remember this frame as a match", PickClip(at) is not null, () => _ = TeachAsync(at, TimelineChapterKind.Match));
        Add("Teach Lobby Frame", "Remember this frame as dead air", PickClip(at) is not null, () => _ = TeachAsync(at, TimelineChapterKind.Lobby));
        if (clicked is { Kind: not TimelineChapterKind.Game } chapter)
            Add(chapter.Kind == TimelineChapterKind.Match ? "Mark as Dead Air" : "Mark as Match", "Change this chapter's kind", true, () => Flip(chapter));
        Add("Clear Chapters", "Remove all chapters (clips stay)", any, () => Commit("Clear Chapters", null));
    }

    private static MenuItem Item(string header, string tip, bool enabled, Action run)
    {
        var item = new MenuItem { Header = header, ToolTip = tip, IsEnabled = enabled };
        item.Click += (_, _) => run();
        return item;
    }

    // ----- Scan -----

    /// <summary>
    /// The VOD to scan: the picture clip (a video file on a Video track) at <paramref name="seconds"/>, else the Sequence's longest one; null
    /// when it has none.
    /// </summary>
    internal static TimelineClip? PickClip(TimelineDocument document, double seconds)
    {
        var clips = document.Tracks.Where(t => t.Kind == TimelineTrackKind.Video).SelectMany(t => t.Clips)
            .Where(c => c.ContentKind is LayerKind.VideoFile or LayerKind.MainVideo && !string.IsNullOrWhiteSpace(c.SourcePath) && c.Duration > 0).ToList();
        return clips.FirstOrDefault(c => seconds >= c.Start && seconds < c.End) ?? clips.OrderByDescending(c => c.Duration).FirstOrDefault();
    }

    private TimelineClip? PickClip(double seconds) => PickClip(Document, seconds);

    /// <summary>The scan of <paramref name="clip"/>: its file over its in/out range, mapped by its start and speed.</summary>
    internal static VodScanSource SourceOf(TimelineClip clip) =>
        new(clip.SourcePath!, clip.MediaOffset, clip.MediaEnd, clip.Start, clip.Speed, clip.HasSound ? Math.Max(clip.AudioStreamIndex, 0) : -1);

    private async Task ScanAsync(double seconds)
    {
        if (Scanning || PickClip(seconds) is not { } clip)
            return;
        var source = SourceOf(clip);
        var document = Document;
        using var cancel = new CancellationTokenSource();
        _scan = cancel;
        var clipName = Path.GetFileName(clip.SourcePath!);
        using var tracked = WorkScheduler.Track(new WorkSpec("Scanning VOD chapters", WorkLane.Interactive) { Key = "vod-chapter-scan" }, cancel);
        tracked.Report(0, clipName);
        var shown = -1;
        var progress = new Progress<double>(p =>
        {
            var clamped = Math.Clamp(p, 0, 1);
            var percent = (int)(clamped * 100);
            if (_scan == cancel)
            {
                tracked.Report(clamped, $"{clipName} ({percent}%)");
                if (percent != shown)
                    ViewModel.StatusText = $"Scanning VOD chapters: {shown = percent}%";
            }
        });
        ViewModel.StatusText = "Scanning VOD chapters...";
        try
        {
            var references = VodReferenceStore.Load();
            var result = await Task.Run(() => new VodChapterScanner().ScanAsync(source, references, progress, cancel.Token), cancel.Token);
            if (!ReferenceEquals(document, Document))
            {
                tracked.Complete(WorkState.Cancelled, "Project changed");
                ViewModel.StatusText = "The project changed during the scan: its chapters were not added.";
                return;
            }

            // The scanned range's chapters replace those there before; chapters elsewhere stay.
            var (from, to) = (clip.Start, clip.End);
            var kept = (Document.Chapters ?? []).Where(c => c.End <= from || c.Start >= to);
            Commit("Scan VOD Chapters", [.. kept, .. result.Chapters]);
            var games = result.Chapters.Count(c => c.Kind == TimelineChapterKind.Game);
            var matches = result.Chapters.Count(c => c.Kind == TimelineChapterKind.Match);
            tracked.Complete(WorkState.Done, $"{matches} match{(matches == 1 ? "" : "es")} in {games} game{(games == 1 ? "" : "s")}");
            ViewModel.StatusText = $"VOD chapters: {matches} match{(matches == 1 ? "" : "es")} in {games} game{(games == 1 ? "" : "s")} "
                + (result.Kind == VodEmbeddingKind.MobileClip ? "(MobileCLIP)." : "(frame descriptor).");
        }
        catch (OperationCanceledException)
        {
            tracked.Complete(WorkState.Cancelled, "Cancelled");
            ViewModel.StatusText = "VOD chapter scan cancelled.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            tracked.Complete(WorkState.Failed, ex.Message);
            AppLog.Write("VOD chapters: the scan failed", ex);
            ViewModel.StatusText = "The VOD chapter scan failed (the reason is in the log).";
        }
        finally
        {
            _scan = null;
        }
    }

    // ----- 1-click actions -----

    private void Commit(string label, IReadOnlyList<TimelineChapter>? chapters)
    {
        ViewModel.Edit(label, edit => edit.SetChapters(chapters));
        Sync();
    }

    private void Flip(TimelineChapter chapter)
    {
        var flipped = chapter.Kind == TimelineChapterKind.Match
            ? chapter with { Kind = TimelineChapterKind.Lobby, Name = "Lobby / Queue", State = "Lobby / Queue", Confidence = 1 }
            : chapter with { Kind = TimelineChapterKind.Match, Name = "Match", State = null, Confidence = 1 };
        Commit("Edit Chapter", [.. (Document.Chapters ?? []).Select(c => c == chapter ? flipped : c)]);
    }

    private async Task ExtractAsync(TimelineChapter match)
    {
        var state = ViewModel.CaptureState(match.Name);
        state.Timeline = VodChapterActions.Extract(state.Timeline, match.Start, match.End);
        state.DestinationPath = VodChapterActions.MatchDestination(state.DestinationPath, match.Name, 1);
        if (!await _host.OpenInNewTab(state, match.Name))
            ViewModel.StatusText = $"\"{match.Name}\" could not be opened in a new tab.";
    }

    private void StripDeadAir()
    {
        var removed = 0.0;
        if (ViewModel.Edit("Strip Dead Air", edit => removed = VodChapterActions.StripDeadAir(edit, Document)))
            ViewModel.StatusText = $"Stripped {TimeSpan.FromSeconds(removed):h\\:mm\\:ss} of lobby and queue time.";
        Sync();
    }

    private async Task QueueAllAsync()
    {
        var matches = VodChapterActions.Matches(Document);
        var baseState = ViewModel.CaptureState();
        var destinations = VodChapterActions.MatchDestinations(baseState.DestinationPath, matches);
        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            var state = baseState.ShallowCopy();
            state.Timeline = VodChapterActions.Extract(baseState.Timeline, match.Start, match.End);
            state.DestinationPath = destinations[i];
            await ViewModel.QueueStateInBackgroundAsync(state, $"{Path.GetFileNameWithoutExtension(state.DestinationPath)}");
        }

        ViewModel.StatusText = $"Queued {matches.Count} match export{(matches.Count == 1 ? "" : "s")}.";
    }

    private async Task TeachAsync(double seconds, TimelineChapterKind kind)
    {
        if (PickClip(seconds) is not { } clip)
            return;
        var media = clip.MediaOffset + (seconds - clip.Start) * clip.Speed;
        var game = VodChapterActions.At(Document, seconds, TimelineChapterKind.Game);
        var track = Document.Tracks.FirstOrDefault(t => t.Clips.Contains(clip));
        try
        {
            var embedded = await Task.Run(() => new VodChapterScanner().EmbedOneAsync(clip.SourcePath!, media, CancellationToken.None));
            if (embedded is not { } found)
            {
                ViewModel.StatusText = "That frame could not be read.";
                return;
            }

            var name = track?.PresetNodeName ?? game?.Name ?? Path.GetFileNameWithoutExtension(clip.SourcePath!);
            var saved = VodReferenceStore.Add(new VodGameReference(name, track?.PresetNodeName ?? game?.Preset, kind, found.Kind, found.Embedding));
            ViewModel.StatusText = saved ? $"Taught {name}: a {(kind == TimelineChapterKind.Match ? "match" : "lobby")} frame." : "The taught frame could not be saved.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write("VOD chapters: a frame could not be taught", ex);
            ViewModel.StatusText = "That frame could not be taught (the reason is in the log).";
        }
    }
}
