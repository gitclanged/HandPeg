namespace HandPegApp.Compositor;

// ----- Pass 6.0.3: downscaled live tiles in the cache (DecodeTiles.cs, DecoderPool.PlanStreams) -----
//
// A source's finest wanted divisor is the cache's invariant: once a source wants finer pictures (zoomed in, soloed, paused, an export) its
// coarser frames are evicted at once and a coarser picture still being decoded is refused at Insert, so a lookup never finds a stand-in it
// would take for the exact frame. Every picture's native size (its size times its divisor) is kept per source, which is how the primary
// sizes a tile it never decoded itself (a lane's frames handed across).

internal sealed partial class FrameCache
{
    private readonly Dictionary<int, int> _finest = [];
    private readonly Dictionary<int, (int Width, int Height)> _native = [];

    /// <summary>The native (undivided) size of <paramref name="source"/>'s pictures as last cached; (0, 0) before any.</summary>
    public (int Width, int Height) NativeSize(int source)
    {
        lock (_gate)
            return _native.TryGetValue(source, out var size) ? size : (0, 0);
    }

    /// <summary>The coarsest divisor <paramref name="source"/>'s frames may have (1 unless <see cref="SetFinest"/> allowed more).</summary>
    public int FinestOf(int source)
    {
        lock (_gate)
            return _finest.TryGetValue(source, out var divisor) ? divisor : 1;
    }

    /// <summary>
    /// Sets the coarsest divisor <paramref name="source"/>'s frames may have from now on; going finer evicts every cached frame coarser than
    /// <paramref name="divisor"/> (a pinned one goes once its render unpins it). Returns the frames evicted.
    /// </summary>
    public int SetFinest(int source, int divisor)
    {
        divisor = divisor is 2 or 4 ? divisor : 1;
        lock (_gate)
        {
            var was = _finest.TryGetValue(source, out var kept) ? kept : 1;
            if (divisor == 1)
                _finest.Remove(source);
            else
                _finest[source] = divisor;
            if (divisor >= was || !_bySource.TryGetValue(source, out var list))
                return 0;
            var evicted = 0;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].Divisor <= divisor)
                    continue;
                var frame = list[i];
                list.RemoveAt(i);
                Retire(frame);
                evicted++;
            }

            return evicted;
        }
    }

    // Insert's check (under the gate): every picture teaches its source's native size (a lane's first downscaled tile included, so the next
    // plan can take its divisor), then one coarser than its source now wants is refused.
    private bool TooCoarseLocked(CachedFrame frame)
    {
        var divided = Math.Max(frame.Divisor, 1);
        _native[frame.Source] = (frame.Width * divided, frame.Height * divided);
        return frame.Divisor > (_finest.TryGetValue(frame.Source, out var divisor) ? divisor : 1);
    }
}
