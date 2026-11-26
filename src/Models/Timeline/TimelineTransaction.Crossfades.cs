namespace HandPegApp.Models.Timeline;

// ----- Drag-to-crossfade edits (Pass 5.7.2; the rules are DragCrossfade's) -----
// An edge trimmed across the gap past its neighbour's facing edge abuts it and crossfades (TrimToCrossfade); a drag-over crossfade is landed
// on frames (DragCrossfade.Landed); and any crossfade made takes over the facing fades in the same step (Absorb), so no fade is left beside it.
internal sealed partial class TimelineTransaction
{
    private (double Delta, double Crossfade) TrimAcross(TimelineClip clip, double edge, bool startEdge, bool free)
    {
        var track = Editable(TrackOf(clip));
        if (!double.IsFinite(edge))
            return (0, 0);

        // The same-track neighbour the edge faces, and how far the edge reaches into it: no further than it goes, nor than the clip's file
        // and linked sound let it (TrimReach, as the live X-curve measures it), so an overlap past the file's end is never landed.
        var index = track.IndexOf(clip);
        var neighbor = startEdge ? index > 0 ? track.Clips[index - 1] : null
            : index + 1 < track.Clips.Count ? track.Clips[index + 1] : null;
        var reach = startEdge ? Math.Max(edge, TrimReach(clip, startEdge: true)) : Math.Min(edge, TrimReach(clip, startEdge: false));
        var overlap = neighbor is null ? 0
            : startEdge ? neighbor.End - Math.Max(reach, neighbor.Start) : Math.Min(reach, neighbor.End) - neighbor.Start;
        if (neighbor is null || !DragCrossfade.Reaches(overlap, Rate.FrameDuration))
            return (startEdge ? TrimStart(clip, edge, ripple: false, rippleAll: false, free) : TrimEnd(clip, edge, ripple: false, rippleAll: false, free), 0);

        // A plain trim toward the crossed edge, held at the neighbour's exact facing edge (as far as the file and the shortest clip allow;
        // asking for the neighbour's own edge would snap an off-frame one short of it), then, once they meet, the crossfade on the later
        // clip, landed as a drag-over crossfade is.
        var delta = startEdge ? TrimStart(clip, edge, ripple: false, rippleAll: false, free)
            : TrimEnd(clip, edge, ripple: false, rippleAll: false, free);
        var (earlier, later) = startEdge ? (neighbor, clip) : (clip, neighbor);
        if (!Meet(earlier, later))
            return (delta, 0);

        var crossfade = DragCrossfade.Landed(overlap, clip.Duration, neighbor.Duration, Rate.FrameDuration, Quantizing(free));
        if (crossfade <= 0)
            return (delta, 0);

        Remember(later);
        later.TransitionIn = crossfade;
        Absorb(earlier, later);
        return (delta, crossfade);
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
