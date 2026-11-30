using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using HandPegApp.Compositor.Cache;
using static HandPegApp.UiBrushes;

namespace HandPegApp;

// ----- Pass 6.1.1 join seam: Timeline Smart Render Cache status bar -----
//
// Drawn by a hit-test-transparent adorner along the top of the timeline time area (directly beneath the chapter band when chapters
// are visible): emerald green for Cached tiles, amber for actively Baking frames, steel blue for Pending frames, transparent for
// Uncached. Follows every pan, zoom, and resize via RedrawRenderCacheBar() from OnRender.

public sealed partial class UnifiedTimelineControl
{
    /// <summary>Height (DIP) of the render cache status strip along the top edge of the timeline time area.</summary>
    public const double RenderCacheBarHeight = 3;

    private IReadOnlyList<RenderCacheSpan>? _renderCacheSpans;
    private RenderCacheBarAdorner? _renderCacheBar;

    /// <summary>
    /// Coalesced render-cache status spans drawn along the top of the timeline (null or empty hides the bar).
    /// Updated by <c>Shell.RenderCacheController</c>.
    /// </summary>
    public IReadOnlyList<RenderCacheSpan>? RenderCacheSpans
    {
        get => _renderCacheSpans;
        set
        {
            if (ReferenceEquals(value, _renderCacheSpans))
                return;
            _renderCacheSpans = value is { Count: > 0 } ? value : null;
            ShowRenderCacheBar();
        }
    }

    private double RenderCacheBarTop => _chapters is not null ? ChapterGameStrip + ChapterBandHeight : 0;

    private void ShowRenderCacheBar()
    {
        var hasVisibleSpan = false;
        if (_renderCacheSpans is { Count: > 0 } spans)
        {
            for (var i = 0; i < spans.Count; i++)
            {
                if (spans[i].State != RenderCacheState.Uncached)
                {
                    hasVisibleSpan = true;
                    break;
                }
            }
        }

        if (!hasVisibleSpan)
        {
            if (_renderCacheBar is not null)
                _renderCacheBar.Visibility = Visibility.Collapsed;
            return;
        }

        if (_renderCacheBar is null)
        {
            if (AdornerLayer.GetAdornerLayer(this) is not { } layer)
            {
                Loaded -= RenderCacheBar_Loaded;
                Loaded += RenderCacheBar_Loaded;
                return;
            }

            _renderCacheBar = new RenderCacheBarAdorner(this);
            layer.Add(_renderCacheBar);
        }

        _renderCacheBar.Visibility = Visibility.Visible;
        _renderCacheBar.InvalidateVisual();
    }

    private void RenderCacheBar_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= RenderCacheBar_Loaded;
        ShowRenderCacheBar();
    }

    /// <summary>Called from OnRender and ShowChapterBand so the cache bar tracks pan, zoom, resize, and chapter-band visibility.</summary>
    private void RedrawRenderCacheBar()
    {
        if (_renderCacheBar is { Visibility: Visibility.Visible } bar)
            bar.InvalidateVisual();
    }

    private sealed class RenderCacheBarAdorner : Adorner
    {
        private static readonly Brush CachedFill = Frozen(0xD8, 0x22, 0xC5, 0x5E);
        private static readonly Brush BakingFill = Frozen(0xE0, 0xF5, 0x9E, 0x0B);
        private static readonly Brush PendingFill = Frozen(0x78, 0x4F, 0xC3, 0xF7);

        private readonly UnifiedTimelineControl _owner;

        public RenderCacheBarAdorner(UnifiedTimelineControl owner) : base(owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var spans = _owner._renderCacheSpans;
            if (spans is null || spans.Count == 0 || _owner.ActualWidth <= _owner._headerWidth)
                return;

            var top = _owner.RenderCacheBarTop;
            var leftClip = _owner._headerWidth;
            var rightClip = _owner.ActualWidth;
            // v6.1.0 audit (Law 2): a frozen clip geometry (no change tracking, no per-render Freezable bookkeeping).
            var clip = new RectangleGeometry(new Rect(leftClip, top, rightClip - leftClip, RenderCacheBarHeight));
            clip.Freeze();
            dc.PushClip(clip);
            try
            {
                for (var i = 0; i < spans.Count; i++)
                {
                    var span = spans[i];
                    var fill = span.State switch
                    {
                        RenderCacheState.Cached => CachedFill,
                        RenderCacheState.Baking => BakingFill,
                        RenderCacheState.Pending => PendingFill,
                        _ => null,
                    };
                    if (fill is null)
                        continue;

                    var x0 = Math.Max(_owner.ChapterX(span.StartSeconds), leftClip);
                    var x1 = Math.Min(_owner.ChapterX(span.EndSeconds), rightClip);
                    if (x1 - x0 < 0.5)
                        continue;
                    dc.DrawRectangle(fill, null, new Rect(x0, top, x1 - x0, RenderCacheBarHeight));
                }
            }
            finally
            {
                dc.Pop();
            }
        }
    }
}
