using System.IO;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;

namespace HandPegApp.ViewModels;

// ----- Project Settings -----
// Explicit per-project settings (Models/Timeline/ProjectSettings.cs): natural frame and orientation, frame rate, colour space,
// pixel aspect, sample rate. The first video on an empty Sequence sets them (TakeProjectSettingsFrom) unless the New Project studio
// set them first (ApplyProjectSettings marks frame/rate explicit). Export's Match Project Settings follows them.
public partial class MainViewModel
{
    /// <summary>Current project settings: the document's, with orientation from Use Vertical Resolution.</summary>
    public ProjectSettings CurrentProjectSettings => Document.ProjectSettings with { Vertical = UseVerticalResolution };

    /// <summary>Compact header pill readout: e.g. "1440p60 · BT.709 · 48 kHz".</summary>
    public string ProjectSettingsSummary => ProjectSettings.CompactSummary(CurrentProjectSettings, FrameWidth, FrameHeight);

    /// <summary>Whether the Sequence has clips.</summary>
    public bool SequenceHasClips => Document.Tracks.Exists(t => t.Clips.Count > 0);

    /// <summary>Undo stack depth (computed accessor for tests without reflection).</summary>
    internal int UndoStepCount => _undo.Count;

    /// <summary>
    /// Applies project settings (New Project studio, Project Manager, Project Settings flyout). <paramref name="frameWidth"/> x
    /// <paramref name="frameHeight"/> is the output frame (portrait = transposed natural size with Use Vertical Resolution; Export Resolution
    /// resets to Match Project Settings); 0 leaves size unchanged. Null <paramref name="frameRate"/> leaves the rate unchanged; changing the
    /// rate when clips exist cleanly re-quantizes clip boundaries onto the new frame grid in one undoable step.
    /// </summary>
    public bool ApplyProjectSettings(int frameWidth, int frameHeight, FrameRate? frameRate, ProjectColorSpace colorSpace,
        ProjectPixelAspect pixelAspect, int sampleRate, bool undoable = true) =>
        ApplyProjectSettings(frameWidth, frameHeight, frameRate, colorSpace, pixelAspect, sampleRate, undoable,
            SmartReframePolicy.KeepLayout, dropScaling: null, canvasBackground: null, canvasBackgroundColor: null, loudnessTarget: null);

