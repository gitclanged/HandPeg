using System.Globalization;
using System.IO;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;

namespace HandPegApp.ViewModels;

/// <summary>
/// Stateless Project Settings helpers extracted from <see cref="MainViewModel"/> (sequence health diagnostics, HDR passthrough rules,
/// default-project persistence, Smart Reframe/canvas blur synchronization, and project-path naming).
/// </summary>
internal static class ProjectSettingsLogic
{
    internal static string? HdrTransferOf(ProjectColorSpace colorSpace) => colorSpace switch
    {
        ProjectColorSpace.HdrPq => "smpte2084",
        ProjectColorSpace.Hlg => "arib-std-b67",
        _ => null,
    };

    internal static bool IsTenBitHdrCodec(EncoderOption encoder) =>
        encoder.Name is "libx265" or "libsvtav1" || encoder.Name.StartsWith("hevc_", StringComparison.Ordinal) || encoder.Name.StartsWith("av1_", StringComparison.Ordinal);

    internal static string? HdrBlocker(ProjectColorSpace project, bool matchProject, bool animated, EncoderOption encoder, bool tenBit, bool canTenBit,
        bool ownPixelFormat, string? sdrPicture)
    {
        if (!ProjectSettings.IsHdr(project))
            return "the project is SDR";
        if (!matchProject)
            return "Colorspace is HDR to SDR";
        if (animated)
            return "an animated GIF or WebP is 8-bit SDR";
        if (encoder.Family == EncoderFamily.Copy)
            return "Copy keeps the file as it is";
        if (!IsTenBitHdrCodec(encoder))
            return "choose an HEVC or AV1 encoder and tick 10-bit to keep HDR";
        if (!tenBit)
            return "tick 10-bit to keep HDR";
        if (!canTenBit)
            return $"{encoder.DisplayName} has no 10-bit on this card";
        if (ownPixelFormat)
            return "Extra Options set a pixel format of their own";
        return sdrPicture is { } picture ? $"{picture}, which an HDR export would show too bright" : null;
    }

    internal static string? FindSdrPicture(
        TimelineDocument document,
        bool autoCaptions,
        IEnumerable<SubtitleTrack> subtitleTracks,
        Func<string, MediaInfo?> probe)
    {
        if (autoCaptions)
            return "the captions are SDR";
        if (subtitleTracks.Any(static t => t.Action == SubtitleTrack.HardSub))
            return "burned subtitles are SDR";

        foreach (var track in document.Tracks)
        {
            if (track.IsHidden || track.Kind is TimelineTrackKind.Audio or TimelineTrackKind.Adjustment)
                continue;
            foreach (var clip in track.Clips)
            {
                if (clip.IsHidden)
                    continue;
                switch (clip.ContentKind)
                {
                    case LayerKind.Image:
                        var imageName = clip.SourcePath is { Length: > 0 } imgPath ? Path.GetFileName(imgPath)
                            : clip.State.ImagePath is { Length: > 0 } stateImg ? Path.GetFileName(stateImg)
                            : clip.State.Name;
                        return string.IsNullOrWhiteSpace(imageName) ? "an image clip is SDR" : $"an image clip is SDR ({imageName})";
                    case LayerKind.Text:
                        return string.IsNullOrWhiteSpace(clip.State.Name) ? "a text clip is SDR" : $"a text clip is SDR ({clip.State.Name})";
                    case LayerKind.Captions:
                        return "the captions are SDR";
                    case LayerKind.VideoFile or LayerKind.MainVideo or LayerKind.Video when clip.SourcePath is { Length: > 0 } path:
                        var name = Path.GetFileName(path);
                        if (probe(path)?.Video is not { } video)
                            return $"{name} is not inspected yet";
                        if (ProjectSettings.ColorSpaceOf(video.ColorTransfer) != document.ColorSpace)
                            return $"{name} is {ProjectSettings.Label(ProjectSettings.ColorSpaceOf(video.ColorTransfer))}";
                        break;
                }
            }
        }

        return null;
    }

