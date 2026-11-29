using System.IO;
using HandPegApp.Models.Timeline;

namespace HandPegApp.Services;

/// <summary>
/// Pass 6.0.4: the chapter band's 1-click actions as pure document operations (VodChapterController runs them through
/// MainViewModel.Edit, so each is one Undo step): Extract Match to New Tab (<see cref="Extract"/>), Strip Lobby / Queue Dead Air
/// (<see cref="StripDeadAir"/>) and Batch Queue All Matches (<see cref="Matches"/> + <see cref="MatchDestination"/>), and the chapter
/// arithmetic that keeps the non-destructive chapters on the picture after a ripple.
/// </summary>
public static class VodChapterActions
{
    /// <summary>
    /// Lifts [<paramref name="from"/>, <paramref name="to"/>] (Sequence seconds) out of every unlocked track but the captions', then ripples
    /// everything after it back on all unlocked tracks. Returns how far later clips moved (0 when nothing was removed).
    /// </summary>
    public static double RemoveRange(ITimelineTransaction edit, TimelineDocument document, double from, double to)
    {
        from = Math.Max(from, 0);
        if (!(to - from > TimelineDocument.MinimumClipSeconds))
            return 0;
        var tracks = document.Tracks.Where(t => !t.IsLocked && t.Kind != TimelineTrackKind.Subtitle).ToList();
        foreach (var track in tracks)
        {
            foreach (var clip in track.Clips.Where(c => c.End > from + 1e-9 && c.Start < to - 1e-9).ToList())
            {
                // A parent's lift takes its children with it: skip any already gone.
                if (track.Clips.Contains(clip))
                    edit.DeleteStretchOf(clip, Math.Max(from, clip.Start), Math.Min(to, clip.End));
            }
        }

        var later = tracks.Any(t => t.Clips.Any(c => c.Start >= to - 1e-9));
        return later && tracks.Count > 0 ? edit.CloseGap(tracks[0], from, to, rippleAllUnlockedTracks: true) : 0;
    }

    /// <summary>
    /// A new Sequence holding only [<paramref name="from"/>, <paramref name="to"/>] of <paramref name="source"/>, moved to start at 0, with
    /// the chapters inside it (<see cref="Rebase"/>). The source is untouched; locked tracks are cut too and stay locked.
    /// </summary>
    public static TimelineDocument Extract(TimelineDocument source, double from, double to)
    {
        var document = source.Clone(deep: true);
        var locked = document.Tracks.Where(t => t.IsLocked).ToList();
        var end = Math.Max(document.TotalDuration, to);
        using (var edit = document.BeginTransaction("Extract Match"))
        {
            foreach (var track in locked)
                edit.SetTrack(track, locked: false);
            if (end - to > TimelineDocument.MinimumClipSeconds)
                RemoveRange(edit, document, to, end + 1);
            if (from > TimelineDocument.MinimumClipSeconds)
                RemoveRange(edit, document, 0, from);
            foreach (var track in locked)
                edit.SetTrack(track, locked: true);
            edit.SetChapters(Rebase(source.Chapters, from, to));
            edit.Commit();
        }

        return document;
    }

    /// <summary>
    /// Strips every Lobby chapter's range (latest first, so earlier times stay put) with <see cref="RemoveRange"/> and moves the chapters
    /// with the picture (<see cref="Cut"/>). Returns the seconds removed.
    /// </summary>
    public static double StripDeadAir(ITimelineTransaction edit, TimelineDocument document)
    {
        var chapters = document.Chapters is { } list ? new List<TimelineChapter>(list) : [];
        var removed = 0.0;
        foreach (var lobby in chapters.Where(c => c.Kind == TimelineChapterKind.Lobby).OrderByDescending(c => c.Start).ToList())
        {
            RemoveRange(edit, document, lobby.Start, lobby.End);
            removed += lobby.End - lobby.Start;
            chapters = Cut(chapters, lobby.Start, lobby.End);
        }

        edit.SetChapters(chapters);
        return removed;
    }