    /// <summary>
    /// Full Project Settings apply including per-change Smart Reframe, per-project drop scaling, canvas background, and loudness target.
    /// All changes land in one undoable step when <paramref name="undoable"/> and clips exist (or canvas/document changes occur).
    /// </summary>
    public bool ApplyProjectSettings(int frameWidth, int frameHeight, FrameRate? frameRate, ProjectColorSpace colorSpace,
        ProjectPixelAspect pixelAspect, int sampleRate, bool undoable, SmartReframePolicy reframe,
        ProjectDropScaling? dropScaling = null, CanvasBackgroundMode? canvasBackground = null, string? canvasBackgroundColor = null,
        int? loudnessTarget = null)
    {
        if (IsBusy || IsRecording)
        {
            StatusText = IsRecording
                ? "Stop the voiceover recording before changing the Project Settings."
                : "Wait for the running operation to finish, or cancel it, before changing the Project Settings.";
            return false;
        }

        var hasClips = SequenceHasClips;
        var framed = frameWidth >= SmallestFrameSide && frameHeight >= SmallestFrameSide;
        var vertical = framed && frameHeight > frameWidth;
        var (naturalWidth, naturalHeight) = vertical ? (frameHeight, frameWidth) : (frameWidth, frameHeight);
        var frameChanges = framed && (naturalWidth != Document.NaturalWidth || naturalHeight != Document.NaturalHeight
                                      || vertical != UseVerticalResolution || OutputWidth.Length > 0 || OutputHeight.Length > 0);
        var rateChanges = frameRate is { } rate && rate != Document.FrameRate;
        var normalizedSampleRate = sampleRate is 44100 or 48000 or 96000 ? sampleRate : TimelineDocument.DefaultSampleRate;
        var settingsChange = colorSpace != Document.ColorSpace || pixelAspect != Document.PixelAspect || normalizedSampleRate != Document.SampleRate;

        var effectiveDropScaling = dropScaling ?? Document.DropScaling;
        var reframeNeeded = framed && hasClips && reframe != SmartReframePolicy.KeepLayout;
        var effectiveCanvasBg = canvasBackground ?? ((frameChanges || reframeNeeded) && reframe == SmartReframePolicy.BlurFill ? CanvasBackgroundMode.BlurFill : Document.CanvasBackground);
        var effectiveCanvasColor = canvasBackgroundColor is not null
            ? ProjectSettings.NormalizeCanvasColor(canvasBackgroundColor)
            : Document.CanvasBackgroundColor ?? ProjectSettings.DefaultCanvasColor;
        var storedCanvasColor = effectiveCanvasColor == ProjectSettings.DefaultCanvasColor ? null : effectiveCanvasColor;
        var canvasChanges = effectiveDropScaling != Document.DropScaling || effectiveCanvasBg != Document.CanvasBackground
                            || !string.Equals(storedCanvasColor, Document.CanvasBackgroundColor, StringComparison.OrdinalIgnoreCase);
        var bgModeChanged = effectiveCanvasBg != Document.CanvasBackground;
        var loudnessChanges = loudnessTarget is { } lufs && NormalizeLoudness(lufs) != LoudnessTarget;

        // Omitted frame/rate keep their explicit marks (Project Settings sends only changed values).
        var (explicitFrame, explicitRate) = (framed || Document.ExplicitFrame, frameRate.HasValue || Document.ExplicitFrameRate);
        if (!frameChanges && !rateChanges && !settingsChange && !canvasChanges && !loudnessChanges && !reframeNeeded
            && Document.ExplicitFrame == explicitFrame && Document.ExplicitFrameRate == explicitRate)
        {
            return true;
        }

        // Snapshot before any change (including VM frame state and clip looks) so Undo reverts frame, FPS re-quantize, Smart Reframe,
        // canvas background, drop scaling, and colour space in one step.
        var before = undoable && hasClips && _restoring == 0 ? CaptureSnapshot() with { Frame = CaptureProjectFrame() } : null;

        // Frame, rate (with clip re-quantization on rate change), colour/aspect/audio, and canvas settings in one transaction.
        var (frameWidthNow, frameHeightNow) = framed ? (naturalWidth, naturalHeight) : (Document.NaturalWidth, Document.NaturalHeight);
        Edit("change the Project Settings", edit =>
        {
            edit.SetFrameRate(frameRate ?? Document.FrameRate, explicitRate);
            edit.SetFrame(frameWidthNow, frameHeightNow, explicitFrame);
            if (settingsChange)
                edit.SetProjectSettings(colorSpace, pixelAspect, normalizedSampleRate);
            if (canvasChanges)
                edit.SetCanvasSettings(effectiveDropScaling, effectiveCanvasBg, effectiveCanvasColor);
        }, undoable: false);

        if (rateChanges)
            SetMarkers(Document.Markers);

        if (framed)
        {
            // Toggle orientation without swapping boxes, then blank them (Match Project Settings).
            _syncingDimensions = true;
            try
            {
                UseVerticalResolution = vertical;
            }
            finally
            {
                _syncingDimensions = false;
            }

            SetOutputSize("", "");
        }

        if (loudnessTarget is { } wantedLufs)
            LoudnessTarget = NormalizeLoudness(wantedLufs);

        // Apply Smart Reframe and/or canvas blur-fill synchronization in the same undoable step (no inner look checkpoints).
        if (reframeNeeded || bgModeChanged)
        {
            using (HoldLookSteps())
            {
                if (reframeNeeded)
                    ApplySmartReframe(reframe, effectiveCanvasBg);
                if (bgModeChanged)
                    SyncCanvasBackgroundBlur(effectiveCanvasBg);
            }

            FlushLooks();
        }

        NoteDocumentShape();
        _previewState = null;
        InvalidatePreviewState();
        GenerateCommand();
        RaiseTimelineChanged();
        OnPropertyChanged(nameof(ProjectSettingsSummary));
        OnPropertyChanged(nameof(HdrPassthroughBlocker));
        OnPropertyChanged(nameof(ProjectColorNote));

        if (before is not null && (frameChanges || rateChanges || settingsChange || canvasChanges || loudnessChanges || reframeNeeded))
            Checkpoint("change the Project Settings", before);

        StatusText = $"Project Settings: {Describe(CurrentProjectSettings)}.";
        return true;
    }

