using System.Windows;
using HandPegApp;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0B Smart Lasso, the editor's half: a segmentation mask becomes a few editable outlines (MaskStore.TraceOutlines: Marching
/// Squares between pixel centres, saddles split, holes and specks dropped, Ramer-Douglas-Peucker to about a pixel) that round-trip as a
/// drawn mask's text, and the still travels to HandPeg.AiWorker.exe as full-range BT.601 NV12 (MaskDrawWindow.Nv12Of).
/// </summary>
public static class SmartLasso60BTests
{
    private const int W = 200, H = 100;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("smart-lasso-outlines", "# Smart Lasso: Marching Squares + Ramer-Douglas-Peucker turn a mask into a few editable outlines (frame fractions).", Outlines);
    }

    private static void Outlines(Action<bool, string> expect)
    {
        var rectangle = MaskStore.TraceOutlines(Mask((x, y) => x is >= 40 and < 120 && y is >= 20 and < 70), W, H);
        expect(rectangle.Count == 1 && rectangle[0].Count is >= 4 and <= 8 && Near(Bounds(rectangle[0]), new Rect(40.0 / W, 20.0 / H, 80.0 / W, 50.0 / H))
               && Math.Abs(Area(rectangle[0]) - 4000) < 40, "a rectangle traces to one clockwise outline of a few corners on its edges (area within 1%)");

        var circle = MaskStore.TraceOutlines(Mask((x, y) => Math.Pow(x + 0.5 - 100, 2) + Math.Pow(y + 0.5 - 50, 2) <= 40 * 40), W, H);
        expect(circle.Count == 1 && circle[0].Count is >= 8 and <= 64 && Math.Abs(Area(circle[0]) / (Math.PI * 1600) - 1) < 0.06,
            "a circle keeps its area within 6% in at most 64 points");

        var pair = Mask((x, y) => (x is >= 10 and < 70 && y is >= 10 and < 90) || (x is >= 120 and < 150 && y is >= 40 and < 60));
        var both = MaskStore.TraceOutlines(pair, W, H);
        var largest = MaskStore.TraceOutlines(pair, W, H, most: 1);
        expect(both.Count == 2 && Area(both[0]) > Area(both[1]) && Bounds(both[0]).Left < 0.1 && largest.Count == 1 && Near(Bounds(largest[0]), Bounds(both[0])),
            "two shapes: two outlines, the larger first; most 1 keeps only it");

        var ring = MaskStore.TraceOutlines(Mask((x, y) => Math.Pow(x + 0.5 - 100, 2) + Math.Pow(y + 0.5 - 50, 2) is <= 1600 and >= 400), W, H);
        expect(ring.Count == 1 && Math.Abs(Area(ring[0]) / (Math.PI * 1600) - 1) < 0.06, "a ring keeps its outer outline only (holes are dropped)");

        var corner = MaskStore.TraceOutlines(Mask((x, y) => (x is >= 10 and < 30 && y is >= 10 and < 30) || (x is >= 30 and < 50 && y is >= 30 and < 50)), W, H);
        expect(corner.Count == 2, "shapes touching at a corner stay two outlines (saddles split)");

        expect(MaskStore.TraceOutlines(Mask((x, y) => x is >= 5 and < 8 && y is >= 5 and < 8), W, H).Count == 0 && MaskStore.TraceOutlines(new byte[W * H], W, H).Count == 0
               && MaskStore.TraceOutlines(new byte[10], W, H).Count == 0, "specks under the minimum area, and an empty mask, give no outline");

        var full = MaskStore.TraceOutlines(Mask((_, _) => true), W, H);
        expect(full.Count == 1 && Near(Bounds(full[0]), new Rect(0, 0, 1, 1)), "a full mask is one outline round the whole frame");

        List<Point> square = [new(0, 0), new(5, 0), new(10, 0), new(10, 5), new(10, 10), new(5, 10), new(0, 10), new(0, 5)];
        List<Point> triangle = [new(0, 0), new(10, 0), new(5, 8)];
        expect(MaskStore.Simplify(square, 0.5).Count == 4 && MaskStore.Simplify(triangle, 100).Count == 3 && MaskStore.Simplify(square, 0).Count == square.Count
               && MaskStore.SignedArea(square) > 0, "Ramer-Douglas-Peucker drops points on a straight edge, keeps a triangle, and leaves tolerance 0 alone");

        var text = MaskStore.FormatShapes(both.Select(o => (IReadOnlyList<Point>)o));
        expect(MaskStore.ParseShapes(text) is { Count: 2 } parsed && parsed[0].Count == both[0].Count && MaskStore.DrawnKey(text).StartsWith(MaskStore.DrawnPrefix, StringComparison.Ordinal),
            "the outlines round-trip as a drawn mask's text (drawn:...)");

        byte[] Bgra(byte b, byte g, byte r) => [.. Enumerable.Repeat(new[] { b, g, r, (byte)255 }, 8).SelectMany(p => p)];
        var white = MaskDrawWindow.Nv12Of(Bgra(255, 255, 255), 4, 2);
        var red = MaskDrawWindow.Nv12Of(Bgra(0, 0, 255), 4, 2);
        expect(white.Length == 12 && white[0] == 255 && white[8] == 128 && white[9] == 128 && red[0] == 76 && red[8] == 85 && red[9] == 255,
            "the still goes to the worker as full-range BT.601 NV12 (white 255/128/128, red 76/85/255)");
    }

    private static byte[] Mask(Func<int, int, bool> inside)
    {
        var mask = new byte[W * H];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
                mask[y * W + x] = inside(x, y) ? (byte)255 : (byte)0;
        }

        return mask;
    }

    private static Rect Bounds(List<Point> outline)
    {
        var bounds = new Rect(outline[0], outline[0]);
        foreach (var p in outline)
            bounds.Union(p);
        return bounds;
    }

    private static bool Near(Rect a, Rect b) =>
        Math.Abs(a.Left - b.Left) < 0.01 && Math.Abs(a.Top - b.Top) < 0.01 && Math.Abs(a.Right - b.Right) < 0.01 && Math.Abs(a.Bottom - b.Bottom) < 0.01;

    // Area in mask pixels of an outline in frame fractions.
    private static double Area(List<Point> outline) => MaskStore.SignedArea(outline.Select(p => new Point(p.X * W, p.Y * H)).ToList());
}
