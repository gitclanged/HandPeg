using System.Globalization;
using HandPegApp;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using HandPegApp.Services.Gpu;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 5.7.2 verification beside the Wave 0 contract (WaveContract5_7_2Tests: the clamp rule, deep moves held at half the shorter clip,
/// edge-trim-to-crossfade, fade absorption): a move whose span meets two neighbours is refused whole, and the picture side of a same-track
/// crossfade runs its whole length. The incoming clip comes in by its own style (a wipe here) over the outgoing one, which stays fully
/// opaque underneath, holding its file's last frame where the file ends first, never dipping to black; the sound crossfade is as before.
/// The GPU scene is read where the preview and the export both read it (one lowering, one plan).
/// </summary>
public static class Crossfade572Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("crossfade-572-two-neighbours", "# A move whose span meets two neighbours is refused whole: it never abuts the first and lands clear of both.", TwoNeighbours);
        yield return GoldenKit.Case("crossfade-572-wipe-full-span", "# A 2 s wipe crossfade whose outgoing file ends at the cut: the wipe runs all 2 s over the outgoing clip's held last frame, opaque; the sounds cross as before.", WipeFullSpan);
        yield return GoldenKit.Case("crossfade-572-dip-held", "# Neither file has media past the cut: no dip to black; the incoming wipes in over the outgoing's held last frame; only the sounds dip.", DipHeld);
        yield return GoldenKit.Case("crossfade-572-parity", "# Preview and export read one lowering: the GPU scene's stack and the sound program's sounds are the same lists.", Parity);
    }

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;

    // ----- crossfade-572-two-neighbours -----

    private static void TwoNeighbours(Action<bool, string> expect)
    {
        var doc = new TimelineDocument { FrameRate = FrameRate.Fps30 };
        TimelineTrackModel track;
        TimelineClip first, second, moving;
        using (var tx = doc.BeginTransaction("Set up"))
        {
            track = tx.InsertTrack(0, TimelineTrackKind.Video);
            first = tx.PlaceClip(track, DogfoodTests.FileClip("D:/media/first.mkv", 10, 14), allowCrossfadeOverlap: false);
            second = tx.PlaceClip(track, DogfoodTests.FileClip("D:/media/second.mkv", 15, 19), allowCrossfadeOverlap: false);
            moving = tx.PlaceClip(track, DogfoodTests.FileClip("D:/media/moving.mkv", 30, 37), allowCrossfadeOverlap: false);
            tx.Commit();
        }

        var refused = false;
        using (var tx = doc.BeginTransaction("Over two"))
        {
            try
            {
                tx.MoveClip(moving, track, 9);
            }
            catch (TimelineEditException)
            {
                refused = true;
            }

            tx.Commit();
        }

        expect(refused && Near(moving.Start, 30) && Near(moving.End, 37) && moving.TransitionIn == 0 && first.TransitionIn == 0 && second.TransitionIn == 0,
            "a 7 s clip dropped at 9 s (over 10-14 s and 15-19 s): refused, not abutted before the first at 3-10 s");

        using (var tx = doc.BeginTransaction("Over one"))
        {
            tx.MoveClip(moving, track, 18);
            tx.Commit();
        }

        expect(Near(moving.Start, 19) && Near(moving.TransitionIn, 1), F($"dropped at 18 s, over the second alone: abuts at {moving.Start:0.00} s with a {moving.TransitionIn:0.00} s crossfade"));
    }

    // ----- Two clips on one video track crossfading at 4 s -----

    private static SequenceExportState State(TimelineDocument document) => new()
    {
        Timeline = document,
        SourceFrameRate = 30,
        RequestedSize = (1920, 1080),
        OutputSize = (1920, 1080),
        CaptionLayer = Layer.FromState(new LayerState { Kind = LayerKind.Captions, Name = "Subtitles", SizeWidth = 0.9, SizeHeight = 0.2 }, 1920, 1080, 1920, 1080),
    };

    /// <summary>
    /// Outgoing A (0-4 s, its file ending at its end: no tail) and incoming B (4-8 s, from <paramref name="incomingOffset"/> of its file:
    /// that much head) with a 2 s wipe-left crossfade, both with sound.
    /// </summary>
    private static (TimelineDocument Doc, TimelineClip A, TimelineClip B) Cut(double incomingOffset)
    {
        var a = DogfoodTests.FileClip("D:/media/outgoing.mkv", 0, 4, 6);
        a.SourceDuration = 10;
        var b = DogfoodTests.FileClip("D:/media/incoming.mkv", 4, 8, incomingOffset);
        (a.AudioStreamIndex, b.AudioStreamIndex) = (0, 0);
        (b.TransitionIn, b.FadeInStyle) = (2, TransitionStyle.WipeLeft);
        var track = new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 1 };
        track.Clips.AddRange([a, b]);
        var doc = new TimelineDocument { Width = 1920, Height = 1080, NaturalWidth = 1920, NaturalHeight = 1080, FrameRate = FrameRate.Fps30 };
        doc.Tracks.Add(track);
        return (doc, a, b);
    }

    /// <summary>The file pictures the GPU scene draws at <paramref name="t"/>, bottom first: clip key, file seconds and opacity.</summary>
    private static List<(long Clip, double Media, float Opacity)> Drawn(GpuScenePlan plan, double t)
    {
        var header = default(FrameSceneHeader);
        var layers = new GpuLayerDescriptor[CompositorProtocol.MaxLayers];
        var count = plan.Evaluate(t, ref header, layers);
        var drawn = new List<(long, double, float)>();
        for (var i = 0; i < count; i++)
        {
            if (layers[i].SourceKind == (int)GpuSourceKind.Media)
                drawn.Add((layers[i].ClipKey, layers[i].MediaSeconds, layers[i].Opacity));
        }

        return drawn;
    }

    private static Layer Picture(GpuSceneLowering low, TimelineClip clip) => low.Stack.Single(l => l.ClipId == clip.Id);

    private static Layer Sound(SequenceLowering lowering, TimelineClip clip) => lowering.LayerAudio.Single(l => l.ClipId == clip.Id);

    // ----- crossfade-572-wipe-full-span -----

    private static void WipeFullSpan(Action<bool, string> expect)
    {
        var (doc, a, b) = Cut(incomingOffset: 10);
        var state = State(doc);
        var low = TimelineLowering.LowerForGpu(state);
        var (pictureA, pictureB) = (Picture(low, a), Picture(low, b));
        expect(Near(pictureB.StartTime, 3) && Near(pictureB.FadeInSeconds, 2) && pictureB.FadeInStyle == TransitionStyle.WipeLeft,
            F($"B's picture starts {pictureB.StartTime:0.00} s (its 1 s half from its head) and wipes in over all {pictureB.FadeInSeconds:0.00} s"));
        expect(Near(pictureA.StartTime + pictureA.Duration, 5) && pictureA.PictureFadeOutOff && low.HeldTails.Contains(pictureA),
            F($"A's picture runs on to {pictureA.StartTime + pictureA.Duration:0.00} s, the wipe's end, without fading, held past its file's end"));

        var lowering = TimelineLowering.Lowering(state);
        var (soundA, soundB) = (Sound(lowering, a), Sound(lowering, b));
        expect(Near(soundA.StartTime + soundA.Duration, 4) && Near(soundA.FadeOutSeconds, 1) && Near(soundB.StartTime, 3) && Near(soundB.FadeInSeconds, 1),
            "the sounds cross over the 1 s both files have (3-4 s), as before: A's sound ends with its file");

        using var broker = new GpuResourceBroker(null, bakeOnCallingThread: true);
        var plan = GpuScenePlan.Create(state, broker);
        var (keyA, keyB) = (GpuHash.Of(a.Id), GpuHash.Of(b.Id));
        var mid = Drawn(plan, 4.5);
        expect(mid.Count == 2 && mid[0].Clip == keyA && mid[1].Clip == keyB, "at 4.5 s (past A's file, mid-wipe): A drawn under B");
        expect(mid.Count == 2 && Math.Abs(mid[0].Media - (10 - GpuScenePlan.RampEofHold)) < 1e-6 && Math.Abs(mid[0].Opacity - 1) < 1e-6,
            "A shows its file's last frame, fully opaque: nothing black shows through the wipe");
        var early = Drawn(plan, 3.5);
        expect(early.Count == 2 && early[0].Clip == keyA && Math.Abs(early[0].Opacity - 1) < 1e-6, "at 3.5 s A plays on, opaque, under the wipe");
        var after = Drawn(plan, 5.2);
        expect(after.Count == 1 && after[0].Clip == keyB, "at 5.2 s, the wipe done: B alone");
    }

    // ----- crossfade-572-dip-held -----

    private static void DipHeld(Action<bool, string> expect)
    {
        var (doc, a, b) = Cut(incomingOffset: 0);
        var state = State(doc);
        var low = TimelineLowering.LowerForGpu(state);
        var (pictureA, pictureB) = (Picture(low, a), Picture(low, b));
        expect(Near(pictureB.StartTime, 4) && Near(pictureB.FadeInSeconds, 2) && Near(pictureA.StartTime + pictureA.Duration, 6) && pictureA.PictureFadeOutOff
               && low.HeldTails.Contains(pictureA),
            "no media past the cut: B wipes in over 4-6 s, A held under it to 6 s, no fade out");

        var lowering = TimelineLowering.Lowering(state);
        var (soundA, soundB) = (Sound(lowering, a), Sound(lowering, b));
        expect(Near(soundA.StartTime + soundA.Duration, 4) && Near(soundA.FadeOutSeconds, 1) && Near(soundB.StartTime, 4) && Near(soundB.FadeInSeconds, 1),
            "the sounds dip as before: A's fades out over 3-4 s, B's in over 4-5 s");

        using var broker = new GpuResourceBroker(null, bakeOnCallingThread: true);
        var plan = GpuScenePlan.Create(state, broker);
        var (keyA, keyB) = (GpuHash.Of(a.Id), GpuHash.Of(b.Id));
        var before = Drawn(plan, 3.5);
        expect(before.Count == 1 && before[0].Clip == keyA && Math.Abs(before[0].Opacity - 1) < 1e-6, "at 3.5 s A is fully opaque: its picture no longer dips");
        var mid = Drawn(plan, 5);
        expect(mid.Count == 2 && mid[0].Clip == keyA && mid[1].Clip == keyB && Math.Abs(mid[0].Media - (10 - GpuScenePlan.RampEofHold)) < 1e-6
               && Math.Abs(mid[0].Opacity - 1) < 1e-6,
            "at 5 s, mid-wipe: A's last frame held, opaque, under B");
    }

    // ----- crossfade-572-parity -----

    private static void Parity(Action<bool, string> expect)
    {
        var (doc, a, _) = Cut(incomingOffset: 10);
        var state = State(doc);
        var gpu = TimelineLowering.LowerForGpu(state);
        var shared = TimelineLowering.Lowering(state);
        expect(ReferenceEquals(gpu.Stack, shared.Stack), "the GPU scene (preview and export alike) draws the very stack the lowering made");
        expect(shared.LayerAudio.Count == 2 && !shared.LayerAudio.Contains(Picture(gpu, a)),
            "the sound program reads the same lowering's sounds; A's is its own copy, so the held picture never stretches its sound");

        using var broker = new GpuResourceBroker(null, bakeOnCallingThread: true);
        var (first, second) = (Drawn(GpuScenePlan.Create(state, broker), 4.5), Drawn(GpuScenePlan.Create(state, broker), 4.5));
        expect(first.SequenceEqual(second), "two plans of one state (the preview's and an export's) draw the same at 4.5 s");
    }
}