    /// <summary>Live-previews a canvas background mode/color on the GPU viewport without creating an undo step (color picker live drag).</summary>
    public void PreviewCanvasBackground(CanvasBackgroundMode mode, string? customColor)
    {
        if (IsBusy || IsRecording)
            return;

        Edit("preview canvas background", edit => edit.SetCanvasSettings(Document.DropScaling, mode, customColor), undoable: false);
        _previewState = null;
        InvalidatePreviewState();
    }

    /// <summary>Applies a Smart Reframe policy to all unlocked top-level picture clips on the Sequence.</summary>
    private void ApplySmartReframe(SmartReframePolicy policy, CanvasBackgroundMode canvasBg)
    {
        if (policy == SmartReframePolicy.KeepLayout || FrameWidth <= 0 || FrameHeight <= 0)
            return;

        var fill = policy == SmartReframePolicy.FillAll;
        var blur = policy == SmartReframePolicy.BlurFill || canvasBg == CanvasBackgroundMode.BlurFill;
        if (policy == SmartReframePolicy.BlurFill)
            _backgroundRow.IsHidden = false;

        foreach (var track in Document.Tracks)
        {
            if (track.IsLocked || track.Kind is not (TimelineTrackKind.Video or TimelineTrackKind.Switch))
                continue;

            foreach (var clip in track.Clips)
            {
                if (clip.ParentClipId is not null || clip.ContentKind is not (LayerKind.VideoFile or LayerKind.Image))
                    continue;
                if (ViewOf(clip) is not { } view)
                    continue;

                FitToFrame(view, fill);
                if (view.IsVideoFile)
                {
                    if (policy == SmartReframePolicy.FillAll)
                        view.BlurFill = null;
                    else if (blur)
                        view.BlurFill = LeavesFrameUncovered(view) ? true : null;
                }
            }
        }
    }

    /// <summary>Synchronizes per-clip BlurFill twins with the Sequence CanvasBackgroundMode.</summary>
    private void SyncCanvasBackgroundBlur(CanvasBackgroundMode mode)
    {
        var enableBlur = mode == CanvasBackgroundMode.BlurFill;
        _backgroundRow.IsHidden = !enableBlur;
        foreach (var track in Document.Tracks)
        {
            if (track.IsLocked || track.Kind is not (TimelineTrackKind.Video or TimelineTrackKind.Switch))
                continue;

            foreach (var clip in track.Clips)
            {
                if (clip.ParentClipId is not null || clip.ContentKind != LayerKind.VideoFile || ViewOf(clip) is not { } view)
                    continue;
                view.BlurFill = enableBlur && LeavesFrameUncovered(view) ? true : null;
            }
        }
    }

    /// <summary>Effective drop-scaling rule for a newly placed picture clip: per-project override, else AppSettings.NewClipsFill.</summary>
    private bool DropScalingUsesFill() => Document.DropScaling switch
    {
        ProjectDropScaling.Fill => true,
        ProjectDropScaling.Fit or ProjectDropScaling.Native or ProjectDropScaling.BlurFill => false,
        _ => AppSettings.Current.NewClipsFill,
    };