    /// <summary>
    /// Chapters after [<paramref name="from"/>, <paramref name="to"/>] was removed: those inside go, those across it shrink, and those after it
    /// move back by its length (when <paramref name="rippled"/>). Pure.
    /// </summary>
    public static List<TimelineChapter> Cut(IEnumerable<TimelineChapter>? chapters, double from, double to, bool rippled = true)
    {
        var length = to - from;
        var kept = new List<TimelineChapter>();
        foreach (var c in chapters ?? [])
        {
            double Map(double t) => t <= from ? t : t >= to ? (rippled ? t - length : t) : from;
            var (start, end) = (Map(c.Start), Map(c.End));
            if (end - start >= TimelineChapter.Shortest - 1e-9)
                kept.Add(c with { Start = start, End = end });
        }

        return kept;
    }

    /// <summary>
    /// The chapter band's edge drag: every Match / Lobby chapter edge at <paramref name="boundary"/> moves to <paramref name="to"/> (a shared
    /// edge moves on both sides), clamped so each keeps <see cref="TimelineChapter.Shortest"/>; moved chapters count as the user's
    /// (Confidence 1). Game chapters stay. Pure.
    /// </summary>
    public static List<TimelineChapter> MoveBoundary(IReadOnlyList<TimelineChapter> chapters, double boundary, double to)
    {
        const double Near = 1e-6;
        bool Edits(TimelineChapter c) => c.Kind != TimelineChapterKind.Game;
        var (low, high) = (double.NegativeInfinity, double.PositiveInfinity);
        foreach (var c in chapters.Where(Edits))
        {
            if (Math.Abs(c.End - boundary) < Near)
                low = Math.Max(low, c.Start + TimelineChapter.Shortest);
            if (Math.Abs(c.Start - boundary) < Near)
                high = Math.Min(high, c.End - TimelineChapter.Shortest);
        }

        if (low > high || double.IsNegativeInfinity(low) && double.IsPositiveInfinity(high))
            return [.. chapters];
        var target = Math.Min(Math.Max(to, low), high);
        target = Math.Max(target, 0);
        return [.. chapters.Select(c => !Edits(c) ? c
            : Math.Abs(c.End - boundary) < Near ? c with { End = target, Confidence = 1 }
            : Math.Abs(c.Start - boundary) < Near ? c with { Start = target, Confidence = 1 }
            : c)];
    }

    /// <summary>The chapters inside [<paramref name="from"/>, <paramref name="to"/>], clipped to it and moved to start at 0. Pure.</summary>
    public static List<TimelineChapter>? Rebase(IEnumerable<TimelineChapter>? chapters, double from, double to) =>
        TimelineChapter.Clean((chapters ?? [])
            .Where(c => c.End > from && c.Start < to)
            .Select(c => c with { Start = Math.Max(c.Start, from) - from, End = Math.Min(c.End, to) - from }));

    /// <summary>The Match chapters of <paramref name="document"/>, in time order.</summary>
    public static IReadOnlyList<TimelineChapter> Matches(TimelineDocument document) =>
        [.. (document.Chapters ?? []).Where(c => c.Kind == TimelineChapterKind.Match).OrderBy(c => c.Start)];

    /// <summary>The chapter of <paramref name="kind"/> at <paramref name="seconds"/>; null when none holds it.</summary>
    public static TimelineChapter? At(TimelineDocument document, double seconds, TimelineChapterKind kind) =>
        (document.Chapters ?? []).FirstOrDefault(c => c.Kind == kind && c.Holds(seconds));

    /// <summary>
    /// A batch job's file: "<paramref name="destination"/>'s name - <paramref name="chapter"/>" beside it, with its extension (file-name-safe);
    /// "Match <paramref name="number"/>.mp4" in Videos when there is no destination yet. Pure.
    /// </summary>
    public static string MatchDestination(string? destination, string chapter, int number)
    {
        var safe = string.Concat((string.IsNullOrWhiteSpace(chapter) ? "Match " + number : chapter).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
        if (string.IsNullOrWhiteSpace(destination))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), safe + ".mp4");
        var trimmed = destination.Trim().Trim('"');
        var folder = Path.GetDirectoryName(trimmed) ?? "";
        var extension = Path.GetExtension(trimmed) is { Length: > 0 } ext ? ext : ".mp4";
        return Path.Combine(folder, Path.GetFileNameWithoutExtension(trimmed) + " - " + safe + extension);
    }
}
