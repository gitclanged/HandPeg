using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using static HandPegApp.UiBrushes;

namespace HandPegApp;

// ----- Pass 6.0.4: the chapter band (non-destructive Game / Match / Lobby ranges) -----
//
// Drawn by an adorner along the top of the time area, so the lanes, their caches and the input code underneath are untouched: Game
// chapters as a thin coloured strip, Match and Lobby chapters as a labelled band below it. A Match / Lobby edge drags (both sides of a
// shared edge move, VodChapterActions.MoveBoundary) and commits once on release through ChaptersEdited; a right-click opens ChapterMenu.
// The band redraws with the control (OnRender), so pans, zooms and scrolls keep it on the picture.

public sealed partial class UnifiedTimelineControl
{
    /// <summary>The band's height (DIP): the Game strip, then the Match / Lobby row.</summary>
    public const double ChapterGameStrip = 3, ChapterBandHeight = 15;

    private IReadOnlyList<TimelineChapter>? _chapters;
    private ChapterBand? _chapterBand;

    /// <summary>The Sequence chapters drawn on the band (null or empty hides it). Set by the VOD chapter controller.</summary>
    public IReadOnlyList<TimelineChapter>? Chapters
    {
        get => _chapters;
        set
        {
            if (ReferenceEquals(value, _chapters))
                return;
            _chapters = value is { Count: > 0 } ? value : null;
            ShowChapterBand();
        }
    }

    /// <summary>A Match / Lobby edge was dragged: the chapters as they should be (one Undo step for the host).</summary>
    public Action<IReadOnlyList<TimelineChapter>>? ChaptersEdited { get; set; }

    /// <summary>The menu for a right-click on a chapter (the chapter and the Sequence seconds under the pointer); null shows none.</summary>
    public Func<TimelineChapter, double, ContextMenu?>? ChapterMenu { get; set; }

    // The Sequence seconds of control x, and back (the playhead's mapping, PlaceLine).
    private double ChapterSecondsAt(double x) => PixelsPerSecond > 0 ? (x - _headerWidth + ViewOffsetX) / PixelsPerSecond : double.NaN;

    private double ChapterX(double seconds) => _headerWidth + seconds * PixelsPerSecond - ViewOffsetX;

    private void ShowChapterBand()
    {
        if (_chapters is null)
        {
            if (_chapterBand is not null)
                _chapterBand.Visibility = Visibility.Collapsed;
            RedrawRenderCacheBar();
            return;
        }

        if (_chapterBand is null)
        {
            // The adorner layer exists once the control is in a window: until then, try again when it loads.
            if (AdornerLayer.GetAdornerLayer(this) is not { } layer)
            {
                Loaded -= ChapterBand_Loaded;
                Loaded += ChapterBand_Loaded;
                return;
            }

            _chapterBand = new ChapterBand(this);
            layer.Add(_chapterBand);
        }

        _chapterBand.Visibility = Visibility.Visible;
        _chapterBand.InvalidateVisual();
        RedrawRenderCacheBar();
    }

