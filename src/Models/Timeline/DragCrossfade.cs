namespace HandPegApp.Models.Timeline;

// ----- Drag-to-crossfade rules (Pass 5.7.2) -----
// One rule for the timeline control's live X-curve and for the transaction that lands the edit, so what a drag shows is what its release
// makes:
// - A move over one same-track neighbour by at least a frame, or a clip edge trimmed across the gap past a neighbour's facing edge (not a
//   roll, not a ripple), abuts that neighbour; the later of the two crossfades by the overlap held to TimelineDocument.LongestCrossfade and
//   half the shorter clip. Depth is never a refusal; a third clip in the way, or no room (time 0, the file, the shortest clip), still is.
// - A crossfade made between two clips (drag-over, edge trim, Ctrl+T, SetCrossfade) takes over their facing fades in the same step: the
//   incoming clip keeps its fade-in style when it has one other than the default, else takes the outgoing clip's fade-out style; the
//   outgoing clip's fade-out and the incoming clip's fade-in become 0, so no fade is left beside the crossfade.

/// <summary>
/// The drag-to-crossfade contract shared by <c>UnifiedTimelineControl</c> (live X-curve and "Crossfade X.XX s" readout) and
/// <see cref="ITimelineTransaction"/> (<see cref="ITimelineTransaction.MoveClip"/>, <see cref="ITimelineTransaction.PlaceClip"/>,
/// <see cref="ITimelineTransaction.TrimToCrossfade"/>, <see cref="ITimelineTransaction.SetCrossfade"/>). Pure: no document, no UI.
/// </summary>
public static class DragCrossfade
{
    /// <summary>Tolerance of the one-frame test, in seconds.</summary>
    private const double Tolerance = 1e-6;

    /// <summary>
    /// The longest crossfade between clips of these lengths (seconds): <see cref="TimelineDocument.LongestCrossfade"/>, and half the
    /// shorter clip.
    /// </summary>
    public static double Longest(double clipDuration, double neighborDuration) =>
        Math.Min(TimelineDocument.LongestCrossfade, Math.Max(Math.Min(clipDuration, neighborDuration), 0) / 2);

    /// <summary>
    /// The crossfade an overlap of <paramref name="overlap"/> seconds makes between a clip and its neighbour of these lengths: the overlap
    /// held to <see cref="Longest"/> (never refused for depth); 0 under one <paramref name="frame"/> or when a value is not finite.
    /// </summary>
    public static double Clamped(double overlap, double clipDuration, double neighborDuration, double frame)
    {
        if (!double.IsFinite(overlap) || !double.IsFinite(clipDuration) || !double.IsFinite(neighborDuration) || !double.IsFinite(frame)
            || overlap <= 0 || overlap < frame - Tolerance)
        {
            return 0;
        }

        return Math.Max(Math.Min(overlap, Longest(clipDuration, neighborDuration)), 0);
    }

    /// <summary>
    /// Whether a clip moved over a neighbour lands after it (its start is the later one) rather than before it: the side it abuts, so
    /// the later of the two takes the crossfade.
    /// </summary>
    public static bool LandsAfter(double clipStart, double neighborStart) => clipStart > neighborStart;

    /// <summary>
    /// The picture style a new crossfade from an outgoing into an incoming clip takes over (the incoming clip's fade-in style after it):
    /// the incoming clip's own when not the default (<see cref="TransitionStyle.Dissolve"/>), else the outgoing clip's fade-out style.
    /// </summary>
    public static TransitionStyle AbsorbedStyle(TransitionStyle outgoingFadeOutStyle, TransitionStyle incomingFadeInStyle) =>
        incomingFadeInStyle != default ? incomingFadeInStyle : outgoingFadeOutStyle;
}
