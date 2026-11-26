using System.Globalization;
using System.Windows;
using System.Windows.Input;
using HandPegApp;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.ViewModels;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 5.7.2 Wave 0 executable contract, drag-to-crossfade polish and fade-effect unification: one clamp rule (DragCrossfade) for the
/// live X-curve and the landed edit, so a move over one neighbour by a frame or more abuts it with the overlap held to LongestCrossfade
/// and half the shorter clip (never refused for depth; a third clip or no room still refuses); an edge trimmed across a gap past a
/// neighbour's facing edge abuts it and crossfades the same way; and every crossfade made takes over the facing fades (style kept or
/// promoted, both fades cleared) in one Undo step. Cases marked "Wave 1" read wiring in files Wave 0 does not own and stay red until it lands.
/// </summary>
public static class WaveContract5_7_2Tests
{
    private const string Second = "D:/media/second.mkv", Other = "D:/media/other.mkv";

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("wave-contract-5-7-2-clamp-rule", "# The drag-crossfade rule: the overlap held to LongestCrossfade and half the shorter clip, 0 under a frame; the fade style a crossfade takes over.", ClampRule);
        yield return GoldenKit.Case("wave-contract-5-7-2-move-clamp", "# A move deeper than 2 s over one neighbour abuts it with the held crossfade; a third clip in the way still refuses, unchanged.", MoveClamp);
        yield return GoldenKit.Case("wave-contract-5-7-2-live-move-clamp", "# The live X-curve shows the held crossfade (not none) past 2 s, its box from the moving edge; none when the landing meets a third block.", LiveMoveClamp);
        yield return GoldenKit.Case("wave-contract-5-7-2-trim-to-crossfade", "# An end or start trimmed across the gap past a neighbour's edge abuts it and crossfades by the held overlap; short of it, a plain trim.", TrimToCrossfade);
        yield return GoldenKit.Case("wave-contract-5-7-2-live-trim-crossfade", "# A plain trim faces its neighbour across the gap (reach to its far edge) and shows the live X-curve past its edge (Wave 1 clamp).", LiveTrimCrossfade);
        yield return GoldenKit.Case("wave-contract-5-7-2-fade-absorption", "# A crossfade made (SetCrossfade, drag-over, edge trim) takes over the facing fades: style kept or promoted, both fades 0, one Undo step.", FadeAbsorption);
    }

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;

    private static bool Spans(TimelineClip clip, double start, double end) => Near(clip.Start, start) && Near(clip.End, end);

    // ----- wave-contract-5-7-2-clamp-rule -----

    private static void ClampRule(Action<bool, string> expect)
    {
        const double Frame = 1 / 30.0;
        expect(Near(DragCrossfade.Clamped(0.5, 4, 4, Frame), 0.5), "0.5 s over a 4 s neighbour: the overlap itself (0.50 s)");
        expect(Near(DragCrossfade.Clamped(2.5, 4, 4, Frame), 2), "2.5 s over (past the old 2 s refusal): held to half the shorter clip (2.00 s)");
        expect(Near(DragCrossfade.Clamped(3.5, 6, 3, Frame), 1.5), "3.5 s between 6 s and 3 s clips: half the shorter (1.50 s)");
        expect(Near(DragCrossfade.Clamped(15, 40, 40, Frame), TimelineDocument.LongestCrossfade), "15 s between 40 s clips: LongestCrossfade (10 s)");
        expect(DragCrossfade.Clamped(Frame / 2, 4, 4, Frame) == 0 && Near(DragCrossfade.Clamped(Frame, 4, 4, Frame), Frame), "under a frame: none; one frame: one frame");
        expect(DragCrossfade.Clamped(double.NaN, 4, 4, Frame) == 0 && DragCrossfade.Clamped(1, double.PositiveInfinity, 4, Frame) == 0 && DragCrossfade.Clamped(-1, 4, 4, Frame) == 0,
            "a value that is not finite, or no overlap: none");
        expect(Near(DragCrossfade.Longest(3, 8), 1.5) && Near(DragCrossfade.Longest(100, 100), 10), "Longest: half the shorter clip, at most 10 s");
        expect(DragCrossfade.LandsAfter(1.9, 0) && !DragCrossfade.LandsAfter(0, 1.9), "a moved clip whose start is the later lands after its neighbour, else before");
        expect(DragCrossfade.AbsorbedStyle(TransitionStyle.WipeLeft, TransitionStyle.Dissolve) == TransitionStyle.WipeLeft,
            "the incoming clip has the default style: the outgoing fade-out's wipe is promoted");
        expect(DragCrossfade.AbsorbedStyle(TransitionStyle.WipeLeft, TransitionStyle.SlideUp) == TransitionStyle.SlideUp,
            "the incoming clip has a style of its own: it is kept");
        expect(DragCrossfade.AbsorbedStyle(TransitionStyle.Dissolve, TransitionStyle.Dissolve) == TransitionStyle.Dissolve, "neither has one: a dissolve");
    }

    // ----- wave-contract-5-7-2-move-clamp -----

    /// <summary>A document at 30 fps with one video track holding these clips, placed as they are.</summary>
    private static (TimelineDocument Doc, TimelineTrackModel Track) Placed(params TimelineClip[] clips)
    {
        var doc = new TimelineDocument { FrameRate = FrameRate.Fps30 };
        using var tx = doc.BeginTransaction("Set up");
        var track = tx.InsertTrack(0, TimelineTrackKind.Video);
        foreach (var clip in clips)
            tx.PlaceClip(track, clip, allowCrossfadeOverlap: false);
        tx.Commit();
        return (doc, track);
    }

    private static bool Refused(Action edit)
    {
        try
        {
            edit();
            return false;
        }
        catch (TimelineEditException)
        {
            return true;
        }
    }

    private static void MoveClamp(Action<bool, string> expect)
    {
        var (a, b) = (DogfoodTests.FileClip(Second, 0, 4), DogfoodTests.FileClip(Other, 5, 9, 10));
        var (doc, track) = Placed(a, b);
        using (var tx = doc.BeginTransaction("Deep move"))
        {
            var refused = Refused(() => tx.MoveClip(b, track, 1.5));
            tx.Commit();
            expect(!refused && Spans(b, 4, 8) && Near(b.TransitionIn, 2),
                F($"B moved 2.5 s over A (4 s each): not refused; it abuts at {b.Start:0.00}-{b.End:0.00} s with a {b.TransitionIn:0.00} s crossfade (half the shorter)"));
        }

        expect(doc.FindProblems().Count == 0, "the document has no problem after it");

        var (c, d) = (DogfoodTests.FileClip(Second, 0, 30), DogfoodTests.FileClip(Other, 40, 70, 0));
        (doc, track) = Placed(c, d);
        using (var tx = doc.BeginTransaction("Very deep move"))
        {
            tx.MoveClip(d, track, 15);
            tx.Commit();
        }
        expect(Spans(d, 30, 60) && Near(d.TransitionIn, TimelineDocument.LongestCrossfade), F($"30 s clips overlapped by 15 s: a {d.TransitionIn:0.00} s crossfade (LongestCrossfade)"));

        // A third clip in the way: abutting A would run onto C, so the move is refused and changes nothing.
        var (e, f, g) = (DogfoodTests.FileClip(Second, 0, 4), DogfoodTests.FileClip(Other, 12, 15, 0), DogfoodTests.FileClip(Second, 6.5, 10, 20));
        (doc, track) = Placed(e, g, f);
        using (var tx = doc.BeginTransaction("Into a third"))
        {
            var refused = Refused(() => tx.MoveClip(f, track, 3.5));
            tx.Commit();
            expect(refused && Spans(f, 12, 15) && f.TransitionIn == 0 && Spans(g, 6.5, 10),
                "3 s clip dropped 0.5 s over A, put against A it would run onto C (6.5 s): refused, nothing changed");
        }

        // The view model's move commit lands the same way.
        var vm = DogfoodTests.Open(DogfoodTests.Lane(DogfoodTests.FileClip(Second, 10, 14, 0), DogfoodTests.FileClip(Other, 15, 19, 5)));
        var lane = vm.Document.Tracks[1];
        vm.CommitClipMove(vm.ViewOf(lane.Clips[1])!, 11.5, 4);
        lane = vm.Document.Tracks[1];
        expect(lane.Clips.Count == 2 && Spans(lane.Clips[1], 14, 18) && Near(lane.Clips[1].TransitionIn, 2),
            F($"CommitClipMove 2.5 s over the clip before: abuts at {lane.Clips[1].Start:0.00} s with a {lane.Clips[1].TransitionIn:0.00} s crossfade"));
    }

    // ----- The control: a surface 1000 x 400 DIPs, 10 s across, no window -----

    private static UnifiedTimelineControl Surface()
    {
        var surface = new UnifiedTimelineControl();
        surface.Measure(new Size(1000, 400));
        surface.Arrange(new Rect(0, 0, 1000, 400));
        surface.SetView(0, 10, 10);
        surface.FrameRate = () => 30;
        return surface;
    }

    private static TimelineRow Row(string key) => new() { Key = key, Data = key, Name = key, Kind = TimelineRowKind.Video, Height = 56 };

    private static double Mid(UnifiedTimelineControl surface, string key)
    {
        var lane = surface.LaidLanes.First(l => Equals(l.Key, key));
        return lane.Top + lane.Height / 2;
    }

    private static Point At(UnifiedTimelineControl surface, double seconds, double y) => new(surface.HeaderWidth + (seconds * surface.PixelsPerSecond) - surface.ViewOffsetX, y);

    private static TimelineBlock Block(double start, double seconds, string name, double scale) => new()
    {
        Left = start * scale, Width = seconds * scale, Name = name, Clip = name, CanDrag = () => true, Resizable = true, TrimmableStart = true,
        Commit = (_, _) => { }, Edit = _ => { }, CanMoveTo = (_, _) => true, MoveTo = (_, _) => { },
    };

    private static void LiveMoveClamp(Action<bool, string> expect)
    {
        var surface = Surface();
        var scale = surface.PixelsPerSecond;
        var row = Row("v");
        var (a, b) = (Block(0, 4, "A", scale), Block(5, 4, "B", scale));
        row.Blocks.AddRange([a, b]);
        surface.SetRows([row]);
        surface.UpdateLayout();
        var mid = Mid(surface, "v");

        surface.PressBlockAt(row, b, At(surface, 6, mid), ModifierKeys.None, 0);
        surface.MoveBlockDrag(At(surface, 4.5, mid), 1000, ModifierKeys.None);
        expect(surface.LiveCrossfade is { } live && Equals(live.Clip, "A") && Near(live.Seconds, 0.5), "B 0.5 s over A: a live 0.50 s crossfade (as before)");
        surface.MoveBlockDrag(At(surface, 2.9, mid), 2000, ModifierKeys.None);
        expect(surface.LiveCrossfade is { } held && Equals(held.Clip, "A") && Near(held.Seconds, 2),
            "2.1 s over A (past the old 2 s refusal): the live crossfade is held at 2.00 s, not none");
        expect(surface.LiveCrossfadeBox is { } box && Math.Abs(box.From - 1.9 * scale) < 0.01 && Math.Abs(box.To - box.From - 2 * scale) < 0.01,
            "its X-curve box is 2.00 s wide from B's leading (left) edge");
        surface.AbortDrag();

        // A third block where the landing would go: no live crossfade (release refuses it).
        var crowded = Surface();
        var row2 = Row("v");
        var (e, g, f) = (Block(0, 4, "E", scale), Block(6.5, 3.5, "G", scale), Block(10.5, 3, "F", scale));
        row2.Blocks.AddRange([e, g, f]);
        crowded.SetRows([row2]);
        crowded.UpdateLayout();
        var mid2 = Mid(crowded, "v");
        crowded.PressBlockAt(row2, f, At(crowded, 12, mid2), ModifierKeys.None, 0);
        crowded.MoveBlockDrag(At(crowded, 5, mid2), 1000, ModifierKeys.None);
        expect(crowded.LiveCrossfade is null, "F over E by 0.5 s, but put against E it would run onto G: no live crossfade");
        crowded.AbortDrag();
    }

    // ----- wave-contract-5-7-2-trim-to-crossfade -----

    private static void TrimToCrossfade(Action<bool, string> expect)
    {
        var (a, b) = (DogfoodTests.FileClip(Second, 0, 4), DogfoodTests.FileClip(Other, 5, 9, 10));
        var (doc, track) = Placed(a, b);
        using (var tx = doc.BeginTransaction("End across"))
        {
            var (delta, crossfade) = tx.TrimToCrossfade(a, 5.5, startEdge: false);
            tx.Commit();
            expect(Near(delta, 1) && Near(crossfade, 0.5) && Spans(a, 0, 5) && Near(b.TransitionIn, 0.5) && Spans(b, 5, 9),
                F($"A's end trimmed to 5.5 s, 0.5 s past B's start: A runs to {a.End:0.00} s and B crossfades {b.TransitionIn:0.00} s"));
        }

        (a, b) = (DogfoodTests.FileClip(Second, 0, 4), DogfoodTests.FileClip(Other, 5, 9, 10));
        (doc, track) = Placed(a, b);
        using (var tx = doc.BeginTransaction("Start across"))
        {
            var (_, crossfade) = tx.TrimToCrossfade(b, 3, startEdge: true);
            tx.Commit();
            expect(Near(crossfade, 1) && Spans(b, 4, 9) && Near(b.MediaOffset, 9) && Near(b.TransitionIn, 1),
                F($"B's start trimmed to 3 s, 1 s past A's end: B runs from {b.Start:0.00} s (its file from {b.MediaOffset:0.00} s) with a {b.TransitionIn:0.00} s crossfade"));
        }

        (a, b) = (DogfoodTests.FileClip(Second, 0, 4), DogfoodTests.FileClip(Other, 5, 9, 10));
        (doc, track) = Placed(a, b);
        using (var tx = doc.BeginTransaction("Deep end"))
        {
            tx.TrimToCrossfade(a, 20, startEdge: false);
            tx.Commit();
        }
        expect(Spans(a, 0, 5) && Near(b.TransitionIn, 2), F($"A's end taken past all of B: abuts, held at {b.TransitionIn:0.00} s (half of B's 4 s)"));

        (a, b) = (DogfoodTests.FileClip(Second, 0, 4), DogfoodTests.FileClip(Other, 5, 9, 10));
        (doc, track) = Placed(a, b);
        using (var tx = doc.BeginTransaction("Short of it"))
        {
            var (_, crossfade) = tx.TrimToCrossfade(a, 4.5, startEdge: false);
            tx.Commit();
            expect(crossfade == 0 && Spans(a, 0, 4.5) && b.TransitionIn == 0, "A's end trimmed to 4.5 s, short of B: a plain trim, no crossfade");
        }

        // A file that cannot reach the neighbour: a plain trim as far as it goes.
        var shortFile = DogfoodTests.FileClip(Second, 0, 4);
        shortFile.SourceDuration = 4.5;
        (doc, track) = Placed(shortFile, DogfoodTests.FileClip(Other, 5, 9, 10));
        using (var tx = doc.BeginTransaction("No handle"))
        {
            var (_, crossfade) = tx.TrimToCrossfade(shortFile, 6, startEdge: false);
            tx.Commit();
            expect(crossfade == 0 && Spans(shortFile, 0, 4.5) && track.Clips[1].TransitionIn == 0, "A's file ends at 4.5 s: it stops there, no crossfade");
        }

        // The view model: an end-trim commit and a plain start trim cross the gap the same way.
        var vm = DogfoodTests.Open(DogfoodTests.Lane(DogfoodTests.FileClip(Second, 10, 14, 0), DogfoodTests.FileClip(Other, 15, 19, 10)));
        vm.CommitClipMove(vm.ViewOf(vm.Document.Tracks[1].Clips[0])!, 10, 5.5);
        var lane = vm.Document.Tracks[1];
        expect(Spans(lane.Clips[0], 10, 15) && Near(lane.Clips[1].TransitionIn, 0.5), F($"CommitClipMove's end trim 0.5 s past the next clip: abuts, {lane.Clips[1].TransitionIn:0.00} s crossfade"));

        vm = DogfoodTests.Open(DogfoodTests.Lane(DogfoodTests.FileClip(Second, 10, 14, 0), DogfoodTests.FileClip(Other, 15, 19, 10)));
        vm.TrimClipStart(vm.ViewOf(vm.Document.Tracks[1].Clips[1])!, 13, ripple: false);
        lane = vm.Document.Tracks[1];
        expect(Spans(lane.Clips[1], 14, 19) && Near(lane.Clips[1].TransitionIn, 1), F($"TrimClipStart 1 s past the clip before: abuts, {lane.Clips[1].TransitionIn:0.00} s crossfade"));
    }

    // ----- wave-contract-5-7-2-live-trim-crossfade -----

    private static void LiveTrimCrossfade(Action<bool, string> expect)
    {
        var surface = Surface();
        var scale = surface.PixelsPerSecond;
        var row = Row("v");
        var (a, b) = (Block(0, 4, "A", scale), Block(5, 4, "B", scale));
        row.Blocks.AddRange([a, b]);
        surface.SetRows([row]);
        surface.UpdateLayout();
        var mid = Mid(surface, "v");

        surface.PressBlockAt(row, a, At(surface, 4 - 0.02, mid), ModifierKeys.None, 0);
        surface.MoveBlockDrag(At(surface, 5.5 - 0.02, mid), 1000, ModifierKeys.None);
        expect(surface.LiveTrimReach is { } reach && Equals(reach.Clip, "B") && Math.Abs(reach.Limit - 9 * scale) < 0.01,
            "A's end in a trim: it faces B across the gap, reaching to B's far edge (9 s)");
        expect(surface.LiveCrossfade is { } live && Equals(live.Clip, "B") && Near(live.Seconds, 0.5),
            "(Wave 1) A's end taken 0.5 s past B's start: a live 0.50 s crossfade with B, not stopped at B");
        surface.AbortDrag();

        surface.PressBlockAt(row, b, At(surface, 5 + 0.02, mid), ModifierKeys.None, 0);
        surface.MoveBlockDrag(At(surface, 3 + 0.02, mid), 1000, ModifierKeys.None);
        expect(surface.LiveTrimReach is { } back && Equals(back.Clip, "A") && Math.Abs(back.Limit) < 0.01, "B's start in a trim: it faces A, reaching to A's start (0 s)");
        expect(surface.LiveCrossfade is { } into && Equals(into.Clip, "A") && Near(into.Seconds, 1),
            "(Wave 1) B's start taken 1 s past A's end: a live 1.00 s crossfade with A");
        surface.AbortDrag();

        surface.PressBlockAt(row, a, At(surface, 4 - 0.02, mid), ModifierKeys.Control, 0);
        surface.MoveBlockDrag(At(surface, 4.5, mid), 1000, ModifierKeys.Control);
        expect(surface.LiveTrimReach is null && surface.LiveCrossfade is null, "a ripple trim (Ctrl) faces no neighbour: it pushes, it does not crossfade");
        surface.AbortDrag();

        // A block names its document clip through the control's resolver (a Layer in the app, a key here): A's file ends exactly at B's
        // start, so its end stops there, with no live crossfade that release could not land.
        var ends = DogfoodTests.FileClip("D:/media/ends.mkv", 0, 4);
        ends.SourceDuration = 5;
        surface.ClipOfBlock = block => Equals(block, "A") ? ends : null;
        surface.PressBlockAt(row, a, At(surface, 4 - 0.02, mid), ModifierKeys.None, 0);
        surface.MoveBlockDrag(At(surface, 5.5 - 0.02, mid), 1000, ModifierKeys.None);
        expect(surface.LiveTrimReach is { } bounded && Equals(bounded.Clip, "B") && Math.Abs(bounded.Limit - 5 * scale) < 0.01 && surface.LiveCrossfade is null,
            "A's file ends at B's start (resolved to its document clip): its end stops at 5 s, no live crossfade");
        surface.AbortDrag();
    }

    // ----- wave-contract-5-7-2-fade-absorption -----

    private static void FadeAbsorption(Action<bool, string> expect)
    {
        // SetCrossfade (Ctrl+T's path): A's wipe fade-out is promoted onto B, both fades cleared, one Undo step back.
        var outgoing = DogfoodTests.FileClip(Second, 10, 14, 0);
        (outgoing.FadeOutSeconds, outgoing.FadeOutStyle) = (1, TransitionStyle.WipeLeft);
        var incoming = DogfoodTests.FileClip(Other, 14, 18, 10);
        incoming.FadeInSeconds = 0.5;
        var vm = DogfoodTests.Open(DogfoodTests.Lane(outgoing, incoming));
        var lane = vm.Document.Tracks[1];
        vm.SetCrossfade(vm.ViewOf(lane.Clips[1])!, 1);
        lane = vm.Document.Tracks[1];
        expect(Near(lane.Clips[1].TransitionIn, 1) && lane.Clips[1].FadeInStyle == TransitionStyle.WipeLeft,
            "a 1 s crossfade into B takes A's wipe-left fade-out style (B had the default)");
        expect(lane.Clips[0].FadeOutSeconds == 0 && lane.Clips[1].FadeInSeconds == 0, "A's 1 s fade-out and B's 0.5 s fade-in are cleared: no fade beside the crossfade");
        vm.Undo();
        lane = vm.Document.Tracks[1];
        expect(lane.Clips[1].TransitionIn == 0 && Near(lane.Clips[0].FadeOutSeconds, 1) && Near(lane.Clips[1].FadeInSeconds, 0.5) && lane.Clips[1].FadeInStyle == TransitionStyle.Dissolve,
            "one Undo puts the crossfade, both fades and B's style back together");

        // B's own style is kept.
        outgoing = DogfoodTests.FileClip(Second, 10, 14, 0);
        (outgoing.FadeOutSeconds, outgoing.FadeOutStyle) = (1, TransitionStyle.WipeLeft);
        incoming = DogfoodTests.FileClip(Other, 14, 18, 10);
        (incoming.FadeInSeconds, incoming.FadeInStyle) = (0.5, TransitionStyle.SlideUp);
        vm = DogfoodTests.Open(DogfoodTests.Lane(outgoing, incoming));
        vm.SetCrossfade(vm.ViewOf(vm.Document.Tracks[1].Clips[1])!, 1);
        lane = vm.Document.Tracks[1];
        expect(lane.Clips[1].FadeInStyle == TransitionStyle.SlideUp && lane.Clips[0].FadeOutSeconds == 0 && lane.Clips[1].FadeInSeconds == 0,
            "B with a slide-up fade-in of its own keeps it for the crossfade; both fades cleared");

        // Drag-over: the move that makes the crossfade takes the fades too.
        outgoing = DogfoodTests.FileClip(Second, 10, 14, 0);
        (outgoing.FadeOutSeconds, outgoing.FadeOutStyle) = (2, TransitionStyle.ZoomWarp);
        incoming = DogfoodTests.FileClip(Other, 15, 19, 10);
        incoming.FadeInSeconds = 1;
        vm = DogfoodTests.Open(DogfoodTests.Lane(outgoing, incoming));
        vm.CommitClipMove(vm.ViewOf(vm.Document.Tracks[1].Clips[1])!, 13.5, 4);
        lane = vm.Document.Tracks[1];
        expect(Near(lane.Clips[1].TransitionIn, 0.5) && lane.Clips[1].FadeInStyle == TransitionStyle.ZoomWarp && lane.Clips[0].FadeOutSeconds == 0 && lane.Clips[1].FadeInSeconds == 0,
            "dropped 0.5 s over A: the crossfade takes A's zoom-warp style and both fades go");

        // Edge trim: the same.
        outgoing = DogfoodTests.FileClip(Second, 10, 14, 0);
        (outgoing.FadeOutSeconds, outgoing.FadeOutStyle) = (1, TransitionStyle.WipeRight);
        incoming = DogfoodTests.FileClip(Other, 15, 19, 10);
        incoming.FadeInSeconds = 1;
        vm = DogfoodTests.Open(DogfoodTests.Lane(outgoing, incoming));
        vm.CommitClipMove(vm.ViewOf(vm.Document.Tracks[1].Clips[0])!, 10, 5.5);
        lane = vm.Document.Tracks[1];
        expect(Near(lane.Clips[1].TransitionIn, 0.5) && lane.Clips[1].FadeInStyle == TransitionStyle.WipeRight && lane.Clips[0].FadeOutSeconds == 0 && lane.Clips[1].FadeInSeconds == 0,
            "A's end trimmed 0.5 s past B: the crossfade takes A's wipe-right style and both fades go");
        expect(vm.Document.FindProblems().Count == 0, "the document has no problem after it");
    }
}
