using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using HandPegApp;
using HandPegApp.Docking;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using HandPegApp.Services.Gpu;
using HandPegApp.Shell;
using HandPegApp.ViewModels;
using HandPegApp.Views;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0.2: Project Settings Live-Preview Flyout, Live FPS Re-quantize, Smart Reframe &amp; Canvas Background, Sequence Health Strip,
/// relocated MediaBrowserPane URL / yt-dlp popover, and automatic debounced diff-in-place folder watching with write-lock deferral.
/// </summary>
public static class Pass602ProjectSettingsTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return Case("pass-602-live-fps-requantize", "# Live Sequence FPS changes with clips cleanly re-quantize boundaries, crossfades, J/L cuts and markers in one undoable step.", LiveFpsRequantize);
        yield return Case("pass-602-reframe-canvas-health", "# Project Settings flyout presets, Smart Reframe, drop scaling, canvas background, defaults, and live Sequence Health Strip.", ReframeCanvasHealth);
        yield return Case("pass-602-media-url-relocation", "# AddMediaButton/AddMediaFlyout retired from MainWindow; URL/yt-dlp popover relocated into MediaBrowserPane header; manual Refresh button removed.", MediaUrlRelocation);
        yield return Case("pass-602-folder-watch-diff", "# Non-recursive debounced folder watcher, diff-in-place preserving selection & posters, write-lock deferral until stable, and UNC/network focus-poll.", FolderWatchDiff);
    }

    private static MediaInfo Probe(int width, int height, double fps, string transfer, double nominalFps = 0, double seconds = 10) =>
        new("matroska", seconds, 0,
            new VideoStreamInfo(width, height, "hevc", fps, "16:9", "1:1", transfer, transfer == "bt709" ? "bt709" : "bt2020", 0)
            {
                NominalFrameRate = nominalFps,
            }, [], []);

    private static MainViewModel Empty()
    {
        var vm = new MainViewModel();
        vm.InstallDocument(new TimelineDocument());
        return vm;
    }

    private static void Place(MainViewModel vm, string path, MediaInfo probe, string previous = "")
    {
        vm.SourceWidth = probe.Video!.Width;
        vm.SourceHeight = probe.Video.Height;
        vm.SetMediaInfoForTests(probe);
        vm.LocalMediaPath = path;
        vm.PlaceOpenedFile(previous);
    }

    // ----- 1. Live Sequence FPS Unlock + Undoable Re-quantize -----

    private static void LiveFpsRequantize(Action<bool, string> expect)
    {
        var vm = Empty();
        var doc = new TimelineDocument { FrameRate = FrameRate.Fps60, NaturalWidth = 1920, NaturalHeight = 1080 };
        using (var tx = doc.BeginTransaction("seed"))
        {
            var track = tx.InsertTrack(0, TimelineTrackKind.Video);
            var a = new TimelineClip
            {
                SourcePath = "D:/media/a.mp4", Start = 0, End = FrameRate.Fps60.Quantize(61.0 / 60.0),
                MediaOffset = 0.5, SourceDuration = 10, AudioStreamIndex = 0, FadeInSeconds = 0.25,
                State = new LayerState
                {
                    Kind = LayerKind.VideoFile, Name = "a.mp4", ImagePath = "D:/media/a.mp4",
                    ImageWidth = 1920, ImageHeight = 1080, MediaDuration = 10,
                },
            };
            var b = new TimelineClip
            {
                SourcePath = "D:/media/b.mp4", Start = a.End, End = FrameRate.Fps60.Quantize(185.0 / 60.0),
                MediaOffset = 1.0, SourceDuration = 10, AudioStreamIndex = 0, FadeOutSeconds = 0.3,
                State = new LayerState
                {
                    Kind = LayerKind.VideoFile, Name = "b.mp4", ImagePath = "D:/media/b.mp4",
                    ImageWidth = 1920, ImageHeight = 1080, MediaDuration = 10,
                },
            };
            tx.PlaceClip(track, a, allowCrossfadeOverlap: false);
            tx.PlaceClip(track, b, allowCrossfadeOverlap: false);
            tx.SetCrossfade(b, 0.4);
            tx.SetMarkers([new TimelineMarker(FrameRate.Fps60.Quantize(61.0 / 60.0), "Cut 1")]);
            tx.Commit();
        }

        vm.InstallDocument(doc);
        var beforeAEnd = vm.Document.Tracks[0].Clips[0].End;
        var beforeBStart = vm.Document.Tracks[0].Clips[1].Start;
        var beforeSteps = vm.UndoStepCount;

        expect(vm.SequenceHasClips && vm.Document.FrameRate == FrameRate.Fps60 && !FrameRate.Fps24.IsOnFrame(beforeAEnd),
            "60 fps Sequence has abutting clips whose 61/60 s cut does not lie on the 24 fps frame grid");

        // Live FPS change 60 -> 24 with clips present.
        var ok24 = vm.ApplyProjectSettings(0, 0, FrameRate.Fps24, vm.Document.ColorSpace, vm.Document.PixelAspect, vm.Document.SampleRate);
        var c0 = vm.Document.Tracks[0].Clips[0];
        var c1 = vm.Document.Tracks[0].Clips[1];
        expect(ok24 && vm.Document.FrameRate == FrameRate.Fps24 && vm.UndoStepCount == beforeSteps + 1,
            "ApplyProjectSettings unlocks live FPS change to 24 fps with clips in one undoable step");
        expect(vm.Document.FindProblems(requireFrames: true).Count == 0
               && FrameRate.Fps24.IsOnFrame(c0.Start) && FrameRate.Fps24.IsOnFrame(c0.End)
               && FrameRate.Fps24.IsOnFrame(c1.Start) && FrameRate.Fps24.IsOnFrame(c1.End),
            "all clip boundaries lie strictly on the 24 fps grid with zero FindProblems violations");
        expect(c0.End == c1.Start && c1.TransitionIn > 0
               && FrameRate.Fps24.IsOnFrame(vm.Document.Markers[0].Seconds)
               && vm.Markers.Count == 1 && vm.Markers[0].Seconds == vm.Document.Markers[0].Seconds,
            "abutting cut, crossfade and marker re-quantize together cleanly");

        // Chain another live change 24 -> 29.97 NTSC.
        var okNtsc = vm.ApplyProjectSettings(0, 0, FrameRate.Ntsc2997, vm.Document.ColorSpace, vm.Document.PixelAspect, vm.Document.SampleRate);
        expect(okNtsc && vm.Document.FrameRate == FrameRate.Ntsc2997 && vm.Document.FindProblems(requireFrames: true).Count == 0,
            "chaining to 29.97 NTSC also re-quantizes cleanly with zero problems");

        // Undo twice brings back 24 fps then exact original 60 fps edges.
        vm.Undo();
        expect(vm.Document.FrameRate == FrameRate.Fps24 && vm.Document.FindProblems(requireFrames: true).Count == 0,
            "first Undo restores the 24 fps grid");
        vm.Undo();
        expect(vm.Document.FrameRate == FrameRate.Fps60
               && vm.Document.Tracks[0].Clips[0].End == beforeAEnd && vm.Document.Tracks[0].Clips[1].Start == beforeBStart
               && vm.Document.FindProblems(requireFrames: true).Count == 0,
            "second Undo restores exact original 60 fps rate and pre-quantize clip boundaries");

        // Transaction rollback atomically restores clips and rate when uncommitted.
        var rolled = vm.Document.Clone();
        using (var tx = rolled.BeginTransaction("try 25"))
            tx.SetFrameRate(FrameRate.Fps25, explicitRate: true);
        expect(rolled.FrameRate == FrameRate.Fps60 && rolled.Tracks[0].Clips[0].End == beforeAEnd,
            "uncommitted SetFrameRate transaction rolls back both rate and re-quantized clips atomically");
    }

    // ----- 2. Smart Reframe, Canvas Background, Drop Scaling, Defaults, Health Strip & Controller -----

    private static void ReframeCanvasHealth(Action<bool, string> expect)
    {
        // Compact header summaries and one-click aspect/resolution presets.
        var s1440 = new ProjectSettings(2560, 1440, false, FrameRate.Fps60, ProjectColorSpace.Sdr709, ProjectPixelAspect.Square, 48000);
        var sVertHdr = new ProjectSettings(1920, 1080, true, FrameRate.Fps60, ProjectColorSpace.HdrPq, ProjectPixelAspect.Square, 48000);
        var sUltra = new ProjectSettings(5120, 2160, false, FrameRate.Fps24, ProjectColorSpace.Hlg, ProjectPixelAspect.Square, 96000);
        expect(ProjectSettings.CompactSummary(s1440) == "1440p60 \u00B7 BT.709 \u00B7 48 kHz"
               && ProjectSettings.CompactSummary(sVertHdr) == "1080p60 9:16 \u00B7 HDR10 PQ \u00B7 48 kHz"
               && ProjectSettings.CompactSummary(sUltra) == "4K24 21:9 \u00B7 HLG \u00B7 96 kHz",
            "CompactSummary formats resolution, aspect, FPS, colour space and sample rate cleanly");
        expect(ProjectSettings.PresetSize("16:9", 1440) == (2560, 1440)
               && ProjectSettings.PresetSize("9:16", 1080) == (1080, 1920)
               && ProjectSettings.PresetSize("1:1", 2160) == (2160, 2160)
               && ProjectSettings.PresetSize("21:9", 1440) == (3440, 1440)
               && ProjectSettings.AspectOf(3440, 1440) == "21:9" && ProjectSettings.TierOf(3440, 1440) == 1440,
            "one-click aspect/resolution presets cover 16:9, 9:16, 1:1, 21:9 across 4K/1440p/1080p");

        // Smart Reframe (Fit All / Fill All / Blur-Fill) + single-step Undo.
        var vm = Empty();
        Place(vm, "D:/media/game.mp4", Probe(1920, 1080, 60, "bt709"));
        var layer = vm.Layers.First(l => l.IsVideoFile);
        var stepsBefore = vm.UndoStepCount;

        // 16:9 -> 9:16 with FillAll covers full 1080x1920 height (width overflows frame, BlurFill off).
        vm.ApplyProjectSettings(1080, 1920, null, ProjectColorSpace.Sdr709, ProjectPixelAspect.Square, 48000,
            undoable: true, SmartReframePolicy.FillAll);
        var fillRect = layer.GetOutputRect(vm.FrameWidth, vm.FrameHeight, layer.ImageWidth, layer.ImageHeight);
        expect(vm.FrameWidth == 1080 && vm.FrameHeight == 1920 && fillRect.Height >= 1918 && fillRect.Width > 1080 && layer.BlurFill is not true
               && vm.UndoStepCount == stepsBefore + 1,
            "Smart Reframe Fill All scales 16:9 clip to cover 9:16 frame with BlurFill off in one Undo step");

        // Switch to BlurFill policy on 9:16: fits inside 1080 width and enables BlurFill + BlurFill canvas mode.
        vm.ApplyProjectSettings(1080, 1920, null, ProjectColorSpace.Sdr709, ProjectPixelAspect.Square, 48000,
            undoable: true, SmartReframePolicy.BlurFill);
        var blurRect = layer.GetOutputRect(vm.FrameWidth, vm.FrameHeight, layer.ImageWidth, layer.ImageHeight);
        expect(blurRect.Width <= 1082 && blurRect.Height < 1920 && layer.BlurFill == true
               && vm.Document.CanvasBackground == CanvasBackgroundMode.BlurFill,
            "Smart Reframe Blur-Fill fits the clip inside 9:16 and turns on Blur-Fill");

        // Undo reverts back to FillAll state cleanly.
        vm.Undo();
        var undoneLayer = vm.Layers.First(l => l.IsVideoFile);
        expect(undoneLayer.BlurFill is not true && vm.Document.CanvasBackground == CanvasBackgroundMode.Black,
            "Undo reverts Smart Reframe and canvas background together");

        // Canvas Background & Drop Scaling serialization + GPU Scene Plan rendering.
        vm.ApplyProjectSettings(0, 0, null, ProjectColorSpace.Sdr709, ProjectPixelAspect.Square, 48000,
            undoable: true, SmartReframePolicy.KeepLayout, ProjectDropScaling.Native, CanvasBackgroundMode.CustomColor, "#1E3A5F", loudnessTarget: -14);
        var docJson = JsonNode.Parse(JsonSerializer.Serialize(vm.Document, ProjectStore.JsonOptions))!;
        expect(docJson["dropScaling"]?.GetValue<string>() == "Native"
               && docJson["canvasBackground"]?.GetValue<string>() == "CustomColor"
               && docJson["canvasBackgroundColor"]?.GetValue<string>() == "#1E3A5F"
               && vm.LoudnessTarget == -14,
            "DropScaling, CanvasBackground, CanvasBackgroundColor and LoudnessTarget apply and serialize");

        using (var broker = new GpuResourceBroker(null, bakeOnCallingThread: true))
        {
            var customPlan = GpuScenePlan.Create(vm.LivePreviewState(), broker);
            var hdr = default(FrameSceneHeader);
            var layers = new GpuLayerDescriptor[8];
            customPlan.Evaluate(0, ref hdr, layers);
            expect(Math.Abs(hdr.BackgroundR - 0x1E / 255f) < 0.005f && Math.Abs(hdr.BackgroundG - 0x3A / 255f) < 0.005f
                   && Math.Abs(hdr.BackgroundB - 0x5F / 255f) < 0.005f,
                "Custom Color canvas background writes exact sRGB BackgroundR/G/B into FrameSceneHeader");

            vm.PreviewCanvasBackground(CanvasBackgroundMode.Transparent, null);
            var previewTransparent = GpuScenePlan.Create(vm.LivePreviewState(), broker);
            var exportTransparent = GpuScenePlan.Create(vm.CompileExportState(), broker);
            expect(previewTransparent.EntryCount == exportTransparent.EntryCount + 1,
                "Transparent canvas adds checkerboard backdrop in live preview only, leaving export clean");
        }

        // Save as Default for New Projects round-trip.
        var prevDefault = AppSettings.Current.DefaultProject;
        try
        {
            vm.ApplyProjectSettings(2560, 1440, FrameRate.Fps60, ProjectColorSpace.Sdr709, ProjectPixelAspect.Square, 48000,
                undoable: false, SmartReframePolicy.KeepLayout, ProjectDropScaling.Fill, CanvasBackgroundMode.CustomColor, "#224466", -14);
            vm.SaveCurrentAsDefaultProject();
            var fresh = Empty();
            fresh.NewProject();
            expect(fresh.FrameWidth == 2560 && fresh.FrameHeight == 1440 && fresh.Document.FrameRate == FrameRate.Fps60
                   && fresh.Document.DropScaling == ProjectDropScaling.Fill && fresh.Document.CanvasBackground == CanvasBackgroundMode.CustomColor
                   && fresh.Document.CanvasBackgroundColor == "#224466" && fresh.LoudnessTarget == -14,
                "Save as Default for New Projects restores resolution, FPS, drop scaling, canvas colour and loudness on NewProject()");
        }
        finally
        {
            AppSettings.Update(s => s.DefaultProject = prevDefault);
        }

        // Sequence Health Strip: HDR blocker naming clip/caption, VFR/FPS/aspect alerts, and 1-click Match First Clip.
        var healthVm = Empty();
        Place(healthVm, "D:/media/vfr_clip.mkv", Probe(1920, 1080, 52.4, "smpte2084", nominalFps: 60));
        healthVm.ApplyProjectSettings(1080, 1920, FrameRate.Fps30, ProjectColorSpace.HdrPq, ProjectPixelAspect.Square, 48000, undoable: false);
        healthVm.VideoEncoder = healthVm.VideoEncoders.First(e => e.Name == "libx265");
        healthVm.TenBit = true;
        // Add an SDR image clip to block HDR passthrough and verify its filename is named.
        var imgTrack = new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 2 };
        imgTrack.Clips.Add(new TimelineClip { ContentKind = LayerKind.Image, SourcePath = "D:/media/overlay_logo.png", Start = 0, End = 3 });
        healthVm.Document.Tracks.Add(imgTrack);

        var report = healthVm.ComputeSequenceHealth();
        expect(report.Alerts.Any(a => a.Category == "HDR" && a.Message.Contains("overlay_logo.png", StringComparison.Ordinal))
               && report.Alerts.Any(a => a.Category == "VFR" && a.Message.Contains("vfr_clip.mkv", StringComparison.Ordinal))
               && report.Alerts.Any(a => a.Category == "Aspect" && a.Message.Contains("1920\u00D71080", StringComparison.Ordinal))
               && report.FirstClip is { Name: "vfr_clip.mkv", Width: 1920, Height: 1080 } && !report.MatchesFirstClip,
            "Sequence Health Strip reports HDR blocker naming overlay_logo.png, VFR alert, aspect mismatch and Match First Clip target");

        // Caption HDR blocker names captions.
        imgTrack.Clips.Clear();
        healthVm.AutoCaptions = true;
        var capReport = healthVm.ComputeSequenceHealth();
        expect(capReport.Alerts.Any(a => a.Category == "HDR" && a.Message.Contains("captions are SDR", StringComparison.Ordinal)),
            "Sequence Health Strip names SDR captions when Auto-Captions block HDR passthrough");

        // 1-click Match First Clip aligns size, FPS and colour space in one undoable step.
        healthVm.AutoCaptions = false;
        var healthSteps = healthVm.UndoStepCount;
        expect(healthVm.MatchFirstClip() && healthVm.FrameWidth == 1920 && healthVm.FrameHeight == 1080
               && healthVm.Document.ColorSpace == ProjectColorSpace.HdrPq && healthVm.ComputeSequenceHealth().MatchesFirstClip
               && healthVm.UndoStepCount == healthSteps + 1,
            "Match First Clip aligns Sequence size, FPS and colour space to first video clip in one Undo step");

        // ProjectSettingsController realizes controls lazily and binds to live ViewModel without touching MainWindow.
        var host = new Grid();
        var button = new Button();
        var panel = new ButtonChrome();
        var popup = new Popup { Child = panel };
        host.Children.Add(popup);
        host.Children.Add(button);
        var win = new Window { Content = host, Width = 600, Height = 400 };
        using var controller = new ProjectSettingsController(healthVm, win, host, button, popup, panel, (_, _) => { });
        expect(panel.Child is null, "ProjectSettingsController keeps flyout tree unrealized until first open (Law 1)");
        controller.EnsureBuiltAndSynced();
        expect(panel.Child is StackPanel { Children.Count: >= 6 }, "ProjectSettingsController realizes presets, preview, format, background, health strip and footer");
    }

    // ----- 3. URL / yt-dlp Relocation & Retired Header Controls -----

    private static void MediaUrlRelocation(Action<bool, string> expect)
    {
        var root = SourceProbe.Root;
        var mainXaml = XDocument.Load(Path.Combine(root, "src", "MainWindow.xaml"));
        var mediaXaml = XDocument.Load(Path.Combine(root, "src", "Views", "MediaBrowserPane.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        static XElement? Named(XDocument doc, XNamespace xNs, string name) =>
            doc.Descendants().FirstOrDefault(e => (string?)e.Attribute(xNs + "Name") == name);
        static bool HasAutomation(XDocument doc, string name) =>
            doc.Descendants().Any(e => (string?)e.Attribute("AutomationProperties.Name") == name);

        expect(Named(mainXaml, x, "AddMediaButton") is null && Named(mainXaml, x, "AddMediaFlyout") is null
               && Named(mainXaml, x, "SourcePaneBox") is null && Named(mainXaml, x, "SourceActionButton") is null,
            "AddMediaButton, AddMediaFlyout, SourcePaneBox and SourceActionButton are retired from MainWindow.xaml");
        expect(Named(mainXaml, x, "ProjectSettingsButton") is not null && Named(mainXaml, x, "ProjectSettingsFlyout") is not null
               && Named(mainXaml, x, "ProjectSettingsSummaryText") is not null,
            "ProjectSettingsButton, ProjectSettingsFlyout and live summary text sit in MainWindow.xaml EditorHeader");
        expect(!HasAutomation(mediaXaml, "Refresh Media Browser")
               && Named(mediaXaml, x, "UrlDownloadButton") is not null && Named(mediaXaml, x, "UrlDownloadPopup") is not null
               && Named(mediaXaml, x, "UrlInputBox") is not null && Named(mediaXaml, x, "UrlResolutionBox") is not null
               && Named(mediaXaml, x, "UrlSubtitlesBox") is not null,
            "MediaBrowserPane.xaml retires the manual Refresh toolbar button and hosts the URL/yt-dlp popover controls");

        // Behavioral round-trip of URL popover host delegates + PickerMode hiding.
        var slotBefore = PaneTitleSlot.Of("Media");
        try
        {
            var pane = new MediaBrowserPane();
            var (res, subs, src, submitted) = ("1080p", true, "", "");
            pane.DownloadResolutions = ["Best", "2160p", "1440p", "1080p", "720p"];
            pane.GetDownloadResolution = () => res;
            pane.SetDownloadResolution = v => res = v;
            pane.GetDownloadSubtitles = () => subs;
            pane.SetDownloadSubtitles = v => subs = v;
            pane.GetSourceUrl = () => src;
            pane.SetSourceUrl = v => src = v;
            pane.UrlSubmitted += u => submitted = u;

            pane.SyncUrlPopoverFromHost();
            expect(Equals(pane.UrlResolutionBox.SelectedItem, "1080p") && pane.UrlSubtitlesBox.IsChecked == true,
                "URL popover syncs DownloadResolution and DownloadSubtitles from host state");

            pane.UrlResolutionBox.SelectedItem = "1440p";
            pane.UrlSubtitlesBox.IsChecked = false;
            pane.UrlInputBox.Text = "https://example.com/watch?v=602";
            var ok = pane.SubmitUrl();
            expect(ok && res == "1440p" && !subs && src == "https://example.com/watch?v=602" && submitted == "https://example.com/watch?v=602",
                "URL popover writes resolution/subtitles back to host and submits URL cleanly");
            pane.Release();

            var picker = new MediaBrowserPane(pickerMode: true);
            expect(picker.UrlDownloadHost.Visibility == Visibility.Collapsed,
                "New Project media picker hides the URL downloader popover host");
            picker.Release();
        }
        finally
        {
            PaneTitleSlot.Restore("Media", slotBefore);
        }
    }

    // ----- 4. Automatic Folder Watching, Diff-in-Place & Write-Lock Deferral -----

    private static void FolderWatchDiff(Action<bool, string> expect)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "HandPeg.Pass602Watch." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var slotBefore = PaneTitleSlot.Of("Media");
        try
        {
            var clipA = Path.Combine(tempDir, "alpha.mp4");
            var clipB = Path.Combine(tempDir, "beta.mp4");
            var clipC = Path.Combine(tempDir, "gamma.mp4");
            var recording = Path.Combine(tempDir, "obs_live.mkv");
            File.WriteAllBytes(clipA, new byte[2048]);
            File.WriteAllBytes(clipB, new byte[4096]);

            // Host pane in an off-screen window so IsVisible is true and watchers activate.
            var pane = new MediaBrowserPane();
            var win = new Window
            {
                Left = -20000, Top = -20000, Width = 500, Height = 400,
                ShowActivated = false, WindowStyle = WindowStyle.None, ShowInTaskbar = false, Content = pane,
            };
            win.Show();
            try
            {
                Pump(() => pane.NavigateAsync(tempDir));
                var items = pane.ListedItems;
                expect(items.Count == 2 && pane.IsWatchingLocal && !pane.WatcherIsRecursive && !pane.IsWatchingNetwork,
                    "local folder opens a non-recursive FileSystemWatcher (IncludeSubdirectories = false)");

                // Attach a synthetic decoded poster and select alpha.mp4 before diffing.
                var alphaBefore = items.First(i => i.Name == "alpha.mp4");
                var poster = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
                poster.Freeze();
                alphaBefore.Poster = poster;
                alphaBefore.PreviewRequested = true;
                pane.Items.SelectedItem = alphaBefore;

                // Add gamma.mp4 and delete beta.mp4, then run diff-in-place.
                File.WriteAllBytes(clipC, new byte[1024]);
                File.Delete(clipB);
                var diff = Pump(() => pane.DiffFolderAsync());
                var alphaAfter = items.FirstOrDefault(i => i.Name == "alpha.mp4");
                expect(diff is { Added: 1, Removed: 1, Unchanged: 1 } && items.Count == 2
                       && items.Any(i => i.Name == "gamma.mp4") && !items.Any(i => i.Name == "beta.mp4"),
                    "diff-in-place adds new files and removes deleted files without clearing the list");
                expect(ReferenceEquals(alphaBefore, alphaAfter) && ReferenceEquals(alphaAfter?.Poster, poster)
                       && ReferenceEquals(pane.Items.SelectedItem, alphaBefore),
                    "unchanged items keep object identity, decoded poster and active selection across folder diffs");

                // Write-lock deferral: simulate an active OBS recording holding a write handle.
                MediaBrowserItem? liveItem;
                using (var writer = new FileStream(recording, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    writer.Write(new byte[512]);
                    writer.Flush();
                    expect(MediaBrowserPane.IsFileWriteLocked(recording),
                        "IsFileWriteLocked detects a file held open for writing (even with FileShare.Read)");

                    Pump(() => pane.DiffFolderAsync());
                    liveItem = items.FirstOrDefault(i => i.Name == "obs_live.mkv");
                    expect(liveItem is { IsDeferred: true } && pane.DeferredFileCount == 1,
                        "freshly created write-locked file is added to the list but deferred from ffprobe/poster/strip work");

                    var releasedWhileLocked = Pump(() => pane.CheckStabilizingFilesAsync());
                    expect(releasedWhileLocked == 0 && liveItem!.IsDeferred && pane.DeferredFileCount == 1,
                        "stabilization check keeps file deferred while still write-locked");
                }

                // Once closed, size & write-time stabilize across two checks and release deferral.
                expect(!MediaBrowserPane.IsFileWriteLocked(recording), "closed recording is no longer write-locked");
                var check1 = Pump(() => pane.CheckStabilizingFilesAsync());
                var check2 = Pump(() => pane.CheckStabilizingFilesAsync());
                expect(check1 == 0 && check2 == 1 && liveItem is { IsDeferred: false } && pane.DeferredFileCount == 0,
                    "after closing writer, two consecutive stable checks clear deferral and queue media work");

                // Network / UNC share path: never creates a FileSystemWatcher; uses focus + visible poll instead.
                pane.IsNetworkFolderCheck = _ => true;
                Pump(() => pane.StartWatchingAsync(tempDir, CancellationToken.None));
                expect(!pane.IsWatchingLocal && pane.IsWatchingNetwork,
                    "network/UNC folder skips FileSystemWatcher (zero SMB locks) and uses focus + visible poll");

                pane.Release();
                expect(!pane.IsWatchingLocal && !pane.IsWatchingNetwork && pane.DeferredFileCount == 0,
                    "Release disposes watcher, stops network poll and clears deferred state");
            }
            finally
            {
                win.Close();
            }
        }
        finally
        {
            PaneTitleSlot.Restore("Media", slotBefore);
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
    }

    private static void Pump(Func<Task> start)
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
        try
        {
            var task = start();
            var frame = new System.Windows.Threading.DispatcherFrame();
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false));
            if (!task.IsCompleted)
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
    }

    private static T Pump<T>(Func<Task<T>> start)
    {
        T result = default!;
        Pump((Func<Task>)(async () => result = await start()));
        return result;
    }
}