    /// <summary>Places a newly dropped/opened clip per the project's <see cref="TimelineDocument.DropScaling"/> and canvas background.</summary>
    private void ApplyProjectDropScaling(Layer view, bool isFirstClip = false)
    {
        if (Document.DropScaling == ProjectDropScaling.Native)
            PlaceNativePixels(view);
        else
            FitToFrame(view, DropScalingUsesFill());

        if (view.IsVideoFile)
        {
            if (Document.DropScaling == ProjectDropScaling.BlurFill || Document.CanvasBackground == CanvasBackgroundMode.BlurFill)
                view.BlurFill = LeavesFrameUncovered(view) ? true : null;
            else if (isFirstClip)
                view.BlurFill = !_backgroundRow.IsHidden && Document.CanvasBackground == CanvasBackgroundMode.Black && LeavesFrameUncovered(view) ? true : null;
        }
    }

    /// <summary>Centers a picture at 1:1 native pixels inside the Sequence frame (ProjectDropScaling.Native).</summary>
    private void PlaceNativePixels(Layer element)
    {
        var (frameWidth, frameHeight) = (FrameWidth, FrameHeight);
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

    /// <summary>Saves the current Project Settings as the default template for newly created projects in appsettings.json.</summary>
    public void SaveCurrentAsDefaultProject()
    {
        var current = CurrentProjectSettings;
        var (width, height) = Document.ExplicitFrame || (FrameWidth > 0 && FrameHeight > 0 && current.NaturalWidth > 0)
            ? (FrameWidth, FrameHeight)
            : (0, 0);
        var saved = new DefaultProjectSettings
        {
            Width = width,
            Height = height,
            FrameRateNumerator = Document.ExplicitFrameRate || SequenceHasClips ? current.FrameRate.Numerator : 0,
            FrameRateDenominator = Document.ExplicitFrameRate || SequenceHasClips ? current.FrameRate.Denominator : 1,
            ColorSpace = current.ColorSpace,
            PixelAspect = current.PixelAspect,
            SampleRate = current.SampleRate,
            LoudnessTarget = LoudnessTarget,
            DropScaling = current.DropScaling,
            CanvasBackground = current.CanvasBackground,
            CanvasBackgroundColor = current.CanvasBackgroundColor,
        };
        AppSettings.Update(s => s.DefaultProject = saved);
        StatusText = $"Saved as default for new projects: {ProjectSettingsSummary}.";
    }

    /// <summary>Applies saved DefaultProject settings (from appsettings.json) to a fresh blank project without creating undo history.</summary>
    public void ApplyDefaultProjectSettings()
    {
        if (AppSettings.Current.DefaultProject is not { } defaults)
            return;

        FrameRate? rate = defaults.FrameRateNumerator > 0 && defaults.FrameRateDenominator > 0
            ? new FrameRate(defaults.FrameRateNumerator, defaults.FrameRateDenominator)
            : null;
        ApplyProjectSettings(
            defaults.Width,
            defaults.Height,
            rate,
            defaults.ColorSpace,
            defaults.PixelAspect,
            defaults.SampleRate,
            undoable: false,
            SmartReframePolicy.KeepLayout,
            defaults.DropScaling,
            defaults.CanvasBackground,
            defaults.CanvasBackgroundColor,
            defaults.LoudnessTarget);
    }

    /// <summary>
    /// Computes live Sequence Health Strip diagnostics: HDR passthrough blocker (naming blocking clip/caption/encoder), FPS mismatch,
    /// VFR clip warnings, aspect mismatch, and the earliest video clip target for 1-click "Match First Clip".
    /// </summary>
    public SequenceHealthReport ComputeSequenceHealth()
    {
        var alerts = new List<SequenceHealthAlert>();
        var seqFps = Document.FrameRate.Fps;
        var (seqW, seqH) = (FrameWidth, FrameHeight);
        var seqAspect = seqW > 0 && seqH > 0 ? (double)seqW / seqH : 0;

        // 1. HDR passthrough / colour space health.
        if (ProjectSettings.IsHdr(Document.ColorSpace))
        {
            if (HdrPassthroughBlocker is { } blocker)
                alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Warning, "HDR", $"HDR blocked: {blocker}"));
            else
                alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Ok, "HDR", $"HDR passthrough active ({ProjectSettings.Label(Document.ColorSpace)})"));
        }

        // 2. Scan visible video clips for first-clip target, FPS/VFR/aspect/HDR mismatches.
        FirstClipTarget? firstClip = null;
        var firstStart = double.PositiveInfinity;
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in Document.Tracks)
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
                var info = ProbeForHealth(path);
                var video = info?.Video;
                var clipW = video is { Width: > 0 } ? video.Width : clip.State.ImageWidth;
                var clipH = video is { Height: > 0 } ? video.Height : clip.State.ImageHeight;

                if (clip.Start < firstStart && clipW >= SmallestFrameSide && clipH >= SmallestFrameSide)
                {
                    firstStart = clip.Start;
                    var clipRate = video is { FrameRate: > 0 } ? Models.Timeline.FrameRate.OfSource(video.FrameRate) : (FrameRate?)null;
                    var clipColor = video is not null ? ProjectSettings.ColorSpaceOf(video.ColorTransfer) : Document.ColorSpace;
                    firstClip = new FirstClipTarget(name, clipW, clipH, clipRate, clipColor);
                }

                if (!seenFiles.Add(path) || video is null)
                    continue;

                if (!ProjectSettings.IsHdr(Document.ColorSpace) && video.IsHdr)
                {
                    alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Info, "HDR",
                        $"{name} is {ProjectSettings.Label(ProjectSettings.ColorSpaceOf(video.ColorTransfer))} in an SDR project"));
                }

                if (video.IsVariableFrameRate)
                {
                    alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Warning, "VFR",
                        string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"{name} is VFR ({video.FrameRate:0.##} avg / {video.NominalFrameRate:0.##} nominal fps)")));
                }
                else if (video.FrameRate > 0 && Math.Abs(video.FrameRate - seqFps) / Math.Max(video.FrameRate, seqFps) > 0.005)
                {
                    alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Warning, "FPS",
                        string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"{name} is {video.FrameRate:0.##} fps (Sequence: {seqFps:0.##} fps)")));
                }

                if (seqAspect > 0 && video.Width > 0 && video.Height > 0)
                {
                    var clipAspect = (double)video.Width / video.Height;
                    if (Math.Abs(clipAspect - seqAspect) / Math.Max(clipAspect, seqAspect) > 0.03)
                    {
                        alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Warning, "Aspect",
                            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                                $"{name} is {video.Width}\u00D7{video.Height} (Sequence: {seqW}\u00D7{seqH})")));
                    }
                }
            }
        }

        if (alerts.Count == 0)
            alerts.Add(new SequenceHealthAlert(SequenceHealthSeverity.Ok, "Healthy", "Sequence healthy"));

        var matchesFirst = firstClip is { } fc
            && fc.Width == seqW && fc.Height == seqH
            && (!fc.FrameRate.HasValue || fc.FrameRate.Value == Document.FrameRate)
            && fc.ColorSpace == Document.ColorSpace;

        return new SequenceHealthReport(alerts, firstClip, matchesFirst);
    }

    private MediaInfo? ProbeForHealth(string path) =>
        MediaProbe.KnownInfo(path) ?? (SameFile(path, LocalMediaPath) ? _mediaInfo : null);

    /// <summary>Matches Sequence resolution, frame rate and colour space to the earliest video clip in one undoable step.</summary>
    public bool MatchFirstClip(SmartReframePolicy reframe = SmartReframePolicy.FitAll)
    {
        var health = ComputeSequenceHealth();
        if (health.FirstClip is not { } target)
        {
            StatusText = "No video clip on the Sequence to match.";
            return false;
        }

        return ApplyProjectSettings(
            target.Width,
            target.Height,
            target.FrameRate,
            target.ColorSpace,
            Document.PixelAspect,
            Document.SampleRate,
            undoable: true,
            reframe);
    }

    /// <summary>
    /// Clears explicit frame/rate marks on an empty Sequence (frame boxes cleared, or Auto from First Clip re-selected) so the first file
    /// sets them. No-op with clips; no undo step (as <see cref="ApplyProjectSettings"/> on an empty Sequence).
    /// </summary>
    public void LeaveToFirstClip(bool frame, bool rate)
    {
        if (SequenceHasClips || (!frame || !Document.ExplicitFrame) && (!rate || !Document.ExplicitFrameRate))
            return;

        Edit("leave the frame to the first clip", edit =>
        {
            edit.SetFrame(Document.NaturalWidth, Document.NaturalHeight, Document.ExplicitFrame && !frame);
            edit.SetFrameRate(Document.FrameRate, Document.ExplicitFrameRate && !rate);
        }, undoable: false);
    }

    // ----- VM frame state in Project Settings undo steps -----

    /// <summary>Current orientation and Export Resolution boxes, captured in Project Settings steps.</summary>
    private ProjectSettingsFrame CaptureProjectFrame() => new(UseVerticalResolution, OutputWidth, OutputHeight);

    /// <summary>Restores a Project Settings step's frame state (RestoreTimeline): orientation without box swap, then exact box values.</summary>
    private void RestoreProjectFrame(ProjectSettingsFrame frame)
    {
        _syncingDimensions = true;
        try
        {
            UseVerticalResolution = frame.Vertical;
        }
        finally
        {
            _syncingDimensions = false;
        }

        SetOutputSize(frame.OutputWidth ?? "", frame.OutputHeight ?? "");
    }

    /// <summary>
    /// HDR export note under Match Project Settings: kept HDR (10-bit BT.2020 with its transfer) or tone-mapped to BT.709 with the reason
    /// (<see cref="HdrPassthroughBlocker"/>); "" for SDR projects or a non-matching Colorspace choice.
    /// </summary>
    public string ProjectColorNote => Colorspace == MatchProject && ProjectSettings.IsHdr(Document.ColorSpace)
        ? HdrPassthroughBlocker is { } why
            ? $"{ProjectSettings.Label(Document.ColorSpace)} project: exported as BT.709 SDR, tone-mapped ({why})."
            : $"{ProjectSettings.Label(Document.ColorSpace)} project: exported as {(Document.ColorSpace == ProjectColorSpace.Hlg ? "HLG" : "HDR10 (PQ)")}, 10-bit BT.2020. "
              + "No mastering display or MaxCLL metadata is written."
        : "";

    // ----- HDR passthrough -----
    // An HDR project (PQ/HLG) stays HDR under Match Project Settings when 10-bit is enabled on a capable HEVC/AV1 encoder (x265,
    // SVT-AV1, or 10-bit hardware HEVC/AV1) and every picture is HDR with the project transfer: frames read back as P010 (BT.2020nc,
    // limited) and the encode is tagged BT.2020 + transfer (EncoderCommand). Otherwise tone-map to BT.709 and explain why: SDR
    // clips, images, text or captions in a PQ canvas would be wrong (SDR white is not PQ 1.0).

    /// <summary>HDR transfer tag: "smpte2084" (PQ) or "arib-std-b67" (HLG); null for SDR.</summary>
    internal static string? HdrTransferOf(ProjectColorSpace colorSpace) => colorSpace switch
    {
        ProjectColorSpace.HdrPq => "smpte2084",
        ProjectColorSpace.Hlg => "arib-std-b67",
        _ => null,
    };

    /// <summary>Whether an encoder produces HDR-capable 10-bit HEVC/AV1 (x265, SVT-AV1, hevc_*/av1_* hardware).</summary>
    internal static bool IsTenBitHdrCodec(EncoderOption encoder) =>
        encoder.Name is "libx265" or "libsvtav1" || encoder.Name.StartsWith("hevc_", StringComparison.Ordinal) || encoder.Name.StartsWith("av1_", StringComparison.Ordinal);

    /// <summary>
    /// First reason HDR passthrough is blocked, for the colour note; null when allowed. Checks in order: project/Colorspace, animated
    /// output, Copy, codec, 10-bit, GPU support, Extra Options pixel format, then pictures.
    /// </summary>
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

    /// <summary>HDR passthrough blocker for this export (<see cref="HdrBlocker"/>), or null.</summary>
    public string? HdrPassthroughBlocker => HdrBlocker(Document.ColorSpace, Colorspace == MatchProject, IsAnimatedOutput, VideoEncoder, TenBit,
        CanTenBit, ExtraVideoArguments.Contains("-pix_fmt", StringComparison.Ordinal), ProjectSettings.IsHdr(Document.ColorSpace) ? SdrPicture() : null);

    /// <summary>Whether the export keeps HDR (10-bit BT.2020 with transfer; CompileExportState.HdrTransfer).</summary>
    public bool IsHdrPassthrough => HdrPassthroughBlocker is null;

    /// <summary>
    /// Describes the first visible picture that is not HDR in the project transfer (image, text, captions, burned subtitles, or a video
    /// of another or unprobed transfer); null when all match.
    /// </summary>
    private string? SdrPicture()
    {
        // Auto-Captions render from text cues or export-time transcription alike (CommandUsesCaptions).
        if (AutoCaptions)
            return "the captions are SDR";
        if (SubtitleTracks.Any(t => t.Action == SubtitleTrack.HardSub))
            return "burned subtitles are SDR";

        foreach (var track in Document.Tracks)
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
                        if (ProbeForHealth(path)?.Video is not { } video)
                            return $"{name} is not inspected yet";
                        if (ProjectSettings.ColorSpaceOf(video.ColorTransfer) != Document.ColorSpace)
                            return $"{name} is {ProjectSettings.Label(ProjectSettings.ColorSpaceOf(video.ColorTransfer))}";
                        break;
                }
            }
        }

        return null;
    }

    /// <summary>One-line summary: "1920 x 1080, 60 fps, BT.709 SDR, Square Pixels (1:1), 48 kHz".</summary>
    public static string Describe(ProjectSettings settings)
    {
        var size = settings.NaturalWidth > 0 && settings.NaturalHeight > 0
            ? settings.Vertical ? $"{settings.NaturalHeight} x {settings.NaturalWidth}" : $"{settings.NaturalWidth} x {settings.NaturalHeight}"
            : "size from the first clip";
        var fps = settings.FrameRate.Fps.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var khz = (settings.SampleRate / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        return $"{size}, {fps} fps, {ProjectSettings.Label(settings.ColorSpace)}, {ProjectSettings.Label(settings.PixelAspect)}, {khz} kHz";
    }

    /// <summary>
    /// Sets the colour space from the first video on an empty Sequence (PQ, HLG, else BT.709 SDR) unless the frame is explicit
    /// (<see cref="TimelineDocument.ExplicitFrame"/>); outside any transaction, like rate and natural size. Pixel aspect and sample rate
    /// never come from clips (defaults: square, 48 kHz). An HDR first clip makes the project HDR; export then follows the passthrough rule.
    /// </summary>
    private void TakeProjectSettingsFrom(MediaInfo info)
    {
        if (Document.ExplicitFrame)
            return;

        var colorSpace = info.Video is { } video ? ProjectSettings.ColorSpaceOf(video.ColorTransfer) : ProjectColorSpace.Sdr709;
        Edit("take the first clip's colour space", edit => edit.SetProjectSettings(colorSpace, Document.PixelAspect, Document.SampleRate), undoable: false);
    }

    // ----- A New Project from the studio (MainWindow.CreateProjectAsync) -----

    /// <summary>
    /// Applies New Project studio choices to a fresh project: name and folder for the first save, Game Preset (pending if no file),
    /// then frame, rate and colour space (overriding the preset's orientation). No undo step, not dirty. False (status line) if refused.
    /// </summary>
    public bool TakeNewProject(NewProjectRequest request)
    {
        KeepNewProjectName(request.Name, request.Folder);
        if (request.Files.Count == 0 && request.StylePath is { Length: > 0 } stylePath && ReadStyle(stylePath) is { } style)
            ApplyStyle(style, layout: true, color: true, blur: true, subtitles: true);

        var applied = ApplyProjectSettings(request.FrameWidth, request.FrameHeight, request.FrameRate, request.ColorSpace,
            ProjectPixelAspect.Square, TimelineDocument.DefaultSampleRate, undoable: false);
        ForgetHistory();
        MarkSaved();
        return applied;
    }

    /// <summary>Re-applies the studio frame after New Project files open (a preset layout may have changed orientation). No undo step.</summary>
    public void KeepNewProjectFrame(NewProjectRequest request)
    {
        if (request.FrameWidth < SmallestFrameSide || request.FrameHeight < SmallestFrameSide)
            return;

        var vertical = request.FrameHeight > request.FrameWidth;
        if (vertical != UseVerticalResolution || OutputWidth.Length > 0 || OutputHeight.Length > 0)
            ApplyProjectSettings(request.FrameWidth, request.FrameHeight, Document.ExplicitFrameRate ? Document.FrameRate : null,
                Document.ColorSpace, Document.PixelAspect, Document.SampleRate, undoable: false);
    }

    // ----- The name a New Project was given, kept for its first save -----

    /// <summary>
    /// Studio-given project name offered by the first save ("" when none or after saving); change notification renames the active tab.
    /// </summary>
    public string NewProjectName
    {
        get;
        private set
        {
            if (field == value)
                return;
            field = value;
            OnPropertyChanged();
        }
    } = "";

    /// <summary>Studio-chosen folder (null = the Projects folder).</summary>
    public string? NewProjectFolder { get; private set; }

    /// <summary>Stores the studio name and folder for the first save (cleared by the next New Project or a save).</summary>
    public void KeepNewProjectName(string name, string? folder)
    {
        NewProjectName = name.Trim();
        NewProjectFolder = string.IsNullOrWhiteSpace(folder) || SamePath(folder, AppPaths.Projects) ? null : folder;
    }

    /// <summary>Whether two paths are the same (full-path, case-insensitive, trailing separator ignored); false for invalid paths.</summary>
    private static bool SamePath(string one, string other)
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

    /// <summary>Project name as a file name (as ProjectStore.Save): invalid characters become "_", empty becomes "Project".</summary>
    private static string SafeFileName(string name)
    {
        var fileName = string.Concat(name.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        return fileName.Length == 0 ? "Project" : fileName;
    }

    /// <summary>First-save path in the studio-chosen folder; null when no folder was chosen.</summary>
    private string? NewProjectPathFor(string name) =>
        CurrentProjectPath.Length > 0 || NewProjectFolder is not { } folder ? null : Path.Combine(folder, SafeFileName(name) + ProjectStore.Extension);

    /// <summary>Target file for <see cref="SaveProject"/>: portable folder, studio folder, or Projects.</summary>
    private string SavedProjectPathFor(string name) =>
        AppSettings.Current.FullyPortableProjectSave
            ? PortableProject.PathFor(name.Trim())
            : NewProjectPathFor(name) ?? Path.Combine(ProjectStore.Folder, SafeFileName(name) + ProjectStore.Extension);

    /// <summary>
    /// Default studio name: "New Project", or the first unused "New Project N" in the folder (blank = Projects), checking files and
    /// portable project folders.
    /// </summary>
    public static string FreeProjectName(string? folder)
    {
        const string Stem = "New Project";
        var where = string.IsNullOrWhiteSpace(folder) ? AppPaths.Projects : folder.Trim().Trim('"');
        for (var number = 1; number < 10000; number++)
        {
            var name = number == 1 ? Stem : $"{Stem} {number.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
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
