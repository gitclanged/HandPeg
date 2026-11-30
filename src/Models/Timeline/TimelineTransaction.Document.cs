using HandPegApp.Models.Effects;

namespace HandPegApp.Models.Timeline;

/// <summary>
/// Transactional operations for document-level values (markers, chapters, Sequence Output effects, natural frame, frame rate) so they roll back
/// with the transaction and raise <see cref="TimelineDocument.Committed"/>. View-model mirrors (FlushLooks) still copy markers and
/// effects in before reads; these cover direct document changes.
/// </summary>
internal sealed partial class TimelineTransaction
{
    // The document-level values as they were before this transaction (and each around it) first changed one of them.
    private DocumentFields? _documentFieldsBefore;

    private sealed record DocumentFields(
        List<TimelineMarker> Markers, List<EffectState> SequenceEffects, bool SequenceEffectsBypassed,
        int NaturalWidth, int NaturalHeight, bool ExplicitFrame, FrameRate FrameRate, bool ExplicitFrameRate,
        ProjectDropScaling DropScaling, CanvasBackgroundMode CanvasBackground, string? CanvasBackgroundColor,
        List<TimelineChapter>? Chapters);

    public void SetMarkers(IReadOnlyList<TimelineMarker> markers) => Step(() =>
    {
        if (_doc.Markers.SequenceEqual(markers))
            return false;
        RememberDocumentFields();
        _doc.Markers = [.. markers];
        return true;
    });

    public void SetChapters(IReadOnlyList<TimelineChapter>? chapters) => Step(() =>
    {
        var cleaned = TimelineChapter.Clean(chapters);
        if (cleaned is null ? _doc.Chapters is null : _doc.Chapters is { } now && now.SequenceEqual(cleaned))
            return false;
        RememberDocumentFields();
        _doc.Chapters = cleaned;
        return true;
    });

    public void SetSequenceEffects(IReadOnlyList<EffectState> effects, bool bypassed) => Step(() =>
    {
        if (bypassed == _doc.SequenceEffectsBypassed && _doc.SequenceEffects.SequenceEqual(effects))
            return false;
        RememberDocumentFields();
        (_doc.SequenceEffects, _doc.SequenceEffectsBypassed) = ([.. effects], bypassed);
        return true;
    });

    public void SetFrame(int naturalWidth, int naturalHeight, bool explicitFrame) => Step(() =>
    {
        var (width, height) = (Math.Max(naturalWidth, 0), Math.Max(naturalHeight, 0));
        if (width == _doc.NaturalWidth && height == _doc.NaturalHeight && explicitFrame == _doc.ExplicitFrame)
            return false;
        RememberDocumentFields();
        (_doc.NaturalWidth, _doc.NaturalHeight, _doc.ExplicitFrame) = (width, height, explicitFrame);
        return true;
    });

