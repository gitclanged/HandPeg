using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using HandPegApp;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using HandPegApp.Shell;
using HandPegApp.ViewModels;
using HandPegApp.Views;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A4 UI items: FlexiGlass (the renamed Liquid Glass, old names read back) with its pill behind the sample's words; word spacing
/// (default 2 spaces) in the sample, the subtitle preview and the .ass file; live caption style edits as one Undo step per gesture; OBS
/// stream titles in the caption source's label; dragged clip edges on whole frames; Live Encoded Preview's preset over a stream copy and
/// its 150 ms gather; the Slice-Preview ribbon inline over the clip's row, sized by the track and the display scale.
/// </summary>
public static class Pass60A4UiTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("ui-60a4-flexiglass-legacy", "# FlexiGlass is the Liquid Glass animation renamed: old styles, settings and projects read back as FlexiGlass; its pill sits behind the words with no outline.", FlexiGlassLegacy);
        yield return GoldenKit.Case("ui-60a4-word-spacing", "# Word spacing: 2 spaces by default (older styles too), held to 0.5-4, drawn in the sample and the subtitle preview, written into the .ass as a stretched space.", WordSpacing);
        yield return GoldenKit.Case("ui-60a4-caption-style-undo", "# Live caption style edits (the Subtitle Studio's card): applied at once, one Undo step per gesture, none for no change.", StyleUndo);
        yield return GoldenKit.Case("ui-60a4-obs-track-names", "# The caption source's label names an OBS stream by its title on a default Stream N lane, keeps a lane the user renamed, and combo boxes keep underscores.", ObsTrackNames);
        yield return GoldenKit.Case("ui-60a4-frame-locked-drag", "# A dragged clip's live position and trimmed edges sit on whole Sequence frames (when the document quantizes), as release lands them.", FrameLockedDrag);
        yield return GoldenKit.Case("ui-60a4-loopback-auto-preset", "# Live Encoded Preview over a stream copy applies an Export Preset by orientation (vertical or YouTube 1080p60); setting changes gather for 150 ms.", LoopbackAutoPreset);
        yield return GoldenKit.Case("ui-60a4-slice-ribbon-inline", "# The Slice-Preview ribbon sits inline over the clip's row: cells at least max(track, 72 DIP), centred on the lane, thumbnails at device-pixel size.", SliceRibbonInline);
    }

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static bool Near(double a, double b, double tolerance = 1e-9) => Math.Abs(a - b) <= tolerance;

    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement? Named(XDocument document, string name) =>
        document.Descendants().FirstOrDefault(e => (string?)e.Attribute(Xaml + "Name") == name);

    private static string Src(params string[] parts) => Path.Combine([SourceProbe.Root, "src", .. parts]);

    // ----- ui-60a4-flexiglass-legacy -----

    private static void FlexiGlassLegacy(Action<bool, string> expect)
    {
        expect(CaptionStyle.FlexiGlass == "FlexiGlass" && CaptionStyle.LiquidGlass == CaptionStyle.FlexiGlass
               && CaptionStyle.Animations.Contains("FlexiGlass") && !CaptionStyle.Animations.Contains("Liquid Glass"),
            "the animation is listed as FlexiGlass; LiquidGlass stays as an alias of the same value");

        var style = new CaptionStyle { Animation = "Liquid Glass" };
        expect(style.Animation == CaptionStyle.FlexiGlass && new CaptionStyle { Animation = "liquid glass" }.Animation == CaptionStyle.FlexiGlass
               && new CaptionStyle { Animation = CaptionStyle.KaraokeSweep }.Animation == CaptionStyle.KaraokeSweep,
            "the old name (any case) is stored as FlexiGlass; other animations are kept as they are");

        // The legacy name written into each place a style is saved, then read back.
        static string Legacy(string json) => json.Replace("\"FlexiGlass\"", "\"Liquid Glass\"", StringComparison.Ordinal);
        var glass = new CaptionStyle { Animation = CaptionStyle.FlexiGlass, GlassRefraction = 80, GlassFrost = 10 };
        var bare = JsonSerializer.Deserialize<CaptionStyle>(Legacy(JsonSerializer.Serialize(glass)));
        expect(bare is { Animation: CaptionStyle.FlexiGlass, GlassRefraction: 80, GlassFrost: 10 }, "a caption style saved as Liquid Glass reads back as FlexiGlass, its glass values kept");

        var settingsJson = JsonSerializer.Serialize(new AppSettings { DefaultCaptionStyle = glass.Clone() }, AppSettingsJsonContext.Default.AppSettings);
        var settings = JsonSerializer.Deserialize(Legacy(settingsJson), AppSettingsJsonContext.Default.AppSettings);
        expect(settingsJson.Contains("\"FlexiGlass\"", StringComparison.Ordinal) && settings?.DefaultCaptionStyle?.Animation == CaptionStyle.FlexiGlass,
            "Settings' default style saved as Liquid Glass (AppSettings, generated reader) reads back as FlexiGlass");

        var projectJson = JsonSerializer.Serialize(new EncodingPreset { Name = "Project", CaptionStyle = glass.Clone() }, ProjectStore.JsonOptions);
        var project = JsonSerializer.Deserialize<EncodingPreset>(Legacy(projectJson), ProjectStore.JsonOptions);
        expect(project?.CaptionStyle?.Animation == CaptionStyle.FlexiGlass, "a project's settings section saved as Liquid Glass reads back as FlexiGlass");

        var dialog = XDocument.Load(Src("Dialogs", "CaptionStyleDialog.xaml"));
        var (preview, overlay, pill) = (Named(dialog, "Preview"), Named(dialog, "GlassOverlay"), Named(dialog, "GlassPill"));
        var layers = preview?.Parent?.Elements().ToList() ?? [];
        expect(overlay is not null && preview is not null && ReferenceEquals(overlay.Parent, preview.Parent) && layers.IndexOf(overlay) < layers.IndexOf(preview),
            "in the style dialog the pill's overlay is behind the sample (earlier in their grid), so the pill never covers the words");
        expect(pill is not null && pill.Attribute("BorderThickness") is null
               && (string?)preview?.Attribute("DrawsBackdrop") == "False" && (string?)preview?.Attribute("DrawsGlassPill") == "False",
            "the pill has no outline, and the sample draws neither its own backdrop nor a second pill there");

        // Drawn: the words alone, then the same with the pill; every pixel the words cover is still the words'.
        var tinted = new CaptionStyle { Animation = CaptionStyle.FlexiGlass, PrimaryColor = "#FFFFFF", HighlightColor = "#FF0000", OutlineThickness = 0, FontSize = 120 };
        var words = Render(tinted, pill: false);
        var withPill = Render(tinted, pill: true);
        var (covered, kept, reddened, redWords) = (0, 0, 0, 0);
        for (var i = 0; i < words.Length; i += 4)
        {
            var (b, g, r) = (words[i], words[i + 1], words[i + 2]);
            if (r > 200 && g < 80 && b < 80)
                redWords++;
            if (r >= 254 && g >= 254 && b >= 254)
            {
                covered++;
                if (withPill[i] >= 250 && withPill[i + 1] >= 250 && withPill[i + 2] >= 250)
                    kept++;
            }

            if (withPill[i + 2] - withPill[i + 1] > 30 && r - g <= 30)
                reddened++;
        }

        expect(covered > 50 && kept == covered, "the pill is drawn behind the words: every pixel of the words stays white over it");
        expect(reddened > 50 && redWords == 0, "the pill shows the highlight's tint round the spoken word, and FlexiGlass draws no word in the highlight colour");
    }

    // A 480 x 110 sample at 96 DPI with the spoken word 2, its pill drawn or not; BGRA pixels.
    private static byte[] Render(CaptionStyle style, bool pill)
    {
        var preview = new CaptionPreview { DrawsGlassPill = pill, DrawsBackdrop = true };
        preview.Show(style);
        preview.Measure(new Size(480, 110));
        preview.Arrange(new Rect(0, 0, 480, 110));
        preview.UpdateLayout();
        var bitmap = new RenderTargetBitmap(480, 110, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(preview);
        var pixels = new byte[480 * 110 * 4];
        bitmap.CopyPixels(pixels, 480 * 4, 0);
        return pixels;
    }

    // ----- ui-60a4-word-spacing -----

    private static void WordSpacing(Action<bool, string> expect, StringBuilder text)
    {
        var style = new CaptionStyle();
        expect(style.WordSpacing == 2.0 && style.WordGap == 2.0 && JsonSerializer.Deserialize<CaptionStyle>("{}")?.WordSpacing == 2.0,
            "a new style spaces words 2 spaces apart, and so does one saved before word spacing existed");
        expect(CaptionStyle.ClampWordSpacing(0.1) == 0.5 && CaptionStyle.ClampWordSpacing(9) == 4 && CaptionStyle.ClampWordSpacing(double.NaN) == 2
               && CaptionStyle.ClampWordSpacing(1.3) == 1.3 && new CaptionStyle { WordSpacing = 3.5 }.Clone().WordSpacing == 3.5,
            "it is held to 0.5-4 (not a number: the default), and a copy keeps it");
        expect(!JsonSerializer.Serialize(style).Contains("WordGap", StringComparison.Ordinal), "the clamped reading (WordGap) is never saved");

        var bs = (char)92;
        string Gap(int percent) => F($"{{{bs}fscx{percent}}} {{{bs}fscx100}}");
        expect(CaptionGenerator.AssWordGap(1) == " " && CaptionGenerator.AssWordGap(2) == Gap(200) && CaptionGenerator.AssWordGap(0.5) == Gap(50)
               && CaptionGenerator.AssWordGap(10) == Gap(400),
            "the .ass gap: a plain space at 1, else one space stretched to that many spaces' width and the scale put back");

        List<CaptionWord> words = [new("one", 0.0, 0.3), new("two", 0.4, 0.7), new("three", 0.8, 1.1)];
        string[] Events(CaptionStyle written)
        {
            var path = Path.Combine(Path.GetTempPath(), F($"handpeg-golden-60a4-{Guid.NewGuid():N}.ass"));
            try
            {
                CaptionGenerator.WriteAss(words, written, 1920, 216, 1, path);
                return File.ReadAllLines(path).Where(l => l.StartsWith("Dialogue:", StringComparison.Ordinal)).ToArray();
            }
            finally
            {
                File.Delete(path);
                File.Delete(CaptionGenerator.WordsPath(path));
            }
        }

        var karaoke = Events(new CaptionStyle { Animation = CaptionStyle.KaraokeSweep, MaxWordsPerLine = 5 });
        var plain = Events(new CaptionStyle { Animation = CaptionStyle.KaraokeSweep, MaxWordsPerLine = 5, WordSpacing = 1 });
        var pop = Events(new CaptionStyle { Animation = CaptionStyle.TikTokPop, MaxWordsPerLine = 5, WordSpacing = 3 });
        foreach (var line in karaoke.Concat(pop))
            text.Append("  ").Append(line).Append('\n');
        expect(karaoke.Length == 1 && karaoke[0].EndsWith(F($"{{{bs}kf40}}one{Gap(200)}{{{bs}kf40}}two{Gap(200)}{{{bs}kf30}}three"), StringComparison.Ordinal),
            "Karaoke Sweep at the default: each word's sweep, then a gap of two spaces");
        expect(plain.Length == 1 && plain[0].EndsWith(F($"{{{bs}kf40}}one {{{bs}kf40}}two {{{bs}kf30}}three"), StringComparison.Ordinal), "at 1, plain spaces as before");
        expect(pop.Length == 3 && pop.All(l => l.Split(Gap(300)).Length == 3), "TikTok Pop at 3: every line joins its three words with three-space gaps");

        // The sample: the gap between neighbouring words grows with the spacing (the line fits without scaling here).
        var preview = new CaptionPreview();
        preview.Measure(new Size(600, 110));
        preview.Arrange(new Rect(0, 0, 600, 110));
        preview.UpdateLayout();
        double SampleGap(double spacing)
        {
            preview.Show(new CaptionStyle { WordSpacing = spacing, MaxWordsPerLine = 4, FontSize = 40, Animation = CaptionStyle.KaraokeSweep });
            var boxes = preview.WordBoxes();
            return boxes.Length == 4 ? boxes[1].Left - boxes[0].Right : double.NaN;
        }

        var (one, three) = (SampleGap(1), SampleGap(3));
        expect(one > 0 && Near(three, 3 * one, 0.01), "the style sample's word gap at 3 is three times the gap at 1");

        var subtitle = File.ReadAllText(Src("Views", "SubtitlePreview.cs"));
        expect(subtitle.Contains("WidthIncludingTrailingWhitespace * _style.WordGap;", StringComparison.Ordinal),
            "the subtitle preview spaces its words by the style's word spacing");
    }

    // ----- ui-60a4-caption-style-undo -----

    private static MainViewModel Fresh()
    {
        var settings = AppSettings.Current;
        (settings.AutoUpdateDependencies, settings.SendCrashReports) = (false, false);
        var vm = new MainViewModel { SourceWidth = 1920, SourceHeight = 1080 };
        vm.InstallDocument(new TimelineDocument { Width = 1920, Height = 1080, NaturalWidth = 1920, NaturalHeight = 1080, FrameRate = FrameRate.Fps30 });
        vm.NoteUserInput();
        vm.ForgetUndoRuns();
        return vm;
    }

    private static void StyleUndo(Action<bool, string> expect)
    {
        var vm = Fresh();
        vm.SetCaptionStyle(new CaptionStyle());
        var burst = new CaptionStyleBurst(vm);
        var before = vm.UndoStepsTaken;

        // A slider drag: three changes in one gesture.
        var applied = burst.Apply(s => s.FontSize = 60) & burst.Apply(s => s.FontSize = 61) & burst.Apply(s => s.FontSize = 62);
        expect(applied && vm.CaptionStyle.FontSize == 62 && vm.UndoStepsTaken == before + 1, "a drag of three changes applies each at once and is one Undo step");
        expect(!burst.Apply(s => s.FontSize = 62) && vm.UndoStepsTaken == before + 1, "a change to the same value takes no step");

        burst.End();
        burst.Apply(s => s.WordSpacing = 3);
        expect(vm.UndoStepsTaken == before + 2 && vm.CaptionStyle.WordSpacing == 3, "after the gesture ends, the next change takes a step of its own");

        vm.NoteUserInput();
        vm.Undo();
        expect(vm.CaptionStyle.WordSpacing == 2 && vm.CaptionStyle.FontSize == 62, "Undo puts back the style before the second gesture");
        vm.NoteUserInput();
        vm.Undo();
        expect(vm.CaptionStyle.FontSize == 72, "Undo again puts back the style before the drag");

        var pane = File.ReadAllText(Src("Views", "SubtitleStudioPane.Style.cs"));
        var window = File.ReadAllText(Src("MainWindow.Captions.cs"));
        expect(pane.Contains("Thumb.DragCompletedEvent", StringComparison.Ordinal) && pane.Contains("Interval = TimeSpan.FromMilliseconds(CommitAfterMs)", StringComparison.Ordinal),
            "the card ends a gesture when a slider is released, or after the studio's typing idle time");
        expect(window.Contains("internal void OpenCaptionStyle() => OpenSubtitleStudioStyle();", StringComparison.Ordinal) && !window.Contains("new CaptionStyleDialog(", StringComparison.Ordinal),
            "the timeline's Caption Style... opens the Subtitle Studio's card, not the modal dialog (kept for Settings' default style)");
    }

    // ----- ui-60a4-obs-track-names -----

    private static void ObsTrackNames(Action<bool, string> expect)
    {
        expect(MainViewModel.LaneLabel("Stream 3", "MIC") == "Stream 3 (MIC)" && MainViewModel.LaneLabel("Commentary", "MIC") == "Commentary"
               && MainViewModel.LaneLabel("Stream 3", "Track 3") == "Stream 3" && MainViewModel.LaneLabel("Stream 3", null) == "Stream 3"
               && MainViewModel.LaneLabel("Stream 3", " stream 3 ") == "Stream 3",
            "a default Stream N lane takes the stream's title in brackets; a renamed lane, a made-up or missing title leave the lane's name alone");

        // An OBS recording's third stream (titled MIC when unpacked) on its default lane under the video's track. Both clips carry their
        // probed size and length, so installing them never probes the (absent) file again, which would take them off the timeline.
        const string path = @"D:\Recordings\2026-11-24_10-13-01.mkv";
        var vm = Fresh();
        var video = new TimelineTrackModel { Kind = TimelineTrackKind.Video };
        var picture = new TimelineClip
        {
            ContentKind = LayerKind.VideoFile, SourcePath = path, Start = 0, End = 10, SourceDuration = 10, AudioStreamIndex = -1,
            State = new LayerState { Kind = LayerKind.VideoFile, Name = "2026-11-24_10-13-01.mkv", ImageWidth = 1920, ImageHeight = 1080 },
        };
        video.Clips.Add(picture);
        var lane = new TimelineTrackModel { Kind = TimelineTrackKind.Audio, Name = "Stream 3", ParentTrackId = video.Id, StreamOrdinal = 2 };
        lane.Clips.Add(new TimelineClip
        {
            ContentKind = LayerKind.Audio, SourcePath = path, Start = 0, End = 10, SourceDuration = 10, AudioStreamIndex = 2, ParentClipId = picture.Id,
            State = new LayerState { Kind = LayerKind.Audio, Name = "MIC" },
        });
        vm.InstallDocument(new TimelineDocument { Width = 1920, Height = 1080, NaturalWidth = 1920, NaturalHeight = 1080, FrameRate = FrameRate.Fps30, Tracks = [video, lane] });

        var source = new CaptionSource(CaptionSourceKind.Clip, path, 2);
        var named = vm.DescribeCaptionSource(source);
        expect(named == "2026-11-24_10-13-01.mkv: Stream 3 (MIC)", F($"the default lane shows the stream's own title: \"{named}\""));

        var placed = vm.Document.Tracks.First(t => t.StreamOrdinal == 2);
        placed.Name = "Commentary";
        var renamed = vm.DescribeCaptionSource(source);
        expect(renamed == "2026-11-24_10-13-01.mkv: Commentary", F($"a lane the user renamed keeps that name: \"{renamed}\""));

        placed.Name = "Stream 3";
        placed.Clips[0].State.Name = "Track 3";
        var untitled = vm.DescribeCaptionSource(source);
        expect(untitled == "2026-11-24_10-13-01.mkv: Stream 3", F($"an untitled stream (no probe of the file) shows the lane alone: \"{untitled}\""));

        var app = XDocument.Load(Src("App.xaml"));
        var combo = app.Descendants().FirstOrDefault(e => e.Name.LocalName == "ControlTemplate" && (string?)e.Attribute("TargetType") == "ComboBox");
        var selection = combo?.Descendants().FirstOrDefault(e => e.Name.LocalName == "ContentPresenter" && ((string?)e.Attribute("Content"))?.Contains("SelectionBoxItem", StringComparison.Ordinal) == true);
        var item = app.Descendants().FirstOrDefault(e => e.Name.LocalName == "ControlTemplate" && (string?)e.Attribute("TargetType") == "ComboBoxItem")
            ?.Descendants().FirstOrDefault(e => e.Name.LocalName == "ContentPresenter");
        expect((string?)selection?.Attribute("RecognizesAccessKey") == "False" && (string?)item?.Attribute("RecognizesAccessKey") == "False",
            "combo boxes show their selection and items as plain text (no access keys), so file names keep every underscore");
    }

    // ----- ui-60a4-frame-locked-drag -----

    private static void FrameLockedDrag(Action<bool, string> expect, StringBuilder text)
    {
        expect(Near(UnifiedTimelineControl.FrameLocked(123.4, 100, 30), 3700 / 30.0) && Near(UnifiedTimelineControl.FrameLocked(-1, 100, 30), 0)
               && UnifiedTimelineControl.FrameLocked(123.4, 100, 0) == 123.4 && UnifiedTimelineControl.FrameLocked(123.4, 0, 30) == 123.4
               && double.IsNaN(UnifiedTimelineControl.FrameLocked(double.NaN, 100, 30)),
            "a layout x rounds to the nearest frame at the zoom (123.4 DIP at 100 DIP/s, 30 fps: frame 37); no rate or zoom leaves it");
        var locked = UnifiedTimelineControl.FrameLocked(517.77, 96.5, 29.97);
        expect(Near(UnifiedTimelineControl.FrameLocked(locked, 96.5, 29.97), locked, 1e-9), "a frame-locked x stays where it is when locked again");

        // A move 2.5 s and 0.43 of a frame later, then an end trim 0.37 s out: on frames while the document quantizes, free otherwise.
        double Moved(bool quantizes, out double trimmedEnd)
        {
            var (surface, row, block) = Surface(quantizes);
            var scale = surface.PixelsPerSecond;
            var lane = surface.LaidLanes.First(l => Equals(l.Key, "v"));
            var middle = lane.Top + lane.Height / 2;
            double X(double seconds) => surface.HeaderWidth + seconds * scale;
            surface.PressBlockAt(row, block, new Point(X(2), middle), ModifierKeys.None);
            surface.MoveBlockDrag(new Point(X(2 + 2.5 + 0.43 / 30), middle));
            var left = block.Left / scale;
            surface.ReleaseBlockDrag();

            (surface, row, block) = Surface(quantizes);
            surface.PressBlockAt(row, block, new Point(X(3) - 1, middle), ModifierKeys.None);
            surface.MoveBlockDrag(new Point(X(3) - 1 + 0.37 * scale, middle));
            trimmedEnd = (block.Left + block.Width) / scale;
            surface.ReleaseBlockDrag();
            return left;
        }

        var left = Moved(true, out var end);
        var freeLeft = Moved(false, out var freeEnd);
        text.Append(F($"  quantized: moved to frame {left * 30:0.######}, end trimmed to frame {end * 30:0.######}\n"));
        expect(Near(left * 30, Math.Round(left * 30), 1e-6) && Near(left, 3.5, 1e-6), "the moved clip's live start is on a whole frame (3.5 s, not 3.514 s)");
        expect(Near(end * 30, Math.Round(end * 30), 1e-6) && Near(end, 3 + 11 / 30.0, 1e-6), "the trimmed end is on a whole frame as it is dragged");
        expect(!Near(freeLeft * 30, Math.Round(freeLeft * 30), 1e-3) && !Near(freeEnd * 30, Math.Round(freeEnd * 30), 1e-3),
            "a document that keeps free times drags between frames, as before");
    }

    // A 1200 x 300 timeline showing 10 s, at 30 fps, with one draggable, trimmable 2 s clip from 1 s.
    private static (UnifiedTimelineControl Surface, TimelineRow Row, TimelineBlock Block) Surface(bool quantizes)
    {
        var surface = new UnifiedTimelineControl { FrameRate = () => 30, QuantizesToFrames = () => quantizes };
        surface.Measure(new Size(1200, 300));
        surface.Arrange(new Rect(0, 0, 1200, 300));
        surface.SetView(0, 10, 10);
        var scale = surface.PixelsPerSecond;
        var row = new TimelineRow { Key = "v", Data = "v", Name = "v", Kind = TimelineRowKind.Video, Height = 56 };
        var block = new TimelineBlock
        {
            Left = 1 * scale, Width = 2 * scale, Name = "", Clip = "clip", Fill = Brushes.SteelBlue, Family = new BlockFamily("clip", null, false, BlockEdges.None),
            CanDrag = () => true, Commit = (_, _) => { }, Resizable = true, Edit = _ => { },
        };
        row.Blocks.Add(block);
        surface.SetRows([row]);
        surface.UpdateLayout();
        return (surface, row, block);
    }

    // ----- ui-60a4-loopback-auto-preset -----

    private static void LoopbackAutoPreset(Action<bool, string> expect)
    {
        expect(LoopbackPreviewController.PreviewPresetFor("copy", 1080, 1920) == LoopbackPreviewController.PortraitPreset
               && LoopbackPreviewController.PreviewPresetFor("copy", 1920, 1080) == LoopbackPreviewController.LandscapePreset
               && LoopbackPreviewController.PreviewPresetFor("", 1920, 1080) == LoopbackPreviewController.LandscapePreset
               && LoopbackPreviewController.PreviewPresetFor(null, 0, 0) == LoopbackPreviewController.LandscapePreset,
            "over a stream copy (or no encoder): a portrait Sequence gets the vertical preset, any other YouTube 1080p60");
        expect(LoopbackPreviewController.PreviewPresetFor("libx264", 1080, 1920) is null && LoopbackPreviewController.PreviewPresetFor("prores_ks", 1920, 1080) is null
               && LoopbackPreviewController.PreviewPresetFor("hevc_nvenc", 1920, 1080) is null,
            "an export that names an encoder keeps its settings (an editing codec too)");

        var portrait = ExportPresetCatalog.BuiltIns.FirstOrDefault(p => p.Name == LoopbackPreviewController.PortraitPreset);
        var landscape = ExportPresetCatalog.BuiltIns.FirstOrDefault(p => p.Name == LoopbackPreviewController.LandscapePreset);
        expect(portrait is { UseVerticalResolution: true, OutputWidth: "1080", OutputHeight: "1920" } && landscape is { OutputHeight: "1080" },
            F($"both are built-in Export Presets: \"{LoopbackPreviewController.PortraitPreset}\" (9:16, 1080 x 1920) and \"{LoopbackPreviewController.LandscapePreset}\""));
        var settings = ExportLoopbackSettings.From(landscape?.VideoEncoder ?? "", false, false, 12000, 23, "", 60, out _);
        expect(settings is not null, "the preset's encoder has a loopback to preview it with");

        var source = File.ReadAllText(Src("Shell", "LoopbackPreviewController.cs"));
        expect(source.Contains("private const int LoopbackSettingsGatherMs = 150;", StringComparison.Ordinal)
               && SourceProbe.InOrder(SourceProbe.Member(source, "private void ApplyLoopback("), "CurrentLoopbackSettings(out _loopbackWhyNot);", "ApplyPreviewPreset()", "gpu?.SetLoopback(_loopbackSettings);"),
            "settings gather for 150 ms (a slider drag sends one change), and switching on reads the settings again after the preset, before the engine gets them");
    }

    // ----- ui-60a4-slice-ribbon-inline -----

    private static void SliceRibbonInline(Action<bool, string> expect)
    {
        expect(SlicePreviewPlanner.CellHeightFor(40, 500) == 72 && SlicePreviewPlanner.CellHeightFor(120, 500) == 120 && SlicePreviewPlanner.CellHeightFor(300, 200) == 200
               && SlicePreviewPlanner.CellHeightFor(double.NaN, 500) == 72 && SlicePreviewPlanner.CellHeightFor(40, 50) == 72,
            "cells are max(track height, 72 DIP), held to the tracks' room when it holds 72 DIP");
        expect(SlicePreviewPlanner.ShortSideFor(128, 72, 1.5) == 108 && SlicePreviewPlanner.ShortSideFor(40.5, 72, 2) == 81 && SlicePreviewPlanner.ShortSideFor(2000, 2000, 2) == 256
               && SlicePreviewPlanner.ShortSideFor(4, 4, 1) == 16 && SlicePreviewPlanner.ShortSideFor(128, 72, double.NaN) == 72,
            "thumbnails are asked for at the cells' shorter side in device pixels (a portrait cell's width), 16-256 px");
        expect(SlicePreviewRibbon.HeightFor(72) == 92 && SlicePreviewRibbon.CellsTop == 17, "the strip is its cells plus 20 DIP: a 14 DIP readout row and 3 DIP padding");
        expect(SlicePreviewPlanner.TopFor(100, 120, 120, 600) == 83 && SlicePreviewPlanner.TopFor(100, 40, 72, 600) == 67 && SlicePreviewPlanner.TopFor(0, 40, 72, 600) == 0
               && SlicePreviewPlanner.TopFor(580, 40, 72, 600) == 508 && SlicePreviewPlanner.TopFor(null, 40, 72, 600) == 0 && SlicePreviewPlanner.TopFor(100, 40, 72, 50) == 0,
            "its cells centre on the clip's lane, kept inside the tracks; with no lane laid (or no room) it sits at the top");

        var ribbon = new SlicePreviewRibbon();
        ribbon.Present(7, 128, 120, SlicePreviewFrameSpacing.OfFrames(1, 30));
        expect(ribbon.CellHeight == 120 && ribbon.RibbonHeight == 140 && Near(ribbon.RibbonWidth, 7 * 128 + 6) && ribbon.ClipToBounds && !ribbon.IsHitTestVisible,
            "the ribbon lays out cells of the asked height, clipped to the tracks and never hit-testable");

        var pane = XDocument.Load(Src("Views", "UnifiedTimelinePane.xaml"));
        var element = Named(pane, "SliceRibbon");
        var surface = Named(pane, "Surface");
        expect(element is not null && (string?)element.Attribute("Grid.Row") == "1" && element.Parent?.Name.LocalName == "Grid" && ReferenceEquals(element.Parent, surface?.Parent)
               && element.Attribute("Height") is null,
            "in the pane it overlays the tracks (the tracks' grid cell), no longer a fixed 60 DIP strip floating above the ruler");

        // The lane of a clip as laid: its top under the vertical scroll, and its height.
        var (timeline, row, _) = Surface(true);
        var id = Guid.NewGuid();
        row.Blocks.Add(new TimelineBlock { Left = 400, Width = 100, Name = "", Clip = new Layer { ClipId = id }, Fill = Brushes.SteelBlue });
        timeline.SetRows([row]);
        timeline.UpdateLayout();
        var laid = timeline.LaidLanes.First(l => Equals(l.Key, "v"));
        var bounds = timeline.ClipLaneBounds(id);
        expect(bounds is { } b && Near(b.Top, laid.Top - timeline.VerticalOffset) && Near(b.Height, laid.Height) && timeline.ClipLaneBounds(Guid.NewGuid()) is null,
            "the tracks report the lane showing a clip (top and height as laid), and none for a clip they do not show");
    }
}
