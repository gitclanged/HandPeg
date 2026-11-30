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

    private void ApplySmartReframe(SmartReframePolicy policy, CanvasBackgroundMode canvasBg) =>
        ProjectSettingsLogic.ApplySmartReframe(Document, FrameWidth, FrameHeight, policy, canvasBg, _backgroundRow, ViewOf, FitToFrame, LeavesFrameUncovered);

    private void SyncCanvasBackgroundBlur(CanvasBackgroundMode mode) =>
        ProjectSettingsLogic.SyncCanvasBackgroundBlur(Document, mode, _backgroundRow, ViewOf, LeavesFrameUncovered);

    private bool DropScalingUsesFill() => Document.DropScaling switch
    {
        ProjectDropScaling.Fill => true,
        ProjectDropScaling.Fit or ProjectDropScaling.Native or ProjectDropScaling.BlurFill => false,
        _ => AppSettings.Current.NewClipsFill,
    };

    private void ApplyProjectDropScaling(Layer view, bool isFirstClip = false)
    {
        if (Document.DropScaling == ProjectDropScaling.Native)
            ProjectSettingsLogic.PlaceNativePixels(view, FrameWidth, FrameHeight);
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

    public void SaveCurrentAsDefaultProject()
    {
        var saved = ProjectSettingsLogic.BuildDefaultProjectSettings(Document, CurrentProjectSettings, FrameWidth, FrameHeight, SequenceHasClips, LoudnessTarget);
        AppSettings.Update(s => s.DefaultProject = saved);
        StatusText = $"Saved as default for new projects: {ProjectSettingsSummary}.";
    }

    public void ApplyDefaultProjectSettings()
    {
        if (AppSettings.Current.DefaultProject is not { } defaults)
            return;

        FrameRate? rate = defaults.FrameRateNumerator > 0 && defaults.FrameRateDenominator > 0
            ? new FrameRate(defaults.FrameRateNumerator, defaults.FrameRateDenominator)
            : null;
        ApplyProjectSettings(
            defaults.Width, defaults.Height, rate, defaults.ColorSpace, defaults.PixelAspect, defaults.SampleRate,
            undoable: false, SmartReframePolicy.KeepLayout, defaults.DropScaling, defaults.CanvasBackground, defaults.CanvasBackgroundColor, defaults.LoudnessTarget);
    }

    public SequenceHealthReport ComputeSequenceHealth() =>
        ProjectSettingsLogic.ComputeSequenceHealth(Document, FrameWidth, FrameHeight, SmallestFrameSide, HdrPassthroughBlocker, ProbeForHealth);

    private MediaInfo? ProbeForHealth(string path) =>
        MediaProbe.KnownInfo(path) ?? (SameFile(path, LocalMediaPath) ? _mediaInfo : null);

    public bool MatchFirstClip(SmartReframePolicy reframe = SmartReframePolicy.FitAll)
    {
        var health = ComputeSequenceHealth();
        if (health.FirstClip is not { } target)
        {
            StatusText = "No video clip on the Sequence to match.";
            return false;
        }

        return ApplyProjectSettings(target.Width, target.Height, target.FrameRate, target.ColorSpace, Document.PixelAspect, Document.SampleRate, undoable: true, reframe);
    }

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

    private ProjectSettingsFrame CaptureProjectFrame() => new(UseVerticalResolution, OutputWidth, OutputHeight);

    private void RestoreProjectFrame(ProjectSettingsFrame frame)
    {
        _syncingDimensions = true;
        try { UseVerticalResolution = frame.Vertical; }
        finally { _syncingDimensions = false; }
        SetOutputSize(frame.OutputWidth ?? "", frame.OutputHeight ?? "");
    }

    public string ProjectColorNote => Colorspace == MatchProject && ProjectSettings.IsHdr(Document.ColorSpace)
        ? HdrPassthroughBlocker is { } why
            ? $"{ProjectSettings.Label(Document.ColorSpace)} project: exported as BT.709 SDR, tone-mapped ({why})."
            : $"{ProjectSettings.Label(Document.ColorSpace)} project: exported as {(Document.ColorSpace == ProjectColorSpace.Hlg ? "HLG" : "HDR10 (PQ)")}, 10-bit BT.2020. No mastering display or MaxCLL metadata is written."
        : "";

    internal static string? HdrTransferOf(ProjectColorSpace colorSpace) => ProjectSettingsLogic.HdrTransferOf(colorSpace);

    internal static bool IsTenBitHdrCodec(EncoderOption encoder) => ProjectSettingsLogic.IsTenBitHdrCodec(encoder);

    internal static string? HdrBlocker(ProjectColorSpace project, bool matchProject, bool animated, EncoderOption encoder, bool tenBit, bool canTenBit,
        bool ownPixelFormat, string? sdrPicture) =>
        ProjectSettingsLogic.HdrBlocker(project, matchProject, animated, encoder, tenBit, canTenBit, ownPixelFormat, sdrPicture);

    public string? HdrPassthroughBlocker => HdrBlocker(Document.ColorSpace, Colorspace == MatchProject, IsAnimatedOutput, VideoEncoder, TenBit,
        CanTenBit, ExtraVideoArguments.Contains("-pix_fmt", StringComparison.Ordinal),
        ProjectSettings.IsHdr(Document.ColorSpace) ? ProjectSettingsLogic.FindSdrPicture(Document, AutoCaptions, SubtitleTracks, ProbeForHealth) : null);

    public bool IsHdrPassthrough => HdrPassthroughBlocker is null;

    public static string Describe(ProjectSettings settings) => ProjectSettingsLogic.Describe(settings);

    private void TakeProjectSettingsFrom(MediaInfo info)
    {
        if (Document.ExplicitFrame)
            return;

        var colorSpace = info.Video is { } video ? ProjectSettings.ColorSpaceOf(video.ColorTransfer) : ProjectColorSpace.Sdr709;
        Edit("take the first clip's colour space", edit => edit.SetProjectSettings(colorSpace, Document.PixelAspect, Document.SampleRate), undoable: false);
    }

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

    public void KeepNewProjectFrame(NewProjectRequest request)
    {
        if (request.FrameWidth < SmallestFrameSide || request.FrameHeight < SmallestFrameSide)
            return;

        var vertical = request.FrameHeight > request.FrameWidth;
        if (vertical != UseVerticalResolution || OutputWidth.Length > 0 || OutputHeight.Length > 0)
            ApplyProjectSettings(request.FrameWidth, request.FrameHeight, Document.ExplicitFrameRate ? Document.FrameRate : null,
                Document.ColorSpace, Document.PixelAspect, Document.SampleRate, undoable: false);
    }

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

    public string? NewProjectFolder { get; private set; }

    public void KeepNewProjectName(string name, string? folder)
    {
        NewProjectName = name.Trim();
        NewProjectFolder = string.IsNullOrWhiteSpace(folder) || ProjectSettingsLogic.SamePath(folder, AppPaths.Projects) ? null : folder;
    }

    private void PlaceNativePixels(Layer element) => ProjectSettingsLogic.PlaceNativePixels(element, FrameWidth, FrameHeight);

    private static bool SamePath(string one, string other) => ProjectSettingsLogic.SamePath(one, other);

    private string? NewProjectPathFor(string name) =>
        CurrentProjectPath.Length > 0 || NewProjectFolder is not { } folder ? null : Path.Combine(folder, ProjectSettingsLogic.SafeFileName(name) + ProjectStore.Extension);

    private string SavedProjectPathFor(string name) =>
        AppSettings.Current.FullyPortableProjectSave
            ? PortableProject.PathFor(name.Trim())
            : NewProjectPathFor(name) ?? Path.Combine(ProjectStore.Folder, ProjectSettingsLogic.SafeFileName(name) + ProjectStore.Extension);

    public static string FreeProjectName(string? folder) => ProjectSettingsLogic.FreeProjectName(folder);
}