    internal static SequenceHealthReport ComputeSequenceHealth(
        TimelineDocument document,
        int frameWidth,
        int frameHeight,
        int smallestFrameSide,
        string? hdrPassthroughBlocker,
        Func<string, MediaInfo?> probe)
    {
        var alerts = new List<SequenceHealthAlert>();
        var seqFps = document.FrameRate.Fps;
        var seqAspect = frameWidth > 0 && frameHeight > 0 ? (double)frameWidth / frameHeight : 0;

        if (ProjectSettings.IsHdr(document.ColorSpace))
        {
            if (hdrPassthroughBlocker is { } blocker)
                alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Warning, "HDR", $"HDR blocked: {blocker}"));
            else
                alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Ok, "HDR", $"HDR passthrough active ({ProjectSettings.Label(document.ColorSpace)})"));
        }

        FirstClipTarget? firstClip = null;
        var firstStart = double.PositiveInfinity;
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in document.Tracks)
        {
            if (track.IsHidden || track.Kind is TimelineTrackKind.Audio or TimelineTrackKind.Adjustment or TimelineTrackKind.Subtitle)
                continue;

            foreach (var clip in track.Clips)
            {
                if (clip.IsHidden || clip.ContentKind is not (LayerKind.VideoFile or LayerKind.MainVideo or LayerKind.Video))
                    continue;
                if (clip.SourcePath is not { Length: > 0 } path)
                    continue;

                var name = Path.GetFileName(path);
                var video = probe(path)?.Video;
                var clipW = video is { Width: > 0 } ? video.Width : clip.State.ImageWidth;
                var clipH = video is { Height: > 0 } ? video.Height : clip.State.ImageHeight;

                if (clip.Start < firstStart && clipW >= smallestFrameSide && clipH >= smallestFrameSide)
                {
                    firstStart = clip.Start;
                    var clipRate = video is { FrameRate: > 0 } ? FrameRate.OfSource(video.FrameRate) : (FrameRate?)null;
                    var clipColor = video is not null ? ProjectSettings.ColorSpaceOf(video.ColorTransfer) : document.ColorSpace;
                    firstClip = new FirstClipTarget(name, clipW, clipH, clipRate, clipColor);
                }

                if (!seenFiles.Add(path) || video is null)
                    continue;

                if (!ProjectSettings.IsHdr(document.ColorSpace) && video.IsHdr)
                {
                    alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Info, "HDR",
                        $"{name} is {ProjectSettings.Label(ProjectSettings.ColorSpaceOf(video.ColorTransfer))} in an SDR project"));
                }

                if (video.IsVariableFrameRate)
                {
                    alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Warning, "VFR",
                        string.Create(CultureInfo.InvariantCulture,
                            $"{name} is VFR ({video.FrameRate:0.##} avg / {video.NominalFrameRate:0.##} nominal fps)")));
                }
                else if (video.FrameRate > 0 && Math.Abs(video.FrameRate - seqFps) / Math.Max(video.FrameRate, seqFps) > 0.005)
                {
                    alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Warning, "FPS",
                        string.Create(CultureInfo.InvariantCulture,
                            $"{name} is {video.FrameRate:0.##} fps (Sequence: {seqFps:0.##} fps)")));
                }

                if (seqAspect > 0 && video.Width > 0 && video.Height > 0)
                {
                    var clipAspect = (double)video.Width / video.Height;
                    if (Math.Abs(clipAspect - seqAspect) / Math.Max(clipAspect, seqAspect) > 0.03)
                    {
                        alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Warning, "Aspect",
                            string.Create(CultureInfo.InvariantCulture,
                                $"{name} is {video.Width}\u00D7{video.Height} (Sequence: {frameWidth}\u00D7{frameHeight})")));
                    }
                }
            }
        }

        if (alerts.Count == 0)
            alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Ok, "Healthy", "Sequence healthy"));

        var matchesFirst = firstClip is { } fc
            && fc.Width == frameWidth && fc.Height == frameHeight
            && (!fc.FrameRate.HasValue || fc.FrameRate.Value == document.FrameRate)
            && fc.ColorSpace == document.ColorSpace;

        return new SequenceHealthReport(alerts, firstClip, matchesFirst);
    }

    internal static void ApplySmartReframe(
        TimelineDocument document,
        int frameWidth,
        int frameHeight,
        SmartReframePolicy policy,
        CanvasBackgroundMode canvasBg,
        Layer backgroundRow,
        Func<TimelineClip, Layer?> viewOf,
        Action<Layer, bool> fitToFrame,
        Func<Layer, bool> leavesUncovered)
    {
        if (policy == SmartReframePolicy.KeepLayout || frameWidth <= 0 || frameHeight <= 0)
            return;

        var fill = policy == SmartReframePolicy.FillAll;
        var blur = policy == SmartReframePolicy.BlurFill || canvasBg == CanvasBackgroundMode.BlurFill;
        if (policy == SmartReframePolicy.BlurFill)
            backgroundRow.IsHidden = false;

        foreach (var track in document.Tracks)
        {
            if (track.IsLocked || track.Kind is not (TimelineTrackKind.Video or TimelineTrackKind.Switch))
                continue;

            foreach (var clip in track.Clips)
            {
                if (clip.ParentClipId is not null || clip.ContentKind is not (LayerKind.VideoFile or LayerKind.Image))
                    continue;
                if (viewOf(clip) is not { } view)
                    continue;

                fitToFrame(view, fill);
                if (view.IsVideoFile)
                {
                    if (policy == SmartReframePolicy.FillAll)
                        view.BlurFill = null;
                    else if (blur)
                        view.BlurFill = leavesUncovered(view) ? true : null;
                }
            }
        }
    }

    internal static void SyncCanvasBackgroundBlur(
        TimelineDocument document,
        CanvasBackgroundMode mode,
        Layer backgroundRow,
        Func<TimelineClip, Layer?> viewOf,
        Func<Layer, bool> leavesUncovered)
    {
        var enableBlur = mode == CanvasBackgroundMode.BlurFill;
        backgroundRow.IsHidden = !enableBlur;
        foreach (var track in document.Tracks)
        {
            if (track.IsLocked || track.Kind is not (TimelineTrackKind.Video or TimelineTrackKind.Switch))
                continue;

            foreach (var clip in track.Clips)
            {
                if (clip.ParentClipId is not null || clip.ContentKind != LayerKind.VideoFile || viewOf(clip) is not { } view)
                    continue;
                view.BlurFill = enableBlur && leavesUncovered(view) ? true : null;
            }
        }
    }

    internal static void PlaceNativePixels(Layer element, int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || element.ImageWidth <= 0 || element.ImageHeight <= 0)
            return;

        if (!element.LockAspectRatio)
            element.LockAspectRatio = true;
        var w = (double)element.ImageWidth;
        var h = (double)element.ImageHeight;
        element.FromCorner(() =>
        {
            element.SizeWidth = Math.Clamp(w / frameWidth, 0.05, 4.0);
            element.PositionX = (frameWidth - w) / 2.0 / frameWidth;
            element.PositionY = (frameHeight - h) / 2.0 / frameHeight;
        });
    }

    internal static DefaultProjectSettings BuildDefaultProjectSettings(
        TimelineDocument document,
        ProjectSettings current,
        int frameWidth,
        int frameHeight,
        bool hasClips,
        int loudnessTarget)
    {
        var (width, height) = document.ExplicitFrame || (frameWidth > 0 && frameHeight > 0 && current.NaturalWidth > 0)
            ? (frameWidth, frameHeight)
            : (0, 0);
        return new DefaultProjectSettings
        {
            Width = width,
            Height = height,
            FrameRateNumerator = document.ExplicitFrameRate || hasClips ? current.FrameRate.Numerator : 0,
            FrameRateDenominator = document.ExplicitFrameRate || hasClips ? current.FrameRate.Denominator : 1,
            ColorSpace = current.ColorSpace,
            PixelAspect = current.PixelAspect,
            SampleRate = current.SampleRate,
            LoudnessTarget = loudnessTarget,
            DropScaling = current.DropScaling,
            CanvasBackground = current.CanvasBackground,
            CanvasBackgroundColor = current.CanvasBackgroundColor,
        };
    }

    internal static string Describe(ProjectSettings settings)
    {
        var size = settings.NaturalWidth > 0 && settings.NaturalHeight > 0
            ? settings.Vertical ? $"{settings.NaturalHeight} x {settings.NaturalWidth}" : $"{settings.NaturalWidth} x {settings.NaturalHeight}"
            : "size from the first clip";
        var fps = settings.FrameRate.Fps.ToString("0.###", CultureInfo.InvariantCulture);
        var khz = (settings.SampleRate / 1000.0).ToString("0.#", CultureInfo.InvariantCulture);
        return $"{size}, {fps} fps, {ProjectSettings.Label(settings.ColorSpace)}, {ProjectSettings.Label(settings.PixelAspect)}, {khz} kHz";
    }

    internal static bool SamePath(string one, string other)
    {
        if (one.Length == 0 || other.Length == 0)
            return false;

        try
        {
            return string.Equals(Path.GetFullPath(one).TrimEnd('\\', '/'), Path.GetFullPath(other).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static string SafeFileName(string name)
    {
        var fileName = string.Concat(name.Trim().Select(static c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        return fileName.Length == 0 ? "Project" : fileName;
    }

    internal static string FreeProjectName(string? folder)
    {
        const string Stem = "New Project";
        var where = string.IsNullOrWhiteSpace(folder) ? AppPaths.Projects : folder.Trim().Trim('"');
        for (var number = 1; number < 10000; number++)
        {
            var name = number == 1 ? Stem : $"{Stem} {number.ToString(CultureInfo.InvariantCulture)}";
            if (!Taken(name))
                return name;
        }

        return Stem;

        bool Taken(string name)
        {
            try
            {
                return File.Exists(Path.Combine(where, name + ProjectStore.Extension)) || Directory.Exists(Path.Combine(where, name));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }
    }
}

/// <summary>
/// VM-held frame state (Use Vertical Resolution and Export Resolution boxes, not in the document), carried only by Project Settings
/// undo steps (<see cref="TimelineSnapshot.Frame"/>).
/// </summary>
public sealed record ProjectSettingsFrame(bool Vertical, string OutputWidth, string OutputHeight);
