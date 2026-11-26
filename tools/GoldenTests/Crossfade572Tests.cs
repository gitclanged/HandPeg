using System.Globalization;
using HandPegApp;
using HandPegApp.Models;
using HandPegApp.Models.Effects;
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
        yield return GoldenKit.Case("crossfade-572-landing-rules", "# One frame decides at any rate; the cap is kept exactly, a rounding never passes it; a trim meets an off-frame neighbour exactly.", LandingRules);
        yield return GoldenKit.Case("crossfade-572-parity", "# Preview and export read one lowering, and a wipe on each axis through either entry renders the same pixels: A's held last frame uncovered, B revealed, never black.", Parity);
        yield return GoldenKit.Case("crossfade-572-legacy-fade", "# A saved clip with a 1 s crossfade beside a legacy 3 s own fade-in: the picture wipes over the crossfade's 1 s and A is held only to its end; the sound keeps its own fade.", LegacyFade);
        yield return GoldenKit.Case("crossfade-572-inset-upper", "# An inset upper clip fading out as B crossfades in beneath it never turns B's wipe off; B's fade-out still pairs with an upper fade-in.", InsetUpper);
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

    // ----- crossfade-572-landing-rules -----

    private static void LandingRules(Action<bool, string> expect)
    {
        expect(DragCrossfade.Reaches(1.0 / 60, 1.0 / 60) && !DragCrossfade.Reaches(0.025, 1.0 / 24),
            "one frame decides, snapping or not: 16.7 ms at 60 fps reaches, 25 ms at 24 fps does not");
        expect(Near(DragCrossfade.Landed(0.150, 1, 0.3, 1.0 / 30, onFrames: true), 0.15) && Near(DragCrossfade.Landed(0.2, 1, 0.3, 1.0 / 30, onFrames: true), 0.15)
               && Near(DragCrossfade.Landed(0.140, 1, 0.3, 1.0 / 30, onFrames: true), 4.0 / 30),
            "against a 9-frame neighbour at 30 fps: 0.150 s and deeper land exactly at half of it (0.150 s), 0.140 s on 4 frames, none past the cap");

        var a = DogfoodTests.FileClip("D:/media/a.mkv", 0, 4);
        a.SourceDuration = 60;
        var b = DogfoodTests.FileClip("D:/media/b.mkv", 5.010, 9);
        var track = new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 1 };
        track.Clips.AddRange([a, b]);
        var doc = new TimelineDocument { FrameRate = FrameRate.Fps30 };
        doc.Tracks.Add(track);
        using (var tx = doc.BeginTransaction("Trim across"))
        {
            tx.TrimToCrossfade(a, 5.5, startEdge: false);
            tx.Commit();
        }

        expect(Near(a.End, 5.010) && Near(b.Start, 5.010) && Near(b.TransitionIn, 14.0 / 30),
            "A's end trimmed to 5.5 s past B at 5.010 s (off-frame, 30 fps): it meets B exactly and B crossfades on 14 frames");

        var ends = DogfoodTests.FileClip("D:/media/ends.mkv", 0, 4);
        ends.SourceDuration = 5;
        var next = DogfoodTests.FileClip("D:/media/next.mkv", 5, 9);
        var lane = new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 1 };
        lane.Clips.AddRange([ends, next]);
        var flush = new TimelineDocument { FrameRate = FrameRate.Fps30 };
        flush.Tracks.Add(lane);
        using (var tx = flush.BeginTransaction("Trim to the file's end"))
        {
            tx.TrimToCrossfade(ends, 5.5, startEdge: false);
            tx.Commit();
        }

        expect(Near(ends.End, 5) && next.TransitionIn == 0,
            "A's file ends exactly at B's start (5 s): its end trimmed to 5.5 s meets B there, no crossfade past the file");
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

        foreach (var style in new[] { TransitionStyle.WipeLeft, TransitionStyle.WipeDown })
        {
            // A wipe on each axis through the preview's entry (GpuPreviewEngine: a preview state) and the export's (GpuExport: no preview,
            // captions as it draws them), each scene rendered from its own descriptors with A solid red and B solid blue.
            var (wiped, wa, wb) = Cut(incomingOffset: 10);
            wb.FadeInStyle = style;
            var at = State(wiped);
            using var broker = new GpuResourceBroker(null, bakeOnCallingThread: true);
            var preview = GpuScenePlan.Create(at with { IsPreview = true }, broker);
            var export = GpuScenePlan.Create(at with { IsPreview = false, AutoCaptions = false }, broker);
            var (keyA, keyB) = (GpuHash.Of(wa.Id), GpuHash.Of(wb.Id));

            var (p, e) = (Scene(preview, 4.25), Scene(export, 4.25));
            var (pp, ep) = (Rendered(p, keyA, keyB), Rendered(e, keyA, keyB));
            var wipes = p.Count == 2 && p[1].ClipKey == keyB && Packets(p[1]).Any(k => k.Slot == GpuShaderSlot.TransitionWipe);
            expect(wipes && Same(p, e) && pp.SequenceEqual(ep), $"{style} at 4.25 s: preview and export draw A under B with the same wipe, pixel for pixel");
            expect(p.Count == 2 && p[0].ClipKey == keyA && Math.Abs(p[0].MediaSeconds - (10 - GpuScenePlan.RampEofHold)) < 1e-6
                   && pp.Any(c => c == Red) && pp.Any(c => c == Blue) && pp.All(c => c.R + c.B > 0.999f && c.G == 0),
                $"{style} at 4.25 s (past A's file): the uncovered side is A's held last frame, the revealed side B, nothing black");

            var (done, doneExport) = (Rendered(Scene(preview, 5.2), keyA, keyB), Rendered(Scene(export, 5.2), keyA, keyB));
            expect(done.All(c => c == Blue) && done.SequenceEqual(doneExport), $"{style} at 5.2 s, the wipe done: B fills both renders");
        }
    }

    // ----- crossfade-572-legacy-fade -----

    private static void LegacyFade(Action<bool, string> expect)
    {
        // A project saved before fade absorption: B keeps a 3 s own fade-in beside its 1 s crossfade.
        var (saved, _, savedB) = Cut(incomingOffset: 10);
        (savedB.TransitionIn, savedB.FadeInSeconds) = (1, 3);
        var doc = ProjectStore.Deserialize(ProjectStore.Serialize(new ProjectState { Name = "legacy", Timeline = saved })).Timeline;
        var (a, b) = (doc.Tracks[0].Clips[0], doc.Tracks[0].Clips[1]);
        expect(Near(b.TransitionIn, 1) && Near(b.FadeInSeconds, 3), "the saved project loads both: a 1 s crossfade and a 3 s own fade-in");

        var state = State(doc);
        var low = TimelineLowering.LowerForGpu(state);
        var (pictureA, pictureB) = (Picture(low, a), Picture(low, b));
        expect(Near(pictureB.StartTime, 3.5) && Near(pictureB.FadeInSeconds, 1) && pictureB.FadeInStyle == TransitionStyle.WipeLeft,
            "B's picture wipes in over the crossfade's 1 s from 3.5 s, not over its 3 s own fade");
        expect(Near(pictureA.StartTime + pictureA.Duration, 4.5) && pictureA.PictureFadeOutOff && low.HeldTails.Contains(pictureA),
            "A's picture is held only to 4.5 s, the wipe's end");

        var lowering = TimelineLowering.Lowering(state);
        var (soundA, soundB) = (Sound(lowering, a), Sound(lowering, b));
        expect(Near(soundA.StartTime + soundA.Duration, 4) && Near(soundA.FadeOutSeconds, 0.5) && Near(soundB.StartTime, 3.5) && Near(soundB.FadeInSeconds, 3),
            "the sounds are as before: A's fades out over 3.5-4 s, B's keeps its own 3 s fade-in");

        using var broker = new GpuResourceBroker(null, bakeOnCallingThread: true);
        var plan = GpuScenePlan.Create(state, broker);
        var (keyA, keyB) = (GpuHash.Of(a.Id), GpuHash.Of(b.Id));
        var mid = Scene(plan, 4.25);
        expect(mid.Count == 2 && mid[0].ClipKey == keyA && mid[1].ClipKey == keyB && Packets(mid[1]).Any(k => k.Slot == GpuShaderSlot.TransitionWipe),
            "at 4.25 s, mid-wipe: A held under B's wipe");
        var done = Scene(plan, 4.6);
        expect(done.Count == 1 && done[0].ClipKey == keyB && Packets(done[0]).All(k => k.Slot != GpuShaderSlot.TransitionWipe),
            "at 4.6 s the wipe is done at the crossfade's length: B alone, whole");
    }

    // ----- crossfade-572-inset-upper -----

    private static void InsetUpper(Action<bool, string> expect)
    {
        // B wipes in over 3-5 s (Cut); above, an inset clip fades out over the same 2 s, and a clip fades in over 7-8 s as B fades out.
        var (doc, a, b) = Cut(incomingOffset: 10);
        b.FadeOutSeconds = 1;
        var inset = DogfoodTests.FileClip("D:/media/inset.mkv", 0, 5);
        (inset.FadeOutSeconds, inset.State.SizeWidth) = (2, 0.4);
        var cover = DogfoodTests.FileClip("D:/media/cover.mkv", 7, 9);
        cover.FadeInSeconds = 1;
        var upper = new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 2 };
        upper.Clips.AddRange([inset, cover]);
        doc.Tracks.Add(upper);

        var state = State(doc);
        var low = TimelineLowering.LowerForGpu(state);
        var pictureB = Picture(low, b);
        expect(Near(pictureB.StartTime, 3) && Near(pictureB.FadeInSeconds, 2) && !pictureB.PictureFadeInOff,
            "the inset's matching fade-out never turns B's 2 s wipe off: B crosses from A wherever the inset is not");
        expect(pictureB.PictureFadeOutOff, "B's fade-out still pairs with the upper fade-in over 7-8 s: B stays opaque under it");

        using var broker = new GpuResourceBroker(null, bakeOnCallingThread: true);
        var plan = GpuScenePlan.Create(state, broker);
        var (keyA, keyB) = (GpuHash.Of(a.Id), GpuHash.Of(b.Id));
        var mid = Scene(plan, 4);
        var (atA, atB) = (mid.FindIndex(l => l.ClipKey == keyA), mid.FindIndex(l => l.ClipKey == keyB));
        expect(atA >= 0 && atB > atA && Packets(mid[atB]).Any(k => k.Slot == GpuShaderSlot.TransitionWipe),
            "at 4 s, under the fading inset: B still wipes in over A, never cut in at once");
    }

    // ----- A processor render of a scene's file pictures (crossfade-572-parity) -----

    private const int RenderWidth = 160, RenderHeight = 90;

    private static readonly (float R, float G, float B) Red = (1, 0, 0), Blue = (0, 0, 1);

    /// <summary>The scene's file-picture layers at <paramref name="t"/>, bottom first, whole (transition packets included).</summary>
    private static List<GpuLayerDescriptor> Scene(GpuScenePlan plan, double t)
    {
        var header = default(FrameSceneHeader);
        var layers = new GpuLayerDescriptor[CompositorProtocol.MaxLayers];
        var count = plan.Evaluate(t, ref header, layers);
        var scene = new List<GpuLayerDescriptor>();
        for (var i = 0; i < count; i++)
        {
            if (layers[i].SourceKind == (int)GpuSourceKind.Media)
                scene.Add(layers[i]);
        }

        return scene;
    }

    private static List<GpuEffectPacket> Packets(GpuLayerDescriptor layer)
    {
        var packets = new List<GpuEffectPacket>();
        for (var k = 0; k < layer.EffectCount; k++)
            packets.Add(layer.Effects[k]);
        return packets;
    }

    private static bool Same(List<GpuLayerDescriptor> preview, List<GpuLayerDescriptor> export) =>
        preview.Count == export.Count && preview.Zip(export).All(x => x.First.ClipKey == x.Second.ClipKey && x.First.MediaSeconds == x.Second.MediaSeconds
                                                                      && x.First.Opacity == x.Second.Opacity && Packets(x.First).SequenceEqual(Packets(x.Second)));

    /// <summary>
    /// The scene composited on black on the processor: A solid red, B solid blue, each full-frame under its opacity, a dissolve's level
    /// and a wipe's coverage as SceneRenderer.SetWipe lays it (the kept side, low or high along the travel axis, grows with P0 behind a
    /// feather of 2 % of the frame).
    /// </summary>
    private static (float R, float G, float B)[] Rendered(List<GpuLayerDescriptor> scene, long keyA, long keyB)
    {
        var pixels = new (float R, float G, float B)[RenderWidth * RenderHeight];
        foreach (var layer in scene)
        {
            (float R, float G, float B) color = layer.ClipKey == keyA ? Red : layer.ClipKey == keyB ? Blue : (0f, 0f, 0f);
            var packets = Packets(layer);
            for (var y = 0; y < RenderHeight; y++)
            {
                for (var x = 0; x < RenderWidth; x++)
                {
                    var alpha = Math.Clamp(layer.Opacity, 0f, 1f) * Coverage(packets, x, y);
                    var under = pixels[y * RenderWidth + x];
                    pixels[y * RenderWidth + x] = (under.R + (color.R - under.R) * alpha, under.G + (color.G - under.G) * alpha, under.B + (color.B - under.B) * alpha);
                }
            }
        }

        return pixels;
    }

    private static float Coverage(List<GpuEffectPacket> packets, int x, int y)
    {
        var shown = 1f;
        foreach (var p in packets)
        {
            if (p.Slot == GpuShaderSlot.TransitionDissolve)
            {
                shown *= Math.Clamp(p.P0, 0f, 1f);
            }
            else if (p.Slot == GpuShaderSlot.TransitionWipe)
            {
                var keepLow = p.P4 > 0.5f ? p.P1 + p.P2 > 0 : p.P1 + p.P2 < 0;
                var (along, size) = p.P1 != 0 ? (x + 0.5f, (float)RenderWidth) : (y + 0.5f, (float)RenderHeight);
                var feather = MathF.Max(2, MathF.Round(MathF.Max(RenderWidth, RenderHeight) * 0.02f));
                shown *= Math.Clamp(((size + feather) * Math.Clamp(p.P0, 0f, 1f) - (keepLow ? along : size - along)) / feather, 0f, 1f);
            }
        }

        return shown;
    }
}