    public void SetCanvasSettings(ProjectDropScaling dropScaling, CanvasBackgroundMode canvasBackground, string? canvasBackgroundColor) => Step(() =>
    {
        var normalizedColor = string.IsNullOrWhiteSpace(canvasBackgroundColor)
            ? null
            : ProjectSettings.NormalizeCanvasColor(canvasBackgroundColor) is var hex && hex == ProjectSettings.DefaultCanvasColor
                ? null
                : hex;
        if (dropScaling == _doc.DropScaling && canvasBackground == _doc.CanvasBackground
            && string.Equals(normalizedColor, _doc.CanvasBackgroundColor, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        RememberDocumentFields();
        (_doc.DropScaling, _doc.CanvasBackground, _doc.CanvasBackgroundColor) = (dropScaling, canvasBackground, normalizedColor);
        return true;
    });

    public void SetFrameRate(FrameRate rate, bool explicitRate) => Step(() =>
    {
        if (!rate.IsValid)
            throw new TimelineEditException($"Frame rate {rate.Numerator}/{rate.Denominator} is not positive.");
        if (rate == _doc.FrameRate && explicitRate == _doc.ExplicitFrameRate)
            return false;
        var rateChanged = rate != _doc.FrameRate;
        RememberDocumentFields();
        (_doc.FrameRate, _doc.ExplicitFrameRate) = (rate, explicitRate);
        if (rateChanged && _doc.QuantizeToFrames)
            RequantizeAllToFrameRate(rate);
        return true;
    });

    /// <summary>
    /// Re-quantizes every clip boundary (across all tracks, including locked ones) and marker onto <paramref name="rate"/>'s frame grid,
    /// preserving ordering, non-overlap, abutment/crossfades, fades, J/L sound bounds, and source file bounds.
    /// </summary>
    private void RequantizeAllToFrameRate(FrameRate rate)
    {
        foreach (var track in _doc.Tracks)
        {
            for (var i = 0; i < track.Clips.Count; i++)
            {
                var clip = track.Clips[i];
                var prev = i > 0 ? track.Clips[i - 1] : null;
                var startFrame = rate.FrameFromSeconds(clip.Start);
                var endFrame = Math.Max(rate.FrameFromSeconds(clip.End), startFrame + 1);
                if (prev is not null)
                {
                    var prevEndFrame = rate.FrameFromSeconds(prev.End);
                    if (startFrame < prevEndFrame)
                    {
                        startFrame = prevEndFrame;
                        endFrame = Math.Max(endFrame, startFrame + 1);
                    }
                }

                var newStart = rate.Quantize(rate.SecondsFromFrame(startFrame));
                var newEnd = rate.Quantize(rate.SecondsFromFrame(endFrame));
                var newMediaOffset = clip.MediaOffset;
                var fileSlack = TimelineDocument.FileSlack(clip);

                if (clip.PlaysFile && clip.SourceDuration > 0)
                {
                    while (endFrame > startFrame + 1 && newMediaOffset + (newEnd - newStart) * clip.Speed > clip.SourceDuration + fileSlack)
                    {
                        endFrame--;
                        newEnd = rate.Quantize(rate.SecondsFromFrame(endFrame));
                    }

                    if (newMediaOffset + (newEnd - newStart) * clip.Speed > clip.SourceDuration + fileSlack)
                        newMediaOffset = Math.Max(0, clip.SourceDuration - (newEnd - newStart) * clip.Speed);
                }

                var newDuration = newEnd - newStart;
                var lead = clip.AudioLeadInSeconds;
                var tail = clip.AudioTailOutSeconds;
                if (clip.HasSound && clip.AudioLinked)
                {
                    if (newStart - lead < 0)
                        lead = newStart;
                    if (clip.PlaysFile)
                    {
                        if (lead > 0 && newMediaOffset - lead * clip.Speed < -fileSlack)
                            lead = Math.Max(0, newMediaOffset / clip.Speed);
                        if (clip.SourceDuration > 0 && tail > 0)
                        {
                            var remaining = Math.Max((clip.SourceDuration - (newMediaOffset + newDuration * clip.Speed)) / clip.Speed, 0);
                            if (tail > remaining)
                                tail = remaining;
                        }
                    }

                    if (newDuration + lead + tail <= 1e-6)
                    {
                        if (lead < 0)
                            lead = Math.Min(0, Math.Max(lead, -(newDuration + Math.Max(tail, 0)) + 1e-3));
                        if (newDuration + lead + tail <= 1e-6 && tail < 0)
                            tail = Math.Min(0, Math.Max(tail, -(newDuration + lead) + 1e-3));
                    }
                }

                var fadeIn = Math.Clamp(clip.FadeInSeconds, 0, Math.Min(TimelineDocument.LongestFade, newDuration));
                var fadeOut = Math.Clamp(clip.FadeOutSeconds, 0, Math.Min(TimelineDocument.LongestFade, Math.Max(0, newDuration - fadeIn)));
                var transitionIn = prev is not null && Math.Abs(newStart - prev.End) <= Slack
                    ? Math.Min(clip.TransitionIn, Math.Min(TimelineDocument.LongestCrossfade, Math.Min(prev.Duration, newDuration)))
                    : 0;

                if (newStart != clip.Start || newEnd != clip.End || newMediaOffset != clip.MediaOffset
                    || lead != clip.AudioLeadInSeconds || tail != clip.AudioTailOutSeconds
                    || fadeIn != clip.FadeInSeconds || fadeOut != clip.FadeOutSeconds || transitionIn != clip.TransitionIn)
                {
                    Remember(clip);
                    (clip.Start, clip.End, clip.MediaOffset) = (newStart, newEnd, newMediaOffset);
                    (clip.AudioLeadInSeconds, clip.AudioTailOutSeconds) = (lead, tail);
                    (clip.FadeInSeconds, clip.FadeOutSeconds, clip.TransitionIn) = (fadeIn, fadeOut, transitionIn);
                }
            }
        }

        if (_doc.Markers.Count > 0 && _doc.Markers.Exists(m => !rate.IsOnFrame(m.Seconds)))
            _doc.Markers = [.. _doc.Markers.Select(m => m with { Seconds = rate.Quantize(m.Seconds) })];
    }

    /// <summary>Snapshots document-level values before a write; the innermost transaction reports the change.</summary>
    private void RememberDocumentFields()
    {
        foreach (var open in _doc.OpenTransactions)
        {
            open._documentFieldsBefore ??= new DocumentFields(_doc.Markers, _doc.SequenceEffects, _doc.SequenceEffectsBypassed,
                _doc.NaturalWidth, _doc.NaturalHeight, _doc.ExplicitFrame, _doc.FrameRate, _doc.ExplicitFrameRate,
                _doc.DropScaling, _doc.CanvasBackground, _doc.CanvasBackgroundColor, _doc.Chapters);
        }

        _doc.OpenTransactions[^1]._documentTouched = true;
    }

    /// <summary>Rollback step restoring document-level values (lists replaced, never mutated).</summary>
    private void RestoreDocumentFields()
    {
        if (_documentFieldsBefore is not { } before)
            return;
        (_doc.Markers, _doc.SequenceEffects, _doc.SequenceEffectsBypassed) = (before.Markers, before.SequenceEffects, before.SequenceEffectsBypassed);
        (_doc.NaturalWidth, _doc.NaturalHeight, _doc.ExplicitFrame) = (before.NaturalWidth, before.NaturalHeight, before.ExplicitFrame);
        (_doc.FrameRate, _doc.ExplicitFrameRate) = (before.FrameRate, before.ExplicitFrameRate);
        (_doc.DropScaling, _doc.CanvasBackground, _doc.CanvasBackgroundColor) = (before.DropScaling, before.CanvasBackground, before.CanvasBackgroundColor);
        _doc.Chapters = before.Chapters;
    }
}