    private void ChapterBand_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= ChapterBand_Loaded;
        ShowChapterBand();
    }

    /// <summary>Called from OnRender: the band follows every redraw (pan, zoom, resize).</summary>
    private void RedrawChapterBand()
    {
        if (_chapterBand is { Visibility: Visibility.Visible } band)
            band.InvalidateVisual();
    }

    /// <summary>The band: draws the chapters, drags their edges and opens their menu.</summary>
    private sealed class ChapterBand : Adorner
    {
        // Within this many DIP of a Match / Lobby edge the pointer grabs it.
        private const double Grab = 4;

        private static readonly Brush MatchFill = Frozen(0xB0, 0x2F, 0xA3, 0x6B), LobbyFill = Frozen(0x90, 0x5A, 0x5A, 0x66);
        private static readonly Brush Ink = Frozen(0xF2, 0xF2, 0xF2), Shade = Frozen(0x60, 0x12, 0x12, 0x16);
        private static readonly Pen Seam = Frozen(new Pen(Frozen(0xC0, 0x1E, 0x1E, 0x22), 1));
        private static readonly Brush[] GameFills =
        [
            Frozen(0xE0, 0x40, 0x9C, 0xFF), Frozen(0xE0, 0xFF, 0xA8, 0x40), Frozen(0xE0, 0xC0, 0x6C, 0xFF), Frozen(0xE0, 0x4C, 0xD0, 0xC4),
            Frozen(0xE0, 0xFF, 0x6C, 0x8C),
        ];

        private static readonly Typeface Face = new("Segoe UI");

        private readonly UnifiedTimelineControl _owner;

        // The edge being dragged (its original seconds) and the chapters as they are shown meanwhile.
        private double? _dragFrom;
        private IReadOnlyList<TimelineChapter>? _dragged;

        public ChapterBand(UnifiedTimelineControl owner) : base(owner)
        {
            _owner = owner;
            IsHitTestVisible = true;
        }

        private IReadOnlyList<TimelineChapter> Shown => _dragged ?? _owner._chapters ?? [];

        private Rect Band => new(_owner._headerWidth, 0, Math.Max(_owner.ActualWidth - _owner._headerWidth, 0), ChapterGameStrip + ChapterBandHeight);

        protected override HitTestResult? HitTestCore(PointHitTestParameters hit) =>
            _owner._chapters is not null && Band.Contains(hit.HitPoint) && ChapterAt(hit.HitPoint.X) is not null ? new PointHitTestResult(this, hit.HitPoint) : null;

        protected override void OnRender(DrawingContext drawing)
        {
            var band = Band;
            if (band.Width <= 0 || _owner.PixelsPerSecond <= 0)
                return;
            drawing.PushClip(new RectangleGeometry(band));
            var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            foreach (var chapter in Shown)
            {
                var (left, right) = (Math.Max(_owner.ChapterX(chapter.Start), band.Left), Math.Min(_owner.ChapterX(chapter.End), band.Right));
                if (right - left < 0.5)
                    continue;
                if (chapter.Kind == TimelineChapterKind.Game)
                {
                    drawing.DrawRectangle(GameFills[Math.Abs(chapter.Game) % GameFills.Length], null, new Rect(left, 0, right - left, ChapterGameStrip));
                    continue;
                }

                var row = new Rect(left, ChapterGameStrip, right - left, ChapterBandHeight);
                drawing.DrawRectangle(chapter.Kind == TimelineChapterKind.Match ? MatchFill : LobbyFill, null, row);
                drawing.DrawLine(Seam, new Point(left + 0.5, row.Top), new Point(left + 0.5, row.Bottom));
                var label = new FormattedText(chapter.Name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 10, Ink, dip);
                if (label.Width + 8 <= row.Width)
                    drawing.DrawText(label, new Point(row.Left + 4, row.Top + (ChapterBandHeight - label.Height) / 2));
            }

            if (_dragFrom is not null)
                drawing.DrawRectangle(Shade, null, new Rect(band.Left, ChapterGameStrip + ChapterBandHeight - 1, band.Width, 1));
            drawing.Pop();
        }

        // The Match / Lobby chapter under control x (the Game strip's chapter when no row chapter is there).
        private TimelineChapter? ChapterAt(double x)
        {
            var seconds = _owner.ChapterSecondsAt(x);
            return Shown.FirstOrDefault(c => c.Kind != TimelineChapterKind.Game && c.Holds(seconds)) ?? Shown.FirstOrDefault(c => c.Holds(seconds));
        }

        // The Match / Lobby edge within Grab DIP of control x; null when none.
        private double? EdgeAt(double x)
        {
            double? best = null;
            var nearest = Grab;
            foreach (var c in Shown.Where(c => c.Kind != TimelineChapterKind.Game))
            {
                foreach (var edge in (ReadOnlySpan<double>)[c.Start, c.End])
                {
                    var distance = Math.Abs(_owner.ChapterX(edge) - x);
                    if (distance <= nearest)
                        (best, nearest) = (edge, distance);
                }
            }

            return best;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var x = e.GetPosition(this).X;
            if (_dragFrom is { } from && IsMouseCaptured && _owner._chapters is { } chapters)
            {
                _dragged = VodChapterActions.MoveBoundary(chapters, from, _owner.ChapterSecondsAt(x));
                InvalidateVisual();
            }

            Cursor = _dragFrom is not null || EdgeAt(x) is not null ? Cursors.SizeWE : Cursors.Arrow;
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (EdgeAt(e.GetPosition(this).X) is { } edge && CaptureMouse())
            {
                (_dragFrom, _dragged) = (edge, null);
                e.Handled = true;
            }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_dragFrom is null)
                return;
            var edited = _dragged;
            (_dragFrom, _dragged) = (null, null);
            ReleaseMouseCapture();
            if (edited is not null && _owner._chapters is { } before && !edited.SequenceEqual(before))
                _owner.ChaptersEdited?.Invoke(edited);
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            // Escape, a focus change or a rebuilt band: the drag is let go unchanged.
            if (_dragFrom is not null)
            {
                (_dragFrom, _dragged) = (null, null);
                InvalidateVisual();
            }
        }

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            var x = e.GetPosition(this).X;
            if (ChapterAt(x) is not { } chapter || _owner.ChapterMenu?.Invoke(chapter, _owner.ChapterSecondsAt(x)) is not { } menu)
                return;
            menu.PlacementTarget = this;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }
}
