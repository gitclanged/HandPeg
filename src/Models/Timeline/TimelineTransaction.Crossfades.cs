namespace HandPegApp.Models.Timeline;

// ----- Drag-to-crossfade edits (Pass 5.7.2; the rules are DragCrossfade's) -----
// An edge trimmed across the gap past its neighbour's facing edge abuts it and crossfades (TrimToCrossfade); a drag-over crossfade is held
// on frames (DragHeld); and any crossfade made takes over the facing fades in the same step (Absorb), so no fade is left beside it.
internal sealed partial class TimelineTransaction
{
    private (double Delta, double Crossfade) TrimAcross(TimelineClip clip, double edge, bool startEdge, bool free)
    {
        var track = Editable(TrackOf(clip));
        if (!double.IsFinite(edge))
            return (0, 0);

        // The same-track neighbour the edge faces, and how far the edge reaches into it (no further than it goes).
        var index = track.IndexOf(clip);
        var neighbor = startEdge ? index > 0 ? track.Clips[index - 1] : null
            : index + 1 < track.Clips.Count ? track.Clips[index + 1] : null;
        var least = Quantizing(free) ? Rate.FrameDuration - 2 * Slack : 0.02;
        var overlap = neighbor is null ? 0
            : startEdge ? neighbor.End - Math.Max(edge, neighbor.Start) : Math.Min(edge, neighbor.End) - neighbor.Start;
        if (neighbor is null || !(overlap > least))
            return (startEdge ? TrimStart(clip, edge, ripple: false, rippleAll: false, free) : TrimEnd(clip, edge, ripple: false, rippleAll: false, free), 0);

        // A plain trim up to the neighbour's facing edge (as far as the file and the shortest clip allow), then, once they meet, the
        // crossfade on the later clip, held as a drag-over crossfade is.
        var delta = startEdge ? TrimStart(clip, neighbor.End, ripple: false, rippleAll: false, free)
            : TrimEnd(clip, neighbor.Start, ripple: false, rippleAll: false, free);
        var (earlier, later) = startEdge ? (neighbor, clip) : (clip, neighbor);
        if (!Meet(earlier, later))
            return (delta, 0);

        var crossfade = DragHeld(DragCrossfade.Clamped(overlap, clip.Duration, neighbor.Duration, least), overlap, free);
        if (crossfade <= 0)
            return (delta, 0);

        Remember(later);
        later.TransitionIn = crossfade;
        Absorb(earlier, later);
        return (delta, crossfade);
    }

    /// <summary>
    /// A drag crossfade of <paramref name="held"/> seconds (<see cref="DragCrossfade.Clamped"/>) for an overlap of <paramref name="overlap"/>:
    /// the overlap to the nearest frame (3 decimals when free) when not held, else the frame at or before the hold, so it never passes it.
    /// </summary>
    private double DragHeld(double held, double overlap, bool free)
    {
        if (!(held > 0))
            return 0;

        if (held >= overlap - Slack)
            return Math.Min(Quantizing(free) ? Near(overlap, free) : Math.Round(overlap, 3), TimelineDocument.LongestCrossfade);

        var on = Quantizing(free) ? Down(held, free) : Math.Floor(held * 1000 + 1e-6) / 1000;
        return on > 0 ? on : held;
    }

    /// <summary>
    /// A crossfade made from <paramref name="earlier"/> into <paramref name="later"/> takes over their facing fades in the same step: the
    /// later clip's fade-in style becomes <see cref="DragCrossfade.AbsorbedStyle"/> (its own when set, else the earlier clip's fade-out
    /// style), and the earlier clip's fade-out and the later clip's fade-in become 0.
    /// </summary>
    private void Absorb(TimelineClip earlier, TimelineClip later)
    {
        var style = DragCrossfade.AbsorbedStyle(earlier.FadeOutStyle, later.FadeInStyle);
        if (earlier.FadeOutSeconds != 0)
        {
            Remember(earlier);
            earlier.FadeOutSeconds = 0;
        }

        if (later.FadeInSeconds != 0 || later.FadeInStyle != style)
        {
            Remember(later);
            (later.FadeInSeconds, later.FadeInStyle) = (0, style);
        }
    }
}
